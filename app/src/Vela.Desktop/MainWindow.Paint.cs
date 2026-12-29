using System.Globalization;
using System.Collections.Immutable;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Input;
using Avalonia.VisualTree;
using Avalonia.Media;
using Avalonia.Threading;
using Vela.Application;
using Vela.Contracts;
using Vela.Rendering;

namespace Vela.Desktop;

// Color painting (MMU segmentation): circle / sphere brush, height range and fill with a filament slot as colour, erase with
// Shift. A stroke is one Document step; the viewport shows the Document's paint decoded locally, plus the running stroke's part.
// Model-mode scenes only.
public partial class MainWindow
{
    // Brush radius limits as GLGizmoPainterBase CursorRadiusMin / Max; the brush value is the radius.
    internal const float MinimumBrushRadius = 0.4f, MaximumBrushRadius = 8f, DefaultBrushRadius = 1f;
    private Button? paintButton;
    private readonly Dictionary<PaintTarget, Button> annotationButtons = [];
    private PaintTarget paintTarget = PaintTarget.Color;
    private bool paintSphere;
    private bool paintErase;   // only set by tests and the plugin API; the panel has no eraser (Shift erases)
    private PaintTool paintTool = PaintTool.Brush;
    private int paintFilament = 1;
    private ulong paintRecipeStableId;
    private PaintStrokeSession? paintStroke;
    private IReadOnlyList<PaintOverlay> documentOverlays = [];
    private PaintStrokeQueue? paintQueue;
    // The parts as the strokes painted so far leave them, while the Document does not have those strokes yet.
    private ImmutableDictionary<(PaintTarget Target, int Object, int Volume), PaintOverlay> paintedParts = ImmutableDictionary<(PaintTarget, int, int), PaintOverlay>.Empty;
    /// <summary>A stroke is drawn, or strokes wait to be painted or committed.</summary>
    private bool Painting => paintStroke is not null || paintQueue is { Idle: false };
    internal bool PaintModeActive => viewport.PaintMode;
    internal PaintTarget OpenPaintTarget => paintTarget;
    private PaintTarget VisiblePaintTarget => viewport.PaintMode ? paintTarget : PaintTarget.Color;
    internal Task? PaintOperation { get; private set; }

    /// <summary>The strokes made so far are in the Document. One still being drawn ends here: the strokes before it wait behind it.</summary>
    private async Task PaintSettled()
    {
        paintStroke?.End();
        paintStroke = null;
        while (PaintOperation is { IsCompleted: false } painting) await painting;
    }

    private Control CreatePaintButton()
    {
        paintButton = Tool("mmu_segmentation", "Color Painting", size: 32);
        paintButton.Name = "PaintToggle";
        annotationButtons[PaintTarget.Color] = paintButton;
        paintButton.Click += (_, _) => TogglePaintTarget(PaintTarget.Color);
        viewport.SurfacePointer += e => { if (viewport.SurfaceOwner != SurfaceGestureOwner.Decal) OnPaintPointer(e); };
        return paintButton;
    }

    private Control CreateSupportPaintButton() => CreateAnnotationButton(PaintTarget.Support, "toolbar_support", "Support painting");
    private Control CreateSeamPaintButton() => CreateAnnotationButton(PaintTarget.Seam, "toolbar_seam", "Seam painting");
    private Control CreateFuzzySkinPaintButton() => CreateAnnotationButton(PaintTarget.FuzzySkin, "toolbar_fuzzyskin", "Fuzzy skin painting");
    private Control CreateAnnotationButton(PaintTarget target, string icon, string title)
    {
        var button = Tool(icon, title, size: 32); button.Name = target + "PaintToggle";
        annotationButtons[target] = button;
        button.Click += (_, _) => TogglePaintTarget(target);
        return button;
    }
    private string PaintTitle => paintTarget switch { PaintTarget.Support => "Support painting", PaintTarget.Seam => "Seam painting", PaintTarget.FuzzySkin => "Fuzzy skin painting", _ => "Color Painting" };
    private void TogglePaintTarget(PaintTarget target)
    {
        if (viewport.PaintMode && paintTarget == target) { SetPaintMode(false); return; }
        SetPaintMode(false); paintTarget = target; paintRecipeStableId = 0; paintErase = false;
        paintFilament = target == PaintTarget.Color ? 2 : 1;   // colour painting starts on the second filament (GLGizmoMmuSegmentation::on_set_state)
        SetPaintMode(true); RefreshPaint();
    }

    // Called before selection shortcuts: Escape cancels the transient paint, then exits the tool. Digits choose the colour painting's
    // filament and letters the tool, as Bambu Studio.
    private bool TryHandlePaintKey(KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None || !PaintModeActive || !IsPresentationActive) return false;
        var digit = e.Key is >= Key.D0 and <= Key.D9 ? e.Key - Key.D0 : e.Key is >= Key.NumPad0 and <= Key.NumPad9 ? e.Key - Key.NumPad0 : -1;
        var tool = PaintToolOfLetter(e.Key);
        if (e.Key != Key.Escape && digit < 0 && tool is null) return false;
        if (DialogOwner.FocusManager?.GetFocusedElement() is TextBox || e.Source is TextBox
            || e.Source is Visual source && source.GetVisualAncestors().OfType<TextBox>().Any()) return false;
        if (digit >= 0)
        {
            if (paintTarget != PaintTarget.Color) return false;
            e.Handled = true;
            PaintDigit(digit);
            return true;
        }
        if (tool is { } letter)
        {
            // A letter the open tool does not offer goes on to the tool shortcuts (so H closes the fuzzy skin painting).
            if (!PaintToolOffered(letter)) return false;
            e.Handled = true;
            SelectPaintTool(letter);
            return true;
        }
        e.Handled = true; SetPaintMode(false); return true;
    }

    internal void SetPaintMode(bool on)
    {
        if (on && !OpenAfterTransformFlush(() => SetPaintMode(true), afterStrokes: false)) return;
        if (on && !CloseOtherModelTools(ModelToolOwner.Paint, () => SetPaintMode(true))) return;
        if (on && CutToolActive) CloseCutPanel();
        if (on && (!PaintAvailable() || IsPreviewMode)) return;
        if (!on) StopPaintInteraction();
        else
        {
            viewport.CancelMove(); viewport.PaintMode = true;
            // Only the selected object takes strokes.
            viewport.SurfacePickFilter = (o, _, v) => AssemblyModelShown ? AssemblyPaintPickable(o, v, PaintObject(paintTarget)) : PaintObject(paintTarget) == o;
            PreparePaintInAssemblyModel();
        }
        if (paintPanel is not null) paintPanel.IsVisible = on;
        ResetPaintSection();   // the section view starts at 0 with each opening
        viewport.PaintRightButton = paintTarget != PaintTarget.Color;   // support / seam / fuzzy skin paint with the right button too
        viewport.PaintOverhangDegrees = on && paintTarget == PaintTarget.Support ? (float?)PaintHighlightValue : null;
        SelectPaintTool(PaintToolOffered(CurrentPanelTool) ? CurrentPanelTool : PaintPanelTool.Circle);
        foreach (var (target, button) in annotationButtons) MarkPaintToggle(button, on && target == paintTarget);
        RefreshPaintPanelLanguage();
        RefreshPaintSwatches();
        RefreshPaint();
        UpdatePaintHint();
        if (on) PositionPaintPanel();
        RefreshToolView();
    }

    private void StopPaintInteraction()
    {
        CancelCurrentPaintStroke();
        viewport.PaintMode = false;
        viewport.BrushCursor = null;
        HideHeightBottomBox();
    }

    internal const string SingleFilamentPaintHint = "Color painting needs at least two filaments.";
    // Orca enables color painting only with more than one filament.
    private bool PaintFilamentsAvailable() => FilamentChoices().Count > 1;
    private bool PaintAvailable() => IsPresentationActive && !busy && !closing && editor.Meshes.Count > 0 && (paintTarget != PaintTarget.Color || PaintFilamentsAvailable())
        && PaintObject(paintTarget) is not null && EngineReason("paint-stroke", null) is null;

    /// <summary>The object a painting tool works on: support / seam / fuzzy skin need a single full instance, colour painting also
    /// takes parts of one object. Null when the selection does not allow the tool.</summary>
    internal int? PaintObject(PaintTarget target)
    {
        var selection = editor.Selection;
        if (selection.IsEmpty || editor.SceneJson is not { } scene) return null;
        if (AssemblyModelShown) return AssemblyPaintObject(selection);
        if (ModelTransforms.SingleInstance(scene, selection) is { } one) return one.Object;
        if (target == PaintTarget.Color && selection.Mode == Vela.Application.SelectionMode.Volume && selection.Items.All(x => x.VolumeIndex >= 0)
            && selection.Items.Select(x => x.ObjectIndex).Distinct().Count() == 1) return selection.Items[0].ObjectIndex;
        return null;
    }

    /// <summary>Bambu's letter for each painting tool (N colour, L support, P seam, H fuzzy skin).</summary>
    internal static Key PaintShortcut(PaintTarget target) => target switch
    { PaintTarget.Support => Key.L, PaintTarget.Seam => Key.P, PaintTarget.FuzzySkin => Key.H, _ => Key.N };

    private static string PaintToolName(PaintTarget target) => target switch
    { PaintTarget.Support => "Support painting", PaintTarget.Seam => "Seam painting", PaintTarget.FuzzySkin => "Fuzzy skin painting", _ => "Color Painting" };

    /// <summary>The letter keys open and close the painting tools (only an activable tool opens; the open tool's letter closes it).
    /// The open tool's own letters are taken first by <see cref="TryHandlePaintKey"/>.</summary>
    private bool TryHandlePaintShortcut(KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None || IsPreviewMode || closing || !IsPresentationActive
            || DialogOwner.FocusManager?.GetFocusedElement() is TextBox || e.Source is TextBox
            || e.Source is Visual source && source.GetVisualAncestors().OfType<TextBox>().Any()) return false;
        PaintTarget? target = e.Key switch { Key.N => PaintTarget.Color, Key.L => PaintTarget.Support, Key.P => PaintTarget.Seam, Key.H => PaintTarget.FuzzySkin, _ => null };
        if (target is not { } t || !annotationButtons.TryGetValue(t, out var button)) return false;
        if (!(viewport.PaintMode && paintTarget == t) && !button.IsEnabled) return false;
        e.Handled = true;
        TogglePaintTarget(t);
        return true;
    }

    private void RefreshPaint()
    {
        if (paintStroke is not null) return;
        // The overlays are part-local: the same paint on the same meshes needs no new decode and no new upload, whatever moved.
        // Decoding happens off the UI thread when the scene preparation did it first.
        var key = editor.PaintOverlayKey(VisiblePaintTarget);
        var colors = PaintStateColors();
        if (paintedParts.IsEmpty && key.Same(shownOverlayKey) && shownOverlayColors is { } shownColors && shownColors.SequenceEqual(colors)) { RefreshPaintSwatches(); return; }
        documentOverlays = preparedOverlays is { } prepared && key.Same(prepared.Key) ? prepared.Overlays : editor.PaintOverlays(VisiblePaintTarget);
        preparedOverlays = null;
        ShowPaintOverlays();
        if (paintedParts.IsEmpty) { shownOverlayKey = key; shownOverlayColors = colors; }
        RefreshPaintSwatches();
        if (PaintModeActive && paintPanelTool == PaintPanelTool.GapFill) _ = RefreshGapPreviewAsync();
    }

    private PaintOverlayInputs? shownOverlayKey;
    private uint[]? shownOverlayColors;
    private (PaintOverlayInputs Key, IReadOnlyList<PaintOverlay> Overlays)? preparedOverlays;

    private async Task PreparePaintOverlaysAsync()
    {
        if (paintStroke is not null) return;
        var target = VisiblePaintTarget;
        var key = editor.PaintOverlayKey(target);
        if (key.Same(shownOverlayKey)) return;
        var overlays = await Task.Run(() => editor.PaintOverlays(target));
        if (key.Same(editor.PaintOverlayKey(target))) preparedOverlays = (key, overlays);
    }

    private void RefreshPaintAvailability()
    {
        var common = IsPresentationActive && !busy && !closing && editor.Meshes.Count > 0 && !IsPreviewMode;
        foreach (var (target, button) in annotationButtons)
        {
            var selected = PaintObject(target) is not null;
            var available = common && selected && (target != PaintTarget.Color || PaintFilamentsAvailable());
            var open = viewport.PaintMode && target == paintTarget;
            button.IsEnabled = available || open;
            var tip = LocalText.Get(PaintToolName(target)) + " [" + PaintShortcut(target) + "]";
            if (!open && !selected) tip += ":\n" + LocalText.Get("Please select single object.");
            else if (target == PaintTarget.Color && !PaintFilamentsAvailable()) tip += "\n" + LocalText.Get(SingleFilamentPaintHint);
            ToolTip.SetTip(button, tip); ToolTip.SetShowOnDisabled(button, true);
        }
        // A painting tool whose selection no longer allows it closes.
        if (viewport.PaintMode && (IsPreviewMode || editor.Meshes.Count == 0 || paintTarget == PaintTarget.Color && !PaintFilamentsAvailable()
            || PaintObject(paintTarget) is null)) SetPaintMode(false);
        UpdatePaintHint();
    }

    private uint[] PaintStateColors()
    {
        // Support, seam and fuzzy skin as Bambu draws them (GLGizmoPainterBase.hpp enforcers_color 0.627, 0.627, 0.827 and blockers_color
        // 0.823, 0.627, 0.627).
        if (VisiblePaintTarget != PaintTarget.Color) return [0, 0xA0A0D3, 0xD2A0A0];
        var choices = FilamentChoices();
        var colors = new uint[choices.Count == 0 ? 1 : choices.Max(x => x.Index) + 1];
        foreach (var choice in choices) colors[choice.Index] = (uint)choice.Color.R << 16 | (uint)choice.Color.G << 8 | choice.Color.B;
        return colors;
    }

    internal SceneViewport PaintViewport => viewport;

    internal void OnPaintPointer(PaintPointerEvent e)
    {
        if (!IsPresentationActive && e.Kind != PaintPointerKind.Cancel) return;
        var radius = (float)PaintBrushRadius;
        if (e.Kind != PaintPointerKind.Cancel)
            viewport.BrushCursor = e.Hit is { } at && paintPanelTool != PaintPanelTool.GapFill ? paintTool switch
            {
                PaintTool.Brush => new PaintBrushCursor(at.WorldHit, at.WorldNormal, radius, BrushCursorColor(e), Sphere: paintSphere),
                PaintTool.HeightRange => viewport.HeightRangeCursor(at, (float)PaintHeightValue, PaintFilamentColor),
                _ => null
            } : null;
        if (paintTool == PaintTool.HeightRange && e.Kind == PaintPointerKind.Hover) UpdateHeightBottomBox(e);
        if (paintPanelTool == PaintPanelTool.GapFill) return;   // gap fill paints nothing by pointer (its Perform button applies it)
        switch (e.Kind)
        {
            case PaintPointerKind.Down when paintStroke is null && e.Hit is { } viewHit:
                var hit = AssemblyPaintHit(viewHit);
                if (!PaintAccepts()) return;
                if (paintTarget == PaintTarget.Color && paintRecipeStableId != 0 && editor.MixedFilamentPalette is null)
                { RefreshMixedFilamentAvailability(); return; }
                var state = PaintStateFor(e);
                var stroke = AddStroke(turn => new(editor, paintTool, state, radius, PaintStrokeAngle, hit, paintTarget, sphere: paintSphere, height: (float)PaintHeightValue,
                    clip: viewport.PaintClipPlane, overhang: PaintOverhangOnly ? (float)PaintHighlightValue : 0f, turn: turn));
                if (PaintStrokeSession.Dragged(paintTool)) paintStroke = stroke;
                else stroke.End();
                break;
            case PaintPointerKind.Move when paintStroke is not null && e.Hit is { } movedHit:
                paintStroke.Add(AssemblyPaintHit(movedHit));
                break;
            case PaintPointerKind.Up when paintStroke is not null:
                paintStroke.End();
                paintStroke = null;
                break;
            case PaintPointerKind.Cancel:
                CancelCurrentPaintStroke();
                break;
        }
    }

    /// <summary>Whether a press starts a stroke now: earlier strokes on their way do not matter, a slice or another paint operation does.</summary>
    private bool PaintAccepts()
    {
        if (!editor.IsSlicing && (paintQueue is { Idle: false } || PaintOperation is not { IsCompleted: false })) return true;
        UpdatePaintHint();
        return false;
    }

    private PaintStrokeSession AddStroke(Func<Task<bool?>, PaintStrokeSession> create)
    {
        if (paintQueue is null)
        {
            paintQueue = new(editor);
            paintQueue.Failed += result => Dispatcher.UIThread.Post(() =>
            {
                if (!closing) status.Text = result.ErrorCode + ": " + LocalText.Get(result.Message ?? "");
            });
            paintQueue.Committed += () => { if (!closing) NoteAssemblyViewDocumentStep(); };
        }
        var target = paintTarget;
        var first = paintQueue.Idle;
        var stroke = paintQueue.Add(turn =>
        {
            var added = create(turn);
            var before = paintedParts;
            var begun = false;
            added.Updated += overlay => Dispatcher.UIThread.Post(() =>
            {
                if (!begun) { begun = true; before = paintedParts; }
                ShowStrokeOverlay(target, overlay);
            });
            added.Cancelled += () => Dispatcher.UIThread.Post(() =>
            {
                if (!begun || closing || paintQueue.Idle) return;
                paintedParts = before;
                ShowPaintOverlays();
            });
            return added;
        });
        if (first) PaintOperation = FollowPaintAsync(paintQueue.Completion);
        return stroke;
    }

    private void CancelCurrentPaintStroke()
    {
        var stroke = paintStroke; paintStroke = null;
        if (stroke is not null) _ = stroke.CancelAsync();
    }

    /// <summary>The brush's colour, as Bambu (GLGizmoPainterBase::render_cursor_circle / _sphere): blue while the left button paints, red
    /// while the right one does, else black, for colour painting the chosen filament's. Shift does not change it.</summary>
    private uint BrushCursorColor(PaintPointerEvent e) =>
        e.Kind is PaintPointerKind.Down or PaintPointerKind.Move ? e.Right ? 0xFF0000u : 0x0000FFu
        : paintTarget == PaintTarget.Color ? PaintFilamentColor : 0x000000u;

    private uint PaintFilamentColor
    {
        get
        {
            var colors = PaintStateColors();
            return paintFilament < colors.Length ? colors[paintFilament] : 0xFF6B1C;
        }
    }

    private void ShowStrokeOverlay(PaintTarget target, PaintOverlay overlay)
    {
        if (closing || paintQueue is not { Idle: false }) return;
        foreach (var part in overlay.Others.Prepend(overlay))
            paintedParts = paintedParts.SetItem((target, part.ObjectIndex, part.VolumeIndex), part);
        ShowPaintOverlays();
    }

    private void ShowPaintOverlays()
    {
        var target = VisiblePaintTarget;
        var painted = paintedParts.Where(x => x.Key.Target == target).ToArray();
        var overlays = painted.Length == 0 ? documentOverlays
            : [.. documentOverlays.Where(x => !paintedParts.ContainsKey((target, x.ObjectIndex, x.VolumeIndex))), .. painted.Select(x => x.Value)];
        viewport.SetPaintOverlays(ViewPaintOverlays(overlays), PaintStateColors()); shownOverlayKey = null;
    }

    /// <summary>When every stroke is in the Document: what depends on the paint follows once, not after each stroke.</summary>
    private async Task FollowPaintAsync(Task strokes)
    {
        await strokes;
        if (closing || paintQueue is { Idle: false }) return;
        paintStroke = null;   // one still held was dropped with a refused commit
        paintedParts = paintedParts.Clear();
        shownOverlayKey = null;
        RefreshPaint();
        RefreshMixedFilamentAvailability();
        UpdateAvailability();
        SyncAssemblyModelAfterPaint(); RefreshTowerAfterPaint();
    }

    // Paint can add or drop a filament on the plate, so the prime tower placeholder is asked again (the original rebuilds the scene
    // after painting; tower filaments follow ModelVolume::get_extruders, D-TWC-010 §7).
    private void RefreshTowerAfterPaint() => QueueWipeTowerRefresh();

    private async Task ClearAllPaint()
    {
        await PaintSettled();
        if (closing || Painting || !TargetPainted()) return;
        var result = await editor.ClearPaintAsync(PaintObject(paintTarget), target: paintTarget);
        if (!result.IsSuccess) status.Text = result.ErrorCode + ": " + LocalText.Get(result.Message ?? "");
        RefreshPaint();
        if (result.IsSuccess) RefreshTowerAfterPaint();
        UpdateAvailability();
    }

    /// <summary>CLI object.paint_set: a part's colour paint set triangle by triangle as one undoable step, shown like the end of
    /// a stroke. States above the last filament the paint tool offers are refused.</summary>
    internal async Task<KernelResult<bool>> CliSetPaintStatesAsync(int objectIndex, int volumeIndex, byte[] states, bool keepZero)
    {
        if (paintStroke is not null || PaintOperation is { IsCompleted: false }) return new(ErrorCode.Busy, false, "A paint stroke is running.");
        var choices = FilamentChoices();
        if (choices.Count < 2) return new(ErrorCode.InvalidArgument, false, SingleFilamentPaintHint);
        await editor.TowersPlaced;
        var task = editor.SetPaintStatesAsync(objectIndex, volumeIndex, states, keepZero, choices.Max(x => x.Index));
        PaintOperation = task;
        var result = await task;
        if (closing) return result;
        if (!result.IsSuccess) status.Text = result.ErrorCode + ": " + LocalText.Get(result.Message ?? "");
        RefreshPaint();
        RefreshMixedFilamentAvailability();
        UpdateAvailability();
        if (result.IsSuccess && result.Value) { SyncAssemblyModelAfterPaint(); RefreshTowerAfterPaint(); }
        return result;
    }

    /// <summary>The current target has painting on some part ("Erase all" is disabled otherwise).</summary>
    private bool TargetPainted() => editor.Document.Snapshot().Paint is { IsEmpty: false } paint && PaintObject(paintTarget) is { } selected
        && paint.Volumes.Any(v => v.Target == paintTarget && v.ObjectIndex == selected);
}
