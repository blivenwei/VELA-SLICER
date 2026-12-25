using System.Numerics;
using Avalonia;
using Avalonia.OpenGL;
using Vela.Contracts;

namespace Vela.Rendering;

/// <summary>The place-on-face tool's faces, as Bambu GLGizmoFlatten::on_render: the depth buffer is cleared, then each face is
/// drawn flat (one colour, no lighting) with blending, back faces culled, in FLATTEN_COLOR (0.96, 0.93, 0.93, 0.5) or
/// FLATTEN_HOVER_COLOR (1, 1, 1, 0.75) for the hovered one. The triangle mode draws the picked triangle alone, lifted 0.05 mm along
/// its normal, in the hover colour with culling off. Here the depth test is left off for the same effect. Picking the hovered
/// face is a ray test against the faces. The faces go along while their object is dragged (there they are drawn at its instance's
/// matrix, 188-193).</summary>
public sealed partial class SceneViewport
{
    internal static readonly Vector4 FlattenColor = new(0.96f, 0.93f, 0.93f, 0.5f), FlattenHoverColor = new(1f, 1f, 1f, 0.75f);
    private IReadOnlyList<FlattenPlane> flattenPlanes = [];
    private int flattenHover = -1;
    private Vector3[]? flattenTriangle;
    private bool flattenDirty;
    private int flattenArray, flattenBuffer, flattenProgram, flattenMatrixLocation = -1, flattenPlaneVertices, flattenTriangleVertices;
    private bool flattenUnavailable;

    public void SetFlattenPlanes(IReadOnlyList<FlattenPlane>? planes)
    {
        lock (paintGate) { flattenPlanes = planes ?? []; flattenHover = -1; flattenDirty = true; }
        RequestNextFrameRendering();
    }

    public IReadOnlyList<FlattenPlane> FlattenPlanesShown { get { lock (paintGate) return flattenPlanes; } }

    public int FlattenHover
    {
        get { lock (paintGate) return flattenHover; }
        set
        {
            lock (paintGate) { if (flattenHover == value) return; flattenHover = value; flattenDirty = true; }
            RequestNextFrameRendering();
        }
    }

    public void SetFlattenTriangle(Vector3[]? triangle)
    {
        lock (paintGate)
        {
            if (triangle is null && flattenTriangle is null) return;
            flattenTriangle = triangle is { Length: 3 } ? [.. triangle] : null; flattenDirty = true;
        }
        RequestNextFrameRendering();
    }

    public Vector3[]? FlattenTriangleShown { get { lock (paintGate) return flattenTriangle; } }

    public int FlattenPlaneAt(Point position)
    {
        IReadOnlyList<FlattenPlane> planes; Vector3 dragged;
        lock (paintGate) { planes = flattenPlanes; dragged = moveOffset; }
        if (planes.Count == 0 || showToolpaths || PickRayAt(position) is not { } ray || ray.Direction.LengthSquared() <= 0) return -1;
        var d = Vector3.Normalize(ray.Direction); var from = ray.Origin - dragged;
        var best = -1; var nearest = float.PositiveInfinity;
        for (var i = 0; i < planes.Count; i++)
        {
            var plane = planes[i];
            var n = plane.Normal; var denominator = Vector3.Dot(n, d);
            if (denominator >= -1e-6f || plane.Outline.Length < 3) continue;
            var t = Vector3.Dot(n, plane.Outline[0] - from) / denominator;
            if (!(t > 0) || t >= nearest) continue;
            var q = from + d * t;
            var inside = true;
            for (var k = 0; k < plane.Outline.Length && inside; k++)
            {
                var a = plane.Outline[k]; var b = plane.Outline[(k + 1) % plane.Outline.Length];
                inside = Vector3.Dot(Vector3.Cross(b - a, q - a), n) >= -1e-6f;
            }
            if (inside) { nearest = t; best = i; }
        }
        return best;
    }

    public Point? FlattenPlaneOnScreen(int index)
    {
        IReadOnlyList<FlattenPlane> planes; Vector3 dragged;
        lock (paintGate) { planes = flattenPlanes; dragged = moveOffset; }
        if (index < 0 || index >= planes.Count || planes[index].Outline.Length == 0) return null;
        var c = Vector3.Zero;
        foreach (var p in planes[index].Outline) c += p;
        return ProjectToViewport(c / planes[index].Outline.Length + dragged);
    }

    /// <summary>Fan triangles of the faces (position + RGBA, 7 floats a vertex), the hovered one in the hover colour; then the triangle
    /// mode's triangle.</summary>
    internal static float[] FlattenVertices(IReadOnlyList<FlattenPlane> planes, int hover, Vector3[]? triangle, out int planeVertices)
    {
        var list = new List<float>();
        void Put(Vector3 p, Vector4 c) => list.AddRange([p.X, p.Y, p.Z, c.X, c.Y, c.Z, c.W]);
        for (var i = 0; i < planes.Count; i++)
        {
            var o = planes[i].Outline; var c = i == hover ? FlattenHoverColor : FlattenColor;
            for (var k = 1; k + 1 < o.Length; k++) { Put(o[0], c); Put(o[k], c); Put(o[k + 1], c); }
        }
        planeVertices = list.Count / 7;
        if (triangle is { Length: 3 }) foreach (var p in triangle) Put(p, FlattenHoverColor);
        return [.. list];
    }

    private const string FlattenVertexSource = """
        in vec3 position;
        in vec4 color;
        uniform mat4 viewProjection;
        out vec4 planeColor;
        void main() { planeColor = color; gl_Position = viewProjection * vec4(position, 1.0); }
        """;
    private const string FlattenFragmentSource = """
        in vec4 planeColor;
        out vec4 fragmentColor;
        void main() { fragmentColor = planeColor; }
        """;

    private bool EnsureFlattenProgram(GlInterface gl)
    {
        if (flattenProgram != 0) return true;
        if (flattenUnavailable) return false;
        var vertexShader = gl.CreateShader(0x8B31); var fragmentShader = gl.CreateShader(0x8B30);
        try
        {
            var error = gl.CompileShaderAndGetError(vertexShader, shaderPrefix + FlattenVertexSource);
            if (string.IsNullOrEmpty(error)) error = gl.CompileShaderAndGetError(fragmentShader, shaderPrefix + FlattenFragmentSource);
            var built = 0;
            if (string.IsNullOrEmpty(error))
            {
                built = gl.CreateProgram();
                gl.AttachShader(built, vertexShader); gl.AttachShader(built, fragmentShader);
                gl.BindAttribLocationString(built, 0, "position");
                gl.BindAttribLocationString(built, 1, "color");
                error = gl.LinkProgramAndGetError(built);
            }
            if (!string.IsNullOrEmpty(error))
            {
                if (built != 0) gl.DeleteProgram(built);
                flattenUnavailable = true;
                DiagnoseOnce("flatten-shader", () => "place-on-face shader refused: " + error);
                return false;
            }
            flattenProgram = built;
            flattenMatrixLocation = gl.GetUniformLocationString(built, "viewProjection");
            return true;
        }
        finally { gl.DeleteShader(vertexShader); gl.DeleteShader(fragmentShader); }
    }

    private unsafe void RenderFlattenPlanes(GlInterface gl, Matrix4x4 matrix)
    {
        IReadOnlyList<FlattenPlane> planes; int hover; Vector3[]? triangle; bool upload; Vector3 dragged;
        lock (paintGate) { planes = flattenPlanes; hover = flattenHover; triangle = flattenTriangle; upload = flattenDirty; flattenDirty = false; dragged = moveOffset; }
        if (planes.Count == 0 && triangle is null && flattenArray == 0) return;
        if (showToolpaths || !EnsureFlattenProgram(gl)) return;
        if (flattenArray == 0) { flattenArray = gl.GenVertexArray(); flattenBuffer = gl.GenBuffer(); upload = true; }
        gl.BindVertexArray(flattenArray); gl.BindBuffer(0x8892, flattenBuffer);
        if (upload)
        {
            var vertices = FlattenVertices(planes, hover, triangle, out flattenPlaneVertices);
            flattenTriangleVertices = vertices.Length / 7 - flattenPlaneVertices;
            fixed (float* p = vertices) gl.BufferData(0x8892, vertices.Length * sizeof(float), (nint)p, 0x88E8);
        }
        if (flattenPlaneVertices + flattenTriangleVertices == 0) return;
        if (glBlendFunc == null) glBlendFunc = (delegate* unmanaged<int, int, void>)gl.GetProcAddress("glBlendFunc");
        gl.VertexAttribPointer(0, 3, 0x1406, 0, 28, 0); gl.VertexAttribPointer(1, 4, 0x1406, 0, 28, 12);
        gl.EnableVertexAttribArray(0); gl.EnableVertexAttribArray(1);
        gl.UseProgram(flattenProgram);
        matrix = Matrix4x4.CreateTranslation(dragged) * matrix;
        gl.UniformMatrix4fv(flattenMatrixLocation, 1, false, &matrix);
        if (glColorMask == null) glColorMask = (delegate* unmanaged<byte, byte, byte, byte, void>)gl.GetProcAddress("glColorMask");
        gl.Disable(0x0B71); gl.DepthMask(0); gl.Enable(0x0BE2);
        if (glBlendFunc != null) glBlendFunc(0x0302, 0x0303);
        // the frame's alpha stays opaque: a blended alpha below 1 lets the window behind the view show through the faces
        if (glColorMask != null) glColorMask(1, 1, 1, 0);
        try
        {
            if (flattenPlaneVertices > 0) { gl.Enable(0x0B44); gl.DrawArrays(0x0004, 0, flattenPlaneVertices); gl.Disable(0x0B44); }
            if (flattenTriangleVertices > 0) gl.DrawArrays(0x0004, flattenPlaneVertices, flattenTriangleVertices);
        }
        finally { if (glColorMask != null) glColorMask(1, 1, 1, 1); gl.Disable(0x0B44); gl.Disable(0x0BE2); gl.DepthMask(1); gl.Enable(0x0B71); }
    }

    private void ReleaseFlattenPlanes(GlInterface? gl)
    {
        if (gl is not null)
        {
            if (flattenBuffer != 0) gl.DeleteBuffer(flattenBuffer);
            if (flattenArray != 0) gl.DeleteVertexArray(flattenArray);
            if (flattenProgram != 0) gl.DeleteProgram(flattenProgram);
        }
        flattenArray = flattenBuffer = flattenProgram = flattenPlaneVertices = flattenTriangleVertices = 0;
        flattenMatrixLocation = -1;
        flattenUnavailable = false;
        lock (paintGate) flattenDirty = true;
    }
}
