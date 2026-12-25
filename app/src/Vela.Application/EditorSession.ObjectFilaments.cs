using System.Globalization;
using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

// Per-object / per-part filament. The Document records the assignment map (undoable with the recoloured geometry); native receives it
// through "object-config". Every native re-import loses it, so the slice request, the resync and Worker recovery replay the Document map.
// The map is a patch replayed over the owned file: replayed on a state's owned file it gives that state's scene. Its entries are read
// from the engine's reply to each command (FilamentsFromReply), never worked out here: the app keeps no copy of the engine's rules
// (an object's filament clears the own filament of its model parts, a modifier keeps its own; D-PRJ-004 15.4, 15.7).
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
            if (HoldsFilament(objects[objectIndex], volumeIndex, filament)) return new(ErrorCode.Success);
            var resynced = await ResyncNativeModelAsync(linked.Token);
            if (!resynced.IsSuccess) return resynced;
            sent = true;
            var response = await worker.RequestAsync("object-config", new { objectIndex, volumeIndex,
                config = new Dictionary<string, string> { ["extruder"] = filament.ToString(CultureInfo.InvariantCulture) } }, linked.Token);
            // Native rejects atomically: the live model is unchanged on any error reply.
            if (response.ErrorCode != ErrorCode.Success) { sent = false; return new(response.ErrorCode, response.Message); }
            if (response.Data is not { ValueKind: JsonValueKind.Object } summary)
            { Volatile.Write(ref nativeModelDiverged, true); return new(ErrorCode.ProtocolMismatch, "Missing native scene summary."); }
            // The engine changed nothing (the number it held already, nothing to clear): no undo step.
            if (SameOwnFilaments(objects[objectIndex], SceneItem(summary.GetProperty("objects"), objectIndex))) return new(ErrorCode.Success);
            var next = FilamentsFromReply(previous.ObjectFilaments ?? ObjectFilamentMap.Empty, previous.Geometry.Json, summary, [objectIndex]);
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

    /// <summary>Whether <paramref name="filament"/> on object <paramref name="obj"/> (<paramref name="volumeIndex"/> -1) or on its part
    /// is what the scene holds already, so that the command would change nothing: a part holds exactly that number of its own; an
    /// object prints with it and none of its parts holds a number of its own. An object set again to its number is sent whenever a
    /// part holds one, as the original does: the engine then clears the model parts' own numbers (D-PRJ-004 15.4 rule 2;
    /// original GUI_ObjectList.cpp 7227–7241, no test for the same value).</summary>
    private static bool HoldsFilament(JsonElement obj, int volumeIndex, int filament)
    {
        var volumes = obj.GetProperty("volumes");
        if (volumeIndex >= 0) return OwnExtruder(SceneItem(volumes, volumeIndex)) == filament;
        if (ObjectExtruder(obj) != filament) return false;
        foreach (var volume in volumes.EnumerateArray()) if (OwnExtruder(volume) > 0) return false;
        return true;
    }

    /// <summary>The object and each of its parts hold the same own filament number in both scene summaries (0: none); false also
    /// when the two list a different number of parts.</summary>
    private static bool SameOwnFilaments(JsonElement before, JsonElement after)
    {
        var a = before.GetProperty("volumes"); var b = after.GetProperty("volumes");
        if (a.GetArrayLength() != b.GetArrayLength() || ConfigExtruder(before) != ConfigExtruder(after)) return false;
        using var x = a.EnumerateArray().GetEnumerator(); using var y = b.EnumerateArray().GetEnumerator();
        while (x.MoveNext() && y.MoveNext()) if (OwnExtruder(x.Current) != OwnExtruder(y.Current)) return false;
        return true;
    }

    /// <summary>Item <paramref name="index"/> of a scene summary array; a summary that does not list it is a protocol error.</summary>
    private static JsonElement SceneItem(JsonElement array, int index) =>
        index >= 0 && index < array.GetArrayLength() ? array[index] : throw new InvalidDataException("The engine's scene does not list item " + index + ".");

    /// <summary>The map after the engine answered a filament command: the entries of each object in <paramref name="touched"/> are
    /// read from <paramref name="reply"/>, the scene summary the engine returned. An object or part that holds a number of its own
    /// gets an entry. A part that holds none gets an explicit 0 where the owned file the map is replayed over may still hold one
    /// (the part had an entry in <paramref name="map"/>, or a number of its own in <paramref name="before"/>, the scene before the
    /// command); otherwise it gets none. Same objects and parts in both summaries.</summary>
    internal static ObjectFilamentMap FilamentsFromReply(ObjectFilamentMap map, JsonElement before, JsonElement reply, IEnumerable<int> touched)
    {
        var was = before.GetProperty("objects"); var now = reply.GetProperty("objects");
        foreach (var o in touched.Distinct())
        {
            var obj = SceneItem(now, o);
            var entries = new List<(int, int)>();
            if (ConfigExtruder(obj) is > 0 and var own) entries.Add((-1, own));
            var old = SceneItem(was, o).GetProperty("volumes").EnumerateArray().Select(OwnExtruder).ToArray();
            var v = 0;
            foreach (var part in obj.GetProperty("volumes").EnumerateArray())
            {
                var number = OwnExtruder(part);
                if (number > 0) entries.Add((v, number));
                else if (map.Get(o, v) is not null || v < old.Length && old[v] > 0) entries.Add((v, 0));
                v++;
            }
            map = map.WithObject(o, entries);
        }
        return map;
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
