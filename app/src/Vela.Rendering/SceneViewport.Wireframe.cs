using System.Numerics;
using Avalonia.OpenGL;
namespace Vela.Rendering;

/// <summary>A tool's wireframe over the scene: world-space line segments drawn white and unlit after the opaque scene with the depth
/// test on (as Bambu's simplify tool draws its model a second time with the mm_contour shader).</summary>
public sealed partial class SceneViewport
{
    private float[]? wireframe;
    private bool wireframeDirty;
    private int wireframeArray, wireframeBuffer, wireframeCount;

    /// <summary>Line segments, xyz of both ends one after the other (null clears). Not tied to the scene: the tool clears it.</summary>
    public void SetWireframe(float[]? segments)
    {
        if (segments is not null && segments.Length % 6 != 0) throw new ArgumentException("A wireframe is pairs of xyz points.", nameof(segments));
        lock (paintGate) { wireframe = segments is { Length: > 0 } ? segments : null; wireframeDirty = true; }
        RequestNextFrameRendering();
    }

    public int WireframeSegments { get { lock (paintGate) return wireframe is null ? 0 : wireframe.Length / 6; } }

    private unsafe void RenderWireframe(GlInterface gl, Matrix4x4 matrix)
    {
        float[]? lines; bool dirty;
        lock (paintGate) { lines = wireframe; dirty = wireframeDirty; wireframeDirty = false; }
        if (flatProgram == 0 || showToolpaths) return;
        if (dirty)
        {
            if (wireframeArray == 0) { wireframeArray = gl.GenVertexArray(); wireframeBuffer = gl.GenBuffer(); }
            gl.BindVertexArray(wireframeArray); gl.BindBuffer(0x8892, wireframeBuffer);
            // the flat program's layout: position and colour, white
            var data = lines is null ? [] : new float[lines.Length * 2];
            for (int p = 0, d = 0; p < (lines?.Length ?? 0); p += 3, d += 6)
            {
                data[d] = lines![p]; data[d + 1] = lines[p + 1]; data[d + 2] = lines[p + 2];
                data[d + 3] = 1; data[d + 4] = 1; data[d + 5] = 1;
            }
            fixed (float* pointer = data) gl.BufferData(0x8892, data.Length * sizeof(float), (nint)pointer, 0x88E4);
            wireframeCount = data.Length / 6;
        }
        if (lines is null || wireframeCount == 0 || wireframeArray == 0) return;
        gl.BindVertexArray(wireframeArray); gl.BindBuffer(0x8892, wireframeBuffer);
        gl.VertexAttribPointer(0, 3, 0x1406, 0, 24, 0); gl.VertexAttribPointer(1, 3, 0x1406, 0, 24, 12);
        gl.EnableVertexAttribArray(0); gl.EnableVertexAttribArray(1);
        gl.UseProgram(flatProgram);
        // as mm_contour.fs: the lines are pulled toward the viewer so the surface they lie on does not hide them; here in clip space
        // (NDC z - 0.0002, window depth - 0.0001): z' = z - eps * w
        const float eps = 0.0002f;
        var pulled = matrix;
        pulled.M13 -= eps * pulled.M14; pulled.M23 -= eps * pulled.M24; pulled.M33 -= eps * pulled.M34; pulled.M43 -= eps * pulled.M44;
        gl.UniformMatrix4fv(flatMatrixLocation, 1, false, &pulled);
        gl.Enable(0x0B71); gl.DepthMask(0);
        gl.DrawArrays(0x0001, 0, wireframeCount);
        gl.DepthMask(1);
        gl.BindVertexArray(vertexArray);
        gl.BindBuffer(0x8892, vertexBuffer);
        BindPackedSceneLayout(gl);
        gl.UseProgram(program);
    }

    private void ReleaseWireframe(GlInterface? gl)
    {
        if (gl is not null)
        {
            if (wireframeBuffer != 0) gl.DeleteBuffer(wireframeBuffer);
            if (wireframeArray != 0) gl.DeleteVertexArray(wireframeArray);
        }
        wireframeArray = wireframeBuffer = wireframeCount = 0;
        lock (paintGate) wireframeDirty = true;
    }
}
