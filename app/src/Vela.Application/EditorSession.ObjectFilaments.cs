using System.Globalization;
using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

// Per-object / per-part filament. The Document records the assignment map (undoable with the recoloured geometry); native receives it
// through "object-config". Every native re-import loses it, so the slice request, the resync and Worker recovery replay the Document map.
public sealed partial class EditorSession
{
    internal const string ProjectObjectFilamentUnsupported = "完整 3MF 工程模式暂不支持按对象或零件指定耗材。";
    // Assignments the live native model holds; differs from the Document after undo/redo. Guarded by sceneGate.
    private ObjectFilamentMap? nativeObjectFilaments;

    /// <summary>Assigns filament (1-based) to an object (volumeIndex -1) or a part; on a part 0 means "follows the object". Model-mode
    /// scenes only; the upper bound is the native filament count.</summary>
    public async Task<KernelResult> SetObjectFilamentAsync(int objectIndex, int volumeIndex, int filament, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return new(ErrorCode.Cancelled);
        TaskCompletionSource operation;
        lock (disposeGate)
        {
            if (disposal is not null || lifetime.IsCancellationRequested) return new(ErrorCode.WorkerExited);
            operation = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ownedOperations.Add(operation);
        }
        var entered = false;
        var sent = false;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
            await sceneGate.WaitAsync(linked.Token); entered = true;
            if (IsSlicing) return new(ErrorCode.Busy);
            var previous = Document.Snapshot();
            if (previous.ProjectAuthority is { } authority) return await SetProjectObjectFilamentAsync(previous, authority, objectIndex, volumeIndex, filament);
            if (previous.KernelInputPath is null || previous.Geometry is null) return new(ErrorCode.InvalidArgument, "No model loaded.");
            var objects = previous.Geometry.Json.GetProperty("objects");
            if (objectIndex < 0 || objectIndex >= objects.GetArrayLength()) return new(ErrorCode.InvalidArgument, "Object index outside the scene.");
            if (volumeIndex < -1 || volumeIndex >= objects[objectIndex].GetProperty("volumes").GetArrayLength())
                return new(ErrorCode.InvalidArgument, "Part index outside the object.");
            if (filament < (volumeIndex < 0 ? 1 : 0)) return new(ErrorCode.InvalidArgument, "Filament must be 1 or more (0 = follow the object, parts only).");
            var map = previous.ObjectFilaments ?? ObjectFilamentMap.Empty;
            if (map.Get(objectIndex, volumeIndex) == filament) return new(ErrorCode.Success);
            var resynced = await ResyncNativeModelAsync(linked.Token);
            if (!resynced.IsSuccess) return resynced;
            sent = true;
            var response = await worker.RequestAsync("object-config", new { objectIndex, volumeIndex,
                config = new Dictionary<string, string> { ["extruder"] = filament.ToString(CultureInfo.InvariantCulture) } }, linked.Token);
            // Native rejects atomically: the live model is unchanged on any error reply.
            if (response.ErrorCode != ErrorCode.Success) { sent = false; return new(response.ErrorCode, response.Message); }
            if (response.Data is not { ValueKind: JsonValueKind.Object } summary)
            { Volatile.Write(ref nativeModelDiverged, true); return new(ErrorCode.ProtocolMismatch, "Missing native scene summary."); }
            var next = map.With(objectIndex, volumeIndex, filament);
            var geometry = RecolorGeometry(previous.Geometry, summary, previous.ConfigurationJson);
            if (!Document.TryPublish(previous.Revision, () => Document.SetObjectFilaments(next, geometry)))
            { Volatile.Write(ref nativeModelDiverged, true); return new(ErrorCode.Cancelled, "Scene changed while assigning the filament."); }
            nativeObjectFilaments = next;
            return new(ErrorCode.Success);
        }
        catch (OperationCanceledException)
        { if (sent) Volatile.Write(ref nativeModelDiverged, true); return new(ct.IsCancellationRequested ? ErrorCode.Cancelled : ErrorCode.WorkerExited); }
        catch (ObjectDisposedException) { return new(ErrorCode.WorkerExited); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or InvalidDataException)
        { if (sent) Volatile.Write(ref nativeModelDiverged, true); return new(ErrorCode.ProtocolMismatch, ex.Message); }
        finally
        {
            if (entered) sceneGate.Release();
            lock (disposeGate) ownedOperations.Remove(operation);
            operation.TrySetResult();
        }
    }

    private static SceneGeometry RecolorGeometry(SceneGeometry geometry, JsonElement summary, string configurationJson)
    {
        using var config = JsonDocument.Parse(configurationJson);
        var objects = summary.GetProperty("objects");
        var meshes = geometry.Meshes.Select(mesh =>
        {
            if (mesh.ObjectIndex < 0 || mesh.ObjectIndex >= objects.GetArrayLength()) return mesh;
            var volumes = objects[mesh.ObjectIndex].GetProperty("volumes");
            if (mesh.VolumeIndex < 0 || mesh.VolumeIndex >= volumes.GetArrayLength()) return mesh;
            var slot = MaterialSlot(volumes[mesh.VolumeIndex]);
            return mesh with { MaterialSlot = slot, Color = MaterialColor(config.RootElement, slot, summary) };
        }).ToArray();
        return new(summary.Clone(), Array.AsReadOnly(meshes));
    }

    // Caller holds sceneGate, after import + select-presets + configure on the current Worker.
    private async Task<KernelResult> ReplayObjectFilamentsAsync(ObjectFilamentMap? filaments, CancellationToken ct)
    {
        foreach (var edit in filaments?.ToEdits() ?? [])
        {
            var applied = await worker.RequestAsync("object-config", new { objectIndex = edit.ObjectIndex, volumeIndex = edit.VolumeIndex, config = edit.Config }, ct);
            if (applied.ErrorCode != ErrorCode.Success) return new(applied.ErrorCode, "Filament assignment replay failed: " + applied.Message);
        }
        return new(ErrorCode.Success);
    }

    private static bool SameFilaments(ObjectFilamentMap? a, ObjectFilamentMap? b) => (a ?? ObjectFilamentMap.Empty).Equals(b ?? ObjectFilamentMap.Empty);
}
