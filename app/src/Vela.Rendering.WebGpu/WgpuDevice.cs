using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Vela.Contracts;
using Silk.NET.WebGPU;
using Silk.NET.WebGPU.Extensions.WGPU;
using WgpuBuffer = Silk.NET.WebGPU.Buffer;

namespace Vela.Rendering.WebGpu;

public sealed class WebGpuUnavailableException(ErrorCode errorCode, string message) : Exception(message)
{ public ErrorCode ErrorCode { get; } = errorCode; }

/// <summary>One WebGPU adapter + device (wgpu-native via Silk.NET). Creation is bounded by a hard timeout; uncaptured errors and
/// device loss are latched so the owner can stop submitting and fall back to the GLES viewport.</summary>
public sealed unsafe class WgpuDevice : IDisposable
{
    public WebGPU Api { get; }
    public Wgpu Native { get; }
    internal Instance* Instance { get; private set; }
    internal Adapter* Adapter { get; private set; }
    internal Device* Device { get; private set; }
    internal Queue* Queue { get; private set; }
    public Limits Limits { get; private set; }
    public bool TimestampQueries { get; private set; }
    public JsonObject Capabilities { get; } = new();
    private string? failure;
    /// <summary>First uncaptured error or device loss; once set, the device must not be used for rendering again.</summary>
    public string? Failure => Volatile.Read(ref failure);
    private readonly PfnErrorCallback errorCallback;
    private readonly PfnDeviceLostCallback lostCallback;
    private bool disposed;

    private WgpuDevice()
    {
        Api = WebGPU.GetApi();
        Native = new Wgpu(Api.Context);
        errorCallback = PfnErrorCallback.From((type, message, _) => Interlocked.CompareExchange(ref failure,
            "WebGPU " + type + ": " + Marshal.PtrToStringUTF8((nint)message), null));
        lostCallback = PfnDeviceLostCallback.From((reason, message, _) => Interlocked.CompareExchange(ref failure,
            "WebGPU device lost (" + reason + "): " + Marshal.PtrToStringUTF8((nint)message), null));
    }

    /// <summary>Creates the device on a helper thread and gives up after <paramref name="timeout"/> (a hung driver cannot block the
    /// UI). Throws <see cref="WebGpuUnavailableException"/>.</summary>
    public static WgpuDevice Create(TimeSpan timeout, ulong requiredStorageBindingBytes, PowerPreference power = PowerPreference.HighPerformance)
    {
        return CreateOwned(() =>
        {
            // Windows: D3D12 first; Vulkan (or Metal elsewhere) only when D3D12 offers no adapter.
            WebGpuUnavailableException? dx12Failure = null;
            if (OperatingSystem.IsWindows())
            {
                var dx12 = new WgpuDevice();
                try { dx12.Initialize(requiredStorageBindingBytes, InstanceBackend.DX12, power); return dx12; }
                catch (WebGpuUnavailableException ex) { dx12.Dispose(); dx12Failure = ex; }
                catch { dx12.Dispose(); throw; }
            }
            var device = new WgpuDevice();
            try { device.Initialize(requiredStorageBindingBytes, InstanceBackend.Primary, power); }
            catch { device.Dispose(); throw; }
            if (dx12Failure is not null) device.Capabilities["dx12Refused"] = dx12Failure.Message;
            return device;
        }, timeout);
    }

    internal static T CreateOwned<T>(Func<T> initialize, TimeSpan timeout) where T : class, IDisposable
    {
        var task = Task.Run(initialize);
        var transferred = false;
        try
        {
            if (!task.Wait(timeout)) throw new WebGpuUnavailableException(ErrorCode.NativeUnavailable, "WebGPU device creation timed out after " + timeout.TotalSeconds + " s.");
            var result = task.Result;
            transferred = true;
            return result;
        }
        catch (AggregateException ex) when (ex.InnerException is WebGpuUnavailableException inner) { throw inner; }
        catch (AggregateException ex) when (ex.InnerException is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        { throw new WebGpuUnavailableException(ErrorCode.NativeUnavailable, ex.InnerException!.Message); }
        finally
        {
            if (!transferred)
                _ = task.ContinueWith(creation =>
                {
                    // Never inline disposal on the timed-out caller, including a completion race. A late failure is observed here; a late success
                    // still has exactly one owner.
                    try
                    {
                        if (creation.IsCompletedSuccessfully) creation.Result.Dispose();
                        else _ = creation.Exception;
                    }
                    catch (Exception error) { System.Diagnostics.Trace.TraceWarning("WebGPU late device release failed: {0}", error); }
                }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
    }

    private void Initialize(ulong requiredStorageBindingBytes, InstanceBackend backends, PowerPreference power)
    {
        var extras = new InstanceExtras { Chain = new ChainedStruct { SType = (SType)NativeSType.STypeInstanceExtras }, Backends = backends };
        var instanceDescriptor = new InstanceDescriptor { NextInChain = (ChainedStruct*)&extras };
        Instance = Api.CreateInstance(&instanceDescriptor);
        if (Instance == null) throw new WebGpuUnavailableException(ErrorCode.NativeUnavailable, "wgpuCreateInstance failed.");
        var options = new RequestAdapterOptions { PowerPreference = power };
        Adapter* adapter = null; string? adapterMessage = null;
        using var adapterCallback = PfnRequestAdapterCallback.From((status, result, message, _) =>
        {
            if (status == RequestAdapterStatus.Success) adapter = result;
            else adapterMessage = status + ": " + Marshal.PtrToStringUTF8((nint)message);
        });
        // The pinned wgpu-native ABI invokes request callbacks synchronously. Keep the thunk alive through the native call, never free
        // it from inside the callback.
        Api.InstanceRequestAdapter(Instance, &options, adapterCallback, null);
        if (adapter == null) throw new WebGpuUnavailableException(ErrorCode.Unsupported, "No WebGPU adapter: " + (adapterMessage ?? "callback not invoked"));
        Adapter = adapter;

        AdapterProperties properties = default;
        Api.AdapterGetProperties(Adapter, &properties);
        SupportedLimits supported = default;
        Api.AdapterGetLimits(Adapter, &supported);
        Capabilities["adapter"] = Marshal.PtrToStringUTF8((nint)properties.Name);
        Capabilities["driver"] = Marshal.PtrToStringUTF8((nint)properties.DriverDescription);
        Capabilities["vendorId"] = properties.VendorID;
        Capabilities["adapterType"] = properties.AdapterType.ToString();
        Capabilities["backend"] = properties.BackendType.ToString();
        Capabilities["wgpuVersion"] = "0x" + Native.GetVersion().ToString("X8");
        Capabilities["maxStorageBufferBindingSize"] = supported.Limits.MaxStorageBufferBindingSize;
        Capabilities["maxBufferSize"] = supported.Limits.MaxBufferSize;
        Capabilities["maxComputeWorkgroupsPerDimension"] = supported.Limits.MaxComputeWorkgroupsPerDimension;
        Capabilities["maxTextureDimension2D"] = supported.Limits.MaxTextureDimension2D;
        TimestampQueries = Api.AdapterHasFeature(Adapter, FeatureName.TimestampQuery);
        Capabilities["timestampQuery"] = TimestampQueries;
        if (supported.Limits.MaxStorageBufferBindingSize < requiredStorageBindingBytes)
            throw new WebGpuUnavailableException(ErrorCode.Unsupported, $"Adapter storage binding limit {supported.Limits.MaxStorageBufferBindingSize} < required {requiredStorageBindingBytes}.");

        // Request the adapter's own limits for the large buffers; everything else stays at the defaults.
        var limits = new RequiredLimits { Limits = DefaultLimits() };
        limits.Limits.MaxStorageBufferBindingSize = supported.Limits.MaxStorageBufferBindingSize;
        limits.Limits.MaxBufferSize = supported.Limits.MaxBufferSize;
        var features = stackalloc FeatureName[1];
        features[0] = FeatureName.TimestampQuery;
        var deviceDescriptor = new DeviceDescriptor
        {
            RequiredLimits = &limits, RequiredFeatureCount = TimestampQueries ? 1u : 0u, RequiredFeatures = features,
            DeviceLostCallback = lostCallback
        };
        Device* device = null; string? deviceMessage = null;
        using var deviceCallback = PfnRequestDeviceCallback.From((status, result, message, _) =>
        {
            if (status == RequestDeviceStatus.Success) device = result;
            else deviceMessage = status + ": " + Marshal.PtrToStringUTF8((nint)message);
        });
        Api.AdapterRequestDevice(Adapter, &deviceDescriptor, deviceCallback, null);
        if (device == null) throw new WebGpuUnavailableException(ErrorCode.Unsupported, "WebGPU device request failed: " + (deviceMessage ?? "callback not invoked"));
        Device = device;
        Api.DeviceSetUncapturedErrorCallback(Device, errorCallback, null);
        Queue = Api.DeviceGetQueue(Device);
        SupportedLimits granted = default;
        Api.DeviceGetLimits(Device, &granted);
        Limits = granted.Limits;
    }

    /// <summary>The WebGPU specification defaults (wgpu rejects zero for fields a RequiredLimits leaves unset).</summary>
    private static Limits DefaultLimits() => new()
    {
        MaxTextureDimension1D = 8192, MaxTextureDimension2D = 8192, MaxTextureDimension3D = 2048, MaxTextureArrayLayers = 256,
        MaxBindGroups = 4, MaxBindGroupsPlusVertexBuffers = 24, MaxBindingsPerBindGroup = 1000,
        MaxDynamicUniformBuffersPerPipelineLayout = 8, MaxDynamicStorageBuffersPerPipelineLayout = 4,
        MaxSampledTexturesPerShaderStage = 16, MaxSamplersPerShaderStage = 16, MaxStorageBuffersPerShaderStage = 8,
        MaxStorageTexturesPerShaderStage = 4, MaxUniformBuffersPerShaderStage = 12, MaxUniformBufferBindingSize = 65536,
        MaxStorageBufferBindingSize = 134217728, MinUniformBufferOffsetAlignment = 256, MinStorageBufferOffsetAlignment = 256,
        MaxVertexBuffers = 8, MaxBufferSize = 268435456, MaxVertexAttributes = 16, MaxVertexBufferArrayStride = 2048,
        MaxInterStageShaderComponents = 60, MaxInterStageShaderVariables = 16, MaxColorAttachments = 8,
        MaxColorAttachmentBytesPerSample = 32, MaxComputeWorkgroupStorageSize = 16384, MaxComputeInvocationsPerWorkgroup = 256,
        MaxComputeWorkgroupSizeX = 256, MaxComputeWorkgroupSizeY = 256, MaxComputeWorkgroupSizeZ = 64,
        MaxComputeWorkgroupsPerDimension = 65535
    };

    public void WaitIdle() => Native.DevicePoll(Device, true, (WrappedSubmissionIndex*)null);
    public void Poll() => Native.DevicePoll(Device, false, (WrappedSubmissionIndex*)null);

    internal WgpuBuffer* CreateBuffer(ulong size, BufferUsage usage, string label)
    {
        var name = Marshal.StringToCoTaskMemUTF8(label);
        try
        {
            var descriptor = new BufferDescriptor { Label = (byte*)name, Size = (size + 3) & ~3UL, Usage = usage };
            var buffer = Api.DeviceCreateBuffer(Device, &descriptor);
            if (buffer == null) throw new WebGpuUnavailableException(ErrorCode.InternalError, "Buffer allocation failed: " + label);
            return buffer;
        }
        finally { Marshal.FreeCoTaskMem(name); }
    }

    internal ShaderModule* CreateShader(string wgsl, string label)
    {
        var code = Marshal.StringToCoTaskMemUTF8(wgsl);
        var name = Marshal.StringToCoTaskMemUTF8(label);
        try
        {
            var source = new ShaderModuleWGSLDescriptor { Chain = new ChainedStruct { SType = SType.ShaderModuleWgslDescriptor }, Code = (byte*)code };
            var descriptor = new ShaderModuleDescriptor { NextInChain = (ChainedStruct*)&source, Label = (byte*)name };
            var module = Api.DeviceCreateShaderModule(Device, &descriptor);
            if (module == null || Failure is not null)
            {
                if (module != null) Api.ShaderModuleRelease(module);
                throw new WebGpuUnavailableException(ErrorCode.InternalError, "Shader module failed: " + label + " " + Failure);
            }
            return module;
        }
        finally { Marshal.FreeCoTaskMem(code); Marshal.FreeCoTaskMem(name); }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        // The render owner releases all child resources first. DeviceRelease may poll pending work and invoke lost/error callbacks, so
        // their thunks outlive it.
        if (Queue != null) { Api.QueueRelease(Queue); Queue = null; }
        if (Device != null) { Api.DeviceRelease(Device); Device = null; }
        errorCallback.Dispose(); lostCallback.Dispose();
        if (Adapter != null) { Api.AdapterRelease(Adapter); Adapter = null; }
        if (Instance != null) { Api.InstanceRelease(Instance); Instance = null; }
    }
}
