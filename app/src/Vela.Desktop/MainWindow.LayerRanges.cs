using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Vela.Application;
using Vela.Contracts;

namespace Vela.Desktop;

// Height range modifiers. The object menu's "Height range Modifier" gives an object without ranges [0, 2]; the object list shows a
// "Layers" row under the object and one row per range with its filament; selecting either shows the range panel and a range row also
// its settings page (layer_height and the part keys). The rules are LayerRangeRules; every change sends the whole table (one undo
// step) on the centred busy card with Cancel. Delete on a range row deletes the range, on the "Layers" row all ranges.
public sealed partial class MainWindow
{
    private (ulong ObjectId, int Range)? layerRangeSelection;
    internal Task? LayerRangeOperation { get; private set; }
    /// <summary>Test seams for the layer height check: the "too small" notice and the Adjust / Ignore question (true = Adjust).</summary>
    internal Func<string, Task>? RangeLayerHeightNotice { get; set; }
    internal Func<string, Task<bool>>? RangeLayerHeightAdjustPrompt { get; set; }

    internal const string LayerHeightTooSmallText = "Layer height is too small.\nIt will set to min_layer_height\n";
    internal const string LayerHeightLimitText = "Layer height exceeds the limit in Printer Settings -> Extruder -> Layer height limits, this may cause printing quality issues.";
    internal const string LayerHeightAdjustText = "Adjust to the set range automatically?\n";

    internal int? SelectedLayerRow(int objectIndex)
    {
        if (layerRangeSelection is not { } selected || editor.Selection.Items is not [{ VolumeIndex: < 0 } only] || only.ObjectIndex != objectIndex) return null;
        var ids = ObjectIds(editor.Document.Snapshot().Geometry?.Json);
        return objectIndex < ids.Count && ids[objectIndex] == selected.ObjectId ? selected.Range : null;
    }

    private (int Object, int Range)? ActiveLayerRow()
    {
        if (editor.Selection.Items is not [{ VolumeIndex: < 0 } only]) return null;
        return SelectedLayerRow(only.ObjectIndex) is { } range ? (only.ObjectIndex, range) : null;
    }

    internal void SelectLayerRow(int objectIndex, int range)
    {
        var ids = ObjectIds(editor.Document.Snapshot().Geometry?.Json);
        if (objectIndex < 0 || objectIndex >= ids.Count) return;
        if (!editor.Selection.Items.Any(x => x.ObjectIndex == objectIndex && x.VolumeIndex < 0) || editor.Selection.Items.Length != 1) PickInList(() => editor.SelectObjects([objectIndex]));
        layerRangeSelection = (ids[objectIndex], range);
        expandedObjects.Add(ids[objectIndex]);
        MarkLayerRows();
        RefreshProcessObjectDetails(force: true);
    }

    private void MarkLayerRows()
    {
        var active = ActiveLayerRow();
        foreach (var row in workspaceRoot.GetVisualDescendants().OfType<Grid>().Where(g => g.Name?.StartsWith("LayerRow_", StringComparison.Ordinal) == true))
            MarkRow(row, active is { } a && row.Name == LayerRowName(a.Object, a.Range));
        foreach (var row in workspaceRoot.GetVisualDescendants().OfType<Grid>().Where(g => g.Name is { } n && n.StartsWith("ObjectRow_", StringComparison.Ordinal) && n.IndexOf('_', 10) < 0))
            MarkRow(row, TreeRowSelected(editor.Selection, row.Name!));
    }

    private static string LayerRowName(int objectIndex, int range) => range < 0 ? $"LayerRow_{objectIndex}" : $"LayerRow_{objectIndex}_{range}";

    /// <summary>Rows under an expanded object: "Layers", then each range in (min, max) order with its filament.</summary>
    private IEnumerable<Control> CreateLayerRows(int objectIndex, IReadOnlyList<FilamentChoice> filaments, bool editable)
    {
        if (editor.LayerRangesOf(objectIndex) is not { Count: > 0 } ranges) yield break;
        var active = ActiveLayerRow();
        yield return LayerRowGrid(objectIndex, -1, LocalText.Get("Layers"), active, null);
        foreach (var k in LayerRangeRules.DisplayOrder(ranges))
        {
            var range = ranges[k];
            var extruder = LayerRangeRules.Extruder(range.Config);
            var choices = new[] { new FilamentChoice(0, Colors.Gray, LocalText.Get("default")) }.Concat(filaments).ToList();
            if (!choices.Any(x => x.Index == extruder)) choices.Add(new(extruder, Colors.Gray, "不可用"));
            var combo = ObjectTreeFilamentCombo($"LayerFilament_{objectIndex}_{k}", choices, choices.First(x => x.Index == extruder), editable && !busy && !closing);
            combo.IsVisible = objectTreeLayout.Filament;
            ToolTip.SetTip(combo, LocalText.Get("Height range Modifier"));
            var index = k;
            combo.SelectionChanged += (_, _) =>
            {
                if (buildingObjectList || rebuildingSidebar || combo.SelectedItem is not FilamentChoice selected || selected.Index == extruder) return;
                LayerRangeOperation = EditLayerRangesAsync(objectIndex, table => LayerRangeRules.SetConfig(table, index,
                    new Dictionary<string, string?> { ["extruder"] = selected.Index.ToString(CultureInfo.InvariantCulture) }));
            };
            yield return LayerRowGrid(objectIndex, k, LayerRangeRules.Label(range, s => LocalText.Get(s)), active, combo);
        }
    }

    private Control LayerRowGrid(int objectIndex, int range, string text, (int Object, int Range)? active, Control? filament)
    {
        var grid = ObjectTreeGrid(LayerRowName(objectIndex, range), range < 0 ? 2 : 3);
        Avalonia.Automation.AutomationProperties.SetName(grid, text);
        MarkRow(grid, active is { } a && a.Object == objectIndex && a.Range == range);
        grid.PointerPressed += (_, e) =>
        {
            if (IsPreviewMode || e.Source is Visual source && (source.FindAncestorOfType<ComboBox>(true) is not null || source.FindAncestorOfType<Button>(true) is not null)) return;
            if (!e.GetCurrentPoint(null).Properties.IsLeftButtonPressed) return;
            QueueProcessObjectSelection(() => SelectLayerRow(objectIndex, range));
        };
        var name = ObjectTreeText(text, ObjectTreeSubInk, 2);
        ToolTip.SetTip(name, text);
        AddAt(grid, name, column: 1);
        if (filament is not null) AddAt(grid, filament, column: ObjectTreeColumnIndex(ObjectTreeColumn.Filament));
        if (range >= 0 && ObjectTreeRangeEditingCell(objectIndex, range, filament?.IsEnabled ?? false) is { } reset)
            AddAt(grid, reset, column: ObjectTreeColumnIndex(ObjectTreeColumn.Editing));
        return grid;
    }

    /// <summary>The range panel: per range "Height Range", start, "to", end, "mm", remove and add buttons; the add button is always
    /// enabled.</summary>
    private Control CreateLayerRangesPanel(int objectIndex, int selectedRange)
    {
        var panel = new StackPanel { Name = "LayerRangesPanel", Spacing = 4 };
        if (editor.LayerRangesOf(objectIndex) is not { Count: > 0 } ranges) return panel;
        var editable = ModelEditAvailable() && editor.LayerRangesServed;
        foreach (var k in LayerRangeRules.DisplayOrder(ranges))
        {
            var range = ranges[k];
            var index = k;
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,*,Auto,Auto,Auto"), Name = $"LayerRangeEditor_{k}" };
            row.Background = k == selectedRange ? ShellStyles.AccentSoft : Brushes.Transparent;
            AddAt(row, new TextBlock { Text = LocalText.Get("Height Range"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
            AddAt(row, BoundBox($"LayerRangeMin_{k}", range.Min, value => LayerRangeRules.EditMin(ranges, index, value)), column: 1);
            AddAt(row, new TextBlock { Text = LocalText.Get("to"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0) }, column: 2);
            AddAt(row, BoundBox($"LayerRangeMax_{k}", range.Max, value => LayerRangeRules.EditMax(ranges, index, value)), column: 3);
            AddAt(row, new TextBlock { Text = "mm", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0) }, column: 4);
            var remove = new Button { Name = $"LayerRangeRemove_{k}", Content = "−", Width = 26, Padding = new Thickness(0), IsEnabled = editable,
                HorizontalContentAlignment = HorizontalAlignment.Center, Margin = new Thickness(4, 0, 2, 0) };
            ToolTip.SetTip(remove, LocalText.Get("Remove height range"));
            remove.Click += (_, _) => LayerRangeOperation = EditLayerRangesAsync(objectIndex, table => LayerRangeRules.Delete(table, index));
            AddAt(row, remove, column: 5);
            var add = new Button { Name = $"LayerRangeAdd_{k}", Content = "+", Width = 26, Padding = new Thickness(0), IsEnabled = editable,
                HorizontalContentAlignment = HorizontalAlignment.Center };
            ToolTip.SetTip(add, LocalText.Get("Add height range"));
            add.Click += (_, _) => LayerRangeOperation = EditLayerRangesAsync(objectIndex, table => LayerRangeRules.AddAfter(table, index,
                LayerRangeRules.DefaultConfig(editor.DefaultRangeLayerHeight(objectIndex)), editor.MinRangeLayerHeight));
            AddAt(row, add, column: 6);
            panel.Children.Add(row);
        }
        return panel;

        TextBox BoundBox(string name, double value, Func<double, IReadOnlyList<LayerRange>?> edit)
        {
            var shown = value.ToString("0.##", CultureInfo.InvariantCulture);
            var box = new TextBox { Name = name, Text = shown, MinWidth = 56, IsEnabled = editable, VerticalContentAlignment = VerticalAlignment.Center };
            var committed = false;
            void Commit()
            {
                if (committed || box.Text == shown) return;
                committed = true;
                // A value that does not read as a number is not taken (LayerRangeEditor keeps the old text).
                if (!double.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var typed) || !double.IsFinite(typed)) { box.Text = shown; committed = false; return; }
                LayerRangeOperation = EditLayerRangesAsync(objectIndex, _ => edit(typed));
            }
            box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Commit(); e.Handled = true; } };
            box.LostFocus += (_, _) => Commit();
            return box;
        }
    }

    /// <summary>One change of object <paramref name="objectIndex"/>'s table: <paramref name="change"/> gets the current table and returns
    /// the new one (null: nothing changes).</summary>
    internal async Task EditLayerRangesAsync(int objectIndex, Func<IReadOnlyList<LayerRange>, IReadOnlyList<LayerRange>?> change)
    {
        if (busy || closing || editor.LayerRangesOf(objectIndex) is not { } ranges) { RefreshProcessObjectDetails(force: true); return; }
        if (change(ranges) is not { } next) { RefreshProcessObjectDetails(force: true); return; }
        var kept = layerRangeSelection;
        await RunVolumeEditAsync(ct => editor.SetLayerRangesAsync(objectIndex, next, ct), SceneOperation.LayerRanges);
        if (closing) return;
        // The ranges were re-sorted by the engine; the "Layers" row stays selected, a range row falls back to it when it moved.
        if (kept is { } k && editor.LayerRangesOf(objectIndex) is { Count: > 0 } now)
        {
            layerRangeSelection = (k.ObjectId, k.Range < now.Count ? k.Range : -1);
            if (editor.Selection.Items is not [{ VolumeIndex: < 0 }]) PickInList(() => editor.SelectObjects([objectIndex]));
        }
        else layerRangeSelection = null;
        RefreshProcessObjectDetails(force: true);
    }

    /// <summary>Height range Modifier on the selected object: adds [0, 2] when it has no ranges, then selects the "Layers" row and shows
    /// the object parameters.</summary>
    internal async Task AddHeightRangeModifierAsync()
    {
        if (editor.LayerRangeTarget is not { } target) return;
        if (!await RunVolumeEditAsync(ct => editor.AddHeightRangeModifierAsync(target.Object, ct), SceneOperation.LayerRanges) || closing) return;
        await OpenObjectParametersAsync();
        if (closing) return;
        QueueProcessObjectSelection(() => { SelectLayerRow(target.Object, -1); RefreshSidebar(); });
    }

    /// <summary>Delete / Backspace on a selected layer row: the range, or every range on the "Layers" row.</summary>
    private bool TryDeleteLayerRows()
    {
        if (ActiveLayerRow() is not { } active || editor.LayerRangesOf(active.Object) is not { Count: > 0 } ranges) return false;
        LayerRangeOperation = active.Range >= 0 && active.Range < ranges.Count
            ? EditLayerRangesAsync(active.Object, table => LayerRangeRules.Delete(table, active.Range))
            : EditLayerRangesAsync(active.Object, _ => []);
        return true;
    }

    /// <summary>For a range's layer height: below the printers' smallest min_layer_height or above their largest max_layer_height, a value
    /// under EPSILON becomes that minimum after a notice; otherwise Adjust sets the nearer limit and Ignore keeps the value.</summary>
    internal async Task<string> CheckRangeLayerHeightAsync(string value)
    {
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var height)) return value;
        var floors = Values(Config("min_layer_height"));
        var ceilings = Values(Config("max_layer_height"));
        if (floors.Count == 0 || ceilings.Count == 0) return value;
        var floor = floors.MinBy(x => x.Value); var ceiling = ceilings.MaxBy(x => x.Value);
        var below = height < floor.Value; var above = height > ceiling.Value;
        if (!below && !above) return value;
        if (height < LayerRangeRules.Epsilon)
        {
            await (RangeLayerHeightNotice ?? (text => Confirm("", text)))(LocalText.Get(LayerHeightTooSmallText));
            return floor.Text;
        }
        var message = LocalText.Get(LayerHeightLimitText) + "\n\n" + LocalText.Get(LayerHeightAdjustText);
        var adjust = await (RangeLayerHeightAdjustPrompt ?? AdjustOrIgnoreAsync)(message);
        return adjust ? (above ? ceiling.Text : floor.Text) : value;

        static List<(double Value, string Text)> Values(string list) => list.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => (Ok: double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var d), Value: d, Text: t)).Where(x => x.Ok)
            .Select(x => (x.Value, x.Text)).ToList();
    }

    // MessageDialog with Yes = "Adjust", No = "Ignore".
    private async Task<bool> AdjustOrIgnoreAsync(string message)
    {
        var adjust = false;
        var dialog = new Window { Name = "RangeLayerHeightDialog", Title = "", Width = 460, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = ShellStyles.SourceFont };
        var content = new StackPanel { Margin = new Thickness(20), Spacing = 16 };
        content.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        var buttons = ShellStyles.DialogButtonRow(8);
        var yes = TextButton("Adjust", () => { adjust = true; dialog.Close(); return Task.CompletedTask; }); yes.IsDefault = true;
        var no = TextButton("Ignore", () => { dialog.Close(); return Task.CompletedTask; }); no.IsCancel = true;
        buttons.Children.Add(yes); buttons.Children.Add(no);
        content.Children.Add(buttons); dialog.Content = content;
        await ShowWorkspaceDialogAsync(dialog);
        return adjust;
    }
}
