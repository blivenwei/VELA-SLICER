using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Vela.Application.Device;
using Vela.Application.Device.Control;
using Vela.Application.Upload;
namespace Vela.Desktop.Upload;

/// <summary>Everything the print dialog shows that does not change while it is open.</summary>
/// <param name="StartMesh">Bed mesh time of the slice's calibration (null: calibration_v1 values).</param>
/// <param name="EstimateSource">Machine values the slice's U1 time model used (null: not shown).</param>
internal sealed record PrintPreprocessInput(PrintJobSummary Summary, string FileName, Bitmap? Thumbnail, Bitmap? PrinterImage,
    PrinterAddress? Printer, PrintPreferences Preferences, IPrintHeadMapper Mapper, StartMeshTime? StartMesh = null,
    Vela.Application.Tco.Switches.TcoEstimateSource? EstimateSource = null)
{
    /// <summary>The slice's warnings that do not block printing, as their summarised cards read. Shown above Send; they never
    /// disable it.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
    /// <summary>Whether the printer has measured the K a head (0-based) uses now, shown with the heads to calibrate; null: not known.</summary>
    public Func<int, FlowCalibrationState?>? Calibration { get; init; }
}

/// <summary>"Print Preprocessing" as Snapmaker Orca's Lix page: model information, the printer (LAN mode), "Edit Filament" (each
/// used file filament to a head, red "!" on a mismatch or an empty head), the three preference switches (flow calibration with the
/// heads to calibrate), the progress bar and Send. Send is enabled only when <see cref="PrintSendGate"/> allows it; the window itself sends nothing —
/// <see cref="SendRequested"/> hands the choice to the owner, which re-checks the gate.</summary>
internal sealed class PrintPreprocessWindow : Window
{
    internal const string Context = "print-preprocess";
    private static readonly IBrush Muted = ThemePalette.Brush("#6B6A6A"), Ink = ThemePalette.Brush("#262E30"), Error = ThemePalette.Brush("#E14747"),
        Amber = ThemePalette.Brush("#B26A00"), Section = ThemePalette.Brush("#F5F6F6"), Line = ThemePalette.Brush("#E2E4E4");
    private readonly PrintPreprocessInput input;
    private readonly Func<DeviceSnapshot?> snapshot;
    private readonly Func<(bool Current, bool Blocked)> slice;
    private readonly Func<DateTimeOffset> clock;
    private readonly Dictionary<int, int?> map = [];
    private readonly Dictionary<int, ComboBox> headBoxes = [];
    private readonly Dictionary<int, TextBlock> issueMarks = [];
    private readonly StackPanel filaments = new() { Orientation = Orientation.Horizontal, Spacing = 10, Name = "PrintFilaments" };
    private readonly TextBlock printerState = new() { Name = "PrintPrinterState", Foreground = Muted, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock reason = new() { Name = "PrintBlockReason", Foreground = Error, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock result = new() { Name = "PrintResult", TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly TextBlock estimatedTime = new() { Name = "PrintEstimatedTime", Foreground = Ink, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock calibrationTime = new() { Name = "PrintCalibrationTime", Foreground = Muted, TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly TextBlock levelingTime = new() { Name = "PrintLevelingTime", Foreground = Muted, TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly TextBlock estimateSource = new() { Name = "PrintEstimateSource", Foreground = Muted, TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly TextBlock finishTime = new() { Name = "PrintFinishTime", Foreground = Muted };
    private readonly ProgressBar progress = new() { Name = "PrintProgress", Minimum = 0, Maximum = 100, Height = 6, MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock progressText = new() { Name = "PrintProgressText", Text = "0%", Width = 120, VerticalAlignment = VerticalAlignment.Center, Foreground = Muted };
    private readonly ToggleSwitch flow, timeLapse, bedLevel;
    private readonly StackPanel flowHeads = new() { Name = "PrintFlowHeads", Orientation = Orientation.Horizontal, Spacing = 16, HorizontalAlignment = HorizontalAlignment.Right,
        Margin = new Thickness(12, 0, 16, 0), IsVisible = false };
    private readonly (CheckBox Box, Border Colour, TextBlock State)[] flowHeadParts;
    private int skippedHeads;
    private readonly WrapPanel refillHeads = new() { Name = "PrintRefillHeads", ItemSpacing = 12, LineSpacing = 4, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(12, 2, 0, 2) };
    private readonly TextBlock refillNote = new() { Name = "PrintRefillNote", FontSize = 11, Foreground = Muted, TextWrapping = TextWrapping.Wrap, IsVisible = false, Margin = new Thickness(0, 0, 0, 4) };
    private readonly (StackPanel Cell, Border Colour, ComboBox Box)[] refillParts;
    private readonly string[] refillKeys = new string[PrinterStatusSnapshot.MaximumHeads];
    private StackPanel? refillRow;
    private RefillChoices refill;
    private bool showingFlowHeads;
    private readonly Avalonia.Threading.DispatcherTimer timer;
    private string headsKey = "";
    private bool sending, finished;

    public Button SendButton { get; } = new() { Name = "PrintSendButton", IsDefault = true, Padding = new Thickness(20, 6), MinWidth = 120 };
    public Button CancelButton { get; } = new() { Name = "PrintCancelButton", IsCancel = true, Padding = new Thickness(14, 6) };
    public Button AddressButton { get; } = new() { Name = "PrintEditAddress", Padding = new Thickness(10, 4) };
    public Button RefreshButton { get; } = new() { Name = "PrintRefreshHeads", Padding = new Thickness(6, 2), MinWidth = 0, MinHeight = 0 };
    public ComboBox PrinterBox { get; } = new() { Name = "PrintPrinterBox", MinWidth = 300 };
    public event Action<IReadOnlyList<FilamentHead>, PrintPreferences>? SendRequested;
    public event Action? CancelSendRequested;
    /// <summary>The switches changed (not remembered: Lix starts them off on every open).</summary>
    public event Action<PrintPreferences>? PreferencesChanged;
    public PrintSendCheck LastCheck { get; private set; } = PrintSendCheck.Ok;
    public IReadOnlyDictionary<int, int?> Mapping => map;
    public PrintJobSummary Summary => input.Summary;
    public PrintPreferences Preferences => new(bedLevel.IsChecked == true, flow.IsChecked == true, timeLapse.IsChecked == true) { SkippedCalibrationHeads = skippedHeads, Refill = refill };

    public PrintPreprocessWindow(PrintPreprocessInput input, Func<DeviceSnapshot?> snapshot, Func<(bool Current, bool Blocked)> slice, Func<DateTimeOffset>? clock = null)
    {
        this.input = input; this.snapshot = snapshot; this.slice = slice; this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        Name = "PrintPreprocessWindow";
        Title = LocalText.Get("Print Preprocessing", Context);
        Width = 714; SizeToContent = SizeToContent.Height; CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; FontFamily = ShellStyles.SourceFont; FontSize = 13;
        flow = Switch("PrintFlowCalibrate", input.Preferences.FlowCalibrate);
        timeLapse = Switch("PrintTimeLapse", input.Preferences.TimeLapse);
        bedLevel = Switch("PrintBedLevel", input.Preferences.BedLevel);
        // Turned off, the choice of heads goes: on again calibrates every head the print uses.
        flow.IsCheckedChanged += (_, _) => { if (flow.IsChecked != true) skippedHeads = 0; ShowFlowHeads(snapshot()); };
        flowHeadParts = [.. Enumerable.Range(0, PrinterStatusSnapshot.MaximumHeads).Select(FlowHead)];
        refillParts = [.. Enumerable.Range(0, PrinterStatusSnapshot.MaximumHeads).Select(RefillHead)];
        SendButton.Content = LocalText.Get("Send");
        CancelButton.Content = LocalText.Get("Cancel");
        AddressButton.Content = LocalText.Get("Printer address…");
        RefreshButton.Content = ShellStyles.Icon("sync_filament", 14);
        ToolTip.SetTip(RefreshButton, LocalText.Get("Refresh"));
        SendButton.Click += (_, _) => Send();
        CancelButton.Click += (_, _) => { if (sending) CancelSendRequested?.Invoke(); else Close(); };
        RefreshButton.Click += (_, _) => Refresh(resetMapping: true);
        Content = Build();
        timer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => Refresh();
        Opened += (_, _) => timer.Start();
        Closed += (_, _) => timer.Stop();
        Refresh();
    }

    private ToggleSwitch Switch(string name, bool on)
    {
        var toggle = new ToggleSwitch { Name = name, IsChecked = on, OnContent = null, OffContent = null, MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
        toggle.IsCheckedChanged += (_, _) => { ShowEstimate(snapshot()); PreferencesChanged?.Invoke(Preferences); };
        return toggle;
    }

    /// <summary>One head of the flow calibration row: tick, filament colour, name, and whether it is calibrated already.</summary>
    private (CheckBox, Border, TextBlock) FlowHead(int head)
    {
        var colour = new Border { Width = 12, Height = 12, CornerRadius = new CornerRadius(6), BorderBrush = Brushes.Gray, BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center };
        var state = new TextBlock { Name = "PrintFlowHeadState_" + head, FontSize = 11, Foreground = Muted };
        var box = new CheckBox { Name = "PrintFlowHead_" + head, MinWidth = 0, Content = new StackPanel { Spacing = 1, Children =
        {
            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Children = { colour, new TextBlock { Text = Device.DeviceVisuals.HeadLabel(head), VerticalAlignment = VerticalAlignment.Center } } },
            state,
        } } };
        ToolTip.SetShowOnDisabled(box, true);
        box.IsCheckedChanged += (_, _) =>
        {
            if (showingFlowHeads) return;
            skippedHeads = box.IsChecked == true ? skippedHeads & ~(1 << head) : skippedHeads | 1 << head;
            // No head left to calibrate is the switch turned off.
            if (Preferences.CalibratedHeads(UsedHeads()).Length == 0) { flow.IsChecked = false; return; }
            ShowEstimate(snapshot());
            PreferencesChanged?.Invoke(Preferences);
        };
        flowHeads.Children.Add(box);
        return (box, colour, state);
    }

    private int[] UsedHeads() => [.. map.Values.OfType<int>().Distinct()];

    /// <summary>The heads to calibrate follow the mapping: a head the print does not use cannot be chosen (the printer would skip it), a
    /// used one is chosen until the user leaves it out.</summary>
    private void ShowFlowHeads(DeviceSnapshot? snap)
    {
        flowHeads.IsVisible = flow.IsChecked == true;
        if (!flowHeads.IsVisible) return;
        var used = UsedHeads();
        // The mapping moved every filament to heads left out before: back to all of them.
        if (used.Length > 0 && used.All(h => (skippedHeads >> h & 1) == 1)) skippedHeads = 0;
        showingFlowHeads = true;
        for (int head = 0; head < flowHeadParts.Length; head++)
        {
            var (box, colour, state) = flowHeadParts[head];
            bool isUsed = used.Contains(head);
            box.IsChecked = isUsed && (skippedHeads >> head & 1) == 0;
            box.IsEnabled = isUsed && !sending && !finished;
            colour.Background = snap?.Status?.Filament(head) is { } f && f.Present != false && Device.DeviceVisuals.Rgba(f.ColorRgba) is { } c ? new SolidColorBrush(c) : Brushes.Transparent;
            var calibration = input.Calibration?.Invoke(head);
            var done = calibration?.Kind == FlowCalibrationKind.Calibrated;
            state.Text = calibration is null ? "" : LocalText.Get(calibration.Kind switch
            {
                FlowCalibrationKind.Calibrated => "Calibrated", FlowCalibrationKind.Outdated => "Not calibrated",
                FlowCalibrationKind.Calibrating => "Calibrating…", _ => "No calibration on record",
            }, Context);
            state.IsVisible = calibration is not null;
            state.Foreground = done ? ShellStyles.SuccessText : Muted;
            ToolTip.SetTip(box, (isUsed ? "" : LocalText.Get("This print does not use this head.", Context) + "\n") + (calibration is null ? "" : Device.DeviceFilamentDialog.CalibrationText(calibration)) is { Length: > 0 } tip
                ? tip.TrimEnd('\n') : null);
        }
        showingFlowHeads = false;
    }

    /// <summary>One head of the refill row: its filament colour, name and what goes on when it runs out.</summary>
    private (StackPanel, Border, ComboBox) RefillHead(int head)
    {
        var colour = new Border { Width = 12, Height = 12, CornerRadius = new CornerRadius(6), BorderBrush = Brushes.Gray, BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center };
        var box = new ComboBox { Name = "PrintRefill_" + head, MinWidth = 92, MinHeight = 28, Padding = new Thickness(8, 2), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        var cell = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, IsVisible = false, Children = { colour,
            new TextBlock { Text = Device.DeviceVisuals.HeadLabel(head), VerticalAlignment = VerticalAlignment.Center }, box } };
        box.SelectionChanged += (_, _) =>
        {
            if (box.SelectedItem is not ComboBoxItem { Tag: int choice } || choice == refill[head]) return;
            refill = refill.With(head, choice);
            ShowRefill(snapshot());
            PreferencesChanged?.Invoke(Preferences);
        };
        refillHeads.Children.Add(cell);
        return (cell, colour, box);
    }

    /// <summary>What goes on when a head of this print runs out: by itself the printer decides (its answer for the filaments loaded now
    /// is named), else a head with the same material and nozzle, or nothing. Only on a printer that reports its own refill.</summary>
    private void ShowRefill(DeviceSnapshot? snap)
    {
        if (refillRow is null) return;
        var status = snap?.Status;
        refillRow.IsVisible = status?.AutoRefill is not null;
        if (status is null || !refillRow.IsVisible) return;
        var used = UsedHeads();
        for (int head = 0; head < refillParts.Length; head++)
        {
            var (cell, colour, box) = refillParts[head];
            cell.IsVisible = used.Contains(head) && status.Filament(head) is not null;
            if (!cell.IsVisible) { refill = refill.With(head, RefillChoices.Automatic); continue; }
            var held = status.Filament(head)!;
            colour.Background = held.Present != false && Device.DeviceVisuals.Rgba(held.ColorRgba) is { } c ? new SolidColorBrush(c) : Brushes.Transparent;
            var type = input.Summary.UsedFilaments.FirstOrDefault(f => map.GetValueOrDefault(f.Index) == head)?.Type ?? "";
            var others = Enumerable.Range(0, PrinterStatusSnapshot.MaximumHeads).Where(h => h != head).Select(h => (Head: h, Why: HeadRefill.Check(status, type, head, h))).ToArray();
            // A chosen head that emptied or got another material meanwhile: back to automatic.
            if (refill[head] is >= 1 and <= PrinterStatusSnapshot.MaximumHeads and var chosen && others.Any(o => o.Head == chosen - 1 && o.Why != GateRefusal.None))
                refill = refill.With(head, RefillChoices.Automatic);
            // The printer's own refill is only asked when nothing was chosen for any head; the app then follows the same rule.
            int? automatic = status.AutoRefill == true || refill.AnyFor(used) ? HeadRefill.Automatic(status, held) : null;
            var key = automatic + "|" + string.Join(",", others.Select(o => o.Head + ":" + o.Why));
            if (refillKeys[head] != key)
            {
                refillKeys[head] = key;
                ComboBoxItem Item(int choice, string text, bool enabled = true) => new() { Tag = choice, Content = text, IsEnabled = enabled, FontSize = 12 };
                box.ItemsSource = new List<ComboBoxItem>
                {
                    Item(RefillChoices.Automatic, automatic is { } to ? string.Format(CultureInfo.CurrentCulture, LocalText.Get("Auto: {0}", Context), Device.DeviceVisuals.HeadLabel(to)) : LocalText.Get("Auto: pause", Context)),
                }.Concat(others.Select(o => Item(o.Head + 1, Device.DeviceVisuals.HeadLabel(o.Head) + (o.Why switch
                {
                    GateRefusal.None => "", GateRefusal.OtherMaterial => " · " + LocalText.Get("other material", Context),
                    GateRefusal.OtherNozzle => " · " + LocalText.Get("other nozzle size", Context), _ => " · " + LocalText.Get("empty", Context),
                }), o.Why == GateRefusal.None))).Append(Item(RefillChoices.Wait, LocalText.Get("Pause", Context))).ToList();
            }
            var selected = box.Items.OfType<ComboBoxItem>().FirstOrDefault(i => i.Tag is int choice && choice == refill[head]);
            if (!ReferenceEquals(box.SelectedItem, selected)) box.SelectedItem = selected;
            box.IsEnabled = !sending && !finished;
        }
        refillNote.IsVisible = refill.AnyFor(used);
    }

    private static TextBlock Title2(string text) => new() { Text = text, FontWeight = FontWeight.SemiBold, FontSize = 14, Foreground = Ink };
    private static TextBlock Text(string text, string? name = null, IBrush? brush = null) => new() { Text = text, Name = name, Foreground = brush ?? Ink, VerticalAlignment = VerticalAlignment.Center };
    private static Border Block(Control child) => new() { Background = Section, CornerRadius = new CornerRadius(6), Padding = new Thickness(14, 10), Child = child };

    private Control Build()
    {
        var root = new StackPanel { Margin = new Thickness(20, 16), Spacing = 12 };
        var thumb = new Border { Width = 120, Height = 120, CornerRadius = new CornerRadius(6), Background = ShellStyles.Surface, BorderBrush = Line, BorderThickness = new Thickness(1), ClipToBounds = true,
            Name = "PrintThumbnail", Child = input.Thumbnail is { } t ? new Image { Source = t, Stretch = Stretch.Uniform } : ShellStyles.Icon("printer", 64) };
        var summary = input.Summary;
        var info = new StackPanel { Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(new TextBlock { Text = input.FileName, Name = "PrintFileName", FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap, Foreground = Ink });
        info.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { Text(LocalText.Get("Estimated Time", Context), null, Muted),
            estimatedTime, finishTime } });
        info.Children.Add(calibrationTime);
        info.Children.Add(levelingTime);
        info.Children.Add(estimateSource);
        info.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { Text(LocalText.Get("Estimated Materials", Context), null, Muted),
            Text(summary.TotalGrams.ToString("0.00", CultureInfo.InvariantCulture) + " g", "PrintEstimatedWeight") } });
        root.Children.Add(Title2(LocalText.Get("Model Information", Context)));
        root.Children.Add(Block(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, Children = { thumb, info } }));

        var label = input.Printer is { } p ? "U1 " + LocalText.Get("Lan Mode", Context) + " (" + p.Host + (p.Port == PrinterAddress.DefaultPort ? "" : ":" + p.Port.ToString(CultureInfo.InvariantCulture)) + ")"
            : LocalText.Get("Printer: not set");
        PrinterBox.ItemsSource = new[] { label };
        PrinterBox.SelectedIndex = 0;
        var printerImage = new Image { Width = 48, Height = 48, Source = input.PrinterImage, Name = "PrintPrinterImage" };
        root.Children.Add(Title2(LocalText.Get("Select Printer")));
        root.Children.Add(Block(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12,
            Children = { printerImage, PrinterBox, AddressButton, printerState } }));

        root.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { Title2(LocalText.Get("Edit Filament", Context)), RefreshButton } });
        root.Children.Add(Block(new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = filaments }));

        var help = new TextBlock { Text = "?", Name = "PrintFlowHelp", Foreground = Muted, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(help, LocalText.Get("When enabled, the printer will automatically calibrate flow compensation before printing. Recommended after each filament change.", Context));
        var refillHelp = new TextBlock { Text = "?", Name = "PrintRefillHelp", Foreground = Muted, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(refillHelp, LocalText.Get("Which head goes on when one runs out. Auto leaves it to the printer: the same brand and material, the same colour first, otherwise the nearest one.", Context));
        refillNote.Text = LocalText.Get("With a chosen head this software changes the heads: keep it open and connected to the printer, otherwise the print just waits, paused.", Context);
        Control Row(string text, Control extra, Control toggle, Control? middle = null)
        {
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto"), MinHeight = 32 };
            var name = Text(text);
            Grid.SetColumn(name, 0); Grid.SetColumn(extra, 1); Grid.SetColumn(toggle, 3);
            extra.Margin = new Thickness(6, 0, 0, 0);
            grid.Children.Add(name); grid.Children.Add(extra); grid.Children.Add(toggle);
            if (middle is not null) grid.Children.Add(Placed(middle, 2));
            return grid;
        }
        root.Children.Add(Title2(LocalText.Get("Preferences")));
        root.Children.Add(Block(new StackPanel
        {
            Spacing = 2,
            Children =
            {
                Row(LocalText.Get("Extrusion Flow Calibration", Context), help, flow, flowHeads),
                (refillRow = new StackPanel { Name = "PrintRefillRow", IsVisible = false, Children = { Row(LocalText.Get("When filament runs out", Context), refillHelp, new Panel(), refillHeads), refillNote } }),
                Row(LocalText.Get("Time-lapse Camera", Context), new Panel(), timeLapse),
                Row(LocalText.Get("Auto Leveling", Context), new Panel(), bedLevel),
            }
        }));

        // Bed reminder (every print instruction says to clear the bed), reason, result.
        root.Children.Add(new TextBlock { Name = "PrintBedReminder", Foreground = Amber, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap,
            Text = LocalText.Get("Send starts the print on the printer: clear the build plate first.") });
        if (input.Warnings.Count > 0)
        {
            // Yellow / serious slice warnings: listed for the user, Send stays as the gate decides.
            var list = new StackPanel { Spacing = 8, Name = "PrintWarnings" };
            list.Children.Add(new TextBlock { Text = LocalText.Get("Warnings (printing is not blocked):", Context), FontWeight = FontWeight.SemiBold, Foreground = Amber });
            foreach (var text in input.Warnings)
                list.Children.Add(new TextBlock { Text = text, Name = "PrintWarning", TextWrapping = TextWrapping.Wrap, Foreground = Ink });
            root.Children.Add(Block(list));
        }
        root.Children.Add(reason);
        root.Children.Add(result);

        var bottom = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto"), ColumnSpacing = 10 };
        Grid.SetColumn(progress, 0); Grid.SetColumn(progressText, 1); Grid.SetColumn(CancelButton, 2); Grid.SetColumn(SendButton, 3);
        bottom.Children.Add(progress); bottom.Children.Add(progressText); bottom.Children.Add(CancelButton); bottom.Children.Add(SendButton);
        root.Children.Add(bottom);
        return root;
    }

    private static string DeviceDuration(double seconds) => PrintFileName.ShortTime(seconds);

    /// <summary>Slice estimate plus the flow calibration of the mapped heads when the switch is on and the bed mesh as auto leveling
    /// decides, recomputed on every switch change without slicing again; the finishing time if the print started now; where the
    /// machine values came from.</summary>
    private void ShowEstimate(DeviceSnapshot? snap)
    {
        var time = PrintDialogTime.Estimate(input.Summary, map, Preferences, snap?.StartSequence, input.StartMesh);
        double total = time.TotalSeconds;
        estimatedTime.Text = total > 0 ? DeviceDuration(total) : "—";
        var now = clock().ToLocalTime().DateTime;
        finishTime.Text = total > 0 ? Device.DevicePage.FinishText(now.AddSeconds(total), now) : "";
        calibrationTime.IsVisible = time.CalibrationSeconds > 0;
        calibrationTime.Text = time.CalibrationSeconds > 0
            ? string.Format(CultureInfo.CurrentCulture, LocalText.Get("Includes flow calibration of {0} head(s), about {1}", Context), time.Heads, DeviceDuration(time.CalibrationSeconds))
            : "";
        levelingTime.IsVisible = time.ProbePoints > 0;
        levelingTime.Text = time.ProbePoints > 0
            ? string.Format(CultureInfo.CurrentCulture, LocalText.Get("Includes auto leveling of {0} points, about {1}", Context), time.ProbePoints,
                DeviceDuration(time.ProbePoints * (input.StartMesh ?? StartMeshTime.Default).SecondsPerProbePoint))
            : "";
        estimateSource.IsVisible = input.EstimateSource is not null && input.Summary.StartMesh.U1TimeModel;
        estimateSource.Text = input.EstimateSource is { PrinterName: { } name, ReadOn: { } date }
            ? string.Format(CultureInfo.CurrentCulture, LocalText.Get("Machine values from printer {0} (read {1})", Context), name, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
            : LocalText.Get("Machine values: U1 factory settings", Context);
    }

    /// <summary>Re-reads the printer status and the slice state: rebuilds the head columns when the heads changed (keeping the user's
    /// choices), re-runs the gate and enables Send only when it allows.</summary>
    public void Refresh(bool resetMapping = false)
    {
        var snap = snapshot();
        var heads = snap?.Status?.Filaments is { IsDefaultOrEmpty: false } f ? f : [];
        var key = string.Join("|", heads.Select(h => h.Head + ":" + h.Type + ":" + h.SubType + ":" + h.ColorRgba + ":" + h.Present));
        if (resetMapping) map.Clear();
        // A choice stays while its head exists; a status without heads (dropout) keeps every choice.
        foreach (var filament in input.Summary.UsedFilaments)
        {
            bool known = map.TryGetValue(filament.Index, out var chosen) && chosen is { } c && (heads.Length == 0 || heads.Any(h => h.Head == c));
            if (!known && (heads.Length > 0 || !map.ContainsKey(filament.Index))) map[filament.Index] = input.Mapper.DefaultHead(filament, heads);
        }
        if (resetMapping || key != headsKey || headBoxes.Count == 0) { headsKey = key; BuildFilaments(heads); }
        foreach (var filament in input.Summary.UsedFilaments)
        {
            var issue = PrintHeadMatch.Check(filament, map[filament.Index] is { } h ? heads.FirstOrDefault(x => x.Head == h) : null);
            if (issueMarks.TryGetValue(filament.Index, out var mark))
            {
                mark.IsVisible = issue != HeadMappingIssue.None;
                ToolTip.SetTip(mark, IssueText(issue));
            }
        }
        printerState.Text = StateText(snap);
        ShowFlowHeads(snap);
        ShowRefill(snap);
        ShowEstimate(snap);
        var (current, blocked) = slice();
        LastCheck = PrintSendGate.Evaluate(input.Summary, map, snap, input.Printer, clock(), current, blocked, sending);
        SendButton.IsEnabled = LastCheck.CanSend && !finished;
        reason.Text = LastCheck.CanSend || sending || finished ? "" : BlockText(LastCheck.Block);
        reason.IsVisible = reason.Text.Length > 0;
    }

    private static string StateText(DeviceSnapshot? snap)
    {
        if (snap is null || snap.Connection != DeviceConnectionState.Connected || snap.Status is null) return LocalText.Get("Device is offline", Context);
        return Device.DeviceVisuals.StateText(snap.Status);
    }

    private void BuildFilaments(IReadOnlyList<HeadFilament> heads)
    {
        filaments.Children.Clear(); headBoxes.Clear(); issueMarks.Clear();
        foreach (var filament in input.Summary.UsedFilaments)
        {
            var i = filament.Index;
            var colour = Device.DeviceVisuals.Rgba(filament.Color.TrimStart('#')) ?? Colors.LightGray;
            var header = new Border { Background = new SolidColorBrush(colour), CornerRadius = new CornerRadius(4), Padding = new Thickness(8, 6), Name = "PrintFilament_" + i,
                Child = new StackPanel { Spacing = 2, Children =
                {
                    new TextBlock { Text = filament.Type.Length > 0 ? filament.Type : "?", FontWeight = FontWeight.SemiBold, Foreground = ShellStyles.BadgeText(colour), HorizontalAlignment = HorizontalAlignment.Center },
                    new TextBlock { Text = filament.UsedGrams.ToString("0.00", CultureInfo.InvariantCulture) + " g", FontSize = 11, Foreground = ShellStyles.BadgeText(colour), HorizontalAlignment = HorizontalAlignment.Center },
                } } };
            var box = new ComboBox { Name = "PrintHeadBox_" + i, MinWidth = 120, HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = LocalText.Get("Please select filament type", Context) };
            var items = heads.Select(h => HeadItem(h)).ToList();
            box.ItemsSource = items;
            box.SelectedIndex = map.TryGetValue(i, out var chosen) && chosen is { } c ? heads.ToList().FindIndex(h => h.Head == c) : -1;
            box.SelectionChanged += (_, _) =>
            {
                if (box.SelectedIndex >= 0 && box.SelectedIndex < heads.Count) map[i] = heads[box.SelectedIndex].Head;
                Refresh();
            };
            var mark = new TextBlock { Text = "!", Name = "PrintHeadIssue_" + i, Foreground = Brushes.White, FontWeight = FontWeight.Bold, FontSize = 11, TextAlignment = TextAlignment.Center };
            var markBadge = new Border { Width = 16, Height = 16, CornerRadius = new CornerRadius(8), Background = Error, Child = mark, VerticalAlignment = VerticalAlignment.Center };
            markBadge.Bind(IsVisibleProperty, mark.GetObservable(IsVisibleProperty));
            issueMarks[i] = mark;
            headBoxes[i] = box;
            var column = new StackPanel { Spacing = 6, Width = 150, Children =
            {
                header,
                new TextBlock { Text = "↓", HorizontalAlignment = HorizontalAlignment.Center, Foreground = Muted },
                new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 4, Children = { box, Placed(markBadge, 1) } },
            } };
            filaments.Children.Add(column);
        }
        if (input.Summary.UsedFilaments.Any() && heads.Count == 0)
            filaments.Children.Add(new TextBlock { Name = "PrintNoHeads", Text = LocalText.Get("Filaments were not identified. Please mount the filaments on the device or edit the filament information", Context),
                Foreground = Muted, TextWrapping = TextWrapping.Wrap, MaxWidth = 600, VerticalAlignment = VerticalAlignment.Center });
    }

    private static Control Placed(Control control, int column) { Grid.SetColumn(control, column); return control; }

    private static Control HeadItem(HeadFilament head)
    {
        var colour = Device.DeviceVisuals.Rgba(head.ColorRgba) ?? Colors.Transparent;
        var empty = head.Present == false;
        var text = Device.DeviceVisuals.HeadLabel(head.Head) + "  " + (empty ? LocalText.Get("Empty") : string.IsNullOrEmpty(head.Type) ? "?" : head.Type);
        return new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children =
        {
            new Border { Width = 12, Height = 12, CornerRadius = new CornerRadius(6), Background = empty ? Brushes.Transparent : new SolidColorBrush(colour),
                BorderBrush = Brushes.Gray, BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center },
            new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center },
        } };
    }

    internal static string IssueText(HeadMappingIssue issue) => issue switch
    {
        HeadMappingIssue.Unmapped => LocalText.Get("Please select filament type", Context),
        HeadMappingIssue.EmptyHead => LocalText.Get("The selected head has no filament."),
        HeadMappingIssue.TypeMismatch => LocalText.Get("This nozzle filament type does not match the preset filament type of the model. Please replace this nozzle filament type or change the preset filament type", Context),
        _ => "",
    };

    internal static string BlockText(PrintSendBlock block) => block switch
    {
        PrintSendBlock.NoSlice or PrintSendBlock.SliceChanged => LocalText.Get("The slice has changed; slice again before uploading"),
        PrintSendBlock.VerdictBlocked => LocalText.Get("The safety check blocked this slice; it cannot be sent."),
        PrintSendBlock.NoFilamentUsed => LocalText.Get("The slice uses no filament."),
        PrintSendBlock.NoPrinter => LocalText.Get("Printer: not set"),
        PrintSendBlock.Disconnected => LocalText.Get("Device is offline", Context),
        PrintSendBlock.Stale => LocalText.Get("The printer status is out of date; waiting for the printer."),
        PrintSendBlock.NotReady or PrintSendBlock.StateUnknown => LocalText.Get("The printer is not ready."),
        PrintSendBlock.PrintActive or PrintSendBlock.Busy => LocalText.Get("device is busy, please waiting ...", Context),
        PrintSendBlock.HeadsUnknown => LocalText.Get("Filaments were not identified. Please mount the filaments on the device or edit the filament information", Context),
        PrintSendBlock.Unmapped => LocalText.Get("Please select filament type", Context),
        PrintSendBlock.EmptyHead => LocalText.Get("The selected head has no filament."),
        PrintSendBlock.TypeMismatch => LocalText.Get("This nozzle filament type does not match the preset filament type of the model. Please replace this nozzle filament type or change the preset filament type", Context),
        _ => "",
    };

    private void Send()
    {
        Refresh();
        if (!LastCheck.CanSend || sending || finished) return;
        SendRequested?.Invoke(PrintSendGate.SentMap(input.Summary, map), Preferences);
    }

    /// <summary>Sending: the switches and mapping freeze, Cancel cancels the send (until the start request).</summary>
    public void SetSending(bool value)
    {
        sending = value;
        flow.IsEnabled = timeLapse.IsEnabled = bedLevel.IsEnabled = RefreshButton.IsEnabled = AddressButton.IsEnabled = !value && !finished;
        foreach (var box in headBoxes.Values) box.IsEnabled = !value && !finished;
        Refresh();
    }

    public void ShowProgress(PrintSendProgress p)
    {
        var percent = Math.Round(Math.Clamp(p.Fraction, 0, 1) * 100);
        progress.Value = percent;
        progressText.Text = p.Stage switch
        {
            PrintSendStage.Configuring => LocalText.Get("Sending print job...", Context),
            PrintSendStage.Uploading => LocalText.Get("Uploading...", Context) + " " + percent.ToString("0", CultureInfo.InvariantCulture) + "%",
            PrintSendStage.Starting => LocalText.Get("Sending print job...", Context),
            PrintSendStage.Started => LocalText.Get("Print Started", Context),
            _ => percent.ToString("0", CultureInfo.InvariantCulture) + "%",
        };
        CancelButton.IsEnabled = p.Stage is not PrintSendStage.Starting;
    }

    /// <summary>The terminal of a send. After a started (or possibly started) print the dialog only closes.</summary>
    public void ShowResult(PrintSendResult r)
    {
        finished = r.Stage is PrintSendStage.Started or PrintSendStage.Unknown;
        result.IsVisible = true;
        result.Foreground = r.Stage == PrintSendStage.Started ? ShellStyles.SuccessText : Error;
        result.Text = r.Stage switch
        {
            PrintSendStage.Started => LocalText.Get("Print Started", Context) + (r.RemoteFileName is { } n ? ": " + n : ""),
            PrintSendStage.Cancelled => LocalText.Get("Cancelled; no print was started."),
            PrintSendStage.Unknown => string.Format(CultureInfo.CurrentCulture, LocalText.Get("Unknown whether the print started; check the printer before sending again. {0}"), r.Detail),
            _ => string.Format(CultureInfo.CurrentCulture, LocalText.Get("The print did not start: {0}"), r.RefusedBy != PrintSendBlock.None ? BlockText(r.RefusedBy) : r.Detail),
        };
        if (r.Stage == PrintSendStage.Started) progress.Value = 100;
        CancelButton.Content = LocalText.Get("Close");
        CancelButton.IsEnabled = true;
        SetSending(false);
    }
}
