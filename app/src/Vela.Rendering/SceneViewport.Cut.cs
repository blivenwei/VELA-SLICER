using System.Numerics;
using Avalonia;
using Avalonia.Input;
using Avalonia.OpenGL;
using Vela.Contracts;
using Vector = Avalonia.Vector;

namespace Vela.Rendering;

/// <summary>The cut tool's plane as drawn: centre, its own X / Y axes and normal (unit, world), the plane square's half side
/// (world mm) and whether a cut through it is possible (else drawn in the error colour).</summary>
public sealed record CutGizmoView(Vector3 Center, Vector3 AxisX, Vector3 AxisY, Vector3 Normal, float HalfSize, bool Valid);

/// <summary>A drag of the cut plane (<see cref="Handle"/> 0 the plane, 1 the grabber on the normal): <see cref="Delta"/> world mm
/// along the normal since the press.</summary>
public readonly record struct CutPlaneDrag(int Handle, StretchDragKind Kind, float Delta);

// After Bambu GLGizmoAdvancedCut: the plane drawn translucent over the scene, its grabber on the normal (a line from the centre and
// a yellow cube), both dragged along the normal (the start's foot on the mouse ray, its component on the normal). The rings are the
// transform gizmo's rotate rings in the plane's frame (MainWindow sets them). The selected object is coloured by side while the
// tool is open (upper cyan, lower magenta), in the scene program's decal block.
public sealed partial class SceneViewport
{
    private static readonly Vector3 CutGrabberColor = new(1, 1, 0), CutGrabberHoverColor = new(.7f, .7f, 0);
    private static readonly Vector3 CutPlaneErrorColor = new(1, .3f, .3f);
    private CutGizmoView? cutGizmo;
    private int cutPlaneVertexArray, cutPlaneVertexBuffer, cutSolidArray, cutSolidBuffer;
    private int cutHover = -1, cutHeld = -1;
    private Vector3 cutDragStart, cutDragNormal;
    private IPointer? cutPointer;
    private bool cutReleasing;
    private Vector4? cutColorPlane;
    private int cutColorOnLocation = -1, cutColorPlaneLocation = -1;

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

    public int CutGizmoActive => cutHeld >= 0 ? cutHeld : cutHover;

    /// <summary>The cut colours of the selected meshes: world points p with Xyz·p &gt; W cyan (upper half), the others magenta; null
    /// draws them as usual. Needs the decal-capable scene program (<see cref="PaintSectionDrawn"/>).</summary>
    public Vector4? CutColorPlane
    {
        get { lock (paintGate) return cutColorPlane; }
        set { lock (paintGate) cutColorPlane = value; RequestNextFrameRendering(); }
    }

    /// <summary>The grabber's centre: on the normal, 60 DIP from the plane's centre at its depth (Bambu: half the gizmo radius).</summary>
    private Vector3 CutGrabberPoint(CutGizmoView g) => g.Center + g.Normal * (60 * CutWorldPerDip(g.Center));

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
        var grabber = CutGrabberPoint(g);
        if (ProjectToViewport(grabber) is { } c && ProjectToViewport(g.Center) is { } o)
        {
            var half = TransformGrabberDip / 2 + 2;
            if (Math.Abs(p.X - c.X) <= half && Math.Abs(p.Y - c.Y) <= half || SegmentDistance(p, o, c) <= 4) return 1;
        }
        if (PickRayAt(p) is not { } ray) return -1;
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
        if (hit < 0 || grabberOnly && hit != 1) return false;
        cutDragNormal = g.Normal;
        if (hit == 1) cutDragStart = CutGrabberPoint(g);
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
        var (a, b, c, d) = CutQuad(g);
        var colour = !g.Valid ? CutPlaneErrorColor : CutGizmoActive == 0 ? StretchHighlight : CutPlaneColor;
        var vertices = TranslucentQuadVertices([(a, b, c, d, colour)]);
        fixed (float* pointer = vertices) gl.BufferData(0x8892, vertices.Length * sizeof(float), (nint)pointer, 0x88E8);
        DrawTranslucentQuads(gl, matrix, view, 1);
        var grabber = CutGrabberPoint(g);
        var hot = CutGizmoActive == 1;
        float[] line = [g.Center.X, g.Center.Y, g.Center.Z, 1, 1, 0, grabber.X, grabber.Y, grabber.Z, 1, 1, 0];
        fixed (float* pointer = line) gl.BufferData(0x8892, line.Length * sizeof(float), (nint)pointer, 0x88E8);
        gl.VertexAttribPointer(0, 3, 0x1406, 0, 24, 0); gl.VertexAttribPointer(1, 3, 0x1406, 0, 24, 12);
        gl.EnableVertexAttribArray(0); gl.EnableVertexAttribArray(1);
        gl.UseProgram(flatProgram); gl.UniformMatrix4fv(flatMatrixLocation, 1, false, &matrix);
        gl.Disable(0x0B71); gl.DrawArrays(0x0001, 0, 2); gl.Enable(0x0B71);
        var solids = new List<float>();
        var size = (float)TransformGrabberDip * CutWorldPerDip(grabber);
        AddCube(solids, grabber, g.AxisX, g.AxisY, g.Normal, size, hot ? CutGrabberHoverColor : CutGrabberColor);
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
        Vector4? plane; lock (paintGate) plane = cutColorPlane;
        var on = selected && plane is not null;
        sectionUniform1i(cutColorOnLocation, on ? 1 : 0);
        if (on && sectionUniform4f != null && cutColorPlaneLocation >= 0) sectionUniform4f(cutColorPlaneLocation, plane!.Value.X, plane.Value.Y, plane.Value.Z, plane.Value.W);
    }

    /// <summary>The cut plane's orange (also the local stretch tool's section planes).</summary>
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
