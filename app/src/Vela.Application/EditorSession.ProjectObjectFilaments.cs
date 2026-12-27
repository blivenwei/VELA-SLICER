using System.Globalization;
using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

// Per-object / per-part filament in a complete project: Worker "project-object-config" sets "extruder" on the object (native
// clears the own value of its model parts, also when the object is set to the number it has; a modifier keeps its own) or on a
// part (0 = follows the object); the summary read back from the reply is the truth.
public sealed partial class EditorSession
{
    internal sealed record ProjectExtruderEdit(ulong ObjectId, long VolumeId, int Extruder);

    private async Task<KernelResult> SetProjectObjectFilamentAsync(SceneSnapshot previous, ProjectReadAuthority authority,
        int objectIndex, int volumeIndex, int filament)
    {
        if (previous.Revision != authority.PublishedSceneRevision || previous.InputIdentity != authority.Identity)
            return new(ErrorCode.Cancelled, "Scene changed before the filament assignment.");
        var objects = authority.Summary.GetProperty("objects");
        if (objectIndex < 0 || objectIndex >= objects.GetArrayLength()) return new(ErrorCode.InvalidArgument, "Object index outside the project.");
        var obj = objects[objectIndex];
        var volumes = obj.GetProperty("volumes");
        if (volumeIndex < -1 || volumeIndex >= volumes.GetArrayLength()) return new(ErrorCode.InvalidArgument, "Part index outside the object.");
        if (filament < (volumeIndex < 0 ? 1 : 0)) return new(ErrorCode.InvalidArgument, "Filament must be 1 or more (0 = follow the object, parts only).");
        if (HoldsFilament(obj, volumeIndex, filament)) return new(ErrorCode.Success);
        var edit = new ProjectExtruderEdit(obj.GetProperty("id").GetUInt64(), volumeIndex < 0 ? -1 : checked((long)volumes[volumeIndex].GetProperty("id").GetUInt64()), filament);
        var applied = await RequestProjectObjectConfigAsync(authority, previous.Revision, edit);
        if (!applied.IsSuccess || applied.Value is null) return new(applied.ErrorCode, applied.Message);
        var next = applied.Value;
        var unchanged = ProjectFilamentsUnchanged(authority, next, [objectIndex]);
        if (!Document.TryPublish(previous.Revision, () =>
        {
            if (Document.Snapshot().ContentKey != previous.ContentKey) throw new OperationCanceledException("Scene identity changed before publication.");
            // The engine changed nothing (the number it held already, nothing to clear): the Document follows its revision, no undo step,
            // and the plate's slice result stays current (the original keeps it too: its Print::apply finds no changed option).
            if (unchanged) Document.RebindRolledBackProject(next, sliceInputUnchanged: true);
            else Document.EditReadAuthority(next, ProjectGeometry(next, previous.Geometry));
        })) return new(ErrorCode.Cancelled, "Scene changed while assigning the filament.");
        return new(ErrorCode.Success);
    }

    /// <summary>The engine's reply holds the same own filament numbers as before in every object of <paramref name="touched"/> (by
    /// index: a filament command lists the same objects and parts): the commands changed nothing. False when a summary does not read.</summary>
    private static bool ProjectFilamentsUnchanged(ProjectReadAuthority before, ProjectReadAuthority after, IEnumerable<int> touched)
    {
        try
        {
            var a = before.Summary.GetProperty("objects"); var b = after.Summary.GetProperty("objects");
            if (a.GetArrayLength() != b.GetArrayLength()) return false;
            foreach (var o in touched.Distinct())
                if (o < 0 || o >= a.GetArrayLength() || !SameOwnFilaments(a[o], b[o])) return false;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { return false; }
    }

    /// <summary>Sends one object/part setting at <paramref name="expectedSceneRevision"/>; the rebound authority is one scene
    /// revision later. Not cancellable once sent (the Worker reply decides).</summary>
    private async Task<KernelResult<ProjectReadAuthority>> RequestProjectObjectConfigAsync(ProjectReadAuthority authority, long expectedSceneRevision,
        ProjectExtruderEdit edit)
    {
        var config = JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["extruder"] = edit.Extruder.ToString(CultureInfo.InvariantCulture) });
        var request = new ProjectObjectConfigurationInput(SessionId, authority.AuthorityId, authority.NativeRevision,
            expectedSceneRevision, checked(expectedSceneRevision + 1), edit.ObjectId, edit.VolumeId, config);
        var response = await worker.RequestAsync("project-object-config", request, lifetime.Token);
        return await ProjectEditReplyAsync("project-object-config", response, authority);
    }

    /// <summary>The native settings that turn <paramref name="from"/>'s filaments into <paramref name="to"/>'s, at one level:
    /// the objects' (<paramref name="parts"/> false) or the parts' own numbers. Objects and parts are matched by id; one that only
    /// one summary lists is left alone.</summary>
    internal static IReadOnlyList<ProjectExtruderEdit> ProjectExtruderDiff(JsonElement from, JsonElement to, bool parts)
    {
        var edits = new List<ProjectExtruderEdit>();
        if (!from.TryGetProperty("objects", out var fromObjects) || !to.TryGetProperty("objects", out var toObjects)) return edits;
        var source = fromObjects.EnumerateArray().ToDictionary(o => o.GetProperty("id").GetUInt64());
        foreach (var target in toObjects.EnumerateArray())
        {
            var id = target.GetProperty("id").GetUInt64();
            if (!source.TryGetValue(id, out var now)) continue;
            if (!parts)
            {
                if (ObjectExtruder(now) != ObjectExtruder(target)) edits.Add(new(id, -1, ObjectExtruder(target)));
                continue;
            }
            var nowParts = now.GetProperty("volumes").EnumerateArray().ToDictionary(v => v.GetProperty("id").GetUInt64(), OwnExtruder);
            foreach (var part in target.GetProperty("volumes").EnumerateArray())
            {
                var volume = part.GetProperty("id").GetUInt64();
                if (nowParts.TryGetValue(volume, out var own) && own != OwnExtruder(part)) edits.Add(new(id, checked((long)volume), OwnExtruder(part)));
            }
        }
        return edits;
    }

    /// <summary>Brings native's object and part filaments to those of <paramref name="shown"/>: the objects' numbers first, then
    /// the parts' that differ in the summary the engine returned after them. Which own numbers an object's command clears is the
    /// engine's rule; it is read from the reply, never assumed here (engine D-PRJ-004 15.5 step 4). The returned authority is
    /// native after the last command that succeeded, also when a later one failed.</summary>
    private async Task<(ProjectReadAuthority Native, long Scene, KernelResult? Failure)> ReplayProjectFilamentsAsync(ProjectReadAuthority native, long scene, JsonElement shown)
    {
        foreach (var parts in new[] { false, true })
            foreach (var edit in ProjectExtruderDiff(native.Summary, shown, parts))
            {
                var step = await RequestProjectObjectConfigAsync(native, scene, edit);
                if (!step.IsSuccess || step.Value is null) return (native, scene, new(step.ErrorCode, step.Message));
                native = step.Value; scene = native.PublishedSceneRevision;
            }
        return (native, scene, null);
    }

    /// <summary>The project's meshes recoloured from <paramref name="authority"/>'s summary: a part uses its own extruder when set,
    /// else its object's.</summary>
    internal static SceneGeometry? ProjectGeometry(ProjectReadAuthority authority, SceneGeometry? previous)
    {
        if (previous is null) return null;
        var effective = new Dictionary<(int, int), int>();
        var objects = authority.Summary.TryGetProperty("objects", out var listed) && listed.ValueKind == JsonValueKind.Array ? listed.EnumerateArray().ToArray() : [];
        for (var o = 0; o < objects.Length; o++)
        {
            var objectExtruder = ObjectExtruder(objects[o]);
            var v = 0;
            foreach (var part in objects[o].GetProperty("volumes").EnumerateArray())
            {
                var own = OwnExtruder(part);
                effective[(o, v++)] = own > 0 ? own : objectExtruder;
            }
        }
        var meshes = new List<RenderMesh>();
        // The instances on no plate come last, in the colours of the first plate.
        foreach (var (shown, configuration) in authority.Plates.Select(p => (p.Geometry, p.ConfigurationJson))
            .Append((authority.OffPlateGeometry, authority.Plates[0].ConfigurationJson)))
        {
            if (shown is not { } geometry) continue;
            using var config = JsonDocument.Parse(configuration);
            foreach (var mesh in geometry.Meshes)
            {
                if (!effective.TryGetValue((mesh.ObjectIndex, mesh.VolumeIndex), out var extruder)) { meshes.Add(mesh); continue; }
                var slot = Math.Max(0, extruder - 1);
                meshes.Add(mesh with { MaterialSlot = slot, Color = MaterialColor(config.RootElement, slot, authority.Summary) });
            }
        }
        return new(authority.Summary.Clone(), meshes.AsReadOnly());
    }

    /// <summary>The filament number of an object (<paramref name="volumeIndex"/> -1) or of one of its parts as the scene summary of
    /// either document mode holds it, read the way a filament command decides whether it changes anything
    /// (<see cref="HoldsFilament"/>): an object's is the one it prints with (1 without a number of its own); a model part's is its
    /// own, else its object's; a modifier's is its own, else -1 (it changes no filament); every other part has none (-1). Null
    /// when the summary does not list the item.</summary>
    public static int? ShownFilament(JsonElement scene, int objectIndex, int volumeIndex)
    {
        if (scene.ValueKind != JsonValueKind.Object || !scene.TryGetProperty("objects", out var objects) || objects.ValueKind != JsonValueKind.Array
            || objectIndex < 0 || objectIndex >= objects.GetArrayLength()) return null;
        var obj = objects[objectIndex];
        if (volumeIndex < 0) return ObjectExtruder(obj);
        if (!obj.TryGetProperty("volumes", out var volumes) || volumes.ValueKind != JsonValueKind.Array || volumeIndex >= volumes.GetArrayLength()) return null;
        var volume = volumes[volumeIndex];
        var own = OwnExtruder(volume);
        return (VolumeType)VolumeTypeOf(volume) switch
        {
            VolumeType.Part => own > 0 ? own : ObjectExtruder(obj),
            VolumeType.Modifier => own > 0 ? own : -1,
            _ => -1,
        };
    }

    // Summary config values are native serialized strings; an object without its own value prints on filament 1.
    private static int ObjectExtruder(JsonElement obj) => Math.Max(1, ConfigExtruder(obj));
    private static int OwnExtruder(JsonElement volume) => ConfigExtruder(volume);
    private static int ConfigExtruder(JsonElement element) =>
        element.TryGetProperty("config", out var config) && config.ValueKind == JsonValueKind.Object && config.TryGetProperty("extruder", out var value)
        && int.TryParse(value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
            ? number : 0;
}
