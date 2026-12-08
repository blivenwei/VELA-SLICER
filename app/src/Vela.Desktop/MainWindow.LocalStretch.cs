using System.Globalization;
using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Application;
using Vela.Contracts;
using Vela.Rendering;

namespace Vela.Desktop;

/// <summary>Local stretch: the toolbar item next to the cut, the object menu row, and in the 3D view a stroke over the model that
/// selects the section as a translucent box (vertical stroke: planes parallel to the bed; otherwise planes upright, the stroke's
/// direction on the bed snapped to the footprint's principal axes or world X / Y). The box's end faces move its planes, the centre
/// arrow or Shift on an end face stretches with a live preview (computed off the UI thread). Apply / Enter runs the engine command
/// behind the centred busy card as one undo step; Cancel / Esc closes without a change. Panel positions are world millimetres along
/// the direction from the object's low end.</summary>
public sealed partial class MainWindow
{
    private static readonly Vector3 StretchEndColor = new(.2f, .45f, 1), StretchSideColor = new(1, .62f, .35f);
    private Button? stretchButton, applyStretchButton;
    private Border? stretchPanel;
    private TextBox? stretchFromInput, stretchToInput, stretchLengthInput, stretchPercentInput;
    private TextBlock? stretchValidation, stretchExtentText, stretchDirectionText;
    private CheckBox? stretchPreviewCheck;
    private LocalStretchFrame? stretchFrame;
    private SceneSelection? stretchSelection;
    private long stretchRevision;
    private LocalStretchDirection stretchDirection = LocalStretchDirection.Up;
    private double stretchA, stretchB, stretchLength;
    private bool stretchSync, stretchCommitting;
    // The text last written into each box by the panel itself: TextChanged arrives later (dispatched), and a write of ours must not be
    // read back as typing (its rounded text would replace the exact value, or overwrite a value typed just before).
    private readonly string?[] stretchWritten = new string?[4];
    // A box whose text does not parse: Apply stays off until it does or the panel rewrites it.
    private readonly bool[] stretchBoxBad = new bool[4];
    // A stroke is being drawn: the preview is off so the stroke picks the model as it is.
    private bool stretchStroking;
    // The stroke's start on the model as it was before the preview (a press on the preview is mapped back), kept for the whole stroke:
    // its later points are picked with the preview off.
    private Vector3? stretchStrokeStart;
    // The preview shown: for each of its triangles (in the order SetDecalSolid draws them) the same triangle on the model before the
    // stretch, world space, 9 floats each; a press on the preview is taken back through it.
    private float[]? stretchShownOriginal;
    private (LocalStretchDirection Direction, double A, double B, double Length)? stretchDragStart;
    private CancellationTokenSource? stretchPreviewCancel;
    private int stretchPreviewVersion;

    private bool StretchToolActive => stretchPanel?.IsVisible == true;

    internal Func<LocalStretchRequest, Task<KernelResult>>? ModelStretcher { get; set; }

    internal (int Hidden, int Vertices)? StretchPreviewShown { get; private set; }

    internal Task StretchPreviewTask { get; private set; } = Task.CompletedTask;

    internal (LocalStretchDirection Direction, double A, double B, double Length, double Percent, string Validation, bool CanApply) StretchPanelState =>
        (stretchDirection, stretchA, stretchB, stretchLength, LocalStretchMath.Percent(stretchA, stretchB, stretchLength), stretchValidation?.Text ?? "", applyStretchButton?.IsEnabled == true);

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
        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(localized.Bind(new TextBlock { FontWeight = FontWeight.SemiBold, FontSize = 18 }, "Local stretch", LocalizedTarget.Text));
        body.Children.Add(localized.Bind(new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = ShellStyles.MutedInk },
            "Drag across the model to select the section. Drag the box's end faces to move them; drag the blue arrow, or Shift-drag an end face, to stretch. The rest keeps its shape. The original stays unchanged until you apply.",
            LocalizedTarget.Text));
        stretchDirectionText = new TextBlock { Name = "LocalStretchDirection", FontWeight = FontWeight.SemiBold };
        body.Children.Add(stretchDirectionText);
        stretchExtentText = new TextBlock { Foreground = ShellStyles.MutedInk, Name = "LocalStretchExtent" };
        body.Children.Add(stretchExtentText);
        TextBox Box(string name, string unit) => new()
        {
            Name = name, MinHeight = 30, MinWidth = 140,
            InnerRightContent = new TextBlock { Text = unit, Foreground = ShellStyles.MutedInk, Margin = new Thickness(8, 0), VerticalAlignment = VerticalAlignment.Center },
        };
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
        var fine = new StackPanel { Spacing = 6 };
        fine.Children.Add(Row("Section start", stretchFromInput)); fine.Children.Add(Row("Section end", stretchToInput));
        fine.Children.Add(Row("New length", stretchLengthInput)); fine.Children.Add(Row("Percentage", stretchPercentInput));
        var expander = new Expander { Name = "LocalStretchFineTune", Content = fine, IsExpanded = false, HorizontalAlignment = HorizontalAlignment.Stretch };
        expander.Header = localized.Bind(new TextBlock(), "Fine-tune (optional)", LocalizedTarget.Text);
        body.Children.Add(expander);
        stretchPreviewCheck = localized.Bind(new CheckBox { Name = "LocalStretchPreview", IsChecked = true }, "Preview", LocalizedTarget.Content);
        stretchPreviewCheck.IsCheckedChanged += (_, _) => UpdateStretchView();
        body.Children.Add(stretchPreviewCheck);
        stretchValidation = new TextBlock { Foreground = ShellStyles.ErrorText, TextWrapping = TextWrapping.Wrap, Name = "LocalStretchValidation" };
        body.Children.Add(stretchValidation);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = TextButton("Cancel", () => { CloseStretchPanel(); UpdateAvailability(); return Task.CompletedTask; }); cancel.Name = "CancelLocalStretch";
        applyStretchButton = TextButton("Apply", () => ModelEditOperation = ApplyStretchAsync()); applyStretchButton.Name = "ApplyLocalStretch";
        actions.Children.Add(cancel); actions.Children.Add(applyStretchButton); body.Children.Add(actions);
        stretchPanel = new Border { Name = "LocalStretchPanel", Child = body, Background = ShellStyles.Surface, BorderBrush = ShellStyles.Outline,
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), Padding = new Thickness(18), Width = 360,
            IsVisible = false };
        viewport.StretchPlaneDragged += OnStretchPlaneDragged;
        viewport.StretchStroked += OnStretchStroke;
        return AnchoredToolPanelLayer("LocalStretchLayer", stretchPanel, () => stretchButton);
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
        stretchFrame = frame; stretchSelection = editor.Selection; stretchRevision = editor.Document.Revision;
        Array.Fill(stretchBoxBad, false); stretchStroking = false; stretchStrokeStart = null;
        stretchPanel!.IsVisible = true;
        viewport.StretchStrokeEnabled = true;
        ChooseStretchDirection(LocalStretchMath.DefaultDirection(frame));
        UpdateAvailability();
    }

    private void CloseStretchPanel()
    {
        if (stretchCommitting) return;
        if (stretchPanel is not null) stretchPanel.IsVisible = false;
        stretchSelection = null; stretchFrame = null; stretchDragStart = null;
        viewport.StretchStrokeEnabled = false;
        viewport.SetStretchPlanes(null);
        ClearStretchPreview();
        if (stretchButton is not null) MarkGizmoButton(stretchButton, false);
        if (!closing) RefreshModelEditAvailability();
    }

    private void ChooseStretchDirection(LocalStretchDirection d)
    {
        if (stretchFrame is not { } frame) return;
        stretchDirection = d;
        (stretchA, stretchB, stretchLength) = LocalStretchMath.Defaults(frame, d);
        ShowStretchDirection();
        WriteStretchBoxes(-1);
        UpdateStretchView();
    }

    private void ShowStretchDirection()
    {
        if (stretchFrame is not { } frame) return;
        var d = stretchDirection;
        if (stretchDirectionText is not null)
            stretchDirectionText.Text = d.Vertical ? LocalText.Get("Direction: vertical (planes parallel to the bed)")
                : string.Format(CultureInfo.CurrentCulture, LocalText.Get("Direction: {0}° on the bed (planes upright)"), Format(d.BedAngle));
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
        }
        finally { stretchSync = false; }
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
        var start = stretchDragStart ??= (stretchDirection, stretchA, stretchB, stretchLength);
        stretchStroking = stroke.Kind == StretchDragKind.Move;
        var from = stretchStrokeStart ?? stroke.Start;
        // Released where it was pressed: no stroke, the section before the press comes back as on Cancel.
        if (stroke.Kind == StretchDragKind.Cancel || stroke.Kind == StretchDragKind.End && stroke.End == stroke.Start)
            (stretchDirection, stretchA, stretchB, stretchLength) = start;
        else
        {
            (double, double, double) s = (from.X, from.Y, from.Z), e = (end.X, end.Y, end.Z);
            if (LocalStretchMath.StrokeDirection(frame, s, e) is { } d)
            {
                stretchDirection = d;
                (stretchA, stretchB, stretchLength) = LocalStretchMath.StrokeSection(frame, d, s, e);
            }
        }
        if (stroke.Kind != StretchDragKind.Move) { stretchDragStart = null; stretchStrokeStart = null; }
        ShowStretchDirection();
        WriteStretchBoxes(-1);
        UpdateStretchView();
    }

    /// <summary>A handle drag: an end face moves its plane (keeping the percentage); the arrow, the blue new end, or Shift on an end
    /// face stretches (the far side moves). Cancel goes back to the values at the press.</summary>
    private void OnStretchPlaneDragged(StretchPlaneDrag drag)
    {
        if (!StretchToolActive || stretchCommitting || stretchFrame is not { } frame) return;
        var start = stretchDragStart ??= (stretchDirection, stretchA, stretchB, stretchLength);
        if (drag.Kind == StretchDragKind.Cancel) (stretchDirection, stretchA, stretchB, stretchLength) = start;
        else
        {
            var (lo, hi) = frame.Range(stretchDirection);
            var extent = hi - lo;
            var percent = LocalStretchMath.Percent(start.A, start.B, start.Length);
            const double gap = .1;
            var stretch = drag.Handle >= 2 || drag.Shift;
            if (stretch)
                stretchLength = Math.Max(drag.Handle == 0 ? start.Length - drag.Delta : start.Length + drag.Delta, LocalStretchProtocol.MinimumLength);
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
    }

    private LocalStretchRequest? StretchRequest(out string? refusal)
    {
        refusal = null;
        if (stretchFrame is not { } frame) return null;
        if (stretchBoxBad.Any(x => x)) { refusal = "Enter finite numbers."; return null; }
        var request = LocalStretchMath.Request(frame, stretchDirection, stretchA, stretchB, stretchLength);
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
        if (stretchValidation is not null) stretchValidation.Text = refusal is null ? "" : LocalText.Get(refusal);
        if (applyStretchButton is not null) applyStretchButton.IsEnabled = request is not null && !busy && !stretchCommitting;
        var shown = LocalStretchMath.Request(frame, stretchDirection, stretchA, stretchB, stretchLength);
        // Values a float cannot hold would make the overlay non-finite: no box then.
        const double drawable = 1e6;
        var box = Math.Abs(shown.From) <= drawable && Math.Abs(shown.To) <= drawable && Math.Abs(shown.Length) <= drawable ? shown : (LocalStretchRequest?)null;
        var preview = request is { } r && stretchPreviewCheck?.IsChecked == true && !stretchStroking ? r : (LocalStretchRequest?)null;
        StartStretchView(frame, box, preview);
    }

    /// <summary>The box and the live preview built on the thread pool, the newest values only (an older build is cancelled); shown on
    /// the UI thread if the tool and the scene are still the same. The preview hides the object's model parts and draws them through
    /// the map; no preview request clears it.</summary>
    private void StartStretchView(LocalStretchFrame frame, LocalStretchRequest? box, LocalStretchRequest? preview)
    {
        stretchPreviewCancel?.Cancel();
        var cancel = stretchPreviewCancel = new CancellationTokenSource();
        var version = ++stretchPreviewVersion;
        var meshes = viewport.SceneMeshes;
        var ct = cancel.Token;
        if (preview is null && StretchPreviewShown is not null) HideStretchPreview();
        StretchPreviewTask = Task.Run(() =>
        {
            StretchPlanes? planes = null;
            if (box is { } b)
            {
                var d = b.Direction;
                var corners = LocalStretchMath.Box(frame, d, b.From, Math.Max(b.To, b.From + .01), ct).Corners.Select(V).ToArray();
                var axis = V((d.X, d.Y, d.Z));
                var push = axis * (float)b.Length;
                StretchPlane Q(int i, int j, int k, int l, Vector3 color) => new(corners[i], corners[j], corners[k], corners[l], color);
                var middle = corners.Aggregate(Vector3.Zero, (s, p) => s + p) / 8;
                planes = new(Q(0, 1, 2, 3, SceneViewport.CutPlaneColor), Q(4, 5, 6, 7, SceneViewport.CutPlaneColor),
                    new(corners[0] + push, corners[1] + push, corners[2] + push, corners[3] + push, StretchEndColor),
                    [Q(0, 1, 5, 4, StretchSideColor), Q(1, 2, 6, 5, StretchSideColor), Q(2, 3, 7, 6, StretchSideColor), Q(3, 0, 4, 7, StretchSideColor)],
                    middle, axis);
            }
            ct.ThrowIfCancellationRequested();
            (int[] Hidden, float[] Vertices, float[] Original)? shownPreview = null;
            if (preview is { } r)
            {
                var built = LocalStretchMath.Preview(meshes, frame, r, ct).Where(x => x.Mesh.IsModelPart).ToArray();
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
            if (shownPreview is not { } p) { HideStretchPreview(); return; }
            viewport.SetMeshPreview(p.Hidden.ToDictionary(i => i, _ => (Matrix4x4?)null), null);
            viewport.SetDecalSolid(new(p.Vertices, [], [], [Matrix4x4.Identity]));
            stretchShownOriginal = p.Original;
            viewport.PaintOverlaySuppressed = true;
            StretchPreviewShown = (p.Hidden.Length, p.Vertices.Length / Vela.Rendering.SceneGeometry.Stride);
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.FromCurrentSynchronizationContext());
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

    private async Task ApplyStretchAsync()
    {
        if (busy || closing || stretchCommitting || !StretchToolActive || StretchRequest(out _) is not { } request) return;
        if (!(await PrepareWorkspaceNavigationAsync()).IsSuccess) return;
        if (busy || closing || stretchCommitting || !StretchToolActive) return;
        if (stretchRevision != editor.Document.Revision || stretchSelection != editor.Selection) { CloseStretchPanel(); return; }
        stretchCommitting = true; busy = true; UpdateAvailability();
        KernelResult result;
        try { result = await SceneWorkAsync("Stretching model…", () => (ModelStretcher ?? (r => editor.LocalStretchAsync(r)))(request)); }
        catch (Exception ex) { result = new(ErrorCode.InternalError, ex.Message); }
        finally { busy = false; stretchCommitting = false; }
        if (closing) return;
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

    internal async Task<KernelResult> CliApplyStretchAsync()
    {
        if (applyStretchButton is not { IsEnabled: true }) return new(ErrorCode.InvalidArgument, stretchValidation?.Text is { Length: > 0 } text ? text : "Apply is not available.");
        ModelEditOperation = ApplyStretchAsync();
        await ModelEditOperation;
        return StretchToolActive ? new(ErrorCode.InvalidArgument, stretchValidation?.Text ?? "") : new(ErrorCode.Success);
    }
}
