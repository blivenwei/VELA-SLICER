using System.Diagnostics;
using Vela.Contracts;
using Silk.NET.WebGPU;

namespace Vela.Rendering.WebGpu;

// The studio environment of the surface styles (PreviewEnvironment) on the GPU: two RGBA16F cube maps, made on the first
// surface frame (the CPU maps are generated once per process and shared).
public sealed unsafe partial class WebGpuPreviewRenderer
{
    private Texture* envSpecularTexture, envDiffuseTexture;
    private TextureView* envSpecularView, envDiffuseView;
    private Sampler* envSampler;

    /// <summary>Milliseconds the environment took on its first use in this renderer (CPU generation, if not cached, plus upload); 0 before.</summary>
    public double EnvironmentMs { get; private set; }

    private void EnsureEnvironment()
    {
        if (envSpecularView != null) return;
        var clock = Stopwatch.StartNew();
        var (specular, diffuse) = PreviewEnvironment.Maps;
        envSpecularTexture = CreateCube(PreviewEnvironment.SpecularSize, specular, out envSpecularView);
        envDiffuseTexture = CreateCube(PreviewEnvironment.DiffuseSize, [diffuse], out envDiffuseView);
        var descriptor = new SamplerDescriptor
        {
            AddressModeU = AddressMode.ClampToEdge, AddressModeV = AddressMode.ClampToEdge, AddressModeW = AddressMode.ClampToEdge,
            MagFilter = FilterMode.Linear, MinFilter = FilterMode.Linear, MipmapFilter = MipmapFilterMode.Linear, LodMinClamp = 0, LodMaxClamp = 32,
            MaxAnisotropy = 1
        };
        envSampler = Api.DeviceCreateSampler(gpu.Device, &descriptor);
        if (envSampler == null || gpu.Failure is not null) throw new WebGpuUnavailableException(ErrorCode.InternalError, "Environment sampler failed: " + gpu.Failure);
        EnvironmentMs = clock.Elapsed.TotalMilliseconds;
    }

    private Texture* CreateCube(int size, float[][] levels, out TextureView* view)
    {
        var descriptor = new TextureDescriptor
        {
            Usage = TextureUsage.TextureBinding | TextureUsage.CopyDst, Dimension = TextureDimension.Dimension2D,
            Size = new Extent3D((uint)size, (uint)size, 6), Format = TextureFormat.Rgba16float, MipLevelCount = (uint)levels.Length, SampleCount = 1
        };
        var texture = Api.DeviceCreateTexture(gpu.Device, &descriptor);
        if (texture == null) throw new WebGpuUnavailableException(ErrorCode.InternalError, "Environment texture allocation failed.");
        for (var level = 0; level < levels.Length; level++)
        {
            var edge = size >> level;
            var half = new Half[levels[level].Length];
            for (var i = 0; i < half.Length; i++) half[i] = (Half)levels[level][i];
            fixed (Half* data = half)
            {
                var destination = new ImageCopyTexture { Texture = texture, MipLevel = (uint)level, Origin = new Origin3D(0, 0, 0), Aspect = TextureAspect.All };
                var layout = new TextureDataLayout { Offset = 0, BytesPerRow = (uint)edge * 8, RowsPerImage = (uint)edge };
                var extent = new Extent3D((uint)edge, (uint)edge, 6);
                Api.QueueWriteTexture(gpu.Queue, &destination, data, (nuint)(half.Length * 2), &layout, &extent);
            }
        }
        var viewDescriptor = new TextureViewDescriptor
        {
            Format = TextureFormat.Rgba16float, Dimension = TextureViewDimension.DimensionCube, BaseMipLevel = 0, MipLevelCount = (uint)levels.Length,
            BaseArrayLayer = 0, ArrayLayerCount = 6, Aspect = TextureAspect.All
        };
        view = Api.TextureCreateView(texture, &viewDescriptor);
        return texture;
    }

    private void DisposeEnvironment()
    {
        foreach (var view in new[] { (nint)envSpecularView, (nint)envDiffuseView }) if (view != 0) Api.TextureViewRelease((TextureView*)view);
        foreach (var texture in new[] { (nint)envSpecularTexture, (nint)envDiffuseTexture })
            if (texture != 0) { Api.TextureDestroy((Texture*)texture); Api.TextureRelease((Texture*)texture); }
        if (envSampler != null) Api.SamplerRelease(envSampler);
        envSpecularView = envDiffuseView = null; envSpecularTexture = envDiffuseTexture = null; envSampler = null;
    }
}
