using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Contracts;

namespace Vela.Application;

/// <summary>The engine's answer to an assembly edit: the assembly undo baseline is no longer valid (the application clears its
/// assembly undo stack), and the snapshot token of a <c>snapshot</c>.</summary>
public sealed record AssemblyEditReply(bool BaselineReset, string? Token);

// The independent assembly model in the application. The engine holds the model; the application:
// - shows it in the assembly view (AssemblyModel: the summary's "assembly" section as a scene with the prepare meshes);
// - sends "enter" before the view opens and "leave" when it closes or a project is saved from it;
// - commits the view's moves, rotations, assemble-tool steps and number-key filaments to it, published in place: no prepare history
//   step, the slice results stay current;
// - keeps a separate assembly undo stack as engine snapshots (each step holds the snapshot before and after); "enter" answering
//   baselineReset clears it;
// - after a prepare-view undo / redo (or an engine re-import of an older owned file) the current snapshot goes back before the next
//   "enter", so the prepare history never moves the assembly model.
public sealed partial class EditorSession
{
    private sealed record AssemblySnapshotStep(string Before, string After);

    private readonly object assemblyModelGate = new();
    private readonly Stack<AssemblySnapshotStep> assemblyModelUndo = new(), assemblyModelRedo = new();
    private string? assemblyToken;
    private bool assemblyRestoreNeeded;
    private long assemblyTokenLoad = -1;
    private long assemblyTokenReimports;
    private long nativeReimports;
    private SceneGeometry? assemblySceneSource;
    private AssemblyModelScene? assemblyScene;

    public bool AssemblyModelServed => Document.Snapshot() is var s && s.Geometry is not null
        && SliceCore?.Serves(s.ProjectAuthority is null ? AssemblyModelProtocol.Command : AssemblyModelProtocol.ProjectCommand) == true;   // the reference Worker has no assembly model

    public AssemblyModelScene? AssemblyModel
    {
        get
        {
            var snapshot = Document.Snapshot();
            var geometry = snapshot.Geometry;
            lock (assemblyModelGate)
            {
                if (ReferenceEquals(geometry, assemblySceneSource)) return assemblyScene;
                AssemblyModelScene? built;
                try
                {
                    using var config = JsonDocument.Parse(snapshot.ConfigurationJson);
                    var root = config.RootElement;
                    var summary = geometry?.Json;
                    built = AssemblyModelScene.Build(geometry, slot => MaterialColor(root, slot, summary));
                }
                catch (Exception ex) when (ex is JsonException or InvalidDataException or InvalidOperationException or KeyNotFoundException or FormatException)
                {
                    Diagnostics.AppLog.Warning("assembly", "assembly model unreadable: " + ex.Message);
                    built = null;
                }
                assemblySceneSource = geometry; assemblyScene = built;
                return built;
            }
        }
    }

    public bool AssemblySelectionActive { get; private set; }

    /// <summary>Switches the selection between the prepare scene and the assembly model, carrying it over by source part.</summary>
    public void SetAssemblySelection(bool active)
    {
        if (AssemblySelectionActive == active) return;
        var next = MapSelection(Selection, active);
        AssemblySelectionActive = active;
        SetSelection(next);
    }

    public SceneSelection PrepareMirror(SceneSelection selection) => AssemblySelectionActive ? MapSelection(selection, toAssembly: false) : selection;

    private SceneSelection MapSelection(SceneSelection before, bool toAssembly)
    {
        if (AssemblyModel is not { } model || before.IsEmpty) return SceneSelection.Empty;
        var prepare = Document.Snapshot().Geometry?.Json;
        ImmutableArray<SelectionItem> items;
        if (toAssembly)
            items = before.Mode == SelectionMode.Volume
                ? [.. before.Items.SelectMany(x => model.Parts.Where(p => p.SourceObject == x.ObjectIndex && p.SourceVolume == x.VolumeIndex))
                    .Select(p => new SelectionItem(p.Object, 0, p.Volume, p.ObjectId)).Distinct()]
                : [.. before.Items.SelectMany(x => model.ObjectsFrom(x.ObjectIndex)).Distinct().Select(o => new SelectionItem(o, -1, -1, SceneSelection.ObjectIdOf(model.Json, o)))];
        else
            items = before.Mode == SelectionMode.Volume
                ? [.. before.Items.Select(x => model.Part(x.ObjectIndex, x.VolumeIndex)).OfType<AssemblyPart>().Where(p => p.SourceObject >= 0)
                    .Select(p => new SelectionItem(p.SourceObject, 0, p.SourceVolume, SceneSelection.ObjectIdOf(prepare, p.SourceObject))).Distinct()]
                : [.. before.Items.SelectMany(x => model.Parts.Where(p => p.Object == x.ObjectIndex && p.SourceObject >= 0)).Select(p => p.SourceObject).Distinct()
                    .Select(o => new SelectionItem(o, -1, -1, SceneSelection.ObjectIdOf(prepare, o)))];
        return items.IsEmpty ? SceneSelection.Empty : new(before.Mode, items);
    }

    private SceneGeometry? SelectionGeometry(SceneSnapshot snapshot) =>
        AssemblySelectionActive && AssemblyModel is { } model ? new SceneGeometry(model.Json, model.Meshes) : snapshot.Geometry;

    public bool CanUndoAssemblyModel { get { lock (assemblyModelGate) return assemblyModelUndo.Count > 0; } }

    internal int AssemblyModelHistoryDepth { get { lock (assemblyModelGate) return assemblyModelUndo.Count; } }

    internal object? PeekAssemblyModelUndo() { lock (assemblyModelGate) return assemblyModelUndo.TryPeek(out var step) ? step : null; }

    /// <summary>The assembly model steps made since <paramref name="depth"/> become one (the assemble tool leaving).</summary>
    internal bool FoldAssemblyModelHistorySince(int depth)
    {
        lock (assemblyModelGate)
        {
            var count = assemblyModelUndo.Count - depth;
            if (count < 0) return false;
            if (count <= 1) return true;
            var after = assemblyModelUndo.Peek().After;
            AssemblySnapshotStep oldest = assemblyModelUndo.Peek();
            for (var i = 0; i < count; i++) oldest = assemblyModelUndo.Pop();
            assemblyModelUndo.Push(new AssemblySnapshotStep(oldest.Before, after));
            return true;
        }
    }
    public bool CanRedoAssemblyModel { get { lock (assemblyModelGate) return assemblyModelRedo.Count > 0; } }

    public void NoteDocumentHistoryRan() { lock (assemblyModelGate) assemblyRestoreNeeded = true; }

    // ---- the view's flows ----

    /// <summary>Entering the view: the current snapshot goes back when the prepare history or a re-import replaced the engine's model,
    /// then "enter" (derive and sync), then a new baseline when the engine says so.</summary>
    public async Task<KernelResult<AssemblyEditReply>> EnterAssemblyModelAsync(CancellationToken ct = default)
    {
        string? token; bool restore;
        lock (assemblyModelGate)
        {
            ForgetAssemblyStackOfOtherLoad();
            token = assemblyToken;
            restore = token is not null && (assemblyRestoreNeeded || assemblyTokenReimports != nativeReimports);
        }
        if (restore)
        {
            var restored = await RunAssemblyEditAsync(new JsonObject { ["op"] = "restore", ["token"] = token }, ct);
            if (!restored.IsSuccess && restored.Message != AssemblyModelProtocol.UnknownSnapshot) return new(restored.ErrorCode, null, restored.Message);
            if (!restored.IsSuccess) ClearAssemblyModelStack();   // the engine was restarted: its snapshots are gone
        }
        var entered = await RunAssemblyEditAsync(new JsonObject { ["op"] = "enter" }, ct);
        if (!entered.IsSuccess) return entered;
        lock (assemblyModelGate) assemblyRestoreNeeded = false;
        if (entered.Value!.BaselineReset) ClearAssemblyModelStack();
        var snapshot = await TakeAssemblySnapshotAsync(ct);
        return snapshot.IsSuccess ? entered : new(snapshot.ErrorCode, null, snapshot.Message);
    }

    /// <summary>Leaving the view, or saving from it: colours and painting go back to the prepare model and the assembly model is written
    /// into the project's assembly_model.json text.</summary>
    public Task<KernelResult<AssemblyEditReply>> LeaveAssemblyModelAsync(CancellationToken ct = default) =>
        RunAssemblyEditAsync(new JsonObject { ["op"] = "leave" }, ct);

    /// <summary>After a document step made in the view: the assembly model takes it ("enter" pulls colours and painting from the prepare
    /// model), and its current snapshot follows.</summary>
    public async Task<KernelResult> SyncAssemblyModelAfterDocumentStepAsync(bool historyRan, CancellationToken ct = default)
    {
        if (historyRan) NoteDocumentHistoryRan();
        var entered = await EnterAssemblyModelAsync(ct);
        return entered.IsSuccess ? new(ErrorCode.Success) : new(entered.ErrorCode, entered.Message);
    }

    /// <summary>A move, rotation or assemble-tool step: <paramref name="edits"/> in <see cref="AssemblyModel"/> indices become assembly
    /// matrices; one step on the assembly undo stack.</summary>
    public Task<KernelResult> CommitAssemblyModelTransformsAsync(IReadOnlyList<TransformEdit> edits, CancellationToken ct = default)
    {
        if (AssemblyModel is not { } model) return Task.FromResult(new KernelResult(ErrorCode.InvalidArgument, "No assembly model."));
        var instances = new JsonArray(); var volumes = new JsonArray();
        var objects = model.Json.GetProperty("objects");
        try
        {
            foreach (var e in edits)
            {
                var obj = objects[e.ObjectIndex];
                var oid = obj.GetProperty("object_id").GetUInt64();
                var matrix = new JsonArray([.. e.Transform.Select(x => JsonValue.Create(x))]);
                if (e.VolumeIndex >= 0)
                    volumes.Add(new JsonObject { ["objectId"] = oid, ["volumeId"] = obj.GetProperty("volumes")[e.VolumeIndex].GetProperty("volume_id").GetUInt64(), ["transform"] = matrix });
                else
                    instances.Add(new JsonObject { ["objectId"] = oid, ["instanceId"] = obj.GetProperty("instances")[e.InstanceIndex].GetProperty("instance_id").GetUInt64(), ["transform"] = matrix });
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException or IndexOutOfRangeException or FormatException)
        { return Task.FromResult(new KernelResult(ErrorCode.InvalidArgument, ex.Message)); }
        if (instances.Count + volumes.Count is 0 or > AssemblyModelProtocol.MaximumEntries)
            return Task.FromResult(new KernelResult(ErrorCode.InvalidArgument, "An assembly move needs 1 to 4096 targets."));
        var edit = new JsonObject { ["op"] = "transforms" };
        if (instances.Count > 0) edit["instances"] = instances;
        if (volumes.Count > 0) edit["volumes"] = volumes;
        return AssemblyStepAsync(edit, ct);
    }

    /// <summary>The filament of the selected assembly parts (an instance or an object stands for its model parts and modifiers).</summary>
    public Task<KernelResult> SetAssemblyModelExtruderAsync(SceneSelection selection, int extruder, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (AssemblyModel is not { } model) return Task.FromResult(new KernelResult(ErrorCode.InvalidArgument, "No assembly model."));
        var parts = model.Parts.Where(p => p.Type is 0 or 2 && selection.Items.Any(x => x.ObjectIndex == p.Object && (x.VolumeIndex < 0 || x.VolumeIndex == p.Volume)))
            .Select(p => new JsonObject { ["objectId"] = p.ObjectId, ["volumeId"] = p.VolumeId }).ToArray();
        if (parts.Length is 0 or > AssemblyModelProtocol.MaximumEntries) return Task.FromResult(new KernelResult(ErrorCode.Success));
        return AssemblyStepAsync(new JsonObject { ["op"] = "extruder", ["volumes"] = new JsonArray(parts), ["extruder"] = extruder }, ct);
    }

    public async Task<KernelResult> ExecuteAssemblyModelHistoryAsync(SceneHistoryCommand command, CancellationToken ct = default)
    {
        AssemblySnapshotStep? step;
        lock (assemblyModelGate)
        {
            var from = command == SceneHistoryCommand.Undo ? assemblyModelUndo : assemblyModelRedo;
            if (!from.TryPeek(out step)) return new(ErrorCode.Success);
        }
        var target = command == SceneHistoryCommand.Undo ? step.Before : step.After;
        var restored = await RunAssemblyEditAsync(new JsonObject { ["op"] = "restore", ["token"] = target }, ct);
        if (!restored.IsSuccess)
        {
            if (restored.Message == AssemblyModelProtocol.UnknownSnapshot) ClearAssemblyModelStack();
            return new(restored.ErrorCode, restored.Message);
        }
        lock (assemblyModelGate)
        {
            var from = command == SceneHistoryCommand.Undo ? assemblyModelUndo : assemblyModelRedo;
            var to = command == SceneHistoryCommand.Undo ? assemblyModelRedo : assemblyModelUndo;
            if (from.TryPeek(out var top) && ReferenceEquals(top, step)) { from.Pop(); to.Push(step); }
            assemblyToken = target;
        }
        return new(ErrorCode.Success);
    }

    private async Task<KernelResult> AssemblyStepAsync(JsonObject edit, CancellationToken ct)
    {
        string? before;
        lock (assemblyModelGate) { ForgetAssemblyStackOfOtherLoad(); before = assemblyToken; }
        if (before is null)
        {
            var baseline = await TakeAssemblySnapshotAsync(ct);
            if (!baseline.IsSuccess) return baseline;
            lock (assemblyModelGate) before = assemblyToken;
        }
        var applied = await RunAssemblyEditAsync(edit, ct);
        if (!applied.IsSuccess) return new(applied.ErrorCode, applied.Message);
        var after = await TakeAssemblySnapshotAsync(ct);
        if (!after.IsSuccess) return after;
        lock (assemblyModelGate)
        {
            if (before is not null && assemblyToken is { } now) { assemblyModelUndo.Push(new(before, now)); assemblyModelRedo.Clear(); }
        }
        return new(ErrorCode.Success);
    }

    private async Task<KernelResult> TakeAssemblySnapshotAsync(CancellationToken ct)
    {
        var taken = await RunAssemblyEditAsync(new JsonObject { ["op"] = "snapshot" }, ct);
        if (!taken.IsSuccess || taken.Value!.Token is not { } token) return new(taken.IsSuccess ? ErrorCode.ProtocolMismatch : taken.ErrorCode, taken.Message ?? "No assembly snapshot.");
        lock (assemblyModelGate) { assemblyToken = token; assemblyTokenLoad = Document.LoadGeneration; assemblyTokenReimports = nativeReimports; }
        return new(ErrorCode.Success);
    }

    private void ClearAssemblyModelStack()
    {
        lock (assemblyModelGate) { assemblyModelUndo.Clear(); assemblyModelRedo.Clear(); assemblyToken = null; }
    }

    private void ForgetAssemblyStackOfOtherLoad()
    {
        if (assemblyTokenLoad == Document.LoadGeneration) return;
        assemblyModelUndo.Clear(); assemblyModelRedo.Clear(); assemblyToken = null; assemblyRestoreNeeded = false;
        assemblyTokenLoad = Document.LoadGeneration;
    }

    internal Func<JsonObject, (JsonElement? Summary, AssemblyEditReply Reply, KernelResult Result)>? AssemblyEditEngine { get; set; }

    internal Task<KernelResult<AssemblyEditReply>> RunAssemblyEditAsync(JsonObject edit, CancellationToken ct)
    {
        if (AssemblyEditEngine is { } fake) return Task.FromResult(RunFakeAssemblyEdit(fake, edit));
        return Document.Snapshot().ProjectAuthority is null ? RunModelAssemblyEditAsync(edit, ct) : RunProjectAssemblyEditAsync(edit, ct);
    }

    private KernelResult<AssemblyEditReply> RunFakeAssemblyEdit(Func<JsonObject, (JsonElement?, AssemblyEditReply, KernelResult)> fake, JsonObject edit)
    {
        var previous = Document.Snapshot();
        var (summary, reply, result) = fake(edit);
        if (!result.IsSuccess) return new(result.ErrorCode, null, result.Message);
        if (summary is { } next && previous.Geometry is { } geometry
            && !Document.PublishTestTransformFlush(geometry, ImmutableDictionary<TransformKey, TransformTarget>.Empty, new SceneGeometry(next, geometry.Meshes)))
            return new(ErrorCode.Cancelled, null, "Scene changed during the assembly edit.");
        return new(ErrorCode.Success, reply);
    }

    private static AssemblyEditReply ReadReply(JsonElement? data)
    {
        if (data is not { ValueKind: JsonValueKind.Object } d) return new(false, null);
        if (d.TryGetProperty("workflowReport", out var report) && report.ValueKind == JsonValueKind.Object) d = report;
        return new(d.TryGetProperty("baselineReset", out var b) && b.ValueKind == JsonValueKind.True,
            d.TryGetProperty("token", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null);
    }

    private async Task<KernelResult<AssemblyEditReply>> RunModelAssemblyEditAsync(JsonObject edit, CancellationToken ct)
    {
        var op = edit["op"]?.GetValue<string>();
        TaskCompletionSource operation;
        lock (disposeGate)
        {
            if (disposal is not null || lifetime.IsCancellationRequested) return new(ErrorCode.WorkerExited, null);
            operation = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ownedOperations.Add(operation);
        }
        var entered = false; var sent = false; var published = false; string? owned = null;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
            await sceneGate.WaitAsync(linked.Token); entered = true;
            if (IsSlicing) return new(ErrorCode.Busy, null);
            var previous = Document.Snapshot();
            if (previous.ProjectAuthority is not null) return new(ErrorCode.Cancelled, null, "Scene changed before the assembly edit.");
            if (previous.KernelInputPath is null || previous.Geometry is null) return new(ErrorCode.InvalidArgument, null, "No model loaded.");
            if (!previous.Transforms.IsEmpty) return new(ErrorCode.Cancelled, null, "Moves are still being synchronised.");
            var resynced = await ResyncNativeModelAsync(linked.Token);
            if (!resynced.IsSuccess) return new(resynced.ErrorCode, null, resynced.Message);
            owned = assets.ReserveInput(EditedSourceName);
            sent = op != "snapshot";
            var response = await worker.RequestNativeAsync(AssemblyModelProtocol.Command, new JsonObject { ["edit"] = edit.DeepClone(), ["ownedPath"] = owned }, Guid.NewGuid(), linked.Token);
            // Native is atomic: on an error reply the live model is unchanged and no file was written.
            if (response.ErrorCode != ErrorCode.Success) { sent = false; return new(response.ErrorCode, null, response.Message); }
            var reply = ReadReply(response.Data);
            if (op == "snapshot") return new(ErrorCode.Success, reply);
            var summary = await worker.RequestAsync("scene", new { }, lifetime.Token);
            if (summary.ErrorCode != ErrorCode.Success || summary.Data is not { ValueKind: JsonValueKind.Object } scene)
                return new(summary.ErrorCode == ErrorCode.Success ? ErrorCode.ProtocolMismatch : summary.ErrorCode, null, summary.Message ?? "Missing native scene summary.");
            var geometry = MoveGeometry(previous.Geometry, scene);
            // Leaving writes the assembly parts' filaments back: the filament map takes them, as the object list would.
            var filaments = op == "leave" ? LeftFilaments(previous.Geometry.Json, scene, previous.ObjectFilaments) : null;
            if (filaments is not null) geometry = RecolorGeometry(geometry, scene, previous.ConfigurationJson);
            string sha256;
            await using (var stream = new FileStream(owned, FileMode.Open, FileAccess.Read, FileShare.Read))
                sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, lifetime.Token));
            assets.CompleteOutput(owned);
            var identity = new ProjectPipelineIdentity(SessionId, Guid.NewGuid(), previous.Revision, sha256);
            if (!Document.PublishAssemblyModel(previous.Geometry, owned, geometry, identity, filaments, filaments is not null, () =>
            {
                KeepSelection(previous.Geometry, geometry);
                published = true;
                nativeKernelInputPath = owned;
                if (filaments is not null) nativeObjectFilaments = filaments;
                Volatile.Write(ref nativeModelDiverged, false);
            })) return new(ErrorCode.Cancelled, null, "Scene changed during the assembly edit.");
            return new(ErrorCode.Success, reply);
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
                    if (sent) Volatile.Write(ref nativeModelDiverged, true);
                    if (owned is not null) try { assets.Release(owned); } catch (IOException) { }
                }
            }
            finally
            {
                if (entered) sceneGate.Release();
                lock (disposeGate) ownedOperations.Remove(operation);
                operation.TrySetResult();
            }
        }
    }

    internal static ObjectFilamentMap? LeftFilaments(JsonElement before, JsonElement after, ObjectFilamentMap? map)
    {
        var a = before.GetProperty("objects"); var b = after.GetProperty("objects");
        if (a.GetArrayLength() != b.GetArrayLength()) return null;
        var next = map ?? ObjectFilamentMap.Empty;
        var changed = false;
        for (var o = 0; o < b.GetArrayLength(); o++)
        {
            var va = a[o].GetProperty("volumes"); var vb = b[o].GetProperty("volumes");
            if (va.GetArrayLength() != vb.GetArrayLength()) continue;
            var parts = Enumerable.Range(0, vb.GetArrayLength()).Count(v => !vb[v].TryGetProperty("type", out var t) || t.GetInt32() == 0);
            for (var v = 0; v < vb.GetArrayLength(); v++)
            {
                var now = MaterialSlot(vb[v]) + 1;
                if (MaterialSlot(va[v]) + 1 == now) continue;
                next = parts == 1 ? next.With(o, -1, now).With(o, v, 0) : next.With(o, v, now);
                changed = true;
            }
        }
        return changed ? next : null;
    }

    private async Task<KernelResult<AssemblyEditReply>> RunProjectAssemblyEditAsync(JsonObject edit, CancellationToken ct)
    {
        var start = Document.Snapshot();
        if (start.ProjectAuthority is not { } startAuthority || start.Geometry is not { } geometry) return new(ErrorCode.InvalidArgument, null, "No complete project is loaded.");
        if (!start.Transforms.IsEmpty) return new(ErrorCode.Cancelled, null, "Moves are still being synchronised.");
        var op = edit["op"]?.GetValue<string>();
        var body = JsonSerializer.SerializeToElement(edit);
        AssemblyEditReply? reply = null;
        // In place (no restore points, no history step); leaving may write filaments back, so only that moves the slice revision.
        var binding = new TransformFlushBinding(geometry, startAuthority, ImmutableDictionary<TransformKey, TransformTarget>.Empty) { AssembleOnly = op != "leave" };
        var result = await ApplyProjectChangeAsync(start.Revision, (scene, authority) =>
            (AssemblyModelProtocol.ProjectCommand, new ProjectAssemblyEditInput(SessionId, authority.AuthorityId, authority.NativeRevision, scene.Revision, checked(scene.Revision + 1), body), null),
            undoable: false, rebaseline: false, ct, flush: binding, onReply: response => { if (response.ErrorCode == ErrorCode.Success) reply = ReadReply(response.Data); });
        return result.IsSuccess ? new(ErrorCode.Success, reply ?? new(false, null)) : new(result.ErrorCode, null, result.Message);
    }
}
