using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Contracts;

namespace Vela.Application;

public sealed record ObjectParameterTarget(int ObjectIndex, int VolumeIndex, ulong ObjectId, long VolumeId, Guid ContentKey)
{
    /// <summary>A height range of the object (index in session order), -1 otherwise. A range's page shows layer_height and the part keys
    /// over the object's settings.</summary>
    public int RangeIndex { get; init; } = -1;
}

public sealed partial class EditorSession
{
    public static ObjectParameterTarget? ParameterTarget(SceneSnapshot scene, int objectIndex, int volumeIndex)
    {
        if (scene.Geometry is null || objectIndex < 0 || volumeIndex < -1) return null;
        var objects = scene.Geometry.Json.GetProperty("objects");
        if (objectIndex >= objects.GetArrayLength()) return null;
        var obj = objects[objectIndex]; var volumes = obj.GetProperty("volumes");
        if (volumeIndex >= volumes.GetArrayLength()) return null;
        static ulong Id(JsonElement item, string modelKey) => item.TryGetProperty("id", out var id) ? id.GetUInt64() : item.GetProperty(modelKey).GetUInt64();
        return new(objectIndex, volumeIndex, Id(obj, "object_id"), volumeIndex < 0 ? -1 : checked((long)Id(volumes[volumeIndex], "volume_id")), scene.ContentKey);
    }

    /// <summary>Height range <paramref name="rangeIndex"/> of object <paramref name="objectIndex"/> as a target; null when absent.</summary>
    public static ObjectParameterTarget? RangeParameterTarget(SceneSnapshot scene, int objectIndex, int rangeIndex)
    {
        if (rangeIndex < 0 || ParameterTarget(scene, objectIndex, -1) is not { } target) return null;
        return LayerRangeRules.Read(SummaryOf(scene), objectIndex) is { } ranges && rangeIndex < ranges.Count ? target with { RangeIndex = rangeIndex } : null;
    }

    /// <summary>Native precedence: active plate, object, part (or height range). Parent values form the reset/inheritance baseline.</summary>
    public static string ObjectParameterConfiguration(SceneSnapshot scene, ObjectParameterTarget target, bool inherited = false)
    {
        var config = JsonNode.Parse(scene.ConfigurationJson)!.AsObject();
        var obj = scene.Geometry!.Json.GetProperty("objects")[target.ObjectIndex];
        void Apply(JsonElement item)
        {
            if (item.TryGetProperty("config", out var layer) && layer.ValueKind == JsonValueKind.Object)
                foreach (var setting in layer.EnumerateObject()) config[setting.Name] = JsonNode.Parse(setting.Value.GetRawText());
        }
        if (target.VolumeIndex >= 0 || target.RangeIndex >= 0 || !inherited) Apply(obj);
        if (target.VolumeIndex >= 0 && !inherited) Apply(obj.GetProperty("volumes")[target.VolumeIndex]);
        if (target.RangeIndex >= 0 && !inherited && LayerRangeRules.Read(SummaryOf(scene), target.ObjectIndex) is { } ranges && target.RangeIndex < ranges.Count)
            foreach (var (key, value) in ranges[target.RangeIndex].Config) config[key] = value;
        return config.ToJsonString();
    }

    public Task<KernelResult> SetObjectParametersAsync(ObjectParameterTarget target, IReadOnlyDictionary<string, string?> edits, CancellationToken ct = default)
    {
        if (target.RangeIndex >= 0) return SetRangeParametersAsync(target, edits, ct);
        if (Document.Snapshot().ProjectAuthority is not null)
            return ChangeWithRestorePointsAsync((scene, authority) =>
            {
                if (target != ParameterTarget(scene, target.ObjectIndex, target.VolumeIndex))
                    return (null, null, new(ErrorCode.Cancelled, "The selected object changed; review the settings again."));
                if (IsPlateObjectLocked(scene, target.ObjectIndex)) return (null, null, new(ErrorCode.InvalidArgument, PlateObjectsLocked));
                if (edits.Count == 0 || edits.ContainsKey("extruder")) return (null, null, new(ErrorCode.InvalidArgument));
                return ("project-object-config", new ProjectObjectConfigurationInput(SessionId, authority.AuthorityId, authority.NativeRevision,
                    scene.Revision, checked(scene.Revision + 1), target.ObjectId, target.VolumeId, JsonSerializer.SerializeToElement(edits)), null);
            }, rebaseline: false, ct);
        return SetModelObjectParametersAsync(target, edits, ct);
    }

    private async Task<KernelResult> SetModelObjectParametersAsync(ObjectParameterTarget target, IReadOnlyDictionary<string, string?> edits, CancellationToken ct)
    {
        TaskCompletionSource operation;
        lock (disposeGate)
        {
            if (disposal is not null || lifetime.IsCancellationRequested) return new(ErrorCode.WorkerExited);
            operation = new(TaskCreationOptions.RunContinuationsAsynchronously); ownedOperations.Add(operation);
        }
        var entered = false; var sent = false;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
            await sceneGate.WaitAsync(linked.Token); entered = true;
            if (IsSlicing) return new(ErrorCode.Busy);
            var previous = Document.Snapshot();
            if (previous.ProjectAuthority is not null || target != ParameterTarget(previous, target.ObjectIndex, target.VolumeIndex))
                return new(ErrorCode.Cancelled, "The selected object changed; review the settings again.");
            if (IsPlateObjectLocked(previous, target.ObjectIndex)) return new(ErrorCode.InvalidArgument, PlateObjectsLocked);
            if (edits.Count == 0 || edits.ContainsKey("extruder")) return new(ErrorCode.InvalidArgument);
            var map = (previous.ObjectFilaments ?? ObjectFilamentMap.Empty).WithParameters(target.ObjectIndex, target.VolumeIndex, edits);
            var ready = await ResyncNativeModelAsync(linked.Token); if (!ready.IsSuccess) return ready;
            sent = true;
            var reply = await worker.RequestAsync("object-config", new { objectIndex = target.ObjectIndex, volumeIndex = target.VolumeIndex, config = edits }, linked.Token);
            if (reply.ErrorCode != ErrorCode.Success) { sent = false; return new(reply.ErrorCode, reply.Message); }
            if (reply.Data is not { ValueKind: JsonValueKind.Object } summary) throw new JsonException("Missing object settings scene summary.");
            var geometry = new SceneGeometry(summary.Clone(), previous.Geometry!.Meshes);
            if (!Document.TryPublish(previous.Revision, () => Document.SetObjectFilaments(map, geometry)))
                return new(ErrorCode.Cancelled, "Scene changed while setting object parameters.");
            nativeObjectFilaments = map; sent = false;
            return new(ErrorCode.Success);
        }
        catch (OperationCanceledException) { return new(ct.IsCancellationRequested ? ErrorCode.Cancelled : ErrorCode.WorkerExited); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or ObjectDisposedException)
        { return new(ErrorCode.ProtocolMismatch, ex.Message); }
        finally
        {
            if (sent) Volatile.Write(ref nativeModelDiverged, true);
            if (entered) sceneGate.Release();
            lock (disposeGate) ownedOperations.Remove(operation); operation.TrySetResult();
        }
    }

    // A height range's settings: the whole table goes back with that range patched (one undo step).
    private Task<KernelResult> SetRangeParametersAsync(ObjectParameterTarget target, IReadOnlyDictionary<string, string?> edits, CancellationToken ct)
    {
        var scene = Document.Snapshot();
        if (target != RangeParameterTarget(scene, target.ObjectIndex, target.RangeIndex) || LayerRangesOf(target.ObjectIndex) is not { } ranges)
            return Task.FromResult(new KernelResult(ErrorCode.Cancelled, "The selected object changed; review the settings again."));
        if (IsPlateObjectLocked(scene, target.ObjectIndex)) return Task.FromResult(new KernelResult(ErrorCode.InvalidArgument, PlateObjectsLocked));
        if (edits.Count == 0 || edits.ContainsKey("extruder")) return Task.FromResult(new KernelResult(ErrorCode.InvalidArgument));
        // A range always carries its layer height: resetting it gives the object's.
        var patch = edits.ToDictionary(x => x.Key, x => x.Key == "layer_height" && x.Value is null ? DefaultRangeLayerHeight(target.ObjectIndex) : x.Value, StringComparer.Ordinal);
        return SetLayerRangesAsync(target.ObjectIndex, LayerRangeRules.SetConfig(ranges, target.RangeIndex, patch), ct);
    }

    private static string ProcessOverrideHistoryKey(ProjectReadAuthority authority)
    {
        var layers = new List<string>();
        foreach (var obj in authority.Summary.GetProperty("objects").EnumerateArray())
        {
            void Add(JsonElement item)
            {
                if (!item.TryGetProperty("config", out var config)) return;
                foreach (var value in config.EnumerateObject().Where(x => x.Name != "extruder").OrderBy(x => x.Name, StringComparer.Ordinal))
                    layers.Add(item.GetProperty("id").GetRawText() + ":" + JsonSerializer.Serialize(value.Name) + ":" + value.Value.GetRawText());
            }
            Add(obj); foreach (var volume in obj.GetProperty("volumes").EnumerateArray()) Add(volume);
        }
        return JsonSerializer.Serialize(layers);
    }
}
