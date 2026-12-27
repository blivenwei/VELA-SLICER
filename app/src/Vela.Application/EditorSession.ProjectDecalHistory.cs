using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Contracts;
namespace Vela.Application;

// The decal records of a complete project in undo and redo (engine D-PRJ-004 15.14). A decal keeps a record beside the parts it
// derives: its source, its layout, its groups with their filaments, its parameters. The engine's project summary lists, per
// object, what of each record the decal key does not cover (objects[].decals), so the comparison of a history step sees a record
// that differs. While the restore point of the target state is held the record comes back with that point. Without the point the
// filaments of the volume groups (raise, engrave, inlay, base plate) are set with the command the decal row itself sends; any
// other field of a record stays as the engine holds it, and the step says so (15.6).
public sealed partial class EditorSession
{
    /// <summary>A decal whose volume groups get other filaments: per group key, the filament the target state shows.</summary>
    internal sealed record ProjectDecalFilamentEdit(ulong ObjectId, string Key, IReadOnlyDictionary<int, int> Filaments);

    /// <summary>The decals of <paramref name="from"/> whose volume groups hold other filaments than in <paramref name="to"/>.
    /// Objects are matched by id, decals by key; a decal counts only when both summaries list the same groups for it (their count,
    /// and in the same order their group keys and effects). The filament of a paint group is left alone: it is part of the decal
    /// key, and setting it derives the paint again. A summary without "decals" (an older engine) gives nothing.</summary>
    internal static IReadOnlyList<ProjectDecalFilamentEdit> ProjectDecalFilamentDiff(JsonElement from, JsonElement to)
    {
        var edits = new List<ProjectDecalFilamentEdit>();
        if (!from.TryGetProperty("objects", out var fromObjects) || !to.TryGetProperty("objects", out var toObjects)) return edits;
        var source = fromObjects.EnumerateArray().ToDictionary(o => o.GetProperty("id").GetUInt64());
        foreach (var target in toObjects.EnumerateArray())
        {
            var id = target.GetProperty("id").GetUInt64();
            if (!source.TryGetValue(id, out var now) || !SummaryDecals(now, out var held) || !SummaryDecals(target, out var wanted)) continue;
            foreach (var decal in wanted.EnumerateArray())
            {
                var key = decal.GetProperty("key").GetString()!;
                var present = held.EnumerateArray().FirstOrDefault(d => d.GetProperty("key").GetString() == key);
                if (present.ValueKind != JsonValueKind.Object) continue;
                var a = present.GetProperty("groups"); var b = decal.GetProperty("groups");
                var same = a.GetArrayLength() == b.GetArrayLength();
                var filaments = new Dictionary<int, int>();
                for (var k = 0; same && k < a.GetArrayLength(); k++)
                {
                    var groupKey = a[k].GetProperty("groupKey").GetInt32(); var effect = a[k].GetProperty("effect").GetString();
                    same = groupKey == b[k].GetProperty("groupKey").GetInt32() && effect == b[k].GetProperty("effect").GetString();
                    var filament = b[k].GetProperty("filament").GetInt32();
                    if (same && effect != DecalProtocol.Paint && a[k].GetProperty("filament").GetInt32() != filament) filaments[groupKey] = filament;
                }
                if (same && filaments.Count != 0) edits.Add(new(id, key, filaments));
            }
        }
        return edits;
    }

    private static bool SummaryDecals(JsonElement obj, out JsonElement decals) => obj.TryGetProperty("decals", out decals) && decals.ValueKind == JsonValueKind.Array;

    /// <summary>Brings the filaments of native's decal volume groups to those <paramref name="shown"/> lists, one command a decal:
    /// the update the decal row sends, built from the engine's own list (the decal's session id, its groups, its stored parameters
    /// as they are; no source, no placement). It runs before the object and part filaments: the command also writes the record's
    /// filament to the decal's object or part, and those replays then set the numbers the target state shows.
    /// A decal the engine refuses to edit (its object on a locked plate, waiting for a confirmation, ...) keeps its
    /// record, and the comparison after the replays reports it. A failed read or a broken link stops the step. The returned
    /// authority is native after the last command that succeeded, also when a later one failed.</summary>
    private async Task<(ProjectReadAuthority Native, long Scene, KernelResult? Failure)> ReplayProjectDecalFilamentsAsync(ProjectReadAuthority native, long scene, JsonElement shown)
    {
        foreach (var edit in ProjectDecalFilamentDiff(native.Summary, shown))
        {
            var read = await worker.RequestAsync(DecalProtocol.ProjectList,
                new { sessionId = SessionId, authorityId = native.AuthorityId, expectedNativeRevision = native.NativeRevision, objectId = edit.ObjectId }, lifetime.Token);
            if (read.ErrorCode != ErrorCode.Success) return (native, scene, new(read.ErrorCode, read.Message));
            JsonObject? update; ulong? plate;
            try
            {
                update = ProjectDecalFilamentUpdate(read.Data, native, edit);
                // The plate the decal row's own edit names now: the object's instance on the current plate, else its first one's
                // (on no plate: the current plate).
                var plates = ProjectPlates(native.Summary);
                plate = DecalPlate(plates, plates.FirstOrDefault(p => p.EntityId == native.ActivePlateId)?.Index ?? 0, ObjectIds(native.Summary)[edit.ObjectId]);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or IndexOutOfRangeException)
            { return (native, scene, new(ErrorCode.ProtocolMismatch, "project-decal-list: " + ex.Message)); }
            if (update is null) return (native, scene, new(ErrorCode.ProtocolMismatch, "project-decal-list does not match the project summary."));
            if (plate is not { } named) continue;
            var response = await worker.RequestAsync(DecalProtocol.ProjectEdit,
                DecalPayload.ForProject(update, SessionId, native.AuthorityId, native.NativeRevision, scene, checked(scene + 1), named, null), lifetime.Token);
            // The engine's own refusals of an edit. (A reply that says the edit was applied and could not be read back is none.)
            if (response.ErrorCode is ErrorCode.InvalidArgument or ErrorCode.Unsupported
                && !(response.Data is { ValueKind: JsonValueKind.Object } data && data.TryGetProperty("readbackFailed", out _))) continue;
            var step = await ProjectEditReplyAsync(DecalProtocol.ProjectEdit, response, native);
            if (!step.IsSuccess || step.Value is null) return (native, scene, new(step.ErrorCode, step.Message));
            native = step.Value; scene = native.PublishedSceneRevision;
        }
        return (native, scene, null);
    }

    /// <summary>The update of one decal from the engine's list of its object: null when the list is not native's or does not
    /// hold the decal.</summary>
    private static JsonObject? ProjectDecalFilamentUpdate(JsonElement? list, ProjectReadAuthority native, ProjectDecalFilamentEdit edit)
    {
        if (list is not { ValueKind: JsonValueKind.Object } bound || bound.GetProperty("authorityId").GetGuid() != native.AuthorityId
            || bound.GetProperty("nativeRevision").GetUInt64() != native.NativeRevision) return null;
        var decal = DecalRead.List(bound).Where(o => o.ObjectId == edit.ObjectId).SelectMany(o => o.Decals).FirstOrDefault(d => d.Key == edit.Key);
        if (decal is null) return null;
        var groups = decal.Groups.Select(g => new DecalGroupSpec(edit.Filaments.GetValueOrDefault(g.GroupKey, g.Filament), g.Effect, g.GroupKey)).ToArray();
        // The parameters as the engine stores them, not through the panel's defaults: three are words, the others numbers.
        var parameters = new JsonObject();
        foreach (var (name, text) in decal.Params)
            parameters[name] = DecalShapeParams.Words.Contains(name) ? JsonValue.Create(text) : JsonValue.Create(double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture));
        return DecalPayload.Update(decal.Decal, groups, parameters, null, null);
    }
}
