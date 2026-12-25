using System.Security.Cryptography;
using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

// "Fix model": the engine repairs the selected objects (every volume) or parts through the Windows 3D printing repair service in its own
// worker process, on a dedicated multithreaded-apartment thread. One undo step; a cancel changes nothing. Model mode publishes like the
// reload, complete projects use restore points.
public sealed partial class EditorSession
{
    internal const string RepairSourceName = "repair-volumes.3mf";
    public const string NothingToRepair = "Nothing selected to repair.";

    /// <summary>The row is offered on this system (the Windows 10 repair service, 10.0.10240 or later).</summary>
    public static bool RepairShown => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 10240);

    public bool RepairServed => Document.Snapshot() is var s && s.Geometry is not null
        && EngineServes(s.ProjectAuthority is null ? ModelRepairProtocol.Command : ModelRepairProtocol.ProjectCommand);

    /// <summary>A selection exists, the engine serves the command and nothing is slicing.</summary>
    public bool CanRepair => RepairShown && RepairServed && !IsSlicing && !Selection.IsEmpty;

    /// <summary>The names the busy card lists: the selected parts when the first item is a part, else the selected objects (distinct,
    /// in index order).</summary>
    public IReadOnlyList<string> RepairNames()
    {
        if (SelectionObjects(Document.Snapshot()) is not { } objects) return [];
        var items = Selection.Items;
        if (items.Length == 0) return [];
        static string Name(JsonElement e) => e.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : "";
        if (items[0].VolumeIndex >= 0)
            return [.. items.Where(x => x.VolumeIndex >= 0 && x.VolumeIndex < VolumeCount(objects, x.ObjectIndex)).Select(x => (x.ObjectIndex, x.VolumeIndex)).Distinct()
                .Select(x => Name(objects[x.ObjectIndex].GetProperty("volumes")[x.VolumeIndex]))];
        return [.. items.Select(x => x.ObjectIndex).Where(o => o >= 0 && o < objects.GetArrayLength()).Distinct().Order().Select(o => Name(objects[o]))];
    }

    /// <summary>The engine's repair progress, 0..99 (it reports once a part's mesh is back and while it maps the paint onto it).</summary>
    public event Action<double>? RepairProgress;

    /// <summary>Repairs the selection (one request, one undo step); lists the repaired and failed names.</summary>
    public Task<KernelResult<RepairOutcome>> RepairAsync(CancellationToken ct = default) => RepairSelectionAsync(Selection, ct);

    /// <summary>Repairs what <paramref name="selection"/> names: the scene's selection, or the parts a cut left open
    /// (<see cref="RepairPartsAsync"/>).</summary>
    private async Task<KernelResult<RepairOutcome>> RepairSelectionAsync(SceneSelection selection, CancellationToken ct)
    {
        double last = -1;
        var gate = new object();
        void Progress(WorkerResponse frame)
        {
            if (frame.Message is not (ModelRepairProtocol.Command or ModelRepairProtocol.ProjectCommand) || frame.Data is not { ValueKind: JsonValueKind.Object } data
                || !data.TryGetProperty("percent", out var field) || !field.TryGetDouble(out var percent) || !double.IsFinite(percent)) return;
            lock (gate) { percent = Math.Clamp(percent, 0, 99); if (percent <= last) return; last = percent; RepairProgress?.Invoke(percent); }
        }
        worker.Progress += Progress;
        try { return await RepairCoreAsync(selection, ct); }
        finally { worker.Progress -= Progress; }
    }

    private async Task<KernelResult<RepairOutcome>> RepairCoreAsync(SceneSelection selection, CancellationToken ct)
    {
        if (selection.IsEmpty) return new(ErrorCode.InvalidArgument, null, NothingToRepair);
        if (selection.Items.Length > ModelRepairProtocol.MaximumTargets) return new(ErrorCode.InvalidArgument, null, "Too many items to repair at once.");
        if (!RepairShown) return new(ErrorCode.Unsupported, null, "Only Windows 10 is supported.");
        try
        {
            if (Document.Snapshot().ProjectAuthority is null) return await RepairModelAsync(selection, ct);
            RepairOutcome outcome = RepairOutcome.None;
            var result = await ChangeWithRestorePointsAsync((scene, authority) =>
            {
                var objects = authority.Summary.GetProperty("objects");
                object? Entry(SelectionItem x)
                {
                    if (x.ObjectIndex < 0 || x.ObjectIndex >= objects.GetArrayLength()) return null;
                    var obj = objects[x.ObjectIndex];
                    var instances = obj.GetProperty("instances");
                    var volumes = obj.GetProperty("volumes");
                    if (x.InstanceIndex >= instances.GetArrayLength() || x.VolumeIndex >= volumes.GetArrayLength()) return null;
                    return new
                    {
                        objectId = obj.GetProperty("id").GetUInt64(),
                        instanceId = x.InstanceIndex < 0 ? 0UL : instances[x.InstanceIndex].GetProperty("id").GetUInt64(),
                        volumeId = x.VolumeIndex < 0 ? 0UL : volumes[x.VolumeIndex].GetProperty("id").GetUInt64(),
                    };
                }
                var targets = selection.Items.Select(Entry).ToArray();
                if (targets.Contains(null)) return (null, null, new(ErrorCode.InvalidArgument, "Repair target outside model"));
                return (ModelRepairProtocol.ProjectCommand, new ProjectRepairVolumesInput(SessionId, authority.AuthorityId, authority.NativeRevision,
                    scene.Revision, checked(scene.Revision + 1), JsonSerializer.SerializeToElement(targets)), null);
            }, rebaseline: false, ct, reprojectGeometry: true, onReply: reply => outcome = ModelRepairProtocol.Outcome(reply.Data));
            return result.IsSuccess ? new(ErrorCode.Success, outcome) : new(result.ErrorCode, null, result.Message);
        }
        catch (OperationCanceledException) { return new(ct.IsCancellationRequested ? ErrorCode.Cancelled : ErrorCode.WorkerExited, null); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, null, ex.Message); }
    }

    // Model mode: native repairs its live model and writes the owned assets; the readback is published with that file as one step. Nothing
    // repaired: nothing is published.
    private async Task<KernelResult<RepairOutcome>> RepairModelAsync(SceneSelection selection, CancellationToken ct)
    {
        TaskCompletionSource operation;
        lock (disposeGate)
        {
            if (disposal is not null || lifetime.IsCancellationRequested) return new(ErrorCode.WorkerExited, null);
            operation = new(TaskCreationOptions.RunContinuationsAsynchronously); ownedOperations.Add(operation);
        }
        var entered = false; var sent = false; var published = false; string? owned = null;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
            await sceneGate.WaitAsync(linked.Token); entered = true;
            if (IsSlicing) return new(ErrorCode.Busy, null);
            var previous = Document.Snapshot();
            if (previous.ProjectAuthority is not null) return new(ErrorCode.Cancelled, null, "Scene changed before the repair.");
            if (previous.Geometry is null || previous.KernelInputPath is null) return new(ErrorCode.InvalidArgument, null, "No model loaded.");
            if (!EngineServes(ModelRepairProtocol.Command)) return new(ErrorCode.Unsupported, null, "This engine does not repair models.");
            // A standalone SliceCore that cannot export paint would leave the Document's paint indexed against the old meshes.
            if (PaintNeedsReference && previous.Paint is { IsEmpty: false }) return new(ErrorCode.Unsupported, null, PaintedTopologyUnsupported);
            var synced = await ResyncNativeModelAsync(linked.Token);
            if (!synced.IsSuccess) return new(synced.ErrorCode, null, synced.Message);
            owned = assets.ReserveInput(RepairSourceName);
            sent = true;
            var response = await worker.RequestNativeAsync(ModelRepairProtocol.Command, new
            {
                targets = selection.Items.Select(x => new { @object = x.ObjectIndex, instance = x.InstanceIndex, volume = x.VolumeIndex }).ToArray(),
                ownedPath = owned,
            }, Guid.NewGuid(), linked.Token);
            // Native is atomic: on an error reply (or a cancel before it published) the live model is unchanged and no file is left.
            if (response.ErrorCode != ErrorCode.Success) { sent = false; return new(response.ErrorCode, null, response.Message); }
            var outcome = ModelRepairProtocol.Outcome(response.Data);
            if (!outcome.Changed) { sent = false; return new(ErrorCode.Success, outcome); }
            // Once native has committed, finish its readback even if the caller cancels.
            var summary = await worker.RequestAsync("scene", new { }, lifetime.Token);
            if (summary.ErrorCode != ErrorCode.Success || summary.Data is not { ValueKind: JsonValueKind.Object } scene)
                return new(summary.ErrorCode == ErrorCode.Success ? ErrorCode.ProtocolMismatch : summary.ErrorCode, null, summary.Message);
            var touched = selection.Items.Select(x => x.ObjectIndex).Distinct().ToArray();
            var geometry = await ReadCutModelGeometryAsync(scene, previous.ConfigurationJson, lifetime.Token, touched.Length == 1 ? previous.Geometry : null,
                touched.Length == 1 ? touched[0] : null);
            var paint = PaintNeedsReference
                ? new KernelResult<PaintMap>(ErrorCode.Success, PaintMap.Empty)
                : await ExportPaintAsync(-1, -1, lifetime.Token);
            if (!paint.IsSuccess || paint.Value is null) return new(paint.ErrorCode, null, paint.Message);
            var effective = await ReadEffectivePaintAsync(lifetime.Token);
            var filaments = CutFilaments(null, scene, -1);
            string sha;
            sha = await OwnedSha256Async(response, owned, lifetime.Token);
            assets.CompleteOutput(owned);
            var identity = new ProjectPipelineIdentity(SessionId, Guid.NewGuid(), previous.Revision, sha);
            if (!Document.TryPublish(previous.Revision, () =>
            {
                Document.EditModelGeometry(owned, geometry, identity, filaments, paint.Value.IsEmpty ? null : paint.Value, effective);
                nativeKernelInputPath = owned; nativeObjectFilaments = filaments;
                nativePaint = paint.Value.IsEmpty ? null : paint.Value; nativePaintCurrent = true;
                Volatile.Write(ref nativeModelDiverged, false); published = true;
            })) return new(ErrorCode.Cancelled, null, "Scene changed during the repair.");
            return new(ErrorCode.Success, outcome);
        }
        catch (ProjectInputException ex) { return new(ex.ErrorCode, null, ex.Message); }
        catch (OperationCanceledException) { return new(ct.IsCancellationRequested ? ErrorCode.Cancelled : ErrorCode.WorkerExited, null); }
        catch (ObjectDisposedException ex) { return new(ErrorCode.WorkerExited, null, ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, null, ex.Message); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        { return new(ErrorCode.ProtocolMismatch, null, ex.Message); }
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
}
