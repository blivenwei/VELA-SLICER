using System.Runtime.InteropServices;
using Vela.Contracts;
using Silk.NET.WebGPU;

namespace Vela.Rendering.WebGpu;

// Depth with the layer steps filtered out (Shaders.DepthSmooth): three fullscreen passes after the main pass (the samples resolved
// to one depth, then along x and along y), read by the surface styles' normals and the ambient occlusion. RG32F: the smoothed depth and the pixel's surface id.
public sealed unsafe partial class WebGpuPreviewRenderer
{
    private readonly ShaderModule* smoothShader;
    private readonly BindGroupLayout* smoothLayout;
    private readonly PipelineLayout* smoothPipelineLayout;
    private RenderPipeline* smoothResolvePipeline, smoothHPipeline, smoothVPipeline;
    private Texture* smoothPartial, smoothDepth;
    private TextureView* smoothPartialView, smoothDepthView;
    private BindGroup* smoothHGroup, smoothVGroup;

    private BindGroupLayout* CreateSmoothLayout()
    {
        var entries = stackalloc BindGroupLayoutEntry[4];
        entries[0] = new BindGroupLayoutEntry { Binding = 0, Visibility = ShaderStage.Fragment, Buffer = new BufferBindingLayout { Type = BufferBindingType.Uniform } };
        entries[1] = new BindGroupLayoutEntry
        {
            Binding = 1, Visibility = ShaderStage.Fragment,
            Texture = new TextureBindingLayout { SampleType = TextureSampleType.Depth, ViewDimension = TextureViewDimension.Dimension2D, Multisampled = true }
        };
        entries[2] = new BindGroupLayoutEntry
        {
            Binding = 2, Visibility = ShaderStage.Fragment,
            Texture = new TextureBindingLayout { SampleType = TextureSampleType.UnfilterableFloat, ViewDimension = TextureViewDimension.Dimension2D }
        };
        entries[3] = new BindGroupLayoutEntry
        {
            Binding = 3, Visibility = ShaderStage.Fragment,
            Texture = new TextureBindingLayout { SampleType = TextureSampleType.Uint, ViewDimension = TextureViewDimension.Dimension2D, Multisampled = true }
        };
        var descriptor = new BindGroupLayoutDescriptor { EntryCount = 4, Entries = entries };
        return Api.DeviceCreateBindGroupLayout(gpu.Device, &descriptor);
    }

    private RenderPipeline* CreateSmoothPipeline(string entry)
    {
        var vs = Marshal.StringToCoTaskMemUTF8("vs");
        var fs = Marshal.StringToCoTaskMemUTF8(entry);
        try
        {
            var target = new ColorTargetState { Format = TextureFormat.RG32float, WriteMask = ColorWriteMask.All };
            var fragment = new FragmentState { Module = smoothShader, EntryPoint = (byte*)fs, TargetCount = 1, Targets = &target };
            var descriptor = new RenderPipelineDescriptor
            {
                Layout = smoothPipelineLayout, Vertex = new VertexState { Module = smoothShader, EntryPoint = (byte*)vs },
                Primitive = new PrimitiveState { Topology = PrimitiveTopology.TriangleList, FrontFace = FrontFace.Ccw, CullMode = CullMode.None },
                Multisample = new MultisampleState { Count = 1, Mask = uint.MaxValue }, Fragment = &fragment
            };
            var pipeline = Api.DeviceCreateRenderPipeline(gpu.Device, &descriptor);
            if (pipeline == null || gpu.Failure is not null) throw new WebGpuUnavailableException(ErrorCode.InternalError, "Depth smooth pipeline failed: " + gpu.Failure);
            return pipeline;
        }
        finally { Marshal.FreeCoTaskMem(vs); Marshal.FreeCoTaskMem(fs); }
    }

    private BindGroup* CreateSmoothGroup(TextureView* partial)
    {
        var entries = stackalloc BindGroupEntry[4];
        entries[0] = new BindGroupEntry { Binding = 0, Buffer = frameUniform, Offset = 0, Size = FrameBytes };
        entries[1] = new BindGroupEntry { Binding = 1, TextureView = depthView };
        entries[2] = new BindGroupEntry { Binding = 2, TextureView = partial };
        entries[3] = new BindGroupEntry { Binding = 3, TextureView = surfaceIdView };
        var descriptor = new BindGroupDescriptor { Layout = smoothLayout, EntryCount = 4, Entries = entries };
        var group = Api.DeviceCreateBindGroup(gpu.Device, &descriptor);
        if (group == null || gpu.Failure is not null) throw new WebGpuUnavailableException(ErrorCode.InternalError, "Depth smooth bind group failed: " + gpu.Failure);
        return group;
    }

    private void EncodeDepthSmooth(CommandEncoder* encoder)
    {
        if (smoothHPipeline == null)
        {
            smoothResolvePipeline = CreateSmoothPipeline("fs_resolve"); smoothHPipeline = CreateSmoothPipeline("fs_h"); smoothVPipeline = CreateSmoothPipeline("fs_v");
        }
        if (smoothHGroup == null) { smoothHGroup = CreateSmoothGroup(smoothDepthView); smoothVGroup = CreateSmoothGroup(smoothPartialView); }
        foreach (var (target, pipeline, group) in new[] { ((nint)smoothDepthView, (nint)smoothResolvePipeline, (nint)smoothVGroup), ((nint)smoothPartialView, (nint)smoothHPipeline, (nint)smoothHGroup),
                     ((nint)smoothDepthView, (nint)smoothVPipeline, (nint)smoothVGroup) })
        {
            var color = new RenderPassColorAttachment { View = (TextureView*)target, LoadOp = LoadOp.Clear, StoreOp = StoreOp.Store, ClearValue = new Color(1, 0, 0, 1) };
            var passDescriptor = new RenderPassDescriptor { ColorAttachmentCount = 1, ColorAttachments = &color };
            var pass = Api.CommandEncoderBeginRenderPass(encoder, &passDescriptor);
            Api.RenderPassEncoderSetPipeline(pass, (RenderPipeline*)pipeline);
            Api.RenderPassEncoderSetBindGroup(pass, 0, (BindGroup*)group, 0, null);
            Api.RenderPassEncoderSetBindGroup(pass, 1, lightGroup, 0, null);
            Api.RenderPassEncoderDraw(pass, 3, 1, 0, 0);
            Api.RenderPassEncoderEnd(pass);
            Api.RenderPassEncoderRelease(pass);
        }
    }

    private void ReleaseSmoothTargets()
    {
        if (smoothHGroup != null) { Api.BindGroupRelease(smoothHGroup); smoothHGroup = null; }
        if (smoothVGroup != null) { Api.BindGroupRelease(smoothVGroup); smoothVGroup = null; }
        foreach (var view in new[] { (nint)smoothPartialView, (nint)smoothDepthView }) if (view != 0) Api.TextureViewRelease((TextureView*)view);
        foreach (var texture in new[] { (nint)smoothPartial, (nint)smoothDepth })
            if (texture != 0) { Api.TextureDestroy((Texture*)texture); Api.TextureRelease((Texture*)texture); }
        smoothPartialView = smoothDepthView = null; smoothPartial = smoothDepth = null;
    }

    private void DisposeSmooth()
    {
        if (smoothResolvePipeline != null) Api.RenderPipelineRelease(smoothResolvePipeline);
        if (smoothHPipeline != null) Api.RenderPipelineRelease(smoothHPipeline);
        if (smoothVPipeline != null) Api.RenderPipelineRelease(smoothVPipeline);
        if (smoothPipelineLayout != null) Api.PipelineLayoutRelease(smoothPipelineLayout); if (smoothLayout != null) Api.BindGroupLayoutRelease(smoothLayout); if (smoothShader != null) Api.ShaderModuleRelease(smoothShader);
    }
}
