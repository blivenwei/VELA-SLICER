using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Application;
namespace Vela.Desktop;

/// <summary>Plate overrides remain distinct from global settings.</summary>
internal sealed class PlateSettingsDialog : Window
{
    private readonly PlateSettingsState state;
    private readonly int filamentCount;
    private readonly IReadOnlyList<string> colours;
    private readonly TextBox plateName;
    private readonly ComboBox bed, sequence, spiral, firstMode, otherMode;
    private readonly FilamentSequenceEditor firstOrder;
    private readonly StackPanel ranges = new() { Spacing = 10 };
    private readonly List<RangeRow> rows = [];
    private readonly TextBlock error = new() { Foreground = ShellStyles.ErrorText, TextWrapping = TextWrapping.Wrap };
    private readonly CheckBox vaseConsent;
    private readonly List<string> bedValues;
    internal enum PlateSequenceOnly { None, FirstLayer, OtherLayers }
    private sealed record Choice(string? Value, string Label) { public override string ToString() => Label; }
    private sealed record RangeRow(TextBox Begin, TextBox End, CheckBox ThroughEnd, FilamentSequenceEditor Order, Control View);

    /// <param name="onlySequence">Choosing "Customize" in the plate settings below the object list opens the dialog with the filament
    /// sequences only; the sequence named here starts as custom.</param>
    internal PlateSettingsDialog(PlateSettingsState state, IReadOnlyList<OptionEnumValue> beds, IReadOnlyList<string> colours, int filamentCount,
        PlateSequenceOnly onlySequence = PlateSequenceOnly.None)
    {
        this.state = state; this.colours = colours; this.filamentCount = filamentCount;
        bedValues = beds.Select(x => x.Value).ToList();
        Title = LocalText.Get("Plate Settings") + " · " + (state.PlateIndex + 1).ToString("00", CultureInfo.InvariantCulture)
            + (string.IsNullOrWhiteSpace(state.Values.Name) ? "" : " · " + state.Values.Name);
        Name = "PlateSettingsDialog"; Width = 690; MinWidth = 620; MinHeight = 320; MaxHeight = 850;
        Opened += (_, _) => { if (Screens.ScreenFromWindow(this) is { } screen) MaxHeight = Math.Max(360, screen.WorkingArea.Height / screen.Scaling - 64)
            + (SystemDecorations == SystemDecorations.None ? DialogChrome.TitleBarHeight + DialogChrome.Grow : 0); };
        SizeToContent = SizeToContent.Height; CanResize = true; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontFamily = ShellStyles.SourceFont; FontSize = ShellStyles.BodyFontSize;
        var body = new StackPanel { Margin = new Thickness(20), Spacing = 12 };
        plateName = new TextBox { Text = state.Values.Name, Name = "PlateSettingsName" };
        Field("Plate name", plateName);
        bed = Choices(beds.Select(v => new Choice(v.Value, LocalText.Get(v.Label.Length > 0 ? v.Label : v.Value))), state.Values.BedType, "curr_bed_type");
        bed.Name = "PlateSettingsBedType"; Field("Bed type", bed);
        if (beds.Count == 0) body.Children.Add(Note("The printer bed type schema is unavailable. Only the current value can be preserved."));
        sequence = Choices([new("by layer", LocalText.Get("By layer")), new("by object", LocalText.Get("By object"))], state.Values.PrintSequence, "print_sequence");
        sequence.Name = "PlateSettingsPrintSequence"; Field("Print sequence", sequence);
        spiral = Choices([new("0", LocalText.Get("Disabled")), new("1", LocalText.Get("Enabled"))], state.Values.SpiralMode is { } enabled ? enabled ? "1" : "0" : null, "spiral_mode");
        spiral.Name = "PlateSettingsSpiralMode"; Field("Spiral vase", spiral);
        // Vase enabling also mutates object options; disabling does not restore them (as Orca PartPlate).
        body.Children.Add(Note("Enabling spiral vase sets one wall, no top layers, no infill and no supports on this plate's objects. It also disables enforced support layers, thin wall detection and reverse overhang printing, and uses traditional timelapse. Disabling spiral vase does not automatically restore these settings."));
        vaseConsent = new CheckBox { Content = LocalText.Get("I understand and accept the spiral vase changes."), IsVisible = false };
        body.Children.Add(vaseConsent);
        spiral.SelectionChanged += (_, _) => vaseConsent.IsVisible = Selected(spiral) == "1" && state.Values.SpiralMode != true;

        firstMode = Mode(state.Values.FirstLayerOrder.Count > 0); var firstSequenceRow = Field("First layer filament sequence", firstMode);
        firstOrder = new FilamentSequenceEditor(state.Values.FirstLayerOrder.Count > 0 ? state.Values.FirstLayerOrder : AllFilaments(), colours);
        firstOrder.IsVisible = firstMode.SelectedIndex == 1; body.Children.Add(firstOrder);
        otherMode = Mode(state.Values.OtherLayers.Count > 0); Field("Other layers filament sequence", otherMode);
        foreach (var range in state.Values.OtherLayers) AddRange(range);
        var add = new Button { Content = LocalText.Get("Add layer range") };
        add.Click += (_, _) =>
        {
            if (rows.Count >= 1024) { error.Text = LocalText.Get("Too many layer ranges."); return; }
            var begin = 2;
            if (rows.Count > 0 && int.TryParse(rows[^1].End.Text, out var end) && rows[^1].ThroughEnd.IsChecked != true && end < PlateSettingsEdit.EndLayer) begin = end + 1;
            AddRange(new(begin, PlateSettingsEdit.EndLayer, AllFilaments()));
        };
        var otherEditor = new StackPanel { Spacing = 10, Children = { ranges, add }, IsVisible = otherMode.SelectedIndex == 1 };
        body.Children.Add(otherEditor);
        firstMode.SelectionChanged += (_, _) => firstOrder.IsVisible = firstMode.SelectedIndex == 1;
        otherMode.SelectionChanged += (_, _) =>
        {
            otherEditor.IsVisible = otherMode.SelectedIndex == 1;
            if (otherMode.SelectedIndex == 1 && rows.Count == 0) AddRange(new(2, PlateSettingsEdit.EndLayer, AllFilaments()));
        };
        // Mixed recipes cannot be reordered as independent filaments.
        if (state.HasMixedFilaments)
        {
            firstMode.IsEnabled = otherMode.IsEnabled = firstOrder.IsEnabled = otherEditor.IsEnabled = false;
            body.Children.Add(Note("Custom filament sequences are unavailable with mixed filaments. Existing sequences are preserved."));
        }
        body.Children.Add(error);
        var ok = new Button { Content = LocalText.Get("OK"), IsDefault = true, Name = "PlateSettingsAccept" };
        var cancel = new Button { Content = LocalText.Get("Cancel"), IsCancel = true };
        ok.Click += (_, _) => Accept(); cancel.Click += (_, _) => Close();
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 10, Children = { ok, cancel } };
        var root = new DockPanel { LastChildFill = true };
        footer.Margin = new Thickness(20, 10); DockPanel.SetDock(footer, Dock.Bottom); root.Children.Add(footer);
        root.Children.Add(new ScrollViewer { Content = body, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled }); Content = root;

        if (onlySequence != PlateSequenceOnly.None)
        {
            for (var i = 0; i < body.Children.IndexOf(firstSequenceRow); i++) body.Children[i].IsVisible = false;
            if (onlySequence == PlateSequenceOnly.FirstLayer) firstMode.SelectedIndex = 1; else otherMode.SelectedIndex = 1;
        }

        Grid Field(string label, Control control)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("220,*") };
            row.Children.Add(new TextBlock { Text = LocalText.Get(label), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
            Grid.SetColumn(control, 1); row.Children.Add(control); body.Children.Add(row);
            return row;
        }
    }
    private int[] AllFilaments() => Enumerable.Range(1, filamentCount).ToArray();
    private static TextBlock Note(string text) => new() { Text = LocalText.Get(text), TextWrapping = TextWrapping.Wrap, Foreground = Brushes.DimGray };
    private static ComboBox Mode(bool custom) => new() { ItemsSource = new[] { LocalText.Get("Auto"), LocalText.Get("Custom") }, SelectedIndex = custom ? 1 : 0, HorizontalAlignment = HorizontalAlignment.Stretch };
    private ComboBox Choices(IEnumerable<Choice> choices, string? value, string globalKey)
    {
        using var global = JsonDocument.Parse(state.GlobalConfigurationJson);
        var effective = global.RootElement.TryGetProperty(globalKey, out var item) ? item.ToString() : "";
        var supported = choices.ToArray();
        var effectiveLabel = supported.FirstOrDefault(x => x.Value == effective)?.Label ?? LocalText.Get(effective);
        var list = new List<ComboBoxItem> { new() { Tag = null, Content = LocalText.Get("Inherit global") + (effective.Length > 0 ? " (" + effectiveLabel + ")" : "") } };
        list.AddRange(supported.Select(x => new ComboBoxItem { Tag = x.Value, Content = x.Label }));
        if (value is not null && !list.Any(x => (string?)x.Tag == value))
            list.Add(new ComboBoxItem { Tag = value, Content = LocalText.Get("Unsupported current value") + ": " + value, IsEnabled = false });
        return new ComboBox { ItemsSource = list, SelectedItem = list.First(x => (string?)x.Tag == value), HorizontalAlignment = HorizontalAlignment.Stretch };
    }
    private static string? Selected(ComboBox combo) => (combo.SelectedItem as ComboBoxItem)?.Tag as string;
    private void AddRange(PlateLayerSequence range)
    {
        var begin = new TextBox { Text = range.Begin.ToString(CultureInfo.InvariantCulture), Width = 95 };
        var end = new TextBox { Text = range.End.ToString(CultureInfo.InvariantCulture), Width = 95, IsEnabled = range.End != PlateSettingsEdit.EndLayer };
        var through = new CheckBox { Content = LocalText.Get("End"), IsChecked = range.End == PlateSettingsEdit.EndLayer };
        through.IsCheckedChanged += (_, _) => end.IsEnabled = through.IsChecked != true;
        ToolTip.SetTip(begin, LocalText.Get("Begin layer")); ToolTip.SetTip(end, LocalText.Get("End layer"));
        var remove = new Button { Content = LocalText.Get("Remove") };
        var order = new FilamentSequenceEditor(range.Order, colours);
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = {
            new TextBlock { Text = LocalText.Get("Layers"), VerticalAlignment = VerticalAlignment.Center }, begin,
            new TextBlock { Text = "–", VerticalAlignment = VerticalAlignment.Center }, end, through, remove } };
        var view = new Border { BorderBrush = Brushes.LightGray, BorderThickness = new Thickness(1), Padding = new Thickness(10),
            Child = new StackPanel { Spacing = 8, Children = { line, order } } };
        var row = new RangeRow(begin, end, through, order, view); rows.Add(row); ranges.Children.Add(view);
        remove.Click += (_, _) => { rows.Remove(row); ranges.Children.Remove(view); };
    }
    private void Accept()
    {
        error.Text = "";
        var bedValue = Selected(bed);
        if (bedValue is not null && !bedValues.Contains(bedValue) && bedValue != state.Values.BedType)
        { error.Text = LocalText.Get("Unknown plate bed type."); return; }
        if (Selected(sequence) is not (null or "by layer" or "by object"))
        { error.Text = LocalText.Get("Unknown plate print sequence."); return; }
        if (Selected(spiral) == "1" && state.Values.SpiralMode != true && vaseConsent.IsChecked != true)
        { error.Text = LocalText.Get("Please confirm the spiral vase changes before continuing."); return; }
        var layerRanges = new List<PlateLayerSequence>();
        if (!state.HasMixedFilaments && otherMode.SelectedIndex == 1)
        {
            if (rows.Count == 0) { error.Text = LocalText.Get("Add at least one layer range for a custom sequence."); return; }
            foreach (var row in rows)
            {
                if (!int.TryParse(row.Begin.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var begin)
                    || !int.TryParse(row.ThroughEnd.IsChecked == true ? PlateSettingsEdit.EndLayer.ToString(CultureInfo.InvariantCulture) : row.End.Text,
                        NumberStyles.None, CultureInfo.InvariantCulture, out var end))
                { error.Text = LocalText.Get("Layer ranges must start at layer 2 or later and must not overlap."); return; }
                layerRanges.Add(new(begin, end, row.Order.Order));
            }
        }
        var edit = new PlateSettingsEdit(plateName.Text ?? "", bedValue, Selected(sequence), Selected(spiral) switch { "1" => true, "0" => false, _ => null },
            state.HasMixedFilaments ? state.Values.FirstLayerOrder : firstMode.SelectedIndex == 1 ? firstOrder.Order : [],
            state.HasMixedFilaments ? state.Values.OtherLayers : layerRanges.OrderBy(x => x.Begin).ToArray());
        if (edit.Validate(filamentCount) is { } invalid) { error.Text = LocalText.Get(invalid); return; }
        Close(edit);
    }
}
