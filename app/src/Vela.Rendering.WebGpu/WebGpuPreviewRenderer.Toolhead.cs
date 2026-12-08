using System.Numerics;
using System.Runtime.InteropServices;
using Vela.Contracts;
using Vela.Rendering.WebGpu.PreviewModel;
using Silk.NET.WebGPU;
using WgpuBuffer = Silk.NET.WebGPU.Buffer;

namespace Vela.Rendering.WebGpu;

// The preview player inside the WebGPU frame, which covers the desktop's GL viewport:
// - the in-progress move: the enabled range ends at the running record's vertex, moved along its line to the head (xyz only, turn
//   angle 0 so the cut end gets the libvgcode end cap); the original vertex is written back when the tail moves on or is cleared.
// - the head model: a translucent tinted mesh drawn last, depth tested against the toolpaths. A depth-only pass comes first so
//   the colour pass shades only the nearest surface; otherwise far walls blend through near faces and cut along their diagonals.
// - the resume marker: flat unlit rings drawn last, over everything (no depth test).

/// <summary>One flat ring of the live print view's resume marker, lying at the marker's point, from radius <see cref="Inner"/>
/// to <see cref="Outer"/> mm (inner 0: a disc), unlit <see cref="Color"/> at <see cref="Alpha"/>.</summary>
public readonly record struct MarkerRing(float Inner, float Outer, Vector3 Color, float Alpha)
{
    public const int Segments = 48;
    public const int MaximumVertices = Segments * 6;

    public bool Valid => float.IsFinite(Inner) && float.IsFinite(Outer) && Inner >= 0 && Outer > Inner && float.IsFinite(Alpha) && Alpha > 0
        && float.IsFinite(Color.X) && float.IsFinite(Color.Y) && float.IsFinite(Color.Z);

    /// <summary>The ring's triangles, counter-clockwise seen from above (+Z), centred on the origin at z 0: one per segment for a
    /// disc, two otherwise.</summary>
    public Vector3[] Triangles()
    {
        var points = new List<Vector3>(MaximumVertices);
        for (var i = 0; i < Segments; i++)
        {
            float a0 = 2 * MathF.PI * i / Segments, a1 = 2 * MathF.PI * (i + 1) / Segments;
            Vector3 d0 = new(MathF.Cos(a0), MathF.Sin(a0), 0), d1 = new(MathF.Cos(a1), MathF.Sin(a1), 0);
            if (Inner <= 0) { points.Add(Vector3.Zero); points.Add(d0 * Outer); points.Add(d1 * Outer); continue; }
            points.Add(d0 * Inner); points.Add(d0 * Outer); points.Add(d1 * Outer);
            points.Add(d0 * Inner); points.Add(d1 * Outer); points.Add(d1 * Inner);
        }
        return points.ToArray();
    }
}

public sealed unsafe partial class WebGpuPreviewRenderer
{
    private const int HeadUniformBytes = 160;
    private float uploadTravelRadius = 0.1f, uploadWipeRadius = 0.1f;
    private int tailVertex = -1;
    private readonly Vector4[] tailGeo = new Vector4[2];
    private readonly uint[] tailAttrs = new uint[8];
    private Vector3? headNozzle;
    private Vector3 headColor;
    private float headAlpha;
    private float[]? headMesh;
    private ShaderModule* headShader, headOverShader;
    private BindGroupLayout* headLayout, headOverLayout;
    private PipelineLayout* headPipelineLayout, headOverPipelineLayout;
    private RenderPipeline* headPipeline, headDepthPipeline, headOverPipeline;
    private uint headPipelineSamples;
    private WgpuBuffer* headUniform, headVertices;
    private int headVertexCount;
    private BindGroup* headGroup, headOverGroup;

    public int TailVertex => tailVertex;
    private bool HeadVisible => headNozzle is not null && headMesh is { Length: > 0 } && headAlpha > 0;
    // The resume marker's rings, drawn last in the head's pass over everything (no depth test), unlit; one uniform per ring, their
    // triangles in one small vertex buffer written when the rings change
    public const int MaximumMarkerRings = 3;
    private Vector3? markerAt;
    private MarkerRing[] markerRings = [];
    private bool markerDirty;
    private readonly (int First, int Count)[] markerDraws = new (int, int)[MaximumMarkerRings];
    private readonly nint[] markerUniforms = new nint[MaximumMarkerRings], markerGroups = new nint[MaximumMarkerRings];
    private WgpuBuffer* markerVertices;
    private ShaderModule* markerShader;
    private RenderPipeline* markerPipeline;
    private uint markerPipelineSamples;
    private bool MarkerVisible => markerAt is not null && markerRings.Length > 0;
    // The live print view's nozzle dot, an opaque ball at the head's nozzle tip (shown only with the head), drawn first in the
    // head's pass with its own uniform; the mesh is 1 mm across, scaled by the uniform's offset.w
    private Vector3 dotColor;
    private float dotDiameter;
    private float[]? dotMesh;
    private WgpuBuffer* dotUniform, dotVertices;
    private BindGroup* dotGroup;
    private int dotVertexCount;
    private bool DotVisible => headNozzle is not null && dotDiameter > 0 && dotMesh is { Length: > 0 };
    private bool OverlayVisible => HeadVisible || MarkerVisible || DotVisible;
    // hidden lines (inclusive vertex ranges): their line-valid flag is cleared in the attributes
    private (int First, int Last)[] hiddenLines = [];

    /// <summary>The nozzle dot mesh, 1 mm across, centred on the origin (9 floats per vertex, colour replaced by the tint).</summary>
    public void SetNozzleDotMesh(float[] vertices)
    {
        dotMesh = vertices;
        if (dotVertices != null) { Api.BufferDestroy(dotVertices); Api.BufferRelease(dotVertices); dotVertices = null; }
        dotVertexCount = 0;
    }

    /// <summary>The nozzle dot at the head's nozzle tip in <paramref name="color"/>, <paramref name="diameter"/> mm across (0 or not
    /// finite: none). Shown only while the head is (<see cref="SetToolhead"/>).</summary>
    public void SetNozzleDot(Vector3 color, float diameter) { dotColor = color; dotDiameter = float.IsFinite(diameter) && diameter > 0 ? diameter : 0; }

    /// <summary>The resume marker centred on <paramref name="at"/> (null: hidden): <paramref name="rings"/> drawn in order (the first
    /// <see cref="MaximumMarkerRings"/> valid ones), over everything.</summary>
    public void SetMarker(Vector3? at, IReadOnlyList<MarkerRing> rings)
    {
        markerAt = at is { } p && float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z) ? p : null;
        var next = rings.Where(r => r.Valid).Take(MaximumMarkerRings).Select(r => r with { Alpha = Math.Min(r.Alpha, 1) }).ToArray();
        if (next.AsSpan().SequenceEqual(markerRings)) return;
        markerRings = next;
        markerDirty = true;
    }

    /// <summary>The lines of <paramref name="lines"/> (inclusive vertex ranges of <paramref name="v"/>, the path uploaded last) are
    /// not drawn: their attributes are written again with the line-valid flag cleared; lines hidden before and not now get their own
    /// attributes back. The in-progress move keeps its cut end.</summary>
    public void SetHidden(PathVertices v, IReadOnlyList<(int First, int Last)> lines)
    {
        if (attrs == null) { hiddenLines = []; return; }
        var next = lines.Where(r => r.Last >= r.First).Select(r => (Math.Max(0, r.First), Math.Min(Math.Min(v.Count, VertexCount) - 1, r.Last)))
            .Where(r => r.Item2 >= r.Item1).ToArray();
        var previous = hiddenLines;
        hiddenLines = next;
        foreach (var range in previous) WriteAttributes(v, range.First, range.Last);
        foreach (var range in next) WriteAttributes(v, range.Item1, range.Item2);
        if (tailVertex >= 0) { var angle = 0u; Api.QueueWriteBuffer(gpu.Queue, attrs, (ulong)tailVertex * 16 + 4, &angle, 4); }
    }

    private bool IsHiddenLine(int vertex)
    {
        foreach (var (first, last) in hiddenLines) if (vertex >= first && vertex <= last) return true;
        return false;
    }

    private void WriteAttributes(PathVertices v, int first, int last)
    {
        const int Chunk = 1 << 18;
        var geoData = new Vector4[Math.Min(last - first + 1, Chunk)];
        var attrData = new uint[geoData.Length * 4];
        for (var start = first; start <= last; start += Chunk)
        {
            var length = Math.Min(Chunk, last - start + 1);
            BuildVertices(v, start, length, geoData, attrData, uploadTravelRadius, uploadWipeRadius);
            for (var i = 0; i < length; i++) if (IsHiddenLine(start + i)) attrData[4 * i + 3] &= ~1u;
            fixed (uint* a = attrData) Api.QueueWriteBuffer(gpu.Queue, attrs, (ulong)start * 16, a, (nuint)(length * 16));
        }
    }

    /// <summary>Ends the in-progress move at vertex <paramref name="vertex"/> of <paramref name="v"/> (the path uploaded last), moved
    /// to <paramref name="fraction"/> of the line from the vertex before it. The caller ends the enabled range there.</summary>
    public void SetTail(PathVertices v, int vertex, float fraction)
    {
        if (geo == null || vertex < 1 || vertex >= VertexCount || vertex >= v.Count) { ClearTail(v); return; }
        if (tailVertex >= 0 && tailVertex != vertex) RestoreVertex(v, tailVertex);
        BuildVertices(v, vertex - 1, 2, tailGeo, tailAttrs, uploadTravelRadius, uploadWipeRadius);
        var p = Vector3.Lerp(new Vector3(tailGeo[0].X, tailGeo[0].Y, tailGeo[0].Z), new Vector3(tailGeo[1].X, tailGeo[1].Y, tailGeo[1].Z),
            Math.Clamp(fraction, 0, 1));
        Api.QueueWriteBuffer(gpu.Queue, geo, (ulong)vertex * 16, &p, 12);
        var angle = 0u;
        Api.QueueWriteBuffer(gpu.Queue, attrs, (ulong)vertex * 16 + 4, &angle, 4);
        tailVertex = vertex;
    }

    /// <summary>Removes the in-progress move: the moved vertex gets its own position and angle back.</summary>
    public void ClearTail(PathVertices? v)
    {
        if (tailVertex >= 0 && geo != null && v is not null && tailVertex < v.Count && tailVertex < VertexCount) RestoreVertex(v, tailVertex);
        tailVertex = -1;
    }

    private void RestoreVertex(PathVertices v, int vertex)
    {
        BuildVertices(v, vertex, 1, tailGeo, tailAttrs, uploadTravelRadius, uploadWipeRadius);
        if (IsHiddenLine(vertex)) tailAttrs[3] &= ~1u;   // a hidden line stays hidden
        fixed (Vector4* g = tailGeo) Api.QueueWriteBuffer(gpu.Queue, geo, (ulong)vertex * 16, g, 16);
        fixed (uint* a = tailAttrs) Api.QueueWriteBuffer(gpu.Queue, attrs, (ulong)vertex * 16, a, 16);
    }

    /// <summary>The head model relative to the nozzle tip (position, normal, colour: 9 floats per vertex; the colour is replaced by
    /// the tint).</summary>
    public void SetToolheadMesh(float[] vertices)
    {
        headMesh = vertices;
        if (headVertices != null) { Api.BufferDestroy(headVertices); Api.BufferRelease(headVertices); headVertices = null; }
        headVertexCount = 0;
    }

    public void SetToolhead(Vector3? nozzle, Vector3 color, float alpha) { headNozzle = nozzle; headColor = color; headAlpha = Math.Clamp(alpha, 0, 1); }

    private const string HeadWgsl = """
        struct Head { viewProj: mat4x4<f32>, view: mat4x4<f32>, offset: vec4<f32>, color: vec4<f32> };   // HeadUniformBytes; offset.w: scale
        @group(0) @binding(0) var<uniform> h: Head;
        const LTOP = vec3<f32>(-0.4574957, 0.4574957, 0.7624929);
        const LFRONT = vec3<f32>(0.6985074, 0.1397015, 0.6985074);
        struct VOut { @builtin(position) pos: vec4<f32>, @location(0) normal: vec3<f32>, @location(1) eye: vec3<f32> };
        @vertex
        fn vs(@location(0) p: vec3<f32>, @location(1) n: vec3<f32>) -> VOut {
          let world = p * h.offset.w + h.offset.xyz;
          var c = h.viewProj * vec4<f32>(world, 1.0);
          c.z = 0.5 * (c.z + c.w);   // GL clip depth -> WebGPU
          var out: VOut;
          out.pos = c;
          out.normal = (h.view * vec4<f32>(n, 0.0)).xyz;
          out.eye = (h.view * vec4<f32>(world, 1.0)).xyz;
          return out;
        }
        // the desktop scene shader's lighting (Lix gouraud): top and front light, ambient, a little specular
        @fragment
        fn fs(in: VOut, @builtin(front_facing) front: bool) -> @location(0) vec4<f32> {
          var n = normalize(in.normal);
          if (!front) { n = -n; }
          let diffuse = 0.3 + 0.48 * max(dot(n, LTOP), 0.0) + 0.18 * max(dot(n, LFRONT), 0.0);
          let specular = 0.075 * pow(max(dot(-normalize(in.eye), reflect(-LTOP, n)), 0.0), 20.0);
          let c = clamp(vec3<f32>(specular) + h.color.rgb * diffuse, vec3<f32>(0.0), vec3<f32>(1.0));
          return vec4<f32>(c * h.color.a, h.color.a);   // premultiplied
        }
        """;

    private const string HeadOverWgsl = """
        @group(0) @binding(0) var source: texture_2d<f32>;
        @vertex
        fn vs(@builtin(vertex_index) i: u32) -> @builtin(position) vec4<f32> {
          let uv = vec2<f32>(f32((i << 1u) & 2u), f32(i & 2u));
          return vec4<f32>(uv * 2.0 - 1.0, 0.0, 1.0);
        }
        @fragment
        fn fs(@builtin(position) p: vec4<f32>) -> @location(0) vec4<f32> { return textureLoad(source, vec2<i32>(p.xy), 0); }
        """;

    // the resume marker: flat, unlit, premultiplied; the head's uniform layout (offset.w: scale)
    private const string MarkerWgsl = """
        struct Head { viewProj: mat4x4<f32>, view: mat4x4<f32>, offset: vec4<f32>, color: vec4<f32> };
        @group(0) @binding(0) var<uniform> h: Head;
        @vertex
        fn vs(@location(0) p: vec3<f32>) -> @builtin(position) vec4<f32> {
          var c = h.viewProj * vec4<f32>(p * h.offset.w + h.offset.xyz, 1.0);
          c.z = 0.5 * (c.z + c.w);   // GL clip depth -> WebGPU
          return c;
        }
        @fragment
        fn fs() -> @location(0) vec4<f32> { return vec4<f32>(h.color.rgb * h.color.a, h.color.a); }
        """;

    private void EnsureHeadResources(uint samples)
    {
        if (headShader == null)
        {
            headShader = gpu.CreateShader(HeadWgsl, "toolhead");
            headOverShader = gpu.CreateShader(HeadOverWgsl, "toolhead over");
            var entry = new BindGroupLayoutEntry
            { Binding = 0, Visibility = ShaderStage.Vertex | ShaderStage.Fragment, Buffer = new BufferBindingLayout { Type = BufferBindingType.Uniform } };
            var layoutDescriptor = new BindGroupLayoutDescriptor { EntryCount = 1, Entries = &entry };
            headLayout = Api.DeviceCreateBindGroupLayout(gpu.Device, &layoutDescriptor);
            var overEntry = new BindGroupLayoutEntry
            {
                Binding = 0, Visibility = ShaderStage.Fragment,
                Texture = new TextureBindingLayout { SampleType = TextureSampleType.Float, ViewDimension = TextureViewDimension.Dimension2D }
            };
            var overDescriptor = new BindGroupLayoutDescriptor { EntryCount = 1, Entries = &overEntry };
            headOverLayout = Api.DeviceCreateBindGroupLayout(gpu.Device, &overDescriptor);
            headPipelineLayout = CreatePipelineLayout(headLayout);
            headOverPipelineLayout = CreatePipelineLayout(headOverLayout);
            headUniform = gpu.CreateBuffer(HeadUniformBytes, BufferUsage.Uniform | BufferUsage.CopyDst, "toolhead frame");
            headGroup = CreateGroup(headLayout, [((nint)headUniform, HeadUniformBytes)]);
            markerShader = gpu.CreateShader(MarkerWgsl, "resume marker");
            for (var i = 0; i < MaximumMarkerRings; i++)
            {
                markerUniforms[i] = (nint)gpu.CreateBuffer(HeadUniformBytes, BufferUsage.Uniform | BufferUsage.CopyDst, "resume marker ring");
                markerGroups[i] = (nint)CreateGroup(headLayout, [(markerUniforms[i], HeadUniformBytes)]);
            }
            markerVertices = gpu.CreateBuffer((ulong)(MaximumMarkerRings * MarkerRing.MaximumVertices * 12), BufferUsage.Vertex | BufferUsage.CopyDst, "resume marker rings");
            markerDirty = true;
            dotUniform = gpu.CreateBuffer(HeadUniformBytes, BufferUsage.Uniform | BufferUsage.CopyDst, "nozzle dot frame");
            dotGroup = CreateGroup(headLayout, [((nint)dotUniform, HeadUniformBytes)]);
            if (headLayout == null || headOverLayout == null || gpu.Failure is not null)
                throw new WebGpuUnavailableException(ErrorCode.InternalError, "Toolhead resources failed: " + gpu.Failure);
        }
        if (headVertices == null && headMesh is { Length: > 0 } mesh)
        {
            headVertices = gpu.CreateBuffer((ulong)mesh.Length * 4, BufferUsage.Vertex | BufferUsage.CopyDst, "toolhead mesh");
            fixed (float* p = mesh) Api.QueueWriteBuffer(gpu.Queue, headVertices, 0, p, (nuint)(mesh.Length * 4));
            headVertexCount = mesh.Length / 9;
        }
        if (dotVertices == null && dotMesh is { Length: > 0 } ball)
        {
            dotVertices = gpu.CreateBuffer((ulong)ball.Length * 4, BufferUsage.Vertex | BufferUsage.CopyDst, "nozzle dot mesh");
            fixed (float* p = ball) Api.QueueWriteBuffer(gpu.Queue, dotVertices, 0, p, (nuint)(ball.Length * 4));
            dotVertexCount = ball.Length / 9;
        }
        if (headPipeline == null || headPipelineSamples != samples)
        {
            if (headPipeline != null) Api.RenderPipelineRelease(headPipeline);
            if (headDepthPipeline != null) Api.RenderPipelineRelease(headDepthPipeline);
            headPipeline = CreateHeadPipeline(samples, depthOnly: false);
            headDepthPipeline = CreateHeadPipeline(samples, depthOnly: true);
            headPipelineSamples = samples;
        }
        if (markerPipeline == null || markerPipelineSamples != samples)
        {
            if (markerPipeline != null) Api.RenderPipelineRelease(markerPipeline);
            markerPipeline = CreateMarkerPipeline(samples);
            markerPipelineSamples = samples;
        }
        if (headOverPipeline == null) headOverPipeline = CreateHeadOverPipeline();
    }

    private static BlendState PremultipliedOver => new()
    {
        Color = new BlendComponent { Operation = BlendOperation.Add, SrcFactor = BlendFactor.One, DstFactor = BlendFactor.OneMinusSrcAlpha },
        Alpha = new BlendComponent { Operation = BlendOperation.Add, SrcFactor = BlendFactor.One, DstFactor = BlendFactor.OneMinusSrcAlpha }
    };

    /// <summary>The head's colour pipeline, or with <paramref name="depthOnly"/> its depth prepass (no colour, depth written); the
    /// colour pass then keeps only the fragments at that depth, the nearest surface.</summary>
    private RenderPipeline* CreateHeadPipeline(uint samples, bool depthOnly)
    {
        var vs = Marshal.StringToCoTaskMemUTF8("vs");
        var fs = Marshal.StringToCoTaskMemUTF8("fs");
        try
        {
            var blend = PremultipliedOver;
            var target = new ColorTargetState
            { Format = TextureFormat.Bgra8Unorm, WriteMask = depthOnly ? ColorWriteMask.None : ColorWriteMask.All, Blend = &blend };
            var fragment = new FragmentState { Module = headShader, EntryPoint = (byte*)fs, TargetCount = 1, Targets = &target };
            var attributes = stackalloc VertexAttribute[2];
            attributes[0] = new VertexAttribute { Format = VertexFormat.Float32x3, Offset = 0, ShaderLocation = 0 };
            attributes[1] = new VertexAttribute { Format = VertexFormat.Float32x3, Offset = 12, ShaderLocation = 1 };
            var layout = new VertexBufferLayout { ArrayStride = 36, StepMode = VertexStepMode.Vertex, AttributeCount = 2, Attributes = attributes };
            // translucent after the opaque toolpaths, depth tested against them: the prepass writes the head's nearest depth, the colour
            // pass draws what lies at it (the same vertex shader gives the same depth)
            var depthState = new DepthStencilState
            {
                Format = TextureFormat.Depth32float, DepthWriteEnabled = depthOnly,
                DepthCompare = depthOnly ? CompareFunction.Less : CompareFunction.LessEqual,
                StencilFront = new StencilFaceState(CompareFunction.Always, StencilOperation.Keep, StencilOperation.Keep, StencilOperation.Keep),
                StencilBack = new StencilFaceState(CompareFunction.Always, StencilOperation.Keep, StencilOperation.Keep, StencilOperation.Keep),
                StencilReadMask = 0, StencilWriteMask = 0
            };
            var descriptor = new RenderPipelineDescriptor
            {
                Layout = headPipelineLayout,
                Vertex = new VertexState { Module = headShader, EntryPoint = (byte*)vs, BufferCount = 1, Buffers = &layout },
                Primitive = new PrimitiveState { Topology = PrimitiveTopology.TriangleList, FrontFace = FrontFace.Ccw, CullMode = CullMode.None },
                DepthStencil = &depthState,
                Multisample = new MultisampleState { Count = samples, Mask = uint.MaxValue },
                Fragment = &fragment
            };
            var pipeline = Api.DeviceCreateRenderPipeline(gpu.Device, &descriptor);
            if (pipeline == null || gpu.Failure is not null) throw new WebGpuUnavailableException(ErrorCode.InternalError, "Toolhead pipeline failed: " + gpu.Failure);
            return pipeline;
        }
        finally { Marshal.FreeCoTaskMem(vs); Marshal.FreeCoTaskMem(fs); }
    }

    private RenderPipeline* CreateMarkerPipeline(uint samples)
    {
        var vs = Marshal.StringToCoTaskMemUTF8("vs");
        var fs = Marshal.StringToCoTaskMemUTF8("fs");
        try
        {
            var blend = PremultipliedOver;
            var target = new ColorTargetState { Format = TextureFormat.Bgra8Unorm, WriteMask = ColorWriteMask.All, Blend = &blend };
            var fragment = new FragmentState { Module = markerShader, EntryPoint = (byte*)fs, TargetCount = 1, Targets = &target };
            var attribute = new VertexAttribute { Format = VertexFormat.Float32x3, Offset = 0, ShaderLocation = 0 };
            var layout = new VertexBufferLayout { ArrayStride = 12, StepMode = VertexStepMode.Vertex, AttributeCount = 1, Attributes = &attribute };
            var depthState = new DepthStencilState
            {
                Format = TextureFormat.Depth32float, DepthWriteEnabled = false, DepthCompare = CompareFunction.Always,
                StencilFront = new StencilFaceState(CompareFunction.Always, StencilOperation.Keep, StencilOperation.Keep, StencilOperation.Keep),
                StencilBack = new StencilFaceState(CompareFunction.Always, StencilOperation.Keep, StencilOperation.Keep, StencilOperation.Keep),
                StencilReadMask = 0, StencilWriteMask = 0
            };
            var descriptor = new RenderPipelineDescriptor
            {
                Layout = headPipelineLayout,
                Vertex = new VertexState { Module = markerShader, EntryPoint = (byte*)vs, BufferCount = 1, Buffers = &layout },
                Primitive = new PrimitiveState { Topology = PrimitiveTopology.TriangleList, FrontFace = FrontFace.Ccw, CullMode = CullMode.None },
                DepthStencil = &depthState,
                Multisample = new MultisampleState { Count = samples, Mask = uint.MaxValue },
                Fragment = &fragment
            };
            var pipeline = Api.DeviceCreateRenderPipeline(gpu.Device, &descriptor);
            if (pipeline == null || gpu.Failure is not null) throw new WebGpuUnavailableException(ErrorCode.InternalError, "Resume marker pipeline failed: " + gpu.Failure);
            return pipeline;
        }
        finally { Marshal.FreeCoTaskMem(vs); Marshal.FreeCoTaskMem(fs); }
    }

    private void WriteMarkerRings()
    {
        var points = new List<Vector3>(MaximumMarkerRings * MarkerRing.MaximumVertices);
        for (var i = 0; i < markerRings.Length; i++)
        {
            var triangles = markerRings[i].Triangles();
            markerDraws[i] = (points.Count, triangles.Length);
            points.AddRange(triangles);
        }
        var data = points.ToArray();
        if (data.Length > 0) fixed (Vector3* p = data) Api.QueueWriteBuffer(gpu.Queue, markerVertices, 0, p, (nuint)(data.Length * 12));
        markerDirty = false;
    }

    private RenderPipeline* CreateHeadOverPipeline()
    {
        var vs = Marshal.StringToCoTaskMemUTF8("vs");
        var fs = Marshal.StringToCoTaskMemUTF8("fs");
        try
        {
            var blend = PremultipliedOver;
            var target = new ColorTargetState { Format = TextureFormat.Bgra8Unorm, WriteMask = ColorWriteMask.All, Blend = &blend };
            var fragment = new FragmentState { Module = headOverShader, EntryPoint = (byte*)fs, TargetCount = 1, Targets = &target };
            var descriptor = new RenderPipelineDescriptor
            {
                Layout = headOverPipelineLayout, Vertex = new VertexState { Module = headOverShader, EntryPoint = (byte*)vs },
                Primitive = new PrimitiveState { Topology = PrimitiveTopology.TriangleList, FrontFace = FrontFace.Ccw, CullMode = CullMode.None },
                Multisample = new MultisampleState { Count = 1, Mask = uint.MaxValue }, Fragment = &fragment
            };
            var pipeline = Api.DeviceCreateRenderPipeline(gpu.Device, &descriptor);
            if (pipeline == null || gpu.Failure is not null) throw new WebGpuUnavailableException(ErrorCode.InternalError, "Toolhead over pipeline failed: " + gpu.Failure);
            return pipeline;
        }
        finally { Marshal.FreeCoTaskMem(vs); Marshal.FreeCoTaskMem(fs); }
    }

    private void EncodeToolhead(CommandEncoder* encoder, Matrix4x4 viewProjection, Matrix4x4 view, uint samples)
    {
        EnsureHeadResources(samples);
        var head = HeadVisible && headVertexCount > 0 && headNozzle is not null;
        var disc = MarkerVisible && markerVertices != null;
        var dot = DotVisible && dotVertexCount > 0;
        if (!head && !disc && !dot) return;
        var uniform = stackalloc byte[HeadUniformBytes];
        new Span<byte>(uniform, HeadUniformBytes).Clear();
        *(Matrix4x4*)uniform = viewProjection;
        *(Matrix4x4*)(uniform + 64) = view;
        if (head)
        {
            *(Vector4*)(uniform + 128) = new Vector4(headNozzle!.Value, 1);
            *(Vector4*)(uniform + 144) = new Vector4(headColor, headAlpha);
            Api.QueueWriteBuffer(gpu.Queue, headUniform, 0, uniform, HeadUniformBytes);
        }
        if (dot)
        {
            *(Vector4*)(uniform + 128) = new Vector4(headNozzle!.Value, dotDiameter);
            *(Vector4*)(uniform + 144) = new Vector4(dotColor, 1);
            Api.QueueWriteBuffer(gpu.Queue, dotUniform, 0, uniform, HeadUniformBytes);
        }
        if (disc)
        {
            if (markerDirty) WriteMarkerRings();
            for (var i = 0; i < markerRings.Length; i++)
            {
                *(Vector4*)(uniform + 128) = new Vector4(markerAt!.Value, 1);
                *(Vector4*)(uniform + 144) = new Vector4(markerRings[i].Color, markerRings[i].Alpha);
                Api.QueueWriteBuffer(gpu.Queue, (WgpuBuffer*)markerUniforms[i], 0, uniform, HeadUniformBytes);
            }
        }
        var multisampled = samples > 1;
        var color = new RenderPassColorAttachment
        {
            View = multisampled ? msaaView : resolveView, ResolveTarget = multisampled ? surfaceView : null,
            LoadOp = multisampled ? LoadOp.Clear : LoadOp.Load, StoreOp = multisampled ? StoreOp.Discard : StoreOp.Store, ClearValue = new Color(0, 0, 0, 0)
        };
        var depthAttachment = new RenderPassDepthStencilAttachment
        {
            View = depthView, DepthLoadOp = LoadOp.Load, DepthStoreOp = StoreOp.Discard, StencilLoadOp = LoadOp.Undefined, StencilStoreOp = StoreOp.Undefined
        };
        var passDescriptor = new RenderPassDescriptor { ColorAttachmentCount = 1, ColorAttachments = &color, DepthStencilAttachment = &depthAttachment };
        var pass = Api.CommandEncoderBeginRenderPass(encoder, &passDescriptor);
        if (dot)
        {
            // first: opaque, its depth written by the prepass, so the translucent marker and head behind it are cut and the head in front tints it
            Api.RenderPassEncoderSetBindGroup(pass, 0, dotGroup, 0, null);
            Api.RenderPassEncoderSetVertexBuffer(pass, 0, dotVertices, 0, (ulong)dotVertexCount * 36);
            Api.RenderPassEncoderSetPipeline(pass, headDepthPipeline);
            Api.RenderPassEncoderDraw(pass, (uint)dotVertexCount, 1, 0, 0);
            Api.RenderPassEncoderSetPipeline(pass, headPipeline);
            Api.RenderPassEncoderDraw(pass, (uint)dotVertexCount, 1, 0, 0);
        }
        if (head)
        {
            Api.RenderPassEncoderSetBindGroup(pass, 0, headGroup, 0, null);
            Api.RenderPassEncoderSetVertexBuffer(pass, 0, headVertices, 0, (ulong)headVertexCount * 36);
            Api.RenderPassEncoderSetPipeline(pass, headDepthPipeline);
            Api.RenderPassEncoderDraw(pass, (uint)headVertexCount, 1, 0, 0);
            Api.RenderPassEncoderSetPipeline(pass, headPipeline);
            Api.RenderPassEncoderDraw(pass, (uint)headVertexCount, 1, 0, 0);
        }
        if (disc)
        {
            // last and over everything: the resume point must not hide behind toolpaths, parts or the head
            Api.RenderPassEncoderSetPipeline(pass, markerPipeline);
            Api.RenderPassEncoderSetVertexBuffer(pass, 0, markerVertices, 0, (ulong)(MaximumMarkerRings * MarkerRing.MaximumVertices * 12));
            for (var i = 0; i < markerRings.Length; i++)
            {
                Api.RenderPassEncoderSetBindGroup(pass, 0, (BindGroup*)markerGroups[i], 0, null);
                Api.RenderPassEncoderDraw(pass, (uint)markerDraws[i].Count, 1, (uint)markerDraws[i].First, 0);
            }
        }
        Api.RenderPassEncoderEnd(pass);
        Api.RenderPassEncoderRelease(pass);
        if (!multisampled) return;
        if (headOverGroup == null)
        {
            var entry = new BindGroupEntry { Binding = 0, TextureView = surfaceView };
            var descriptor = new BindGroupDescriptor { Layout = headOverLayout, EntryCount = 1, Entries = &entry };
            headOverGroup = Api.DeviceCreateBindGroup(gpu.Device, &descriptor);
            if (headOverGroup == null || gpu.Failure is not null) throw new WebGpuUnavailableException(ErrorCode.InternalError, "Toolhead over bind group failed: " + gpu.Failure);
        }
        var output = new RenderPassColorAttachment { View = resolveView, LoadOp = LoadOp.Load, StoreOp = StoreOp.Store };
        var overDescriptor = new RenderPassDescriptor { ColorAttachmentCount = 1, ColorAttachments = &output };
        var over = Api.CommandEncoderBeginRenderPass(encoder, &overDescriptor);
        Api.RenderPassEncoderSetPipeline(over, headOverPipeline);
        Api.RenderPassEncoderSetBindGroup(over, 0, headOverGroup, 0, null);
        Api.RenderPassEncoderDraw(over, 3, 1, 0, 0);
        Api.RenderPassEncoderEnd(over);
        Api.RenderPassEncoderRelease(over);
    }

    private void ReleaseHeadTargets()
    {
        if (headOverGroup != null) { Api.BindGroupRelease(headOverGroup); headOverGroup = null; }
    }

    private void DisposeHead()
    {
        ReleaseHeadTargets();
        if (headGroup != null) Api.BindGroupRelease(headGroup);
        foreach (var group in markerGroups) if (group != 0) Api.BindGroupRelease((BindGroup*)group);
        foreach (var buffer in markerUniforms) if (buffer != 0) { Api.BufferDestroy((WgpuBuffer*)buffer); Api.BufferRelease((WgpuBuffer*)buffer); }
        Array.Clear(markerGroups); Array.Clear(markerUniforms);
        if (dotGroup != null) Api.BindGroupRelease(dotGroup);
        foreach (var buffer in new[] { (nint)headUniform, (nint)headVertices, (nint)markerVertices, (nint)dotUniform, (nint)dotVertices })
            if (buffer != 0) { Api.BufferDestroy((WgpuBuffer*)buffer); Api.BufferRelease((WgpuBuffer*)buffer); }
        foreach (var pipeline in new[] { (nint)headPipeline, (nint)headDepthPipeline, (nint)headOverPipeline, (nint)markerPipeline }) if (pipeline != 0) Api.RenderPipelineRelease((RenderPipeline*)pipeline);
        foreach (var layout in new[] { (nint)headPipelineLayout, (nint)headOverPipelineLayout }) if (layout != 0) Api.PipelineLayoutRelease((PipelineLayout*)layout);
        foreach (var layout in new[] { (nint)headLayout, (nint)headOverLayout }) if (layout != 0) Api.BindGroupLayoutRelease((BindGroupLayout*)layout);
        foreach (var shader in new[] { (nint)headShader, (nint)headOverShader, (nint)markerShader }) if (shader != 0) Api.ShaderModuleRelease((ShaderModule*)shader);
        headGroup = dotGroup = null; headUniform = headVertices = markerVertices = dotUniform = dotVertices = null;
        headPipeline = headDepthPipeline = headOverPipeline = markerPipeline = null;
        headPipelineLayout = headOverPipelineLayout = null; headLayout = headOverLayout = null; headShader = headOverShader = markerShader = null;
    }
}
