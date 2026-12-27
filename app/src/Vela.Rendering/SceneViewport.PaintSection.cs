using System.Numerics;
using Avalonia.OpenGL;
using Vela.Contracts;

namespace Vela.Rendering;

/// <summary>The painting tools' section view and the support painting's overhang highlight, drawn by the scene program (only the
/// one with the decal preview: the fallback program must stay the earlier shaders), skipped by the picker.</summary>
public sealed partial class SceneViewport
{
    private Vector4? paintClipPlane;
    private float? paintOverhangDegrees;
    private int paintClipOnLocation = -1, paintClipLocation = -1, paintOverhangOnLocation = -1, paintOverhangZLocation = -1;
    private unsafe delegate* unmanaged<int, int, void> sectionUniform1i;
    private unsafe delegate* unmanaged<int, float, void> sectionUniform1f;
    private unsafe delegate* unmanaged<int, float, float, float, float, void> sectionUniform4f;

    /// <summary>World points p with Xyz·p &gt; W are not drawn nor picked (Bambu ClippingPlane::is_point_clipped as ObjectClipper builds
    /// it); null shows everything.</summary>
    public Vector4? PaintClipPlane
    {
        get { lock (paintGate) return paintClipPlane; }
        set { lock (paintGate) paintClipPlane = value; RequestNextFrameRendering(); }
    }

    /// <summary>The support painting's highlight angle (degrees); null or 0 highlights nothing.</summary>
    public float? PaintOverhangDegrees
    {
        get { lock (paintGate) return paintOverhangDegrees; }
        set { lock (paintGate) paintOverhangDegrees = value; RequestNextFrameRendering(); }
    }

    /// <summary>Whether this GL context clips (the decal preview program linked).</summary>
    public bool PaintSectionDrawn => paintClipLocation >= 0;

    internal static bool Clipped(Vector4 plane, Vector3 world) => Vector3.Dot(new Vector3(plane.X, plane.Y, plane.Z), world) > plane.W;

    private unsafe void InitPaintSection(GlInterface gl)
    {
        paintClipOnLocation = gl.GetUniformLocationString(program, "paintClipOn");
        paintClipLocation = gl.GetUniformLocationString(program, "paintClip");
        paintOverhangOnLocation = gl.GetUniformLocationString(program, "paintOverhangOn");
        paintOverhangZLocation = gl.GetUniformLocationString(program, "paintOverhangZ");
        cutColorOnLocation = gl.GetUniformLocationString(program, "cutColorOn");
        cutColorPlaneLocation = gl.GetUniformLocationString(program, "cutColorPlane");
        cutDovetailMatrixLocation = gl.GetUniformLocationString(program, "cutDovetailMatrix");
        cutDovetailUpperLocation = gl.GetUniformLocationString(program, "cutDovetailUpperPlane");
        cutDovetailLowerLocation = gl.GetUniformLocationString(program, "cutDovetailLowerPlane");
        cutDovetailWing1Location = gl.GetUniformLocationString(program, "cutDovetailWing1");
        cutDovetailWing2Location = gl.GetUniformLocationString(program, "cutDovetailWing2");
        cutUniformMatrix4fv = (delegate* unmanaged<int, int, byte, float*, void>)gl.GetProcAddress("glUniformMatrix4fv");
        sectionUniform1i = (delegate* unmanaged<int, int, void>)gl.GetProcAddress("glUniform1i");
        sectionUniform1f = (delegate* unmanaged<int, float, void>)gl.GetProcAddress("glUniform1f");
        sectionUniform4f = (delegate* unmanaged<int, float, float, float, float, void>)gl.GetProcAddress("glUniform4f");
    }

    private unsafe void ApplyPaintSection(bool overlay)
    {
        if (sectionUniform1i == null || paintClipOnLocation < 0) return;
        Vector4? clip; float? overhang;
        var on = surfaceOwner == SurfaceGestureOwner.Paint;
        lock (paintGate) { clip = on ? paintClipPlane : assemblyView ? assemblyClipPlane : null; overhang = on ? paintOverhangDegrees : null; }
        sectionUniform1i(paintClipOnLocation, clip is null ? 0 : 1);
        if (clip is { } c && sectionUniform4f != null && paintClipLocation >= 0) sectionUniform4f(paintClipLocation, c.X, c.Y, c.Z, c.W);
        var highlight = !overlay && overhang is > 0f;
        if (paintOverhangOnLocation >= 0) sectionUniform1i(paintOverhangOnLocation, highlight ? 1 : 0);
        if (highlight && sectionUniform1f != null && paintOverhangZLocation >= 0) sectionUniform1f(paintOverhangZLocation, -MathF.Cos(overhang!.Value * MathF.PI / 180));
    }

    private unsafe void ReleasePaintSection()
    {
        paintClipOnLocation = paintClipLocation = paintOverhangOnLocation = paintOverhangZLocation = cutColorOnLocation = cutColorPlaneLocation = -1;
        cutDovetailMatrixLocation = cutDovetailUpperLocation = cutDovetailLowerLocation = cutDovetailWing1Location = cutDovetailWing2Location = -1;
        sectionUniform1i = null; sectionUniform1f = null; sectionUniform4f = null; cutUniformMatrix4fv = null;
    }

    /// <summary>The section-view plane while painting: picks behind it pass through.</summary>
    private Func<Vector3, bool>? PaintPickClip()
    {
        Vector4? clip; lock (paintGate) clip = surfaceOwner == SurfaceGestureOwner.Paint ? paintClipPlane : null;
        return clip is { } plane ? world => Clipped(plane, world) : null;
    }

    /// <summary>The box of the model parts; <paramref name="shownOnly"/>: of those that <see cref="ShowOnly"/> admits.</summary>
    public CameraBounds? ModelPartBounds(bool shownOnly = false)
    {
        var only = shownOnly ? showOnly : null;
        var minimum = new Vector3(float.MaxValue); var maximum = new Vector3(float.MinValue);
        foreach (var mesh in scene.Where(m => m.IsModelPart && (only is null || only(m))))
            for (var i = 0; i + 2 < mesh.Mesh.Vertices.Length; i += 3)
            {
                var p = MeshPicker.Transform(mesh.Mesh.Vertices.AsSpan(i, 3), mesh.Transform);
                minimum = Vector3.Min(minimum, p); maximum = Vector3.Max(maximum, p);
            }
        return minimum.X > maximum.X ? null : new CameraBounds(minimum, maximum);
    }

    /// <summary>The camera level (pitch 0) and turned so its right axis makes <paramref name="radians"/> with +X as Bambu measures it
    /// (a front view is 0, positive turning toward -X): the front view about the target first, then the turn about
    /// <paramref name="pivot"/> (GLGizmoPainterBase::change_camera_view_angle). From a level view only the turn, so the pivot keeps its
    /// place on the screen at every step of the slider (the original's camera still has the old target for the next front view).</summary>
    public void LookHorizontal(double radians, Vector3 pivot)
    {
        var from = CameraLevel ? Camera.Backward with { Z = 0 } : -Vector3.UnitY;
        Camera.TurnTo(from, Camera.Target);
        Camera.OrbitAbout(pivot, -radians - Math.Atan2(from.X, -from.Y), 0);
        autoFit = null;
        RequestNextFrameRendering();
    }

    /// <summary>The camera is level (Bambu is_looking_front: up · Z = 1 within 0.001).</summary>
    public bool CameraLevel => MathF.Abs(Camera.Up.Z - 1) < 0.001f;

    public double CameraHorizontalRadians
    {
        get
        {
            var right = Camera.Right;
            var angle = Math.Acos(Math.Clamp(right.X, -1f, 1f));
            return Vector3.Cross(Vector3.UnitX, right).Z > 0.01f ? -angle : angle;
        }
    }
}
