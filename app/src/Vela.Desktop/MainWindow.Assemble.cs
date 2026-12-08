using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Application;
using Vela.Application.Measure;
using Vela.Contracts;

namespace Vela.Desktop;

// The assemble tool in the prepare view as Bambu GLGizmoAssembly: the measure tool's feature hover, selection and colours
// (MainWindow.Measure.cs) with the assembly rules - a mode drop-down (face and face / point and point), feature 1 fixed and feature 2
// moving, and buttons that move feature 2's part (both features on one object) or object (two objects) at once, each one undo step,
// the features staying selected. Y opens and closes it. The assembly view's own assemble (CanvasAssembleView) is not this tool. The
// previous panel stays reachable through LegacyAssemblyMode.
public sealed partial class MainWindow
{
    /// <summary>Internal switch: true brings back the previous assembly panel (face / coaxial alignment, offset, reverse, Apply).
    /// Default false: the tool as Bambu Studio's. Not shown in the UI.</summary>
    internal static bool LegacyAssemblyMode { get; set; }

    private bool AssembleActive => assemblyActive && !LegacyAssemblyMode;
    private bool LegacyAssembleOpen => assemblyActive && LegacyAssemblyMode;
    /// <summary>The measure or the assemble tool: the shared feature hover, selection, colours and dimensioning.</summary>
    private bool FeatureToolActive => MeasureActive || AssembleActive;

    private AssemblyMode assembleMode = AssemblyMode.FaceFace;
    /// <summary>The last click was on a feature the mode does not take.</summary>
    private bool assembleWrongFeature;
    private bool assembleFlip;
    private Border? assemblePanel;
    private StackPanel? assembleBody;

    internal bool AssembleOpen => AssembleActive;
    /// <summary>The assemble tool's mode (tests, CLI).</summary>
    internal AssemblyMode AssembleModeState => assembleMode;
    /// <summary>What the panel offers for the selection now (tests, CLI).</summary>
    internal AssemblyAction AssembleActionState => AssembleAction();

    private static readonly IBrush WarningBrush = new SolidColorBrush(Color.FromRgb(241, 117, 78));

    private Control CreateAssemblePanelLayer()
    {
        assembleBody = new StackPanel { Name = "AssemblePanelBody", Spacing = 6 };
        assemblePanel = new Border { Name = "AssemblePanel", Child = assembleBody, Background = ShellStyles.Surface, BorderBrush = ShellStyles.Outline,
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 10),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, IsVisible = false };
        Avalonia.Controls.Documents.TextElement.SetFontSize(assemblePanel, GizmoFontSize);
        var layer = AnchoredToolPanelLayer("AssemblePanelLayer", assemblePanel, () => assemblyButton);
        WireAssembleRing(layer);
        return layer;
    }

    /// <summary>Opens the tool's state on the measure machinery: the selection cleared, the other volumes hidden, the panel shown.</summary>
    private void OpenAssembleState()
    {
        assembleWrongFeature = false; assembleFlip = false;
        EnterAssembleSession();
        OpenMeasureState();
    }

    private static string AT(string source) => MeasureText(source);

    /// <summary>The features as selected now: both present, on two different volumes.</summary>
    private bool AssembleTwoVolumes => measureSelection.First is { } a && measureSelection.Second is { } b && a.Volume != b.Volume;

    private bool AssembleSameObject => AssembleTwoVolumes && measureSelection.First!.Volume.Object == measureSelection.Second!.Volume.Object;

    private AssemblyAction AssembleAction() =>
        measureSelection.First is { } a && measureSelection.Second is { } b ? AssemblyActions.Of(a.Feature, b.Feature) : AssemblyAction.None;

    /// <summary>A click on a feature the mode does not take selects nothing and shows the warning; the measure tool takes every feature.</summary>
    private bool AssemblePickMeetsMode(MeasureItem item)
    {
        if (!AssembleActive) return true;
        var meets = AssemblyActions.MeetsMode(assembleMode, item.Feature);
        if (assembleWrongFeature != !meets) { assembleWrongFeature = !meets; RefreshAssemblePanel(); }
        return meets;
    }

    /// <summary>Another mode clears the selection.</summary>
    internal void SetAssembleMode(AssemblyMode mode)
    {
        if (assembleMode == mode) return;
        assembleMode = mode;
        if (!AssembleActive) return;
        featurePickGeneration++; assembleWrongFeature = false;
        measureSelection.Clear(); measureHover = null; measureHoverSphere = 0;
        RefreshMeasurePanel(); RenderMeasure();
    }

    /// <summary>The panel as Bambu GLGizmoAssembly draws it: mode, tip and the two selections, the face buttons, flip, parallel
    /// distance and the turn about the centre, the point assembly's distances, the warning about objects, the help icon.</summary>
    private void RefreshAssemblePanel()
    {
        if (assembleBody is null || assemblePanel is null) return;
        assemblePanel.IsVisible = AssembleActive;
        if (!AssembleActive) return;
        assembleBody.Children.Clear();
        var face = assembleMode == AssemblyMode.FaceFace;
        var first = measureSelection.First; var second = measureSelection.Second;

        var modeRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto") };
        AddAt(modeRow, new TextBlock { Text = AT("Mode"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) });
        var combo = new ComboBox { Name = "AssembleMode", ItemsSource = new[] { AT("Face and face assembly"), AT("Point and point assembly") },
            SelectedIndex = face ? 0 : 1, MinWidth = 180, FontSize = GizmoFontSize };
        // the panel is built again for the new mode once the drop-down has closed
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedIndex < 0) return;
            var picked = combo.SelectedIndex == 0 ? AssemblyMode.FaceFace : AssemblyMode.PointPoint;
            Avalonia.Threading.Dispatcher.UIThread.Post(() => SetAssembleMode(picked));
        };
        AddAt(modeRow, combo, column: 1);
        assembleBody.Children.Add(modeRow);

        assembleBody.Children.Add(new TextBlock { Name = "AssembleTip", Text = AT(face ? "Select 2 faces on objects and \n make objects assemble together."
            : "Select 2 points or circles on objects and \n specify distance between them.") });
        var rows = new Grid { Name = "AssembleSelections", ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto"), RowDefinitions = new RowDefinitions("Auto,Auto") };
        foreach (var (item, index, colour, show) in new[] { (first, 1, MeasureOverlay.First, first is not null), (second, 2, MeasureOverlay.Second, first is not null && second is not null) })
        {
            var brush = new SolidColorBrush(Color.FromRgb((byte)(colour.X * 200), (byte)(colour.Y * 200), (byte)(colour.Z * 200)));
            var caption = AT(face ? "Face" : "Point") + " " + index + AT(index == 1 ? " (Fixed)" : " (Moving)");
            AddAt(rows, new TextBlock { Text = caption, Foreground = brush, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 2, 12, 2) }, row: index - 1);
            AddAt(rows, new TextBlock { Name = "AssembleSelection" + index, Text = MeasureSelection.Describe(item, AT), Foreground = brush, VerticalAlignment = VerticalAlignment.Center }, row: index - 1, column: 1);
            if (!show) continue;
            var reset = new Button { Name = "AssembleReset" + index, Content = ShellStyles.Icon("undo", 14), Padding = new Thickness(2), MinWidth = 20,
                Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            ToolTip.SetTip(reset, AT("Reset"));
            var which = index;
            reset.Click += (_, _) =>
            {
                featurePickGeneration++; assembleWrongFeature = false;
                if (which == 1) measureSelection.ResetFirst(); else measureSelection.ResetSecond();
                RefreshMeasurePanel(); RenderMeasure();
            };
            AddAt(rows, reset, row: index - 1, column: 2);
        }
        assembleBody.Children.Add(rows);
        if (measureSelection.ShowResetFirstTip)
            assembleBody.Children.Add(new TextBlock { Name = "AssembleResetTip", Text = AT("Feature 1 has been reset, \nfeature 2 has been feature 1") });
        if (assembleWrongFeature)
            assembleBody.Children.Add(Warning("AssembleWrongFeature", AT(face ? "Warning: Please select a Plane feature." : "Warning: Please select a Point or Circle feature.")));
        if (first is not null && (second is null || second.Volume == first.Volume))
            assembleBody.Children.Add(Warning("AssembleSameMesh", AT("Warning: Please select two different meshes.")));

        var planes = face && AssembleTwoVolumes && first!.Feature.Type == MeasureFeatureType.Plane && second!.Feature.Type == MeasureFeatureType.Plane;
        var action = AssembleAction();
        if (planes)
        {   // "Center coincidence" in Bambu green, then "Parallel"
            var center = new Button { Name = "AssembleCenterCoincidence", Content = AT("Center coincidence"), IsEnabled = action.CanSetToCenterCoincidence,
                Background = new SolidColorBrush(Color.FromRgb(0, 174, 66)), Foreground = Brushes.White, Padding = new Thickness(10, 3) };
            center.Click += (_, _) => AssembleCenterCoincidence();
            var parallel = new Button { Name = "AssembleParallel", Content = AT("Parallel"), IsEnabled = action.CanSetToParallel, Padding = new Thickness(10, 3) };
            parallel.Click += (_, _) => AssembleParallel();
            assembleBody.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { center, parallel } });
        }
        assembleBody.Children.Add(AssembleSeparator());
        if (planes)
        {
            var flip = new CheckBox { Name = "AssembleFlip", Content = AT("Flip by Face 2"), IsChecked = assembleFlip };
            flip.IsCheckedChanged += (_, _) => { if (flip.IsChecked == assembleFlip) return; assembleFlip = flip.IsChecked == true; AssembleFlipByFace2(); };
            assembleBody.Children.Add(flip);
            if (action.HasParallelDistance)
                assembleBody.Children.Add(ValueRow("AssembleParallelDistance", AT("Parallel_distance:"), action.ParallelDistance, null, d => AssembleParallelDistance(d), out _));
            if (action.CanAroundCenterOfFaces)
            {
                // the tip on the caption and on the box (wrapped at 20 font sizes); the box shows what a drag of the ring has turned
                // so far, else 0.00
                var tip = AT("Rotate the object on selected Face 2 around the perpendicular line of the selected plane");
                var row = ValueRow("AssembleRotateAroundCenter", AT("Rotate around center:"), assembleDrag?.Degrees ?? 0, "°",
                    degrees => { AssembleRotateAroundCenter(degrees); RefreshAssembleRotateBox(); }, out var rotateBox);
                assembleRotateBox = rotateBox;
                foreach (var hovered in new Control[] { row.Children[0], rotateBox })
                    ToolTip.SetTip(hovered, new TextBlock { Text = tip, TextWrapping = TextWrapping.Wrap, MaxWidth = GizmoFontSize * 20 });
                assembleBody.Children.Add(row);
            }
        }
        if (!face && first is not null && second is not null) AddPointDistances(first, second);
        // two objects (not two parts of one) only move on the bed; said in the prepare view only: in the assembly view the moves
        // change assembly positions, which no bed holds
        if (AssembleTwoVolumes && !AssembleSameObject && !AssemblyViewActive)
            assembleBody.Children.Add(Warning("AssembleObjectsWarning", AT("Warning") + ": " + AT("It is recommended to assemble the objects first,\nbecause the objects is restriced to bed \nand only parts can be lifted.")));
        assembleBody.Children.Add(AssembleSeparator());
        assembleBody.Children.Add(MeasureHelpIcon("AssembleHelp"));
    }

    private static TextBlock Warning(string name, string text) => new() { Name = name, Text = text, Foreground = WarningBrush, TextWrapping = TextWrapping.Wrap, MaxWidth = 360 };

    private static Border AssembleSeparator() => new() { Height = 1, Background = ShellStyles.Outline, Margin = new Thickness(0, 2) };

    /// <summary>A caption, a "%.2f" box and an optional unit; Enter or leaving the box applies a changed value.</summary>
    private static Grid ValueRow(string name, string caption, double value, string? unit, Action<double> apply, out TextBox box)
    {
        var row = new Grid { Name = name + "Row", ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto") };
        AddAt(row, new TextBlock { Text = caption, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
        var shown = value.ToString("0.00", CultureInfo.InvariantCulture);
        var b = box = new TextBox { Name = name, Text = shown, Tag = shown, Width = AssembleInputWidth, MinWidth = 0, FontSize = GizmoFontSize, MinHeight = 0,
            Height = GizmoFrameHeight + 4, Padding = new Thickness(4, 0), VerticalContentAlignment = VerticalAlignment.Center };
        // Tag: the value as last shown or applied; a box left or Entered without a change applies nothing
        void Commit()
        {
            var text = (b.Text ?? "").Trim();
            if (text == b.Tag as string) return;
            b.Tag = text;
            if (double.TryParse(text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var typed) && double.IsFinite(typed)) apply(typed);
        }
        b.KeyDown += (_, e) => { if (e.Key is Key.Enter) { e.Handled = true; Commit(); } };
        b.LostFocus += (_, _) => Commit();
        AddAt(row, b, column: 1);
        if (unit is not null) AddAt(row, new TextBlock { Text = unit, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0) }, column: 2);
        return row;
    }

    /// <summary>In point assembly: the direct distance (with its copy button) and the X / Y / Z boxes that move point 2 by the typed
    /// change; X and Y for two points or two circles, Z only for two parts of one object (an object stays on the bed); all off while
    /// both features lie on one volume.</summary>
    private void AddPointDistances(MeasureItem first, MeasureItem second)
    {
        MeasurementResult? m = null;
        try { m = measureSelection.Result(); } catch (ArgumentException) { }
        if (m is null) return;
        var table = new Grid { Name = "AssembleDistances", ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto") };
        var r = 0;
        foreach (var row in MeasureSelection.Rows(m).Where(x => x.Label == "Direct distance"))
        {
            table.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            AddAt(table, new TextBlock { Text = AT(row.Label), Foreground = ShellStyles.Accent, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 2, 12, 2) }, row: r);
            AddAt(table, new TextBlock { Name = "AssembleDirectDistance", Text = row.Value + row.Unit, VerticalAlignment = VerticalAlignment.Center }, row: r, column: 1);
            var copy = new Button { Name = "AssembleCopy", Content = ShellStyles.Icon("ui_copy", 14), Padding = new Thickness(2), MinWidth = 20,
                Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            ToolTip.SetTip(copy, AT("Copy to clipboard"));
            var value = row.Value;
            copy.Click += async (_, _) => { if (Clipboard is { } clipboard) await clipboard.SetTextAsync(value); };
            AddAt(table, copy, row: r, column: 2);
            r++;
        }
        var distance = AssemblyActions.EditableDistance(m);
        if (distance.Norm() > 0.01)
        {
            var two = AssembleTwoVolumes;
            var can = AssemblyActions.CanSetXyzDistance(first.Feature, second.Feature);
            var axes = new (string Label, IBrush Colour, bool Enabled)[]
            {
                ("X:", Brushes.Red, two && can), ("Y:", new SolidColorBrush(Color.FromRgb(0, 160, 0)), two && can), ("Z:", Brushes.Blue, two && can && AssembleSameObject),
            };
            for (var k = 0; k < 3; k++)
            {
                table.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                AddAt(table, new TextBlock { Text = axes[k].Label, Foreground = axes[k].Colour, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 2, 12, 2) }, row: r);
                var axis = k; var old = distance[k];
                var box = ValueRow("AssembleDistance" + "XYZ"[k], "", old, null, typed => AssembleSetDistance(axis, typed - old), out _);
                box.IsEnabled = axes[k].Enabled;
                AddAt(table, box, row: r, column: 1);
                r++;
            }
        }
        assembleBody!.Children.Add(table);
    }

    // ---- the moves (feature 2's part or object; one undo step each) ----

    /// <summary>The move of feature 2's volume by a world transform: its part inside the object when both features lie on one object,
    /// else its object instance. The pivot handed to <paramref name="world"/> is the moving part's or instance's own origin (what a
    /// turn of its rotation keeps in place).</summary>
    private bool AssembleMove(Func<MeasureFeature, MeasureFeature, Vec3d, double[]> world, TransformDrop drop)
    {
        if (!AssembleActive || IsPreviewMode || busy || closing || !AssembleTwoVolumes) return false;
        if (ShownSceneJson is not { } scene) return false;
        var a = measureSelection.First!; var b = measureSelection.Second!;
        var same = AssembleSameObject;
        var (o, i, v) = (b.Volume.Object, b.Volume.Instance, b.Volume.Volume);
        IReadOnlyList<TransformEdit> edits;
        try
        {
            var instance = ModelTransforms.InstanceMatrix(scene, o, i);
            var own = same ? ModelTransforms.Multiply(instance, ModelTransforms.VolumeMatrix(scene, o, v)) : instance;
            var w = world(a.Feature, b.Feature, new Vec3d(own[3], own[7], own[11]));
            if (w.Any(x => !double.IsFinite(x))) return false;
            edits = same
                ? [new TransformEdit(o, i, v, ModelTransforms.Multiply(ModelTransforms.Multiply(ModelTransforms.Multiply(ModelTransforms.Invert(instance), w), instance), ModelTransforms.VolumeMatrix(scene, o, v)))]
                : [new TransformEdit(o, i, -1, ModelTransforms.Multiply(w, instance))];
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or KeyNotFoundException or IndexOutOfRangeException or System.Text.Json.JsonException) { return false; }
        // the session's first move marks the history: leaving folds the session's moves into one step
        MarkAssembleAction();
        // as Bambu update_feature_by_tran after every move: feature 2, and feature 1 too when both lie on one object
        return RunMeasureOwnChange(edits, drop, 1, rigid: true, objectInfo: false, updates: (same, true));
    }

    internal bool AssembleCenterCoincidence() => AssembleMove(AssemblyActions.CenterCoincidence, TransformDrop.Rotate);

    internal bool AssembleParallel() => AssembleMove(AssemblyActions.Parallel, TransformDrop.Rotate);

    internal bool AssembleFlipByFace2() => AssembleMove((_, f2, _) => AssemblyActions.FlipByFace(f2), TransformDrop.Rotate);

    internal bool AssembleParallelDistance(double distance) => AssembleMove((f1, f2, _) => AssemblyActions.ParallelDistance(f1, f2, distance), TransformDrop.Move);

    internal bool AssembleRotateAroundCenter(double degrees) =>
        Math.Abs(degrees) > MeasureCompute.Epsilon && AssembleMove((_, f2, _) => AssemblyActions.AroundCenterOfFace(f2, degrees), TransformDrop.Rotate);

    /// <summary>Point 2's volume moved by <paramref name="change"/> mm along world axis <paramref name="axis"/> (0 X, 1 Y, 2 Z).</summary>
    internal bool AssembleSetDistance(int axis, double change)
    {
        if (Math.Abs(change) <= MeasureCompute.Epsilon || axis is < 0 or > 2) return false;
        return AssembleMove((_, _, _) => ModelTransforms.Translation(axis == 0 ? change : 0, axis == 1 ? change : 0, axis == 2 ? change : 0), TransformDrop.Move);
    }
}
