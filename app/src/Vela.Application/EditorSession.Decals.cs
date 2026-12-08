using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Application.Decals;
using Vela.Contracts;
namespace Vela.Application;

/// <summary>The decals of the scene at a document revision: decal-list objects (model indices in both modes) and, per object, its
/// old text parts.</summary>
public sealed record DecalSceneState(long Revision, IReadOnlyList<DecalObjectInfo> Objects, IReadOnlyDictionary<int, IReadOnlyList<DecalTextPart>> TextParts)
{
    public static readonly DecalSceneState Empty = new(-1, [], new Dictionary<int, IReadOnlyList<DecalTextPart>>());
    public DecalObjectInfo? Object(int objectIndex) => Objects.FirstOrDefault(o => o.Object == objectIndex);
    public (DecalObjectInfo Object, DecalInfo Decal)? Find(string key)
    {
        foreach (var o in Objects) foreach (var d in o.Decals) if (d.Key == key) return (o, d);
        return null;
    }
}

// The text and shapes tool on SliceCore. Only SliceCore serves the decal commands. One successful submit is one TryPublish (model) or
// one ChangeWithRestorePointsAsync (project), i.e. one undo step.
public sealed partial class EditorSession
{
    private DecalSceneState decalScene = DecalSceneState.Empty;
    public DecalSceneState DecalScene => Volatile.Read(ref decalScene);

    internal const string SceneChangedBeforeDecal = "Scene changed before the decal edit.";

    /// <summary>The progress frames (percent 0..98) of the decal edit in flight: raised on the worker's progress thread.</summary>
    public event Action<int>? DecalProgress;
    private readonly object decalRequestGate = new();
    private Guid decalRequestId;
    private DecalRequestScope TrackDecalRequest(Guid id) { lock (decalRequestGate) decalRequestId = id; return new(this, id); }
    private readonly struct DecalRequestScope(EditorSession owner, Guid id) : IDisposable
    {
        public void Dispose() { lock (owner.decalRequestGate) if (owner.decalRequestId == id) owner.decalRequestId = Guid.Empty; }
    }
    private void OnDecalProgress(WorkerResponse response)
    {
        if (response.Message is not (DecalProtocol.Edit or DecalProtocol.ProjectEdit)) return;
        lock (decalRequestGate) if (response.RequestId != decalRequestId || decalRequestId == Guid.Empty) return;
        if (response.Data is { ValueKind: JsonValueKind.Object } data && data.TryGetProperty("percent", out var percent) && percent.TryGetInt32(out var value))
            DecalProgress?.Invoke(Math.Clamp(value, 0, 98));
    }
    private bool SliceCoreServes(string command) => SliceCore is { } core && core.Serves(command);
    public bool DecalToolServed(bool project) => project
        ? SliceCoreServes(DecalProtocol.ProjectEdit) && SliceCoreServes(DecalProtocol.ProjectList)
        : SliceCoreServes(DecalProtocol.Edit) && SliceCoreServes(DecalProtocol.List);

    public static (int Object, int Instance)? DecalTarget(SceneSnapshot scene, SceneSelection selected)
    {
        if (selected.IsEmpty || selected.Mode != SelectionMode.Instance || scene.Geometry is null) return null;
        var targets = ModelTransforms.SelectedInstances(scene.Geometry.Json, selected);
        return targets.Count > 0 && targets.All(t => t.Object == targets[0].Object) ? targets[0] : null;
    }

    /// <summary>Why the tool cannot edit now; null when it can. <paramref name="objectIndex"/>: the object edited (null: a new standalone
    /// object on the active plate).</summary>
    public string? DecalToolUnavailableReason(int? objectIndex)
    {
        var scene = Document.Snapshot();
        if (!DecalToolServed(scene.ProjectAuthority is not null)) return DecalTexts.EngineMissing;
        if (objectIndex is { } o)
        {
            if (scene.Geometry is null || o < 0 || o >= scene.Geometry.Json.GetProperty("objects").GetArrayLength()) return DecalTexts.SelectTarget;
            if (IsPlateObjectLocked(scene, o)) return PlateObjectsLocked;
        }
        else if (ReadPlates(scene).ElementAtOrDefault(ActiveIndex(scene))?.Locked == true) return PlateObjectsLocked;
        return null;
    }

    /// <summary>The plate entity a project decal edit names: the object's instance on the active plate, else its first instance's plate;
    /// a new standalone object: the active plate.</summary>
    internal static ulong? DecalPlate(IReadOnlyList<PlateView> plates, int activeIndex, int? objectIndex)
    {
        if (objectIndex is not { } o) return plates.ElementAtOrDefault(activeIndex)?.EntityId;
        var active = plates.ElementAtOrDefault(activeIndex);
        if (active is not null && active.Members.Any(m => m.ObjectIndex == o)) return active.EntityId;
        return plates.Where(p => p.Members.Any(m => m.ObjectIndex == o)).OrderBy(p => p.Members.Where(m => m.ObjectIndex == o).Min(m => m.InstanceIndex)).FirstOrDefault()?.EntityId;
    }

    // ---- reading ----

    /// <summary>Reads the decal list (and the objects' old text parts) after a document revision or when the tool opens: model mode
    /// resyncs native first (an undo leaves native ahead). Read-only.</summary>
    public async Task<KernelResult<DecalSceneState>> ReadDecalsAsync(CancellationToken ct = default)
    {
        var snapshot = Document.Snapshot();
        var project = snapshot.ProjectAuthority is not null;
        if (!SliceCoreServes(project ? DecalProtocol.ProjectList : DecalProtocol.List) || snapshot.Geometry is null)
        {
            Volatile.Write(ref decalScene, DecalSceneState.Empty with { Revision = snapshot.Revision });
            return new(ErrorCode.Success, DecalScene);
        }
        return await DecalOperation<DecalSceneState>(async (scene, token) =>
        {
            if (scene.ProjectAuthority is null)
            {
                if (IsSlicing) return new(ErrorCode.Busy, null, PaintBusyMessage);
                var ready = await ResyncNativeModelAsync(token); if (!ready.IsSuccess) return new(ready.ErrorCode, null, ready.Message);
            }
            var read = await ReadDecalSceneAsync(scene, token);
            if (read.IsSuccess) Volatile.Write(ref decalScene, read.Value!);
            return read;
        }, ct);
    }

    private async Task<KernelResult<DecalSceneState>> ReadDecalSceneAsync(SceneSnapshot scene, CancellationToken ct)
    {
        var listed = await ListDecalsAsync(scene, ct);
        if (!listed.IsSuccess) return new(listed.ErrorCode, null, listed.Message);
        var (parts, failed) = await InspectTextPartsAsync(scene, ct);
        if (parts is null) return new(failed!.ErrorCode, null, failed.Message);
        return new(ErrorCode.Success, new(scene.Revision, listed.Value!, parts));
    }

    // Every object's old text parts (decal-inspect without a font), keyed by object index. Callers hold sceneGate. A failed inspect of any
    // object fails the whole map: an incomplete map stamped current would hide that object's text rows.
    private async Task<(Dictionary<int, IReadOnlyList<DecalTextPart>>? Parts, KernelResult<IReadOnlyList<DecalTextPart>>? Failed)> InspectTextPartsAsync(SceneSnapshot scene, CancellationToken ct)
    {
        var parts = new Dictionary<int, IReadOnlyList<DecalTextPart>>();
        var count = scene.Geometry?.Json.GetProperty("objects").GetArrayLength() ?? 0;
        if (SliceCoreServes(scene.ProjectAuthority is null ? DecalProtocol.Inspect : DecalProtocol.ProjectInspect))
            for (var o = 0; o < count; o++)
            {
                KernelResult<IReadOnlyList<DecalTextPart>> inspected;
                try { inspected = await InspectCoreAsync(scene, o, null, null, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { inspected = new(ErrorCode.ProtocolMismatch, null, ex.Message); }
                if (!inspected.IsSuccess) return (null, inspected);
                if (inspected.Value!.Count > 0) parts[o] = inspected.Value;
            }
        return (parts, null);
    }

    /// <summary>The text parts to stamp with a commit's list: the kept map is keyed by object index, so a commit that changed the object
    /// count or converted a text part re-inspects them; null when that read fails (the panel then reads again).</summary>
    private async Task<IReadOnlyDictionary<int, IReadOnlyList<DecalTextPart>>?> CommittedTextPartsAsync(SceneSnapshot before, SceneSnapshot after, DecalEditRequest request, CancellationToken ct)
    {
        static int Count(SceneSnapshot s) => s.Geometry?.Json.GetProperty("objects").GetArrayLength() ?? 0;
        if (Count(before) == Count(after) && request.Op != DecalEditOp.Convert) return DecalScene.TextParts;
        return (await InspectTextPartsAsync(after, ct)).Parts;
    }

    // decal-list / project-decal-list → objects with model indices. Callers hold sceneGate. An unreadable reply is one failed read
    // (ProtocolMismatch), never an exception: read-backs after a commit retry it and must not fail the commit.
    private async Task<KernelResult<IReadOnlyList<DecalObjectInfo>>> ListDecalsAsync(SceneSnapshot scene, CancellationToken ct)
    {
        try { return await ListDecalsCoreAsync(scene, ct); }
        // Any malformed reply (including short arrays) is one failed read; only cancellation propagates.
        catch (Exception ex) when (ex is not OperationCanceledException)
        { return new(ErrorCode.ProtocolMismatch, null, ex.Message); }
    }

    private async Task<KernelResult<IReadOnlyList<DecalObjectInfo>>> ListDecalsCoreAsync(SceneSnapshot scene, CancellationToken ct)
    {
        WorkerResponse response;
        if (scene.ProjectAuthority is { } authority)
        {
            response = await worker.RequestAsync(DecalProtocol.ProjectList, new { sessionId = SessionId, authorityId = authority.AuthorityId, expectedNativeRevision = authority.NativeRevision }, ct);
            if (response.ErrorCode != ErrorCode.Success) return new(response.ErrorCode, null, response.Message);
            if (response.Data is not { ValueKind: JsonValueKind.Object } bound || bound.GetProperty("authorityId").GetGuid() != authority.AuthorityId
                || bound.GetProperty("nativeRevision").GetUInt64() != authority.NativeRevision)
                return new(ErrorCode.ProtocolMismatch, null, "project-decal-list does not match the project authority.");
            var ids = ObjectIds(authority.Summary);
            return new(ErrorCode.Success, DecalRead.List(bound).Select(o => o with { Object = o.ObjectId is { } id && ids.TryGetValue(id, out var index) ? index : null }).ToArray());
        }
        response = await worker.RequestAsync(DecalProtocol.List, new { }, ct);
        if (response.ErrorCode != ErrorCode.Success) return new(response.ErrorCode, null, response.Message);
        return response.Data is { ValueKind: JsonValueKind.Object } data ? new(ErrorCode.Success, DecalRead.List(data)) : new(ErrorCode.ProtocolMismatch, null, "decal-list omitted its result.");
    }

    /// <summary>The decal list of a project after a published edit, from the list of the revision before: only the objects the read-back
    /// says changed are read again (<c>project-decal-list {objectId}</c>; their old text parts when their parts changed) and merged into
    /// the whole list. Null when it cannot be carried (whole read-back, the list before is of another revision, an engine without the
    /// list, a failed read): the caller reads the whole list. Callers hold sceneGate.</summary>
    private async Task<DecalSceneState?> CarryProjectDecalSceneAsync(long revisionBefore, CancellationToken ct)
    {
        var before = DecalScene;
        var now = Document.Snapshot();
        if (before.Revision != revisionBefore || now.Revision == revisionBefore || LastProjectReadDelta is not { Full: false } delta
            || now.ProjectAuthority is not { } authority || !SliceCoreServes(DecalProtocol.ProjectList)) return null;
        try
        {
            var ids = ObjectIds(authority.Summary);
            var read = DecalObjectsToRead(delta).Where(ids.ContainsKey).ToHashSet();
            var fresh = new List<DecalObjectInfo>();
            var parts = new Dictionary<int, IReadOnlyList<DecalTextPart>>(before.TextParts);
            var inspect = SliceCoreServes(DecalProtocol.ProjectInspect);
            foreach (var id in read)
            {
                var response = await worker.RequestAsync(DecalProtocol.ProjectList, new { sessionId = SessionId, authorityId = authority.AuthorityId, expectedNativeRevision = authority.NativeRevision, objectId = id }, ct);
                if (response.ErrorCode != ErrorCode.Success || response.Data is not { ValueKind: JsonValueKind.Object } bound
                    || bound.GetProperty("authorityId").GetGuid() != authority.AuthorityId || bound.GetProperty("nativeRevision").GetUInt64() != authority.NativeRevision) return null;
                fresh.AddRange(DecalRead.List(bound).Where(o => o.ObjectId == id).Select(o => o with { Object = ids[id] }));
                if (!inspect || !delta.ChangedObjectIds.Contains(id)) continue;
                var inspected = await InspectCoreAsync(now, ids[id], null, null, ct);
                if (!inspected.IsSuccess) return null;
                if (inspected.Value!.Count > 0) parts[ids[id]] = inspected.Value; else parts.Remove(ids[id]);
            }
            return new(now.Revision, MergeDecalObjects(before.Objects, read, fresh), parts);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or IndexOutOfRangeException)
        { Diagnostics.AppLog.Warning("decal", "partial decal list read failed, reading the whole list: " + ex.Message); return null; }
    }

    /// <summary>The objects whose decal entries a partial read-back must read again: those whose parts or decal derivation input changed.</summary>
    internal static IReadOnlySet<ulong> DecalObjectsToRead(ProjectReadDelta delta) => delta.ChangedObjectIds.Union(delta.DecalObjectIds).ToHashSet();

    /// <summary>The whole list after reading <paramref name="reread"/> again: their old entries go (an object whose last decal was
    /// deleted has none in <paramref name="read"/>), the read ones come in, every other entry stays.</summary>
    internal static IReadOnlyList<DecalObjectInfo> MergeDecalObjects(IReadOnlyList<DecalObjectInfo> before, IReadOnlySet<ulong> reread, IEnumerable<DecalObjectInfo> read) =>
        before.Where(o => o.ObjectId is not { } id || !reread.Contains(id)).Concat(read).OrderBy(o => o.Object ?? int.MaxValue).ToArray();

    /// <summary>After a published project geometry edit, inside the same gate: the decal list moves to the new revision, so the window's
    /// read after the refresh does not hold the scene gate. A failure leaves the list as it was.</summary>
    private async Task CarryDecalSceneAfterProjectEditAsync(long revisionBefore, CancellationToken ct)
    {
        try { if (await CarryProjectDecalSceneAsync(revisionBefore, ct) is { } carried) Volatile.Write(ref decalScene, carried); }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        { Diagnostics.AppLog.Warning("decal", "decal list not carried: " + ex.Message); }
    }

    /// <summary>Model mode after a decal edit of one object: the list read for that object only, merged into the list of the revision
    /// before. Null when it does not apply (the object count changed, the list before is of another revision): the caller reads the whole
    /// list.</summary>
    private async Task<KernelResult<IReadOnlyList<DecalObjectInfo>>?> ModelDecalListForAsync(long revisionBefore, int? target, bool sameObjects, CancellationToken ct)
    {
        var before = DecalScene;
        if (target is not { } o || !sameObjects || before.Revision != revisionBefore) return null;
        try
        {
            var response = await worker.RequestAsync(DecalProtocol.List, new { @object = o }, ct);
            if (response.ErrorCode != ErrorCode.Success) return new(response.ErrorCode, null, response.Message);
            if (response.Data is not { ValueKind: JsonValueKind.Object } data) return new(ErrorCode.ProtocolMismatch, null, "decal-list omitted its result.");
            var mine = DecalRead.List(data).Where(x => x.Object == o);
            return new(ErrorCode.Success, before.Objects.Where(x => x.Object != o).Concat(mine).OrderBy(x => x.Object ?? int.MaxValue).ToArray());
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or IndexOutOfRangeException)
        { return new(ErrorCode.ProtocolMismatch, null, ex.Message); }
    }

    private static Dictionary<ulong, int> ObjectIds(JsonElement summary)
    {
        var ids = new Dictionary<ulong, int>(); var k = 0;
        foreach (var obj in summary.GetProperty("objects").EnumerateArray()) { ids[obj.GetProperty("id").GetUInt64()] = k++; }
        return ids;
    }
    private static ulong ObjectId(ProjectReadAuthority authority, int objectIndex) => authority.Summary.GetProperty("objects")[objectIndex].GetProperty("id").GetUInt64();

    public Task<KernelResult<IReadOnlyList<DecalTextPart>>> InspectDecalPartsAsync(int objectIndex, ulong? part, string? fontPath, CancellationToken ct = default) =>
        DecalOperation<IReadOnlyList<DecalTextPart>>(async (scene, token) =>
        {
            if (scene.ProjectAuthority is null)
            {
                var ready = await ResyncNativeModelAsync(token); if (!ready.IsSuccess) return new(ready.ErrorCode, null, ready.Message);
            }
            return await InspectCoreAsync(scene, objectIndex, part, fontPath, token);
        }, ct);

    private async Task<KernelResult<IReadOnlyList<DecalTextPart>>> InspectCoreAsync(SceneSnapshot scene, int objectIndex, ulong? part, string? fontPath, CancellationToken ct)
    {
        var request = new JsonObject();
        if (scene.ProjectAuthority is { } authority)
        {
            request["sessionId"] = SessionId.ToString(); request["authorityId"] = authority.AuthorityId.ToString(); request["expectedNativeRevision"] = authority.NativeRevision;
            request["objectId"] = ObjectId(authority, objectIndex);
        }
        else request["object"] = objectIndex;
        if (part is { } p) request["part"] = p;
        if (fontPath is not null) request["fontPath"] = fontPath;
        var response = await worker.RequestAsync(scene.ProjectAuthority is null ? DecalProtocol.Inspect : DecalProtocol.ProjectInspect, request, ct);
        if (response.ErrorCode != ErrorCode.Success) return new(response.ErrorCode, null, response.Message);
        return response.Data is { ValueKind: JsonValueKind.Object } data ? new(ErrorCode.Success, DecalRead.Inspect(data)) : new(ErrorCode.ProtocolMismatch, null, "decal-inspect omitted its result.");
    }

    // ---- effective paint ----

    /// <summary>The effective paint for display: null unless decal-list has objects. Display only: never replayed, imported, committed or
    /// saved. Callers hold sceneGate; failures give null.</summary>
    private async Task<PaintMap?> ReadEffectivePaintAsync(CancellationToken ct)
    {
        if (!SliceCoreServes(DecalProtocol.List)) return null;
        try
        {
            var listed = await worker.RequestAsync(DecalProtocol.List, new { }, ct);
            // A failed list still exports: decal colours must not disappear because the list could not be read. Only a readable, empty objects
            // array means "no decals".
            if (listed.ErrorCode == ErrorCode.Success && listed.Data is { ValueKind: JsonValueKind.Object } data
                && data.TryGetProperty("objects", out var objects) && objects.ValueKind == JsonValueKind.Array && objects.GetArrayLength() == 0) return null;
            return await ExportEffectivePaintAsync(ct);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or InvalidOperationException or KeyNotFoundException) { return null; }
    }

    // Whole-model export of the effective paint: only the multi-colour channel. Callers hold sceneGate.
    private async Task<PaintMap?> ExportEffectivePaintAsync(CancellationToken ct)
    {
        var path = PaintTempPath(".json");
        try
        {
            var exported = await worker.RequestAsync("paint-export", new { objectIndex = -1, volumeIndex = -1, outputPath = path, effective = true }, ct);
            if (exported.ErrorCode != ErrorCode.Success) return null;
            var map = PaintMap.Read(await File.ReadAllBytesAsync(path, ct));
            return map;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException) { return null; }
        finally { TryDelete(path); }
    }

    private async Task<PaintMap?> ReadProjectEffectivePaintAsync(ProjectWorkerOpened owner, IReadOnlyList<(ulong Plate, Func<int, int, (int, int)?> Global)> plates, CancellationToken ct)
    {
        if (!SliceCoreServes(DecalProtocol.ProjectList) || plates.Count == 0) return null;
        try
        {
            var listed = await worker.RequestAsync(DecalProtocol.ProjectList, new { sessionId = SessionId, authorityId = owner.AuthorityId, expectedNativeRevision = owner.NativeRevision }, ct);
            if (listed.ErrorCode == ErrorCode.Success && listed.Data is { ValueKind: JsonValueKind.Object } data
                && data.TryGetProperty("objects", out var objects) && objects.ValueKind == JsonValueKind.Array && objects.GetArrayLength() == 0) return null;
            var effective = PaintMap.Empty;
            foreach (var (plate, global) in plates)
            {
                var output = PaintTempPath(".json");
                try
                {
                    var exported = await worker.RequestAsync("project-paint-export", new ProjectWorkerPaintInput(SessionId, owner.AuthorityId, owner.NativeRevision, plate, output, Effective: true), ct);
                    if (exported.ErrorCode != ErrorCode.Success) return null;
                    var bound = RequireProjectData(exported, owner, plate);
                    if (bound.GetProperty("outputPath").GetString() != output) return null;
                    effective = effective.Union(PaintMap.Read(await File.ReadAllBytesAsync(output, ct)).Remap(global));
                }
                finally { TryDelete(output); }
            }
            return effective;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or InvalidOperationException or KeyNotFoundException or ProjectInputException) { return null; }
    }

    // ---- submitting ----

    public async Task<DecalSendOutcome> SendDecalEditAsync(DecalEditRequest request, string? key, DecalPayloadBuilder payload, CancellationToken ct = default)
    {
        // The decal's object coordinates were computed with the matrices shown: the engine gets them first. The synchronisation and this edit
        // are one submission.
        var revisionBefore = Document.Revision;
        // The synchronisation is not withdrawn with the edit: a newer change sends the same moves again. Its own publishes report the range
        // they moved the document through: only that range, starting at the revision read here, is ours; a failing later round keeps the
        // earlier ones.
        var flushed = await FlushTransformsTrackedAsync(CancellationToken.None);
        (long Before, long After)? ours = flushed.Published is { } range && range.From == revisionBefore ? (range.From, range.To) : null;
        if (!flushed.Result.IsSuccess) return new(flushed.Result, Document.Revision, NotSent: true) { Synchronised = ours, NotPublished = true };
        // The revisions our own synchronisation moved on do not make the request stale (a move keeps object indices); any other change still
        // refuses it.
        if (ours is { } own && request.ComposedRevision == own.Before && Document.Revision == own.After) request = request with { ComposedRevision = own.After };
        var outcome = await (Document.Snapshot().ProjectAuthority is null ? SendModelDecalAsync(request, key, payload, ct) : SendProjectDecalAsync(request, key, payload, ct));
        // Also when the edit itself fails or is withdrawn: the queue must not take our own synchronisation for another change.
        return ours is null ? outcome : outcome with { Synchronised = ours };
    }

    private async Task<DecalSendOutcome> SendModelDecalAsync(DecalEditRequest request, string? key, DecalPayloadBuilder payload, CancellationToken ct)
    {
        var engine = new DecalEngineAnswer();
        var outcome = await SendModelDecalCoreAsync(request, key, payload, ct, engine);
        return outcome.Result.IsSuccess ? outcome : outcome with { NotPublished = engine.Unpublished };
    }

    /// <summary>What the engine answered to the decal edit itself: unpublished until it answers Success (model) or while it has not
    /// answered / answered Cancelled (project, where only a Success answer commits).</summary>
    private sealed class DecalEngineAnswer
    {
        public bool Unpublished { get; set; } = true;
    }

    private async Task<DecalSendOutcome> SendModelDecalCoreAsync(DecalEditRequest request, string? key, DecalPayloadBuilder payload, CancellationToken ct, DecalEngineAnswer engine)
    {
        TaskCompletionSource operation;
        lock (disposeGate)
        {
            if (disposal is not null || lifetime.IsCancellationRequested) return new(new(ErrorCode.WorkerExited), Document.Revision, NotSent: true);
            operation = new(TaskCreationOptions.RunContinuationsAsynchronously); ownedOperations.Add(operation);
        }
        var entered = false; var sent = false; var published = false; string? owned = null;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
            await sceneGate.WaitAsync(linked.Token); entered = true;
            var previous = Document.Snapshot();
            if (IsSlicing) return new(new(ErrorCode.Busy, PaintBusyMessage), previous.Revision, NotSent: true);
            if (previous.ProjectAuthority is not null) return new(new(ErrorCode.Cancelled, "Scene changed before the decal edit."), previous.Revision, NotSent: true);
            // The request names objects by index as of the revision it was composed at; another edit meanwhile may have moved them. Not sent; the
            // panel re-reads.
            if (request.ComposedRevision >= 0 && previous.Revision != request.ComposedRevision) return new(new(ErrorCode.Cancelled, SceneChangedBeforeDecal), previous.Revision, NotSent: true);
            var objectIndex = request.Op == DecalEditOp.Convert || request.Op == DecalEditOp.Create && request.Projected ? request.ObjectIndex : null;
            if (objectIndex is { } target && IsPlateObjectLocked(previous, target)) return new(new(ErrorCode.InvalidArgument, PlateObjectsLocked), previous.Revision, NotSent: true);
            if (request.Op == DecalEditOp.Create && !request.Projected && ReadPlates(previous).ElementAtOrDefault(ActiveIndex(previous))?.Locked == true)
                return new(new(ErrorCode.InvalidArgument, PlateObjectsLocked), previous.Revision, NotSent: true);
            DecalInfo? latest = null;
            if (previous.KernelInputPath is null)
            {
                if (request.Op != DecalEditOp.Create || request.Projected) return new(new(ErrorCode.Cancelled, "Scene changed before the decal edit."), previous.Revision, NotSent: true);
                sent = true; var clear = await worker.RequestAsync(ProjectSaveProtocol.ClearModel, new { }, linked.Token);
                if (clear.ErrorCode != ErrorCode.Success) return new(new(clear.ErrorCode, clear.Message), previous.Revision);
                nativeKernelInputPath = null; nativeObjectFilaments = null; nativePaint = null; nativePaintCurrent = true;
                if (previous.Presets is { } presets)
                {
                    var selected = await worker.RequestAsync("select-presets", presets.Request, linked.Token);
                    if (selected.ErrorCode != ErrorCode.Success) return new(new(selected.ErrorCode, selected.Message), previous.Revision);
                }
                if (previous.ConfigurationJson != "{}")
                {
                    using var config = JsonDocument.Parse(previous.ConfigurationJson);
                    var configured = await worker.RequestAsync("configure", new { configuration = config.RootElement }, linked.Token);
                    if (configured.ErrorCode != ErrorCode.Success) return new(new(configured.ErrorCode, configured.Message), previous.Revision);
                }
            }
            else
            {
                var ready = await ResyncNativeModelAsync(linked.Token); if (!ready.IsSuccess) return new(ready, previous.Revision, NotSent: true);
                if (key is not null)
                {
                    // The list of this very revision is the one already read; otherwise read it.
                    var known = DecalScene;
                    var listed = known.Revision == previous.Revision ? new(ErrorCode.Success, known.Objects) : await ListDecalsAsync(previous, linked.Token);
                    if (!listed.IsSuccess) return new(new(listed.ErrorCode, listed.Message), previous.Revision, NotSent: true);
                    latest = listed.Value!.SelectMany(o => o.Decals).FirstOrDefault(d => d.Key == key);
                }
            }
            if (payload(latest, out var refusal) is not { } edit)
                return new(new(ErrorCode.InvalidArgument, refusal ?? "The decal no longer exists."), previous.Revision, NotSent: true);
            owned = assets.ReserveInput("decal.3mf");
            sent = true;
            // decal-edit is accepted and runs in the background: the queue's cancellation sends cancel {jobId}; the engine answers Cancelled
            // before publishing or completes.
            var requestId = Guid.NewGuid();
            WorkerResponse response;
            using (TrackDecalRequest(requestId)) response = await worker.RequestNativeAsync(DecalProtocol.Edit, DecalPayload.ForModel(edit, owned), requestId, ct);
            if (response.ErrorCode != ErrorCode.Success) { sent = false; return new(new(response.ErrorCode, response.Message), previous.Revision); }
            engine.Unpublished = false;   // committed in the engine: a later failure is a failed read-back, not a withdrawal
            var warnings = DecalRead.Warnings(response.Data);
            var replyObject = response.Data is { ValueKind: JsonValueKind.Object } r && r.TryGetProperty("object", out var ro) && ro.ValueKind == JsonValueKind.Number ? ro.GetInt32() : (int?)null;
            var replyDecal = response.Data is { ValueKind: JsonValueKind.Object } r2 && r2.TryGetProperty("decal", out var rd) && rd.ValueKind == JsonValueKind.Number ? rd.GetUInt64() : (ulong?)null;
            var summary = await worker.RequestAsync("scene", new { }, lifetime.Token);
            if (summary.ErrorCode != ErrorCode.Success || summary.Data is not { ValueKind: JsonValueKind.Object } scene)
                return new(new(summary.ErrorCode == ErrorCode.Success ? ErrorCode.ProtocolMismatch : summary.ErrorCode, summary.Message), previous.Revision);
            // Only the edited object's parts are read again; the others keep their meshes.
            var sameObjects = previous.Geometry is { } shown && shown.Json.GetProperty("objects").GetArrayLength() == scene.GetProperty("objects").GetArrayLength();
            var geometry = await ReadCutModelGeometryAsync(scene, previous.ConfigurationJson, lifetime.Token, sameObjects ? previous.Geometry : null, replyObject);
            // The default export is the base paint (decal colours only in the effective paint).
            var paint = PaintNeedsReference
                ? new KernelResult<PaintMap>(ErrorCode.Success, previous.Paint ?? PaintMap.Empty)
                : await ExportPaintAsync(-1, -1, lifetime.Token);
            if (!paint.IsSuccess || paint.Value is null) return new(new(paint.ErrorCode, paint.Message), previous.Revision);
            // Committed: the read-back is retried once; a failure is reported, not taken as "no decals".
            var after = await ModelDecalListForAsync(previous.Revision, replyObject, sameObjects, lifetime.Token)
                ?? await ListDecalsAsync(previous with { ProjectAuthority = null }, lifetime.Token);
            if (!after.IsSuccess) after = await ListDecalsAsync(previous with { ProjectAuthority = null }, lifetime.Token);
            var list = after.IsSuccess ? after.Value! : [];
            // Unknown decals (read-back failed) still export the effective paint, so a new colour decal shows at once.
            var effective = !after.IsSuccess || list.Count > 0 ? await ExportEffectivePaintAsync(lifetime.Token) : null;
            var filaments = CutFilaments(null, scene, -1);
            // The engine hashed the file after writing it; an older engine does not say.
            string sha;
            if (response.Data is { ValueKind: JsonValueKind.Object } written && written.TryGetProperty("ownedSha256", out var digest) && digest.GetString() is { Length: 64 } hex) sha = hex;
            else { await using var stream = File.OpenRead(owned); sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, lifetime.Token)); }
            assets.CompleteOutput(owned); var identity = new ProjectPipelineIdentity(SessionId, Guid.NewGuid(), previous.Revision, sha);
            if (!Document.TryPublish(previous.Revision, () =>
            {
                Document.EditModelGeometry(owned, geometry, identity, filaments, paint.Value.IsEmpty ? null : paint.Value, effective);
                nativeKernelInputPath = owned; nativeObjectFilaments = filaments; nativePaint = paint.Value.IsEmpty ? null : paint.Value; nativePaintCurrent = true;
                Volatile.Write(ref nativeModelDiverged, false); published = true;
            })) return new(new(ErrorCode.Cancelled, "Scene changed while editing the decal."), Document.Revision);
            var revision = Document.Revision;
            var decal = request.Op == DecalEditOp.Delete ? null
                : list.SelectMany(o => o.Decals).FirstOrDefault(d => key is not null ? d.Key == key : d.Decal == replyDecal && replyDecal is not null);
            if (after.IsSuccess && await CommittedTextPartsAsync(previous, Document.Snapshot(), request, lifetime.Token) is { } textParts)
                Volatile.Write(ref decalScene, new(revision, list, textParts));
            if (request.Op == DecalEditOp.Create && !request.Projected && replyObject is { } made) SelectObjects([made]);
            // The new decal is the reply's session id in the list of this very revision; without that list it stays unresolved.
            if (decal is null && request.Op is DecalEditOp.Create or DecalEditOp.Convert)
                return new(new(ErrorCode.Success, DecalTexts.ReadBackPending), revision, after.IsSuccess ? list : null, null, warnings) { Unresolved = true, ReplyDecal = replyDecal };
            return new(new(ErrorCode.Success), revision, list, decal, warnings);
        }
        catch (ProjectInputException ex) { return new(new(ex.ErrorCode, ex.Message), Document.Revision); }
        catch (OperationCanceledException) { return new(new(ct.IsCancellationRequested ? ErrorCode.Cancelled : ErrorCode.WorkerExited), Document.Revision); }
        catch (ObjectDisposedException ex) { return new(new(ErrorCode.WorkerExited, ex.Message), Document.Revision); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(new(ErrorCode.IoError, ex.Message), Document.Revision); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or ArgumentException)
        { return new(new(ErrorCode.ProtocolMismatch, ex.Message), Document.Revision); }
        finally
        {
            if (!published) { if (sent) Volatile.Write(ref nativeModelDiverged, true); if (owned is not null) try { assets.Release(owned); } catch (IOException) { } }
            if (entered) sceneGate.Release(); lock (disposeGate) ownedOperations.Remove(operation); operation.TrySetResult();
        }
    }

    private async Task<DecalSendOutcome> SendProjectDecalAsync(DecalEditRequest request, string? key, DecalPayloadBuilder payload, CancellationToken ct)
    {
        var start = Document.Snapshot();
        if (start.ProjectAuthority is not { } startAuthority) return new(new(ErrorCode.InvalidArgument, "No complete project is loaded."), start.Revision, NotSent: true);
        if (request.ComposedRevision >= 0 && start.Revision != request.ComposedRevision) return new(new(ErrorCode.Cancelled, SceneChangedBeforeDecal), start.Revision, NotSent: true);
        var known = DecalScene;
        var listed = known.Revision == start.Revision ? new(ErrorCode.Success, known.Objects)
            : await DecalOperation<IReadOnlyList<DecalObjectInfo>>((scene, token) => ListDecalsAsync(scene, token), ct);
        if (!listed.IsSuccess) return new(new(listed.ErrorCode, listed.Message), start.Revision, NotSent: true);
        var latestObject = key is null ? null : listed.Value!.FirstOrDefault(o => o.Decals.Any(d => d.Key == key));
        var latest = latestObject?.Decals.First(d => d.Key == key);
        var objectIndex = request.Op == DecalEditOp.Convert || request.Op == DecalEditOp.Create && request.Projected ? request.ObjectIndex
            : request.Op == DecalEditOp.Create ? null : latestObject?.Object;
        if (payload(latest, out var refusal) is not { } edit)
            return new(new(ErrorCode.InvalidArgument, refusal ?? "The decal no longer exists."), start.Revision, NotSent: true);
        IReadOnlyList<DecalWarningInfo> warnings = [];
        KernelResult<IReadOnlyList<DecalObjectInfo>>? after = null;
        IReadOnlyDictionary<int, IReadOnlyList<DecalTextPart>>? textParts = null;
        long revision = start.Revision;
        // Accepted and cancellable: sent with RequestNativeAsync under this id; the queue's cancellation becomes cancel {jobId}.
        var requestId = Guid.NewGuid();
        using var tracked = TrackDecalRequest(requestId);
        var engine = new DecalEngineAnswer();
        var result = await ChangeWithRestorePointsAsync((scene, authority) =>
        {
            if (authority.NativeRevision != startAuthority.NativeRevision || scene.Revision != start.Revision)
                return (null, null, new(ErrorCode.Cancelled, "Scene changed before the decal edit."));
            var plates = ReadPlates(scene);
            if (objectIndex is { } o && plates.Where(p => p.Members.Any(m => m.ObjectIndex == o)).Any(p => p.Locked)) return (null, null, new(ErrorCode.InvalidArgument, PlateObjectsLocked));
            if (DecalPlate(plates, ActiveIndex(scene), objectIndex) is not { } plate) return (null, null, new(ErrorCode.InvalidArgument, DecalTexts.SelectTarget));
            if (objectIndex is null && plates.FirstOrDefault(p => p.EntityId == plate)?.Locked == true) return (null, null, new(ErrorCode.InvalidArgument, PlateObjectsLocked));
            ulong? objectId = edit.ContainsKey("object") && objectIndex is { } index ? ObjectId(authority, index) : null;
            return (DecalProtocol.ProjectEdit, DecalPayload.ForProject(edit, SessionId, authority.AuthorityId, authority.NativeRevision, scene.Revision, checked(scene.Revision + 1), plate, objectId), null);
        }, rebaseline: false, ct, reprojectGeometry: true, requestId: requestId, onReply: reply => engine.Unpublished = reply.ErrorCode == ErrorCode.Cancelled,
            onPublished: (response, _) => warnings = DecalRead.Warnings(response.Data),
            // Still inside the gate, at the revision just published: no other commit lies between the list before and this one. Retried once.
            afterPublishedAsync: async token =>
            {
                revision = Document.Revision;
                // The list was carried to this revision reading only the edited object: use it.
                if (DecalScene is { } carried && carried.Revision == revision)
                {
                    after = new(ErrorCode.Success, carried.Objects); textParts = carried.TextParts;
                    return;
                }
                textParts = await CommittedTextPartsAsync(start, Document.Snapshot(), request, token);
                // The edit is committed and published: a read-back failure must not turn it into a failed result.
                try
                {
                    after = await ListDecalsAsync(Document.Snapshot(), token);
                    if (!after.IsSuccess) after = await ListDecalsAsync(Document.Snapshot(), token);
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or IOException or FormatException)
                { after = new(ErrorCode.ProtocolMismatch, null, ex.Message); }
            });
        if (!result.IsSuccess) return new(result, Document.Revision) { NotPublished = engine.Unpublished };
        var read = after is { IsSuccess: true };
        var list = read ? after!.Value! : [];
        DecalInfo? decal = null;
        if (request.Op != DecalEditOp.Delete)
            decal = key is not null ? list.SelectMany(o => o.Decals).FirstOrDefault(d => d.Key == key)
                : list.SelectMany(o => o.Decals).Where(d => !listed.Value!.SelectMany(x => x.Decals).Any(x => x.Key == d.Key)).ToArray() is { Length: 1 } added ? added[0] : null;
        if (read && textParts is not null) Volatile.Write(ref decalScene, new(revision, list, textParts));
        if (decal is null && request.Op is DecalEditOp.Create or DecalEditOp.Convert)
            return new(new(ErrorCode.Success, DecalTexts.ReadBackPending), revision, read ? list : null, null, warnings)
                { Unresolved = true, PriorKeys = listed.Value!.SelectMany(o => o.Decals).Select(d => d.Key).ToHashSet() };
        if (request.Op == DecalEditOp.Create && !request.Projected && list.FirstOrDefault(o => o.Decals.Any(d => d.Key == decal?.Key))?.Object is { } made) SelectObjects([made]);
        return new(result, revision, list, decal, warnings);
    }

    private async Task<KernelResult<T>> DecalOperation<T>(Func<SceneSnapshot, CancellationToken, Task<KernelResult<T>>> body, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return new(ErrorCode.Cancelled, default);
        TaskCompletionSource operation;
        lock (disposeGate)
        {
            if (disposal is not null || lifetime.IsCancellationRequested) return new(ErrorCode.WorkerExited, default);
            operation = new(TaskCreationOptions.RunContinuationsAsynchronously); ownedOperations.Add(operation);
        }
        var entered = false;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
            await sceneGate.WaitAsync(linked.Token); entered = true;
            return await body(Document.Snapshot(), linked.Token);
        }
        catch (OperationCanceledException) { return new(ct.IsCancellationRequested ? ErrorCode.Cancelled : ErrorCode.WorkerExited, default); }
        catch (ObjectDisposedException) { return new(ErrorCode.WorkerExited, default); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, default, ex.Message); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or InvalidDataException or FormatException)
        { return new(ErrorCode.ProtocolMismatch, default, ex.Message); }
        finally
        {
            if (entered) sceneGate.Release();
            lock (disposeGate) ownedOperations.Remove(operation);
            operation.TrySetResult();
        }
    }
}
