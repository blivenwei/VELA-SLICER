using System.Globalization;
using System.Text.Json.Nodes;
using Vela.Contracts;
namespace Vela.Desktop.Cli;

/// <summary>object.scale / move / rotate / mirror: what the user does with the Move / Rotate / Scale panel and the Mirror menu row,
/// step by step through the same controls. A typed value is applied at once as one undo step and synchronised with the engine later;
/// --wait synchronises now.</summary>
internal static class ObjectTransformCommands
{
    private const string Applied = " Replies when the change is applied in the app (drawn, one undo step per field entered; the engine "
        + "gets it with the next synchronisation, D-PRJ-004); --wait also synchronises with the engine now and waits until the view shows its scene.";

    [CliCommand("object", Description = "Scale like the Scale panel: select the object (or part) like its list row, open the Scale tool, "
        + "type the values into Scale % (--percent, --percent_xyz) or Size mm (--size) and press Enter, field by field X, Y, Z. "
        + "In a list an empty entry leaves that field alone (e.g. --size 50,,)." + Applied, Tags = ["mutating"])]
    [CliArg("object", "Object index (object.list).", Required = true)]
    [CliArg("part", "Part index within the object (the panel's Volume operations).")]
    [CliArg("percent", "Scale % for all three axes.")]
    [CliArg("percent_xyz", "Scale % per axis: X,Y,Z (empty entries skipped).")]
    [CliArg("size", "Size in mm per axis: X,Y,Z (empty entries skipped).")]
    [CliArg("uniform", "Uniform scale box: true | false (default true with --percent, false with the per-axis forms).")]
    [CliArg("coords", "The panel's coordinate system: world | object | part (as the panel offers them for the selection).")]
    [CliArg("wait", "Synchronise with the engine before replying.", Flag = true)]
    private static Task<CliReply> Scale(CliContext c) => OnWorkspace(c, ScaleOn);

    [CliCommand("object", Description = "Move like the Move panel: select the object (or part), open the Move tool, type the position "
        + "(--to X,Y,Z) or the position plus an offset (--by DX,DY,DZ) into its fields and press Enter, X, Y, Z. "
        + "Empty entries are skipped." + Applied, Tags = ["mutating"])]
    [CliArg("object", "Object index (object.list).", Required = true)]
    [CliArg("part", "Part index within the object.")]
    [CliArg("to", "Position X,Y,Z in mm as the panel shows it (empty entries skipped).")]
    [CliArg("by", "Offset DX,DY,DZ in mm added to the position the panel shows.")]
    [CliArg("coords", "The panel's coordinate system: world | object | part.")]
    [CliArg("wait", "Synchronise with the engine before replying.", Flag = true)]
    private static Task<CliReply> Move(CliContext c) => OnWorkspace(c, MoveOn);

    [CliCommand("object", Description = "Rotate like the Rotate panel: select the object (or part), open the Rotate tool, type degrees "
        + "into the Relative fields (--deg X,Y,Z, applied one after the other X, Y, Z) or the Absolute fields (--absolute) and press Enter. "
        + "Empty entries are skipped." + Applied, Tags = ["mutating"])]
    [CliArg("object", "Object index (object.list).", Required = true)]
    [CliArg("part", "Part index within the object.")]
    [CliArg("deg", "Relative rotation X,Y,Z in degrees.")]
    [CliArg("absolute", "Absolute rotation X,Y,Z in degrees.")]
    [CliArg("coords", "The panel's coordinate system: world | object | part.")]
    [CliArg("wait", "Synchronise with the engine before replying.", Flag = true)]
    private static Task<CliReply> Rotate(CliContext c) => OnWorkspace(c, RotateOn);

    [CliCommand("object", Description = "Mirror like the context menu row Mirror > Along X / Y / Z axis on the selected object (or part). "
        + "An engine operation: replies when the mirrored model is shown.", Tags = ["mutating"])]
    [CliArg("object", "Object index (object.list).", Required = true)]
    [CliArg("part", "Part index within the object.")]
    [CliArg("axis", "x | y | z", Required = true)]
    private static Task<CliReply> Mirror(CliContext c) => OnWorkspace(c, MirrorOn);

    private static async Task<CliReply> OnWorkspace(CliContext c, Func<CliContext, MainWindow, Task<CliReply>> run)
    {
        var (window, error) = c.Workspace();
        return error ?? await run(c, window!);
    }

    // ---- arguments ----

    internal static KernelResult<double?[]?> Triple(CliContext c, string name)
    {
        if (c.Arg(name) is not { } text) return new(ErrorCode.Success, null);
        var parts = text.Split(',');
        if (parts.Length != 3) return new(ErrorCode.InvalidArgument, null, "--" + name + " takes X,Y,Z (an entry may be empty).");
        var values = new double?[3];
        for (var i = 0; i < 3; i++)
        {
            if (parts[i].Trim().Length == 0) continue;
            if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || !double.IsFinite(v))
                return new(ErrorCode.InvalidArgument, null, "--" + name + ": " + parts[i] + " is not a number.");
            values[i] = v;
        }
        return values.All(v => v is null) ? new(ErrorCode.InvalidArgument, null, "--" + name + " gives no value.") : new(ErrorCode.Success, values);
    }

    private static KernelResult<bool?> Bool(CliContext c, string name) => c.Arg(name) switch
    {
        null => new(ErrorCode.Success, null),
        "true" or "1" or "on" => new(ErrorCode.Success, true),
        "false" or "0" or "off" => new(ErrorCode.Success, false),
        _ => new(ErrorCode.InvalidArgument, null, "--" + name + " takes true or false."),
    };

    private static (int Object, int? Part, CliReply? Error) Target(CliContext c)
    {
        var o = c.Int("object"); var p = c.Int("part");
        if (!o.IsSuccess) return (0, null, CliContext.Usage(o.Message!));
        if (!p.IsSuccess) return (0, null, CliContext.Usage(p.Message!));
        return (o.Value!.Value, p.Value, null);
    }

    private static IEnumerable<MainWindow.CliGizmoField> Fields(int row, double?[] values, bool byPosition = false) =>
        values.Select((v, a) => (v, a)).Where(x => x.v is not null).Select(x => new MainWindow.CliGizmoField(row, x.a, x.v!.Value, byPosition));

    internal static Task<CliReply> ScaleOn(CliContext c, MainWindow w)
    {
        var (o, p, bad) = Target(c);
        if (bad is not null) return Task.FromResult(bad);
        var percent = c.Number("percent"); var xyz = Triple(c, "percent_xyz"); var size = Triple(c, "size"); var uniform = Bool(c, "uniform");
        if ((percent.Message ?? xyz.Message ?? size.Message ?? uniform.Message) is { } message) return Task.FromResult(CliContext.Usage(message));
        if (new object?[] { percent.Value, xyz.Value, size.Value }.Count(x => x is not null) != 1)
            return Task.FromResult(CliContext.Usage("Give one of --percent, --percent_xyz, --size."));
        List<MainWindow.CliGizmoField> fields;
        bool on;
        if (percent.Value is { } all)
        {
            if (all <= 0) return Task.FromResult(CliContext.Usage("--percent must be above 0."));
            on = uniform.Value ?? true;
            // With Uniform scale one field sets all three; without it each field is typed.
            fields = on ? [new(0, 0, all)] : [.. Fields(0, [all, all, all])];
        }
        else
        {
            var values = (xyz.Value ?? size.Value)!;
            if (values.Any(v => v <= 0)) return Task.FromResult(CliContext.Usage("Scale and size values must be above 0."));
            on = uniform.Value ?? false;
            if (on && values.Count(v => v is not null) > 1)
                return Task.FromResult(CliContext.Usage("With --uniform true one field sets all three axes: give one entry (e.g. --size 50,,) or --uniform false."));
            fields = [.. Fields(xyz.Value is not null ? 0 : 1, values)];
        }
        return TransformAsync(c, w, GizmoKind.Scale, o, p, fields, on);
    }

    internal static Task<CliReply> MoveOn(CliContext c, MainWindow w)
    {
        var (o, p, bad) = Target(c);
        if (bad is not null) return Task.FromResult(bad);
        var to = Triple(c, "to"); var by = Triple(c, "by");
        if ((to.Message ?? by.Message) is { } message) return Task.FromResult(CliContext.Usage(message));
        if ((to.Value is null) == (by.Value is null)) return Task.FromResult(CliContext.Usage("Give one of --to, --by."));
        var fields = to.Value is { } target ? Fields(0, target).ToList() : Fields(0, by.Value!, byPosition: true).ToList();
        return TransformAsync(c, w, GizmoKind.Move, o, p, fields, null);
    }

    internal static Task<CliReply> RotateOn(CliContext c, MainWindow w)
    {
        var (o, p, bad) = Target(c);
        if (bad is not null) return Task.FromResult(bad);
        var deg = Triple(c, "deg"); var absolute = Triple(c, "absolute");
        if ((deg.Message ?? absolute.Message) is { } message) return Task.FromResult(CliContext.Usage(message));
        if ((deg.Value is null) == (absolute.Value is null)) return Task.FromResult(CliContext.Usage("Give one of --deg, --absolute."));
        var fields = deg.Value is { } relative ? Fields(0, relative).ToList() : Fields(1, absolute.Value!).ToList();
        return TransformAsync(c, w, GizmoKind.Rotate, o, p, fields, null);
    }

    internal static async Task<CliReply> MirrorOn(CliContext c, MainWindow w)
    {
        var (o, p, bad) = Target(c);
        if (bad is not null) return bad;
        int axis = c.Arg("axis") switch { "x" => 0, "y" => 1, "z" => 2, _ => -1 };
        if (axis < 0) return CliContext.Usage("--axis takes x, y or z.");
        if (Prepare(w, o, p) is { } refused) return refused;
        var selected = await Select(w, o, p);
        if (selected is not null) return selected;
        if (CliContext.Admit(w) is { } busy) return busy;
        var revision = w.CliEditor.Document.Revision;
        var result = await w.CliMirrorAsync(axis);
        if (!result.IsSuccess)
            return result.ErrorCode == ErrorCode.Unsupported ? CliContext.Refused(result.ErrorCode, "unavailable", result.Message!) : CliContext.Failed(result);
        var reply = Reply(w, o, p);
        reply["revision_before"] = revision;
        return CliContext.Ok(reply);
    }

    // ---- the shared steps ----

    internal static CliReply? Prepare(MainWindow w, int o, int? p)
    {
        if (!w.IsPresentationActive) return CliContext.Refused(ErrorCode.Cancelled, "session_inactive", "The project tab is in the background: the user cannot edit it now.");
        if (w.CliTab != "prepare") return CliContext.Refused(ErrorCode.Unsupported, "not_in_prepare", "The model is edited in the Prepare view (view tab prepare).");
        if (CliContext.Admit(w) is { } refused) return refused;
        if (w.CliGizmoHasOwnerDraft)
            return CliContext.Refused(ErrorCode.Cancelled, "pending_edits", "A value is typed in the Move / Rotate / Scale panel but not applied; it is the owner's: "
                + "apply or clear it in the app first.");
        var target = w.CliCheckTarget(o, p);
        if (!target.IsSuccess)
            return target.ErrorCode == ErrorCode.InvalidArgument ? CliContext.Failed(target.ErrorCode, "not_found", target.Message!)
                : CliContext.Refused(target.ErrorCode, "plate_locked", target.Message!);
        return null;
    }

    internal static async Task<CliReply?> Select(MainWindow w, int o, int? p)
    {
        var selected = await w.CliSelectAsync(o, p);
        if (selected.IsSuccess) return null;
        return selected.ErrorCode == ErrorCode.Busy ? CliContext.Busy(selected.Message!) : CliContext.Failed(selected);
    }

    private static async Task<CliReply> TransformAsync(CliContext c, MainWindow w, GizmoKind kind, int o, int? p, IReadOnlyList<MainWindow.CliGizmoField> fields, bool? uniform)
    {
        var coords = c.Arg("coords");
        if (coords is not null and not ("world" or "object" or "part")) return CliContext.Usage("--coords takes world, object or part.");
        if (Prepare(w, o, p) is { } refused) return refused;
        var selected = await Select(w, o, p);
        if (selected is not null) return selected;
        if (CliContext.Admit(w) is { } busy) return busy;
        var opened = await w.CliOpenGizmoAsync(kind);
        if (!opened.IsSuccess)
            return opened.ErrorCode == ErrorCode.Cancelled ? CliContext.Failed(opened) : CliContext.Refused(opened.ErrorCode, "tool_unavailable", opened.Message!);
        if (coords is not null && w.CliChooseCoordinates(coords) is { IsSuccess: false } chosen)
            return chosen.ErrorCode == ErrorCode.InvalidArgument ? CliContext.Usage(chosen.Message!) : CliContext.Busy(chosen.Message!);
        if (uniform is { } on) w.CliSetUniformScale(on);
        var revision = w.CliEditor.Document.Revision;
        var steps = 0;
        foreach (var field in fields)
        {
            // Right before each Enter, no await in between.
            if (CliContext.Admit(w) is { } blocked) return blocked;
            var (changed, refusal) = w.CliEnterGizmoField(field);
            if (refusal is not null)
                return CliContext.Refused(ErrorCode.Unsupported, "transform_refused", refusal, new JsonObject { ["steps"] = steps });
            if (changed) steps++;
            if (w.ModelEditOperation is { IsCompleted: false } operation) await operation;
        }
        var synced = false;
        if (c.Flag("wait") && steps > 0)
        {
            var flushed = await w.FlushTransformsAsync();
            if (!flushed.IsSuccess) return CliContext.Failed(flushed.ErrorCode, "sync_failed", flushed.Message ?? "The engine refused the change; the object is back where it was.");
            synced = true;
        }
        var reply = Reply(w, o, p);
        reply["changed"] = steps > 0;
        reply["steps"] = steps;
        reply["synced"] = synced;
        reply["revision_before"] = revision;
        reply["panel"] = w.CliGizmoPanel();
        return CliContext.Ok(reply);
    }

    internal static JsonObject Reply(MainWindow w, int o, int? p)
    {
        var bounds = w.CliShownBounds(o, p);
        return new JsonObject
        {
            ["object"] = o, ["part"] = p,
            ["min"] = bounds["min"]?.DeepClone(), ["max"] = bounds["max"]?.DeepClone(), ["size"] = bounds["size"]?.DeepClone(),
            ["revision"] = w.CliEditor.Document.Revision,
            ["transforms_pending"] = w.TransformsPending,
            ["can_undo"] = w.CliEditor.Document.CanUndo,
        };
    }
}
