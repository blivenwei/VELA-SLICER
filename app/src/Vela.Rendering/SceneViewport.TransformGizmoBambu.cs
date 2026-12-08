using System.Numerics;
using Avalonia;
using Avalonia.Input;
using Avalonia.OpenGL;
using Vela.Contracts;
using Vector = Avalonia.Vector;
namespace Vela.Rendering;

// The Move / Rotate / Scale handles as Bambu Studio draws and drags them (TransformLegacy false):
// - size kept on screen: the move arrows and rotation rings at 20 % of the view's shorter side from the centre, grabber cubes 16 DIP
//   times the grabber scale;
// - Move: three dashed lines (0x0FFF) from the box centre to lit cones (base 0.5625 g, length 1.5 g), only the cones picked, the box
//   centre follows the drag; the drag takes the world component of the pointer's foot on the ray from the cone, Shift 1 mm, the
//   selection's top kept 0.05 mm above the bed; in object coordinates the instance origin carries a cross; the prime tower gets X / Y only;
// - Rotate: per axis a ring in the frame of transform_to_local (X: zero along -Y, Y: along +Z, Z: along +X) about the selection's
//   bounding sphere centre, drawn, picked and dragged by the shared ring (SceneViewport.RotateRing.cs) in the axis colours; while one
//   ring is hovered or held only it is drawn; the grabber rests at 0 and the drag's angle is the pointer's from the zero direction
//   (0..360), no Shift step. The cut tool's rings (cutRings) are the same rings in the plane's frame, all three drawn unless one is held;
// - Scale: lit cubes, the dashed bottom rectangle, no 4-5 line.
// Colours and lighting as Bambu: AXES_COLOR pure red / green / blue, AXES_HOVER_COLOR 0.7 of them, the scale corners cyan (hover 0.7),
// CONSTRAINED_COLOR 0.5 grey, the rotation ring white while hovered or held; cubes and cones lit by gouraud_light with emission 0.1.
/// <summary>One instance the Move / Scale handle acts on (see <see cref="SceneViewport.TransformInstances"/>).</summary>
/// <remarks><c>Origin</c>: the instance offset, or the part's origin (<c>Volume</c> >= 0), the centre of each target's own rotation or
/// scale with Alt.</remarks>
public readonly record struct TransformInstanceFrame(int Object, int Instance, Matrix4x4? Basis, float MovingTop, float StaticTop, Vector3 LiftAxis,
    Vector3 Origin = default, int Volume = -1);

public sealed partial class SceneViewport
{
    /// <summary>SLICECORE_GIZMO_LEGACY=1: the handles before the Bambu-style ones.</summary>
    public bool TransformLegacy { get; set; }
    /// <summary>Preferences "Grabber scale" (1.0..2.5); defaults to 1.5.</summary>
    public float TransformGrabberScale { get; set; } = 1.5f;
    /// <summary>The instances the handle moves (null: one delta for the selection). <c>Basis</c>: the instance's own editing axes (several
    /// instances in object coordinates); <c>MovingTop</c> / <c>StaticTop</c>: the highest model-part point of its moved and unmoved meshes;
    /// <c>LiftAxis</c>: the world shift of a unit lift (the instance offset Z, or a part's offset Z inside its instance).</summary>
    public IReadOnlyList<TransformInstanceFrame>? TransformInstances { get; set; }
    private Matrix4x4[]? transformMeshPreviews;
    private (int Object, int Instance, int Volume, Matrix4x4 World)[]? transformInstanceWorlds;
    // Ctrl single sided scaling, toggled by each Ctrl press not held over from the last one.
    private bool scaleSingleSided, scaleCtrlLatched;
    private Vector3 scaleAnchorOpposite, scaleAnchorBottom;
    public bool TransformScaleSingleSided => scaleSingleSided;
    private static readonly int[] ScaleConstraint = [1, 0, 3, 2, 5, 4, 8, 9, 6, 7];

    internal static readonly Vector3[] BambuAxisColour = [new(1, 0, 0), new(0, 1, 0), new(0, 0, 1)];
    internal static readonly Vector3[] BambuAxisHoverColour = [new(.7f, 0, 0), new(0, .7f, 0), new(0, 0, .7f)];
    internal static readonly Vector3 BambuUniformColour = new(0, 1, 1), BambuUniformHoverColour = new(0, .7f, .7f);
    internal static readonly Vector3 BambuConstrainedColour = new(.5f, .5f, .5f), BambuDragColour = new(1, 1, 1);
    internal const float BambuGrabberEmission = .1f;
    /// <summary>A scale grabber's colour without hover: 0-5 their axis, 6-9 cyan, the one opposite the hovered (or held) handle grey
    /// while single sided scaling is on.</summary>
    internal static Vector3 BambuScaleBaseColour(int grabber, int active, bool singleSided) =>
        singleSided && active >= 0 && grabber == ScaleConstraint[active] ? BambuConstrainedColour
        : grabber < 6 ? BambuAxisColour[grabber / 2] : BambuUniformColour;
    /// <summary>As drawn: the hovered or held one in its hover colour.</summary>
    internal static Vector3 BambuScaleGrabberColour(int grabber, int active, bool singleSided) =>
        grabber == active ? (grabber < 6 ? BambuAxisHoverColour[grabber / 2] : BambuUniformHoverColour) : BambuScaleBaseColour(grabber, active, singleSided);

    public void TransformCtrlKey(bool down)
    {
        // A key up always frees the latch, whatever tool is open (a Ctrl released after a tool switch must not leave it set).
        if (!down) { scaleCtrlLatched = false; return; }
        if (TransformLegacy || transformMode != TransformGizmoMode.Scale) return;
        if (!scaleCtrlLatched) { scaleSingleSided = !scaleSingleSided; scaleCtrlLatched = true; }
        ResetSingleSidedOffHandles();
        RequestNextFrameRendering();
    }
    /// <summary>The window lost the keyboard or the tool closed: no key up will come, so the latch and the mode reset.</summary>
    public void ResetTransformKeys() { scaleCtrlLatched = false; scaleSingleSided = false; RequestNextFrameRendering(); }
    /// <summary>Off a handle (not dragging) the mode and the latch reset.</summary>
    private void ResetSingleSidedOffHandles()
    {
        if (!transformDragging && transformHover < 0) { scaleSingleSided = false; scaleCtrlLatched = false; }
    }
    public Matrix4x4 TransformMeshPreview(int mesh) => transformMeshPreviews is { } p && mesh >= 0 && mesh < p.Length ? p[mesh] : transformPreview;
    /// <summary>Move in object coordinates: the instance origin and its scaled axes for the cross.</summary>
    public (Vector3 Origin, Vector3 X, Vector3 Y, Vector3 Z)? TransformCrossMark { get; set; }
    /// <summary>The handle moves the prime tower placeholder (X / Y arrows).</summary>
    public bool TransformTower { get; private set; }
    private float transformWorldPerDip = .4f;
    public Vector3 TransformScaleAnchor => transformScaleAnchor;
    private float bambuAngle;
    private int bambuSolidArray, bambuSolidBuffer, bambuLineArray, bambuLineBuffer;

    // Only the Move / Rotate / Scale tools (and the cut tool's rings): the text and shapes tool's own Rotate / Scale handles keep
    // their look and drag.
    private bool Bambu => !TransformLegacy && (transformPreviewSelection && transformMode is TransformGizmoMode.Move or TransformGizmoMode.Rotate or TransformGizmoMode.Scale
        || transformCutRings && transformMode == TransformGizmoMode.Rotate);
    private bool transformCutRings;
    private float BambuRadius => (float)(0.2 * Math.Min(Bounds.Width, Bounds.Height)) * transformWorldPerDip;
    private float BambuGrabber => (float)TransformGrabberDip * transformWorldPerDip;
    public double TransformHandleRadiusDip => 0.2 * Math.Min(Bounds.Width, Bounds.Height);
    public double TransformGrabberDip => GrabberDip(TransformGrabberScale, (VisualRoot as Avalonia.Controls.TopLevel)?.RenderScaling ?? 1);
    /// <summary>The grabber is 16 x factor physical pixels (FixedGrabberSize x GrabberSizeFactor x INV_ZOOM, world units per physical
    /// pixel), so in DIP it is divided by the render scaling. The ring / arrow distance is 20 % of the viewport's shorter side, the
    /// same fraction in DIP.</summary>
    public static double GrabberDip(double factor, double renderScaling) => 16 * factor / (renderScaling > 0 ? renderScaling : 1);

    /// <summary>The prime tower takes the Move handle (X / Y only) at <paramref name="centre"/>.</summary>
    public void SetTowerTransformGizmo(Vector3 centre, long revision, Vector3 size)
    {
        SetTransformGizmo(TransformGizmoMode.Move, centre, revision, null, size);
        TransformTower = true;
    }

    // The zero direction and the direction of growing angle of each ring (transform_to_local).
    private RotateRingFrame RingFrame(int axis)
    {
        var (a, b) = axis switch { 0 => (-Vector3.UnitY, -Vector3.UnitZ), 1 => (Vector3.UnitZ, Vector3.UnitX), _ => (Vector3.UnitX, Vector3.UnitY) };
        a = Vector3.TransformNormal(a, transformBasis); b = Vector3.TransformNormal(b, transformBasis);
        return new(transformPivot, a, b, Vector3.Normalize(Vector3.Cross(a, b)));
    }
    private float GrabberAngle(int axis) => transformDragging && transformHandle == axis ? bambuAngle : 0;
    private Vector3 RotateGrabber(int axis) => RotateRingGrabber(RingFrame(axis), GrabberAngle(axis));

    /// <summary>The Rotate / cut tool's rings for the shared drawing: axis colours, the grabber's hover colour; the Rotate tool shows only
    /// the hovered or held ring, the cut tool all three unless one is held.</summary>
    private void AddTransformRingLooks(List<RotateRingLook> looks)
    {
        foreach (var (axis, hot) in TransformRingsShown)
            looks.Add(new(RingFrame(axis), GrabberAngle(axis), new(BambuAxisColour[axis], 1), new(BambuAxisHoverColour[axis], 1), hot));
    }

    /// <summary>Tests and slicer-cli: a point of ring <paramref name="axis"/>'s plane at <paramref name="angle"/> (radians from its zero
    /// direction) and <paramref name="fraction"/> of R, on screen (DIP); null without the Bambu rings.</summary>
    public Point? TransformRingPointOnScreen(int axis, double angle, float fraction) =>
        Bambu && transformMode == TransformGizmoMode.Rotate && axis is >= 0 and <= 2 ? ProjectToViewport(RingPoint(RingFrame(axis), angle, RotateRingRadius * fraction)) : null;

    public IReadOnlyList<(int Axis, bool Hot)> TransformRingsShown
    {
        get
        {
            if (!Bambu || transformMode != TransformGizmoMode.Rotate || showToolpaths || SelectionBounds is null && !TransformTower) return [];
            var active = transformDragging ? transformHandle : transformHover;
            var shown = new List<(int, bool)>(3);
            for (var axis = 0; axis < 3; axis++)
                if (!(transformCutRings ? transformDragging && axis != transformHandle : active >= 0 && active != axis)) shown.Add((axis, active == axis));
            return shown;
        }
    }
    private Vector3 BambuMovePivot => transformTowerDragging ? transformPivot + (towerOffset - towerDragBase) : Vector3.Transform(transformPivot, transformPreview);
    private Vector3 MoveConeBase(int axis, Vector3 pivot) => pivot + TransformAxis(axis) * BambuRadius;
    private bool transformTowerDragging;

    private int HitBambu(Point p)
    {
        var best = double.MaxValue; var hit = -1;
        var g = TransformGrabberDip;
        if (transformMode == TransformGizmoMode.Move)
        {
            for (var i = 0; i < (TransformTower ? 2 : 3); i++)
            {
                var b = MoveConeBase(i, transformPivot);
                if (ProjectToViewport(b) is not { } p0 || ProjectToViewport(b + TransformAxis(i) * 1.5f * BambuGrabber) is not { } p1) continue;
                var d = SegmentDistance(p, p0, p1);
                if (d <= .5625 * g + 1 && d < best) { best = d; hit = i; }
            }
            return hit;
        }
        if (transformMode == TransformGizmoMode.Rotate)
        {
            // GLGizmoRotate3D::on_render_for_picking: all three grabbers, depth off, drawn X, Y, Z: the last one drawn wins
            for (var axis = 0; axis < 3; axis++)
                if (RotateRingGrabberHit(RingFrame(axis), GrabberAngle(axis), p)) hit = axis;
            return hit;
        }
        return -2;   // Scale: the legacy picking
    }

    private bool PressBambu(PointerPressedEventArgs e, Point position, int hit)
    {
        if (transformMode == TransformGizmoMode.Scale) return false;
        transformHandle = hit; transformStartPixel = position;
        if (transformMode == TransformGizmoMode.Move)
        {
            transformStartWorld = MoveConeBase(hit, transformPivot);
            if (TransformTower) { towerDragBase = towerOffset; transformTowerDragging = true; }
        }
        else
        {
            transformNormal = RingFrame(hit).Normal;
            bambuAngle = 0;
        }
        transformDragging = true; transformPointer = e.Pointer; e.Pointer.Capture(this); e.Handled = true;
        RequestNextFrameRendering(); TransformGizmoDraggingChanged?.Invoke(true);
        return true;
    }

    private void MoveBambu(PointerEventArgs e)
    {
        if (PickRayAt(e.GetPosition(this)) is not { } ray) return;
        if (transformMode == TransformGizmoMode.Move)
        {
            var dir = ray.Direction;
            var inters = ray.Origin + Vector3.Dot(transformStartWorld - ray.Origin, dir) / dir.LengthSquared() * dir;
            var projection = transformHandle switch { 0 => inters.X - transformStartWorld.X, 1 => inters.Y - transformStartWorld.Y, _ => inters.Z - transformStartWorld.Z };
            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) projection = SnapTransform(projection, 1);
            var reference = CoordinateAxis(transformHandle) * projection;
            var world = Vector3.TransformNormal(reference, transformBasis);
            if (TransformTower)
            {
                world.Z = 0;
                towerOffset = ClampTower(towerDragBase + world);
                ReportTransformFeedback(new(TransformGizmoMode.Move, transformHandle, reference.X, reference.Y, reference.Z));
                RequestNextFrameRendering();
                return;
            }
            ReportTransformFeedback(new(TransformGizmoMode.Move, transformHandle, reference.X, reference.Y, reference.Z));
            transformPreview = Matrix4x4.CreateTranslation(world);
            UpdateInstanceMoves(reference);
            RequestNextFrameRendering();
            return;
        }
        var frame = RingFrame(transformHandle);
        var n = frame.Normal;
        var v = RotateRingPlanePoint(frame, ray) - transformPivot;
        var theta = RingAngle(Vector3.Dot(v, frame.X), Vector3.Dot(v, frame.Y), RotateRingRadius);
        bambuAngle = (float)theta;
        var degrees = (float)(theta * 180 / Math.PI);
        var values = CoordinateAxis(transformHandle) * degrees;
        ReportTransformFeedback(new(TransformGizmoMode.Rotate, transformHandle, values.X, values.Y, values.Z));
        var turn = Matrix4x4.CreateFromAxisAngle(n, bambuAngle);
        transformPreview = Matrix4x4.CreateTranslation(-transformPivot) * turn * Matrix4x4.CreateTranslation(transformPivot);
        UpdateInstanceTurns(turn, e.KeyModifiers.HasFlag(KeyModifiers.Alt));
        RequestNextFrameRendering();
    }

    /// <summary>Per instance: its own axes for the reference move, then ensure_not_below_bed: a top below the sinking threshold lifts the
    /// instance offset Z, or the moved parts' offset Z inside the instance.</summary>
    private void UpdateInstanceMoves(Vector3 reference)
    {
        if (TransformInstances?.Where(f => f.Volume < 0).ToArray() is not { Length: > 0 } frames) { ClearInstanceWorlds(); return; }
        var worlds = new (int, int, int, Matrix4x4)[frames.Length];
        for (var k = 0; k < frames.Length; k++)
        {
            var f = frames[k];
            var shift = Vector3.TransformNormal(reference, f.Basis ?? transformBasis);
            var top = MathF.Max(f.StaticTop, f.MovingTop + shift.Z);
            if (float.IsFinite(top) && top < SinkingMinZ) shift += f.LiftAxis * (SinkingMinZ - top);
            worlds[k] = (f.Object, f.Instance, -1, Matrix4x4.CreateTranslation(shift));
        }
        PublishInstanceWorlds(worlds);
    }

    /// <summary>Per target: the reference scale along its own axes about the common anchor, or with Alt about the target's own origin.</summary>
    /// <remarks>As Selection::scale_and_translate with the single sided offset: each target scales along its axes about the selection box
    /// centre, or about its own origin when independent (Alt, or always for a single part), then moves by the single sided offset (the
    /// same world vector for all). A single target without either keeps the common delta about the anchor (the same result).</remarks>
    private void UpdateInstanceScales(Vector3 scale, bool alt)
    {
        if (TransformInstances is not { Count: > 0 } all) { ClearInstanceWorlds(); return; }
        var parts = all.Where(f => f.Volume >= 0).ToArray();
        var singlePart = parts.Length == 1;
        var independent = alt || singlePart;
        var frames = independent && parts.Length > 0 ? parts : all.Where(f => f.Volume < 0).ToArray();
        if (frames.Length == 0 || !independent && frames.All(f => f.Basis is null)) { ClearInstanceWorlds(); return; }
        // The single sided offset: where the box centre goes when scaling about the opposite handle, minus the centre.
        var centre = transformPivot;
        var common = transformBasisInverse * Matrix4x4.CreateScale(scale) * transformBasis;
        var offset = scaleSingleSided && transformHandle < 6
            ? Vector3.Transform(centre, Matrix4x4.CreateTranslation(-scaleAnchorOpposite) * common * Matrix4x4.CreateTranslation(scaleAnchorOpposite)) - centre
            : Vector3.Zero;
        var worlds = new (int, int, int, Matrix4x4)[frames.Length];
        for (var k = 0; k < frames.Length; k++)
        {
            var b = frames[k].Basis ?? transformBasis;
            Matrix4x4.Invert(b, out var inverse);
            var pivot = independent ? frames[k].Origin : centre;
            worlds[k] = (frames[k].Object, frames[k].Instance, frames[k].Volume,
                Matrix4x4.CreateTranslation(-pivot) * inverse * Matrix4x4.CreateScale(scale) * b * Matrix4x4.CreateTranslation(pivot) * Matrix4x4.CreateTranslation(offset));
        }
        PublishInstanceWorlds(worlds);
    }

    /// <summary>With Alt each target turns about its own origin.</summary>
    private void UpdateInstanceTurns(Matrix4x4 rotation, bool alt)
    {
        if (!alt || TransformInstances is not { Count: > 0 } all) { ClearInstanceWorlds(); return; }
        var frames = all.Where(f => f.Volume >= 0 || all.All(x => x.Volume < 0)).ToArray();
        var worlds = frames.Select(f => (f.Object, f.Instance, f.Volume, Matrix4x4.CreateTranslation(-f.Origin) * rotation * Matrix4x4.CreateTranslation(f.Origin))).ToArray();
        PublishInstanceWorlds(worlds);
    }

    private void ClearInstanceWorlds() { transformMeshPreviews = null; transformInstanceWorlds = null; }

    private void PublishInstanceWorlds((int Object, int Instance, int Volume, Matrix4x4 World)[] worlds)
    {
        var map = worlds.ToDictionary(w => (w.Object, w.Instance, w.Volume), w => w.World);
        var previews = new Matrix4x4[scene.Count];
        for (var m = 0; m < previews.Length; m++)
            previews[m] = map.TryGetValue((scene[m].ObjectIndex, scene[m].InstanceIndex, scene[m].VolumeIndex), out var part) ? part
                : map.TryGetValue((scene[m].ObjectIndex, scene[m].InstanceIndex, -1), out var w) ? w : transformPreview;
        transformMeshPreviews = previews; transformInstanceWorlds = worlds;
    }

    private IReadOnlyList<TransformInstanceDelta>? InstanceDeltas() => transformInstanceWorlds?.Select(w =>
    {
        var m = w.World;
        return new TransformInstanceDelta(w.Object, w.Instance, [m.M11, m.M21, m.M31, m.M41, m.M12, m.M22, m.M32, m.M42, m.M13, m.M23, m.M33, m.M43, m.M14, m.M24, m.M34, m.M44], w.Volume);
    }).ToArray();

    private bool ReleaseTowerHandle()
    {
        if (!transformTowerDragging) return false;
        transformTowerDragging = false;
        var offset = towerOffset;
        towerOffset = towerDragBase;
        if (offset != towerDragBase && wipeTower is { } tower) DropWipeTower(tower.X + offset.X, tower.Y + offset.Y);
        return true;
    }

    private void CancelBambu()
    {
        if (transformTowerDragging) { towerOffset = towerDragBase; transformTowerDragging = false; }
        ClearInstanceWorlds();
        bambuAngle = 0;
        scaleCtrlLatched = false;
    }

    private unsafe void RenderBambu(GlInterface gl, Matrix4x4 matrix, Matrix4x4? view)
    {
        UpdateTransformRadius();
        if (transformMode == TransformGizmoMode.Rotate) return;   // the rings: RenderRotateRings, after everything else
        var lines = new List<float>();
        var solids = new List<float>();
        Vector3 AxisColour(int axis) => BambuAxisColour[axis];
        var active = transformDragging ? transformHandle : transformHover;
        void Line(Vector3 a, Vector3 b, Vector3 c) { foreach (var p in new[] { a, b }) lines.AddRange([p.X, p.Y, p.Z, c.X, c.Y, c.Z]); }
        // glLineStipple(1, 0x0FFF): 12 pixels drawn, 4 left out.
        void Dashed(Vector3 a, Vector3 b, Vector3 c)
        {
            if (ProjectToViewport(a) is not { } pa || ProjectToViewport(b) is not { } pb) { Line(a, b, c); return; }
            var px = ((Vector)(pb - pa)).Length; var periods = Math.Max(1, (int)(px / 16));
            for (var k = 0; k < periods; k++)
            {
                float t0 = (float)k / periods, t1 = t0 + .75f / periods;
                Line(Vector3.Lerp(a, b, t0), Vector3.Lerp(a, b, t1), c);
            }
        }
        var g = BambuGrabber;
        if (transformMode == TransformGizmoMode.Move)
        {
            var pivot = BambuMovePivot;
            for (var i = 0; i < (TransformTower ? 2 : 3); i++)
            {
                var colour = i == active ? BambuAxisHoverColour[i] : AxisColour(i);
                var b = MoveConeBase(i, pivot);
                Dashed(pivot, b, AxisColour(i));
                AddCone(solids, b, TransformAxis(i), .5625f * g, 1.5f * g, colour);
            }
            if (TransformCrossMark is { } cross)
            {
                Line(cross.Origin - cross.X * 4, cross.Origin + cross.X * 4, AxisColour(0));
                Line(cross.Origin - cross.Y * 4, cross.Origin + cross.Y * 4, AxisColour(1));
                Line(cross.Origin - cross.Z * 4, cross.Origin + cross.Z * 4, AxisColour(2));
            }
        }
        else
        {
            for (var i = 0; i < 10; i++)
            {
                if (i == 4) continue;
                var p = Vector3.Transform(HandlePosition(i), transformPreview);
                AddCube(solids, p, TransformAxis(0), TransformAxis(1), TransformAxis(2), g, BambuScaleGrabberColour(i, active, scaleSingleSided));
            }
            // 6-7 and 8-9 in grabber 2's colour, 7-8 and 9-6 in grabber 0's (never their hover colour)
            for (var i = 6; i < 10; i++)
                Dashed(Vector3.Transform(HandlePosition(i), transformPreview), Vector3.Transform(HandlePosition(i == 9 ? 6 : i + 1), transformPreview),
                    BambuScaleBaseColour(i % 2 == 0 ? 2 : 0, active, scaleSingleSided));
        }
        var data = lines.ToArray();
        if (bambuLineArray == 0) { bambuLineArray = gl.GenVertexArray(); bambuLineBuffer = gl.GenBuffer(); }
        gl.BindVertexArray(bambuLineArray); gl.BindBuffer(0x8892, bambuLineBuffer);
        fixed (float* p = data) gl.BufferData(0x8892, data.Length * sizeof(float), (nint)p, 0x88E8);
        gl.VertexAttribPointer(0, 3, 0x1406, 0, 24, 0); gl.VertexAttribPointer(1, 3, 0x1406, 0, 24, 12); gl.EnableVertexAttribArray(0); gl.EnableVertexAttribArray(1);
        gl.UseProgram(flatProgram); gl.UniformMatrix4fv(flatMatrixLocation, 1, false, &matrix); gl.Disable(0x0B71); gl.DrawArrays(0x0001, 0, data.Length / 6);
        if (view is not { } v || program == 0 || solids.Count == 0) { gl.Enable(0x0B71); return; }
        var solid = solids.ToArray();
        if (bambuSolidArray == 0) { bambuSolidArray = gl.GenVertexArray(); bambuSolidBuffer = gl.GenBuffer(); }
        gl.BindVertexArray(bambuSolidArray); gl.BindBuffer(0x8892, bambuSolidBuffer);
        fixed (float* p = solid) gl.BufferData(0x8892, solid.Length * sizeof(float), (nint)p, 0x88E8);
        BindSceneLayout(gl);
        // gouraud_light with emission 0.1 (GLGizmoBase.cpp:541-553): the measure tool's lit program (same layout and lighting)
        if (EnsureMeasureSolidProgram(gl))
        {
            gl.UseProgram(measureSolidProgram);
            gl.UniformMatrix4fv(measureSolidViewProjection, 1, false, &matrix);
            gl.UniformMatrix4fv(measureSolidView, 1, false, &v);
            if (glUniform1f == null) glUniform1f = (delegate* unmanaged<int, float, void>)gl.GetProcAddress("glUniform1f");
            if (glUniform1f != null && measureSolidEmission >= 0) glUniform1f(measureSolidEmission, BambuGrabberEmission);
            gl.Disable(0x0B71); gl.Enable(0x0B44);
            gl.DrawArrays(0x0004, 0, solid.Length / SceneGeometry.Stride);
            gl.Disable(0x0B44); gl.Enable(0x0B71);
            return;
        }
        gl.UseProgram(program);
        gl.UniformMatrix4fv(matrixLocation, 1, false, &matrix);
        gl.UniformMatrix4fv(viewLocation, 1, false, &v);
        SetSceneUniforms(gl);
        if (glUniform1i == null) glUniform1i = (delegate* unmanaged<int, int, void>)gl.GetProcAddress("glUniform1i");
        if (glUniform1i != null && highlightLocation >= 0) glUniform1i(highlightLocation, 0);
        UniformRecolor(null);
        UniformDecalProjection(gl, null, -1);
        UniformTransformPreview(gl, false);
        // over the scene (Bambu clears the depth before the grabbers), back faces culled
        gl.Disable(0x0B71); gl.Enable(0x0B44);
        gl.DrawArrays(0x0004, 0, solid.Length / SceneGeometry.Stride);
        gl.Disable(0x0B44); gl.Enable(0x0B71);
    }

    private static void Tri(List<float> o, Vector3 inside, Vector3 a, Vector3 b, Vector3 c, Vector3 color)
    {
        var n = Vector3.Cross(b - a, c - a);
        if (Vector3.Dot(n, (a + b + c) / 3 - inside) < 0) { (b, c) = (c, b); n = -n; }
        n = n.LengthSquared() > 0 ? Vector3.Normalize(n) : Vector3.UnitZ;
        foreach (var p in new[] { a, b, c }) o.AddRange([p.X, p.Y, p.Z, n.X, n.Y, n.Z, color.X, color.Y, color.Z]);
    }
    private static void AddCube(List<float> o, Vector3 middle, Vector3 x, Vector3 y, Vector3 z, float size, Vector3 color)
    {
        var h = size / 2;
        Vector3 C(int i, int j, int k) => middle + x * (i == 0 ? -h : h) + y * (j == 0 ? -h : h) + z * (k == 0 ? -h : h);
        void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d) { Tri(o, middle, a, b, c, color); Tri(o, middle, a, c, d, color); }
        Quad(C(0, 0, 1), C(1, 0, 1), C(1, 1, 1), C(0, 1, 1)); Quad(C(0, 0, 0), C(0, 1, 0), C(1, 1, 0), C(1, 0, 0));
        Quad(C(0, 0, 0), C(1, 0, 0), C(1, 0, 1), C(0, 0, 1)); Quad(C(0, 1, 0), C(0, 1, 1), C(1, 1, 1), C(1, 1, 0));
        Quad(C(0, 0, 0), C(0, 0, 1), C(0, 1, 1), C(0, 1, 0)); Quad(C(1, 0, 0), C(1, 1, 0), C(1, 1, 1), C(1, 0, 1));
    }
    private static void AddCone(List<float> o, Vector3 baseCentre, Vector3 axis, float baseRadius, float length, Vector3 color)
    {
        axis = Vector3.Normalize(axis);
        var side = Vector3.Normalize(Vector3.Cross(axis, Math.Abs(axis.Z) < .9f ? Vector3.UnitZ : Vector3.UnitX));
        var up = Vector3.Cross(axis, side);
        var tip = baseCentre + axis * length;
        var inside = baseCentre + axis * (length / 4);
        for (var i = 0; i < 36; i++)
        {
            float a0 = i * MathF.Tau / 36, a1 = (i + 1) * MathF.Tau / 36;
            var p0 = baseCentre + (MathF.Cos(a0) * side + MathF.Sin(a0) * up) * baseRadius;
            var p1 = baseCentre + (MathF.Cos(a1) * side + MathF.Sin(a1) * up) * baseRadius;
            Tri(o, inside, p0, p1, tip, color);
            Tri(o, inside, p1, p0, baseCentre, color);
        }
    }

    private void ReleaseBambu(GlInterface? gl)
    {
        if (gl is not null)
        {
            if (bambuSolidArray != 0) gl.DeleteVertexArray(bambuSolidArray);
            if (bambuSolidBuffer != 0) gl.DeleteBuffer(bambuSolidBuffer);
            if (bambuLineArray != 0) gl.DeleteVertexArray(bambuLineArray);
            if (bambuLineBuffer != 0) gl.DeleteBuffer(bambuLineBuffer);
        }
        bambuSolidArray = bambuSolidBuffer = bambuLineArray = bambuLineBuffer = 0;
    }
}
