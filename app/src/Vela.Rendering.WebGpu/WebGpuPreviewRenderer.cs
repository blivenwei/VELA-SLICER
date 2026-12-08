using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using Vela.Contracts;
using Vela.Rendering.WebGpu.PreviewModel;
using Silk.NET.WebGPU;
using WgpuBuffer = Silk.NET.WebGPU.Buffer;

namespace Vela.Rendering.WebGpu;

public enum PreviewGeometry { Libvgcode, Tubes }

/// <summary>Per-frame render options. Occlusion (needs MSAA): two-phase culling against an 8 x 8 Hi-Z of the lines seen in the
/// previous frame. BedDepthOnly writes the bed to depth only, so toolpaths seen from below stay hidden when composited over a
/// bed drawn elsewhere. Tubes are drawn for lines at least TubeMinPixels high, smaller ones as libvgcode segments. Transparent
/// clears to (0,0,0,0): premultiplied coverage for compositing over the GL viewport's bed.</summary>
public readonly record struct PreviewRenderSettings(
    PreviewGeometry Geometry = PreviewGeometry.Tubes, bool Grooves = true, bool FlatTops = true, uint SampleCount = 4, bool Bed = true,
    bool Transparent = false, float TubeMinPixels = 1f, bool BedDepthOnly = false, bool Shadows = false, bool AmbientOcclusion = false,
    bool Materials = false, uint SilkMask = 0, bool Occlusion = false, PreviewStyle Style = PreviewStyle.Layers,
    PreviewStyleParameters? Look = null);

/// <summary>Look of the tube mode. Layers: every line a tube (the default). Smooth: the surface as one glossy plastic part, layer
/// steps smoothed away. Clay: the same surface matte. Smooth and clay need MSAA; the libvgcode mode always draws layers.</summary>
public enum PreviewStyle { Layers, Smooth, Clay }

public enum PreviewShader { Smooth, Toon }

/// <summary>Parameters of the surface styles (smooth, clay and user styles built on them); null in
/// <see cref="PreviewRenderSettings.Look"/> uses <see cref="For"/> of the style. Normals are fitted over SmoothingMm (and half
/// of it). Light = Ambient + Key x wrapped key light (Wrap 0 Lambert .. 1 half-wrapped) x shadow + Fill, then Tone, Specular,
/// Sheen and Fresnel rim. OwnScene: the style draws its own background and bed instead of compositing over the desktop's. Grain is
/// a world-space procedural bump of GrainMm cells (the toolpath tubes have no UVs), faded out where a cell covers less than 3-6
/// pixels. Reflection / Roughness / EnvironmentLight use the procedural studio. Later parameters default to the look before them:
/// AoStrength (0 skips the ambient occlusion pass), RimStrength / RimColor, Metallic, Shader toon with ToonSteps, OutlineWidth
/// (px) / OutlineColor, Emission / EmissionColor (null: the part's own colour).</summary>
public readonly record struct PreviewStyleParameters(
    float SmoothingMm, float Ambient, float Key, float Fill, float Wrap, float Specular, float Shininess, float Sheen, float SheenShininess,
    float Fresnel, float Saturation, float Lighten, float Shadow, bool Tone, Vector3 MaterialColor, float MaterialMix,
    bool OwnScene, Vector3 BackgroundTop, Vector3 BackgroundBottom, Vector3 BedColor, Vector3 GridColor, float Grain = 0f, float GrainMm = 0.1f,
    float Reflection = 0f, float Roughness = 0.5f, float EnvironmentLight = 0f,
    float AoStrength = PreviewStyleParameters.DefaultAoStrength, float RimStrength = 0f, Vector3? RimColor = null, float Metallic = 0f,
    PreviewShader Shader = PreviewShader.Smooth, int ToonSteps = 3, float OutlineWidth = 0f, Vector3? OutlineColor = null,
    float Emission = 0f, Vector3? EmissionColor = null)
{
    public const float DefaultAoStrength = 0.6f;
    // dark grey studio scene: mid-tone parts, small sharp highlights, no exposure lift; the studio's reflection draws the key as a
    // soft box, so the point highlight is halved
    public static readonly PreviewStyleParameters Smooth = new(1.2f, 0.30f, 0.62f, 0.16f, 0.1f, 0.35f, 70f, 0.06f, 10f, 0.04f, 1f, 0f, 1f, false,
        Vector3.One, 0f, true, new(0.22f, 0.22f, 0.23f), new(0.30f, 0.30f, 0.31f), new(0.085f, 0.085f, 0.09f), new(0.55f, 0.55f, 0.56f),
        Reflection: 1.2f, Roughness: 0.2f, EnvironmentLight: 0.5f);
    // Matte changes the lighting response, not the filament colour.
    public static readonly PreviewStyleParameters Clay = Smooth with
    { Ambient = 0.3f, Key = 0.55f, Fill = 0.08f, Wrap = 0.45f, Specular = 0f, Sheen = 0f, Fresnel = 0f, Saturation = 1f, Lighten = 0f, Shadow = 0.6f,
      Reflection = 0f, Roughness = 0.8f };
    // frosted / matte PLA: the model's own colours, no sharp hotspot, a broad soft sheen and a fine grain
    public static readonly PreviewStyleParameters Matte = Smooth with
    { Wrap = 0.25f, Specular = 0.05f, Shininess = 30f, Sheen = 0.2f, SheenShininess = 4f, Fresnel = 0.02f, Grain = 0.1f, GrainMm = 0.1f,
      Reflection = 0.4f, Roughness = 0.55f, EnvironmentLight = 0.4f };
    // Restrained soft highlights and a low-contrast plate preserve dark-part detail. All colour transforms stay neutral: only the
    // lighting response changes, not the assigned filament colour.
    public static readonly PreviewStyleParameters Realistic = Smooth with
    {
        Ambient = 0.22f, Key = 0.58f, Fill = 0.08f, Wrap = 0.12f,
        Specular = 0.04f, Shininess = 32f, Sheen = 0.12f, SheenShininess = 7f, Fresnel = 0.015f,
        BackgroundTop = new(0.17f, 0.17f, 0.18f), BackgroundBottom = new(0.22f, 0.22f, 0.23f),
        BedColor = new(0.19f, 0.19f, 0.20f), GridColor = new(0.28f, 0.28f, 0.29f),
        Grain = 0.025f, GrainMm = 0.08f, Reflection = 0.75f, Roughness = 0.5f, EnvironmentLight = 0.7f
    };
    public static PreviewStyleParameters For(PreviewStyle style) => style == PreviewStyle.Clay ? Clay : Smooth;
}
/// <summary>Where one frame's CPU wall time went (ms): encode+submit, wait for GPU and map, copy out of the mapping.</summary>
public readonly record struct FrameTimings(double SubmitMs, double GpuDoneMs, double ReadbackMs);

/// <summary>Offscreen WebGPU toolpath renderer: GPU-resident vertex buffers, compute culling into a stable visible list, indirect
/// instanced tubes, MSAA, and a BGRA8 readback for the Avalonia bitmap. Not thread-safe: one render thread.</summary>
public sealed unsafe partial class WebGpuPreviewRenderer : IDisposable
{
    private const int FrameBytes = 544;   // + 13 x vec4 style parameters (grain in look[3].w / [5].w, environment in [6..8].w, later parameters in [9..12])
    private const int CullBytes = 176;
    private const int ShadowSize = 2048;
    private readonly WgpuDevice gpu;
    private WebGPU Api => gpu.Api;
    private readonly ComputePipeline* countPipeline, prefixPipeline, scatterPipeline;
    private readonly BindGroupLayout* cullLayout, drawLayout, lightLayout;
    // Lighting resources (group 1): shadow map + comparison sampler + ambient occlusion; the shadow pass binds 1 x 1 dummies.
    private readonly Texture* shadowTexture, dummyDepth;
    private readonly TextureView* shadowView, dummyDepthView;
    private readonly ShaderModule* aoShader;
    private readonly BindGroupLayout* aoLayout;
    private readonly PipelineLayout* aoPipelineLayout;
    private RenderPipeline* aoPipeline;
    private BindGroup* aoGroup;
    private readonly Sampler* compareSampler;
    private readonly WgpuBuffer* shadowFrameUniform;
    private BindGroup* lightGroup, lightGroupShadowPass, drawGroupShadow, drawGroupFarShadow;
    private RenderPipeline* tubeShadowPipeline, segmentShadowPipeline;
    private readonly PipelineLayout* cullPipelineLayout, drawPipelineLayout;
    private readonly ShaderModule* cullShader, tubeShader, segmentShader, optionShader, bedShader;
    private readonly WgpuBuffer* cullParams, cullParamsB, cullParamsShadow, frameUniform, tubeIndices, segmentIndices, indirect;
    private readonly int tubeIndexCount;
    private RenderPipeline* tubePipeline, segmentPipeline, optionPipeline, bedPipeline, bedDepthPipeline, bedShadowPipeline;
    private RenderPipeline* tubeDepthPipeline, segmentDepthPipeline, segmentEqualPipeline;
    private readonly ShaderModule* surfaceShader;
    private readonly BindGroupLayout* surfaceLayout;
    private readonly PipelineLayout* surfacePipelineLayout;
    private RenderPipeline* surfacePipeline, overPipeline;
    private BindGroup* surfaceGroup;
    private Texture* surfaceColor;
    private TextureView* surfaceView;
    // the surface class id per sample (Shaders surface_id), multisampled like the depth and never resolved: the surface styles'
    // smoothing reads sample 0, the sample the depth smoothing reads
    private Texture* surfaceIds;
    private TextureView* surfaceIdView;
    private uint pipelineSamples;
    private WgpuBuffer* geo, attrs, groupCounts, visible, visibleFar, colorBuffer;
    private BindGroup* drawGroup, drawGroupFar, drawGroupOptions;
    // cull bind groups: [0] main phase A / no occlusion, [1] main phase B, [2] shadow casters; per frame parity (seen bits)
    private readonly nint[] cullGroups = new nint[6];
    private WgpuBuffer* seenBits0, seenBits1;
    private ulong seenBytes;
    private int parity;
    private Texture* hizTexture;
    private TextureView* hizView;
    private BindGroup* hizBuildGroup;
    private readonly ShaderModule* hizShader;
    private readonly BindGroupLayout* hizLayout;
    private readonly PipelineLayout* hizPipelineLayout;
    private readonly ComputePipeline* hizPipeline;
    private WgpuBuffer* optionBuffer;
    private uint optionCapacity, optionCount;
    private Texture* msaaColor, resolveColor, depth;
    private TextureView* msaaView, resolveView, depthView;
    private WgpuBuffer* readback;
    private int targetWidth, targetHeight, targetSamples;
    private uint rowBytes;
    public int VertexCount { get; private set; }
    public uint TopLayer { get; private set; }
    public Vector3 BoundsMin { get; private set; }
    public Vector3 BoundsMax { get; private set; }
    private uint rangeFirst, rangeLast, roleMask = uint.MaxValue, typeMask = 1u << (int)PreviewMoveType.Extrude;
    private uint visibleTop;

    // One callback for every map: a Pfn per frame would leak a native thunk each time.
    private readonly PfnBufferMapCallback mapCallback;
    private BufferMapAsyncStatus mapStatus;
    private bool disposed;

    private void OnBufferMapped(BufferMapAsyncStatus status, void* _) => mapStatus = status;

    public WebGpuPreviewRenderer(WgpuDevice device, Action<string>? diagnostic = null)
    {
        var initialization = System.Diagnostics.Stopwatch.StartNew();
        var lastPhase = 0d;
        void Phase(string name)
        {
            var elapsed = initialization.Elapsed.TotalMilliseconds;
            diagnostic?.Invoke($"WebGPU renderer initialization: {name} {elapsed - lastPhase:0} ms");
            lastPhase = elapsed;
        }
        gpu = device;
        try
        {
            cullShader = gpu.CreateShader(Shaders.Cull, "cull");
            tubeShader = gpu.CreateShader(Shaders.Tubes, "tubes");
            segmentShader = gpu.CreateShader(Shaders.Segments, "segments");
            optionShader = gpu.CreateShader(Shaders.Options, "options");
            bedShader = gpu.CreateShader(Shaders.Bed, "bed");
            Phase("base shaders");
            cullLayout = CreateCullLayout();
            drawLayout = CreateLayout("draw", ShaderStage.Vertex | ShaderStage.Fragment,
                [BufferBindingType.Uniform, BufferBindingType.ReadOnlyStorage, BufferBindingType.ReadOnlyStorage, BufferBindingType.ReadOnlyStorage,
                 BufferBindingType.ReadOnlyStorage]);
            cullPipelineLayout = CreatePipelineLayout(cullLayout);
            lightLayout = CreateLightLayout();
            drawPipelineLayout = CreatePipelineLayout(drawLayout, lightLayout);
            shadowTexture = CreateTexture(ShadowSize, ShadowSize, TextureFormat.Depth32float, 1, TextureUsage.RenderAttachment | TextureUsage.TextureBinding, out shadowView);
            dummyDepth = CreateTexture(1, 1, TextureFormat.Depth32float, 1, TextureUsage.RenderAttachment | TextureUsage.TextureBinding, out dummyDepthView);
            var samplerDescriptor = new SamplerDescriptor
            {
                AddressModeU = AddressMode.ClampToEdge, AddressModeV = AddressMode.ClampToEdge, AddressModeW = AddressMode.ClampToEdge,
                MagFilter = FilterMode.Linear, MinFilter = FilterMode.Linear, MipmapFilter = MipmapFilterMode.Nearest, LodMinClamp = 0, LodMaxClamp = 32,
                Compare = CompareFunction.LessEqual, MaxAnisotropy = 1
            };
            compareSampler = Api.DeviceCreateSampler(gpu.Device, &samplerDescriptor);
            shadowFrameUniform = gpu.CreateBuffer(FrameBytes, BufferUsage.Uniform | BufferUsage.CopyDst, "shadow frame");
            lightGroupShadowPass = CreateLightGroup(dummyDepthView);
            lightGroup = CreateLightGroup(shadowView);
            Phase("layouts and lighting");
            aoShader = gpu.CreateShader(Shaders.AmbientOcclusion, "ambient occlusion");
            aoLayout = CreateAoLayout();
            aoPipelineLayout = CreatePipelineLayout(aoLayout);
            surfaceShader = gpu.CreateShader(Shaders.Surface, "surface");
            surfaceLayout = CreateSurfaceLayout();
            surfacePipelineLayout = CreatePipelineLayout(surfaceLayout, lightLayout);
            smoothShader = gpu.CreateShader(Shaders.DepthSmooth, "depth smooth");
            smoothLayout = CreateSmoothLayout();
            smoothPipelineLayout = CreatePipelineLayout(smoothLayout, lightLayout);
            layerColourShader = gpu.CreateShader(Shaders.LayerColour, "layer colour");
            layerColourLayout = CreateLayerColourLayout();
            layerColourPipelineLayout = CreatePipelineLayout(layerColourLayout, lightLayout);
            Phase("effect shaders and layouts");
            _ = Task.Run(() => PreviewEnvironment.Maps);   // the studio maps (a few hundred ms of CPU, once per process) ahead of their first use
            var pipelines = CreateCullPipelines(out var computeTimes);
            countPipeline = (ComputePipeline*)pipelines.Count;
            prefixPipeline = (ComputePipeline*)pipelines.Prefix;
            scatterPipeline = (ComputePipeline*)pipelines.Scatter;
            cullParams = gpu.CreateBuffer(CullBytes, BufferUsage.Uniform | BufferUsage.CopyDst, "cull params");
            cullParamsB = gpu.CreateBuffer(CullBytes, BufferUsage.Uniform | BufferUsage.CopyDst, "cull params phase B");
            cullParamsShadow = gpu.CreateBuffer(CullBytes, BufferUsage.Uniform | BufferUsage.CopyDst, "shadow cull params");
            hizShader = gpu.CreateShader(Shaders.Hiz, "hi-z");
            hizLayout = CreateHizLayout();
            hizPipelineLayout = CreatePipelineLayout(hizLayout);
            var hizStarted = initialization.Elapsed.TotalMilliseconds;
            hizPipeline = CreateCompute("build", hizShader, hizPipelineLayout);
            var hizDone = initialization.Elapsed.TotalMilliseconds;
            Phase("compute pipelines");
            diagnostic?.Invoke($"WebGPU compute pipeline creation: count {computeTimes[0]:0} ms; prefix {computeTimes[1]:0} ms; scatter {computeTimes[2]:0} ms; hi-z {hizDone - hizStarted:0} ms; count/prefix/scatter created concurrently");
            frameUniform = gpu.CreateBuffer(FrameBytes, BufferUsage.Uniform | BufferUsage.CopyDst, "frame");
            indirect = gpu.CreateBuffer(48, BufferUsage.Storage | BufferUsage.Indirect | BufferUsage.CopySrc, "indirect");
            var indices = Shaders.TubeIndices();
            tubeIndexCount = indices.Length;
            tubeIndices = IndexBuffer(indices, "tube indices");
            segmentIndices = IndexBuffer(Shaders.SegmentIndices, "segment indices");
            Phase("buffers");
            // The binding pins this delegate until Dispose. A method group avoids retaining the constructor's diagnostic closure (and its UI
            // owner) through that native handle.
            mapCallback = PfnBufferMapCallback.From(OnBufferMapped);
        }
        catch
        {
            try { Dispose(); }
            catch (Exception cleanup) { Trace.TraceWarning("WebGPU partial renderer release failed: {0}", cleanup); }
            throw;
        }
    }

    /// <summary>Uploads the converted path: validity bit, move type and role packed into flags; extrusions pushed down by half their
    /// height; travels and wipes use the libvgcode default radius; the signed turn angle between the previous and this line.</summary>
    public void Upload(PathVertices v, uint[] colors, float travelRadius = 0.1f, float wipeRadius = 0.1f)
    {
        ReleaseScene();
        uploadTravelRadius = travelRadius; uploadWipeRadius = wipeRadius;
        var n = Math.Max(2, v.Count);
        VertexCount = v.Count;
        geo = gpu.CreateBuffer((ulong)n * 16, BufferUsage.Storage | BufferUsage.CopyDst, "geo");
        attrs = gpu.CreateBuffer((ulong)n * 16, BufferUsage.Storage | BufferUsage.CopyDst, "attrs");
        visible = gpu.CreateBuffer((ulong)n * 4, BufferUsage.Storage, "visible");
        var groups = (n + Shaders.WorkgroupSize - 1) / Shaders.WorkgroupSize;
        groupCounts = gpu.CreateBuffer((ulong)groups * 12, BufferUsage.Storage, "group counts");
        visibleFar = gpu.CreateBuffer((ulong)n * 4, BufferUsage.Storage, "visible far");
        // Built and written in chunks of 1M vertices (32 MB of scratch instead of 32 bytes per vertex at once).
        const int Chunk = 1 << 20;
        var geoData = new Vector4[Math.Min(n, Chunk)];
        var attrData = new uint[Math.Min(n, Chunk) * 4];
        var (bmin, bmax, btop) = (new Vector3(float.MaxValue), new Vector3(float.MinValue), 0u);
        for (var start = 0; start < v.Count; start += Chunk)
        {
            var length = Math.Min(Chunk, v.Count - start);
            var part = BuildVertices(v, start, length, geoData, attrData, travelRadius, wipeRadius);
            bmin = Vector3.Min(bmin, part.Min); bmax = Vector3.Max(bmax, part.Max); btop = Math.Max(btop, part.Top);
            fixed (Vector4* p = geoData) Api.QueueWriteBuffer(gpu.Queue, geo, (ulong)start * 16, p, (nuint)(length * 16));
            fixed (uint* p = attrData) Api.QueueWriteBuffer(gpu.Queue, attrs, (ulong)start * 16, p, (nuint)(length * 16));
            // queued writes keep their staging copies in system memory until the queue runs them: flush every 4 chunks
            if ((start / Chunk) % 4 == 3) { Api.QueueSubmit(gpu.Queue, 0, null); gpu.Poll(); }
        }
        if (v.Count < n)
        {
            var zero = new byte[(n - v.Count) * 16];
            fixed (byte* p = zero) { Api.QueueWriteBuffer(gpu.Queue, geo, (ulong)v.Count * 16, p, (nuint)zero.Length); Api.QueueWriteBuffer(gpu.Queue, attrs, (ulong)v.Count * 16, p, (nuint)zero.Length); }
        }
        var (min, max, top) = (bmin, bmax, btop);
        TopLayer = top;
        LayerHeight = TypicalLayerHeight(v);
        BoundsMin = min.X <= max.X ? min : Vector3.Zero;
        BoundsMax = min.X <= max.X ? max : Vector3.One;
        seenBytes = (((ulong)n + 31) / 32 * 4 + 3) & ~3UL;
        seenBits0 = gpu.CreateBuffer(seenBytes, BufferUsage.Storage | BufferUsage.CopyDst, "seen bits 0");
        seenBits1 = gpu.CreateBuffer(seenBytes, BufferUsage.Storage | BufferUsage.CopyDst, "seen bits 1");
        parity = 0;
        colorBuffer = gpu.CreateBuffer((ulong)n * 4, BufferUsage.Storage | BufferUsage.CopyDst, "colors");
        UpdateColors(colors);
        drawGroup = CreateGroup(drawLayout, [((nint)frameUniform, FrameBytes), ((nint)geo, (ulong)n * 16), ((nint)attrs, (ulong)n * 16), ((nint)visible, (ulong)n * 4),
            ((nint)colorBuffer, (ulong)n * 4)]);
        drawGroupShadow = CreateGroup(drawLayout, [((nint)shadowFrameUniform, FrameBytes), ((nint)geo, (ulong)n * 16), ((nint)attrs, (ulong)n * 16), ((nint)visible, (ulong)n * 4),
            ((nint)colorBuffer, (ulong)n * 4)]);
        drawGroupFarShadow = CreateGroup(drawLayout, [((nint)shadowFrameUniform, FrameBytes), ((nint)geo, (ulong)n * 16), ((nint)attrs, (ulong)n * 16), ((nint)visibleFar, (ulong)n * 4),
            ((nint)colorBuffer, (ulong)n * 4)]);
        drawGroupFar = CreateGroup(drawLayout, [((nint)frameUniform, FrameBytes), ((nint)geo, (ulong)n * 16), ((nint)attrs, (ulong)n * 16), ((nint)visibleFar, (ulong)n * 4),
            ((nint)colorBuffer, (ulong)n * 4)]);
        SetRange(0, (uint)v.Count, top);
    }

    private static (Vector3 Min, Vector3 Max, uint Top) BuildVertices(PathVertices v, int first, int count, Vector4[] geoData, uint[] attrData,
        float travelRadius, float wipeRadius)
    {
        // Vertices are independent (each looks at its neighbours only): built in parallel chunks, bounds merged after.
        var chunks = Math.Max(1, Math.Min(Environment.ProcessorCount, count / 65536));
        var partial = new (Vector3 Min, Vector3 Max, uint Top)[chunks];
        Parallel.For(0, chunks, chunk =>
        {
            int from = first + (int)((long)count * chunk / chunks), to = first + (int)((long)count * (chunk + 1) / chunks);
            var min = new Vector3(float.MaxValue); var max = new Vector3(float.MinValue);
            uint top = 0;
            for (var i = from; i < to; i++)
            {
                var extrusion = v.Type[i] == PreviewMoveType.Extrude;
                var p = new Vector3(v.Position[3 * i], v.Position[3 * i + 1], v.Position[3 * i + 2] - (extrusion ? 0.5f * v.Height[i] : 0));
                var (h, w) = v.Type[i] switch
                { PreviewMoveType.Travel => (travelRadius, travelRadius), PreviewMoveType.Wipe => (wipeRadius, wipeRadius), _ => (v.Height[i], v.Width[i]) };
                var hw = (uint)BitConverter.HalfToUInt16Bits((Half)h) | (uint)BitConverter.HalfToUInt16Bits((Half)w) << 16;
                geoData[i - first] = new Vector4(p, BitConverter.UInt32BitsToSingle(hw));
                var valid = v.IsValidLine(i);
                var angle = 0f;
                if (valid && i > 0 && v.IsValidLine(i - 1))
                {
                    float px = v.Position[3 * i] - v.Position[3 * i - 3], py = v.Position[3 * i + 1] - v.Position[3 * i - 2], pz = v.Position[3 * i + 2] - v.Position[3 * i - 1];
                    float tx = v.Position[3 * i + 3] - v.Position[3 * i], ty = v.Position[3 * i + 4] - v.Position[3 * i + 1], tz = v.Position[3 * i + 5] - v.Position[3 * i + 2];
                    angle = MathF.Atan2(px * ty - py * tx, px * tx + py * ty + pz * tz);
                }
                var o = 4 * (i - first);
                attrData[o] = v.ExtruderId[i];
                attrData[o + 1] = BitConverter.SingleToUInt32Bits(angle);
                attrData[o + 2] = v.RawLayerId[i];   // libvgcode colours the top layer by the raw id
                attrData[o + 3] = (valid ? 1u : 0) | (uint)v.Type[i] << 1 | (uint)v.Role[i] << 5;
                if (extrusion) { min = Vector3.Min(min, p); max = Vector3.Max(max, p); top = Math.Max(top, v.LayerId[i]); }
            }
            partial[chunk] = (min, max, top);
        });
        var (bmin, bmax, btop) = (new Vector3(float.MaxValue), new Vector3(float.MinValue), 0u);
        foreach (var part in partial) { bmin = Vector3.Min(bmin, part.Min); bmax = Vector3.Max(bmax, part.Max); btop = Math.Max(btop, part.Top); }
        return (bmin, bmax, btop);
    }

    public void UpdateColors(uint[] colors)
    {
        if (colorBuffer == null) throw new InvalidOperationException("Upload a path before setting colours.");
        if (colors.Length < VertexCount) throw new ArgumentException("One colour per vertex required.", nameof(colors));
        fixed (uint* p = colors) WriteLarge(colorBuffer, p, (ulong)VertexCount * 4);
    }

    public void SetOptions(ReadOnlySpan<uint> ids)
    {
        if (geo == null) throw new InvalidOperationException("Upload a path before setting options.");
        if (ids.Length > optionCapacity || optionBuffer == null)
        {
            if (drawGroupOptions != null) { Api.BindGroupRelease(drawGroupOptions); drawGroupOptions = null; }
            if (optionBuffer != null) { Api.BufferDestroy(optionBuffer); Api.BufferRelease(optionBuffer); }
            optionCapacity = (uint)Math.Max(1024, ids.Length + ids.Length / 2);
            optionBuffer = gpu.CreateBuffer(optionCapacity * 4UL, BufferUsage.Storage | BufferUsage.CopyDst, "options");
            var n = (ulong)Math.Max(2, VertexCount);
            drawGroupOptions = CreateGroup(drawLayout, [((nint)frameUniform, FrameBytes), ((nint)geo, n * 16), ((nint)attrs, n * 16),
                ((nint)optionBuffer, optionCapacity * 4UL), ((nint)colorBuffer, n * 4)]);
        }
        fixed (uint* p = ids) if (ids.Length > 0) Api.QueueWriteBuffer(gpu.Queue, optionBuffer, 0, p, (nuint)(ids.Length * 4));
        optionCount = (uint)ids.Length;
    }

    /// <summary>Visible vertex range [first, last): the layer and moves sliders map to it.</summary>
    public void SetRange(uint first, uint last, uint topVisibleLayer) { rangeFirst = first; rangeLast = last; visibleTop = topVisibleLayer; }
    public void SetVisibility(uint roles, bool travels, bool wipes)
    {
        roleMask = roles;
        typeMask = 1u << (int)PreviewMoveType.Extrude | (travels ? 1u << (int)PreviewMoveType.Travel : 0) | (wipes ? 1u << (int)PreviewMoveType.Wipe : 0);
    }

    /// <summary>Renders one frame into <paramref name="bgra"/> (width*height*4 bytes, top row first) and waits for it. An empty span
    /// only submits (throughput bench: call <see cref="WgpuDevice.WaitIdle"/> after the batch). View/projection are the
    /// SharedCameraState row-vector matrices with GL clip depth.</summary>
    public FrameTimings Render(int width, int height, Matrix4x4 view, Matrix4x4 projection, Vector3 bedMin, Vector3 bedMax,
        PreviewRenderSettings settings, Span<byte> bgra)
    {
        if (gpu.Failure is { } failure) throw new WebGpuUnavailableException(ErrorCode.NativeUnavailable, failure);
        if (geo == null) throw new InvalidOperationException("Upload a path before rendering.");
        if (!bgra.IsEmpty && bgra.Length < width * height * 4) throw new ArgumentException("Pixel buffer too small.", nameof(bgra));
        var started = Stopwatch.GetTimestamp();
        EnsureTargets(width, height, (int)settings.SampleCount);
        EnsurePipelines(settings.SampleCount);

        var wg = (uint)Shaders.WorkgroupSize;
        var baseGroup = Math.Min(rangeFirst, (uint)VertexCount) / wg;
        var end = Math.Max(Math.Min(rangeLast, (uint)VertexCount), baseGroup * wg + 1);
        var groups = (end - baseGroup * wg + wg - 1) / wg;
        var groupsX = Math.Min(groups, gpu.Limits.MaxComputeWorkgroupsPerDimension);
        var groupsY = (groups + groupsX - 1) / groupsX;
        var tubes = settings.Geometry == PreviewGeometry.Tubes;
        var style = tubes ? settings.Style : PreviewStyle.Layers;
        if (style is PreviewStyle.Smooth or PreviewStyle.Clay && settings.SampleCount < 2) style = PreviewStyle.Layers;
        var surface = style is PreviewStyle.Smooth or PreviewStyle.Clay;
        var look = settings.Look ?? PreviewStyleParameters.For(style);
        // a style with its own scene draws the bed itself and lights over its own background, so it clears transparent and ends opaque,
        // also over the desktop's bed
        if (surface && look.OwnScene) settings = settings with { Bed = bedMax.X > bedMin.X && bedMax.Y > bedMin.Y, BedDepthOnly = false, Transparent = true };
        var viewProjection = view * projection;
        var cp = stackalloc uint[44];
        // tubes only: libvgcode mode keeps the GLES single pass (vertex order on Less, the first line wins equal depth)
        var occlusion = settings.Occlusion && settings.SampleCount > 1 && tubes;
        *(Vector4*)(cp + 40) = new Vector4(Matrix4x4.Invert(view, out var eyeInverse) ? eyeInverse.Translation : Vector3.Zero, 1);
        cp[0] = rangeFirst; cp[1] = rangeLast; cp[2] = (uint)VertexCount; cp[3] = groupsX;
        cp[4] = groups; cp[5] = roleMask; cp[6] = typeMask; cp[7] = baseGroup;
        cp[8] = (uint)tubeIndexCount; cp[9] = (uint)Shaders.SegmentIndices.Length;
        ((float*)cp)[10] = projection.M22 * height * 0.5f;
        ((float*)cp)[11] = tubes ? settings.TubeMinPixels : float.MaxValue;
        *(Vector4*)(cp + 12) = new Vector4(viewProjection.M14, viewProjection.M24, viewProjection.M34, viewProjection.M44);
        *(Matrix4x4*)(cp + 16) = viewProjection;
        // view frustum culling (2 % margin for the line width); vertex order, except for occlusion phase A (depth only): latest layers
        // first, so the early depth test skips what they hide
        *(Vector4*)(cp + 32) = new Vector4(1.02f, occlusion ? 1f : 0f, 0, 0);
        *(Vector4*)(cp + 36) = new Vector4(occlusion ? 1 : 0, width, height, Shaders.HizTile);
        Api.QueueWriteBuffer(gpu.Queue, cullParams, 0, cp, CullBytes);
        if (occlusion)
        {
            ((float*)cp)[36] = 2;
            ((float*)cp)[33] = 0;
            Api.QueueWriteBuffer(gpu.Queue, cullParamsB, 0, cp, CullBytes);
        }

        Matrix4x4.Invert(view, out var inverse);
        var frame = stackalloc byte[FrameBytes];
        *(Matrix4x4*)frame = viewProjection;
        *(Matrix4x4*)(frame + 64) = view;
        *(Vector4*)(frame + 128) = new Vector4(inverse.Translation, 1);
        *(Vector4*)(frame + 144) = new Vector4(bedMin, LayerHeight);   // w: the colour filters' layer pitch
        *(Vector4*)(frame + 160) = new Vector4(bedMax.X, bedMax.Y, width, height);   // zw: viewport size (ambient occlusion lookup)
        var tail = (uint*)(frame + 176);
        tail[0] = visibleTop;
        tail[1] = (settings.Grooves ? 2u : 0) | (settings.FlatTops ? 4u : 0) | (tubes ? 8u : 0) | (settings.Shadows ? 16u : 0)
            | (settings.AmbientOcclusion ? 32u : 0) | (settings.Materials ? 64u : 0);
        tail[2] = settings.SilkMask; tail[3] = (uint)style;
        // Key light: libvgcode's top light is fixed in eye space; its world direction this frame casts the shadows, so shading and
        // shadows always agree. Orthographic light frustum around the uploaded scene.
        var lightDir = Vector3.Normalize(Vector3.TransformNormal(new Vector3(-0.4574957f, 0.4574957f, 0.7624929f), inverse));
        var (lightView, lightViewProjection, lightEye, texel) = LightFrustum(lightDir, viewProjection);
        *(Matrix4x4*)(frame + 192) = lightViewProjection;
        *(Vector4*)(frame + 256) = new Vector4(0.55f, 1f / ShadowSize, 1.5f * texel, Math.Clamp(look.AoStrength, 0f, 2f));
        Matrix4x4.Invert(projection, out var inverseProjection);
        *(Matrix4x4*)(frame + 272) = inverseProjection;
        var lookData = (Vector4*)(frame + 336);
        lookData[0] = new Vector4(Math.Clamp(look.SmoothingMm, 0.1f, 10f), look.Ambient, look.Key, look.Fill);
        lookData[1] = new Vector4(look.Wrap, look.Specular, look.Shininess, look.Sheen);
        lookData[2] = new Vector4(look.SheenShininess, look.Fresnel, look.Saturation, look.Lighten);
        lookData[3] = new Vector4(look.Shadow, look.Tone ? 1 : 0, look.OwnScene ? 1 : 0, Math.Clamp(look.Grain, 0f, 1f));
        lookData[4] = new Vector4(look.MaterialColor, look.MaterialMix);
        lookData[5] = new Vector4(look.BackgroundTop, Math.Clamp(look.GrainMm, 0.02f, 2f));
        lookData[6] = new Vector4(look.BackgroundBottom, Math.Clamp(look.Reflection, 0f, 2f));
        lookData[7] = new Vector4(look.BedColor, Math.Clamp(look.Roughness, 0f, 1f));
        lookData[8] = new Vector4(look.GridColor, Math.Clamp(look.EnvironmentLight, 0f, 1f));
        // rim, metallic, shader, toon bands; rim colour, outline width; outline colour, emission; emission colour (x < 0: the part's own colour)
        lookData[9] = new Vector4(Math.Clamp(look.RimStrength, 0f, 2f), Math.Clamp(look.Metallic, 0f, 1f), (float)look.Shader, Math.Clamp(look.ToonSteps, 2, 5));
        lookData[10] = new Vector4(look.RimColor ?? Vector3.One, Math.Clamp(look.OutlineWidth, 0f, 8f));
        lookData[11] = new Vector4(look.OutlineColor ?? Vector3.Zero, Math.Clamp(look.Emission, 0f, 2f));
        lookData[12] = new Vector4(look.EmissionColor ?? new Vector3(-1), 0);
        Api.QueueWriteBuffer(gpu.Queue, frameUniform, 0, frame, FrameBytes);
        if (settings.Shadows)
        {
            var shadowFrame = stackalloc byte[FrameBytes];
            new Span<byte>(frame, FrameBytes).CopyTo(new Span<byte>(shadowFrame, FrameBytes));
            *(Matrix4x4*)shadowFrame = lightViewProjection;
            *(Matrix4x4*)(shadowFrame + 64) = lightView;
            *(Vector4*)(shadowFrame + 128) = new Vector4(lightEye, 1);
            ((uint*)(shadowFrame + 176))[1] = (((uint*)(shadowFrame + 176))[1] & ~(16u | 32u)) | 128u;
            Api.QueueWriteBuffer(gpu.Queue, shadowFrameUniform, 0, shadowFrame, FrameBytes);
            // shadow casters: the lines inside the light frustum (which spans only the visible part of the scene, from there up to the light)
            *(Matrix4x4*)(cp + 16) = lightViewProjection;
            *(Vector4*)(cp + 32) = new Vector4(1.02f, 0, 0, 0);
            ((float*)cp)[36] = 0;
            ((float*)cp)[11] = float.MaxValue;   // casters as libvgcode segments: a tube silhouette is not worth 3x the geometry
            Api.QueueWriteBuffer(gpu.Queue, cullParamsShadow, 0, cp, CullBytes);
        }

        var encoder = Api.DeviceCreateCommandEncoder(gpu.Device, null);
        void Cull(BindGroup* group)
        {
            var compute = Api.CommandEncoderBeginComputePass(encoder, null);
            Api.ComputePassEncoderSetBindGroup(compute, 0, group, 0, null);
            Api.ComputePassEncoderSetPipeline(compute, countPipeline);
            Api.ComputePassEncoderDispatchWorkgroups(compute, groupsX, groupsY, 1);
            Api.ComputePassEncoderSetPipeline(compute, prefixPipeline);
            Api.ComputePassEncoderDispatchWorkgroups(compute, 1, 1, 1);
            Api.ComputePassEncoderSetPipeline(compute, scatterPipeline);
            Api.ComputePassEncoderDispatchWorkgroups(compute, groupsX, groupsY, 1);
            Api.ComputePassEncoderEnd(compute);
            Api.ComputePassEncoderRelease(compute);
        }

        if (settings.Shadows)
        {
            Cull(CullGroup(2));
            var shadowDepth = new RenderPassDepthStencilAttachment
            {
                View = shadowView, DepthLoadOp = LoadOp.Clear, DepthStoreOp = StoreOp.Store, DepthClearValue = 1,
                StencilLoadOp = LoadOp.Undefined, StencilStoreOp = StoreOp.Undefined
            };
            var shadowPassDescriptor = new RenderPassDescriptor { ColorAttachmentCount = 0, DepthStencilAttachment = &shadowDepth };
            var shadowPass = Api.CommandEncoderBeginRenderPass(encoder, &shadowPassDescriptor);
            Api.RenderPassEncoderSetBindGroup(shadowPass, 1, lightGroupShadowPass, 0, null);
            if (tubes)
            {
                Api.RenderPassEncoderSetBindGroup(shadowPass, 0, drawGroupShadow, 0, null);
                Api.RenderPassEncoderSetPipeline(shadowPass, tubeShadowPipeline);
                Api.RenderPassEncoderSetIndexBuffer(shadowPass, tubeIndices, IndexFormat.Uint16, 0, (ulong)tubeIndexCount * 2);
                Api.RenderPassEncoderDrawIndexedIndirect(shadowPass, indirect, 0);
            }
            Api.RenderPassEncoderSetBindGroup(shadowPass, 0, drawGroupFarShadow, 0, null);
            Api.RenderPassEncoderSetPipeline(shadowPass, segmentShadowPipeline);
            Api.RenderPassEncoderSetIndexBuffer(shadowPass, segmentIndices, IndexFormat.Uint16, 0, (ulong)Shaders.SegmentIndices.Length * 2);
            Api.RenderPassEncoderDrawIndexedIndirect(shadowPass, indirect, 20);
            Api.RenderPassEncoderEnd(shadowPass);
            Api.RenderPassEncoderRelease(shadowPass);
        }
        if (occlusion)
        {
            Api.CommandEncoderClearBuffer(encoder, parity == 0 ? seenBits1 : seenBits0, 0, seenBytes);
        }
        Cull(CullGroup(0));

        // Main pass: bed, lines, option markers. With occlusion culling A (clear) draws the bed and the depth of the lines seen last
        // frame, the Hi-Z is built from it, B (load) shades every line phase B's cull found unoccluded, then the option markers; resolves.
        var clearColor = settings.Transparent ? new Color(0, 0, 0, 0) : new Color(0.93, 0.93, 0.93, 1);
        // layers style (tubes, multisampled): resolved into the surface colour texture, the layer colour pass writes the output
        var layerColour = !surface && tubes && settings.SampleCount > 1 && LayerHeight > 0;
        void MainPass(bool first, bool last)
        {
            var multisampled = settings.SampleCount > 1;
            var color = new RenderPassColorAttachment
            {
                View = multisampled ? msaaView : resolveView, ResolveTarget = multisampled && last ? surface || layerColour ? surfaceView : resolveView : null,
                LoadOp = first ? LoadOp.Clear : LoadOp.Load, StoreOp = multisampled && last ? StoreOp.Discard : StoreOp.Store, ClearValue = clearColor
            };
            var depthAttachment = new RenderPassDepthStencilAttachment
            {
                View = depthView, DepthLoadOp = first ? LoadOp.Clear : LoadOp.Load,
                DepthStoreOp = settings.AmbientOcclusion || surface || layerColour || !last || OverlayVisible ? StoreOp.Store : StoreOp.Discard, DepthClearValue = 1,
                StencilLoadOp = LoadOp.Undefined, StencilStoreOp = StoreOp.Undefined
            };
            var attachments = stackalloc RenderPassColorAttachment[2];
            attachments[0] = color;
            attachments[1] = new RenderPassColorAttachment
            {
                View = surfaceIdView, LoadOp = first ? LoadOp.Clear : LoadOp.Load, StoreOp = StoreOp.Store, ClearValue = new Color(0, 0, 0, 0)
            };
            var passDescriptor = new RenderPassDescriptor { ColorAttachmentCount = 2, ColorAttachments = attachments, DepthStencilAttachment = &depthAttachment };
            var pass = Api.CommandEncoderBeginRenderPass(encoder, &passDescriptor);
            var depthOnly = occlusion && first;
            // Tube mode draws on LessEqual, where the last fragment of equal depth wins: segments before tubes, lines in vertex order, each
            // line's triangles reversed, all after the bed - so the winner on equal depth is the same with and without phase A's depth.
            var reversed = tubes && !depthOnly;
            Api.RenderPassEncoderSetBindGroup(pass, 0, drawGroup, 0, null);
            Api.RenderPassEncoderSetBindGroup(pass, 1, lightGroup, 0, null);
            void Bed()
            {
                if (!settings.Bed && !settings.BedDepthOnly) return;
                Api.RenderPassEncoderSetBindGroup(pass, 0, drawGroup, 0, null);
                Api.RenderPassEncoderSetPipeline(pass, settings.Bed ? bedPipeline : settings.Shadows ? bedShadowPipeline : bedDepthPipeline);
                Api.RenderPassEncoderDraw(pass, 6, 1, 0, 0);
            }
            if (first) Bed();

            void Tubes()
            {
                if (!tubes) return;
                Api.RenderPassEncoderSetBindGroup(pass, 0, drawGroup, 0, null);
                Api.RenderPassEncoderSetPipeline(pass, depthOnly ? tubeDepthPipeline : tubePipeline);
                Api.RenderPassEncoderSetIndexBuffer(pass, tubeIndices, IndexFormat.Uint16, reversed ? (ulong)tubeIndexCount * 2 : 0, (ulong)tubeIndexCount * 2);
                Api.RenderPassEncoderDrawIndexedIndirect(pass, indirect, 0);
            }
            void Segments()
            {
                Api.RenderPassEncoderSetBindGroup(pass, 0, drawGroupFar, 0, null);
                Api.RenderPassEncoderSetPipeline(pass, !tubes ? segmentPipeline : depthOnly ? segmentDepthPipeline : segmentEqualPipeline);
                Api.RenderPassEncoderSetIndexBuffer(pass, segmentIndices, IndexFormat.Uint16, reversed ? (ulong)Shaders.SegmentIndices.Length * 2 : 0,
                    (ulong)Shaders.SegmentIndices.Length * 2);
                Api.RenderPassEncoderDrawIndexedIndirect(pass, indirect, 20);
            }
            if (tubes) { Segments(); Tubes(); } else Segments();
            // surface styles draw the markers after the surface pass (EncodeMarkersOver), so they keep their colours
            if (last && !surface && optionCount > 0 && drawGroupOptions != null)
            {
                Api.RenderPassEncoderSetBindGroup(pass, 0, drawGroupOptions, 0, null);
                Api.RenderPassEncoderSetPipeline(pass, optionPipeline);
                Api.RenderPassEncoderDraw(pass, Shaders.OptionVertexCount, optionCount, 0, 0);
            }
            Api.RenderPassEncoderEnd(pass);
            Api.RenderPassEncoderRelease(pass);
        }
        if (!occlusion) MainPass(true, true);
        else
        {
            MainPass(true, false);
            if (hizBuildGroup == null)
            {
                var entries = stackalloc BindGroupEntry[2];
                entries[0] = new BindGroupEntry { Binding = 0, TextureView = depthView };
                entries[1] = new BindGroupEntry { Binding = 1, TextureView = hizView };
                var descriptor = new BindGroupDescriptor { Layout = hizLayout, EntryCount = 2, Entries = entries };
                hizBuildGroup = Api.DeviceCreateBindGroup(gpu.Device, &descriptor);
                if (hizBuildGroup == null || gpu.Failure is not null) throw new WebGpuUnavailableException(ErrorCode.InternalError, "Hi-Z bind group failed: " + gpu.Failure);
            }
            var hizPass = Api.CommandEncoderBeginComputePass(encoder, null);
            Api.ComputePassEncoderSetBindGroup(hizPass, 0, hizBuildGroup, 0, null);
            Api.ComputePassEncoderSetPipeline(hizPass, hizPipeline);
            Api.ComputePassEncoderDispatchWorkgroups(hizPass, ((uint)width + 63) / 64, ((uint)height + 63) / 64, 1);
            Api.ComputePassEncoderEnd(hizPass);
            Api.ComputePassEncoderRelease(hizPass);
            Cull(CullGroup(1));
            MainPass(false, true);
            parity ^= 1;
        }
        if (layerColour) EncodeLayerColour(encoder);
        var ambient = settings.AmbientOcclusion && settings.SampleCount > 1 && look.AoStrength > 0;
        if (surface || ambient) EncodeDepthSmooth(encoder);
        if (surface) { EncodeSurface(encoder); if (optionCount > 0 && drawGroupOptions != null) EncodeMarkersOver(encoder); }
        if (ambient) EncodeAmbientOcclusion(encoder, settings.SampleCount);
        if (OverlayVisible) EncodeToolhead(encoder, viewProjection, view, settings.SampleCount);

        if (bgra.IsEmpty)
        {
            var only = Api.CommandEncoderFinish(encoder, null);
            Api.QueueSubmit(gpu.Queue, 1, &only);
            Api.CommandBufferRelease(only);
            Api.CommandEncoderRelease(encoder);
            return new FrameTimings(Stopwatch.GetElapsedTime(started).TotalMilliseconds, 0, 0);
        }
        var source = new ImageCopyTexture { Texture = resolveColor, Aspect = TextureAspect.All };
        var destination = new ImageCopyBuffer
        { Buffer = readback, Layout = new TextureDataLayout { BytesPerRow = rowBytes, RowsPerImage = (uint)height } };
        var extent = new Extent3D((uint)width, (uint)height, 1);
        Api.CommandEncoderCopyTextureToBuffer(encoder, &source, &destination, &extent);
        var commands = Api.CommandEncoderFinish(encoder, null);
        Api.QueueSubmit(gpu.Queue, 1, &commands);
        Api.CommandBufferRelease(commands);
        Api.CommandEncoderRelease(encoder);
        var submitted = Stopwatch.GetTimestamp();

        var size = (nuint)(rowBytes * (uint)height);
        mapStatus = BufferMapAsyncStatus.Unknown;
        Api.BufferMapAsync(readback, MapMode.Read, 0, size, mapCallback, null);
        gpu.WaitIdle();
        var done = Stopwatch.GetTimestamp();
        if (mapStatus != BufferMapAsyncStatus.Success)
            throw new WebGpuUnavailableException(ErrorCode.NativeUnavailable, "Readback map failed: " + mapStatus + (gpu.Failure is { } f ? " / " + f : ""));
        var mapped = (byte*)Api.BufferGetConstMappedRange(readback, 0, size);
        var rowSize = width * 4;
        for (var y = 0; y < height; y++)
            new ReadOnlySpan<byte>(mapped + y * rowBytes, rowSize).CopyTo(bgra.Slice(y * rowSize, rowSize));
        Api.BufferUnmap(readback);
        var copied = Stopwatch.GetTimestamp();
        if (gpu.Failure is { } late) throw new WebGpuUnavailableException(ErrorCode.NativeUnavailable, late);
        return new FrameTimings(Stopwatch.GetElapsedTime(started, submitted).TotalMilliseconds,
            Stopwatch.GetElapsedTime(submitted, done).TotalMilliseconds, Stopwatch.GetElapsedTime(done, copied).TotalMilliseconds);
    }

    public uint LastNearLines { get; private set; }

    /// <summary>Reads the indirect arguments back (tests/bench only: stalls the queue).</summary>
    public uint QueryVisibleLines()
    {
        var staging = gpu.CreateBuffer(48, BufferUsage.MapRead | BufferUsage.CopyDst, "indirect readback");
        try
        {
            var encoder = Api.DeviceCreateCommandEncoder(gpu.Device, null);
            Api.CommandEncoderCopyBufferToBuffer(encoder, indirect, 0, staging, 0, 48);
            var commands = Api.CommandEncoderFinish(encoder, null);
            Api.QueueSubmit(gpu.Queue, 1, &commands);
            Api.CommandBufferRelease(commands);
            Api.CommandEncoderRelease(encoder);
            mapStatus = BufferMapAsyncStatus.Unknown;
            Api.BufferMapAsync(staging, MapMode.Read, 0, 48, mapCallback, null);
            gpu.WaitIdle();
            if (mapStatus != BufferMapAsyncStatus.Success) throw new WebGpuUnavailableException(ErrorCode.NativeUnavailable, "Indirect readback failed: " + mapStatus);
            var args = (uint*)Api.BufferGetConstMappedRange(staging, 0, 48);
            var count = args[1] + args[6];
            LastNearLines = args[1];
            Api.BufferUnmap(staging);
            return count;
        }
        finally { Api.BufferRelease(staging); }
    }

    private void WriteLarge(WgpuBuffer* buffer, void* data, ulong size)
    {
        const ulong chunk = 64UL << 20;
        for (ulong offset = 0; offset < size; offset += chunk)
            Api.QueueWriteBuffer(gpu.Queue, buffer, offset, (byte*)data + offset, (nuint)Math.Min(chunk, size - offset));
    }

    private void EnsureTargets(int width, int height, int samples)
    {
        if (width == targetWidth && height == targetHeight && samples == targetSamples && resolveColor != null) return;
        ReleaseTargets();
        if (width <= 0 || height <= 0 || width > gpu.Limits.MaxTextureDimension2D || height > gpu.Limits.MaxTextureDimension2D)
            throw new ArgumentOutOfRangeException(nameof(width), $"Viewport {width}x{height} outside the device limits.");
        targetWidth = width; targetHeight = height; targetSamples = samples;
        resolveColor = CreateTexture(width, height, TextureFormat.Bgra8Unorm, 1, TextureUsage.RenderAttachment | TextureUsage.CopySrc, out resolveView);
        if (samples > 1) msaaColor = CreateTexture(width, height, TextureFormat.Bgra8Unorm, (uint)samples, TextureUsage.RenderAttachment, out msaaView);
        depth = CreateTexture(width, height, TextureFormat.Depth32float, (uint)samples, TextureUsage.RenderAttachment | TextureUsage.TextureBinding, out depthView);
        surfaceColor = CreateTexture(width, height, TextureFormat.Bgra8Unorm, 1, TextureUsage.RenderAttachment | TextureUsage.TextureBinding, out surfaceView);
        surfaceIds = CreateTexture(width, height, TextureFormat.R8Uint, (uint)samples, TextureUsage.RenderAttachment | TextureUsage.TextureBinding, out surfaceIdView);
        rowBytes = (uint)((width * 4 + 255) & ~255);
        if (samples > 1)
        {
            smoothPartial = CreateTexture(width, height, TextureFormat.RG32float, 1, TextureUsage.RenderAttachment | TextureUsage.TextureBinding, out smoothPartialView);
            smoothDepth = CreateTexture(width, height, TextureFormat.RG32float, 1, TextureUsage.RenderAttachment | TextureUsage.TextureBinding, out smoothDepthView);
        }
        hizTexture = CreateTexture((width + Shaders.HizTile - 1) / Shaders.HizTile, (height + Shaders.HizTile - 1) / Shaders.HizTile, TextureFormat.R32float, 1,
            TextureUsage.StorageBinding | TextureUsage.TextureBinding | TextureUsage.CopyDst, out hizView);
        readback = gpu.CreateBuffer(rowBytes * (ulong)height, BufferUsage.MapRead | BufferUsage.CopyDst, "readback");
    }

    private Texture* CreateTexture(int width, int height, TextureFormat format, uint samples, TextureUsage usage, out TextureView* view)
    {
        var descriptor = new TextureDescriptor
        {
            Usage = usage, Dimension = TextureDimension.Dimension2D, Size = new Extent3D((uint)width, (uint)height, 1), Format = format,
            MipLevelCount = 1, SampleCount = samples
        };
        var texture = Api.DeviceCreateTexture(gpu.Device, &descriptor);
        if (texture == null) throw new WebGpuUnavailableException(ErrorCode.InternalError, "Texture allocation failed.");
        view = Api.TextureCreateView(texture, null);
        return texture;
    }

    private void EnsurePipelines(uint samples)
    {
        if (tubePipeline != null && pipelineSamples == samples) return;
        if (tubePipeline != null)
        {
            Api.RenderPipelineRelease(tubePipeline); Api.RenderPipelineRelease(segmentPipeline); Api.RenderPipelineRelease(optionPipeline);
            Api.RenderPipelineRelease(bedPipeline); Api.RenderPipelineRelease(bedDepthPipeline); Api.RenderPipelineRelease(bedShadowPipeline);
            ReleaseOcclusionPipelines();
        }
        tubePipeline = CreateRender(tubeShader, samples, CullMode.Back, "tubes", compare: CompareFunction.LessEqual);
        // occlusion phase A lays down depth only; the segments of tube mode go on LessEqual like the tubes
        tubeDepthPipeline = CreateRender(tubeShader, samples, CullMode.Back, "tubes depth", ColorWriteMask.None);
        segmentDepthPipeline = CreateRender(segmentShader, samples, CullMode.None, "segments depth", ColorWriteMask.None);
        segmentEqualPipeline = CreateRender(segmentShader, samples, CullMode.None, "segments, tube mode", compare: CompareFunction.LessEqual);
        // libvgcode does not cull: its view-facing template winds either way
        segmentPipeline = CreateRender(segmentShader, samples, CullMode.None, "segments");
        optionPipeline = CreateRender(optionShader, samples, CullMode.Back, "options");
        // closed tubes: the light never sees their back faces, so they are culled in the shadow map too
        if (tubeShadowPipeline == null) tubeShadowPipeline = CreateRender(tubeShader, 1, CullMode.Back, "tube shadows", depthOnly: true);
        if (segmentShadowPipeline == null) segmentShadowPipeline = CreateRender(segmentShader, 1, CullMode.None, "segment shadows", depthOnly: true);
        bedPipeline = CreateRender(bedShader, samples, CullMode.None, "bed");
        bedDepthPipeline = CreateRender(bedShader, samples, CullMode.None, "bed depth", ColorWriteMask.None);
        bedShadowPipeline = CreateRender(bedShader, samples, CullMode.None, "bed shadow", fragmentEntry: "fs_shadow");
        pipelineSamples = samples;
    }

    /// <summary>The triangle list, then the same triangles in reverse order (at byte offset 2 x length): tube mode draws with
    /// LessEqual, where the last fragment of equal depth wins, from the reversed copy, so a line's first triangle wins as it does on Less.</summary>
    private WgpuBuffer* IndexBuffer(ushort[] indices, string label)
    {
        var both = new ushort[indices.Length * 2];
        indices.CopyTo(both, 0);
        for (var t = 0; t < indices.Length / 3; t++)
            for (var k = 0; k < 3; k++) both[indices.Length + 3 * t + k] = indices[indices.Length - 3 * (t + 1) + k];
        var buffer = gpu.CreateBuffer((ulong)both.Length * 2, BufferUsage.Index | BufferUsage.CopyDst, label);
        fixed (ushort* p = both) Api.QueueWriteBuffer(gpu.Queue, buffer, 0, p, (nuint)(both.Length * 2));
        return buffer;
    }

    private void ReleaseOcclusionPipelines()
    {
        Api.RenderPipelineRelease(tubeDepthPipeline); Api.RenderPipelineRelease(segmentDepthPipeline);
        Api.RenderPipelineRelease(segmentEqualPipeline);
        tubeDepthPipeline = segmentDepthPipeline = segmentEqualPipeline = null;
    }

    private RenderPipeline* CreateRender(ShaderModule* module, uint samples, CullMode cull, string label, ColorWriteMask writeMask = ColorWriteMask.All,
        bool depthOnly = false, string fragmentEntry = "fs", CompareFunction compare = CompareFunction.Less)
    {
        var vs = Marshal.StringToCoTaskMemUTF8("vs");
        var fs = Marshal.StringToCoTaskMemUTF8(fragmentEntry);
        var name = Marshal.StringToCoTaskMemUTF8(label);
        try
        {
            // colour and the surface id (Shaders surface_id): every pipeline of the main pass writes both
            var targets = stackalloc ColorTargetState[2];
            targets[0] = new ColorTargetState { Format = TextureFormat.Bgra8Unorm, WriteMask = writeMask };
            targets[1] = new ColorTargetState { Format = TextureFormat.R8Uint, WriteMask = writeMask };
            var fragment = new FragmentState { Module = module, EntryPoint = (byte*)fs, TargetCount = 2, Targets = targets };
            var depthState = new DepthStencilState
            {
                Format = TextureFormat.Depth32float, DepthWriteEnabled = true, DepthCompare = compare,
                StencilFront = new StencilFaceState(CompareFunction.Always, StencilOperation.Keep, StencilOperation.Keep, StencilOperation.Keep),
                StencilBack = new StencilFaceState(CompareFunction.Always, StencilOperation.Keep, StencilOperation.Keep, StencilOperation.Keep),
                StencilReadMask = 0, StencilWriteMask = 0
            };
            var descriptor = new RenderPipelineDescriptor
            {
                Label = (byte*)name, Layout = drawPipelineLayout,
                Vertex = new VertexState { Module = module, EntryPoint = (byte*)vs },
                Primitive = new PrimitiveState { Topology = PrimitiveTopology.TriangleList, FrontFace = FrontFace.Ccw, CullMode = cull },
                DepthStencil = &depthState,
                Multisample = new MultisampleState { Count = samples, Mask = uint.MaxValue },
                Fragment = depthOnly ? null : &fragment
            };
            if (depthOnly) { depthState.DepthBiasSlopeScale = 2f; depthState.DepthBias = 0; }
            var pipeline = Api.DeviceCreateRenderPipeline(gpu.Device, &descriptor);
            if (pipeline == null || gpu.Failure is not null)
            {
                if (pipeline != null) Api.RenderPipelineRelease(pipeline);
                throw new WebGpuUnavailableException(ErrorCode.InternalError, "Render pipeline failed: " + label + " " + gpu.Failure);
            }
            return pipeline;
        }
        finally { Marshal.FreeCoTaskMem(vs); Marshal.FreeCoTaskMem(fs); Marshal.FreeCoTaskMem(name); }
    }

    private ComputePipeline* CreateCompute(string entry) => CreateCompute(entry, cullShader, cullPipelineLayout);

    private (nint Count, nint Prefix, nint Scatter) CreateCullPipelines(out double[] durations)
    {
        // Resolve the native entry points before dispatching independent, device-local creations. wgpu supports concurrent creation;
        // rendering and disposal still use one owning thread.
        _ = Api.Context.GetProcAddress("wgpuDeviceCreateComputePipeline");
        _ = Api.Context.GetProcAddress("wgpuComputePipelineRelease");
        string[] entries = ["count", "prefix", "scatter"];
        var creations = new Task<nint>[entries.Length];
        var handles = new nint[entries.Length];
        var times = new double[entries.Length];
        durations = times;
        try
        {
            for (var i = 0; i < entries.Length; i++)
            {
                var index = i;
                creations[index] = Task.Run(() =>
                {
                    var started = Stopwatch.GetTimestamp();
                    try { return (nint)CreateCompute(entries[index]); }
                    finally { times[index] = Stopwatch.GetElapsedTime(started).TotalMilliseconds; }
                });
            }
            var completed = Task.WhenAll(creations).GetAwaiter().GetResult();
            return (completed[0], completed[1], completed[2]);
        }
        catch
        {
            // Scheduling can fail before all siblings start. Join every started task before releasing any result, keeping the shared
            // shader/layout/device alive throughout.
            for (var i = 0; i < creations.Length; i++)
            {
                if (creations[i] is null) continue;
                try { handles[i] = creations[i].GetAwaiter().GetResult(); }
                catch { /* The original startup error is rethrown after all siblings finish. */ }
            }
            foreach (var handle in handles)
                if (handle != 0)
                    try { Api.ComputePipelineRelease((ComputePipeline*)handle); }
                    catch (Exception cleanup) { Trace.TraceWarning("WebGPU partial pipeline release failed: {0}", cleanup); }
            throw;
        }
    }

    private ComputePipeline* CreateCompute(string entry, ShaderModule* module, PipelineLayout* layout)
    {
        var name = Marshal.StringToCoTaskMemUTF8(entry);
        try
        {
            var descriptor = new ComputePipelineDescriptor
            { Label = (byte*)name, Layout = layout, Compute = new ProgrammableStageDescriptor { Module = module, EntryPoint = (byte*)name } };
            var pipeline = Api.DeviceCreateComputePipeline(gpu.Device, &descriptor);
            if (pipeline == null || gpu.Failure is not null)
            {
                if (pipeline != null) Api.ComputePipelineRelease(pipeline);
                throw new WebGpuUnavailableException(ErrorCode.InternalError, "Compute pipeline failed: " + entry + " " + gpu.Failure);
            }
            return pipeline;
        }
        finally { Marshal.FreeCoTaskMem(name); }
    }

    private BindGroupLayout* CreateLayout(string label, ShaderStage stages, BufferBindingType[] types)
    {
        var entries = stackalloc BindGroupLayoutEntry[types.Length];
        for (var i = 0; i < types.Length; i++)
            entries[i] = new BindGroupLayoutEntry
            {
                Binding = (uint)i,
                // read-write storage is not allowed in vertex shaders
                Visibility = types[i] == BufferBindingType.Storage ? ShaderStage.Compute : stages,
                Buffer = new BufferBindingLayout { Type = types[i] }
            };
        var name = Marshal.StringToCoTaskMemUTF8(label);
        try
        {
            var descriptor = new BindGroupLayoutDescriptor { Label = (byte*)name, EntryCount = (nuint)types.Length, Entries = entries };
            return Api.DeviceCreateBindGroupLayout(gpu.Device, &descriptor);
        }
        finally { Marshal.FreeCoTaskMem(name); }
    }

    /// <summary>Orthographic light frustum fitted to the part of the scene the camera sees (camera frustum corners clipped to the
    /// scene box): x/y cover that region as seen from the light, depth runs from it to the light through the whole scene, so every
    /// caster that can shade a visible point is inside. Returns the light view, view-projection, eye and the world size of a texel.</summary>
    private (Matrix4x4 View, Matrix4x4 ViewProjection, Vector3 Eye, float Texel) LightFrustum(Vector3 lightDir, Matrix4x4 cameraViewProjection)
    {
        var sceneMin = BoundsMin - new Vector3(2); var sceneMax = BoundsMax + new Vector3(2);
        Vector3 visibleMin = sceneMin, visibleMax = sceneMax;
        if (Matrix4x4.Invert(cameraViewProjection, out var inverseCamera))
        {
            Vector3 min = new(float.MaxValue), max = new(float.MinValue);
            for (var k = 0; k < 8; k++)
            {
                var corner = Vector4.Transform(new Vector4((k & 1) == 0 ? -1 : 1, (k & 2) == 0 ? -1 : 1, (k & 4) == 0 ? -1 : 1, 1), inverseCamera);
                if (MathF.Abs(corner.W) < 1e-9f) continue;
                var p = new Vector3(corner.X, corner.Y, corner.Z) / corner.W;
                min = Vector3.Min(min, p); max = Vector3.Max(max, p);
            }
            var clippedMin = Vector3.Max(min, sceneMin); var clippedMax = Vector3.Min(max, sceneMax);
            if (clippedMin.X <= clippedMax.X && clippedMin.Y <= clippedMax.Y && clippedMin.Z <= clippedMax.Z) { visibleMin = clippedMin; visibleMax = clippedMax; }
        }
        var centre = (visibleMin + visibleMax) * 0.5f;
        var sceneRadius = (sceneMax - sceneMin).Length() * 0.5f + 1f;
        var eye = centre + lightDir * sceneRadius * 2f;
        var view = Matrix4x4.CreateLookAt(eye, centre, MathF.Abs(lightDir.Z) > 0.99f ? Vector3.UnitY : Vector3.UnitZ);
        float left = float.MaxValue, right = float.MinValue, bottom = float.MaxValue, top = float.MinValue, near = float.MaxValue, far = float.MinValue;
        for (var k = 0; k < 8; k++)
        {
            var v = Vector3.Transform(new Vector3((k & 1) == 0 ? visibleMin.X : visibleMax.X, (k & 2) == 0 ? visibleMin.Y : visibleMax.Y,
                (k & 4) == 0 ? visibleMin.Z : visibleMax.Z), view);
            left = MathF.Min(left, v.X); right = MathF.Max(right, v.X); bottom = MathF.Min(bottom, v.Y); top = MathF.Max(top, v.Y);
            var s = Vector3.Transform(new Vector3((k & 1) == 0 ? sceneMin.X : sceneMax.X, (k & 2) == 0 ? sceneMin.Y : sceneMax.Y,
                (k & 4) == 0 ? sceneMin.Z : sceneMax.Z), view);
            near = MathF.Min(near, -s.Z); far = MathF.Max(far, -s.Z);
        }
        near = MathF.Max(0.1f, near - 1); far += 1;
        var projection = new Matrix4x4(2 / (right - left), 0, 0, 0, 0, 2 / (top - bottom), 0, 0, 0, 0, -2 / (far - near), 0,
            -(right + left) / (right - left), -(top + bottom) / (top - bottom), -(far + near) / (far - near), 1);
        return (view, view * projection, eye, MathF.Max(right - left, top - bottom) / ShadowSize);
    }

    private BindGroupLayout* CreateCullLayout()
    {
        BufferBindingType[] types = [BufferBindingType.Uniform, BufferBindingType.ReadOnlyStorage, BufferBindingType.Storage, BufferBindingType.Storage,
            BufferBindingType.Storage, BufferBindingType.ReadOnlyStorage, BufferBindingType.Storage, BufferBindingType.ReadOnlyStorage];
        var entries = stackalloc BindGroupLayoutEntry[10];
        for (var i = 0; i < types.Length; i++)
            entries[i] = new BindGroupLayoutEntry { Binding = (uint)i, Visibility = ShaderStage.Compute, Buffer = new BufferBindingLayout { Type = types[i] } };
        entries[8] = new BindGroupLayoutEntry
        {
            Binding = 8, Visibility = ShaderStage.Compute,
            Texture = new TextureBindingLayout { SampleType = TextureSampleType.UnfilterableFloat, ViewDimension = TextureViewDimension.Dimension2D }
        };
        entries[9] = new BindGroupLayoutEntry { Binding = 9, Visibility = ShaderStage.Compute, Buffer = new BufferBindingLayout { Type = BufferBindingType.Storage } };
        var descriptor = new BindGroupLayoutDescriptor { EntryCount = 10, Entries = entries };
        return Api.DeviceCreateBindGroupLayout(gpu.Device, &descriptor);
    }

    private BindGroupLayout* CreateHizLayout()
    {
        var entries = stackalloc BindGroupLayoutEntry[2];
        entries[0] = new BindGroupLayoutEntry
        {
            Binding = 0, Visibility = ShaderStage.Compute,
            Texture = new TextureBindingLayout { SampleType = TextureSampleType.Depth, ViewDimension = TextureViewDimension.Dimension2D, Multisampled = true }
        };
        entries[1] = new BindGroupLayoutEntry
        {
            Binding = 1, Visibility = ShaderStage.Compute,
            StorageTexture = new StorageTextureBindingLayout { Access = StorageTextureAccess.WriteOnly, Format = TextureFormat.R32float, ViewDimension = TextureViewDimension.Dimension2D }
        };
        var descriptor = new BindGroupLayoutDescriptor { EntryCount = 2, Entries = entries };
        return Api.DeviceCreateBindGroupLayout(gpu.Device, &descriptor);
    }

    /// <summary>Cull bind group k (0 main A, 1 main B, 2 shadow) for the current parity, made when first needed: it binds the scene
    /// buffers, both seen-bit buffers and the Hi-Z of the current viewport size.</summary>
    private BindGroup* CullGroup(int k)
    {
        var slot = k * 2 + parity;
        if (cullGroups[slot] != 0) return (BindGroup*)cullGroups[slot];
        var n = (ulong)Math.Max(2, VertexCount);
        var groups = (n + (ulong)Shaders.WorkgroupSize - 1) / (ulong)Shaders.WorkgroupSize;
        var uniform = k switch { 0 => cullParams, 1 => cullParamsB, _ => cullParamsShadow };
        var before = parity == 0 ? seenBits0 : seenBits1;
        var now = parity == 0 ? seenBits1 : seenBits0;
        var entries = stackalloc BindGroupEntry[10];
        (nint Buffer, ulong Size)[] buffers = [((nint)uniform, CullBytes), ((nint)attrs, n * 16), ((nint)groupCounts, groups * 12), ((nint)visible, n * 4),
            ((nint)indirect, 48), ((nint)geo, n * 16), ((nint)visibleFar, n * 4), ((nint)before, seenBytes)];
        for (var i = 0; i < buffers.Length; i++)
            entries[i] = new BindGroupEntry { Binding = (uint)i, Buffer = (WgpuBuffer*)buffers[i].Buffer, Offset = 0, Size = buffers[i].Size };
        entries[8] = new BindGroupEntry { Binding = 8, TextureView = hizView };
        entries[9] = new BindGroupEntry { Binding = 9, Buffer = now, Offset = 0, Size = seenBytes };
        var descriptor = new BindGroupDescriptor { Layout = cullLayout, EntryCount = 10, Entries = entries };
        var group = Api.DeviceCreateBindGroup(gpu.Device, &descriptor);
        if (group == null || gpu.Failure is not null)
        {
            if (group != null) Api.BindGroupRelease(group);
            throw new WebGpuUnavailableException(ErrorCode.InternalError, "Cull bind group failed: " + gpu.Failure);
        }
        cullGroups[slot] = (nint)group;
        return group;
    }

    private void ReleaseCullGroups()
    {
        for (var i = 0; i < cullGroups.Length; i++)
            if (cullGroups[i] != 0) { Api.BindGroupRelease((BindGroup*)cullGroups[i]); cullGroups[i] = 0; }
    }

    private BindGroupLayout* CreateAoLayout()
    {
        var entries = stackalloc BindGroupLayoutEntry[2];
        entries[0] = new BindGroupLayoutEntry { Binding = 0, Visibility = ShaderStage.Fragment, Buffer = new BufferBindingLayout { Type = BufferBindingType.Uniform } };
        entries[1] = new BindGroupLayoutEntry
        {
            Binding = 1, Visibility = ShaderStage.Fragment,
            Texture = new TextureBindingLayout { SampleType = TextureSampleType.UnfilterableFloat, ViewDimension = TextureViewDimension.Dimension2D }
        };
        var descriptor = new BindGroupLayoutDescriptor { EntryCount = 2, Entries = entries };
        return Api.DeviceCreateBindGroupLayout(gpu.Device, &descriptor);
    }

    private BindGroupLayout* CreateSurfaceLayout()
    {
        var entries = stackalloc BindGroupLayoutEntry[8];
        entries[0] = new BindGroupLayoutEntry { Binding = 0, Visibility = ShaderStage.Fragment, Buffer = new BufferBindingLayout { Type = BufferBindingType.Uniform } };
        entries[1] = new BindGroupLayoutEntry
        {
            Binding = 1, Visibility = ShaderStage.Fragment,
            Texture = new TextureBindingLayout { SampleType = TextureSampleType.Depth, ViewDimension = TextureViewDimension.Dimension2D, Multisampled = true }
        };
        entries[2] = new BindGroupLayoutEntry
        {
            Binding = 2, Visibility = ShaderStage.Fragment,
            Texture = new TextureBindingLayout { SampleType = TextureSampleType.Float, ViewDimension = TextureViewDimension.Dimension2D }
        };
        entries[3] = new BindGroupLayoutEntry
        {
            Binding = 3, Visibility = ShaderStage.Fragment,
            Texture = new TextureBindingLayout { SampleType = TextureSampleType.UnfilterableFloat, ViewDimension = TextureViewDimension.Dimension2D }
        };
        for (uint cube = 4; cube <= 5; cube++)
            entries[cube] = new BindGroupLayoutEntry
            {
                Binding = cube, Visibility = ShaderStage.Fragment,
                Texture = new TextureBindingLayout { SampleType = TextureSampleType.Float, ViewDimension = TextureViewDimension.DimensionCube }
            };
        entries[6] = new BindGroupLayoutEntry { Binding = 6, Visibility = ShaderStage.Fragment, Sampler = new SamplerBindingLayout { Type = SamplerBindingType.Filtering } };
        entries[7] = new BindGroupLayoutEntry
        {
            Binding = 7, Visibility = ShaderStage.Fragment,
            Texture = new TextureBindingLayout { SampleType = TextureSampleType.Uint, ViewDimension = TextureViewDimension.Dimension2D, Multisampled = true }
        };
        var descriptor = new BindGroupLayoutDescriptor { EntryCount = 8, Entries = entries };
        return Api.DeviceCreateBindGroupLayout(gpu.Device, &descriptor);
    }

    /// <summary>Surface styles: the option markers in their own colours, not relit or recoloured by the style. Drawn multisampled
    /// against the lines' depth into a cleared target, resolved into the surface colour texture (free after the surface pass), and
    /// put over the output with premultiplied alpha.</summary>
    private void EncodeMarkersOver(CommandEncoder* encoder)
    {
        var color = new RenderPassColorAttachment
        {
            View = msaaView, ResolveTarget = surfaceView, LoadOp = LoadOp.Clear, StoreOp = StoreOp.Discard, ClearValue = new Color(0, 0, 0, 0)
        };
        var depthAttachment = new RenderPassDepthStencilAttachment
        {
            View = depthView, DepthLoadOp = LoadOp.Load, DepthStoreOp = StoreOp.Store, StencilLoadOp = LoadOp.Undefined, StencilStoreOp = StoreOp.Undefined
        };
        var attachments = stackalloc RenderPassColorAttachment[2];
        attachments[0] = color;
        attachments[1] = new RenderPassColorAttachment { View = surfaceIdView, LoadOp = LoadOp.Load, StoreOp = StoreOp.Discard };
        var passDescriptor = new RenderPassDescriptor { ColorAttachmentCount = 2, ColorAttachments = attachments, DepthStencilAttachment = &depthAttachment };
        var pass = Api.CommandEncoderBeginRenderPass(encoder, &passDescriptor);
        Api.RenderPassEncoderSetBindGroup(pass, 0, drawGroupOptions, 0, null);
        Api.RenderPassEncoderSetBindGroup(pass, 1, lightGroup, 0, null);
        Api.RenderPassEncoderSetPipeline(pass, optionPipeline);
        Api.RenderPassEncoderDraw(pass, Shaders.OptionVertexCount, optionCount, 0, 0);
        Api.RenderPassEncoderEnd(pass);
        Api.RenderPassEncoderRelease(pass);
        if (overPipeline == null)
        {
            var vs = Marshal.StringToCoTaskMemUTF8("vs");
            var fs = Marshal.StringToCoTaskMemUTF8("fs_over");
            try
            {
                var blend = new BlendState
                {
                    Color = new BlendComponent { Operation = BlendOperation.Add, SrcFactor = BlendFactor.One, DstFactor = BlendFactor.OneMinusSrcAlpha },
                    Alpha = new BlendComponent { Operation = BlendOperation.Add, SrcFactor = BlendFactor.One, DstFactor = BlendFactor.OneMinusSrcAlpha }
                };
                var target = new ColorTargetState { Format = TextureFormat.Bgra8Unorm, WriteMask = ColorWriteMask.All, Blend = &blend };
                var fragment = new FragmentState { Module = surfaceShader, EntryPoint = (byte*)fs, TargetCount = 1, Targets = &target };
                var descriptor = new RenderPipelineDescriptor
                {
                    Layout = surfacePipelineLayout, Vertex = new VertexState { Module = surfaceShader, EntryPoint = (byte*)vs },
                    Primitive = new PrimitiveState { Topology = PrimitiveTopology.TriangleList, FrontFace = FrontFace.Ccw, CullMode = CullMode.None },
                    Multisample = new MultisampleState { Count = 1, Mask = uint.MaxValue }, Fragment = &fragment
                };
                overPipeline = Api.DeviceCreateRenderPipeline(gpu.Device, &descriptor);
                if (overPipeline == null || gpu.Failure is not null) throw new WebGpuUnavailableException(ErrorCode.InternalError, "Marker pipeline failed: " + gpu.Failure);
            }
            finally { Marshal.FreeCoTaskMem(vs); Marshal.FreeCoTaskMem(fs); }
        }
        var output = new RenderPassColorAttachment { View = resolveView, LoadOp = LoadOp.Load, StoreOp = StoreOp.Store };
        var overDescriptor = new RenderPassDescriptor { ColorAttachmentCount = 1, ColorAttachments = &output };
        var over = Api.CommandEncoderBeginRenderPass(encoder, &overDescriptor);
        Api.RenderPassEncoderSetPipeline(over, overPipeline);
        Api.RenderPassEncoderSetBindGroup(over, 0, surfaceGroup, 0, null);
        Api.RenderPassEncoderSetBindGroup(over, 1, lightGroup, 0, null);
        Api.RenderPassEncoderDraw(over, 3, 1, 0, 0);
        Api.RenderPassEncoderEnd(over);
        Api.RenderPassEncoderRelease(over);
    }

    private void EncodeSurface(CommandEncoder* encoder)
    {
        if (surfacePipeline == null)
        {
            var vs = Marshal.StringToCoTaskMemUTF8("vs");
            var fs = Marshal.StringToCoTaskMemUTF8("fs");
            try
            {
                var target = new ColorTargetState { Format = TextureFormat.Bgra8Unorm, WriteMask = ColorWriteMask.All };
                var fragment = new FragmentState { Module = surfaceShader, EntryPoint = (byte*)fs, TargetCount = 1, Targets = &target };
                var descriptor = new RenderPipelineDescriptor
                {
                    Layout = surfacePipelineLayout, Vertex = new VertexState { Module = surfaceShader, EntryPoint = (byte*)vs },
                    Primitive = new PrimitiveState { Topology = PrimitiveTopology.TriangleList, FrontFace = FrontFace.Ccw, CullMode = CullMode.None },
                    Multisample = new MultisampleState { Count = 1, Mask = uint.MaxValue }, Fragment = &fragment
                };
                surfacePipeline = Api.DeviceCreateRenderPipeline(gpu.Device, &descriptor);
                if (surfacePipeline == null || gpu.Failure is not null) throw new WebGpuUnavailableException(ErrorCode.InternalError, "Surface pipeline failed: " + gpu.Failure);
            }
            finally { Marshal.FreeCoTaskMem(vs); Marshal.FreeCoTaskMem(fs); }
        }
        EnsureEnvironment();
        if (surfaceGroup == null)
        {
            var entries = stackalloc BindGroupEntry[8];
            entries[0] = new BindGroupEntry { Binding = 0, Buffer = frameUniform, Offset = 0, Size = FrameBytes };
            entries[1] = new BindGroupEntry { Binding = 1, TextureView = depthView };
            entries[2] = new BindGroupEntry { Binding = 2, TextureView = surfaceView };
            entries[3] = new BindGroupEntry { Binding = 3, TextureView = smoothDepthView };
            entries[4] = new BindGroupEntry { Binding = 4, TextureView = envSpecularView };
            entries[5] = new BindGroupEntry { Binding = 5, TextureView = envDiffuseView };
            entries[6] = new BindGroupEntry { Binding = 6, Sampler = envSampler };
            entries[7] = new BindGroupEntry { Binding = 7, TextureView = surfaceIdView };
            var descriptor = new BindGroupDescriptor { Layout = surfaceLayout, EntryCount = 8, Entries = entries };
            surfaceGroup = Api.DeviceCreateBindGroup(gpu.Device, &descriptor);
            if (surfaceGroup == null || gpu.Failure is not null) throw new WebGpuUnavailableException(ErrorCode.InternalError, "Surface bind group failed: " + gpu.Failure);
        }
        var color = new RenderPassColorAttachment { View = resolveView, LoadOp = LoadOp.Clear, StoreOp = StoreOp.Store };
        var passDescriptor = new RenderPassDescriptor { ColorAttachmentCount = 1, ColorAttachments = &color };
        var pass = Api.CommandEncoderBeginRenderPass(encoder, &passDescriptor);
        Api.RenderPassEncoderSetPipeline(pass, surfacePipeline);
        Api.RenderPassEncoderSetBindGroup(pass, 0, surfaceGroup, 0, null);
        Api.RenderPassEncoderSetBindGroup(pass, 1, lightGroup, 0, null);
        Api.RenderPassEncoderDraw(pass, 3, 1, 0, 0);
        Api.RenderPassEncoderEnd(pass);
        Api.RenderPassEncoderRelease(pass);
    }

    private void EncodeAmbientOcclusion(CommandEncoder* encoder, uint samples)
    {
        if (aoPipeline == null)
        {
            var vs = Marshal.StringToCoTaskMemUTF8("vs");
            var fs = Marshal.StringToCoTaskMemUTF8("fs");
            try
            {
                // dst * src for the colour (src = ao), alpha kept: premultiplied transparency survives
                var blend = new BlendState
                {
                    Color = new BlendComponent { Operation = BlendOperation.Add, SrcFactor = BlendFactor.Zero, DstFactor = BlendFactor.Src },
                    Alpha = new BlendComponent { Operation = BlendOperation.Add, SrcFactor = BlendFactor.Zero, DstFactor = BlendFactor.One }
                };
                var target = new ColorTargetState { Format = TextureFormat.Bgra8Unorm, WriteMask = ColorWriteMask.All, Blend = &blend };
                var fragment = new FragmentState { Module = aoShader, EntryPoint = (byte*)fs, TargetCount = 1, Targets = &target };
                var descriptor = new RenderPipelineDescriptor
                {
                    Layout = aoPipelineLayout, Vertex = new VertexState { Module = aoShader, EntryPoint = (byte*)vs },
                    Primitive = new PrimitiveState { Topology = PrimitiveTopology.TriangleList, FrontFace = FrontFace.Ccw, CullMode = CullMode.None },
                    Multisample = new MultisampleState { Count = 1, Mask = uint.MaxValue }, Fragment = &fragment
                };
                aoPipeline = Api.DeviceCreateRenderPipeline(gpu.Device, &descriptor);
                if (aoPipeline == null || gpu.Failure is not null) throw new WebGpuUnavailableException(ErrorCode.InternalError, "AO pipeline failed: " + gpu.Failure);
            }
            finally { Marshal.FreeCoTaskMem(vs); Marshal.FreeCoTaskMem(fs); }
        }
        if (aoGroup == null)
        {
            var entries = stackalloc BindGroupEntry[2];
            entries[0] = new BindGroupEntry { Binding = 0, Buffer = frameUniform, Offset = 0, Size = FrameBytes };
            entries[1] = new BindGroupEntry { Binding = 1, TextureView = smoothDepthView };
            var descriptor = new BindGroupDescriptor { Layout = aoLayout, EntryCount = 2, Entries = entries };
            aoGroup = Api.DeviceCreateBindGroup(gpu.Device, &descriptor);
            if (aoGroup == null || gpu.Failure is not null) throw new WebGpuUnavailableException(ErrorCode.InternalError, "AO bind group failed: " + gpu.Failure);
        }
        var color = new RenderPassColorAttachment { View = resolveView, LoadOp = LoadOp.Load, StoreOp = StoreOp.Store };
        var passDescriptor = new RenderPassDescriptor { ColorAttachmentCount = 1, ColorAttachments = &color };
        var pass = Api.CommandEncoderBeginRenderPass(encoder, &passDescriptor);
        Api.RenderPassEncoderSetPipeline(pass, aoPipeline);
        Api.RenderPassEncoderSetBindGroup(pass, 0, aoGroup, 0, null);
        Api.RenderPassEncoderDraw(pass, 3, 1, 0, 0);
        Api.RenderPassEncoderEnd(pass);
        Api.RenderPassEncoderRelease(pass);
    }

    private BindGroupLayout* CreateLightLayout()
    {
        var entries = stackalloc BindGroupLayoutEntry[2];
        entries[0] = new BindGroupLayoutEntry
        { Binding = 0, Visibility = ShaderStage.Fragment, Texture = new TextureBindingLayout { SampleType = TextureSampleType.Depth, ViewDimension = TextureViewDimension.Dimension2D } };
        entries[1] = new BindGroupLayoutEntry { Binding = 1, Visibility = ShaderStage.Fragment, Sampler = new SamplerBindingLayout { Type = SamplerBindingType.Comparison } };
        var descriptor = new BindGroupLayoutDescriptor { EntryCount = 2, Entries = entries };
        return Api.DeviceCreateBindGroupLayout(gpu.Device, &descriptor);
    }

    private BindGroup* CreateLightGroup(TextureView* shadow)
    {
        var entries = stackalloc BindGroupEntry[2];
        entries[0] = new BindGroupEntry { Binding = 0, TextureView = shadow };
        entries[1] = new BindGroupEntry { Binding = 1, Sampler = compareSampler };
        var descriptor = new BindGroupDescriptor { Layout = lightLayout, EntryCount = 2, Entries = entries };
        var group = Api.DeviceCreateBindGroup(gpu.Device, &descriptor);
        if (group == null || gpu.Failure is not null)
        {
            if (group != null) Api.BindGroupRelease(group);
            throw new WebGpuUnavailableException(ErrorCode.InternalError, "Light bind group failed: " + gpu.Failure);
        }
        return group;
    }

    private PipelineLayout* CreatePipelineLayout(BindGroupLayout* layout, BindGroupLayout* second = null)
    {
        var layouts = stackalloc BindGroupLayout*[2];
        layouts[0] = layout;
        layouts[1] = second;
        var descriptor = new PipelineLayoutDescriptor { BindGroupLayoutCount = second == null ? 1u : 2u, BindGroupLayouts = layouts };
        return Api.DeviceCreatePipelineLayout(gpu.Device, &descriptor);
    }

    private BindGroup* CreateGroup(BindGroupLayout* layout, (nint Buffer, ulong Size)[] buffers)
    {
        var entries = stackalloc BindGroupEntry[buffers.Length];
        for (var i = 0; i < buffers.Length; i++)
            entries[i] = new BindGroupEntry { Binding = (uint)i, Buffer = (WgpuBuffer*)buffers[i].Buffer, Offset = 0, Size = (buffers[i].Size + 3) & ~3UL };
        var descriptor = new BindGroupDescriptor { Layout = layout, EntryCount = (nuint)buffers.Length, Entries = entries };
        var group = Api.DeviceCreateBindGroup(gpu.Device, &descriptor);
        if (group == null || gpu.Failure is not null)
        {
            if (group != null) Api.BindGroupRelease(group);
            throw new WebGpuUnavailableException(ErrorCode.InternalError, "Bind group failed: " + gpu.Failure);
        }
        return group;
    }

    public void Unload() { ReleaseScene(); VertexCount = 0; }

    private void ReleaseScene()
    {
        tailVertex = -1;
        hiddenLines = [];   // and the hidden lines with the attributes
        ReleaseCullGroups();
        if (drawGroup != null) { Api.BindGroupRelease(drawGroup); drawGroup = null; }
        if (drawGroupFar != null) { Api.BindGroupRelease(drawGroupFar); drawGroupFar = null; }
        if (drawGroupShadow != null) { Api.BindGroupRelease(drawGroupShadow); drawGroupShadow = null; }
        if (drawGroupFarShadow != null) { Api.BindGroupRelease(drawGroupFarShadow); drawGroupFarShadow = null; }
        if (drawGroupOptions != null) { Api.BindGroupRelease(drawGroupOptions); drawGroupOptions = null; }
        if (optionBuffer != null) { Api.BufferDestroy(optionBuffer); Api.BufferRelease(optionBuffer); optionBuffer = null; }
        optionCapacity = optionCount = 0;
        foreach (var buffer in new[] { (nint)geo, (nint)attrs, (nint)groupCounts, (nint)visible, (nint)visibleFar, (nint)colorBuffer, (nint)seenBits0, (nint)seenBits1 })
            if (buffer != 0) { Api.BufferDestroy((WgpuBuffer*)buffer); Api.BufferRelease((WgpuBuffer*)buffer); }
        geo = attrs = groupCounts = visible = visibleFar = colorBuffer = seenBits0 = seenBits1 = null;
    }

    private void ReleaseTargets()
    {
        foreach (var view in new[] { (nint)msaaView, (nint)resolveView, (nint)depthView, (nint)surfaceView, (nint)surfaceIdView }) if (view != 0) Api.TextureViewRelease((TextureView*)view);
        foreach (var texture in new[] { (nint)msaaColor, (nint)resolveColor, (nint)depth, (nint)surfaceColor, (nint)surfaceIds })
            if (texture != 0) { Api.TextureDestroy((Texture*)texture); Api.TextureRelease((Texture*)texture); }
        if (readback != null) { Api.BufferDestroy(readback); Api.BufferRelease(readback); }
        msaaView = resolveView = depthView = surfaceView = surfaceIdView = null; msaaColor = resolveColor = depth = surfaceColor = surfaceIds = null; readback = null;
        targetWidth = targetHeight = targetSamples = 0;
        if (aoGroup != null) { Api.BindGroupRelease(aoGroup); aoGroup = null; }   // it binds the depth target
        ReleaseHeadTargets();
        ReleaseSmoothTargets();
        ReleaseLayerColourTargets();
        if (surfaceGroup != null) { Api.BindGroupRelease(surfaceGroup); surfaceGroup = null; }   // depth and colour targets
        if (hizBuildGroup != null) { Api.BindGroupRelease(hizBuildGroup); hizBuildGroup = null; }
        ReleaseCullGroups();   // they bind the Hi-Z
        if (hizView != null) { Api.TextureViewRelease(hizView); hizView = null; }
        if (hizTexture != null) { Api.TextureDestroy(hizTexture); Api.TextureRelease(hizTexture); hizTexture = null; }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        // Rendering/readback and disposal share the owning render thread; all maps have completed. Every handle is optional here: the
        // same cleanup owns partially constructed renderers.
        ReleaseScene();
        ReleaseTargets();
        foreach (var pipeline in new[] { (nint)tubePipeline, (nint)segmentPipeline, (nint)optionPipeline,
            (nint)bedPipeline, (nint)bedDepthPipeline, (nint)bedShadowPipeline, (nint)tubeDepthPipeline,
            (nint)segmentDepthPipeline, (nint)segmentEqualPipeline, (nint)tubeShadowPipeline,
            (nint)segmentShadowPipeline, (nint)aoPipeline, (nint)surfacePipeline, (nint)overPipeline })
            if (pipeline != 0) Api.RenderPipelineRelease((RenderPipeline*)pipeline);
        foreach (var group in new[] { (nint)lightGroup, (nint)lightGroupShadowPass })
            if (group != 0) Api.BindGroupRelease((BindGroup*)group);
        foreach (var view in new[] { (nint)shadowView, (nint)dummyDepthView })
            if (view != 0) Api.TextureViewRelease((TextureView*)view);
        foreach (var texture in new[] { (nint)shadowTexture, (nint)dummyDepth })
            if (texture != 0) { Api.TextureDestroy((Texture*)texture); Api.TextureRelease((Texture*)texture); }
        DisposeHead();
        DisposeSmooth();
        DisposeLayerColour();
        DisposeEnvironment();
        if (compareSampler != null) Api.SamplerRelease(compareSampler);
        foreach (var pipeline in new[] { (nint)countPipeline, (nint)prefixPipeline, (nint)scatterPipeline, (nint)hizPipeline })
            if (pipeline != 0) Api.ComputePipelineRelease((ComputePipeline*)pipeline);
        foreach (var layout in new[] { (nint)cullPipelineLayout, (nint)drawPipelineLayout, (nint)hizPipelineLayout,
            (nint)aoPipelineLayout, (nint)surfacePipelineLayout })
            if (layout != 0) Api.PipelineLayoutRelease((PipelineLayout*)layout);
        foreach (var layout in new[] { (nint)cullLayout, (nint)drawLayout, (nint)lightLayout, (nint)hizLayout,
            (nint)aoLayout, (nint)surfaceLayout })
            if (layout != 0) Api.BindGroupLayoutRelease((BindGroupLayout*)layout);
        foreach (var shader in new[] { (nint)cullShader, (nint)tubeShader, (nint)segmentShader, (nint)optionShader,
            (nint)bedShader, (nint)hizShader, (nint)aoShader, (nint)surfaceShader })
            if (shader != 0) Api.ShaderModuleRelease((ShaderModule*)shader);
        foreach (var buffer in new[] { (nint)cullParams, (nint)cullParamsB, (nint)cullParamsShadow, (nint)frameUniform,
            (nint)tubeIndices, (nint)segmentIndices, (nint)indirect, (nint)shadowFrameUniform })
            if (buffer != 0) { Api.BufferDestroy((WgpuBuffer*)buffer); Api.BufferRelease((WgpuBuffer*)buffer); }
        // Buffer teardown may complete a pending map; release the delegate only afterwards.
        if (mapCallback.Handle != null) mapCallback.Dispose();
    }
}
