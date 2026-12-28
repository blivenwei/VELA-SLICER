using System.Security.Cryptography;
using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

/// <summary>Result of a plate edit: the operation, the plate it concerned, the plate count after it and, for an orient, how many
/// objects were rotated.</summary>
public sealed record PlateOpOutcome(PlateOp Op, int Plate, int PlateCount, int Oriented);

// Plates of a model-mode scene: "model-plate-op" edits the live model and writes it as a geometry-only 3MF with the plate records into the
// owned assets; that 3MF becomes the Document's single source and the edit is one undo step (the plate name edit and the orient job take
// none). The active plate is selection state, not part of the step; adding keeps the current plate selected. Complete projects use SliceCore's
// "project-plate-add" and "project-plate-edit" (delete, move, lock), their plate settings (rename) and "project-orient", one undo step each
// like the other project edits. Deleting a plate keeps its objects in both modes, as Bambu Studio 2.9.2.62: they move beside the plates and are
// on no plate.
public sealed partial class EditorSession
{
    internal const string ProjectPlateEditUnsupported = "Plates cannot be edited in complete 3MF projects.";
    internal const string PlateEditedSourceName = "plates.3mf";
    public const string LastPlateNotDeletable = "Only one plate left, it cannot be deleted.";
    public const string PlateLimitReached = "The project has the most plates (36).";
    public const string PlateLockedNoOrient = "This plate is locked.\nCannot auto-orient on this plate.";
    public const string PlateNothingToOrient = "No printable objects on this plate.";

    /// <summary>Adds an empty plate at the end and keeps the current plate selected.</summary>
    public Task<KernelResult<PlateOpOutcome>> AddPlateAsync(CancellationToken ct = default) =>
        Document.Snapshot().ProjectAuthority is not null ? AddProjectPlateAsync(ct) : PlateOpAsync(PlateOp.Add, -1, ct: ct);

    /// <summary>A complete project's plate add (OrcaSlicer 2.5.2 Plater::add_plate): SliceCore appends an empty plate and, when the plate
    /// grid gets another column, moves every plate with its objects; the reply rebinds the project like an arrange.</summary>
    private async Task<KernelResult<PlateOpOutcome>> AddProjectPlateAsync(CancellationToken ct)
    {
        var start = Document.Snapshot();
        if (start.ProjectAuthority is not { } initial) return new(ErrorCode.Cancelled, null, "Project changed before adding a plate.");
        if (!EngineServes(ProjectWorkflowProtocol.PlateAddCommand)) return new(ErrorCode.Unsupported, null, ProjectPlateEditUnsupported);
        if (ReadPlates(start).Count >= PlateOpProtocol.MaximumPlates) return new(ErrorCode.InvalidArgument, null, PlateLimitReached);
        PlateOpOutcome? outcome = null;
        var changed = await ChangeWithRestorePointsAsync((scene, authority) =>
        {
            if (scene.Revision != start.Revision || authority.AuthorityId != initial.AuthorityId)
                return (null, null, new(ErrorCode.Cancelled, "Scene changed before adding a plate."));
            return (ProjectWorkflowProtocol.PlateAddCommand, new ProjectPlateAddInput(SessionId, authority.AuthorityId, authority.NativeRevision,
                scene.Revision, checked(scene.Revision + 1)), null);
        }, rebaseline: false, ct, reprojectGeometry: true,
            onPublished: (response, _) =>
            {
                var report = response.Data!.Value.GetProperty("workflowReport").GetProperty("plateReport");
                outcome = new(PlateOp.Add, report.GetProperty("plate").GetInt32(), report.GetProperty("plateCount").GetInt32(), 0);
            });
        if (!changed.IsSuccess) return new(changed.ErrorCode, null, changed.Message);
        return new(ErrorCode.Success, outcome);
    }

    /// <summary>A complete project's plate delete, move or lock. The moved plate becomes the active one, as in model mode; when the active
    /// plate is deleted the engine selects the one before it.</summary>
    private async Task<KernelResult<PlateOpOutcome>> EditProjectPlateAsync(PlateOp op, int plate, int? target, bool? locked, CancellationToken ct)
    {
        var start = Document.Snapshot();
        if (start.ProjectAuthority is not { } initial) return new(ErrorCode.Cancelled, null, "Project changed before the plate edit.");
        if (!EngineServes(ProjectWorkflowProtocol.PlateEditCommand)) return new(ErrorCode.Unsupported, null, ProjectPlateEditUnsupported);
        var plates = ReadPlates(start);
        if (CheckPlateOp(op, plate, plates) is { } refused) return new(ErrorCode.InvalidArgument, null, refused);
        if (op == PlateOp.Move && (target < 0 || target >= plates.Count || target == plate)) return new(ErrorCode.InvalidArgument, null, "Unknown or unchanged target plate.");
        var id = plates[plate].EntityId;
        var activeId = initial.ActivePlateId; var activeIndex = ActiveIndex(start);
        PlateOpOutcome? outcome = null;
        var changed = await ChangeWithRestorePointsAsync((scene, authority) =>
        {
            if (scene.Revision != start.Revision || authority.AuthorityId != initial.AuthorityId)
                return (null, null, new(ErrorCode.Cancelled, "Scene changed before the plate edit."));
            return (ProjectWorkflowProtocol.PlateEditCommand, new ProjectPlateEditInput(SessionId, authority.AuthorityId, authority.NativeRevision,
                scene.Revision, checked(scene.Revision + 1), id, PlateOpProtocol.OpName(op), target, locked), null);
        }, rebaseline: false, ct, reprojectGeometry: true,
            onPublished: (response, _) =>
            {
                var report = response.Data!.Value.GetProperty("workflowReport").GetProperty("plateReport");
                outcome = new(op, report.GetProperty("plate").GetInt32(), report.GetProperty("plateCount").GetInt32(), 0);
            });
        if (!changed.IsSuccess) return new(changed.ErrorCode, null, changed.Message);
        // The same plate at another index is not reported by the change itself.
        if (Document.Snapshot() is { ProjectAuthority: { } now } after && now.ActivePlateId == activeId && ActiveIndex(after) != activeIndex) ActivePlateChanged?.Invoke();
        if (op == PlateOp.Move && await SelectPlateAsync(outcome!.Plate, ct) is { IsSuccess: false } selected)
            Diagnostics.AppLog.Warning("plates", "the moved plate was not selected: " + selected.ErrorCode + ": " + selected.Message);
        return new(ErrorCode.Success, outcome);
    }

    /// <summary>A complete project's plate name: its plate settings with only the name changed.</summary>
    private async Task<KernelResult<PlateOpOutcome>> RenameProjectPlateAsync(int plate, string name, CancellationToken ct)
    {
        var read = GetPlateSettings(plate);
        if (!read.IsSuccess || read.Value is not { } settings) return new(read.ErrorCode, null, read.Message);
        var renamed = await SetPlateSettingsAsync(plate, settings.Values with { Name = name }, settings.SceneRevision, ct);
        return new(renamed.ErrorCode, renamed.IsSuccess ? new(PlateOp.Rename, plate, Plates.Count, 0) : null, renamed.Message);
    }

    /// <summary>Selects the plate of a complete project, then auto-orients the instances on it.</summary>
    private async Task<KernelResult<PlateOpOutcome>> OrientProjectPlateAsync(int plate, CancellationToken ct)
    {
        if (CheckPlateOp(PlateOp.Orient, plate, Plates) is { } refused) return new(ErrorCode.InvalidArgument, null, refused);
        var selected = await SelectPlateAsync(plate, ct);
        if (!selected.IsSuccess) return new(selected.ErrorCode, null, selected.Message);
        var start = Document.Snapshot();
        var plates = ReadPlates(start);
        if (CheckPlateOp(PlateOp.Orient, plate, plates) is { } changed) return new(ErrorCode.InvalidArgument, null, changed);
        var targets = plates[plate].Members.Select(m => (m.ObjectIndex, m.InstanceIndex)).ToArray();
        var oriented = await OrientTargetsAsync(start, targets, ct);
        return new(oriented.ErrorCode, oriented.IsSuccess ? new(PlateOp.Orient, plate, plates.Count, targets.Length) : null, oriented.Message);
    }

    private bool IsProject => Document.Snapshot().ProjectAuthority is not null;

    /// <summary>Deletes the plate <paramref name="plate"/>; the plates after it move up and its objects stay, on no plate.</summary>
    public Task<KernelResult<PlateOpOutcome>> DeletePlateAsync(int plate, CancellationToken ct = default) =>
        IsProject ? EditProjectPlateAsync(PlateOp.Delete, plate, null, null, ct) : PlateOpAsync(PlateOp.Delete, plate, ct: ct);

    /// <summary>Locks or unlocks a plate (a locked plate keeps its objects when arranging or orienting).</summary>
    public Task<KernelResult<PlateOpOutcome>> LockPlateAsync(int plate, bool locked, CancellationToken ct = default) =>
        IsProject ? EditProjectPlateAsync(PlateOp.Lock, plate, null, locked, ct) : PlateOpAsync(PlateOp.Lock, plate, locked: locked, ct: ct);

    /// <summary>Names a plate (an empty name clears it).</summary>
    public Task<KernelResult<PlateOpOutcome>> RenamePlateAsync(int plate, string name, CancellationToken ct = default) =>
        IsProject ? RenameProjectPlateAsync(plate, name, ct) : PlateOpAsync(PlateOp.Rename, plate, name: name, ct: ct);

    /// <summary>Auto-orients the printable objects of a plate; the plate becomes the active one.</summary>
    public Task<KernelResult<PlateOpOutcome>> OrientPlateAsync(int plate, CancellationToken ct = default) =>
        IsProject ? OrientProjectPlateAsync(plate, ct) : PlateOpAsync(PlateOp.Orient, plate, ct: ct);

    /// <summary>Reorders a plate with its instances, name, lock and settings.</summary>
    public Task<KernelResult<PlateOpOutcome>> MovePlateAsync(int plate, int target, CancellationToken ct = default) =>
        IsProject ? EditProjectPlateAsync(PlateOp.Move, plate, target, null, ct) : PlateOpAsync(PlateOp.Move, plate, target: target, ct: ct);

    private async Task<KernelResult<PlateOpOutcome>> PlateOpAsync(PlateOp op, int plate, bool locked = false, string? name = null, int target = -1,
        IReadOnlyDictionary<string, string?>? config = null, long? expectedRevision = null, CancellationToken ct = default, IReadOnlyList<(int Object, int Instance)>? instances = null)
    {
        if (ct.IsCancellationRequested) return new(ErrorCode.Cancelled, null);
        if (!Enum.IsDefined(op)) return new(ErrorCode.InvalidArgument, null, "Unknown plate operation.");
        if (op == PlateOp.Rename && (name is null || System.Text.Encoding.UTF8.GetByteCount(name) > PlateOpProtocol.MaximumNameBytes))
            return new(ErrorCode.InvalidArgument, null, "A plate name has at most " + PlateOpProtocol.MaximumNameBytes + " bytes.");
        TaskCompletionSource operation;
        lock (disposeGate)
        {
            if (disposal is not null || lifetime.IsCancellationRequested) return new(ErrorCode.WorkerExited, null);
            operation = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ownedOperations.Add(operation);
        }
        var entered = false;
        var sent = false;
        string? owned = null;
        var published = false;
        var activeChanged = false;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
            await sceneGate.WaitAsync(linked.Token); entered = true;
            if (IsSlicing) return new(ErrorCode.Busy, null);
            var previous = Document.Snapshot();
            if (expectedRevision is { } expected && previous.Revision != expected) return new(ErrorCode.Cancelled, null, "Scene changed while editing plate settings.");
            if (previous.ProjectAuthority is not null) return new(ErrorCode.Unsupported, null, ProjectPlateEditUnsupported);
            if (previous.KernelInputPath is null || previous.Geometry is null) return new(ErrorCode.InvalidArgument, null, "No model loaded.");
            var plates = ReadPlates(previous);
            var refused = instances is null ? CheckPlateOp(op, plate, plates) : CheckOrientTargets(previous, instances);
            if (refused is not null) return new(ErrorCode.InvalidArgument, null, refused);
            if (op == PlateOp.Move && (target < 0 || target >= plates.Count || target == plate)) return new(ErrorCode.InvalidArgument, null, "Unknown or unchanged target plate.");
            // Native must hold the Document's model (filament map, paint) before it is edited and written out.
            var resynced = await ResyncNativeModelAsync(linked.Token);
            if (!resynced.IsSuccess) return new(resynced.ErrorCode, null, resynced.Message);
            owned = assets.ReserveInput(PlateEditedSourceName);
            sent = true;
            var payload = new Dictionary<string, object?> { ["op"] = PlateOpProtocol.OpName(op), ["ownedPath"] = owned };
            if (instances is not null) payload["instances"] = instances.Select(x => new { @object = x.Object, instance = x.Instance });
            else if (op != PlateOp.Add) payload["plate"] = plate;
            if (op == PlateOp.Lock) payload["locked"] = locked;
            if (op == PlateOp.Rename) payload["name"] = name;
            if (op == PlateOp.Settings) { payload["name"] = name; payload["config"] = config; }
            if (op == PlateOp.Move) payload["target"] = target;
            var nativeTimer = System.Diagnostics.Stopwatch.StartNew();
            var response = op == PlateOp.Orient
                ? await worker.RequestNativeAsync(PlateOpProtocol.Command, payload, Guid.NewGuid(), linked.Token)
                : await worker.RequestAsync(PlateOpProtocol.Command, payload, linked.Token);
            var reused = response.Data is { ValueKind: JsonValueKind.Object } data && data.TryGetProperty("report", out var report)
                && report.TryGetProperty("archiveReused", out var reuse) && reuse.ValueKind == JsonValueKind.True;
            Diagnostics.AppLog.Info("plates", $"{op}: native {nativeTimer.ElapsedMilliseconds} ms; archive reused {reused}; {response.ErrorCode}");
            // Native is atomic: on an error reply the live model is unchanged and no file was written.
            if (response.ErrorCode != ErrorCode.Success) { sent = false; return new(response.ErrorCode, null, response.Message); }
            var outcome = ReadPlateOpOutcome(op, plate, response.Data);
            var summary = await worker.RequestAsync("scene", new { }, lifetime.Token);
            if (summary.ErrorCode != ErrorCode.Success || summary.Data is not { ValueKind: JsonValueKind.Object } sceneData)
                return new(summary.ErrorCode == ErrorCode.Success ? ErrorCode.ProtocolMismatch : summary.ErrorCode, null, summary.Message ?? "Missing native scene summary.");
            var geometry = MoveGeometry(previous.Geometry, sceneData);
            string sha256;
            sha256 = await OwnedSha256Async(response, owned, lifetime.Token);
            assets.CompleteOutput(owned);
            string? configuration = null;
            if (op == PlateOp.Delete && WithoutPlateTower(previous.ConfigurationJson, plate, plates.Count) is { } withoutPlate)
            {
                // The engine takes the settings without the deleted plate's tower position; the document follows with its readback. A
                // failure leaves the document as it was, and native is resynced from it.
                using var candidate = JsonDocument.Parse(withoutPlate);
                var configured = await worker.RequestAsync("configure", new { configuration = candidate.RootElement }, lifetime.Token);
                if (configured.ErrorCode != ErrorCode.Success) return new(configured.ErrorCode, null, configured.Message);
                var readback = await worker.RequestAsync("configuration", new { }, lifetime.Token);
                if (readback.ErrorCode != ErrorCode.Success || readback.Data is not { ValueKind: JsonValueKind.Object } accepted)
                    return new(readback.ErrorCode == ErrorCode.Success ? ErrorCode.ProtocolMismatch : readback.ErrorCode, null, readback.Message ?? "Missing native configuration readback.");
                configuration = accepted.GetRawText();
            }
            var identity = new ProjectPipelineIdentity(SessionId, Guid.NewGuid(), previous.Revision, sha256);
            var active = ActiveIndex(previous);
            if (!Document.TryPublish(previous.Revision, () =>
            {
                Document.ArrangeModel(owned, geometry, identity, configuration);
                if (op is PlateOp.Delete or PlateOp.Move) Document.MoveTowerMarks(PlateOrder(op, plate, target, plates.Count));
                KeepSelection(previous.Geometry, geometry);
                published = true;
                nativeKernelInputPath = owned;
                Volatile.Write(ref nativeModelDiverged, false);
                var next = instances is not null ? active : NextActivePlate(op, plate, active, outcome.PlateCount);
                // The moved plate is selected at its new index.
                if (op == PlateOp.Move) next = target;
                if (next != active) { Volatile.Write(ref modelActivePlate, next); activeChanged = true; }
            })) return new(ErrorCode.Cancelled, null, "Scene changed while editing the plates.");
            convertedTower.PlatesEdited(op, plate, target);
            return new(ErrorCode.Success, outcome);
        }
        catch (OperationCanceledException) { return new(ct.IsCancellationRequested ? ErrorCode.Cancelled : ErrorCode.WorkerExited, null); }
        catch (ObjectDisposedException ex) { return new(ErrorCode.WorkerExited, null, ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, null, ex.Message); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or InvalidOperationException or KeyNotFoundException or FormatException)
        { return new(ErrorCode.ProtocolMismatch, null, ex.Message); }
        finally
        {
            try
            {
                if (!published)
                {
                    // Native may hold the edited model after a reply it sent: resync from the Document before the next operation.
                    if (sent) Volatile.Write(ref nativeModelDiverged, true);
                    if (owned is not null) try { assets.Release(owned); } catch (IOException) { }
                }
            }
            finally
            {
                if (entered) sceneGate.Release();
                lock (disposeGate) ownedOperations.Remove(operation);
                operation.TrySetResult();
                if (activeChanged) ActivePlateChanged?.Invoke();
            }
        }
    }

    /// <summary>The configuration without plate <paramref name="plate"/>'s item of wipe_tower_x / wipe_tower_y, as Bambu Studio's
    /// PartPlateList::delete_plate, so the plates after it keep their tower positions. A vector shorter than the plate count is first
    /// filled with its first item, which the plates past its end read. Null when nothing changes (one value for every plate).</summary>
    internal static string? WithoutPlateTower(string configurationJson, int plate, int plateCount)
    {
        if (System.Text.Json.Nodes.JsonNode.Parse(configurationJson) is not System.Text.Json.Nodes.JsonObject config) return null;
        var changed = false;
        foreach (var key in (string[])["wipe_tower_x", "wipe_tower_y"])
        {
            if (config[key] is not System.Text.Json.Nodes.JsonValue value || !value.TryGetValue<string>(out var text)) continue;
            var items = text.Split(',').Select(i => i.Trim()).ToList();
            if (items.Count < 2) continue;
            while (items.Count < plateCount) items.Add(items[0]);
            items.RemoveAt(plate);
            config[key] = string.Join(',', items);
            changed = true;
        }
        return changed ? config.ToJsonString() : null;
    }

    // The checks a plate edit needs before native is asked (native repeats them): the message is shown as the reason.
    internal static string? CheckPlateOp(PlateOp op, int plate, IReadOnlyList<PlateView> plates)
    {
        if (op == PlateOp.Add) return plates.Count >= PlateOpProtocol.MaximumPlates ? PlateLimitReached : null;
        if (plate < 0 || plate >= plates.Count) return "Unknown plate.";
        var view = plates[plate];
        switch (op)
        {
            case PlateOp.Delete:
                return plates.Count <= 1 ? LastPlateNotDeletable : null;
            case PlateOp.Orient:
                if (view.Locked) return PlateLockedNoOrient;
                return view.Members.Count == 0 ? PlateNothingToOrient : null;
            default: return null;
        }
    }

    /// <summary>The plates' old indices in their order after a delete or a move.</summary>
    internal static IReadOnlyList<int> PlateOrder(PlateOp op, int plate, int target, int plateCount)
    {
        var order = Enumerable.Range(0, plateCount).ToList();
        order.RemoveAt(plate);
        if (op == PlateOp.Move) order.Insert(target, plate);
        return order;
    }

    // Adding keeps the active plate; deleting keeps the current plate selected; orienting selects the plate first.
    internal static int NextActivePlate(PlateOp op, int plate, int active, int plateCount)
    {
        var next = op switch
        {
            PlateOp.Add => active,
            PlateOp.Delete => active == plate && plate == 0 ? 0 : active >= plate ? active - 1 : active,
            PlateOp.Orient => plate,
            _ => active
        };
        return Math.Clamp(next, 0, Math.Max(0, plateCount - 1));
    }

    internal static PlateOpOutcome ReadPlateOpOutcome(PlateOp op, int plate, JsonElement? data)
    {
        if (data is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty("report", out var report) || report.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Missing native plate report.");
        var count = report.GetProperty("plateCount").GetInt32();
        var oriented = report.TryGetProperty("oriented", out var n) && n.ValueKind == JsonValueKind.Number ? n.GetInt32() : 0;
        var concerned = op is PlateOp.Add or PlateOp.Move ? report.GetProperty("plate").GetInt32() : plate;
        return new(op, concerned, count, oriented);
    }
}
