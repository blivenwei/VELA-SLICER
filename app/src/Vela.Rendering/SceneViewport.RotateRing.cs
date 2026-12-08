using System.Numerics;
using Avalonia;
using Avalonia.OpenGL;

namespace Vela.Rendering;

/// <summary>The frame of one rotate ring: its centre, the direction of angle 0 (<see cref="X"/>), the direction of growing angle
/// (<see cref="Y"/>) and its normal (the axis it turns about), all unit and world.</summary>
public readonly record struct RotateRingFrame(Vector3 Center, Vector3 X, Vector3 Y, Vector3 Normal);

/// <summary>One ring as drawn: its frame, the grabber's angle (radians, 0..2π from <see cref="RotateRingFrame.X"/>), its highlight colour, the
/// grabber's hover colour, and whether it is hovered or held (then white 2 px lines, the scale, snap radii, zero radius and arc are drawn).</summary>
internal readonly record struct RotateRingLook(RotateRingFrame Frame, double Angle, Vector4 Colour, Vector4 HoverColour, bool Hot);

// One drawing, picking and dragging of Bambu's GLGizmoRotate ring, shared by the Rotate tool (three rings in the axis colours), the cut
// tool (the same three rings in the plane's frame) and the assemble tool's "Rotate around center" ring.
// - radius R = 20 % of the view's shorter side in physical pixels times the inverse zoom; the grabber cube's edge 16 x the grabber
//   scale x the inverse zoom, at 1.15 R on the ring's angle; two 24-sided cones along the ring (base 1.5 s from the cube's centre,
//   radius 0.75 s, length 3 s, s = 0.75 x the cube's edge); a line from the centre to the grabber;
// - lines 1.5 px wide (2 px while hovered or held), in the highlight colour, white while hovered or held; then also the scale (72
//   teeth, every second to 1.1 R, the others to 1.05 R), eight snap radii (R/3..2R/3), the zero radius (to 1.15 R) and the angle's arc
//   at 1.15 R (64 segments);
// - cube and cones lit (gouraud_light, emission 0.1), in the hover colour while hovered or held;
// - drawn after everything else with the depth buffer cleared and the depth test on, so rings hide each other but not the scene;
// - picked by colour with the depth test off: only the cube and the cones, not the ring;
// - the drag: the pointer's ray met with the ring's plane, its angle from X (0..2π), 45° steps between R/3 and 2R/3, 5° steps between
//   R and 1.1 R, else free; 2π becomes 0 (std::round: halves away from zero).
public sealed partial class SceneViewport
{
    private int rotateRingArray, rotateRingBuffer, rotateRingProgram, rotateRingViewProjection = -1, rotateRingView = -1,
        rotateRingColor = -1, rotateRingLit = -1, rotateRingEmission = -1;
    private bool rotateRingUnavailable;

    /// <summary>The lines of a hovered or held ring (DEFAULT_DRAG_COLOR).</summary>
    public static readonly Vector4 RotateRingDragColour = new(1, 1, 1, 1);
    internal const float RotateRingEmission = .1f;
    internal const int RotateRingConeSides = 24;

    /// <summary>World millimetres per physical pixel: the camera's inverse zoom (GLGizmoBase::INV_ZOOM).</summary>
    private float RingInvZoom => Camera.Zoom > 0 ? (float)(1 / Camera.Zoom) : 1;
    public float RotateRingRadius { get { var (w, h) = PixelViewport(); return .2f * Math.Min(w, h) * RingInvZoom; } }
    private float RotateRingGrabberSize => 16 * TransformGrabberScale * RingInvZoom;

    internal static Vector3 RingPoint(RotateRingFrame f, double angle, float radius) =>
        f.Center + radius * ((float)Math.Cos(angle) * f.X + (float)Math.Sin(angle) * f.Y);

    private Vector3 RotateRingGrabber(RotateRingFrame f, double angle) => RingPoint(f, angle, RotateRingRadius * 1.15f);

    /// <summary>The grabber's solids (position, normal, colour per vertex): the cube and the two cones along ∓ the tangent.</summary>
    private void RotateRingGrabberSolids(RotateRingFrame f, double angle, List<float> o, Vector3 rgb)
    {
        var size = RotateRingGrabberSize;
        var c = RotateRingGrabber(f, angle);
        float cos = (float)Math.Cos(angle), sin = (float)Math.Sin(angle);
        var radial = cos * f.X + sin * f.Y; var tangent = -sin * f.X + cos * f.Y;
        AddCube(o, c, radial, tangent, f.Normal, size, rgb);
        var s = .75f * size;
        foreach (var sign in new[] { -1f, 1f }) AddRingCone(o, c + tangent * sign * 1.5f * s, tangent * sign, .75f * s, 3 * s, rgb);
    }

    private static void AddRingCone(List<float> o, Vector3 baseCentre, Vector3 axis, float baseRadius, float length, Vector3 color)
    {
        axis = Vector3.Normalize(axis);
        var side = Vector3.Normalize(Vector3.Cross(axis, Math.Abs(axis.Z) < .9f ? Vector3.UnitZ : Vector3.UnitX));
        var up = Vector3.Cross(axis, side);
        var tip = baseCentre + axis * length; var inside = baseCentre + axis * (length / 4);
        for (var i = 0; i < RotateRingConeSides; i++)
        {
            float a0 = i * MathF.Tau / RotateRingConeSides, a1 = (i + 1) * MathF.Tau / RotateRingConeSides;
            var p0 = baseCentre + (MathF.Cos(a0) * side + MathF.Sin(a0) * up) * baseRadius;
            var p1 = baseCentre + (MathF.Cos(a1) * side + MathF.Sin(a1) * up) * baseRadius;
            Tri(o, inside, p0, p1, tip, color); Tri(o, inside, p1, p0, baseCentre, color);
        }
    }

    private bool RotateRingGrabberHit(RotateRingFrame f, double angle, Point p)
    {
        var solids = new List<float>();
        RotateRingGrabberSolids(f, angle, solids, Vector3.One);
        for (var t = 0; t + 27 <= solids.Count; t += 27)
        {
            if (ProjectToViewport(new(solids[t], solids[t + 1], solids[t + 2])) is not { } a
                || ProjectToViewport(new(solids[t + 9], solids[t + 10], solids[t + 11])) is not { } b
                || ProjectToViewport(new(solids[t + 18], solids[t + 19], solids[t + 20])) is not { } c) continue;
            double d1 = (p.X - b.X) * (a.Y - b.Y) - (a.X - b.X) * (p.Y - b.Y), d2 = (p.X - c.X) * (b.Y - c.Y) - (b.X - c.X) * (p.Y - c.Y),
                d3 = (p.X - a.X) * (c.Y - a.Y) - (c.X - a.X) * (p.Y - a.Y);
            if (!(((d1 < 0) || (d2 < 0) || (d3 < 0)) && ((d1 > 0) || (d2 > 0) || (d3 > 0)))) return true;
        }
        return false;
    }

    /// <summary>Where the ray meets the ring's plane; a ray along the plane takes the ray's near end (or its far end behind the zero
    /// direction), one along the grabber's direction X.</summary>
    private static Vector3 RotateRingPlanePoint(RotateRingFrame f, PickRay ray)
    {
        var along = Vector3.Dot(ray.Direction, f.Normal);
        if (Math.Abs(along) >= 1e-4f) return ray.Origin + ray.Direction * (Vector3.Dot(f.Center - ray.Origin, f.Normal) / along);
        if (Math.Abs(Vector3.Dot(ray.Direction, f.Y)) > 1 - 1e-4f) return f.Center + f.X;
        var far = ray.Origin + ray.Direction * 1e5f;
        var end = Vector3.Dot(ray.Origin - f.Center, f.X) >= 0 ? ray.Origin : far;
        return end - f.Normal * Vector3.Dot(end - f.Center, f.Normal);
    }

    private double? RotateRingAngleAt(RotateRingFrame f, Point p)
    {
        if (PickRayAt(p) is not { } ray) return null;
        var v = RotateRingPlanePoint(f, ray) - f.Center;
        return RingAngle(Vector3.Dot(v, f.X), Vector3.Dot(v, f.Y), RotateRingRadius);
    }

    /// <summary>The angle of <paramref name="x"/>, <paramref name="y"/> in the ring's plane (0..2π) snapped to 45° between R/3 and 2R/3 and
    /// to 5° between R and 1.1 R (<paramref name="radius"/> R); 2π becomes 0.</summary>
    public static double RingAngle(double x, double y, double radius)
    {
        var len = Math.Sqrt(x * x + y * y);
        double nx = len > 0 ? x / len : 0, ny = len > 0 ? y / len : 0;
        var theta = Math.Acos(Math.Clamp(nx, -1.0, 1.0));
        if (ny < 0) theta = 2 * Math.PI - theta;   // cross2(UnitX, dir) < 0
        if (radius / 3 <= len && len <= 2 * radius / 3) { var step = 2 * Math.PI / 8; theta = step * Math.Round(theta / step, MidpointRounding.AwayFromZero); }
        else if (radius <= len && len <= 1.1 * radius) { var step = 2 * Math.PI / 72; theta = step * Math.Round(theta / step, MidpointRounding.AwayFromZero); }
        if (theta == 2 * Math.PI) theta = 0;
        return theta;
    }

    private List<RotateRingLook> RotateRingLooks()
    {
        var looks = new List<RotateRingLook>(4);
        AddTransformRingLooks(looks);
        if (AssembleRingLook() is { } assemble) looks.Add(assemble);
        return looks;
    }

    private const string RotateRingVertexSource = """
        in vec3 position;
        in vec3 normal;
        uniform mat4 viewProjection;
        uniform mat4 view;
        out vec3 eyeNormal;
        out vec3 eyePosition;
        void main() {
            eyeNormal = mat3(view) * normal;
            eyePosition = (view * vec4(position, 1.0)).xyz;
            gl_Position = viewProjection * vec4(position, 1.0);
        }
        """;
    // flat.fs (uniform_color) for the lines; gouraud_light.fs for the grabber: (specular + colour x (diffuse + emission), alpha).
    private const string RotateRingFragmentSource = """
        const vec3 LIGHT_TOP_DIR = vec3(-0.4574957, 0.4574957, 0.7624929);
        const vec3 LIGHT_FRONT_DIR = vec3(0.6985074, 0.1397015, 0.6985074);
        in vec3 eyeNormal;
        in vec3 eyePosition;
        uniform vec4 uniformColor;
        uniform float lit;
        uniform float emission;
        out vec4 fragmentColor;
        void main() {
            if (lit < 0.5) { fragmentColor = uniformColor; return; }
            vec3 n = normalize(eyeNormal);
            if (!gl_FrontFacing) n = -n;
            float diffuse = 0.3 + 0.48 * max(dot(n, LIGHT_TOP_DIR), 0.0) + 0.18 * max(dot(n, LIGHT_FRONT_DIR), 0.0);
            float specular = 0.075 * pow(max(dot(-normalize(eyePosition), reflect(-LIGHT_TOP_DIR, n)), 0.0), 20.0);
            fragmentColor = vec4(vec3(specular) + uniformColor.rgb * (diffuse + emission), uniformColor.a);
        }
        """;

    private unsafe bool EnsureRotateRingProgram(GlInterface gl)
    {
        if (rotateRingProgram != 0) return true;
        if (rotateRingUnavailable) return false;
        var vertexShader = gl.CreateShader(0x8B31); var fragmentShader = gl.CreateShader(0x8B30);
        try
        {
            var error = gl.CompileShaderAndGetError(vertexShader, shaderPrefix + RotateRingVertexSource);
            if (string.IsNullOrEmpty(error)) error = gl.CompileShaderAndGetError(fragmentShader, shaderPrefix + RotateRingFragmentSource);
            var built = 0;
            if (string.IsNullOrEmpty(error))
            {
                built = gl.CreateProgram();
                gl.AttachShader(built, vertexShader); gl.AttachShader(built, fragmentShader);
                gl.BindAttribLocationString(built, 0, "position");
                gl.BindAttribLocationString(built, 1, "normal");
                error = gl.LinkProgramAndGetError(built);
            }
            if (!string.IsNullOrEmpty(error))
            {
                if (built != 0) gl.DeleteProgram(built);
                rotateRingUnavailable = true;
                DiagnoseOnce("rotate-ring-shader", () => "rotate ring shader refused: " + error);
                return false;
            }
            rotateRingProgram = built;
            rotateRingViewProjection = gl.GetUniformLocationString(built, "viewProjection");
            rotateRingView = gl.GetUniformLocationString(built, "view");
            rotateRingColor = gl.GetUniformLocationString(built, "uniformColor");
            rotateRingLit = gl.GetUniformLocationString(built, "lit");
            rotateRingEmission = gl.GetUniformLocationString(built, "emission");
            if (glUniform4f == null) glUniform4f = (delegate* unmanaged<int, float, float, float, float, void>)gl.GetProcAddress("glUniform4f");
            if (glUniform1f == null) glUniform1f = (delegate* unmanaged<int, float, void>)gl.GetProcAddress("glUniform1f");
            if (glBlendFunc == null) glBlendFunc = (delegate* unmanaged<int, int, void>)gl.GetProcAddress("glBlendFunc");
            return true;
        }
        finally { gl.DeleteShader(vertexShader); gl.DeleteShader(fragmentShader); }
    }

    /// <summary>Line segments as screen-facing strips of <paramref name="pixels"/> physical pixels (glLineWidth, which core
    /// profiles do not widen), position + normal per vertex (6 floats).</summary>
    private void RingLineStrips(List<float> o, IEnumerable<(Vector3 A, Vector3 B)> segments, float pixels, Vector3 eye, bool orthographic, Vector3 viewDir)
    {
        var half = pixels / 2 * RingInvZoom;
        foreach (var (a, b) in segments)
        {
            var d = b - a; if (d.LengthSquared() < 1e-12f) continue;
            var toEye = orthographic ? -viewDir : Vector3.Normalize(eye - (a + b) / 2);
            var side = Vector3.Cross(d, toEye); if (side.LengthSquared() < 1e-12f) continue;
            side = Vector3.Normalize(side) * half;
            foreach (var p in new[] { a - side, a + side, b + side, a - side, b + side, b - side }) o.AddRange([p.X, p.Y, p.Z, toEye.X, toEye.Y, toEye.Z]);
        }
    }

    private static (List<(Vector3, Vector3)> Lines, List<(Vector3, Vector3)> Arc) RingSegments(RotateRingLook look, float radius)
    {
        var f = look.Frame;
        var ring = new List<(Vector3, Vector3)>(200); var arc = new List<(Vector3, Vector3)>();
        for (var i = 0; i < 72; i++) ring.Add((RingPoint(f, i * Math.Tau / 72, radius), RingPoint(f, (i + 1) * Math.Tau / 72, radius)));
        if (look.Hot)
        {
            for (var i = 0; i < 72; i++)   // every second tooth to 1.1 R, the others to 1.05 R
                ring.Add((RingPoint(f, i * Math.Tau / 72, radius), RingPoint(f, i * Math.Tau / 72, radius * (i % 2 == 0 ? 1.1f : 1.05f))));
            for (var i = 0; i < 8; i++)
                ring.Add((RingPoint(f, i * Math.Tau / 8, radius / 3), RingPoint(f, i * Math.Tau / 8, radius * 2 / 3)));
            ring.Add((f.Center, RingPoint(f, 0, radius * 1.15f)));
            if (look.Angle > 0)
                for (var i = 0; i < 64; i++)
                    arc.Add((RingPoint(f, look.Angle * i / 64, radius * 1.15f), RingPoint(f, look.Angle * (i + 1) / 64, radius * 1.15f)));
        }
        ring.Add((f.Center, RingPoint(f, look.Angle, radius * 1.15f)));
        return (ring, arc);
    }

    /// <summary>Draws this frame's rings after everything else, the depth cleared once, then per ring its lines, arc and grabber with
    /// the depth test on.</summary>
    private unsafe void RenderRotateRings(GlInterface gl, Matrix4x4 matrix, Matrix4x4 view)
    {
        if (showToolpaths) return;
        var looks = RotateRingLooks();
        if (looks.Count == 0) return;
        if (!EnsureRotateRingProgram(gl) || glUniform4f == null || glUniform1f == null || glBlendFunc == null) return;
        var radius = RotateRingRadius;
        Matrix4x4.Invert(view, out var inverse);
        var eye = new Vector3(inverse.M41, inverse.M42, inverse.M43);
        var viewDir = -new Vector3(inverse.M31, inverse.M32, inverse.M33);
        var orthographic = !Camera.Perspective;
        var all = new List<float>(16384);
        var draws = new List<(int First, int Count, Vector4 Colour, bool Lit)>();
        foreach (var look in looks)
        {
            var (ring, arc) = RingSegments(look, radius);
            var width = look.Hot ? 2f : 1.5f;
            var first = all.Count / 6;
            RingLineStrips(all, ring, width, eye, orthographic, viewDir);
            draws.Add((first, all.Count / 6 - first, look.Hot ? RotateRingDragColour : look.Colour, false));
            first = all.Count / 6;
            RingLineStrips(all, arc, width, eye, orthographic, viewDir);
            if (all.Count / 6 > first) draws.Add((first, all.Count / 6 - first, look.Colour, false));
            var solids9 = new List<float>();
            RotateRingGrabberSolids(look.Frame, look.Angle, solids9, Vector3.One);
            first = all.Count / 6;
            for (var i = 0; i + 9 <= solids9.Count; i += 9) all.AddRange([solids9[i], solids9[i + 1], solids9[i + 2], solids9[i + 3], solids9[i + 4], solids9[i + 5]]);
            draws.Add((first, all.Count / 6 - first, look.Hot ? look.HoverColour : look.Colour, true));
        }
        var data = all.ToArray();
        if (rotateRingArray == 0) { rotateRingArray = gl.GenVertexArray(); rotateRingBuffer = gl.GenBuffer(); }
        gl.BindVertexArray(rotateRingArray); gl.BindBuffer(0x8892, rotateRingBuffer);
        fixed (float* p = data) gl.BufferData(0x8892, data.Length * sizeof(float), (nint)p, 0x88E8);
        gl.VertexAttribPointer(0, 3, 0x1406, 0, 24, 0); gl.VertexAttribPointer(1, 3, 0x1406, 0, 24, 12);
        gl.EnableVertexAttribArray(0); gl.EnableVertexAttribArray(1);
        gl.UseProgram(rotateRingProgram);
        gl.UniformMatrix4fv(rotateRingViewProjection, 1, false, &matrix);
        gl.UniformMatrix4fv(rotateRingView, 1, false, &view);
        gl.Clear(0x100);
        gl.Enable(0x0B71); gl.DepthMask(1);
        gl.Enable(0x0BE2); glBlendFunc(0x0302, 0x0303);
        try
        {
            glUniform1f(rotateRingEmission, RotateRingEmission);
            foreach (var (first, count, colour, lit) in draws)
            {
                glUniform1f(rotateRingLit, lit ? 1 : 0);
                glUniform4f(rotateRingColor, colour.X, colour.Y, colour.Z, colour.W);
                gl.DrawArrays(0x0004, first, count);
            }
        }
        finally { gl.Disable(0x0BE2); }
    }

    private void ReleaseRotateRings(GlInterface? gl)
    {
        if (gl is not null)
        {
            if (rotateRingBuffer != 0) gl.DeleteBuffer(rotateRingBuffer);
            if (rotateRingArray != 0) gl.DeleteVertexArray(rotateRingArray);
            if (rotateRingProgram != 0) gl.DeleteProgram(rotateRingProgram);
        }
        rotateRingArray = rotateRingBuffer = rotateRingProgram = 0;
        rotateRingViewProjection = rotateRingView = rotateRingColor = rotateRingLit = rotateRingEmission = -1;
        rotateRingUnavailable = false;
    }
}
