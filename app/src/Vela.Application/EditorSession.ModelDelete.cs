using System.Security.Cryptography;
using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

// Delete selected objects / instances / parts and "Delete All" of a plate. The selection is sent as it is (scene summary indices in model
// mode, entity ids in complete projects); the engine splits it into whole objects, instances and parts and applies the part rules (never
// the last solid part, the last part folded into the object). One undo step: model mode publishes the engine's edited model with the
// readback, complete projects use restore points.
public sealed partial class EditorSession
{
    internal const string DeletedSourceName = "delete.3mf";
    public const string NothingToDelete = "Nothing selected to delete.";

    public bool DeleteServed => EngineServes(Document.Snapshot().ProjectAuthority is null ? ModelDeleteProtocol.Command : ModelDeleteProtocol.ProjectCommand);

    /// <summary>Something is selected (the wipe tower is never part of this selection).</summary>
    public bool CanDeleteSelection => !Selection.IsEmpty && Document.Snapshot().Geometry is not null && DeleteServed;

    /// <summary>Deletes the selection. One undo step.</summary>
    public async Task<KernelResult> DeleteSelectionAsync(CancellationToken ct = default)
    {
        var selected = Selection;
        if (selected.IsEmpty) return new(ErrorCode.InvalidArgument, NothingToDelete);
        var targets = selected.Items.Select(x => (x.ObjectIndex, x.InstanceIndex, x.VolumeIndex)).Distinct().ToArray();
        var result = await DeleteAsync(targets, ct);
        if (result.IsSuccess) AfterDelete(selected);
        return result;
    }

    /// <summary>"Delete All" of plate <paramref name="plate"/>: every object whose first instance is on the plate, all its instances included.
    /// An empty plate changes nothing. One undo step.</summary>
    public async Task<KernelResult> DeletePlateObjectsAsync(int plate, CancellationToken ct = default)
    {
        var plates = Plates;
        if (plate < 0 || plate >= plates.Count) return new(ErrorCode.InvalidArgument, "Unknown plate.");
        var objects = plates[plate].Members.Where(m => m.InstanceIndex == 0).Select(m => m.ObjectIndex).Distinct().Order().ToArray();
        if (objects.Length == 0) return new(ErrorCode.Success);
        var result = await DeleteAsync(objects.Select(o => (o, -1, -1)).ToArray(), ct);
        if (result.IsSuccess) ClearSelection();
        return result;
    }

    // Deleting from the canvas leaves nothing selected; deleting parts from the object list selects their object (if still there).
    private void AfterDelete(SceneSelection deleted)
    {
        var objects = deleted.Items.Select(x => x.ObjectIndex).Distinct().ToArray();
        if (deleted.Mode == SelectionMode.Volume && objects.Length == 1 && deleted.Items[0].ObjectId is { } id
            && SceneSelection.ObjectIdOf(Document.Snapshot().Geometry?.Json, objects[0]) == id)
            SelectObjects(objects);
        else ClearSelection();
    }

    private async Task<KernelResult> DeleteAsync(IReadOnlyList<(int Object, int Instance, int Volume)> targets, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return new(ErrorCode.Cancelled);
        if (targets.Count is 0 or > ModelDeleteProtocol.MaximumTargets) return new(ErrorCode.InvalidArgument, NothingToDelete);
        if (Document.Snapshot().ProjectAuthority is null) return await DeleteModelAsync(targets, ct);
        return await ChangeWithRestorePointsAsync((scene, authority) =>
        {
            var objects = authority.Summary.GetProperty("objects");
            var list = new List<object>(targets.Count);
            foreach (var (o, i, v) in targets)
            {
                if (o < 0 || o >= objects.GetArrayLength()) return (null, null, new(ErrorCode.InvalidArgument, "Delete target outside model"));
                var obj = objects[o]; var instances = obj.GetProperty("instances"); var volumes = obj.GetProperty("volumes");
                if (i >= instances.GetArrayLength() || v >= volumes.GetArrayLength()) return (null, null, new(ErrorCode.InvalidArgument, "Delete target outside model"));
                list.Add(new { objectId = obj.GetProperty("id").GetUInt64(), instanceId = i < 0 ? 0UL : instances[i].GetProperty("id").GetUInt64(),
                    volumeId = v < 0 ? 0UL : volumes[v].GetProperty("id").GetUInt64() });
            }
            return (ModelDeleteProtocol.ProjectCommand, new ProjectDeleteInput(SessionId, authority.AuthorityId, authority.NativeRevision,
                scene.Revision, checked(scene.Revision + 1), JsonSerializer.SerializeToElement(list)), null);
        }, rebaseline: false, ct, reprojectGeometry: true);
    }

    // Model mode: native edits its live model and writes the owned assets; the readback is published with that file as one step.
    private async Task<KernelResult> DeleteModelAsync(IReadOnlyList<(int Object, int Instance, int Volume)> targets, CancellationToken ct)
    {
        TaskCompletionSource operation;
        lock (disposeGate)
        {
            if (disposal is not null || lifetime.IsCancellationRequested) return new(ErrorCode.WorkerExited);
            operation = new(TaskCreationOptions.RunContinuationsAsynchronously); ownedOperations.Add(operation);
        }
        var entered = false; var sent = false; var published = false; string? owned = null;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
            var tStage = System.Diagnostics.Stopwatch.GetTimestamp();
            await sceneGate.WaitAsync(linked.Token); entered = true;
            tStage = EditMark(tStage, "delete: scene gate wait");
            if (IsSlicing) return new(ErrorCode.Busy);
            var previous = Document.Snapshot();
            if (previous.ProjectAuthority is not null) return new(ErrorCode.Cancelled, "Scene changed before the delete.");
            if (previous.Geometry is null || previous.KernelInputPath is null) return new(ErrorCode.InvalidArgument, "No model loaded.");
            // A standalone SliceCore that cannot export paint would leave the Document's paint indexed against the old objects.
            if (PaintNeedsReference && previous.Paint is { IsEmpty: false }) return new(ErrorCode.Unsupported, PaintedTopologyUnsupported);
            var synced = await ResyncNativeModelAsync(linked.Token);
            if (!synced.IsSuccess) return synced;
            tStage = EditMark(tStage, "delete: resync native model");
            owned = assets.ReserveInput(DeletedSourceName);
            sent = true;
            var response = await worker.RequestNativeAsync(ModelDeleteProtocol.Command, new
            {
                targets = targets.Select(t => new { @object = t.Object, instance = t.Instance, volume = t.Volume }).ToArray(),
                ownedPath = owned
            }, Guid.NewGuid(), linked.Token);
            // Native is atomic: on an error reply the live model is unchanged and no file was written.
            if (response.ErrorCode != ErrorCode.Success) { sent = false; return new(response.ErrorCode, response.Message); }
            tStage = EditMark(tStage, "delete: engine model-delete (apply + write owned 3MF)");
            // Once native has committed, finish its readback even if the caller cancels.
            var summary = await worker.RequestAsync("scene", new { }, lifetime.Token);
            tStage = EditMark(tStage, "delete: engine scene summary");
            if (summary.ErrorCode != ErrorCode.Success || summary.Data is not { ValueKind: JsonValueKind.Object } scene)
                return new(summary.ErrorCode == ErrorCode.Success ? ErrorCode.ProtocolMismatch : summary.ErrorCode, summary.Message);
            var geometry = await ReadCutModelGeometryAsync(scene, previous.ConfigurationJson, lifetime.Token, previous.Geometry, moved: MovedObjects(previous.Geometry.Json, scene));
            tStage = EditMark(tStage, "delete: geometry (kept meshes)");
            // The parts that remain keep their paint: the Document's paint (native holds it, resynced above) follows their new indices, sharing
            // its chunks, so nothing is exported or decoded again. A part that cannot be matched exports the whole model as before.
            var remapped = PaintNeedsReference || !PaintSynced(previous) ? null : PaintAfterDelete(previous.Paint, previous.Geometry.Json, scene);
            var paint = PaintNeedsReference
                ? new KernelResult<PaintMap>(ErrorCode.Success, PaintMap.Empty)
                : remapped is not null ? new KernelResult<PaintMap>(ErrorCode.Success, remapped)
                : await ExportPaintAsync(-1, -1, lifetime.Token);
            if (!paint.IsSuccess || paint.Value is null) return new(paint.ErrorCode, paint.Message);
            tStage = EditMark(tStage, "delete: paint export");
            var effective = await ReadEffectivePaintAsync(lifetime.Token);
            tStage = EditMark(tStage, "delete: effective paint");
            var filaments = CutFilaments(null, scene, -1);
            string sha;
            sha = await OwnedSha256Async(response, owned, lifetime.Token);
            tStage = EditMark(tStage, "delete: SHA-256 of owned 3MF (" + (new FileInfo(owned).Length >> 20) + " MB)");
            assets.CompleteOutput(owned);
            var identity = new ProjectPipelineIdentity(SessionId, Guid.NewGuid(), previous.Revision, sha);
            if (!Document.TryPublish(previous.Revision, () =>
            {
                Document.EditModelGeometry(owned, geometry, identity, filaments, paint.Value.IsEmpty ? null : paint.Value, effective);
                nativeKernelInputPath = owned; nativeObjectFilaments = filaments;
                nativePaint = paint.Value.IsEmpty ? null : paint.Value; nativePaintCurrent = true;
                Volatile.Write(ref nativeModelDiverged, false); published = true;
            })) return new(ErrorCode.Cancelled, "Scene changed during the delete.");
            EditMark(tStage, "delete: publish");
            return new(ErrorCode.Success);
        }
        catch (ProjectInputException ex) { return new(ex.ErrorCode, ex.Message); }
        catch (OperationCanceledException) { return new(ct.IsCancellationRequested ? ErrorCode.Cancelled : ErrorCode.WorkerExited); }
        catch (ObjectDisposedException ex) { return new(ErrorCode.WorkerExited, ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, ex.Message); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        { return new(ErrorCode.ProtocolMismatch, ex.Message); }
        finally
        {
            if (!published)
            {
                if (sent) Volatile.Write(ref nativeModelDiverged, true);
                if (owned is not null) try { assets.Release(owned); } catch (IOException) { }
            }
            if (entered) sceneGate.Release();
            lock (disposeGate) ownedOperations.Remove(operation);
            operation.TrySetResult();
        }
    }

    /// <summary>The paint of the parts left after a delete under their new indices: each part is matched by object id, part id and mesh
    /// key (same mesh content); null when one cannot be matched or a summary lacks the ids.</summary>
    internal static PaintMap? PaintAfterDelete(PaintMap? before, JsonElement beforeScene, JsonElement afterScene)
    {
        static (ulong Object, ulong Volume)? Ids(JsonElement obj, JsonElement volume) =>
            obj.TryGetProperty("object_id", out var o) && o.TryGetUInt64(out var objectId) && volume.TryGetProperty("volume_id", out var v) && v.TryGetUInt64(out var volumeId)
                ? (objectId, volumeId) : null;
        var old = new Dictionary<(ulong, ulong), (int Object, int Volume, string? Mesh)>();
        var objects = beforeScene.GetProperty("objects");
        for (var o = 0; o < objects.GetArrayLength(); o++)
        {
            var volumes = objects[o].GetProperty("volumes");
            for (var v = 0; v < volumes.GetArrayLength(); v++)
            {
                if (Ids(objects[o], volumes[v]) is not { } ids || !old.TryAdd(ids, (o, v, MeshKeyOf(volumes[v])))) return null;
            }
        }
        var moved = new Dictionary<(int, int), (int, int)>();
        objects = afterScene.GetProperty("objects");
        for (var o = 0; o < objects.GetArrayLength(); o++)
        {
            var volumes = objects[o].GetProperty("volumes");
            for (var v = 0; v < volumes.GetArrayLength(); v++)
            {
                if (Ids(objects[o], volumes[v]) is not { } ids || !old.TryGetValue(ids, out var was) || was.Mesh is null || was.Mesh != MeshKeyOf(volumes[v])) return null;
                moved[(was.Object, was.Volume)] = (o, v);
            }
        }
        return (before ?? PaintMap.Empty).Remap((o, v) => moved.TryGetValue((o, v), out var now) ? now : null);
    }

    /// <summary>New object index → its index before the delete, matched by native object id (objects keep their ids).</summary>
    internal static IReadOnlyDictionary<int, int> MovedObjects(JsonElement before, JsonElement after)
    {
        var old = new Dictionary<ulong, int>();
        var count = before.GetProperty("objects").GetArrayLength();
        for (var o = 0; o < count; o++) if (SceneSelection.ObjectIdOf(before, o) is { } id) old.TryAdd(id, o);
        var moved = new Dictionary<int, int>();
        var now = after.GetProperty("objects").GetArrayLength();
        for (var o = 0; o < now; o++) if (SceneSelection.ObjectIdOf(after, o) is { } id && old.TryGetValue(id, out var was)) moved[o] = was;
        return moved;
    }
}
