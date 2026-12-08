using Vela.Contracts;
namespace Vela.Application;

/// <summary>Paint set and read triangle by triangle, for scripts (slicer-cli <c>object.paint_set</c> / <c>object.paint_get</c>).</summary>
public sealed partial class EditorSession
{
    /// <summary>Sets a model part's colour paint from one state per original triangle (0 = unpainted; with
    /// <paramref name="keepZero"/> 0 leaves the triangle as it is) as one undoable step, like a stroke's end. States must not
    /// exceed <paramref name="maxState"/> (the filaments the paint tool offers). Returns whether the paint changed.</summary>
    public Task<KernelResult<bool>> SetPaintStatesAsync(int objectIndex, int volumeIndex, byte[] states, bool keepZero, int maxState, CancellationToken ct = default)
    {
        var limit = Math.Min(maxState, PaintMap.MaxLeafState);
        if (states.Length == 0 || states.Any(s => s > limit))
            return Task.FromResult(new KernelResult<bool>(ErrorCode.InvalidArgument, false, "Paint states must be 0.." + limit + "."));
        var scene = Document.Snapshot();
        if (scene.ProjectAuthority is not null)
        {
            var built = BuildStates(scene, objectIndex, volumeIndex, states, keepZero);
            if (!built.IsSuccess) return Task.FromResult(new KernelResult<bool>(built.ErrorCode, false, built.Message));
            if (ReferenceEquals(built.Value, scene.Paint ?? PaintMap.Empty)) return Task.FromResult(new KernelResult<bool>(ErrorCode.Success, false));
            return Commit(built.Value!);
            async Task<KernelResult<bool>> Commit(PaintMap next)
            {
                var committed = await CommitProjectAnnotationsAsync(scene.Revision, next, ct);
                return new(committed.ErrorCode, committed.IsSuccess, committed.Message);
            }
        }
        return PaintOperation<bool>(async (snapshot, token) =>
        {
            var built = BuildStates(snapshot, objectIndex, volumeIndex, states, keepZero);
            if (!built.IsSuccess) return new(built.ErrorCode, false, built.Message);
            var next = built.Value!;
            if (ReferenceEquals(next, snapshot.Paint ?? PaintMap.Empty)) return new(ErrorCode.Success, false);
            // As a stroke: native holds the Document's paint, takes the new paint (it checks the states against the session's filament
            // count), then the Document publishes it as one step.
            var resynced = await ResyncNativeModelAsync(token);
            if (!resynced.IsSuccess) return new(resynced.ErrorCode, false, resynced.Message);
            var replayed = await ReplayPaintAsync(next, token);
            if (!replayed.IsSuccess) { await ReplayPaintAsync(snapshot.Paint, token); return new(replayed.ErrorCode, false, replayed.Message); }
            var published = await PublishModelPaintAsync(snapshot, next, token);
            return published.IsSuccess ? new(ErrorCode.Success, true) : published;
        }, ct);
    }

    private KernelResult<PaintMap> BuildStates(SceneSnapshot snapshot, int objectIndex, int volumeIndex, byte[] states, bool keepZero)
    {
        if (IsPlateObjectLocked(snapshot, objectIndex)) return new(ErrorCode.InvalidArgument, null, PlateObjectsLocked);
        var mesh = snapshot.Geometry?.Meshes.FirstOrDefault(m => m.ObjectIndex == objectIndex && m.VolumeIndex == volumeIndex);
        if (mesh is null) return new(ErrorCode.InvalidArgument, null, "No such model part in the scene.");
        if (!mesh.IsModelPart) return new(ErrorCode.InvalidArgument, null, "Only model parts can be painted.");
        var triangles = mesh.Mesh.Indices.Length / 3;
        if (states.Length != triangles)
            return new(ErrorCode.InvalidArgument, null, "The part has " + triangles + " triangles, the states list " + states.Length + ".");
        try { return new(ErrorCode.Success, (snapshot.Paint ?? PaintMap.Empty).WithTriangleStates(objectIndex, volumeIndex, states, keepZero)); }
        catch (ArgumentException ex) { return new(ErrorCode.InvalidArgument, null, ex.Message); }
    }

    /// <summary>The Document's colour paint of a part, one state per triangle (0 unpainted, -1 painted in pieces); null when no such model part.</summary>
    public int[]? PaintStates(int objectIndex, int volumeIndex)
    {
        var snapshot = Document.Snapshot();
        var mesh = snapshot.Geometry?.Meshes.FirstOrDefault(m => m.ObjectIndex == objectIndex && m.VolumeIndex == volumeIndex && m.IsModelPart);
        return mesh is null ? null : PaintMap.TriangleStates(snapshot.Paint?.Get(objectIndex, volumeIndex), mesh.Mesh.Indices.Length / 3);
    }
}
