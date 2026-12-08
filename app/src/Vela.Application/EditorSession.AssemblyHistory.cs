using System.Text.Json;
using Vela.Contracts;

namespace Vela.Application;

public readonly record struct AssemblyKey(ulong ObjectId, ulong EntityId, bool Volume);

// The assembly view's own history, apart from the document's (Bambu keeps two undo stacks). The assembly positions still live in the
// engine's model (so save, the owned file recovery replays and the slice input see them), but an assembly edit is published in place
// (no document history step, the slice revision stays) and the application keeps:
// - the assembly layer: the latest assembly matrix of every instance and part, by entity id;
// - the assembly undo / redo stacks: for each edit, the matrices it replaced and the ones it set.
// A prepare-view undo / redo restores an older document state with the assembly positions of its time: the layer is put back
// afterwards (ReconcileAssemblyLayerAsync). Any other scene change (import, split, paste...) brings positions the layer takes as they
// are (CaptureAssemblyLayer).
public sealed partial class EditorSession
{
    private sealed record AssemblyStep(IReadOnlyDictionary<AssemblyKey, double[]> Before, IReadOnlyDictionary<AssemblyKey, double[]> After);

    private readonly object assemblyGate = new();
    private Dictionary<AssemblyKey, double[]> assemblyLayer = [];
    private readonly Stack<AssemblyStep> assemblyUndo = new(), assemblyRedo = new();
    private long assemblyLayerLoad = -1;

    public bool CanUndoAssembly { get { lock (assemblyGate) return assemblyUndo.Count > 0; } }
    public bool CanRedoAssembly { get { lock (assemblyGate) return assemblyRedo.Count > 0; } }

    /// <summary>The assembly matrices of <paramref name="scene"/> (instances and parts), by entity id; empty for an engine without them.</summary>
    internal static Dictionary<AssemblyKey, double[]> AssemblyEntries(JsonElement? scene)
    {
        var result = new Dictionary<AssemblyKey, double[]>();
        if (scene is not { ValueKind: JsonValueKind.Object } json || !json.TryGetProperty("objects", out var objects) || objects.ValueKind != JsonValueKind.Array) return result;
        static ulong? Id(JsonElement e, string modelKey) =>
            e.TryGetProperty(modelKey, out var a) && a.TryGetUInt64(out var x) ? x : e.TryGetProperty("id", out var b) && b.TryGetUInt64(out var y) ? y : null;
        static double[]? Matrix(JsonElement e) =>
            (e.TryGetProperty("assemble_transform", out var m) || e.TryGetProperty("assembleTransform", out m)) && m.ValueKind == JsonValueKind.Array && m.GetArrayLength() == 16
                ? m.EnumerateArray().Select(x => x.GetDouble()).ToArray() : null;
        foreach (var o in objects.EnumerateArray())
        {
            if (Id(o, "object_id") is not { } objectId) continue;
            if (o.TryGetProperty("instances", out var instances))
                foreach (var i in instances.EnumerateArray())
                    if (Id(i, "instance_id") is { } id && Matrix(i) is { } matrix) result[new(objectId, id, false)] = matrix;
            if (o.TryGetProperty("volumes", out var volumes))
                foreach (var v in volumes.EnumerateArray())
                    if (Id(v, "volume_id") is { } id && Matrix(v) is { } matrix) result[new(objectId, id, true)] = matrix;
        }
        return result;
    }

    private static (int Object, int Instance, int Volume)? AssemblyTarget(JsonElement scene, AssemblyKey key)
    {
        if (!scene.TryGetProperty("objects", out var objects)) return null;
        static ulong? Id(JsonElement e, string modelKey) =>
            e.TryGetProperty(modelKey, out var a) && a.TryGetUInt64(out var x) ? x : e.TryGetProperty("id", out var b) && b.TryGetUInt64(out var y) ? y : null;
        var o = 0;
        foreach (var obj in objects.EnumerateArray())
        {
            if (Id(obj, "object_id") == key.ObjectId)
            {
                var list = obj.GetProperty(key.Volume ? "volumes" : "instances");
                var k = 0;
                foreach (var item in list.EnumerateArray())
                {
                    if (Id(item, key.Volume ? "volume_id" : "instance_id") == key.EntityId) return key.Volume ? (o, 0, k) : (o, k, -1);
                    k++;
                }
                return null;
            }
            o++;
        }
        return null;
    }

    /// <summary>Takes the scene's assembly positions into the layer after a scene change that is not a prepare-view undo / redo; a new
    /// load starts an empty assembly history.</summary>
    public void CaptureAssemblyLayer()
    {
        var snapshot = Document.Snapshot();
        var load = Document.LoadGeneration;
        var entries = AssemblyEntries(snapshot.Geometry?.Json);
        lock (assemblyGate)
        {
            if (load != assemblyLayerLoad) { assemblyLayer = []; assemblyUndo.Clear(); assemblyRedo.Clear(); assemblyLayerLoad = load; }
            foreach (var (key, matrix) in entries) assemblyLayer[key] = matrix;
        }
    }

    private static IEnumerable<AssemblyKey> Keys(JsonElement scene, IReadOnlyList<TransformEdit> edits)
    {
        var objects = scene.GetProperty("objects");
        static ulong Id(JsonElement e, string modelKey) =>
            e.TryGetProperty(modelKey, out var a) && a.TryGetUInt64(out var x) ? x : e.GetProperty("id").GetUInt64();
        foreach (var e in edits)
        {
            var obj = objects[e.ObjectIndex];
            yield return e.VolumeIndex >= 0
                ? new(Id(obj, "object_id"), Id(obj.GetProperty("volumes")[e.VolumeIndex], "volume_id"), true)
                : new(Id(obj, "object_id"), Id(obj.GetProperty("instances")[e.InstanceIndex], "instance_id"), false);
        }
    }

    /// <summary>An assembly view move / rotation (or assemble-tool step): the engine sets the assembly matrices, published in place; one
    /// step on the assembly undo stack.</summary>
    public async Task<KernelResult> CommitAssemblyEditAsync(IReadOnlyList<TransformEdit> edits, long expectedRevision, CancellationToken ct = default)
    {
        var before = Document.Snapshot();
        if (before.Geometry is not { } geometry) return new(ErrorCode.InvalidArgument, "No model loaded.");
        CaptureAssemblyLayer();
        AssemblyKey[] keys;
        try { keys = Keys(geometry.Json, edits).ToArray(); }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException or IndexOutOfRangeException) { return new(ErrorCode.InvalidArgument, ex.Message); }
        var old = AssemblyEntries(geometry.Json);
        var result = await SetAssembleInPlaceAsync(edits, expectedRevision, ct);
        if (!result.IsSuccess) return result;
        var now = AssemblyEntries(Document.Snapshot().Geometry?.Json);
        var step = new AssemblyStep(keys.Where(old.ContainsKey).ToDictionary(k => k, k => old[k]), keys.Where(now.ContainsKey).ToDictionary(k => k, k => now[k]));
        lock (assemblyGate)
        {
            foreach (var (key, matrix) in step.After) assemblyLayer[key] = matrix;
            assemblyUndo.Push(step); assemblyRedo.Clear();
        }
        return result;
    }

    internal int AssemblyHistoryDepth { get { lock (assemblyGate) return assemblyUndo.Count; } }

    internal object? PeekAssemblyUndo() { lock (assemblyGate) return assemblyUndo.TryPeek(out var step) ? step : null; }

    /// <summary>The assembly steps made since <paramref name="depth"/> become one (the assemble tool leaving); False when the stack is
    /// below <paramref name="depth"/>.</summary>
    internal bool FoldAssemblyHistorySince(int depth)
    {
        lock (assemblyGate)
        {
            var count = assemblyUndo.Count - depth;
            if (count < 0) return false;
            if (count <= 1) return true;
            var steps = new List<AssemblyStep>();
            for (var i = 0; i < count; i++) steps.Add(assemblyUndo.Pop());
            steps.Reverse();
            var before = new Dictionary<AssemblyKey, double[]>(); var after = new Dictionary<AssemblyKey, double[]>();
            foreach (var step in steps)
            {
                foreach (var (key, matrix) in step.Before) before.TryAdd(key, matrix);
                foreach (var (key, matrix) in step.After) after[key] = matrix;
            }
            assemblyUndo.Push(new AssemblyStep(before, after));
            return true;
        }
    }

    /// <summary>Undo / redo of the assembly stack: the replaced (or set) matrices go back on the targets still in the scene, in place.</summary>
    public async Task<KernelResult> ExecuteAssemblyHistoryAsync(SceneHistoryCommand command, CancellationToken ct = default)
    {
        AssemblyStep? step;
        lock (assemblyGate)
        {
            var from = command == SceneHistoryCommand.Undo ? assemblyUndo : assemblyRedo;
            if (!from.TryPeek(out step)) return new(ErrorCode.Success);
        }
        var target = command == SceneHistoryCommand.Undo ? step.Before : step.After;
        var applied = await ApplyAssemblyEntriesAsync(target, ct);
        if (!applied.IsSuccess) return applied;
        lock (assemblyGate)
        {
            var from = command == SceneHistoryCommand.Undo ? assemblyUndo : assemblyRedo;
            var to = command == SceneHistoryCommand.Undo ? assemblyRedo : assemblyUndo;
            if (from.TryPeek(out var top) && ReferenceEquals(top, step)) { from.Pop(); to.Push(step); }
            foreach (var (key, matrix) in target) assemblyLayer[key] = matrix;
        }
        return applied;
    }

    /// <summary>After a prepare-view undo / redo: assembly positions of the restored state that differ from the layer go back to the
    /// layer's, in place.</summary>
    public async Task<KernelResult> ReconcileAssemblyLayerAsync(CancellationToken ct = default)
    {
        var scene = AssemblyEntries(Document.Snapshot().Geometry?.Json);
        Dictionary<AssemblyKey, double[]> wanted;
        lock (assemblyGate)
        {
            if (Document.LoadGeneration != assemblyLayerLoad) return new(ErrorCode.Success);
            wanted = scene.Where(kv => assemblyLayer.TryGetValue(kv.Key, out var layer) && !layer.AsSpan().SequenceEqual(kv.Value))
                .ToDictionary(kv => kv.Key, kv => assemblyLayer[kv.Key]);
            foreach (var (key, matrix) in scene) assemblyLayer.TryAdd(key, matrix);
        }
        return wanted.Count == 0 ? new(ErrorCode.Success) : await ApplyAssemblyEntriesAsync(wanted, ct);
    }

    private Task<KernelResult> ApplyAssemblyEntriesAsync(IReadOnlyDictionary<AssemblyKey, double[]> entries, CancellationToken ct)
    {
        var snapshot = Document.Snapshot();
        if (snapshot.Geometry is not { } geometry) return Task.FromResult(new KernelResult(ErrorCode.Success));
        var edits = new List<TransformEdit>();
        foreach (var (key, matrix) in entries)
            if (AssemblyTarget(geometry.Json, key) is { } t) edits.Add(new TransformEdit(t.Object, t.Instance, t.Volume, matrix.ToArray()));
        // An instance edit and a part edit of one object cannot share a project request: instances first, then parts.
        return edits.Count == 0 ? Task.FromResult(new KernelResult(ErrorCode.Success)) : ApplyInTwoPassesAsync(edits, snapshot.Revision, ct);
    }

    private async Task<KernelResult> ApplyInTwoPassesAsync(List<TransformEdit> edits, long revision, CancellationToken ct)
    {
        var instances = edits.Where(e => e.VolumeIndex < 0).ToArray();
        var volumes = edits.Where(e => e.VolumeIndex >= 0).ToArray();
        if (instances.Length > 0)
        {
            var r = await SetAssembleInPlaceAsync(instances, revision, ct);
            if (!r.IsSuccess) return r;
            revision = Document.Revision;
        }
        return volumes.Length > 0 ? await SetAssembleInPlaceAsync(volumes, revision, ct) : new(ErrorCode.Success);
    }

    private Task<KernelResult> SetAssembleInPlaceAsync(IReadOnlyList<TransformEdit> edits, long expectedRevision, CancellationToken ct)
    {
        var snapshot = Document.Snapshot();
        if (snapshot.Revision != expectedRevision || snapshot.Geometry is not { } geometry) return Task.FromResult(new KernelResult(ErrorCode.Cancelled, "The scene changed."));
        var frozen = edits.Select(e => e with { Transform = e.Transform.ToArray() }).ToArray();
        var binding = new TransformFlushBinding(geometry, snapshot.ProjectAuthority, System.Collections.Immutable.ImmutableDictionary<TransformKey, TransformTarget>.Empty) { AssembleOnly = true };
        return snapshot.ProjectAuthority is null
            ? SetTransformsCoreAsync(frozen, TransformDrop.None, ct, expectedRevision, binding, assemble: true)
            : ApplyProjectInstanceTransformsAsync(_ => frozen, expectedRevision, TransformDrop.None, ct, binding, assemble: true);
    }
}
