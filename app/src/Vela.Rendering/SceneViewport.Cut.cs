using System.Numerics;
using Avalonia;
using Avalonia.Input;
using Avalonia.OpenGL;
using Vela.Contracts;
using Vector = Avalonia.Vector;

namespace Vela.Rendering;

/// <summary>The cut tool's plane as drawn: centre, its own X / Y axes and normal (unit, world), the plane square's half side
/// (world mm) and whether a cut through it is possible (else drawn in the error colour). With <see cref="Groove"/> (Dovetail mode)
/// the plane is drawn with the groove sunk into it and a second grabber sits on the plane's X axis.</summary>
public sealed record CutGizmoView(Vector3 Center, Vector3 AxisX, Vector3 AxisY, Vector3 Normal, float HalfSize, bool Valid, CutGrooveView? Groove = null);

/// <summary>A drag of the cut plane (<see cref="Handle"/> 0 the plane, 1 the grabber on the normal, 2 the Dovetail mode's grabber on
/// the plane's X axis): <see cref="Delta"/> world mm since the press, along the normal (handles 0 and 1) or along the X axis (2).</summary>
public readonly record struct CutPlaneDrag(int Handle, StretchDragKind Kind, float Delta);

/// <summary>The Dovetail preview of the selected object (Bambu set_dovetail_clip): the matrix from world to the groove's frame
/// (row-vector form) and the four planes the cut parts the model by, each (normal, offset) in that frame: the upper plane, the lower
/// plane and the two wings. A point is coloured as the upper half above the upper plane, or when it is not below the lower plane
/// and not on the normal's side of either wing.</summary>
public readonly record struct CutDovetailClip(Matrix4x4 WorldToGroove, Vector4 Upper, Vector4 Lower, Vector4 Wing1, Vector4 Wing2);

// After Bambu GLGizmoAdvancedCut: the plane drawn translucent over the scene in the original's colours, its grabber on the normal
// (a line from the centre and a yellow cube), both dragged along the normal (the start's foot on the mouse ray, its component on
// the normal). The rings are the transform gizmo's rotate rings in the plane's frame (MainWindow sets them). The selected object is
// coloured by side while the tool is open (upper cyan, lower magenta), in the scene program's decal block.
public sealed partial class SceneViewport
{
    private static readonly Vector3 CutGrabberColor = new(1, 1, 0), CutGrabberHoverColor = new(.7f, .7f, 0);
    // Bambu CUT_PLANE_DEF_COLOR {0.9, 0.9, 0.9, 0.5} and CUT_PLANE_ERR_COLOR {1.0, 0.8, 0.8, 0.5} (GLGizmoAdvancedCut.cpp 56-57):
    // light grey while the cut is possible, light red while it is not; the Dovetail plane 0.1 more transparent (1673-1676). The
    // plane keeps its colour under the pointer and has no outline.
    internal static readonly Vector3 CutPlaneValidColor = new(.9f, .9f, .9f), CutPlaneErrorColor = new(1, .8f, .8f);
    internal const float CutPlaneOpacity = .5f, CutDovetailPlaneOpacity = CutPlaneOpacity - .1f;

    /// <summary>The colour and the opacity the plane of <paramref name="g"/> is drawn in.</summary>
    internal static (Vector3 Colour, float Opacity) CutPlaneLook(CutGizmoView g) =>
        (g.Valid ? CutPlaneValidColor : CutPlaneErrorColor, g.Groove is null ? CutPlaneOpacity : CutDovetailPlaneOpacity);
    private CutGizmoView? cutGizmo;
    private int cutPlaneVertexArray, cutPlaneVertexBuffer, cutSolidArray, cutSolidBuffer;
    private int cutHover = -1, cutHeld = -1;
    private Vector3 cutDragStart, cutDragNormal;
    private IPointer? cutPointer;
    private bool cutReleasing;
    private Vector4? cutColorPlane;
    private CutDovetailClip? cutDovetailClip;
    private int cutColorOnLocation = -1, cutColorPlaneLocation = -1, cutDovetailMatrixLocation = -1;
    private int cutDovetailUpperLocation = -1, cutDovetailLowerLocation = -1, cutDovetailWing1Location = -1, cutDovetailWing2Location = -1;
    private unsafe delegate* unmanaged<int, int, byte, float*, void> cutUniformMatrix4fv;
    private CutGrooveShape? cutGrooveShape;

    public event Action<CutPlaneDrag>? CutPlaneDragged;

    /// <summary>The cut tool's plane (null hides it and cancels a drag). A drag in progress survives a new plane.</summary>
    public void SetCutGizmo(CutGizmoView? view)
    {
        if (view is not null && (!Finite(view.Center) || !Finite(view.AxisX) || !Finite(view.AxisY) || !Finite(view.Normal) || !float.IsFinite(view.HalfSize) || view.HalfSize < 0))
            throw new ArgumentOutOfRangeException(nameof(view), "Cut plane must be finite.");
        if (view is null) { CancelCutDrag(); cutHover = -1; }
        cutGizmo = view;
        if (!presentationSuspended) RequestNextFrameRendering();
        static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
    }

    public CutGizmoView? CutGizmoSet => cutGizmo;

    public int CutHitAt(Point p) => HitCut(p);

    public Point? CutGrabberOnScreen => cutGizmo is { } g ? ProjectToViewport(CutGrabberPoint(g)) : null;

    /// <summary>The Dovetail mode's grabber on the plane's X axis, null in Planar mode.</summary>
    public Point? CutGrabberXOnScreen => cutGizmo is { Groove: not null } g ? ProjectToViewport(CutGrabberXPoint(g)) : null;

    public int CutGizmoActive => cutHeld >= 0 ? cutHeld : cutHover;

    /// <summary>The cut colours of the selected meshes: world points p with Xyz·p &gt; W cyan (upper half), the others magenta; null
    /// draws them as usual. Needs the decal-capable scene program (<see cref="PaintSectionDrawn"/>).</summary>
    public Vector4? CutColorPlane
    {
        get { lock (paintGate) return cutColorPlane; }
        set { lock (paintGate) cutColorPlane = value; RequestNextFrameRendering(); }
    }

    /// <summary>With <see cref="CutColorPlane"/> set: the selected meshes are coloured as the Dovetail cut will part them (the
    /// tongue with the upper half) instead of by the side of the plane; null colours by the plane.</summary>
    public CutDovetailClip? CutDovetailClip
    {
        get { lock (paintGate) return cutDovetailClip; }
        set { lock (paintGate) cutDovetailClip = value; RequestNextFrameRendering(); }
    }

    /// <summary>The grabber's centre: on the normal, half the gizmo radius from the plane's centre; the gizmo radius is the rotate
    /// rings' (Bambu render_cut_plane_and_grabbers, GLGizmoAdvancedCut.cpp 1689-1692: modify_radius, then times 0.5).</summary>
    internal Vector3 CutGrabberPoint(CutGizmoView g) => g.Center + g.Normal * (.5f * RotateRingRadius);

    /// <summary>The Dovetail mode's second grabber: on the plane's X axis, at the same distance (1766).</summary>
    internal Vector3 CutGrabberXPoint(CutGizmoView g) => g.Center + g.AxisX * (.5f * RotateRingRadius);

    private CutGrooveShape CutGrooveShapeOf(CutGrooveView groove)
    {
        if (cutGrooveShape is { } cached && cached.Groove == groove) return cached;
        return cutGrooveShape = CutGrooveShape.Build(groove);
    }

    private float CutWorldPerDip(Vector3 at)
    {
        if (ProjectToViewport(at) is not { } p || PickRayAt(p) is not { } a || PickRayAt(p + new Vector(100, 0)) is not { } b) return .2f;
        var denom = Vector3.Dot(b.Direction, a.Direction);
        if (Math.Abs(denom) < 1e-7f) return .2f;
        var q = b.Origin + b.Direction * (Vector3.Dot(at - b.Origin, a.Direction) / denom);
        return Math.Clamp(Vector3.Distance(q, at) / 100, 1e-4f, 1000f);
    }

    private (Vector3 A, Vector3 B, Vector3 C, Vector3 D) CutQuad(CutGizmoView g)
    {
        var u = g.AxisX * g.HalfSize; var v = g.AxisY * g.HalfSize;
        return (g.Center - u - v, g.Center + u - v, g.Center + u + v, g.Center - u + v);
    }

    private int HitCut(Point p)
    {
        if (cutGizmo is not { } g || showToolpaths) return -1;
        if (ProjectToViewport(g.Center) is { } o)
        {
            var half = TransformGrabberDip / 2 + 2;
            bool On(Vector3 grabber) => ProjectToViewport(grabber) is { } c && (Math.Abs(p.X - c.X) <= half && Math.Abs(p.Y - c.Y) <= half || SegmentDistance(p, o, c) <= 4);
            if (On(CutGrabberPoint(g))) return 1;
            if (g.Groove is not null && On(CutGrabberXPoint(g))) return 2;
        }
        if (PickRayAt(p) is not { } ray) return -1;
        if (g.Groove is { } groove)
        {
            // the plane's model is the groove shape (Bambu picks m_plane): the ray in the plane's frame
            Vector3 Local(Vector3 v) => new(Vector3.Dot(v, g.AxisX), Vector3.Dot(v, g.AxisY), Vector3.Dot(v, g.Normal));
            return CutGrooveShapeOf(groove).Hit(Local(ray.Origin - g.Center), Local(ray.Direction)) is not null ? 0 : -1;
        }
        var d = Vector3.Dot(ray.Direction, g.Normal);
        if (Math.Abs(d) < 1e-6f) return -1;
        var t = Vector3.Dot(g.Center - ray.Origin, g.Normal) / d;
        if (t <= 0) return -1;
        var local = ray.Origin + ray.Direction * t - g.Center;
        return Math.Abs(Vector3.Dot(local, g.AxisX)) <= g.HalfSize && Math.Abs(Vector3.Dot(local, g.AxisY)) <= g.HalfSize ? 0 : -1;
    }

    /// <summary>The drag start's foot on the mouse ray, its component on the normal (as Bambu calc_projection).</summary>
    private float? CutDragDelta(Point p)
    {
        if (PickRayAt(p) is not { } ray || ray.Direction.LengthSquared() <= 0) return null;
        var inters = ray.Origin + Vector3.Dot(cutDragStart - ray.Origin, ray.Direction) / ray.Direction.LengthSquared() * ray.Direction;
        return Vector3.Dot(inters - cutDragStart, cutDragNormal);
    }

    /// <param name="grabberOnly">Only the grabber: it is taken before the rotate rings, which it sits on (Bambu picks the cube drawn over them).</param>
    private bool CutPressed(PointerPressedEventArgs e, bool grabberOnly = false)
    {
        var point = e.GetCurrentPoint(this);
        if (cutGizmo is not { } g || showToolpaths || !point.Properties.IsLeftButtonPressed || point.Properties.IsRightButtonPressed
            || point.Properties.IsMiddleButtonPressed || e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Shift)) return false;
        var hit = HitCut(point.Position);
        if (hit < 0 || grabberOnly && hit == 0) return false;
        cutDragNormal = hit == 2 ? g.AxisX : g.Normal;
        if (hit == 1) cutDragStart = CutGrabberPoint(g);
        else if (hit == 2) cutDragStart = CutGrabberXPoint(g);
        else
        {
            if (PickRayAt(point.Position) is not { } ray) return false;
            var d = Vector3.Dot(ray.Direction, g.Normal);
            if (Math.Abs(d) < 1e-6f) return false;
            cutDragStart = ray.Origin + ray.Direction * (Vector3.Dot(g.Center - ray.Origin, g.Normal) / d);
        }
        cutHeld = hit;
        cutPointer = e.Pointer; e.Pointer.Capture(this); e.Handled = true;
        RequestNextFrameRendering();
        CutPlaneDragged?.Invoke(new(hit, StretchDragKind.Move, 0));
        return true;
    }

    private bool CutMoved(PointerEventArgs e)
    {
        if (cutGizmo is null) return false;
        var buttons = e.GetCurrentPoint(this).Properties;
        if (cutHeld < 0)
        {
            if (buttons.IsLeftButtonPressed || buttons.IsRightButtonPressed || buttons.IsMiddleButtonPressed) return false;
            var hover = HitCut(e.GetPosition(this));
            if (hover != cutHover) { cutHover = hover; RequestNextFrameRendering(); }
            return false;
        }
        if (buttons.IsRightButtonPressed || buttons.IsMiddleButtonPressed) { CancelCutDrag(); return false; }
        if (CutDragDelta(e.GetPosition(this)) is { } delta) CutPlaneDragged?.Invoke(new(cutHeld, StretchDragKind.Move, delta));
        e.Handled = true;
        return true;
    }

    private bool CutReleased(PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Left || cutHeld < 0) return false;
        var handle = cutHeld;
        var delta = CutDragDelta(e.GetPosition(this)) ?? 0;
        cutHeld = -1;
        var pointer = cutPointer; cutPointer = null;
        cutReleasing = true; try { pointer?.Capture(null); } finally { cutReleasing = false; }
        e.Handled = true; RequestNextFrameRendering();
        CutPlaneDragged?.Invoke(new(handle, StretchDragKind.End, delta));
        return true;
    }

    public void CancelCutDrag()
    {
        if (cutReleasing || cutHeld < 0) return;
        var handle = cutHeld;
        cutHeld = -1;
        var pointer = cutPointer; cutPointer = null;
        cutReleasing = true; try { pointer?.Capture(null); } finally { cutReleasing = false; }
        RequestNextFrameRendering();
        CutPlaneDragged?.Invoke(new(handle, StretchDragKind.Cancel, 0));
    }

    private unsafe void RenderCutPlane(GlInterface gl, Matrix4x4 matrix, Matrix4x4 view)
    {
        if (cutGizmo is not { } g || program == 0 || flatProgram == 0 || showToolpaths) return;
        if (cutPlaneVertexArray == 0)
        {
            cutPlaneVertexArray = gl.GenVertexArray(); cutPlaneVertexBuffer = gl.GenBuffer();
        }
        gl.BindVertexArray(cutPlaneVertexArray); gl.BindBuffer(0x8892, cutPlaneVertexBuffer);
        var fill = CutPlaneTriangles(g);
        var (colour, opacity) = CutPlaneLook(g);
        var plane = CutPlaneVertices(fill, colour);
        fixed (float* pointer = plane) gl.BufferData(0x8892, plane.Length * sizeof(float), (nint)pointer, 0x88E8);
        DrawCutPlane(gl, matrix, view, fill.Count, opacity);
        var grabber = CutGrabberPoint(g);
        var grabberX = g.Groove is null ? (Vector3?)null : CutGrabberXPoint(g);
        float[] line = [g.Center.X, g.Center.Y, g.Center.Z, 1, 1, 0, grabber.X, grabber.Y, grabber.Z, 1, 1, 0];
        if (grabberX is { } gx) line = [.. line, g.Center.X, g.Center.Y, g.Center.Z, 1, 1, 0, gx.X, gx.Y, gx.Z, 1, 1, 0];
        fixed (float* pointer = line) gl.BufferData(0x8892, line.Length * sizeof(float), (nint)pointer, 0x88E8);
        gl.VertexAttribPointer(0, 3, 0x1406, 0, 24, 0); gl.VertexAttribPointer(1, 3, 0x1406, 0, 24, 12);
        gl.EnableVertexAttribArray(0); gl.EnableVertexAttribArray(1);
        gl.UseProgram(flatProgram); gl.UniformMatrix4fv(flatMatrixLocation, 1, false, &matrix);
        gl.Disable(0x0B71); gl.DrawArrays(0x0001, 0, line.Length / 6); gl.Enable(0x0B71);
        var solids = new List<float>();
        var size = (float)TransformGrabberDip * CutWorldPerDip(grabber);
        AddCube(solids, grabber, g.AxisX, g.AxisY, g.Normal, size, CutGizmoActive == 1 ? CutGrabberHoverColor : CutGrabberColor);
        if (grabberX is { } x) AddCube(solids, x, g.AxisX, g.AxisY, g.Normal, size, CutGizmoActive == 2 ? CutGrabberHoverColor : CutGrabberColor);
        DrawLitSolids(gl, matrix, view, [.. solids], ref cutSolidArray, ref cutSolidBuffer);
    }

    /// <summary>Lit solids (position, normal, colour per vertex) over the scene without a depth test, lit like the transform
    /// grabbers (the cut grabber, the stretch arrows).</summary>
    private unsafe void DrawLitSolids(GlInterface gl, Matrix4x4 matrix, Matrix4x4 view, float[] solid, ref int array, ref int buffer)
    {
        if (solid.Length == 0 || !EnsureMeasureSolidProgram(gl)) return;
        if (array == 0) { array = gl.GenVertexArray(); buffer = gl.GenBuffer(); }
        gl.BindVertexArray(array); gl.BindBuffer(0x8892, buffer);
        fixed (float* pointer = solid) gl.BufferData(0x8892, solid.Length * sizeof(float), (nint)pointer, 0x88E8);
        gl.VertexAttribPointer(0, 3, 0x1406, 0, 36, 0); gl.VertexAttribPointer(1, 3, 0x1406, 0, 36, 12); gl.VertexAttribPointer(2, 3, 0x1406, 0, 36, 24);
        gl.EnableVertexAttribArray(0); gl.EnableVertexAttribArray(1); gl.EnableVertexAttribArray(2);
        gl.UseProgram(measureSolidProgram);
        gl.UniformMatrix4fv(measureSolidViewProjection, 1, false, &matrix);
        gl.UniformMatrix4fv(measureSolidView, 1, false, &view);
        if (glUniform1f == null) glUniform1f = (delegate* unmanaged<int, float, void>)gl.GetProcAddress("glUniform1f");
        if (glUniform1f != null && measureSolidEmission >= 0) glUniform1f(measureSolidEmission, BambuGrabberEmission);
        gl.Disable(0x0B71); gl.Disable(0x0BE2);
        gl.DrawArrays(0x0004, 0, solid.Length / SceneGeometry.Stride);
        gl.Enable(0x0B71);
    }

    private unsafe void UniformCutColor(bool selected)
    {
        if (sectionUniform1i == null || cutColorOnLocation < 0) return;
        Vector4? plane; CutDovetailClip? dovetail; lock (paintGate) { plane = cutColorPlane; dovetail = cutDovetailClip; }
        var on = selected && plane is not null;
        // 2: by the groove (Dovetail), 1: by the side of the plane
        if (on && dovetail is { } clip && sectionUniform4f != null && cutUniformMatrix4fv != null && cutDovetailMatrixLocation >= 0
            && cutDovetailUpperLocation >= 0 && cutDovetailLowerLocation >= 0 && cutDovetailWing1Location >= 0 && cutDovetailWing2Location >= 0)
        {
            sectionUniform1i(cutColorOnLocation, 2);
            var m = clip.WorldToGroove;
            cutUniformMatrix4fv(cutDovetailMatrixLocation, 1, 0, (float*)&m);
            sectionUniform4f(cutDovetailUpperLocation, clip.Upper.X, clip.Upper.Y, clip.Upper.Z, clip.Upper.W);
            sectionUniform4f(cutDovetailLowerLocation, clip.Lower.X, clip.Lower.Y, clip.Lower.Z, clip.Lower.W);
            sectionUniform4f(cutDovetailWing1Location, clip.Wing1.X, clip.Wing1.Y, clip.Wing1.Z, clip.Wing1.W);
            sectionUniform4f(cutDovetailWing2Location, clip.Wing2.X, clip.Wing2.Y, clip.Wing2.Z, clip.Wing2.W);
            return;
        }
        sectionUniform1i(cutColorOnLocation, on ? 1 : 0);
        if (on && sectionUniform4f != null && cutColorPlaneLocation >= 0) sectionUniform4f(cutColorPlaneLocation, plane!.Value.X, plane.Value.Y, plane.Value.Z, plane.Value.W);
    }

    /// <summary>The plane's triangles in world space: the square in Planar mode, in Dovetail mode the groove shape in the plane's
    /// frame (the triangles that can be drawn).</summary>
    internal List<Vector3> CutPlaneTriangles(CutGizmoView g)
    {
        if (g.Groove is not { } groove) { var (a, b, c, d) = CutQuad(g); return [a, b, c, a, c, d]; }
        var shape = CutGrooveShapeOf(groove);
        var fill = new List<Vector3>(shape.Triangles.Length);
        for (var t = 0; t < shape.Triangles.Length / 3; t++)
            if (shape.Drawable(t))
                for (var k = 3 * t; k < 3 * t + 3; k++) { var v = shape.Vertices[shape.Triangles[k]]; fill.Add(g.Center + g.AxisX * v.X + g.AxisY * v.Y + g.Normal * v.Z); }
        return fill;
    }

    /// <summary>Vertices of the cut plane's triangles for <see cref="DrawCutPlane"/> (scene layout): each triangle lit by its own
    /// normal, in one colour.</summary>
    internal static float[] CutPlaneVertices(IReadOnlyList<Vector3> fill, Vector3 color)
    {
        var vertices = new float[fill.Count * SceneGeometry.Stride];
        for (var i = 0; i + 2 < fill.Count; i += 3)
        {
            var normal = Vector3.Cross(fill[i + 1] - fill[i], fill[i + 2] - fill[i]);
            normal = normal.LengthSquared() > 0 && float.IsFinite(normal.LengthSquared()) ? Vector3.Normalize(normal) : Vector3.UnitZ;
            for (var k = i; k < i + 3; k++)
            {
                var at = k * SceneGeometry.Stride;
                vertices[at] = fill[k].X; vertices[at + 1] = fill[k].Y; vertices[at + 2] = fill[k].Z;
                vertices[at + 3] = normal.X; vertices[at + 4] = normal.Y; vertices[at + 5] = normal.Z;
                vertices[at + 6] = color.X; vertices[at + 7] = color.Y; vertices[at + 8] = color.Z;
            }
        }
        return vertices;
    }

    /// <summary>Draws the cut plane's <paramref name="count"/> triangle vertices from the bound buffer above the scene: lit like the
    /// scene, at <paramref name="opacity"/>, with no depth test and no depth written, and no outline. Bambu clears the depth buffer,
    /// draws the plane and clears it again (render_cut_plane_and_grabbers, GLGizmoAdvancedCut.cpp 1665-1686: "Draw cut plane above
    /// PartPlate / scene geometry"); this frame still draws overlays hidden by the scene after the plane (the selection box), so the
    /// depth buffer is left as it is. Display only: no pick target.</summary>
    private unsafe void DrawCutPlane(GlInterface gl, Matrix4x4 matrix, Matrix4x4 view, int count, float opacity)
    {
        if (glBlendFunc == null) glBlendFunc = (delegate* unmanaged<int, int, void>)gl.GetProcAddress("glBlendFunc");
        if (glUniform1f == null) glUniform1f = (delegate* unmanaged<int, float, void>)gl.GetProcAddress("glUniform1f");
        if (count == 0 || glBlendFunc == null || glUniform1f == null || alphaLocation < 0) return;
        BindSceneLayout(gl);
        gl.UseProgram(program);
        SetSceneUniforms(gl);
        gl.UniformMatrix4fv(matrixLocation, 1, false, &matrix);
        gl.UniformMatrix4fv(viewLocation, 1, false, &view);
        if (glUniform1i != null && highlightLocation >= 0) glUniform1i(highlightLocation, 0);
        UniformCutColor(false);
        gl.Enable(0x0BE2); glBlendFunc(0x0302, 0x0303); gl.DepthMask(0); gl.Disable(0x0B71);
        try
        {
            glUniform1f(alphaLocation, opacity);
            gl.DrawArrays(0x0004, 0, count);
            glUniform1f(alphaLocation, 1);
        }
        finally { gl.DepthMask(1); gl.Enable(0x0B71); gl.Disable(0x0BE2); }
    }

    /// <summary>The orange of the local stretch tool's section planes (the cut plane's too, before it took the original's colours).</summary>
    public static readonly Vector3 CutPlaneColor = new(1, .42f, .06f);

    /// <summary>
    /// Vertices of translucent quads for <see cref="DrawTranslucentQuads"/> (scene layout): all fill triangles first (6 vertices each,
    /// normal +Z), then all outlines (8 line vertices each).
    /// </summary>
    internal static float[] TranslucentQuadVertices(IReadOnlyList<(Vector3 A, Vector3 B, Vector3 C, Vector3 D, Vector3 Color)> quads)
    {
        var vertices = new float[quads.Count * 14 * SceneGeometry.Stride];
        var at = 0;
        void Put(Vector3 p, Vector3 color)
        {
            vertices[at] = p.X; vertices[at + 1] = p.Y; vertices[at + 2] = p.Z;
            vertices[at + 5] = 1;
            vertices[at + 6] = color.X; vertices[at + 7] = color.Y; vertices[at + 8] = color.Z;
            at += SceneGeometry.Stride;
        }
        foreach (var (a, b, c, d, color) in quads) foreach (var p in new[] { a, b, c, a, c, d }) Put(p, color);
        foreach (var (a, b, c, d, color) in quads) foreach (var p in new[] { a, b, b, c, c, d, d, a }) Put(p, color);
        return vertices;
    }

    /// <summary>Draws <paramref name="quads"/> quads from the bound buffer: the fills at 24 % opacity without writing depth, then the
    /// outlines over the model. Display only: no pick target.</summary>
    private unsafe void DrawTranslucentQuads(GlInterface gl, Matrix4x4 matrix, Matrix4x4 view, int quads)
    {
        if (glBlendFunc == null) glBlendFunc = (delegate* unmanaged<int, int, void>)gl.GetProcAddress("glBlendFunc");
        if (glUniform1f == null) glUniform1f = (delegate* unmanaged<int, float, void>)gl.GetProcAddress("glUniform1f");
        if (glBlendFunc == null || glUniform1f == null || alphaLocation < 0) return;
        BindSceneLayout(gl);
        gl.UseProgram(program);
        SetSceneUniforms(gl);
        gl.UniformMatrix4fv(matrixLocation, 1, false, &matrix);
        gl.UniformMatrix4fv(viewLocation, 1, false, &view);
        if (glUniform1i != null && highlightLocation >= 0) glUniform1i(highlightLocation, 0);
        UniformCutColor(false);
        gl.Enable(0x0BE2); glBlendFunc(0x0302, 0x0303); gl.DepthMask(0);
        try
        {
            glUniform1f(alphaLocation, .24f);
            gl.DrawArrays(0x0004, 0, 6 * quads);
            glUniform1f(alphaLocation, 1);
            // The outline stays visible across the model without writing depth or adding a pick target.
            gl.Disable(0x0B71); gl.Disable(0x0BE2);
            gl.UseProgram(flatProgram);
            gl.UniformMatrix4fv(flatMatrixLocation, 1, false, &matrix);
            gl.VertexAttribPointer(0, 3, 0x1406, 0, 36, 0);
            gl.VertexAttribPointer(1, 3, 0x1406, 0, 36, 24);
            gl.EnableVertexAttribArray(0); gl.EnableVertexAttribArray(1);
            gl.DrawArrays(0x0001, 6 * quads, 8 * quads);
        }
        finally { gl.DepthMask(1); gl.Enable(0x0B71); gl.Disable(0x0BE2); }
    }

    private void ReleaseCutPlane(GlInterface? gl)
    {
        if (gl is not null)
        {
            if (cutPlaneVertexBuffer != 0) gl.DeleteBuffer(cutPlaneVertexBuffer);
            if (cutPlaneVertexArray != 0) gl.DeleteVertexArray(cutPlaneVertexArray);
            if (cutSolidBuffer != 0) gl.DeleteBuffer(cutSolidBuffer);
            if (cutSolidArray != 0) gl.DeleteVertexArray(cutSolidArray);
        }
        cutPlaneVertexArray = cutPlaneVertexBuffer = cutSolidArray = cutSolidBuffer = 0;
    }
}
