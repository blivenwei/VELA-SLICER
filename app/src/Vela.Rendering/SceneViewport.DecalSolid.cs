using System.Numerics;
using Avalonia.OpenGL;
namespace Vela.Rendering;

/// <summary>The decal solid preview: object-space triangles in the SceneGeometry layout drawn once per instance with that
/// instance's matrix (and the stand-in's rigid follow while a drag runs). <see cref="Opaque"/> is drawn lit after the paint
/// overlays; <see cref="Engrave"/> (alpha 0.4) and <see cref="Modifier"/> (alpha 0.6) in the transparent pass, nearest surface only.</summary>
public sealed record DecalSolidPreview(float[] Opaque, float[] Engrave, float[] Modifier, IReadOnlyList<Matrix4x4> Instances)
{
    public const float EngraveAlpha = 0.4f, ModifierAlpha = 0.6f;
}

public sealed partial class SceneViewport
{
    private DecalSolidPreview? decalSolid;
    private bool decalSolidDirty;
    private int decalSolidArray, decalSolidBuffer, decalSolidCapacity;

    /// <summary>The solid preview (null clears). Not tied to the scene: the caller clears it when the tool closes.</summary>
    public void SetDecalSolid(DecalSolidPreview? solid)
    {
        lock (paintGate)
        {
            if (ReferenceEquals(decalSolid?.Opaque, solid?.Opaque) && ReferenceEquals(decalSolid?.Engrave, solid?.Engrave) && ReferenceEquals(decalSolid?.Modifier, solid?.Modifier))
            { decalSolid = solid; RequestNextFrameRendering(); return; }
            decalSolid = solid; decalSolidDirty = true;
        }
        RequestNextFrameRendering();
    }

    public DecalSolidPreview? DecalSolidSet { get { lock (paintGate) return decalSolid; } }

    private unsafe void RenderDecalSolid(GlInterface gl, Matrix4x4 matrix, Matrix4x4 view, int part)
    {
        DecalSolidPreview? solid; bool dirty;
        lock (paintGate) { solid = decalSolid; dirty = decalSolidDirty; decalSolidDirty = false; }
        if (solid is null || solid.Instances.Count == 0 || program == 0) return;
        var stride = SceneGeometry.Stride;
        int opaque = solid.Opaque.Length / stride, engrave = solid.Engrave.Length / stride, modifier = solid.Modifier.Length / stride;
        if (part == 0 && opaque == 0 || part == 1 && engrave + modifier == 0) { if (dirty) lock (paintGate) decalSolidDirty = true; return; }
        if (decalSolidArray == 0) { decalSolidArray = gl.GenVertexArray(); decalSolidBuffer = gl.GenBuffer(); decalSolidCapacity = 0; dirty = true; }
        gl.BindVertexArray(decalSolidArray);
        gl.BindBuffer(0x8892, decalSolidBuffer);
        if (dirty)
        {
            var all = new float[solid.Opaque.Length + solid.Engrave.Length + solid.Modifier.Length];
            solid.Opaque.CopyTo(all, 0); solid.Engrave.CopyTo(all, solid.Opaque.Length); solid.Modifier.CopyTo(all, solid.Opaque.Length + solid.Engrave.Length);
            var bytes = (nint)all.Length * sizeof(float);
            fixed (float* pointer = all)
            {
                if (bytes > decalSolidCapacity) { decalSolidCapacity = (int)Math.Max(bytes, 2L * decalSolidCapacity); gl.BufferData(0x8892, decalSolidCapacity, 0, 0x88E8); }
                if (glBufferSubData == null) glBufferSubData = (delegate* unmanaged<int, nint, nint, void*, void>)gl.GetProcAddress("glBufferSubData");
                if (glBufferSubData != null) glBufferSubData(0x8892, 0, bytes, pointer);
                else gl.BufferData(0x8892, bytes, (nint)pointer, 0x88E8);
            }
        }
        BindSceneLayout(gl);
        gl.UseProgram(program);
        gl.UniformMatrix4fv(matrixLocation, 1, false, &matrix);
        gl.UniformMatrix4fv(viewLocation, 1, false, &view);
        SetSceneUniforms(gl);
        if (glUniform1i == null) glUniform1i = (delegate* unmanaged<int, int, void>)gl.GetProcAddress("glUniform1i");
        if (glBlendFunc == null) glBlendFunc = (delegate* unmanaged<int, int, void>)gl.GetProcAddress("glBlendFunc");
        if (glUniform1i != null && highlightLocation >= 0) glUniform1i(highlightLocation, 0);
        UniformRecolor(null);
        UniformDecalProjection(gl, null, -1);
        gl.Enable(0x0B71); gl.DepthMask(1);
        if (part == 0)
        {
            foreach (var m in solid.Instances) { UniformMeshMatrix(gl, m); gl.DrawArrays(0x0004, 0, opaque); }
        }
        else
        {
            gl.Enable(0x0BE2); if (glBlendFunc != null) glBlendFunc(0x0302, 0x0303);
            foreach (var (first, count, alpha) in new[] { (opaque, engrave, DecalSolidPreview.EngraveAlpha), (opaque + engrave, modifier, DecalSolidPreview.ModifierAlpha) })
            {
                if (count == 0) continue;
                if (glUniform1f != null && alphaLocation >= 0) glUniform1f(alphaLocation, alpha);
                foreach (var m in solid.Instances)
                {
                    UniformMeshMatrix(gl, m);
                    if (glColorMask == null) glColorMask = (delegate* unmanaged<byte, byte, byte, byte, void>)gl.GetProcAddress("glColorMask");
                    if (glColorMask != null) { glColorMask(0, 0, 0, 0); gl.DrawArrays(0x0004, first, count); glColorMask(1, 1, 1, 1); }
                    gl.DrawArrays(0x0004, first, count);
                }
            }
            if (glUniform1f != null && alphaLocation >= 0) glUniform1f(alphaLocation, 1);
            gl.Disable(0x0BE2);
        }
        UniformTransformPreview(gl, false);
        gl.BindVertexArray(vertexArray);
        gl.BindBuffer(0x8892, vertexBuffer);
        BindSceneLayout(gl);
    }

    private void ReleaseDecalSolid(GlInterface? gl)
    {
        if (gl is not null)
        {
            if (decalSolidBuffer != 0) gl.DeleteBuffer(decalSolidBuffer);
            if (decalSolidArray != 0) gl.DeleteVertexArray(decalSolidArray);
        }
        decalSolidArray = decalSolidBuffer = decalSolidCapacity = 0;
        lock (paintGate) decalSolidDirty = true;
    }
}
