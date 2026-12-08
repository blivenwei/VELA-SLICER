using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Vela.Application.Device;
using Vela.Contracts;

namespace Vela.Desktop.Calibration;

/// <summary>
/// The flow calibration view: the latest K of each head with the preset's K and the difference, whether the printer's filament on the
/// head changed since, and the history with filters. Records only; the calibration itself stays a switch of the print dialog. Shown
/// without a printer connection too.
/// </summary>
internal sealed class FlowCalibrationView : Grid, IDisposable
{
    private readonly FlowCalibrationStore store;
    private readonly Func<DeviceSnapshot?> printer;
    private readonly Func<string, Action, object> beginBusy;
    private readonly Action<object> endBusy;
    private readonly Action<object, string> failBusy;
    private readonly Func<string, string, Task<bool>> confirm;
    private readonly StackPanel content = new() { Name = "FlowCalibrationContent", Spacing = 16, Margin = new Thickness(24, 16, 24, 24) };
    private KernelResult<FlowCalibrationFile>? file;
    private int read;
    private bool disposed, refreshQueued;
    private int? headFilter;
    private string? presetFilter;
    private Task? operation;

    internal Task? Load { get; private set; }
    internal Task? Operation => operation;
    internal ComboBox? HeadFilter { get; private set; }
    internal ComboBox? PresetFilter { get; private set; }
    internal IReadOnlyList<FlowCalibrationRecord> Shown { get; private set; } = [];

    public FlowCalibrationView(FlowCalibrationStore store, Func<DeviceSnapshot?> printer, Func<string, string, Task<bool>> confirm,
        Func<string, Action, object> beginBusy, Action<object> endBusy, Action<object, string> failBusy)
    {
        this.store = store; this.printer = printer; this.confirm = confirm; this.beginBusy = beginBusy; this.endBusy = endBusy; this.failBusy = failBusy;
        Name = "FlowCalibrationView";
        Children.Add(new ScrollViewer { Content = content, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled });
        FlowCalibrationWatcher.AnyRecorded += OnRecorded;
        printerTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        printerTimer.Tick += (_, _) => { if (!disposed && IsEffectivelyVisible && file is { IsSuccess: true }) FillCards(); };
        AttachedToVisualTree += (_, _) => printerTimer.Start();
        DetachedFromVisualTree += (_, _) => printerTimer.Stop();
        Refresh();
    }

    private readonly DispatcherTimer printerTimer;

    public void Dispose()
    {
        disposed = true;
        printerTimer.Stop();
        FlowCalibrationWatcher.AnyRecorded -= OnRecorded;
    }

    private void OnRecorded() => Dispatcher.UIThread.Post(() =>
    {
        if (disposed || refreshQueued) return;
        refreshQueued = true;
        Dispatcher.UIThread.Post(() => { refreshQueued = false; Refresh(); }, DispatcherPriority.Background);
    });

    public void Refresh()
    {
        if (disposed) return;
        var mine = ++read;
        Load = Task.Run(store.Load).ContinueWith(t => Dispatcher.UIThread.Post(() =>
        {
            if (disposed || mine != read) return;
            file = t.IsCompletedSuccessfully ? t.Result : new(ErrorCode.IoError, null, t.Exception?.GetBaseException().Message);
            Build();
        }), TaskScheduler.Default);
        Build();
    }

    private static string Tr(string text) => LocalText.Get(text);

    private void Build()
    {
        content.Children.Clear();
        content.Children.Add(new TextBlock { Text = Tr("Flow calibration"), FontSize = 20, FontWeight = FontWeight.SemiBold });
        content.Children.Add(new TextBlock { Name = "FlowCalibrationNote", TextWrapping = TextWrapping.Wrap, Foreground = ShellStyles.MutedInk,
            Text = Tr("Flow calibration runs with a print when \"Extrusion Flow Calibration\" is ticked in the print dialog; the results it measures are recorded here. Only calibrations while this software is open are recorded.") });
        if (file is null) { content.Children.Add(DimensionCalibrationView.Note(Tr("Reading…"))); return; }
        if (!file.IsSuccess)
        {
            var rebuild = DimensionCalibrationView.Plain("Rebuild", "FlowCalibrationRebuild");
            rebuild.IsEnabled = operation is not { IsCompleted: false };
            rebuild.Click += async (_, _) =>
            {
                if (!await confirm(Tr("Flow calibration"), Tr("The damaged file is renamed and kept; the flow calibration records start empty."))) return;
                operation = RebuildAsync();
                await operation;
            };
            content.Children.Add(DimensionCalibrationView.Row(DimensionCalibrationView.Warning(Tr("The flow calibration records cannot be read")), rebuild));
            return;
        }
        var records = file.Value!.Records;
        var latest = DimensionCalibrationView.Section("Latest per head");
        cards = new WrapPanel { Orientation = Orientation.Horizontal };
        FillCards();
        latest.Children.Add(cards);
        content.Children.Add(latest);
        content.Children.Add(History(records));
    }

    private WrapPanel? cards;

    private void FillCards()
    {
        if (cards is null || file?.Value is not { } loaded) return;
        var current = printer();
        cards.Children.Clear();
        for (var h = 1; h <= 4; h++)
            cards.Children.Add(Card(h, loaded.Records.Where(r => r.Head == h).OrderByDescending(r => r.RecordedAt, StringComparer.Ordinal).FirstOrDefault(), current));
    }

    private async Task RebuildAsync()
    {
        using var cancel = new CancellationTokenSource();
        var busy = beginBusy(Tr("Rebuilding the flow calibration records…"), cancel.Cancel);
        var result = await store.SetAsideDamagedAsync(cancel.Token);
        if (result.IsSuccess || result.ErrorCode == ErrorCode.Cancelled) endBusy(busy);
        else failBusy(busy, DimensionCalibrationView.FailureText(result));
        Refresh();
    }

    private static string K(double k) => k.ToString("0.000000", CultureInfo.InvariantCulture);

    private static Control Card(int head, FlowCalibrationRecord? r, DeviceSnapshot? current)
    {
        var panel = new StackPanel { Spacing = 3 };
        panel.Children.Add(new TextBlock { Text = string.Format(CultureInfo.CurrentCulture, Tr("Head {0}"), head), FontWeight = FontWeight.SemiBold });
        if (r is null) panel.Children.Add(DimensionCalibrationView.Note(Tr("No record")));
        else
        {
            panel.Children.Add(new TextBlock { Name = "FlowK_" + head, Text = "K " + K(r.K), FontSize = 18, FontWeight = FontWeight.SemiBold });
            var filament = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            foreach (var colour in r.Colour.Split(", ", StringSplitOptions.RemoveEmptyEntries)) filament.Children.Add(DimensionCalibrationView.Swatch(colour));
            filament.Children.Add(new TextBlock { Text = r.FilamentPreset, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
            panel.Children.Add(filament);
            panel.Children.Add(DimensionCalibrationView.Note(string.Format(CultureInfo.CurrentCulture, Tr("nozzle {0} mm {1}"),
                r.Nozzle.Diameter.ToString("0.##", CultureInfo.CurrentCulture), r.Nozzle.VolumeType)));
            panel.Children.Add(DimensionCalibrationView.Note(DimensionCalibrationView.LocalTime(r.RecordedAt)));
            panel.Children.Add(new TextBlock { Name = "FlowPresetK_" + head, TextWrapping = TextWrapping.Wrap, FontSize = ShellStyles.SmallFontSize, Text = PresetText(r) });
            if (r.PresetEnabled == false) panel.Children.Add(DimensionCalibrationView.Note(Tr("Pressure advance is not enabled in the preset")));
            if (FilamentChanged(r, current))
                panel.Children.Add(new TextBlock { Name = "FlowChanged_" + head, Text = Tr("The filament on this head has changed on the printer"), Foreground = ShellStyles.AccentText,
                    TextWrapping = TextWrapping.Wrap, FontSize = ShellStyles.SmallFontSize });
        }
        return new Border { Child = panel, Width = 230, Margin = new Thickness(0, 0, 12, 12), Padding = new Thickness(12, 8), CornerRadius = new CornerRadius(6),
            BorderBrush = ShellStyles.Outline, BorderThickness = new Thickness(1), Background = ShellStyles.Surface };
    }

    internal static string PresetText(FlowCalibrationRecord r) => r.PresetK is not { } p ? Tr("Preset K: not available")
        : string.Format(CultureInfo.CurrentCulture, Tr("Preset K {0}"), K(p))
          + (r.Difference is { } d ? "  (" + (d >= 0 ? "+" : "") + (d * 100).ToString("0.0", CultureInfo.CurrentCulture) + "%)" : "");

    /// <summary>The printer now reports another filament on the head than when the K was recorded (the firmware then reset K).</summary>
    internal static bool FilamentChanged(FlowCalibrationRecord r, DeviceSnapshot? current)
    {
        if (r.PrinterFilament is not { } then || current?.Status is not { } status || current.IsStale) return false;
        var name = current.Info?.Hostname ?? current.Address.BaseUri.Host;
        if (!string.Equals(name, r.Printer, StringComparison.OrdinalIgnoreCase)) return false;
        if (status.Filaments.FirstOrDefault(f => f.Head == r.Head - 1) is not { } now) return false;
        return FlowPrinterFilament.Of(now) != then;
    }

    private Control History(FlowCalibrationRecord[] records)
    {
        var section = DimensionCalibrationView.Section("History");
        var heads = new[] { Tr("All heads") }.Concat(Enumerable.Range(1, 4).Select(h => string.Format(CultureInfo.CurrentCulture, Tr("Head {0}"), h))).ToArray();
        var presets = records.Select(r => r.FilamentPreset).Distinct(StringComparer.Ordinal).Order(StringComparer.CurrentCulture).ToArray();
        if (presetFilter is not null && !presets.Contains(presetFilter, StringComparer.Ordinal)) presetFilter = null;
        HeadFilter = new ComboBox { Name = "FlowHeadFilter", ItemsSource = heads, SelectedIndex = headFilter ?? 0, MinWidth = 120 };
        PresetFilter = new ComboBox { Name = "FlowPresetFilter", ItemsSource = new[] { Tr("All filament presets") }.Concat(presets).ToArray(),
            SelectedIndex = presetFilter is null ? 0 : Array.IndexOf(presets, presetFilter) + 1, MinWidth = 220 };
        HeadFilter.SelectionChanged += (_, _) => { headFilter = HeadFilter.SelectedIndex is > 0 and var i ? i : null; Dispatcher.UIThread.Post(Build); };
        PresetFilter.SelectionChanged += (_, _) => { presetFilter = PresetFilter.SelectedIndex > 0 ? presets[PresetFilter.SelectedIndex - 1] : null; Dispatcher.UIThread.Post(Build); };
        section.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { HeadFilter, PresetFilter } });
        Shown = records.Where(r => headFilter is null || r.Head == headFilter).Where(r => presetFilter is null || r.FilamentPreset == presetFilter)
            .OrderByDescending(r => r.RecordedAt, StringComparer.Ordinal).ToArray();
        if (Shown.Count == 0) { section.Children.Add(DimensionCalibrationView.Note(Tr("None."))); return section; }
        var grid = new Grid { Name = "FlowHistory", ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto,Auto,Auto,Auto,*") };
        string[] titles = ["Time", "Head", "Filament preset", "Colour", "K", "Preset K", "Difference", "Print file"];
        grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        for (var c = 0; c < titles.Length; c++) Cell(grid, 0, c, new TextBlock { Text = Tr(titles[c]), FontWeight = FontWeight.SemiBold });
        for (var i = 0; i < Shown.Count; i++)
        {
            var r = Shown[i];
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var colours = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
            foreach (var colour in r.Colour.Split(", ", StringSplitOptions.RemoveEmptyEntries)) colours.Children.Add(DimensionCalibrationView.Swatch(colour));
            Cell(grid, i + 1, 0, new TextBlock { Text = DimensionCalibrationView.LocalTime(r.RecordedAt) });
            Cell(grid, i + 1, 1, new TextBlock { Text = r.Head.ToString(CultureInfo.CurrentCulture) });
            Cell(grid, i + 1, 2, new TextBlock { Text = r.FilamentPreset, TextWrapping = TextWrapping.Wrap });
            Cell(grid, i + 1, 3, colours);
            Cell(grid, i + 1, 4, new TextBlock { Text = K(r.K) });
            Cell(grid, i + 1, 5, new TextBlock { Text = r.PresetK is { } p ? K(p) : "—" });
            Cell(grid, i + 1, 6, new TextBlock { Text = r.Difference is { } d ? (d >= 0 ? "+" : "") + (d * 100).ToString("0.0", CultureInfo.CurrentCulture) + "%" : "—" });
            Cell(grid, i + 1, 7, new TextBlock { Text = r.Job, TextWrapping = TextWrapping.Wrap });
        }
        section.Children.Add(grid);
        return section;

        static void Cell(Grid grid, int row, int column, Control control)
        {
            control.Margin = new Thickness(0, 2, 16, 2);
            control.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetRow(control, row); Grid.SetColumn(control, column);
            grid.Children.Add(control);
        }
    }
}
