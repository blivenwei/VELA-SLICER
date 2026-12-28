using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Contracts;

namespace Vela.Application;

/// <summary>The engine's answer to an assembly edit: the assembly undo baseline is no longer valid (the application clears its
/// assembly undo stack), the snapshot token of a <c>snapshot</c>, and whether the step changed the project.
/// <paramref name="ProjectChanged"/> is false when the step only derived or synchronised data that the next visit builds again
/// (opening the view, taking a snapshot, leaving with nothing to write back): the document then stays as saved as it was and the
/// slice results stay current. True when the engine does not say (an engine from before the field).</summary>
public sealed record AssemblyEditReply(bool BaselineReset, string? Token, bool ProjectChanged = true);

// The independent assembly model in the application. The engine holds the model; the application:
// - shows it in the assembly view (AssemblyModel: the summary's "assembly" section as a scene with the prepare meshes);
// - sends "enter" before the view opens and "leave" when it closes or a project is saved from it; the engine says for every step
//   whether it changed the project, and a step that did not is published without marking the document unsaved (opening the view and
//   leaving it again is not an edit);
// - commits the view's moves, rotations, assemble-tool steps and number-key filaments to it, published in place: no prepare history
//   step, the slice results stay current;
// - keeps a separate assembly undo stack as engine snapshots (each step holds the snapshot before and after); "enter" answering
//   baselineReset clears it;
// - after a prepare-view undo / redo (or an engine re-import of an older owned file) the current snapshot goes back before the
//   engine's assembly model is used again: before the next "enter", before a step or an undo / redo of the view, and before a save.
//   So the prepare history never moves the assembly model, and a saved file holds the assembly model the user last saw;
// - a real assembly edit sets the document's "assembly model has unsaved edits" mark (SceneDocument.MarkAssemblyUnsaved), which
//   only a save clears: a prepare undo back to the saved state leaves the project unsaved;
// - in a complete project a step that left the prepare model as it was keeps the restore point of the current prepare state
//   (RunProjectAssemblyEditAsync), so the prepare undo / redo work as before a visit.
public sealed partial class EditorSession
{
    private sealed record AssemblySnapshotStep(string Before, string After);

    private readonly object assemblyModelGate = new();
    private readonly Stack<AssemblySnapshotStep> assemblyModelUndo = new(), assemblyModelRedo = new();
    private string? assemblyToken;
    private bool assemblyRestoreNeeded;
    private long assemblyTokenLoad = -1;
    private long assemblyTokenReimports;
    private long assemblyTokenHistory;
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
                NoteExplosionPlan(built);
                return built;
            }
        }
    }

    private string? explosionPlanNoted;

    /// <summary>One log line per distinct stored plan that cannot be used as written: why it counts as no plan, or which entries were
    /// skipped (engine D-UI-024 11.3.7).</summary>
    private void NoteExplosionPlan(AssemblyModelScene? scene)
    {
        var text = scene?.ExplosionPlanText;
        if (text == explosionPlanNoted) return;
        explosionPlanNoted = text;
        if (scene is null || text is null) return;
        if (scene.ExplosionPlan is not { } plan) Diagnostics.AppLog.Warning("assembly", "explosion plan not used: " + scene.ExplosionPlanRefusal + ".");
        else if (plan.Plan.Notes.Count > 0) Diagnostics.AppLog.Warning("assembly", "explosion plan read with skipped entries: " + string.Join("; ", plan.Plan.Notes) + ".");
    }

    /// <summary>Sets the project's explosion plan (stored form, engine D-UI-024 11.3.6), or clears it with null: one step on the
    /// assembly undo stack, published in place like a move in the view.</summary>
    public Task<KernelResult> SetAssemblyExplosionPlanAsync(JsonObject? plan, CancellationToken ct = default)
    {
        if (AssemblyModel is null) return Task.FromResult(new KernelResult(ErrorCode.InvalidArgument, "No assembly model."));
        return AssemblyStepAsync(new JsonObject { ["op"] = "explosion_plan", ["plan"] = plan?.DeepClone() }, ct);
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

    public bool CanUndoAssemblyModel { get { lock (assemblyModelGate) { ForgetAssemblyStackOfOtherLoad(); return assemblyModelUndo.Count > 0; } } }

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
    public bool CanRedoAssemblyModel { get { lock (assemblyModelGate) { ForgetAssemblyStackOfOtherLoad(); return assemblyModelRedo.Count > 0; } } }

    public void NoteDocumentHistoryRan() { lock (assemblyModelGate) assemblyRestoreNeeded = true; }

    // The caller holds assemblyModelGate. The session's snapshot is the assembly model and the explosion plan the user last saw.
    // The engine keeps both in its document state, so a prepare undo / redo (a restore point, or the re-import of an older owned
    // file) puts those of another prepare state in their place.
    private bool AssemblyPutBackNeededLocked() => assemblyToken is not null
        && (assemblyRestoreNeeded || assemblyTokenReimports != nativeReimports || assemblyTokenHistory != Document.HistoryMoves);

    /// <summary>True while the engine may hold another assembly model than the one the user last saw.</summary>
    internal bool AssemblyPutBackNeeded { get { lock (assemblyModelGate) { ForgetAssemblyStackOfOtherLoad(); return AssemblyPutBackNeededLocked(); } } }

    /// <summary>The session's assembly snapshot goes back to the engine when a prepare undo / redo or a re-import may have replaced
    /// the engine's model. It only brings the engine in line with what the user already saw, so it is published without a new
    /// content key and never sets the unsaved mark, whatever the engine holds at that moment. An engine that no longer knows the
    /// snapshot (it was restarted) keeps its own model; the assembly undo stack is cleared.</summary>
    internal async Task<KernelResult> PutBackAssemblyModelAsync(CancellationToken ct = default)
    {
        string? token; long history;
        lock (assemblyModelGate)
        {
            ForgetAssemblyStackOfOtherLoad();
            if (!AssemblyPutBackNeededLocked()) return new(ErrorCode.Success);
            token = assemblyToken; history = Document.HistoryMoves;
        }
        var restored = await RunAssemblyEditAsync(new JsonObject { ["op"] = "restore", ["token"] = token }, ct, putBack: true);
        if (!restored.IsSuccess)
        {
            if (restored.Message != AssemblyModelProtocol.UnknownSnapshot) return new(restored.ErrorCode, restored.Message);
            ClearAssemblyModelStack();   // the engine was restarted: its snapshots are gone
            return new(ErrorCode.Success);
        }
        // The history count read before the engine call: an undo / redo that came in meanwhile leaves the snapshot counted as replaced.
        lock (assemblyModelGate)
            if (assemblyToken == token) { assemblyRestoreNeeded = false; assemblyTokenReimports = nativeReimports; assemblyTokenHistory = history; }
        return new(ErrorCode.Success);
    }

    /// <summary>Before a save at <paramref name="expectedRevision"/>: the file holds the assembly model and the explosion plan the
    /// user last saw, so the session's snapshot goes back first when a prepare undo / redo replaced the engine's (in the original the
    /// main undo restores the prepare model only and a save always writes the assembly model: Bambu Studio Plater.cpp 24284-24289,
    /// 28565, 23883). The put-back is published in place and moves the revision; the answer is the revision to save at.</summary>
    internal async Task<KernelResult<long>> PutBackAssemblyModelBeforeSaveAsync(long expectedRevision, CancellationToken ct)
    {
        if (!AssemblyPutBackNeeded) return new(ErrorCode.Success, expectedRevision);
        if (Document.Revision != expectedRevision) return new(ErrorCode.Cancelled, 0, "Scene changed before the save started.");
        var putBack = await PutBackAssemblyModelAsync(ct);
        return putBack.IsSuccess ? new(ErrorCode.Success, Document.Revision) : new(putBack.ErrorCode, 0, putBack.Message);
    }

    // ---- the view's flows ----

    /// <summary>Entering the view: the current snapshot goes back when the prepare history or a re-import replaced the engine's model,
    /// then "enter" (derive and sync), then a new baseline when the engine says so.</summary>
    public async Task<KernelResult<AssemblyEditReply>> EnterAssemblyModelAsync(CancellationToken ct = default)
    {
        var putBack = await PutBackAssemblyModelAsync(ct);
        if (!putBack.IsSuccess) return new(putBack.ErrorCode, null, putBack.Message);
        var entered = await RunAssemblyEditAsync(new JsonObject { ["op"] = "enter" }, ct);
        if (!entered.IsSuccess) return entered;
        if (entered.Value!.BaselineReset) ClearAssemblyModelStack();
        var snapshot = await TakeAssemblySnapshotAsync(ct);
        return snapshot.IsSuccess ? entered : new(snapshot.ErrorCode, null, snapshot.Message);
    }

    /// <summary>Before a step or an undo / redo of the view while the engine may hold another model than the one shown (a prepare
    /// undo / redo ran and the view was not entered again): the same as leaving the view and coming back. The snapshot goes back and
    /// "enter" takes the colours and painting of the prepare state the step now belongs to, so a later "leave" does not write the
    /// colours of the snapshot's time back (the painting is never written back).</summary>
    private async Task<KernelResult> ReenterReplacedAssemblyModelAsync(CancellationToken ct)
    {
        if (!AssemblyPutBackNeeded) return new(ErrorCode.Success);
        var entered = await EnterAssemblyModelAsync(ct);
        return entered.IsSuccess ? new(ErrorCode.Success) : new(entered.ErrorCode, entered.Message);
    }

    /// <summary>Leaving the view, or saving from it: the filaments changed in the view go back to the prepare model and the assembly
    /// model is written into the project's assembly_model.json text. The painting does not go back: it is drawn on the prepare parts,
    /// the assembly parts only carry the copy "enter" gave them.</summary>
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
        // The engine says whether the step changed the project by comparing with the model it holds: that must be the one the user sees.
        var current = await ReenterReplacedAssemblyModelAsync(ct);
        if (!current.IsSuccess) return current;
        AssemblySnapshotStep? step; long history;
        lock (assemblyModelGate)
        {
            var from = command == SceneHistoryCommand.Undo ? assemblyModelUndo : assemblyModelRedo;
            if (!from.TryPeek(out step)) return new(ErrorCode.Success);
            history = Document.HistoryMoves;
        }
        var target = command == SceneHistoryCommand.Undo ? step.Before : step.After;
        var restored = await RunAssemblyEditAsync(new JsonObject { ["op"] = "restore", ["token"] = target }, ct);
        if (!restored.IsSuccess)
        {
            if (restored.Message == AssemblyModelProtocol.UnknownSnapshot) ClearAssemblyModelStack();
            return new(restored.ErrorCode, restored.Message);
        }
        if (restored.Value!.ProjectChanged) Document.MarkAssemblyUnsaved();
        lock (assemblyModelGate)
        {
            var from = command == SceneHistoryCommand.Undo ? assemblyModelUndo : assemblyModelRedo;
            var to = command == SceneHistoryCommand.Undo ? assemblyModelRedo : assemblyModelUndo;
            if (from.TryPeek(out var top) && ReferenceEquals(top, step)) { from.Pop(); to.Push(step); }
            assemblyToken = target; assemblyRestoreNeeded = false; assemblyTokenReimports = nativeReimports; assemblyTokenHistory = history;
        }
        return new(ErrorCode.Success);
    }

    private async Task<KernelResult> AssemblyStepAsync(JsonObject edit, CancellationToken ct)
    {
        // The step applies to the model the user sees.
        var current = await ReenterReplacedAssemblyModelAsync(ct);
        if (!current.IsSuccess) return current;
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
        // By the engine's answer, not by the step's name: a move, a filament and the explosion plan all count.
        if (applied.Value!.ProjectChanged) Document.MarkAssemblyUnsaved();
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
        var history = Document.HistoryMoves;   // read first, as in PutBackAssemblyModelAsync
        var taken = await RunAssemblyEditAsync(new JsonObject { ["op"] = "snapshot" }, ct);
        if (!taken.IsSuccess || taken.Value!.Token is not { } token) return new(taken.IsSuccess ? ErrorCode.ProtocolMismatch : taken.ErrorCode, taken.Message ?? "No assembly snapshot.");
        lock (assemblyModelGate)
        {
            assemblyToken = token; assemblyTokenLoad = Document.LoadGeneration;
            assemblyRestoreNeeded = false; assemblyTokenReimports = nativeReimports; assemblyTokenHistory = history;
        }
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

    /// <param name="putBack">The step is <see cref="PutBackAssemblyModelAsync"/>'s: published as no project change.</param>
    internal Task<KernelResult<AssemblyEditReply>> RunAssemblyEditAsync(JsonObject edit, CancellationToken ct, bool putBack = false)
    {
        if (AssemblyEditEngine is { } fake) return Task.FromResult(RunFakeAssemblyEdit(fake, edit, putBack));
        return Document.Snapshot().ProjectAuthority is null ? RunModelAssemblyEditAsync(edit, ct, putBack) : RunProjectAssemblyEditAsync(edit, ct, putBack);
    }

    private KernelResult<AssemblyEditReply> RunFakeAssemblyEdit(Func<JsonObject, (JsonElement?, AssemblyEditReply, KernelResult)> fake, JsonObject edit, bool putBack)
    {
        var previous = Document.Snapshot();
        var (summary, reply, result) = fake(edit);
        if (!result.IsSuccess) return new(result.ErrorCode, null, result.Message);
        // Published as the complete-project command publishes it: in place, only leaving can move the slice revision, and a step
        // that changed nothing in the project keeps the document as saved as it was.
        if (summary is { } next && previous.Geometry is { } geometry
            && !Document.PublishTestTransformFlush(geometry, ImmutableDictionary<TransformKey, TransformTarget>.Empty, new SceneGeometry(next, geometry.Meshes),
                assembleOnly: edit["op"]?.GetValue<string>() != "leave", derivedOnly: putBack || !reply.ProjectChanged))
            return new(ErrorCode.Cancelled, null, "Scene changed during the assembly edit.");
        return new(ErrorCode.Success, reply);
    }

    /// <summary>Reads the engine's answer (the model command's data, or the complete-project command's workflowReport). An answer
    /// without <c>projectChanged</c> counts as a change, as every assembly edit did before the engine reported it.</summary>
    internal static AssemblyEditReply ReadReply(JsonElement? data)
    {
        if (data is not { ValueKind: JsonValueKind.Object } d) return new(false, null);
        if (d.TryGetProperty("workflowReport", out var report) && report.ValueKind == JsonValueKind.Object) d = report;
        return new(d.TryGetProperty("baselineReset", out var b) && b.ValueKind == JsonValueKind.True,
            d.TryGetProperty("token", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null,
            !(d.TryGetProperty("projectChanged", out var c) && c.ValueKind == JsonValueKind.False));
    }

    private async Task<KernelResult<AssemblyEditReply>> RunModelAssemblyEditAsync(JsonObject edit, CancellationToken ct, bool putBack)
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
            sha256 = await OwnedSha256Async(response, owned, lifetime.Token);
            assets.CompleteOutput(owned);
            var identity = new ProjectPipelineIdentity(SessionId, Guid.NewGuid(), previous.Revision, sha256);
            // A step the engine reports as no project change (and that moved no filament here) leaves the document as saved as it was;
            // so does the put-back of the session's snapshot.
            if (!Document.PublishAssemblyModel(previous.Geometry, owned, geometry, identity, filaments, filaments is not null,
                derivedOnly: putBack || (!reply.ProjectChanged && filaments is null), () =>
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

    /// <summary>The filament map after the assembly view was left: the entries of every object whose own filament numbers the engine
    /// changed (it writes a part's number, or the object's when the object has one model part), read from the scene it returned;
    /// null when it changed none.</summary>
    internal static ObjectFilamentMap? LeftFilaments(JsonElement before, JsonElement after, ObjectFilamentMap? map)
    {
        var a = before.GetProperty("objects"); var b = after.GetProperty("objects");
        if (a.GetArrayLength() != b.GetArrayLength()) return null;
        var changed = new List<int>();
        for (var o = 0; o < b.GetArrayLength(); o++)
            if (a[o].GetProperty("volumes").GetArrayLength() == b[o].GetProperty("volumes").GetArrayLength() && !SameOwnFilaments(a[o], b[o])) changed.Add(o);
        return changed.Count == 0 ? null : FilamentsFromReply(map ?? ObjectFilamentMap.Empty, before, after, changed);
    }

    private async Task<KernelResult<AssemblyEditReply>> RunProjectAssemblyEditAsync(JsonObject edit, CancellationToken ct, bool putBack)
    {
        var start = Document.Snapshot();
        if (start.ProjectAuthority is not { } startAuthority || start.Geometry is not { } geometry) return new(ErrorCode.InvalidArgument, null, "No complete project is loaded.");
        if (!start.Transforms.IsEmpty) return new(ErrorCode.Cancelled, null, "Moves are still being synchronised.");
        var op = edit["op"]?.GetValue<string>();
        var body = JsonSerializer.SerializeToElement(edit);
        AssemblyEditReply? reply = null;
        // The restore point the current state has now (the prepare undo / redo come back to this state through it).
        var point = Document.CurrentRestorePoint(start.Revision);
        if (point == Guid.Empty) point = Document.OlderRestorePoint(start.Revision);
        var hadRestorePoint = point != Guid.Empty && projectRestorePoints.Any(x => x.Binding.SnapshotId == point);
        // In place (no history step); leaving may write filaments back, so only that moves the slice revision.
        // The engine's answer arrives before the publish: a step it reports as no project change (opening the view, a snapshot,
        // leaving with nothing to write back) keeps the document as saved as it was and the slice results current.
        var binding = new TransformFlushBinding(geometry, startAuthority, ImmutableDictionary<TransformKey, TransformTarget>.Empty) { AssembleOnly = op != "leave" };
        var result = await ApplyProjectChangeAsync(start.Revision, (scene, authority) =>
            (AssemblyModelProtocol.ProjectCommand, new ProjectAssemblyEditInput(SessionId, authority.AuthorityId, authority.NativeRevision, scene.Revision, checked(scene.Revision + 1), body), null),
            undoable: false, rebaseline: false, ct, flush: binding, onReply: response =>
            {
                if (response.ErrorCode != ErrorCode.Success) return;
                reply = ReadReply(response.Data);
                binding.DerivedOnly = putBack || !reply.ProjectChanged;
                // A restore point holds a prepare state, and the prepare history never moves the assembly model (after an undo /
                // redo the session's snapshot goes back, whatever the restore point held). So the point stays while the step left
                // the prepare model as it was, as a visit does not touch the original's main undo stack (Bambu Studio Plater.cpp
                // 23899-23944). By what the engine writes per step (SlicerNet.Core AssemblyEdit.cs): leaving writes the prepare
                // model when it has a filament to write back (it then reports a project change); entering writes it
                // when it derives the model, clones a new object or uses up the "baseline invalid" mark (it then reports a baseline
                // reset); a move, a filament, the explosion plan, a snapshot and a put-back change the assembly model only.
                binding.KeepRestorePoint = op switch { "leave" => !reply.ProjectChanged, "enter" => !reply.BaselineReset, _ => true };
            });
        // The publish took the state's restore point away because the prepare model changed in place: a new one, so that an undo
        // followed by a redo (or the reverse) can still come back to this state.
        if (result.IsSuccess && hadRestorePoint && !binding.KeepRestorePoint) await ReplaceProjectRestorePointAsync(point);
        return result.IsSuccess ? new(ErrorCode.Success, reply ?? new(false, null)) : new(result.ErrorCode, null, result.Message);
    }
}
