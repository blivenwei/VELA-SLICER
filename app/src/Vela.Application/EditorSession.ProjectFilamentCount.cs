using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Contracts;
namespace Vela.Application;

// Complete-project changes that touch many places at once use native snapshots for undo/redo instead of replaying an inverse.
public sealed partial class EditorSession
{
    internal const string ProjectCountNotUndoable = "This change cannot be undone: the project snapshot does not fit the memory budget.";
    private const int MaximumProjectRestorePoints = 8;
    private readonly Queue<ProjectHistorySnapshot> projectRestorePoints = new();
    /// <summary>A restore point no eviction may release (the state before a running clone); Guid.Empty: none.</summary>
    private Guid protectedRestorePoint;

    private bool TryDequeueEvictable(out ProjectHistorySnapshot point)
    {
        var all = projectRestorePoints.ToArray();
        var index = Array.FindIndex(all, x => protectedRestorePoint == Guid.Empty || x.Binding.SnapshotId != protectedRestorePoint);
        if (index < 0) { point = null!; return false; }
        point = all[index];
        projectRestorePoints.Clear();
        for (var i = 0; i < all.Length; i++) if (i != index) projectRestorePoints.Enqueue(all[i]);
        return true;
    }

    /// <summary>The current complete-project state gets a restore point (the one it has, else a new capture); its id, or the failure.</summary>
    private async Task<KernelResult<Guid>> EnsureProjectRestorePointAsync(CancellationToken ct)
    {
        var start = Document.Snapshot();
        if (start.ProjectAuthority is null) return new(ErrorCode.InvalidArgument, Guid.Empty, "No complete project is loaded.");
        var existing = Document.CurrentRestorePoint(start.Revision);
        if (existing != Guid.Empty && projectRestorePoints.Any(x => x.Binding.SnapshotId == existing)) return new(ErrorCode.Success, existing);
        var before = await CaptureRestorePointAsync(start.Revision, ct);
        if (!before.IsSuccess || before.Value is null)
            return new(before.ErrorCode, Guid.Empty, before.ErrorCode == ErrorCode.Unsupported ? ProjectCountNotUndoable : before.Message);
        if (!Document.AttachRestorePoint(start.Revision, before.Value.Binding.SnapshotId))
        {
            await ReleaseProjectSnapshotAsync(before.Value);
            return new(ErrorCode.Cancelled, Guid.Empty, "Scene changed before the project change.");
        }
        projectRestorePoints.Enqueue(before.Value);
        return new(ErrorCode.Success, before.Value.Binding.SnapshotId);
    }

    public Task<KernelResult> AddProjectFilamentAsync(string? colour = null, string? preset = null, CancellationToken ct = default) =>
        ChangeWithRestorePointsAsync((scene, authority) =>
            ("project-filament-count", new ProjectFilamentCountInput(SessionId, authority.AuthorityId, authority.NativeRevision, scene.Revision,
                checked(scene.Revision + 1), "add", colour, preset), null), rebaseline: true, ct);

    /// <summary>Removes slot <paramref name="slot"/> (0-based); its users move to <paramref name="replaceWith"/> or, with -1,
    /// objects to filament 1 and parts to "follow the object".</summary>
    public Task<KernelResult> RemoveProjectFilamentAsync(int slot, int replaceWith = -1, CancellationToken ct = default) =>
        ChangeWithRestorePointsAsync((scene, authority) =>
        {
            var count = SlotPresets(authority).Count;
            if (slot < 0 || slot >= count || replaceWith >= count || replaceWith == slot) return (null, null, new(ErrorCode.InvalidArgument, "Filament slot outside the project."));
            return ("project-filament-count", new ProjectFilamentCountInput(SessionId, authority.AuthorityId, authority.NativeRevision, scene.Revision,
                checked(scene.Revision + 1), "remove", Slot: slot, ReplaceWith: replaceWith), null);
        }, rebaseline: true, ct);

    /// <summary>What switching the project's printer to <paramref name="printer"/> would change; nothing changes.</summary>
    public async Task<KernelResult<JsonElement>> PreviewProjectPrinterAsync(string printer, CancellationToken ct = default)
    {
        var scene = Document.Snapshot();
        if (scene.ProjectAuthority is not { } authority) return new(ErrorCode.InvalidArgument, default, "No complete project is loaded.");
        if (string.IsNullOrWhiteSpace(printer)) return new(ErrorCode.InvalidArgument, default, "A printer name is required.");
        try
        {
            var response = await worker.RequestAsync("project-printer-preview", new ProjectPrinterPreviewInput(SessionId, authority.AuthorityId, authority.NativeRevision, printer), ct);
            if (response.ErrorCode != ErrorCode.Success) return new(response.ErrorCode, default, response.Message);
            return response.Data is { ValueKind: JsonValueKind.Object } data ? new(ErrorCode.Success, data.Clone()) : new(ErrorCode.ProtocolMismatch, default, "Printer preview omitted its result.");
        }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, default); }
        catch (ObjectDisposedException) { return new(ErrorCode.WorkerExited, default); }
    }

    public Task<KernelResult> SetProjectPrinterAsync(string printer, bool transfer, CancellationToken ct = default) =>
        ChangeWithRestorePointsAsync((scene, authority) => string.IsNullOrWhiteSpace(printer)
            ? (null, null, new(ErrorCode.InvalidArgument, "A printer name is required."))
            : ("project-printer-set", new ProjectPrinterInput(SessionId, authority.AuthorityId, authority.NativeRevision, scene.Revision,
                checked(scene.Revision + 1), printer, transfer), null), rebaseline: true, ct);

    /// <summary>History needs the target's native snapshot when the step changes what native derives itself and the layer replay
    /// cannot restore: the slot count, the printer or a slot preset (its flush volumes are recalculated outside the layer).</summary>
    internal static bool NeedsRestorePoint(ProjectReadAuthority from, ProjectReadAuthority to) =>
        !SlotPresets(from).SequenceEqual(SlotPresets(to)) || ActiveValue(from, "printer_settings_id") != ActiveValue(to, "printer_settings_id")
        || ActiveValue(from, "print_settings_id") != ActiveValue(to, "print_settings_id")
        || PlateHistoryConfiguration(from) != PlateHistoryConfiguration(to)
        || ProcessOverrideHistoryKey(from) != ProcessOverrideHistoryKey(to)
        || ProjectGeometryHistoryKey(from) != ProjectGeometryHistoryKey(to)
        || MixedFilamentHistoryKey(from) != MixedFilamentHistoryKey(to);

    private static string ActiveValue(ProjectReadAuthority authority, string key)
    {
        using var config = JsonDocument.Parse(authority.Plates.Single(x => x.EntityId == authority.ActivePlateId).ConfigurationJson);
        return config.RootElement.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim('"') : "";
    }

    private delegate (string? Command, object? Request, KernelResult? Error) ProjectChange(SceneSnapshot scene, ProjectReadAuthority authority);

    // A capture the snapshot budget refuses frees the oldest restore points first (their history steps then report that they can
    // no longer be undone); only an empty queue gives up.
    private async Task<KernelResult<ProjectHistorySnapshot>> CaptureRestorePointAsync(long expectedSceneRevision, CancellationToken ct)
    {
        while (true)
        {
            var captured = await CaptureProjectSnapshotAsync(expectedSceneRevision, ct);
            if (captured.ErrorCode != ErrorCode.Unsupported || !TryDequeueEvictable(out var oldest)) return captured;
            await ReleaseProjectSnapshotAsync(oldest);
        }
    }

    private async Task<KernelResult> ChangeWithRestorePointsAsync(ProjectChange change, bool rebaseline, CancellationToken ct, bool reprojectGeometry = false,
        Guid? requestId = null, Action<WorkerResponse, ProjectReadAuthority>? onPublished = null, Func<CancellationToken, Task>? afterPublishedAsync = null,
        TransformFlushBinding? flush = null, Action<WorkerResponse>? onReply = null)
    {
        if (!worker.IsClosed && !IsWorkerUnresponsive) projectGeometryRecoveryBlocked = false;
        var start = Document.Snapshot();
        if (start.ProjectAuthority is not { } startAuthority) return new(ErrorCode.InvalidArgument, "No complete project is loaded.");
        // A request that changes nothing or is invalid answers before a snapshot is taken (failed attempts must not evict valid history).
        var (_, _, early) = change(start, startAuthority);
        if (early is not null) return early;
        // Restore point of the state before the change: the one it already has, else a new capture; a refused capture leaves no undo.
        var existing = Document.CurrentRestorePoint(start.Revision);
        var undoable = existing != Guid.Empty && projectRestorePoints.Any(x => x.Binding.SnapshotId == existing);
        ProjectHistorySnapshot? fresh = null;
        if (!undoable)
        {
            var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            var before = await CaptureRestorePointAsync(start.Revision, ct);
            EditStage("restore point before", t0);
            if (!before.IsSuccess && before.ErrorCode != ErrorCode.Unsupported) return new(before.ErrorCode, before.Message);
            undoable = before.IsSuccess && Document.AttachRestorePoint(start.Revision, before.Value!.Binding.SnapshotId);
            if (before.IsSuccess && !undoable) { await ReleaseProjectSnapshotAsync(before.Value); return new(ErrorCode.Cancelled, "Scene changed before the project change."); }
            if (undoable) { fresh = before.Value!; projectRestorePoints.Enqueue(fresh); }
        }
        if (reprojectGeometry && !undoable)
            return new(ErrorCode.Unsupported, "Geometry editing requires a native restore point; the snapshot budget is exhausted.");
        var tApply = System.Diagnostics.Stopwatch.GetTimestamp();
        var changed = await ApplyProjectChangeAsync(start.Revision, change, undoable, rebaseline, ct, reprojectGeometry, requestId, onPublished, afterPublishedAsync, flush, onReply);
        EditStage("apply (total)", tApply);
        if (!changed.IsSuccess && fresh is not null && !projectGeometryRecoveryBlocked)
        {
            var kept = projectRestorePoints.Where(x => !ReferenceEquals(x, fresh)).ToArray();
            projectRestorePoints.Clear();
            foreach (var point in kept) projectRestorePoints.Enqueue(point);
            Document.AttachRestorePoint(reprojectGeometry && Document.Snapshot().ContentKey == start.ContentKey ? Document.Revision : start.Revision, Guid.Empty);
            await ReleaseProjectSnapshotAsync(fresh);
        }
        if (changed.IsSuccess)
        {
            // Restore point of the state after the change, for redo; without it redo reports Unsupported.
            var tAfter = System.Diagnostics.Stopwatch.GetTimestamp();
            var after = await CaptureRestorePointAsync(checked(start.Revision + 1), CancellationToken.None);
            EditStage("restore point after", tAfter);
            if (after.IsSuccess && Document.AttachRestorePoint(start.Revision + 1, after.Value!.Binding.SnapshotId)) projectRestorePoints.Enqueue(after.Value);
            else if (after.IsSuccess) await ReleaseProjectSnapshotAsync(after.Value);
        }
        while (!projectGeometryRecoveryBlocked && projectRestorePoints.Count > MaximumProjectRestorePoints && TryDequeueEvictable(out var evicted))
            await ReleaseProjectSnapshotAsync(evicted);
        return changed.IsSuccess && !undoable ? new(ErrorCode.Success, ProjectCountNotUndoable) : changed;
    }

    /// <summary>The active plate's configuration without the keys the global layer overrides: their value under the layer is unknown
    /// after a preset or printer change, so an edit of them always sets the override.</summary>
    internal static string ProjectBaseline(ProjectReadAuthority authority)
    {
        var config = JsonNode.Parse(authority.Plates.Single(x => x.EntityId == authority.ActivePlateId).ConfigurationJson)!.AsObject();
        if (JsonNode.Parse(authority.GlobalOverridesJson) is JsonObject layer)
            foreach (var (key, _) in layer) config.Remove(key);
        return config.ToJsonString();
    }

    private async Task<KernelResult> ApplyProjectChangeAsync(long expectedRevision, ProjectChange change, bool undoable, bool rebaseline, CancellationToken ct, bool reprojectGeometry = false,
        Guid? requestId = null, Action<WorkerResponse, ProjectReadAuthority>? onPublished = null, Func<CancellationToken, Task>? afterPublishedAsync = null,
        TransformFlushBinding? flush = null, Action<WorkerResponse>? onReply = null)
    {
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
            var tGate = System.Diagnostics.Stopwatch.GetTimestamp();
            await sceneGate.WaitAsync(linked.Token); entered = true;
            EditStage("scene gate wait", tGate);
            if (IsSlicing) return new(ErrorCode.Busy);
            var previous = Document.Snapshot();
            if (previous.Revision != expectedRevision || previous.ProjectAuthority is not { } authority
                || previous.Revision != authority.PublishedSceneRevision || previous.InputIdentity != authority.Identity)
                return new(ErrorCode.Cancelled, "Scene changed before the project change.");
            var (command, request, error) = change(previous, authority);
            if (error is not null) return error;
            var workflow = ProjectWorkflowProtocol.IsCommand(command!);
            var tCommand = System.Diagnostics.Stopwatch.GetTimestamp();
            // Accepted, cancellable commands: the caller's cancellation becomes cancel {jobId}.
            var response = command == OrientToolsProtocol.ProjectCommand || workflow || command == ModelCutProtocol.ProjectTransformCommand || command == DecalProtocol.ProjectEdit
                || command == VolumeEditProtocol.ProjectCommand || command == LayerRangesProtocol.ProjectCommand || command == AssemblyModelProtocol.ProjectCommand
                ? await worker.RequestNativeAsync(command!, request!, requestId ?? Guid.NewGuid(), linked.Token)
                : await worker.RequestAsync(command!, request!, lifetime.Token);
            EditStage("engine " + command, tCommand);
            onReply?.Invoke(response);
            KernelResult<ProjectReadAuthority> rebound;
            try { rebound = await ProjectEditReplyAsync(command!, response, authority, allowTopologyChange: workflow); }
            catch (Exception ex) when (reprojectGeometry && ex is (JsonException or InvalidOperationException or ArgumentException or KeyNotFoundException or OverflowException))
            { return BlockProjectGeometryRecovery(ErrorCode.ProtocolMismatch, "Committed project geometry could not be bound; engine recovery is required: " + ex.Message); }
            EditStage("bind reply", tCommand);
            if (!rebound.IsSuccess)
            {
                if (reprojectGeometry && response.Data is { ValueKind: JsonValueKind.Object } failed
                    && failed.TryGetProperty("readbackFailed", out var flag) && flag.ValueKind == JsonValueKind.True)
                    return BlockProjectGeometryRecovery(rebound.ErrorCode, "Committed project geometry could not be read back; engine recovery is required: " + rebound.Message);
                return new(rebound.ErrorCode, rebound.Message);
            }
            var next = rebound.Value!;
            PreparedReadAuthority? prepared = null;
            if (reprojectGeometry)
            {
                try
                {
                    if (workflow && (response.Data is not { ValueKind: JsonValueKind.Object } data
                        || !data.TryGetProperty("workflowReport", out var report) || !ProjectWorkflowProtocol.ValidReport(report, command!, next.NativeRevision)))
                        throw new InvalidDataException("The committed project workflow report is missing or stale.");
                    if (command == ProjectWorkflowProtocol.ArrangeCommand
                        && ReadArrangeOutcome(response.Data!.Value.GetProperty("workflowReport")).NotPlaced is > 0 and var notPlaced)
                        throw new ProjectArrangeIncompleteException(notPlaced);
                    var tRead = System.Diagnostics.Stopwatch.GetTimestamp();
                    prepared = await ReprojectGeometryAuthorityAsync(next, previous, lifetime.Token);
                    EditStage("read-back (total)", tRead);
                }
                catch (Exception ex) when (ex is ProjectInputException or JsonException or InvalidDataException or IOException
                    or UnauthorizedAccessException or InvalidOperationException or KeyNotFoundException)
                { return await RollBackUnpublishedGeometryAsync(previous, next, ex); }
            }
            if (prepared is not null) next = prepared.Authority;
            var tPublish = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                if (!Document.TryPublish(previous.Revision, () =>
                {
                    if (Document.Snapshot().ContentKey != previous.ContentKey) throw new OperationCanceledException("Scene identity changed before publication.");
                    if (flush is not null)
                    {
                        // A synchronisation replaces the current state in place (no history step).
                        if (!Document.PublishProjectTransformFlush(flush.Base, flush.Authority!, flush.Sent, next, prepared?.Geometry ?? ProjectGeometry(next, previous.Geometry),
                            prepared?.Paint, replacePaint: prepared is not null, prepared?.EffectivePaint, flush.Moved, flush.AssembleOnly))
                            throw new OperationCanceledException("Scene changed before the move was published.");
                        nativePaint = prepared?.Paint; nativePaintCurrent = true;
                        return;
                    }
                    // After a preset / printer / count change the new configuration is the baseline, so typing an old value never drops an override.
                    Document.EditReadAuthority(next, prepared?.Geometry ?? ProjectGeometry(next, previous.Geometry), rebaseline ? ProjectBaseline(next) : null,
                        prepared?.Paint, replacePaint: prepared is not null, effectivePaint: prepared?.EffectivePaint);
                    if (reprojectGeometry)
                    {
                        nativePaint = prepared?.Paint; nativePaintCurrent = true;
                    }
                    if (!undoable) Document.ForgetHistory();
                })) return reprojectGeometry
                    ? BlockProjectGeometryRecovery(ErrorCode.Cancelled, "Scene changed after native geometry committed; editing has stopped for engine recovery.")
                    : new(ErrorCode.Cancelled, "Scene changed while applying the project change.");
            }
            catch (Exception ex) when (reprojectGeometry && ex is (OperationCanceledException or JsonException or InvalidOperationException
                or KeyNotFoundException or ArgumentException or OverflowException))
            { return BlockProjectGeometryRecovery(ErrorCode.ProtocolMismatch, "Native geometry could not be published; editing has stopped for engine recovery: " + ex.Message); }
            EditStage("publish", tPublish);
            if (reprojectGeometry)
            {
                var tDecals = System.Diagnostics.Stopwatch.GetTimestamp();
                await CarryDecalSceneAfterProjectEditAsync(previous.Revision, lifetime.Token);
                EditStage("decal list carried", tDecals);
            }
            onPublished?.Invoke(response, next);
            // Read-only follow-up of the caller inside the same gate, at the revision just published.
            if (afterPublishedAsync is not null) await afterPublishedAsync(lifetime.Token);
            return new(ErrorCode.Success);
        }
        catch (ProjectInputException ex) { return new(ex.ErrorCode, ex.Message); }
        catch (OperationCanceledException) { return new(ct.IsCancellationRequested ? ErrorCode.Cancelled : ErrorCode.WorkerExited); }
        catch (ObjectDisposedException) { return new(ErrorCode.WorkerExited); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException) { return new(ErrorCode.ProtocolMismatch, ex.Message); }
        finally
        {
            if (entered) sceneGate.Release();
            lock (disposeGate) ownedOperations.Remove(operation);
            operation.TrySetResult();
        }
    }

    private async Task<KernelResult<ProjectReadAuthority>> RequestProjectRestoreAsync(ProjectReadAuthority authority, long expectedSceneRevision, Guid snapshotId)
    {
        if (snapshotId == Guid.Empty || !projectHistorySnapshots.TryGetValue(snapshotId, out var snapshot) || snapshot.IsReleased)
            return new(ErrorCode.Unsupported, null, "This step can no longer be undone or redone: its project snapshot was released.");
        var request = new ProjectSnapshotRestoreLiveInput(WorkerGeneration, SessionId, authority.AuthorityId, authority.NativeRevision,
            expectedSceneRevision, checked(expectedSceneRevision + 1), snapshotId);
        var response = await worker.RequestAsync("project-snapshot-restore-live", request, lifetime.Token);
        return await ProjectEditReplyAsync("project-snapshot-restore-live", response, authority, allowTopologyChange: true);
    }
}
