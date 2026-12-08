using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Vela.Application.Diagnostics;
using Vela.Application.Preview;
using Vela.Rendering;
namespace Vela.Desktop;

/// <summary>The preview's toolhead player: plays the slice's preview records in time, drives the layers and moves sliders as a drag
/// does, and shows the simulated head at the interpolated nozzle position. The engine's collision report adds the collision count,
/// ticks, a jump to the next collision, a red head and an optional pause there. A slice without a report says "not checked",
/// never "no collisions".</summary>
internal sealed partial class ToolheadPlayerBar : Border
{
    // the speed list: 1x, 10x, 50x and up to two from the slice's print time; the user's choice (not persisted) is kept while the list
    // offers it, else 50x
    private double[] factors = PlaybackSpeeds.For(0);
    private double chosenSpeed = PlaybackSpeeds.Default;
    private bool listingSpeeds;
    // jobSource covers the current slice's background work (preview load, collisions), cancelled when another slice arrives; sessionSource
    // covers one playback session, cancelled by Stop, so an activation still waiting on the load is dropped.
    private CancellationTokenSource jobSource = new(), sessionSource = new();

    private readonly SceneViewport viewport;
    private readonly DualRangeControl layers, moves;
    private readonly LocalizedBindings localized = new();
    private readonly Button play, back, forward, stop, nextCollision, toStart, toEnd;
    private readonly Avalonia.Controls.Shapes.Path playIcon = PlayerBarLook.Glyph(PlayerBarLook.PlayGlyph, Brushes.White, 16);
    private readonly ComboBox speed = new() { MinHeight = 30, Width = 74, VerticalAlignment = VerticalAlignment.Center };
    private readonly CheckBox pauseAtCollisions = new() { IsChecked = true, MinHeight = 22 };
    // the head model: "show nozzle" with an opacity slider (the live view's bar uses ToolheadMarkerOptions.LiveSession)
    private ToolheadMarkerOptions marker = ToolheadMarkerOptions.Session;
    private readonly CheckBox showNozzle = new() { MinHeight = 22 };
    private readonly Slider nozzleOpacity = new() { Minimum = ToolheadMarkerOptions.MinimumOpacity * 100, Maximum = ToolheadMarkerOptions.MaximumOpacity * 100,
        SmallChange = 1, LargeChange = 10, Width = OpacityWidth, Height = 20, VerticalAlignment = VerticalAlignment.Center };
    private const double OpacityWidth = 168, CompactOpacityWidth = 100, ProgressWidth = 300, ProgressMinimum = 100;
    // the parts dropped first when the bar does not fit: the opacity end labels, then the status dividers; then the status row wraps,
    // last the first row tightens
    private readonly Grid opacityLabels = new() { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Margin = new Thickness(2, 0) };
    private readonly List<Control> statusDividers = [];
    // the first row: transport group and track group side by side; below the tightest width the track group goes onto a second line
    private readonly StackPanel row1 = new() { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 0, 0, 9) };
    private readonly StackPanel transport = new() { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly StackPanel trackGroup = new() { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Grid status = new() { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(4, 0, 0, 0) };
    // the opacity slider with its end labels: shown only while "show nozzle" is ticked
    private readonly StackPanel opacityPanel = new() { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
    private readonly PlaybackProgress progress = new() { Width = 300, Height = 22, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock lineValue = PlayerBarLook.Value(72), layerValue = PlayerBarLook.Value(28), timeValue = PlayerBarLook.Value(118), positionValue = PlayerBarLook.Value(210);
    private readonly TextBlock collisions = PlayerBarLook.Value(0);
    private readonly Border collisionPill = new() { Classes = { "pill" }, CornerRadius = new CornerRadius(7), Padding = new Thickness(10, 4, 12, 4), BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center };
    // the red pill is a button: each press jumps to the next collision (wrapping to the first); green and grey do nothing
    private readonly Button pillButton = new() { Padding = new Thickness(0), MinWidth = 0, MinHeight = 0, Background = Brushes.Transparent,
        BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(7), VerticalAlignment = VerticalAlignment.Center };
    private readonly Avalonia.Controls.Shapes.Path collisionIcon = PlayerBarLook.Outline(PlayerBarLook.ShieldCheckGlyph, Brushes.White, 18);
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly Stopwatch clock = new();

    private Guid job;
    private string? previewPath;
    private ToolheadPlayback? model;
    private Task<ToolheadPlayback?>? loading;
    private CollisionReport? report;
    private bool checkedSource;
    private bool active, playing, driving, pendingSteps, mappingLogged, resumeAfterDrag, startPending;
    // the live view hides the head during waits: kept so the head is never drawn and then hidden in one frame (the WebGPU thread could
    // draw between the two and the head blinked)
    private bool followHeadHidden;
    // seeks are coalesced: the latest target waits here and one task applies it once the model is loaded, so a fast drag lands on the
    // release point and playing resumes only after that
    private double? seekTarget;
    private Task seekRun = Task.CompletedTask;
    internal Func<string, CancellationToken, Task<ToolheadPlayback?>>? Loader { get; set; }
    private double seconds;
    // the user's slider ranges when the player took over; Stop puts them back
    private (int First, int Last) savedLayers, savedMoves;
    // the saved moves range waits for the summary of the restored layer range (its steps are that range's)
    private (int First, int Last)? pendingMoves;
    private int pausedCollision = -1, targetLayer = -1;
    private JsonElement? summary;

    /// <summary>The live print view drives the player from the printer (<see cref="FollowTo"/>) as a read-only display: no transport row,
    /// collision options or times, no progress bar; the current line, layer and coordinates stay, plus the "show nozzle" box and the
    /// head's opacity slider.</summary>
    public bool FollowMode
    {
        get => followMode;
        init
        {
            followMode = value;
            if (!value) return;
            transport.IsVisible = false; nozzleOptions.IsVisible = false; trackDivider.IsVisible = false;
            nextCollision.IsVisible = pauseAtCollisions.IsVisible = false;
            collisionPill.IsVisible = pillButton.IsVisible = false;
            progress.IsHitTestVisible = false; progress.Focusable = false; progress.IsVisible = false;
            marker = ToolheadMarkerOptions.LiveSession;
            showNozzle.IsChecked = marker.Visible; nozzleOpacity.Value = marker.Opacity * 100; opacityPanel.IsVisible = marker.OpacitySliderVisible;
            if (timeValue.Parent is Control timeField) timeField.IsVisible = false;
            var at = statusDividers.Count > 2 ? statusDividers[2] : null;
            if (at is not null) at.IsVisible = false;
            BuildFollowLayout();
        }
    }
    private bool followMode;
    private readonly Border nozzleOptions;
    private readonly Control trackDivider;

    /// <summary>Loads the playback model and enters the player without playing (null: no usable model).</summary>
    public async Task<ToolheadPlayback?> BeginFollowAsync()
    {
        if (!await ActivateAsync()) return null;
        return model;
    }

    /// <summary>Shows the print at <paramref name="time"/> (layer and step ranges follow, the running line is drawn in progress);
    /// <paramref name="headVisible"/> false hides the head (the resume marker is the window's).</summary>
    public void FollowTo(double time, bool headVisible)
    {
        if (!active || model is null) return;
        seconds = Math.Clamp(time, 0, model.TotalSeconds);
        followHeadHidden = !headVisible;
        Show(drive: true);
    }

    public bool Playing => playing;
    public event Action? Paused;

    public ToolheadPlayerBar(SceneViewport viewport, DualRangeControl layers, DualRangeControl moves)
    {
        this.viewport = viewport; this.layers = layers; this.moves = moves;
        Background = PlayerBarLook.Panel; BorderBrush = PlayerBarLook.Frame; BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(12); Padding = new Thickness(14, 10, 14, 8);
        HorizontalAlignment = HorizontalAlignment.Center; VerticalAlignment = VerticalAlignment.Bottom; IsVisible = false;
        PlayerBarLook.AddStyles(Styles);
        Button Tool(Control icon, string tip, bool primary = false)
        {
            var button = new Button { Content = icon, Width = primary ? 40 : 36, Height = 34, MinWidth = 0, MinHeight = 0, Padding = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center, Cursor = new Cursor(StandardCursorType.Hand) };
            button.Classes.Add(primary ? "player-primary" : "player");
            localized.Bind(button, tip, LocalizedTarget.Tooltip);
            return button;
        }
        Control Field(string icon, string label, TextBlock value) => new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 7, VerticalAlignment = VerticalAlignment.Center,
            Children = { PlayerBarLook.Outline(icon, PlayerBarLook.LabelBrush, 18), localized.Bind(PlayerBarLook.Label("", 14), label, LocalizedTarget.Text), value }
        };
        IBrush glyph = PlayerBarLook.GlyphBrush;
        play = Tool(playIcon, "Play the toolhead", primary: true);
        back = Tool(PlayerBarLook.Glyph(PlayerBarLook.StepBackGlyph, glyph), "Previous move");
        forward = Tool(PlayerBarLook.Glyph(PlayerBarLook.PlayGlyph, glyph), "Next move");
        stop = Tool(PlayerBarLook.Glyph(PlayerBarLook.StopGlyph, glyph, 14), "Stop the toolhead playback");
        toStart = Tool(PlayerBarLook.Glyph(PlayerBarLook.ToStartGlyph, glyph), "Jump to start");
        toEnd = Tool(PlayerBarLook.Glyph(PlayerBarLook.ToEndGlyph, glyph), "Jump to end");
        nextCollision = Tool(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 1, VerticalAlignment = VerticalAlignment.Center,
            Children = { PlayerBarLook.Outline(PlayerBarLook.WarningGlyph, PlayerBarLook.CollisionText, 15), PlayerBarLook.Glyph(PlayerBarLook.ToEndGlyph, glyph, 13) } },
            "Next collision");
        nextCollision.Width = 46;
        nextCollision.IsVisible = false;
        localized.Bind(speed, "Playback speed", LocalizedTarget.Tooltip);
        speed.Classes.Add("player-speed");
        speed.Background = Brushes.Transparent; speed.BorderThickness = new Thickness(0); speed.Foreground = Brushes.White;
        speed.FontSize = 16; speed.FontWeight = FontWeight.SemiBold; speed.Padding = new Thickness(4, 0, 0, 0);
        PlayerBarLook.DarkPopup(speed);
        pauseAtCollisions.Content = PlayerBarLook.Label(""); showNozzle.Content = PlayerBarLook.Label("", 14, PlayerBarLook.TextBrush);
        PlayerBarLook.CheckTemplate(pauseAtCollisions); PlayerBarLook.CheckTemplate(showNozzle);
        showNozzle.VerticalAlignment = VerticalAlignment.Top; showNozzle.MinHeight = 20;
        showNozzle.IsChecked = marker.Visible; nozzleOpacity.Value = marker.Opacity * 100; opacityPanel.IsVisible = marker.OpacitySliderVisible;
        localized.Bind(nozzleOpacity, "Nozzle opacity", LocalizedTarget.Tooltip);
        pauseAtCollisions.IsVisible = false;
        var lowest = PlayerBarLook.Label((ToolheadMarkerOptions.MinimumOpacity * 100).ToString("0", CultureInfo.InvariantCulture), 11);
        var opaque = localized.Bind(PlayerBarLook.Label("", 11), "100 (fully opaque)", LocalizedTarget.Text);
        opaque.HorizontalAlignment = HorizontalAlignment.Right;
        opacityPanel.Children.Add(nozzleOpacity);
        opacityLabels.Children.Add(lowest); opacityLabels.Children.Add(opaque);
        opacityPanel.Children.Add(opacityLabels);
        Grid.SetColumn(opaque, 1);
        PlayerBarLook.SliderTemplate(nozzleOpacity);
        var options = nozzleOptions = new Border
        {
            BorderBrush = PlayerBarLook.Frame, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(9), Background = PlayerBarLook.Inset,
            Padding = new Thickness(10, 5, 12, 4), VerticalAlignment = VerticalAlignment.Center,
            Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14, Children = { showNozzle, opacityPanel } }
        };
        var speedBox = new Border
        {
            BorderBrush = PlayerBarLook.Outlined, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Background = PlayerBarLook.Inset,
            Padding = new Thickness(10, 0, 4, 0), Height = 34, VerticalAlignment = VerticalAlignment.Center,
            Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center,
                Children = { PlayerBarLook.Outline(PlayerBarLook.GaugeGlyph, ShellStyles.Accent, 20), speed } }
        };
        progress.Margin = new Thickness(6, 0);
        collisions.FontWeight = FontWeight.SemiBold;
        collisionPill.Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, Children = { collisionIcon, collisions } };
        pillButton.Margin = new Thickness(8, 0, 0, 0);
        pillButton.Content = collisionPill;
        pillButton.Classes.Add("player-pill");
        var fields = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        foreach (var (icon, label, value) in new[] { (PlayerBarLook.CodeGlyph, "Current line:", lineValue), (PlayerBarLook.LayersGlyph, "Current layer:", layerValue),
            (PlayerBarLook.ClockGlyph, "Elapsed:", timeValue), (PlayerBarLook.CrosshairGlyph, "Coordinates:", positionValue) })
        {
            var field = Field(icon, label, value); field.Margin = new Thickness(0, 2, 14, 2);
            var divider = PlayerBarLook.Divider(18); divider.Margin = new Thickness(0, 2, 14, 2);
            fields.Children.Add(field); fields.Children.Add(divider); statusDividers.Add(divider);
        }
        Grid.SetColumn(pillButton, 1);
        status.Children.Add(fields); status.Children.Add(pillButton);
        foreach (var part in new Control[] { play, toStart, back, forward, toEnd, stop, PlayerBarLook.Divider(30, 6), speedBox })
            transport.Children.Add(part);
        trackDivider = PlayerBarLook.Divider(30, 6);
        foreach (var part in new Control[] { progress, nextCollision, pauseAtCollisions, trackDivider, options })
            trackGroup.Children.Add(part);
        row1.Children.Add(transport); row1.Children.Add(trackGroup);
        Child = new StackPanel
        {
            Spacing = 0,
            Children = { row1, new Border { Height = 1, Background = PlayerBarLook.Rule, Margin = new Thickness(0, 0, 0, 7) }, status }
        };
        RefreshLanguage();
        ListSpeeds(PlaybackSpeeds.For(0));
        speed.SelectionChanged += (_, _) => { if (!listingSpeeds && speed.SelectedIndex >= 0) chosenSpeed = factors[speed.SelectedIndex]; };
        play.Click += (_, _) => { if (playing) Pause(); else _ = StartAsync(); };
        back.Click += (_, _) => _ = StepAsync(forwardStep: false);
        forward.Click += (_, _) => _ = StepAsync(forwardStep: true);
        stop.Click += (_, _) => Stop();
        nextCollision.Click += (_, _) => _ = NextCollisionAsync();
        pillButton.Click += (_, _) => { if (report is { Hits: > 0 }) _ = NextCollisionWrappingAsync(); };
        toStart.Click += (_, _) => _ = JumpAsync(toEnd: false);
        toEnd.Click += (_, _) => _ = JumpAsync(toEnd: true);
        showNozzle.IsCheckedChanged += (_, _) =>
        {
            marker.Visible = showNozzle.IsChecked == true; opacityPanel.IsVisible = marker.OpacitySliderVisible;
            ShowHead();
        };
        nozzleOpacity.PropertyChanged += (_, e) =>
        {
            if (e.Property != RangeBase.ValueProperty) return;
            marker.Opacity = nozzleOpacity.Value / 100; ShowHead();
        };
        progress.Seek += fraction => _ = SeekAsync(fraction);
        // a drag holds playback so the timer does not fight the pointer; playing resumes on release
        // (a play pressed while the model was still loading counts as playing)
        progress.DragStarted += () => { resumeAfterDrag = playing || startPending; Pause(); };
        progress.DragEnded += () => _ = ResumeAfterDragAsync();
        timer.Tick += (_, _) => Tick();
    }

    /// <summary>Fits the bar into the preview's width: the progress track takes the spare width between <see cref="ProgressMinimum"/>
    /// and <see cref="ProgressWidth"/>; parts are dropped or tightened in order until it fits.</summary>
    protected override Size MeasureOverride(Size availableSize)
    {
        if (!followMode) Fit(availableSize.Width);   // the live view's compact row has a fixed layout
        return base.MeasureOverride(availableSize);
    }

    internal int FitLevel { get; private set; }

    private void Fit(double width)
    {
        var inner = width - Padding.Left - Padding.Right - BorderThickness.Left - BorderThickness.Right;
        var level = 0;
        Compact(level);
        if (double.IsFinite(inner))
        {
            if (Natural(withStatus: true) > inner) Compact(level = 1);
            if (Natural(withStatus: true) > inner) Compact(level = 2);
            if (Natural(withStatus: false) > inner) Compact(level = 3);
            // last: the track group goes onto its own line under the buttons (nothing clipped down to the narrowest preview)
            if (Natural(withStatus: false) > inner) Compact(level = 4);
        }
        FitLevel = level;
        progress.Width = ProgressMinimum;
        var line = level < 4 ? (Control)row1 : trackGroup;
        line.Measure(Size.Infinity);
        var spare = double.IsFinite(inner) ? inner - line.DesiredSize.Width - 2 : ProgressWidth;   // 2 px for layout rounding
        progress.Width = Math.Clamp(ProgressMinimum + spare, ProgressMinimum, ProgressWidth);
        // the rows were measured with the minimum track above: measure them again with its final width
        progress.Measure(Size.Infinity); trackGroup.InvalidateMeasure(); row1.InvalidateMeasure(); row1.Measure(Size.Infinity);
    }

    private double Natural(bool withStatus)
    {
        progress.Width = ProgressMinimum;
        row1.Measure(Size.Infinity);
        if (!withStatus) return row1.DesiredSize.Width;
        status.Measure(Size.Infinity);
        return Math.Max(row1.DesiredSize.Width, status.DesiredSize.Width);
    }

    private void Compact(int level)
    {
        opacityLabels.IsVisible = level < 1;
        foreach (var divider in statusDividers) divider.IsVisible = level < 2 && !followMode;
        nozzleOpacity.Width = level < 3 ? OpacityWidth : CompactOpacityWidth;
        ((Control)pauseAtCollisions.Content!).IsVisible = level < 3;
        transport.Spacing = trackGroup.Spacing = row1.Spacing = level < 3 ? 8 : 5;
        row1.Orientation = level < 4 ? Orientation.Horizontal : Orientation.Vertical;
        if (level >= 4) row1.Spacing = 9;
    }

    public void RefreshLanguage()
    {
        ((TextBlock)pauseAtCollisions.Content!).Text = LocalText.Get("Pause at collisions");
        ((TextBlock)showNozzle.Content!).Text = LocalText.Get("Show nozzle");
        ToolTip.SetTip(pauseAtCollisions, LocalText.Get("Pause at collisions"));
        Avalonia.Automation.AutomationProperties.SetName(nozzleOpacity, LocalText.Get("Nozzle opacity"));
        Avalonia.Automation.AutomationProperties.SetName(showNozzle, LocalText.Get("Show nozzle"));
        localized.Refresh();
        UpdateCollisionText(); UpdateStatus();
    }

    private void ListSpeeds(double[] list)
    {
        listingSpeeds = true;
        try
        {
            factors = list;
            speed.ItemsSource = list.Select(f => f.ToString("0", CultureInfo.InvariantCulture) + "×").ToArray();
            var index = Array.IndexOf(list, chosenSpeed);
            speed.SelectedIndex = index >= 0 ? index : Array.IndexOf(list, PlaybackSpeeds.Default);
        }
        finally { listingSpeeds = false; }
    }

    internal IReadOnlyList<double> SpeedFactors => factors;
    internal double SelectedSpeed => factors[Math.Clamp(speed.SelectedIndex, 0, factors.Length - 1)];

    /// <summary>The current plate's slice (or none) with its collision report (null = not checked): a new slice resets the player.</summary>
    public void SetSource(Guid jobId, string? preview, CollisionReport? collisions)
    {
        if (jobId == job && preview == previewPath) return;
        StopForNewSlice();
        jobSource.Cancel(); jobSource.Dispose(); jobSource = new();
        job = jobId; previewPath = preview; model = null; loading = null; report = null; summary = null; mappingLogged = false;
        IsVisible = preview is not null;
        progress.SetTicks([]);
        checkedSource = preview is not null;
        if (preview is not null) report = collisions;
        UpdateCollisionText(); UpdateStatus();
        ListSpeeds(PlaybackSpeeds.For(0));
        if (preview is not null) _ = AttachReportAsync(jobSource.Token);
    }

    /// <summary>Loads the playback model now so the speed list and the collision ticks show before playing. Cancelled with the slice.</summary>
    private async Task AttachReportAsync(CancellationToken token)
    {
        try { await EnsureModelAsync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private void ShowCollisions(ToolheadPlayback loaded)
    {
        loaded.AttachCollisions(report);
        if (loaded.UnmatchedCollisions > 0)
            AppLog.Warning("preview", loaded.UnmatchedCollisions + " collision events have no preview record (G-code line numbering differs?)");
        progress.SetTicks(loaded.TotalSeconds > 0 ? loaded.CollisionRecords.Select(r => loaded.StartOf(r) / loaded.TotalSeconds).ToArray() : []);
        UpdateCollisionText();
    }

    private void UpdateCollisionText()
    {
        var hits = report?.Hits ?? 0;
        var state = ToolheadCollisionCheck.StatusOf(report);
        collisions.Text = !checkedSource ? "" : state switch
        {
            ToolheadCollisionStatus.NotChecked => LocalText.Get("Toolhead collisions not checked"),
            ToolheadCollisionStatus.None => LocalText.Get("No toolhead collisions"),
            _ => LocalText.Get("Toolhead collisions") + ": " + hits.ToString(CultureInfo.InvariantCulture),
        };
        collisionPill.IsVisible = pillButton.IsVisible = checkedSource && !followMode;
        PlayerBarLook.Pill(collisionPill, collisionIcon, collisions, state);
        var found = state == ToolheadCollisionStatus.Found;
        pillButton.IsHitTestVisible = pillButton.Focusable = found;
        pillButton.Cursor = found ? new Cursor(StandardCursorType.Hand) : null;
        ToolTip.SetTip(pillButton, found ? LocalText.Get("Jump to the next collision") : null);
        nextCollision.IsVisible = pauseAtCollisions.IsVisible = hits > 0 && !followMode;
    }

    internal Border CollisionPill => collisionPill;
    internal Button CollisionPillButton => pillButton;
    internal TextBlock CollisionText => collisions;
    internal CheckBox ShowNozzle => showNozzle;
    internal Control OpacityPanel => opacityPanel;
    internal Control OptionsPanel => (Control)trackGroup.Children[^1];
    internal Slider NozzleOpacity => nozzleOpacity;
    internal CheckBox PauseAtCollisions => pauseAtCollisions;
    internal IReadOnlyList<Control> StatusDividers => statusDividers;
    internal Control OpacityLabels => opacityLabels;
    internal ComboBox Speed => speed;
    internal PlaybackProgress Progress => progress;
    internal IReadOnlyList<Button> Buttons => [play, toStart, back, forward, toEnd, stop, nextCollision];
    internal IReadOnlyList<TextBlock> StatusValues => [lineValue, layerValue, timeValue, positionValue];

    /// <summary>The playback model of the current slice, loaded once in the background (cancelled with the slice);
    /// <paramref name="token"/> only stops this caller's wait (throws <see cref="OperationCanceledException"/>).</summary>
    private async Task<ToolheadPlayback?> EnsureModelAsync(CancellationToken token)
    {
        if (model is not null) return model;
        if (previewPath is not { } path) return null;
        var forJob = job;
        var jobToken = jobSource.Token;
        loading ??= Loader is { } loader ? loader(path, jobToken) : Task.Run(() =>
        {
            try { return ToolheadPlayback.Load(path, jobToken); }
            catch (OperationCanceledException) { return null; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or OverflowException)
            { AppLog.Warning("preview", "toolhead playback unavailable: " + ex.Message); return null; }
        }, jobToken);
        ToolheadPlayback? loaded;
        try { loaded = await loading.WaitAsync(token); }
        catch (TaskCanceledException) when (!token.IsCancellationRequested) { return null; }   // the load itself was cancelled with its slice
        if (forJob != job || loaded is null) return null;
        if (model is null) { model = loaded; ListSpeeds(PlaybackSpeeds.For(loaded.TotalSeconds)); if (report is { Hits: > 0 }) ShowCollisions(loaded); }
        return model;
    }

    private async Task<bool> ActivateAsync()
    {
        var token = sessionSource.Token;
        try { if (await EnsureModelAsync(token) is not { RecordCount: > 1 }) return false; }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
        if (token.IsCancellationRequested) return false;
        if (!active) { active = true; seconds = 0; pendingMoves = null; pausedCollision = -1; targetLayer = -1; savedLayers = (layers.First, layers.Last); savedMoves = (moves.First, moves.Last); }
        return true;
    }

    private async Task StartAsync()
    {
        startPending = true;
        try { if (!await ActivateAsync()) return; }
        finally { startPending = false; }
        if (progress.Dragging || !seekRun.IsCompleted) { resumeAfterDrag = true; return; }
        if (seconds >= model!.TotalSeconds) seconds = 0;
        playing = true; clock.Restart(); timer.Start();
        playIcon.Data = Geometry.Parse(PlayerBarLook.PauseGlyph); localized.Rebind(play, "Pause the toolhead", LocalizedTarget.Tooltip);
        Show(drive: true);
    }

    public void Pause()
    {
        if (!playing) return;
        playing = false; timer.Stop(); clock.Stop();
        playIcon.Data = Geometry.Parse(PlayerBarLook.PlayGlyph); localized.Rebind(play, "Play the toolhead", LocalizedTarget.Tooltip);
        Paused?.Invoke();
    }

    /// <summary>Hides the head and leaves the player.</summary>
    public void Stop()
    {
        Pause();
        sessionSource.Cancel(); sessionSource.Dispose(); sessionSource = new();
        var was = active;
        active = false; seconds = 0; pendingSteps = false; targetLayer = -1;
        viewport.SetToolhead(null, default, 0);
        viewport.SetToolheadTail(null);
        // leaving the player puts back the slider ranges the user had before playing
        if (was)
        {
            Restore(layers, savedLayers);
            if (DescribesLayers(summary, layers.First, layers.Last)) Restore(moves, savedMoves);
            else pendingMoves = savedMoves;
        }
        // idle shows the complete slice (all layers, every move): the knob stands at the end; play starts from the beginning. The live print
        // view follows the printer from the start.
        progress.SetPosition(followMode ? 0 : 1);
        UpdateStatus();
    }

    /// <summary>Leaves the player for another slice: as <see cref="Stop"/>, but the saved slider ranges belong to the slice that goes.</summary>
    public void StopForNewSlice()
    {
        Stop();
        pendingMoves = null;
    }

    private async Task StepAsync(bool forwardStep)
    {
        if (!await ActivateAsync()) return;
        Pause();
        seconds = forwardStep ? model!.NextMoveEnd(seconds) : model!.PreviousMoveEnd(seconds);
        Show(drive: true);
    }

    internal async Task JumpAsync(bool toEnd)
    {
        if (!await ActivateAsync()) return;
        Pause();
        seconds = toEnd ? model!.EndSeconds : model!.StartSeconds; pausedCollision = -1;
        Show(drive: true);
    }

    private async Task NextCollisionAsync()
    {
        if (!await ActivateAsync()) return;
        if (model!.NextCollisionAfter(seconds) is not { } next) return;
        Pause();
        seconds = next; pausedCollision = model.RecordAt(next);
        Show(drive: true);
    }

    /// <summary>The red pill: the next collision after the current position (wrapping to the first); pauses there.</summary>
    internal async Task NextCollisionWrappingAsync()
    {
        if (!await ActivateAsync()) return;
        if (model!.CollisionRecords is not { Count: > 0 } records) return;
        var next = model.NextCollisionAfter(seconds) ?? (model.StartOf(records[0]) + model.EndOf(records[0])) / 2;
        Pause();
        seconds = next; pausedCollision = model.RecordAt(next);
        Show(drive: true);
    }

    /// <summary>Seeks to <paramref name="fraction"/>; while an earlier seek waits for the model only the latest target is applied.</summary>
    private Task SeekAsync(double fraction)
    {
        seekTarget = Math.Clamp(fraction, 0, 1);
        if (seekRun.IsCompleted) seekRun = RunSeeksAsync();
        return seekRun;
    }

    private async Task RunSeeksAsync()
    {
        while (seekTarget is not null)
        {
            if (!await ActivateAsync()) { seekTarget = null; return; }
            if (seekTarget is not { } latest) return;
            seekTarget = null;
            seconds = latest * model!.TotalSeconds; pausedCollision = model.RecordAt(seconds);
            Show(drive: true);
        }
    }

    /// <summary>After a drag: playing resumes once the last seek is applied; released at the very end it stays there paused.</summary>
    private async Task ResumeAfterDragAsync()
    {
        await seekRun;
        if (progress.Dragging || !resumeAfterDrag) return;
        resumeAfterDrag = false;
        if (model is not null && active && seconds < model.TotalSeconds) await StartAsync();
    }

    internal Task PendingSeeks => seekRun;
    internal double PlaybackFraction => model is { TotalSeconds: > 0 } m ? seconds / m.TotalSeconds : 0;

    private void Tick()
    {
        if (!playing || model is null) return;
        var elapsed = clock.Elapsed.TotalSeconds; clock.Restart();
        var from = seconds;
        seconds = Math.Min(model.TotalSeconds, seconds + elapsed * SelectedSpeed);
        if (pauseAtCollisions.IsChecked == true && model.CollisionBetween(from, seconds, pausedCollision) is var hit and >= 0)
        {
            seconds = Math.Max(from, (model.StartOf(hit) + model.EndOf(hit)) / 2); pausedCollision = hit;
            Show(drive: true); Pause();
            return;
        }
        Show(drive: true);
        if (seconds >= model.TotalSeconds) Pause();
    }

    private void Show(bool drive)
    {
        if (!active || model is null) return;
        var at = model.At(seconds);
        ShowHead();
        viewport.SetToolheadTail(Tail(model, seconds, at));
        progress.SetPosition(model.TotalSeconds > 0 ? seconds / model.TotalSeconds : 0);
        UpdateStatus();
        if (!drive || (layers.Maximum <= 0 && moves.Maximum <= 0)) return;
        var layer = Math.Min(at.Layer, layers.Maximum);
        if (layers.Last != layer || layers.First != 0)
        {
            targetLayer = layer;
            Drive(() => { if (layers.First != 0) layers.Move(0, 0); layers.Move(layer, 1); });
            pendingSteps = true;
            return;
        }
        targetLayer = layer;
        ApplySteps(at);
    }

    /// <summary>The overlay's summary: the moves slider follows once it describes the layer range.</summary>
    public void OnSummary(JsonElement value)
    {
        summary = value;
        if (pendingMoves is { } saved && !active && DescribesLayers(value, layers.First, layers.Last))
        {
            pendingMoves = null;
            Restore(moves, saved);
        }
        if (!active || model is null || !pendingSteps && !playing) return;
        ApplySteps(model.At(seconds));
    }

    internal static bool DescribesLayers(JsonElement? value, int first, int last) =>
        value is { } s && s.TryGetProperty("ranges", out var ranges) && ranges.ValueKind == JsonValueKind.Object
        && ranges.TryGetProperty("layers", out var shown) && shown.ValueKind == JsonValueKind.Array && shown.GetArrayLength() == 2
        && shown[0].GetInt64() == first && shown[1].GetInt64() == last;

    private void ApplySteps(ToolheadPosition at)
    {
        if (summary is not { } s || model is null || moves.Maximum < 0) return;
        var count = s.TryGetProperty("stepCount", out var c) ? (int)Math.Min(int.MaxValue, c.GetUInt64()) : 0;
        long first = 0, last = model.VertexCount - 1;
        if (s.TryGetProperty("ranges", out var ranges) && ranges.ValueKind == JsonValueKind.Object)
        {
            if (ranges.TryGetProperty("layers", out var shown) && shown.ValueKind == JsonValueKind.Array && shown.GetArrayLength() == 2
                && shown[1].GetInt64() != targetLayer) return;
            if (ranges.TryGetProperty("enabled", out var enabled) && enabled.ValueKind == JsonValueKind.Array && enabled.GetArrayLength() == 2)
            { first = enabled[0].GetInt64(); last = enabled[1].GetInt64(); }
        }
        pendingSteps = false;
        if (count <= 0) return;
        var complete = Math.Max(1, model.CompleteRecordAt(seconds));
        int step;
        if (model.StepCount(first, last) == count) step = model.StepOf(complete, first, count);
        else
        {
            if (!mappingLogged)
            {
                mappingLogged = true;
                AppLog.Warning("preview", "toolhead playback: the renderer has " + count + " steps where the preview records give "
                    + model.StepCount(first, last) + "; the moves slider follows proportionally");
            }
            int a = model.RecordOfVertex(first), b = model.RecordOfVertex(last);
            step = b > a ? (int)Math.Round((double)(complete - a) / (b - a) * (count - 1)) : count - 1;
        }
        step = Math.Clamp(step, 0, Math.Max(0, moves.Maximum));
        if (moves.Last == step && moves.First == 0) return;
        Drive(() => { if (moves.First != 0) moves.Move(0, 0); moves.Move(step, 1); });
    }

    /// <summary>The head model at the current position (hidden when "show nozzle" is off), grey, red on a collision move; with
    /// <see cref="DotColor"/> the opaque nozzle dot at its tip.</summary>
    private void ShowHead()
    {
        if (!active || model is null || followHeadHidden || !marker.Visible) { viewport.SetToolhead(null, default, 0); return; }
        var at = model.At(seconds);
        viewport.SetToolhead(at.Nozzle, ToolheadMarkerOptions.ColorFor(model.IsCollision(at.Record)), (float)marker.Opacity, DotAt(model, at.Record));
    }

    /// <summary>The colour of the filament an extruder prints with (set by the live view); null, as in the preview player, draws no
    /// nozzle dot.</summary>
    internal Func<byte, System.Numerics.Vector3>? DotColor { get; set; }
    private (ToolheadPlayback? Model, int Record, float Width) dotWidth = (null, -1, 0);

    /// <summary>The nozzle dot at <paramref name="record"/>: its extruder's filament colour and line width (a travel or wipe: the same
    /// extruder's last extrusion width); looked up once per record.</summary>
    private NozzleDot? DotAt(ToolheadPlayback playback, int record)
    {
        if (DotColor is not { } colorOf) return null;
        if (!ReferenceEquals(dotWidth.Model, playback) || dotWidth.Record != record) dotWidth = (playback, record, playback.ExtrusionWidthAt(record));
        return dotWidth.Width > 0 ? new NozzleDot(colorOf(playback.ExtruderOf(record)), dotWidth.Width) : null;
    }

    private static readonly System.Numerics.Vector3 TravelBeadColor = new(.56f, .60f, .68f);

    /// <summary>The in-progress G-code line (null at the end of a complete line): the WebGPU preview moves the line's end vertex itself;
    /// the GLES fallback draws the beads, coloured as libvgcode does.</summary>
    private ToolheadTailDraw? Tail(ToolheadPlayback playback, double time, ToolheadPosition at)
    {
        if (playback.TailAt(time) is not { } tail) return null;
        var beads = new List<ToolheadBead>(tail.Record - tail.FirstRecord + 1);
        for (var r = tail.FirstRecord; r <= tail.Record; r++)
        {
            var type = playback.TypeOf(r);
            if (type is not (Vela.Contracts.PreviewMoveType.Extrude or Vela.Contracts.PreviewMoveType.Travel or Vela.Contracts.PreviewMoveType.Wipe)) continue;
            // as the preview: hidden roles / travels / wipes are not drawn while in progress either
            var shown = type switch
            {
                Vela.Contracts.PreviewMoveType.Travel => viewport.IsPreviewOptionVisible(0),
                Vela.Contracts.PreviewMoveType.Wipe => viewport.IsPreviewOptionVisible(1),
                _ => viewport.IsPreviewRoleVisible((uint)playback.RoleOf(r)),
            };
            if (!shown) continue;
            var to = r == tail.Record ? at.Nozzle : playback.EndPoint(r);
            var extrusion = type == Vela.Contracts.PreviewMoveType.Extrude;
            var color = summary is { } s ? ToolheadBeadColor.From(s, type, playback.RoleOf(r), playback.ExtruderOf(r), playback.ColorIdOf(r)) : null;
            beads.Add(new(playback.StartPoint(r), to, playback.WidthOf(r), playback.HeightOf(r), extrusion,
                color ?? (extrusion ? ToolheadBeadColor.Neutral : TravelBeadColor)));
        }
        return new ToolheadTailDraw(tail.Vertex, tail.Fraction, beads.ToArray());
    }

    private void Restore(DualRangeControl slider, (int First, int Last) range)
    {
        if (slider.Maximum <= 0) return;
        int first = Math.Clamp(range.First, 0, slider.Maximum), last = Math.Clamp(range.Last, first, slider.Maximum);
        if (first < slider.First) { Drive(() => slider.Move(first, 0)); if (slider.Last != last) Drive(() => slider.Move(last, 1)); }
        else { if (slider.Last != last) Drive(() => slider.Move(last, 1)); if (slider.First != first) Drive(() => slider.Move(first, 0)); }
    }

    private void Drive(Action action)
    {
        driving = true;
        try { action(); } finally { driving = false; }
    }

    /// <summary>A drag of the layers slider while the player is shown (not by the player): the head goes to the end of the top layer.</summary>
    public void OnUserLayerRange(int last)
    {
        if (driving) return;
        pendingMoves = null;
        if (!active || model is null) return;
        Pause();
        seconds = model.LayerEnd(last); targetLayer = last;
        Show(drive: false);
    }

    /// <summary>A drag of the moves slider (not by the player): the head goes to the end of the dragged step.</summary>
    public void OnUserStepRange(int last)
    {
        if (driving) return;
        pendingMoves = null;
        if (!active || model is null) return;
        Pause();
        long first = 0;
        if (summary is { } s && s.TryGetProperty("ranges", out var ranges) && ranges.ValueKind == JsonValueKind.Object
            && ranges.TryGetProperty("enabled", out var enabled) && enabled.ValueKind == JsonValueKind.Array && enabled.GetArrayLength() == 2)
            first = enabled[0].GetInt64();
        seconds = model.EndOf(model.RecordOfStep(last, first));
        Show(drive: false);
    }

    private void UpdateStatus()
    {
        if (!active || model is null)
        {
            foreach (var value in new[] { lineValue, layerValue, timeValue, positionValue }) value.Text = "—";
            return;
        }
        var at = model.At(seconds);
        lineValue.Text = at.Line.ToString(CultureInfo.InvariantCulture);
        layerValue.Text = (at.Layer + 1).ToString(CultureInfo.InvariantCulture);
        timeValue.Text = Clock(seconds) + " / " + Clock(model.TotalSeconds);
        positionValue.Text = string.Create(CultureInfo.InvariantCulture, $"X{at.Nozzle.X:0.00}  Y{at.Nozzle.Y:0.00}  Z{at.Nozzle.Z:0.00}");
    }

    private static string Clock(double value)
    {
        var time = TimeSpan.FromSeconds(Math.Max(0, value));
        return time.TotalHours >= 1 ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}" : $"{time.Minutes}:{time.Seconds:00}";
    }
}

/// <summary>The player's progress track: position, collision ticks. A press seeks, a drag scrubs (pointer captured; DragStarted /
/// DragEnded let the player hold playback), arrow keys step 1 %, PageUp / PageDown 10 %, Home / End go to the ends.</summary>
internal sealed class PlaybackProgress : Control
{
    private double position;
    private double[] ticks = [];
    private bool dragging;
    private static readonly IBrush Track = Brush.Parse("#5A5C60"), Tick = Brush.Parse("#FF5252");
    private static readonly BoxShadows ThumbShadow = BoxShadows.Parse("0 1 3 0 #66000000");
    public event Action<double>? Seek;
    public event Action? DragStarted, DragEnded;
    public PlaybackProgress() { Focusable = true; Cursor = new Cursor(StandardCursorType.Hand); }
    public void SetPosition(double value) { if (value == position) return; position = value; InvalidateVisual(); }
    public void SetTicks(double[] values) { ticks = values; InvalidateVisual(); }
    internal double Position => position;
    internal bool Dragging => dragging;
    public override void Render(DrawingContext context)
    {
        const double Thumb = 9;
        var w = Bounds.Width; var h = Bounds.Height; var y = h / 2;
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        var x = w * Math.Clamp(position, 0, 1);
        context.DrawLine(new Pen(Track, 6, lineCap: PenLineCap.Round), new Point(3, y), new Point(Math.Max(3, w - 3), y));
        if (x > 3) context.DrawLine(new Pen(ShellStyles.Accent, 6, lineCap: PenLineCap.Round), new Point(3, y), new Point(x, y));
        var pen = new Pen(Tick, 2);
        foreach (var t in ticks) context.DrawLine(pen, new Point(w * t, y - 7), new Point(w * t, y + 7));
        var thumbX = Math.Clamp(x, Thumb, Math.Max(Thumb, w - Thumb));
        context.DrawRectangle(Brushes.White, null, new RoundedRect(new Rect(thumbX - Thumb, y - Thumb, 2 * Thumb, 2 * Thumb), Thumb), ThumbShadow);
    }

    private void SeekTo(double fraction) { fraction = Math.Clamp(fraction, 0, 1); SetPosition(fraction); Seek?.Invoke(fraction); }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || Bounds.Width <= 0) return;
        Focus();
        dragging = true; e.Pointer.Capture(this);
        DragStarted?.Invoke();
        SeekTo(e.GetPosition(this).X / Bounds.Width); e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (!dragging || Bounds.Width <= 0) return;
        SeekTo(e.GetPosition(this).X / Bounds.Width); e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (!dragging) return;
        if (Bounds.Width > 0) SeekTo(e.GetPosition(this).X / Bounds.Width);
        e.Pointer.Capture(null); e.Handled = true;
        EndDrag();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e) { EndDrag(); base.OnPointerCaptureLost(e); }

    private void EndDrag()
    {
        if (!dragging) return;
        dragging = false; DragEnded?.Invoke();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        double? to = e.Key switch
        {
            Key.Left or Key.Down => position - .01, Key.Right or Key.Up => position + .01,
            Key.PageDown => position - .1, Key.PageUp => position + .1, Key.Home => 0, Key.End => 1, _ => null,
        };
        if (to is not { } value) { base.OnKeyDown(e); return; }
        SeekTo(value); e.Handled = true;
    }
}

/// <summary>The toolhead player's look: colours, vector glyphs (24 x 24 boxes), button styles, check box template and collision pill.</summary>
internal static class PlayerBarLook
{
    internal static readonly IBrush Panel = Brush.Parse("#E61C1D20"), Frame = Brush.Parse("#3A3C40"), Inset = Brush.Parse("#33000000"),
        Outlined = Brush.Parse("#5A5D62"), Rule = Brush.Parse("#33FFFFFF"), TextBrush = Brush.Parse("#F2F2F2"), LabelBrush = Brush.Parse("#B4B6BA"),
        GlyphBrush = Brush.Parse("#EDEDED"), CollisionText = Brush.Parse("#FF8A80");
    private static readonly IBrush ButtonFill = Brush.Parse("#2C2D31"), ButtonHover = Brush.Parse("#3A3C41"), ButtonPressed = Brush.Parse("#46484E"),
        ButtonBorder = Brush.Parse("#3C3E43"), PrimaryHover = Brush.Parse("#FF8540");

    internal const string PlayGlyph = "M7,4.5 L19.5,12 L7,19.5 Z";
    internal const string PauseGlyph = "M6.5,4.5 H10.5 V19.5 H6.5 Z M13.5,4.5 H17.5 V19.5 H13.5 Z";
    internal const string StepBackGlyph = "M17,4.5 V19.5 L5,12 Z";
    internal const string ToStartGlyph = "M4,5 H6.5 V19 H4 Z M13.5,5.5 V18.5 L6.8,12 Z M20.5,5.5 V18.5 L13.8,12 Z";
    internal const string ToEndGlyph = "M3.5,5.5 V18.5 L10.2,12 Z M10.5,5.5 V18.5 L17.2,12 Z M17.5,5 H20 V19 H17.5 Z";
    internal const string StopGlyph = "M5,7 A2,2 0 0 1 7,5 H17 A2,2 0 0 1 19,7 V17 A2,2 0 0 1 17,19 H7 A2,2 0 0 1 5,17 Z";
    internal const string GaugeGlyph = "M4.2,17.5 A9,9 0 1 1 19.8,17.5 M12,15 L16,9.5 M6.8,12.2 L8.2,12.8 M12,6.8 V8.3 M17.2,12.2 L15.8,12.8";
    internal const string CodeGlyph = "M8,6.5 L2.5,12 L8,17.5 M16,6.5 L21.5,12 L16,17.5 M13.8,4.5 L10.2,19.5";
    internal const string LayersGlyph = "M12,3.5 L21,8 L12,12.5 L3,8 Z M3,12 L12,16.5 L21,12 M3,16 L12,20.5 L21,16";
    internal const string ClockGlyph = "M3,12 A9,9 0 1 0 21,12 A9,9 0 1 0 3,12 Z M12,7 V12 L15.5,14";
    internal const string CrosshairGlyph = "M5,12 A7,7 0 1 0 19,12 A7,7 0 1 0 5,12 Z M12,2 V6 M12,18 V22 M2,12 H6 M18,12 H22 M10.8,12 A1.2,1.2 0 1 0 13.2,12 A1.2,1.2 0 1 0 10.8,12 Z";
    internal const string ShieldCheckGlyph = "M12,2.8 L19.5,5.8 V11.5 C19.5,16 16.3,19.6 12,21.2 C7.7,19.6 4.5,16 4.5,11.5 V5.8 Z M8.6,11.9 L11,14.3 L15.6,9.7";
    internal const string ShieldGlyph = "M12,2.8 L19.5,5.8 V11.5 C19.5,16 16.3,19.6 12,21.2 C7.7,19.6 4.5,16 4.5,11.5 V5.8 Z M9,12 H15";
    internal const string WarningGlyph = "M12,3.5 L21.5,20 H2.5 Z M12,9.5 V14.2 M12,16.8 V17";
    private const string ChevronGlyph = "M0,0 L5,5 L10,0";
    private const string CheckGlyph = "M3.6,8.4 L6.8,11.4 L12.4,5.2";

    internal static Avalonia.Controls.Shapes.Path Glyph(string data, IBrush fill, double size = 16) => new()
    {
        Data = Geometry.Parse(data), Fill = fill, Width = size, Height = size, Stretch = Stretch.Uniform,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
    };

    internal static Avalonia.Controls.Shapes.Path Outline(string data, IBrush stroke, double size = 18)
    {
        var scale = size / 24;
        var geometry = Geometry.Parse(data);
        geometry.Transform = new ScaleTransform(scale, scale);
        return new()
        {
            Data = geometry, Stroke = stroke, StrokeThickness = 1.8 * Math.Max(1, scale), StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round,
            Width = size, Height = size, Stretch = Stretch.None, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
    }

    internal static TextBlock Label(string text, double size = 13, IBrush? brush = null) => new()
    {
        Text = text, FontSize = size, Foreground = brush ?? LabelBrush, VerticalAlignment = VerticalAlignment.Center
    };

    /// <summary>A bold status value; <paramref name="minWidth"/> keeps the row from jittering while the digits change.</summary>
    internal static TextBlock Value(double minWidth) => new()
    {
        Text = "—", FontSize = 15, FontWeight = FontWeight.Bold, Foreground = TextBrush, MinWidth = minWidth, VerticalAlignment = VerticalAlignment.Center
    };

    internal static Border Divider(double height, double margin = 0) => new()
    {
        Width = 1, Height = height, Background = Frame, Margin = new Thickness(margin, 0), VerticalAlignment = VerticalAlignment.Center
    };

    internal static void Pill(Border pill, Avalonia.Controls.Shapes.Path icon, TextBlock text, ToolheadCollisionStatus state)
    {
        var (fill, border, ink, glyph) = state switch
        {
            ToolheadCollisionStatus.None => (PillGreen, "#3A3FB86A", "#7FE0A0", ShieldCheckGlyph),
            ToolheadCollisionStatus.Found => (PillRed, "#55FF6B5E", "#FF8A80", WarningGlyph),
            _ => (PillGrey, "#33FFFFFF", "#B4B6BA", ShieldGlyph),
        };
        pill.Background = Brush.Parse(fill); pill.BorderBrush = Brush.Parse(border);
        var brush = Brush.Parse(ink);
        text.Foreground = brush; icon.Stroke = brush;
        var geometry = Geometry.Parse(glyph);
        geometry.Transform = new ScaleTransform(icon.Width / 24, icon.Width / 24);
        icon.Data = geometry;
    }

    internal const string PillGreen = "#2E389E5C", PillRed = "#38E5483A", PillGrey = "#22FFFFFF";

    internal static void DarkPopup(ComboBox box)
    {
        box.Resources["ThemeBackgroundBrush"] = Brush.Parse("#2A2B2F");
        box.Resources["ThemeForegroundBrush"] = Brushes.White;
        box.Resources["ThemeBorderMidBrush"] = Outlined;
        box.Resources["ThemeBorderLowBrush"] = Frame;
        box.Resources["ThemeControlHighlightMidBrush"] = ButtonHover;
        box.Resources["ThemeAccentBrush4"] = Brush.Parse("#5C3A22");
        box.Resources["ThemeAccentBrush3"] = Brush.Parse("#6E4426");
    }

    internal static void CheckTemplate(CheckBox box)
    {
        box.Cursor = new Cursor(StandardCursorType.Hand);
        box.Template = new Avalonia.Controls.Templates.FuncControlTemplate<CheckBox>((owner, scope) =>
        {
            var tick = new Avalonia.Controls.Shapes.Path { Data = Geometry.Parse(CheckGlyph), Stroke = Brushes.White, StrokeThickness = 2,
                StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round, Width = 16, Height = 16 };
            var square = new Border { Width = 18, Height = 18, CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1.5),
                VerticalAlignment = VerticalAlignment.Center, Child = tick };
            void Update()
            {
                var on = owner.IsChecked == true;
                square.Background = on ? ShellStyles.Accent : Brushes.Transparent;
                square.BorderBrush = on ? ShellStyles.Accent : Outlined;
                tick.IsVisible = on;
            }
            Update();
            owner.PropertyChanged += (_, e) => { if (e.Property == ToggleButton.IsCheckedProperty) Update(); };
            var presenter = new Avalonia.Controls.Presenters.ContentPresenter
            {
                Name = "PART_ContentPresenter", VerticalAlignment = VerticalAlignment.Center,
                [!Avalonia.Controls.Presenters.ContentPresenter.ContentProperty] = new Avalonia.Data.TemplateBinding(ContentControl.ContentProperty),
            };
            scope.Register(presenter.Name, presenter);
            return new StackPanel { Orientation = Orientation.Horizontal, Spacing = 9, Background = Brushes.Transparent, Children = { square, presenter } };
        });
    }

    /// <summary>The standard slider drawn as an orange track up to the thumb, grey after it, an orange thumb with a white ring.</summary>
    internal static void SliderTemplate(Slider slider)
    {
        slider.Cursor = new Cursor(StandardCursorType.Hand);
        slider.Template = new Avalonia.Controls.Templates.FuncControlTemplate<Slider>((owner, scope) =>
        {
            static Avalonia.Controls.Templates.FuncControlTemplate<RepeatButton> Bar(IBrush fill) => new((_, _) =>
                new Border { Height = 4, CornerRadius = new CornerRadius(2), Background = fill, VerticalAlignment = VerticalAlignment.Center });
            var decrease = new RepeatButton { Name = "PART_DecreaseButton", Focusable = false, Template = Bar(ShellStyles.Accent), Background = Brushes.Transparent };
            var increase = new RepeatButton { Name = "PART_IncreaseButton", Focusable = false, Template = Bar(SliderRest), Background = Brushes.Transparent };
            var thumb = new Thumb
            {
                Width = 15, Height = 15,
                Template = new Avalonia.Controls.Templates.FuncControlTemplate<Thumb>((_, _) => new Border
                { CornerRadius = new CornerRadius(7.5), Background = ShellStyles.Accent, BorderBrush = Brushes.White, BorderThickness = new Thickness(2.5) })
            };
            var track = new Track
            {
                Name = "PART_Track", Orientation = Orientation.Horizontal, DecreaseButton = decrease, IncreaseButton = increase, Thumb = thumb,
                [!Track.MinimumProperty] = new Avalonia.Data.TemplateBinding(RangeBase.MinimumProperty),
                [!Track.MaximumProperty] = new Avalonia.Data.TemplateBinding(RangeBase.MaximumProperty),
                [!Track.ValueProperty] = new Avalonia.Data.TemplateBinding(RangeBase.ValueProperty) { Mode = Avalonia.Data.BindingMode.TwoWay },
            };
            scope.Register(track.Name, track); scope.Register(decrease.Name, decrease); scope.Register(increase.Name, increase);
            return new Grid { Background = Brushes.Transparent, Children = { track } };
        });
    }

    private static readonly IBrush SliderRest = Brush.Parse("#5A5C60");

    internal static void AddStyles(Styles styles)
    {
        static Style Presenter(string cls, string state, IBrush fill) =>
            new(x => x.OfType<Button>().Class(cls).Class(state).Template().OfType<Avalonia.Controls.Presenters.ContentPresenter>().Name("PART_ContentPresenter"))
            { Setters = { new Setter(Avalonia.Controls.Presenters.ContentPresenter.BackgroundProperty, fill) } };
        styles.Add(new Style(x => x.OfType<Button>().Class("player"))
        {
            Setters = { new Setter(TemplatedControl.BackgroundProperty, ButtonFill), new Setter(TemplatedControl.BorderBrushProperty, ButtonBorder),
                new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(1)), new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(8)),
                new Setter(TemplatedControl.ForegroundProperty, GlyphBrush) }
        });
        styles.Add(new Style(x => x.OfType<Button>().Class("player-primary"))
        {
            Setters = { new Setter(TemplatedControl.BackgroundProperty, ShellStyles.Accent), new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(0)),
                new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(8)), new Setter(TemplatedControl.ForegroundProperty, Brushes.White) }
        });
        styles.Add(Presenter("player", ":pointerover", ButtonHover));
        styles.Add(Presenter("player", ":pressed", ButtonPressed));
        styles.Add(Presenter("player-primary", ":pointerover", PrimaryHover));
        styles.Add(Presenter("player-primary", ":pressed", ShellStyles.PrimaryButton));
        styles.Add(Presenter("player-pill", ":pointerover", Brushes.Transparent));
        styles.Add(Presenter("player-pill", ":pressed", Brushes.Transparent));
        styles.Add(new Style(x => x.OfType<Button>().Class("player-pill").Class(":pointerover").Descendant().OfType<Border>().Class("pill"))
        { Setters = { new Setter(Visual.OpacityProperty, .85) } });
        styles.Add(new Style(x => x.OfType<ComboBox>().Class("player-speed").Template().OfType<Avalonia.Controls.Shapes.Path>())
        {
            Setters = { new Setter(Avalonia.Controls.Shapes.Path.DataProperty, Geometry.Parse(ChevronGlyph)),
                new Setter(Avalonia.Controls.Shapes.Shape.FillProperty, null), new Setter(Avalonia.Controls.Shapes.Shape.StrokeProperty, GlyphBrush),
                new Setter(Avalonia.Controls.Shapes.Shape.StrokeThicknessProperty, 1.6), new Setter(Layoutable.WidthProperty, 11d),
                new Setter(Layoutable.HeightProperty, 6d), new Setter(Avalonia.Controls.Shapes.Shape.StretchProperty, Stretch.Uniform) }
        });
    }
}
