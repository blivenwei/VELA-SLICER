using System.Globalization;
using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Vela.Application;
using Vela.Contracts;
using Vela.Rendering;

namespace Vela.Desktop;

/// <summary>Local stretch: the toolbar item next to the cut, the object menu row, and in the 3D view the section as a translucent
/// box between two parallel planes. A stroke over the model selects it (vertical stroke: planes parallel to the bed; otherwise planes
/// upright, the stroke's direction on the bed snapped to the footprint's principal axes or world X / Y). The cut tool's rotate rings
/// (and its Rotation / Movement / Height rows in the panel) turn and move the section freely: the stretch runs along the planes'
/// normal. The box's end faces move its planes; the two arrows past the object along the normal (or Shift on an end face) stretch
/// towards their side with a live preview (computed off the UI thread). Apply / Enter runs the engine command behind the centred busy
/// card as one undo step; Cancel / Esc closes without a change. Panel positions are world millimetres along the direction from the
/// object's low end.</summary>
public sealed partial class MainWindow
{
    private static readonly Vector3 StretchEndColor = new(.2f, .45f, 1), StretchSideColor = new(1, .62f, .35f);
    private Button? stretchButton, applyStretchButton;
    private Border? stretchPanel, stretchAmountLabel;
    private TextBox? stretchFromInput, stretchToInput, stretchLengthInput, stretchPercentInput;
    private TextBlock? stretchValidation, stretchExtentText, stretchDirectionText, stretchAmountText;
    private CheckBox? stretchPreviewCheck;
    private PlaneRows? stretchRows;
    private Canvas? stretchLayer;
    private LocalStretchFrame? stretchFrame;
    private SceneSelection? stretchSelection;
    private long stretchRevision;
    private LocalStretchDirection stretchDirection = LocalStretchDirection.Up;
    // The section's frame (row-major 3 x 3): its third column is the direction; the rings and the Rotation boxes turn it.
    private double[] stretchRotation = [1, 0, 0, 0, 1, 0, 0, 0, 1];
    // +1: the part past the section end moves on (the + arrow); -1: the part before the section start moves back (the - arrow).
    private int stretchSide = 1;
    private double stretchA, stretchB, stretchLength;
    private bool stretchSync, stretchCommitting;
    // The text last written into each box by the panel itself: TextChanged arrives later (dispatched), and a write of ours must not be
    // read back as typing (its rounded text would replace the exact value, or overwrite a value typed just before).
    private readonly string?[] stretchWritten = new string?[4];
    // A box whose text does not parse: Apply stays off until it does or the panel rewrites it.
    private readonly bool[] stretchBoxBad = new bool[4];
    // A stroke or a ring drag is in progress: the preview is off so the stroke picks the model as it is.
    private bool stretchStroking;
    // The stroke's start on the model as it was before the preview (a press on the preview is mapped back), kept for the whole stroke:
    // its later points are picked with the preview off.
    private Vector3? stretchStrokeStart;
    // The preview shown: for each of its triangles (in the order SetDecalSolid draws them) the same triangle on the model before the
    // stretch, world space, 9 floats each; a press on the preview is taken back through it.
    private float[]? stretchShownOriginal;
    private StretchValues? stretchDragStart, stretchRingStart;
    private double stretchRingDegrees;
    private readonly Dictionary<TextBox, string> stretchPlaneShown = [];
    private CancellationTokenSource? stretchPreviewCancel;
    private int stretchPreviewVersion;

    /// <summary>The tool's values at the press of a drag (Cancel goes back to them).</summary>
    private sealed record StretchValues(LocalStretchDirection Direction, double[] Rotation, int Side, double A, double B, double Length);

    private StretchValues CurrentStretch => new(stretchDirection, [.. stretchRotation], stretchSide, stretchA, stretchB, stretchLength);

    private void RestoreStretch(StretchValues v)
    {
        stretchDirection = v.Direction; stretchRotation = [.. v.Rotation]; stretchSide = v.Side;
        stretchA = v.A; stretchB = v.B; stretchLength = v.Length;
    }

    private bool StretchToolActive => stretchPanel?.IsVisible == true;

    /// <summary>The tool is open on a frame: the transform rings turn its section.</summary>
    private bool StretchHandleActive => StretchToolActive && stretchFrame is not null;

    internal Func<LocalStretchRequest, Task<KernelResult>>? ModelStretcher { get; set; }

    internal (int Hidden, int Vertices)? StretchPreviewShown { get; private set; }

    internal Task StretchPreviewTask { get; private set; } = Task.CompletedTask;

    internal (LocalStretchDirection Direction, double A, double B, double Length, double Percent, string Validation, bool CanApply) StretchPanelState =>
        (stretchDirection, stretchA, stretchB, stretchLength, LocalStretchMath.Percent(stretchA, stretchB, stretchLength), stretchValidation?.Text ?? "", applyStretchButton?.IsEnabled == true);

    /// <summary>The side that grows (+1 along the direction, -1 against it) and the section frame's Euler angles in degrees.</summary>
    internal (int Side, (double X, double Y, double Z) Rotation) StretchPlaneState => (stretchSide, CutPlaneState.EulerDegreesOf(stretchRotation));

    /// <summary>The amount label by the growing arrow: its text when shown, else null.</summary>
    internal string? StretchAmountShown => stretchAmountLabel is { IsVisible: true } ? stretchAmountText?.Text : null;

    private Button CreateStretchButton()
    {
        var button = stretchButton = Tool("toolbar_stretch", "Local stretch", size: 36);
        button.Name = "LocalStretchButton";
        button.Click += (_, _) => { if (StretchToolActive) { CloseStretchPanel(); UpdateAvailability(); } else OpenStretchPanel(); };
        return button;
    }

    private string? StretchSelectionReason()
    {
        if (busy || closing) return LocalText.Get("Wait for the current operation to finish.");
        if (IsPreviewMode || PaintModeActive) return LocalText.Get("Return to Prepare and finish the active tool first.");
        if (editor.Selection.IsEmpty) return LocalText.Get("Please select at least one object.");
        if (EditorSession.LocalStretchTarget(editor.SceneJson, editor.Selection) is not { } target)
            return LocalText.Get("Select one whole object with a single instance to stretch.");
        if (editor.Plates.Any(p => p.Locked && p.Members.Any(m => m.ObjectIndex == target.Object))) return LocalText.Get(TransformLockedText);
        // cheap: no frame is built here (this runs on every refresh)
        return viewport.SceneMeshes.Any(m => m.ObjectIndex == target.Object && m.InstanceIndex == target.Instance && m.IsModelPart && m.Mesh.Vertices.Length >= 3)
            ? null : LocalText.Get("The selected object has no length to stretch.");
    }

    private Control CreateStretchPanel()
    {
        // Drawn like the Move / Rotate / Scale and Cut windows (owner 12-10): their font, row spacing, frames and buttons.
        var body = new StackPanel { Spacing = GizmoRowSpacing };
        body.Children.Add(localized.Bind(new TextBlock { FontWeight = FontWeight.SemiBold }, "Local stretch", LocalizedTarget.Text));
        body.Children.Add(localized.Bind(new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = ShellStyles.MutedInk },
            "Drag across the model to select the section, or turn it with the rings. Drag the box's end faces to move them; drag an arrow, or Shift-drag an end face, to stretch towards that side. The rest keeps its shape. The original stays unchanged until you apply.",
            LocalizedTarget.Text));
        stretchDirectionText = new TextBlock { Name = "LocalStretchDirection", FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
        body.Children.Add(stretchDirectionText);
        stretchExtentText = new TextBlock { Foreground = ShellStyles.MutedInk, Name = "LocalStretchExtent" };
        body.Children.Add(stretchExtentText);
        // the cut panel's plane rows: Rotation X / Y / Z, Movement along the normal, Height while the planes are horizontal
        stretchRows = CreatePlaneRows("LocalStretchRotation", "LocalStretchMovement", "LocalStretchHeight", CommitStretchRotation, CommitStretchMovement,
            CommitStretchHeight, StretchPlaneBoxSetFromOutside);
        body.Children.Add(stretchRows.Grid);
        TextBox Box(string name, string unit)
        {
            var box = PlaneBox(name);
            box.MinWidth = 140; box.Margin = default;
            box.InnerRightContent = new TextBlock { Text = unit, Foreground = ShellStyles.MutedInk, Margin = new Thickness(8, 0), VerticalAlignment = VerticalAlignment.Center };
            return box;
        }
        Control Row(string label, TextBox box)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("110,*") };
            row.Children.Add(localized.Bind(new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap }, label, LocalizedTarget.Text));
            Grid.SetColumn(box, 1); row.Children.Add(box);
            return row;
        }
        stretchFromInput = Box("LocalStretchFrom", "mm"); stretchToInput = Box("LocalStretchTo", "mm");
        stretchLengthInput = Box("LocalStretchLength", "mm"); stretchPercentInput = Box("LocalStretchPercent", "%");
        stretchFromInput.TextChanged += (_, _) => StretchTyped(0); stretchToInput.TextChanged += (_, _) => StretchTyped(1);
        stretchLengthInput.TextChanged += (_, _) => StretchTyped(2); stretchPercentInput.TextChanged += (_, _) => StretchTyped(3);
        var fine = new StackPanel { Spacing = GizmoRowSpacing };
        fine.Children.Add(Row("Section start", stretchFromInput)); fine.Children.Add(Row("Section end", stretchToInput));
        fine.Children.Add(Row("New length", stretchLengthInput)); fine.Children.Add(Row("Percentage", stretchPercentInput));
        var expander = new Expander { Name = "LocalStretchFineTune", Content = fine, IsExpanded = false, HorizontalAlignment = HorizontalAlignment.Stretch };
        expander.Header = localized.Bind(new TextBlock(), "Fine-tune (optional)", LocalizedTarget.Text);
        body.Children.Add(expander);
        stretchPreviewCheck = localized.Bind(new CheckBox { Name = "LocalStretchPreview", IsChecked = true, MinHeight = 0, Height = GizmoFrameHeight + 4 }, "Preview", LocalizedTarget.Content);
        stretchPreviewCheck.IsCheckedChanged += (_, _) => UpdateStretchView();
        body.Children.Add(stretchPreviewCheck);
        stretchValidation = new TextBlock { Foreground = ShellStyles.ErrorText, TextWrapping = TextWrapping.Wrap, Name = "LocalStretchValidation" };
        body.Children.Add(stretchValidation);
        // the Cut window's buttons: orange Apply first, then the plain one, left aligned
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 0) };
        applyStretchButton = TextButton("Apply", () => ModelEditOperation = ApplyStretchAsync()); applyStretchButton.Name = "ApplyLocalStretch";
        var cancel = TextButton("Cancel", () => { CloseStretchPanel(); UpdateAvailability(); return Task.CompletedTask; }); cancel.Name = "CancelLocalStretch";
        foreach (var b in new[] { applyStretchButton, cancel }) { b.MinWidth = 50; b.Padding = new Thickness(8, 3); b.CornerRadius = new CornerRadius(6); }
        applyStretchButton.Foreground = Brushes.White; applyStretchButton.Background = ShellStyles.Accent; applyStretchButton.BorderThickness = new Thickness(0);
        cancel.BorderThickness = new Thickness(1);
        actions.Children.Add(applyStretchButton); actions.Children.Add(cancel); body.Children.Add(actions);
        stretchPanel = new Border { Name = "LocalStretchPanel", Child = body, Background = ShellStyles.Surface, BorderBrush = ThemePalette.Brush("#DCDCDC"),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3), Padding = GizmoWindowPadding, Width = 320,
            IsVisible = false };
        TextElement.SetFontSize(stretchPanel, GizmoFontSize);
        TextElement.SetForeground(stretchPanel, ShellStyles.Ink);
        stretchPreviewCheck.SetValue(Avalonia.Controls.Primitives.TemplatedControl.FontSizeProperty, GizmoFontSize);
        viewport.StretchPlaneDragged += OnStretchPlaneDragged;
        viewport.StretchStroked += OnStretchStroke;
        // the stretch amount by the growing arrow's tip, following the camera
        stretchAmountText = new TextBlock { Foreground = Brushes.White, FontWeight = FontWeight.SemiBold };
        stretchAmountLabel = new Border { Name = "LocalStretchAmount", Child = stretchAmountText, Background = new SolidColorBrush(Color.FromArgb(0xD8, 0x5A, 0x1E, 0xA0)),
            CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 2), IsVisible = false, IsHitTestVisible = false };
        viewport.FrameRendered += () => Dispatcher.UIThread.Post(PlaceStretchAmount);
        var layer = stretchLayer = AnchoredToolPanelLayer("LocalStretchLayer", stretchPanel, () => stretchButton);
        layer.Children.Insert(0, stretchAmountLabel);
        return layer;
    }

    /// <summary>The tool is being opened (its frame is built off the UI thread): a second open waits for it.</summary>
    internal Task StretchOpening { get; private set; } = Task.CompletedTask;

    private void OpenStretchPanel()
    {
        if (!StretchOpening.IsCompleted) return;
        if (!OpenAfterTransformFlush(OpenStretchPanel)) return;
        if (!CloseOtherModelTools(ModelToolOwner.Stretch, OpenStretchPanel)) return;
        if (StretchSelectionReason() is { } reason) { status.Text = reason; return; }
        if (EditorSession.LocalStretchTarget(editor.SceneJson, editor.Selection) is not { } target) return;
        StretchOpening = OpenStretchPanelAsync(target);
    }

    // The object's world vertices and their PCA are built on the thread pool; the tool opens if the scene and the selection are
    // still the ones it was asked for.
    private async Task OpenStretchPanelAsync((int Object, int Instance) target)
    {
        var meshes = viewport.SceneMeshes; var selection = editor.Selection; var revision = editor.Document.Revision;
        var frame = await Task.Run(() => LocalStretchMath.Frame(meshes, target.Object, target.Instance));
        // Another tool opened meanwhile, the workspace left, the scene or the selection changed: the open is dropped.
        if (frame is null || closing || StretchToolActive || AnyModelToolOpen || !IsPresentationActive || !ReferenceEquals(meshes, viewport.SceneMeshes)
            || selection != editor.Selection || revision != editor.Document.Revision || StretchSelectionReason() is not null) return;
        CloseGizmo();
        // the rings report through the transform handle events (as the cut tool)
        if (!transformHandlesAttached && uniformScale is not null) AttachTransformHandles();
        stretchFrame = frame; stretchSelection = editor.Selection; stretchRevision = editor.Document.Revision;
        Array.Fill(stretchBoxBad, false); stretchStroking = false; stretchStrokeStart = null; stretchRingStart = null; stretchDragStart = null;
        stretchSide = 1;
        stretchRows?.ShowTexts();
        stretchPanel!.IsVisible = true;
        viewport.StretchStrokeEnabled = true;
        ChooseStretchDirection(LocalStretchMath.DefaultDirection(frame));
        UpdateAvailability();
    }

    private void CloseStretchPanel()
    {
        if (stretchCommitting) return;
        var wasOpen = stretchFrame is not null;
        if (stretchPanel is not null) stretchPanel.IsVisible = false;
        if (stretchAmountLabel is not null) stretchAmountLabel.IsVisible = false;
        stretchSelection = null; stretchFrame = null; stretchDragStart = null; stretchRingStart = null;
        viewport.StretchStrokeEnabled = false;
        viewport.SetStretchPlanes(null);
        if (wasOpen) { viewport.CancelTransformGizmo(); viewport.SetTransformGizmo(TransformGizmoMode.None, default, editor.Document.Revision); }
        ClearStretchPreview();
        if (stretchButton is not null) MarkGizmoButton(stretchButton, false);
        RefreshGizmoCursorTip();
        if (!closing) RefreshModelEditAvailability();
        RefreshToolView();
    }

    /// <summary>A new direction from the default or a stroke: the section frame is rebuilt square to it and the section goes back
    /// to the default thirds.</summary>
    private void ChooseStretchDirection(LocalStretchDirection d)
    {
        if (stretchFrame is not { } frame) return;
        SetStretchDirection(frame, d);
        (stretchA, stretchB, stretchLength) = LocalStretchMath.Defaults(frame, d);
        ShowStretchDirection();
        WriteStretchBoxes(-1);
        UpdateStretchView();
    }

    private void SetStretchDirection(LocalStretchFrame frame, LocalStretchDirection d)
    {
        stretchDirection = d;
        stretchRotation = LocalStretchMath.Basis(frame, d);
    }

    /// <summary>The section frame turned (ring, Rotation boxes): the direction is its normal, the section keeps its centre point and
    /// length (<paramref name="from"/>: the values before the turn).</summary>
    private void TurnStretch(double[] rotation, StretchValues from)
    {
        if (stretchFrame is not { } frame) return;
        var centre = LocalStretchMath.SectionCentre(frame, from.Direction, from.A, from.B);
        stretchRotation = rotation;
        stretchDirection = LocalStretchMath.DirectionOf(rotation);
        (stretchA, stretchB, stretchLength) = LocalStretchMath.Reoriented(frame, stretchDirection, centre, from.A, from.B, from.Length);
    }

    private void ShowStretchDirection()
    {
        if (stretchFrame is not { } frame) return;
        var d = stretchDirection;
        if (stretchDirectionText is not null)
            stretchDirectionText.Text = d.Vertical ? LocalText.Get("Direction: vertical (planes parallel to the bed)")
                : d.OnBed ? string.Format(CultureInfo.CurrentCulture, LocalText.Get("Direction: {0}° on the bed (planes upright)"), Format(d.BedAngle))
                : string.Format(CultureInfo.CurrentCulture, LocalText.Get("Direction: {0}° on the bed, {1}° up (planes tilted)"), Format(d.BedAngle), Format(d.Elevation));
        var (lo, hi) = frame.Range(d);
        if (stretchExtentText is not null)
            stretchExtentText.Text = string.Format(CultureInfo.CurrentCulture, LocalText.Get("Length along the direction: {0} mm"), Format(hi - lo));
    }

    private static string Format(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private static bool TryParse(TextBox? box, out double value) =>
        double.TryParse(box?.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);

    private TextBox? StretchBox(int box) => box switch { 0 => stretchFromInput, 1 => stretchToInput, 2 => stretchLengthInput, _ => stretchPercentInput };

    private void WriteStretchBoxes(int typed)
    {
        stretchSync = true;
        try
        {
            var percent = LocalStretchMath.Percent(stretchA, stretchB, stretchLength);
            string[] texts = [Format(stretchA), Format(stretchB), Format(stretchLength), double.IsFinite(percent) ? Format(percent) : ""];
            for (var box = 0; box < 4; box++)
            {
                if (box == typed || StretchBox(box) is not { } input) continue;
                stretchWritten[box] = texts[box];
                stretchBoxBad[box] = false;
                input.Text = texts[box];
            }
            WriteStretchPlaneRows();
        }
        finally { stretchSync = false; }
    }

    /// <summary>The plane rows: the frame's Euler angles, Movement 0, Height (the section centre's world Z) while the planes are
    /// horizontal.</summary>
    private void WriteStretchPlaneRows()
    {
        if (stretchRows is not { } rows || stretchFrame is not { } frame) return;
        void Show(TextBox box, string text) { if (box.IsFocused) return; stretchPlaneShown[box] = text; box.Text = text; }
        var (ex, ey, ez) = CutPlaneState.EulerDegreesOf(stretchRotation);
        double[] euler = [ex, ey, ez];
        for (var axis = 0; axis < 3; axis++) Show(rows.Rotation[axis], F2(euler[axis]));
        Show(rows.Movement, F2(0));
        Show(rows.Height, F2(LocalStretchMath.SectionCentre(frame, stretchDirection, stretchA, stretchB).Z));
        rows.Height.IsEnabled = stretchDirection.Vertical && !stretchCommitting;
        foreach (var box in rows.Rotation) box.IsEnabled = !stretchCommitting;
        rows.Movement.IsEnabled = !stretchCommitting;
    }

    private bool StretchPlaneBoxSetFromOutside(TextBox box) =>
        !stretchSync && !box.IsFocused && !viewport.TransformGizmoDragging && stretchDragStart is null
        && !(stretchPlaneShown.TryGetValue(box, out var shown) && shown == box.Text);

    private void CommitStretchRotation()
    {
        if (stretchSync || !StretchToolActive || stretchCommitting || stretchRows is not { } rows) return;
        if (TryNumber(rows.Rotation[0], out var x) && TryNumber(rows.Rotation[1], out var y) && TryNumber(rows.Rotation[2], out var z))
        {
            var (cx, cy, cz) = CutPlaneState.EulerDegreesOf(stretchRotation);
            if (Math.Abs(cx - x) > 1e-4 || Math.Abs(cy - y) > 1e-4 || Math.Abs(cz - z) > 1e-4) TurnStretch(CutPlaneState.EulerFrame(x, y, z), CurrentStretch);
        }
        StretchChanged();
    }

    /// <summary>Moves the section along the normal by the value (kept inside the object, the percentage kept), then shows 0 again.</summary>
    private void CommitStretchMovement()
    {
        if (stretchSync || !StretchToolActive || stretchCommitting || stretchRows is not { } rows) return;
        if (TryNumber(rows.Movement, out var d) && Math.Abs(d) > 1e-9) ShiftStretchSection(d);
        StretchChanged();
    }

    /// <summary>The section centre's world Z, while the planes are horizontal.</summary>
    private void CommitStretchHeight()
    {
        if (stretchSync || !StretchToolActive || stretchCommitting || stretchRows is not { } rows || stretchFrame is not { } frame || !stretchDirection.Vertical) return;
        if (TryNumber(rows.Height, out var z))
        {
            var now = LocalStretchMath.SectionCentre(frame, stretchDirection, stretchA, stretchB).Z;
            if (Math.Abs(z - now) > 1e-9) ShiftStretchSection((z - now) * Math.Sign(stretchDirection.Z));
        }
        StretchChanged();
    }

    private void ShiftStretchSection(double distance)
    {
        if (stretchFrame is not { } frame) return;
        var (lo, hi) = frame.Range(stretchDirection);
        var shift = Math.Clamp(distance, -stretchA, hi - lo - stretchB);
        stretchA += shift; stretchB += shift;
    }

    private void StretchChanged()
    {
        ShowStretchDirection();
        WriteStretchBoxes(-1);
        UpdateStretchView();
    }

    /// <summary>A box was typed in: the planes keep the percentage (the length follows), the length sets the percentage, the percentage
    /// sets the length.</summary>
    private void StretchTyped(int box)
    {
        var input = StretchBox(box);
        if (stretchSync || !StretchToolActive || input?.Text == stretchWritten[box]) return;
        stretchWritten[box] = input?.Text;
        var percent = LocalStretchMath.Percent(stretchA, stretchB, stretchLength);
        if (!TryParse(input, out var value)) { stretchBoxBad[box] = true; ShowStretchRefusal("Enter finite numbers."); return; }
        stretchBoxBad[box] = false;
        switch (box)
        {
            case 0: stretchA = value; if (double.IsFinite(percent)) stretchLength = LocalStretchMath.LengthOf(stretchA, stretchB, percent); break;
            case 1: stretchB = value; if (double.IsFinite(percent)) stretchLength = LocalStretchMath.LengthOf(stretchA, stretchB, percent); break;
            case 2: stretchLength = value; break;
            default: stretchLength = LocalStretchMath.LengthOf(stretchA, stretchB, value); break;
        }
        WriteStretchBoxes(box);
        UpdateStretchView();
    }

    /// <summary>A stroke over the model: its direction (vertical → Z, else on the bed and snapped) and its two ends projected on it give
    /// the section at 100 %, live while drawing; Cancel goes back to the section before the stroke.</summary>
    private void OnStretchStroke(StretchStroke stroke)
    {
        if (!StretchToolActive || stretchCommitting || stretchFrame is not { } frame) return;
        var end = stroke.End;
        if (stretchDragStart is null)
        {
            var origin = stroke.Start;
            if (stroke.PreviewTriangle >= 0 && stretchShownOriginal is { } original && 9 * stroke.PreviewTriangle + 8 < original.Length)
            {
                var k = 9 * stroke.PreviewTriangle;
                var a = new Vector3(original[k], original[k + 1], original[k + 2]);
                var b = new Vector3(original[k + 3], original[k + 4], original[k + 5]);
                var c = new Vector3(original[k + 6], original[k + 7], original[k + 8]);
                origin = a + stroke.U * (b - a) + stroke.V * (c - a);
            }
            stretchStrokeStart = origin;
        }
        // The press itself, or a click released where it was pressed: no stroke.
        if (stroke.End == stroke.Start && stretchStrokeStart is { } mapped) end = mapped;
        var start = stretchDragStart ??= CurrentStretch;
        stretchStroking = stroke.Kind == StretchDragKind.Move;
        var from = stretchStrokeStart ?? stroke.Start;
        // Released where it was pressed: no stroke, the section before the press comes back as on Cancel.
        if (stroke.Kind == StretchDragKind.Cancel || stroke.Kind == StretchDragKind.End && stroke.End == stroke.Start)
            RestoreStretch(start);
        else
        {
            (double, double, double) s = (from.X, from.Y, from.Z), e = (end.X, end.Y, end.Z);
            if (LocalStretchMath.StrokeDirection(frame, s, e) is { } d)
            {
                SetStretchDirection(frame, d);
                stretchSide = 1;
                (stretchA, stretchB, stretchLength) = LocalStretchMath.StrokeSection(frame, d, s, e);
            }
        }
        if (stroke.Kind != StretchDragKind.Move) { stretchDragStart = null; stretchStrokeStart = null; }
        StretchChanged();
    }

    /// <summary>A handle drag: an end face moves its plane (keeping the percentage); the + arrow or the blue new end on that side, or
    /// Shift on the end face, stretches past the section end; the - arrow, or Shift on the start face, stretches before the section
    /// start. Cancel goes back to the values at the press.</summary>
    private void OnStretchPlaneDragged(StretchPlaneDrag drag)
    {
        if (!StretchToolActive || stretchCommitting || stretchFrame is not { } frame) return;
        var start = stretchDragStart ??= CurrentStretch;
        if (drag.Kind == StretchDragKind.Cancel) RestoreStretch(start);
        else
        {
            var (lo, hi) = frame.Range(stretchDirection);
            var extent = hi - lo;
            var percent = LocalStretchMath.Percent(start.A, start.B, start.Length);
            const double gap = .1;
            // delta is along the direction: growing on the - side is a negative delta
            int? side = drag.Handle switch
            {
                2 => 1, 4 => -1, 3 => start.Side, _ => drag.Shift ? drag.Handle == 0 ? -1 : 1 : null,
            };
            if (side is { } s)
            {
                stretchSide = s;
                stretchLength = Math.Max(s > 0 ? start.Length + drag.Delta : start.Length - drag.Delta, LocalStretchProtocol.MinimumLength);
            }
            else if (drag.Handle == 0)
            {
                stretchA = Math.Clamp(start.A + drag.Delta, 0, Math.Max(0, start.B - gap));
                stretchLength = LocalStretchMath.LengthOf(stretchA, stretchB, percent);
            }
            else
            {
                stretchB = Math.Clamp(start.B + drag.Delta, Math.Min(extent, start.A + gap), extent);
                stretchLength = LocalStretchMath.LengthOf(stretchA, stretchB, percent);
            }
        }
        if (drag.Kind != StretchDragKind.Move) stretchDragStart = null;
        WriteStretchBoxes(-1);
        UpdateStretchView();
        RefreshGizmoCursorTip();
    }

    /// <summary>A ring held: the section turns with it about its centre (no preview while turning); released without a finish (cancelled):
    /// back to the values at the press.</summary>
    private void StretchRingFeedback()
    {
        if (!StretchHandleActive || stretchCommitting) return;
        if (viewport.TransformGizmoDragging)
        {
            var start = stretchRingStart ??= CurrentStretch;
            if (RingTurnPreview(start.Rotation, ref stretchRingDegrees) is { } turned)
            {
                stretchStroking = true;
                TurnStretch(turned, start);
                StretchChanged();
            }
        }
        else if (stretchRingStart is { } start)
        {
            stretchRingStart = null; stretchStroking = false;
            RestoreStretch(start);
            StretchChanged();
        }
        RefreshGizmoCursorTip();
    }

    private void OnStretchRingFinished(TransformGizmoDelta delta)
    {
        if (!StretchHandleActive || stretchCommitting || delta.Mode != TransformGizmoMode.Rotate) return;
        var start = stretchRingStart ?? CurrentStretch;
        stretchRingStart = null; stretchStroking = false;
        var w = delta.WorldMatrix;
        TurnStretch(CutPlaneState.Turned([w[0], w[1], w[2], w[4], w[5], w[6], w[8], w[9], w[10]], start.Rotation), start);
        StretchChanged();
    }

    private LocalStretchRequest? StretchRequest(out string? refusal)
    {
        refusal = null;
        if (stretchFrame is not { } frame) return null;
        if (stretchBoxBad.Any(x => x)) { refusal = "Enter finite numbers."; return null; }
        var request = LocalStretchMath.Request(frame, stretchDirection, stretchA, stretchB, stretchLength, stretchSide);
        refusal = LocalStretchMath.Refusal(frame, request);
        return refusal is null ? request : null;
    }

    private void ShowStretchRefusal(string source)
    {
        if (stretchValidation is not null) stretchValidation.Text = LocalText.Get(source);
        if (applyStretchButton is not null) applyStretchButton.IsEnabled = false;
    }

    private static Vector3 V((double X, double Y, double Z) p) => new((float)p.X, (float)p.Y, (float)p.Z);

    private void UpdateStretchView()
    {
        if (!StretchToolActive || stretchFrame is not { } frame) return;
        var request = StretchRequest(out var refusal);
        // At 100 % (the tool opens there) Apply is only greyed out, no message (owner 12-14).
        if (stretchValidation is not null) stretchValidation.Text = refusal is null or LocalStretchMath.UnchangedText ? "" : LocalText.Get(refusal);
        if (applyStretchButton is not null) applyStretchButton.IsEnabled = request is not null && !busy && !stretchCommitting;
        var shown = LocalStretchMath.Request(frame, stretchDirection, stretchA, stretchB, stretchLength);
        // Values a float cannot hold would make the overlay non-finite: no box then.
        const double drawable = 1e6;
        var box = Math.Abs(shown.From) <= drawable && Math.Abs(shown.To) <= drawable && Math.Abs(shown.Length) <= drawable ? shown : (LocalStretchRequest?)null;
        var preview = request is { } r && stretchPreviewCheck?.IsChecked == true && !stretchStroking ? r : (LocalStretchRequest?)null;
        if (box is not null)
            try
            {
                var size = frame.BoxSize;
                ShowPlaneRings(V(LocalStretchMath.SectionCentre(frame, stretchDirection, stretchA, stretchB)), stretchRotation, new((float)size.X, (float)size.Y, (float)size.Z));
            }
            catch (ArgumentException) { viewport.SetTransformGizmo(TransformGizmoMode.None, default, editor.Document.Revision); }
        StartStretchView(frame, box, preview, request);
    }

    /// <summary>The box, the arrows and the live preview built on the thread pool, the newest values only (an older build is cancelled);
    /// shown on the UI thread if the tool and the scene are still the same. The preview hides the object's model parts and draws them
    /// through the map; no preview request clears it.</summary>
    private void StartStretchView(LocalStretchFrame frame, LocalStretchRequest? box, LocalStretchRequest? preview, LocalStretchRequest? request)
    {
        stretchPreviewCancel?.Cancel();
        var cancel = stretchPreviewCancel = new CancellationTokenSource();
        var version = ++stretchPreviewVersion;
        var meshes = viewport.SceneMeshes;
        var ct = cancel.Token;
        var rotation = stretchRotation; var side = stretchSide; var (a, b, length) = (stretchA, stretchB, stretchLength);
        if (preview is null && StretchPreviewShown is not null) HideStretchPreview();
        StretchPreviewTask = Task.Run(() =>
        {
            StretchPlanes? planes = null;
            if (box is { } bx)
            {
                var d = bx.Direction;
                LocalStretchDirection across = new(rotation[0], rotation[3], rotation[6]), up = new(rotation[1], rotation[4], rotation[7]);
                var corners = LocalStretchMath.Box(frame, d, bx.From, Math.Max(bx.To, bx.From + .01), ct, (across, up)).Corners.Select(V).ToArray();
                var axis = V((d.X, d.Y, d.Z));
                var push = axis * (float)bx.Length;
                StretchPlane Q(int i, int j, int k, int l, Vector3 color) => new(corners[i], corners[j], corners[k], corners[l], color);
                var middle = corners.Aggregate(Vector3.Zero, (s, p) => s + p) / 8;
                // the new end: the start face pushed by the new length (+ side), or the end face pulled back by it (- side)
                var newEnd = side >= 0
                    ? new StretchPlane(corners[0] + push, corners[1] + push, corners[2] + push, corners[3] + push, StretchEndColor)
                    : new StretchPlane(corners[4] - push, corners[5] - push, corners[6] - push, corners[7] - push, StretchEndColor);
                // the arrows sit past the stretched object as previewed (dropped to the bed with it)
                var drop = preview is not null && request is { } r ? LocalStretchMath.BedDrop(frame, r) : 0;
                var (plus, minus) = LocalStretchMath.Arrows(frame, d, (middle.X, middle.Y, middle.Z), a, b, length, side, drop);
                planes = new(Q(0, 1, 2, 3, SceneViewport.CutPlaneColor), Q(4, 5, 6, 7, SceneViewport.CutPlaneColor), newEnd,
                    [Q(0, 1, 5, 4, StretchSideColor), Q(1, 2, 6, 5, StretchSideColor), Q(2, 3, 7, 6, StretchSideColor), Q(3, 0, 4, 7, StretchSideColor)],
                    plus is { } p ? V(p) : null, minus is { } m ? V(m) : null, axis);
            }
            ct.ThrowIfCancellationRequested();
            (int[] Hidden, float[] Vertices, float[] Original)? shownPreview = null;
            if (preview is { } pr)
            {
                var built = LocalStretchMath.Preview(meshes, frame, pr, ct).Where(x => x.Mesh.IsModelPart).ToArray();
                ct.ThrowIfCancellationRequested();
                shownPreview = (built.Select(x => x.SceneIndex).ToArray(), Vela.Rendering.SceneGeometry.Build(built.Select(x => x.Mesh).ToArray()),
                    OriginalTriangles(built.Select(x => meshes[x.SceneIndex])));
            }
            return (Planes: planes, Preview: shownPreview);
        }, ct).ContinueWith(t =>
        {
            if (t.IsCanceled || t.IsFaulted || version != stretchPreviewVersion || !StretchToolActive || !ReferenceEquals(meshes, viewport.SceneMeshes)) return;
            var (planes, shownPreview) = t.Result;
            viewport.SetStretchPlanes(planes);
            PlaceStretchAmount();
            if (shownPreview is not { } p) { HideStretchPreview(); return; }
            viewport.SetMeshPreview(p.Hidden.ToDictionary(i => i, _ => (Matrix4x4?)null), null);
            viewport.SetDecalSolid(new(p.Vertices, [], [], [Matrix4x4.Identity]));
            stretchShownOriginal = p.Original;
            viewport.PaintOverlaySuppressed = true;
            StretchPreviewShown = (p.Hidden.Length, p.Vertices.Length / Vela.Rendering.SceneGeometry.Stride);
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>The amount (signed growth in mm and the percentage) by the tip of the growing side's arrow, kept on the camera's frame.</summary>
    private void PlaceStretchAmount()
    {
        if (stretchAmountLabel is not { } label || stretchAmountText is not { } text || stretchLayer is not { } layer) return;
        if (!StretchToolActive || stretchFrame is null || viewport.StretchArrowOnScreen(stretchSide >= 0) is not { } arrow
            || viewport.TranslatePoint(arrow.Tip, layer) is not { } at)
        { label.IsVisible = false; return; }
        var grow = stretchLength - (stretchB - stretchA);
        var percent = LocalStretchMath.Percent(stretchA, stretchB, stretchLength);
        text.Text = (grow >= 0 ? "+" : "−") + Math.Abs(grow).ToString("0.##", CultureInfo.InvariantCulture) + " mm"
            + (double.IsFinite(percent) ? "  " + percent.ToString("0.#", CultureInfo.InvariantCulture) + " %" : "");
        label.IsVisible = true;
        label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = label.DesiredSize;
        Canvas.SetLeft(label, Math.Clamp(at.X + 10, 0, Math.Max(0, layer.Bounds.Width - size.Width)));
        Canvas.SetTop(label, Math.Clamp(at.Y - size.Height - 6, 0, Math.Max(0, layer.Bounds.Height - size.Height)));
    }

    /// <summary>The tooltip at the pointer while the tool is open: a ring's angle, or the stretch amount on an arrow or the new end.</summary>
    internal string? StretchCursorTipText()
    {
        if (!StretchHandleActive) return null;
        if (RingTip(viewport.TransformGizmoActiveHandle, stretchRingDegrees) is { } ring) return ring;
        if (viewport.StretchPlaneActive is not (2 or 3 or 4)) return null;
        var grow = stretchLength - (stretchB - stretchA);
        return string.Format(CultureInfo.CurrentCulture, LocalText.Get("Stretch: {0} mm ({1} %)"),
            (grow >= 0 ? "+" : "−") + Math.Abs(grow).ToString("0.##", CultureInfo.InvariantCulture),
            LocalStretchMath.Percent(stretchA, stretchB, stretchLength).ToString("0.#", CultureInfo.InvariantCulture));
    }

    /// <summary>The meshes' triangles in world space before the stretch, in the order SceneGeometry.Build draws them (triangles with an
    /// index out of range are skipped there too).</summary>
    private static float[] OriginalTriangles(IEnumerable<RenderMesh> meshes)
    {
        var result = new List<float>();
        foreach (var mesh in meshes)
        {
            var v = mesh.Mesh.Vertices; var ix = mesh.Mesh.Indices; var m = mesh.Transform; var count = v.Length / 3;
            for (var k = 0; k + 2 < ix.Length; k += 3)
            {
                if (ix[k] >= count || ix[k + 1] >= count || ix[k + 2] >= count) continue;
                for (var j = 0; j < 3; j++)
                {
                    var i = 3 * (int)ix[k + j];
                    float x = v[i], y = v[i + 1], z = v[i + 2];
                    result.Add(m[0] * x + m[1] * y + m[2] * z + m[3]); result.Add(m[4] * x + m[5] * y + m[6] * z + m[7]); result.Add(m[8] * x + m[9] * y + m[10] * z + m[11]);
                }
            }
        }
        return [.. result];
    }

    private void HideStretchPreview()
    {
        stretchShownOriginal = null;
        if (StretchPreviewShown is null) return;
        viewport.SetMeshPreview(null, null);
        viewport.SetDecalSolid(null);
        viewport.PaintOverlaySuppressed = false;
        StretchPreviewShown = null;
    }

    private void ClearStretchPreview()
    {
        stretchPreviewCancel?.Cancel(); stretchPreviewCancel = null; stretchPreviewVersion++;
        HideStretchPreview();
    }

    private void RefreshStretchAvailability()
    {
        if (StretchToolActive && !stretchCommitting && (stretchRevision != editor.Document.Revision || stretchSelection != editor.Selection || IsPreviewMode || PaintModeActive))
            CloseStretchPanel();
        if (stretchButton is null) return;
        stretchButton.IsVisible = StretchEngineServes;
        var reason = StretchSelectionReason();
        stretchButton.IsEnabled = reason is null && !CutPanelActive || StretchToolActive && !busy;
        ToolTip.SetTip(stretchButton, LocalText.Get("Local stretch") + (reason is null ? "" : "\n" + reason));
        ToolTip.SetShowOnDisabled(stretchButton, true);
        MarkGizmoButton(stretchButton, StretchToolActive);
        if (StretchToolActive && applyStretchButton is not null) applyStretchButton.IsEnabled = !busy && !stretchCommitting && StretchRequest(out _) is not null;
    }

    private bool StretchMenuShown => StretchEngineServes;
    /// <summary>The engine lists the command the current document uses: otherwise the tool is not shown.</summary>
    private bool StretchEngineServes => EngineReason(LocalStretchProtocol.Command, LocalStretchProtocol.ProjectCommand) is null;
    private bool StretchMenuEnabled => StretchSelectionReason() is null && !AnyModelToolOpen;

    private Task OpenStretchFromMenuAsync()
    {
        if (!StretchToolActive) OpenStretchPanel();
        return Task.CompletedTask;
    }

    // What the last Apply did (null: it stopped before asking the engine); object.stretch reports it instead of guessing from the panel.
    private KernelResult? stretchApplied;

    private async Task ApplyStretchAsync()
    {
        stretchApplied = null;
        // a value typed into a plane row but not yet entered counts (as the cut panel)
        if (StretchToolActive && !stretchCommitting) { CommitStretchRotation(); CommitStretchMovement(); CommitStretchHeight(); }
        if (busy || closing || stretchCommitting || !StretchToolActive || StretchRequest(out _) is not { } request) return;
        if (!(await PrepareWorkspaceNavigationAsync()).IsSuccess) return;
        if (busy || closing || stretchCommitting || !StretchToolActive) return;
        if (stretchRevision != editor.Document.Revision || stretchSelection != editor.Selection) { CloseStretchPanel(); return; }
        viewport.CancelTransformGizmo();
        stretchCommitting = true; busy = true; UpdateAvailability();
        KernelResult result;
        try { result = await SceneWorkAsync("Stretching model…", () => (ModelStretcher ?? (r => editor.LocalStretchAsync(r)))(request)); }
        catch (Exception ex) { result = new(ErrorCode.InternalError, ex.Message); }
        finally { busy = false; stretchCommitting = false; }
        if (closing) return;
        stretchApplied = result;
        if (result.IsSuccess) { CloseStretchPanel(); ApplySceneChange(); }
        else { UpdateAvailability(); UpdateStretchView(); await ShowError(result.ErrorCode, result.Message, operation: SceneOperation.LocalStretch); }
    }

    /// <summary>Esc closes the tool, Enter applies; not while a box of the panel has the keyboard (Enter there is typing).</summary>
    private bool TryHandleStretchKey(KeyEventArgs e)
    {
        if (!StretchToolActive || e.Key is not (Key.Escape or Key.Enter)) return false;
        if (e.Key == Key.Enter)
        {
            if (e.Source is TextBox) return false;
            if (!stretchCommitting && applyStretchButton?.IsEnabled == true) ModelEditOperation = ApplyStretchAsync();
        }
        else if (!stretchCommitting) { CloseStretchPanel(); UpdateAvailability(); }
        e.Handled = true; return true;
    }

    // ---- command line (object.stretch) ----

    internal async Task<KernelResult> CliOpenStretchAsync()
    {
        if (!StretchEngineServes) return new(ErrorCode.Unsupported, LocalText.Get("This engine does not support this tool yet."));
        if (!StretchToolActive) { OpenStretchPanel(); await StretchOpening; }
        return StretchToolActive ? new(ErrorCode.Success) : new(ErrorCode.Unsupported, status.Text);
    }

    internal void CliStrokeStretch(Vector3 start, Vector3 end)
    {
        OnStretchStroke(new(StretchDragKind.Move, start, end));
        OnStretchStroke(new(StretchDragKind.End, start, end));
    }

    internal void CliTypeStretch(int box, double value)
    {
        if (StretchBox(box) is not { } input) return;
        input.Text = Format(value);
        StretchTyped(box);
    }

    /// <summary>The plane rows typed as the user types them: <paramref name="row"/> 0..2 the Rotation X / Y / Z boxes, 3 Movement,
    /// 4 Height; the value is entered (Enter).</summary>
    internal void CliTypeStretchPlane(int row, double value)
    {
        if (stretchRows is not { } rows) return;
        var box = row switch { < 3 => rows.Rotation[row], 3 => rows.Movement, _ => rows.Height };
        box.Text = F2(value);
        if (row < 3) CommitStretchRotation(); else if (row == 3) CommitStretchMovement(); else CommitStretchHeight();
    }

    /// <summary>The three Rotation boxes typed (degrees), then entered at once.</summary>
    internal void CliTypeStretchRotation(double x, double y, double z)
    {
        if (stretchRows is not { } rows) return;
        stretchSync = true;
        try { rows.Rotation[0].Text = F2(x); rows.Rotation[1].Text = F2(y); rows.Rotation[2].Text = F2(z); }
        finally { stretchSync = false; }
        CommitStretchRotation();
    }

    /// <summary>The section frame turned to put its normal on <paramref name="normal"/> (world, any length): as a ring turn about the
    /// section centre.</summary>
    internal bool CliStretchNormal(Vector3 normal)
    {
        if (stretchFrame is not { } frame || !(normal.Length() > 1e-6f) || !float.IsFinite(normal.Length())) return false;
        var n = Vector3.Normalize(normal);
        TurnStretch(LocalStretchMath.Basis(frame, new(n.X, n.Y, n.Z)), CurrentStretch);
        StretchChanged();
        return true;
    }

    /// <summary>The side that grows, as dragging that arrow: +1 past the section end, -1 before the section start.</summary>
    internal void CliStretchSide(int side)
    {
        stretchSide = side >= 0 ? 1 : -1;
        StretchChanged();
    }

    internal async Task<KernelResult> CliApplyStretchAsync()
    {
        if (applyStretchButton is not { IsEnabled: true })
            return new(ErrorCode.InvalidArgument, StretchRequest(out var refusal) is null && refusal is not null ? LocalText.Get(refusal)
                : stretchValidation?.Text is { Length: > 0 } shown ? shown : "Apply is not available.");
        ModelEditOperation = ApplyStretchAsync();
        await ModelEditOperation;
        if (stretchApplied is { } done) return done.IsSuccess || done.Message is { Length: > 0 } ? done : new(done.ErrorCode, LocalText.Get("The selected object could not be stretched."));
        return new(ErrorCode.Cancelled, StretchToolActive && stretchValidation?.Text is { Length: > 0 } text ? text : LocalText.Get("The model changed before the stretch was applied; nothing was stretched."));
    }
}
