using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Avalonia.OpenGL;
using Vela.Contracts;

namespace Vela.Rendering;

public sealed class PreviewRenderException(ErrorCode errorCode, string message) : Exception(message)
{ public ErrorCode ErrorCode { get; } = errorCode; }

public sealed unsafe class NativePreviewRenderer : IDisposable
{
    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct LoadOptions
    {
        public uint Size, Version, SpiralVase, TimeMode;
        public byte* ToolRgb;
        public ulong ToolCount;
        public byte* ColorPrintRgb;
        public ulong ColorPrintCount, MaxInputBytes, MaxVertices;
    }
    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct Step { public ulong VertexIndexPlusOne; public uint GcodeId, LayerId; }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Create(out ulong handle);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int HandleCall(ulong handle);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint Resolver(nint state, byte* name);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Init(ulong handle, Resolver resolver, nint state, byte* version);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Load(ulong handle, byte* path, LoadOptions* options);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Draw(ulong handle, float* view, float* projection);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Set32(ulong handle, uint value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int SetVisible(ulong handle, uint id, uint visible);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int SetRange(ulong handle, ulong first, ulong last);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int CopySteps(ulong handle, ulong first, Step* buffer, nuint capacity, out nuint copied);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetJson(ulong handle, byte* buffer, nuint capacity, out nuint required);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetGlobalJson(byte* buffer, nuint capacity, out nuint required);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate nint GlGetString(uint name);

    private readonly nint module;
    private ulong handle;
    private readonly HandleCall destroy, shutdown, abandon;
    private readonly Init init;
    private readonly Load load;
    private readonly Draw draw;
    private readonly Set32 viewType, timeMode;
    private readonly SetVisible roleVisible, optionVisible;
    private readonly SetRange layers, steps;
    private readonly CopySteps copySteps;
    private readonly GetJson summary;
    private readonly GetGlobalJson lastError;
    private readonly object lifetimeGate = new();
    private bool initialized;
    private Resolver? resolverCallback;
    public bool UseGles { get; }
    public bool Initialized { get { lock (lifetimeGate) return initialized; } }
    public JsonElement Identity { get; }
    public JsonElement Summary { get; private set; }

    // Keeps the original managed binary signature: old callers resolve this overload but get a deterministic refusal before any file
    // IO / native load.
    public NativePreviewRenderer(bool useGles,string expectedSourceHead)
    {
        throw new PreviewRenderException(ErrorCode.ProtocolMismatch,"Manifest-bound renderer requires the verified Core manifest SHA.");
    }

    public NativePreviewRenderer(bool useGles,string expectedSourceHead,string? expectedCoreManifestSha256)
        : this(useGles,expectedSourceHead,expectedCoreManifestSha256,null) { }

    /// <param name="deploymentDirectory">The deployment the editor's Worker runs from; the renderer must come from the same one.
    /// Null: VELA_DEPLOYMENT_DIR or the program directory.</param>
    public NativePreviewRenderer(bool useGles,string expectedSourceHead,string? expectedCoreManifestSha256,string? deploymentDirectory)
    {
        UseGles = useGles;
        var library=ResolveLibrary(useGles,deploymentDirectory);
        var packageIdentity=RendererCompatibility.VerifyPackage(library);
        var selected=SdkDeploymentBinding.Read(Path.Combine(Path.GetDirectoryName(library)!,"orca-sdk"));
        if(!selected.IsSuccess)throw new PreviewRenderException(selected.ErrorCode,selected.Message!);
        if(selected.Value!.CoreNativeCommit!=expectedSourceHead || selected.Value.CoreManifestSha256!=expectedCoreManifestSha256)
            throw new PreviewRenderException(ErrorCode.ProtocolMismatch,"Actual engine Core identity differs from selected SDK.");
        // VerifyPackage retains the actual renderer DLL SHA; bind that same observation to the deployment tuple before loading.
        using(var rendererBytes=new FileStream(library,FileMode.Open,FileAccess.Read,FileShare.Read))
        {
            var digest=Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(rendererBytes));
            var binary=selected.Value.MatchBinaryDigest(Path.GetFileName(library),digest);
            if(!binary.IsSuccess)throw new PreviewRenderException(binary.ErrorCode,binary.Message!);
        }
        var compatibility=RendererCompatibility.ValidateSdk(packageIdentity,useGles,selected.Value);
        if(!compatibility.IsSuccess) throw new PreviewRenderException(compatibility.ErrorCode,compatibility.Message!);
        module = NativeLibrary.Load(library);
        try
        {
            var create = Export<Create>("orca_render_create");
            destroy = Export<HandleCall>("orca_render_destroy");
            shutdown = Export<HandleCall>("orca_render_shutdown_current_gl");
            abandon = Export<HandleCall>("orca_render_abandon_context");
            init = Export<Init>("orca_render_init_current_gl");
            load = Export<Load>("orca_render_load_preview");
            draw = Export<Draw>("orca_render_draw");
            viewType = Export<Set32>("orca_render_set_view_type");
            timeMode = Export<Set32>("orca_render_set_time_mode");
            roleVisible = Export<SetVisible>("orca_render_set_role_visible");
            optionVisible = Export<SetVisible>("orca_render_set_option_visible");
            layers = Export<SetRange>("orca_render_set_layer_range");
            steps = Export<SetRange>("orca_render_set_step_range");
            copySteps = Export<CopySteps>("orca_render_copy_steps");
            summary = Export<GetJson>("orca_render_get_summary_json");
            lastError = Export<GetGlobalJson>("orca_render_get_last_error_json");
            var identity = Export<GetGlobalJson>("orca_render_get_identity_json");
            Identity = ReadJson((byte* buffer, nuint capacity, out nuint required) => identity(buffer, capacity, out required));
            if(!JsonElement.DeepEquals(packageIdentity,Identity))
                throw new PreviewRenderException(ErrorCode.ProtocolMismatch,"Loaded renderer identity differs from package manifest.");
            Check(create(out handle));
        }
        catch { if (handle != 0) Export<HandleCall>("orca_render_destroy")(handle); NativeLibrary.Free(module); throw; }
    }

    public static string ResolveLibrary(bool gles) => ResolveLibrary(gles, null);

    public static string ResolveLibrary(bool gles, string? deploymentDirectory)
    {
        var name = Vela.Contracts.PlatformFileNames.NativeLibrary(gles ? "orca_render_gles" : "orca_render_gl");
        var deployment = deploymentDirectory is {Length:>0} explicitDeployment ? Path.GetFullPath(explicitDeployment)
            : Environment.GetEnvironmentVariable("VELA_DEPLOYMENT_DIR") is {Length:>0} configured ? Path.GetFullPath(configured) : AppContext.BaseDirectory;
        var packaged = Path.Combine(deployment, "native", name);
        if (File.Exists(packaged)) return packaged;
        var directory = new DirectoryInfo(deployment);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "VelaSlicer.sln"))) directory = directory.Parent;
        return directory is null ? packaged : Path.Combine(directory.FullName, "native", "rendering", "build", "Release", name);
    }

    private T Export<T>(string name) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(module, name));

    public void LoadPreview(string path, byte[] tools, byte[] colorPrints, bool spiralVase)
    {
        lock (lifetimeGate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            if (tools.Length is < 3 or > 768 || tools.Length % 3 != 0 || colorPrints.Length is < 3 or > 768 || colorPrints.Length % 3 != 0)
                throw new PreviewRenderException(ErrorCode.InvalidArgument, "Invalid explicit RGB palette.");
            fixed (byte* toolPtr = tools, colorPtr = colorPrints)
            {
                var options = new LoadOptions { Size = (uint)sizeof(LoadOptions), Version = 1, SpiralVase = spiralVase ? 1u : 0u,
                    ToolRgb = toolPtr, ToolCount = (ulong)tools.Length / 3, ColorPrintRgb = colorPtr, ColorPrintCount = (ulong)colorPrints.Length / 3,
                    MaxInputBytes = 256UL * 1024 * 1024, MaxVertices = 4_000_000 };
                var utf8 = Marshal.StringToCoTaskMemUTF8(path);
                try { Check(load(handle, (byte*)utf8, &options)); } finally { Marshal.FreeCoTaskMem(utf8); }
            }
            RefreshSummary();
        }
    }

    public void InitCurrentContext(GlInterface gl)
    {
        lock (lifetimeGate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            if (initialized) return;
            var getString = Marshal.GetDelegateForFunctionPointer<GlGetString>(gl.GetProcAddress("glGetString"));
            var version = getString(0x1F02);
            if (version == 0) throw new PreviewRenderException(ErrorCode.NativeUnavailable, "GL_VERSION is unavailable.");
            Resolver resolver = (_, name) =>
            {
                try { return gl.GetProcAddress(Marshal.PtrToStringUTF8((nint)name)!); }
                catch { return 0; } // Never unwind a managed exception into GLAD.
            };
            resolverCallback=resolver;
            Check(init(handle, resolverCallback, 0, (byte*)version));
            GC.KeepAlive(resolverCallback);
            initialized = true;
            RefreshSummary();
        }
    }

    public void DrawCurrentContext(Matrix4x4 view, Matrix4x4 projection)
    {
        lock (lifetimeGate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            if (!initialized) throw new PreviewRenderException(ErrorCode.NativeUnavailable, "Renderer context is not initialized.");
            // System.Numerics row-vector matrix memory is the column-vector transpose expected by GL.
            Check(draw(handle, (float*)&view, (float*)&projection));
        }
    }

    public void SetViewType(uint value) {
        lock (lifetimeGate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            Check(viewType(handle, value)); RefreshSummary();
        }
    }
    public void SetTimeMode(uint value) {
        lock (lifetimeGate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            Check(timeMode(handle, value)); RefreshSummary();
        }
    }
    public void SetRoleVisible(uint id, bool value) {
        lock (lifetimeGate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            Check(roleVisible(handle, id, value ? 1u : 0u)); RefreshSummary();
        }
    }
    public void SetOptionVisible(uint id, bool value) {
        lock (lifetimeGate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            Check(optionVisible(handle, id, value ? 1u : 0u)); RefreshSummary();
        }
    }
    public void SetLayerRange(ulong first, ulong last) {
        lock (lifetimeGate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            Check(layers(handle, first, last)); RefreshSummary();
        }
    }
    public void SetStepRange(ulong first, ulong last) {
        lock (lifetimeGate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            Check(steps(handle, first, last)); RefreshSummary();
        }
    }
    public Step[] ReadSteps(ulong first, int capacity = 65536)
    {
        lock (lifetimeGate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            if (capacity is < 1 or > 65536) throw new ArgumentOutOfRangeException(nameof(capacity));
            var buffer = new Step[capacity];
            fixed (Step* pointer = buffer)
            {
                Check(copySteps(handle, first, pointer, (nuint)capacity, out var count));
                if (count > (nuint)capacity) throw new PreviewRenderException(ErrorCode.ProtocolMismatch, "Invalid copied step count.");
                return buffer.AsSpan(0, (int)count).ToArray();
            }
        }
    }

    public void RefreshSummary() {
        lock (lifetimeGate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            Summary = ReadJson((byte* buffer, nuint capacity, out nuint required) => summary(handle, buffer, capacity, out required));
        }
    }
    private delegate int JsonQuery(byte* buffer, nuint capacity, out nuint required);
    private JsonElement ReadJson(JsonQuery query)
    {
        var result = query(null, 0, out var required);
        if (required is 0 or > 16 * 1024 * 1024) throw new PreviewRenderException(ErrorCode.ProtocolMismatch, "Invalid renderer JSON size.");
        if (result is not (0 or 9)) Check(result);
        var buffer = new byte[checked((int)required)];
        fixed (byte* pointer = buffer) Check(query(pointer, (nuint)buffer.Length, out var written));
        var end = Array.IndexOf(buffer, (byte)0);
        using var document = JsonDocument.Parse(buffer.AsMemory(0, end < 0 ? buffer.Length : end));
        return document.RootElement.Clone();
    }
    private void Check(int nativeCode)
    {
        if (nativeCode == 0) return;
        var error = nativeCode switch
        {
            1 or 2 => ErrorCode.InvalidArgument, 3=>ErrorCode.IoError, 4=>ErrorCode.ConfigurationInvalid,
            5=>ErrorCode.ImportFailed, 6=>ErrorCode.SliceFailed, 7=>ErrorCode.Cancelled, 8=>ErrorCode.Busy,
            11=>ErrorCode.Unsupported, _=>ErrorCode.InternalError
        };
        var message = error.ToString();
        try
        {
            if (lastError(null, 0, out var size) is 0 or 9 && size is > 0 and <= 65536)
            {
                var buffer = new byte[(int)size];
                fixed (byte* ptr = buffer) lastError(ptr, size, out _);
                var end = Array.IndexOf(buffer, (byte)0);
                using var doc = JsonDocument.Parse(buffer.AsMemory(0, end < 0 ? buffer.Length : end));
                message = doc.RootElement.GetProperty("message").GetString() ?? message;
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException) { }
        throw new PreviewRenderException(error, message);
    }

    public void ShutdownCurrentContext() {
        lock (lifetimeGate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            if (initialized) { Check(shutdown(handle)); initialized = false; resolverCallback=null; }
        }
    }
    public void AbandonContext() {
        lock (lifetimeGate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            if (initialized) { Check(abandon(handle)); initialized = false; resolverCallback=null; }
        }
    }
    public void Dispose()
    {
        lock (lifetimeGate)
        {
            if (handle == 0) return;
            if (initialized) throw new InvalidOperationException("ShutdownCurrentContext or AbandonContext is required before disposing GL resources.");
            Check(destroy(handle));
            handle = 0;
            NativeLibrary.Free(module);
        }
    }
}
