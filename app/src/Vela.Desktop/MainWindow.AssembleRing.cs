using System.Globalization;
using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Vela.Application;
using Vela.Application.Measure;
using Vela.Contracts;
using Vela.Rendering;

namespace Vela.Desktop;

// The assemble tool as Bambu also has: the turn ring of "Rotate around center" (shown while face assembly has two parallel faces on
// two volumes; centred on face 2 with its normal; the grabber rests on face 2's longer side; a drag turns face 2's part or object live
// and commits once at the end, one undo step; the panel's box shows the degrees turned so far; the cursor tip "Z: +-a.bc" relative to
// upright); and the history of the tool's session: entering and leaving are marks; leaving folds the session's moves into one step; an
// undo below the entry closes the tool, an undo that goes back over a folded session reopens it with its selection, a redo from there
// closes it again.
public sealed partial class MainWindow
{
    /// <summary>The drag of the ring that runs: face 2 as it started, what moves, the degrees turned so far.</summary>
    private sealed class AssembleDrag(MeasureItem face, Func<RenderMesh, bool> moves)
    {
        public MeasureItem Face { get; } = face;
        public Func<RenderMesh, bool> Moves { get; } = moves;
        public double Degrees { get; set; }
    }

    private AssembleDrag? assembleDrag;
    /// <summary>The ring drag's live turn, drawn over the shown scene; nothing committed.</summary>
    private (Func<RenderMesh, bool> Moves, double[] World)? assembleDragPreview;
    private TextBox? assembleRotateBox;
    private SceneDocument.HistoryMark? assembleEntryMark, assembleActionMark;
    private SceneSelection? assembleActionSelection;
    /// <summary>The last folded session: the state before its first move, the selection then, the mode.</summary>
    private (object? State, SceneSelection Selection, AssemblyMode Mode)? assembleReopen, assembleViewReopen;
    /// <summary>The session runs in the assembly view: its steps are the assembly stack's.</summary>
    private bool assembleInView;
    private int assembleEntryViewCount;
    /// <summary>In the assembly view: the assembly stack's depth and the view's step count before the session's first move.</summary>
    private (int Assembly, int View)? assembleViewMark;
    private bool assembleReopening, assembleReopened;
    private (MeshData Mesh, int Plane, PlanarObbResult? Obb)? assembleObbCache;
    private Border? assembleTip;
    private TextBlock? assembleTipText;
    private DateTime assembleTipSince;
    private DispatcherTimer? assembleTipTimer;
    private Point? assemblePointer;
    private Canvas? assembleLayer;
    private bool assembleRingWired;

    /// <summary>1.2 x the width of "-100.00" in the panel's font (as Bambu m_input_size_max).</summary>
    private static double AssembleInputWidth => 1.2 * new FormattedText("-100.00", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
        new Typeface(ShellStyles.SourceFont), GizmoFontSize, Brushes.Black).Width;

    /// <summary>The ring drag that runs (tests).</summary>
    internal double? AssembleDragDegrees => assembleDrag?.Degrees;

    private void WireAssembleRing(Canvas layer)
    {
        assembleLayer = layer;
        // As Bambu GLCanvas3D::Tooltip::render: dark 0.13 at 0.94, white text, padding 8, no border or rounding, 16 below the pointer,
        // kept in the view, shown 500 ms after it has text
        assembleTipText = new TextBlock { Name = "AssembleCursorTipText", Foreground = Brushes.White, FontSize = GizmoFontSize };
        assembleTip = new Border { Name = "AssembleCursorTip", Child = assembleTipText, Padding = new Thickness(8), IsHitTestVisible = false, IsVisible = false,
            Background = new SolidColorBrush(Color.FromArgb((byte)(0.94 * 255), 33, 33, 33)) };
        layer.Children.Add(assembleTip);
        if (assembleRingWired) return;
        assembleRingWired = true;
        viewport.AssembleRingDragStarted += OnAssembleRingDragStarted;
        viewport.AssembleRingTurned += OnAssembleRingTurned;
        viewport.AssembleRingDragEnded += OnAssembleRingDragEnded;
        viewport.AssembleRingHoverChanged += () => { if (!AssembleActive) return; UpdateMeasureHover(); RefreshAssembleTip(); };
        viewport.AddHandler(PointerMovedEvent, (_, e) => { assemblePointer = e.GetPosition(viewport); RefreshAssembleTip(); }, RoutingStrategies.Bubble, handledEventsToo: true);
        viewport.AddHandler(PointerExitedEvent, (_, _) => { assemblePointer = null; RefreshAssembleTip(); }, RoutingStrategies.Direct | RoutingStrategies.Bubble, handledEventsToo: true);
    }

    // ---- the ring ----

    /// <summary>Face assembly, two planes on two volumes, parallel.</summary>
    private bool AssembleRingEnabled => AssembleActive && assembleMode == AssemblyMode.FaceFace && AssembleTwoVolumes
        && measureSelection.First!.Feature.Type == MeasureFeatureType.Plane && measureSelection.Second!.Feature.Type == MeasureFeatureType.Plane
        && AssembleAction().CanAroundCenterOfFaces;

    /// <summary>The frame on face 2 and, when not dragging, the grabber on face 2's longer side (without one the angle stays).</summary>
    private void RefreshAssembleRing()
    {
        if (!AssembleRingEnabled) { if (viewport.AssembleRing is not null) viewport.SetAssembleRing(null, 0); return; }
        var face = measureSelection.Second!;
        var (c, x, y, z) = AssemblyActions.RingFrame(face.Feature);
        var rest = AssembleRestAngle(face) ?? viewport.AssembleRingAngle;
        viewport.SetAssembleRing(new RotateRingFrame(c.ToVector3(), x.ToVector3(), y.ToVector3(), z.ToVector3()), rest);
    }

    /// <summary>The minimum area rectangle of face 2's facets in the part's own coordinates, the major axis turned by the part's world
    /// transform, its angle in the ring's frame.</summary>
    private double? AssembleRestAngle(MeasureItem face)
    {
        if (ShownMeshOf(face.Volume) is not { } mesh) return null;
        FeatureCacheEntry? entry;
        lock (surfaceFeatureCache) surfaceFeatureCache.TryGetValue(new FeatureMeshKey(mesh), out entry);
        if (entry?.Features is not { } features) return null;
        var plane = face.Feature.GetPlane().Index;
        if (plane < 0 || plane >= features.PlaneCount) return null;
        PlanarObbResult? obb;
        if (assembleObbCache is { } cached && ReferenceEquals(cached.Mesh, mesh.Mesh) && cached.Plane == plane) obb = cached.Obb;
        else
        {
            var v = mesh.Mesh.Vertices.AsSpan();
            var vertices = new Vec3d[v.Length / 3];
            for (var i = 0; i < vertices.Length; i++) vertices[i] = new(v[i * 3], v[i * 3 + 1], v[i * 3 + 2]);
            var indices = mesh.Mesh.Indices.AsSpan().ToArray().Select(i => (int)i).ToArray();
            obb = PlanarObb.MinAreaObb(vertices, indices, features.PlaneFacets(plane));
            assembleObbCache = (mesh.Mesh, plane, obb);
        }
        if (obb is not { } o) return null;
        var t = mesh.Transform;
        var a = o.MajorAxis;
        var world = new Vec3d(t[0] * a.X + t[1] * a.Y + t[2] * a.Z, t[4] * a.X + t[5] * a.Y + t[6] * a.Z, t[8] * a.X + t[9] * a.Y + t[10] * a.Z);
        return AssemblyActions.RestAngle(face.Feature, world);
    }

    /// <summary>The drag starts from 0 degrees; the move it makes is committed once at its end.</summary>
    private void OnAssembleRingDragStarted()
    {
        if (!AssembleRingEnabled || busy || closing || measureSelection.Second is not { } face) return;
        var same = AssembleSameObject;
        var (o, i, v) = (face.Volume.Object, face.Volume.Instance, face.Volume.Volume);
        Func<RenderMesh, bool> moves = same ? m => m.ObjectIndex == o && m.VolumeIndex == v : m => m.ObjectIndex == o && m.InstanceIndex == i;
        assembleDrag = new AssembleDrag(face, moves);
        RefreshAssembleRotateBox(); RefreshAssembleTip();
    }

    /// <summary>Each change of the ring's angle turns face 2's part or object about face 2's normal through its centre, live (no
    /// snapshot), and adds to the degrees shown.</summary>
    private void OnAssembleRingTurned(double radians)
    {
        if (assembleDrag is not { } drag || !AssembleActive) return;
        drag.Degrees += radians * 180 / Math.PI;
        assembleDragPreview = (drag.Moves, AssemblyActions.AroundCenterOfFace(drag.Face.Feature, drag.Degrees));
        ShowPendingTransforms(refreshTools: false);
        RefreshAssembleRotateBox(); RefreshAssembleTip();
    }

    /// <summary>The turn is committed, the features stay selected, the box back to 0.</summary>
    private void OnAssembleRingDragEnded()
    {
        if (assembleDrag is not { } drag) return;
        assembleDrag = null;
        assembleDragPreview = null;
        ShowPendingTransforms(refreshTools: false);
        var degrees = drag.Degrees;
        if (AssembleActive && Math.Abs(degrees) > 1e-9) AssembleMove((_, f2, _) => AssemblyActions.AroundCenterOfFace(f2, degrees), TransformDrop.Rotate);
        RefreshAssembleRotateBox(); RefreshAssembleTip();
    }

    /// <summary>The box shows the degrees a drag has turned, else 0.00; a box being edited keeps its text.</summary>
    private void RefreshAssembleRotateBox()
    {
        if (assembleRotateBox is not { } box || box.IsKeyboardFocusWithin) return;
        var text = (assembleDrag?.Degrees ?? 0).ToString("0.00", CultureInfo.InvariantCulture);
        box.Text = text; box.Tag = text;
    }

    /// <summary>The tooltip at the pointer while the grabber is hovered or held.</summary>
    internal string? AssembleCursorTipText() =>
        AssembleActive && viewport.AssembleRing is not null && viewport.AssembleRingActive ? AssemblyActions.RingTooltip(viewport.AssembleRingAngle) : null;

    private void RefreshAssembleTip()
    {
        if (assembleTip is not { } tip || assembleTipText is not { } text || assembleLayer is not { } layer) return;
        var content = assemblePointer is null ? null : AssembleCursorTipText();
        if (content is null) { tip.IsVisible = false; assembleTipSince = default; return; }
        if (assembleTipSince == default) assembleTipSince = DateTime.UtcNow;
        text.Text = content;
        var waited = DateTime.UtcNow - assembleTipSince;
        if (waited < TimeSpan.FromMilliseconds(500))
        {   // drawn hidden until the delay has passed (alpha 0.01)
            tip.IsVisible = false;
            assembleTipTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Background, (_, _) => RefreshAssembleTip());
            assembleTipTimer.Start();
            return;
        }
        assembleTipTimer?.Stop();
        if (viewport.TranslatePoint(assemblePointer!.Value, layer) is not { } at) { tip.IsVisible = false; return; }
        tip.IsVisible = true;
        tip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = tip.DesiredSize;
        Canvas.SetLeft(tip, Math.Clamp(at.X, 0, Math.Max(0, layer.Bounds.Width - size.Width)));
        Canvas.SetTop(tip, Math.Clamp(at.Y + 16, 0, Math.Max(0, layer.Bounds.Height - size.Height)));
    }

    // ---- the session's history ----

    /// <summary>The history at the entry; the moves made in the session are marked from the first one. In the assembly view the
    /// session belongs to the assembly stack (the active stack takes the snapshots).</summary>
    private void EnterAssembleSession()
    {
        assembleInView = AssemblyViewActive;
        assembleEntryMark = assembleInView ? null : editor.Document.MarkHistory();
        assembleEntryViewCount = assemblyViewUndo.Count;
        assembleActionMark = null; assembleActionSelection = null; assembleViewMark = null;
        assembleReopened = assembleReopening; assembleReopening = false;
        assembleDrag = null; assembleDragPreview = null;
        assembleObbCache = null;
    }

    /// <summary>The session's first move marks the history it goes to.</summary>
    private void MarkAssembleAction()
    {
        assembleActionSelection ??= editor.Selection;
        if (assembleInView) assembleViewMark ??= ((assemblyModelMode ? editor.AssemblyModelHistoryDepth : editor.AssemblyHistoryDepth), assemblyViewUndo.Count);
        else assembleActionMark ??= editor.Document.MarkHistory();
    }

    /// <summary>The session's moves become one undo step (the state before the first one is kept).</summary>
    private void LeaveAssembleSession()
    {
        if (assembleDrag is not null || assembleDragPreview is not null) { assembleDrag = null; assembleDragPreview = null; ShowPendingTransforms(refreshTools: false); }
        viewport.SetAssembleRing(null, 0);
        assembleRotateBox = null;
        if (assembleTip is not null) assembleTip.IsVisible = false;
        var selection = assembleActionSelection ?? editor.Selection;
        if (assembleInView)
        {
            // the view's own list holds one entry per assembly step: the session's entries become one, as its assembly steps do
            if (assembleViewMark is { } m && assemblyViewUndo.Count > m.View && assemblyViewUndo.Skip(m.View).All(x => x) && (assemblyModelMode ? editor.FoldAssemblyModelHistorySince(m.Assembly) : editor.FoldAssemblyHistorySince(m.Assembly)))
            {
                assemblyViewUndo.RemoveRange(m.View, assemblyViewUndo.Count - m.View);
                assemblyViewUndo.Add(true);
                assembleViewReopen = (PeekAssemblyStack(), selection, assembleMode);
            }
        }
        else if (assembleActionMark is { } mark && editor.Document.HasStepsSince(mark) && editor.Document.FoldHistorySince(mark))
            assembleReopen = (editor.Document.PeekUndoState(), selection, assembleMode);
        assembleEntryMark = assembleActionMark = null; assembleActionSelection = null; assembleViewMark = null;
        assembleReopened = false;
    }

    /// <summary>The newest step of the assembly view's stack: the assembly model's, else the assembly layer's.</summary>
    private object? PeekAssemblyStack() => assemblyModelMode ? editor.PeekAssemblyModelUndo() : editor.PeekAssemblyUndo();

    private enum AssembleHistory { None, Close, Reopen }

    /// <summary>What an undo or redo does to the tool (the gizmo kept in the snapshot they go to is restored). In the assembly view
    /// the steps are the view's (its assembly stack); in the prepare view the document's.</summary>
    private AssembleHistory AssembleHistoryPlan(SceneHistoryCommand command)
    {
        if (AssemblyViewActive)
        {
            var assemblyTop = assemblyViewUndo.Count > 0 && assemblyViewUndo[^1];
            var ontoFolded = assemblyTop && assembleViewReopen is { State: { } folded } && ReferenceEquals(PeekAssemblyStack(), folded);
            if (AssembleActive)
            {
                if (command == SceneHistoryCommand.Undo && assemblyViewUndo.Count > 0 && assemblyViewUndo.Count <= assembleEntryViewCount)
                    return ontoFolded ? AssembleHistory.Reopen : AssembleHistory.Close;
                if (command == SceneHistoryCommand.Redo && assembleReopened && (assembleViewMark is not { } m || assemblyViewUndo.Count <= m.View)) return AssembleHistory.Close;
                return AssembleHistory.None;
            }
            return command == SceneHistoryCommand.Undo && ontoFolded ? AssembleHistory.Reopen : AssembleHistory.None;
        }
        if (AssembleActive)
        {
            var depth = editor.Document.MarkHistory().Depth;
            // below the entry: the snapshot gone back to keeps the gizmo it had: closed, or open when it is a folded session's
            if (command == SceneHistoryCommand.Undo && assembleEntryMark is { } entry && depth <= entry.Depth)
                return assembleReopen is { State: { } folded } && ReferenceEquals(editor.Document.PeekUndoState(), folded) ? AssembleHistory.Reopen : AssembleHistory.Close;
            if (command == SceneHistoryCommand.Redo && assembleReopened && (assembleActionMark is null || !editor.Document.HasStepsSince(assembleActionMark))) return AssembleHistory.Close;
            return AssembleHistory.None;
        }
        if (command == SceneHistoryCommand.Undo && assembleReopen is { State: { } state } && ReferenceEquals(editor.Document.PeekUndoState(), state))
            return AssembleHistory.Reopen;
        return AssembleHistory.None;
    }

    private void AssembleHistoryDone(AssembleHistory plan)
    {
        if (plan == AssembleHistory.Close && AssembleActive) { CloseAssemblyTool(); UpdateAvailability(); return; }
        var reopen = AssemblyViewActive ? assembleViewReopen : assembleReopen;
        if (plan != AssembleHistory.Reopen || reopen is not { } r || closing) return;
        // the snapshot's selection comes back with it (an undo through the engine may have dropped the selection and the tool)
        editor.RestoreSelection(r.Selection);
        if (AssembleActive) return;
        assembleMode = r.Mode;
        assembleReopening = true;
        OpenAssemblyTool(false);
        assembleReopening = false;
    }
}
