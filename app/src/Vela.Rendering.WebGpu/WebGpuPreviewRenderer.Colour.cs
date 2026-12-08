using System.Runtime.InteropServices;
using Vela.Contracts;
using Vela.Rendering.WebGpu.PreviewModel;
using Silk.NET.WebGPU;

namespace Vela.Rendering.WebGpu;

// The layers style's layer-pitch colour filter (Shaders.LayerColour): the main pass resolves into the surface colour texture,
// this pass writes the output. Also the typical layer height both colour filters scale by.
public sealed unsafe partial class WebGpuPreviewRenderer
{
    private readonly ShaderModule* layerColourShader;
    private readonly BindGroupLayout* layerColourLayout;
    private readonly PipelineLayout* layerColourPipelineLayout;
    private RenderPipeline* layerColourPipeline;
    private BindGroup* layerColourGroup;
    private Sampler* layerColourSampler;

    public float LayerHeight { get; private set; }

    /// <summary>Median height of the extrusions (every k-th of at most ~200k samples), the pitch of the layer stack the colour
    /// filters work at; 0 without extrusions.</summary>
    public static float TypicalLayerHeight(PathVertices v)
    {
        var stride = Math.Max(1, v.Count / 200_000);
        var heights = new List<float>();
        for (var i = 0; i < v.Count; i += stride)
            if (v.Type[i] == PreviewMoveType.Extrude && v.Height[i] > 0 && float.IsFinite(v.Height[i])) heights.Add(v.Height[i]);
        if (heights.Count == 0) return 0;
        heights.Sort();
        return heights[heights.Count / 2];
    }

    private BindGroupLayout* CreateLayerColourLayout()
    {
        var entries = stackalloc BindGroupLayoutEntry[4];
        entries[0] = new BindGroupLayoutEntry { Binding = 0, Visibility = ShaderStage.Fragment, Buffer = new BufferBindingLayout { Type = BufferBindingType.Uniform } };
        entries[3] = new BindGroupLayoutEntry { Binding = 3, Visibility = ShaderStage.Fragment, Sampler = new SamplerBindingLayout { Type = SamplerBindingType.Filtering } };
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
        var descriptor = new BindGroupLayoutDescriptor { EntryCount = 4, Entries = entries };
        return Api.DeviceCreateBindGroupLayout(gpu.Device, &descriptor);
    }

    private void EncodeLayerColour(CommandEncoder* encoder)
    {
        if (layerColourPipeline == null)
        {
            var vs = Marshal.StringToCoTaskMemUTF8("vs");
            var fs = Marshal.StringToCoTaskMemUTF8("fs");
            try
            {
                var target = new ColorTargetState { Format = TextureFormat.Bgra8Unorm, WriteMask = ColorWriteMask.All };
                var fragment = new FragmentState { Module = layerColourShader, EntryPoint = (byte*)fs, TargetCount = 1, Targets = &target };
                var descriptor = new RenderPipelineDescriptor
                {
                    Layout = layerColourPipelineLayout, Vertex = new VertexState { Module = layerColourShader, EntryPoint = (byte*)vs },
                    Primitive = new PrimitiveState { Topology = PrimitiveTopology.TriangleList, FrontFace = FrontFace.Ccw, CullMode = CullMode.None },
                    Multisample = new MultisampleState { Count = 1, Mask = uint.MaxValue }, Fragment = &fragment
                };
                layerColourPipeline = Api.DeviceCreateRenderPipeline(gpu.Device, &descriptor);
                if (layerColourPipeline == null || gpu.Failure is not null) throw new WebGpuUnavailableException(ErrorCode.InternalError, "Layer colour pipeline failed: " + gpu.Failure);
            }
            finally { Marshal.FreeCoTaskMem(vs); Marshal.FreeCoTaskMem(fs); }
        }
        if (layerColourSampler == null)
        {
            var samplerDescriptor = new SamplerDescriptor
            {
                AddressModeU = AddressMode.ClampToEdge, AddressModeV = AddressMode.ClampToEdge, AddressModeW = AddressMode.ClampToEdge,
                MagFilter = FilterMode.Linear, MinFilter = FilterMode.Linear, MipmapFilter = MipmapFilterMode.Nearest, LodMinClamp = 0, LodMaxClamp = 1, MaxAnisotropy = 1
            };
            layerColourSampler = Api.DeviceCreateSampler(gpu.Device, &samplerDescriptor);
        }
        if (layerColourGroup == null)
        {
            var entries = stackalloc BindGroupEntry[4];
            entries[0] = new BindGroupEntry { Binding = 0, Buffer = frameUniform, Offset = 0, Size = FrameBytes };
            entries[1] = new BindGroupEntry { Binding = 1, TextureView = depthView };
            entries[2] = new BindGroupEntry { Binding = 2, TextureView = surfaceView };
            entries[3] = new BindGroupEntry { Binding = 3, Sampler = layerColourSampler };
            var descriptor = new BindGroupDescriptor { Layout = layerColourLayout, EntryCount = 4, Entries = entries };
            layerColourGroup = Api.DeviceCreateBindGroup(gpu.Device, &descriptor);
            if (layerColourGroup == null || gpu.Failure is not null) throw new WebGpuUnavailableException(ErrorCode.InternalError, "Layer colour bind group failed: " + gpu.Failure);
        }
        var color = new RenderPassColorAttachment { View = resolveView, LoadOp = LoadOp.Clear, StoreOp = StoreOp.Store };
        var passDescriptor = new RenderPassDescriptor { ColorAttachmentCount = 1, ColorAttachments = &color };
        var pass = Api.CommandEncoderBeginRenderPass(encoder, &passDescriptor);
        Api.RenderPassEncoderSetPipeline(pass, layerColourPipeline);
        Api.RenderPassEncoderSetBindGroup(pass, 0, layerColourGroup, 0, null);
        Api.RenderPassEncoderSetBindGroup(pass, 1, lightGroup, 0, null);
        Api.RenderPassEncoderDraw(pass, 3, 1, 0, 0);
        Api.RenderPassEncoderEnd(pass);
        Api.RenderPassEncoderRelease(pass);
    }

    private void ReleaseLayerColourTargets()
    {
        if (layerColourGroup != null) { Api.BindGroupRelease(layerColourGroup); layerColourGroup = null; }
    }

    private void DisposeLayerColour()
    {
        if (layerColourPipeline != null) Api.RenderPipelineRelease(layerColourPipeline);
        if (layerColourSampler != null) Api.SamplerRelease(layerColourSampler);
        if (layerColourPipelineLayout != null) Api.PipelineLayoutRelease(layerColourPipelineLayout); if (layerColourLayout != null) Api.BindGroupLayoutRelease(layerColourLayout); if (layerColourShader != null) Api.ShaderModuleRelease(layerColourShader);
    }
}
