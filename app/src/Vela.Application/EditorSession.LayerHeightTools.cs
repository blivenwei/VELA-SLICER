using System.Security.Cryptography;
using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;
public sealed partial class EditorSession
{
    public Task<KernelResult> ApplyLayerHeightAsync(double quality, int smoothing, bool reset, CancellationToken ct = default)
    {
        if (!double.IsFinite(quality) || quality < 0 || quality > 1 || smoothing < 0 || smoothing > 10)
            return Task.FromResult(new KernelResult(ErrorCode.InvalidArgument, "Invalid layer-height detail or smoothing."));
        if (Document.Snapshot().ProjectAuthority is null) return ApplyModelLayerHeightAsync(quality, smoothing, reset, ct);
        return ChangeWithRestorePointsAsync((scene, authority) =>
        {
            var target = CutTarget(scene, Selection);
            if (target is not { } selected) return (null, null, new(ErrorCode.InvalidArgument, CutSingleInstanceOnly));
            if (IsPlateObjectLocked(scene, selected.Object)) return (null, null, new(ErrorCode.InvalidArgument, PlateObjectsLocked));
            var obj = authority.Summary.GetProperty("objects")[selected.Object];
            return ("layer-height-project", new ProjectLayerHeightInput(SessionId, authority.AuthorityId, authority.NativeRevision,
                scene.Revision, checked(scene.Revision + 1), obj.GetProperty("id").GetUInt64(),
                JsonSerializer.SerializeToElement(new { quality, smoothing, reset })), null);
        }, rebaseline: false, ct, reprojectGeometry: true);
    }
    private async Task<KernelResult> ApplyModelLayerHeightAsync(double quality, int smoothing, bool reset, CancellationToken ct)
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
            await sceneGate.WaitAsync(linked.Token); entered = true;
            if (IsSlicing) return new(ErrorCode.Busy);
            var previous = Document.Snapshot();
            if (previous.ProjectAuthority is not null) return new(ErrorCode.Cancelled, "Scene changed before editing layer height.");
            var target = CutTarget(previous, Selection);
            if (target is not { } selected || previous.KernelInputPath is null) return new(ErrorCode.InvalidArgument, CutSingleInstanceOnly);
            if (IsPlateObjectLocked(previous, selected.Object)) return new(ErrorCode.InvalidArgument, PlateObjectsLocked);
            var synced = await ResyncNativeModelAsync(linked.Token);
            if (!synced.IsSuccess) return synced;
            owned = assets.ReserveInput("layer-height.3mf");
            sent = true;
            var response = await worker.RequestNativeAsync("layer-height-model", new { @object = selected.Object, quality, smoothing, reset, ownedPath = owned }, Guid.NewGuid(), linked.Token);
            if (response.ErrorCode != ErrorCode.Success) { sent = false; return new(response.ErrorCode, response.Message); }
            // Once native has committed, finish its readback even if the caller cancels.
            var summary = await worker.RequestAsync("scene", new { }, lifetime.Token);
            if (summary.ErrorCode != ErrorCode.Success || summary.Data is not { ValueKind: JsonValueKind.Object } scene)
                return new(summary.ErrorCode == ErrorCode.Success ? ErrorCode.ProtocolMismatch : summary.ErrorCode, summary.Message);
            var geometry = await ReadCutModelGeometryAsync(scene, previous.ConfigurationJson, lifetime.Token);
            // A standalone SliceCore does not export paint; the layer profile leaves geometry and paint unchanged, so the Document's paint stays.
            var paint = PaintNeedsReference
                ? new KernelResult<PaintMap>(ErrorCode.Success, previous.Paint ?? PaintMap.Empty)
                : await ExportPaintAsync(-1, -1, lifetime.Token);
            if (!paint.IsSuccess || paint.Value is null) return new(paint.ErrorCode, paint.Message);
            var effective = await ReadEffectivePaintAsync(lifetime.Token);
            var oldCount = previous.Geometry!.Json.GetProperty("objects").GetArrayLength();
            var newCount = scene.GetProperty("objects").GetArrayLength();
            if (newCount != oldCount) return new(ErrorCode.ProtocolMismatch, "Layer-height editing changed the object count.");
            var filaments = previous.ObjectFilaments;
            string sha;
            await using (var stream = File.OpenRead(owned)) sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, lifetime.Token));
            assets.CompleteOutput(owned);
            var identity = new ProjectPipelineIdentity(SessionId, Guid.NewGuid(), previous.Revision, sha);
            if (!Document.TryPublish(previous.Revision, () =>
            {
                Document.EditModelGeometry(owned, geometry, identity, filaments, paint.Value.IsEmpty ? null : paint.Value, effective);
                nativeKernelInputPath = owned; nativeObjectFilaments = filaments;
                nativePaint = paint.Value.IsEmpty ? null : paint.Value; nativePaintCurrent = true;
                Volatile.Write(ref nativeModelDiverged, false); published = true;
            })) return new(ErrorCode.Cancelled, "Scene changed while editing layer height.");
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

}
