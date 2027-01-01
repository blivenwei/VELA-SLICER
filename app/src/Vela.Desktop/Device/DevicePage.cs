using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Input;
using Vela.Application.Device;
using Vela.Application.Device.Control;
using Vela.Application.Tco;
using Vela.Application.Upload;
using static Vela.Desktop.Device.DeviceVisuals;

namespace Vela.Desktop.Device;

public enum DeviceSection { Status, Storage, Firmware, Assistant, Agent }

/// <summary>"Device" notebook page: left column with the printer and the sections (device status / storage / firmware / assistant);
/// the status section has the camera above the progress card in the centre and the control card above the four tool heads on the
/// right. Pure presentation: state arrives through <see cref="Render"/>, user actions leave as <see cref="CommandRequested"/>, and
/// <see cref="ApplyGate"/> enables only what the command gate allows; MainWindow owns the monitor, the camera stream and the
/// controller.</summary>
internal sealed class DevicePage : UserControl
{
    private readonly TextBlock connection = new() { Name = "DeviceConnection", VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeight.SemiBold, FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly Ellipse connectionDot = new() { Width = 9, Height = 9, VerticalAlignment = VerticalAlignment.Center };
    private readonly Border banner;
    private readonly TextBlock bannerText = new() { Name = "DeviceBannerText", TextWrapping = TextWrapping.Wrap, Foreground = Ink, FontWeight = FontWeight.SemiBold };
    private readonly TextBlock bannerDetail = new() { Name = "DeviceBannerDetail", TextWrapping = TextWrapping.Wrap, Foreground = Muted, FontSize = 11 };
    private readonly TextBlock headPlan = new() { Name = "DeviceHeadPlan", TextWrapping = TextWrapping.Wrap, Foreground = Muted, FontSize = 11, IsVisible = false };
    private readonly Border refilledBar;
    private readonly TextBlock refilledText = new() { Name = "DeviceHeadRefilledText", TextWrapping = TextWrapping.Wrap, Foreground = Ink, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button refilledChange = new() { Name = "DeviceHeadRefilledChange", Padding = new Thickness(12, 4), VerticalAlignment = VerticalAlignment.Center };
    private readonly Button refilledClose = new() { Name = "DeviceHeadRefilledClose", Content = "✕", Padding = new Thickness(8, 4), MinWidth = 0, VerticalAlignment = VerticalAlignment.Center, Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
    private readonly Image thumbnail = new() { Name = "DeviceThumbnail", Stretch = Stretch.Uniform, Width = 108, Height = 108 };
    private readonly TextBlock thumbnailPlaceholder = new() { Text = "—", FontSize = 28, Foreground = ThemePalette.Brush("#C4C8C8"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock file = new() { Name = "DeviceFile", FontSize = 14, FontWeight = FontWeight.SemiBold, Foreground = Ink, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock state = new() { Name = "DeviceState", FontWeight = FontWeight.SemiBold };
    private readonly TextBlock printTime = new() { Name = "DevicePrintTime", Foreground = Muted };
    private readonly ProgressBar progressBar = new() { Name = "DeviceProgressBar", Minimum = 0, Maximum = 100, Height = 6, MinHeight = 6, Foreground = Accent, Background = Track, CornerRadius = new CornerRadius(3) };
    private readonly TextBlock percent = new() { Name = "DeviceProgress", FontSize = 30, FontWeight = FontWeight.SemiBold, Foreground = Ink, VerticalAlignment = VerticalAlignment.Bottom };
    private readonly TextBlock layer = new() { Name = "DeviceLayer", FontWeight = FontWeight.SemiBold, Foreground = Ink };
    private readonly TextBlock remaining = new() { Name = "DeviceRemaining", FontWeight = FontWeight.SemiBold, Foreground = Ink };
    private readonly TextBlock finish = new() { Name = "DeviceFinish", FontWeight = FontWeight.SemiBold, Foreground = Ink, HorizontalAlignment = HorizontalAlignment.Right };
    private readonly TextBlock remainingSource = new() { Name = "DeviceRemainingSource", TextWrapping = TextWrapping.Wrap, Foreground = Muted, FontSize = 11 };
    private readonly TextBlock remainingDetail = new() { Name = "DeviceRemainingDetail", TextWrapping = TextWrapping.Wrap, Foreground = Muted, FontSize = 11 };
    private readonly TextBlock activeHead = new() { Name = "DeviceActiveHead", FontWeight = FontWeight.SemiBold, Foreground = Ink };
    private readonly StackPanel commandLog = new() { Name = "DeviceCommandLog" };
    private int selectedHead;
    private bool manualHead;
    private PrinterStatusSnapshot? lastStatus;
    private PrinterLimits? lastLimits;
    private readonly Dictionary<DeviceSection, Button> nav = [];
    private readonly Dictionary<DeviceSection, Control> views = [];
    private readonly StackPanel alerts = new() { Name = "DeviceAlerts" }, console = new() { Name = "DeviceConsole" };
    internal DeviceStorageView Storage { get; } = new() { Name = "DeviceStorage" };
    private readonly Grid firmware = new() { Name = "DeviceFirmware", ColumnDefinitions = new ColumnDefinitions("Auto,*"), RowSpacing = 10, ColumnSpacing = 24 };
    private readonly Grid statusView, centre;
    private readonly Control rightColumn, progressCard, body;
    private readonly StackPanel empty;
    private bool fullscreen;

    public Button AddressButton { get; } = new() { Name = "DeviceEditAddress", Content = LocalText.Get("Printer address…"), Padding = new Thickness(8, 2), FontSize = 11, MinHeight = 0 };
    public Button ReconnectButton { get; } = new() { Name = "DeviceReconnect", Content = LocalText.Get("Reconnect now"), Padding = new Thickness(8, 2), FontSize = 11, MinHeight = 0, IsVisible = false };
    public Button SetupButton { get; } = new() { Name = "DeviceSetAddress", Content = LocalText.Get("Set printer address…"), Padding = new Thickness(14, 5), HorizontalAlignment = HorizontalAlignment.Center };
    public DeviceCameraPanel Camera { get; } = new() { Name = "DeviceCamera" };
    public DeviceControlPanel ControlCard { get; } = new() { Name = "DeviceControl" };
    /// <summary>The section of a printer agent a plugin provides: one nav entry per agent, one view drawing the selected agent. Shown
    /// instead of the Snapmaker body while selected.</summary>
    internal PluginPrinterView Agents { get; } = new() { Name = "DeviceAgent", IsVisible = false };
    public string? AgentSection { get; private set; }
    private readonly Dictionary<string, Button> agentNav = new(StringComparer.Ordinal);
    private StackPanel? sidebarPanel;
    private bool snapmakerConfigured;
    public Button PauseButton { get; } = PrintButton("DevicePause", "print_control_pause");
    public Button StopButton { get; } = PrintButton("DeviceStop", "print_control_stop");
    public Button SkipPartsButton { get; } = PrintButton("DeviceSkipParts", "print_control_partskip");
    public Button ChangeHeadsButton { get; } = PrintButton("DeviceChangeHeads", "sync_filament");
    public TextBox HeadTarget => ControlCard.HeadTarget;
    public Button LoadButton => ControlCard.LoadButton;
    public Button UnloadButton => ControlCard.UnloadButton;
    /// <summary>The one selected head of the page (extruder tabs, head temperatures, tool-head tiles): the active
    /// extruder, following tool changes, until the user picks one; that pick holds until the page is reopened.</summary>
    public int SelectedHead => manualHead ? selectedHead : Math.Max(0, lastStatus?.ActiveHead ?? 0);
    public bool HeadPickedByUser => manualHead;
    public event Action<DeviceCommand>? CommandRequested;
    /// <summary>A head's filament slot was clicked: the main window opens the material settings window.</summary>
    public event Action<int>? FilamentSlotRequested;
    /// <summary>The skip parts button: the main window opens the dialog.</summary>
    public event Action? SkipPartsRequested;
    /// <summary>The change heads button (or the notice that the printer took another head by itself): the main window opens the dialog.</summary>
    public event Action? ChangeHeadsRequested;
    /// <summary>The user closed that notice.</summary>
    public event Action? HeadRefilledClosed;
    public DeviceSection Section { get; private set; } = DeviceSection.Status;
    /// <summary>The printer selector of the header (arrow + printer name; the list drops down on a click).</summary>
    internal DeviceSelector Selector { get; } = new();
    private string? agentHeader;
    private string? u1HostTip;
    public bool IsFullscreen => fullscreen;
    public event Action? SectionChanged;

    public DevicePage()
    {
        Background = Page;
        var sidebar = new StackPanel { Spacing = 0 };
        var identity = new StackPanel
        {
            Spacing = 6, Margin = new Thickness(14, 14, 14, 12),
            Children =
            {
                Selector.Header,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { connectionDot, connection } },
                new WrapPanel { Orientation = Orientation.Horizontal, Children = { AddressButton, ReconnectButton } },
            },
        };
        identity.Children.Add(Selector.Popup);
        AddressButton.Margin = new Thickness(0, 2, 6, 2); ReconnectButton.Margin = new Thickness(0, 2, 0, 2);
        sidebar.Children.Add(identity);
        sidebar.Children.Add(new Border { Height = 1, Background = CardBorder, Margin = new Thickness(0, 0, 0, 6) });
        foreach (var (section, text, icon) in new[]
        {
            (DeviceSection.Status, LocalText.Get("Device Status"), "monitor_speed"), (DeviceSection.Storage, LocalText.Get("Storage"), "param_gcode"),
            (DeviceSection.Firmware, LocalText.Get("Firmware"), "settings"), (DeviceSection.Assistant, LocalText.Get("Assistant"), "note"),
        })
        {
            var button = new Button
            {
                Name = "DeviceNav_" + section, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(16, 9), Background = Brushes.Transparent, BorderThickness = new Thickness(3, 0, 0, 0), CornerRadius = new CornerRadius(0),
                MinHeight = 0, Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { ShellStyles.Icon(icon, 16), Label(text, Ink, 13) } },
            };
            button.Click += (_, _) => ShowSection(section);
            nav[section] = button;
            sidebar.Children.Add(button);
        }
        sidebarPanel = sidebar;
        var left = new Border { Background = CardBackground, BorderBrush = CardBorder, BorderThickness = new Thickness(0, 0, 1, 0), Child = sidebar };

        banner = new Border
        {
            Name = "DeviceBanner", IsVisible = false, Background = AmberBackground, BorderBrush = AmberBorder, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4), Padding = new Thickness(14, 8), Margin = new Thickness(0, 0, 0, 10),
            Child = new StackPanel { Spacing = 3, Children = { bannerText, bannerDetail } },
        };

        refilledChange.Content = LocalText.Get("Change Heads");
        refilledChange.Click += (_, _) => ChangeHeadsRequested?.Invoke();
        refilledClose.Click += (_, _) => HeadRefilledClosed?.Invoke();
        ToolTip.SetTip(refilledClose, LocalText.Get("Close"));
        var refilled = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8, Children = { refilledText, refilledChange, refilledClose } };
        Grid.SetColumn(refilledChange, 1); Grid.SetColumn(refilledClose, 2);
        refilledBar = new Border
        {
            Name = "DeviceHeadRefilled", IsVisible = false, Background = AmberBackground, BorderBrush = AmberBorder, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4), Padding = new Thickness(14, 6), Margin = new Thickness(0, 0, 0, 10), Child = refilled,
        };

        progressCard = BuildProgressCard();
        centre = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), RowSpacing = 12 };
        centre.Children.Add(Camera);
        Grid.SetRow(progressCard, 1); centre.Children.Add(progressCard);
        PauseButton.Click += (_, _) => CommandRequested?.Invoke(lastStatus?.State == PrintJobState.Paused ? DeviceCommand.Resume() : DeviceCommand.Pause());
        StopButton.Click += (_, _) => CommandRequested?.Invoke(DeviceCommand.Cancel(false));
        SkipPartsButton.Click += (_, _) => SkipPartsRequested?.Invoke();
        ChangeHeadsButton.Click += (_, _) => ChangeHeadsRequested?.Invoke();
        ControlCard.CommandRequested += c => CommandRequested?.Invoke(c);
        ControlCard.HeadPicked += SelectHead;
        ControlCard.FilamentSlotClicked += head => FilamentSlotRequested?.Invoke(head);
        rightColumn = new ScrollViewer { Content = ControlCard };
        statusView = new Grid { ColumnDefinitions = new ColumnDefinitions("*,12,430") };
        statusView.Children.Add(centre);
        Grid.SetColumn(rightColumn, 2); statusView.Children.Add(rightColumn);
        views[DeviceSection.Status] = statusView;
        views[DeviceSection.Storage] = Storage;
        views[DeviceSection.Firmware] = DeviceSections.Firmware(firmware, new TextBlock
        {
            Text = LocalText.Get("Firmware updates are done on the printer's screen; this page only reads the versions."), Foreground = Muted, TextWrapping = TextWrapping.Wrap,
        });
        views[DeviceSection.Assistant] = DeviceSections.Assistant(alerts, console, commandLog);
        var sections = new Panel();
        foreach (var view in views.Values) sections.Children.Add(view);
        DockPanel.SetDock(banner, Dock.Top); DockPanel.SetDock(refilledBar, Dock.Top);
        body = new DockPanel { Margin = new Thickness(14, 12), Children = { banner, refilledBar, sections } };
        Camera.FullscreenButton.Click += (_, _) => SetFullscreen(!fullscreen);

        empty = new StackPanel
        {
            Name = "DeviceNotConfigured", Spacing = 14, IsVisible = false, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = LocalText.Get("No printer address is set."), FontSize = 15, FontWeight = FontWeight.SemiBold, Foreground = Ink, HorizontalAlignment = HorizontalAlignment.Center },
                new TextBlock { Text = LocalText.Get("The device page shows the printer's camera, status and controls through Moonraker."),
                    Foreground = Muted, TextWrapping = TextWrapping.Wrap, MaxWidth = 460, TextAlignment = TextAlignment.Center },
                SetupButton,
            },
        };
        var root = new Grid { ColumnDefinitions = new ColumnDefinitions("210,*") };
        root.Children.Add(left);
        var main = new Panel { Children = { body, empty, Agents } };
        Grid.SetColumn(main, 1); root.Children.Add(main);
        Content = root;
        ShowSection(DeviceSection.Status);
        Render(null, null);
    }

    private Control BuildProgressCard()
    {
        var thumb = new Border
        {
            Width = 116, Height = 116, Background = ThemePalette.Brush("#F2F3F3"), CornerRadius = new CornerRadius(4), VerticalAlignment = VerticalAlignment.Top,
            Child = new Panel { Children = { thumbnailPlaceholder, thumbnail } },
        };
        var figures = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 18 };
        figures.Children.Add(percent);
        var layerBox = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom, Spacing = 1, Children = { Label(LocalText.Get("Current layer"), Muted, 11), layer } };
        Grid.SetColumn(layerBox, 1); figures.Children.Add(layerBox);
        finish.VerticalAlignment = VerticalAlignment.Bottom;
        Grid.SetColumn(finish, 2); figures.Children.Add(finish);
        var details = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Children =
            {
                Label(LocalText.Get("Active head") + ": ", Muted, 11), activeHead,
            },
        };
        activeHead.FontSize = 11;
        var text = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                file,
                StateRow(),
                progressBar, figures, remainingSource, remainingDetail, details, headPlan,
            },
        };
        var layout = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 16, Margin = new Thickness(14, 12) };
        layout.Children.Add(thumb);
        Grid.SetColumn(text, 1); layout.Children.Add(text);
        var actions = new StackPanel { Spacing = 10, VerticalAlignment = VerticalAlignment.Top, Children = { PauseButton, StopButton, SkipPartsButton, ChangeHeadsButton } };
        Grid.SetColumn(actions, 2); layout.Children.Add(actions);
        return Card(LocalText.Get("Printing progress"), layout, "DeviceProgressCard");
    }

    private static Button PrintButton(string name, string icon) => new()
    {
        Name = name, Width = 40, Height = 40, CornerRadius = new CornerRadius(20), Padding = new Thickness(0), MinWidth = 0, MinHeight = 0,
        Background = ThemePalette.Brush("#F2F3F3"), BorderBrush = CardBorder, BorderThickness = new Thickness(1), Content = ShellStyles.Icon(icon, 18),
    };

    /// <summary>Enables what the gate allows now (load/unload and stop are checked as confirmed: MainWindow asks first).</summary>
    public void ApplyGate(Func<DeviceCommand, GateDecision> check)
    {
        ControlCard.ApplyGate(check);
        bool paused = lastStatus?.State == PrintJobState.Paused;
        PauseButton.Content = ShellStyles.Icon(paused ? "print_control_resume" : "print_control_pause", 18);
        Gate(PauseButton, check(paused ? DeviceCommand.Resume() : DeviceCommand.Pause()), LocalText.Get(paused ? "Resume" : "Pause"));
        Gate(StopButton, check(DeviceCommand.Cancel(true)), LocalText.Get("Stop"));
        Gate(SkipPartsButton, check(PartSkipDialog.Probe(lastStatus)), LocalText.Get("Skip parts"));
        Gate(ChangeHeadsButton, HeadChangeAvailable(lastStatus), LocalText.Get("Change heads: print a color with another nozzle from here on"));
    }

    /// <summary>The window opens for any print of a printer that reports its heads; what needs a pause waits for it inside.</summary>
    internal static GateDecision HeadChangeAvailable(PrinterStatusSnapshot? status) =>
        status is null ? GateDecision.Refuse(GateRefusal.Disconnected, "no status")
        : !status.IsJobActive || status.Filename is null ? GateDecision.Refuse(GateRefusal.NotPrinting, "no print is running")
        : status.ExtruderMap.IsDefaultOrEmpty || status.PausedHeads is null ? GateDecision.Refuse(GateRefusal.NotSupported, "changing heads needs the U1")
        : new(true, GateRefusal.None, "ok", null);

    /// <summary>The next planned head change (or that it was not made) under the progress; null hides it.</summary>
    internal void ShowHeadPlan(string? text, bool problem)
    {
        headPlan.IsVisible = text is not null;
        headPlan.Text = text ?? "";
        headPlan.Foreground = problem ? RedText : Muted;
    }

    /// <summary>"Head 3 ran out …" above the page until it is closed or no longer true; null hides it.</summary>
    internal void ShowHeadRefilled(string? text)
    {
        refilledBar.IsVisible = text is not null;
        if (text is not null && refilledText.Text != text) refilledText.Text = text;
    }

    private static void Gate(Control control, GateDecision decision, string? tip)
    {
        if (control.IsEnabled != decision.Allowed) control.IsEnabled = decision.Allowed;
        control.Opacity = decision.Allowed ? 1 : 0.45;
        ToolTip.SetTip(control, decision.Allowed ? tip : DeviceControlPanel.RefusalText(decision.Refusal));
    }

    public void SetCommandStatus(string text, bool error) => ControlCard.SetStatus(text, error);

    public void RenderCommandLog(IReadOnlyList<DeviceCommandRecord> records) => DeviceSections.RenderCommandLog(commandLog, records);

    public void ShowSection(DeviceSection section)
    {
        if (section == DeviceSection.Agent && AgentSection is null) section = DeviceSection.Status;
        Section = section;
        if (section != DeviceSection.Agent) AgentSection = null;
        foreach (var (key, view) in views) view.IsVisible = key == section;
        ApplyBodyVisibility();
        foreach (var (key, button) in nav) Highlight(button, key == section);
        foreach (var (id, button) in agentNav) Highlight(button, section == DeviceSection.Agent && id == AgentSection);
        UpdateHeader();
        SectionChanged?.Invoke();
    }

    private static void Highlight(Button button, bool on)
    {
        button.Background = on ? Selected : Brushes.Transparent;
        button.BorderBrush = on ? Accent : Brushes.Transparent;
    }

    public void ShowAgentSection(string agentId)
    {
        if (!agentNav.ContainsKey(agentId)) return;
        AgentSection = agentId;
        ShowSection(DeviceSection.Agent);
    }

    /// <summary>The nav entries of the plugin printer agents (id, section title), after the built-in sections. An agent that
    /// left while its section was shown sends the page back to the device status.</summary>
    public void SetAgentSections(IReadOnlyList<(string Id, string Title)> agents)
    {
        if (sidebarPanel is null) return;
        foreach (var (id, button) in agentNav.ToArray())
            if (agents.All(a => a.Id != id)) { sidebarPanel.Children.Remove(button); agentNav.Remove(id); }
        foreach (var (id, title) in agents)
        {
            if (agentNav.TryGetValue(id, out var existing))
            {
                if (existing.Content is StackPanel { Children: [_, TextBlock text] }) text.Text = title;
                continue;
            }
            var button = new Button
            {
                Name = "DeviceNav_Agent_" + id, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(16, 9), Background = Brushes.Transparent, BorderThickness = new Thickness(3, 0, 0, 0), CornerRadius = new CornerRadius(0),
                MinHeight = 0, Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { ShellStyles.Icon("monitor_printer", 16), Label(title, Ink, 13) } },
            };
            var agentId = id;
            button.Click += (_, _) => ShowAgentSection(agentId);
            agentNav[id] = button;
            sidebarPanel.Children.Add(button);
        }
        if (Section == DeviceSection.Agent && (AgentSection is null || !agentNav.ContainsKey(AgentSection))) ShowSection(DeviceSection.Status);
    }

    public IReadOnlyList<string> AgentSectionIds => agentNav.Keys.ToArray();

    /// <summary>The name the header shows while a printer agent's section is open: its connected printer, or the section title.</summary>
    public void SetAgentHeader(string? name)
    {
        agentHeader = name;
        UpdateHeader();
    }

    /// <summary>The header names the printer shown: the U1 by its model (not the network host name, owner 12-08; the host name is the
    /// tooltip), a plugin agent's section by its connected printer.</summary>
    private void UpdateHeader()
    {
        if (Section == DeviceSection.Agent && AgentSection is { } id)
            Selector.SetHeader(agentHeader is { Length: > 0 } name ? name : agentNav.TryGetValue(id, out var b) && b.Content is StackPanel { Children: [_, TextBlock t] } ? t.Text ?? "" : "", null);
        else Selector.SetHeader("Snapmaker U1", u1HostTip);
    }

    public void SetFullscreen(bool on)
    {
        fullscreen = on;
        progressCard.IsVisible = !on;
        rightColumn.IsVisible = !on;
        Grid.SetColumnSpan(centre, on ? 3 : 1);
        Camera.SetFullscreen(on);
    }

    public void Render(PrinterAddress? printer, DeviceSnapshot? snapshot)
    {
        bool configured = printer is not null;
        snapmakerConfigured = configured;
        ApplyBodyVisibility();
        AddressButton.IsVisible = configured;
        u1HostTip = snapshot?.Info.Hostname is { Length: > 0 } host ? host : null;
        UpdateHeader();
        if (printer is null) { connection.Text = LocalText.Get("Offline"); connectionDot.Fill = Muted; banner.IsVisible = false; ReconnectButton.IsVisible = false; return; }
        RenderConnection(snapshot);
        var status = snapshot?.Status;
        RenderProgress(status, snapshot?.Remaining ?? LiveRemainingTime.None, snapshot?.Info.Thumbnail);
        lastStatus = status;
        lastLimits = snapshot?.Limits;
        ControlCard.Render(status, snapshot?.Limits, SelectedHead);
        DeviceSections.RenderFirmware(firmware, snapshot);
        DeviceSections.RenderAssistant(alerts, console, snapshot);
        var faded = snapshot is { IsStale: true } ? 0.55 : 1.0;
        progressCard.Opacity = faded;
        rightColumn.Opacity = faded;
    }

    private void ApplyBodyVisibility()
    {
        if (empty is null || body is null) return;
        bool agent = Section == DeviceSection.Agent;
        Agents.IsVisible = agent;
        empty.IsVisible = !agent && !snapmakerConfigured;
        body.IsVisible = !agent && snapmakerConfigured;
    }

    private void RenderConnection(DeviceSnapshot? snapshot)
    {
        ReconnectButton.IsVisible = snapshot is { Connection: DeviceConnectionState.Reconnecting or DeviceConnectionState.Connecting, FailedAttempts: > 0 };
        switch (snapshot?.Connection)
        {
            case DeviceConnectionState.Connected:
                connection.Text = LocalText.Get("Connected");
                connection.Foreground = GreenText; connectionDot.Fill = Accent;
                banner.IsVisible = false;
                return;
            case DeviceConnectionState.Reconnecting:
                connection.Text = LocalText.Get("Connection lost");
                connection.Foreground = RedText; connectionDot.Fill = RedText;
                bannerText.Text = Format(LocalText.Get("Connection to the printer was lost. Reconnecting (attempt {0})…"), snapshot.FailedAttempts);
                bannerDetail.Text = Detail(snapshot, LocalText.Get("Showing the last status received at {0}."));
                banner.IsVisible = true;
                return;
            case DeviceConnectionState.Connecting when snapshot.FailedAttempts > 0:
                connection.Text = LocalText.Get("Cannot connect");
                connection.Foreground = RedText; connectionDot.Fill = RedText;
                bannerText.Text = Format(LocalText.Get("Cannot reach the printer. Retrying (attempt {0})…"), snapshot.FailedAttempts);
                bannerDetail.Text = Detail(snapshot, null);
                banner.IsVisible = true;
                return;
            case DeviceConnectionState.Stopped:
                connection.Text = LocalText.Get("Not monitoring");
                connection.Foreground = Muted; connectionDot.Fill = Muted;
                banner.IsVisible = false;
                return;
            default:
                connection.Text = LocalText.Get("Connecting…");
                connection.Foreground = AmberText; connectionDot.Fill = AmberBorder;
                banner.IsVisible = false;
                return;
        }
    }

    private static string Detail(DeviceSnapshot snapshot, string? lastFormat)
    {
        var parts = new List<string>();
        if (lastFormat is not null && snapshot.LastUpdate is { } at) parts.Add(Format(lastFormat, at.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture)));
        if (snapshot.NextRetryIn is { } retry) parts.Add(Format(LocalText.Get("Next attempt in {0} s."), Math.Max(1, (int)Math.Ceiling(retry.TotalSeconds))));
        if (snapshot.LastError is { Length: > 0 } error) parts.Add(snapshot.LastErrorCode + ": " + error);
        return string.Join(" ", parts);
    }

    private string? thumbnailFor;

    private void RenderProgress(PrinterStatusSnapshot? status, LiveRemainingTime reading, DeviceThumbnail? thumb)
    {
        file.Text = status?.Filename ?? (status is null ? "—" : LocalText.Get("No print in progress"));
        state.Text = StateText(status);
        state.Foreground = status?.State switch { PrintJobState.Printing => GreenText, PrintJobState.Paused => AmberText, PrintJobState.Error => RedText, PrintJobState.Complete => Accent, _ => Ink };
        bool job = status is { State: PrintJobState.Printing or PrintJobState.Paused or PrintJobState.Complete };
        // the time since the print was started, start sequence included: the same printer clock as the live print view's preparation
        // timer; print_duration starts part-way into the start sequence
        printTime.Text = (status?.TotalDuration ?? status?.PrintDuration) is { } d && status!.State != PrintJobState.Standby && d > 0 && !ClockStartedAgain(status, reading)
            ? Format(LocalText.Get("Elapsed {0}"), Duration(d + reading.ElapsedBefore)) : "";
        // Progress by time, from the same source as the remaining time. The printer's own figure is the file position in bytes, which runs
        // ahead where a layer is dense in small segments (a ribbed tower base put the first layer of one file at 18 %). The byte figure is
        // the fallback when no remaining time is known.
        double? fraction = status?.State == PrintJobState.Complete ? 1 : TimeFraction(status, reading)
            ?? status?.Progress ?? (status is { FilePosition: { } fp, FileSize: > 0 } ? (double)fp / status.FileSize!.Value : null);
        percent.Text = job ? Percent(fraction) : "—";
        progressBar.Value = job && fraction is { } f ? Math.Clamp(f, 0, 1) * 100 : 0;
        layer.Text = status?.CurrentLayer is { } current
            ? status.TotalLayers is { } total && total > 0 ? Format(LocalText.Get("{0} of {1}"), current, total) : current.ToString(CultureInfo.InvariantCulture)
            : "—";
        activeHead.Text = status?.ActiveHead is >= 0 and var head ? HeadLabel(head) : "—";
        RenderRemaining(status, reading);
        if (thumb is null || status?.Filename != thumb.Filename) { thumbnailFor = null; SetThumbnail(null); }
        else if (thumbnailFor != thumb.Filename)
        {
            thumbnailFor = thumb.Filename;
            try { using var stream = new MemoryStream(thumb.Bytes); SetThumbnail(new Bitmap(stream)); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or NotSupportedException) { SetThumbnail(null); }
        }
    }

    private Control StateRow()
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        row.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { state, printTime } });
        remaining.VerticalAlignment = VerticalAlignment.Bottom; remaining.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetColumn(remaining, 1); row.Children.Add(remaining);
        return row;
    }

    /// <summary>Time left as a countdown, rounded up to whole minutes and split into days, hours and minutes: "-23min", "-3h33min",
    /// "-1d2h05min"; nothing left (a finished print) reads "0min".</summary>
    internal static string CountDown(double seconds)
    {
        if (seconds <= 0) return "0min";
        long total = Math.Max(1, (long)Math.Ceiling(seconds / 60));
        long days = total / 1440, hours = total % 1440 / 60, minutes = total % 60;
        string I(long v) => v.ToString(CultureInfo.InvariantCulture);
        if (days > 0) return "-" + I(days) + "d" + I(hours) + "h" + minutes.ToString("00", CultureInfo.InvariantCulture) + "min";
        if (hours > 0) return "-" + I(hours) + "h" + minutes.ToString("00", CultureInfo.InvariantCulture) + "min";
        return "-" + I(minutes) + "min";
    }

    private void SetThumbnail(Bitmap? bitmap)
    {
        (thumbnail.Source as IDisposable)?.Dispose();
        thumbnail.Source = bitmap;
        thumbnailPlaceholder.IsVisible = bitmap is null;
    }

    /// <summary>Elapsed share of the whole job, start sequence included; null without a remaining time or an elapsed time.</summary>
    internal static double? TimeFraction(PrinterStatusSnapshot? status, LiveRemainingTime reading)
    {
        if (status is null || reading.Source == RemainingTimeSource.None || reading.RemainingSeconds is not { } remaining) return null;
        if (ClockStartedAgain(status, reading)) return 1 - reading.ModelRemainingSeconds!.Value / reading.ModelTotalSeconds!.Value;
        double? elapsed = (status.TotalDuration ?? status.PrintDuration) + reading.ElapsedBefore;
        if (elapsed is not { } done || done < 0 || remaining < 0 || done + remaining <= 0) return null;
        return done / (done + remaining);
    }

    /// <summary>The printer's clock covers only a part of what is printed: heads were changed (which starts it again) before this app
    /// watched the print. The time spent is then not known, the share of the job is, by the time table.</summary>
    private static bool ClockStartedAgain(PrinterStatusSnapshot? status, LiveRemainingTime reading) =>
        reading is { Source: RemainingTimeSource.TimeTable, Phase: PrintProgressPhase.Printing, ModelTotalSeconds: > 0 and var total, ModelRemainingSeconds: { } left }
        && ((status?.TotalDuration ?? status?.PrintDuration) ?? 0) + reading.ElapsedBefore < (total - left) * LiveRemainingTimeTracker.MinimumRatio;

    private void RenderRemaining(PrinterStatusSnapshot? status, LiveRemainingTime reading)
    {
        remainingDetail.Text = "";
        finish.Text = "";
        if (status is null || reading.Source == RemainingTimeSource.None)
        {
            remaining.Text = "—";
            remainingSource.Text = "";
            return;
        }
        if (reading.Phase == PrintProgressPhase.StartSequence && reading.RemainingSeconds is { } total && reading.AfterStartSeconds is { } printing)
        {
            // Start sequence left (typical length from the printer's history) plus the slicer estimate.
            remaining.Text = CountDown(total);
            finish.Text = FinishText(DateTime.Now.AddSeconds(total), DateTime.Now);
            remainingSource.Text = StartPhaseText(reading.StartPhase);
            remainingDetail.Text = StartFlagsText(reading.StartFlags);
            return;
        }
        if (reading.Phase == PrintProgressPhase.StartSequence || (reading.RemainingSeconds is null && reading.StartPhase is not null))
        {
            remaining.Text = StartPhaseText(reading.StartPhase);
            remainingSource.Text = reading.AfterStartSeconds is { } after
                ? Format(LocalText.Get("Start sequence. Printing after it is estimated at {0}."), Duration(after))
                : LocalText.Get("Start sequence. The remaining time is shown once printing begins.");
            if (reading.Source == RemainingTimeSource.PrinterEstimate) remainingDetail.Text = MissText(reading);
            return;
        }
        remaining.Text = reading.Phase == PrintProgressPhase.Finished ? CountDown(0) : reading.RemainingSeconds is { } seconds ? CountDown(seconds) : "—";
        if (reading.RemainingSeconds is { } left && reading.Phase != PrintProgressPhase.Finished) finish.Text = FinishText(DateTime.Now.AddSeconds(left), DateTime.Now);
        if (reading.Source == RemainingTimeSource.TimeTable)
        {
            if (reading.Phase == PrintProgressPhase.Finished) { remainingSource.Text = LocalText.Get("Print finished"); return; }
            remainingSource.Text = reading.CorrectionRatio is { } ratio
                ? Format(LocalText.Get("From the slice time table, corrected by the measured speed (×{0})"), ratio.ToString("0.00", CultureInfo.InvariantCulture))
                : LocalText.Get("From the slice time table (correction starts after a few minutes of printing)");
            // The uncorrected slicer-model figure is not shown; this line only carries the reason when the table is missed.
        }
        else if (reading.Source == RemainingTimeSource.SlicerEstimate)
        {
            remainingSource.Text = LocalText.Get("Slicer estimate, counted down by the print time");
            remainingDetail.Text = MissText(reading);
        }
        else if (reading.Source == RemainingTimeSource.SlicerProgress)
        {
            remainingSource.Text = LocalText.Get("Slicer estimate, corrected by the print progress");
            remainingDetail.Text = MissText(reading);
        }
        else
        {
            remainingSource.Text = LocalText.Get("Printer's own estimate (by file progress)");
            remainingDetail.Text = MissText(reading);
        }
    }

    /// <summary>Whether the start-sequence time includes the printer's flow calibration, or that the option is unknown for this print
    /// and assumed off.</summary>
    internal static string StartFlagsText(PrintStartFlags? flags) => flags switch
    {
        { Source: PrintStartFlagsSource.Assumed } => LocalText.Get("Flow calibration is unknown for this print and assumed off."),
        { FlowCalibrate: true, CalibratedHeads: > 0 } f => Format(LocalText.Get("Includes the flow calibration of {0} head(s)."), f.CalibratedHeads.ToString(CultureInfo.InvariantCulture)),
        _ => "",
    };

    private static string MissText(LiveRemainingTime reading) => reading.Miss switch
    {
        PrintTimeTableMiss.NoJobKeyInName or PrintTimeTableMiss.NotRecorded => LocalText.Get("This file was not uploaded from this computer, so its slice time table is not available."),
        PrintTimeTableMiss.SizeMismatch => LocalText.Get("The file on the printer differs from the uploaded slice, so its time table is not used."),
        PrintTimeTableMiss.Invalid => LocalText.Get("The saved time table for this file is unreadable."),
        _ => "",
    };

    /// <summary>"Finishes at about 21:35" (or "tomorrow 01:10"), local time, in 12- or 24-hour form as the "time format for print
    /// progress" preference.</summary>
    internal static string FinishText(DateTime finish, DateTime now) => FinishText(finish, now, AppPreferences.Loaded?.Use12h ?? false);

    internal static string FinishText(DateTime finish, DateTime now, bool use12h)
    {
        string clock = AppPreferences.Clock(finish, use12h);
        return finish.Date == now.Date ? Format(LocalText.Get("Finishes at about {0}"), clock)
            : finish.Date == now.Date.AddDays(1) ? Format(LocalText.Get("Finishes tomorrow at about {0}"), clock)
            : Format(LocalText.Get("Finishes at about {0}"), finish.ToString("MM-dd ", CultureInfo.InvariantCulture) + clock);
    }

    private static string StartPhaseText(StartPhaseStatus? phase) => phase?.Activity switch
    {
        StartPhaseActivity.Message => phase.Message!,
        StartPhaseActivity.Action when phase.Step is { } step => step.Text(key => LocalText.Get(key)),
        StartPhaseActivity.Heating => Format(LocalText.Get("Heating {0}: {1} / {2} °C"), HeaterLabel(phase.HeaterName),
            Degrees(phase.Temperature), Degrees(phase.Target)),
        _ => LocalText.Get("Preparing to print"),
    };

    /// <summary>The user picks a head; it stays selected until the page is reopened.</summary>
    public void SelectHead(int head)
    {
        if (head is < 0 or >= PrinterStatusSnapshot.MaximumHeads) return;
        selectedHead = head;
        manualHead = true;
        ControlCard.Render(lastStatus, lastLimits, SelectedHead);
        SelectionChanged?.Invoke();
    }

    public void ResetHeadSelection()
    {
        manualHead = false;
        ControlCard.Render(lastStatus, lastLimits, SelectedHead);
    }

    public event Action? SelectionChanged;

    internal static string Duration(double seconds) => DeviceVisuals.Duration(seconds);
}
