using System.Numerics;
using Avalonia;
using Avalonia.Input;
using Avalonia.OpenGL;
using Vela.Contracts;
using Vector = Avalonia.Vector;

namespace Vela.Rendering;

public sealed record StretchPlane(Vector3 A, Vector3 B, Vector3 C, Vector3 D, Vector3 Color)
{
    public Vector3 Center => (A + B + C + D) / 4;
}

/// <summary>
/// The local stretch overlay: the selection box (its two end faces <see cref="Start"/> and <see cref="End"/>, each with a handle,
/// and its <see cref="Sides"/>), the new end of the section (<see cref="NewEnd"/>), the two stretch arrows (their base points
/// <see cref="ArrowPlus"/>, pointing along <see cref="Axis"/>, and <see cref="ArrowMinus"/>, pointing against it; null: not
/// offered), and the world direction (unit) everything is dragged along.
/// </summary>
public sealed record StretchPlanes(StretchPlane Start, StretchPlane End, StretchPlane? NewEnd, IReadOnlyList<StretchPlane> Sides, Vector3? ArrowPlus,
    Vector3? ArrowMinus, Vector3 Axis)
{
    /// <summary>The draggable planes: the start face (handle 0), the end face (1) and the new end (3).</summary>
    public IEnumerable<StretchPlane> Planes => NewEnd is null ? [Start, End] : [Start, End, NewEnd];
}

public enum StretchDragKind { Move, End, Cancel }

/// <summary>Handle <paramref name="Handle"/> (0 start face, 1 end face, 2 the + arrow, 3 new end, 4 the - arrow) dragged
/// <paramref name="Delta"/> world mm along the axis since the press; <paramref name="Shift"/>: on an end face, stretch instead of
/// moving the face.</summary>
public readonly record struct StretchPlaneDrag(int Handle, StretchDragKind Kind, float Delta, bool Shift);

/// <summary>A selection stroke over the model: from the surface point under the press to the surface point (or bed point) under
/// the pointer now. A press on the preview drawn with <see cref="SceneViewport.SetDecalSolid"/> gives that triangle's number in the
/// preview's opaque triangles (<see cref="PreviewTriangle"/>, else -1) and the barycentric <see cref="U"/>, <see cref="V"/> in
/// it, so the owner can find the same point on the model before the preview.</summary>
public readonly record struct StretchStroke(StretchDragKind Kind, Vector3 Start, Vector3 End, int PreviewTriangle = -1, float U = 0, float V = 0);

// With the tool open, a left drag that starts on a model draws a stroke (ends picked on the surface, else on the bed plane) that
// chooses the section; the two stretch arrows (lit shaft and cone past the object along the axis, a constant size on screen, drawn
// over the model) are taken within 14 DIP, the box's end faces and the blue new end within 12 DIP of their handle (6 DIP of an end
// face's outline), and dragged along the axis like a single-axis move handle (the drag plane contains the axis and faces the
// camera, axis x (ray x axis)). The press on the handles comes before the rings (the transform gizmo's, in the section's frame),
// the stroke after them. Drawing reuses the cut plane's translucent quads and its lit solids.
public sealed partial class SceneViewport
{
    private static readonly Vector3 StretchHighlight = new(1, .85f, .1f), StretchArrowColor = new(.7f, .2f, 1);
    // the arrows in DIP (outside the rings when they are shown): gap from the object, shaft length and radius, cone length and base radius (larger than the move cones)
    private const float StretchArrowGap = 10, StretchArrowShaft = 56, StretchArrowShaftRadius = 5, StretchArrowCone = 40, StretchArrowConeRadius = 18;
    private int stretchSolidArray, stretchSolidBuffer;
    private StretchPlanes? stretchPlanes;
    private bool stretchDirty, stretchEngaged;
    private int stretchVertexArray, stretchVertexBuffer, stretchQuads;
    private int stretchHover = -1, stretchHeld = -1;
    private Vector3 stretchNormal, stretchStart, stretchOrigin;
    private Vector3? strokeStart;
    private Point strokePress;
    private IPointer? stretchPointer;
    private bool stretchReleasing;
    private volatile bool paintOverlaySuppressed;

    public event Action<StretchPlaneDrag>? StretchPlaneDragged;

    public event Action<StretchStroke>? StretchStroked;

    /// <summary>The tool is open: a left drag starting on a model draws a selection stroke instead of moving or turning.</summary>
    public bool StretchStrokeEnabled
    {
        get => stretchEngaged;
        set { if (stretchEngaged == value) return; if (!value) CancelStretchDrag(); stretchEngaged = value; }
    }

    public void SetStretchPlanes(StretchPlanes? planes)
    {
        if (planes is not null && (!Finite(planes.Axis) || planes.ArrowPlus is { } ap && !Finite(ap) || planes.ArrowMinus is { } am && !Finite(am) || planes.Planes.Concat(planes.Sides).Any(p => !Finite(p.A) || !Finite(p.B) || !Finite(p.C) || !Finite(p.D))))
            throw new ArgumentOutOfRangeException(nameof(planes), "Stretch planes must be finite.");
        if (planes is null) CancelStretchDrag();
        else if (Gone(stretchHeld)) CancelStretchDrag();
        stretchPlanes = planes; stretchDirty = true;
        if (planes is null || Gone(stretchHover)) stretchHover = -1;
        bool Gone(int handle) => handle == 3 && planes!.NewEnd is null || handle == 2 && planes!.ArrowPlus is null || handle == 4 && planes!.ArrowMinus is null;
        if (!presentationSuspended) RequestNextFrameRendering();
        static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
    }

    public StretchPlanes? StretchPlanesSet => stretchPlanes;

    public int StretchPlaneActive => stretchHeld >= 0 ? stretchHeld : stretchHover;

    /// <summary>While true the paint overlays are not drawn (the local stretch preview hides the painted meshes).</summary>
    public bool PaintOverlaySuppressed
    {
        get => paintOverlaySuppressed;
        set { if (paintOverlaySuppressed == value) return; paintOverlaySuppressed = value; RequestNextFrameRendering(); }
    }

    private Vector3 HandlePoint(StretchPlanes planes, int handle) => handle switch
    {
        0 => planes.Start.Center, 1 => planes.End.Center, 2 => planes.ArrowPlus!.Value, 4 => planes.ArrowMinus!.Value, _ => NewEndHandle(planes.NewEnd!),
    };

    /// <summary>An arrow's shaft start, cone base and tip (world) and its world size of one DIP at its base; null when not offered.</summary>
    private (Vector3 From, Vector3 ConeBase, Vector3 Tip, Vector3 Direction, float Dip)? StretchArrowShape(StretchPlanes planes, int handle)
    {
        if ((handle == 2 ? planes.ArrowPlus : handle == 4 ? planes.ArrowMinus : null) is not { } at) return null;
        var direction = handle == 2 ? planes.Axis : -planes.Axis;
        var dip = CutWorldPerDip(at);
        var from = at + direction * (StretchArrowGap * dip);
        // past the section's rotate rings too: the arrow must not sit on a ring's grabber
        if (transformMode == TransformGizmoMode.Rotate && transformCutRings)
        {
            var clear = RotateRingRadius + 2 * StretchArrowGap * dip - Vector3.Dot(from - transformPivot, direction);
            if (clear > 0) from += direction * clear;
        }
        var coneBase = from + direction * (StretchArrowShaft * dip);
        return (from, coneBase, coneBase + direction * (StretchArrowCone * dip), direction, dip);
    }

    /// <summary>The arrows' screen ends (shaft start, tip) for tests and automation; null when not offered or off screen.</summary>
    public (Point From, Point Tip)? StretchArrowOnScreen(bool plus) =>
        stretchPlanes is { } planes && StretchArrowShape(planes, plus ? 2 : 4) is { } a && ProjectToViewport(a.From) is { } f && ProjectToViewport(a.Tip) is { } t
            ? (f, t) : null;

    /// <summary>The new end's handle: halfway from its centre to a corner, so at 100 % (new end on the end face) it does not sit on the
    /// end face's handle.</summary>
    private static Vector3 NewEndHandle(StretchPlane p) => (p.Center + p.B) / 2;

    private int HitStretch(Point p)
    {
        if (stretchPlanes is not { } planes) return -1;
        var best = double.MaxValue; var hit = -1;
        foreach (var arrow in new[] { 2, 4 })
            if (StretchArrowShape(planes, arrow) is { } a && ProjectToViewport(a.From) is { } f && ProjectToViewport(a.Tip) is { } t)
            {
                var d = SegmentDistance(p, f, t);
                if (d <= 14 && d < best) { best = d; hit = arrow; }
            }
        if (hit >= 0) return hit;
        foreach (var i in planes.NewEnd is null ? new[] { 0, 1 } : [0, 1, 3])
            if (ProjectToViewport(HandlePoint(planes, i)) is { } c)
            {
                var d = ((Vector)(p - c)).Length;
                if (d <= 12 && d < best) { best = d; hit = i; }
            }
        if (hit >= 0) return hit;
        foreach (var (plane, index) in new[] { (planes.Start, 0), (planes.End, 1) })
        {
            Vector3[] corners = [plane.A, plane.B, plane.C, plane.D];
            for (var k = 0; k < 4; k++)
                if (ProjectToViewport(corners[k]) is { } a && ProjectToViewport(corners[(k + 1) % 4]) is { } b)
                {
                    var d = SegmentDistance(p, a, b);
                    if (d <= 6 && d < best) { best = d; hit = index; }
                }
        }
        return hit;
    }

    private Vector3? StretchPlanePoint(Point p)
    {
        if (PickRayAt(p) is not { } ray) return null;
        var d = Vector3.Dot(ray.Direction, stretchNormal);
        if (Math.Abs(d) < 1e-7f) return null;
        return ray.Origin + ray.Direction * (Vector3.Dot(stretchOrigin - ray.Origin, stretchNormal) / d);
    }

    /// <summary>The model surface under <paramref name="p"/> as drawn: the scene meshes the preview hides do not count, the preview's
    /// own triangles (world space, <see cref="SetDecalSolid"/> with an identity instance) do.</summary>
    private Vector3? StrokeSurface(Point p) => StrokeSurfaceHit(p)?.Point;

    private (Vector3 Point, int Triangle, float U, float V)? StrokeSurfaceHit(Point p)
    {
        HashSet<(int, int, int)>? hidden = null;
        float[]? shown = null;
        lock (paintGate)
        {
            if (meshPreview is { } preview && ReferenceEquals(preview.Scene, scene))
                hidden = preview.Meshes.Where(x => x.Value is null && x.Key < scene.Count)
                    .Select(x => (scene[x.Key].ObjectIndex, scene[x.Key].InstanceIndex, scene[x.Key].VolumeIndex)).ToHashSet();
            if (decalSolid is { Instances: [var only] } solid && only.IsIdentity) shown = solid.Opaque;
        }
        var hit = ShownPick(p, hidden is null ? null : (o, i, v) => !hidden.Contains((o, i, v)));
        (Vector3 Point, int Triangle, float U, float V)? best = hit is { } h0 ? (h0.WorldHit, -1, 0f, 0f) : null;
        if (shown is null || PickRayAt(p) is not { } ray) return best;
        var bestDistance = best is { } b ? Vector3.Distance(b.Point, ray.Origin) : float.PositiveInfinity;
        var stride = SceneGeometry.Stride;
        for (var t = 0; t + 3 * stride <= shown.Length; t += 3 * stride)
        {
            var a = new Vector3(shown[t], shown[t + 1], shown[t + 2]);
            var e1 = new Vector3(shown[t + stride], shown[t + stride + 1], shown[t + stride + 2]) - a;
            var e2 = new Vector3(shown[t + 2 * stride], shown[t + 2 * stride + 1], shown[t + 2 * stride + 2]) - a;
            var h = Vector3.Cross(ray.Direction, e2); var det = Vector3.Dot(e1, h);
            if (MathF.Abs(det) < 1e-12f) continue;
            var inv = 1 / det; var s = ray.Origin - a; var u = inv * Vector3.Dot(s, h);
            if (u < 0 || u > 1) continue;
            var q = Vector3.Cross(s, e1); var v = inv * Vector3.Dot(ray.Direction, q);
            if (v < 0 || u + v > 1) continue;
            var distance = inv * Vector3.Dot(e2, q) * ray.Direction.Length();
            if (distance > 0 && distance < bestDistance)
            { bestDistance = distance; best = (ray.Origin + Vector3.Normalize(ray.Direction) * distance, t / (3 * stride), u, v); }
        }
        return best;
    }

    private Vector3? StrokePoint(Point p)
    {
        if (StrokeSurface(p) is { } hit) return hit;
        if (PickRayAt(p) is not { } ray || Math.Abs(ray.Direction.Z) < 1e-7f) return null;
        var s = -ray.Origin.Z / ray.Direction.Z;
        return s > 0 ? ray.Origin + ray.Direction * s : null;
    }

    /// <param name="stroke">False: only the handles (taken before the rings); true: only a stroke on the model (after the rings).</param>
    private bool StretchPressed(PointerPressedEventArgs e, bool stroke)
    {
        var point = e.GetCurrentPoint(this);
        if (!stretchEngaged || showToolpaths || !point.Properties.IsLeftButtonPressed || point.Properties.IsRightButtonPressed
            || point.Properties.IsMiddleButtonPressed || e.KeyModifiers.HasFlag(KeyModifiers.Control)) return false;
        var hit = stroke ? -1 : HitStretch(point.Position);
        if (hit < 0 && !stroke) return false;
        if (hit < 0)
        {
            if (StrokeSurfaceHit(point.Position) is not { } surface) return false;
            strokeStart = surface.Point; strokePress = point.Position;
            stretchPointer = e.Pointer; e.Pointer.Capture(this); e.Handled = true;
            StretchStroked?.Invoke(new(StretchDragKind.Move, surface.Point, surface.Point, surface.Triangle, surface.U, surface.V));
            return true;
        }
        if (stretchPlanes is not { } planes || PickRayAt(point.Position) is not { } ray) return false;
        var axis = planes.Axis;
        var normal = Vector3.Cross(axis, Vector3.Cross(ray.Direction, axis));
        if (normal.LengthSquared() < 1e-8f) return false;
        stretchNormal = Vector3.Normalize(normal); stretchOrigin = HandlePoint(planes, hit);
        if (StretchPlanePoint(point.Position) is not { } start) return false;
        stretchStart = start; stretchHeld = hit; stretchDirty = true;
        stretchPointer = e.Pointer; e.Pointer.Capture(this); e.Handled = true;
        RequestNextFrameRendering();
        return true;
    }

    private bool StretchMoved(PointerEventArgs e)
    {
        if (!stretchEngaged) return false;
        var buttons = e.GetCurrentPoint(this).Properties;
        if (strokeStart is { } from)
        {
            if (buttons.IsRightButtonPressed || buttons.IsMiddleButtonPressed || e.KeyModifiers.HasFlag(KeyModifiers.Control)) { CancelStretchDrag(); return false; }
            if (StrokePoint(e.GetPosition(this)) is { } to) StretchStroked?.Invoke(new(StretchDragKind.Move, from, to));
            e.Handled = true;
            return true;
        }
        if (stretchHeld < 0)
        {
            var hover = HitStretch(e.GetPosition(this));
            if (hover != stretchHover) { stretchHover = hover; stretchDirty = true; RequestNextFrameRendering(); }
            return false;
        }
        if (buttons.IsRightButtonPressed || buttons.IsMiddleButtonPressed || e.KeyModifiers.HasFlag(KeyModifiers.Control)) { CancelStretchDrag(); return false; }
        if (StretchPlanePoint(e.GetPosition(this)) is { } current)
            StretchPlaneDragged?.Invoke(new(stretchHeld, StretchDragKind.Move, StretchDelta(current), e.KeyModifiers.HasFlag(KeyModifiers.Shift)));
        e.Handled = true;
        return true;
    }

    private bool StretchReleased(PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Left || strokeStart is null && stretchHeld < 0) return false;
        var position = e.GetPosition(this);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var stroke = strokeStart; var handle = stretchHeld;
        var delta = handle >= 0 && StretchPlanePoint(position) is { } current ? StretchDelta(current) : 0;
        // A click without moving (within 3 DIP) is no stroke: it ends where it started.
        var end = stroke is not null ? ((Vector)(position - strokePress)).Length <= 3 ? stroke : StrokePoint(position) : null;
        strokeStart = null; stretchHeld = -1; stretchDirty = true;
        var pointer = stretchPointer; stretchPointer = null;
        stretchReleasing = true; try { pointer?.Capture(null); } finally { stretchReleasing = false; }
        e.Handled = true; RequestNextFrameRendering();
        if (stroke is { } s) StretchStroked?.Invoke(end is { } to ? new(StretchDragKind.End, s, to) : new(StretchDragKind.Cancel, s, s));
        else StretchPlaneDragged?.Invoke(new(handle, StretchDragKind.End, delta, shift));
        return true;
    }

    private float StretchDelta(Vector3 current) => Vector3.Dot(current - stretchStart, stretchPlanes?.Axis ?? Vector3.Zero);

    private void CancelStretchDrag()
    {
        if (stretchReleasing || stretchHeld < 0 && strokeStart is null) return;
        var handle = stretchHeld; var stroke = strokeStart;
        stretchHeld = -1; strokeStart = null; stretchDirty = true;
        var pointer = stretchPointer; stretchPointer = null;
        stretchReleasing = true; try { pointer?.Capture(null); } finally { stretchReleasing = false; }
        RequestNextFrameRendering();
        if (stroke is { } s) StretchStroked?.Invoke(new(StretchDragKind.Cancel, s, s));
        else StretchPlaneDragged?.Invoke(new(handle, StretchDragKind.Cancel, 0, false));
    }

    private unsafe void RenderStretchPlanes(GlInterface gl, Matrix4x4 matrix, Matrix4x4 view)
    {
        if (stretchPlanes is not { } planes || program == 0 || flatProgram == 0 || showToolpaths) return;
        if (stretchVertexArray == 0) { stretchVertexArray = gl.GenVertexArray(); stretchVertexBuffer = gl.GenBuffer(); stretchDirty = true; }
        gl.BindVertexArray(stretchVertexArray); gl.BindBuffer(0x8892, stretchVertexBuffer);
        if (stretchDirty)
        {
            var quads = new List<(Vector3, Vector3, Vector3, Vector3, Vector3)>();
            var active = StretchPlaneActive;
            foreach (var side in planes.Sides) quads.Add((side.A, side.B, side.C, side.D, side.Color));
            var size = .06f * MathF.Min(Vector3.Distance(planes.Start.A, planes.Start.B), Vector3.Distance(planes.Start.A, planes.Start.D));
            void Handle(Vector3 c, Vector3 u, Vector3 w, Vector3 color)
            {
                if (size <= 0 || u.LengthSquared() < 1e-12f || w.LengthSquared() < 1e-12f) return;
                u = Vector3.Normalize(u) * size; w = Vector3.Normalize(w) * size;
                quads.Add((c - u - w, c + u - w, c + u + w, c - u + w, color));
            }
            var faces = new List<StretchPlane> { planes.Start, planes.End };
            if (planes.NewEnd is { } newEnd) faces.Add(newEnd);
            for (var i = 0; i < faces.Count; i++)
            {
                var p = faces[i]; var handle = i == 2 ? 3 : i;
                var color = handle == active ? StretchHighlight : p.Color;
                quads.Add((p.A, p.B, p.C, p.D, color));
                Handle(handle == 3 ? NewEndHandle(p) : p.Center, p.B - p.A, p.D - p.A, color);
            }
            var vertices = TranslucentQuadVertices(quads);
            fixed (float* pointer = vertices) gl.BufferData(0x8892, vertices.Length * sizeof(float), (nint)pointer, 0x88E8);
            stretchQuads = quads.Count; stretchDirty = false;
        }
        DrawTranslucentQuads(gl, matrix, view, stretchQuads);
        // the arrows: rebuilt every frame (their size follows the camera), over the model
        var solids = new List<float>();
        foreach (var arrow in new[] { 2, 4 })
        {
            if (StretchArrowShape(planes, arrow) is not { } a) continue;
            var color = StretchPlaneActive == arrow ? StretchHighlight : StretchArrowColor;
            AddCylinder(solids, a.From, a.ConeBase, StretchArrowShaftRadius * a.Dip, color);
            AddCone(solids, a.ConeBase, a.Direction, StretchArrowConeRadius * a.Dip, StretchArrowCone * a.Dip, color);
        }
        if (solids.Count > 0) DrawLitSolids(gl, matrix, view, [.. solids], ref stretchSolidArray, ref stretchSolidBuffer);
    }

    private static void AddCylinder(List<float> o, Vector3 from, Vector3 to, float radius, Vector3 color)
    {
        var axis = Vector3.Normalize(to - from);
        var side = Vector3.Normalize(Vector3.Cross(axis, Math.Abs(axis.Z) < .9f ? Vector3.UnitZ : Vector3.UnitX));
        var up = Vector3.Cross(axis, side);
        var inside = (from + to) / 2;
        for (var i = 0; i < 24; i++)
        {
            float a0 = i * MathF.Tau / 24, a1 = (i + 1) * MathF.Tau / 24;
            Vector3 r0 = (MathF.Cos(a0) * side + MathF.Sin(a0) * up) * radius, r1 = (MathF.Cos(a1) * side + MathF.Sin(a1) * up) * radius;
            Tri(o, inside, from + r0, to + r0, to + r1, color);
            Tri(o, inside, from + r0, to + r1, from + r1, color);
            Tri(o, inside, from, from + r1, from + r0, color);
        }
    }

    private void ReleaseStretchPlanes(GlInterface? gl)
    {
        if (gl is not null)
        {
            if (stretchVertexBuffer != 0) gl.DeleteBuffer(stretchVertexBuffer);
            if (stretchVertexArray != 0) gl.DeleteVertexArray(stretchVertexArray);
            if (stretchSolidBuffer != 0) gl.DeleteBuffer(stretchSolidBuffer);
            if (stretchSolidArray != 0) gl.DeleteVertexArray(stretchSolidArray);
        }
        stretchVertexArray = stretchVertexBuffer = stretchQuads = stretchSolidArray = stretchSolidBuffer = 0; stretchDirty = true;
    }
}
