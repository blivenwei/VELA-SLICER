using System.Numerics;
using Avalonia;
using Avalonia.Input;
using Avalonia.OpenGL;
using Vector = Avalonia.Vector;

namespace Vela.Rendering;

public sealed record StretchPlane(Vector3 A, Vector3 B, Vector3 C, Vector3 D, Vector3 Color)
{
    public Vector3 Center => (A + B + C + D) / 4;
}

/// <summary>
/// The local stretch overlay: the selection box (its two end faces <see cref="Start"/> and <see cref="End"/>, each with a handle,
/// and its <see cref="Sides"/>), the new end of the section (<see cref="NewEnd"/>), the centre arrow handle at <see cref="Arrow"/>,
/// and the world direction (unit) everything is dragged along.
/// </summary>
public sealed record StretchPlanes(StretchPlane Start, StretchPlane End, StretchPlane? NewEnd, IReadOnlyList<StretchPlane> Sides, Vector3 Arrow, Vector3 Axis)
{
    /// <summary>The draggable parts by handle number: 0 start face, 1 end face, 2 the arrow, 3 the new end.</summary>
    public IEnumerable<StretchPlane> Planes => NewEnd is null ? [Start, End] : [Start, End, NewEnd];
}

public enum StretchDragKind { Move, End, Cancel }

/// <summary>Handle <paramref name="Handle"/> (0 start face, 1 end face, 2 arrow, 3 new end) dragged <paramref name="Delta"/> world
/// mm along the axis since the press; <paramref name="Shift"/>: on an end face, stretch instead of moving the face.</summary>
public readonly record struct StretchPlaneDrag(int Handle, StretchDragKind Kind, float Delta, bool Shift);

/// <summary>A selection stroke over the model: from the surface point under the press to the surface point (or bed point) under
/// the pointer now. A press on the preview drawn with <see cref="SceneViewport.SetDecalSolid"/> gives that triangle's number in the
/// preview's opaque triangles (<see cref="PreviewTriangle"/>, else -1) and the barycentric <see cref="U"/>, <see cref="V"/> in
/// it, so the owner can find the same point on the model before the preview.</summary>
public readonly record struct StretchStroke(StretchDragKind Kind, Vector3 Start, Vector3 End, int PreviewTriangle = -1, float U = 0, float V = 0);

// With the tool open, a left drag that starts on a model draws a stroke (ends picked on the surface, else on the bed plane) that
// chooses the section; the box's end faces, the centre arrow and the blue new end are taken within 12 DIP of their handle (6 DIP
// of an end face's outline) and dragged along the axis like a single-axis move handle (the drag plane contains the axis and faces
// the camera, axis × (ray × axis)). Drawing reuses the cut plane's translucent quads.
public sealed partial class SceneViewport
{
    private static readonly Vector3 StretchHighlight = new(1, .85f, .1f), StretchArrowColor = new(.2f, .45f, 1);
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
        if (planes is not null && (!Finite(planes.Axis) || !Finite(planes.Arrow) || planes.Planes.Concat(planes.Sides).Any(p => !Finite(p.A) || !Finite(p.B) || !Finite(p.C) || !Finite(p.D))))
            throw new ArgumentOutOfRangeException(nameof(planes), "Stretch planes must be finite.");
        if (planes is null) CancelStretchDrag();
        else if (planes is not null && stretchHeld == 3 && planes.NewEnd is null) CancelStretchDrag();
        stretchPlanes = planes; stretchDirty = true;
        if (planes is null || stretchHover == 3 && planes.NewEnd is null) stretchHover = -1;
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
        0 => planes.Start.Center, 1 => planes.End.Center, 2 => planes.Arrow, _ => NewEndHandle(planes.NewEnd!),
    };

    /// <summary>The new end's handle: halfway from its centre to a corner, so at 100 % (new end on the end face) it does not sit on the
    /// end face's handle.</summary>
    private static Vector3 NewEndHandle(StretchPlane p) => (p.Center + p.B) / 2;

    private int HitStretch(Point p)
    {
        if (stretchPlanes is not { } planes) return -1;
        var best = double.MaxValue; var hit = -1;
        for (var i = 0; i < (planes.NewEnd is null ? 3 : 4); i++)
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

    private bool StretchPressed(PointerPressedEventArgs e)
    {
        var point = e.GetCurrentPoint(this);
        if (!stretchEngaged || showToolpaths || !point.Properties.IsLeftButtonPressed || point.Properties.IsRightButtonPressed
            || point.Properties.IsMiddleButtonPressed || e.KeyModifiers.HasFlag(KeyModifiers.Control)) return false;
        var hit = HitStretch(point.Position);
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
            var arrowColor = active == 2 ? StretchHighlight : StretchArrowColor;
            var across = planes.Start.B - planes.Start.A;
            Handle(planes.Arrow, across, planes.Axis, arrowColor);
            if (across.LengthSquared() > 1e-12f)
            {
                var half = Vector3.Normalize(across) * size * .25f; var reach = planes.Axis * size * 3;
                quads.Add((planes.Arrow - half, planes.Arrow + half, planes.Arrow + half + reach, planes.Arrow - half + reach, arrowColor));
            }
            var vertices = TranslucentQuadVertices(quads);
            fixed (float* pointer = vertices) gl.BufferData(0x8892, vertices.Length * sizeof(float), (nint)pointer, 0x88E8);
            stretchQuads = quads.Count; stretchDirty = false;
        }
        DrawTranslucentQuads(gl, matrix, view, stretchQuads);
    }

    private void ReleaseStretchPlanes(GlInterface? gl)
    {
        if (gl is not null)
        {
            if (stretchVertexBuffer != 0) gl.DeleteBuffer(stretchVertexBuffer);
            if (stretchVertexArray != 0) gl.DeleteVertexArray(stretchVertexArray);
        }
        stretchVertexArray = stretchVertexBuffer = stretchQuads = 0; stretchDirty = true;
    }
}
