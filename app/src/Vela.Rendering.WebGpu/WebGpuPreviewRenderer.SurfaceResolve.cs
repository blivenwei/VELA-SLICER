using System.Runtime.InteropServices;
using Vela.Contracts;
using Silk.NET.WebGPU;

namespace Vela.Rendering.WebGpu;

// The surface styles' antialiasing (Shaders.SurfaceResolve): the surface pass, the markers and the ambient occlusion draw into litView,
// this pass writes the output from it.
public sealed unsafe partial class WebGpuPreviewRenderer
{
    private readonly ShaderModule* edgeShader;
    private readonly BindGroupLayout* edgeLayout;
    private readonly PipelineLayout* edgePipelineLayout;
    private RenderPipeline* edgePipeline;
    private Texture* litColor;
    private TextureView* litView;
    private BindGroup* edgeGroup;

    private BindGroupLayout* CreateEdgeLayout()
    {
        var entry = new BindGroupLayoutEntry
        {
            Binding = 0, Visibility = ShaderStage.Fragment,
            Texture = new TextureBindingLayout { SampleType = TextureSampleType.UnfilterableFloat, ViewDimension = TextureViewDimension.Dimension2D }
        };
        var descriptor = new BindGroupLayoutDescriptor { EntryCount = 1, Entries = &entry };
        return Api.DeviceCreateBindGroupLayout(gpu.Device, &descriptor);
    }

    private RenderPipeline* CreateEdgePipeline()
    {
        var vs = Marshal.StringToCoTaskMemUTF8("vs");
        var fs = Marshal.StringToCoTaskMemUTF8("fs");
        try
        {
            var target = new ColorTargetState { Format = TextureFormat.Bgra8Unorm, WriteMask = ColorWriteMask.All };
            var fragment = new FragmentState { Module = edgeShader, EntryPoint = (byte*)fs, TargetCount = 1, Targets = &target };
            var descriptor = new RenderPipelineDescriptor
            {
                Layout = edgePipelineLayout, Vertex = new VertexState { Module = edgeShader, EntryPoint = (byte*)vs },
                Primitive = new PrimitiveState { Topology = PrimitiveTopology.TriangleList, FrontFace = FrontFace.Ccw, CullMode = CullMode.None },
                Multisample = new MultisampleState { Count = 1, Mask = uint.MaxValue }, Fragment = &fragment
            };
            var pipeline = Api.DeviceCreateRenderPipeline(gpu.Device, &descriptor);
            if (pipeline == null || gpu.Failure is not null) throw new WebGpuUnavailableException(ErrorCode.InternalError, "Surface resolve pipeline failed: " + gpu.Failure);
            return pipeline;
        }
        finally { Marshal.FreeCoTaskMem(vs); Marshal.FreeCoTaskMem(fs); }
    }

    private void EncodeSurfaceResolve(CommandEncoder* encoder)
    {
        if (edgePipeline == null) edgePipeline = CreateEdgePipeline();
        if (edgeGroup == null)
        {
            var entry = new BindGroupEntry { Binding = 0, TextureView = litView };
            var groupDescriptor = new BindGroupDescriptor { Layout = edgeLayout, EntryCount = 1, Entries = &entry };
            edgeGroup = Api.DeviceCreateBindGroup(gpu.Device, &groupDescriptor);
            if (edgeGroup == null || gpu.Failure is not null) throw new WebGpuUnavailableException(ErrorCode.InternalError, "Surface resolve bind group failed: " + gpu.Failure);
        }
        var color = new RenderPassColorAttachment { View = resolveView, LoadOp = LoadOp.Clear, StoreOp = StoreOp.Store };
        var passDescriptor = new RenderPassDescriptor { ColorAttachmentCount = 1, ColorAttachments = &color };
        var pass = Api.CommandEncoderBeginRenderPass(encoder, &passDescriptor);
        Api.RenderPassEncoderSetPipeline(pass, edgePipeline);
        Api.RenderPassEncoderSetBindGroup(pass, 0, edgeGroup, 0, null);
        Api.RenderPassEncoderDraw(pass, 3, 1, 0, 0);
        Api.RenderPassEncoderEnd(pass);
        Api.RenderPassEncoderRelease(pass);
    }

    private void ReleaseEdgeTargets()
    {
        if (edgeGroup != null) { Api.BindGroupRelease(edgeGroup); edgeGroup = null; }
        if (litView != null) { Api.TextureViewRelease(litView); litView = null; }
        if (litColor != null) { Api.TextureDestroy(litColor); Api.TextureRelease(litColor); litColor = null; }
    }

    private void DisposeEdges()
    {
        if (edgePipeline != null) Api.RenderPipelineRelease(edgePipeline);
        if (edgePipelineLayout != null) Api.PipelineLayoutRelease(edgePipelineLayout);
        if (edgeLayout != null) Api.BindGroupLayoutRelease(edgeLayout);
        if (edgeShader != null) Api.ShaderModuleRelease(edgeShader);
    }
}
