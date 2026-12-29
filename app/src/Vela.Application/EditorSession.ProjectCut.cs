using System.Text.Json;
using Vela.Contracts;

namespace Vela.Application;

public sealed partial class EditorSession
{
    private bool projectGeometryRecoveryBlocked;
    private async Task<KernelResult> CutProjectAsync(Dictionary<string, object> cutFields, CancellationToken ct)
    {
        var oldCount = Document.Snapshot().ProjectAuthority?.Summary.GetProperty("objects").GetArrayLength() ?? 0;
        var result = await ChangeWithRestorePointsAsync((scene, authority) =>
        {
            var target = CutTarget(scene, Selection);
            if (target is not { } selected) return (null, null, new(ErrorCode.InvalidArgument, CutSingleInstanceOnly));
            if (IsPlateObjectLocked(scene, selected.Object)) return (null, null, new(ErrorCode.InvalidArgument, PlateObjectsLocked));
            var obj = authority.Summary.GetProperty("objects")[selected.Object];
            var instance = obj.GetProperty("instances")[selected.Instance];
            var cut = JsonSerializer.SerializeToElement(cutFields);
            return ("project-cut", new ProjectCutInput(SessionId, authority.AuthorityId, authority.NativeRevision,
                scene.Revision, checked(scene.Revision + 1), obj.GetProperty("id").GetUInt64(), instance.GetProperty("id").GetUInt64(), cut), null);
        }, rebaseline: false, ct, reprojectGeometry: true);
        if (result.IsSuccess && Document.Snapshot().Geometry is { } geometry)
        {
            var count = geometry.Json.GetProperty("objects").GetArrayLength();
            SelectObjects(Enumerable.Range(Math.Max(0, oldCount - 1), Math.Max(0, count - oldCount + 1)));
        }
        return result;
    }

    private Task<KernelResult> MirrorProjectAsync(int axis, CancellationToken ct) =>
        ChangeWithRestorePointsAsync((scene, authority) =>
        {
            var selected = Selection;
            if (scene.Geometry is null || selected.Mode != SelectionMode.Instance || selected.IsEmpty)
                return (null, null, new(ErrorCode.InvalidArgument, "Please select at least one object."));
            var targets = ModelTransforms.SelectedInstances(scene.Geometry.Json, selected);
            if (targets.Count != 1) return (null, null, new(ErrorCode.Unsupported, "Mirroring a complete project requires one complete instance."));
            if (IsPlateObjectLocked(scene, targets[0].Object, targets[0].Instance))
                return (null, null, new(ErrorCode.InvalidArgument, PlateObjectsLocked));
            var pose = SelectionPose.Of(scene.Geometry.Json, scene.Geometry.Meshes, selected);
            if (pose is null) return (null, null, new(ErrorCode.InvalidArgument, "Please select at least one object."));
            var edits = ModelTransforms.Scale(scene.Geometry.Json, selected, pose.Center, axis == 0 ? -1 : 1, axis == 1 ? -1 : 1, axis == 2 ? -1 : 1);
            var instances = edits.Select(edit =>
            {
                var obj = authority.Summary.GetProperty("objects")[edit.ObjectIndex];
                return new ProjectInstanceTransform(obj.GetProperty("id").GetUInt64(),
                    obj.GetProperty("instances")[edit.InstanceIndex].GetProperty("id").GetUInt64(), edit.Transform);
            }).ToArray();
            var transforms = JsonSerializer.SerializeToElement(new { instances = instances.Select(x => new { objectId = x.ObjectId, instanceId = x.InstanceId, transform = x.Transform }), drop = "rotate" });
            return ("project-transforms", new ProjectTransformsInput(SessionId, authority.AuthorityId, authority.NativeRevision,
                scene.Revision, checked(scene.Revision + 1), transforms), null);
        }, rebaseline: false, ct, reprojectGeometry: true);

    /// <param name="paint">The whole paint of the project when the edit published one the application already has: it is not read back.</param>
    private async Task<PreparedReadAuthority> ReprojectGeometryAuthorityAsync(ProjectReadAuthority next, SceneSnapshot previous, CancellationToken ct, PaintMap? paint = null)
    {
        try
        {
            if (await PartialReadAuthorityAsync(next, previous, ct, paint) is { } partial)
                return partial with { Authority = next.WithReprojectedGeometry(partial.Authority) };
        }
        catch (Exception ex) when (ex is ProjectInputException or JsonException or InvalidOperationException or KeyNotFoundException or IOException or InvalidDataException)
        { Diagnostics.AppLog.Warning("project-edit", "partial read-back failed, reading the whole project: " + ex.Message); }
        LastProjectReadDelta = ProjectReadDelta.Everything;
        var fresh = await PrepareReadAuthorityAsync(new ProjectWorkerOpened(next.AuthorityId, next.Identity, next.PublishedSceneRevision,
            next.NativeRevision, next.Summary), next.ArchiveEntries, next.EngineIdentity, ct);
        return fresh with { Authority = next.WithReprojectedGeometry(fresh.Authority) };
    }

    private async Task<KernelResult> RollBackUnpublishedGeometryAsync(SceneSnapshot previous, ProjectReadAuthority changed, Exception failure)
    {
        KernelResult<ProjectReadAuthority> restored;
        try { restored = await RequestProjectRestoreAsync(changed, changed.PublishedSceneRevision, Document.CurrentRestorePoint(previous.Revision)); }
        catch (Exception ex) when (ex is ProjectInputException or JsonException or IOException or InvalidOperationException or KeyNotFoundException or OperationCanceledException)
        { restored = new(ErrorCode.ProtocolMismatch, null, ex.Message); }
        if (!restored.IsSuccess || restored.Value is null)
        {
            var message = "Geometry readback and rollback failed. Editing has stopped; the project requires engine recovery: " + restored.Message;
            return BlockProjectGeometryRecovery(restored.ErrorCode, message);
        }
        // Rebind() deliberately kept the old geometry caches until the full readback succeeded; these match the restored model.
        try
        {
            if (!Document.TryPublish(previous.Revision, () => Document.RebindRolledBackProject(restored.Value)))
                return BlockProjectGeometryRecovery(ErrorCode.Cancelled, "Native rollback could not bind the changed scene; editing has stopped for engine recovery.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonException or ArgumentException or OverflowException)
        { return BlockProjectGeometryRecovery(ErrorCode.ProtocolMismatch, "Native rollback binding failed; editing has stopped for engine recovery: " + ex.Message); }
        return new(failure is ProjectInputException input ? input.ErrorCode : ErrorCode.ProtocolMismatch,
            "Geometry edit was rolled back because its readback failed: " + failure.Message);
    }

    private KernelResult BlockProjectGeometryRecovery(ErrorCode code, string message)
    {
        projectGeometryRecoveryBlocked = true;
        // Use the existing engine-recovery path; do not kill/restart the process or release its snapshots here.
        var client = Volatile.Read(ref worker);
        lock (recoveryGate)
        {
            unresponsiveProcess = client.ProcessGeneration;
            unresponsiveReason = WorkerUnresponsiveReason.ConnectionLost;
            restoreFailed = true;
        }
        client.Abandon(message); // stale authority revisions cannot be used afterwards
        Publish(new(WorkerRecoveryStage.Unresponsive, recovery.ConsecutiveRestarts,
            Vela.F11.Worker.WorkerRecoverySupervisor.MaximumConsecutiveRestarts, false, true,
            code, message, WorkerUnresponsiveReason.ConnectionLost));
        return new(code, message);
    }

    // Config edits can replay by diff; geometry edits require a native restore point.
    private static string ProjectGeometryHistoryKey(ProjectReadAuthority authority)
    {
        static IEnumerable<JsonElement> Rows(JsonElement item, string key) => item.TryGetProperty(key, out var rows) && rows.ValueKind == JsonValueKind.Array ? rows.EnumerateArray() : [];
        static string? Field(JsonElement item, string key) => item.TryGetProperty(key, out var value) ? value.GetRawText() : null;
        return JsonSerializer.Serialize(new { plates = Rows(authority.Summary, "plates").Select(p => new {
            id = Field(p, "id"), fileIndex = Field(p, "fileIndex"), members = Field(p, "members") }),
            objects = Rows(authority.Summary, "objects").Select(obj => new
        {
            id = Field(obj, "id"),
            layerHeightProfile = Field(obj, "layerHeightProfile"),
            // The cut relation, the meshes and the unit flags are geometry too; without them undo would move the document but leave
            // the engine as it is.
            cut = Field(obj, "cut"),
            instances = Rows(obj, "instances").Select(i => new { id = Field(i, "id"), transform = Field(i, "transform") }),
            volumes = Rows(obj, "volumes").Select(v => new { id = Field(v, "id"), transform = Field(v, "transform"), annotationKey = Field(v, "annotationKey"),
                meshKey = Field(v, "meshKey"), sourceInInches = Field(v, "sourceInInches"), sourceInMeters = Field(v, "sourceInMeters") })
        }) });
    }
}
