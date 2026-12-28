using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Contracts;
namespace Vela.Application;

/// <summary>Global parameters of a complete project: the sidebar edits one layer shared by every plate; per-plate and per-object
/// settings stay read-only.</summary>
public sealed partial class EditorSession
{
    private async Task<KernelResult> SetProjectParametersAsync(SceneSnapshot previous, ProjectReadAuthority authority,
        IReadOnlyDictionary<string, string> edits, TowerWrite? tower = null)
    {
        if (previous.Revision != authority.PublishedSceneRevision || previous.InputIdentity != authority.Identity)
            return new(ErrorCode.Cancelled, "Scene changed before the project parameter edit.");
        if (JsonNode.Parse(previous.ConfigurationJson) is not JsonObject config || config.Count == 0)
            return new(ErrorCode.InvalidArgument, "No configuration is loaded.");
        // The sidebar edits the global layer, even when the active plate overrides one of these values.
        var global = JsonNode.Parse(GlobalPlateConfiguration(previous))!.AsObject();
        foreach (var key in new[] { "curr_bed_type", "print_sequence", "spiral_mode" })
            if (global.TryGetPropertyValue(key, out var value)) config[key] = value?.DeepClone();
        var layer = ProjectLayerWithEdits(config, previous.PresetBaselineJson, authority, edits);
        if (!layer.IsSuccess || layer.Value is null) return new(layer.ErrorCode, layer.Message);
        return await SendProjectLayerAsync(previous, authority, layer.Value, next =>
        {
            if (tower is { Amend: true }) Document.AmendReadAuthority(next, ProjectGeometry(next, previous.Geometry));
            else Document.EditReadAuthority(next, ProjectGeometry(next, previous.Geometry));
            if (tower is not null) Document.MarkTowersPlaced(tower.Placed);
        });
    }

    /// <summary>The edited global layer after <paramref name="edits"/>: a value equal to the opened (preset) value removes the
    /// key from the layer, any other change sets it. Success with null: nothing changes.</summary>
    internal static KernelResult<string> ProjectLayerWithEdits(JsonObject config, string? baselineJson, ProjectReadAuthority authority,
        IReadOnlyDictionary<string, string> edits)
    {
        var unknown = edits.Keys.Where(k => !config.ContainsKey(k)).Order(StringComparer.Ordinal).ToArray();
        if (unknown.Length != 0) return new(ErrorCode.ConfigurationInvalid, null, "Unknown options: " + string.Join(", ", unknown));
        var scoped = edits.Keys.Where(k => authority.PlateScopedKeys.Contains(k) && k is not ("curr_bed_type" or "print_sequence" or "spiral_mode")).Order(StringComparer.Ordinal).ToArray();
        if (scoped.Length != 0) return new(ErrorCode.ConfigurationInvalid, null, string.Join(", ", scoped) + ": set per plate; per-plate parameters are not editable.");
        if (JsonNode.Parse(authority.GlobalOverridesJson) is not JsonObject layer) return new(ErrorCode.ProtocolMismatch, null, "Project summary has no parameter layer.");
        var baseline = baselineJson is null ? null : JsonNode.Parse(baselineJson) as JsonObject;
        var baselineKey = authority.Summary.TryGetProperty("presetGlobalConfig", out _) ? "presetGlobalConfig" : "globalConfig";
        if (authority.Summary.TryGetProperty(baselineKey, out var globalBase) && globalBase.ValueKind == JsonValueKind.Object)
            foreach (var key in new[] { "curr_bed_type", "print_sequence", "spiral_mode" })
                if (globalBase.TryGetProperty(key, out var value)) (baseline ??= new JsonObject())[key] = JsonNode.Parse(value.GetRawText());
        var changed = false;
        foreach (var (key, value) in edits)
        {
            if (Text(config[key]) == value) continue;
            if (layer.ContainsKey(key) && baseline is not null && Text(baseline[key]) == value) layer.Remove(key);
            else layer[key] = value;
            changed = true;
        }
        if (!changed) return new(ErrorCode.Success, null);
        if (layer.Count > MaximumEditedConfigurationKeys)
            return new(ErrorCode.Unsupported, null, $"Edited layer has {layer.Count} keys; the limit is {MaximumEditedConfigurationKeys}.");
        var json = layer.ToJsonString();
        var bytes = Encoding.UTF8.GetByteCount(json);
        if (bytes > MaximumEditedConfigurationBytes)
            return new(ErrorCode.Unsupported, null, $"Edited layer is {bytes.ToString(CultureInfo.InvariantCulture)} bytes; the limit is {MaximumEditedConfigurationBytes} bytes.");
        return new(ErrorCode.Success, json);
        static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    }

    /// <summary>Sends a complete layer; on success publishes the rebound authority through <paramref name="publish"/> inside the
    /// document's revision lock. Not cancellable once sent (the Worker reply decides).</summary>
    private async Task<KernelResult> SendProjectLayerAsync(SceneSnapshot previous, ProjectReadAuthority authority, string layerJson,
        Action<ProjectReadAuthority> publish)
    {
        var applied = await RequestProjectLayerAsync(authority, previous.Revision, layerJson);
        if (!applied.IsSuccess || applied.Value is null) return new(applied.ErrorCode, applied.Message);
        var next = applied.Value;
        if (!Document.TryPublish(previous.Revision, () =>
        {
            if (Document.Snapshot().ContentKey != previous.ContentKey) throw new OperationCanceledException("Scene identity changed before publication.");
            publish(next);
        })) return new(ErrorCode.Cancelled, "Scene changed while applying project parameters.");
        return new(ErrorCode.Success);
    }

    /// <summary>Sends a complete layer at <paramref name="expectedSceneRevision"/>; the rebound authority is one scene revision
    /// later. Not cancellable once sent.</summary>
    private async Task<KernelResult<ProjectReadAuthority>> RequestProjectLayerAsync(ProjectReadAuthority authority, long expectedSceneRevision, string layerJson)
    {
        using var layer = JsonDocument.Parse(layerJson);
        var request = new ProjectGlobalConfigurationInput(SessionId, authority.AuthorityId, authority.NativeRevision,
            expectedSceneRevision, checked(expectedSceneRevision + 1), layer.RootElement.Clone());
        var response = await worker.RequestAsync("project-set-configuration", request, lifetime.Token);
        return await ProjectEditReplyAsync("project-set-configuration", response, authority);
    }

    internal const string ProjectReadbackLost = "The change was applied, but the project could not be read back. Reopen the project.";

    /// <summary>The rebound authority of an edit reply. When native applied the edit but its readback failed
    /// (<see cref="ProjectWorkerReadbackFailed"/>), the project is read again so the document adopts native's state.</summary>
    private async Task<KernelResult<ProjectReadAuthority>> ProjectEditReplyAsync(string command, WorkerResponse response, ProjectReadAuthority authority, bool allowTopologyChange = false)
    {
        if (response.ErrorCode == ErrorCode.Success)
        {
            var configured = response.Data?.Deserialize<ProjectWorkerConfigured>(WorkerProtocol.JsonOptions)
                ?? throw new JsonException(command + " omitted its authority.");
            return new(ErrorCode.Success, allowTopologyChange ? authority.RebindWorkflow(configured) : authority.Rebind(configured));
        }
        if (response.Data is not { ValueKind: JsonValueKind.Object } data || !data.TryGetProperty("readbackFailed", out var flag) || !flag.GetBoolean())
            return new(response.ErrorCode, null, response.Message);
        var moved = data.Deserialize<ProjectWorkerReadbackFailed>(WorkerProtocol.JsonOptions)!;
        if (moved.AuthorityId != authority.AuthorityId) return new(ErrorCode.ProtocolMismatch, null, command + " reported another authority.");
        System.Diagnostics.Trace.TraceWarning(command + ": readback failed after native applied it (" + response.ErrorCode + " " + response.Message + "); reading the project again");
        var reread = await ReadProjectStateAsync(authority, moved, allowTopologyChange);
        return reread.IsSuccess ? reread : new(reread.ErrorCode, null, ProjectReadbackLost);
    }

    private async Task<KernelResult<ProjectReadAuthority>> ReadProjectStateAsync(ProjectReadAuthority authority, ProjectWorkerReadbackFailed moved, bool allowTopologyChange = false)
    {
        var summary = await worker.RequestAsync("project-summary", new ProjectAuthorityRequest(SessionId, authority.AuthorityId, moved.NativeRevision), lifetime.Token);
        if (summary.ErrorCode != ErrorCode.Success) return new(summary.ErrorCode, null, summary.Message);
        var opened = summary.Data?.Deserialize<ProjectWorkerOpened>(WorkerProtocol.JsonOptions) ?? throw new JsonException("project-summary omitted its summary.");
        // The whole binding, as every project query checks it: authority, identity and both revisions.
        if (opened.AuthorityId != authority.AuthorityId || opened.Identity != authority.Identity || opened.NativeRevision != moved.NativeRevision
            || opened.PublishedSceneRevision != moved.PublishedSceneRevision)
            return new(ErrorCode.ProtocolMismatch, null, "project-summary does not match the reported authority and revisions.");
        var plates = new List<ProjectWorkerPlateConfiguration>();
        try
        {
            foreach (var plate in opened.Summary.GetProperty("plates").EnumerateArray())
            {
                var id = plate.GetProperty("id").GetUInt64();
                var configured = await worker.RequestAsync("project-configuration", new ProjectPlateRequest(SessionId, authority.AuthorityId, moved.NativeRevision, id), lifetime.Token);
                if (configured.ErrorCode != ErrorCode.Success) return new(configured.ErrorCode, null, configured.Message);
                plates.Add(new(id, RequireProjectData(configured, opened, id).GetProperty("configuration").Clone()));
            }
        }
        catch (ProjectInputException ex) { return new(ErrorCode.ProtocolMismatch, null, ex.Message); }
        var configuredState = new ProjectWorkerConfigured(authority.AuthorityId, authority.Identity,
            moved.PublishedSceneRevision, moved.NativeRevision, opened.Summary, plates.ToArray());
        return new(ErrorCode.Success, allowTopologyChange ? authority.RebindWorkflow(configuredState) : authority.Rebind(configuredState));
    }

    internal const string ProjectHistoryStopped = "Undo/redo stopped part-way; the project shows its current state.";
    /// <summary>The notice of a step the engine could only take part of (engine D-PRJ-004 15.6): the project shows what the engine holds.</summary>
    internal const string ProjectHistoryPartlyUndone = "Part of this step can no longer be undone.";
    internal const string ProjectHistoryPartlyRedone = "Part of this step can no longer be redone.";

    /// <summary>Undo/redo of a complete project: native is brought to what the target state shows, then the document moves
    /// (engine D-PRJ-004 15.5). The engine's scene is compared with the target's, field by field, before and after the replays:
    /// 1. the target's native restore point comes back when the step changes what native derives itself (<see cref="NeedsRestorePoint"/>:
    ///    without the point the step is refused), or when the scenes differ in something no replay writes (a name, a part's type,
    ///    "printable", a height range, ...: without the point the step goes on);
    /// 2. the replays: the filaments of decal volume groups (<see cref="ReplayProjectDecalFilamentsAsync"/>), object and part
    ///    filaments, slot presets, the global layer;
    /// 3. the scenes still differ: the restore point comes back now if it did not before, and the replays run once more;
    /// 4. they still differ: every difference is logged and kept in <see cref="HistoryDifferences"/>, the reached state shows the
    ///    engine's scene instead of its own (so display, engine and saved file agree) and the result carries a notice.
    /// A failure part-way leaves native ahead of the document; the document then records native's state as a new step.</summary>
    private async Task<KernelResult> ExecuteProjectHistoryAsync(SceneHistoryCommand command, long expectedRevision)
    {
        var snapshot = Document.Snapshot();
        if (snapshot.Revision != expectedRevision) return new(ErrorCode.Cancelled, "Scene changed before the history command.");
        if (snapshot.ProjectAuthority is not { } authority) return new(ErrorCode.InvalidArgument);
        if (Document.ProjectHistoryTarget(command) is not { } state) return new(ErrorCode.InvalidArgument, "No document history is available.");
        var target = state.Authority;
        if (target.AuthorityId != authority.AuthorityId) return new(ErrorCode.Unsupported, "History crosses another project authority.");
        // What the display reads for the target state. Its authority's summary is the engine's of the time the state was last
        // published, which is the same scene unless an earlier step ended in a notice.
        var shown = state.Shown ?? target.Summary;
        try
        {
            var native = authority;
            var scene = snapshot.Revision;
            var shownPlate = authority.ActivePlateId;
            var restored = false;
            // A step that fails after native already moved: the document records native's state as a new step so its revision keeps binding.
            KernelResult Stop(KernelResult failure)
            {
                if (ReferenceEquals(native, authority)) return failure;
                var adopted = native;
                Document.TryPublish(snapshot.Revision, () => Document.AdoptProjectState(adopted, ProjectGeometry(adopted, snapshot.Geometry)));
                System.Diagnostics.Trace.TraceWarning("project history stopped: " + failure.ErrorCode + " " + failure.Message);
                return new(failure.ErrorCode, ProjectHistoryStopped);   // translatable as a whole; the detail is in the log
            }
            // The live project takes back the target's own snapshot; the replays then find nothing to send.
            async Task<KernelResult?> RestoreAsync(bool targetMeshes)
            {
                var back = await RequestProjectRestoreAsync(native, scene, state.RestorePoint);
                if (!back.IsSuccess || back.Value is null) return Stop(new(back.ErrorCode, back.Message));
                native = back.Value; scene = native.PublishedSceneRevision; restored = true;
                if (!targetMeshes) return null;
                // The target history state already owns the snapshot's immutable meshes/paint; avoid fallible I/O after native moved.
                // A part's type is on its mesh, so content outside the geometry key needs the target's meshes too.
                try { native = native.WithSnapshotGeometryFrom(target); }
                catch (InvalidOperationException ex)
                { return BlockProjectGeometryRecovery(ErrorCode.ProtocolMismatch, "Restored geometry binding failed; editing has stopped: " + ex.Message); }
                return null;
            }
            async Task<KernelResult?> ReplayAsync()
            {
                // The decal records first: their command also writes the record's filament to the decal's object or part.
                var decals = await ReplayProjectDecalFilamentsAsync(native, scene, shown);
                native = decals.Native; scene = decals.Scene;
                if (decals.Failure is { } broken) return Stop(broken);
                var filaments = await ReplayProjectFilamentsAsync(native, scene, shown);
                native = filaments.Native; scene = filaments.Scene;
                if (filaments.Failure is { } refused) return Stop(refused);
                // Slot presets go back by name with their layer entries dropped; the target layer below restores those.
                foreach (var (slot, preset) in ProjectSlotPresetDiff(native, target))
                {
                    var step = await RequestProjectFilamentPresetAsync(native, scene, slot, preset, keepEdits: false);
                    if (!step.IsSuccess || step.Value is null) return Stop(new(step.ErrorCode, step.Message));
                    native = step.Value; scene = native.PublishedSceneRevision;
                }
                // With nothing sent so far the layer is sent anyway: the document moves to a later engine revision.
                if (ReferenceEquals(native, authority) || native.GlobalOverridesJson != target.GlobalOverridesJson)
                {
                    var layer = await RequestProjectLayerAsync(native, scene, target.GlobalOverridesJson);
                    if (!layer.IsSuccess || layer.Value is null) return Stop(new(layer.ErrorCode, layer.Message));
                    native = layer.Value; scene = native.PublishedSceneRevision;
                }
                return null;
            }
            var held = RestorePointHeld(state.RestorePoint);
            var beyondReplay = SceneDifferences.Between(native.Summary, shown).Any(x => !x.Replayable);
            if (NeedsRestorePoint(authority, target) || beyondReplay && held)
            {
                var targetMeshes = beyondReplay || ProjectGeometryHistoryKey(authority) != ProjectGeometryHistoryKey(target);
                if (await RestoreAsync(targetMeshes) is { } failed) return failed;
            }
            if (await ReplayAsync() is { } stopped) return stopped;
            var left = SceneDifferences.Between(native.Summary, shown);
            if (left.Count != 0 && held && !restored)
            {
                if (await RestoreAsync(targetMeshes: true) is { } failed) return failed;
                if (await ReplayAsync() is { } stoppedAgain) return stoppedAgain;
                left = SceneDifferences.Between(native.Summary, shown);
            }
            var reached = native;
            SceneGeometry? engineGeometry = null;
            if (left.Count != 0)
            {
                NoteHistoryDifferences(command == SceneHistoryCommand.Undo ? "undo" : "redo", left);
                engineGeometry = ProjectGeometry(reached, snapshot.Geometry);
            }
            if (!Document.TryPublish(snapshot.Revision, () =>
            {
                if (Document.Snapshot().ContentKey != snapshot.ContentKey) throw new OperationCanceledException("Scene identity changed before publication.");
                if (!Document.ApplyProjectHistory(command, snapshot.Revision, reached, plateFollowed: reached.ActivePlateId != shownPlate, engineGeometry))
                    throw new OperationCanceledException("History changed before publication.");
            })) return new(ErrorCode.Cancelled, "Scene changed while replaying project history.");
            return left.Count == 0 ? new(ErrorCode.Success)
                : new(ErrorCode.Success, command == SceneHistoryCommand.Undo ? ProjectHistoryPartlyUndone : ProjectHistoryPartlyRedone);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or FormatException) { return new(ErrorCode.ProtocolMismatch, ex.Message); }
    }

    /// <summary>Whether the native restore point <paramref name="id"/> can still be restored.</summary>
    internal bool RestorePointHeld(Guid id) => id != Guid.Empty && projectHistorySnapshots.TryGetValue(id, out var point) && !point.IsReleased;

    private const int MaximumHistoryDifferences = 256;
    private readonly List<SceneDifference> historyDifferences = [];
    /// <summary>Every place where the engine did not hold what the application shows after an undo or redo of a complete project
    /// had done all it can, or after a model-mode re-import with its replays. Empty in a sound session: a test treats an entry it did
    /// not provoke as a failure. Each entry is also in the log ("project-history"). Bounded: the first
    /// <see cref="MaximumHistoryDifferences"/> are kept.</summary>
    public IReadOnlyList<SceneDifference> HistoryDifferences { get { lock (historyDifferences) return historyDifferences.ToArray(); } }

    private void NoteHistoryDifferences(string step, IReadOnlyList<SceneDifference> differences)
    {
        foreach (var difference in differences)
            Diagnostics.AppLog.Warning("project-history", step + ": " + difference.Path + ": the engine holds " + (difference.Engine ?? "nothing")
                + ", the application shows " + (difference.Shown ?? "nothing"));
        lock (historyDifferences)
            foreach (var difference in differences)
                if (historyDifferences.Count < MaximumHistoryDifferences) historyDifferences.Add(difference);
    }
}
