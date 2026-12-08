using System.Text.Json.Nodes;
using Vela.Contracts;
namespace Vela.Desktop.Cli;

/// <summary>object.stretch: the local stretch tool driven the way the user drives it: select the object, open the tool, draw the
/// selection stroke (--stroke: the two world points the 3D view would report for the press and the release), optionally type the
/// section and the new length or percentage, click Apply. Positions and lengths are the panel's millimetres (world mm along the
/// direction, from the object's low end).</summary>
internal static class ObjectStretchCommands
{
    [CliCommand("object", Description = "Local stretch like the tool: select the object, open Local stretch, draw the selection stroke "
        + "(--stroke X1,Y1,Z1;X2,Y2,Z2: world points of the press on the model and of the release; a vertical stroke stretches along Z, "
        + "else along the stroke on the bed, snapped to the object's principal axes or X / Y within 10 degrees), optionally type the "
        + "section start and end (mm from the object's low end along the direction) and the new length (--length mm or --percent of "
        + "the section) into the fine-tune boxes, then click Apply (one undo step; replies when the stretched model is shown). "
        + "--preview_only stops before Apply and leaves the tool open with its preview.", Tags = ["mutating"])]
    [CliArg("object", "Object index (object.list).", Required = true)]
    [CliArg("stroke", "X1,Y1,Z1;X2,Y2,Z2: the selection stroke in world mm (default: the tool's default section).")]
    [CliArg("from", "Section start in mm (default: the panel's default).")]
    [CliArg("to", "Section end in mm (default: the panel's default).")]
    [CliArg("length", "New section length in mm.")]
    [CliArg("percent", "New section length in % of the section.")]
    [CliArg("preview_only", "Leave the panel open with the preview; do not apply.", Flag = true)]
    private static async Task<CliReply> Stretch(CliContext c)
    {
        var (window, error) = c.Workspace();
        return error ?? await StretchOn(c, window!);
    }

    internal static async Task<CliReply> StretchOn(CliContext c, MainWindow w)
    {
        var o = c.Int("object");
        if (!o.IsSuccess || o.Value is not { } obj) return CliContext.Usage(o.Message ?? "--object is required.");
        System.Numerics.Vector3[]? stroke = null;
        if (c.Arg("stroke") is { } text)
        {
            var points = text.Split(';').Select(e => e.Split(',').Select(x => double.TryParse(x, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) && Math.Abs(v) <= 1e6 ? v : double.NaN).ToArray()).ToArray();
            if (points.Length != 2 || points.Any(p => p.Length != 3 || p.Any(double.IsNaN)))
                return CliContext.Usage("--stroke takes X1,Y1,Z1;X2,Y2,Z2 (world mm, each within ±1e6).");
            stroke = [.. points.Select(p => new System.Numerics.Vector3((float)p[0], (float)p[1], (float)p[2]))];
        }
        var from = c.Number("from"); var to = c.Number("to"); var length = c.Number("length"); var percent = c.Number("percent");
        if ((from.Message ?? to.Message ?? length.Message ?? percent.Message) is { } message) return CliContext.Usage(message);
        if (length.Value is not null && percent.Value is not null) return CliContext.Usage("Give one of --length, --percent.");
        if (ObjectTransformCommands.Prepare(w, obj, null) is { } refused) return refused;
        if (await ObjectTransformCommands.Select(w, obj, null) is { } notSelected) return notSelected;
        if (CliContext.Admit(w) is { } busy) return busy;
        var opened = await w.CliOpenStretchAsync();
        if (!opened.IsSuccess) return CliContext.Refused(opened.ErrorCode, "tool_unavailable", opened.Message ?? "The local stretch tool cannot be opened now.");
        if (stroke is not null) w.CliStrokeStretch(stroke[0], stroke[1]);
        if (from.Value is { } a) w.CliTypeStretch(0, a);
        if (to.Value is { } b) w.CliTypeStretch(1, b);
        if (length.Value is { } l) w.CliTypeStretch(2, l);
        if (percent.Value is { } p) w.CliTypeStretch(3, p);
        await w.StretchPreviewTask.ContinueWith(_ => { }, TaskScheduler.Default);
        var revision = w.CliEditor.Document.Revision;
        var panel = Panel(w);
        if (c.Flag("preview_only"))
        {
            var preview = ObjectTransformCommands.Reply(w, obj, null);
            preview["panel"] = panel;
            preview["applied"] = false;
            return CliContext.Ok(preview);
        }
        if (CliContext.Admit(w) is { } blocked) return blocked;
        var applied = await w.CliApplyStretchAsync();
        if (!applied.IsSuccess) return CliContext.Failed(applied.ErrorCode, "stretch_refused", applied.Message ?? "", new JsonObject { ["panel"] = panel });
        var reply = ObjectTransformCommands.Reply(w, obj, null);
        reply["panel"] = panel;
        reply["applied"] = true;
        reply["revision_before"] = revision;
        return CliContext.Ok(reply);
    }

    private static JsonObject Panel(MainWindow w)
    {
        var (direction, a, b, length, percent, validation, canApply) = w.StretchPanelState;
        return new JsonObject
        {
            ["direction"] = new JsonArray(direction.X, direction.Y, direction.Z), ["vertical"] = direction.Vertical,
            ["bed_angle"] = direction.Vertical ? null : direction.BedAngle, ["from"] = a, ["to"] = b, ["length"] = length,
            ["percent"] = double.IsFinite(percent) ? percent : null, ["validation"] = validation, ["can_apply"] = canApply,
            ["preview"] = w.StretchPreviewShown is { } shown ? new JsonObject { ["hidden_meshes"] = shown.Hidden, ["vertices"] = shown.Vertices } : null,
        };
    }
}
