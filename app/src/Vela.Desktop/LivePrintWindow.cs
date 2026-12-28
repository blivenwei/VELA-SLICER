using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Vela.Application;
using Vela.Application.Device;
using Vela.Application.Diagnostics;
using Vela.Application.Preview;
using Vela.Application.Upload;
using Vela.Contracts;
using Vela.Rendering;
namespace Vela.Desktop;

/// <summary>What the live print window needs from the workspace for the file the printer prints.</summary>
internal sealed record LivePrintSource(UploadedPrintSource Upload, PreviewRenderRequest Request, GcodeFileEntry? Stamp);

/// <summary>The printer camera beside a preview that follows the print (no seeking). One per workspace; the workspace pushes camera
/// frames (<see cref="ShowFrame"/>) and resolves the printed file (<see cref="Resolve"/>).</summary>
internal sealed class LivePrintWindow : Window
{
    private readonly SceneViewport viewport = new();
    internal SceneViewport Viewport => viewport;
    internal ToolheadPlayerBar Player => overlay.Player;
    private readonly WebGpuToolpathLayer? webGpu;
    private readonly PreviewOverlay overlay;
    private readonly Image video = new() { Stretch = Stretch.Uniform };
    private readonly TextBlock videoMessage = new() { Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center };
    private readonly Button startCamera = new() { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8, 0, 0) };
    private readonly Border waitBar;
    private readonly TextBlock waitText = new() { Foreground = Brushes.White, FontSize = 14, FontWeight = FontWeight.SemiBold };
    private readonly TextBlock notice = new() { Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap, FontSize = 13 };
    private readonly Border noticeCard;
    private readonly DispatcherTimer frameTimer = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
    private readonly PrinterAddress printer;
    private readonly Vela.Application.Device.Agents.ILivePrintFeed statusFeed;
    private readonly Vela.Application.Device.Agents.ILivePrintFileLookup files;
    // the resume marker's breathing halo, only while the marker shows
    private readonly ResumeMarkerPulse pulse = new();
    internal ResumeMarkerPulse Pulse => pulse;
    private int appliedHidden;
    private readonly LiveExcludeBacklog backlog = new();
    private readonly Button cameraView = new() { Name = "LiveCameraView", MinWidth = 42, MinHeight = 36, Padding = new Thickness(0), Background = Brushes.Transparent,
        HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(ViewNavigator.CubeSize + 8 + 46, 0, 0, 20) };
    private bool cameraViewAvailable = true;
    private bool firstReading;
    private readonly Func<string, LivePrintSource?> resolve;
    private readonly Action<SceneViewport> configureBed;
    private Bitmap? frame;
    private string? fileName;
    private long generation;
    private LivePrintFollower? follower;
    private ToolheadPlayback? model;
    private LivePrintSource? source;
    private byte[] toolRgb = [];
    private DateTime nextStampCheck;
    private long stampSequence;
    private bool closed, loading;
    private CancellationTokenSource loadCancel = new();
    private readonly Dictionary<int, string> lineCache = [];
    private readonly HashSet<int> lineReads = [];
    // VELA_TEST_LIVE_PRINT: one log line a second with the frame (the real-desktop check reads them)
    private readonly bool traceFrames = Environment.GetEnvironmentVariable(MainWindow.LivePrintTestVariable) == "1";
    private DateTime nextTrace;

    public Func<string, LivePrintSource?> Resolve => resolve;
    public PrinterAddress Printer => printer;
    public event Action? CameraStartRequested;
    private readonly Button skipParts = new() { Name = "LiveSkipParts", MinWidth = 42, MinHeight = 36, Padding = new Thickness(0), Background = Brushes.Transparent,
        HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(ViewNavigator.CubeSize + 8 + 92, 0, 0, 20), IsEnabled = false };
    /// <summary>The part of the running print under a point of the 3D view (the printer's name), null for none.</summary>
    internal Func<Point, string?>? PartAt { get; set; }
    /// <summary>Skip parts was asked for: with the part right-clicked, or null from the button.</summary>
    public event Action<string?>? SkipPartsRequested;
    internal ContextMenu? PartMenu { get; private set; }

    /// <summary>Whether parts can be skipped now; <paramref name="reason"/> says why not.</summary>
    public void SetSkipParts(bool allowed, string? reason)
    {
        skipParts.IsEnabled = allowed;
        skipParts.Opacity = allowed ? 1 : 0.45;
        ToolTip.SetTip(skipParts, allowed ? LocalText.Get("Skip parts") : reason);
        ToolTip.SetShowOnDisabled(skipParts, true);
    }

    private void OpenPartMenu(Point at)
    {
        if (closed || !skipParts.IsEnabled || PartAt?.Invoke(at) is not { } part) return;
        var item = new MenuItem { Name = "LiveSkipThisPart", Header = LocalText.Get("Skip this part…") };
        item.Click += (_, _) => SkipPartsRequested?.Invoke(part);
        PartMenu = new ContextMenu { Items = { item } };
        PartMenu.Open(viewport);
    }

    public LivePrintWindow(PrinterAddress printer, Func<string, LivePrintSource?> resolve, Action<SceneViewport> configureBed)
    {
        this.printer = printer; this.resolve = resolve; this.configureBed = configureBed;
        Title = LocalText.Get("Live print view"); Name = "LivePrintWindow"; Width = 1280; Height = 720; MinWidth = 800; MinHeight = 450;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; FontFamily = ShellStyles.SourceFont; FontSize = 12;
        viewport.ShowToolpaths = true;
        if (AppPreferences.Loaded is { } view) MainWindow.ApplyViewPreferences(viewport, view);
        var scene = new Grid { ClipToBounds = true };
        scene.Children.Add(viewport);
        if (WebGpuToolpathLayer.RequestedGeometry is { } geometry)
        {
            // the layer being printed is the top one: flattening it would hide the lines being laid
            webGpu = new WebGpuToolpathLayer(geometry) { FlatTops = false };
            webGpu.Diagnostic += message => AppLog.Info("webgpu", "live view: " + message);
            webGpu.Unavailable += message => AppLog.Error("webgpu", "live view: WebGPU preview stopped, GLES toolpaths take over: " + message);
            viewport.ToolpathPresenter = webGpu;
            scene.Children.Add(webGpu);
        }
        overlay = new PreviewOverlay(viewport, follow: true) { IsVisible = false };
        // the opaque nozzle dot at the head's tip, in the colour of the filament the record prints with
        overlay.Player.DotColor = ToolColor;
        scene.Children.Add(overlay);
        // the main preview's camera controls: the mouse, Lix's 3D navigator with its view faces and the zoom-to-fit button, as
        // MainWindow builds them. Following never moves the camera.
        scene.Children.Add(new ViewNavigator(viewport) { Name = "LiveViewNavigator", Localize = label => LocalText.Get(label, "Camera View"),
            Margin = new Thickness(-17, 0, 0, -7) });
        var fit = new Button { Name = "LiveZoomToFit", Content = ShellStyles.Icon("fit_camera", 32), MinWidth = 42, MinHeight = 36, Padding = new Thickness(0),
            Background = Brushes.Transparent, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(ViewNavigator.CubeSize + 8, 0, 0, 20) };
        fit.Classes.Add("tool");
        ToolTip.SetTip(fit, LocalText.Get("Zoom to fit"));
        fit.Click += (_, _) => viewport.FitScene();
        scene.Children.Add(fit);
        // the camera view preset: the view the window opens with, and this button jumps back to it directly
        cameraView.Content = ShellStyles.Icon("monitor_camera", 30);
        cameraView.Classes.Add("tool");
        ToolTip.SetTip(cameraView, LocalText.Get("Camera view"));
        cameraView.Click += (_, _) => ShowCameraView();
        scene.Children.Add(cameraView);
        skipParts.Content = ShellStyles.Icon("print_control_partskip", 26);
        skipParts.Classes.Add("tool");
        skipParts.Click += (_, _) => SkipPartsRequested?.Invoke(null);
        scene.Children.Add(skipParts);
        viewport.ToolpathContextRequested += OpenPartMenu;
        viewport.PreviewChanged += summary => Dispatcher.UIThread.Post(() => { if (!closed) { overlay.Update(summary); overlay.IsVisible = true; } });
        waitBar = new Border
        {
            Name = "LiveWaitBar", IsVisible = false, Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x20, 0x24, 0x2C)), CornerRadius = new CornerRadius(14),
            Padding = new Thickness(16, 6), Margin = new Thickness(0, 60, 0, 0), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
            Child = waitText, IsHitTestVisible = false,
        };
        // steady text, no breathing (the blinking made it hard to read)
        scene.Children.Add(waitBar);
        noticeCard = new Border
        {
            IsVisible = false, Background = new SolidColorBrush(Color.FromArgb(0xC8, 0x20, 0x24, 0x2C)), CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 10),
            Margin = new Thickness(12), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom, MaxWidth = 420, Child = notice,
            IsHitTestVisible = false,
        };
        scene.Children.Add(noticeCard);

        startCamera.Content = LocalText.Get("Start camera");
        startCamera.Click += (_, _) => CameraStartRequested?.Invoke();
        var cameraPane = new Grid { Background = Brushes.Black };
        cameraPane.Children.Add(video);
        cameraPane.Children.Add(new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { videoMessage, startCamera } });
        var root = new Grid { ColumnDefinitions = new ColumnDefinitions("3*,4,2*") };
        root.Children.Add(scene);
        var splitter = new GridSplitter { Background = ShellStyles.Workspace, ResizeDirection = GridResizeDirection.Columns };
        Grid.SetColumn(splitter, 1); root.Children.Add(splitter);
        Grid.SetColumn(cameraPane, 2); root.Children.Add(cameraPane);
        // the app's dialog look: dark title bar, rounded card with the shared shadow, resizable by its edges. Width / Height / Min
        // above are card sizes: the frame adds the shadow margin.
        var body = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        body.Children.Add(DialogChrome.TitleBar(this, Close, windowButtons: true));
        Grid.SetRow(root, 1); body.Children.Add(root);
        Content = DialogChrome.ResizableFrame(this, body, ShellStyles.Workspace);
        ShowCamera(running: false, message: null);
        SetNotice(LocalText.Get("Connecting to the printer…"));

        // pushed status (its own websocket client, two read-only methods) and the file list check; both come from the printer's agent
        // (Snapmaker U1: LivePrintSubscription and LivePrintFileList).
        var agent = MainWindow.PrinterAgents.For(printer);
        statusFeed = agent.CreateLiveFeed(printer);
        statusFeed.Log = line => AppLog.Info("live", line);
        statusFeed.Sampled += (sample, timestamp) => Dispatcher.UIThread.Post(() => OnSample(sample, timestamp));
        files = agent.CreateFileLookup(printer);
        frameTimer.Tick += (_, _) => RenderFrame();
        Opened += (_, _) => { configureBed(viewport); ShowCameraView(); statusFeed.Start(); frameTimer.Start(); _ = TestCameraStepsAsync(); };
        Closed += (_, _) => Shutdown();
        PropertyChanged += (_, e) =>
        {
            // minimised: no rendering
            if (e.Property == WindowStateProperty) { if (WindowState == WindowState.Minimized) { frameTimer.Stop(); pulse.Stop(); } else if (!closed) frameTimer.Start(); }
        };
    }

    /// <summary>The camera view preset: the bed seen from where the U1 camera is (<see cref="PrinterCameraViews"/>). Never applied by
    /// the following itself: only when the window opens and when the button is pressed.</summary>
    private void ShowCameraView()
    {
        if (!closed && cameraViewAvailable) viewport.LookFromAndFit(PrinterCameraViews.SnapmakerU1);
    }

    /// <summary>The camera picture's orientation settings (Moonraker webcam flip / rotation). The preset describes the picture as
    /// the sensor gives it; a flipped or rotated picture cannot be matched by the preview camera (no roll, no mirror): the preset
    /// is then off and the window keeps the default view.</summary>
    public void SetCameraImageOrientation(bool flipHorizontal, bool flipVertical, int rotation)
    {
        cameraViewAvailable = !flipHorizontal && !flipVertical && ((rotation % 360) + 360) % 360 == 0;
        cameraView.IsEnabled = cameraViewAvailable;
        ToolTip.SetTip(cameraView, cameraViewAvailable ? LocalText.Get("Camera view")
            : LocalText.Get("The camera picture is flipped or rotated: the camera view is not available."));
    }

    internal const string LiveCameraTestVariable = "VELA_TEST_LIVE_CAMERA";

    /// <summary>VELA_TEST_LIVE_CAMERA=1 (docs/test-hooks.md): 30 s after the window opens turns the camera as a navigator drag does,
    /// 30 s later shows the top face, logging each step, so a real-desktop check can capture the views while the print is
    /// followed.</summary>
    private async Task TestCameraStepsAsync()
    {
        if (Environment.GetEnvironmentVariable(LiveCameraTestVariable) != "1") return;
        AppLog.Warning("test-hook", "test hook active: " + LiveCameraTestVariable + "=1 turns the live view's camera after 30 s and 60 s");
        await Task.Delay(TimeSpan.FromSeconds(30));
        if (closed) return;
        viewport.OrbitCamera(0.7, 0.3); AppLog.Info("test-hook", LiveCameraTestVariable + ": orbited");
        await Task.Delay(TimeSpan.FromSeconds(30));
        if (closed) return;
        viewport.LookFrom(Vector3.UnitZ); AppLog.Info("test-hook", LiveCameraTestVariable + ": top view");
        await Task.Delay(TimeSpan.FromSeconds(15));
        if (closed) return;
        overlay.Player.MoveFollowTo(new Point(40, 140)); AppLog.Info("test-hook", LiveCameraTestVariable + ": bar moved");
        await Task.Delay(TimeSpan.FromSeconds(20));
        if (closed) return;
        overlay.Player.ToggleFollowCollapsed(); AppLog.Info("test-hook", LiveCameraTestVariable + ": bar folded");
    }

    private static double Now(long timestamp) => (double)timestamp / Stopwatch.Frequency;

    /// <summary>A decoded camera frame (owned by this window from now on).</summary>
    public void ShowFrame(Bitmap bitmap)
    {
        if (closed) { bitmap.Dispose(); return; }
        var old = frame; frame = bitmap; video.Source = bitmap; old?.Dispose();
        ShowCamera(running: true, message: null);
    }

    /// <summary>The shared camera's state: not running shows the start button (the same user action as the device page).</summary>
    public void ShowCamera(bool running, string? message)
    {
        startCamera.IsVisible = !running;
        videoMessage.Text = running ? message ?? "" : message ?? LocalText.Get("The camera is off.");
        videoMessage.IsVisible = !running || message is not null;
        if (!running) { video.Source = null; frame?.Dispose(); frame = null; }
    }

    private void OnSample(LivePrintSample sample, long timestamp)
    {
        if (closed) return;
        var now = Now(timestamp);
        if (sample.Connected && sample.FileName is { Length: > 0 } name && name != fileName) _ = LoadAsync(name);
        // the file has no usable record yet (not stamped when it was first seen): load once the record is there
        else if (source is null && !loading && fileName is { } waiting && resolve(waiting) is { Stamp: not null }) _ = LoadAsync(waiting);
        // a new upload of the same file retires the record; the view drops the match at once and reloads once the new upload is recorded
        else if (source is { } shown && !StillCurrent(shown))
        {
            follower?.SetConfirmed(false);
            if (resolve(shown.Upload.RemoteFileName) is { Stamp: not null } newer && newer.Upload.Generation != shown.Upload.Generation) _ = LoadAsync(shown.Upload.RemoteFileName);
        }
        // the changes that arrive while the preview loads go to the new follower's first reading
        if (follower is null) backlog.Add(sample);
        else if (firstReading && sample.Connected) { firstReading = false; sample = backlog.First(sample); }
        follower?.Observe(sample, now);
        if (follower is not null && source is not null && DateTime.UtcNow >= nextStampCheck) _ = CheckStampAsync(source, generation);
    }

    /// <summary>The printed file changed: resolve it, load its preview and build the line index (background, generation checked on
    /// every return).</summary>
    private async Task LoadAsync(string name)
    {
        // the changes kept so far belong to this file: only another file drops them (a reload of the same file, e.g. once its stamp
        // arrived, keeps them)
        if (name != fileName) backlog.Reset();
        fileName = name;
        var current = ++generation;
        loadCancel.Cancel(); loadCancel.Dispose(); loadCancel = new();
        var token = loadCancel.Token;
        follower = null; model = null; source = null; lineCache.Clear(); appliedHidden = 0; firstReading = false;
        overlay.Player.SetSource(Guid.Empty, null, null);
        ShowResumeMarker(null);
        // nothing of the previous file stays on screen until this one is confirmed
        overlay.IsVisible = false; viewport.ShowToolpaths = false; viewport.ClearPreview();
        loading = true;
        try { await LoadCoreAsync(name, current, token); }
        finally { if (current == generation) loading = false; }
    }

    private async Task LoadCoreAsync(string name, long current, CancellationToken token)
    {
        var resolved = resolve(name);
        if (resolved is null) { SetNotice(LocalText.Get("This file was not sent from this project in this session: no live simulation.")); return; }
        if (resolved.Stamp is null) { SetNotice(LocalText.Get("The file on the printer cannot be confirmed to be the one sent: no live simulation.")); return; }
        SetNotice(LocalText.Get("Loading the preview…"));
        try
        {
            var upload = resolved.Upload;
            var loaded = await viewport.LoadPreviewAsync(resolved.Request, token);
            if (closed || current != generation) return;
            if (!loaded.IsSuccess) { SetNotice(LocalText.Get("The preview could not be loaded: no live simulation.") + " (" + loaded.ErrorCode + ")"); return; }
            overlay.BeginJob(upload.SliceJobId);
            overlay.Player.SetSource(upload.SliceJobId, upload.Preview.Path, null);
            var playback = await overlay.Player.BeginFollowAsync();
            if (closed || current != generation) return;
            if (playback is null) { SetNotice(LocalText.Get("The preview could not be loaded: no live simulation.")); return; }
            var built = await Task.Run(() =>
            {
                var index = GcodeLineIndex.Build(upload.GcodePath, token);
                var lineBase = index.Length == upload.GcodeLength ? index.DetectLineBase(playback, cancellationToken: token) : null;
                // the objects' line segments, a separate sequential pass, and the records of each object (precomputed here, so a
                // cancel only intersects intervals on the UI thread)
                return (Index: index, Base: lineBase, Objects: lineBase is { } b ? GcodeObjectMap.Scan(index, token).Records(playback, b, token) : GcodeObjectRecords.Empty);
            }, token);
            if (closed || current != generation) return;
            if (built.Base is null) AppLog.Warning("live", "live view: the preview's G-code lines do not describe " + upload.GcodePath);
            model = playback; source = resolved; toolRgb = resolved.Request.ToolRgb;
            follower = new LivePrintFollower(playback, built.Index, built.Base, name, line => CachedLine(built.Index, line, current), built.Objects);
            firstReading = true;
            nextStampCheck = DateTime.MinValue;
            SetNotice(null);
            await CheckStampAsync(resolved, current);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or OperationCanceledException)
        {
            if (!closed && current == generation) SetNotice(LocalText.Get("The project's files are gone: no live simulation.") + " (" + ex.Message + ")");
        }
    }

    /// <summary>The printer's entry for the file still has the stamped size and modification time (every 30 s; only the latest check
    /// counts).</summary>
    private async Task CheckStampAsync(LivePrintSource checkedSource, long forGeneration)
    {
        nextStampCheck = DateTime.UtcNow.AddSeconds(30);
        var sequence = ++stampSequence;
        bool ok;
        try
        {
            var entry = await files.FindFileAsync(checkedSource.Upload.RemoteFileName);
            ok = entry is not null && checkedSource.Stamp is { } stamp && entry.Size == stamp.Size && entry.Modified == stamp.Modified;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or System.Text.Json.JsonException or OperationCanceledException
            or InvalidOperationException or Vela.Application.Tco.Safety.MoonrakerForbiddenRequestException)
        { ok = false; nextStampCheck = DateTime.UtcNow.AddSeconds(5); }
        if (closed || forGeneration != generation || sequence != stampSequence || follower is null) return;
        follower.SetConfirmed(ok && StillCurrent(checkedSource));
    }

    /// <summary>A G-code line's text for the follower, read off the UI thread: "" until the background read has it (the
    /// follower then caps at the target and shows a plain wait, the safe side).</summary>
    private string CachedLine(GcodeLineIndex index, int line, long forGeneration)
    {
        if (lineCache.TryGetValue(line, out var text)) return text;
        if (lineReads.Add(line))
            _ = Task.Run(() => { try { return index.ReadLine(line); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; } })
                .ContinueWith(t => Dispatcher.UIThread.Post(() =>
                {
                    lineReads.Remove(line);
                    if (!closed && forGeneration == generation && t.Result.Length > 0) lineCache[line] = t.Result;
                }), TaskScheduler.Default);
        return "";
    }

    private bool StillCurrent(LivePrintSource shown) =>
        resolve(shown.Upload.RemoteFileName) is { Stamp: not null } now && now.Upload.Generation == shown.Upload.Generation;

    private void RenderFrame()
    {
        if (closed || follower is not { } f || model is null) { waitBar.IsVisible = false; ShowResumeMarker(null); return; }
        var frameNow = f.Advance(Now(Stopwatch.GetTimestamp()));
        if (traceFrames && DateTime.UtcNow >= nextTrace)
        {
            nextTrace = DateTime.UtcNow.AddSeconds(1);
            AppLog.Info("live", FormattableString.Invariant($"frame match={frameNow.Match} s={frameNow.Seconds:0.000} target={f.TargetSeconds:0.000} head={frameNow.HeadVisible} wait={frameNow.Wait} waited={frameNow.WaitSeconds:0.0} tool={frameNow.Head} resume={frameNow.ResumeRecord}"));
        }
        // a retired record (the same file sent again) hides the paths even while the printer is unreachable
        var retired = source is { } shown && !StillCurrent(shown);
        if (retired || frameNow.Match != LiveMatch.Matched && frameNow.Wait is not (LiveWait.Disconnected or LiveWait.NoStatus))
        {
            overlay.Player.FollowTo(frameNow.Seconds, false);
            ShowResumeMarker(null);
            // no confirmed match: no toolpaths on screen
            viewport.ShowToolpaths = false; overlay.IsVisible = false;
            waitBar.IsVisible = false;
            SetNotice(frameNow.Match switch
            {
                LiveMatch.OtherFile => LocalText.Get("The printer is printing another file: no live simulation."),
                LiveMatch.NotConfirmed => LocalText.Get("The file on the printer cannot be confirmed to be the one sent: no live simulation."),
                LiveMatch.LineNumbersDiffer => LocalText.Get("The preview does not match this G-code file line by line: no live simulation."),
                _ => LocalText.Get("Waiting for the printer…"),
            });
            return;
        }
        // the cancelled objects' records after their cancel point are hidden (WebGPU preview only)
        var canHide = viewport.ToolpathPresenter is { Available: true };
        if (f.HiddenVersion != appliedHidden && canHide)
        {
            appliedHidden = f.HiddenVersion;
            viewport.ToolpathPresenter!.SetHiddenRecords(HiddenLines(model, f.HiddenRecords));
        }
        SetNotice(f.HasUnknownExclusions ? LocalText.Get("Objects cancelled before the live view opened are still shown as planned.")
            : f.HiddenRecords.Count > 0 && !canHide ? LocalText.Get("This preview cannot hide cancelled objects: they are shown as planned.") : null);
        // the predicted resume point while the printer waits: a solid orange dot with a light outline and a breathing halo, over everything
        var marker = ResumeMarker(model, frameNow);
        overlay.Player.FollowTo(frameNow.Seconds, frameNow.HeadVisible);
        ShowResumeMarker(marker);
        if (frameNow.Match == LiveMatch.Matched && !viewport.ShowToolpaths) { viewport.ShowToolpaths = true; overlay.IsVisible = true; }
        waitBar.IsVisible = frameNow.Wait != LiveWait.None;
        if (waitBar.IsVisible) waitText.Text = WaitText(frameNow) + (marker is not null ? "  ·  " + LocalText.Get("expected to continue at the orange dot") : "");
    }

    /// <summary>Where the resume marker goes: the start of the predicted resume record, in the G-code's own bed coordinates (<see
    /// cref="MainWindow.ConfigureLiveBed"/>); null without one and while the printer does not wait (the banner that points at the
    /// marker shows exactly then).</summary>
    internal static Vector3? ResumeMarker(ToolheadPlayback model, LivePrintFrame frame) =>
        frame.Wait != LiveWait.None && frame.ResumeRecord >= 0 && frame.ResumeRecord < model.RecordCount ? model.StartPoint(frame.ResumeRecord) : null;

    /// <summary>The resume marker at <paramref name="at"/> (null: none); its halo breathes while it shows (<see cref="pulse"/>),
    /// and rests once it is gone or the window closed.</summary>
    internal void ShowResumeMarker(Vector3? at)
    {
        if (closed) at = null;
        pulse.Update(at is not null);
        viewport.SetMarker(at, pulse.Phase);
    }

    /// <summary>Hidden records as the libvgcode lines that draw them (a record draws the line from the vertex before its own).</summary>
    internal static List<(long First, long Last)> HiddenLines(ToolheadPlayback model, IReadOnlyList<(int First, int Last)> records)
    {
        var lines = new List<(long First, long Last)>(records.Count);
        foreach (var (first, last) in records)
        {
            var from = model.VertexOf(Math.Max(1, first)) - 1;
            var to = model.VertexOf(Math.Max(1, last)) - 1;
            if (from >= 0 && to >= from) lines.Add((from, to));
        }
        return lines;
    }

    private Vector3 ToolColor(byte extruder)
    {
        var i = extruder * 3;
        return i + 2 < toolRgb.Length ? new(toolRgb[i] / 255f, toolRgb[i + 1] / 255f, toolRgb[i + 2] / 255f) : new(.8f, .8f, .8f);
    }

    internal static string WaitText(LivePrintFrame frame)
    {
        var seconds = string.Format(CultureInfo.CurrentCulture, LocalText.Get("{0} s"), (int)Math.Floor(frame.WaitSeconds));
        var text = frame.Wait switch
        {
            LiveWait.Disconnected => LocalText.Get("Disconnected from the printer"),
            LiveWait.NoStatus => LocalText.Get("The printer's status is not valid"),
            LiveWait.Paused => LocalText.Get("Paused"),
            LiveWait.Preparing => Vela.Application.Device.U1ActionCode.Describe(frame.ActionCode) is { } step
                ? step.Text(key => LocalText.Get(key)) : LocalText.Get("Preparing to print"),
            LiveWait.Finished => LocalText.Get("The print has ended"),
            LiveWait.ToolChange => frame.Head is { } head ? string.Format(CultureInfo.CurrentCulture, LocalText.Get("Changing heads: to head {0}"), head) : LocalText.Get("Changing heads"),
            LiveWait.Heating => frame.Heater is { } h
                ? string.Format(CultureInfo.CurrentCulture, LocalText.Get("Heating: {0} / {1} °C"), Math.Round(h.Temperature), Math.Round(h.Target)) : LocalText.Get("Heating"),
            _ => LocalText.Get("Waiting for the printer…"),
        };
        return frame.Wait is LiveWait.Finished ? text : text + " · " + seconds;
    }

    private void SetNotice(string? text)
    {
        notice.Text = text ?? "";
        noticeCard.IsVisible = text is not null;
    }

    private void Shutdown()
    {
        if (closed) return;
        closed = true; generation++;
        loadCancel.Cancel();
        frameTimer.Stop();
        overlay.Player.Stop();
        pulse.Stop();
        viewport.SetMarker(null, 0);
        viewport.ToolpathPresenter = null; webGpu?.Dispose();
        frame?.Dispose(); frame = null; video.Source = null;
        _ = Task.Run(async () =>
        {
            try { await statusFeed.DisposeAsync(); files.Dispose(); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { AppLog.Warning("live", "live view status: " + ex.Message); }
        });
    }
}
