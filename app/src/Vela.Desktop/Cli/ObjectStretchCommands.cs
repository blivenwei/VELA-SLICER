using System.Text.Json.Nodes;
using Vela.Contracts;
namespace Vela.Desktop.Cli;

/// <summary>object.stretch: the local stretch tool driven the way the user drives it: select the object, open the tool, draw the
/// selection stroke (--stroke: the two world points the 3D view would report for the press and the release), turn the section
/// (--normal: as the rings would; --rotation: typed into the Rotation boxes), optionally type the section, Movement / Height, the
/// new length or percentage, pick the growing side (--side: as dragging that arrow), click Apply. Positions and lengths are the
/// panel's millimetres (world mm along the direction, from the object's low end).</summary>
internal static class ObjectStretchCommands
{
    [CliCommand("object", Description = "Local stretch like the tool: select the object, open Local stretch, draw the selection stroke "
        + "(--stroke X1,Y1,Z1;X2,Y2,Z2: world points of the press on the model and of the release; a vertical stroke stretches along Z, "
        + "else along the stroke on the bed, snapped to the object's principal axes or X / Y within 10 degrees), optionally type the "
        + "section start and end (mm from the object's low end along the direction) and the new length (--length mm or --percent of "
        + "the section) into the fine-tune boxes, then click Apply (one undo step; replies when the stretched model is shown). "
        + "The section can be turned freely: --normal X,Y,Z puts the planes' normal (the stretch direction) on a world vector as the "
        + "rings would, --rotation X,Y,Z types the panel's Rotation boxes (degrees); --movement moves the section along the normal, "
        + "--height sets its centre's world Z (horizontal planes only); --side plus|minus picks the arrow that grows (plus: the part "
        + "past the section end moves on along the normal; minus: the part before the section start moves back). "
        + "--preview_only stops before Apply and leaves the tool open with its preview.", Tags = ["mutating"])]
    [CliArg("object", "Object index (object.list).", Required = true)]
    [CliArg("stroke", "X1,Y1,Z1;X2,Y2,Z2: the selection stroke in world mm (default: the tool's default section).")]
    [CliArg("normal", "X,Y,Z: the planes' normal (stretch direction) as a world vector; applied after --stroke.")]
    [CliArg("rotation", "X,Y,Z: the Rotation boxes in degrees; applied after --normal.")]
    [CliArg("movement", "Move the section along the normal by this many mm.")]
    [CliArg("height", "The section centre's world Z in mm (horizontal planes only).")]
    [CliArg("side", "plus or minus: the arrow that grows (default plus).")]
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
        double[]? Triple(string name)
        {
            if (c.Arg(name) is not { } t) return null;
            var v = t.Split(',').Select(x => double.TryParse(x, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d)
                && double.IsFinite(d) && Math.Abs(d) <= 1e6 ? d : double.NaN).ToArray();
            return v.Length == 3 && !v.Any(double.IsNaN) ? v : [];
        }
        var normal = Triple("normal"); var rotation = Triple("rotation");
        if (normal is { Length: 0 } || normal is { } n0 && Math.Sqrt(n0.Sum(x => x * x)) < 1e-6) return CliContext.Usage("--normal takes X,Y,Z (a non-zero world vector).");
        if (rotation is { Length: 0 }) return CliContext.Usage("--rotation takes X,Y,Z (degrees, each within ±1e6).");
        int? side = c.Arg("side") switch { null => null, "plus" => 1, "minus" => -1, _ => 0 };
        if (side == 0) return CliContext.Usage("--side takes plus or minus.");
        var from = c.Number("from"); var to = c.Number("to"); var length = c.Number("length"); var percent = c.Number("percent");
        var movement = c.Number("movement"); var height = c.Number("height");
        if ((from.Message ?? to.Message ?? length.Message ?? percent.Message ?? movement.Message ?? height.Message) is { } message) return CliContext.Usage(message);
        if (length.Value is not null && percent.Value is not null) return CliContext.Usage("Give one of --length, --percent.");
        if (ObjectTransformCommands.Prepare(w, obj, null) is { } refused) return refused;
        if (await ObjectTransformCommands.Select(w, obj, null) is { } notSelected) return notSelected;
        if (CliContext.Admit(w) is { } busy) return busy;
        var opened = await w.CliOpenStretchAsync();
        if (!opened.IsSuccess) return CliContext.Refused(opened.ErrorCode, "tool_unavailable", opened.Message ?? "The local stretch tool cannot be opened now.");
        if (stroke is not null) w.CliStrokeStretch(stroke[0], stroke[1]);
        if (normal is { } n) w.CliStretchNormal(new((float)n[0], (float)n[1], (float)n[2]));
        if (rotation is { } r) w.CliTypeStretchRotation(r[0], r[1], r[2]);
        if (from.Value is { } a) w.CliTypeStretch(0, a);
        if (to.Value is { } b) w.CliTypeStretch(1, b);
        if (movement.Value is { } m) w.CliTypeStretchPlane(3, m);
        if (height.Value is { } h) w.CliTypeStretchPlane(4, h);
        if (side is { } s) w.CliStretchSide(s);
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
        var (side, rotation) = w.StretchPlaneState;
        return new JsonObject
        {
            ["side"] = side > 0 ? "plus" : "minus", ["rotation"] = new JsonArray(rotation.X, rotation.Y, rotation.Z), ["amount_label"] = w.StretchAmountShown,
            ["direction"] = new JsonArray(direction.X, direction.Y, direction.Z), ["vertical"] = direction.Vertical,
            ["bed_angle"] = direction.Vertical ? null : direction.BedAngle, ["elevation"] = direction.Elevation, ["from"] = a, ["to"] = b, ["length"] = length,
            ["percent"] = double.IsFinite(percent) ? percent : null, ["validation"] = validation, ["can_apply"] = canApply,
            ["preview"] = w.StretchPreviewShown is { } shown ? new JsonObject { ["hidden_meshes"] = shown.Hidden, ["vertices"] = shown.Vertices } : null,
        };
    }
}
