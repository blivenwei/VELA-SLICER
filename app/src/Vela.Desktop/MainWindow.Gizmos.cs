using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Application;
using Vela.Contracts;
namespace Vela.Desktop;

internal enum GizmoKind { None, Move, Rotate, Scale }

// The Move / Rotate / Scale tools as Bambu Studio (GLGizmoMove, GLGizmoRotate3D, GLGizmoScale3D with the input windows), with
// world-space drag handles implemented in SceneViewport.TransformGizmo. Rotate (absolute) is applied as a relative world rotation of
// the difference; a size beyond 9999.99 in either sign becomes 9999.99; do_rotate / do_scale drop onto the bed.
// SLICECORE_GIZMO_LEGACY=1 keeps the old panel until the new one is verified.
public sealed partial class MainWindow
{
    private const double MaximumSize = 9999.99;
    /// <summary>SLICECORE_GIZMO_LEGACY=1: the old panel (read once when the window is built).</summary>
    internal bool GizmoLegacy { get; } = Environment.GetEnvironmentVariable("SLICECORE_GIZMO_LEGACY") == "1";
    internal GizmoKind ActiveGizmo { get; private set; }
    internal Border GizmoPanel { get; private set; } = null!;
    private readonly Dictionary<GizmoKind, Button> gizmoButtons = [];
    private TextBlock gizmoTitle = null!, gizmoCoordinates = null!, gizmoWorldCaption = null!;
    private ComboBox gizmoCoordinateChoice = null!;
    private TransformCoordinateSystem gizmoCoordinateSystem;
    // The selection (and tool) the coordinate defaults were last applied for.
    private SceneSelection? gizmoCoordinateSelection;
    private GizmoKind gizmoCoordinateTool;
    private readonly TextBlock[] gizmoRowLabels = new TextBlock[2], gizmoUnits = new TextBlock[2];
    private readonly TextBox[][] gizmoBoxes = [new TextBox[3], new TextBox[3]];
    // What the panel last wrote into each field: a field whose text differs was typed by the user and not applied yet.
    private readonly string?[][] gizmoFilled = [new string?[3], new string?[3]];
    private readonly Button[] gizmoResets = new Button[2];
    private readonly TextBlock[] gizmoHeaderAxes = new TextBlock[3];
    private Grid gizmoSecondRow = null!;
    private CheckBox uniformScale = null!;
    private CheckBox oppositeScale = null!;
    private Button gizmoDone = null!;
    private Border gizmoScaleSeparator = null!, gizmoHelp = null!;
    private TextBlock gizmoDragFeedback = null!, gizmoPrecisionHint = null!;
    private bool gizmoLoading;
    private SelectionPose? gizmoPose;
    private IReadOnlyDictionary<(int Object, int Instance, int Volume), double[]>? rotationAtOpen;
    /// <summary>The absolute rotation last entered for one instance or part: shown in the absolute fields while the orientation is still
    /// exactly that one, instead of the canonical Euler angles of the same orientation (Y 180 reads back as X 180, Z 180), so a field
    /// typed next combines with what was entered, not with a different reading of it.</summary>
    private (Vela.Application.SelectionMode Mode, (int, int, int)[] Items, (double X, double Y, double Z) Degrees)? enteredAbsoluteRotation;

    private static readonly (string Name, string Icon, string Source, string? Context, Key Key)[] GizmoItems =
    [
        ("Move", "toolbar_move", "Move", null, Key.M), ("Rotate", "toolbar_rotate", "Rotate", null, Key.R), ("Scale", "toolbar_scale", "Scale", "Verb", Key.S)
    ];

    /// <summary>Bambu Studio's own wording for the panel (context "transform" in the supplements), else the app catalogue.</summary>
    internal static string GizmoText(string source)
    {
        var bambu = LocalText.Get(source, GizmoTextContext);
        return !ReferenceEquals(bambu, source) && bambu != source ? bambu : LocalText.Get(source);
    }
    internal const string GizmoTextContext = "transform";

    private Button CreateGizmoButton(GizmoKind kind)
    {
        var item = GizmoItems[(int)kind - 1];
        var button = Tool(item.Icon, item.Source, size: 32);
        button.Name = "Gizmo" + item.Name + "Button";
        button.Click += (_, _) => ToggleGizmo(kind);
        gizmoButtons[kind] = button;
        return button;
    }

    private string GizmoTooltip(GizmoKind kind)
    {
        var item = GizmoItems[(int)kind - 1];
        var name = LocalText.Get(item.Source, item.Context) + " [" + item.Key + "]";
        return GizmoActivatable(kind) ? name : name + ":\n" + LocalText.Get("Please select at least one object.");
    }

    private bool GizmoActivatable(GizmoKind kind) =>
        ModelEditAvailable() && !TransformSelectionLocked()
        && (!editor.Selection.IsEmpty || kind == GizmoKind.Move && viewport.WipeTowerSelected);

    private void RefreshGizmoAvailability()
    {
        foreach (var (kind, button) in gizmoButtons)
        {
            button.IsEnabled = GizmoActivatable(kind);
            ToolTip.SetTip(button, GizmoTooltip(kind));
            MarkGizmoButton(button, ActiveGizmo == kind);
        }
        // A gizmo that cannot work on the selection closes.
        if (ActiveGizmo != GizmoKind.None && !GizmoActivatable(ActiveGizmo) && !busy) CloseGizmo();
    }

    internal void ToggleGizmo(GizmoKind kind)
    {
        if (CutToolActive) CloseCutPanel();
        if (ActiveGizmo == kind) { CloseGizmo(); return; }
        if (!CloseOtherModelTools(ModelToolOwner.Gizmo, () => ToggleGizmo(kind))) return;
        if (!GizmoActivatable(kind)) return;
        ActiveGizmo = kind;
        gizmoCoordinateSelection = null;   // a tool that opens takes its default coordinates
        rotationAtOpen = kind == GizmoKind.Rotate && editor.SceneJson is { } scene ? ModelTransforms.Matrices(scene, editor.Selection) : null;
        GizmoPanel.IsVisible = true;
        RefreshGizmoAvailability();
        RefreshGizmoPanel();
        RefreshToolView();
    }

    // The rotation an object had when the tool opened, or when it joined the selection.
    private void RememberRotation(System.Text.Json.JsonElement scene, SceneSelection selection)
    {
        var known = rotationAtOpen is null ? new Dictionary<(int, int, int), double[]>() : new Dictionary<(int, int, int), double[]>(rotationAtOpen);
        foreach (var (key, matrix) in ModelTransforms.Matrices(scene, selection)) known.TryAdd(key, matrix);
        rotationAtOpen = known;
    }

    /// <summary>A single part always scales about its own origin (independent); anything else about the box centre (the legacy panel:
    /// the box centre).</summary>
    private (double X, double Y, double Z) GizmoScaleCentre(System.Text.Json.JsonElement scene, SelectionPose pose)
    {
        if (GizmoLegacy || ModelTransforms.SinglePart(editor.Selection) is not { } part) return pose.Center;
        var m = ModelTransforms.Multiply(ModelTransforms.InstanceMatrix(scene, part.Object, part.Instance), ModelTransforms.VolumeMatrix(scene, part.Object, part.Volume));
        return (m[3], m[7], m[11]);
    }

    private void CloseGizmo()
    {
        viewport.CancelTransformGizmo();
        viewport.ResetTransformKeys();   // no key up may come for a Ctrl pressed in the tool
        ActiveGizmo = GizmoKind.None;
        viewport.SetTransformGizmo(TransformGizmoMode.None, default, editor.Document.Snapshot().Revision);
        rotationAtOpen = null;
        if (GizmoPanel is not null) GizmoPanel.IsVisible = false;
        foreach (var button in gizmoButtons.Values) MarkGizmoButton(button, false);
        RefreshGizmoCursorTip();
        RefreshToolView();
    }

    private static void MarkGizmoButton(Button button, bool on)
    {
        if (on) button.Background = ShellStyles.AccentSoft; else button.ClearValue(Button.BackgroundProperty);
        Avalonia.Automation.AutomationProperties.SetItemStatus(button, on ? "selected" : "");
    }

    /// <summary>M / R / S in the Prepare view, not while a text box has the keyboard.</summary>
    private bool TryHandleGizmoKey(KeyEventArgs e)
    {
        if (e.Key is Key.LeftCtrl or Key.RightCtrl) viewport.TransformCtrlKey(true);
        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None && ActiveGizmo != GizmoKind.None)
        { CloseGizmo(); e.Handled = true; return true; }
        if (e.KeyModifiers != KeyModifiers.None || IsPreviewMode || PaintModeActive || e.Source is TextBox || DialogOwner.FocusManager?.GetFocusedElement() is TextBox) return false;
        var index = Array.FindIndex(GizmoItems, x => x.Key == e.Key);
        if (index < 0) return false;
        e.Handled = true;
        ToggleGizmo((GizmoKind)(index + 1));
        return true;
    }

    private ColumnDefinitions GizmoColumns()
    {
        if (GizmoLegacy) return new ColumnDefinitions("80,74,74,74,26,28");
        // Every cell takes the width ApplyGizmoMetrics gives it.
        return new ColumnDefinitions("Auto,Auto,Auto,Auto,Auto,Auto");
    }

    private Control CreateGizmoPanel()
    {
        var content = new StackPanel { Spacing = 6, MinWidth = GizmoLegacy ? 330 : 0 };
        Grid.SetIsSharedSizeScope(content, true);
        gizmoTitle = new TextBlock { Name = "GizmoTitle", FontWeight = FontWeight.SemiBold, FontSize = 13, IsVisible = GizmoLegacy };
        content.Children.Add(gizmoTitle);
        gizmoCoordinateChoice = new ComboBox { Name="GizmoCoordinateSystem", MinWidth=180, HorizontalAlignment=GizmoLegacy ? HorizontalAlignment.Stretch : HorizontalAlignment.Left };
        gizmoCoordinateChoice.SelectionChanged += (_,_) =>
        {
            if(gizmoLoading || busy || gizmoCoordinateChoice.SelectedItem is not ComboBoxItem {Tag:TransformCoordinateSystem coordinates})return;
            viewport.CancelTransformGizmo();gizmoCoordinateSystem=coordinates;RefreshGizmoPanel();
        };
        gizmoWorldCaption = new TextBlock { Name = "GizmoWorldCoordinates", VerticalAlignment = VerticalAlignment.Center, IsVisible = false };
        var header = new Grid { ColumnDefinitions = GizmoColumns() };
        // Bambu draws the coordinate combo in the X / Y / Z header row.
        if (GizmoLegacy) { content.Children.Add(gizmoCoordinateChoice); content.Children.Add(gizmoWorldCaption); }
        else { header.Children.Add(gizmoCoordinateChoice); header.Children.Add(gizmoWorldCaption); }
        gizmoCoordinates = new TextBlock { Name = "GizmoCoordinates", Foreground = ThemePalette.Brush("#6B6B6B"), VerticalAlignment = VerticalAlignment.Center, IsVisible = GizmoLegacy };
        header.Children.Add(gizmoCoordinates);
        // The app's axis colours (X red, Y green, Z blue).
        foreach (var (axis, colour, column) in new[] { ("X", "#E70000", 1), ("Y", "#00A000", 2), ("Z", "#0040E0", 3) })
        {
            // Regular weight (the legacy panel kept them bold).
            var label = new TextBlock { Name = "GizmoHeader" + axis, Text = axis, Foreground = Brush.Parse(colour), FontWeight = GizmoLegacy ? FontWeight.SemiBold : FontWeight.Normal,
                HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            gizmoHeaderAxes[column - 1] = label;
            AddAt(header, label, column: column);
        }
        content.Children.Add(header);
        content.Children.Add(GizmoRow(0));
        gizmoSecondRow = GizmoRow(1);
        content.Children.Add(gizmoSecondRow);
        // a separator above the uniform scale box
        gizmoScaleSeparator = new Border { Name = "GizmoScaleSeparator", Height = 1, Background = ShellStyles.Outline, Margin = new Thickness(0, 2), IsVisible = false };
        content.Children.Add(gizmoScaleSeparator);
        uniformScale = new CheckBox { Name = "GizmoUniformScale", IsChecked = true };
        content.Children.Add(uniformScale);
        // Until Ctrl single sided scaling exists the box stays.
        oppositeScale = new CheckBox { Name="GizmoOppositeScale", IsChecked=false };
        oppositeScale.IsCheckedChanged += (_,_) => {viewport.CancelTransformGizmo();viewport.TransformScaleOpposite=oppositeScale.IsChecked==true;};
        content.Children.Add(oppositeScale);
        gizmoDragFeedback = new TextBlock { Name = "GizmoDragFeedback", Foreground = ShellStyles.Accent,
            FontWeight = FontWeight.SemiBold, IsVisible = false, TextWrapping = TextWrapping.Wrap, MaxWidth = 330 };
        content.Children.Add(gizmoDragFeedback);
        gizmoPrecisionHint = new TextBlock { Name = "GizmoPrecisionHint", Foreground = ShellStyles.MutedInk,
            TextWrapping = TextWrapping.Wrap, MaxWidth = 330, FontSize = 11, IsVisible = GizmoLegacy };
        content.Children.Add(gizmoPrecisionHint);
        // The help icon at the bottom, its tooltip lists the mouse shortcuts (the keyboard icon, recoloured to the app's accent).
        gizmoHelp = new Border { Name = "GizmoHelp", Child = new ShellIcon("toolbar_tooltip", GizmoHelpWidth, null) { Height = GizmoHelpHeight },
            Background = Brushes.Transparent, Width = GizmoHelpWidth, Height = GizmoHelpHeight, HorizontalAlignment = HorizontalAlignment.Left, IsVisible = !GizmoLegacy };
        content.Children.Add(gizmoHelp);
        gizmoDone = new Button { Name = "GizmoDone", HorizontalAlignment = HorizontalAlignment.Right, Padding = new Thickness(14, 3), IsVisible = GizmoLegacy };
        gizmoDone.Click += (_, _) => CloseGizmo();
        content.Children.Add(gizmoDone);
        GizmoPanel = new Border { Name = "GizmoPanel", Child = content, Background = ShellStyles.Surface, CornerRadius = new CornerRadius(4), Padding = new Thickness(10),
            BorderBrush = ThemePalette.Brush("#DCDCDC"), BorderThickness = new Thickness(1), IsVisible = false,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(8, 58, 8, 8) };
        if (GizmoLegacy) return GizmoPanel;
        GizmoPanel.Margin = default;
        ApplyGizmoPanelStyle(content);
        return CreateGizmoLayer();
    }

    private Grid GizmoRow(int row)
    {
        var grid = new Grid { ColumnDefinitions = GizmoColumns() };
        gizmoRowLabels[row] = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextWrapping=GizmoLegacy ? TextWrapping.Wrap : TextWrapping.NoWrap,
            Margin = GizmoLegacy ? default : new Thickness(0, 0, 8, 0) };
        grid.Children.Add(gizmoRowLabels[row]);
        for (var axis = 0; axis < 3; axis++)
        {
            var box = new TextBox { Name = "GizmoField" + row + "XYZ"[axis], Margin = new Thickness(2, 0), HorizontalContentAlignment = HorizontalAlignment.Right };
            var (r, a) = (row, axis);
            box.LostFocus += (_, _) => CommitGizmoField(r, a);
            box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; CommitGizmoField(r, a); } };
            gizmoBoxes[row][axis] = box;
            AddAt(grid, box, column: axis + 1);
        }
        gizmoUnits[row] = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0) };
        AddAt(grid, gizmoUnits[row], column: 4);
        // Bambu's 16 px reset icons (toolbar_reset, toolbar_reset_zero for the absolute rotation).
        gizmoResets[row] = new Button { Name = "GizmoReset" + row, Content = ShellStyles.Icon(row == 0 ? "toolbar_reset" : "toolbar_reset_zero", 16), Padding = new Thickness(2) };
        gizmoResets[row].Classes.Add("tool");
        gizmoResets[row].Click += (_, _) => ResetGizmoRow(row);
        AddAt(grid, gizmoResets[row], column: 5);
        return grid;
    }

    private static TransformTool ToolOf(GizmoKind kind) => kind switch { GizmoKind.Rotate => TransformTool.Rotate, GizmoKind.Scale => TransformTool.Scale, _ => TransformTool.Move };

    /// <summary>Move and Rotate open in world coordinates and Move goes back to them when the selection changes; Scale takes world
    /// coordinates for several objects and part coordinates for one part, else keeps the current choice.</summary>
    private TransformCoordinateSystem DefaultGizmoCoordinates(IReadOnlyList<TransformCoordinateSystem> offered)
    {
        if (ActiveGizmo != GizmoKind.Scale) return TransformCoordinateSystem.World;
        if (ModelTransforms.SinglePart(editor.Selection) is not null && offered.Contains(TransformCoordinateSystem.Local)) return TransformCoordinateSystem.Local;
        return offered.Count == 1 ? TransformCoordinateSystem.World : gizmoCoordinateSystem;
    }

    internal void RefreshGizmoPanel()
    {
        if (GizmoPanel is null || ActiveGizmo == GizmoKind.None || closing) return;
        GizmoPanel.IsEnabled=!busy;
        var tower = viewport.WipeTowerSelected && editor.Selection.IsEmpty ? viewport.WipeTower : null;
        gizmoLoading = true;
        try
        {
            var coordinates = editor.SceneJson is {} selectedScene && !editor.Selection.IsEmpty
                ? (GizmoLegacy ? ModelTransforms.CoordinateSystems(selectedScene,editor.Selection) : ModelTransforms.CoordinateSystems(selectedScene,editor.Selection,ToolOf(ActiveGizmo)))
                : [TransformCoordinateSystem.World];
            if (!GizmoLegacy && (!SameSelection(gizmoCoordinateSelection, editor.Selection) || gizmoCoordinateTool != ActiveGizmo))
            {
                var wanted = DefaultGizmoCoordinates(coordinates);
                if (wanted != gizmoCoordinateSystem) viewport.CancelTransformGizmo();
                gizmoCoordinateSystem = wanted;
                gizmoCoordinateSelection = editor.Selection; gizmoCoordinateTool = ActiveGizmo;
            }
            if(!coordinates.Contains(gizmoCoordinateSystem)) {viewport.CancelTransformGizmo();gizmoCoordinateSystem=TransformCoordinateSystem.World;}
            var items=gizmoCoordinateChoice.Items.OfType<ComboBoxItem>().ToArray();
            var captions=coordinates.Select(x=>CoordinateCaption(x)).ToArray();
            // ComboBox caches its SelectionBoxItem. Replacing only Content leaves the displayed caption in the old
            // language; replace the items only when the available modes or translated captions actually change.
            if(!items.Select(x=>(TransformCoordinateSystem)x.Tag!).SequenceEqual(coordinates) || !items.Select(x=>x.Content as string).SequenceEqual(captions))
                gizmoCoordinateChoice.ItemsSource=coordinates.Select((x,i)=>new ComboBoxItem{Tag=x,Content=captions[i]}).ToArray();
            gizmoCoordinateChoice.SelectedIndex=Array.IndexOf(coordinates.ToArray(),gizmoCoordinateSystem);
            gizmoCoordinateChoice.IsEnabled=!busy && coordinates.Count>1;
            var rotateCaption = !GizmoLegacy && ActiveGizmo == GizmoKind.Rotate;
            gizmoCoordinateChoice.IsVisible = !rotateCaption;
            gizmoWorldCaption.IsVisible = rotateCaption;
            gizmoWorldCaption.Text = CoordinateCaption(TransformCoordinateSystem.World);
            try {gizmoPose=ShownSceneJson is {} scene && !editor.Selection.IsEmpty?SelectionPose.Of(scene,ShownMeshes,editor.Selection,gizmoCoordinateSystem):null;}
            catch(Exception ex) when(ex is InvalidOperationException or InvalidDataException) {gizmoPose=null;ReportEditFailure("transform",ErrorCode.InvalidArgument,ex.Message);}
            RefreshGizmoWorldCenter();
            // The window name: shown in the legacy panel only, Bambu's window has no title bar.
            gizmoTitle.Text = gizmoPose?.Kind switch { "instance" => LocalText.Get("Object operations"), "part" => LocalText.Get("Volume operations"), "group" => LocalText.Get("Group operations"), _ => "" };
            gizmoCoordinates.Text = LocalText.Get(gizmoCoordinateSystem switch{TransformCoordinateSystem.Object=>"Object",TransformCoordinateSystem.Local=>"Part",_=>"World"});
            gizmoDone.Content = LocalText.Get("Done");
            uniformScale.Content = GizmoLegacy ? LocalText.Get("Uniform scale") : GizmoText("uniform scale");
            oppositeScale.Content = LocalText.Get("Fix opposite side while dragging");
            ToolTip.SetTip(oppositeScale,LocalText.Get("Axis handles keep the opposite face fixed. Numeric entries scale about the centre."));
            var scale = ActiveGizmo == GizmoKind.Scale;
            gizmoSecondRow.IsVisible = ActiveGizmo != GizmoKind.Move;
            uniformScale.IsVisible = scale;
            oppositeScale.IsVisible = scale && GizmoLegacy;   // Ctrl instead
            gizmoScaleSeparator.IsVisible = scale && !GizmoLegacy;
            // The resets show when there is something to reset (their space stays reserved).
            gizmoResets[0].IsVisible = ActiveGizmo == GizmoKind.Rotate ? RotatedSinceOpen() : scale && gizmoPose is { } p && !Hundred(p.ScalePercent);
            gizmoResets[1].IsVisible = ActiveGizmo == GizmoKind.Rotate && gizmoPose is { } r && (r.Rotation.X != 0 || r.Rotation.Y != 0 || r.Rotation.Z != 0);
            // Bambu's scale reset has no tooltip.
            ToolTip.SetTip(gizmoResets[0], ActiveGizmo == GizmoKind.Rotate ? GizmoText("Reset current rotation to the value when open the rotation tool.")
                : GizmoLegacy ? LocalText.Get("Reset scale") : null);
            ToolTip.SetTip(gizmoResets[1], GizmoText("Reset current rotation to real zeros."));
            (string, string, (double, double, double)) first, second;
            switch (ActiveGizmo)
            {
                case GizmoKind.Move:
                    var position = tower is not null ? (tower.X + tower.Width / 2 + viewport.WipeTowerOffset.X, tower.Y + tower.Depth / 2 + viewport.WipeTowerOffset.Y, tower.Height / 2) : gizmoPose?.Position ?? default;
                    string moveCaption;
                    if (GizmoLegacy)
                    {
                        var relative=gizmoCoordinateSystem==TransformCoordinateSystem.Local || gizmoCoordinateSystem==TransformCoordinateSystem.Object && gizmoPose?.Kind=="instance";
                        moveCaption = LocalText.Get(relative?"Relative":"Position");
                    }
                    // One object in object coordinates moves relatively; anything else names its position.
                    else moveCaption = GizmoText(gizmoCoordinateSystem == TransformCoordinateSystem.Object && gizmoPose?.Kind == "instance" ? "Translate(Relative)" : "Position");
                    first = (moveCaption, LocalText.Get("mm"), position); second = default;
                    break;
                case GizmoKind.Rotate:
                    first = (GizmoLegacy ? LocalText.Get("Relative") : GizmoText("Rotate (relative)"), "°", (0, 0, 0));
                    second = (GizmoLegacy ? LocalText.Get("Absolute") : GizmoText("Rotate (absolute)"), "°",
                        gizmoPose is { } rotated && ShownSceneJson is { } rotatedScene ? ShownAbsoluteRotation(rotatedScene, rotated) : default);
                    break;
                default:
                    first = (GizmoLegacy ? LocalText.Get("Scale", "Noun") : GizmoText("Scale"), "%", gizmoPose?.ScalePercent ?? (100, 100, 100));
                    second = (GizmoLegacy ? LocalText.Get("Size") : GizmoText("Size"), LocalText.Get("mm"), gizmoPose?.Size ?? default);
                    break;
            }
            Fill(0, first); if (ActiveGizmo != GizmoKind.Move) Fill(1, second);
            // The tower: X / Y only. The legacy panel has no absolute rotation for a group; Bambu shows 0 there and applies the difference.
            gizmoBoxes[0][2].IsEnabled = tower is null;
            foreach (var box in gizmoBoxes[1]) box.IsEnabled = !(GizmoLegacy && ActiveGizmo == GizmoKind.Rotate && gizmoPose?.Kind == "group");
            if (!GizmoLegacy) { ToolTip.SetTip(gizmoHelp, GizmoHelpTip()); ApplyGizmoMetrics(); }
        }
        finally { gizmoLoading = false; }
        RefreshTransformHandles();
        PositionGizmoPanel();
        RefreshGizmoCursorTip();
        void Fill(int row, (string Label, string Unit, (double X, double Y, double Z) Values) data)
        {
            gizmoRowLabels[row].Text = data.Label; gizmoUnits[row].Text = data.Unit;
            double[] values = [data.Values.X, data.Values.Y, data.Values.Z];
            for (var a = 0; a < 3; a++) gizmoBoxes[row][a].Text = gizmoFilled[row][a] = values[a].ToString("0.00", CultureInfo.InvariantCulture);
        }
    }

    private static bool SameSelection(SceneSelection? a, SceneSelection b) =>
        a is not null && a.Mode == b.Mode && a.Items.SequenceEqual(b.Items);

    private string CoordinateCaption(TransformCoordinateSystem coordinates)
    {
        var source = coordinates switch { TransformCoordinateSystem.Object => "Object coordinates", TransformCoordinateSystem.Local => "Part coordinates", _ => "World coordinates" };
        return GizmoLegacy ? LocalText.Get(source) : GizmoText(source);
    }

    internal IReadOnlyList<(string Caption, string Text)> GizmoHelpLines()
    {
        var mouse = GizmoText("Left mouse button");
        var lines = new List<(string, string)> { ("Alt+" + mouse, GizmoText("Part selection")) };
        if (ActiveGizmo == GizmoKind.Rotate) return lines;
        lines.Add(("Shift+" + mouse, GizmoText("Fixed step drag")));
        if (ActiveGizmo == GizmoKind.Scale) lines.Add(("Ctrl+" + mouse, GizmoText("Single sided scaling")));
        if (ActiveGizmo == GizmoKind.Move && gizmoCoordinateSystem == TransformCoordinateSystem.World)
        {
            lines.Add((GizmoText("Keep holding down Ctrl") + "+" + mouse, GizmoText("Select multiple objects")));
            lines.Add((GizmoText("Keep holding down Alt") + "+" + mouse, GizmoText("Select multiple parts")));
        }
        return lines;
    }

    private Grid GizmoHelpTip()
    {
        var lines = GizmoHelpLines();
        var tips = new Grid { Name = "GizmoHelpLines", ColumnDefinitions = new ColumnDefinitions("Auto,Auto") };
        for (var i = 0; i < lines.Count; i++)
        {
            tips.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            AddAt(tips, new TextBlock { Text = lines[i].Caption + ": ", Foreground = ShellStyles.Accent, Margin = new Thickness(0, 1, 8, 1) }, row: i);
            AddAt(tips, new TextBlock { Text = lines[i].Text, Margin = new Thickness(0, 1) }, row: i, column: 1);
        }
        return tips;
    }

    private bool RotatedSinceOpen()
    {
        if (rotationAtOpen is null || editor.SceneJson is not { } scene || editor.Selection.IsEmpty) return false;
        foreach (var (key, matrix) in ModelTransforms.Matrices(scene, editor.Selection))
        {
            if (!rotationAtOpen.TryGetValue(key, out var initial)) continue;
            var (ia, ib, ic) = ModelTransforms.EulerOf(initial); var (ca, cb, cc) = ModelTransforms.EulerOf(matrix);
            if (Math.Abs(ia - ca) > 1e-6 || Math.Abs(ib - cb) > 1e-6 || Math.Abs(ic - cc) > 1e-6) return true;
        }
        return false;
    }
    private static (int, int, int)[] SelectionKeys(SceneSelection selection) =>
        selection.Items.Select(x => (x.ObjectIndex, x.InstanceIndex, x.VolumeIndex)).ToArray();

    /// <summary>What the absolute rotation fields show: the angles last entered for this instance / part while its orientation is still
    /// exactly theirs, else the canonical Euler angles (Bambu's get_rotation_by_quaternion reading).</summary>
    private (double X, double Y, double Z) ShownAbsoluteRotation(System.Text.Json.JsonElement scene, SelectionPose pose)
    {
        if (enteredAbsoluteRotation is not { } entered || pose.Kind is not ("instance" or "part") || entered.Mode != editor.Selection.Mode
            || !entered.Items.SequenceEqual(SelectionKeys(editor.Selection))) return pose.Rotation;
        try
        {
            var matrix = ModelTransforms.SingleInstance(scene, editor.Selection) is { } one ? ModelTransforms.InstanceMatrix(scene, one.Object, one.Instance)
                : ModelTransforms.SinglePart(editor.Selection) is { } part ? ModelTransforms.VolumeMatrix(scene, part.Object, part.Volume) : null;
            if (matrix is null) return pose.Rotation;
            var (cx, cy, cz) = ModelTransforms.EulerOf(matrix);
            const double toRadians = Math.PI / 180;
            var now = ModelTransforms.Rotation(cx, cy, cz);
            var wanted = ModelTransforms.Rotation(entered.Degrees.X * toRadians, entered.Degrees.Y * toRadians, entered.Degrees.Z * toRadians);
            for (var i = 0; i < 12; i++) if (Math.Abs(now[i] - wanted[i]) > 1e-6) return pose.Rotation;
            return entered.Degrees;
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException) { return pose.Rotation; }
    }

    private static bool Hundred((double X, double Y, double Z) p) => Math.Abs(p.X - 100) < 0.005 && Math.Abs(p.Y - 100) < 0.005 && Math.Abs(p.Z - 100) < 0.005;

    private void CommitGizmoField(int row, int axis)
    {
        if (gizmoLoading || ActiveGizmo == GizmoKind.None || busy) return;
        var box = gizmoBoxes[row][axis];
        if (!double.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value)) { RefreshGizmoPanel(); return; }
        var tower = viewport.WipeTowerSelected && editor.Selection.IsEmpty ? viewport.WipeTower : null;
        if (ActiveGizmo == GizmoKind.Move && tower is not null)
        {
            // Where the tower is drawn (a drop still being applied included), as the panel shows it.
            double x = tower.X + viewport.WipeTowerOffset.X, y = tower.Y + viewport.WipeTowerOffset.Y;
            double[] centre = [x + tower.Width / 2, y + tower.Depth / 2];
            if (axis > 1 || Math.Abs(value - centre[axis]) < 0.005) { RefreshGizmoPanel(); return; }
            value = Math.Clamp(value, -MaximumSize, MaximumSize);
            // As a drag that ends there: drawn at once, applied in the background (MainWindow.ModelEdit.cs).
            viewport.DropWipeTower(x + (axis == 0 ? value - centre[0] : 0), y + (axis == 1 ? value - centre[1] : 0));
            return;
        }
        if (ShownSceneJson is not { } scene || gizmoPose is not { } pose) { RefreshGizmoPanel(); return; }
        IReadOnlyList<TransformEdit>? edits = null; var drop = TransformDrop.Rotate;
        double Get((double X, double Y, double Z) v) => axis switch { 0 => v.X, 1 => v.Y, _ => v.Z };
        switch (ActiveGizmo, row)
        {
            case (GizmoKind.Move, 0):
            {
                value = Math.Clamp(value, -MaximumSize, MaximumSize);
                var delta = value - Get(pose.Position);
                if (Math.Abs(delta) < 0.005) break;
                edits = ModelTransforms.Translate(scene, editor.Selection, axis == 0 ? delta : 0, axis == 1 ? delta : 0, axis == 2 ? delta : 0,gizmoCoordinateSystem);
                // selection.translate keeps the top above the bed.
                if (!GizmoLegacy) edits = TransformGizmoGeometry.KeepAboveBed(scene, ShownMeshes, edits);
                drop = TransformDrop.Move;
                break;
            }
            case (GizmoKind.Rotate, 1) when gizmoCoordinateSystem == TransformCoordinateSystem.World && pose.Kind is "instance" or "part":
            {
                // One instance or part: the rotation becomes exactly the angles the fields show with this one changed (the other two as
                // shown, not a turn about the world axis by the difference, which leaves a different orientation once another angle is set).
                var shown = ShownAbsoluteRotation(scene, pose);
                if (Math.Abs(value - Get(shown)) < 0.0005) break;
                var degrees = (axis == 0 ? value : shown.X, axis == 1 ? value : shown.Y, axis == 2 ? value : shown.Z);
                const double toRadians = Math.PI / 180;
                edits = ModelTransforms.SetRotation(scene, editor.Selection, GizmoRotationPivot(scene, pose),
                    (degrees.Item1 * toRadians, degrees.Item2 * toRadians, degrees.Item3 * toRadians), singleAboutOrigin: GizmoLegacy);
                if (edits is { Count: > 0 }) enteredAbsoluteRotation = (editor.Selection.Mode, SelectionKeys(editor.Selection), degrees);
                break;
            }
            case (GizmoKind.Rotate, _):
            {
                var degrees = row == 0 ? value : value - Get(pose.Rotation);
                if (Math.Abs(degrees) < 0.0005) break;
                var radians = degrees * Math.PI / 180;
                edits = ModelTransforms.Rotate(scene, editor.Selection, GizmoRotationPivot(scene,pose), axis == 0 ? radians : 0, axis == 1 ? radians : 0, axis == 2 ? radians : 0,gizmoCoordinateSystem, singleAboutOrigin: GizmoLegacy);
                break;
            }
            case (GizmoKind.Scale, 0):
                edits = ScaleEdits(scene, pose, axis, value);
                break;
            case (GizmoKind.Scale, 1):
            {
                // A size beyond the cap in either sign becomes the cap, then only sizes above 0 apply. The legacy panel refused every
                // value up to 0 first.
                if (!GizmoLegacy && Math.Abs(value) > MaximumSize) value = MaximumSize;
                if (value <= 0) break;
                value = Math.Min(value, MaximumSize);
                // The size over the unscaled size is the new ratio.
                var unscaled = Get(pose.UnscaledSize);
                if (unscaled > 0) edits = ScaleEdits(scene, pose, axis, value / unscaled * 100);
                break;
            }
        }
        if (edits is null || edits.Count == 0) { RefreshGizmoPanel(); return; }
        var unchanged = editor.Document.Snapshot();
        ModelEditOperation = RunTransformAsync(edits, drop);
        // Nothing moved after all (a lift the bed drop takes straight back): the field shows the real value again instead of keeping
        // the typed one, which would otherwise look like a value typed and not applied.
        var now = editor.Document.Snapshot();
        if (ReferenceEquals(unchanged.Transforms, now.Transforms) && unchanged.Revision == now.Revision) RefreshGizmoPanel();
        if (ActiveGizmo == GizmoKind.Scale) ShowObjectInfo();
    }

    // Values > 0; with uniform scale the edited ratio for every axis; capped so the scaled size stays within MAX_NUM; applied as
    // world factors new / current about the box centre.
    private IReadOnlyList<TransformEdit>? ScaleEdits(System.Text.Json.JsonElement scene, SelectionPose pose, int axis, double percent)
    {
        if (percent <= 0) return null;
        double[] current = [pose.ScalePercent.X, pose.ScalePercent.Y, pose.ScalePercent.Z];
        double[] unscaled = [pose.UnscaledSize.X, pose.UnscaledSize.Y, pose.UnscaledSize.Z];
        var target = (double[])current.Clone();
        // One part scales relatively (new / current of the edited axis, the same factor on every axis with uniform scale); one object and
        // a group set the edited percentage on every axis (relative to 100 %).
        if (uniformScale.IsChecked != true) target[axis] = percent;
        else if (pose.Kind == "part" && !GizmoLegacy && current[axis] > 0) { var factor = percent / current[axis]; target = [current[0] * factor, current[1] * factor, current[2] * factor]; }
        else target = [percent, percent, percent];
        for (var a = 0; a < 3; a++) if (unscaled[a] > 0) target[a] = Math.Min(target[a], MaximumSize / unscaled[a] * 100);
        if (Enumerable.Range(0, 3).All(a => Math.Abs(target[a] - current[a]) < 0.005)) return null;
        return ModelTransforms.Scale(scene, editor.Selection, GizmoScaleCentre(scene, pose), target[0] / current[0], target[1] / current[1], target[2] / current[2],gizmoCoordinateSystem);
    }

    private void ResetGizmoRow(int row)
    {
        if (ActiveGizmo == GizmoKind.None || busy || ShownSceneJson is not { } scene || gizmoPose is not { } pose) return;
        IReadOnlyList<TransformEdit>? edits = ActiveGizmo switch
        {
            GizmoKind.Rotate => ModelTransforms.ResetRotation(scene, editor.Selection, row == 0 ? rotationAtOpen : null),
            GizmoKind.Scale when row == 0 => ModelTransforms.Scale(scene, editor.Selection, GizmoScaleCentre(scene, pose), 100 / pose.ScalePercent.X, 100 / pose.ScalePercent.Y, 100 / pose.ScalePercent.Z,gizmoCoordinateSystem),
            _ => null
        };
        if (edits is { Count: > 0 }) { ModelEditOperation = RunTransformAsync(edits, TransformDrop.Rotate); if (ActiveGizmo == GizmoKind.Scale) ShowObjectInfo(); }
    }
}
