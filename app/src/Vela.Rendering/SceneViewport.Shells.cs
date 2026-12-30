using System.Numerics;
using Avalonia.OpenGL;
using Vela.Contracts;

namespace Vela.Rendering;

// The preview page without toolpaths to show (the plate was never sliced, or an edit outdated its result): the plate's models as
// translucent shells over the plate, in their filament's colour and without their paint (D-UI-034).
public sealed partial class SceneViewport
{
    internal const float ShellAlpha = .5f;
    private IReadOnlySet<(int Object, int Instance)>? shellInstances;
    private unsafe delegate* unmanaged<int, void> glCullFace;

    /// <summary>The instances whose model parts the preview page draws while it has no toolpaths; null: none.</summary>
    public IReadOnlySet<(int Object, int Instance)>? ShellInstances
    {
        get { lock (paintGate) return shellInstances; }
        set
        {
            lock (paintGate)
            {
                if (value is null ? shellInstances is null : shellInstances is { } now && value.SetEquals(now)) return;
                shellInstances = value;
            }
            RequestNextFrameRendering();
        }
    }

    /// <summary>The model parts drawn as shells now: none in the prepare view or while toolpaths show.</summary>
    public int ShellMeshCount => ShellsShown ? ShellMeshes().Count : 0;

    private bool ShellsShown => showToolpaths && PreviewSummary is null && toolpathPresenter is not { Presenting: true } && ShellInstances is { Count: > 0 };

    private List<int> ShellMeshes()
    {
        var shown = ShellInstances;
        var meshes = scene;
        return shown is null ? [] : [.. Enumerable.Range(0, meshes.Count).Where(m => meshes[m].IsModelPart && shown.Contains((meshes[m].ObjectIndex, meshes[m].InstanceIndex)))];
    }

    /// <summary>Far to near, blended, the faces turned away left out, depth tested but not written: a part in front of another one is seen
    /// together with it.</summary>
    private unsafe void RenderShells(GlInterface gl, Matrix4x4 matrix, Matrix4x4 view)
    {
        if (program == 0) return;
        PrepareSceneBuffer(gl);
        int[] first; Matrix4x4[]? deltas; ScenePalette? colours; List<(int Mesh, float Depth)> order = [];
        var meshes = ShellMeshes();
        lock (paintGate)
        {
            first = meshFirstVertex; deltas = sceneDeltas; colours = palette;
            if (first.Length != scene.Count + 1) return;
            foreach (var m in meshes)
                if (first[m + 1] > first[m]) order.Add((m, NearestDepth(m, view)));
        }
        if (order.Count == 0) return;
        order.Sort((a, b) => a.Depth.CompareTo(b.Depth));
        if (glBlendFunc == null) glBlendFunc = (delegate* unmanaged<int, int, void>)gl.GetProcAddress("glBlendFunc");
        if (glCullFace == null) glCullFace = (delegate* unmanaged<int, void>)gl.GetProcAddress("glCullFace");
        gl.UseProgram(program);
        gl.UniformMatrix4fv(matrixLocation, 1, false, &matrix);
        gl.UniformMatrix4fv(viewLocation, 1, false, &view);
        SetSceneUniforms(gl);
        UniformDecalProjection(gl, null, -1);
        if (glUniform1i == null) glUniform1i = (delegate* unmanaged<int, int, void>)gl.GetProcAddress("glUniform1i");
        if (glUniform1i != null && highlightLocation >= 0) glUniform1i(highlightLocation, 0);
        if (glUniform1f != null && alphaLocation >= 0) glUniform1f(alphaLocation, ShellAlpha);
        gl.Enable(0x0BE2);
        if (glBlendFunc != null) glBlendFunc(0x0302, 0x0303);
        gl.DepthMask(0);
        if (glCullFace != null) gl.Enable(0x0B44);
        foreach (var (mesh, _) in order)
        {
            UniformRecolor(SlotOverride(colours, scene[mesh].MaterialSlot));
            UniformMeshPreview(gl, mesh, selected: false, deltas);
            // A mirrored part's outside is wound the other way round; the shader turns the normal of such a face by itself.
            if (glCullFace != null) glCullFace(Mirrored(scene[mesh].Transform) ? 0x0404 : 0x0405);
            gl.DrawArrays(0x0004, first[mesh], first[mesh + 1] - first[mesh]);
        }
        if (glCullFace != null) { glCullFace(0x0405); gl.Disable(0x0B44); }
        gl.DepthMask(1);
        gl.Disable(0x0BE2);
        UniformRecolor(null);
        if (glUniform1f != null && alphaLocation >= 0) glUniform1f(alphaLocation, 1);
        UniformTransformPreview(gl, false);
    }

    internal static bool Mirrored(FrozenBuffer<float> t) =>
        t[0] * (t[5] * t[10] - t[6] * t[9]) - t[1] * (t[4] * t[10] - t[6] * t[8]) + t[2] * (t[4] * t[9] - t[5] * t[8]) < 0;

    /// <summary>The view-space z of the point of the mesh's shown box that is nearest to the eye (larger is nearer). Under paintGate.</summary>
    private float NearestDepth(int mesh, Matrix4x4 view)
    {
        var depth = float.NegativeInfinity;
        if (ShownBounds(mesh, withOffset: true) is { } box)
            foreach (var x in new[] { box.Minimum.X, box.Maximum.X })
            foreach (var y in new[] { box.Minimum.Y, box.Maximum.Y })
            foreach (var z in new[] { box.Minimum.Z, box.Maximum.Z })
                depth = MathF.Max(depth, Vector3.Transform(new Vector3(x, y, z), view).Z);
        return depth;
    }

    /// <summary>The scene's vertex buffer bound for the scene program, with what changed since the last frame written.</summary>
    private void PrepareSceneBuffer(GlInterface gl)
    {
        gl.BindVertexArray(vertexArray);
        if (dirty)
        {
            var ranges = new int[scene.Count + 1];
            var vertices = SceneVertices(ranges);
            UploadSceneVertices(gl, vertices, ranges);
            dirty = false;
        }
        else ContinueSceneUpload(gl);   // a large buffer is written over frames
        gl.BindBuffer(0x8892, vertexBuffer);
        BindPackedSceneLayout(gl);
    }
}
