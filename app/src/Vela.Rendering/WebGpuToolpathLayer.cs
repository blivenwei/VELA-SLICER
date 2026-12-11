using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Vela.Contracts;
using Vela.Rendering.WebGpu;
using Vela.Rendering.WebGpu.PreviewModel;

namespace Vela.Rendering;

/// <summary>Experimental WebGPU toolpath preview: owns the preview (summary, steps, colours) and renders offscreen on its own thread;
/// the read-back frame is a premultiplied bitmap over the GL viewport, which still draws the bed. Input passes through to the viewport.
/// Any WebGPU failure makes it unavailable for good; the viewport then loads the native GLES preview instead.</summary>
public sealed class WebGpuToolpathLayer : Avalonia.Controls.Control, IToolpathPresenter, IDisposable
{
    /// <summary>VELA_PREVIEW_WEBGPU=1 (tubes) or =libvgcode (the GLES look) opts in; anything else keeps GLES only.</summary>
    public static PreviewGeometry? RequestedGeometry => Environment.GetEnvironmentVariable("VELA_PREVIEW_WEBGPU") switch
    { "1" or "tubes" => PreviewGeometry.Tubes, "libvgcode" => PreviewGeometry.Libvgcode, _ => null };

    private readonly PreviewGeometry geometry;
    private readonly string? fault = Environment.GetEnvironmentVariable("VELA_TEST_WEBGPU_FAULT");
    private readonly Thread thread;
    private readonly AutoResetEvent wake = new(false);
    private readonly ConcurrentQueue<(long Version, Action<Scene> Apply)> commands = new();
    private readonly object commandGate = new();
    private readonly object frameGate = new();
    private (CameraFrame Camera, int Width, int Height, CameraBounds? Bed)? request;
    private long requestSequence;
    private volatile bool stopping, failed, visible, presentationSuspended;
    private TaskCompletionSource? suspensionCompletion;
    private bool clearRequested;
    private readonly Dictionary<string, (long Version, Action<Scene> Apply)> suspendedUpdates = [];

    /// <summary>Requests a pause; use SuspendPresentationAsync to await the render-thread boundary.</summary>
    public void SuspendPresentation()
    {
        lock (commandGate)
        {
            presentationSuspended = true;
            suspensionCompletion ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (failed || stopping) suspensionCompletion.TrySetResult();
        }
        wake.Set();
    }

    public Task SuspendPresentationAsync(CancellationToken ct = default)
    {
        SuspendPresentation();
        lock (commandGate) return suspensionCompletion!.Task.WaitAsync(ct);
    }

    public void ResumePresentation()
    {
        lock (commandGate)
        {
            foreach (var update in suspendedUpdates.Values.OrderBy(update => update.Version))
                commands.Enqueue((Interlocked.Increment(ref sceneVersion), update.Apply));
            suspendedUpdates.Clear();
            commands.Enqueue((Interlocked.Increment(ref sceneVersion), scene => scene.SummaryDirty = scene.Summary is not null));
            presentationSuspended = false;
            suspensionCompletion?.TrySetCanceled();
            suspensionCompletion = null;
        }
        lock (frameGate) requestSequence++;
        wake.Set();
    }
    private long sceneVersion, presentedSceneVersion = -1, loadGeneration, presentedLoad;
    private WriteableBitmap? bitmap;
    private CameraFrame? displayed;
    private long presentedFrames;
    private byte[]? returned;
    private Action? pendingShow;
    private WgpuDevice? gpu;
    private PreviewQuality quality, automaticQuality;
    // Quality: VELA_PREVIEW_WEBGPU_QUALITY=low|medium|high|ultra; default ultra on a discrete GPU, low otherwise.
    private PreviewQuality? requestedQuality = Environment.GetEnvironmentVariable("VELA_PREVIEW_WEBGPU_QUALITY")?.ToLowerInvariant() switch
    {
        "low" => PreviewQuality.Low, "medium" => PreviewQuality.Medium, "high" => PreviewQuality.High, "ultra" => PreviewQuality.Ultra, _ => null
    };
    /// <summary>Whether a frame casts shadows (on the toolpaths and the bed): from medium quality, and only in the surface
    /// styles (smooth, matte, clay, realistic and user styles). The layers style is read by its line-type colours and draws
    /// no cast shadows, as Bambu Studio 2.9.2.62 and OrcaSlicer 2.5 (realistic view off by default) draw their G-code preview:
    /// a shadow made part of a top surface dark red beside the light red of the rest (owner 12-09: a sled's seat split along
    /// the backrest's outline, and a large shadow across the bed).</summary>
    public static bool CastsShadows(PreviewStyle style, PreviewQuality effects) => style != PreviewStyle.Layers && effects >= PreviewQuality.Medium;
    private bool occlusionCulling = true;   // VELA_PREVIEW_WEBGPU_OCCLUSION=0 turns it off
    private bool refinePending;
    private long reducedFrames;
    public long ReducedFrames => Interlocked.Read(ref reducedFrames);
    private double fullFrameMs;
    private long lastRequestAt;
    private double requestGapMs = double.MaxValue;
    private WebGpuPreviewRenderer? renderer;

    public event Action<string>? Diagnostic;
    public event Action<string>? Unavailable;
    public event Action? FrameChanged;
    public event Action<JsonElement>? SummaryChanged;
    public ConcurrentQueue<double> FrameLatencies { get; } = new();
    public ConcurrentQueue<double> PublishTimes { get; } = new();

    public WebGpuToolpathLayer(PreviewGeometry geometry)
    {
        this.geometry = geometry;
        IsHitTestVisible = false;
        thread = new Thread(Run) { IsBackground = true, Name = "WebGPU preview" };
        thread.Start();
    }

    public bool Available => !failed && !stopping;
    /// <summary>A frame of the loaded preview is on screen. A slider or legend change keeps showing the previous frame until
    /// the new one arrives.</summary>
    public bool Presenting => !failed && !presentationSuspended && visible && displayed is not null
        && Volatile.Read(ref presentedLoad) == Volatile.Read(ref loadGeneration) && Volatile.Read(ref loadGeneration) > 0;
    public long SceneVersion => Volatile.Read(ref sceneVersion);
    public long PresentedVersion => Volatile.Read(ref presentedSceneVersion);
    public CameraFrame? DisplayedCamera => displayed;
    public long PresentedFrames => Interlocked.Read(ref presentedFrames);
    public bool Visible { set { visible = value; Dispatcher.UIThread.Post(InvalidateVisual); } }

    private sealed class Scene
    {
        public PathVertices? Path;
        public ViewState? View;
        public PreviewSummary? Summary;
        public uint ViewTypeId = (uint)ViewType.FeatureType;
        public uint[] Tools = [], ColorPrints = [];
        public bool ColorsDirty, RangeDirty, SummaryDirty;
        public long Generation;
        public uint SilkMask;
        public PreviewStyle Style;
        public PreviewStyleParameters? Look;
        // the preview player: in-progress move (vertex < 0: none) and head
        public long TailVertex = -1;
        public float TailFraction;
        public bool TailDirty;
        public Vector3? Head;
        public Vector3 HeadColor;
        public float HeadAlpha;
        public NozzleDot? Dot;
        // the live print view: resume marker and hidden lines
        public Vector3? Marker;
        public IReadOnlyList<MarkerRing> MarkerRings = [];
        public (int First, int Last)[] Hidden = [];
        public bool HiddenDirty;
    }

    public Task<JsonElement> LoadAsync(PreviewRenderRequest source, CancellationToken cancellationToken = default)
    {
        var generation = Interlocked.Increment(ref loadGeneration);
        var loaded = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (failed) loaded.SetException(new WebGpuUnavailableException(ErrorCode.NativeUnavailable, "WebGPU preview unavailable"));
        // A failure propagates to Run, which marks the presenter unavailable before it fails the pending loads, so the
        // viewport's continuation always sees Available == false and loads the native preview.
        else Enqueue(scene => loaded.TrySetResult(LoadScene(scene, source, generation)), loaded);
        return loaded.Task.WaitAsync(cancellationToken);
    }

    private JsonElement LoadScene(Scene scene, PreviewRenderRequest source, long generation)
    {
        void Stage(PreviewLoadStage stage)
        {
            try { source.LoadProgress?.Invoke(stage); }
            catch (Exception ex) { Diagnostic?.Invoke("preview load progress: " + ex.Message); }
        }
        if (renderer is null) Stage(PreviewLoadStage.PreparingView);
        EnsureRenderer();
        Stage(PreviewLoadStage.Reading);
        scene.Path = null; scene.View = null; scene.Summary = null; scene.Generation = generation;
        scene.TailVertex = -1; scene.TailDirty = false;
        scene.Hidden = []; scene.HiddenDirty = false;
        renderer?.Unload();   // the previous preview's buffers go before the new file is read, not after
        if (fault == "upload") throw new WebGpuUnavailableException(ErrorCode.InternalError, "test hook VELA_TEST_WEBGPU_FAULT=upload");
        var clock = Stopwatch.StartNew();
        scene.Tools = VertexColors.Palette(source.ToolRgb); scene.ColorPrints = VertexColors.Palette(source.ColorPrintRgb);
        scene.SilkMask = 0;
        if (source.ToolSilk is { } silk) for (var t = 0; t < Math.Min(32, silk.Length); t++) if (silk[t]) scene.SilkMask |= 1u << t;
        var path = PathVertices.Load(source.Path, scene.Tools.Length, scene.ColorPrints.Length);
        var view = new ViewState(path) { SpiralVase = source.SpiralVase };
        scene.ViewTypeId = (uint)ViewType.FeatureType;
        var loaded = clock.Elapsed.TotalMilliseconds;
        scene.Path = path; scene.View = view;
        Stage(PreviewLoadStage.Uploading);
        var colors = Colors(scene);
        var colored = clock.Elapsed.TotalMilliseconds;
        renderer!.Upload(path, colors);   // queued; the first frame runs after the writes, no wait here
        var uploaded = clock.Elapsed.TotalMilliseconds;
        Stage(PreviewLoadStage.Summarizing);
        scene.Summary = new PreviewSummary(path) { Tools = scene.Tools, ColorPrints = scene.ColorPrints, SpiralVase = source.SpiralVase };
        scene.RangeDirty = true; scene.ColorsDirty = false; scene.SummaryDirty = false;
        var summary = SummaryJson(scene);
        // the previous preview's arrays and the load garbage are large objects: compacted now (~30 ms) rather than in a
        // later full collection in the middle of a slider drag
        System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect();
        Diagnostic?.Invoke($"WebGPU preview: {path.Count} vertices, read {loaded:0} ms, colours {colored - loaded:0} ms, upload {uploaded - colored:0} ms, "
            + $"summary {clock.Elapsed.TotalMilliseconds - uploaded:0} ms");
        return summary;
    }

    private static JsonElement SummaryJson(Scene scene) =>
        JsonDocument.Parse(scene.Summary!.ToJson(scene.View!, scene.ViewTypeId).ToJsonString()).RootElement.Clone();

    public void Clear()
    {
        Diagnostic?.Invoke("WebGPU preview cleared (load " + Interlocked.Increment(ref loadGeneration) + ")");
        // the GPU buffers go now: an empty viewport must not hold a large preview's memory until the next slice
        lock (commandGate)
        {
            commands.Clear(); suspendedUpdates.Clear();
            foreach (var load in pendingLoads) load.TrySetCanceled();
            pendingLoads.Clear(); clearRequested = true;
        }
        wake.Set();
        PresentingChanged();
    }
    public void SetViewType(uint value) => Enqueue(scene => { scene.ViewTypeId = value; scene.ColorsDirty = true; scene.SummaryDirty = true; }, key: "view-type");
    // Visibility changes the colour ranges (update_color_ranges), hence the colours too.
    public void SetRoleVisible(uint nativeRole, bool value) => Enqueue(scene =>
    { scene.View?.SetRoleVisible(PathVertices.MapRole((PreviewRole)nativeRole), value); scene.RangeDirty = scene.ColorsDirty = scene.SummaryDirty = true; }, key: "role:" + nativeRole);
    public void SetOptionVisible(uint option, bool value) => Enqueue(scene =>
    {
        if (option < (uint)OptionType.Count) scene.View?.SetOptionVisible((OptionType)option, value);
        scene.RangeDirty = scene.ColorsDirty = scene.SummaryDirty = true;
    }, key: "option:" + option);
    public void SetLayerRange(ulong first, ulong last) => Enqueue(scene =>
    { scene.View?.SetLayerRange((uint)Math.Min(first, uint.MaxValue), (uint)Math.Min(last, uint.MaxValue)); scene.RangeDirty = scene.SummaryDirty = true; }, key: "layer-range");
    /// <summary>Flattened tops on the top visible layer (on by default). The live print view turns them off: its top layer is the one
    /// being printed, and flattening it hides the lines being laid.</summary>
    public bool FlatTops { get; init; } = true;
    public bool SupportsStyles => geometry == PreviewGeometry.Tubes;
    public void SetStyle(PreviewStyle style, PreviewStyleParameters? look = null) => Enqueue(scene =>
    {
        if (scene.Style != style || scene.Look != look) Diagnostic?.Invoke("WebGPU preview style " + style + (look is null ? "" : " (custom parameters)"));
        scene.Style = style; scene.Look = look;
    }, key: "style");
    // the quality is read by the render thread only, so it is set there, in order with the other commands
    public void SetQuality(PreviewQuality? value) => Enqueue(_ =>
    {
        requestedQuality = value;
        var next = value ?? automaticQuality;
        if (next != quality) Diagnostic?.Invoke("WebGPU preview quality " + next + (value is null ? " (automatic)" : ""));
        quality = next;
    }, key: "quality");
    public void SetStepRange(ulong first, ulong last) => Enqueue(scene =>
    {
        if (first <= uint.MaxValue && last <= uint.MaxValue) scene.View?.SetStepRange((uint)first, (uint)last);
        scene.RangeDirty = scene.SummaryDirty = true;
    }, key: "step-range");

    public void SetToolhead(Vector3? nozzle, Vector3 color, float alpha, NozzleDot? dot) => Enqueue(scene =>
    { scene.Head = nozzle; scene.HeadColor = color; scene.HeadAlpha = alpha; scene.Dot = dot; }, key: "toolhead");
    public void SetPlaybackTail(long vertex, float fraction) => Enqueue(scene =>
    { scene.TailVertex = vertex; scene.TailFraction = fraction; scene.TailDirty = true; }, key: "tail");
    public void SetMarker(Vector3? at, IReadOnlyList<MarkerRing> rings)
    {
        var copy = rings.ToArray();
        Enqueue(scene => { scene.Marker = at; scene.MarkerRings = copy; }, key: "marker");
    }
    public void SetHiddenRecords(IReadOnlyList<(long First, long Last)> lines)
    {
        var ranges = lines.Where(r => r.Last >= r.First && r.Last >= 0 && r.First <= int.MaxValue)
            .Select(r => ((int)Math.Max(0, r.First), (int)Math.Min(int.MaxValue, r.Last))).ToArray();
        Enqueue(scene => { scene.Hidden = ranges; scene.HiddenDirty = true; }, key: "hidden");
    }

    private void PresentingChanged() => Dispatcher.UIThread.Post(() => { InvalidateVisual(); FrameChanged?.Invoke(); });

    public bool RequestFrame(CameraFrame camera, int width, int height, CameraBounds? bed)
    {
        if (failed || stopping || presentationSuspended) return false;
        lock (frameGate)
        {
            if (request is { } current && current.Camera.View == camera.View && current.Camera.Projection == camera.Projection
                && current.Width == width && current.Height == height && current.Bed == bed) return false;
            request = (camera, width, height, bed);
            requestSequence++;
            // the gap between camera requests (UI side), not between renders: a slow frame must not look like a pause
            var now = Stopwatch.GetTimestamp();
            requestGapMs = lastRequestAt == 0 ? double.MaxValue : Stopwatch.GetElapsedTime(lastRequestAt, now).TotalMilliseconds;
            lastRequestAt = now;
        }
        wake.Set();
        return true;
    }

    /// <summary>The version is taken and the command queued under one lock, so the render thread always sees a command
    /// together with the version it carries. After a permanent failure nothing is queued any more (a load is failed).</summary>
    private void Enqueue(Action<Scene> command, TaskCompletionSource<JsonElement>? load = null, string? key = null)
    {
        lock (commandGate)
        {
            if (failed || stopping)
            {
                load?.TrySetException(new WebGpuUnavailableException(ErrorCode.NativeUnavailable, "WebGPU preview unavailable"));
                return;
            }
            if (presentationSuspended && key is not null)
            {
                // Preserve relative order when layer/step setters interact, while replacing repeated keys.
                suspendedUpdates[key] = (Interlocked.Increment(ref sceneVersion), command);
            }
            else commands.Enqueue((Interlocked.Increment(ref sceneVersion), command));
            if (load is not null) pendingLoads.Add(load);
        }
        wake.Set();
    }
    private readonly List<TaskCompletionSource<JsonElement>> pendingLoads = [];

    private static uint[] Colors(Scene scene) =>
        VertexColors.Compute(scene.Path!, (ViewType)scene.ViewTypeId, scene.Tools, scene.ColorPrints, scene.View!.RoleVisible, scene.View.OptionVisible);

    private void EnsureRenderer()
    {
        if (renderer is not null) return;
        // Creating a prepare workspace, clearing it or acknowledging tab suspension must not initialize
        // a preview device. This runs on the owned render thread only when a real preview is loaded.
        if (fault == "device") throw new WebGpuUnavailableException(ErrorCode.NativeUnavailable, "test hook VELA_TEST_WEBGPU_FAULT=device");
        var clock = Stopwatch.StartNew();
        gpu = WgpuDevice.Create(TimeSpan.FromSeconds(10), 0);
        var deviceMs = clock.Elapsed.TotalMilliseconds;
        renderer = new WebGpuPreviewRenderer(gpu, message => Diagnostic?.Invoke(message));
        renderer.SetToolheadMesh(SceneViewport.BuildToolheadGeometry(Vector3.One));   // white: tinted per frame
        renderer.SetNozzleDotMesh(SceneViewport.BuildNozzleDotGeometry(Vector3.One, 1));   // 1 mm across: scaled per frame
        var rendererMs = clock.Elapsed.TotalMilliseconds - deviceMs;
        // automatic: ultra on a discrete GPU, low otherwise until integrated GPUs are measured
        automaticQuality = gpu.Capabilities["adapterType"]?.ToString() == "DiscreteGpu" ? PreviewQuality.Ultra : PreviewQuality.Low;
        quality = requestedQuality ?? automaticQuality;
        occlusionCulling = Environment.GetEnvironmentVariable("VELA_PREVIEW_WEBGPU_OCCLUSION") != "0";
        Diagnostic?.Invoke("WebGPU preview device: " + gpu.Capabilities.ToJsonString() + "; quality " + quality + "; occlusion culling " + occlusionCulling
            + $"; initialized on first preview in {clock.Elapsed.TotalMilliseconds:0} ms"
            + $" (device {deviceMs:0} ms, renderer {rendererMs:0} ms)");
    }

    private void Run()
    {
        var scene = new Scene();
        byte[] pixels = [];
        long renderedSequence = -1, renderedScene = -1, applied = 0, framesRendered = 0;
        try
        {
            while (!stopping)
            {
                // A frame drawn at interactive quality is refined once nothing changed for 200 ms.
                var woken = wake.WaitOne(!presentationSuspended && refinePending ? 200 : Timeout.Infinite);
                if (stopping) break;
                lock (commandGate)
                {
                    if (clearRequested)
                    {
                        scene.Path = null; scene.View = null; scene.Summary = null; renderer?.Unload();
                        clearRequested = false; refinePending = false; renderedScene = -1;
                    }
                    if (presentationSuspended)
                    {
                        refinePending = false;
                        suspensionCompletion?.TrySetResult();
                        continue;
                    }
                }
                var refine = !woken && refinePending;
                while (!presentationSuspended && commands.TryDequeue(out var command)) { command.Apply(scene); applied = command.Version; }
                if (presentationSuspended) { wake.Set(); continue; }
                lock (commandGate) pendingLoads.RemoveAll(load => load.Task.IsCompleted);
                var version = applied;
                if (scene.Path is null || scene.View is null || renderer is null) { renderedScene = -1; continue; }
                if (scene.ColorsDirty) { renderer.UpdateColors(Colors(scene)); scene.ColorsDirty = false; }
                if (scene.RangeDirty || scene.TailDirty)
                {
                    var (first, last) = scene.View.SegmentRange();
                    // the player's in-progress line: the range ends at its vertex, moved to the head's position, so the move
                    // grows in the toolpaths' own pipeline, colour and style (the sliders only step whole G-code lines)
                    if (scene.TailVertex > 0 && scene.TailVertex < scene.Path.Count)
                    {
                        renderer.SetTail(scene.Path, (int)scene.TailVertex, scene.TailFraction);
                        if (scene.TailVertex >= first) last = (uint)scene.TailVertex;
                    }
                    else renderer.ClearTail(scene.Path);
                    renderer.SetRange(first, last, scene.View.LayerRange.Max);
                    if (scene.RangeDirty)
                    {
                        var roles = 0u;
                        for (var r = 0; r < scene.View.RoleVisible.Length; r++) if (scene.View.RoleVisible[r]) roles |= 1u << r;
                        renderer.SetVisibility(roles, scene.View.OptionVisible[(int)OptionType.Travels], scene.View.OptionVisible[(int)OptionType.Wipes]);
                        renderer.SetOptions(scene.View.OptionVertices());
                    }
                    scene.RangeDirty = scene.TailDirty = false;
                }
                if (scene.HiddenDirty) { renderer.SetHidden(scene.Path, scene.Hidden); scene.HiddenDirty = false; }
                renderer.SetToolhead(scene.Head, scene.HeadColor, scene.HeadAlpha);
                renderer.SetNozzleDot(scene.Dot?.Color ?? default, scene.Dot?.Diameter ?? 0);
                renderer.SetMarker(scene.Marker, scene.MarkerRings);
                // The frame comes first, the summary (steps, legend times) after it, while the UI thread shows the frame: a
                // slider move reaches the screen without waiting for the summary.
                void PublishSummary()
                {
                    if (!scene.SummaryDirty) return;
                    scene.SummaryDirty = false;
                    var summary = SummaryJson(scene);
                    Dispatcher.UIThread.Post(() => { if (!presentationSuspended && !stopping) SummaryChanged?.Invoke(summary); });
                }
                (CameraFrame Camera, int Width, int Height, CameraBounds? Bed) target = default; long sequence = 0;
                bool haveRequest;
                lock (frameGate) { haveRequest = request is not null; if (haveRequest) { target = request!.Value; sequence = requestSequence; } }
                if (!haveRequest || (sequence == renderedSequence && version == renderedScene && !refine)) { PublishSummary(); continue; }
                // Progressive quality, camera drags only: when a full-quality frame takes over 50 ms (very large previews or windows) and the camera
                // moves quickly, draw without shadows and ambient occlusion and refine when it stops. Slider and legend changes always keep every
                // effect (they must not drop out while scrubbing the layers).
                var cameraOnly = version == renderedScene && sequence != renderedSequence;
                double gap;
                lock (frameGate) gap = requestGapMs;
                var interactive = !refine && cameraOnly && quality > PreviewQuality.Low && fullFrameMs > 50 && gap < 150;
                var effects = interactive ? PreviewQuality.Low : quality;
                if (fault == "render" || (fault == "render-late" && ++framesRendered > 40))
                    throw new WebGpuUnavailableException(ErrorCode.InternalError, "test hook VELA_TEST_WEBGPU_FAULT=" + fault);
                var started = Stopwatch.GetTimestamp();
                if (pixels.Length != target.Width * target.Height * 4) pixels = new byte[target.Width * target.Height * 4];
                renderer.Render(target.Width, target.Height, target.Camera.View, target.Camera.Projection,
                    target.Bed?.Minimum ?? Vector3.Zero, target.Bed?.Maximum ?? Vector3.Zero,
                    new PreviewRenderSettings(geometry, true, FlatTops, 4, false, true, BedDepthOnly: target.Bed is not null,
                        Shadows: CastsShadows(scene.Style, effects), AmbientOcclusion: effects >= PreviewQuality.High,
                        Materials: effects >= PreviewQuality.Ultra, SilkMask: scene.SilkMask, Style: scene.Style, Look: scene.Look,
                        Occlusion: occlusionCulling && geometry == PreviewGeometry.Tubes), pixels);   // libvgcode mode stays the plain GLES pipeline
                renderedSequence = sequence; renderedScene = version;
                refinePending = interactive;
                if (interactive) Interlocked.Increment(ref reducedFrames);
                if (!interactive && quality > PreviewQuality.Low)
                {
                    var ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    fullFrameMs = fullFrameMs == 0 ? ms : 0.7 * fullFrameMs + 0.3 * ms;
                }
                var frame = pixels;
                pixels = [];   // the UI thread owns this buffer until it hands it back
                var generation = scene.Generation;
                lock (frameGate) { pendingShow = () => Show(frame, target.Camera, target.Width, target.Height, version, generation, started); Monitor.PulseAll(frameGate); }
                Dispatcher.UIThread.Post(RunPendingShow);
                PublishSummary();
                lock (frameGate) while (!stopping && returned is null) Monitor.Wait(frameGate, 200);
                lock (frameGate) { pixels = returned ?? new byte[target.Width * target.Height * 4]; returned = null; }
            }
        }
        catch (Exception ex)
        {
            var message = ex is WebGpuUnavailableException w ? w.ErrorCode + ": " + w.Message : ErrorCode.InternalError + ": " + ex.GetType().Name + ": " + ex.Message;
            lock (commandGate)
            {
                failed = true;
                commands.Clear();
                foreach (var load in pendingLoads) load.TrySetException(new WebGpuUnavailableException(ErrorCode.NativeUnavailable, message));
                pendingLoads.Clear();
            }
            Dispatcher.UIThread.Post(() => { InvalidateVisual(); Unavailable?.Invoke(message); FrameChanged?.Invoke(); });
        }
        finally
        {
            lock (commandGate) suspensionCompletion?.TrySetResult();
            try { renderer?.Dispose(); gpu?.Dispose(); } catch (Exception ex) { Diagnostic?.Invoke("WebGPU release: " + ex.Message); }
        }
    }

    private void RunPendingShow()
    {
        Action? show;
        lock (frameGate) { show = pendingShow; pendingShow = null; }
        show?.Invoke();
    }

    /// <summary>Called by the viewport in its frame right after a camera request: waits (UI thread only, bounded) for that
    /// frame and puts it on screen in the same pass, so the toolpaths follow the camera without an extra frame.</summary>
    public void WaitForFrame(TimeSpan timeout)
    {
        if (failed || presentationSuspended || !Dispatcher.UIThread.CheckAccess()) return;
        var deadline = Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * Stopwatch.Frequency);
        lock (frameGate)
            while (pendingShow is null && !failed && !stopping)
            {
                var left = deadline - Stopwatch.GetTimestamp();
                if (left <= 0) break;
                Monitor.Wait(frameGate, TimeSpan.FromSeconds((double)left / Stopwatch.Frequency));
            }
        RunPendingShow();
    }

    private unsafe void Show(byte[] frame, CameraFrame camera, int width, int height, long version, long generation, long started)
    {
        try
        {
            if (failed || stopping || presentationSuspended || generation != Volatile.Read(ref loadGeneration)) return;
            var scaling = Avalonia.Controls.TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
            if (bitmap is null || bitmap.PixelSize.Width != width || bitmap.PixelSize.Height != height)
            {
                bitmap?.Dispose();
                bitmap = new WriteableBitmap(new PixelSize(width, height), new Avalonia.Vector(96 * scaling, 96 * scaling), PixelFormat.Bgra8888, AlphaFormat.Premul);
            }
            var publish = Stopwatch.GetTimestamp();
            using (var target = bitmap.Lock())
            {
                fixed (byte* source = frame)
                    for (var y = 0; y < height; y++)
                        System.Buffer.MemoryCopy(source + y * width * 4, (byte*)target.Address + y * target.RowBytes, target.RowBytes, width * 4);
            }
            PublishTimes.Enqueue(Stopwatch.GetElapsedTime(publish).TotalMilliseconds);
            while (PublishTimes.Count > 512) PublishTimes.TryDequeue(out _);
            displayed = camera;
            if (Volatile.Read(ref presentedLoad) != generation)
                Diagnostic?.Invoke($"WebGPU preview: first frame of load {generation} on screen ({width}x{height} px, {Stopwatch.GetElapsedTime(started).TotalMilliseconds:0} ms)");
            Volatile.Write(ref presentedLoad, generation);
            Interlocked.Increment(ref presentedFrames);
            Volatile.Write(ref presentedSceneVersion, version);
            FrameLatencies.Enqueue(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            while (FrameLatencies.Count > 512) FrameLatencies.TryDequeue(out _);
            InvalidateVisual();
            FrameChanged?.Invoke();
        }
        finally
        {
            lock (frameGate) { returned = frame; Monitor.PulseAll(frameGate); }
        }
    }

    public unsafe (byte[] Pixels, int Width, int Height)? CopyPresentedFrame()
    {
        if (bitmap is null || !Presenting) return null;
        using var locked = bitmap.Lock();
        int width = bitmap.PixelSize.Width, height = bitmap.PixelSize.Height;
        var pixels = new byte[width * height * 4];
        fixed (byte* target = pixels)
            for (var y = 0; y < height; y++)
                System.Buffer.MemoryCopy((byte*)locked.Address + y * locked.RowBytes, target + y * width * 4, width * 4, width * 4);
        return (pixels, width, height);
    }

    public override void Render(DrawingContext context)
    {
        if (bitmap is null || !Presenting) return;
        // the source rectangle is in bitmap pixels, not DIPs
        context.DrawImage(bitmap, new Rect(0, 0, bitmap.PixelSize.Width, bitmap.PixelSize.Height), new Rect(Bounds.Size));
    }

    public void Dispose()
    {
        lock (commandGate)
        {
            stopping = true;
            foreach (var load in pendingLoads) load.TrySetCanceled();
            pendingLoads.Clear();
        }
        wake.Set();
        lock (frameGate) Monitor.PulseAll(frameGate);
        thread.Join(TimeSpan.FromSeconds(5));
        bitmap?.Dispose();
    }
}
