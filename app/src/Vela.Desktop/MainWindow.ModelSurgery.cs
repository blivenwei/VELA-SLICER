using System.Globalization;
using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Vela.Application;
using Vela.Contracts;
using Vela.Rendering;

namespace Vela.Desktop;

// The cut tool panel (Bambu GLGizmoAdvancedCut layout): Mode, Rotation, Movement, Height, "After cut" with a row per half, Cut to
// parts, Perform cut and Reset. In 3D the plane with its grabber and the rotate rings in the plane's frame; the object in cyan
// above the plane, magenta below. Wording is Bambu's (context "cut-gizmo"). The Dovetail mode's rows, preview and validity rule
// are in MainWindow.CutDovetail.cs.
public sealed partial class MainWindow
{
    internal const string CutTextContext = "cut-gizmo";
    private static readonly IBrush CutUpperBrush = Brushes.Cyan, CutLowerBrush = Brushes.Magenta;
    private static readonly IBrush CutSeparator = ThemePalette.Brush("#CCCCCC", "#4A4A4A");

    private Button? mirrorButton, cutButton, applyCutButton, resetCutButton, cutConnectorsButton;
    private Border? cutPanel;
    private Control? cutSceneHost;
    private ComboBox? cutModeChoice;
    private readonly TextBox[] cutRotationBoxes = new TextBox[3];
    private TextBox? cutMovementBox, cutHeightBox;
    private TextBlock? cutAfterLabel, cutValidation;
    private PlaneRows? cutRows;
    private CheckBox? keepCutUpper, keepCutLower, cutToPartsBox;
    private readonly CheckBox[] cutKeepOrientation = new CheckBox[2], cutPlaceOnCut = new CheckBox[2], cutFlip = new CheckBox[2];
    private readonly TextBlock[] cutHalfLabels = new TextBlock[2];
    private CutPlaneState? cutPlane;
    private readonly bool[] cutPlace = [true, false], cutFlipHalf = [false, false];
    private bool cutToParts;
    private double cutMovement;
    private (double X, double Y, double Z)? cutDragFrom;
    private double[]? cutRotationPreview;
    /// <summary>The last ring drag's angle (degrees), kept after the drag; the tip of a hovered ring shows it.</summary>
    private double cutRingDegrees;
    private SceneSelection? cutSelection;
    private long cutRevision;
    private bool cutSync;
    private bool CutPanelActive => cutPanel?.IsVisible == true;
    /// <summary>The cut panel or the local stretch panel is open: the other tools, slicing and the menus wait for it.</summary>
    private bool CutToolActive => CutPanelActive || StretchToolActive;
    private bool CutHandleActive => CutPanelActive && cutPlane is not null;
    internal Func<CutRequest, Task<KernelResult>>? ModelCutter { get; set; }
    internal CutPlaneState? CutPlaneShown => cutPlane;

    internal static string CutText(string source)
    {
        var bambu = LocalText.Get(source, CutTextContext);
        return !ReferenceEquals(bambu, source) && bambu != source ? bambu : LocalText.Get(source);
    }

    private Button CreateMirrorButton()
    {
        var button = mirrorButton = Tool("design_mirror", "Mirror", size: 32);
        button.Name = "MirrorModelButton";
        var choices = new StackPanel { Spacing = 6, Margin = new Thickness(12), MinWidth = 230 };
        var popup = new Flyout { Content = choices };
        choices.Children.Add(localized.Bind(new TextBlock { TextWrapping = TextWrapping.Wrap }, "Mirror the selection on a world axis", LocalizedTarget.Text));
        for (var axis = 0; axis < 3; axis++)
        {
            var selectedAxis = axis;
            var action = new Button { Content = "XYZ"[axis] + "", HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 36,
                Name = "MirrorAxis" + "XYZ"[axis] };
            action.Click += (_, _) => { popup.Hide(); ModelEditOperation = MirrorModelAsync(selectedAxis); };
            choices.Children.Add(action);
        }
        button.Flyout = popup;
        return button;
    }

    private Button CreateCutButton()
    {
        var button = cutButton = Tool("design_cut", "Cut model", size: 32);
        button.Name = "CutModelButton";
        button.Click += (_, _) => ToggleCutPanel();
        return button;
    }

    private void ToggleCutPanel()
    {
        if (CutPanelActive) { CloseCutPanel(); UpdateAvailability(); }
        else OpenCutPanel();
    }

    private string? SurgerySelectionReason(bool cut)
    {
        if (busy || closing) return LocalText.Get("Wait for the current operation to finish.");
        if (IsPreviewMode || PaintModeActive) return LocalText.Get("Return to Prepare and finish the active tool first.");
        var selected = editor.Selection;
        if (selected.IsEmpty) return LocalText.Get("Please select at least one object.");
        if (!cut && editor.Document.Snapshot().ProjectAuthority is not null &&
            (selected.Mode != Vela.Application.SelectionMode.Instance || selected.Items.Length != 1))
            return LocalText.Get("Mirroring a complete project requires one complete instance.");
        if (!cut) return null;
        if (selected.Items.Length != 1 || selected.Items[0].VolumeIndex >= 0)
            return LocalText.Get("Select one whole object to cut.");
        var item = selected.Items[0];
        var instances = editor.Meshes.Where(m => m.ObjectIndex == item.ObjectIndex).Select(m => m.InstanceIndex).Distinct().ToArray();
        if (instances.Length != 1) return LocalText.Get("Cutting shared instances is not available. Use an object with one instance.");
        return viewport.SelectionBounds is { } bounds && bounds.Maximum.Z > bounds.Minimum.Z + .001f
            ? null : LocalText.Get("The selected object has no cuttable height.");
    }

    // ---- panel ----

    private static TextBlock PlaneCaption() => new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };

    private static TextBox PlaneBox(string name)
    {
        var box = new TextBox { Name = name, MinHeight = 0, Height = GizmoFrameHeight + 4, MinWidth = 64, Padding = new Thickness(4, 0),
            VerticalContentAlignment = VerticalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Left, Margin = new Thickness(2, 0) };
        box.SetValue(TemplatedControl.FontSizeProperty, GizmoFontSize);
        return box;
    }

    /// <summary>The plane rows of a plane tool's panel (Bambu GLGizmoAdvancedCut): an X / Y / Z header, Rotation with three boxes,
    /// Movement and Height. Each box commits on Enter, when it loses focus, and at once when set from outside
    /// (<paramref name="setFromOutside"/>). Shared by the cut and the local stretch tools; their labels take the cut's texts.</summary>
    private sealed record PlaneRows(Grid Grid, TextBox[] Rotation, TextBox Movement, TextBox Height, TextBlock RotationLabel, TextBlock MovementLabel, TextBlock HeightLabel)
    {
        public void ShowTexts()
        {
            RotationLabel.Text = CutText("Rotation"); MovementLabel.Text = CutText("Movement"); HeightLabel.Text = CutText("Height");
        }
    }

    private PlaneRows CreatePlaneRows(string rotationName, string movementName, string heightName, Action commitRotation, Action commitMovement,
        Action commitHeight, Func<TextBox, bool> setFromOutside)
    {
        void Commits(TextBox box, Action commit)
        {
            box.LostFocus += (_, _) => commit();
            box.TextChanged += (_, _) => { if (setFromOutside(box)) commit(); };   // set from outside (automation): taken at once
            box.AddHandler(KeyDownEvent, (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; commit(); } }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        }
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto,Auto"), RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto") };
        foreach (var (axis, colour, column) in new[] { ("X", "#E70000", 1), ("Y", "#00A000", 2), ("Z", "#0040E0", 3) })
            AddAt(grid, new TextBlock { Text = axis, Foreground = Brush.Parse(colour), HorizontalAlignment = HorizontalAlignment.Center }, column: column);
        var rotationLabel = PlaneCaption(); AddAt(grid, rotationLabel, row: 1);
        var rotation = new TextBox[3];
        for (var axis = 0; axis < 3; axis++)
        {
            var box = rotation[axis] = PlaneBox(rotationName + "XYZ"[axis]);
            Commits(box, commitRotation);
            AddAt(grid, box, row: 1, column: axis + 1);
        }
        var movementLabel = PlaneCaption(); AddAt(grid, movementLabel, row: 2);
        var movement = PlaneBox(movementName);
        Commits(movement, commitMovement);
        AddAt(grid, movement, row: 2, column: 1); Grid.SetColumnSpan(movement, 3);
        var heightLabel = PlaneCaption(); AddAt(grid, heightLabel, row: 3);
        var height = PlaneBox(heightName);
        Commits(height, commitHeight);
        AddAt(grid, height, row: 3, column: 1); Grid.SetColumnSpan(height, 3);
        foreach (var control in grid.Children.Where(c => Grid.GetRow(c) > 0)) control.Margin = new Thickness(control.Margin.Left, GizmoRowSpacing / 2, control.Margin.Right, GizmoRowSpacing / 2);
        return new(grid, rotation, movement, height, rotationLabel, movementLabel, heightLabel);
    }

    private Control CreateCutPanel()
    {
        var body = new StackPanel { Spacing = GizmoRowSpacing, MinWidth = 300 };
        Border Separator() => new() { Height = 1, Background = CutSeparator, Margin = new Thickness(0, 2) };
        TextBlock Caption() => PlaneCaption();
        CheckBox Check(string name)
        {
            var box = new CheckBox { Name = name, MinHeight = 0, Height = GizmoFrameHeight + 4, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
            box.SetValue(TemplatedControl.FontSizeProperty, GizmoFontSize);
            return box;
        }

        cutModeChoice = new ComboBox { Name = "CutModeChoice", MinHeight = 0, Height = GizmoFrameHeight + 4, MinWidth = 160, SelectedIndex = 0, Padding = new Thickness(6, 0),
            VerticalContentAlignment = VerticalAlignment.Center };
        cutModeChoice.SetValue(TemplatedControl.FontSizeProperty, GizmoFontSize);
        cutModeChoice.SelectionChanged += (_, _) => { if (!cutSync && cutModeChoice.SelectedIndex >= 0) ChooseCutMode(cutModeChoice.SelectedIndex == 1); };
        var modeLabel = Caption();
        var modeRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        AddAt(modeRow, modeLabel); AddAt(modeRow, cutModeChoice, column: 1);
        modeLabel.Tag = "Mode";
        body.Children.Add(modeRow);
        body.Children.Add(Separator());

        var rows = cutRows = CreatePlaneRows("CutRotation", "CutMovement", "CutHeightInput", CommitCutRotation, CommitCutMovement, CommitCutHeight, CutBoxSetFromOutside);
        for (var axis = 0; axis < 3; axis++) cutRotationBoxes[axis] = rows.Rotation[axis];
        cutMovementBox = rows.Movement; cutHeightBox = rows.Height;
        body.Children.Add(rows.Grid);
        body.Children.Add(Separator());

        // Add connectors: the button keeps its place, greyed (connectors are not implemented). In Dovetail mode the groove rows take
        // its place (Bambu render_cut_plane_input_window 3005-3030).
        cutConnectorsButton = new Button { Name = "CutAddConnectors", IsEnabled = false, Padding = new Thickness(8, 2), MinHeight = 0, HorizontalAlignment = HorizontalAlignment.Left };
        cutConnectorsButton.SetValue(TemplatedControl.FontSizeProperty, GizmoFontSize);
        ToolTip.SetShowOnDisabled(cutConnectorsButton, true);
        body.Children.Add(cutConnectorsButton);
        body.Children.Add(CreateCutGrooveBlock());
        body.Children.Add(Separator());

        cutAfterLabel = new TextBlock();
        body.Children.Add(cutAfterLabel);
        keepCutUpper = Check("KeepCutUpper"); keepCutLower = Check("KeepCutLower");
        for (var half = 0; half < 2; half++)
        {
            var h = half;
            var keep = half == 0 ? keepCutUpper : keepCutLower;
            keep.IsChecked = true;
            keep.IsCheckedChanged += (_, _) => { if (!cutSync) RefreshCutPanel(); };
            cutHalfLabels[half] = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
            keep.Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children =
            {
                cutHalfLabels[half],
                new Border { Width = 10, Height = 10, CornerRadius = new CornerRadius(5), VerticalAlignment = VerticalAlignment.Center,
                    Background = half == 0 ? CutUpperBrush : CutLowerBrush },
            } };
            cutKeepOrientation[half] = Check(half == 0 ? "CutKeepOrientationA" : "CutKeepOrientationB");
            cutPlaceOnCut[half] = Check(half == 0 ? "CutPlaceOnCutA" : "CutPlaceOnCutB");
            cutFlip[half] = Check(half == 0 ? "CutFlipA" : "CutFlipB");
            // keep orientation clears both; place on cut and flip exclude each other
            cutKeepOrientation[half].IsCheckedChanged += (_, _) => { if (cutSync) return; cutPlace[h] = false; cutFlipHalf[h] = false; RefreshCutPanel(); };
            cutPlaceOnCut[half].IsCheckedChanged += (_, _) => { if (cutSync) return; cutPlace[h] = cutPlaceOnCut[h].IsChecked == true; if (cutPlace[h]) cutFlipHalf[h] = false; RefreshCutPanel(); };
            cutFlip[half].IsCheckedChanged += (_, _) => { if (cutSync) return; cutFlipHalf[h] = cutFlip[h].IsChecked == true; if (cutFlipHalf[h]) cutPlace[h] = false; RefreshCutPanel(); };
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("90,Auto,Auto,Auto") };
            AddAt(row, keep); AddAt(row, cutKeepOrientation[half], column: 1); AddAt(row, cutPlaceOnCut[half], column: 2); AddAt(row, cutFlip[half], column: 3);
            body.Children.Add(row);
        }
        cutToPartsBox = Check("CutToParts");
        cutToPartsBox.IsCheckedChanged += (_, _) => { if (cutSync) return; cutToParts = cutToPartsBox.IsChecked == true; RefreshCutPanel(); };
        body.Children.Add(cutToPartsBox);
        cutValidation = new TextBlock { Foreground = ShellStyles.ErrorText, TextWrapping = TextWrapping.Wrap, Name = "CutValidation", MaxWidth = 360 };
        body.Children.Add(cutValidation);
        body.Children.Add(Separator());

        applyCutButton = new Button { Name = "ApplyModelCut", MinWidth = 50, Padding = new Thickness(8, 3), CornerRadius = new CornerRadius(6),
            Foreground = Brushes.White, Background = ShellStyles.Accent, BorderThickness = new Thickness(0) };
        applyCutButton.Click += (_, _) => ModelEditOperation = ApplyModelCutAsync();
        resetCutButton = new Button { Name = "ResetModelCut", MinWidth = 50, Padding = new Thickness(8, 3), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1) };
        resetCutButton.Click += (_, _) => ResetCut();
        body.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Left, Children = { applyCutButton, resetCutButton } });

        var panel = cutPanel = new Border { Name = "ModelCutPanel", Child = body, IsVisible = false, ClipToBounds = true,
            Background = ShellStyles.Surface, CornerRadius = new CornerRadius(3), Padding = GizmoWindowPadding,
            BorderBrush = ThemePalette.Brush("#DCDCDC"), BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        TextElement.SetFontSize(panel, GizmoFontSize);
        TextElement.SetForeground(panel, ShellStyles.Ink);
        panel.AttachedToVisualTree += (_, _) =>
        {
            cutSceneHost = panel.GetVisualParent() as Control;
            if (cutSceneHost is not null) cutSceneHost.LayoutUpdated += OnCutSceneLayout;
        };
        panel.DetachedFromVisualTree += (_, _) =>
        {
            if (cutSceneHost is not null) cutSceneHost.LayoutUpdated -= OnCutSceneLayout;
            cutSceneHost = null;
        };
        panel.PropertyChanged += (_, e) => { if (e.Property == Visual.IsVisibleProperty && panel.IsVisible) PositionCutPanel(); };
        viewport.CutPlaneDragged += OnCutPlaneDragged;
        var layer = new Canvas { Name = "ModelCutLayer", ClipToBounds = true };
        layer.Children.Add(panel);
        return layer;
    }

    private void OnCutSceneLayout(object? sender, EventArgs e) => PositionCutPanel();

    private void PositionCutPanel()
    {
        if (cutPanel is not { IsVisible: true } panel || cutSceneHost is not { } scene || cutButton is null || scene.Bounds.Width <= 0 || scene.Bounds.Height <= 0) return;
        if (panel.MaxHeight != scene.Bounds.Height) panel.MaxHeight = scene.Bounds.Height;
        PlaceUnderToolButton(panel, scene, cutButton);
    }

    private void RefreshCutTexts()
    {
        if (cutPanel is null) return;
        if (cutModeChoice is not null)
        {
            var served = editor.CutGrooveSupported;
            var planar = new ComboBoxItem { Content = CutText("Planar") };
            var dovetail = new ComboBoxItem { Content = CutText("Dovetail"), IsEnabled = served };
            if (!served) { ToolTip.SetTip(dovetail, LocalText.Get("This engine does not support this tool yet.")); ToolTip.SetShowOnDisabled(dovetail, true); }
            var sync = cutSync; cutSync = true;
            try { cutModeChoice.ItemsSource = new[] { planar, dovetail }; cutModeChoice.SelectedIndex = cutDovetail && served ? 1 : 0; }
            finally { cutSync = sync; }
        }
        RefreshCutGrooveTexts();
        foreach (var label in ((StackPanel)cutPanel.Child!).Children.OfType<Grid>().SelectMany(g => g.Children.OfType<TextBlock>()).Where(t => t.Tag is "Mode"))
            label.Text = CutText("Mode");
        cutRows?.ShowTexts();
        if (cutConnectorsButton is not null) { cutConnectorsButton.Content = CutText("Add connectors"); ToolTip.SetTip(cutConnectorsButton, CutText("Available later")); }
        if (cutAfterLabel is not null) cutAfterLabel.Text = CutText("After cut") + ":";
        for (var half = 0; half < 2; half++)
        {
            cutKeepOrientation[half].Content = CutText("Keep orientation");
            cutPlaceOnCut[half].Content = CutText("Place on cut");
            cutFlip[half].Content = CutText("Flip");
        }
        if (cutToPartsBox is not null) cutToPartsBox.Content = CutText("Cut to parts");
        if (applyCutButton is not null) applyCutButton.Content = CutText("Perform cut");
        if (resetCutButton is not null) resetCutButton.Content = CutText("Reset");
    }

    /// <summary>The world points of the selected object's model parts (Bambu: their convex hulls); a large mesh gives its box corners.</summary>
    private double[] CutObjectPoints(int obj)
    {
        var meshes = ShownMeshes.Where(m => m.ObjectIndex == obj && m.IsModelPart).ToArray();
        var total = meshes.Sum(m => m.Mesh.Vertices.Length / 3);
        var points = new List<double>(Math.Min(total, 400_000) * 3);
        foreach (var mesh in meshes)
        {
            var matrix = MeshPicker.ToMatrix(mesh.Transform);
            var v = mesh.Mesh.Vertices;
            if (total <= 400_000)
                for (var i = 0; i + 2 < v.Length; i += 3) { var p = Vector3.Transform(new Vector3(v[i], v[i + 1], v[i + 2]), matrix); points.Add(p.X); points.Add(p.Y); points.Add(p.Z); }
            else
            {
                var lo = new Vector3(float.MaxValue); var hi = new Vector3(float.MinValue);
                for (var i = 0; i + 2 < v.Length; i += 3) { var p = Vector3.Transform(new Vector3(v[i], v[i + 1], v[i + 2]), matrix); lo = Vector3.Min(lo, p); hi = Vector3.Max(hi, p); }
                for (var c = 0; c < 8; c++) { points.Add((c & 1) == 0 ? lo.X : hi.X); points.Add((c & 2) == 0 ? lo.Y : hi.Y); points.Add((c & 4) == 0 ? lo.Z : hi.Z); }
            }
        }
        return [.. points];
    }

    private void OpenCutPanel()
    {
        if (!OpenAfterTransformFlush(OpenCutPanel)) return;   // the cut works on the synchronised scene
        if (!CloseOtherModelTools(ModelToolOwner.Cut, OpenCutPanel)) return;
        if (SurgerySelectionReason(true) is { } reason) { status.Text = reason; return; }
        CloseGizmo();
        // The rings report through the transform handle events, attached until now only when a Move / Rotate / Scale tool had been
        // opened in this window: without them a ring drag turned nothing.
        if (!transformHandlesAttached && uniformScale is not null) AttachTransformHandles();
        var points = CutObjectPoints(editor.Selection.Items[0].ObjectIndex);
        if (points.Length < 3) { status.Text = LocalText.Get("The selected object has no cuttable height."); return; }
        cutPlane = new CutPlaneState(points);
        cutSelection = editor.Selection; cutRevision = editor.Document.Revision;
        RefreshToolView();   // from here on only this object is drawn; it has one instance (SurgerySelectionReason)
        OpenCutGroove(cutPlane);
        // Bambu on_set_state (GLGizmoAdvancedCut.cpp 664-695) puts back the plane alone (reset_cut_plane). The After cut boxes and
        // "Cut to parts" stay as they were left the last time, for every object, until Reset (reset_all).
        ResetCutMoves();
        RefreshCutTexts();
        cutPanel!.IsVisible = true;
        viewport.TransformInstances = null; viewport.TransformCrossMark = null;
        RefreshCutPanel(); PositionCutPanel(); UpdateAvailability();
    }

    /// <summary>What a move of the plane leaves behind: the Movement box, a drag held, a ring turned.</summary>
    private void ResetCutMoves() { cutMovement = 0; cutDragFrom = null; cutRotationPreview = null; cutRingDegrees = 0; }

    /// <summary>Bambu reset_all (GLGizmoAdvancedCut.cpp 476-497): both halves kept, A placed on its cut, B keeping its orientation,
    /// no flip, "Cut to parts" off; in Dovetail mode the groove's values taken from the object and both tolerances 0.1. In Planar
    /// mode the groove is left as it is, as there.</summary>
    private void ResetCutOptions()
    {
        cutSync = true;
        try
        {
            if (keepCutUpper is not null) keepCutUpper.IsChecked = true;
            if (keepCutLower is not null) keepCutLower.IsChecked = true;
            cutPlace[0] = true; cutPlace[1] = false; cutFlipHalf[0] = cutFlipHalf[1] = false;
            cutToParts = false; ResetCutMoves();
            if (cutDovetail) cutGroove = cutGrooveInitial;
        }
        finally { cutSync = false; }
    }

    /// <summary>The Reset button: the plane back to the box centre, unrotated, and what <see cref="ResetCutOptions"/> puts back.</summary>
    private void ResetCut()
    {
        if (!CutPanelActive || cutPlane is null) return;
        viewport.CancelCutDrag(); viewport.CancelTransformGizmo();
        cutPlane.Reset(); ResetCutOptions(); RefreshCutPanel();
    }

    private void CloseCutPanel()
    {
        var wasOpen = cutPlane is not null;
        if (cutPanel is not null) cutPanel.IsVisible = false;
        // the groove, the After cut boxes and "Cut to parts" stay for the next opening (OpenCutGroove, OpenCutPanel)
        cutSelection = null; cutPlane = null; cutRotationPreview = null; cutDragFrom = null; cutGrooveReach = null;
        viewport.SetCutGizmo(null); viewport.CutColorPlane = null; viewport.CutDovetailClip = null;
        if (wasOpen) viewport.SetTransformGizmo(TransformGizmoMode.None, default, editor.Document.Revision);
        if (cutButton is not null) MarkGizmoButton(cutButton, false);
        RefreshGizmoCursorTip();
        if (!closing) RefreshModelEditAvailability();
        RefreshToolView();
    }

    private static string F2(double v) => v.ToString("0.00", CultureInfo.InvariantCulture);

    private readonly Dictionary<TextBox, string> cutBoxShown = [];

    private void ShowCutBox(TextBox box, string text) { cutBoxShown[box] = text; box.Text = text; }

    /// <summary>A box's text changed while it has no focus and is not what the panel wrote (automation typed it). The box's
    /// TextChanged can arrive after the panel's own write, so a value the panel showed (e.g. the angle of a ring held) is never taken
    /// back as an entry: that turned the plane twice.</summary>
    private bool CutBoxSetFromOutside(TextBox box) =>
        !cutSync && !box.IsFocused && !viewport.TransformGizmoDragging && cutDragFrom is null
        && !(cutBoxShown.TryGetValue(box, out var shown) && shown == box.Text);

    private static bool TryNumber(TextBox? box, out double value) =>
        double.TryParse(box?.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);

    private void CommitCutRotation()
    {
        if (cutSync || cutPlane is null) return;
        if (!TryNumber(cutRotationBoxes[0], out var x) || !TryNumber(cutRotationBoxes[1], out var y) || !TryNumber(cutRotationBoxes[2], out var z)) { RefreshCutPanel(); return; }
        var (cx, cy, cz) = cutPlane.EulerDegrees;
        if (Math.Abs(cx - x) > 1e-4 || Math.Abs(cy - y) > 1e-4 || Math.Abs(cz - z) > 1e-4) cutPlane.SetEulerDegrees(x, y, z);
        RefreshCutPanel();
    }

    /// <summary>Moves the plane along its normal by the value, then shows 0 again.</summary>
    private void CommitCutMovement()
    {
        if (cutSync || cutPlane is null) return;
        if (TryNumber(cutMovementBox, out var d) && Math.Abs(d) > 1e-9) cutPlane.MoveAlongNormal(d);
        cutMovement = 0; RefreshCutPanel();
    }

    /// <summary>The plane centre's world Z, while the plane is horizontal.</summary>
    private void CommitCutHeight()
    {
        if (cutSync || cutPlane is null) return;
        if (TryNumber(cutHeightBox, out var z) && Math.Abs(z - cutPlane.Center.Z) > 1e-9) cutPlane.SetHeight(z);
        RefreshCutPanel();
    }

    private void OnCutPlaneDragged(CutPlaneDrag drag)
    {
        if (!CutPanelActive || cutPlane is null) return;
        switch (drag.Kind)
        {
            // handle 2 is the Dovetail mode's grabber on the plane's X axis (Bambu update_plate_center(Axis::X, ...))
            case StretchDragKind.Move:
                cutDragFrom ??= cutPlane.Center;
                if (drag.Handle == 2) cutPlane.MoveAlongX(drag.Delta, cutDragFrom); else cutPlane.MoveAlongNormal(drag.Delta, cutDragFrom);
                cutMovement = drag.Delta;
                break;
            case StretchDragKind.End:
                if (cutDragFrom is { } from) { if (drag.Handle == 2) cutPlane.MoveAlongX(drag.Delta, from); else cutPlane.MoveAlongNormal(drag.Delta, from); }
                cutDragFrom = null; cutMovement = 0;
                break;
            default:
                if (cutDragFrom is { } start) cutPlane.TryMoveTo(start);
                cutDragFrom = null; cutMovement = 0;
                break;
        }
        RefreshCutPanel();
        RefreshGizmoCursorTip();
    }

    private void CutRingFeedback()
    {
        if (!CutHandleActive || cutPlane is null) return;
        cutRotationPreview = RingTurnPreview(cutPlane.Rotation, ref cutRingDegrees);
        RefreshCutPanel();
        RefreshGizmoCursorTip();
    }

    /// <summary>A plane frame (row-major 3 x 3) turned by the ring drag held now, null when no ring is held; the held ring's angle
    /// goes to <paramref name="degrees"/>. Shared by the cut plane and the local stretch section.</summary>
    private double[]? RingTurnPreview(double[] rotation, ref double degrees)
    {
        if (!viewport.TransformGizmoDragging) return null;
        // System.Numerics is row-vector: the column-vector linear part is the transpose
        var m = viewport.TransformGizmoPreview;
        if (viewport.TransformGizmoCurrentFeedback is { } f && f.Handle is >= 0 and <= 2) degrees = f.Handle == 0 ? f.X : f.Handle == 1 ? f.Y : f.Z;
        return Multiply3([m.M11, m.M21, m.M31, m.M12, m.M22, m.M32, m.M13, m.M23, m.M33], rotation);
    }

    /// <summary>The rotate rings in a plane's frame (rotation row-major 3 x 3, centre world), not while a ring is held.</summary>
    private void ShowPlaneRings(Vector3 centre, IReadOnlyList<double> r, Vector3 size)
    {
        if (viewport.TransformGizmoDragging) return;
        var basis = new Matrix4x4((float)r[0], (float)r[3], (float)r[6], 0, (float)r[1], (float)r[4], (float)r[7], 0, (float)r[2], (float)r[5], (float)r[8], 0, 0, 0, 0, 1);
        viewport.TransformInstances = null; viewport.TransformCrossMark = null;
        viewport.SetTransformGizmo(TransformGizmoMode.Rotate, centre, editor.Document.Revision, basis, size, previewSelection: false, cutRings: true);
    }

    /// <summary>The tip of a hovered or held ring: its axis and the last drag's angle.</summary>
    private static string? RingTip(int ring, double degrees) =>
        ring is >= 0 and <= 2 ? "XYZ"[ring] + ": " + ((degrees % 360 + 360) % 360).ToString("0.0", CultureInfo.InvariantCulture) + "°" : null;

    private void OnCutRingFinished(TransformGizmoDelta delta)
    {
        if (!CutHandleActive || cutPlane is null || delta.Mode != TransformGizmoMode.Rotate) return;
        var w = delta.WorldMatrix;
        cutPlane.Turn([w[0], w[1], w[2], w[4], w[5], w[6], w[8], w[9], w[10]]);
        cutRotationPreview = null;
        RefreshCutPanel();
    }

    private static double[] Multiply3(IReadOnlyList<double> a, IReadOnlyList<double> b)
    {
        var r = new double[9];
        for (var i = 0; i < 3; i++) for (var j = 0; j < 3; j++) r[i * 3 + j] = a[i * 3] * b[j] + a[i * 3 + 1] * b[3 + j] + a[i * 3 + 2] * b[6 + j];
        return r;
    }

    private void RefreshCutView()
    {
        if (!CutPanelActive || cutPlane is not { } plane) { viewport.SetCutGizmo(null); viewport.CutColorPlane = null; viewport.CutDovetailClip = null; return; }
        var r = cutRotationPreview ?? plane.Rotation;
        var c = new Vector3((float)plane.Center.X, (float)plane.Center.Y, (float)plane.Center.Z);
        var x = new Vector3((float)r[0], (float)r[3], (float)r[6]); var y = new Vector3((float)r[1], (float)r[4], (float)r[7]); var n = new Vector3((float)r[2], (float)r[5], (float)r[8]);
        // a square whose corners are 1.5 radius from the centre
        var half = (float)(plane.Radius * 1.5 / Math.Sqrt(2));
        var groove = CutGrooveShown(plane);
        // Bambu render_cut_plane_and_grabbers: in Dovetail mode the plane's colour follows has_valid_groove alone. While that is
        // not known yet (the scene's picker is being built) the plane keeps the colour it had.
        if (cutDovetail && CutGrooveReach(plane, r) is { } reaches) cutGrooveColourValid = reaches;
        var valid = cutDovetail ? cutGrooveColourValid : (keepCutUpper?.IsChecked == true || keepCutLower?.IsChecked == true) && plane.CrossesObject;
        try
        {
            viewport.SetCutGizmo(new CutGizmoView(c, x, y, n, half, valid, groove));
            viewport.CutColorPlane = new Vector4(n, Vector3.Dot(n, c));
            viewport.CutDovetailClip = CutDovetailPreview(c, x, y, n);
            ShowPlaneRings(c, r, new Vector3((float)(plane.BoxMax.X - plane.BoxMin.X), (float)(plane.BoxMax.Y - plane.BoxMin.Y), (float)(plane.BoxMax.Z - plane.BoxMin.Z)));
        }
        catch (ArgumentException) { viewport.SetCutGizmo(null); }
    }

    private void RefreshCutPanel()
    {
        if (!CutPanelActive || cutPlane is not { } plane) return;
        cutSync = true;
        try
        {
            var (ex, ey, ez) = cutRotationPreview is { } turning ? CutPlaneState.EulerDegreesOf(turning) : plane.EulerDegrees;
            double[] euler = [ex, ey, ez];
            for (var axis = 0; axis < 3; axis++) if (!cutRotationBoxes[axis].IsFocused) ShowCutBox(cutRotationBoxes[axis], F2(euler[axis]));
            if (cutMovementBox is not null && !cutMovementBox.IsFocused) ShowCutBox(cutMovementBox, F2(cutMovement));
            if (cutHeightBox is not null)
            {
                if (!cutHeightBox.IsFocused) ShowCutBox(cutHeightBox, F2(plane.Center.Z));
                cutHeightBox.IsEnabled = plane.IsHorizontal;
            }
            if (cutDovetail) cutToParts = false;   // Bambu switch_to_mode: the Dovetail mode has no cut to parts
            if (cutToParts) { keepCutUpper!.IsChecked = true; keepCutLower!.IsChecked = true; cutPlace[0] = cutPlace[1] = cutFlipHalf[0] = cutFlipHalf[1] = false; }
            var options = editor.CutOptionsSupported;
            RefreshCutGrooveRows(plane);
            for (var half = 0; half < 2; half++)
            {
                var keep = (half == 0 ? keepCutUpper : keepCutLower)!;
                keep.IsEnabled = !cutToParts;
                cutHalfLabels[half].Text = (cutToParts ? CutText("Part") : CutText("Object")) + (half == 0 ? "A" : "B");
                var rowOn = keep.IsChecked == true && !cutToParts;
                cutKeepOrientation[half].IsChecked = !cutPlace[half] && !cutFlipHalf[half];
                cutPlaceOnCut[half].IsChecked = cutPlace[half];
                cutFlip[half].IsChecked = cutFlipHalf[half];
                cutKeepOrientation[half].IsEnabled = cutPlaceOnCut[half].IsEnabled = rowOn;
                cutFlip[half].IsEnabled = rowOn && options;
                ToolTip.SetTip(cutFlip[half], options ? null : LocalText.Get("This engine does not support this tool yet."));
                ToolTip.SetShowOnDisabled(cutFlip[half], true);
            }
            if (cutToPartsBox is not null)
            {
                cutToPartsBox.IsChecked = cutToParts;
                cutToPartsBox.IsEnabled = options && !cutDovetail;
                ToolTip.SetTip(cutToPartsBox, options ? null : LocalText.Get("This engine does not support this tool yet."));
                ToolTip.SetShowOnDisabled(cutToPartsBox, true);
            }
            var keepAny = keepCutUpper?.IsChecked == true || keepCutLower?.IsChecked == true;
            // Bambu can_perform_cut: a half kept and, in Dovetail mode, a valid groove (the plane's centre may then lie beside the
            // object). A groove whose validity is not known yet is not valid.
            var crosses = cutDovetail ? CutGrooveReach(plane, plane.Rotation) == true : plane.CrossesObject;
            if (cutValidation is not null)
                cutValidation.Text = !keepAny ? CutText("Warning") + ": " + CutText("Invalid state. \nNo one part is selected to keep after cut")
                    : crosses || cutDovetail ? "" : LocalText.Get("The cut plane must pass through the selected object.");   // Dovetail: no text, as Bambu
            if (applyCutButton is not null) applyCutButton.IsEnabled = keepAny && crosses && !busy;
            if (resetCutButton is not null) resetCutButton.IsEnabled = !busy;
        }
        finally { cutSync = false; }
        RefreshCutView();
    }

    /// <summary>The tooltip at the pointer while the cut tool is open.</summary>
    internal string? CutCursorTipText()
    {
        if (!CutPanelActive || cutPlane is null) return null;
        // the last drag's angle, also while only hovering
        if (RingTip(viewport.TransformGizmoActiveHandle, cutRingDegrees) is { } tip) return tip;
        var handle = viewport.CutGizmoActive;
        if (handle < 0) return null;
        if (cutDragFrom is null) return handle == 0 ? CutText("Drag to move the cut plane") : null;
        if (handle == 2) return null;   // Bambu get_tooltip: the heights only for the plane and the grabber on the normal
        var (upper, lower) = cutPlane.Heights;
        var name = cutToParts ? CutText("Part") : CutText("Object");
        var lines = new List<string>();
        if (upper > 0) lines.Add(F2(upper) + " mm (" + name + " A)");
        if (lower > 0) lines.Add(F2(lower) + " mm (" + name + " B)");
        return lines.Count == 0 ? null : string.Join("\n", lines);
    }

    private void RefreshSurgeryAvailability()
    {
        if (CutPanelActive && (cutRevision != editor.Document.Revision || cutSelection != editor.Selection || IsPreviewMode || PaintModeActive)) CloseCutPanel();
        if (mirrorButton is not null)
        { var reason = SurgerySelectionReason(false); mirrorButton.IsEnabled = reason is null && !CutToolActive; ToolTip.SetTip(mirrorButton, LocalText.Get("Mirror") + (reason is null ? "" : "\n" + reason)); ToolTip.SetShowOnDisabled(mirrorButton, true); }
        if (cutButton is not null)
        { var reason = EngineReason(ModelCutProtocol.Command, ModelCutProtocol.ProjectCutCommand) ?? SurgerySelectionReason(true); cutButton.IsEnabled = reason is null || CutPanelActive && !busy; ToolTip.SetTip(cutButton, LocalText.Get("Cut model") + (reason is null ? "" : "\n" + reason)); ToolTip.SetShowOnDisabled(cutButton, true); MarkGizmoButton(cutButton, CutPanelActive); }
        if (CutPanelActive) RefreshCutPanel();
        RefreshStretchAvailability();
    }

    private async Task MirrorModelAsync(int axis)
    {
        if (CutToolActive || SurgerySelectionReason(false) is not null || !(await PrepareWorkspaceNavigationAsync()).IsSuccess) return;
        if (CutToolActive || SurgerySelectionReason(false) is not null) return;
        busy = true; UpdateAvailability();
        KernelResult result;
        try { result = await SceneWorkAsync(MirroringText, () => editor.MirrorSelectionAsync(axis)); }
        catch (Exception ex) { result = new(ErrorCode.InternalError, ex.Message); }
        finally { busy = false; }
        if (closing) return;
        if (result.IsSuccess) ApplySceneChange(); else { UpdateAvailability(); await ShowError(result.ErrorCode, result.Message, operation: SceneOperation.Mirror); }
    }

    internal CutRequest? CutRequestShown()
    {
        if (cutPlane is not { } plane) return null;
        bool upper = keepCutUpper?.IsChecked == true, lower = keepCutLower?.IsChecked == true;
        if (cutToParts && !cutDovetail) return new CutRequest(plane.WorldMatrix, true, true, CutToParts: true);
        return new CutRequest(plane.WorldMatrix, upper, lower, cutPlace[0], cutPlace[1], cutFlipHalf[0], cutFlipHalf[1], Groove: cutDovetail ? cutGroove : null);
    }

    /// <summary>The cut's card (Bambu's progress text).</summary>
    internal const string CuttingText = "Cutting model object";

    private async Task ApplyModelCutAsync()
    {
        cutApplied = null; cutStopped = null; LastCutAftermath = null;
        // a value typed but not yet entered counts (Bambu takes a box's value when it loses focus)
        if (CutPanelActive) { CommitCutRotation(); CommitCutMovement(); CommitCutHeight(); CommitCutGrooveBoxes(); }
        if (busy || closing || !CutPanelActive || cutPlane is null) return;
        // Dovetail: the groove is judged with the scene's picker; wait for it, and never take "not known yet" for valid
        if (await CutJudgedAsync() is { } unjudged)
        {
            var late = unjudged.ErrorCode == ErrorCode.Busy;
            cutStopped = (late ? "timeout" : "picker_failed", unjudged);
            status.Text = LocalText.Get(late ? CutPickerLateText : CutPickerFailedText);
            return;
        }
        if (busy || closing || !CutPanelActive || cutPlane is not { } plane || CutRequestShown() is not { } request
            || !(request.Groove is null ? plane.CrossesObject : CutGrooveReach(plane, plane.Rotation) == true) || !request.KeepUpper && !request.KeepLower) return;
        if (!(await PrepareWorkspaceNavigationAsync()).IsSuccess) return;
        if (busy || closing || !CutPanelActive) return;
        if (cutRevision != editor.Document.Revision || cutSelection != editor.Selection) { CloseCutPanel(); return; }
        viewport.CancelCutDrag(); viewport.CancelTransformGizmo();
        // Bambu perform_cut 1262-1268: a painted object is cut only after the user said Yes. No leaves everything as it is; the
        // question comes before the tool closes, so the tool stays open.
        if (CutObjectPainted)
        {
            if (!await AskCutPaintAsync()) { cutStopped = ("answered_no", new(ErrorCode.Cancelled, CutPaintDeclinedText)); return; }
            if (busy || closing || !CutPanelActive) return;
            if (cutRevision != editor.Document.Revision || cutSelection != editor.Selection) { CloseCutPanel(); return; }
        }
        // Bambu perform_cut closes the tool before it cuts (reset_all_gizmos, GLGizmoAdvancedCut.cpp 1270-1271): the tool is closed
        // whatever the cut then does (done, cancelled, failed). What the next opening keeps is told at OpenCutPanel.
        CloseCutPanel();
        var cutting = true; busy = true; UpdateAvailability();
        KernelResult result;
        IReadOnlyList<CutResultPart> parts = [];
        // In the background with the busy card and its Cancel button (one undo step: the document records the cut as one edit, and
        // the repair of its open edges, when the user asks for it, is folded into that step). The card shows the engine's percent.
        var beforeCut = editor.MarkBeforeCut();
        using var cancel = new CancellationTokenSource();
        void Progress(int percent) => Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (cutting) SetPlateProgressValue(percent); });
        editor.CutProgress += Progress;
        try
        {
            result = await SceneWorkAsync(CuttingText, async () =>
            {
                var cut = await (ModelCutter ?? (r => editor.CutSelectedObjectAsync(r, cancel.Token)))(request);
                // the cut selected what it made: the open edges of each part, counted while the card is still up
                if (cut.IsSuccess) parts = await editor.SelectedPartOpenEdgesAsync();
                return cut;
            }, r => r.IsSuccess, cancel.Cancel);
        }
        catch (Exception ex) { result = new(ErrorCode.InternalError, ex.Message); }
        finally { editor.CutProgress -= Progress; busy = false; cutting = false; }
        if (closing) return;
        cutApplied = result;
        if (result.IsSuccess) { ApplySceneChange(); LastCutAftermath = await OfferCutRepairAsync(parts, beforeCut); }
        else if (result.ErrorCode == ErrorCode.Cancelled && cancel.IsCancellationRequested) UpdateAvailability();   // the user's Cancel: the model as before, no message (as Bambu)
        else { UpdateAvailability(); await ShowError(result.ErrorCode, result.Message, operation: SceneOperation.Cut); }
    }

    private bool TryHandleSurgeryKey(KeyEventArgs e)
    {
        if (TryHandleStretchKey(e)) return true;
        // C opens and closes the cut tool.
        if (e.Key == Key.C && e.KeyModifiers == KeyModifiers.None && !IsPreviewMode && !PaintModeActive && FocusManager?.GetFocusedElement() is not TextBox
            && (CutPanelActive || cutButton?.IsEnabled == true))
        {
            ToggleCutPanel(); e.Handled = true; return true;
        }
        if (e.Key != Key.Escape || !CutPanelActive) return false;
        CloseCutPanel(); UpdateAvailability(); e.Handled = true; return true;
    }
}
