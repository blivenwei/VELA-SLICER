using System.Text.Json.Nodes;
using Vela.Contracts;
namespace Vela.Desktop.Cli;

/// <summary>plate.add and plate.rename: the Add plate button and the plate name editors from the command line, through the calls
/// those use and on the same busy card; one undo step each. (plate.list and plate.select are in WorkspaceCommands and SliceCommands.)</summary>
internal static class PlateCommands
{
    [CliCommand("plate", Description = "Add a plate like the Add plate button: the new plate goes last, empty, and the active plate stays "
        + "the active one. One undo step. Works in a model-mode project and in a complete 3MF project. The reply gives the new plate as "
        + "plate.list does (\"plate\": its index, its name, its \"origin\": where its bed sits in world coordinates) and the plate count. An "
        + "object is on the plate whose bed it stands on, so object.move --to with the new plate's origin added to a point of the bed "
        + "puts an object on it. The plates stand in a grid whose width follows their number (2 columns up to 4 plates, 3 from the 5th): "
        + "a plate that makes the grid wider moves other plates, with the objects on them, so read plate.list and object.list again "
        + "after it. Refused where the button is not offered: a busy project, an open dialog, another "
        + "view than Prepare, the assembly view, an open tool (the Move / Rotate / Scale panel may stay open), a project without a model, "
        + "and a project that has the most plates (36).", Tags = ["mutating"])]
    private static async Task<CliReply> Add(CliContext c)
    {
        var (window, error) = c.Workspace();
        return error ?? await AddOn(c, window!);
    }

    internal static async Task<CliReply> AddOn(CliContext c, MainWindow w)
    {
        if (Blocked(w) is { } blocked) return blocked;
        if (w.CliPlateAddRefusal is { } no) return CliContext.Refused(no.Code, no.Reason, no.Message);
        if (CliContext.Admit(w) is { } busy) return busy;
        var revision = w.CliEditor.Document.Revision; var depth = w.CliUndoDepth;
        var started = System.Diagnostics.Stopwatch.StartNew();
        var result = await w.CliAddPlateAsync();
        if (!result.IsSuccess) return CliContext.Failed(new KernelResult(result.ErrorCode, result.Message), "add_failed");
        var plates = w.CliPlates();
        // the engine says which plate it made; it is the last one
        var index = result.Value is { Plate: >= 0 } made && made.Plate < plates.Count ? made.Plate : plates.Count - 1;
        return CliContext.Ok(new JsonObject
        {
            ["plate"] = plates.Count > 0 ? plates[index]!.DeepClone() : null, ["plates_now"] = plates.Count, ["active_plate"] = w.CliEditor.ActivePlateIndex,
            ["undo_steps"] = w.CliUndoDepth - depth, ["revision_before"] = revision, ["revision"] = w.CliEditor.Document.Revision,
            ["can_undo"] = w.CliEditor.Document.CanUndo, ["ms"] = started.ElapsedMilliseconds,
        });
    }

    [CliCommand("plate", Description = "Name a plate. A model-mode project has the plate's own rename (the pencil beside the plate name, "
        + "Edit Plate Name in the plate's menu, a double click on the plate's row in the object list): the command makes that step. A complete "
        + "3MF project has no such rename; there the name is the \"Plate name\" field of the Plate Settings dialog, so the command makes that "
        + "dialog's step with only the name changed and every other plate setting as it is (bed type, print sequence, spiral vase, the two "
        + "filament sequences). The reply's \"via\" says which one ran: rename or plate_settings. One undo step either way, as OK in the "
        + "dialog of each: the name the plate has already is a step too in a model-mode project and changes nothing in a complete project "
        + "(\"undo_steps\": 0). An empty name removes the name: give --name= (an empty word is lost by some shells). A name has at most 255 "
        + "bytes in UTF-8. A locked plate can be renamed. Refused where the app offers neither: a busy project, an open dialog, another "
        + "view than Prepare, the assembly view, an open tool (the Move / Rotate / Scale panel may stay open), a project without a model.",
        Tags = ["mutating"])]
    [CliArg("plate", "Plate index (0-based, as plate.list).", Positional = true, Required = true)]
    [CliArg("name", "The new name; empty (--name=) for none.", Positional = true, Required = true)]
    private static async Task<CliReply> Rename(CliContext c)
    {
        var (window, error) = c.Workspace();
        return error ?? await RenameOn(c, window!);
    }

    internal static async Task<CliReply> RenameOn(CliContext c, MainWindow w)
    {
        var plate = c.Int("plate");
        if (!plate.IsSuccess || plate.Value is not { } index) return CliContext.Usage(plate.Message ?? "<plate> is required.");
        var name = c.Arg("name")!;
        var plates = w.CliEditor.Plates;
        if (index < 0 || index >= plates.Count) return CliContext.Usage("There is no plate " + index + ".");
        if (Blocked(w) is { } blocked) return blocked;
        if (w.CliPlateRenameRefusal is { } no) return CliContext.Refused(no.Code, no.Reason, no.Message);
        if (CliContext.Admit(w) is { } busy) return busy;
        var previous = plates[index].Name;
        var settings = w.CliPlateNameIsPlateSetting;
        var revision = w.CliEditor.Document.Revision; var depth = w.CliUndoDepth;
        var started = System.Diagnostics.Stopwatch.StartNew();
        var result = await w.CliRenamePlateAsync(index, name);
        if (!result.IsSuccess) return CliContext.Failed(result, "rename_failed");
        var now = w.CliEditor.Plates;
        return CliContext.Ok(new JsonObject
        {
            ["plate"] = index, ["name"] = index < now.Count ? now[index].Name : null, ["previous"] = previous, ["via"] = settings ? "plate_settings" : "rename",
            ["undo_steps"] = w.CliUndoDepth - depth, ["revision_before"] = revision, ["revision"] = w.CliEditor.Document.Revision,
            ["can_undo"] = w.CliEditor.Document.CanUndo, ["ms"] = started.ElapsedMilliseconds,
        });
    }

    /// <summary>Where the window offers no plate edit, whatever the project holds: a tab in the background, another view than Prepare,
    /// the assembly view, an open tool (the Move / Rotate / Scale panel does not count: the object commands leave it open).</summary>
    private static CliReply? Blocked(MainWindow w)
    {
        if (!w.IsPresentationActive) return CliContext.Refused(ErrorCode.Cancelled, "session_inactive", "The project tab is in the background: the user cannot edit it now.");
        if (w.CliTab != "prepare") return CliContext.Refused(ErrorCode.Unsupported, "not_in_prepare", "Plates are edited in the Prepare view (view tab prepare).");
        if (w.AssemblyViewActive) return CliContext.Refused(ErrorCode.Unsupported, "assembly_view", "The assembly view is open (close it first).");
        if (w.CliOpenToolBesidesTransform is { } tool)
            return CliContext.Refused(ErrorCode.Unsupported, "tool_open", "The " + tool + " tool is open: finish or close it first.", new JsonObject { ["tool"] = tool });
        return null;
    }
}
