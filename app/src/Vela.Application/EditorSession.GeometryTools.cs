using System.Security.Cryptography;
using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;
public sealed partial class EditorSession
{
    public string? GeometryToolsUnavailableReason(string operation) => GeometryToolsUnavailableReason(operation, null);

    public string? GeometryToolsUnavailableReason(string operation, int? objectIndex)
    {
        var scene=Document.Snapshot();var target=objectIndex is { } explicitObject?SingleInstanceTarget(scene,explicitObject):CutTarget(scene,Selection);
        if(target is not { } selected)return "Topology tools require one whole object with one instance.";
        if(IsPlateObjectLocked(scene,selected.Object))return PlateObjectsLocked;
        var obj=scene.Geometry!.Json.GetProperty("objects")[selected.Object];
        var parts=obj.GetProperty("volumes");
        foreach(var part in parts.EnumerateArray())
            if(part.GetProperty("type").GetInt32()!=0)return "Topology tools require ordinary solid parts, without modifiers or negative volumes.";
        if(operation=="boolean"&&parts.GetArrayLength()!=2)return "Boolean requires exactly two ordinary parts in one object.";
        return null;
    }
    public async Task<KernelResult> ApplyGeometryToolAsync(string operation, int a = 0, int b = 1, int triangles = 10000, CancellationToken ct = default)
        => await ApplyGeometryToolAsync(operation, a, b, triangles, null, ct);

    /// <summary>Simplifies part <paramref name="volume"/> of object <paramref name="objectIndex"/> to <paramref name="triangles"/> triangles
    /// whatever is selected. One undo step.</summary>
    public Task<KernelResult> SimplifyPartAsync(int objectIndex, int volume, int triangles, CancellationToken ct = default)
        => ApplyGeometryToolAsync("simplify", volume, 1, triangles, objectIndex, ct);

    private async Task<KernelResult> ApplyGeometryToolAsync(string operation, int a, int b, int triangles, int? objectIndex, CancellationToken ct)
    {
        var options = JsonSerializer.SerializeToElement(new { operation, a, b, triangles });
        if (!GeometryToolsProtocol.ValidOptions(options)) return new KernelResult(ErrorCode.InvalidArgument, "Invalid geometry operation or parameters.");
        var oldCount = Document.Snapshot().Geometry?.Json.GetProperty("objects").GetArrayLength() ?? 0;
        if (Document.Snapshot().ProjectAuthority is null) return await GeometryModelAsync(operation,a,b,triangles,objectIndex,ct);
        var result = await ChangeWithRestorePointsAsync((scene, authority) =>
            {
                var target = objectIndex is { } explicitObject ? SingleInstanceTarget(scene, explicitObject) : CutTarget(scene, Selection);
                if (target is not { } selected) return (null, null, new(ErrorCode.InvalidArgument, "Topology tools require one whole object with one instance."));
                if (IsPlateObjectLocked(scene, selected.Object)) return (null, null, new(ErrorCode.InvalidArgument, PlateObjectsLocked));
                var obj = authority.Summary.GetProperty("objects")[selected.Object];
                return ("project-geometry-tools", new ProjectGeometryToolsInput(SessionId,authority.AuthorityId,authority.NativeRevision,
                    scene.Revision,checked(scene.Revision+1),obj.GetProperty("id").GetUInt64(),obj.GetProperty("instances")[selected.Instance].GetProperty("id").GetUInt64(),options), null);
            }, rebaseline:false,ct,reprojectGeometry:true);
        if (result.IsSuccess && operation == "splitObjects" && Document.Snapshot().Geometry is { } geometry)
            SelectObjects(Enumerable.Range(Math.Max(0,oldCount-1),geometry.Json.GetProperty("objects").GetArrayLength()-oldCount+1));
        return result;
    }
    private async Task<KernelResult> GeometryModelAsync(string operationName, int a, int b, int triangles, int? objectIndex, CancellationToken ct)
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
            if (previous.ProjectAuthority is not null) return new(ErrorCode.Cancelled, "Scene changed before the topology edit.");
            var target = objectIndex is { } explicitObject ? SingleInstanceTarget(previous, explicitObject) : CutTarget(previous, Selection);
            if (target is not { } selected || previous.KernelInputPath is null) return new(ErrorCode.InvalidArgument, "Topology tools require one whole object with one instance.");
            if (IsPlateObjectLocked(previous, selected.Object)) return new(ErrorCode.InvalidArgument, PlateObjectsLocked);
            // A standalone SliceCore keeps paint in its session but cannot export it: a painted scene would come back with paint indexed
            // against the old topology, so refuse it.
            if (PaintNeedsReference && previous.Paint is { IsEmpty: false }) return new(ErrorCode.Unsupported, PaintedTopologyUnsupported);
            var synced = await ResyncNativeModelAsync(linked.Token);
            if (!synced.IsSuccess) return synced;
            owned = assets.ReserveInput("geometry.3mf");
            sent = true;
            var response = await worker.RequestNativeAsync("geometry-tools", new { @object = selected.Object, instance = selected.Instance,
                operation = operationName, a, b, triangles, ownedPath = owned }, Guid.NewGuid(), linked.Token);
            if (response.ErrorCode != ErrorCode.Success) { sent = false; return new(response.ErrorCode, response.Message); }
            // Once native has committed, finish its readback even if the caller cancels.
            var summary = await worker.RequestAsync("scene", new { }, lifetime.Token);
            if (summary.ErrorCode != ErrorCode.Success || summary.Data is not { ValueKind: JsonValueKind.Object } scene)
                return new(summary.ErrorCode == ErrorCode.Success ? ErrorCode.ProtocolMismatch : summary.ErrorCode, summary.Message);
            var geometry = await ReadCutModelGeometryAsync(scene, previous.ConfigurationJson, lifetime.Token);
            var paint = PaintNeedsReference
                ? new KernelResult<PaintMap>(ErrorCode.Success, PaintMap.Empty)
                : await ExportPaintAsync(-1, -1, lifetime.Token);
            if (!paint.IsSuccess || paint.Value is null) return new(paint.ErrorCode, paint.Message);
            var effective = await ReadEffectivePaintAsync(lifetime.Token);
            var oldCount = previous.Geometry!.Json.GetProperty("objects").GetArrayLength();
            var newCount = scene.GetProperty("objects").GetArrayLength();
            if (newCount < oldCount) return new(ErrorCode.ProtocolMismatch, "Geometry operation returned invalid object count.");
            var filaments = CutFilaments(null, scene, -1);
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
            })) return new(ErrorCode.Cancelled, "Scene changed during the topology edit.");
            SelectObjects(operationName == "splitObjects" ? Enumerable.Range(oldCount - 1, newCount - oldCount + 1) : [selected.Object]);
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

    private static (int Object, int Instance)? SingleInstanceTarget(SceneSnapshot snapshot, int objectIndex)
    {
        if (snapshot.Geometry?.Json is not { } json || !json.TryGetProperty("objects", out var objects) || objectIndex < 0 || objectIndex >= objects.GetArrayLength()) return null;
        return objects[objectIndex].GetProperty("instances").GetArrayLength() == 1 ? (objectIndex, 0) : null;
    }
}
