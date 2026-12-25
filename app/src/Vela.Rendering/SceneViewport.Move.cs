using System.Numerics;
using Avalonia;
using Avalonia.OpenGL;
using Vela.Contracts;

namespace Vela.Rendering;

// Moving objects and the prime tower placeholder in the Prepare view, as Lix's GLCanvas3D::on_mouse:
// - a left press on a model selects it and arms a move; a press on a model that was not selected moves only after a 5 px threshold;
// - dragging moves the selection on the plane z = start z, or in a side view (camera forward z ~ 0) parallel to the screen; only
//   while the pressed model is still selected; the selection's top stays above the bed (SINKING_MIN_Z_THRESHOLD 0.05);
// - the moved meshes are drawn displaced until the engine's result replaces the scene; the left button up after a drag reports
//   the displacement; Shift + press does not move (rectangle selection in Lix);
// - a volume partly inside the print volume is shaded outside it (as check_outside_state), also while dragging;
// - the tower placeholders, one per plate (one body slab per plate filament along Y, the brim slab, filament colours at alpha 0.66,
//   drawn transparent), are picked and dragged like a model; the picked one becomes the current tower; its box with the brim is kept
//   1 mm inside its plate's bed; the drop reports the new tower corner (world; the owner writes that plate's wipe_tower_x / wipe_tower_y
//   item). They are not drawn in the preview.
public sealed partial class SceneViewport
{
    private const double MoveThreshold = 5;
    private const float SinkingMinZ = 0.05f, SceneEpsilon = 1e-4f, TowerMargin = 1f, TowerAlpha = 0.66f;
    private bool moveArmed, moveRequiresThreshold, moveRejected, moveRejectRaised, moved, towerMove;
    private (int Object, int Instance, int Volume) moveTarget;
    private Vector3 moveStart, moveOffset, towerOffset;
    // A dropped tower stays drawn where it was dropped until the owner shows the placeholder for its new corner
    // (SetWipeTower): towerDropOffset is that drop, towerDragBase the offset a drag started from (a second drag while the
    // first drop is still being applied continues from where the tower is drawn).
    private Vector3 towerDropOffset, towerDragBase;
    private bool[] movingMeshes = [];
    private Point moveStartPixel;
    private (Vector3 Minimum, Vector3 Maximum)[] meshBounds = [];
    private byte[] meshPartlyInside = [];
    private int moveOffsetLocation = -1, outsideCheckLocation = -1, printBoxLocation = -1, printZLocation = -1, alphaLocation = -1;
    private unsafe delegate* unmanaged<int, float, void> glUniform1f;
    private unsafe delegate* unmanaged<int, float, float, void> glUniform2f;
    private unsafe delegate* unmanaged<int, float, float, float, void> glUniform3f;
    private unsafe delegate* unmanaged<int, float, float, float, float, void> glUniform4f;

    /// <summary>A left drag on a selected model moves the selection (the Prepare view of a model scene; off for a complete project or
    /// while an operation runs).</summary>
    public bool MoveEnabled { get; set; }
    /// <summary>As Bambu canvas_drag_to_move: off, a left drag on a model only selects, unless the Move tool is open.</summary>
    public bool DragToMove { get; set; } = true;
    private bool DragMoveAllowed => DragToMove || transformMode == TransformGizmoMode.Move;
    /// <summary>Left button up after dragging the selection: the world displacement (mm). The meshes stay drawn displaced until the
    /// next scene (SetScene) or <see cref="CancelMove"/>.</summary>
    public event Action<Vector3>? SelectionMoveFinished;
    public event Action? MoveUnavailable;
    public event Action? WipeTowerPicked;
    /// <summary>The prime tower placeholder dropped after a drag: its new corner on the plate (wipe_tower_x / wipe_tower_y).</summary>
    public event Action<double, double>? WipeTowerMoved;
    public CameraBounds? BedBounds => bedBounds;
    public Vector3 MoveOffset => moveOffset;
    public IReadOnlyList<bool> MeshesPartlyInside { get { lock (paintGate) return meshPartlyInside.Select(x => x != 0).ToArray(); } }

    private static (Vector3, Vector3)[] MeshBounds(IReadOnlyList<RenderMesh> meshes)
    {
        var result = new (Vector3, Vector3)[meshes.Count];
        for (var m = 0; m < meshes.Count; m++)
        {
            Vector3 lo = new(float.MaxValue), hi = new(float.MinValue);
            var v = meshes[m].Mesh.Vertices;
            for (var i = 0; i + 2 < v.Length; i += 3) { var p = MeshPicker.Transform(v.AsSpan(i, 3), meshes[m].Transform); lo = Vector3.Min(lo, p); hi = Vector3.Max(hi, p); }
            result[m] = (lo, hi);
        }
        return result;
    }

    /// <summary>As BuildVolume::volume_state_bbox for a rectangular bed, bottom ignored, box inflated by SceneEpsilon; a sinking volume
    /// is tested above the bed only. Colliding = partly inside.</summary>
    internal static bool PartlyInside(Vector3 minimum, Vector3 maximum, CameraBounds bed, float printableHeight)
    {
        if (maximum.Z <= 0) return false;
        var lo = new Vector3(minimum.X, minimum.Y, Math.Max(minimum.Z, 0));
        float bx0 = bed.Minimum.X - SceneEpsilon, by0 = bed.Minimum.Y - SceneEpsilon, bx1 = bed.Maximum.X + SceneEpsilon, by1 = bed.Maximum.Y + SceneEpsilon;
        var top = printableHeight > 0 ? printableHeight + SceneEpsilon : float.MaxValue;
        var contained = lo.X >= bx0 && lo.Y >= by0 && maximum.X <= bx1 && maximum.Y <= by1 && maximum.Z <= top;
        var intersects = lo.X <= bx1 && maximum.X >= bx0 && lo.Y <= by1 && maximum.Y >= by0 && lo.Z <= top;
        return !contained && intersects;
    }

    private void UpdateOutsideState()
    {
        lock (paintGate)
        {
            var flags = new byte[meshBounds.Length];
            if (bedBounds is { } bed)
                for (var m = 0; m < flags.Length; m++)
                    // Model parts only (as 2.4.1 shader_outside_printer_detection_enabled = is_model_part).
                    flags[m] = (byte)((m >= scene.Count || scene[m].IsModelPart) && ShownBounds(m, withOffset: true) is { } shown && PartlyInside(shown.Minimum, shown.Maximum, bed, printableHeight) ? 1 : 0);
            meshPartlyInside = flags;
        }
    }

    private unsafe void SetSceneUniforms(GlInterface gl)
    {
        if (glUniform1f == null) glUniform1f = (delegate* unmanaged<int, float, void>)gl.GetProcAddress("glUniform1f");
        if (glUniform2f == null) glUniform2f = (delegate* unmanaged<int, float, float, void>)gl.GetProcAddress("glUniform2f");
        if (glUniform3f == null) glUniform3f = (delegate* unmanaged<int, float, float, float, void>)gl.GetProcAddress("glUniform3f");
        if (glUniform4f == null) glUniform4f = (delegate* unmanaged<int, float, float, float, float, void>)gl.GetProcAddress("glUniform4f");
        if (glUniform1f != null && alphaLocation >= 0) glUniform1f(alphaLocation, 1);
        ApplyPaintSection(overlay: false);
        // The bed box inflated by SceneEpsilon, z 0 .. printable height.
        if (bedBounds is { } bed && glUniform4f != null && glUniform2f != null && printBoxLocation >= 0 && printZLocation >= 0)
        {
            glUniform4f(printBoxLocation, bed.Minimum.X - SceneEpsilon, bed.Minimum.Y - SceneEpsilon, bed.Maximum.X + SceneEpsilon, bed.Maximum.Y + SceneEpsilon);
            glUniform2f(printZLocation, 0, printableHeight > 0 ? printableHeight : float.MaxValue);
        }
        SetOutsideCheck(false); UniformMoveOffset(Vector3.Zero);
        UniformTransformPreview(gl, false);
    }
    private unsafe void SetOutsideCheck(bool on) { if (glUniform1i != null && outsideCheckLocation >= 0) glUniform1i(outsideCheckLocation, on && bedBounds is not null ? 1 : 0); }
    private unsafe void UniformMoveOffset(Vector3 offset) { if (glUniform3f != null && moveOffsetLocation >= 0) glUniform3f(moveOffsetLocation, offset.X, offset.Y, offset.Z); }

    internal void PrimePickFrame()
    {
        var (width, height) = PixelViewport();
        Volatile.Write(ref pickFrame, new(Camera.CreateFrame(ClippingBounds(), width, height), width, height));
    }
    public Point? ProjectToViewport(Vector3 world)
    {
        if (Volatile.Read(ref pickFrame) is not { } frame) return null;
        var clip = Vector4.Transform(new Vector4(world, 1), frame.Frame.View * frame.Frame.Projection);
        if (!float.IsFinite(clip.W) || clip.W <= 0 || !float.IsFinite(clip.X) || !float.IsFinite(clip.Y)) return null;
        var scale = (VisualRoot as Avalonia.Controls.TopLevel)?.RenderScaling ?? 1;
        return new Point((clip.X / clip.W + 1) * .5 * frame.Width / scale, (1 - clip.Y / clip.W) * .5 * frame.Height / scale);
    }

    /// <summary>The world ray under a view point (DIPs); null before the first frame.</summary>
    public PickRay? RayAt(Point position) => PickRayAt(position);

    private PickRay? PickRayAt(Point position)
    {
        if (Volatile.Read(ref pickFrame) is not { } frame) return null;
        var scale = (VisualRoot as Avalonia.Controls.TopLevel)?.RenderScaling ?? 1;
        return MeshPicker.CreateRay(frame.Frame.View, frame.Frame.Projection, new((float)(position.X * scale), (float)(position.Y * scale)), frame.Width, frame.Height);
    }

    private bool MeshSelected((int Object, int Instance, int Volume) target)
    {
        lock (paintGate)
            for (var m = 0; m < scene.Count && m < selectedMeshes.Length; m++)
                if (selectedMeshes[m] && scene[m].ObjectIndex == target.Object && scene[m].InstanceIndex == target.Instance && scene[m].VolumeIndex == target.Volume) return true;
        return false;
    }
    private bool MeshSelected(PaintHit hit) => MeshSelected((hit.ObjectIndex, hit.InstanceIndex, hit.VolumeIndex));

    private void ArmMove(PaintHit hit, Point position, bool requiresThreshold, bool shift)
    {
        if (shift || showToolpaths || !DragMoveAllowed) return;
        moveArmed = true; towerMove = false; moved = false; moveRejectRaised = false;
        moveRejected = !MoveEnabled;
        moveRequiresThreshold = requiresThreshold;
        moveTarget = (hit.ObjectIndex, hit.InstanceIndex, hit.VolumeIndex);
        moveStart = hit.WorldHit; moveStartPixel = position;
    }

    private void ArmTowerMove(Vector3 world, Point position, bool requiresThreshold)
    {
        if (showToolpaths || !DragMoveAllowed) return;
        moveArmed = true; towerMove = true; moved = false; moveRejectRaised = false;
        towerDragBase = towerOffset;
        moveRejected = !MoveEnabled;
        moveRequiresThreshold = requiresThreshold;
        moveStart = world; moveStartPixel = position;
    }

    private bool MoveDragged(Point position)
    {
        if (!moveArmed) return false;
        if (moveRequiresThreshold)
        {
            if (Math.Abs(position.X - moveStartPixel.X) <= MoveThreshold && Math.Abs(position.Y - moveStartPixel.Y) <= MoveThreshold) return true;
            moveRequiresThreshold = false;
        }
        if (moveRejected)
        {
            if (!moveRejectRaised) { moveRejectRaised = true; MoveUnavailable?.Invoke(); }
            return true;
        }
        if (!towerMove && !MeshSelected(moveTarget)) return true;
        if (PickRayAt(position) is not { } ray || Volatile.Read(ref pickFrame) is not { } frame) return true;
        var view = frame.Frame.View;
        Vector3 right = new(view.M11, view.M21, view.M31), up = new(view.M12, view.M22, view.M32), backward = new(view.M13, view.M23, view.M33);
        Vector3 current;
        if (Math.Abs(backward.Z) < 1e-4)
        {
            var hit = ray.Origin + Vector3.Dot(moveStart - ray.Origin, ray.Direction) / ray.Direction.LengthSquared() * ray.Direction;
            var along = hit - moveStart;
            current = moveStart + Vector3.Dot(along, right) * right + Vector3.Dot(along, up) * up;
        }
        else
        {
            if (Math.Abs(ray.Direction.Z) < 1e-9) return true;
            var t = (moveStart.Z - ray.Origin.Z) / ray.Direction.Z;
            current = ray.Origin + ray.Direction * t;
        }
        var delta = current - moveStart;
        if (!float.IsFinite(delta.X) || !float.IsFinite(delta.Y) || !float.IsFinite(delta.Z)) return true;
        moved = true; leftDragged = true;
        if (towerMove) towerOffset = ClampTower(towerDragBase + new Vector3(delta.X, delta.Y, 0));
        else
        {
            if (SelectionBounds is { } box && box.Maximum.Z + delta.Z < SinkingMinZ) delta.Z = SinkingMinZ - box.Maximum.Z;
            SetMoveOffset(delta, lines: true);
        }
        RequestNextFrameRendering();
        return true;
    }

    private void SetMoveOffset(Vector3 delta, bool lines)
    {
        lock (paintGate)
        {
            if (moveOffset == Vector3.Zero && delta != Vector3.Zero) movingMeshes = selectedMeshes.ToArray();
            moveOffset = delta;
        }
        if (lines) RefreshSelectionLines();
        UpdateOutsideState();
    }

    private void MoveReleased()
    {
        if (!moveArmed) return;
        moveArmed = false;
        if (!moved || moveRejected) return;
        if (towerMove)
        {
            towerDropOffset = towerOffset;
            if (wipeTower is { } tower) WipeTowerMoved?.Invoke(tower.X + towerOffset.X, tower.Y + towerOffset.Y);
        }
        else SelectionMoveFinished?.Invoke(moveOffset);
    }

    private void MoveCaptureLost()
    {
        if (!moveArmed) return;
        moveArmed = false;
        if (moved) EndMove();
    }

    /// <summary>As Lix's arrow keys: the selection drawn displaced by a further <paramref name="delta"/>; the owner commits
    /// <see cref="MoveOffset"/> on the key up.</summary>
    public void NudgeSelection(Vector3 delta)
    {
        if (!MoveEnabled || SelectionBounds is null || moveArmed) return;
        SetMoveOffset(moveOffset + delta, lines: true);
        RequestNextFrameRendering();
    }

    public void CancelMove() => EndMove();

    /// <summary>The drag offset is folded into the pending matrices by the owner: the offset and the moving set clear without redrawing
    /// the box in between (the owner sets the pending matrices next, in the same UI turn).</summary>
    public void ClearMoveOffset()
    {
        moveArmed = moved = false;
        lock (paintGate) { moveOffset = Vector3.Zero; movingMeshes = []; }
    }

    private void EndMove()
    {
        moveArmed = moved = false;
        towerOffset = towerDropOffset;
        var hadOffset = moveOffset != Vector3.Zero;
        lock (paintGate) { moveOffset = Vector3.Zero; movingMeshes = []; }
        if (hadOffset) RefreshSelectionLines();
        UpdateOutsideState();
        RequestNextFrameRendering();
    }

    // ---- prime tower placeholders: one per plate (D-TWC-010, as GLCanvas3D::reload_scene of official 2.4.1) ----
    // Every tower is its own run of the vertex buffer; the current tower (towerIndex: the one last picked) is the one selected, dragged,
    // moved by the Move handle and reported by WipeTower / WipeTowerOffset; the drag offset applies to it alone.
    private sealed record TowerShape(WipeTowerEstimate Tower, int First, int Count, float[] Triangles, (Vector3 Minimum, Vector3 Maximum)? Box);
    private TowerShape[] towerShapes = [];
    private int towerIndex;
    private float[] towerVertices = [];     // SceneGeometry layout, world (tower poses without the drag offset), all towers
    private bool towerSelected, towerDirty;
    private int towerVertexArray, towerVertexBuffer, towerVertexCount;
    private TowerShape? CurrentTower { get { var shapes = towerShapes; var i = towerIndex; return i >= 0 && i < shapes.Length ? shapes[i] : null; } }
    private WipeTowerEstimate? wipeTower => CurrentTower?.Tower;
    private (Vector3 Minimum, Vector3 Maximum)? towerBox => CurrentTower?.Box;

    /// <summary>One placeholder: null hides every tower; a tower of a plate already shown replaces that plate's tower only (the drop's own
    /// estimate), any other replaces all.</summary>
    public void SetWipeTower(WipeTowerEstimate? tower, Func<int, uint> filamentColor)
    {
        ArgumentNullException.ThrowIfNull(filamentColor);
        if (tower is not { Visible: true }) { SetWipeTowers([], filamentColor); return; }
        var current = towerShapes.Select(t => t.Tower).ToList();
        var same = current.FindIndex(t => t.Plate == tower.Plate);
        if (same < 0) { SetWipeTowers([tower], filamentColor); return; }
        current[same] = tower;
        SetWipeTowers(current, filamentColor);
    }

    /// <summary>The placeholders of every plate (the hidden ones are left out). The current tower stays the same plate's when it is still
    /// shown; a drag offset is dropped.</summary>
    public void SetWipeTowers(IReadOnlyList<WipeTowerEstimate> towers, Func<int, uint> filamentColor)
    {
        ArgumentNullException.ThrowIfNull(towers);
        ArgumentNullException.ThrowIfNull(filamentColor);
        var shown = towers.Where(t => t is { Visible: true }).ToArray();
        var built = new List<(WipeTowerEstimate Tower, float[] Vertices)>();
        foreach (var tower in shown) built.Add((tower, TowerVertices(tower, filamentColor)));
        var vertices = new float[built.Sum(b => b.Vertices.Length)];
        var shapes = new TowerShape[built.Count];
        var at = 0;
        for (var k = 0; k < built.Count; k++)
        {
            var v = built[k].Vertices;
            Array.Copy(v, 0, vertices, at, v.Length);
            var triangles = new float[v.Length / SceneGeometry.Stride * 3];
            Vector3 lo = new(float.MaxValue), hi = new(float.MinValue);
            for (int i = 0, t = 0; i + SceneGeometry.Stride * 3 <= v.Length; i += SceneGeometry.Stride * 3, t += 9)
            {
                var p0 = new Vector3(v[i], v[i + 1], v[i + 2]);
                var p1 = new Vector3(v[i + 9], v[i + 10], v[i + 11]);
                var p2 = new Vector3(v[i + 18], v[i + 19], v[i + 20]);
                triangles[t] = p0.X; triangles[t + 1] = p0.Y; triangles[t + 2] = p0.Z;
                triangles[t + 3] = p1.X - p0.X; triangles[t + 4] = p1.Y - p0.Y; triangles[t + 5] = p1.Z - p0.Z;
                triangles[t + 6] = p2.X - p0.X; triangles[t + 7] = p2.Y - p0.Y; triangles[t + 8] = p2.Z - p0.Z;
                lo = Vector3.Min(lo, Vector3.Min(p0, Vector3.Min(p1, p2))); hi = Vector3.Max(hi, Vector3.Max(p0, Vector3.Max(p1, p2)));
            }
            shapes[k] = new(built[k].Tower, at / SceneGeometry.Stride, v.Length / SceneGeometry.Stride, triangles, lo.X <= hi.X ? (lo, hi) : null);
            at += v.Length;
        }
        var previousPlate = wipeTower?.Plate;
        var index = previousPlate is { } plate ? Array.FindIndex(shapes, t => t.Tower.Plate == plate) : -1;
        lock (paintGate) { towerShapes = shapes; towerIndex = Math.Max(0, index); towerVertices = vertices; towerDirty = true; }
        towerOffset = towerDropOffset = Vector3.Zero;
        if (shapes.Length == 0 || index < 0) towerSelected = false;
        RequestNextFrameRendering();
    }

    // One tower in world mm (SceneGeometry layout): the real tower, or the body slabs (one per filament along Y) and the brim slab.
    private static float[] TowerVertices(WipeTowerEstimate tower, Func<int, uint> filamentColor)
    {
        var colors = tower.Filaments.Count == 0 ? [filamentColor(1)] : tower.Filaments.Select(filamentColor).ToArray();
        var parts = new List<(float[] Positions, uint[] Indices, uint Color)>();
        if (tower.Real)
            // The sliced tower and brim in the plate's first filament colour, opaque (as load_real_wipe_tower_preview).
            parts.Add((tower.RealVertices.ToArray(), tower.RealIndices.ToArray(), colors[0]));
        else
        {
            float w = (float)tower.Width, d = (float)tower.Depth, h = (float)(tower.Height > 0 ? tower.Height : 0.1);
            for (var i = 0; i < colors.Length; i++) parts.Add((Box(0, d * i / colors.Length, w, d * (i + 1) / colors.Length, h), BoxIndices, colors[i]));
            if (tower.BrimIndices.Count > 0) parts.Add((tower.BrimVertices.ToArray(), tower.BrimIndices.ToArray(), colors[0]));
        }
        // Volume offset (x, y, 0) and rotation about Z.
        var a = tower.Rotation * Math.PI / 180;
        float c = (float)Math.Cos(a), s = (float)Math.Sin(a);
        var transform = new FrozenBuffer<float>([c, -s, 0, (float)tower.X, s, c, 0, (float)tower.Y, 0, 0, 1, 0, 0, 0, 0, 1]);
        var vertices = new float[parts.Sum(p => p.Indices.Length) * SceneGeometry.Stride];
        var v = 0;
        foreach (var part in parts) SceneGeometry.Append(vertices, ref v, part.Positions, part.Indices, transform, part.Color);
        return vertices[..v];
    }

    /// <summary>The current placeholder (the one picked last; the first plate's before any pick).</summary>
    public WipeTowerEstimate? WipeTower => wipeTower;
    /// <summary>Every placeholder shown, one per plate.</summary>
    public IReadOnlyList<WipeTowerEstimate> WipeTowers => towerShapes.Select(t => t.Tower).ToArray();
    public Vector3 WipeTowerOffset => towerOffset;
    public bool WipeTowerDragging => moveArmed && towerMove || transformTowerDragging;
    public bool WipeTowerSelected { get => towerSelected; set { towerSelected = value && wipeTower is not null; RequestNextFrameRendering(); } }
    /// <summary>The placeholders are neither drawn nor hit while this is set: a tool that has the view draw the object it edits alone
    /// hides them with the other objects (Bambu toggle_model_objects_visibility, GLCanvas3D.cpp 2197-2204: a wipe tower is shown only
    /// when every object is).</summary>
    public bool WipeTowersHidden { get => towersHidden; set { if (towersHidden == value) return; towersHidden = value; RequestNextFrameRendering(); } }
    private bool towersHidden;
    /// <summary>Whether a frame draws the placeholders now (some are set and nothing hides them).</summary>
    internal bool WipeTowersDrawn => !assemblyView && !towersHidden && towerShapes.Length > 0;
    public CameraBounds? WipeTowerBounds => towerBox is { } b ? new CameraBounds(b.Minimum + towerOffset, b.Maximum + towerOffset) : null;

    /// <summary>Makes the tower of <paramref name="plate"/> the current one (false when that plate shows none).</summary>
    public bool SelectWipeTowerOfPlate(int plate)
    {
        var index = Array.FindIndex(towerShapes, t => t.Tower.Plate == plate);
        if (index < 0) return false;
        if (index != towerIndex) { towerIndex = index; towerOffset = towerDropOffset = Vector3.Zero; RequestNextFrameRendering(); }
        return true;
    }

    internal static readonly uint[] BoxIndices = [0, 2, 1, 0, 3, 2, 4, 5, 6, 4, 6, 7, 0, 1, 5, 0, 5, 4, 1, 2, 6, 1, 6, 5, 2, 3, 7, 2, 7, 6, 3, 0, 4, 3, 4, 7];
    internal static float[] Box(float x0, float y0, float x1, float y1, float h) =>
        [x0, y0, 0, x1, y0, 0, x1, y1, 0, x0, y1, 0, x0, y0, h, x1, y0, h, x1, y1, h, x0, y1, h];

    private float? WipeTowerHit(PickRay ray) => WipeTowerHit(ray, out _);

    /// <summary>The nearest placeholder under the ray (the current one drawn with its drag offset) and its index.</summary>
    private float? WipeTowerHit(PickRay ray, out int index)
    {
        index = -1;
        if (assemblyView || towersHidden) return null;
        TowerShape[] shapes; int current; lock (paintGate) { shapes = towerShapes; current = towerIndex; }
        var best = float.PositiveInfinity;
        for (var k = 0; k < shapes.Length; k++)
        {
            var origin = k == current ? ray.Origin - towerOffset : ray.Origin;
            var triangles = shapes[k].Triangles;
            for (var t = 0; t + 8 < triangles.Length; t += 9)
            {
                var d = MeshPicker.Intersect(origin, ray.Direction, triangles.AsSpan(t, 9));
                if (d < best) { best = d; index = k; }
            }
        }
        return float.IsFinite(best) ? best : null;
    }

    /// <summary>A press picked tower <paramref name="index"/>: it becomes the current one (a drag offset of another stays with no tower).</summary>
    private void PickTower(int index)
    {
        if (index < 0 || index >= towerShapes.Length || index == towerIndex) return;
        towerIndex = index; towerOffset = towerDropOffset = Vector3.Zero; towerSelected = false;
    }

    /// <summary>As WipeTower::move_box_inside_polygon on a rectangular bed: the moved box with the brim slides along the violated axis
    /// to stay WIPE_TOWER_MARGIN inside; no shift when it cannot fit.</summary>
    internal static Vector3 ClampTowerBox(Vector3 delta, Vector3 boxMin, Vector3 boxMax, CameraBounds bed, float margin)
    {
        Vector3 lo = boxMin + delta, hi = boxMax + delta;
        if (hi.X - lo.X >= bed.Maximum.X - bed.Minimum.X - 2 * margin || hi.Y - lo.Y >= bed.Maximum.Y - bed.Minimum.Y - 2 * margin) return delta;
        if (hi.X > bed.Maximum.X - margin) delta.X += bed.Maximum.X - margin - hi.X; else if (lo.X < bed.Minimum.X + margin) delta.X += bed.Minimum.X + margin - lo.X;
        if (hi.Y > bed.Maximum.Y - margin) delta.Y += bed.Maximum.Y - margin - hi.Y; else if (lo.Y < bed.Minimum.Y + margin) delta.Y += bed.Minimum.Y + margin - lo.Y;
        return delta;
    }
    /// <summary>A drag of the placeholder dropped at <paramref name="x"/>, <paramref name="y"/> (its corner): the same offset and the
    /// same <see cref="WipeTowerMoved"/> as a left-button drag (the command line's ui.tower_move).</summary>
    public bool DropWipeTower(double x, double y)
    {
        if (wipeTower is not { } tower || !double.IsFinite(x) || !double.IsFinite(y)) return false;
        towerOffset = towerDropOffset = ClampTower(new((float)(x - tower.X), (float)(y - tower.Y), 0));
        RequestNextFrameRendering();
        WipeTowerMoved?.Invoke(tower.X + towerOffset.X, tower.Y + towerOffset.Y);
        return true;
    }
    // Kept inside the bed of the tower's own plate: the bed box is the active plate's, moved by the step from its origin to the tower's.
    private Vector3 ClampTower(Vector3 delta)
    {
        if (towerBox is not { } box || bedBounds is not { } bed || wipeTower is not { } tower) return delta;
        var active = lastBedPlates is { } plates && plates.Selected >= 0 && plates.Selected < plates.Origins.Count ? plates.Origins[plates.Selected] : Vector2.Zero;
        var origin = new Vector3((float)tower.OriginX - active.X, (float)tower.OriginY - active.Y, 0);
        return ClampTowerBox(delta, box.Minimum, box.Maximum, new CameraBounds(bed.Minimum + origin, bed.Maximum + origin), TowerMargin);
    }

    /// <summary>Draws the placeholders whose Real flag is <paramref name="real"/> (null: all): the estimates in the Transparent pass, blended
    /// over the opaque scene, depth tested and written, their nearest surface only (Lix culls back faces); the real towers after slicing
    /// opaque. The current tower carries the drag offset and the selection highlight.</summary>
    private unsafe void RenderWipeTower(GlInterface gl, Matrix4x4 matrix, Matrix4x4 view, bool? real = null)
    {
        if (assemblyView || towersHidden) return;
        float[] vertices; bool upload; TowerShape[] shapes; int current;
        lock (paintGate) { vertices = towerVertices; upload = towerDirty; towerDirty = false; shapes = towerShapes; current = towerIndex; }
        if (towerVertexArray == 0) { towerVertexArray = gl.GenVertexArray(); towerVertexBuffer = gl.GenBuffer(); upload = true; }
        gl.BindVertexArray(towerVertexArray);
        gl.BindBuffer(0x8892, towerVertexBuffer);
        if (upload)
        {
            fixed (float* pointer = vertices) gl.BufferData(0x8892, (nint)vertices.Length * sizeof(float), (nint)pointer, 0x88E4);
            towerVertexCount = vertices.Length / SceneGeometry.Stride;
        }
        if (towerVertexCount == 0 || shapes.Length == 0) return;
        BindSceneLayout(gl);
        gl.UseProgram(program);
        gl.UniformMatrix4fv(matrixLocation, 1, false, &matrix);
        gl.UniformMatrix4fv(viewLocation, 1, false, &view);
        if (glBlendFunc == null) glBlendFunc = (delegate* unmanaged<int, int, void>)gl.GetProcAddress("glBlendFunc");
        SetOutsideCheck(false);
        for (var k = 0; k < shapes.Length; k++)
        {
            var shape = shapes[k];
            if (real is { } wanted && shape.Tower.Real != wanted || shape.First + shape.Count > towerVertexCount) continue;
            var transparent = !shape.Tower.Real;
            if (transparent) { gl.Enable(0x0BE2); if (glBlendFunc != null) glBlendFunc(0x0302, 0x0303); }
            if (glUniform1f != null && alphaLocation >= 0) glUniform1f(alphaLocation, transparent ? TowerAlpha : 1);
            if (glUniform1i != null && highlightLocation >= 0) glUniform1i(highlightLocation, towerSelected && k == current ? 1 : 0);
            UniformMoveOffset(k == current ? towerOffset : Vector3.Zero);
            if (transparent) DrawNearestSurface(gl, shape.Count, shape.First);
            else gl.DrawArrays(0x0004, shape.First, shape.Count);
            gl.DepthMask(1);
            gl.Disable(0x0BE2);
        }
        UniformMoveOffset(Vector3.Zero);
        if (glUniform1i != null && highlightLocation >= 0) glUniform1i(highlightLocation, 0);
        if (glUniform1f != null && alphaLocation >= 0) glUniform1f(alphaLocation, 1);
        gl.DepthMask(1);
        gl.Disable(0x0BE2);
    }

    private void ReleaseWipeTower(GlInterface? gl)
    {
        if (gl is not null)
        {
            if (towerVertexBuffer != 0) gl.DeleteBuffer(towerVertexBuffer);
            if (towerVertexArray != 0) gl.DeleteVertexArray(towerVertexArray);
        }
        towerVertexArray = towerVertexBuffer = towerVertexCount = 0;
        moveOffsetLocation = outsideCheckLocation = printBoxLocation = printZLocation = alphaLocation = -1;
        ReleasePaintSection();
        unsafe { glUniform1f = null; glUniform2f = null; glUniform3f = null; glUniform4f = null; }
        lock (paintGate) towerDirty = true;
    }
}
