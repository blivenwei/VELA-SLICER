using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Application;
using Vela.Contracts;
namespace Vela.Desktop.Cli;

/// <summary>The assembly view read for tests: whether it is open and shows the engine's assembly model, its objects, instance positions
/// and parts and the selection; --select picks an assembly object like a click, --move moves the selected instances like a drag.</summary>
internal static partial class AssemblyViewCommands
{
    [CliCommand("ui", Name = "assembly_view", Description = "Test only: the assembly view's state: open, model (the engine's independent assembly "
        + "model shown), its objects (name, instance positions, parts with filament and source prepare object / part) and the selection. "
        + "--select N selects assembly object N like a click in the view; --move DX,DY,DZ then moves the selected instances by that many mm "
        + "like a drag. --transforms sets whole assembly poses (turns included) of instances and parts in one step of the view's own undo, "
        + "as a move or turn in the view does; the prepare model is not changed. --explosion R (1..3) and --section R (0..1) set the "
        + "panel's \"Explosion Ratio\" and \"Section View\" sliders like a drag to that value; the reply has both values and drawn_box, "
        + "the box of the parts as drawn (min x,y,z, max x,y,z in mm). --explosion_plan sets the project's explosion plan and "
        + "--clear_explosion_plan removes it, each one step of the view's own undo and a change of the project (it is saved with it). "
        + "With a plan the explosion slider runs in three parts: 1..2 the groups move apart as rigid wholes (the anchor group stays), "
        + "2..2.5 pins and plugs come out along their directions, 2.5..3 the other pieces of each group move apart. Without a plan the "
        + "slider pushes all objects apart from the centre. The reply's explosion_plan says whether the project has a plan, whether it "
        + "can be used, its groups, pieces and how many pieces match an object; after --explosion_plan also pose_mismatch (pieces "
        + "whose pose differs from the reference pose) and warnings. Waits for the view's running operation first. Refused on "
        + "the owner's instance unless --allow-owner-instance.", Tags = ["test"])]
    [CliArg("select", "Select this assembly object (index) like a click in the view.")]
    [CliArg("move", "DX,DY,DZ in mm: move the selected instances like a drag.")]
    [CliArg("transforms", "A JSON file, or the JSON itself: a list of {\"object\": N (assembly object index), \"instance\": I (default 0) "
        + "or \"part\": K (the object's part index, as --dump lists its volumes), \"transform\": 16 numbers}: the new assembly transform, "
        + "row-major 4x4 like the assembly scene's \"transform\" (an instance's in world coordinates, a part's relative to its instance). "
        + "Needs the open assembly view showing the assembly model.")]
    [CliArg("explosion", "The explosion ratio, 1..3 (clamped): set like a drag of the slider. Needs the open assembly view.")]
    [CliArg("section", "The section view ratio, 0..1 (clamped): set like a drag of the slider. Needs the open assembly view.")]
    [CliArg("explosion_plan", "A JSON file, or the JSON itself: {\"version\": 1, \"groups\": [{\"id\", \"label\", \"anchor\": true on exactly one}], "
        + "\"pieces\": [{\"object\", \"group\", \"kind\", \"host\", \"pull\": [x,y,z], \"travel\", \"before\"}], \"transforms_file\", "
        + "\"transforms_object_names\"}. \"object\", \"host\" and \"before\" name assembly objects by index (as --transforms) or by "
        + "object name; a name must belong to exactly one object. A piece is a whole object, in the plan at most once. \"pull\" is the "
        + "direction the piece comes out in, in world axes; \"travel\" the distance in mm that frees it; the movement adds to its "
        + "\"host\"'s. A piece whose host is in another group carries its whole group. \"kind\" \"pin\" or \"plug\" comes out before the "
        + "other pieces; \"before\" names a piece on the same axis this one must end beyond. Pieces without \"pull\" and groups without "
        + "such a piece are lined up along the nearest axis. \"transforms_file\" is a --transforms list (relative to the plan file) "
        + "with the pose the directions are valid in; with \"transforms_object_names\" ({old index: object name}) its objects are "
        + "matched by name. Other keys are ignored. Needs the open assembly view showing the assembly model.")]
    [CliArg("clear_explosion_plan", "Remove the project's explosion plan. Needs the open assembly view showing the assembly model.", Flag = true)]
    [CliArg("dump", "Write the prepare scene summary, the assembly scene and explosion_plan (the stored plan, how every group leaves, "
        + "and per piece the object it matches, group, kind, host, direction, travel and movement) to this .json file.")]
    [CliArg("allow_owner_instance", "Allow this on an instance slicer-cli did not start.", Flag = true)]
    private static async Task<CliReply> AssemblyView(CliContext c)
    {
        if (!DeviceCommands.IsolatedInstance && !c.Flag("allow_owner_instance"))
            return CliContext.Refused(ErrorCode.Unsupported, "owner_instance", "ui.assembly_view runs on isolated instances only (or give --allow-owner-instance).");
        var (window, error) = c.Workspace();
        return error ?? await AssemblyViewOn(c, window!);
    }

    internal static async Task<CliReply> AssemblyViewOn(CliContext c, MainWindow w)
    {
        await w.SettleAssemblyView();
        var editor = w.CliEditor;
        if (c.Arg("select") is not null)
        {
            var o = c.Int("select");
            if (!o.IsSuccess || !w.AssemblyModelShown || editor.AssemblyModel is not { } m || o.Value!.Value < 0 || o.Value.Value >= m.Json.GetProperty("objects").GetArrayLength())
                return CliContext.Usage("--select takes an assembly object index while the view shows the assembly model.");
            editor.SelectFromView(o.Value.Value, 0, -1, add: false, part: false, leftClick: true);
            await ContextMenuCommands.Settle();
        }
        if (c.Arg("move") is { } move)
        {
            var d = move.Split(',').Select(x => double.TryParse(x, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : double.NaN).ToArray();
            if (d.Length != 3 || d.Any(x => !double.IsFinite(x)) || !w.AssemblyViewActive || w.ShownSceneJson is not { } scene || editor.Selection.IsEmpty)
                return CliContext.Usage("--move takes DX,DY,DZ with a selection in the open assembly view.");
            var edits = ModelTransforms.SelectedInstances(scene, editor.Selection)
                .Select(t => new TransformEdit(t.Object, t.Instance, -1, ModelTransforms.Multiply(ModelTransforms.Translation(d[0], d[1], d[2]), ModelTransforms.InstanceMatrix(scene, t.Object, t.Instance))))
                .ToArray();
            await w.QueueTransforms(edits, TransformDrop.None);
            if (w.ModelEditOperation is { } op) await op;
            await w.SettleAssemblyView();
        }
        if (c.Arg("transforms") is { } given)
        {
            if (!w.AssemblyViewActive || !w.AssemblyModelShown || editor.AssemblyModel is not { } m)
                return CliContext.Usage("--transforms needs the open assembly view showing the assembly model.");
            string text;
            if (given.TrimStart() is ['[' or '{', ..]) text = given;
            else
            {
                try { text = await File.ReadAllTextAsync(Path.GetFullPath(given)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                { return CliContext.Failed(ErrorCode.IoError, "read_failed", ex.Message); }
            }
            var parsed = ParsePoses(text, m.Json);
            if (!parsed.IsSuccess) return CliContext.Usage(parsed.Message!);
            await w.QueueTransforms(parsed.Value!, TransformDrop.None);
            if (w.ModelEditOperation is { } op) await op;
            await w.SettleAssemblyView();
            if (editor.AssemblyModel is not { } after || !SamePoses(after.Json, parsed.Value!))
                return CliContext.Failed(ErrorCode.InternalError, "transforms_refused", "The assembly view did not take the poses" + (w.CliStatusText is { Length: > 0 } s ? ": " + s : "."));
        }
        AuthoredPlan? authored = null;
        if (c.Arg("explosion_plan") is { } planArg)
        {
            if (c.Flag("clear_explosion_plan")) return CliContext.Usage("Give --explosion_plan or --clear_explosion_plan, not both.");
            if (!w.AssemblyViewActive || !w.AssemblyModelShown || editor.AssemblyModel is not { } m)
                return CliContext.Usage("--explosion_plan needs the open assembly view showing the assembly model.");
            string text; string? folder = null;
            if (planArg.TrimStart() is ['{' or '[', ..]) text = planArg;
            else
            {
                try { var path = Path.GetFullPath(planArg); folder = Path.GetDirectoryName(path); text = await File.ReadAllTextAsync(path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                { return CliContext.Failed(ErrorCode.IoError, "read_failed", ex.Message); }
            }
            var made = AuthorPlan(text, folder, m);
            if (!made.IsSuccess) return made.ErrorCode == ErrorCode.IoError ? CliContext.Failed(ErrorCode.IoError, "read_failed", made.Message!) : CliContext.Usage(made.Message!);
            authored = made.Value!;
            var set = await w.SetAssemblyExplosionPlanAsync(authored.Plan);
            await w.SettleAssemblyView();
            if (!set.IsSuccess) return CliContext.Failed(set, "explosion_plan_refused");
            if (editor.AssemblyModel?.ExplosionPlan is not { } now || now.Members.Count != authored.Plan["pieces"]!.AsArray().Count)
                return CliContext.Failed(ErrorCode.InternalError, "explosion_plan_refused", "The assembly view did not take the plan" + (w.CliStatusText is { Length: > 0 } s ? ": " + s : "."));
        }
        else if (c.Flag("clear_explosion_plan"))
        {
            if (!w.AssemblyViewActive || !w.AssemblyModelShown || editor.AssemblyModel is not { } m)
                return CliContext.Usage("--clear_explosion_plan needs the open assembly view showing the assembly model.");
            if (m.ExplosionPlanText is not null)
            {
                var cleared = await w.SetAssemblyExplosionPlanAsync(null);
                await w.SettleAssemblyView();
                if (!cleared.IsSuccess) return CliContext.Failed(cleared, "explosion_plan_refused");
            }
        }
        if (c.Arg("explosion") is not null || c.Arg("section") is not null)
        {
            double? explosion = null, section = null;
            if (c.Arg("explosion") is { } e) { if (Ratio(e) is { } v) explosion = v; else return CliContext.Usage("--explosion takes a number (1..3)."); }
            if (c.Arg("section") is { } s) { if (Ratio(s) is { } v) section = v; else return CliContext.Usage("--section takes a number (0..1)."); }
            if (!w.SetAssemblyViewSliders(explosion, section)) return CliContext.Usage("--explosion / --section need the open assembly view.");
            await w.SettleAssemblyView();
        }
        if (c.Arg("dump") is { } dump)
            await File.WriteAllTextAsync(dump, new JsonObject { ["prepare"] = JsonNode.Parse(editor.Document.Snapshot().Geometry?.Json.GetRawText() ?? "null"),
                ["assembly"] = JsonNode.Parse(editor.AssemblyModel?.Json.GetRawText() ?? "null"),
                ["explosion_plan"] = editor.AssemblyModel is { } dumped ? PlanDump(dumped, w.AssemblyPlanLayout(dumped)) : null }
                .ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        var result = new JsonObject { ["open"] = w.AssemblyViewActive, ["model"] = w.AssemblyModelShown, ["status"] = w.CliStatusText };
        if (w.AssemblyViewActive)
        {
            result["explosion"] = Math.Round(w.AssemblyExplosionRatio, 4); result["section"] = Math.Round(w.AssemblySectionRatio, 4);
            if (DrawnBox(w.AssemblyViewDrawn) is { } box) result["drawn_box"] = new JsonArray([.. box.Select(x => (JsonNode)Math.Round(x, 3))]);
        }
        if (editor.AssemblyModel is { } model)
        {
            var objects = new JsonArray();
            var o = 0;
            foreach (var obj in model.Json.GetProperty("objects").EnumerateArray())
            {
                var instances = new JsonArray();
                foreach (var i in obj.GetProperty("instances").EnumerateArray())
                {
                    var t = i.GetProperty("transform");
                    instances.Add(new JsonArray(Math.Round(t[3].GetDouble(), 3), Math.Round(t[7].GetDouble(), 3), Math.Round(t[11].GetDouble(), 3)));
                }
                var parts = new JsonArray();
                foreach (var p in model.Parts.Where(p => p.Object == o))
                    parts.Add(new JsonObject { ["name"] = obj.GetProperty("volumes")[p.Volume].GetProperty("name").GetString(), ["type"] = p.Type, ["extruder"] = p.Extruder,
                        ["source_object"] = p.SourceObject, ["source_part"] = p.SourceVolume });
                objects.Add(new JsonObject { ["name"] = obj.GetProperty("name").GetString(), ["instances"] = instances, ["parts"] = parts });
                o++;
            }
            result["objects"] = objects;
            result["explosion_plan"] = PlanSummary(model);
            if (authored is not null) { result["pose_mismatch"] = authored.PoseMismatch; result["warnings"] = authored.Warnings; }
        }
        result["selection"] = new JsonArray([.. editor.Selection.Items.Select(x => (JsonNode)new JsonArray(x.ObjectIndex, x.InstanceIndex, x.VolumeIndex))]);
        result["assembly_undo"] = editor.CanUndoAssemblyModel; result["assembly_redo"] = editor.CanRedoAssemblyModel;
        return CliContext.Ok(result);
    }

    /// <summary>The --transforms list against the assembly scene <paramref name="model"/> ({objects: [{instances, volumes}]}): one
    /// <see cref="TransformEdit"/> per entry (instance edit with VolumeIndex -1, part edit with InstanceIndex 0).</summary>
    internal static KernelResult<IReadOnlyList<TransformEdit>> ParsePoses(string text, JsonElement model)
    {
        JsonNode? root;
        try { root = JsonNode.Parse(text); }
        catch (JsonException ex) { return new(ErrorCode.InvalidArgument, null, "--transforms is not JSON: " + ex.Message); }
        if (root is not JsonArray list || list.Count == 0) return new(ErrorCode.InvalidArgument, null, "--transforms takes a non-empty JSON list.");
        if (list.Count > AssemblyModelProtocol.MaximumEntries) return new(ErrorCode.InvalidArgument, null, "--transforms takes at most " + AssemblyModelProtocol.MaximumEntries + " entries.");
        var objects = model.GetProperty("objects");
        var known = new HashSet<string>(["object", "instance", "part", "transform"], StringComparer.Ordinal);
        var edits = new List<TransformEdit>(list.Count);
        var seen = new HashSet<(int, int, int)>();
        for (var k = 0; k < list.Count; k++)
        {
            var where = "--transforms entry " + k + ": ";
            if (list[k] is not JsonObject e) return new(ErrorCode.InvalidArgument, null, where + "not an object.");
            if (e.Select(x => x.Key).FirstOrDefault(x => !known.Contains(x)) is { } unknown) return new(ErrorCode.InvalidArgument, null, where + "unknown key \"" + unknown + "\".");
            if (!Index(e["object"], out var o) || o >= objects.GetArrayLength()) return new(ErrorCode.InvalidArgument, null, where + "\"object\" must be an assembly object index.");
            if (e["instance"] is not null && e["part"] is not null) return new(ErrorCode.InvalidArgument, null, where + "give \"instance\" or \"part\", not both.");
            var instance = 0; var part = -1;
            if (e["instance"] is not null && (!Index(e["instance"], out instance) || instance >= objects[o].GetProperty("instances").GetArrayLength()))
                return new(ErrorCode.InvalidArgument, null, where + "\"instance\" must be an instance index of the object.");
            if (e["part"] is not null && (!Index(e["part"], out part) || part >= objects[o].GetProperty("volumes").GetArrayLength()))
                return new(ErrorCode.InvalidArgument, null, where + "\"part\" must be a part index of the object.");
            if (e["transform"] is not JsonArray t || t.Count != 16 || t.Any(x => x is not JsonValue v || !v.TryGetValue<double>(out var d) || !double.IsFinite(d)))
                return new(ErrorCode.InvalidArgument, null, where + "\"transform\" takes 16 numbers (row-major 4x4).");
            var m = t.Select(x => x!.GetValue<double>()).ToArray();
            if (Math.Abs(m[12]) > 1e-9 || Math.Abs(m[13]) > 1e-9 || Math.Abs(m[14]) > 1e-9 || Math.Abs(m[15] - 1) > 1e-9)
                return new(ErrorCode.InvalidArgument, null, where + "\"transform\" must be affine (last row 0,0,0,1).");
            var det = m[0] * (m[5] * m[10] - m[6] * m[9]) - m[1] * (m[4] * m[10] - m[6] * m[8]) + m[2] * (m[4] * m[9] - m[5] * m[8]);
            if (!(Math.Abs(det) > 1e-9)) return new(ErrorCode.InvalidArgument, null, where + "\"transform\" must not be singular.");
            if (!seen.Add((o, part < 0 ? instance : 0, part))) return new(ErrorCode.InvalidArgument, null, where + "the same target twice.");
            edits.Add(new TransformEdit(o, part < 0 ? instance : 0, part, m));
        }
        return new(ErrorCode.Success, edits);
    }

    /// <summary>Whether the assembly scene now holds every pose of <paramref name="edits"/> (to 1e-6).</summary>
    internal static bool SamePoses(JsonElement model, IReadOnlyList<TransformEdit> edits)
    {
        var objects = model.GetProperty("objects");
        foreach (var e in edits)
        {
            if (e.ObjectIndex >= objects.GetArrayLength()) return false;
            var list = e.VolumeIndex < 0 ? objects[e.ObjectIndex].GetProperty("instances") : objects[e.ObjectIndex].GetProperty("volumes");
            var index = e.VolumeIndex < 0 ? e.InstanceIndex : e.VolumeIndex;
            if (index >= list.GetArrayLength()) return false;
            var now = list[index].GetProperty("transform").EnumerateArray().Select(x => x.GetDouble()).ToArray();
            if (now.Length != 16 || now.Zip(e.Transform).Any(p => Math.Abs(p.First - p.Second) > 1e-6)) return false;
        }
        return true;
    }

    private static double? Ratio(string text) => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : null;

    /// <summary>The box of the drawn parts' vertices: min x, y, z, max x, y, z; null without parts.</summary>
    private static double[]? DrawnBox(IReadOnlyList<RenderMesh> drawn)
    {
        double[] box = [double.MaxValue, double.MaxValue, double.MaxValue, double.MinValue, double.MinValue, double.MinValue];
        foreach (var mesh in drawn)
        {
            var t = mesh.Transform; var v = mesh.Mesh.Vertices.AsSpan();
            for (var i = 0; i + 2 < v.Length; i += 3)
                for (var a = 0; a < 3; a++)
                {
                    double p = t[4 * a] * v[i] + t[4 * a + 1] * v[i + 1] + t[4 * a + 2] * v[i + 2] + t[4 * a + 3];
                    if (p < box[a]) box[a] = p;
                    if (p > box[a + 3]) box[a + 3] = p;
                }
        }
        return box[0] > box[3] ? null : box;
    }

    private static bool Index(JsonNode? node, out int value)
    {
        value = -1;
        return node is JsonValue v && v.TryGetValue<double>(out var d) && Math.Floor(d) == d && d is >= 0 and <= int.MaxValue && (value = (int)d) == d;
    }
}
