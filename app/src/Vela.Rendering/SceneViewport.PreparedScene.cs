using System.Numerics;
using Vela.Contracts;

namespace Vela.Rendering;

// A large model costs the UI thread seconds in SetScene (two passes over every vertex for the bounds) and in the next frame
// (SceneGeometry.Build). PrepareSceneAsync does that on the thread pool beforehand; SetScene and the frame then only take the
// results and upload them.
public sealed partial class SceneViewport
{
    private sealed record PreparedScene(RenderMesh[] Meshes, Vector3 Minimum, Vector3 Maximum, (Vector3, Vector3)[] MeshBounds,
        PackedVertex[]? Vertices, int[]? Ranges);

    private PreparedScene? preparedScene;
    private PreparedScene? pendingUpload;

    /// <summary>Computes off the UI thread what <see cref="SetScene"/> and the next frame need for <paramref name="meshes"/>; a following
    /// SetScene with the same meshes (same objects, same order) uses it. Non-finite geometry is left to SetScene.</summary>
    public async Task PrepareSceneAsync(IReadOnlyList<RenderMesh> meshes, CancellationToken ct = default)
    {
        var candidate = meshes.ToArray();
        if (SameMeshes(scene, candidate)) return;
        // A scene that only moves meshes already on the GPU needs no vertex buffer (BakedTransforms): bounds only.
        var buffer = !MovesOnly(candidate);
        var prepared = await Task.Run(() => Prepare(candidate, ct, buffer), ct).ConfigureAwait(true);
        if (prepared is not null) preparedScene = prepared;
    }

    private static PreparedScene? Prepare(RenderMesh[] meshes, CancellationToken ct, bool buffer = true)
    {
        var minimum = new Vector3(float.MaxValue);
        var maximum = new Vector3(float.MinValue);
        var bounds = new (Vector3, Vector3)[meshes.Length];
        for (var m = 0; m < meshes.Length; m++)
        {
            ct.ThrowIfCancellationRequested();
            Vector3 lo = new(float.MaxValue), hi = new(float.MinValue);
            var v = meshes[m].Mesh.Vertices;
            for (var i = 0; i + 2 < v.Length; i += 3)
            {
                var p = MeshPicker.Transform(v.AsSpan(i, 3), meshes[m].Transform);
                if (!CameraBounds.IsFinite(p)) return null;
                lo = Vector3.Min(lo, p); hi = Vector3.Max(hi, p);
            }
            bounds[m] = (lo, hi);
            minimum = Vector3.Min(minimum, lo); maximum = Vector3.Max(maximum, hi);
        }
        ct.ThrowIfCancellationRequested();
        if (!buffer) return new(meshes, minimum, maximum, bounds, null, null);
        var ranges = new int[meshes.Length + 1];
        var vertices = SceneGeometry.BuildPacked(meshes, ranges, ct);
        return new(meshes, minimum, maximum, bounds, vertices, ranges);
    }

    /// <summary>True when every mesh is the current one or only moves it and the scene buffer on the GPU is complete: SetScene writes
    /// nothing.</summary>
    private bool MovesOnly(RenderMesh[] candidate)
    {
        if (dirty || uploadedRanges is null || sceneUpload is not null || candidate.Length != scene.Count || candidate.Length != sceneBaked.Length) return false;
        for (var i = 0; i < candidate.Length; i++)
            if (!ReferenceEquals(scene[i], candidate[i]) && !FollowsByMatrix(i, candidate[i])) return false;
        return true;
    }

    private static bool SameMeshes(IReadOnlyList<RenderMesh> a, IReadOnlyList<RenderMesh> b) =>
        a.Count == b.Count && a.Zip(b).All(pair => ReferenceEquals(pair.First, pair.Second));

    private PreparedScene? TakePrepared(IReadOnlyList<RenderMesh> candidate)
    {
        var prepared = preparedScene;
        preparedScene = null;
        return prepared is not null && SameMeshes(prepared.Meshes, candidate) ? prepared : null;
    }

    internal int RunFrameGeometryWork()
    {
        if (!dirty) return 0;
        var ranges = new int[scene.Count + 1];
        var vertices = SceneVertices(ranges);
        var plan = TakeUploadPlan(ranges);
        // as UploadSceneVertices without the GPU: a whole upload takes the old segments it can (TakeReusePlan) and writes the others
        var reuse = plan is null ? TakeReusePlan(ranges, SegmentsOnGpu()) : null;
        LastReusedMeshes = reuse?.Count(x => x >= 0) ?? 0;
        LastWrittenMeshes = plan?.Length ?? scene.Count - LastReusedMeshes;
        var baked = reuse is null ? null : BakedAfterReuse(reuse);
        if (plan is null) uploadedRanges = ranges;
        bufferRanges = ranges;
        NoteSceneBaked(scene, plan, baked);
        dirty = false;
        return vertices.Length;
    }

    private PackedVertex[] SceneVertices(int[] ranges)
    {
        if (pendingUpload is { Vertices: { } preparedVertices, Ranges: { } preparedRanges } prepared && SameMeshes(prepared.Meshes, scene))
        {
            pendingUpload = null;
            Array.Copy(preparedRanges, ranges, ranges.Length);
            return preparedVertices;
        }
        pendingUpload = null;
        return SceneGeometry.BuildPacked(scene, ranges);
    }
}
