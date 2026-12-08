using System.Globalization;
using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Vela.Application;
using Vela.Application.Measure;
using Vela.Contracts;

namespace Vela.Desktop;

// The measure tool's dimensioning and edit to scale. Lines and arrows are drawn by a layer under the measure panel; the value
// labels, the edit button and the edit box by a layer over it. Both follow the camera (FrameRendered). The edit box is modal:
// the view under it is dimmed and takes no clicks.
public sealed partial class MainWindow
{
    private MeasureDimensionLines? measureLines;
    private Grid? measureLabels;
    private Canvas? measureLabelCanvas;
    private StackPanel? measureDistanceLabel;
    private TextBlock? measureDistanceText;
    private Button? measureEditButton;
    private Border? measureAngleLabel;
    private TextBlock? measureAngleText;
    private Border? measureEditDim;
    private StackPanel? measureEditBox;
    private TextBox? measureEditInput;
    private MeasureDimensions.Drawing? measureDrawing;
    /// <summary>The value the open edit box started from; null: not editing.</summary>
    private double? measureEditOld;
    private string? measureEditInitialText;
    private double measureSolidZoom;
    private MeasureOwnScale? measureOwnScale;

    internal MeasureDimensions.Drawing? MeasureDrawing => measureDrawing;
    internal bool MeasureEditing => measureEditOld is not null;
    internal bool MeasureEditOffered => measureEditButton is { IsVisible: true } && measureDistanceLabel is { IsVisible: true };

    /// <summary>The tool's own scale on its way: the selection, the meshes and transforms its volumes had, and the transforms the
    /// scale gave them (with the bed drop), taken from the local apply itself.</summary>
    private sealed class MeasureOwnScale(MeasureItem? first, MeasureItem? second, Dictionary<MeasureVolume, (MeshData Mesh, double[] Transform)> before, double ratio)
    {
        public MeasureItem? First { get; } = first;
        public MeasureItem? Second { get; } = second;
        public Dictionary<MeasureVolume, (MeshData Mesh, double[] Transform)> Before { get; } = before;
        public double Ratio { get; } = ratio;
        /// <summary>The assemble tool's move: the volumes turn and shift (no scale) instead of scaling by <see cref="Ratio"/>.</summary>
        public bool Rigid { get; init; }
        /// <summary>The assemble tool's move: which features are recomputed, shown as points on their source afterwards (<see
        /// cref="MeasureItem.Updated"/>).</summary>
        public (bool First, bool Second) Updates { get; init; }
        /// <summary>The local apply is running: the scene change it causes defines <see cref="Expected"/>.</summary>
        public bool Applying { get; set; } = true;
        public Dictionary<MeasureVolume, double[]>? Expected { get; set; }
        /// <summary>The selection's version the tool itself left: another one means the user changed the selection.</summary>
        public int SelectionVersion { get; set; }
        public bool SeenAfter => Expected is not null;
    }

    private Control CreateMeasureLinesLayer()
    {
        measureLines = new MeasureDimensionLines(this) { Name = "MeasureDimensionLines" };
        viewport.FrameRendered += () => Dispatcher.UIThread.Post(OnMeasureFrame);
        return measureLines;
    }

    private Control CreateMeasureLabelsLayer()
    {
        string T(string s) => MeasureText(s);
        measureDistanceText = new TextBlock { Name = "MeasureDistanceText", Foreground = ShellStyles.Ink, VerticalAlignment = VerticalAlignment.Center };
        measureEditButton = new Button { Name = "MeasureEditToScale", Content = ShellStyles.Icon("plate_name_edit", 16), Padding = new Thickness(2), MinWidth = 20,
            Margin = new Thickness(4, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Background = Brushes.Transparent };
        ToolTip.SetTip(measureEditButton, T("Edit to scale"));
        measureEditButton.Click += (_, _) => OpenMeasureEdit();
        measureDistanceLabel = new StackPanel { Name = "MeasureDistanceLabel", Orientation = Orientation.Horizontal, IsVisible = false,
            Children = { new Border { Background = LabelFill, Padding = new Thickness(3, 1), Child = measureDistanceText, VerticalAlignment = VerticalAlignment.Center }, measureEditButton } };
        measureAngleText = new TextBlock { Name = "MeasureAngleText", Foreground = ShellStyles.Ink };
        measureAngleLabel = new Border { Name = "MeasureAngleLabel", Background = LabelFill, Padding = new Thickness(3, 1), Child = measureAngleText, IsVisible = false, IsHitTestVisible = false };
        measureEditInput = new TextBox { Name = "MeasureEditInput", MinWidth = 60, VerticalAlignment = VerticalAlignment.Center, Padding = new Thickness(4, 2) };
        measureEditInput.KeyDown += (_, e) =>
        {
            if (e.Key is Key.Enter) { ConfirmMeasureEdit(); e.Handled = true; }
            else if (e.Key == Key.Escape) { CloseMeasureEdit(); e.Handled = true; }
        };
        var scaleAll = new Button { Name = "MeasureScaleAll", Content = T("Scale all"), Background = ShellStyles.Accent, Foreground = Brushes.White,
            Padding = new Thickness(10, 3), VerticalAlignment = VerticalAlignment.Center };
        scaleAll.Click += (_, _) => ConfirmMeasureEdit();
        var cancel = new Button { Name = "MeasureEditCancel", Content = T("Cancel"), Padding = new Thickness(10, 3), VerticalAlignment = VerticalAlignment.Center };
        cancel.Click += (_, _) => CloseMeasureEdit();
        measureEditBox = new StackPanel { Name = "MeasureEditBox", Orientation = Orientation.Horizontal, Spacing = 4, IsVisible = false,
            Children = { measureEditInput, scaleAll, cancel } };
        // The modal popup dims the view and takes its clicks.
        measureEditDim = new Border { Name = "MeasureEditDim", Background = new SolidColorBrush(Color.FromArgb((byte)(0.35 * 255), 204, 204, 204)), IsVisible = false };
        measureEditDim.PointerPressed += (_, e) => e.Handled = true;
        measureLabelCanvas = new Canvas { Name = "MeasureLabelCanvas" };
        measureLabelCanvas.Children.Add(measureAngleLabel);
        measureLabelCanvas.Children.Add(measureDistanceLabel);
        measureLabelCanvas.Children.Add(measureEditBox);
        measureLabels = new Grid { Name = "MeasureLabels", ClipToBounds = true, Children = { measureEditDim, measureLabelCanvas } };
        return measureLabels;
    }

    private static readonly IBrush LabelFill = new SolidColorBrush(Color.FromArgb(128, 255, 255, 255));

    /// <summary>After a GL frame: the labels follow the camera; a zoom change resizes the features (pixels times the inverse zoom).</summary>
    private void OnMeasureFrame()
    {
        if (!FeatureToolActive) return;
        if (viewport.Camera.Zoom != measureSolidZoom) RenderMeasure(); else RefreshMeasureDimensions();
    }

    private float MeasurePixel => (float)(1 / ((VisualRoot as TopLevel)?.RenderScaling ?? 1));

    private void RefreshMeasureDimensions()
    {
        if (measureLabels is null || measureLines is null) return;
        MeasureDimensions.Drawing? drawing = null;
        if (FeatureToolActive && measureSelection.First is { } first)
        {
            MeasurementResult? m = null;
            try { m = measureSelection.DimensionResult(); } catch (ArgumentException) { }
            if (m is not null)
                drawing = MeasureDimensions.Build(first.Feature, measureSelection.Second?.Feature, m,
                    p => viewport.ProjectToViewport(p.ToVector3()) is { } q ? new Vector2((float)q.X, (float)q.Y) : null, MeasurePixel, 1 / viewport.Camera.Zoom,
                    faceFace: AssembleActive && assembleMode == AssemblyMode.FaceFace);
        }
        measureDrawing = drawing;
        measureLines.InvalidateVisual();
        var distance = drawing?.Labels.LastOrDefault(l => l.Kind == MeasureDimensions.LabelKind.Distance);
        var angle = drawing?.Labels.LastOrDefault(l => l.Kind == MeasureDimensions.LabelKind.Angle);
        if (measureEditOld is not null && distance is null) CloseMeasureEdit();
        // the label is not drawn while its edit box is open
        Place(measureDistanceLabel!, distance is { } d && measureEditOld is null ? d.Anchor : null);
        if (distance is { } shown) measureDistanceText!.Text = shown.Text;
        measureEditButton!.IsVisible = measureSelection.CanEditToScale && !IsPreviewMode;
        Place(measureAngleLabel!, angle?.Anchor);
        if (angle is { } a) measureAngleText!.Text = a.Text;
        Place(measureEditBox!, measureEditOld is not null && distance is { } e ? e.Anchor : null);
        measureEditDim!.IsVisible = measureEditOld is not null;
    }

    /// <summary>A label with its lower left corner at <paramref name="anchor"/>; null hides it.</summary>
    private static void Place(Control label, Vector2? anchor)
    {
        if (anchor is not { } at) { label.IsVisible = false; return; }
        label.IsVisible = true;
        label.Measure(Size.Infinity);
        Canvas.SetLeft(label, at.X);
        Canvas.SetTop(label, at.Y - label.DesiredSize.Height);
    }

    internal void OpenMeasureEdit()
    {
        if (!FeatureToolActive || !measureSelection.CanEditToScale || measureDrawing?.Labels.LastOrDefault(l => l.Kind == MeasureDimensions.LabelKind.Distance) is not { } label) return;
        measureEditOld = label.Value;
        measureEditInitialText = MeasureSelection.Format(label.Value);
        measureEditInput!.Text = measureEditInitialText;
        measureEditInput.Width = 20 + new FormattedText(measureEditInitialText, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface(ShellStyles.SourceFont),
            measureEditInput.FontSize, Brushes.Black).Width + measureEditInput.Padding.Left + measureEditInput.Padding.Right;
        RefreshMeasureDimensions();
        Dispatcher.UIThread.Post(() => { measureEditInput.Focus(); measureEditInput.SelectAll(); });
    }

    internal void CloseMeasureEdit()
    {
        if (measureEditOld is null) return;
        measureEditOld = null; measureEditInitialText = null;
        RefreshMeasureDimensions();
        if (measureEditInput?.IsFocused == true) viewport.Focus();
    }

    /// <summary>Enter or "Scale all": the typed value, the old one when the text was not changed, then the box closes.</summary>
    private void ConfirmMeasureEdit()
    {
        if (measureEditOld is not { } old) return;
        var text = measureEditInput?.Text?.Trim() ?? "";
        var value = text == measureEditInitialText ? old : ParseMeasureValue(text) ?? old;
        CloseMeasureEdit();
        ScaleMeasureSelection(value, old);
    }

    private static double? ParseMeasureValue(string text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out v) ? v : null;

    /// <summary>The whole selection scaled uniformly by new / old about its box centre in world coordinates, as the scale handle does
    /// (one undo step); the selected features follow the new transform and stay selected. Nothing for a value that is not positive,
    /// not a number or the old one, or an old value of 0. True when the scale was applied.</summary>
    internal bool ScaleMeasureSelection(double newValue, double oldValue)
    {
        if (!FeatureToolActive || IsPreviewMode || busy || closing || !measureSelection.CanEditToScale) return false;
        if (!double.IsFinite(newValue) || !double.IsFinite(oldValue) || newValue == oldValue || newValue <= 0.0 || oldValue == 0.0) return false;
        if (ShownSceneJson is not { } scene) return false;
        SelectionPose? pose;
        try { pose = SelectionPose.Of(scene, ShownMeshes, editor.Selection); }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or KeyNotFoundException or IndexOutOfRangeException) { return false; }
        if (pose is null) return false;
        var ratio = newValue / oldValue;
        var edits = ModelTransforms.Scale(scene, editor.Selection, pose.Center, ratio, ratio, ratio);
        if (edits.Count == 0) return false;
        return RunMeasureOwnChange(edits, TransformDrop.Rotate, ratio, rigid: false, objectInfo: true);
    }

    /// <summary>The tool's own change of the scene: the edit to scale (a uniform scale by <paramref name="ratio"/>) or a move of the
    /// assemble tool (<paramref name="rigid"/>: a turn and a shift, its bed drop included). One undo step; the selected features
    /// follow it and stay selected. False when nothing changed (refused, or the move was no move).</summary>
    private bool RunMeasureOwnChange(IReadOnlyList<TransformEdit> edits, TransformDrop drop, double ratio, bool rigid, bool objectInfo, (bool First, bool Second) updates = default)
    {
        // In the assembly view the change goes to the engine as assembly positions (no local pending move to follow); the scene change
        // that follows re-reads the selected features (MeasureSceneChanged).
        if (AssemblyViewActive) { ModelEditOperation = RunTransformAsync(edits, drop); if (objectInfo) ShowObjectInfo(); return true; }
        var before = new Dictionary<MeasureVolume, (MeshData, double[])>();
        foreach (var item in new[] { measureSelection.First, measureSelection.Second })
            if (item is not null && ShownMeshOf(item.Volume) is { } mesh) before[item.Volume] = (mesh.Mesh, mesh.Transform.Select(x => (double)x).ToArray());
        var own = measureOwnScale = new(measureSelection.First, measureSelection.Second, before, ratio) { Rigid = rigid, Updates = updates };
        measureSelection.NoteOwnScale();
        own.SelectionVersion = measureSelection.Version;
        var transforms = editor.Document.Snapshot().Transforms;
        ModelEditOperation = RunTransformAsync(edits, drop);
        if (objectInfo) ShowObjectInfo();
        if (ReferenceEquals(transforms, editor.Document.Snapshot().Transforms)) { EndMeasureOwnScale(); return false; }   // refused (locked plate, ...)
        // the local apply is synchronous: its scene change is the one that shows the changed transforms
        if (ReferenceEquals(measureOwnScale, own) && own.Expected is null) MeasureSceneChanged();
        own.Applying = false;
        if (ReferenceEquals(measureOwnScale, own) && own.Expected is null) { EndMeasureOwnScale(); MeasureSceneChanged(); }
        return true;
    }

    private RenderMesh? ShownMeshOf(MeasureVolume v) =>
        ShownMeshes.FirstOrDefault(m => m.ObjectIndex == v.Object && m.InstanceIndex == v.Instance && m.VolumeIndex == v.Volume);

    private void EndMeasureOwnScale() { measureOwnScale = null; measureSelection.EndOwnScale(); }

    /// <summary>A scene change while the tool's own scale is on its way. It is the tool's own when the selection is the one the tool
    /// left, every selected volume still has the mesh it had, and its transform is the scaled one: during the local apply the old
    /// one scaled by the ratio (kept as the expected one), afterwards exactly the expected one. <paramref name="finished"/>: the
    /// scale is synchronised and drawn from the engine's scene.</summary>
    private bool FollowMeasureOwnScale(out bool finished)
    {
        finished = false;
        if (measureOwnScale is not { } own || measureSelection.Version != own.SelectionVersion) return false;
        var deltas = new Dictionary<MeasureVolume, (double[] Delta, double Scale)>();
        var observed = new Dictionary<MeasureVolume, double[]>();
        foreach (var (volume, (meshBefore, before)) in own.Before)
        {
            if (ShownMeshOf(volume) is not { } mesh || !SameMesh(meshBefore, mesh.Mesh)) return false;
            var current = mesh.Transform.Select(x => (double)x).ToArray();
            if (own.Expected is { } expected)
            {
                if (!expected.TryGetValue(volume, out var target) || !SameTransform(target, current)) return false;
            }
            else if (!own.Applying) return false;
            var delta = ModelTransforms.Multiply(current, ModelTransforms.Invert(before));
            double scale;
            if (own.Rigid) { if (!IsRigid(delta)) return false; scale = 1; }
            else if (OwnScaleFactor(delta) is not { } factor || Math.Abs(factor - own.Ratio) > 1e-5 * own.Ratio) return false;
            else scale = factor;
            deltas[volume] = (delta, scale);
            observed[volume] = current;
        }
        own.Expected ??= observed;
        MeasureItem? Map(MeasureItem? item)
        {
            if (item is null || !deltas.TryGetValue(item.Volume, out var d)) return item;
            var m = d.Delta;
            return MeasureTransform.Apply(item,
                p => new(m[0] * p.X + m[1] * p.Y + m[2] * p.Z + m[3], m[4] * p.X + m[5] * p.Y + m[6] * p.Z + m[7], m[8] * p.X + m[9] * p.Y + m[10] * p.Z + m[11]),
                v => new(m[0] * v.X + m[1] * v.Y + m[2] * v.Z, m[4] * v.X + m[5] * v.Y + m[6] * v.Z, m[8] * v.X + m[9] * v.Y + m[10] * v.Z), d.Scale);
        }
        MeasureItem? Marked(MeasureItem? item, bool updated) => updated && item is not null && !item.Updated ? item.AsUpdated() : item;
        measureSelection.Replace(Marked(Map(own.First), own.Updates.First), Marked(Map(own.Second), own.Updates.Second));
        finished = MeasureOwnScaleSynchronised;
        return true;
    }

    private bool MeasureOwnScaleSynchronised
    {
        get
        {
            if (measureOwnScale is not { SeenAfter: true }) return false;
            var snapshot = editor.Document.Snapshot();
            return !editor.TransformsPending && snapshot.Transforms.IsEmpty && ReferenceEquals(displayedGeometry, snapshot.Geometry);
        }
    }

    private static bool SameMesh(MeshData a, MeshData b) =>
        ReferenceEquals(a, b) || a.Vertices.AsSpan().SequenceEqual(b.Vertices.AsSpan()) && a.Indices.AsSpan().SequenceEqual(b.Indices.AsSpan());

    private static bool SameTransform(double[] a, double[] b)
    {
        for (var i = 0; i < 12; i++)
            if (Math.Abs(a[i] - b[i]) > (i % 4 == 3 ? 1e-3 : 1e-5 * Math.Max(1, Math.Abs(a[i])))) return false;
        return true;
    }

    private static bool IsRigid(double[] d)
    {
        for (var r = 0; r < 3; r++)
            for (var c = 0; c < 3; c++)
            {
                var dot = d[r] * d[c] + d[4 + r] * d[4 + c] + d[8 + r] * d[8 + c];
                if (Math.Abs(dot - (r == c ? 1 : 0)) > 1e-5) return false;
            }
        return d[0] * (d[5] * d[10] - d[6] * d[9]) - d[1] * (d[4] * d[10] - d[6] * d[8]) + d[2] * (d[4] * d[9] - d[5] * d[8]) > 0;
    }

    private static double? OwnScaleFactor(double[] d)
    {
        var k = Math.Cbrt(d[0] * (d[5] * d[10] - d[6] * d[9]) - d[1] * (d[4] * d[10] - d[6] * d[8]) + d[2] * (d[4] * d[9] - d[5] * d[8]));
        if (!(k > 0)) return null;
        for (var r = 0; r < 3; r++)
            for (var c = 0; c < 3; c++)
                if (Math.Abs(d[r * 4 + c] - (r == c ? k : 0)) > 1e-5 * Math.Max(1, k)) return null;
        return k;
    }

    /// <summary>Lines and arrows of the dimensioning. Not hit-testable.</summary>
    private sealed class MeasureDimensionLines : Control
    {
        private readonly MainWindow window;
        public MeasureDimensionLines(MainWindow window) { this.window = window; IsHitTestVisible = false; ClipToBounds = true; }

        private static IBrush Brush(Vector3 c) => new SolidColorBrush(Color.FromRgb((byte)(c.X * 255), (byte)(c.Y * 255), (byte)(c.Z * 255)));

        public override void Render(DrawingContext context)
        {
            if (window.measureDrawing is not { } drawing) return;
            foreach (var line in drawing.Lines)
                context.DrawLine(new Pen(Brush(line.Color), line.Width), new Point(line.A.X, line.A.Y), new Point(line.B.X, line.B.Y));
            foreach (var t in drawing.Triangles)
            {
                var geometry = new StreamGeometry();
                using (var g = geometry.Open())
                {
                    g.BeginFigure(new Point(t.A.X, t.A.Y), true);
                    g.LineTo(new Point(t.B.X, t.B.Y)); g.LineTo(new Point(t.C.X, t.C.Y));
                    g.EndFigure(true);
                }
                context.DrawGeometry(Brush(t.Color), null, geometry);
            }
        }
    }
}
