using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Application;
using Vela.Contracts;

namespace Vela.Desktop;

// Flushing volumes dialog (as the original WipingDialog): one N x N table per head (from / to), the head's multiplier,
// "Re-calculate" (the native defaults of the head), red for a cell outside [min, max] and orange for one that differs from the
// default; OK writes flush_volumes_matrix and flush_multiplier. The sidebar button gets the modified border when the volumes differ
// from the defaults.
public sealed partial class MainWindow
{
    internal const string AutoFlushTipText = "Vela Slicer.NET would re-calculate your flushing volumes everytime the filaments color changed or filaments changed.";
    internal const string FlushDocumentChangedText = "The project changed while the flushing volumes were open; they were not applied.";
    internal const string FlushDefaultsUnavailableText = "The slicing engine cannot calculate default flushing volumes yet.";
    private static readonly IBrush OutOfRangeBrush = ThemePalette.Brush("#D93025"), ModifiedCellBrush = ShellStyles.Accent;

    internal Func<Task<KernelResult<FlushDefaults>>>? FlushDefaultsSource { get; set; }
    internal Func<FlushVolumesDialog, Task<bool>>? FlushDialogAction { get; set; }
    internal Task? FlushVolumesOperation { get; private set; }
    private FlushDefaults? flushDefaults;
    private string? flushDefaultsConfig;

    private Button FlushVolumesButton(bool enabled)
    {
        var button = new Button { Name = "FlushVolumes", Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6,
                Children = { ShellStyles.Icon("ui_cube", 16), new TextBlock { Text = LocalText.Get("Flushing volumes") } } }, IsEnabled = enabled, FontSize = ShellStyles.SmallFontSize,
            Background = ShellStyles.AccentSoft, Foreground = ShellStyles.Accent, BorderBrush = ShellStyles.Outline,
            Padding = new Thickness(8, 4), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 2, 0) };
        button.Click += (_, _) => FlushVolumesOperation = OpenFlushVolumesAsync();
        MarkFlushModified(button);
        return button;
    }

    private void MarkFlushModified(Button button)
    {
        var config = editor.Document.Snapshot().ConfigurationJson;
        void Apply()
        {
            var modified = flushDefaults is { } d && flushDefaultsConfig == config && FlushVolumeTable.FromConfiguration(config) is { IsSuccess: true } t && t.Value!.DiffersFrom(d);
            button.BorderBrush = modified ? ModifiedCellBrush : null;
            button.BorderThickness = modified ? new Thickness(1) : default;
        }
        if (flushDefaultsConfig == config) { Apply(); return; }
        _ = LoadFlushDefaults(config).ContinueWith(_ => Avalonia.Threading.Dispatcher.UIThread.Post(Apply), TaskScheduler.Default);
    }

    private async Task<FlushDefaults?> LoadFlushDefaults(string config)
    {
        KernelResult<FlushDefaults> loaded;
        try { loaded = await (FlushDefaultsSource ?? (() => editor.GetFlushDefaultsAsync(config)))(); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { loaded = new(ErrorCode.WorkerExited, null, ex.Message); }
        if (loaded.IsSuccess) { flushDefaults = loaded.Value; flushDefaultsConfig = config; }
        return loaded.Value;
    }

    internal async Task OpenFlushVolumesAsync()
    {
        if (busy || closing) return;
        var opened = editor.Document.Snapshot();
        var config = opened.ConfigurationJson;
        var table = FlushVolumeTable.FromConfiguration(config);
        if (!table.IsSuccess) { status.Text = table.ErrorCode + ": " + table.Message; return; }
        // The dialog belongs to this document revision: no other operation while the defaults load, and a revision that moved on before OK
        // is not overwritten with this dialog's matrix.
        FlushDefaults? defaults;
        busy = true; UpdateAvailability();
        try { defaults = flushDefaultsConfig == config ? flushDefaults : await LoadFlushDefaults(config); }
        finally { busy = false; if (!closing) UpdateAvailability(); }
        if (closing || editor.Document.Revision != opened.Revision) return;
        var dialog = new FlushVolumesDialog(table.Value!, defaults);
        var ok = await (FlushDialogAction ?? (async d => { await ShowWorkspaceDialogAsync(d.Window); return d.Accepted; }))(dialog);
        if (!ok || closing) return;
        if (busy || editor.Document.Revision != opened.Revision) { status.Text = LocalText.Get(FlushDocumentChangedText); return; }
        KernelResult result;
        busy = true; UpdateAvailability();
        try { result = await (ParameterCommitter ?? (changes => editor.SetParametersAsync(changes)))(table.Value!.ConfigurationEdits(defaults?.MaxFlushVolume ?? FlushVolumeTable.LixMaxFlushVolume)); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { result = new(ErrorCode.WorkerExited, ex.Message); }
        finally { busy = false; }
        if (closing) return;
        RefreshScene();
        if (!result.IsSuccess) status.Text = result.ErrorCode + ": " + LocalText.Get(result.Message ?? "");
    }
}

internal sealed class FlushVolumesDialog
{
    public FlushVolumeTable Table { get; }
    public FlushDefaults? Defaults { get; }
    public Window Window { get; }
    public bool Accepted { get; private set; }
    public int Head { get; private set; }
    private readonly TextBox[,] cells;
    private readonly TextBox multiplier;
    private readonly TextBlock rangeText;
    private readonly ComboBox? heads;
    // The table's rows / columns: the physical slots (mixed slots have no flushing volumes), every slot when the native defaults are
    // unavailable; numbered 1..p.
    private readonly int[] slots;

    public FlushVolumesDialog(FlushVolumeTable table, FlushDefaults? defaults)
    {
        Table = table; Defaults = table.Matches(defaults) ? defaults : null;   // defaults of another shape do not apply
        defaults = Defaults;
        slots = defaults?.PhysicalSlots.Where(s => s >= 0 && s < table.Filaments).ToArray() ?? Enumerable.Range(0, table.Filaments).ToArray();
        var n = slots.Length;
        cells = new TextBox[n, n];
        shownText = new string?[n, n];
        var root = new StackPanel { Spacing = 8, Margin = new Thickness(16) };
        root.Children.Add(new TextBlock { Text = LocalText.Get(MainWindow.AutoFlushTipText), TextWrapping = TextWrapping.Wrap, FontSize = 11, Foreground = Brushes.Gray, MaxWidth = 520 });
        var top = new DockPanel { LastChildFill = false };
        top.Children.Add(new TextBlock { Text = LocalText.Get("Flushing volume (mm³) for each filament pair."), VerticalAlignment = VerticalAlignment.Center });
        if (table.Heads > 1)
        {
            heads = new ComboBox { Name = "FlushHead", ItemsSource = Enumerable.Range(0, table.Heads).Select(MainWindow.HeadName).ToArray(), SelectedIndex = 0, Margin = new Thickness(12, 0, 0, 0) };
            heads.SelectionChanged += (_, _) => { Head = Math.Max(0, heads.SelectedIndex); Refresh(); };
            DockPanel.SetDock(heads, Dock.Right); top.Children.Add(heads);
        }
        root.Children.Add(top);

        var grid = new Grid { Name = "FlushTable" };
        for (var c = 0; c <= n; c++) grid.ColumnDefinitions.Add(new ColumnDefinition(c == 0 ? GridLength.Auto : new GridLength(64)));
        for (var r = 0; r <= n; r++) grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        grid.Children.Add(new TextBlock { Text = "from/to", FontSize = 11, Foreground = Brushes.Gray, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        for (var i = 0; i < n; i++)
        {
            Place(grid, Badge(table.Colours[slots[i]], i + 1), 0, i + 1);
            Place(grid, Badge(table.Colours[slots[i]], i + 1), i + 1, 0);
            for (var j = 0; j < n; j++)
            {
                var from = i; var to = j;
                var box = new TextBox { Name = $"FlushCell_{i + 1}_{j + 1}", IsReadOnly = i == j, Margin = new Thickness(2), HorizontalContentAlignment = HorizontalAlignment.Right, MinWidth = 56 };
                // Every input stores the cell at once (raw = shown / multiplier).
                box.TextChanged += (_, _) => { if (box.Text != shownText[from, to]) Commit(from, to, normalize: false); };
                box.LostFocus += (_, _) => Refresh();
                cells[i, j] = box;
                Place(grid, box, i + 1, j + 1);
            }
        }
        root.Children.Add(grid);
        rangeText = new TextBlock { Name = "FlushRange", FontSize = 11, Foreground = Brushes.Gray };
        root.Children.Add(rangeText);

        var actions = new DockPanel { LastChildFill = false };
        var multiplierRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        multiplierRow.Children.Add(new TextBlock { Text = LocalText.Get("Multiplier"), VerticalAlignment = VerticalAlignment.Center });
        multiplier = new TextBox { Name = "FlushMultiplier", Width = 70 };
        // The shown values follow the multiplier at once; the raw values stay.
        multiplier.TextChanged += (_, _) => { if (multiplier.Text != shownMultiplier) CommitMultiplier(normalize: false); };
        multiplier.LostFocus += (_, _) => Refresh();
        multiplierRow.Children.Add(multiplier);
        var recalc = new Button { Name = "FlushRecalculate", Content = LocalText.Get("Re-calculate"), IsEnabled = defaults is not null };
        if (defaults is null) { ToolTip.SetTip(recalc, LocalText.Get(MainWindow.FlushDefaultsUnavailableText)); ToolTip.SetShowOnDisabled(recalc, true); }
        recalc.Click += (_, _) => { if (Defaults is { } d) { Table.SetRaw(Head, d.DefaultMatrices[Head], slots); Refresh(); } };
        multiplierRow.Children.Add(recalc);
        actions.Children.Add(multiplierRow);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var ok = new Button { Name = "FlushOk", Content = LocalText.Get("OK"), Padding = new Thickness(14, 3), IsDefault = true };
        ok.Click += (_, _) => { Accepted = true; Window!.Close(); };
        var cancel = new Button { Name = "FlushCancel", Content = LocalText.Get("Cancel"), Padding = new Thickness(14, 3), IsCancel = true };
        cancel.Click += (_, _) => Window!.Close();
        buttons.Children.Add(ok); buttons.Children.Add(cancel);
        DockPanel.SetDock(buttons, Dock.Right); actions.Children.Add(buttons);
        root.Children.Add(actions);

        Window = new Window { Title = LocalText.Get("Flushing volumes for filament change"), Name = "FlushVolumesDialog", SizeToContent = SizeToContent.WidthAndHeight,
            CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner, MaxWidth = 1200, MaxHeight = 800,
            Content = new ScrollViewer { Content = root, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto } };
        Refresh();

        static void Place(Grid grid, Control control, int row, int column) { Grid.SetRow(control, row); Grid.SetColumn(control, column); grid.Children.Add(control); }
        static Control Badge(string colour, int number)
        {
            var color = Color.TryParse(colour, out var parsed) ? parsed : Colors.Gray;
            var light = (0.299 * color.R + 0.587 * color.G + 0.114 * color.B) / 255 > 0.5;
            return new Border { Background = new SolidColorBrush(color), CornerRadius = new CornerRadius(3), Width = 22, Height = 18, Margin = new Thickness(4),
                BorderBrush = ThemePalette.Brush("#B0B0B0"), BorderThickness = new Thickness(light ? 1 : 0),   // a white filament stays visible
                HorizontalAlignment = HorizontalAlignment.Center, Child = new TextBlock { Text = number.ToString(CultureInfo.InvariantCulture), FontSize = 10,
                    Foreground = light ? Brushes.Black : Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
        }
    }

    private int Max => Defaults?.MaxFlushVolume ?? FlushVolumeTable.LixMaxFlushVolume;

    // The texts the dialog itself last set: TextChanged is dispatched asynchronously (Avalonia 11.3), so a refresh's own change arrives
    // later and must not be taken for an edit.
    private readonly string?[,] shownText;
    private string? shownMultiplier;

    private void Commit(int from, int to, bool normalize)
    {
        if (from == to) return;
        var shown = ParseInt(cells[from, to].Text);
        Table.SetDisplay(Head, slots[from], slots[to], shown, Max);
        shownText[from, to] = cells[from, to].Text;   // the user's text stands until the next refresh
        if (normalize) Refresh(); else Paint();
    }

    private void CommitMultiplier(bool normalize)
    {
        if (!double.TryParse(multiplier.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) return;   // still typing
        Table.SetMultiplier(Head, value, Defaults?.MinMultiplier ?? FlushVolumeTable.LixMinMultiplier, Defaults?.MaxMultiplier ?? FlushVolumeTable.LixMaxMultiplier);
        shownMultiplier = multiplier.Text;
        Refresh(cellsOnly: !normalize);
    }

    internal void Refresh(bool cellsOnly = false)
    {
        if (!cellsOnly) multiplier.Text = shownMultiplier = Table.Multiplier(Head).ToString(CultureInfo.InvariantCulture);
        for (var i = 0; i < slots.Length; i++)
            for (var j = 0; j < slots.Length; j++)
                cells[i, j].Text = shownText[i, j] = Table.Display(Head, slots[i], slots[j], Max).ToString(CultureInfo.InvariantCulture);
        Paint();
    }

    private void Paint()
    {
        multiplier.Foreground = Table.Multiplier(Head) != 1 ? ModifiedBrush : Brushes.Black;
        var outOfRange = false;
        for (var i = 0; i < slots.Length; i++)
            for (var j = 0; j < slots.Length; j++)
            {
                var (bad, changed) = Table.Check(Head, slots[i], slots[j], Defaults);
                outOfRange |= bad;
                cells[i, j].Foreground = bad ? Red : changed ? ModifiedBrush : ShellStyles.Ink;
            }
        var minimum = Defaults?.MinFlushVolumes[Head] ?? 0;
        rangeText.Text = string.Format(CultureInfo.InvariantCulture, CFormat(LocalText.Get("Suggestion: Flushing Volume in range [%d, %d]")), minimum, Max)
            + "    " + string.Format(CultureInfo.InvariantCulture, CFormat(LocalText.Get("The multiplier should be in range [%.2f, %.2f].")),
                Defaults?.MinMultiplier ?? FlushVolumeTable.LixMinMultiplier, Defaults?.MaxMultiplier ?? FlushVolumeTable.LixMaxMultiplier);
        rangeText.Foreground = outOfRange ? Red : Brushes.Gray;
    }

    /// <summary>JavaScript parseInt(text, 10): the leading integer ("100.5" -> 100, " 12mm" -> 12); none -> 0. Beyond int range ->
    /// int.MaxValue / MinValue.</summary>
    internal static int ParseInt(string? text)
    {
        var s = (text ?? "").TrimStart();
        var sign = s.StartsWith('-') ? -1 : 1;
        if (s.StartsWith('-') || s.StartsWith('+')) s = s[1..];
        var digits = new string(s.TakeWhile(char.IsAsciiDigit).ToArray());
        if (digits.Length == 0) return 0;
        return long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var v) && v <= int.MaxValue ? (int)(sign * v) : sign > 0 ? int.MaxValue : int.MinValue;
    }

    private static readonly IBrush ModifiedBrush = ShellStyles.Accent, Red = ThemePalette.Brush("#D93025");

    // The catalog's printf placeholders in order: %d / %.2f -> {0} / {1:0.00}.
    internal static string CFormat(string text)
    {
        var index = 0;
        return System.Text.RegularExpressions.Regex.Replace(text, "%(\\.(\\d+))?[dfls]+", m =>
            m.Groups[2].Success ? "{" + index++ + ":0." + new string('0', int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture)) + "}" : "{" + index++ + "}");
    }
}
