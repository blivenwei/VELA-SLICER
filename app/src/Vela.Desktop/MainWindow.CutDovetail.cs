using System.Globalization;
using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Vela.Application;
using Vela.Contracts;
using Vela.Rendering;

namespace Vela.Desktop;

// The cut tool's Dovetail mode (Bambu GLGizmoAdvancedCut, CutMode::cutTongueAndGroove; D-CUT-002 section 7). The panel shows
// "Groove:" and four rows in place of the connectors button: Depth and Width, each a slider and a box for the value and a slider and
// a box for its tolerance; Flap Angle and Groove Angle, a slider and a box each. In 3D the plane is drawn with the groove sunk into
// it, a second grabber on the plane's X axis moves the groove sideways, and the object is coloured as the cut will part it (the
// tongue with the upper half). The cut is possible while the line through the groove's first edge meets the object; while it is
// not, the plane is drawn light red and Perform cut is greyed, without a text and without a tooltip, as in Bambu
// (render_input_window_warning, GLGizmoAdvancedCut.cpp 3346-3363, has no sentence for it; the button is only disabled, 3109-3123).
public sealed partial class MainWindow
{
    /// <summary>The mode chosen, kept while this project tab is open (Bambu m_cut_mode stays with the gizmo, of which the app has
    /// one; here every project tab is a workspace window with its own tools, so a new tab starts in Planar mode).</summary>
    private bool cutDovetail;
    /// <summary>The groove's values and the values Reset puts back. Both are kept while this project tab is open, also while the
    /// tool is closed (Bambu m_groove stays with the gizmo); <see cref="OpenCutGroove"/> tells when they are taken from the object
    /// again.</summary>
    private CutGroove? cutGroove, cutGrooveInitial;
    /// <summary>The box of the object the groove's four values were last taken from (Bambu m_min_pos, m_max_pos).</summary>
    private ((double X, double Y, double Z) Min, (double X, double Y, double Z) Max)? cutGrooveBox;
    private StackPanel? cutGrooveBlock;
    private TextBlock? cutGrooveLabel;
    private readonly List<GrooveInput> cutGrooveInputs = [];
    /// <summary>The boxes typed in since they were last taken (a box only clicked into keeps its value).</summary>
    private readonly HashSet<TextBox> cutGrooveTyped = [];
    private (CutGrooveLine Line, bool Reaches)? cutGrooveReach;
    /// <summary>A refresh of the panel is waiting for the scene's picker.</summary>
    private bool cutGrooveAwaitsPicker;
    /// <summary>The plane's colour last judged in this opening of the tool (true: the colour of a plane that can cut). The plane
    /// keeps it while the validity is not known.</summary>
    private bool cutGrooveColourValid = true;

    /// <summary>How long Perform cut and object.cut wait for the scene's picker before a Dovetail cut is judged. The picker is
    /// built in the background after every change of the scene, about 0.2 s per 500 000 triangles.</summary>
    internal TimeSpan CutPickerWait { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The wait above ran out: the groove's validity is still not known.</summary>
    internal const string CutPickerLateText = "The model is still being prepared for the groove check; nothing was cut. Try again in a moment.";
    /// <summary>The picker's build failed: the groove can not be judged on this scene (the same scene is not built again, so trying
    /// again does not help). The build's own error follows this sentence in a command's reply and in the log.</summary>
    internal const string CutPickerFailedText = "The model could not be prepared for the groove check; nothing was cut.";

    internal bool CutDovetailChosen => cutDovetail;
    internal CutGroove? CutGrooveShownValues => cutGroove;

    /// <summary>One value of the groove with its slider and box. Lengths in mm shown with two decimals, angles kept in radians and
    /// shown in whole degrees (Bambu "%.2f  mm" and "%.0f °"). A value dragged on the slider is rounded to that format; a value
    /// typed into the box is kept with the digits typed and only shown in the format (ImGui rounds a dragged value to the format,
    /// not a typed one).</summary>
    private sealed record GrooveInput(string Name, Slider Slider, TextBox Box, bool Degrees, double Minimum, Func<CutPlaneState, double> Maximum,
        Func<CutGroove, float> Get, Func<CutGroove, float, CutGroove> Set)
    {
        /// <summary>The unit as the box's format ends: two spaces before mm, one before the degree sign (Bambu
        /// "%.2f  " + _u8L("mm") and "%.0f " + _u8L("°"), GLGizmoAdvancedCut.cpp 3450 and 3505; its Chinese catalogues keep both).</summary>
        public string Unit => Degrees ? " °" : "  mm";
        /// <summary>The value in the row's unit, mm or degrees (Bambu Geometry::rad2deg on the float).</summary>
        public double Value(CutGroove groove) => Degrees ? 180f * Get(groove) / MathF.PI : Get(groove);
        public double Shown(CutGroove groove) => Degrees ? Math.Round(Value(groove)) : Math.Round(Value(groove), 2);
        /// <summary>The number alone: what the box shows while it is typed in (Bambu TempInputScalar takes the unit off the format,
        /// imgui_widgets.cpp 4138).</summary>
        public string Text(CutGroove groove) => Degrees ? Shown(groove).ToString("0", CultureInfo.InvariantCulture) : F2(Shown(groove));
        /// <summary>What the box shows at rest: the number and the unit in one text (Bambu BBLDragScalar draws the formatted value
        /// in the middle of the frame, imgui_widgets.cpp 3031-3035).</summary>
        public string Display(CutGroove groove) => Text(groove) + Unit;
        /// <summary>The groove with this row dragged to <paramref name="shown"/> on the slider: rounded to the format.</summary>
        public CutGroove Dragged(CutGroove groove, double shown) =>
            Set(groove, Degrees ? MathF.PI * (float)Math.Round(shown) / 180f : (float)Math.Round(shown, 2));
        /// <summary>The groove with <paramref name="value"/> typed into this row's box: the digits are kept.</summary>
        public CutGroove Typed(CutGroove groove, double value) => Set(groove, Degrees ? MathF.PI * (float)value / 180f : (float)value);
    }

    /// <summary>The line the validity rule tests and what it depends on: the plane's frame and the groove's shape.</summary>
    private readonly record struct CutGrooveLine(Vector3 Center, Vector3 X, Vector3 Y, Vector3 N, CutGrooveView Groove, long Revision);

    /// <summary>Half the sum of the box's sides: the upper end of the depth and width sliders (Bambu render_slider_double_input).</summary>
    private static double CutGrooveLengthLimit(CutPlaneState plane) =>
        (plane.BoxMax.X - plane.BoxMin.X + plane.BoxMax.Y - plane.BoxMin.Y + plane.BoxMax.Z - plane.BoxMin.Z) / 2;

    private Control CreateCutGrooveBlock()
    {
        cutGrooveLabel = new TextBlock();
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto,Auto,Auto"), RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto") };
        GrooveInput Input(string name, int row, int column, bool degrees, double minimum, Func<CutPlaneState, double> maximum, Func<CutGroove, float> get,
            Func<CutGroove, float, CutGroove> set)
        {
            var slider = PaintSlider(name + "Slider", minimum, minimum + 1, minimum);
            slider.Width = 76; slider.Margin = new Thickness(column == 1 ? 0 : 12, 0, 2, 0);
            var box = PlaneBox(name);
            box.MinWidth = degrees ? 58 : 78;
            box.HorizontalContentAlignment = HorizontalAlignment.Center;
            var input = new GrooveInput(name, slider, box, degrees, minimum, maximum, get, set);
            slider.ValueChanged += (_, e) => { if (!cutSync) SetCutGroove(g => input.Dragged(g, e.NewValue)); };
            // Bambu BBLDragScalar (imgui_widgets.cpp 2958-3042): at rest the frame shows the value in its format, number and unit,
            // in the middle; a click or Tab turns it into a text input that holds the number alone, from the left, all of it
            // selected (TempInputScalar 4132-4167 with ImGuiInputTextFlags_AutoSelectAll, which also keeps the selection while
            // the button of that click is held).
            var selectOnRelease = false;
            box.GotFocus += (_, e) =>
            {
                if (cutGroove is { } groove && box.Text == input.Display(groove)) ShowCutBox(box, input.Text(groove));
                box.HorizontalContentAlignment = HorizontalAlignment.Left;
                box.SelectAll();
                selectOnRelease = e.NavigationMethod == NavigationMethod.Pointer;   // the box's own handling of the press puts the caret under the pointer
            };
            box.AddHandler(PointerReleasedEvent, (_, _) =>
            {
                if (!selectOnRelease) return;
                selectOnRelease = false;
                if (box.IsFocused) box.SelectAll();
            }, Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
            box.LostFocus += (_, _) =>
            {
                selectOnRelease = false;
                box.HorizontalContentAlignment = HorizontalAlignment.Center;
                CommitCutGrooveBox(input);
            };
            box.TextChanged += (_, _) =>
            {
                if (CutBoxSetFromOutside(box)) CommitCutGrooveBox(input, typed: true);   // set from outside (automation): taken at once
                // typed by the user (the panel's own write can report late, when the box has the focus already: that is not typing)
                else if (box.IsFocused && !cutSync && !(cutBoxShown.TryGetValue(box, out var shown) && shown == box.Text)) cutGrooveTyped.Add(box);
            };
            box.AddHandler(KeyDownEvent, (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; CommitCutGrooveBox(input); } }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
            AddAt(grid, slider, row: row, column: column); AddAt(grid, box, row: row, column: column + 1);
            foreach (var control in new Control[] { slider, box })
                control.Margin = new Thickness(control.Margin.Left, GizmoRowSpacing / 2, control.Margin.Right, GizmoRowSpacing / 2);
            cutGrooveInputs.Add(input);
            return input;
        }
        void Caption(string text, int row)
        {
            var caption = PlaneCaption(); caption.Tag = text;
            AddAt(grid, caption, row: row);
        }
        Caption("Depth", 0);
        Input("CutGrooveDepth", 0, 1, false, 1, CutGrooveLengthLimit, g => g.Depth, (g, v) => g with { Depth = v });
        Input("CutGrooveDepthTolerance", 0, 3, false, 0, _ => 2, g => g.DepthTolerance, (g, v) => g with { DepthTolerance = v });
        Caption("Width", 1);
        Input("CutGrooveWidth", 1, 1, false, 1, CutGrooveLengthLimit, g => g.Width, (g, v) => g with { Width = v });
        Input("CutGrooveWidthTolerance", 1, 3, false, 0, _ => 2, g => g.WidthTolerance, (g, v) => g with { WidthTolerance = v });
        Caption("Flap Angle", 2);
        Input("CutGrooveFlapAngle", 2, 1, true, 30, _ => 120, g => g.FlapsAngle, (g, v) => g with { FlapsAngle = v });
        Caption("Groove Angle", 3);
        Input("CutGrooveAngle", 3, 1, true, 0, _ => 15, g => g.Angle, (g, v) => g with { Angle = v });
        return cutGrooveBlock = new StackPanel { Name = "CutGrooveBlock", Spacing = GizmoRowSpacing, IsVisible = false, Children = { cutGrooveLabel, grid } };
    }

    private void RefreshCutGrooveTexts()
    {
        if (cutGrooveBlock is null) return;
        cutGrooveLabel!.Text = CutText("Groove") + ":";
        foreach (var caption in ((Grid)cutGrooveBlock.Children[1]).Children.OfType<TextBlock>().Where(t => t.Tag is string)) caption.Text = CutText((string)caption.Tag!);
        foreach (var input in cutGrooveInputs.Where(i => i.Name.EndsWith("Tolerance", StringComparison.Ordinal))) ToolTip.SetTip(input.Slider, CutText("Tolerance"));
    }

    /// <summary>The groove of a tool being opened (Bambu on_set_state calls update_bb, GLGizmoAdvancedCut.cpp 664-695 and
    /// 2677-2716). Depth, width and the two angles are taken from the object's box only when that box is not the one they were last
    /// taken from (another object, or the object moved or changed); the same object opened again shows what was set. The two
    /// tolerances are not taken here: they stay as they were left, for every object, until Reset in Dovetail mode (reset_all
    /// 476-497). An engine that has no Dovetail cut puts the mode back to Planar.</summary>
    private void OpenCutGroove(CutPlaneState plane)
    {
        if (cutGroove is null || cutGrooveBox is not { } known || !SameCutCorner(known.Min, plane.BoxMin) || !SameCutCorner(known.Max, plane.BoxMax))
        {
            cutGrooveInitial = CutGroove.Initial(plane.BoxMax.X - plane.BoxMin.X, plane.BoxMax.Y - plane.BoxMin.Y, plane.BoxMax.Z - plane.BoxMin.Z);
            cutGroove = cutGroove is { } last ? cutGrooveInitial with { DepthTolerance = last.DepthTolerance, WidthTolerance = last.WidthTolerance } : cutGrooveInitial;
            cutGrooveBox = (plane.BoxMin, plane.BoxMax);
        }
        cutGrooveReach = null; cutGrooveColourValid = true; cutGrooveTyped.Clear();
        if (!editor.CutGrooveSupported) cutDovetail = false;
    }

    /// <summary>Eigen isApprox, as update_bb compares the box corners: the difference within 1e-12 of the smaller length.</summary>
    private static bool SameCutCorner((double X, double Y, double Z) a, (double X, double Y, double Z) b)
    {
        double dx = a.X - b.X, dy = a.Y - b.Y, dz = a.Z - b.Z;
        return dx * dx + dy * dy + dz * dz <= 1e-24 * Math.Min(a.X * a.X + a.Y * a.Y + a.Z * a.Z, b.X * b.X + b.Y * b.Y + b.Z * b.Z);
    }

    /// <summary>Bambu switch_to_mode: the Dovetail mode clears "Cut to parts"; the groove's values stay as they are.</summary>
    private void ChooseCutMode(bool dovetail)
    {
        if (dovetail == cutDovetail || dovetail && !editor.CutGrooveSupported) { RefreshCutPanel(); return; }
        cutDovetail = dovetail;
        if (dovetail) cutToParts = false;
        viewport.CancelCutDrag();
        RefreshCutPanel(); PositionCutPanel();
    }

    /// <summary>Called inside RefreshCutPanel (cutSync held): the groove rows in Dovetail mode, the connectors button in Planar.</summary>
    private void RefreshCutGrooveRows(CutPlaneState plane)
    {
        if (cutModeChoice is not null && cutModeChoice.SelectedIndex != (cutDovetail ? 1 : 0)) cutModeChoice.SelectedIndex = cutDovetail ? 1 : 0;
        if (cutConnectorsButton is not null) cutConnectorsButton.IsVisible = !cutDovetail;
        if (cutGrooveBlock is null) return;
        cutGrooveBlock.IsVisible = cutDovetail;
        if (!cutDovetail || cutGroove is not { } groove) return;
        foreach (var input in cutGrooveInputs)
        {
            var maximum = Math.Max(input.Minimum, input.Maximum(plane));
            input.Slider.Minimum = input.Minimum; input.Slider.Maximum = maximum;
            input.Slider.Value = Math.Clamp(input.Shown(groove), input.Minimum, maximum);
            if (!input.Box.IsFocused) ShowCutBox(input.Box, input.Display(groove));
        }
    }

    private void SetCutGroove(Func<CutGroove, CutGroove> change)
    {
        if (cutSync || !CutPanelActive || cutPlane is null || cutGroove is not { } groove) return;
        var next = change(groove);
        if (next != groove) cutGroove = next;
        RefreshCutPanel();
    }

    /// <summary>A box entered or left. A value typed into it is kept inside the row's range with the digits typed (Bambu: the drag
    /// box takes the typed text as it parses, not rounded to the shown format, and clamps the value to the row's range in the same
    /// call; the slider beside it clamps too. GLGizmoAdvancedCut.cpp 3417-3532, imgui_widgets.cpp 3084-3095 and 4132-4167,
    /// ImGuiWrapper.cpp 867-892. Bambu takes the value at every keystroke; here it is taken on Enter or when the box is left, as
    /// in the other boxes of this panel). A box that was not typed in keeps its value: its text is the value in the shown format,
    /// with the unit at rest and without it while the box has the focus, and taking that back would round the value.
    /// <paramref name="typed"/>: the text was set by a command.</summary>
    private void CommitCutGrooveBox(GrooveInput input, bool typed = false)
    {
        if (cutSync || !CutPanelActive || cutPlane is not { } plane || cutGroove is not { } groove) return;
        typed |= cutGrooveTyped.Remove(input.Box) | (input.Box.Text != input.Text(groove) && input.Box.Text != input.Display(groove));
        if (typed && TryNumber(input.Box, out var value))
            SetCutGroove(g => input.Typed(g, Math.Clamp(value, input.Minimum, Math.Max(input.Minimum, input.Maximum(plane)))));
        else RefreshCutPanel();
    }

    private void CommitCutGrooveBoxes()
    {
        if (!cutDovetail) return;
        foreach (var input in cutGrooveInputs) if (input.Box.IsFocused) CommitCutGrooveBox(input);
    }

    /// <summary>The groove as the viewport draws it, null in Planar mode or while the shape is not valid.</summary>
    private CutGrooveView? CutGrooveShown(CutPlaneState plane) =>
        cutDovetail && cutGroove is { ShapeValid: true } g ? new CutGrooveView(g.Depth, g.Width, g.FlapsAngle, g.Angle, (float)plane.Radius) : null;

    /// <summary>The Dovetail colours of the object (Bambu update_dovetail_preview_clip): not while a handle is dragged or the shape
    /// is not valid; then the object is coloured by the side of the plane.</summary>
    private CutDovetailClip? CutDovetailPreview(Vector3 c, Vector3 x, Vector3 y, Vector3 n)
    {
        if (!cutDovetail || cutGroove is not { ShapeValid: true } g || cutDragFrom is not null || viewport.TransformGizmoDragging) return null;
        // world to the groove's frame, row-vector form: local = ((p - c).x, (p - c).y, (p - c).n)
        var toGroove = new Matrix4x4(x.X, y.X, n.X, 0, x.Y, y.Y, n.Y, 0, x.Z, y.Z, n.Z, 0, -Vector3.Dot(c, x), -Vector3.Dot(c, y), -Vector3.Dot(c, n), 1);
        var sides = CutGrooveSides.Of(g);
        return new CutDovetailClip(toGroove, sides.Upper, sides.Lower, sides.Wing1, sides.Wing2);
    }

    /// <summary>
    /// Bambu has_valid_groove (GLGizmoAdvancedCut.cpp 2319-2362): the shape is valid and the line through the groove's first edge
    /// (its left lower edge, taken as an endless line) meets a solid part of the object. As there, every part's mesh is tried with
    /// every part's placement. Null: not known yet. Bambu builds its raycasters on the spot; here the scene's picker is built in
    /// the background after every change of the scene, and until it is there the groove can not be judged. Not known is never
    /// taken for valid: Perform cut stays greyed, and the panel is refreshed when the picker is ready.
    /// </summary>
    private bool? CutGrooveReach(CutPlaneState plane, IReadOnlyList<double> r)
    {
        if (cutGroove is not { ShapeValid: true } g || cutSelection is not { IsEmpty: false } selection) return false;
        var c = new Vector3((float)plane.Center.X, (float)plane.Center.Y, (float)plane.Center.Z);
        var x = new Vector3((float)r[0], (float)r[3], (float)r[6]); var y = new Vector3((float)r[1], (float)r[4], (float)r[7]); var n = new Vector3((float)r[2], (float)r[5], (float)r[8]);
        var line = new CutGrooveLine(c, x, y, n, new CutGrooveView(g.Depth, g.Width, g.FlapsAngle, g.Angle, (float)plane.Radius), editor.Document.Revision);
        if (cutGrooveReach is { } known && known.Line == line) return known.Reaches;
        if (viewport.ScenePickerIfReady is not { } picker)
        {
            if (cutGrooveAwaitsPicker) return null;
            cutGrooveAwaitsPicker = true;
            var build = viewport.ScenePickerReady();
            _ = build.ContinueWith(_ => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                cutGrooveAwaitsPicker = false;
                // a build that failed leaves the validity unknown: asking the same build again would only come back here
                if ((build.IsCompletedSuccessfully || !ReferenceEquals(build, viewport.ScenePickerReady())) && CutPanelActive && !closing) RefreshCutPanel();
            }), TaskScheduler.Default);
            return null;
        }
        var shape = CutGrooveShape.Build(line.Groove);
        Vector3 World(Vector3 v) => c + x * v.X + y * v.Y + n * v.Z;
        var reaches = CutLineMeetsParts(picker, ShownMeshes.Where(m => m.ObjectIndex == selection.Items[0].ObjectIndex && m.IsModelPart).ToArray(), World(shape.EdgeFrom), World(shape.EdgeTo));
        cutGrooveReach = (line, reaches);
        return reaches;
    }

    /// <summary>Waits, at most <see cref="CutPickerWait"/>, until the cut the panel shows can be judged: in Dovetail mode the
    /// scene's picker has to be there. The panel is refreshed before this returns. Null: judged. Else why it is still not known:
    /// Busy with <see cref="CutPickerLateText"/> (the picker did not come in time), or InternalError with
    /// <see cref="CutPickerFailedText"/> and the build's own error (the build failed).</summary>
    internal async Task<KernelResult?> CutJudgedAsync()
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            // closed or put to Planar meanwhile: nothing is left to judge here, the caller sees what the panel is now
            if (closing || !cutDovetail || !CutPanelActive || cutPlane is not { } plane) return null;
            // Judged: the panel says it now, also when the picker came after its last refresh and this is the first look.
            if (CutGrooveReach(plane, plane.Rotation) is not null) { RefreshCutPanel(); return null; }
            var build = viewport.ScenePickerReady();
            // A failed build stays the scene's build (the picker is built anew only for another scene): it is told as what it is,
            // at once, and not as a wait that a second try could outlast.
            if (build.IsFaulted || build.IsCanceled) return PickerFailed(build);
            var left = CutPickerWait - waited.Elapsed;
            if (left <= TimeSpan.Zero) return new(ErrorCode.Busy, CutPickerLateText);
            using var stop = new CancellationTokenSource();
            var done = await Task.WhenAny(build, Task.Delay(left, stop.Token));
            stop.Cancel();
            if (!ReferenceEquals(done, build)) return new(ErrorCode.Busy, CutPickerLateText);
            if (!build.IsCompletedSuccessfully) return PickerFailed(build);
            // A build that finished is asked again above: the scene may have changed once more, and then the next build is waited
            // for in the time that is left.
        }
        static KernelResult PickerFailed(Task build)
        {
            var why = build.Exception?.GetBaseException().Message is { Length: > 0 } said ? said : "The build was cancelled.";
            Vela.Application.Diagnostics.AppLog.Warning("cut", "the scene's picker could not be built, the groove is not judged: " + why);
            return new(ErrorCode.InternalError, CutPickerFailedText + " " + why);
        }
    }

    /// <summary>Whether the endless line through <paramref name="from"/> and <paramref name="to"/> (world) meets one of the
    /// <paramref name="parts"/>, each part's mesh tried with each part's placement (Bambu MeshRaycaster::intersects_line with every
    /// selected volume's matrix: a ray from the first point each way).</summary>
    internal static bool CutLineMeetsParts(MeshPicker picker, IReadOnlyList<RenderMesh> parts, Vector3 from, Vector3 to)
    {
        foreach (var placed in parts)
        {
            if (!Matrix4x4.Invert(MeshPicker.ToMatrix(placed.Transform), out var toLocal)) continue;
            foreach (var part in parts)
            {
                // the mesh of `part` under the placement of `placed`: the line taken to where `part` really is
                var move = ReferenceEquals(part, placed) ? Matrix4x4.Identity : toLocal * MeshPicker.ToMatrix(part.Transform);
                Vector3 a = Vector3.Transform(from, move), b = Vector3.Transform(to, move);
                var direction = b - a;
                if (direction.LengthSquared() <= 0 || !float.IsFinite(direction.LengthSquared())) continue;
                direction = Vector3.Normalize(direction);
                bool Accept(int o, int i, int v) => o == part.ObjectIndex && i == part.InstanceIndex && v == part.VolumeIndex;
                if (picker.Pick(new PickRay(a, direction, null), Accept) is not null || picker.Pick(new PickRay(a, -direction, null), Accept) is not null) return true;
            }
        }
        return false;
    }
}
