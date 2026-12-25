using System.Numerics;
using Avalonia;
using Avalonia.OpenGL;
using Vela.Contracts;

namespace Vela.Rendering;

// Transforms waiting for the engine: a move / rotate / scale shows at once while its commit runs in the background. Each scene mesh
// may carry a world matrix (System.Numerics row-vector convention: shown = drawn * matrix); everything drawn for a mesh (triangles,
// paint, selection box, outside shading, picking) goes through the same matrix, so the selection box and the model never come apart.
public sealed partial class SceneViewport
{
    private Matrix4x4[]? pendingMatrices;
    private readonly Dictionary<int, (Matrix4x4 Matrix, Vector3 Minimum, Vector3 Maximum)> pendingBounds = [];
    private bool keepMoveOnNextScene;

    /// <summary>Matrices of meshes moved but not yet confirmed by the engine (scene mesh index -> world matrix); kept until the next
    /// call or scene.</summary>
    public void SetPendingTransforms(IReadOnlyDictionary<int, Matrix4x4>? perMesh)
    {
        Matrix4x4[]? next = null;
        if (perMesh is { Count: > 0 })
        {
            next = new Matrix4x4[scene.Count];
            Array.Fill(next, Matrix4x4.Identity);
            foreach (var (mesh, matrix) in perMesh)
                if (mesh >= 0 && mesh < next.Length) next[mesh] = matrix;
        }
        lock (paintGate) { pendingMatrices = next; if (next is null) pendingBounds.Clear(); }
        RefreshSelectionLines();
        UpdateOutsideState();
        RequestNextFrameRendering();
    }

    public IReadOnlyList<Matrix4x4> PendingTransforms
    {
        get { lock (paintGate) return pendingMatrices is { } p ? p.ToArray() : Enumerable.Repeat(Matrix4x4.Identity, scene.Count).ToArray(); }
    }

    /// <summary>The next <see cref="SetScene"/> is the engine's result of a queued transform: a drag and a handle drag in progress
    /// survive it (same mesh order).</summary>
    public void KeepMoveAcrossNextScene() => keepMoveOnNextScene = true;

    private Matrix4x4 PendingOf(int mesh)
    {
        var p = pendingMatrices;
        return p is not null && mesh >= 0 && mesh < p.Length ? p[mesh] : Matrix4x4.Identity;
    }

    /// <summary>World box of mesh <paramref name="mesh"/> as shown: through its pending matrix, plus the drag offset when dragged.
    /// Callers hold <see cref="paintGate"/>.</summary>
    private (Vector3 Minimum, Vector3 Maximum)? ShownBounds(int mesh, bool withOffset)
    {
        if (mesh < 0 || mesh >= meshBounds.Length) return null;
        var (lo, hi) = meshBounds[mesh];
        if (lo.X > hi.X) return null;
        var p = PendingOf(mesh);
        if (!p.IsIdentity)
        {
            // The exact bounds of the vertices as drawn (a rotated box would be larger), remembered per matrix.
            if (pendingBounds.TryGetValue(mesh, out var known) && known.Matrix == p) (lo, hi) = (known.Minimum, known.Maximum);
            else
            {
                Vector3 a = new(float.MaxValue), b = new(float.MinValue);
                var m = scene[mesh];
                var v = m.Mesh.Vertices;
                for (var i = 0; i + 2 < v.Length; i += 3) { var w = Vector3.Transform(MeshPicker.Transform(v.AsSpan(i, 3), m.Transform), p); a = Vector3.Min(a, w); b = Vector3.Max(b, w); }
                pendingBounds[mesh] = (p, a, b);
                (lo, hi) = (a, b);
            }
        }
        if (withOffset && moveOffset != Vector3.Zero && mesh < movingMeshes.Length && movingMeshes[mesh]) { lo += moveOffset; hi += moveOffset; }
        return (lo, hi);
    }

    /// <summary>The selection's box as shown. Callers hold <see cref="paintGate"/>.</summary>
    private CameraBounds? ShownSelectionBox(bool withOffset)
    {
        Vector3 lo = new(float.MaxValue), hi = new(float.MinValue);
        for (var m = 0; m < selectedMeshes.Length; m++)
            if (selectedMeshes[m] && (m >= meshLayers.Length || meshLayers[m] != 2) && ShownBounds(m, withOffset) is { } box) { lo = Vector3.Min(lo, box.Minimum); hi = Vector3.Max(hi, box.Maximum); }
        return lo.X <= hi.X ? new CameraBounds(lo, hi) : null;
    }

    private void RefreshSelectionLines()
    {
        CameraBounds? still, shown;
        lock (paintGate)
        {
            still = ShownSelectionBox(withOffset: false);
            shown = ShownSelectionBox(withOffset: true);
            selectionLines = shown is { } b ? CornerBrackets(b.Minimum, b.Maximum) : [];
            selectionLinesDirty = true;
        }
        SelectionBounds = still;
    }

    public CameraBounds? ShownSelectionBounds { get { lock (paintGate) return ShownSelectionBox(withOffset: true); } }

    /// <summary>World box of scene mesh <paramref name="mesh"/> as prepared with the scene (no pending matrix or drag offset); null
    /// when out of range.</summary>
    public CameraBounds? SceneMeshBounds(int mesh)
    {
        lock (paintGate) return mesh >= 0 && mesh < meshBounds.Length ? new CameraBounds(meshBounds[mesh].Minimum, meshBounds[mesh].Maximum) : null;
    }

    public CameraBounds? ShownMeshBounds(int mesh) { lock (paintGate) return ShownBounds(mesh, withOffset: true) is { } b ? new CameraBounds(b.Minimum, b.Maximum) : null; }

    /// <summary>The matrix uniform of mesh <paramref name="mesh"/>: the buffer's delta (BakedTransforms), its pending matrix, then the
    /// handle preview when selected.</summary>
    private unsafe void UniformMeshPreview(GlInterface gl, int mesh, bool selected, Matrix4x4[]? deltas = null)
    {
        if (transformPreviewLocation < 0) transformPreviewLocation = gl.GetUniformLocationString(program, "transformPreview");
        if (transformPreviewLocation < 0) return;
        var matrix = BakedTransforms.Of(deltas, mesh) * PendingOf(mesh) * (selected && transformPreviewSelection ? TransformMeshPreview(mesh) : Matrix4x4.Identity);
        gl.UniformMatrix4fv(transformPreviewLocation, 1, false, &matrix);
    }

    /// <summary><paramref name="accept"/> for the meshes <see cref="ShowOnly"/> admits: what a tool hides is not hit either (D-UI-008
    /// 2.1).</summary>
    private Func<int, int, int, bool>? OnlyShown(Func<int, int, int, bool>? accept)
    {
        if (showOnly is not { } only) return accept;
        var shown = scene.Where(only).Select(m => (m.ObjectIndex, m.InstanceIndex, m.VolumeIndex)).ToHashSet();
        return (o, i, v) => shown.Contains((o, i, v)) && (accept is null || accept(o, i, v));
    }

    /// <summary>A pick that sees meshes where they are drawn: each group with a pending matrix is hit through the inverse ray and the hit
    /// taken back to where it is drawn. <paramref name="volumes"/>: the drawn modifier-like volumes are hit too (hidden ones never).</summary>
    private PaintHit? ShownPick(Point position, Func<int, int, int, bool>? accept = null, bool volumes = false)
    {
        if (volumes) { var outer = accept; accept = (o, i, v) => PickableVolume(o, v) && (outer is null || outer(o, i, v)); }
        accept = OnlyShown(accept);
        Matrix4x4[]? pending; RenderMesh[] meshes;
        lock (paintGate) { pending = pendingMatrices; meshes = scene.ToArray(); }
        if (pending is null || pending.Length != meshes.Length || PickRayAt(position) is not { } ray) return Pick(position, accept, volumes);
        var moved = new Dictionary<(int, int, int), Matrix4x4>();
        for (var m = 0; m < meshes.Length; m++)
            if (!pending[m].IsIdentity) moved[(meshes[m].ObjectIndex, meshes[m].InstanceIndex, meshes[m].VolumeIndex)] = pending[m];
        var picker = ScenePicker().GetAwaiter().GetResult();
        PaintHit? best = picker.Pick(ray, (o, i, v) => !moved.ContainsKey((o, i, v)) && (accept is null || accept(o, i, v)), volumes);
        var bestDistance = best is { } first ? Vector3.Distance(first.WorldHit, ray.Origin) : float.PositiveInfinity;
        foreach (var group in moved.GroupBy(x => x.Value))
        {
            if (!Matrix4x4.Invert(group.Key, out var inverse)) continue;
            var keys = group.Select(x => x.Key).ToHashSet();
            var direction = Vector3.TransformNormal(ray.Direction, inverse);
            if (direction.LengthSquared() < 1e-12f) continue;
            var local = new PickRay(Vector3.Transform(ray.Origin, inverse), Vector3.Normalize(direction), ray.Eye is { } eye ? Vector3.Transform(eye, inverse) : null);
            if (picker.Pick(local, (o, i, v) => keys.Contains((o, i, v)) && (accept is null || accept(o, i, v)), volumes) is not { } hit) continue;
            var world = Vector3.Transform(hit.WorldHit, group.Key);
            var distance = Vector3.Distance(world, ray.Origin);
            if (distance < bestDistance) { bestDistance = distance; best = hit with { WorldHit = world, WorldNormal = Vector3.Normalize(Vector3.TransformNormal(hit.WorldNormal, group.Key)) }; }
        }
        return best;
    }
}
