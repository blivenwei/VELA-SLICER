using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Vela.Application.Device.Camera;
using static Vela.Desktop.Device.DeviceVisuals;

namespace Vela.Desktop.Device;

/// <summary>"Camera" card of the device page. Starts idle and connects only when the user presses play. Pure presentation:
/// MainWindow owns the <see cref="CameraStream"/> and pushes frames and status here.</summary>
internal sealed class DeviceCameraPanel : UserControl
{
    private readonly Image video = new() { Name = "DeviceCameraImage", Stretch = Stretch.Uniform };
    private readonly TextBlock message = new() { Name = "DeviceCameraMessage", Foreground = Brush.Parse("#C9CDCE"), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, MaxWidth = 420, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly Border messageBox;
    private readonly StackPanel idle;
    private readonly TextBlock idleText = new() { Name = "DeviceCameraIdleText", Foreground = Brush.Parse("#C9CDCE"), FontSize = 14, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly TextBlock info = new() { Name = "DeviceCameraInfo", Foreground = Brush.Parse("#E0E0E0"), FontSize = 11 };
    private readonly Border infoBox;
    private readonly TextBlock note = new() { Name = "DeviceCameraNote", Foreground = Muted, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12, 6), IsVisible = false };
    private Bitmap? frame;
    private readonly Queue<DateTime> frameTimes = new();

    public Button StartButton { get; }
    public Button PlayButton { get; }
    public Button SnapshotButton { get; } = IconButton("DeviceCameraSnapshot", "monitor_camera", LocalText.Get("Save snapshot"), 20);
    public Button DiagnosticsButton { get; } = StripButton("DeviceCameraDiagnostics", LocalText.Get("Copy camera diagnostics"));
    public Button FullscreenButton { get; } = StripButton("DeviceCameraFullscreen", LocalText.Get("Full screen"));
    /// <summary>Opens the live print view; greyed with the reason when the printed file cannot be followed.</summary>
    public Button LiveViewButton { get; } = StripButton("DeviceCameraLiveView", LocalText.Get("Live print view"));
    public Bitmap? Frame => frame;
    public bool IsIdle { get; private set; } = true;

    private static Button StripButton(string name, string text) => new()
    {
        Name = name, Content = text, Padding = new Thickness(8, 2), FontSize = 12, MinWidth = 0, MinHeight = 0,
        Background = Brushes.Transparent, BorderBrush = CardBorder, BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center,
    };

    public DeviceCameraPanel()
    {
        PlayButton = new Button
        {
            Name = "DeviceCameraPlay", Padding = new Thickness(0), Background = Brushes.Transparent, BorderThickness = new Thickness(0), MinWidth = 0, MinHeight = 0,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(10),
            Content = ShellStyles.Icon("media_stop", 30), [ToolTip.TipProperty] = LocalText.Get("Stop video"),
        };
        StartButton = new Button
        {
            Name = "DeviceCameraStart", Padding = new Thickness(0), Background = Brushes.Transparent, BorderThickness = new Thickness(0), MinWidth = 0, MinHeight = 0,
            HorizontalAlignment = HorizontalAlignment.Center, Content = ShellStyles.Icon("media_play", 56), [ToolTip.TipProperty] = LocalText.Get("Play video"),
        };
        idle = new StackPanel { Name = "DeviceCameraIdle", Spacing = 12, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Children = { StartButton, idleText } };
        infoBox = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(150, 0, 0, 0)), CornerRadius = new CornerRadius(3), Padding = new Thickness(6, 2),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(10), Child = info,
        };
        messageBox = new Border
        {
            Name = "DeviceCameraMessageBox",
            Background = new SolidColorBrush(Color.FromArgb(140, 0, 0, 0)), CornerRadius = new CornerRadius(4), Padding = new Thickness(14, 8),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Child = message,
        };
        var screen = new Grid { Background = Video, MinHeight = 200, Children = { video, messageBox, idle, PlayButton, infoBox } };
        var body = new DockPanel { Children = { note, screen } };
        DockPanel.SetDock(note, Dock.Bottom);
        ToolTip.SetShowOnDisabled(LiveViewButton, true);
        Content = Card(LocalText.Get("Camera"), body, "DeviceCameraCard", SnapshotButton, LiveViewButton, DiagnosticsButton, FullscreenButton);
        SetIdle(true, null);
    }

    /// <summary>Idle: the play button and "Camera not on" (or why it stopped); the last frame is cleared.</summary>
    public void SetIdle(bool on, string? reason)
    {
        IsIdle = on;
        idle.IsVisible = on;
        PlayButton.IsVisible = !on;
        infoBox.IsVisible = !on;
        if (on)
        {
            Clear();
            messageBox.IsVisible = false;
            idleText.Text = reason ?? LocalText.Get("Camera not on");
            note.IsVisible = false;
        }
        else SetMessage(LocalText.Get("Wait for device response..."));
        SnapshotButton.IsEnabled = frame is not null;
    }

    public void SetFullscreen(bool on) => FullscreenButton.Content = LocalText.Get(on ? "Exit full screen" : "Full screen");

    public void ShowFrame(Bitmap bitmap)
    {
        if (IsIdle) { bitmap.Dispose(); return; }
        var old = frame;
        frame = bitmap;
        video.Source = bitmap;
        old?.Dispose();
        messageBox.IsVisible = false;
        var now = DateTime.UtcNow;
        frameTimes.Enqueue(now);
        while (frameTimes.Count > 0 && now - frameTimes.Peek() > TimeSpan.FromSeconds(2)) frameTimes.Dequeue();
    }

    public void Render(CameraEndpoint? endpoint, CameraStatus? status, bool connected)
    {
        SnapshotButton.IsEnabled = frame is not null;
        if (IsIdle) return;
        note.IsVisible = endpoint is { Note: not (CameraNote.None or CameraNote.SnapmakerMonitor) };
        note.Text = endpoint is null ? "" : NoteText(endpoint);
        if (endpoint is null) { info.Text = ""; SetMessage(connected ? LocalText.Get("Wait for device response...") : LocalText.Get("The camera is shown when the printer is connected.")); return; }
        if (!endpoint.IsUsable) { info.Text = ""; SetMessage(LocalText.Get("Camera unavailable")); return; }
        double fps = frameTimes.Count >= 2 ? (frameTimes.Count - 1) / Math.Max(0.001, (frameTimes.Last() - frameTimes.Peek()).TotalSeconds) : 0;
        string mode = status?.Mode switch { CameraMode.Snapshot => LocalText.Get("Snapshots"), CameraMode.SnapmakerMonitor => "Snapmaker", _ => "MJPEG" };
        switch (status?.State)
        {
            case CameraState.Streaming:
                info.Text = fps > 0 ? mode + " · " + fps.ToString("0", CultureInfo.InvariantCulture) + " fps" : mode;
                if (frame is not null) messageBox.IsVisible = false;
                break;
            case CameraState.Retrying:
                info.Text = mode;
                SetMessage(Format(LocalText.Get("Camera unavailable. Retrying in {0} s…"), Math.Max(1, (int)Math.Ceiling(status.NextRetryIn?.TotalSeconds ?? 1))));
                ToolTip.SetTip(messageBox, status.Error);
                break;
            case CameraState.Failed:
                info.Text = mode;
                SetMessage(LocalText.Get("Camera start failed") + (status.Error is { Length: > 0 } e ? "\n" + e : ""));
                break;
            default:
                info.Text = mode;
                if (frame is null) SetMessage(LocalText.Get("Wait for device response..."));
                break;
        }
    }

    private static string NoteText(CameraEndpoint endpoint) => endpoint.Note switch
    {
        CameraNote.DefaultUrls => LocalText.Get("The printer lists no camera; trying the default address /webcam/."),
        CameraNote.AdaptiveSnapshots => LocalText.Get("Adaptive MJPEG camera: shown as snapshots, about one per second."),
        CameraNote.UnsupportedServiceSnapshots => Format(LocalText.Get("The camera service \"{0}\" is not played here; snapshots are shown instead."), endpoint.Service ?? "?"),
        CameraNote.OtherHost => LocalText.Get("The camera is on another network address; only the printer itself is contacted."),
        CameraNote.NoUrl => LocalText.Get("The printer's camera entry has no usable address."),
        CameraNote.Disabled => LocalText.Get("The printer's camera is disabled."),
        _ => "",
    };

    private void SetMessage(string text)
    {
        message.Text = text;
        messageBox.IsVisible = true;
    }

    public void Clear()
    {
        var old = frame; frame = null; video.Source = null; old?.Dispose();
        frameTimes.Clear();
    }
}
