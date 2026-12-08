using System.Globalization;
using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

// Per-object / per-part filament in a complete project: Worker "project-object-config" sets "extruder" on the object (native
// clears its parts' own value) or on a part (0 = follows the object); the summary read back from the reply is the truth.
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
        var current = volumeIndex < 0 ? ObjectExtruder(obj) : OwnExtruder(volumes[volumeIndex]);
        if (current == filament) return new(ErrorCode.Success);
        var edit = new ProjectExtruderEdit(obj.GetProperty("id").GetUInt64(), volumeIndex < 0 ? -1 : checked((long)volumes[volumeIndex].GetProperty("id").GetUInt64()), filament);
        var applied = await RequestProjectObjectConfigAsync(authority, previous.Revision, edit);
        if (!applied.IsSuccess || applied.Value is null) return new(applied.ErrorCode, applied.Message);
        var next = applied.Value;
        if (!Document.TryPublish(previous.Revision, () =>
        {
            if (Document.Snapshot().ContentKey != previous.ContentKey) throw new OperationCanceledException("Scene identity changed before publication.");
            Document.EditReadAuthority(next, ProjectGeometry(next, previous.Geometry));
        })) return new(ErrorCode.Cancelled, "Scene changed while assigning the filament.");
        return new(ErrorCode.Success);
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

    /// <summary>The native settings that turn <paramref name="from"/>'s object/part filaments into <paramref name="to"/>'s: objects
    /// first (they clear the parts' own values), then the parts that still differ.</summary>
    internal static IReadOnlyList<ProjectExtruderEdit> ProjectExtruderDiff(JsonElement from, JsonElement to)
    {
        var edits = new List<ProjectExtruderEdit>();
        if (!from.TryGetProperty("objects", out var fromObjects) || !to.TryGetProperty("objects", out var toObjects)) return edits;
        var source = fromObjects.EnumerateArray().ToDictionary(o => o.GetProperty("id").GetUInt64());
        foreach (var target in toObjects.EnumerateArray())
        {
            var id = target.GetProperty("id").GetUInt64();
            if (!source.TryGetValue(id, out var now)) continue;
            var objectSet = ObjectExtruder(now) != ObjectExtruder(target);
            if (objectSet) edits.Add(new(id, -1, ObjectExtruder(target)));
            var nowParts = now.GetProperty("volumes").EnumerateArray().ToDictionary(v => v.GetProperty("id").GetUInt64(), OwnExtruder);
            foreach (var part in target.GetProperty("volumes").EnumerateArray())
            {
                var volume = part.GetProperty("id").GetUInt64();
                if (!nowParts.TryGetValue(volume, out var own)) continue;
                var after = objectSet ? 0 : own;
                if (after != OwnExtruder(part)) edits.Add(new(id, checked((long)volume), OwnExtruder(part)));
            }
        }
        return edits;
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
        foreach (var plate in authority.Plates)
        {
            if (plate.Geometry is not { } geometry) continue;
            using var config = JsonDocument.Parse(plate.ConfigurationJson);
            foreach (var mesh in geometry.Meshes)
            {
                if (!effective.TryGetValue((mesh.ObjectIndex, mesh.VolumeIndex), out var extruder)) { meshes.Add(mesh); continue; }
                var slot = Math.Max(0, extruder - 1);
                meshes.Add(mesh with { MaterialSlot = slot, Color = MaterialColor(config.RootElement, slot, authority.Summary) });
            }
        }
        return new(authority.Summary.Clone(), meshes.AsReadOnly());
    }

    // Summary config values are native serialized strings; an object without its own value prints on filament 1.
    private static int ObjectExtruder(JsonElement obj) => Math.Max(1, ConfigExtruder(obj));
    private static int OwnExtruder(JsonElement volume) => ConfigExtruder(volume);
    private static int ConfigExtruder(JsonElement element) =>
        element.TryGetProperty("config", out var config) && config.ValueKind == JsonValueKind.Object && config.TryGetProperty("extruder", out var value)
        && int.TryParse(value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
            ? number : 0;
}
