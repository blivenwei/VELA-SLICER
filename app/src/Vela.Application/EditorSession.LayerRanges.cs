using System.Security.Cryptography;
using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

// Height range modifiers: the engine keeps each object's ranges as session data and writes them into the 3MF; the app reads them from the
// summary, applies the editing rules to the whole table (LayerRangeRules) and sends it back. One undo step (model mode: the engine writes
// the owned file; complete projects: restore points).
public sealed partial class EditorSession
{
    internal const string LayerRangesSourceName = "layer-ranges.3mf";

    public bool LayerRangesServed => EngineServes(Document.Snapshot().ProjectAuthority is null ? LayerRangesProtocol.Command : LayerRangesProtocol.ProjectCommand);

    /// <summary>Height range Modifier's target: one whole object or instance selected and the command served; null otherwise.</summary>
    public (int Object, int Instance)? LayerRangeTarget
    {
        get
        {
            var selected = Selection;
            if (selected.IsEmpty || selected.Mode != SelectionMode.Instance || Document.Snapshot().Geometry is null || !LayerRangesServed) return null;
            return selected.Items.Length == 1 && selected.Items[0] is { VolumeIndex: < 0 } only ? (only.ObjectIndex, Math.Max(0, only.InstanceIndex)) : null;
        }
    }

    /// <summary>Object <paramref name="objectIndex"/>'s height ranges in session order; null when the engine did not parse them.</summary>
    public IReadOnlyList<LayerRange>? LayerRangesOf(int objectIndex) => LayerRangeRules.Read(SummaryOf(Document.Snapshot()), objectIndex);

    /// <summary>The object's own layer_height, else the configuration's (as text).</summary>
    public string DefaultRangeLayerHeight(int objectIndex)
    {
        var scene = Document.Snapshot();
        var summary = SummaryOf(scene);
        if (objectIndex >= 0 && objectIndex < ObjectCount(summary) && summary.GetProperty("objects")[objectIndex].TryGetProperty("config", out var config)
            && config.ValueKind == JsonValueKind.Object && config.TryGetProperty("layer_height", out var own) && own.ValueKind == JsonValueKind.String)
            return own.GetString()!;
        using var configuration = JsonDocument.Parse(scene.ConfigurationJson);
        return configuration.RootElement.TryGetProperty("layer_height", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "0.2";
    }

    /// <summary>The current configuration's min_layer_height for <paramref name="extruder"/>.</summary>
    public double MinRangeLayerHeight(int extruder)
    {
        using var configuration = JsonDocument.Parse(Document.Snapshot().ConfigurationJson);
        return LayerRangeRules.MinLayerHeight(configuration.RootElement.TryGetProperty("min_layer_height", out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()! : "", extruder);
    }

    /// <summary>An object without ranges gets [0, 2] with the default settings (one undo step); an object that has ranges is left as it is.</summary>
    public Task<KernelResult> AddHeightRangeModifierAsync(int objectIndex, CancellationToken ct = default)
    {
        if (LayerRangesOf(objectIndex) is { Count: > 0 }) return Task.FromResult(new KernelResult(ErrorCode.Success));
        return SetLayerRangesAsync(objectIndex, LayerRangeRules.First(DefaultRangeLayerHeight(objectIndex)), ct);
    }

    /// <summary>Replaces object <paramref name="objectIndex"/>'s ranges (one undo step); the engine refuses the whole table on an error.</summary>
    public async Task<KernelResult> SetLayerRangesAsync(int objectIndex, IReadOnlyList<LayerRange> ranges, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return new(ErrorCode.Cancelled);
        var scene = Document.Snapshot();
        if (scene.Geometry is null) return new(ErrorCode.InvalidArgument, "No model loaded.");
        if (objectIndex < 0 || objectIndex >= ObjectCount(SummaryOf(scene))) return new(ErrorCode.InvalidArgument, "Layer range edit target outside model");
        var table = ranges.Select(r => new { min = r.Min, max = r.Max, from = r.From, config = r.Config }).ToArray();
        if (scene.ProjectAuthority is null) return await LayerRangesModelAsync(objectIndex, table, ct);
        return await ChangeWithRestorePointsAsync((now, authority) =>
        {
            var objects = authority.Summary.GetProperty("objects");
            if (objectIndex >= objects.GetArrayLength()) return (null, null, new(ErrorCode.InvalidArgument, "Layer range edit target outside model"));
            var edit = new { objectId = objects[objectIndex].GetProperty("id").GetUInt64(), ranges = table };
            return (LayerRangesProtocol.ProjectCommand, new ProjectLayerRangesEditInput(SessionId, authority.AuthorityId, authority.NativeRevision,
                now.Revision, checked(now.Revision + 1), JsonSerializer.SerializeToElement(edit)), null);
        }, rebaseline: false, ct);
    }

    // Model mode: native edits its live model and writes the owned file; the summary is read back and published with it as one step.
    // Cancelling before native publishes leaves everything as it was.
    private async Task<KernelResult> LayerRangesModelAsync(int objectIndex, object table, CancellationToken ct)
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
            if (previous.ProjectAuthority is not null) return new(ErrorCode.Cancelled, "Scene changed before the height range edit.");
            if (previous.Geometry is null || previous.KernelInputPath is null) return new(ErrorCode.InvalidArgument, "No model loaded.");
            var synced = await ResyncNativeModelAsync(linked.Token);
            if (!synced.IsSuccess) return synced;
            owned = assets.ReserveInput(LayerRangesSourceName);
            var payload = new { @object = objectIndex, ranges = table, ownedPath = owned };
            sent = true;
            var response = await worker.RequestNativeAsync(LayerRangesProtocol.Command, payload, Guid.NewGuid(), linked.Token);
            // Native is atomic: on an error reply (or a cancel before it published) the live model is unchanged and no file is left.
            if (response.ErrorCode != ErrorCode.Success) { sent = false; return new(response.ErrorCode, response.Message); }
            if (response.Data is { ValueKind: JsonValueKind.Object } data && data.TryGetProperty("changed", out var changed) && changed.ValueKind == JsonValueKind.False)
            { sent = false; return new(ErrorCode.Success); }
            // Once native has committed, finish its readback even if the caller cancels.
            var summary = await worker.RequestAsync("scene", new { }, lifetime.Token);
            if (summary.ErrorCode != ErrorCode.Success || summary.Data is not { ValueKind: JsonValueKind.Object } scene)
                return new(summary.ErrorCode == ErrorCode.Success ? ErrorCode.ProtocolMismatch : summary.ErrorCode, summary.Message);
            var geometry = await ReadCutModelGeometryAsync(scene, previous.ConfigurationJson, lifetime.Token, previous.Geometry, edited: -1);
            string sha;
            await using (var stream = File.OpenRead(owned)) sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, lifetime.Token));
            assets.CompleteOutput(owned);
            var identity = new ProjectPipelineIdentity(SessionId, Guid.NewGuid(), previous.Revision, sha);
            if (!Document.TryPublish(previous.Revision, () =>
            {
                Document.EditModelGeometry(owned, geometry, identity, previous.ObjectFilaments, previous.Paint, previous.EffectivePaint);
                nativeKernelInputPath = owned;
                Volatile.Write(ref nativeModelDiverged, false); published = true;
            })) return new(ErrorCode.Cancelled, "Scene changed during the height range edit.");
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
