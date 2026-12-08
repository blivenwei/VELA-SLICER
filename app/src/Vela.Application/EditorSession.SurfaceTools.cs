using System.Text.Json;
using Vela.Contracts;

namespace Vela.Application;

public sealed partial class EditorSession
{
    public Task<KernelResult> CommitGizmoTransformsAsync(IReadOnlyList<TransformEdit> edits, TransformDrop drop,
        long expectedRevision, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(edits);
        var frozen = edits.Select(edit => edit with { Transform = edit.Transform.ToArray() }).ToArray();
        return Document.Snapshot().ProjectAuthority is null
            ? SetTransformsAsync(frozen, drop, ct, expectedRevision)
            : ApplyProjectInstanceTransformsAsync(_ => frozen, expectedRevision, drop, ct);
    }

    public Task<KernelResult> PlaceSelectedFaceOnBedAsync(PaintHit hit, long expectedRevision, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return Task.FromResult(new KernelResult(ErrorCode.Cancelled));
        var snapshot = Document.Snapshot();
        if (snapshot.Revision != expectedRevision) return Task.FromResult(new KernelResult(ErrorCode.Cancelled, "The scene changed. Select the face again."));
        if (snapshot.ProjectAuthority is not null)
            return ApplyProjectInstanceTransformsAsync(scene => ModelSurfaceTransforms.PlaceOnFace(scene.Geometry!.Json, Selection, hit),
                expectedRevision, TransformDrop.Rotate, ct);
        if (snapshot.Geometry is null) return Task.FromResult(new KernelResult(ErrorCode.InvalidArgument, "No model loaded."));
        try { return SetTransformsAsync(ModelSurfaceTransforms.PlaceOnFace(snapshot.Geometry.Json, Selection, hit), TransformDrop.Rotate, ct, expectedRevision); }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or JsonException or KeyNotFoundException or IndexOutOfRangeException)
        { return Task.FromResult(new KernelResult(ErrorCode.InvalidArgument, ex.Message)); }
    }

    // Reuses the authority transaction's restore points/readback/rollback, including one native undo step.
    internal Task<KernelResult> ApplyProjectInstanceTransformsAsync(Func<SceneSnapshot, IReadOnlyList<TransformEdit>> createEdits,
        long expectedRevision, TransformDrop drop, CancellationToken ct = default, TransformFlushBinding? flush = null, bool assemble = false) =>
        ChangeWithRestorePointsAsync((scene, authority) =>
        {
            if (scene.Revision != expectedRevision || scene.Geometry is null)
                return (null, null, new(ErrorCode.Cancelled, "The scene changed. Select the face again."));
            if (!Enum.IsDefined(drop)) return (null, null, new(ErrorCode.InvalidArgument, "Invalid transform drop mode."));
            IReadOnlyList<TransformEdit> edits;
            try { edits = createEdits(scene); }
            catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or JsonException or KeyNotFoundException or IndexOutOfRangeException)
            { return (null, null, new(ErrorCode.InvalidArgument, ex.Message)); }
            if (edits.Count == 0 || edits.Any(e => e.ObjectIndex < 0 || e.VolumeIndex < -1 || e.InstanceIndex < 0
                || e.Transform.Count != 16 || e.Transform.Any(x => !double.IsFinite(x))))
                return (null, null, new(ErrorCode.InvalidArgument, "A transform edit needs 16 finite numbers."));
            var objects = authority.Summary.GetProperty("objects");
            foreach (var edit in edits)
                if (edit.ObjectIndex >= objects.GetArrayLength()
                    || edit.InstanceIndex >= objects[edit.ObjectIndex].GetProperty("instances").GetArrayLength()
                    || edit.VolumeIndex >= objects[edit.ObjectIndex].GetProperty("volumes").GetArrayLength())
                    return (null, null, new(ErrorCode.InvalidArgument, "Transform target is outside the current scene."));
            if (!assemble && edits.Any(e => e.VolumeIndex >= 0 ? IsPlateObjectLocked(scene,e.ObjectIndex) : IsPlateObjectLocked(scene,e.ObjectIndex,e.InstanceIndex)))
                return (null, null, new(ErrorCode.InvalidArgument, PlateObjectsLocked));
            var instances = edits.Where(e => e.VolumeIndex < 0).Select(e => new {
                objectId = authority.Summary.GetProperty("objects")[e.ObjectIndex].GetProperty("id").GetUInt64(),
                instanceId = authority.Summary.GetProperty("objects")[e.ObjectIndex].GetProperty("instances")[e.InstanceIndex].GetProperty("id").GetUInt64(),
                transform = e.Transform
            }).ToArray();
            var volumes = edits.Where(e => e.VolumeIndex >= 0).Select(e => new {
                objectId = objects[e.ObjectIndex].GetProperty("id").GetUInt64(),
                volumeId = objects[e.ObjectIndex].GetProperty("volumes")[e.VolumeIndex].GetProperty("id").GetUInt64(),
                transform = e.Transform
            }).ToArray();
            var payload = new Dictionary<string, object> { ["instances"] = instances, ["drop"] = ModelEditProtocol.DropName(drop) };
            if (volumes.Length > 0) payload["volumes"] = volumes;
            if (assemble) payload["assemble"] = true;   // the assembly matrices only
            var transforms = JsonSerializer.SerializeToElement(payload);
            if (!ModelCutProtocol.ValidProjectTransforms(transforms))
                return (null, null, new(ErrorCode.InvalidArgument, "Invalid or overlapping transform targets."));
            return ("project-transforms", new ProjectTransformsInput(SessionId, authority.AuthorityId, authority.NativeRevision,
                scene.Revision, checked(scene.Revision + 1), transforms), null);
        }, rebaseline: false, ct, reprojectGeometry: true, flush: flush);
}
