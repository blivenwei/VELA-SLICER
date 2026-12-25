using System.Text.Json.Nodes;
using Vela.Contracts;
namespace Vela.Desktop.Cli;

/// <summary>object.cut: the cut tool driven the way the user drives it: select the object, open the tool, pick the mode, type the
/// plane's boxes, in Dovetail mode type the groove's boxes and drag the second grabber, tick the "After cut" boxes, click
/// Perform cut. Lengths are millimetres, angles degrees, as the panel shows them.</summary>
internal static class ObjectCutCommands
{
    private static readonly (string Option, string Box)[] GrooveOptions =
    [
        ("groove_depth", "CutGrooveDepth"), ("groove_width", "CutGrooveWidth"), ("groove_flap_angle", "CutGrooveFlapAngle"),
        ("groove_angle", "CutGrooveAngle"), ("groove_depth_tolerance", "CutGrooveDepthTolerance"), ("groove_width_tolerance", "CutGrooveWidthTolerance"),
    ];

    [CliCommand("object", Description = "Cut like the tool: select the object, open Cut, then, each only when given and in this order: "
        + "pick the mode (--mode planar|dovetail), click Reset (--reset), type the Rotation boxes (--rotation X,Y,Z degrees), Height "
        + "(--height: the plane centre's world Z, horizontal planes only) and Movement (--movement mm along the plane's normal), in "
        + "Dovetail mode drag the second grabber (--shift mm along the plane's own X axis) and type the groove's boxes (--groove_depth, "
        + "--groove_width and the two tolerances in mm, --groove_flap_angle and --groove_angle in degrees; a typed value is kept inside "
        + "the box's range and keeps its digits, the box shows it in its format), tick the After cut boxes (--cut_to_parts, --keep upper|lower|both, --upper / --lower keep|place|flip for "
        + "Keep orientation, Place on cut, Flip), then click Perform cut (one undo step; replies when the cut model is shown, with the "
        + "objects as object.list gives them). A painted object (colour, supports, seam or fuzzy skin) is cut only after the "
        + "question \"Painting may change\" is answered: give --answer CutPaintQuestion=CutPaintQuestionYes to cut, or "
        + "CutPaintQuestion=CutPaintQuestionNo to leave it; with No, and without the answer (then before the click), the command is refused "
        + "with needs_answer, says that nothing was cut and leaves the tool open (detail.given is the answer it was given, null for none). Perform cut closes the tool before it cuts: after the click the tool is closed "
        + "whether the cut was done, cancelled or refused by the engine (cut_refused); a command that stops before the click leaves it open. The reply's results lists every object the cut made with the open edges of its parts "
        + "(open_edges, 0 for a closed mesh). When a part has open edges the app asks whether to repair it now: the command answers "
        + "No unless it is given --answer CutRepairQuestion=CutRepairQuestionYes, and never stops for this question (the cut is done "
        + "by then). The reply's repair tells what happened: question is not_needed (no open edges), unavailable (this system or "
        + "engine cannot repair, nothing was asked), no or yes; after yes come repaired and failed (name, reason), or error, and "
        + "results counted again after the repair (a failed or cancelled repair leaves the cut as it is). The cut and its repair "
        + "are one undo step: the reply's undo_steps is 1, also when revision is two above revision_before (2 only when "
        + "the two could not be made one step, e.g. the history was changed in between). To "
        + "repair later use Fix model of the object's menu (ui context --object N --choose ContextMenu_fix_model, then "
        + "ui model_file_wait). What is not given stays as the panel shows it. The panel of a project tab keeps from one use to the "
        + "next, until the tab is closed: the mode, the After cut boxes, Cut to parts and the groove's two tolerances, for every "
        + "object; the groove's depth, width and two angles only while the same object, not moved or changed, is opened again "
        + "(another object takes them from its own size). --reset puts them back, so a script that must not depend on what was done "
        + "before gives --mode and --reset. "
        + "A step the panel would not let the user take (a greyed box, a move that would take the plane off the object) is refused "
        + "and nothing is cut. In Dovetail mode the groove is checked against the model, which the app prepares in the background "
        + "after every change of the model (a moment for a large one): the command waits for that, up to 30 s, before it reads the "
        + "panel or cuts; if it does not come in time the command fails with timeout, nothing is cut and the tool stays open (the "
        + "panel's plane_valid is then null: not known yet). If that preparation itself failed the command fails with picker_failed "
        + "and the preparation's own error: trying again on the same model does not help. --preview_only stops before Perform cut and leaves "
        + "the tool open; the reply's panel tells what it shows (the validation text, whether Perform cut is available). While the tool "
        + "is open (so after --preview_only) the 3D view draws the object being cut alone, on its plate, which becomes the active plate "
        + "and stays it afterwards: the other objects, the other plates and the wipe tower are "
        + "hidden and cannot be clicked, a screenshot taken then shows that object only, and when the project holds more than this one "
        + "object a warning says \"Only the object being edited is visible.\"; the panel's only_cut_object_shown is true and "
        + "meshes_hidden counts the meshes not drawn. Closing the tool, however it closes, shows everything again.", Tags = ["mutating"])]
    [CliArg("object", "Object index (object.list).", Required = true)]
    [CliArg("reset", "Click Reset once the mode is picked: the plane back to the centre, both halves kept, A placed on its cut, B keeping its orientation, Cut to parts off; "
        + "in Dovetail mode also the groove's depth, width and angles from the object's size and both tolerances 0.1 (in Planar mode Reset leaves the groove as it is).", Flag = true)]
    [CliArg("mode", "planar or dovetail (default: the mode the panel shows; Planar in a new project tab).")]
    [CliArg("rotation", "X,Y,Z: the Rotation boxes in degrees.")]
    [CliArg("height", "The plane centre's world Z in mm (horizontal planes only).")]
    [CliArg("movement", "Move the plane along its normal by this many mm.")]
    [CliArg("shift", "Dovetail: move the plane along its own X axis by this many mm (the second grabber).")]
    [CliArg("groove_depth", "Dovetail: the groove's depth in mm.")]
    [CliArg("groove_width", "Dovetail: the groove's width in mm.")]
    [CliArg("groove_flap_angle", "Dovetail: the flap angle in degrees (30 to 120).")]
    [CliArg("groove_angle", "Dovetail: the groove angle in degrees (0 to 15).")]
    [CliArg("groove_depth_tolerance", "Dovetail: the depth tolerance in mm (0 to 2).")]
    [CliArg("groove_width_tolerance", "Dovetail: the width tolerance in mm (0 to 2).")]
    [CliArg("cut_to_parts", "Tick Cut to parts (Planar mode): the halves stay parts of one object.", Flag = true)]
    [CliArg("keep", "upper, lower or both: the halves kept.")]
    [CliArg("upper", "keep, place or flip: Object A after the cut (Keep orientation, Place on cut, Flip).")]
    [CliArg("lower", "keep, place or flip: Object B after the cut.")]
    [CliArg("preview_only", "Leave the panel open with the plane and the colours; do not cut.", Flag = true)]
    private static async Task<CliReply> Cut(CliContext c)
    {
        var (window, error) = c.Workspace();
        return error ?? await CutOn(c, window!);
    }

    internal static async Task<CliReply> CutOn(CliContext c, MainWindow w)
    {
        var o = c.Int("object");
        if (!o.IsSuccess || o.Value is not { } obj) return CliContext.Usage(o.Message ?? "--object is required.");
        var mode = c.Arg("mode");
        if (mode is not (null or "planar" or "dovetail")) return CliContext.Usage("--mode takes planar or dovetail.");
        double[]? rotation = null;
        if (c.Arg("rotation") is { } text)
        {
            rotation = [.. text.Split(',').Select(x => double.TryParse(x, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d)
                && double.IsFinite(d) && Math.Abs(d) <= 1e6 ? d : double.NaN)];
            if (rotation.Length != 3 || rotation.Any(double.IsNaN)) return CliContext.Usage("--rotation takes X,Y,Z (degrees, each within ±1e6).");
        }
        var height = c.Number("height"); var movement = c.Number("movement"); var shift = c.Number("shift");
        if ((height.Message ?? movement.Message ?? shift.Message) is { } message) return CliContext.Usage(message);
        var groove = new List<(string Box, double Value)>();
        foreach (var (option, box) in GrooveOptions)
        {
            var value = c.Number(option);
            if (value.Message is { } bad) return CliContext.Usage(bad);
            if (value.Value is { } v) groove.Add((box, v));
        }
        var keep = c.Arg("keep");
        if (keep is not (null or "upper" or "lower" or "both")) return CliContext.Usage("--keep takes upper, lower or both.");
        var upper = c.Arg("upper"); var lower = c.Arg("lower");
        if (upper is not (null or "keep" or "place" or "flip") || lower is not (null or "keep" or "place" or "flip")) return CliContext.Usage("--upper and --lower take keep, place or flip.");
        var parts = c.Flag("cut_to_parts");
        if (parts && keep is "upper" or "lower") return CliContext.Usage("Cut to parts keeps both halves.");

        if (ObjectTransformCommands.Prepare(w, obj, null) is { } refused) return refused;
        if (await ObjectTransformCommands.Select(w, obj, null) is { } notSelected) return notSelected;
        if (CliContext.Admit(w) is { } busy) return busy;
        var opened = await w.CliOpenCutAsync();
        if (!opened.IsSuccess) return CliContext.Refused(opened.ErrorCode, "tool_unavailable", opened.Message ?? "The cut tool cannot be opened now.");

        // each step as the user would take it; the first one the panel does not allow ends the command (the tool stays open)
        CliReply? Step(KernelResult step) => step.IsSuccess ? null
            : CliContext.Refused(step.ErrorCode, "not_available", step.Message ?? "The panel does not allow this now.", new JsonObject { ["panel"] = w.CliCutPanelState() });
        // the mode before Reset: what Reset puts back depends on the mode (the groove only in Dovetail mode)
        if (mode is not null && Step(w.CliCutMode(mode == "dovetail")) is { } r1) return r1;
        if (c.Flag("reset") && Step(w.CliResetCut()) is { } r0) return r0;
        if (rotation is not null && Step(w.CliTypeCutRotation(rotation[0], rotation[1], rotation[2])) is { } r2) return r2;
        if (height.Value is { } z && Step(w.CliTypeCutHeight(z)) is { } r3) return r3;
        if (movement.Value is { } m && Step(w.CliTypeCutMovement(m)) is { } r4) return r4;
        if (shift.Value is { } s && Step(w.CliShiftCut(s)) is { } r5) return r5;
        foreach (var (box, value) in groove) if (Step(w.CliTypeCutGroove(box, value)) is { } r6) return r6;
        if (parts && Step(w.CliCutToParts(true)) is { } r7) return r7;
        if (keep is not null && Step(w.CliCutKeep(keep != "lower", keep != "upper")) is { } r8) return r8;
        if (upper is not null && Step(w.CliCutOrientation(0, upper)) is { } r9) return r9;
        if (lower is not null && Step(w.CliCutOrientation(1, lower)) is { } r10) return r10;
        await ContextMenuCommands.Settle();
        // Dovetail: the groove is judged with the scene's picker, which is built in the background after every change of the scene.
        // The command waits for it before it reads the panel or cuts, and never takes "not known yet" for valid.
        // Not known in time: busy, try again. The picker's build failed: a failure with the build's own error, which a second try
        // on the same scene would meet again.
        CliReply Unjudged(KernelResult why) => why.ErrorCode == ErrorCode.Busy
            ? CliReply.Failure(CliExit.Busy, ErrorCode.Busy, "timeout", MainWindow.CutPickerLateText, new JsonObject { ["panel"] = w.CliCutPanelState() })
            : CliContext.Failed(why.ErrorCode, "picker_failed", why.Message ?? MainWindow.CutPickerFailedText, new JsonObject { ["panel"] = w.CliCutPanelState() });
        if (await w.CutJudgedAsync() is { } unjudged) return Unjudged(unjudged);

        var revision = w.CliEditor.Document.Revision; var depth = w.CliUndoDepth;
        var panel = w.CliCutPanelState();
        if (c.Flag("preview_only"))
        {
            var preview = ObjectTransformCommands.Reply(w, obj, null);
            preview["panel"] = panel;
            preview["applied"] = false;
            return CliContext.Ok(preview);
        }
        if (CliContext.Admit(w) is { } blocked) return blocked;
        // A painted object: Perform cut asks first (the original's question). The answer is given as for every dialog,
        // --answer CutPaintQuestion=CutPaintQuestionYes or ...No. Without it the command stops before the click and says that
        // nothing was cut; it does not leave that to be read out of a stopped flow.
        const string paintYes = MainWindow.CutPaintQuestionName + "Yes", paintNo = MainWindow.CutPaintQuestionName + "No";
        string? given = null;
        CliCall.Current?.Answers.TryGetValue(MainWindow.CutPaintQuestionName, out given);
        if (w.CutObjectPainted && given is not (paintYes or paintNo))
        {
            var (title, shown) = MainWindow.CutPaintQuestionShown;
            return CliContext.Refused(ErrorCode.Cancelled, "needs_answer", "Nothing was cut: the object is painted and Perform cut asks first ("
                + MainWindow.CutPaintQuestionName + "). Give --answer " + MainWindow.CutPaintQuestionName + "=" + paintYes + " to cut, or --answer "
                + MainWindow.CutPaintQuestionName + "=" + paintNo + " to leave the object as it is.", new JsonObject
                {
                    ["dialog"] = MainWindow.CutPaintQuestionName, ["title"] = title, ["text"] = shown, ["buttons"] = new JsonArray(paintYes, paintNo),
                    ["given"] = given, ["applied"] = false, ["panel"] = panel,
                });
        }
        var (applied, asked, stop) = await w.CliApplyCutAsync();
        if (!applied.IsSuccess)
        {
            // the scene changed once more, and its picker did not come in time or could not be built
            if (stop is "timeout" or "picker_failed") return Unjudged(applied);
            // Answered No: nothing was cut and the tool is still open, as the original leaves it. The reply is the one an answer that
            // stops its command gets elsewhere (project.close after UnsavedCancel): refused, Cancelled, needs_answer; "given" tells
            // it from the reply without an answer.
            if (stop == "answered_no")
                return CliContext.Refused(applied.ErrorCode, "needs_answer", (applied.Message ?? "") + " Give --answer " + MainWindow.CutPaintQuestionName + "="
                    + paintYes + " to cut.", new JsonObject
                    {
                        ["dialog"] = MainWindow.CutPaintQuestionName, ["given"] = given, ["applied"] = false, ["panel"] = w.CliCutPanelState(),
                    });
            if (!asked) return CliContext.Refused(applied.ErrorCode, "not_available", applied.Message ?? "Perform cut is not available.", new JsonObject { ["panel"] = panel });
            // the engine refused: its code and sentence, and what the failure dialog tells the user
            var shown = OperationFailureText.Explain(SceneOperation.Cut, applied.ErrorCode, applied.Message);
            return CliContext.Failed(applied.ErrorCode, "cut_refused", applied.Message ?? "", new JsonObject
            {
                ["panel"] = panel,
                ["shown"] = new JsonObject { ["title"] = shown.Title, ["reason"] = shown.Reason, ["suggestion"] = shown.Suggestion },
            });
        }
        var reply = new JsonObject
        {
            ["applied"] = true,
            ["panel"] = panel,
            ["revision_before"] = revision,
            ["revision"] = w.CliEditor.Document.Revision,
            ["undo_steps"] = w.CliUndoDepth - depth,
            ["can_undo"] = w.CliEditor.Document.CanUndo,
            ["objects"] = WorkspaceCommands.ObjectListOn(w).Data?["objects"]?.DeepClone(),
        };
        if (w.CliCutAftermath() is { } after) { reply["results"] = after.Results; reply["repair"] = after.Repair; }
        return CliContext.Ok(reply);
    }
}
