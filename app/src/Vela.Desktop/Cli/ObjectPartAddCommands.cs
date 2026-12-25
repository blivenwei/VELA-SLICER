using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Application;
using Vela.Contracts;
namespace Vela.Desktop.Cli;

/// <summary>object.part_add: the object menu's "Add part / Add negative part / Add modifier / Add support blocker / Add support
/// enforcer" rows from the command line: a primitive beside the instance (Cube ... Torus) or model files (Load...), one undo step,
/// through the same engine calls and on the same busy card as the rows. Size and place are object.scale --part and object.move --part.</summary>
internal static class ObjectPartAddCommands
{
    [CliCommand("object", Name = "part_add", Description = "Add a part to an object like the object menu's Add part / Add negative part / Add modifier / "
        + "Add support blocker / Add support enforcer rows; give exactly one of --shape and --path. --shape adds a primitive like the Cube ... "
        + "Torus rows: a tenth of the bed's longer side in size (world mm along the world axes, whatever the instance's turn and scale), "
        + "outside the instance's box against its right side (+X), flush with its front (lowest Y) and its bottom. --path adds model files like "
        + "the Load... row, each file one part named after the file. Where a file lands (its coordinates are not world coordinates): a point P "
        + "of the file goes to P - S in the object's own coordinates, S being the source offset of the object's first part (the centre of the "
        + "bounding box of the mesh that part was read from; saved with the project); the instance's move, turn and scale then apply to it as "
        + "to the rest of the object. So for an object read from one model file, a file drawn in the coordinates of that model file lands on "
        + "the matching place of the object, wherever the object stands. The reply gives every new part's index, type, name and the world box "
        + "it is drawn in (\"shown\", as object.list): object.scale --part sizes it, object.move --part --to puts its box centre at a world "
        + "point. Parts stay sorted by type (model parts, negative parts, modifiers, support blockers, support enforcers): parts of a later "
        + "type get a higher index. One undo step. An engine operation: moves not synchronised yet are sent first and the reply comes when the "
        + "new part is shown. Refused where the rows are not offered: a busy project, an open dialog, another view than Prepare, the assembly "
        + "view, an open tool (the Move / Rotate / Scale panel may stay open), a locked plate; the engine's own refusals (an object with text "
        + "or decals, a file that cannot be read) come back with its message and nothing is changed.", Tags = ["mutating"])]
    [CliArg("object", "Object index (object.list).", Required = true)]
    [CliArg("type", "model_part | negative_volume | modifier | support_blocker | support_enforcer (the names object.list prints).", Required = true)]
    [CliArg("shape", "A primitive: cube | cylinder | sphere | cone | disc | torus.")]
    [CliArg("path", "Model files, full paths separated by commas (1 to 64; a path with a comma in it cannot be given): each becomes one part.")]
    [CliArg("instance", "Instance of the object, default 0: a shape is placed beside this one (the part belongs to every instance).")]
    [CliArg("wait", "Accepted like object.move's: this command always replies synchronised with the engine.", Flag = true)]
    private static async Task<CliReply> PartAdd(CliContext c)
    {
        var (window, error) = c.Workspace();
        return error ?? await PartAddOn(c, window!);
    }

    internal static async Task<CliReply> PartAddOn(CliContext c, MainWindow w)
    {
        var o = c.Int("object"); var i = c.Int("instance");
        if (!o.IsSuccess || o.Value is not { } obj) return CliContext.Usage(o.Message ?? "--object is required.");
        if (!i.IsSuccess) return CliContext.Usage(i.Message!);
        var instance = i.Value ?? 0;
        // the names are in VolumeType's order (libslic3r ModelVolumeType)
        var typeNumber = Array.IndexOf(ObjectAssembleCommands.VolumeTypeNames, c.Arg("type"));
        if (typeNumber < 0) return CliContext.Usage("--type takes " + string.Join(", ", ObjectAssembleCommands.VolumeTypeNames) + ".");
        var type = (VolumeType)typeNumber;
        if ((c.Arg("shape") is null) == (c.Arg("path") is null)) return CliContext.Usage("Give one of --shape, --path.");
        string? shape = null;
        string[] paths = [];
        if (c.Arg("shape") is { } shapeName)
        {
            shape = VolumeEditProtocol.Shapes.FirstOrDefault(s => string.Equals(s, shapeName, StringComparison.OrdinalIgnoreCase));
            if (shape is null) return CliContext.Usage("--shape takes " + string.Join(", ", VolumeEditProtocol.Shapes.Select(s => s.ToLowerInvariant())) + ".");
        }
        else
        {
            var given = c.Arg("path")!.Split(',', StringSplitOptions.TrimEntries);
            if (given.Length > VolumeEditProtocol.MaximumPaths || given.Any(p => p.Length == 0))
                return CliContext.Usage("--path takes 1 to " + VolumeEditProtocol.MaximumPaths + " model files separated by commas.");
            try { paths = [.. given.Select(Path.GetFullPath)]; }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return CliContext.Usage("path: " + ex.Message); }
            if (paths.FirstOrDefault(p => !File.Exists(p)) is { } missing) return CliContext.Failed(ErrorCode.IoError, "read_failed", "File not found: " + missing);
        }

        if (w.AssemblyViewActive) return CliContext.Refused(ErrorCode.Unsupported, "assembly_view", "The assembly view is open (close it first).");
        if (ObjectTransformCommands.Prepare(w, obj, null) is { } refused) return refused;
        if (instance < 0 || instance >= EditorSession.InstanceCount(Scene(w), obj))
            return CliContext.Failed(ErrorCode.InvalidArgument, "not_found", "Object " + obj + " has no instance " + instance + ".");
        if (w.CliOpenToolBesidesTransform is { } tool)
            return CliContext.Refused(ErrorCode.Unsupported, "tool_open", "The " + tool + " tool is open; the menu offers no Add part rows while a tool is open. "
                + "Finish or close it first.", new JsonObject { ["tool"] = tool });
        // selected like its list row: the rows act on the selected object, and values typed in the sidebar stop here (pending_edits)
        if (await ObjectTransformCommands.Select(w, obj, null) is { } unselected) return unselected;
        if (!w.CliCanAddVolume) return CliContext.Refused(ErrorCode.Unsupported, "unsupported", "This engine cannot add parts.");
        if (CliContext.Admit(w) is { } busy) return busy;
        var revision = w.CliEditor.Document.Revision;
        var before = Volumes(w, obj).Length;
        var added = shape is not null ? 1 : paths.Length;
        var started = System.Diagnostics.Stopwatch.StartNew();
        var result = shape is not null ? await w.CliAddPrimitiveVolumeAsync(obj, instance, type, shape) : await w.CliAddVolumesFromFilesAsync(obj, instance, type, paths);
        if (!result.IsSuccess) return CliContext.Failed(result, "add_failed");

        // Where the new parts are: the engine appends them (one per shape or file) and sorts the object's parts by type, keeping the
        // order within a type, so they are the last ones of their type. Part ids do not tell: a model opened from a model file gets new
        // ids whenever the engine reads it again.
        var after = Volumes(w, obj);
        var ofType = Enumerable.Range(0, after.Length).Where(k => ObjectAssembleCommands.VolumeTypeNumber(after[k]) == typeNumber).ToArray();
        if (after.Length != before + added || ofType.Length < added)
            return CliContext.Failed(ErrorCode.InternalError, "part_missing", "The engine reported the add, but the object went from " + before + " to " + after.Length
                + " part(s) instead of gaining " + added + ". object.list shows what it holds now; edit.undo takes the step back.");
        var parts = new JsonArray();
        foreach (var k in ofType[^added..])
        {
            var part = WorkspaceCommands.PartEntry(w, obj, k, after[k]);
            part.Insert(0, "part", k);
            parts.Add(part);
        }
        return CliContext.Ok(new JsonObject
        {
            ["object"] = obj, ["instance"] = instance, ["parts"] = parts, ["parts_now"] = after.Length,
            ["undo_steps"] = 1, ["revision_before"] = revision, ["revision"] = w.CliEditor.Document.Revision,
            ["transforms_pending"] = w.TransformsPending, ["can_undo"] = w.CliEditor.Document.CanUndo, ["ms"] = started.ElapsedMilliseconds,
        });
    }

    private static JsonElement? Scene(MainWindow w) => w.CliEditor.Document.Snapshot().Geometry?.Json;

    /// <summary>The object's parts in the engine's scene, in index order.</summary>
    private static JsonElement[] Volumes(MainWindow w, int obj) =>
        Scene(w) is { ValueKind: JsonValueKind.Object } scene && scene.TryGetProperty("objects", out var objects) && objects.ValueKind == JsonValueKind.Array
        && obj >= 0 && obj < objects.GetArrayLength() && objects[obj].TryGetProperty("volumes", out var volumes) && volumes.ValueKind == JsonValueKind.Array
            ? [.. volumes.EnumerateArray()] : [];
}
