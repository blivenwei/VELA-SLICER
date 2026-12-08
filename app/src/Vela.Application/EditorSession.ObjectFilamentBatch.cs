using System.Globalization;
using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

// "Set Filament for selected items" as ONE command: every assignment is sent, then the Document takes them as one undoable step. A
// failure or cancel part-way leaves nothing changed: assignments already applied natively are taken back (model: native is resynchronised
// from the unchanged Document; complete project: the inverse settings are sent and the Document rebinds to the restored native revision).
public sealed partial class EditorSession
{
    internal const string ObjectFilamentsRollbackFailed = "Setting the filament of the selected items failed and could not be undone; editing has stopped for engine recovery.";

    /// <summary>Assigns filaments to several objects (VolumeIndex -1) or parts at once: one undo step, all or nothing. Filament is 1-based; 0
    /// on a part means "follows the object". Assignments run in the given order (an object setting clears its parts' own values).</summary>
    public async Task<KernelResult> SetObjectFilamentsAsync(IReadOnlyList<ObjectFilamentAssignment> assignments, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(assignments);
        if (ct.IsCancellationRequested) return new(ErrorCode.Cancelled);
        if (assignments.Count == 0) return new(ErrorCode.Success);
        TaskCompletionSource operation;
        lock (disposeGate)
        {
            if (disposal is not null || lifetime.IsCancellationRequested) return new(ErrorCode.WorkerExited);
            operation = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ownedOperations.Add(operation);
        }
        var entered = false;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
            await sceneGate.WaitAsync(linked.Token); entered = true;
            if (IsSlicing) return new(ErrorCode.Busy);
            var previous = Document.Snapshot();
            if (previous.ProjectAuthority is { } authority) return await SetProjectObjectFilamentsAsync(previous, authority, assignments, linked.Token);
            if (previous.KernelInputPath is null || previous.Geometry is null) return new(ErrorCode.InvalidArgument, "No model loaded.");
            var objects = previous.Geometry.Json.GetProperty("objects");
            foreach (var a in assignments)
                if (CheckAssignment(objects, a) is { } invalid) return invalid;
            // The assignments that change the Document's map, each seeing the ones before it.
            var map = previous.ObjectFilaments ?? ObjectFilamentMap.Empty;
            var next = map;
            var changes = new List<ObjectFilamentAssignment>();
            foreach (var a in assignments)
            {
                if (next.Get(a.ObjectIndex, a.VolumeIndex) == a.Filament) continue;
                next = next.With(a.ObjectIndex, a.VolumeIndex, a.Filament);
                changes.Add(a);
            }
            if (changes.Count == 0) return new(ErrorCode.Success);
            var resynced = await ResyncNativeModelAsync(linked.Token);
            if (!resynced.IsSuccess) return resynced;
            JsonElement summary = default;
            var applied = false;
            KernelResult? failure = null;
            try
            {
                foreach (var a in changes)
                {
                    if (linked.Token.IsCancellationRequested) { failure = new(ct.IsCancellationRequested ? ErrorCode.Cancelled : ErrorCode.WorkerExited); break; }
                    var response = await worker.RequestAsync("object-config", new { objectIndex = a.ObjectIndex, volumeIndex = a.VolumeIndex,
                        config = new Dictionary<string, string> { ["extruder"] = a.Filament.ToString(CultureInfo.InvariantCulture) } }, linked.Token);
                    // Native rejects atomically: the live model is unchanged by an error reply.
                    if (response.ErrorCode != ErrorCode.Success) { failure = new(response.ErrorCode, response.Message); break; }
                    applied = true;
                    if (response.Data is not { ValueKind: JsonValueKind.Object } data) { failure = new(ErrorCode.ProtocolMismatch, "Missing native scene summary."); break; }
                    summary = data;
                }
            }
            catch (OperationCanceledException) { applied = true; failure = new(ct.IsCancellationRequested ? ErrorCode.Cancelled : ErrorCode.WorkerExited); }
            if (failure is null)
            {
                SceneGeometry geometry;
                try { geometry = RecolorGeometry(previous.Geometry, summary, previous.ConfigurationJson); }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or InvalidDataException)
                { applied = true; failure = new(ErrorCode.ProtocolMismatch, ex.Message); geometry = previous.Geometry; }
                if (failure is null)
                {
                    if (Document.TryPublish(previous.Revision, () => Document.SetObjectFilaments(next, geometry)))
                    { nativeObjectFilaments = next; return new(ErrorCode.Success); }
                    failure = new(ErrorCode.Cancelled, "Scene changed while assigning the filaments.");
                }
            }
            if (!applied) return failure;
            // Roll back: the native model follows the (unchanged) Document again.
            Volatile.Write(ref nativeModelDiverged, true);
            if (lifetime.IsCancellationRequested) return failure;
            var restored = await ResyncNativeModelAsync(lifetime.Token);
            return restored.IsSuccess ? failure : new(failure.ErrorCode, failure.Message + " (" + restored.Message + ")");
        }
        catch (OperationCanceledException) { return new(ct.IsCancellationRequested ? ErrorCode.Cancelled : ErrorCode.WorkerExited); }
        catch (ObjectDisposedException) { return new(ErrorCode.WorkerExited); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or InvalidDataException)
        { Volatile.Write(ref nativeModelDiverged, true); return new(ErrorCode.ProtocolMismatch, ex.Message); }
        finally
        {
            if (entered) sceneGate.Release();
            lock (disposeGate) ownedOperations.Remove(operation);
            operation.TrySetResult();
        }
    }

    private static KernelResult? CheckAssignment(JsonElement objects, ObjectFilamentAssignment a)
    {
        if (a.ObjectIndex < 0 || a.ObjectIndex >= objects.GetArrayLength()) return new(ErrorCode.InvalidArgument, "Object index outside the scene.");
        if (a.VolumeIndex < -1 || a.VolumeIndex >= objects[a.ObjectIndex].GetProperty("volumes").GetArrayLength())
            return new(ErrorCode.InvalidArgument, "Part index outside the object.");
        if (a.Filament < (a.VolumeIndex < 0 ? 1 : 0)) return new(ErrorCode.InvalidArgument, "Filament must be 1 or more (0 = follow the object, parts only).");
        return null;
    }

    /// <summary>Complete project: one project-object-config per changed item, then one Document step. A failure part-way sends the inverse
    /// settings and rebinds the unchanged Document to that native revision; if even that fails, editing stops for engine recovery.</summary>
    private async Task<KernelResult> SetProjectObjectFilamentsAsync(SceneSnapshot previous, ProjectReadAuthority authority,
        IReadOnlyList<ObjectFilamentAssignment> assignments, CancellationToken ct)
    {
        if (previous.Revision != authority.PublishedSceneRevision || previous.InputIdentity != authority.Identity)
            return new(ErrorCode.Cancelled, "Scene changed before the filament assignment.");
        var listed = authority.Summary.GetProperty("objects");
        foreach (var a in assignments)
            if (CheckAssignment(listed, a) is { } invalid) return invalid;
        var native = authority;
        var scene = previous.Revision;
        KernelResult? failure = null;
        try
        {
            foreach (var a in assignments)
            {
                if (ct.IsCancellationRequested) { failure = new(ErrorCode.Cancelled); break; }
                var obj = native.Summary.GetProperty("objects")[a.ObjectIndex];
                var volumes = obj.GetProperty("volumes");
                var current = a.VolumeIndex < 0 ? ObjectExtruder(obj) : OwnExtruder(volumes[a.VolumeIndex]);
                if (current == a.Filament) continue;
                var edit = new ProjectExtruderEdit(obj.GetProperty("id").GetUInt64(),
                    a.VolumeIndex < 0 ? -1 : checked((long)volumes[a.VolumeIndex].GetProperty("id").GetUInt64()), a.Filament);
                var step = await RequestProjectObjectConfigAsync(native, scene, edit);
                if (!step.IsSuccess || step.Value is null) { failure = new(step.ErrorCode, step.Message); break; }
                native = step.Value; scene = native.PublishedSceneRevision;
            }
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or FormatException or InvalidOperationException or OverflowException)
        { failure = new(ErrorCode.ProtocolMismatch, ex.Message); }
        if (ReferenceEquals(native, authority)) return failure ?? new(ErrorCode.Success);
        if (failure is null)
        {
            var moved = native;
            if (Document.TryPublish(previous.Revision, () =>
            {
                if (Document.Snapshot().ContentKey != previous.ContentKey) throw new OperationCanceledException("Scene identity changed before publication.");
                Document.AdoptProjectState(moved, ProjectGeometry(moved, previous.Geometry));
            })) return new(ErrorCode.Success);
            failure = new(ErrorCode.Cancelled, "Scene changed while assigning the filaments.");
            if (Document.Revision != previous.Revision) return failure;   // another edit bound the Document already
        }
        // Roll back: native takes the Document's filaments again, then the Document binds to that native revision.
        try
        {
            foreach (var edit in ProjectExtruderDiff(native.Summary, authority.Summary))
            {
                var step = await RequestProjectObjectConfigAsync(native, scene, edit);
                if (!step.IsSuccess || step.Value is null) return BlockProjectGeometryRecovery(step.ErrorCode, ObjectFilamentsRollbackFailed + " " + step.Message);
                native = step.Value; scene = native.PublishedSceneRevision;
            }
            var restored = native;
            if (!Document.TryPublish(previous.Revision, () => Document.RebindRolledBackProject(restored)))
                return BlockProjectGeometryRecovery(ErrorCode.Cancelled, ObjectFilamentsRollbackFailed);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or FormatException or InvalidOperationException or OverflowException)
        { return BlockProjectGeometryRecovery(ErrorCode.ProtocolMismatch, ObjectFilamentsRollbackFailed + " " + ex.Message); }
        return failure;
    }
}
