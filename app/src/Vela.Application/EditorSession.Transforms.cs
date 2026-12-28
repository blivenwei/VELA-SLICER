using System.Collections.Immutable;
using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

/// <summary>The confirmed scene and pending targets a synchronisation was sent from.</summary>
internal sealed record TransformFlushBinding(SceneGeometry Base, ProjectReadAuthority? Authority, ImmutableDictionary<TransformKey, TransformTarget> Sent)
{
    /// <summary>An assembly view edit published in place: no history step, and the slice results stay current
    /// (<see cref="SceneSnapshot.SliceRevision"/> does not move).</summary>
    public bool AssembleOnly { get; init; }
    /// <summary>Set from the engine's answer, before the publish: the step changed nothing in the project (it only derived or
    /// synchronised data that the next visit builds again). The publish then keeps the content key, so the document stays as saved
    /// as it was, and does not move <see cref="SceneSnapshot.SliceRevision"/>.</summary>
    public bool DerivedOnly { get; set; }
    /// <summary>Set before the publish: the step left the prepare model as it was, so the restore point of the current state still
    /// holds it and stays attached (the prepare history never moves the assembly model: after an undo / redo the session's assembly
    /// snapshot goes back, whatever the restore point held).</summary>
    public bool KeepRestorePoint { get; set; }
    /// <summary>The revisions this synchronisation's publish moved the document from and to, recorded inside the document's lock
    /// (null: nothing published). The only proof that a revision is our own.</summary>
    public (long From, long To)? Published { get; private set; }
    public void Moved(long from, long to) => Published = (from, to);
}

/// <summary>A synchronisation's result and the revisions it published itself, as one contiguous range (null: none, or the
/// rounds were not contiguous). Also on failure: the rounds before the failing one did publish.</summary>
public sealed record TransformFlushOutcome(KernelResult Result, (long From, long To)? Published);

// Move / rotate / scale held by the application, synchronised with the engine only when needed: a gesture becomes pending targets
// in the Document (one undo step, no engine command); FlushTransformsAsync sends them in one command before anything that needs
// the engine's model and publishes the result in place. A refusal puts the sent targets back.
public sealed partial class EditorSession
{
    public event Action? TransformsChanged;
    public event Action<KernelResult>? TransformsFlushed;

    /// <summary>Test seam: the engine command of a synchronisation; on Success the sent targets become the confirmed scene (no bed drop).</summary>
    internal Func<IReadOnlyList<TransformEdit>, TransformDrop, CancellationToken, Task<KernelResult>>? TransformFlushEngine { get; set; }

    private readonly SemaphoreSlim flushGate = new(1, 1);
    private int flushRunning;
    public int TransformFlushCommands => Volatile.Read(ref flushCommands);
    private int flushCommands;
    public int TransformFlushes => Volatile.Read(ref flushes);
    private int flushes;

    public bool TransformsPending => !Document.Snapshot().Transforms.IsEmpty || Volatile.Read(ref flushRunning) > 0;

    private (SceneGeometry Geometry, ImmutableDictionary<TransformKey, TransformTarget> Transforms, JsonElement Json)? shownMemo;
    private readonly Lock shownGate = new();

    /// <summary>The scene as shown: the confirmed scene with the pending targets in it.</summary>
    public JsonElement? ShownSceneJson
    {
        get
        {
            var snapshot = Document.Snapshot();
            return snapshot.Geometry is { } geometry ? Shown(geometry, snapshot.Transforms) : null;
        }
    }

    internal JsonElement Shown(SceneGeometry geometry, ImmutableDictionary<TransformKey, TransformTarget> transforms)
    {
        if (transforms.IsEmpty) return geometry.Json;
        lock (shownGate)
        {
            if (shownMemo is { } memo && ReferenceEquals(memo.Geometry, geometry) && ReferenceEquals(memo.Transforms, transforms)) return memo.Json;
            var json = TransformOverlay.Apply(geometry.Json, transforms);
            shownMemo = (geometry, transforms, json);
            return json;
        }
    }

    internal const string MoveNotAppliedText = "This change could not be applied; the object is back where it was.";

    /// <summary>A gesture: <paramref name="edits"/> (absolute targets on the shown scene) become pending at once, one undo step,
    /// no engine command. The bed drop of <paramref name="drop"/> is estimated with the engine's rule.</summary>
    public KernelResult ApplyLocalTransforms(IReadOnlyList<TransformEdit> edits, TransformDrop drop)
    {
        ArgumentNullException.ThrowIfNull(edits);
        if (edits.Count == 0 || !Enum.IsDefined(drop) || edits.Any(e => e is null || e.Transform is not { Count: 16 } || e.Transform.Any(v => !double.IsFinite(v))))
            return new(ErrorCode.InvalidArgument, "A transform edit needs 16 finite numbers.");
        // A synchronisation published from another thread (or an undo) between the snapshot and the commit: recompute on the newer
        // state; the targets are absolute, so the result is the same gesture.
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var result = TryApplyLocalTransforms(edits, drop, out var committed);
            if (committed || !result.IsSuccess) return result;
        }
        return new(ErrorCode.Busy, "The scene changed.");
    }

    private KernelResult TryApplyLocalTransforms(IReadOnlyList<TransformEdit> edits, TransformDrop drop, out bool committed)
    {
        committed = false;
        var snapshot = Document.Snapshot();
        if (snapshot.Geometry is not { } geometry) return new(ErrorCode.InvalidArgument, "No model loaded.");
        if (IsSlicing) return new(ErrorCode.Busy);
        if (edits.Any(e => e.VolumeIndex >= 0 ? IsPlateObjectLocked(snapshot, e.ObjectIndex) : IsPlateObjectLocked(snapshot, e.ObjectIndex, e.InstanceIndex)))
            return new(ErrorCode.InvalidArgument, PlateObjectsLocked);
        var before = snapshot.Transforms;
        var builder = before.ToBuilder();
        try
        {
            foreach (var edit in edits)
            {
                var key = TransformKey.Of(edit);
                if (TransformOverlay.Matrix(geometry.Json, key) is null) return new(ErrorCode.InvalidArgument, "Transform target is outside the current scene.");
                builder[key] = TransformOverlay.Target(geometry.Json, key, edit.Transform);
            }
            if (drop != TransformDrop.None) DropOnBed(geometry, before, builder, edits, drop, snapshot.ProjectAuthority is not null);
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or KeyNotFoundException or IndexOutOfRangeException or JsonException)
        { return new(ErrorCode.InvalidArgument, ex.Message); }
        // A target equal to the confirmed matrix is not pending (an undo back to the saved place is clean).
        foreach (var (key, target) in builder.ToArray())
            if (TransformOverlay.Matrix(geometry.Json, key) is { } confirmed && confirmed.AsSpan().SequenceEqual(target.Transform.AsSpan())) builder.Remove(key);
        var next = builder.ToImmutable();
        if (next.Count == before.Count && next.All(x => before.TryGetValue(x.Key, out var b) && TransformOverlay.Same(b, x.Value)))
        {
            // Nothing moved: no history step, unless the state changed meanwhile (then recompute on it).
            var now = Document.Snapshot();
            committed = ReferenceEquals(now.Geometry, geometry) && ReferenceEquals(now.Transforms, before);
            return new(ErrorCode.Success);
        }
        if (!Document.CommitTransforms(geometry, before, next)) return new(ErrorCode.Success);
        committed = true;
        TransformsChanged?.Invoke();
        return new(ErrorCode.Success);
    }

    /// <summary>Undo / redo of a step that differs from the current state only in its pending targets: applied here, no engine
    /// command. False when the target is another kind of step.</summary>
    public bool ApplyTransformHistory(SceneHistoryCommand command)
    {
        if (!Document.ApplyTransformStep(command)) return false;
        TransformsChanged?.Invoke();
        return true;
    }

    private const double SinkingZThreshold = -0.001;   // as the engine

    // The engine's drop rule: "move" drops an instance whose lowest model-part point is above the sinking threshold onto the bed;
    // "rotate" also one that was not sinking before. Only instances the gesture touches; the engine has the last word.
    private void DropOnBed(SceneGeometry geometry, ImmutableDictionary<TransformKey, TransformTarget> before,
        ImmutableDictionary<TransformKey, TransformTarget>.Builder after, IReadOnlyList<TransformEdit> edits, TransformDrop drop, bool project)
    {
        var objects = geometry.Json.GetProperty("objects");
        var affected = new SortedSet<(int Object, int Instance)>();
        foreach (var edit in edits)
        {
            if (edit.VolumeIndex < 0) { affected.Add((edit.ObjectIndex, edit.InstanceIndex)); continue; }
            var count = objects[edit.ObjectIndex].GetProperty("instances").GetArrayLength();
            for (var i = 0; i < count; i++) affected.Add((edit.ObjectIndex, i));
        }
        // Model mode: the engine drops every auto-drop instance of the scene, also one the gesture did not touch that floats or sinks
        // less than the threshold; project mode only the instances it touches.
        if (!project)
            foreach (var other in FallingInstances(geometry, before)) affected.Add(other);
        var shownBefore = TransformOverlay.Apply(geometry.Json, before);
        var shownAfter = TransformOverlay.Apply(geometry.Json, after.ToImmutable());
        foreach (var (o, i) in affected)
        {
            var row = objects[o].GetProperty("instances")[i];
            if (row.TryGetProperty("autoDrop", out var auto) && auto.ValueKind == JsonValueKind.False) continue;
            if (LowestPoint(geometry, shownAfter, o, i) is not { } lowest) continue;
            var fall = lowest > SinkingZThreshold
                || drop == TransformDrop.Rotate && LowestPoint(geometry, shownBefore, o, i) is { } was && was >= SinkingZThreshold;
            if (!fall || lowest == 0) continue;
            var key = new TransformKey(o, i, -1);
            var matrix = TransformOverlay.Matrix(shownAfter, key)!;
            matrix[11] -= lowest;
            after[key] = TransformOverlay.Target(geometry.Json, key, matrix);
        }
    }

    private (SceneGeometry Geometry, ImmutableDictionary<TransformKey, TransformTarget> Transforms, (int, int)[] Instances)? fallingMemo;

    // Instances whose lowest point is above the sinking threshold and not on the bed (a "move" drop moves them too); remembered per scene.
    private (int Object, int Instance)[] FallingInstances(SceneGeometry geometry, ImmutableDictionary<TransformKey, TransformTarget> transforms)
    {
        lock (shownGate)
            if (fallingMemo is { } memo && ReferenceEquals(memo.Geometry, geometry) && ReferenceEquals(memo.Transforms, transforms)) return memo.Instances;
        var shown = Shown(geometry, transforms);
        var objects = geometry.Json.GetProperty("objects");
        var list = new List<(int, int)>();
        for (var o = 0; o < objects.GetArrayLength(); o++)
        {
            var instances = objects[o].GetProperty("instances");
            for (var i = 0; i < instances.GetArrayLength(); i++)
            {
                if (instances[i].TryGetProperty("autoDrop", out var auto) && auto.ValueKind == JsonValueKind.False) continue;
                // Float vertices: an instance the engine put on the bed reads within 1e-4 mm of it; only clearly off the bed counts.
                if (LowestPoint(geometry, shown, o, i) is { } lowest && lowest > SinkingZThreshold && Math.Abs(lowest) > 1e-4) list.Add((o, i));
            }
        }
        var result = list.ToArray();
        lock (shownGate) fallingMemo = (geometry, transforms, result);
        return result;
    }

    /// <summary>The lowest world Z of instance (<paramref name="o"/>, <paramref name="i"/>)'s model parts in <paramref name="scene"/>; null
    /// without vertices.</summary>
    internal static double? LowestPoint(SceneGeometry geometry, JsonElement scene, int o, int i)
    {
        double? lowest = null;
        var volumes = geometry.Json.GetProperty("objects")[o].GetProperty("volumes");
        foreach (var mesh in geometry.Meshes)
        {
            if (mesh.ObjectIndex != o || mesh.InstanceIndex != i || mesh.VolumeIndex < 0 || mesh.VolumeIndex >= volumes.GetArrayLength()) continue;
            // Model parts only; a summary without the type counts as a part.
            if (volumes[mesh.VolumeIndex].TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.Number && type.GetInt32() != 0) continue;
            var confirmed = ModelTransforms.Multiply(ModelTransforms.InstanceMatrix(geometry.Json, o, i), ModelTransforms.VolumeMatrix(geometry.Json, o, mesh.VolumeIndex));
            var shown = ModelTransforms.Multiply(ModelTransforms.InstanceMatrix(scene, o, i), ModelTransforms.VolumeMatrix(scene, o, mesh.VolumeIndex));
            var world = ModelTransforms.Multiply(ModelTransforms.Multiply(shown, ModelTransforms.Invert(confirmed)), mesh.Transform.AsSpan().ToArray().Select(x => (double)x).ToArray());
            double a = world[8], b = world[9], c = world[10], d = world[11];
            var v = mesh.Mesh.Vertices.AsSpan();
            for (var k = 0; k + 2 < v.Length; k += 3)
            {
                var z = a * v[k] + b * v[k + 1] + c * v[k + 2] + d;
                if (lowest is not { } l || z < l) lowest = z;
            }
        }
        return lowest;
    }

    /// <summary>Synchronises every pending target with the engine in one command and publishes the result in place; waits for a running
    /// one, and for prime towers on their way to their place (<see cref="TowersPlaced"/>). A refusal puts the sent targets back and
    /// returns the failure.</summary>
    public async Task<KernelResult> FlushTransformsAsync(CancellationToken ct = default)
    {
        var result = await FlushTransformsCoreAsync(ct, null);
        await TowersPlaced;
        return result;
    }

    /// <summary>As <see cref="FlushTransformsAsync"/>, with the revisions this call itself published (a waited-for synchronisation
    /// of another caller is not ours).</summary>
    public async Task<TransformFlushOutcome> FlushTransformsTrackedAsync(CancellationToken ct = default)
    {
        var rounds = new List<(long From, long To)>();
        var result = await FlushTransformsCoreAsync(ct, rounds);
        var contiguous = rounds.Count > 0;
        for (var i = 1; i < rounds.Count; i++) contiguous &= rounds[i - 1].To == rounds[i].From;
        // Rounds that are not contiguous (something else published between them): no range is ours as a whole.
        (long From, long To)? range = contiguous ? (rounds[0].From, rounds[^1].To) : null;
        return new(result, range);
    }

    private async Task<KernelResult> FlushTransformsCoreAsync(CancellationToken ct, List<(long From, long To)>? rounds)
    {
        if (Document.Snapshot().Transforms.IsEmpty && Volatile.Read(ref flushRunning) == 0) return new(ErrorCode.Success);
        Interlocked.Increment(ref flushRunning);
        var entered = false;
        try
        {
            await flushGate.WaitAsync(ct); entered = true;
            // At most a few rounds: what arrives while one runs goes in the next; a complete project sends an object's instance and part
            // matrices in two (project-transforms refuses mixing them).
            for (var round = 0; round < 4; round++)
            {
                var snapshot = Document.Snapshot();
                if (snapshot.Geometry is not { } geometry || snapshot.Transforms.IsEmpty) return new(ErrorCode.Success);
                var valid = TransformOverlay.Valid(geometry.Json, snapshot.Transforms, out var dropped);
                if (dropped > 0) Diagnostics.AppLog.Warning("model-edit", dropped + " pending transform(s) no longer name their object and were dropped");
                var sending = valid.Where(x => TransformOverlay.Matrix(geometry.Json, x.Key) is not { } m || !m.AsSpan().SequenceEqual(x.Value.Transform.AsSpan()))
                    .ToImmutableDictionary(x => x.Key, x => x.Value);
                if (sending.IsEmpty) { Document.RevertTransforms(geometry, snapshot.Transforms); TransformsFlushed?.Invoke(new(ErrorCode.Success)); return new(ErrorCode.Success); }
                if (snapshot.ProjectAuthority is not null)
                {
                    var instanceObjects = sending.Keys.Where(k => k.Volume < 0).Select(k => k.Object).ToHashSet();
                    if (sending.Keys.Any(k => k.Volume >= 0 && instanceObjects.Contains(k.Object)))
                        sending = sending.Where(x => x.Key.Volume < 0).ToImmutableDictionary(x => x.Key, x => x.Value);
                }
                var binding = new TransformFlushBinding(geometry, snapshot.ProjectAuthority, sending);
                var edits = TransformOverlay.Edits(sending);
                KernelResult result;
                var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                try { result = await SendTransformFlushAsync(snapshot, binding, edits, ct); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { result = new(ErrorCode.InternalError, ex.Message); }
                if (binding.Published is { } published) rounds?.Add(published);
                Interlocked.Increment(ref flushCommands);
                EditStage("transform sync (" + edits.Count + " targets)", t0);
                if (!result.IsSuccess)
                {
                    if (result.ErrorCode == ErrorCode.Cancelled && ct.IsCancellationRequested) return result;
                    Diagnostics.AppLog.Warning("model-edit", "transform sync failed: " + result.ErrorCode + (string.IsNullOrWhiteSpace(result.Message) ? "" : ": " + result.Message));
                    Document.RevertTransforms(geometry, sending);
                    TransformsFlushed?.Invoke(result);
                    return result;
                }
                Interlocked.Increment(ref flushes);
                TransformsFlushed?.Invoke(new(ErrorCode.Success));
            }
            return Document.Snapshot().Transforms.IsEmpty ? new(ErrorCode.Success) : new(ErrorCode.Busy, "Objects are still being moved.");
        }
        catch (OperationCanceledException) { return new(ct.IsCancellationRequested ? ErrorCode.Cancelled : ErrorCode.WorkerExited); }
        finally
        {
            if (entered) flushGate.Release();
            Interlocked.Decrement(ref flushRunning);
        }
    }

    private async Task<KernelResult> SendTransformFlushAsync(SceneSnapshot snapshot, TransformFlushBinding binding, IReadOnlyList<TransformEdit> edits, CancellationToken ct)
    {
        if (TransformFlushEngine is { } engine)
        {
            var faked = await engine(edits, TransformDrop.Move, ct);
            if (!faked.IsSuccess) return faked;
            var shown = TransformOverlay.Apply(binding.Base.Json, binding.Sent);
            var geometry = MoveGeometry(binding.Base, shown);
            return Document.PublishTestTransformFlush(binding.Base, binding.Sent, geometry, binding.Moved)
                ? new(ErrorCode.Success) : new(ErrorCode.Cancelled, "Scene changed while moving objects.");
        }
        // The bed drop was estimated per gesture; "move" lets the engine settle it with its own rule and flags.
        return snapshot.ProjectAuthority is null
            ? await SetTransformsCoreAsync(edits, TransformDrop.Move, ct, null, binding)
            : await ApplyProjectInstanceTransformsAsync(_ => edits, snapshot.Revision, TransformDrop.Move, ct, binding);
    }
}
