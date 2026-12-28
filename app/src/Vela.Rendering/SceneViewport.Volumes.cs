using System.Numerics;
using Avalonia.OpenGL;
using Vela.Contracts;

namespace Vela.Rendering;

// Modifier-like volumes in the prepare view, drawn as official Orca 2.4.1: every non-part volume is a translucent GLVolume with
// is_modifier set, drawn in the Transparent pass after the opaque scene (blended, depth tested and written, back faces culled, sorted
// far to near by view-space box). Here each draws its nearest surface (DrawNearestSurface), which for closed meshes is what culling
// the back faces leaves.
// No outside-the-bed shading for them. A click (and Alt+click) hits them like parts; painting, the surface tools and the decal tool
// pick model parts only.
// Decal-generated volumes draw here like the others; while the text and shapes tool edits, its mesh preview (SetMeshPreview) hides
// them or draws them at a stand-in matrix in this pass too. HiddenVolume is left for owners that hide some (none at present).
public sealed partial class SceneViewport
{
    private byte[] meshLayers = [];
    private readonly HashSet<(int Object, int Volume)> hiddenVolumes = [];

    /// <summary>Names the modifier-like volumes not to draw nor pick (those a decal generated); evaluated on the UI thread when the scene
    /// is set and on <see cref="RefreshHiddenVolumes"/>. Model parts are never hidden by it.</summary>
    public Func<RenderMesh, bool>? HiddenVolume { get; set; }

    /// <summary>Only the meshes it admits are drawn and hit (the measure tool hides what it does not measure, the cut and painting tools
    /// what they do not edit); null: all. Evaluated on every <see cref="SetScene"/>, so a scene rebuilt while the tool is open stays
    /// isolated.</summary>
    public Func<RenderMesh, bool>? ShowOnly
    {
        get => showOnly;
        set { showOnly = value; RefreshHiddenVolumes(); }
    }
    private Func<RenderMesh, bool>? showOnly;

    public int HiddenMeshCount { get { lock (paintGate) return meshLayers.Count(x => x == 2); } }

    public int TranslucentMeshCount { get { lock (paintGate) return meshLayers.Count(x => x == 1); } }

    public int DrawnTranslucentMeshCount
    {
        get
        {
            var preview = DecalPreviewFrame().Preview;
            lock (paintGate) return Enumerable.Range(0, meshLayers.Length).Count(m => meshLayers[m] == 1 && !PreviewHides(preview, m));
        }
    }

    private static bool PreviewHides(MeshPreviewState? preview, int mesh) => preview is not null && preview.Meshes.TryGetValue(mesh, out var matrix) && matrix is null;

    public void RefreshHiddenVolumes()
    {
        var layers = MeshLayers(scene, out var hidden);
        bool changed;
        lock (paintGate)
        {
            changed = !layers.AsSpan().SequenceEqual(meshLayers);
            meshLayers = layers; hiddenVolumes.Clear(); hiddenVolumes.UnionWith(hidden);
        }
        if (!changed) return;
        // the selection's box is that of the shown meshes: a selected mesh that was hidden when it was selected has one from now on
        RefreshSelectionLines();
        RequestNextFrameRendering();
    }

    private byte[] MeshLayers(IReadOnlyList<RenderMesh> meshes, out HashSet<(int, int)> hidden)
    {
        var layers = new byte[meshes.Count];
        hidden = [];
        var filter = HiddenVolume; var only = showOnly;
        for (var m = 0; m < meshes.Count; m++)
        {
            var mesh = meshes[m];
            if (only is not null && !only(mesh)) { layers[m] = 2; continue; }   // not in the measure tool's selection
            if (mesh.IsModelPart) continue;
            var hide = filter is not null && filter(mesh);
            layers[m] = (byte)(hide ? 2 : 1);
            if (hide) hidden.Add((mesh.ObjectIndex, mesh.VolumeIndex));
        }
        return layers;
    }

    private void SetMeshLayers(IReadOnlyList<RenderMesh> meshes)
    {
        var layers = MeshLayers(meshes, out var hidden);
        lock (paintGate) { meshLayers = layers; hiddenVolumes.Clear(); hiddenVolumes.UnionWith(hidden); }
    }

    private bool PickableVolume(int objectIndex, int volumeIndex)
    {
        lock (paintGate) return !hiddenVolumes.Contains((objectIndex, volumeIndex));
    }

    /// <summary>Polygon offset (factor, units) of the translucent volumes: in front of the paint overlays' own (-1, -2). A text part stands
    /// 0.015 mm proud of the surface and would disappear under a painted or selected part drawn with its own offset; the second step of the
    /// factor covers a surface curving away under a flat letter (known difference: Bambu offsets neither).</summary>
    internal static readonly (float Factor, float Units) VolumeLift = (-2, -3);

    /// <summary>The transparent pass over the scene's vertex buffer: each translucent mesh far to near, its nearest surface blended.</summary>
    private unsafe void RenderVolumes(GlInterface gl, Matrix4x4 matrix, Matrix4x4 view)
    {
        int[] first; byte[] layers; bool[] flags, movingFlags; Vector3 offset; Matrix4x4[]? deltas; bool plain;
        List<(int Mesh, float Depth)> order = [];
        // The parts of a selected object are drawn lifted by SelectedLift: a volume of that object takes that lift on top of VolumeLift.
        HashSet<(int, int)> liftedCopies = [];
        // The decal tool's mesh preview: a hidden volume is not drawn, a stand-in draws at its matrix.
        var preview = DecalPreviewFrame().Preview;
        lock (paintGate)
        {
            first = meshFirstVertex; layers = DrawnLayers(); flags = selectedMeshes; movingFlags = movingMeshes; offset = moveOffset; deltas = sceneDeltas; plain = selectionPlain;
            if (!layers.Contains((byte)1) || first.Length != layers.Length + 1 || flags.Length != layers.Length) return;
            for (var m = 0; m < flags.Length && m < scene.Count; m++)
                if (flags[m]) liftedCopies.Add((scene[m].ObjectIndex, scene[m].InstanceIndex));
            for (var m = 0; m < layers.Length; m++)
            {
                if (layers[m] != 1 || first[m + 1] <= first[m]) continue;
                if (PreviewHides(preview, m)) continue;
                // volumes_to_render: the box's farthest-forward view z (larger is nearer the eye); far ones first.
                var depth = float.NegativeInfinity;
                if (ShownBounds(m, withOffset: true) is { } box)
                    foreach (var x in new[] { box.Minimum.X, box.Maximum.X })
                    foreach (var y in new[] { box.Minimum.Y, box.Maximum.Y })
                    foreach (var z in new[] { box.Minimum.Z, box.Maximum.Z })
                        depth = MathF.Max(depth, Vector3.Transform(new Vector3(x, y, z), view).Z);
                order.Add((m, depth));
            }
        }
        if (order.Count == 0) return;
        order.Sort((a, b) => a.Depth.CompareTo(b.Depth));
        if (glUniform1i == null) glUniform1i = (delegate* unmanaged<int, int, void>)gl.GetProcAddress("glUniform1i");
        if (glBlendFunc == null) glBlendFunc = (delegate* unmanaged<int, int, void>)gl.GetProcAddress("glBlendFunc");
        if (glColorMask == null) glColorMask = (delegate* unmanaged<byte, byte, byte, byte, void>)gl.GetProcAddress("glColorMask");
        gl.BindVertexArray(vertexArray);
        gl.BindBuffer(0x8892, vertexBuffer);
        BindPackedSceneLayout(gl);
        gl.UseProgram(program);
        gl.UniformMatrix4fv(matrixLocation, 1, false, &matrix);
        gl.UniformMatrix4fv(viewLocation, 1, false, &view);
        gl.Enable(0x0BE2);
        if (glBlendFunc != null) glBlendFunc(0x0302, 0x0303);
        gl.DepthMask(1);
        SetOutsideCheck(false);
        UniformRecolor(null);
        UniformDecalProjection(gl, null, -1);
        var moving = offset != Vector3.Zero;
        foreach (var (mesh, _) in order)
        {
            var selected = flags[mesh];
            var type = scene.Count > mesh ? scene[mesh].VolumeType : 2;
            if (glUniform1f != null && alphaLocation >= 0) glUniform1f(alphaLocation, SceneGeometry.VolumeStyle(type).Alpha);
            if (glUniform1i != null && highlightLocation >= 0) glUniform1i(highlightLocation, selected && !plain ? 1 : 0);
            UniformMoveOffset(moving && mesh < movingFlags.Length && movingFlags[mesh] ? offset : Vector3.Zero);
            if (preview is not null && preview.Meshes.TryGetValue(mesh, out var standIn) && standIn is { } s) UniformMeshMatrix(gl, BakedTransforms.Of(deltas, mesh) * s);
            else UniformMeshPreview(gl, mesh, selected, deltas);
            SetRangeOffset(gl, VolumeLift, scene.Count > mesh && liftedCopies.Contains((scene[mesh].ObjectIndex, scene[mesh].InstanceIndex)));
            var start = first[mesh]; var count = first[mesh + 1] - start;
            if (glColorMask != null)
            {
                glColorMask(0, 0, 0, 0);
                gl.DrawArrays(0x0004, start, count);
                glColorMask(1, 1, 1, 1);
            }
            gl.DrawArrays(0x0004, start, count);
        }
        SetRangeOffset(gl, null, false);
        if (glUniform1f != null && alphaLocation >= 0) glUniform1f(alphaLocation, 1);
        if (glUniform1i != null && highlightLocation >= 0) glUniform1i(highlightLocation, 0);
        UniformMoveOffset(Vector3.Zero);
        UniformTransformPreview(gl, false);
        gl.Disable(0x0BE2);
    }
}
