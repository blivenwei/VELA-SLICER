using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Path = Avalonia.Controls.Shapes.Path;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Vela.Application;
using Vela.Application.Decals;
using Vela.Contracts;

namespace Vela.Desktop;

/// <summary>The icon columns of the process card's object list, in Bambu's order.</summary>
internal enum ObjectTreeColumn { Height, Print, Filament, Support, FuzzySkin, Color, Sinking, Editing }

/// <summary>Which optional columns the list shows: Bambu hides the filament column with one filament, the variable height column
/// unless an object has a layer height profile, and each painting column and the sinking column unless some object has that.
/// Printable and editing are always shown.</summary>
internal sealed record ObjectTreeLayout(bool Height, bool Filament, bool Support, bool FuzzySkin, bool Color, bool Sinking = false)
{
    public static ObjectTreeLayout Default { get; } = new(false, true, false, false, false);

    public bool Shows(ObjectTreeColumn column) => column switch
    {
        ObjectTreeColumn.Height => Height, ObjectTreeColumn.Filament => Filament, ObjectTreeColumn.Support => Support,
        ObjectTreeColumn.FuzzySkin => FuzzySkin, ObjectTreeColumn.Color => Color, ObjectTreeColumn.Sinking => Sinking, _ => true,
    };

    /// <summary>Column widths in DIP: Bambu's column widths (em units) at em = 10.</summary>
    public static double Width(ObjectTreeColumn column) => column == ObjectTreeColumn.Filament ? 50 : 30;

    public double IconColumnsWidth => Enum.GetValues<ObjectTreeColumn>().Where(Shows).Sum(Width);
}

public sealed partial class MainWindow
{
    // Bambu's list font is 13 px; the generic wxDataViewCtrl row on Windows is the character height + 6 device pixels (the 6 not
    // scaled), so at 150 % a row is the text line plus 4 DIP: 20 DIP. The filament block fills it as in the original (about 18 DIP
    // high on screen).
    internal const double ObjectTreeFontSize = 13, ObjectTreeRowHeight = 20, ObjectTreeIndent = 16, ObjectTreeChipWidth = 44, ObjectTreeChipHeight = 18;
    internal const double ObjectTreeMinNameWidth = 60;
    internal const string ObjectTreeRowClass = "object-tree-row";
    internal const string ObjectTreeSearchText = "Search plate, object and part.";
    internal const string ResetObjectSettingsTip = "Click the icon to reset all settings of the object";
    internal const string TogglePrintableTip = "Click the icon to toggle printable property of the object";
    internal const string UnprintableObjectTip = "Unprintable object";
    internal const string EditVariableHeightTip = "Click the icon to edit the variable layer height of the object";
    internal const string ShiftToBedTip = "Click the icon to shift this object to the bed";
    internal const string FixModelTip = "Right click the icon to fix model object";
    internal const string InvalidNameText = "Invalid name, the following characters are not allowed:";
    internal const string InvalidNameEscapesText = "(Including its escape characters)";
    private static readonly IBrush ObjectTreeLine = ThemePalette.Brush("#DBDBDB");
    private static readonly IBrush ObjectTreeSubInk = ThemePalette.Brush("#505050", "#C8C8CC");
    private ObjectTreeLayout objectTreeLayout = ObjectTreeLayout.Default;
    private readonly HashSet<int> collapsedPlates = [];
    /// <summary>The name column's width after the header divider was dragged (indent and expander included); null: it fills the rest
    /// of the list.</summary>
    private double? objectTreeNameWidth;
    private StackPanel? processObjectTree;
    internal Task? ObjectTreeOperation { get; private set; }

    internal static ObjectTreeLayout ObjectTreeLayoutOf(SceneSnapshot snapshot, int filamentCount, bool sinking = false)
    {
        var height = false;
        if (snapshot.Geometry?.Json is { ValueKind: JsonValueKind.Object } summary && summary.TryGetProperty("objects", out var objects) && objects.ValueKind == JsonValueKind.Array)
            foreach (var obj in objects.EnumerateArray())
                if (obj.TryGetProperty("layerHeightProfile", out var profile) && profile.ValueKind == JsonValueKind.Array && profile.GetArrayLength() > 0) { height = true; break; }
        bool Painted(PaintTarget target) => snapshot.Paint?.Volumes.Any(v => v.Target == target && v.FacetCount > 0) == true;
        return new(height, filamentCount > 1, Painted(PaintTarget.Support), Painted(PaintTarget.FuzzySkin), Painted(PaintTarget.Color), sinking);
    }

    private static bool ObjectPainted(SceneSnapshot snapshot, int objectIndex, PaintTarget target) =>
        snapshot.Paint?.Volumes.Any(v => v.ObjectIndex == objectIndex && v.Target == target && v.FacetCount > 0) == true;

    private static bool HasLayerHeightProfile(JsonElement? summary, int objectIndex) =>
        summary is { ValueKind: JsonValueKind.Object } s && s.TryGetProperty("objects", out var objects) && objectIndex < objects.GetArrayLength()
        && objects[objectIndex].TryGetProperty("layerHeightProfile", out var profile) && profile.ValueKind == JsonValueKind.Array && profile.GetArrayLength() > 0;

    /// <summary>The item's own settings without its filament ("extruder" has its own column): what the editing column resets.</summary>
    internal static IReadOnlyList<string> OwnSettingKeys(JsonElement? summary, int objectIndex, int volumeIndex)
    {
        if (summary is not { ValueKind: JsonValueKind.Object } s || !s.TryGetProperty("objects", out var objects) || objectIndex < 0 || objectIndex >= objects.GetArrayLength()) return [];
        var item = objects[objectIndex];
        if (volumeIndex >= 0)
        {
            if (!item.TryGetProperty("volumes", out var volumes) || volumeIndex >= volumes.GetArrayLength()) return [];
            item = volumes[volumeIndex];
        }
        return item.TryGetProperty("config", out var config) && config.ValueKind == JsonValueKind.Object
            ? config.EnumerateObject().Select(x => x.Name).Where(x => x != "extruder").ToArray() : [];
    }

    /// <summary>A height range's own settings: the filament is the range's column, a layer height equal to the object's is not counted.</summary>
    internal static bool RangeHasOwnSettings(IReadOnlyDictionary<string, string> config, string objectLayerHeight)
    {
        foreach (var (key, value) in config)
        {
            if (key == "extruder") continue;
            if (key == "layer_height" && SameNumber(value, objectLayerHeight)) continue;
            return true;
        }
        return false;
        static bool SameNumber(string a, string b) => a.Trim() == b.Trim()
            || double.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out var x) && double.TryParse(b, NumberStyles.Float, CultureInfo.InvariantCulture, out var y) && Math.Abs(x - y) < 1e-9;
    }

    // ---- selection colours ----

    [DllImport("user32.dll")]
    private static extern uint GetSysColor(int index);

    /// <summary>The generic wxDataViewCtrl's selection: the system highlight while the list has the keyboard focus, the button shadow
    /// otherwise; Bambu's dark mode leaves both.</summary>
    internal static Color ObjectTreeSelectionColor(bool focused)
    {
        if (OperatingSystem.IsWindows())
            try
            {
                var c = GetSysColor(focused ? 13 /* COLOR_HIGHLIGHT */ : 16 /* COLOR_BTNSHADOW */);
                return Color.FromRgb((byte)(c & 0xFF), (byte)((c >> 8) & 0xFF), (byte)((c >> 16) & 0xFF));
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
        return focused ? Color.FromRgb(0x00, 0x78, 0xD7) : Color.FromRgb(0xA0, 0xA0, 0xA0);
    }

    /// <summary>Row background: transparent, the selection colour when marked; no hover colour.</summary>
    private static Styles ObjectTreeStyles()
    {
        var styles = new Styles();
        styles.Add(new Style(x => x.OfType<Grid>().Class(ObjectTreeRowClass)) { Setters = { new Setter(Panel.BackgroundProperty, Brushes.Transparent) } });
        styles.Add(new Style(x => x.OfType<Grid>().Class(ObjectTreeRowClass).Class("selected"))
            { Setters = { new Setter(Panel.BackgroundProperty, new SolidColorBrush(ObjectTreeSelectionColor(false))) } });
        styles.Add(new Style(x => x.OfType<StackPanel>().Name("ProcessObjectTree").Class(":focus-within").Descendant().OfType<Grid>().Class(ObjectTreeRowClass).Class("selected"))
            { Setters = { new Setter(Panel.BackgroundProperty, new SolidColorBrush(ObjectTreeSelectionColor(true))) } });
        return styles;
    }

    /// <summary>The tree takes the keyboard focus on a click in it, so the selection shows in the focused colour. A ScrollViewer brings a
    /// control that gets the focus into view. For the whole tree, taller than its scroll area, that moves the sidebar around the list; only
    /// the Tab and arrow keys may do so.</summary>
    private void AttachObjectTreeFocus(StackPanel tree)
    {
        tree.Focusable = true; tree.FocusAdorner = null;
        tree.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (!tree.IsKeyboardFocusWithin && e.GetCurrentPoint(tree).Properties.IsLeftButtonPressed) tree.Focus(NavigationMethod.Pointer);
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        tree.GotFocus += (_, e) =>
        {
            if (ReferenceEquals(e.Source, tree) && e.NavigationMethod is not (NavigationMethod.Tab or NavigationMethod.Directional)) e.Handled = true;
        };
    }

    // ---- header, rows ----

    /// <summary>The column header ("Name" and "Fila.", the icon columns untitled). Only the name column is resizable: a divider at
    /// its right edge.</summary>
    private Control ObjectTreeHeader()
    {
        var grid = ObjectTreeGrid("ObjectTreeHeader", 0, header: true);
        grid.Height = ObjectTreeRowHeight;
        AddAt(grid, ObjectTreeText(LocalText.Get("Name"), ShellStyles.MutedInk, 4), column: 1);
        if (objectTreeLayout.Filament)
            AddAt(grid, new TextBlock { Text = LocalText.Get("Fila."), FontSize = ObjectTreeFontSize, Foreground = ShellStyles.MutedInk,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }, column: ObjectTreeColumnIndex(ObjectTreeColumn.Filament));
        var divider = new Border { Name = "ObjectTreeNameDivider", Width = 6, Background = Brushes.Transparent, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 0, -3, 0), Cursor = new Cursor(StandardCursorType.SizeWestEast), ZIndex = 1,
            Child = new Border { Width = 1, Background = ObjectTreeLine, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4) } };
        AddAt(grid, divider, column: 1);
        double? start = null; var origin = 0.0;
        divider.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(divider).Properties.IsLeftButtonPressed) return;
            start = e.GetPosition(grid).X; origin = ObjectTreeNameColumnWidth(grid.Bounds.Width); e.Pointer.Capture(divider); e.Handled = true;
        };
        divider.PointerMoved += (_, e) =>
        {
            if (start is not { } s) return;
            SetObjectTreeNameWidth(origin + e.GetPosition(grid).X - s, grid.Bounds.Width);
        };
        divider.PointerReleased += (_, e) => { start = null; e.Pointer.Capture(null); };
        divider.PointerCaptureLost += (_, _) => start = null;
        return new Border { Child = grid, BorderBrush = ObjectTreeLine, BorderThickness = new Thickness(0, 0, 0, 1), Background = ShellStyles.Surface };
    }

    private double ObjectTreeNameColumnWidth(double listWidth) =>
        objectTreeNameWidth ?? Math.Max(ObjectTreeMinNameWidth, listWidth - objectTreeLayout.IconColumnsWidth);

    /// <summary>Drag of the header divider: the name column takes <paramref name="width"/> (at least 60, at most what leaves the
    /// icon columns in the list); the rows follow at once.</summary>
    internal void SetObjectTreeNameWidth(double width, double listWidth)
    {
        var max = Math.Max(ObjectTreeMinNameWidth, listWidth - objectTreeLayout.IconColumnsWidth);
        objectTreeNameWidth = Math.Clamp(width, ObjectTreeMinNameWidth, max);
        if (processObjectBody is null) return;
        foreach (var grid in processObjectBody.GetVisualDescendants().OfType<Grid>().Where(g => g.Tag is ObjectTreeRowDepth))
            ApplyObjectTreeNameWidth(grid, ((ObjectTreeRowDepth)grid.Tag!).Depth);
    }

    private sealed record ObjectTreeRowDepth(int Depth);

    private void ApplyObjectTreeNameWidth(Grid grid, int depth)
    {
        var indent = depth * ObjectTreeIndent + ObjectTreeIndent;
        grid.ColumnDefinitions[1].Width = objectTreeNameWidth is { } w ? new GridLength(Math.Max(0, w - indent), GridUnitType.Pixel) : GridLength.Star;
        grid.ColumnDefinitions[^1].Width = objectTreeNameWidth is null ? new GridLength(0, GridUnitType.Pixel) : GridLength.Star;
    }

    /// <summary>A row grid with the list's columns: 0 indent + expander, 1 name (icon and text), then the icon columns, then the
    /// space right of them when the name column was narrowed.</summary>
    private Grid ObjectTreeGrid(string name, int depth, bool header = false)
    {
        var grid = new Grid { Name = name, Height = ObjectTreeRowHeight, Tag = new ObjectTreeRowDepth(depth) };
        grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(depth * ObjectTreeIndent + ObjectTreeIndent, GridUnitType.Pixel)));
        grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        foreach (var column in Enum.GetValues<ObjectTreeColumn>())
            grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(objectTreeLayout.Shows(column) ? ObjectTreeLayout.Width(column) : 0, GridUnitType.Pixel)));
        grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(0, GridUnitType.Pixel)));
        ApplyObjectTreeNameWidth(grid, depth);
        if (!header)
        {
            grid.Classes.Add(ObjectTreeRowClass);
            Avalonia.Automation.AutomationProperties.SetAccessibilityView(grid, Avalonia.Automation.AccessibilityView.Control);
            Avalonia.Automation.AutomationProperties.SetAutomationId(grid, name);
        }
        return grid;
    }

    private static int ObjectTreeColumnIndex(ObjectTreeColumn column) => 2 + (int)column;

    private static TextBlock ObjectTreeText(string text, IBrush foreground, double left = 0) => new()
    {
        Text = text, FontSize = ObjectTreeFontSize, Foreground = foreground, VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(left, 0, 4, 0),
    };

    private static Button ObjectTreeExpander(string name, bool expanded, string tip, Action toggle)
    {
        var arrow = new Path { Data = Geometry.Parse("M 0 0 L 5 4 L 0 8 Z"), Fill = ThemePalette.Brush("#6B6B6B"), Width = 5, Height = 8,
            RenderTransform = new RotateTransform(expanded ? 90 : 0) };
        var button = new Button { Name = name, Content = arrow, Background = Brushes.Transparent, BorderThickness = new Thickness(0), Width = ObjectTreeIndent, Height = ObjectTreeRowHeight,
            Padding = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, Focusable = false };
        ToolTip.SetTip(button, tip);
        button.Click += (_, _) => toggle();
        return button;
    }

    /// <summary>A clickable icon cell (printable, painting, editing, sinking, warning); null action: shown only.</summary>
    private static Control ObjectTreeIconCell(string name, string icon, double size, string tip, Action? click)
    {
        var image = new ShellIcon(icon, size, null) { HorizontalAlignment = HorizontalAlignment.Center };
        if (click is null)
        {
            var holder = new Border { Name = name, Child = image, Background = Brushes.Transparent };
            ToolTip.SetTip(holder, tip);
            return holder;
        }
        var button = new Button { Name = name, Content = image, Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0),
            Width = 24, Height = ObjectTreeRowHeight, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, Focusable = false };
        button.Classes.Add("tool");
        ToolTip.SetTip(button, tip);
        button.Click += (_, _) => click();
        return button;
    }

    /// <summary>The printable check box of an object (all its instances) or an instance. A click toggles it (an object row sets every
    /// instance).</summary>
    private Control ObjectTreePrintableCell(string name, int objectIndex, int instanceIndex)
    {
        var scene = editor.SceneJson;
        var count = Math.Max(1, EditorSession.InstanceCount(scene, objectIndex));
        var printable = instanceIndex >= 0 ? EditorSession.InstancePrintable(scene, objectIndex, instanceIndex)
            : Enumerable.Range(0, count).All(i => EditorSession.InstancePrintable(scene, objectIndex, i));
        var cell = ObjectTreeIconCell(name, printable ? "check_on" : "check_off_focused", 16,
            LocalText.Get(printable ? TogglePrintableTip : UnprintableObjectTip) + (printable ? "" : "\n" + LocalText.Get(TogglePrintableTip)),
            () => ObjectTreeOperation = TogglePrintableFromListAsync(objectIndex, instanceIndex, !printable));
        cell.Tag = printable;
        cell.IsEnabled = !busy && !closing && editor.PrintableServed;
        return cell;
    }

    private async Task TogglePrintableFromListAsync(int objectIndex, int instanceIndex, bool value)
    {
        if (busy || closing) return;
        await RunVolumeEditAsync(ct => (PrintableCommitter ?? editor.SetInstancesPrintableAsync)([(objectIndex, instanceIndex)], value, ct), SceneOperation.Printable);
    }

    /// <summary>The editing column: a lock icon on an item with its own settings; a click resets them all (one undo step).</summary>
    private Control? ObjectTreeEditingCell(string name, int objectIndex, int volumeIndex, bool editable)
    {
        var keys = OwnSettingKeys(editor.SceneJson, objectIndex, volumeIndex);
        if (keys.Count == 0) return null;
        var cell = ObjectTreeIconCell(name, "lock_normal", 16, LocalText.Get(ResetObjectSettingsTip),
            () => ObjectTreeOperation = ResetObjectSettingsAsync(objectIndex, volumeIndex));
        cell.IsEnabled = editable && !busy && !closing;
        return cell;
    }

    private async Task ResetObjectSettingsAsync(int objectIndex, int volumeIndex)
    {
        if (busy || closing) return;
        var snapshot = editor.Document.Snapshot();
        if (EditorSession.ParameterTarget(snapshot, objectIndex, volumeIndex) is not { } target) return;
        var keys = OwnSettingKeys(snapshot.Geometry?.Json, objectIndex, volumeIndex);
        if (keys.Count == 0) return;
        var reset = keys.ToDictionary(k => k, _ => (string?)null, StringComparer.Ordinal);
        await RunVolumeEditAsync(ct => (ObjectParameterCommitter ?? editor.SetObjectParametersAsync)(target, reset, ct), SceneOperation.ResetSettings);
    }

    /// <summary>The plate's editing column: the lock when the plate has its own plate settings; a click clears them, the name kept.</summary>
    private Control? ObjectTreePlateEditingCell(int plateIndex)
    {
        var state = editor.GetPlateSettings(plateIndex);
        if (!state.IsSuccess || state.Value is not { } settings || settings.Values.ConfigurationPatch().All(x => x.Value is null)) return null;
        var cell = ObjectTreeIconCell("ProcessPlateReset_" + plateIndex.ToString(CultureInfo.InvariantCulture), "lock_normal", 16, LocalText.Get(ResetObjectSettingsTip),
            () => ObjectTreeOperation = ResetPlateSettingsAsync(plateIndex));
        cell.IsEnabled = PlateSettingsAvailable;
        return cell;
    }

    internal async Task ResetPlateSettingsAsync(int plateIndex)
    {
        if (!PlateSettingsAvailable) return;
        var state = editor.GetPlateSettings(plateIndex);
        if (!state.IsSuccess || state.Value is not { } settings) return;
        var cleared = new PlateSettingsEdit(settings.Values.Name, null, null, null, [], []);
        KernelResult result;
        busy = true; UpdateAvailability();
        try { result = await editor.SetPlateSettingsAsync(plateIndex, cleared, settings.SceneRevision); }
        catch (Exception ex) { result = new(ErrorCode.InternalError, ex.Message); }
        finally { busy = false; }
        if (closing) return;
        if (result.IsSuccess) { RefreshScene(); status.Text = ""; }
        else { UpdateAvailability(); await ShowError(result.ErrorCode, result.Message, operation: SceneOperation.ResetSettings); }
    }

    /// <summary>A height range's editing column: the lock when it has its own settings; a click keeps only its filament and the
    /// object's layer height.</summary>
    private Control? ObjectTreeRangeEditingCell(int objectIndex, int range, bool editable)
    {
        if (editor.LayerRangesOf(objectIndex) is not { } ranges || range < 0 || range >= ranges.Count) return null;
        var layerHeight = editor.DefaultRangeLayerHeight(objectIndex);
        if (!RangeHasOwnSettings(ranges[range].Config, layerHeight)) return null;
        var cell = ObjectTreeIconCell($"LayerReset_{objectIndex}_{range}", "lock_normal", 16, LocalText.Get(ResetObjectSettingsTip),
            () => LayerRangeOperation = EditLayerRangesAsync(objectIndex, table =>
            {
                var config = new Dictionary<string, string>(StringComparer.Ordinal) { ["layer_height"] = editor.DefaultRangeLayerHeight(objectIndex) };
                if (table[range].Config.TryGetValue("extruder", out var extruder)) config["extruder"] = extruder;
                return table.Select((r, i) => i == range ? r with { Config = config } : r).ToArray();
            }));
        cell.IsEnabled = editable && !busy && !closing;
        return cell;
    }

    /// <summary>A painting column cell of an object: a click selects the object and opens that painting tool, again closes it.</summary>
    private Control? ObjectTreePaintCell(SceneSnapshot snapshot, int objectIndex, PaintTarget target)
    {
        if (!ObjectPainted(snapshot, objectIndex, target)) return null;
        var (icon, tip, name) = target switch
        {
            PaintTarget.Support => ("toolbar_support", "Click the icon to edit support painting of the object", "Support"),
            PaintTarget.FuzzySkin => ("toolbar_fuzzyskin", "Click the icon to edit fuzzy skin painting of the object", "FuzzySkin"),
            _ => ("mmu_segmentation", "Click the icon to edit color painting of the object", "Color"),
        };
        return ObjectTreeIconCell($"ObjectPaint{name}_{objectIndex}", icon, 18, LocalText.Get(tip), () => QueueProcessObjectSelection(() =>
        {
            if (!(editor.Selection.Items is [{ VolumeIndex: < 0 } only] && only.ObjectIndex == objectIndex)) editor.SelectObjects([objectIndex]);
            TogglePaintTarget(target);
        }));
    }

    /// <summary>The variable height column: a click selects the object and opens the layer height tool.</summary>
    private Control? ObjectTreeHeightCell(int objectIndex)
    {
        if (!HasLayerHeightProfile(editor.SceneJson, objectIndex)) return null;
        return ObjectTreeIconCell($"ObjectHeight_{objectIndex}", "toolbar_variable_layer_height", 18, LocalText.Get(EditVariableHeightTip), () => QueueProcessObjectSelection(() =>
        {
            editor.SelectObjects([objectIndex]);
            if (layerHeightPanel?.IsVisible != true) layerHeightButton?.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        }));
    }

    /// <summary>The sinking column: an object below the bed; a click selects it and moves every instance up by its lowest point (one
    /// undo step). Not in the preview.</summary>
    private Control? ObjectTreeSinkingCell(int objectIndex)
    {
        if (ObjectTreeMinZ(objectIndex) is not { } minZ || minZ >= SinkingThreshold) return null;
        var cell = ObjectTreeIconCell($"ObjectSinking_{objectIndex}", "objlist_sinking", 18, LocalText.Get(ShiftToBedTip),
            () => ObjectTreeOperation = ShiftObjectToBedAsync(objectIndex));
        cell.IsEnabled = !busy && !closing && !IsPreviewMode;
        return cell;
    }

    internal Task ShiftObjectToBedAsync(int objectIndex)
    {
        if (closing || busy || IsPreviewMode || ShiftToBedEdits(objectIndex) is not { Count: > 0 } edits) return Task.CompletedTask;
        editor.SelectObjects([objectIndex]);
        return RunTransformAsync(edits, TransformDrop.Move);
    }

    /// <summary>Every instance of the object up by its lowest point; null when it is not sinking.</summary>
    internal IReadOnlyList<TransformEdit>? ShiftToBedEdits(int objectIndex)
    {
        if (ShownSceneJson is not { } scene || ObjectTreeMinZ(objectIndex) is not { } minZ || minZ >= SinkingThreshold) return null;
        try
        {
            var all = new SceneSelection(Vela.Application.SelectionMode.Instance, [new SelectionItem(objectIndex, -1, -1, SceneSelection.ObjectIdOf(scene, objectIndex))]);
            return ModelTransforms.Translate(scene, all, 0, 0, -minZ);
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or KeyNotFoundException or IndexOutOfRangeException)
        { ReportEditFailure("move", ErrorCode.ProtocolMismatch, ex.Message); return null; }
    }

    /// <summary>The mesh error mark in front of the name: its tip lists the problems; a click on Windows 10 selects the row and fixes it.</summary>
    private Control? ObjectTreeWarningCell(ObjectListRow row)
    {
        if (ObjectTreeIssues(row.ObjectIndex, row.VolumeIndex) is not { HasAny: true } issues) return null;
        var tip = ObjectTreeIssuesTip(issues) + (EditorSession.RepairShown ? "\n" + LocalText.Get(FixModelTip) : "");
        var name = row.VolumeIndex < 0 ? $"ObjectWarning_{row.ObjectIndex}" : $"ObjectWarning_{row.ObjectIndex}_{row.VolumeIndex}";
        var cell = ObjectTreeIconCell(name, "obj_warning", 16, tip, EditorSession.RepairShown ? () => QueueProcessObjectSelection(() =>
        {
            layerRangeSelection = null;
            if (row.VolumeIndex >= 0) editor.SelectPart(row.ObjectIndex, row.VolumeIndex); else editor.SelectObjects([row.ObjectIndex]);
            ModelFileOperation = RepairFromMenuAsync();
        }) : null);
        if (cell is Button button) { button.Width = 18; button.Height = 18; }
        return cell;
    }

    /// <summary>The mesh errors tooltip: the errors, the reversed faces, then the open edges, one per line.</summary>
    internal static string ObjectTreeIssuesTip(ObjectInfoIssues issues)
    {
        string D(string singular, string plural, int n) => ObjectInfoText(n == 1 ? singular : plural).Replace("%1$d", n.ToString(CultureInfo.InvariantCulture));
        var lines = new List<string>();
        if (issues.NonManifoldEdges > 0) lines.Add(D("Error: %1$d non-manifold edge", "Error: %1$d non-manifold edges", issues.NonManifoldEdges));
        if (issues.ReversedFaces) lines.Add(ObjectInfoText("Error: reversed faces detected, which may affect rendering"));
        if (issues.OpenEdges > 0) lines.Add(D("Info: %1$d open edge", "Info: %1$d open edges", issues.OpenEdges));
        return string.Join("\n", lines);
    }

    // ---- in-place rename ----

    internal Task? ObjectTreeRenameOperation { get; private set; }
    internal Func<string, Task>? InvalidNameNotice { get; set; }

    /// <summary>What starts the rename of a row by its name: a double-click, a click on the row that was already the only one selected
    /// (<paramref name="selected"/>, asked before the press changes the selection), or F2 on it.</summary>
    private void RenamedByClick(TextBlock name, Func<bool> selected, Action rename)
    {
        var again = false;
        name.Tag = new RowRename(selected, rename);
        name.PointerPressed += (_, e) => again = e.KeyModifiers == KeyModifiers.None && e.GetCurrentPoint(null).Properties.IsLeftButtonPressed && selected();
        name.Tapped += (_, _) => { if (again && !IsPreviewMode) rename(); again = false; };
        name.DoubleTapped += (_, e) =>
        {
            if (IsPreviewMode) return;
            e.Handled = true;
            rename();
        };
    }

    private sealed record RowRename(Func<bool> Selected, Action Rename);

    /// <summary>F2 edits the name of the one selected row of the object list.</summary>
    private bool TryHandleRenameKey(KeyEventArgs e)
    {
        if (e.Key != Key.F2 || e.KeyModifiers != KeyModifiers.None || IsPreviewMode || busy || closing || TextInputHasKeyboard(e)) return false;
        if (processObjectTree?.GetVisualDescendants().OfType<TextBlock>().Select(x => x.Tag).OfType<RowRename>().FirstOrDefault(x => x.Selected()) is not { } row) return false;
        e.Handled = true;
        row.Rename();
        return true;
    }

    /// <summary>A text box over the name, all selected; Enter or leaving it commits, Esc cancels.
    /// <paramref name="commit"/> runs with the new text when it changed.</summary>
    private void BeginObjectTreeRename(Grid row, string current, bool allowEmpty, Func<string, Task> commit)
    {
        if (busy || closing || IsPreviewMode || row.Children.OfType<TextBox>().Any(x => x.Name == "ObjectTreeRenameBox")) return;
        var box = new TextBox { Name = "ObjectTreeRenameBox", Text = current, FontSize = ObjectTreeFontSize, MinHeight = 0, Height = ObjectTreeRowHeight - 2,
            Padding = new Thickness(2, 0), VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 1, 2, 1), ZIndex = 2 };
        var columnSpan = 1;
        AddAt(row, box, column: 1);
        Grid.SetColumnSpan(box, columnSpan);
        var done = false;
        void Finish(bool keep)
        {
            if (done) return;
            done = true;
            var text = box.Text ?? "";
            row.Children.Remove(box);
            if (!keep || text == current) return;
            if (!allowEmpty && string.IsNullOrEmpty(text)) return;   // an item under a parent needs a name
            if (!allowEmpty && !EditorSessionNameValid(text))
            {
                ObjectTreeRenameOperation = (InvalidNameNotice ?? (message => ShowError(ErrorCode.InvalidArgument, message, operation: SceneOperation.Rename)))(
                    LocalText.Get(InvalidNameText) + " <>:/\\|?*\"" + LocalText.Get(InvalidNameEscapesText));
                return;
            }
            ObjectTreeRenameOperation = commit(text);
        }
        box.KeyDown += (_, e) =>
        {
            if (e.Key is not (Key.Enter or Key.Escape)) return;
            e.Handled = true;
            Finish(e.Key == Key.Enter);
            processObjectTree?.Focus(NavigationMethod.Pointer);   // the list keeps the keyboard: Delete, F2, digits
        };
        box.LostFocus += (_, _) => Finish(true);
        Avalonia.Threading.Dispatcher.UIThread.Post(() => { box.Focus(); box.SelectAll(); });
    }

    /// <summary>The engine's own illegal-file-name-characters check.</summary>
    internal static bool EditorSessionNameValid(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(['<', '>', ':', '/', '\\', '|', '?', '*', '"']) >= 0) return false;
        return !new[] { "&lt;", "&gt;", "&amp;", "&quot;", "&apos;" }.Any(e => name.Contains(e, StringComparison.Ordinal));
    }

    /// <summary>Object / part rename through the engine's volume-edit "name" (one undo step).</summary>
    internal Task RenameObjectFromListAsync(int objectIndex, int volumeIndex, string name) =>
        RunVolumeEditAsync(ct => (RenameCommitter ?? editor.RenameAsync)(objectIndex, volumeIndex, name, ct), SceneOperation.Rename);

    internal Func<int, int, string, CancellationToken, Task<KernelResult>>? RenameCommitter { get; set; }

    // ---- filament cell ----

    /// <summary>The filament icon: a 44 x 20 colour block with the filament number, black or white by the colour's luminance. A part
    /// following its object shows the object's block; a modifier's or range's "default" is the word on a clear block.</summary>
    internal static Control ObjectTreeChip(FilamentChoice? choice)
    {
        if (choice is null) return new Panel();
        var number = choice.FollowsObject ? choice.Inherited : choice.Index;
        if (choice.FollowsObject && number == 0)
            return new Border { Width = ObjectTreeChipWidth + 1, Height = ObjectTreeChipHeight, Background = Brushes.Transparent, VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center, Child = new TextBlock { Text = LocalText.Get("default"), FontSize = 12, Foreground = ShellStyles.Ink,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
        var chip = ShellStyles.FilamentBadge(choice.Color, number > 0 ? number.ToString(CultureInfo.InvariantCulture) : "", ObjectTreeChipHeight, 12);
        chip.Width = ObjectTreeChipWidth; chip.CornerRadius = new CornerRadius(2); chip.HorizontalAlignment = HorizontalAlignment.Center;
        return chip;
    }

    /// <summary>The filament combo of a row: closed and open it shows only the colour blocks; a part's "follow the object" choice
    /// stays only as the value of a part without its own filament (the original lists 1..N for parts).</summary>
    private ComboBox ObjectTreeFilamentCombo(string name, IReadOnlyList<FilamentChoice> choices, FilamentChoice selected, bool enabled)
    {
        var combo = new ComboBox { Name = name, ItemsSource = choices, ItemTemplate = new FuncDataTemplate<FilamentChoice>((choice, _) => ObjectTreeChip(choice), true),
            SelectedItem = selected, Width = ObjectTreeLayout.Width(ObjectTreeColumn.Filament) - 2, Height = ObjectTreeChipHeight + 2, MinHeight = 0, Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsEnabled = enabled, Template = FilamentCellTemplate(),
            ItemContainerTheme = FilamentListItemTheme(),
            // A plain stack: the hidden "follow the object" entry takes no row (a virtualizing panel keeps its estimated height).
            ItemsPanel = new FuncTemplate<Panel?>(() => new StackPanel()) };
        return combo;
    }

    /// <summary>A part's "follow the object" entry: a value only, not offered in the list.</summary>
    internal static bool HiddenFilamentChoice(object? content) => content is FilamentChoice { FollowsObject: true, Inherited: > 0 };

    // Dropdown rows: row = icon height + 10, the icon 5 DIP from the left; hover draws the brand colour frame, the current item the
    // light brand colour fill, both inset 4 x 1.
    private static ControlTheme FilamentListItemTheme() => new(typeof(ComboBoxItem))
    {
        Setters =
        {
            new Setter(TemplatedControl.TemplateProperty, new FuncControlTemplate<ComboBoxItem>((item, scope) =>
            {
                var presenter = new ContentPresenter { Name = "PART_ContentPresenter", HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(1, 0), [!ContentPresenter.ContentProperty] = new TemplateBinding(ContentControl.ContentProperty),
                    [!ContentPresenter.ContentTemplateProperty] = new TemplateBinding(ContentControl.ContentTemplateProperty) };
                scope.Register(presenter.Name, presenter);
                var frame = new Border { Name = "ObjectTreeFilamentItem", Margin = new Thickness(4, 1), BorderThickness = new Thickness(1), Child = presenter };
                void Update()
                {
                    item.IsVisible = !HiddenFilamentChoice(item.Content);
                    frame.Background = item.IsSelected ? ShellStyles.AccentSoft : Brushes.Transparent;
                    frame.BorderBrush = item.IsPointerOver ? ShellStyles.Accent : item.IsSelected ? ShellStyles.AccentSoft : Brushes.Transparent;
                }
                Update();
                item.PropertyChanged += (_, e) =>
                {
                    if (e.Property == InputElement.IsPointerOverProperty || e.Property == ListBoxItem.IsSelectedProperty || e.Property == ContentControl.ContentProperty) Update();
                };
                return frame;
            })),
            new Setter(Layoutable.HeightProperty, ObjectTreeChipHeight + 10),
            new Setter(Layoutable.MinHeightProperty, 0.0),
            new Setter(TemplatedControl.PaddingProperty, new Thickness(0)),
            new Setter(Layoutable.HorizontalAlignmentProperty, HorizontalAlignment.Stretch),
        },
    };

    private static FuncControlTemplate<ComboBox> FilamentCellTemplate() => new((owner, scope) =>
    {
        var presenter = new ContentPresenter
        {
            Name = "ContentPresenter", HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false,
            ContentTemplate = new FuncDataTemplate<FilamentChoice>((choice, _) => ObjectTreeChip(choice), true),
            [!ContentPresenter.ContentProperty] = new TemplateBinding(ComboBox.SelectionBoxItemProperty),
        };
        var items = new ItemsPresenter { Name = "PART_ItemsPresenter", [!ItemsPresenter.ItemsPanelProperty] = new TemplateBinding(ItemsControl.ItemsPanelProperty) };
        // DropDown: white (dark #2D2D31) with a #DBDBDB (dark #4A4A51) frame, at least 120 DIP of content (+ 10), 5 DIP padding.
        var list = new Border
        {
            Background = ShellStyles.Surface, BorderBrush = ThemePalette.Brush("#DBDBDB", "#4A4A51"), BorderThickness = new Thickness(1), Padding = new Thickness(0, 5),
            [Avalonia.Controls.Documents.TextElement.ForegroundProperty] = ShellStyles.Ink,
            [Avalonia.Controls.Documents.TextElement.FontSizeProperty] = ObjectTreeFontSize,
            Child = new ScrollViewer { Content = items, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
        };
        list.Name = "ObjectTreeFilamentList";
        var popup = new Popup
        {
            Name = "PART_Popup", Child = list, IsLightDismissEnabled = true, InheritsTransform = true, Placement = PlacementMode.Bottom, PlacementTarget = owner,
            [!Popup.IsOpenProperty] = new TemplateBinding(ComboBox.IsDropDownOpenProperty) { Mode = BindingMode.TwoWay },
            [!Layoutable.MaxHeightProperty] = new TemplateBinding(ComboBox.MaxDropDownHeightProperty),
        };
        popup.Opened += (_, _) => list.MinWidth = Math.Max(owner.Bounds.Width, 130);
        scope.Register(presenter.Name, presenter); scope.Register(items.Name, items); scope.Register(popup.Name, popup);
        var frame = new Border { Name = "ObjectTreeFilamentFrame", CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(1), Padding = new Thickness(0),
            Background = Brushes.Transparent, Child = new Panel { Children = { presenter, popup } } };
        void Update()
        {
            frame.BorderBrush = owner.IsEffectivelyEnabled && (owner.IsPointerOver || owner.IsDropDownOpen) ? ShellStyles.Accent : Brushes.Transparent;
            frame.Opacity = owner.IsEffectivelyEnabled ? 1 : 0.5;
        }
        Update();
        owner.PropertyChanged += (_, e) =>
        {
            if (e.Property == InputElement.IsPointerOverProperty || e.Property == InputElement.IsEffectivelyEnabledProperty || e.Property == ComboBox.IsDropDownOpenProperty) Update();
        };
        return frame;
    });

    // ---- plate rows, decal rows ----

    /// <summary>A plate row: the expander and "Plate n (name)". A click selects the plate; a double-click on the name renames it
    /// (model projects).</summary>
    private Control ObjectTreePlateRow(PlateView plate, bool expanded, bool hasChildren)
    {
        var index = plate.Index;
        var grid = ObjectTreeGrid("ProcessPlate_" + index.ToString(CultureInfo.InvariantCulture), 0);
        var name = LocalText.Get("Plate") + " " + PlateTabText(plate);
        Avalonia.Automation.AutomationProperties.SetName(grid, name);
        if (hasChildren)
            grid.Children.Add(ObjectTreeExpander("ProcessPlateExpand_" + index.ToString(CultureInfo.InvariantCulture), expanded, "",
                () => { if (!collapsedPlates.Remove(index)) collapsedPlates.Add(index); BuildProcessObjectSurface(editor.Document.Snapshot()); }));
        var text = ObjectTreeText(name, ShellStyles.Ink, 2);
        ToolTip.SetTip(text, name);
        AddAt(grid, text, column: 1);
        if (ObjectTreePlateEditingCell(index) is { } reset) AddAt(grid, reset, column: ObjectTreeColumnIndex(ObjectTreeColumn.Editing));
        MarkRow(grid, PlateRowSelected(index));
        grid.PointerPressed += (_, e) =>
        {
            if (IsPreviewMode || !e.GetCurrentPoint(null).Properties.IsLeftButtonPressed || e.Source is Visual source && (source.FindAncestorOfType<Button>(true) is not null || source.FindAncestorOfType<TextBox>(true) is not null)) return;
            QueueProcessObjectSelection(async () => { await SelectPlate(index); editor.ClearSelection(); objectListAnchor = new(ListRowKind.Plate, index); RefreshProcessObjectDetails(); });
        };
        RenamedByClick(text, () => PlateRowSelected(index), () =>
        {
            if (PlateEditingAvailable) BeginObjectTreeRename(grid, plate.Name, allowEmpty: true, newName => RunPlateEditAsync(() => RenamePlate(index, newName)));
        });
        return grid;
    }

    private bool PlateRowSelected(int index) => index == editor.ActivePlateIndex && editor.Selection.IsEmpty && ActiveLayerRow() is null;

    /// <summary>Bambu's text / SVG volume icons by type (part, negative part, modifier).</summary>
    internal static string TextVolumeIcon(bool svg, int type) => (svg, Math.Clamp(type, 0, 2)) switch
    {
        (false, 0) => "add_text_part", (false, 1) => "add_text_negative", (false, _) => "add_text_modifier",
        (true, 0) => "svg_part", (true, 1) => "svg_negative", _ => "svg_modifier",
    };

    /// <summary>A decal's effect as the volume type Bambu would give the text / SVG volume (raise = part, engrave = negative part, inlay = modifier).</summary>
    internal static int DecalVolumeType(string? effect) => effect switch { DecalProtocol.Engrave => 1, DecalProtocol.Inlay => 2, _ => 0 };

    /// <summary>A decal of the process tree: a volume row under its object with Bambu's text / SVG icon, the decal's filament in the
    /// filament column, a click opens the text tool.</summary>
    private Control CreateTreeDecalRow(ObjectListRow row, IReadOnlyList<FilamentChoice> filaments)
    {
        var found = editor.DecalScene.Find(row.DecalKey!);
        var decal = found?.Decal; var owner = found?.Object;
        var grid = ObjectTreeGrid($"DecalRow_{row.ObjectIndex}_{row.DecalKey}", 2);
        var first = (decal?.IsSvg == true ? LocalText.Get("Shape decal") : (decal?.Source.Text ?? row.Name)).Split('\n')[0];
        Avalonia.Automation.AutomationProperties.SetName(grid, first);
        var icon = new ShellIcon(TextVolumeIcon(decal?.IsSvg == true, DecalVolumeType(decal?.MainGroup?.Effect)), 14, null) { Name = $"DecalType_{row.ObjectIndex}_{row.DecalKey}" };
        var name = ObjectTreeText(first, ObjectTreeSubInk);
        string? tip = null;
        if (owner is { Failed: true } && owner.FailedDecal == row.DecalKey) tip = DecalErrorText(new(ErrorCode.InvalidArgument, owner.Message));
        else if (owner is { NeedsConfirmation: true }) tip = LocalText.Get(DecalTexts.ObjectNeedsConfirmation);
        else if (decal is not null && decal.Warnings.Any(x => DecalTexts.Shown(x, DebugSettings.Enabled))) tip = DecalWarningText(decal, null);
        if (RetainedForKey(row.DecalKey) is { } kept) tip = string.Format(CultureInfo.InvariantCulture, LocalText.Get(DecalRetainedRow), kept.Label) + "\n" + kept.Reason;
        ToolTip.SetTip(name, tip is null ? first : first + "\n" + tip);
        if (tip is not null) name.Foreground = ThemePalette.Brush("#D32F2F", "#FF8A80");
        AddAt(grid, new Panel { ClipToBounds = true, Children = { new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(2, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center, Children = { icon, name } } } }, column: 1);
        var choices = filaments.ToList();
        if (!choices.Any(x => x.Index == row.Selected)) choices.Add(new(row.Selected, Colors.Gray, "不可用"));
        var combo = ObjectTreeFilamentCombo($"DecalFilament_{row.ObjectIndex}_{row.DecalKey}", choices, choices.First(x => x.Index == row.Selected),
            !busy && !closing && decal is { IsSvg: false } && owner is { NeedsConfirmation: false } && !DecalBlockedInTool(row.DecalKey));
        combo.IsVisible = objectTreeLayout.Filament;
        combo.SelectionChanged += (_, _) =>
        {
            if (buildingObjectList || rebuildingSidebar || combo.SelectedItem is not FilamentChoice selected || selected.Index == row.Selected || decal is null || owner is null) return;
            SetDecalFilament(decal, owner, selected.Index);
        };
        AddAt(grid, combo, column: ObjectTreeColumnIndex(ObjectTreeColumn.Filament));
        grid.PointerPressed += (_, e) =>
        {
            if (IsPreviewMode || e.Source is Visual source && source.FindAncestorOfType<ComboBox>(true) is not null) return;
            if (!e.GetCurrentPoint(null).Properties.IsLeftButtonPressed) return;
            OpenDecalFromList(row.ObjectIndex, row.DecalKey!);
        };
        return grid;
    }

    /// <summary>Selects the decal's object and opens the text tool on it (an open tool generates first).</summary>
    private void OpenDecalFromList(int objectIndex, string key)
    {
        if (decalOpen && decalState?.Key != key && !CloseDecalToolFor(() => { PickInList(() => editor.SelectObjects([objectIndex])); OpenDecalTool(key); })) return;
        PickInList(() => editor.SelectObjects([objectIndex]));
        OpenDecalTool(key);
    }
}
