using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Contracts;
namespace Vela.Desktop.Cli;

/// <summary>Assemble several objects into one and delete objects from the command line (D-AUT-006): the multi-selection menu's
/// "Assemble" and the Delete key, one undo step each, for assistants that put a model together from parts on several plates.</summary>
internal static class ObjectAssembleCommands
{
    [CliCommand("object", Name = "assemble", Description = "Assemble several objects into ONE object like the multi-selection menu's Assemble: "
        + "every part keeps its place, its filament and its colour paint; parts may then be moved freely inside the new object "
        + "(object.transform with \"part\"), only the whole object stays on the bed. One undo step. Replies with the new object's index, "
        + "its parts in order and, per part, the object (and its part) it came from.", Tags = ["mutating"])]
    [CliArg("objects", "The objects: indices and ranges, e.g. 1,3,5-9 (at least two).", Required = true)]
    [CliArg("name", "Name of the new object (default the translated \"Assembly\", as the menu names it).")]
    private static async Task<CliReply> Assemble(CliContext c)
    {
        var (window, error) = c.Workspace();
        return error ?? await AssembleOn(c, window!);
    }

    internal static async Task<CliReply> AssembleOn(CliContext c, MainWindow w)
    {
        var (objects, refused) = Targets(c, w, 2);
        if (refused is not null) return refused;
        var scene = w.CliEditor.Document.Snapshot().Geometry?.Json;
        // the merged object holds the targets' volumes in object order, sorted by kind (parts, negative volumes, modifiers, ...)
        // as the original's ModelObject::sort_volumes does; a stable sort of the sources the same way says where each one went
        var sources = new List<(int Object, int Part, string? Name, int Type)>();
        foreach (var o in objects!.OrderBy(x => x))
        {
            var obj = scene!.Value.GetProperty("objects")[o];
            if (!obj.TryGetProperty("volumes", out var v)) continue;
            for (var p = 0; p < v.GetArrayLength(); p++) sources.Add((o, p, VolumeName(scene.Value, o, p), VolumeTypeNumber(v[p])));
        }
        sources = [.. sources.OrderBy(x => x.Type)];
        var selected = await w.CliSelectManyAsync(objects!, null);
        if (!selected.IsSuccess) return selected.ErrorCode == ErrorCode.Busy ? CliContext.Busy(selected.Message!) : CliContext.Failed(selected);
        if (!w.CliCanAssemble)
            return CliContext.Refused(ErrorCode.Unsupported, "not_assemblable", "Assemble does not apply to these objects (an object with several instances, "
                + "a text or decal object, or the engine cannot serve it).");
        if (CliContext.Admit(w) is { } busy) return busy;
        var before = w.CliEditor.Document.Revision;
        var started = System.Diagnostics.Stopwatch.StartNew();
        var result = await w.CliAssembleAsync(c.Arg("name"));
        if (!result.IsSuccess)
            return result.ErrorCode == ErrorCode.Busy ? CliContext.Busy(result.Message ?? "busy") : CliContext.Failed(result, "assemble_failed");
        var after = w.CliEditor.Document.Snapshot().Geometry?.Json;
        var count = after is { } a && a.TryGetProperty("objects", out var all) ? all.GetArrayLength() : 0;
        var index = count - 1;
        var parts = new JsonArray();
        if (index >= 0 && after!.Value.GetProperty("objects")[index].TryGetProperty("volumes", out var newVolumes))
            for (var p = 0; p < newVolumes.GetArrayLength(); p++)
            {
                var name = VolumeName(after.Value, index, p);
                var known = newVolumes.GetArrayLength() == sources.Count && sources[p].Name == name && sources[p].Type == VolumeTypeNumber(newVolumes[p]);
                parts.Add(new JsonObject
                {
                    ["part"] = p, ["name"] = name, ["type"] = VolumeType(newVolumes[p]),
                    ["from_object"] = known ? sources[p].Object : null, ["from_part"] = known ? sources[p].Part : null,
                });
            }
        return CliContext.Ok(new JsonObject
        {
            ["object"] = index, ["name"] = index >= 0 ? after!.Value.GetProperty("objects")[index].TryGetProperty("name", out var n) ? n.GetString() : null : null,
            ["parts"] = parts, ["merged"] = new JsonArray(objects!.Select(o => (JsonNode?)o).ToArray()), ["objects_now"] = count,
            ["undo_steps"] = 1, ["revision_before"] = before, ["revision"] = w.CliEditor.Document.Revision, ["ms"] = started.ElapsedMilliseconds,
        });
    }

    [CliCommand("object", Name = "delete", Description = "Delete objects like selecting their rows and pressing Delete: one undo step. The objects "
        + "after them move up in the list (indices change).", Tags = ["mutating"])]
    [CliArg("objects", "The objects: indices and ranges, e.g. 1,3,5-9, or all.", Required = true)]
    private static async Task<CliReply> Delete(CliContext c)
    {
        var (window, error) = c.Workspace();
        return error ?? await DeleteOn(c, window!);
    }

    internal static async Task<CliReply> DeleteOn(CliContext c, MainWindow w)
    {
        var (objects, refused) = Targets(c, w, 1);
        if (refused is not null) return refused;
        var scene = w.CliEditor.Document.Snapshot().Geometry?.Json;
        var names = new JsonArray(objects!.Select(o => (JsonNode?)new JsonObject { ["object"] = o, ["name"] = VolumeName(scene!.Value, o, -1) }).ToArray());
        var selected = await w.CliSelectManyAsync(objects!, null);
        if (!selected.IsSuccess) return selected.ErrorCode == ErrorCode.Busy ? CliContext.Busy(selected.Message!) : CliContext.Failed(selected);
        if (!w.CliCanDelete) return CliContext.Refused(ErrorCode.Unsupported, "not_deletable", "The objects cannot be deleted now (a tool that holds them is open).");
        if (CliContext.Admit(w) is { } busy) return busy;
        var before = w.CliEditor.Document.Revision;
        var result = await w.CliDeleteSelectionAsync();
        if (!result.IsSuccess)
            return result.ErrorCode == ErrorCode.Busy ? CliContext.Busy(result.Message ?? "busy") : CliContext.Failed(result, "delete_failed");
        var after = w.CliEditor.Document.Snapshot().Geometry?.Json;
        return CliContext.Ok(new JsonObject
        {
            ["deleted"] = names, ["objects_now"] = after is { } a && a.TryGetProperty("objects", out var all) ? all.GetArrayLength() : 0,
            ["undo_steps"] = 1, ["revision_before"] = before, ["revision"] = w.CliEditor.Document.Revision,
        });
    }

    /// <summary>The --objects list checked like object.transform's targets (Prepare page, no dialog, no typed draft, not on a locked plate).</summary>
    internal static (IReadOnlyList<int>? Objects, CliReply? Refused) Targets(CliContext c, MainWindow w, int least)
    {
        var scene = w.CliEditor.Document.Snapshot().Geometry?.Json;
        var count = scene is { } json && json.TryGetProperty("objects", out var all) ? all.GetArrayLength() : 0;
        var parsed = IndexList.Parse(c.Arg("objects")!, count, "--objects");
        if (!parsed.IsSuccess) return (null, CliContext.Usage(parsed.Message!));
        var objects = parsed.Value!;
        if (objects.Count < least) return (null, CliContext.Usage("--objects needs at least " + least + " objects."));
        if (w.AssemblyViewActive) return (null, CliContext.Refused(ErrorCode.Unsupported, "assembly_view", "The assembly view is open (close it first)."));
        foreach (var o in objects)
            if (ObjectTransformCommands.Prepare(w, o, null) is { } refused) return (null, refused);
        return (objects, null);
    }

    internal static string? VolumeName(JsonElement scene, int o, int v)
    {
        if (!scene.TryGetProperty("objects", out var objects) || o < 0 || o >= objects.GetArrayLength()) return null;
        var obj = objects[o];
        if (v < 0) return obj.TryGetProperty("name", out var n) ? n.GetString() : null;
        return obj.TryGetProperty("volumes", out var vols) && v < vols.GetArrayLength() && vols[v].TryGetProperty("name", out var vn) ? vn.GetString() : null;
    }

    internal static int VolumeTypeNumber(JsonElement volume) =>
        volume.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.Number && t.TryGetInt32(out var k) ? k : 0;

    /// <summary>The part kinds by number (libslic3r ModelVolumeType order, the order of <see cref="Vela.Contracts.VolumeType"/>): what
    /// the object list prints and object.part_add --type takes.</summary>
    internal static readonly string[] VolumeTypeNames = ["model_part", "negative_volume", "modifier", "support_blocker", "support_enforcer"];

    /// <summary>The part's kind as the object list shows it (libslic3r ModelVolumeType order).</summary>
    internal static string VolumeType(JsonElement volume) =>
        VolumeTypeNumber(volume) is var number && number >= 0 && number < VolumeTypeNames.Length ? VolumeTypeNames[number] : "type_" + number;
}
