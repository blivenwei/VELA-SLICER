using System.Numerics;
using Avalonia.OpenGL;
using Vela.Contracts;
namespace Vela.Rendering;

// The text tool's handle as Bambu draws it: a yellow cube at the text centre, a grey ring in the text plane that turns white with 5°
// ticks, the 45° snap radii, the zero line and the turned arc while hovered or dragged, and above it the arrow grabber (a grey cube
// with two blue cones along the ring). Lines with the flat program; cube and cones lit with the scene program; all over the scene.
public sealed partial class SceneViewport
{
    private static readonly Vector3 SurfaceCubeColor = new(1, 1, 0), SurfaceCubeHover = new(.7f, .7f, 0);
    private static readonly Vector3 SurfaceRingIdle = new(.6f, .6f, .6f), SurfaceRingActive = new(1, 1, 1);
    private static readonly Vector3 SurfaceConeColor = new(0, 0, 1), SurfaceConeHover = new(0, 0, .7f);
    private int surfaceSolidArray, surfaceSolidBuffer;

    private unsafe void RenderSurfaceText(GlInterface gl, Matrix4x4 matrix, Matrix4x4? view)
    {
        UpdateTransformRadius();
        var lines = new List<float>();
        void Line(Vector3 a, Vector3 b, Vector3 color) { foreach (var p in new[] { a, b }) lines.AddRange([p.X, p.Y, p.Z, color.X, color.Y, color.Z]); }
        var ringHot = transformDragging || transformHover is 2 or SurfaceArrow;
        var ring = ringHot ? SurfaceRingActive : SurfaceRingIdle;
        var radius = RingRadius;
        for (var j = 0; j < 72; j++) Line(RingPoint(2, j * MathF.Tau / 72), RingPoint(2, (j + 1) * MathF.Tau / 72), ring);
        if (ringHot)
        {
            for (var tick = 0; tick < 72; tick++)
            {
                Line(RotationGuidePoint(2, tick, 1), RotationGuidePoint(2, tick, tick % 2 == 0 ? 1.1f : 1.05f), ring);
                if (tick % 9 == 0) Line(RotationGuidePoint(2, tick, 1f / 3), RotationGuidePoint(2, tick, 2f / 3), ring);
            }
            if (transformDragging)
            {
                var start = transformPivot + Vector3.Normalize(transformStartWorld - transformPivot) * radius;
                Line(transformPivot, start, ring);
                var x = TransformAxis(0); var y = TransformAxis(1);
                var a0 = MathF.Atan2(Vector3.Dot(start - transformPivot, y), Vector3.Dot(start - transformPivot, x));
                var turned = Vector3.Transform(start, transformPreview) - transformPivot;
                var a1 = MathF.Atan2(Vector3.Dot(turned, y), Vector3.Dot(turned, x));
                var sweep = MathF.IEEERemainder(a1 - a0, MathF.Tau);
                var steps = Math.Max(1, (int)(MathF.Abs(sweep) / (MathF.Tau / 72)));
                for (var k = 0; k < steps; k++)
                {
                    float t0 = a0 + sweep * k / steps, t1 = a0 + sweep * (k + 1) / steps;
                    Line(transformPivot + (MathF.Cos(t0) * x + MathF.Sin(t0) * y) * radius * 1.02f, transformPivot + (MathF.Cos(t1) * x + MathF.Sin(t1) * y) * radius * 1.02f, ring);
                }
            }
        }
        var arrow = transformDragging ? Vector3.Transform(SurfaceArrowPosition, transformPreview) : SurfaceArrowPosition;
        Line(transformPivot, arrow, SurfaceRingIdle);
        var data = lines.ToArray();
        if (transformArray == 0) { transformArray = gl.GenVertexArray(); transformBuffer = gl.GenBuffer(); }
        gl.BindVertexArray(transformArray); gl.BindBuffer(0x8892, transformBuffer);
        fixed (float* p = data) gl.BufferData(0x8892, data.Length * sizeof(float), (nint)p, 0x88E8);
        gl.VertexAttribPointer(0, 3, 0x1406, 0, 24, 0); gl.VertexAttribPointer(1, 3, 0x1406, 0, 24, 12); gl.EnableVertexAttribArray(0); gl.EnableVertexAttribArray(1);
        gl.UseProgram(flatProgram); gl.UniformMatrix4fv(flatMatrixLocation, 1, false, &matrix); gl.Disable(0x0B71); gl.DrawArrays(0x0001, 0, data.Length / 6);

        if (view is not { } v || program == 0) { gl.Enable(0x0B71); return; }
        var solids = SurfaceTextSolids(arrow);
        if (surfaceSolidArray == 0) { surfaceSolidArray = gl.GenVertexArray(); surfaceSolidBuffer = gl.GenBuffer(); }
        gl.BindVertexArray(surfaceSolidArray); gl.BindBuffer(0x8892, surfaceSolidBuffer);
        fixed (float* p = solids) gl.BufferData(0x8892, solids.Length * sizeof(float), (nint)p, 0x88E8);
        BindSceneLayout(gl);
        gl.UseProgram(program);
        gl.UniformMatrix4fv(matrixLocation, 1, false, &matrix);
        gl.UniformMatrix4fv(viewLocation, 1, false, &v);
        SetSceneUniforms(gl);
        if (glUniform1i == null) glUniform1i = (delegate* unmanaged<int, int, void>)gl.GetProcAddress("glUniform1i");
        if (glUniform1i != null && highlightLocation >= 0) glUniform1i(highlightLocation, 0);
        UniformRecolor(null);
        UniformDecalProjection(gl, null, -1);
        // over the scene (Bambu clears the depth before the grabbers): no depth test, back faces culled so each convex
        // piece shows its near side only
        gl.Disable(0x0B71); gl.Enable(0x0B44);
        gl.DrawArrays(0x0004, 0, solids.Length / SceneGeometry.Stride);
        gl.Disable(0x0B44); gl.Enable(0x0B71);
    }

    /// <summary>The cube at the pivot and the arrow grabber (a cube and two cones along the ring's tangent), world coordinates,
    /// SceneGeometry layout. Sizes after Bambu: cube 16 DIP; cones' base 0.75·0.75·s, length 3·0.75·s, 1.5·0.75·s from the grabber, 24
    /// sides.</summary>
    internal float[] SurfaceTextSolids(Vector3 arrow)
    {
        var o = new List<float>();
        // counter-clockwise seen from outside (the culling keeps the near faces): turned when it faces the centre
        Vector3 centre = default;
        void Tri(Vector3 a, Vector3 b, Vector3 c, Vector3 color)
        {
            var n = Vector3.Cross(b - a, c - a);
            if (Vector3.Dot(n, (a + b + c) / 3 - centre) < 0) { (b, c) = (c, b); n = -n; }
            n = n.LengthSquared() > 0 ? Vector3.Normalize(n) : Vector3.UnitZ;
            foreach (var p in new[] { a, b, c }) o.AddRange([p.X, p.Y, p.Z, n.X, n.Y, n.Z, color.X, color.Y, color.Z]);
        }
        Vector3 x = TransformAxis(0), y = TransformAxis(1), z = TransformAxis(2);
        var s = SurfaceCubeSize;
        void Cube(Vector3 middle, Vector3 color)
        {
            var h = s / 2; centre = middle;
            Vector3 C(int i, int j, int k) => middle + x * (i == 0 ? -h : h) + y * (j == 0 ? -h : h) + z * (k == 0 ? -h : h);
            void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d) { Tri(a, b, c, color); Tri(a, c, d, color); }
            Quad(C(0, 0, 1), C(1, 0, 1), C(1, 1, 1), C(0, 1, 1)); Quad(C(0, 0, 0), C(0, 1, 0), C(1, 1, 0), C(1, 0, 0));
            Quad(C(0, 0, 0), C(1, 0, 0), C(1, 0, 1), C(0, 0, 1)); Quad(C(0, 1, 0), C(0, 1, 1), C(1, 1, 1), C(1, 1, 0));
            Quad(C(0, 0, 0), C(0, 0, 1), C(0, 1, 1), C(0, 1, 0)); Quad(C(1, 0, 0), C(1, 1, 0), C(1, 1, 1), C(1, 0, 1));
        }
        Cube(transformPivot, transformHover == SurfaceCube || surfaceCubeDragging ? SurfaceCubeHover : SurfaceCubeColor);
        Cube(arrow, SurfaceRingIdle);
        var radial = arrow - transformPivot;
        var tangent = radial.LengthSquared() > 0 ? Vector3.Normalize(Vector3.Cross(z, radial)) : x;
        var side = Vector3.Normalize(Vector3.Cross(tangent, z));
        var hot = transformHover == SurfaceArrow || transformDragging && surfaceArrowHeld;
        var cone = hot ? SurfaceConeHover : SurfaceConeColor;
        float k = .75f * s, baseRadius = .75f * k, length = 3 * k, offset = 1.5f * k;
        foreach (var sign in new[] { 1f, -1f })
        {
            var axis = tangent * sign;
            var b = arrow + axis * offset; var tip = b + axis * length;
            centre = b + axis * (length / 4);
            for (var i = 0; i < 24; i++)
            {
                float a0 = i * MathF.Tau / 24, a1 = (i + 1) * MathF.Tau / 24;
                var p0 = b + (MathF.Cos(a0) * side + MathF.Sin(a0) * z) * baseRadius;
                var p1 = b + (MathF.Cos(a1) * side + MathF.Sin(a1) * z) * baseRadius;
                Tri(p0, p1, tip, cone);
                Tri(p1, p0, b, cone);
            }
        }
        return o.ToArray();
    }

    private void ReleaseSurfaceText(GlInterface? gl)
    {
        if (gl is not null)
        {
            if (surfaceSolidBuffer != 0) gl.DeleteBuffer(surfaceSolidBuffer);
            if (surfaceSolidArray != 0) gl.DeleteVertexArray(surfaceSolidArray);
        }
        surfaceSolidArray = surfaceSolidBuffer = 0;
    }
}
