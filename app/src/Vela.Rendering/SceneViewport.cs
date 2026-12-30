using System.Numerics;
using Avalonia;
using Avalonia.Input;
using Avalonia.OpenGL;
using Avalonia.OpenGL.Controls;
using Vela.Contracts;

namespace Vela.Rendering;

/// <summary>GPU viewport for real native mesh snapshots. Source gizmos, selection and preview are tracked separately.</summary>
public sealed partial class SceneViewport : OpenGlControlBase, Avalonia.Rendering.ICustomHitTest
{
    private IReadOnlyList<RenderMesh> scene = Array.Empty<RenderMesh>();
    private bool dirty = true;
    private int vertexCount; private long vertexBytes;   // of the uploaded SceneGeometry (the CPU copy is dropped after the upload)
    private int program, vertexBuffer, vertexArray, depthBuffer;
    private string shaderPrefix = "#version 150\n";
    private int depthWidth, depthHeight, matrixLocation, viewLocation;
    public SharedCameraState Camera { get; } = new();
    internal const double OrbitRadiansPerPixel = Math.PI * .8 / 180;   // TRACKBALLSIZE 0.8
    /// <summary>Orbit speed per DIP of drag (Bambu low / medium / high 0.2 / 0.4 / 0.8 degrees); the app sets the stored level.</summary>
    public double OrbitRadiansPerDip { get; set; } = OrbitRadiansPerPixel;
    /// <summary>The wheel zooms towards the point under the cursor; off: towards the view centre.</summary>
    public bool ZoomToMouse { get; set; }
    /// <summary>The wheel zooms the other way.</summary>
    public bool ReverseWheelZoom { get; set; }
    private CameraBounds? modelBounds,bedBounds;
    private float printableHeight;
    private bool fitBedNeeded, fitPlateNeeded;
    // The last automatic fit (viewport pixel size and margin): until the user moves the camera, a resized viewport
    // (e.g. the window maximised after loading) is fitted again so the plate keeps its share of the view.
    private (int Width, int Height, double Margin)? autoFit;
    public bool FollowsAutomaticFraming => autoFit is not null || fitBedNeeded || fitPlateNeeded;
    private Point lastPointer;
    private bool rotating, panning;
    public event Action<string>? RenderError;
    /// <summary>Renderer facts for the application log, each kind once per viewport. Rendering failures go through <see
    /// cref="RenderError"/>.</summary>
    public event Action<string>? Diagnostic;
    /// <summary>Viewport self-check only (VELA_VIEWPORT_SELF_CHECK_BLANK): clear the frame without drawing, so the
    /// real-desktop render check can prove it fails on an empty viewport.</summary>
    public bool SelfCheckBlank { get; set; }
    private readonly HashSet<string> diagnosed = [];
    private void DiagnoseOnce(string kind, Func<string> message)
    {
        lock (diagnosed) if (!diagnosed.Add(kind)) return;
        try { Diagnostic?.Invoke(message()); } catch (Exception ex) { Diagnostic?.Invoke(kind + ": diagnostic failed: " + ex.Message); }
    }
    /// <summary>RGBA of one framebuffer pixel (GL origin bottom-left), read back after drawing: tells a renderer that
    /// draws nothing from a capture that cannot see GL content.</summary>
    private unsafe string ReadPixel(int x, int y)
    {
        if (glReadPixels == null) return "unavailable";
        uint rgba = 0;
        glReadPixels(x, y, 1, 1, 0x1908, 0x1401, &rgba);
        return "(" + x + "," + y + ")=#" + (rgba & 255).ToString("X2") + ((rgba >> 8) & 255).ToString("X2") + ((rgba >> 16) & 255).ToString("X2") + ((rgba >> 24) & 255).ToString("X2");
    }
    private static string GlError(GlInterface gl) { var error = gl.GetError(); return error == 0 ? "GL_NO_ERROR" : "0x" + error.ToString("X4"); }

    private bool showToolpaths;
    public bool ShowToolpaths
    {
        get => showToolpaths;
        set { showToolpaths = value; if (toolpathPresenter is not null) toolpathPresenter.Visible = value; RequestNextFrameRendering(); }
    }

    private IToolpathPresenter? toolpathPresenter;
    /// <summary>Optional toolpath renderer over this viewport (experimental WebGPU preview); see <see cref="IToolpathPresenter"/>.</summary>
    public IToolpathPresenter? ToolpathPresenter
    {
        get => toolpathPresenter;
        set
        {
            if (toolpathPresenter is not null)
            {
                toolpathPresenter.FrameChanged -= RequestNextFrameRendering;
                toolpathPresenter.SummaryChanged -= OnPresenterSummary;
                toolpathPresenter.Unavailable -= OnPresenterUnavailable;
            }
            toolpathPresenter = value;
            if (value is not null)
            {
                value.FrameChanged += RequestNextFrameRendering;
                value.SummaryChanged += OnPresenterSummary;
                value.Unavailable += OnPresenterUnavailable;
                value.Visible = showToolpaths;
            }
            RequestNextFrameRendering();
        }
    }
    private bool presenterOwnsPreview;
    /// <summary>Slider/legend commands in the order made, replayed on the native preview after a presenter failure: a step
    /// range indexes the steps of the enabled range of its time, so it must meet the same role/option state again.</summary>
    private readonly List<(string Key, Action Replay)> previewReplay = [];

    private void OnPresenterSummary(System.Text.Json.JsonElement summary)
    {
        lock (previewGate)
        {
            if (!presenterOwnsPreview || previewState is not { } state || previewRequest is not { } current) return;
            if (summary.GetProperty("previewGeneration").GetUInt64() != current.Generation) return;
            if (System.Text.Json.JsonElement.DeepEquals(state.Summary, summary)) return;
            Volatile.Write(ref previewState, state with { Summary = summary });
        }
        PreviewChanged?.Invoke(summary);
    }

    private void OnPresenterUnavailable(string reason)
    {
        PreviewRenderRequest? request;
        lock (previewGate)
        {
            if (!presenterOwnsPreview) return;
            presenterOwnsPreview = false;
            nativeFallbackLoading = true;   // slider/legend commands keep being recorded until the native preview has them
            request = previewRequest;
        }
        Diagnostic?.Invoke("toolpath presenter unavailable (" + reason + "): loading the native preview");
        if (request is not null) _ = FallBackToNativeAsync(request);
    }
    private bool nativeFallbackLoading;

    /// <summary>Loads the native preview without publishing its unfiltered summary (the overlay keeps its sliders), then replays the
    /// latest commands, including those made while it loaded.</summary>
    private async Task FallBackToNativeAsync(PreviewRenderRequest request)
    {
        var result = await LoadPreviewCoreAsync(request, publish: false, CancellationToken.None);
        Action[] replay;
        lock (previewGate)
        {
            replay = previewReplay.Select(x => x.Replay).ToArray();
            previewReplay.Clear();
            nativeFallbackLoading = false;
        }
        if (!result.IsSuccess) { RenderError?.Invoke("native preview after the presenter failure: " + result.ErrorCode + " " + result.Message); return; }
        foreach (var action in replay) action();
        RequestNextFrameRendering();
        Diagnostic?.Invoke("native preview replayed " + replay.Length + " slider/legend commands");
    }


    private readonly object previewGate = new();
    private readonly PreviewSuspensionGate previewSuspension = new();
    private NativePreviewRenderer? activePreview, pendingPreview;
    private PreviewRenderRequest? previewRequest;
    private long previewLoadSequence;
    private readonly HashSet<TaskCompletionSource> previewLoads = [];
    private readonly LatestCommandBuffer<(Guid Job, long Revision, Action<NativePreviewRenderer> Apply)> previewCommands = new();
    private bool clearPreviewRequested;
    private bool? previewGles;
    private sealed record PreviewState(Guid Job, long Revision, System.Text.Json.JsonElement Summary, Vector3 Origin);
    private PreviewState? previewState;
    public System.Text.Json.JsonElement? PreviewSummary => Volatile.Read(ref previewState)?.Summary;
    public Vector3 PreviewOrigin => Volatile.Read(ref previewState)?.Origin ?? Vector3.Zero;
    public bool PreviewUsesGles => previewGles ?? OperatingSystem.IsWindows();
    public event Action<System.Text.Json.JsonElement>? PreviewChanged;
    public event Action? PreviewProfileChanged;

    public Task<KernelResult> LoadPreviewAsync(PreviewRenderRequest request, CancellationToken cancellationToken = default) =>
        LoadPreviewCoreAsync(request, publish: true, cancellationToken);

    private async Task<KernelResult> LoadPreviewCoreAsync(PreviewRenderRequest request, bool publish, CancellationToken cancellationToken)
    {
        var source = request with { ToolRgb = request.ToolRgb.ToArray(), ColorPrintRgb = request.ColorPrintRgb.ToArray() };
        long sequence;
        bool gles;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (previewGate)
        {
            sequence = ++previewLoadSequence;
            previewRequest = source;
            gles = PreviewUsesGles;
            previewLoads.Add(completion);
        }
        NativePreviewRenderer? loaded = null;
        try
        {
            if (toolpathPresenter is { Available: true } presenter)
            {
                try
                {
                    var owned = await presenter.LoadAsync(source, cancellationToken);
                    if (owned.GetProperty("previewGeneration").GetUInt64() != source.Generation)
                        return new(ErrorCode.ProtocolMismatch, "Presenter preview generation mismatch.");
                    lock (previewGate)
                    {
                        if (sequence != previewLoadSequence) return new(ErrorCode.Cancelled);
                        pendingPreview?.Dispose(); pendingPreview = null;
                        clearPreviewRequested = activePreview is not null;   // a native preview is released in the next GL frame
                        previewCommands.Clear();
                        previewReplay.Clear();
                        presenterOwnsPreview = true;
                        Volatile.Write(ref previewState, new(source.JobId, source.SceneRevision, owned, source.PlateOrigin));
                    }
                    PreviewChanged?.Invoke(owned);
                    RequestNextFrameRendering();
                    return new(ErrorCode.Success);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception ex) when (!presenter.Available)
                { Diagnostic?.Invoke("toolpath presenter could not load the preview (" + ex.Message + "): loading it natively"); }
            }
            loaded = await Task.Run(() =>
            {
                var value = new NativePreviewRenderer(gles,source.ExpectedSourceHead,source.ExpectedCoreManifestSha256,source.DeploymentDirectory);
                try { value.LoadPreview(source.Path, source.ToolRgb, source.ColorPrintRgb, source.SpiralVase); return value; }
                catch { value.Dispose(); throw; }
            }, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var summary = loaded.Summary;
            if (summary.GetProperty("previewGeneration").GetUInt64() != source.Generation)
                return new(ErrorCode.ProtocolMismatch, "Renderer preview generation mismatch.");
            lock (previewGate)
            {
                if (sequence != previewLoadSequence) return new(ErrorCode.Cancelled);
                pendingPreview?.Dispose();
                pendingPreview = loaded;
                loaded = null;
                clearPreviewRequested = false;
                previewCommands.Clear();
                presenterOwnsPreview = false;
                Volatile.Write(ref previewState, new(source.JobId, source.SceneRevision, summary, source.PlateOrigin));
            }
            Diagnostic?.Invoke("native preview loaded: " + summary.GetProperty("vertexCount").GetUInt64() + " vertices");
            if (publish) PreviewChanged?.Invoke(summary);
            RequestNextFrameRendering();
            return new(ErrorCode.Success);
        }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled); }
        catch (PreviewRenderException ex) { return new(ex.ErrorCode, ex.Message); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        { return new(ErrorCode.NativeUnavailable, ex.Message); }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        { return new(ErrorCode.ProtocolMismatch, ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return new(ErrorCode.IoError, ex.Message); }
        finally
        {
            try { loaded?.Dispose(); }
            finally
            {
                lock (previewGate) previewLoads.Remove(completion);
                completion.TrySetResult();
            }
        }
    }

    /// <summary>
    /// Prevents further preview GPU initialization. If initialized, completion requires a later render/deinit/lost callback.
    /// Await BEFORE hiding/removing the viewport. Cancellation only ends this caller's wait; the release request remains active.
    /// </summary>
    public async Task<KernelResult> SuspendPreviewAsync(CancellationToken cancellationToken = default)
    {
        PreviewSuspensionGate.RequestState request;
        lock (previewGate) request = previewSuspension.Request(activePreview?.Initialized == true);
        Avalonia.Threading.Dispatcher.UIThread.Post(RequestNextFrameRendering);
        try { return await request.Completion.WaitAsync(cancellationToken); }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled); }
    }

    /// <summary>Returns Busy while current-context release is pending; preserves failure until retried.</summary>
    public KernelResult ResumePreview()
    {
        KernelResult result;
        lock (previewGate) result = previewSuspension.Resume();
        if (result.IsSuccess) Avalonia.Threading.Dispatcher.UIThread.Post(RequestNextFrameRendering);
        return result;
    }

    private bool presentationSuspended;

    /// <summary>Release native preview ownership before the host detaches the viewport.</summary>
    public async Task<KernelResult> SuspendPresentationAsync(CancellationToken ct = default)
    {
        var result = await SuspendPreviewAsync(ct);
        if (result.IsSuccess) presentationSuspended = true;
        return result;
    }

    public KernelResult ResumePresentation()
    {
        var result = ResumePreview();
        if (result.IsSuccess) { presentationSuspended = false; RequestNextFrameRendering(); }
        return result;
    }

    private void ProcessPreviewSuspension()
    {
        lock (previewGate)
        {
            if (!previewSuspension.TryGetPendingGeneration(out _)) return;
            try { ReleasePreviewContext(lost: false); }
            catch (Exception ex) { RenderError?.Invoke(ex.Message); }
        }
    }

    public void ClearPreview()
    {
        lock (previewGate)
        {
            ++previewLoadSequence;
            previewRequest = null;
            pendingPreview?.Dispose(); pendingPreview = null;
            clearPreviewRequested = true;
            if (activePreview is { Initialized:false }) { activePreview.Dispose(); activePreview=null; }
            previewCommands.Clear();
            previewReplay.Clear();
            presenterOwnsPreview = false;
            nativeFallbackLoading = false;
            Volatile.Write(ref previewState, null);
        }
        toolpathPresenter?.Clear();
        RequestNextFrameRendering();
    }

    public async Task StopPreviewLoadsAsync()
    {
        ClearPreview();
        Task[] tasks;
        lock (previewGate) tasks = previewLoads.Select(x => x.Task).ToArray();
        await Task.WhenAll(tasks);
    }

    public void SetPreviewViewType(uint type)
    { Remember("view", () => SetPreviewViewType(type)); QueuePreview("view",x => x.SetViewType(type)); toolpathPresenter?.SetViewType(type); }
    public void SetPreviewRoleVisible(uint role, bool visible)
    { if (visible) hiddenRoles.Remove(role); else hiddenRoles.Add(role); Remember("role:"+role, () => SetPreviewRoleVisible(role, visible)); QueuePreview("role:"+role,x => x.SetRoleVisible(role, visible)); toolpathPresenter?.SetRoleVisible(role, visible); }
    public void SetPreviewOptionVisible(uint option, bool visible)
    { if (visible) hiddenOptions.Remove(option); else hiddenOptions.Add(option); Remember("option:"+option, () => SetPreviewOptionVisible(option, visible)); QueuePreview("option:"+option,x => x.SetOptionVisible(option, visible)); toolpathPresenter?.SetOptionVisible(option, visible); }
    // Legend visibility as last set (UI thread), so overlays drawn outside the preview renderers (the player's in-progress
    // move on the GLES fallback) hide what the legend hides.
    private readonly HashSet<uint> hiddenRoles = [], hiddenOptions = [];
    public bool IsPreviewRoleVisible(uint role) => !hiddenRoles.Contains(role);
    public bool IsPreviewOptionVisible(uint option) => !hiddenOptions.Contains(option);
    public void SetPreviewLayerRange(ulong first, ulong last)
    { Remember("layers", () => SetPreviewLayerRange(first, last)); QueuePreview("layers",x => x.SetLayerRange(first, last)); toolpathPresenter?.SetLayerRange(first, last); }
    public void SetPreviewStyle(Vela.Rendering.WebGpu.PreviewStyle style, Vela.Rendering.WebGpu.PreviewStyleParameters? look = null) => toolpathPresenter?.SetStyle(style, look);
    public void SetPreviewQuality(PreviewQuality? quality) => toolpathPresenter?.SetQuality(quality);
    public void SetPreviewStepRange(ulong first, ulong last)
    { Remember("steps", () => SetPreviewStepRange(first, last)); QueuePreview("steps",x => x.SetStepRange(first, last)); toolpathPresenter?.SetStepRange(first, last); }
    private void Remember(string key, Action replay)
    {
        lock (previewGate)
        {
            if (!presenterOwnsPreview && !nativeFallbackLoading) return;
            // a drag repeats one key: only its last value matters
            if (previewReplay.Count > 0 && previewReplay[^1].Key == key) previewReplay[^1] = (key, replay);
            else previewReplay.Add((key, replay));
            // a layer range is absolute and resets the step range (orca_render_set_layer_range): earlier ones are moot
            if (key == "layers") previewReplay.RemoveAll(x => x.Key == "steps" || (x.Key == "layers" && x.Replay != replay));
        }
    }
    private void QueuePreview(string key,Action<NativePreviewRenderer> action)
    {
        lock (previewGate)
            if (previewState is { } state) previewCommands.Set(key, (state.Job, state.Revision, action));
        RequestNextFrameRendering();
    }

    private void RenderPreview(GlInterface gl, Matrix4x4 view, Matrix4x4 projection, bool draw)
    {
        System.Text.Json.JsonElement? changed = null;
        lock (previewGate)
        {
            if (previewSuspension.IsSuspended) return;
            if (clearPreviewRequested)
            {
                activePreview?.ShutdownCurrentContext(); activePreview?.Dispose(); activePreview = null;
                clearPreviewRequested = false;
            }
            if (pendingPreview is not null)
            {
                activePreview?.ShutdownCurrentContext(); activePreview?.Dispose();
                activePreview = pendingPreview; pendingPreview = null;
            }
            if (activePreview is null || activePreview.UseGles != previewGles) return;
            var refresh = !activePreview.Initialized;
            activePreview.InitCurrentContext(gl);
            var commands = previewCommands.Drain();
            foreach(var command in commands)
                if (previewState?.Job == command.Job && previewState?.Revision == command.Revision) { command.Apply(activePreview); refresh = true; }
            if (draw) activePreview.DrawCurrentContext(view, projection);
            if (refresh && previewState is { } state)
            {
                activePreview.RefreshSummary();
                // Report filtered ranges after actual Viewer processing, never substitute CPU metadata.
                if (!System.Text.Json.JsonElement.DeepEquals(state.Summary, activePreview.Summary))
                {
                    changed = activePreview.Summary;
                    Volatile.Write(ref previewState, state with { Summary = changed.Value });
                }
            }
        }
        if (changed is { } summary) PreviewChanged?.Invoke(summary);
    }

    private void ReleasePreviewContext(bool lost)
    {
        lock (previewGate)
        {
            previewSuspension.TryGetPendingGeneration(out var generation);
            try
            {
                if (activePreview is not null)
                {
                    if (lost) activePreview.AbandonContext(); else activePreview.ShutdownCurrentContext();
                    if (previewRequest is null) { activePreview.Dispose(); activePreview = null; }
                    else if (previewState is { } state)
                    {
                        activePreview.RefreshSummary();
                        Volatile.Write(ref previewState,state with { Summary=activePreview.Summary });
                    }
                }
                if (previewRequest is null) { pendingPreview?.Dispose(); pendingPreview = null; }
                previewSuspension.CompleteRelease(generation, new(ErrorCode.Success));
            }
            catch (PreviewRenderException ex)
            {
                previewSuspension.CompleteRelease(generation, new(ex.ErrorCode, ex.Message));
                throw;
            }
            catch (Exception ex)
            {
                previewSuspension.CompleteRelease(generation, new(ErrorCode.InternalError, ex.Message));
                throw;
            }
        }
    }

    /// <summary>The whole viewport takes pointer input. It draws through the compositor and has no background, so the
    /// default hit test found nothing here and Avalonia routed no wheel, drag or paint event to it.</summary>
    public bool HitTest(Point point) => new Rect(Bounds.Size).Contains(point);

    public SceneViewport()
    {
        Focusable = true;
        ClipToBounds = true;
    }

    public void SetScene(IReadOnlyList<RenderMesh> meshes)
    {
        if (SameMeshes(scene, meshes)) { keepMoveOnNextScene = false; return; }
        var candidate = Array.AsReadOnly(meshes.ToArray());
        var prepared = TakePrepared(candidate);
        var minimum = prepared?.Minimum ?? new Vector3(float.MaxValue);
        var maximum = prepared?.Maximum ?? new Vector3(float.MinValue);
        if (prepared is null)
            foreach (var mesh in candidate)
                for (var i=0;i<mesh.Mesh.Vertices.Length;i+=3)
                {
                    var p=MeshPicker.Transform(mesh.Mesh.Vertices.AsSpan(i,3),mesh.Transform);
                    if(!CameraBounds.IsFinite(p)) throw new ArgumentOutOfRangeException(nameof(meshes),"Transformed geometry must be finite.");
                    minimum=Vector3.Min(minimum,p); maximum=Vector3.Max(maximum,p);
                }
        // The engine's result of a queued transform: a drag or handle drag in progress continues on the new meshes (same order); the owner
        // sets the pending matrices and the selection again.
        var keep = keepMoveOnNextScene && candidate.Count == scene.Count;
        keepMoveOnNextScene = false;
        if (!keep || !transformDragging) CancelTransformGizmo();
        var keptMoving = keep ? movingMeshes : [];
        PlanPartialUpload(scene, candidate);   // before dirty: only the replaced meshes' segments when the ranges hold
        SetMeshLayers(candidate);
        // A scene that only moves meshes whose segments are on the GPU writes nothing: they are drawn through matrices (BakedTransforms).
        var moveOnly = partialUpload is { Length: 0 } && !dirty;
        var paintFollows = OverlayFollows(candidate);
        scene=candidate; dirty=!moveOnly; pendingUpload=moveOnly ? null : prepared; UpdateSceneDeltas(); PaintSceneChanged(paintFollows);
        if (moveOnly) Diagnostic?.Invoke("scene moved by matrix: " + candidate.Count + " meshes, no buffer rebuilt");
        lock(paintGate){selectedMeshes=new bool[candidate.Count];selectionLines=[];selectionLinesDirty=true;meshBounds=prepared?.MeshBounds ?? MeshBounds(candidate);pendingMatrices=null;pendingBounds.Clear();}
        if (keep) lock (paintGate) movingMeshes = keptMoving;
        else EndMove();
        SelectionBounds=null;
        modelBounds=minimum.X<=maximum.X ? new(minimum,maximum):null;
        RequestNextFrameRendering();
    }

    public void SetBedBounds(CameraBounds bounds,float height)
    {
        if(!bounds.IsValid || !float.IsFinite(height) || height<0) throw new ArgumentOutOfRangeException(nameof(bounds));
        if (bedBounds != bounds)
        {
            // Selecting a plate only translates the bed. Keep the user's camera, including pending resize framing.
            // Initial bed setup and a changed printer/bed size still use the ordinary automatic fit.
            if (bedBounds is { } previous && Vector3.DistanceSquared(previous.Maximum - previous.Minimum, bounds.Maximum - bounds.Minimum) < .000001f)
            { fitBedNeeded = false; autoFit = null; }
            else fitBedNeeded = true;
        }
        bedBounds=bounds; printableHeight=height;
        UpdateOutsideState();
        RequestNextFrameRendering();
    }
    public void ClearBedBounds()
    {
        bedBounds=null; printableHeight=0; fitBedNeeded=false;
        UpdateOutsideState();
        RequestNextFrameRendering();
    }
    private (int Width,int Height) PixelViewport()
    {
        var scale=(VisualRoot as Avalonia.Controls.TopLevel)?.RenderScaling ?? 1;
        return (Math.Max(10,(int)(Bounds.Width*scale)),Math.Max(10,(int)(Bounds.Height*scale)));
    }
    internal CameraBounds ClippingBounds()
    {
        var result=modelBounds ?? new CameraBounds(new(-1,-1,-1),new(1,1,1));
        if(bedBounds is { } bed)
            result=result.Merge(new(new(bed.Minimum.X,bed.Minimum.Y,-printableHeight),new(bed.Maximum.X,bed.Maximum.Y,printableHeight)));
        CameraBounds? bedModel, plates, controls; lock(paintGate) { bedModel=bedModelBounds; plates=bedPlatesBounds; controls=plateSurfaceBounds; }
        if(bedModel is { } stl) result=result.Merge(stl);   // the bed model counts
        // Every plate, not only the selected one: GLCanvas3D::_max_bounding_box(include_plates) merges PartPlateList::get_bounding_box().
        // A plate nearer the camera than the selected one was cut off by the near plane (owner 12-17). The plates' icons, numbers and
        // names are world geometry here (Lix PartPlate), so they count as well.
        if(plates is { } all) result=result.Merge(all);
        if(controls is { } icons) result=result.Merge(icons);
        if(showToolpaths && previewRequest is { ClippingBounds: { } paths } shown)   // the toolpaths' box where they are drawn
            result=result.Merge(new(paths.Minimum+shown.PlateOrigin,paths.Maximum+shown.PlateOrigin));
        return result;
    }
    /// <summary>Orca zoom_to_plate after loading: top-front view framing the plate; the model when there is no plate. Applied at the
    /// next frame.</summary>
    public void FitPlate()
    {
        fitPlateNeeded = true;
        RequestNextFrameRendering();
    }
    /// <summary>Orca zoom_to_selection for one object (all its instances) or one part; the view direction stays. False when the scene
    /// has no such geometry.</summary>
    public bool FitObject(int objectIndex, int volumeIndex = -1)
    {
        var minimum = new Vector3(float.MaxValue);
        var maximum = new Vector3(float.MinValue);
        foreach (var mesh in scene)
        {
            if (mesh.ObjectIndex != objectIndex || volumeIndex >= 0 && mesh.VolumeIndex != volumeIndex) continue;
            for (var i = 0; i < mesh.Mesh.Vertices.Length; i += 3)
            {
                var p = MeshPicker.Transform(mesh.Mesh.Vertices.AsSpan(i, 3), mesh.Transform);
                minimum = Vector3.Min(minimum, p); maximum = Vector3.Max(maximum, p);
            }
        }
        if (minimum.X > maximum.X) return false;
        var (width, height) = PixelViewport();
        Camera.Fit(new(minimum, maximum), width, height, 1.25);
        autoFit = null; fitBedNeeded = fitPlateNeeded = false;
        RequestNextFrameRendering();
        return true;
    }
    public event Action? CameraDirectionChanged;
    private (Vector3, Vector3) notifiedDirection;
    /// <summary>The view navigator turns the camera (rotate drag, face click): not an automatic framing any more.</summary>
    public void OrbitCamera(double azimuth,double elevation) { Camera.OrbitAbout(orbitPivot ?? Camera.Target,azimuth,elevation); autoFit = null; RequestNextFrameRendering(); }
    public void LookFrom(Vector3 direction) { Camera.LookFrom(direction); autoFit = null; RequestNextFrameRendering(); }
    /// <summary>As <see cref="LookFrom"/>, with <paramref name="pivot"/> kept in its place on the screen.</summary>
    public void TurnTo(Vector3 direction, Vector3 pivot) { Camera.TurnTo(direction, pivot); autoFit = null; RequestNextFrameRendering(); }
    private Vector3? pendingLookFit;
    /// <summary>Looks at the bed from <paramref name="direction"/> (from the target toward the eye) and frames it as a view button does: a
    /// direct jump, applied with the next frame (the viewport may not have its size yet). Overrides a still-queued automatic framing.</summary>
    public void LookFromAndFit(Vector3 direction)
    {
        if (!CameraBounds.IsFinite(direction) || direction.LengthSquared() < 1e-12f) throw new ArgumentOutOfRangeException(nameof(direction));
        pendingLookFit = direction; autoFit = null; fitBedNeeded = fitPlateNeeded = false;
        RequestNextFrameRendering();
    }
    public void FitScene()
    {
        Camera.SelectPlateView();
        var (width,height)=PixelViewport();
        // The preview has no selection of its own; the assembly view has no bed (GLCanvas3D::zoom_to_fit).
        if(!showToolpaths && SelectionBounds is { } selected) { Camera.Fit(selected,width,height,1.25); autoFit = null; fitBedNeeded = fitPlateNeeded = false; }
        else if(assemblyView && FitModelParts()) return;
        else if(bedBounds is { } bed) Camera.Fit(bed,width,height,2);
        else if(modelBounds is { } model) Camera.Fit(model,width,height,1.25);
        RequestNextFrameRendering();
    }

    // Input reaching the viewport (first of each kind): tells "no event arrived" from "event arrived, nothing changed".
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        DiagnoseOnce("input-pressed", () => "first pointer press in the viewport: " + e.GetCurrentPoint(this).Properties.PointerUpdateKind
            + " at " + e.GetPosition(this) + ", paint mode " + paintMode);
        // the viewport takes the keyboard focus on every press it handles, a gizmo drag too (the view shortcuts need it)
        if (StretchPressed(e, stroke: false)) { Focus(); base.OnPointerPressed(e); return; }   // the local stretch handles and arrows
        if (AssembleRingPressed(e)) { Focus(); base.OnPointerPressed(e); return; }   // the assemble tool's turn ring
        if (CutPressed(e, grabberOnly: true)) { Focus(); base.OnPointerPressed(e); return; }   // the normal grabber over the rings
        if (TransformGizmoPressed(e)) { Focus(); base.OnPointerPressed(e); return; }
        if (StretchPressed(e, stroke: true)) { Focus(); base.OnPointerPressed(e); return; }   // a local stretch stroke on the model, after its rings
        if (CutPressed(e)) { Focus(); base.OnPointerPressed(e); return; }   // the cut plane and its grabber
        if (PlateControlPressed(e)) { base.OnPointerPressed(e); return; }
        if (SurfacePressed(e)) { base.OnPointerPressed(e); return; }
        if (PaintPressed(e)) { base.OnPointerPressed(e); return; }
        var point = e.GetCurrentPoint(this);
        // a double click on nothing selects nothing; the press may still turn the view
        if (!EmptyDoubleClick(e, point) && point.Properties.IsLeftButtonPressed && !showToolpaths && !paintMode
            && (!SurfacePickingEnabled || SurfaceMissSelects)) SelectionPressed(e, point.Position);
        BeginCameraGesture(e, point);
        base.OnPointerPressed(e);
    }

    private void BeginCameraGesture(PointerEventArgs e, PointerPoint point)
    {
        // Defaults as Bambu (left_mouse_drag_action Rotation, middle and right Pan): the left button rotates where it does not take a model
        // (over blank space, and in the preview), the right and middle buttons pan.
        rotating = point.Properties.IsLeftButtonPressed && (showToolpaths || paintMode || SurfacePickingEnabled && !SurfaceMissSelects || !leftOnModel
            || SelectionFrameHidden && !moveArmed);   // with a tool open a press on a model that moves nothing rotates (any_gizmo_active)
        // The right button pans only from its second move, so a click stays a click.
        panning = point.Properties.IsMiddleButtonPressed || point.Properties.IsRightButtonPressed && rightGesture == RightGesture.Panning;
        BeginRightGesture(e, point);
        if (rotating) BeginOrbit();
        if (moveArmed && !rotating) { lastPointer = point.Position; e.Pointer.Capture(this); Focus(); e.Handled = true; }
        if (rotating || panning || rightGesture != RightGesture.None)
        {
            lastPointer = point.Position;
            e.Pointer.Capture(this);
            Focus();
            e.Handled = true;
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (StretchMoved(e)) { base.OnPointerMoved(e); return; }
        if (AssembleRingMoved(e)) { base.OnPointerMoved(e); return; }
        if (TransformGizmoMoved(e)) { base.OnPointerMoved(e); return; }
        if (CutMoved(e)) { base.OnPointerMoved(e); return; }
        if (PlateControlMoved(e)) { base.OnPointerMoved(e); return; }
        if (PaintMoved(e)) { base.OnPointerMoved(e); return; }
        DiagnoseOnce("input-moved", () => "first pointer move in the viewport at " + e.GetPosition(this));
        var position = e.GetPosition(this);
        if (RightGestureMoved(e, position)) { base.OnPointerMoved(e); return; }
        var dx = (float)(position.X - lastPointer.X);
        var dy = (float)(position.Y - lastPointer.Y);
        if (rotating)
        {
            // The scene turns with the mouse (a drag to the right turns the model's front to the right), a drag down raises the eye; the angle
            // per DIP is the stored sensitivity.
            RotateDragged(e.KeyModifiers,-dx*OrbitRadiansPerDip,dy*OrbitRadiansPerDip);
        }
        if (panning)
        {
            var scaling=(VisualRoot as Avalonia.Controls.TopLevel)?.RenderScaling ?? 1;
            Camera.Pan(dx*scaling,dy*scaling);
        }
        if (rotating || panning) { lastPointer = position; autoFit = null; RequestNextFrameRendering(); e.Handled = true; }
        if (MoveDragged(position)) e.Handled = true;
        SelectionMoved(position);
        base.OnPointerMoved(e);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (StretchReleased(e)) { base.OnPointerReleased(e); return; }
        if (AssembleRingReleased(e)) { base.OnPointerReleased(e); return; }
        if (TransformGizmoReleased(e)) { base.OnPointerReleased(e); return; }
        if (CutReleased(e)) { base.OnPointerReleased(e); return; }
        if (PlateControlReleased(e)) { base.OnPointerReleased(e); return; }
        if (PaintReleased(e)) { base.OnPointerReleased(e); return; }
        if (e.InitialPressMouseButton == MouseButton.Left) { MoveReleased(); SelectionReleased(); }
        var context = RightGestureReleased(e, out var toolpaths);
        rotating = panning = false; EndOrbit();
        e.Pointer.Capture(null);
        base.OnPointerReleased(e);
        if (context is { } request) ModelContextRequested?.Invoke(request);
        if (toolpaths is { } at) ToolpathContextRequested?.Invoke(at);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    { CancelAssembleRing(); CancelTransformGizmo(); CancelStretchDrag(); CancelCutDrag(); pressedPlateSurface = null; rotating = panning = false; EndOrbit(); rightGesture = RightGesture.None; MoveCaptureLost(); PaintCaptureLost(); base.OnPointerCaptureLost(e); }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        DiagnoseOnce("input-wheel", () => "first wheel in the viewport: delta " + e.Delta + " at " + e.GetPosition(this) + ", zoom before " + Camera.Zoom.ToString("0.###"));
        if (PaintWheeled(e)) { e.Handled = true; base.OnPointerWheelChanged(e); return; }
        // not while the middle button pans
        if (e.GetCurrentPoint(this).Properties.IsMiddleButtonPressed) { e.Handled = true; base.OnPointerWheelChanged(e); return; }
        if (!WheelPanned(e))
        {
            var (width,height)=PixelViewport();
            Camera.Wheel(ReverseWheelZoom ? -e.Delta.Y : e.Delta.Y,ClippingBounds(),width,height,ZoomPoint(e.GetPosition(this)));
        }
        autoFit = null;
        RequestNextFrameRendering();
        e.Handled = true;
        base.OnPointerWheelChanged(e);
    }

    protected override void OnOpenGlInit(GlInterface gl)
    {
        try
        {
            var es = GlVersion.Type == GlProfileType.OpenGLES;
            DiagnoseOnce("context", () => "GL context " + GlVersion.Type + " " + GlVersion.Major + "." + GlVersion.Minor + "; vendor " + gl.GetString(0x1F00)
                + "; renderer " + gl.GetString(0x1F01) + "; version " + gl.GetString(0x1F02) + "; shading " + gl.GetString(0x8B8C));
            if (previewGles != es)
            {
                previewGles = es;
                if (previewRequest is not null) PreviewProfileChanged?.Invoke();
            }
            var prefix = es ? "#version 300 es\nprecision highp float;\n" : "#version 150\n";
            shaderPrefix = prefix;
            // First with the decal preview; a driver that refuses it gets the scene shaders exactly as before (the preview must never cost the
            // scene). A second failure is thrown as before.
            string? refused = null;
            try { program = BuildSceneProgram(gl, prefix + SceneShaders.DecalPreviewDefine); decalProjectionAvailable = true; }
            catch (InvalidOperationException ex) { refused = ex.Message; }
            if (refused is not null)
            {
                DiagnoseOnce("decal-preview-shader", () => "decal preview shader refused, scene drawn without it: " + refused);
                program = BuildSceneProgram(gl, prefix);
                decalProjectionAvailable = false;
            }
            matrixLocation = gl.GetUniformLocationString(program, "viewProjection");
            viewLocation = gl.GetUniformLocationString(program, "view");
            highlightLocation = gl.GetUniformLocationString(program, "highlight");
            moveOffsetLocation = gl.GetUniformLocationString(program, "moveOffset");
            outsideCheckLocation = gl.GetUniformLocationString(program, "outsideCheck");
            printBoxLocation = gl.GetUniformLocationString(program, "printBox");
            printZLocation = gl.GetUniformLocationString(program, "printZ");
            alphaLocation = gl.GetUniformLocationString(program, "alpha");
            InitPalette(gl);
            InitDecalPreview(gl);
            InitPaintSection(gl);
            DiagnoseOnce("shaders", () => "scene shaders compiled and linked: program " + program + ", viewProjection location " + matrixLocation + ", " + GlError(gl));
            vertexBuffer = gl.GenBuffer(); ForgetSceneUpload();
            vertexArray = gl.GenVertexArray();
            depthBuffer = gl.GenRenderbuffer();
            InitPaint(gl, prefix);
            try { InitBed(gl, prefix); }   // without the logo program the bed still draws its model and grid
            catch (Exception ex) { bedTextureProgram = 0; RenderError?.Invoke(ex.Message); }
            dirty = true;
        }
        catch (Exception ex) { Release(gl); depthBuffer=gl.GenRenderbuffer(); RenderError?.Invoke(ex.Message); }
    }

    /// <summary>Compiles and links the scene program from <see cref="SceneShaders"/> after <paramref name="prefix"/>
    /// (#version, precision and defines). Throws InvalidOperationException with the driver's text on failure.</summary>
    private static int BuildSceneProgram(GlInterface gl, string prefix)
    {
        var vertexShader = gl.CreateShader(0x8B31);
        var fragmentShader = gl.CreateShader(0x8B30);
        var built = 0;
        try
        {
            var error = gl.CompileShaderAndGetError(vertexShader, prefix + SceneShaders.Vertex);
            if (!string.IsNullOrEmpty(error)) throw new InvalidOperationException(error);
            error = gl.CompileShaderAndGetError(fragmentShader, prefix + SceneShaders.Fragment);
            if (!string.IsNullOrEmpty(error)) throw new InvalidOperationException(error);
            built = gl.CreateProgram();
            gl.AttachShader(built, vertexShader);
            gl.AttachShader(built, fragmentShader);
            gl.BindAttribLocationString(built, 0, "position");
            gl.BindAttribLocationString(built, 1, "normal");
            gl.BindAttribLocationString(built, 2, "color");
            error = gl.LinkProgramAndGetError(built);
            if (!string.IsNullOrEmpty(error)) { gl.DeleteProgram(built); built = 0; throw new InvalidOperationException(error); }
            return built;
        }
        finally { gl.DeleteShader(vertexShader); gl.DeleteShader(fragmentShader); }
    }

    protected override void OnOpenGlRender(GlInterface gl, int fb)
    { RenderFrame(gl, fb); if (!presentationSuspended) { CompleteCapture(gl, fb); FrameRendered?.Invoke(); } }
    public event Action? FrameRendered;

    private unsafe void RenderFrame(GlInterface gl, int fb)
    {
        ProcessPreviewSuspension(); // This callback has this viewport's context current, even in prepare mode.
        if (presentationSuspended) return;
        var scaling = (VisualRoot as Avalonia.Controls.TopLevel)?.RenderScaling ?? 1;
        var width = Math.Max(1, (int)(Bounds.Width * scaling));
        var height = Math.Max(1, (int)(Bounds.Height * scaling));
        gl.BindFramebuffer(0x8D40, fb);
        gl.Viewport(0, 0, width, height);
        // Reference canvas #EFEFF0; dark: Bambu DEFAULT_BG_LIGHT_COLOR_DARK.
        if (DarkTheme) gl.ClearColor(.329f, .329f, .353f, 1); else gl.ClearColor(239f / 255, 239f / 255, 240f / 255, 1);
        DiagnoseOnce("frame", () => "first frame: framebuffer " + fb + ", " + width + "x" + height + " px (scaling " + scaling + "), program " + program + ", toolpaths " + showToolpaths);
        if (program == 0 && !showToolpaths)
        {
            gl.Clear(0x4000);
            DiagnoseOnce("no-program", () => "frame without a scene program: the viewport only clears (GL init failed; see the render error)");
            return;
        }
        if (depthWidth != width || depthHeight != height)
        {
            gl.BindRenderbuffer(0x8D41, depthBuffer);
            gl.RenderbufferStorage(0x8D41, 0x81A5, width, height);
            gl.FramebufferRenderbuffer(0x8D40, 0x8D00, 0x8D41, depthBuffer);
            depthWidth = width; depthHeight = height;
        }
        // the prepare view and the preview's shells draw multisampled (Lix's 4 samples) and resolve into fb at the end; the toolpath
        // preview (one that is loading included) and the blank self-check draw into fb directly
        var shells = ShellsShown;
        var target = showToolpaths && !(shells && previewRequest is null) || SelfCheckBlank ? fb : BeginMsaa(gl, fb, width, height);
        gl.ClearDepth(1);
        gl.Clear(0x4000 | 0x0100);
        gl.Enable(0x0B71);
        // The context is shared with the compositor, so face culling is whatever it left. Models are lit on both sides (a back
        // face with its normal turned to the viewer): an open single-layer shell seen from its back (a cape) must stay.
        gl.Disable(0x0B44);
        gl.DepthFunc(0x0203);
        gl.DepthMask(1);
        CameraFrame cameraFrame;
        try
        {
            if(pendingLookFit is { } look)
            {
                pendingLookFit=null; fitPlateNeeded=fitBedNeeded=false; autoFit=null;
                Camera.LookFrom(look);
                if((bedBounds ?? modelBounds) is { } framed) Camera.Fit(framed,width,height,1.25);
            }
            else if(fitPlateNeeded && (bedBounds ?? modelBounds) is { } plate)
            { Camera.SelectPlateView(); Camera.Fit(PlateFramingBounds(plate),width,height,1.25); autoFit=(width,height,1.25); }
            else if(fitBedNeeded && bedBounds is { } bed) { Camera.Fit(bed,width,height,2); autoFit=(width,height,2); }
            else if(autoFit is { } fitted && (fitted.Width!=width || fitted.Height!=height) && (bedBounds ?? modelBounds) is { } framed)
            { Camera.Fit(fitted.Margin == 1.25 ? PlateFramingBounds(framed) : framed,width,height,fitted.Margin); autoFit=(width,height,fitted.Margin); }
            fitPlateNeeded=fitBedNeeded=false;
            cameraFrame=Camera.CreateFrame(ClippingBounds(),width,height);
            Volatile.Write(ref pickFrame,new(cameraFrame,width,height));
            if((Camera.Backward,Camera.Right)!=notifiedDirection) { notifiedDirection=(Camera.Backward,Camera.Right); Avalonia.Threading.Dispatcher.UIThread.Post(() => CameraDirectionChanged?.Invoke()); }
        }
        catch(ArgumentOutOfRangeException ex) { RenderError?.Invoke(ex.Message); gl.Disable(0x0B71); EndMsaa(gl, target, fb, width, height); return; }
        var view=cameraFrame.View; var projection=cameraFrame.Projection;
        if (SelfCheckBlank) { gl.Disable(0x0B71); return; }
        // While the presenter shows toolpaths, the bed is drawn with the camera of the frame on screen so both match; a camera change waits
        // briefly for the presenter's new frame so both move in the same pass.
        // The preview is in the coordinates of its plate's bed; it is drawn at the plate's grid cell (PreviewOrigin), as the original's
        // processor adds the plate offset: the toolpaths, the player's head and the presenter's bed use the camera moved by that origin, the
        // plates the world camera.
        var presenter = showToolpaths ? toolpathPresenter : null;
        var origin = showToolpaths ? PreviewOrigin : Vector3.Zero;
        var pathFrame = ToolpathFrame(cameraFrame, origin);
        var bedView = BedView.ForCamera(Camera.Backward);
        if (presenter is not null && presenter.RequestFrame(pathFrame, width, height, bedView.OccludeToolpaths ? ToolpathBed(bedBounds, origin) : null) && presenter.Presenting)
            presenter.WaitForFrame(TimeSpan.FromMilliseconds(40));
        var presenting = presenter is { Presenting: true };
        var pathView = presenting && toolpathPresenter!.DisplayedCamera is { } shown ? shown.View : pathFrame.View;
        var pathCamera = presenting && toolpathPresenter!.DisplayedCamera is { } displayed ? displayed.View * displayed.Projection : pathFrame.View * projection;
        var back = Matrix4x4.CreateTranslation(-origin);
        // the preview has no opaque scene of its own here (its toolpaths draw after the bed, as Bambu's _render_gcode does)
        if (!bedView.AfterOpaqueScene || showToolpaths) RenderBed(gl, back * pathCamera, back * pathView, bedView);
        if (showToolpaths)
        {
            if (shells)
            {
                try { RenderShells(gl, view * projection, view); }
                catch (Exception ex) { RenderError?.Invoke(ex.Message); }
            }
            try { RenderPreview(gl, pathFrame.View, projection, !presenting); }
            catch (Exception ex) { RenderError?.Invoke(ex.Message); }
            try { RenderToolhead(gl, pathCamera, pathView, presenting); }
            catch (Exception ex) { RenderError?.Invoke(ex.Message); }
            gl.BindVertexArray(0); gl.UseProgram(0); gl.Disable(0x0B71); gl.BindBuffer(0x8892, 0);
            if (shells) OpaqueFrame(gl);
            EndMsaa(gl, target, fb, width, height);
            return;
        }
        PrepareSceneBuffer(gl);
        // the occlusion maps are drawn once per scene: not from a buffer still being written
        if (sceneUpload is null) RenderDecalOcclusion(gl, shaderPrefix, width, height);   // the stale occlusion maps, before the scene program draws
        var matrix = view * projection;
        gl.UseProgram(program);
        gl.UniformMatrix4fv(matrixLocation, 1, false, &matrix);
        gl.UniformMatrix4fv(viewLocation, 1, false, &view);
        SetSceneUniforms(gl);
        PrepareDecalPreview(gl);
        var decalClock = DecalTiming && DecalPreviewFrame().Projection is not null ? DecalTimingStart(gl) : null;
        DrawSceneRanges(gl, scene);
        if (decalClock is not null) DecalTimingEnd(gl, decalClock);
        RenderPaint(gl, matrix, view);
        RenderDecalSolid(gl, matrix, view, 0);   // the text's solid preview, opaque, lit like the scene
        RenderWireframe(gl, matrix);
        // Seen from below the plate is drawn after the opaque objects and before the transparent ones; the sliced (real) tower is opaque
        // there, the estimate belongs to the Transparent pass
        // (one per plate: the real ones before the bed, the estimates after the volumes).
        if (bedView.AfterOpaqueScene) RenderWipeTower(gl, matrix, view, real: true);
        if (bedView.AfterOpaqueScene) RenderBed(gl, matrix, view, bedView);
        RenderVolumes(gl, matrix, view);   // Transparent pass: modifier-like volumes over the opaque scene
        RenderDecalSolid(gl, matrix, view, 1);   // its engraved cavity / inlay modifier, translucent like the volumes
        RenderWipeTower(gl, matrix, view, real: bedView.AfterOpaqueScene ? false : null);
        RenderSilhouette(gl, matrix, target, width, height);   // what is selected, through all that is in front of it
        RenderCutPlane(gl, matrix, view);
        RenderStretchPlanes(gl, matrix, view);
        RenderSelectionBox(gl, matrix);
        RenderFlattenPlanes(gl, matrix);
        RenderMeasureSolids(gl, matrix, view);
        RenderMeasurement(gl, matrix);
        RenderTransformGizmo(gl, matrix, view);
        RenderPlateControls(gl, matrix, bedView.ControlOpacity);
        RenderRotateRings(gl, matrix, view);   // the Rotate / cut / assemble rings over everything, the depth cleared
        gl.BindVertexArray(0);
        gl.UseProgram(0);
        gl.Disable(0x0B71);
        gl.BindBuffer(0x8892, 0);
        OpaqueFrame(gl);
        EndMsaa(gl, target, fb, width, height);   // the pixels read below are the resolved frame in fb
        var drawnMatrix = matrix;   // a copy: the lambda below cannot capture the matrix whose address was passed to GL
        // the first scene frame is the first that draws the whole buffer (not one of a chunked upload)
        if (sceneUpload is null && vertexCount == 0)
            DiagnoseOnce("empty", () => "first frame without scene geometry: bed " + bedBounds + "; " + GlError(gl) + "; framebuffer pixel at viewport centre " + ReadPixel(width / 2, height / 2));
        else if (sceneUpload is null)
            DiagnoseOnce("geometry", () =>
            {
                var center = modelBounds?.Center ?? Vector3.Zero;
                var clip = Vector4.Transform(new Vector4(center, 1), drawnMatrix);
                return "first scene frame: " + vertexCount + " vertices, " + vertexCount / 3 + " triangles (face normals, packed, " + (vertexBytes / 1048576.0).ToString("0.0") + " MB); model " + modelBounds + "; bed " + bedBounds
                    + "; camera target " + Camera.Target + " zoom " + Camera.Zoom.ToString("0.###") + " distance " + Camera.Distance.ToString("0.#")
                    + "; model centre NDC (" + (clip.X / clip.W).ToString("0.###") + ", " + (clip.Y / clip.W).ToString("0.###") + ", " + (clip.Z / clip.W).ToString("0.###") + ") w " + clip.W.ToString("0.###")
                    + "; near " + cameraFrame.Near.ToString("0.#") + " far " + cameraFrame.Far.ToString("0.#") + "; " + GlError(gl)
                    + "; framebuffer pixel at viewport centre " + ReadPixel(width / 2, height / 2)
                    + ", at model centre " + ReadPixel((int)((clip.X / clip.W + 1) * .5 * width), (int)((clip.Y / clip.W + 1) * .5 * height));
            });
    }

    /// <summary>Every pixel of the frame opaque again. What was blended over the scene (modifiers, the wipe tower, planes) left an alpha
    /// below 1 there, and the window's compositor, which takes the view for a premultiplied image, laid that much of the window's white
    /// over it: a yellow modifier came out pale.</summary>
    private unsafe void OpaqueFrame(GlInterface gl)
    {
        if (glColorMask == null) glColorMask = (delegate* unmanaged<byte, byte, byte, byte, void>)gl.GetProcAddress("glColorMask");
        if (glColorMask == null) return;
        glColorMask(0, 0, 0, 1);
        gl.ClearColor(0, 0, 0, 1);
        gl.Clear(0x4000);
        glColorMask(1, 1, 1, 1);
    }

    /// <summary>The camera for geometry in the preview's bed coordinates drawn at <paramref name="origin"/>: a point p is
    /// drawn where the world point p + origin is (row vectors: p * T(origin) * View).</summary>
    internal static CameraFrame ToolpathFrame(CameraFrame world, Vector3 origin) =>
        origin == Vector3.Zero ? world : world with { View = Matrix4x4.CreateTranslation(origin) * world.View };

    internal static CameraBounds? ToolpathBed(CameraBounds? bed, Vector3 origin) =>
        bed is { } b && origin != Vector3.Zero ? new(b.Minimum - origin, b.Maximum - origin) : bed;

    /// <summary>The <see cref="PackedVertex"/> layout of the scene buffer on attributes 0 (position, 3 floats), 1 (face
    /// normal, 4 normalised shorts), 2 (colour, 4 normalised bytes) of the bound buffer.</summary>
    private static void BindPackedSceneLayout(GlInterface gl)
    {
        gl.VertexAttribPointer(0, 3, 0x1406, 0, PackedVertex.Size, 0);
        gl.VertexAttribPointer(1, 4, 0x1402, 1, PackedVertex.Size, 12);
        gl.VertexAttribPointer(2, 4, 0x1401, 1, PackedVertex.Size, 20);
        gl.EnableVertexAttribArray(0); gl.EnableVertexAttribArray(1); gl.EnableVertexAttribArray(2);
    }

    private static void BindSceneLayout(GlInterface gl)
    {
        const int stride = SceneGeometry.Stride * sizeof(float);
        gl.VertexAttribPointer(0, 3, 0x1406, 0, stride, 0);
        gl.VertexAttribPointer(1, 3, 0x1406, 0, stride, 12);
        gl.VertexAttribPointer(2, 3, 0x1406, 0, stride, 24);
        gl.EnableVertexAttribArray(0); gl.EnableVertexAttribArray(1); gl.EnableVertexAttribArray(2);
    }
    protected override void OnOpenGlDeinit(GlInterface gl) => Release(gl);
    protected override void OnOpenGlLost()
    { ReleasePreviewContext(lost: true); ReleaseDecalPreview(null); ReleaseDecalSolid(null); ReleaseWireframe(null); ReleaseSurfaceText(null); ReleaseTransformGizmo(null); ReleaseMeasurement(null); ReleaseMeasureSolids(null); ReleaseRotateRings(null); ReleaseFlattenPlanes(null); ReleaseCutPlane(null); ReleaseStretchPlanes(null); ReleasePaint(null); ReleasePlateControls(null); ReleaseBed(null); ReleaseSelection(null); ReleaseSilhouette(null); ReleaseWipeTower(null); ReleaseToolhead(null); ReleaseMsaa(null); msaaUnavailable = false; program = vertexBuffer = vertexArray = depthBuffer = 0; depthWidth = depthHeight = 0; dirty = true; ForgetSceneUpload(); }

    private void Release(GlInterface gl)
    {
        ReleasePreviewContext(lost: false);
        ReleaseDecalPreview(gl);
        ReleaseDecalSolid(gl);
        ReleaseWireframe(gl);
        ReleaseSurfaceText(gl);
        ReleaseTransformGizmo(gl);
        ReleaseCutPlane(gl);
        ReleaseStretchPlanes(gl);
        ReleaseMeasurement(gl);
        ReleaseMeasureSolids(gl);
        ReleaseRotateRings(gl);
        ReleaseFlattenPlanes(gl);
        ReleasePlateControls(gl);
        ReleaseBed(gl);
        ReleaseSelection(gl);
        ReleaseSilhouette(gl);
        ReleaseWipeTower(gl);
        ReleaseToolhead(gl);
        ReleasePaint(gl);
        ReleaseMsaa(gl);
        if (vertexBuffer != 0) gl.DeleteBuffer(vertexBuffer);
        if (vertexArray != 0) gl.DeleteVertexArray(vertexArray);
        if (depthBuffer != 0) gl.DeleteRenderbuffer(depthBuffer);
        if (program != 0) gl.DeleteProgram(program);
        program = vertexBuffer = vertexArray = depthBuffer = 0;
        depthWidth = depthHeight = 0;
        ForgetSceneUpload();
    }
}
