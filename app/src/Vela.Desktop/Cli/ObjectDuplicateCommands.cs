using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Application;
using Vela.Contracts;
namespace Vela.Desktop.Cli;

/// <summary>object.duplicate: the Clone row of the object menu (Ctrl+K) from the command line: the objects are selected like their
/// list rows and cloned through the row's own call, with the dialog's two answers (number of copies, arrange the plate afterwards)
/// given as options. One undo step.</summary>
internal static class ObjectDuplicateCommands
{
    [CliCommand("object", Name = "duplicate", Description = "Copy objects like the object menu's Clone (Ctrl+K): each object is copied --count "
        + "times with its parts, filaments, settings, paint and instances; the copies are new objects at the end of the list. One undo step, "
        + "whatever the number. The copies go on the ACTIVE plate, wherever the source stands (plate.select first to put them on another "
        + "plate). Without --arrange nothing else moves, and where a copy lands depends on the project. Model-mode project: a copy of one "
        + "object goes beside its source, to the nearest free place of a grid that starts at the source and steps by the source's size plus "
        + "1 mm in X and in Y (a source on another plate than the active one: the grid starts at the middle of the active plate's bed); "
        + "several objects copied together move as one group, and every copy of the group gets the same place, so with --count above 1 the "
        + "copies of one source lie on top of each other: give --arrange or move them. Complete 3MF project: each copy is placed like an "
        + "added model, in the middle of the active plate's bed when the plate is empty, else at a free place among the objects on it, "
        + "not relative to its source. A copy may lie outside the bed when the plate is full (\"inside_bed\" says so). With --arrange (the "
        + "dialog's \"Auto arrange plate after cloning\") the active plate is arranged afterwards: every object on it may move, and an object that finds no place is put beside the plates and listed in \"not_placed\" (object, name, why). The reply "
        + "lists every new object: its index, its name, the object it copies (\"from\"; null when two of the sources have the same name "
        + "and parts), its plate and plate_origin and its world box (min, max) as object.list gives them, so object.move can take it from "
        + "there. Afterwards the app's clipboard holds the sources, as after the menu row; the selection is the sources in a model-mode "
        + "project and the last copies in a complete project. Refused where the row is not offered: a busy project, an open dialog, "
        + "another view than Prepare, the assembly view, an open tool (the Move / Rotate / Scale panel may stay open), a source on a "
        + "locked plate, a locked active plate.", Tags = ["mutating"])]
    [CliArg("objects", "The objects: indices and ranges, e.g. 1,3,5-9, or all.", Required = true)]
    [CliArg("count", "Copies of each object: 1 to 1000 (default 1).")]
    [CliArg("arrange", "Arrange the active plate afterwards (every object on it may move).", Flag = true)]
    private static async Task<CliReply> Duplicate(CliContext c)
    {
        var (window, error) = c.Workspace();
        return error ?? await DuplicateOn(c, window!);
    }

    internal static async Task<CliReply> DuplicateOn(CliContext c, MainWindow w)
    {
        var count = c.Int("count");
        if (!count.IsSuccess) return CliContext.Usage(count.Message!);
        var copies = count.Value ?? 1;
        if (copies is < 1 or > EditorSession.MaximumCloneCopies) return CliContext.Usage("--count takes 1 to " + EditorSession.MaximumCloneCopies + ".");
        var arrange = c.Flag("arrange");
        // the sources checked like object.assemble's (Prepare view, no dialog, no typed draft, none on a locked plate)
        var (objects, refused) = ObjectAssembleCommands.Targets(c, w, 1);
        if (refused is not null) return refused;
        if (w.CliOpenToolBesidesTransform is { } tool)
            return CliContext.Refused(ErrorCode.Unsupported, "tool_open", "The " + tool + " tool is open: finish or close it first.", new JsonObject { ["tool"] = tool });
        // the copies are pasted on the active plate
        var active = w.CliEditor.ActivePlateIndex;
        if (w.CliEditor.Plates.ElementAtOrDefault(active) is { Locked: true })
            return CliContext.Refused(ErrorCode.Unsupported, "plate_locked", "The copies go on the active plate and plate " + active
                + " is locked: select another plate (plate.select) or unlock it.", new JsonObject { ["plate"] = active });
        var before = Objects(w);
        var sources = objects!.Select(o => (Object: o, Signature: Signature(before[o]))).ToArray();
        var selected = await w.CliSelectManyAsync(objects!, null);
        if (!selected.IsSuccess) return selected.ErrorCode == ErrorCode.Busy ? CliContext.Busy(selected.Message!) : CliContext.Failed(selected);
        if (CliContext.Admit(w) is { } busy) return busy;
        if (!w.CloneAvailable) return CliContext.Refused(ErrorCode.Unsupported, "unavailable", "Clone is not available now (the engine cannot append models to this project).");
        var revision = w.CliEditor.Document.Revision; var depth = w.CliUndoDepth;
        var started = System.Diagnostics.Stopwatch.StartNew();
        var result = await w.CliCloneSelectionAsync(copies, arrange);
        if (!result.IsSuccess) return CliContext.Failed(new KernelResult(result.ErrorCode, result.Message), "duplicate_failed");
        // Objects the arrange found no place for: beside the plates, not printed.
        var missing = (result.Value?.Items ?? []).Where(x => x.Missing).Select(x => (JsonNode)new JsonObject { ["object"] = x.ObjectIndex, ["name"] = x.Name, ["why"] = x.Status }).ToArray();

        // The copies are appended: every object after the ones that were there. Each is listed as object.list lists it.
        var listed = WorkspaceCommands.ObjectListOn(w).Data?["objects"] as JsonArray ?? [];
        var after = Objects(w);
        var created = new JsonArray();
        for (var k = before.Length; k < after.Length && k < listed.Count; k++)
        {
            var entry = listed[k]!;
            var signature = Signature(after[k]);
            var from = sources.Where(s => s.Signature == signature).Select(s => (int?)s.Object).ToArray();
            created.Add(new JsonObject
            {
                ["object"] = k, ["name"] = entry["name"]?.DeepClone(), ["from"] = from.Length == 1 ? from[0] : null,
                ["instances"] = entry["instances"]?.DeepClone(), ["plate"] = entry["plate"]?.DeepClone(), ["plate_origin"] = entry["plate_origin"]?.DeepClone(),
                ["min"] = entry["min"]?.DeepClone(), ["max"] = entry["max"]?.DeepClone(), ["inside_bed"] = entry["inside_bed"]?.DeepClone(),
            });
        }
        return CliContext.Ok(new JsonObject
        {
            ["created"] = created, ["copies"] = copies, ["arranged"] = arrange, ["not_placed"] = new JsonArray(missing), ["active_plate"] = w.CliEditor.ActivePlateIndex, ["objects_now"] = after.Length,
            ["undo_steps"] = w.CliUndoDepth - depth, ["revision_before"] = revision, ["revision"] = w.CliEditor.Document.Revision,
            ["transforms_pending"] = w.TransformsPending, ["can_undo"] = w.CliEditor.Document.CanUndo, ["ms"] = started.ElapsedMilliseconds,
        });
    }

    /// <summary>The objects of the engine's scene, in index order.</summary>
    private static JsonElement[] Objects(MainWindow w) =>
        w.CliEditor.Document.Snapshot().Geometry?.Json is { ValueKind: JsonValueKind.Object } scene && scene.TryGetProperty("objects", out var objects)
        && objects.ValueKind == JsonValueKind.Array ? [.. objects.EnumerateArray()] : [];

    /// <summary>What a copy has in common with its source and, mostly, not with another object: the name and the parts' names and
    /// types in order.</summary>
    private static string Signature(JsonElement obj) =>
        JsonSerializer.Serialize(new object?[]
        {
            obj.TryGetProperty("name", out var name) ? name.GetString() : null,
            obj.TryGetProperty("volumes", out var volumes) && volumes.ValueKind == JsonValueKind.Array
                ? volumes.EnumerateArray().Select(v => new object?[] { v.TryGetProperty("name", out var n) ? n.GetString() : null, ObjectAssembleCommands.VolumeTypeNumber(v) }).ToArray()
                : [],
        });
}
