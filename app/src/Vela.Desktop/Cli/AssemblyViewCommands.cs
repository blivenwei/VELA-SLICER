using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Application;
using Vela.Contracts;
namespace Vela.Desktop.Cli;

/// <summary>The assembly view read for tests: whether it is open and shows the engine's assembly model, its objects, instance positions
/// and parts and the selection; --select picks an assembly object like a click, --move moves the selected instances like a drag.</summary>
internal static class AssemblyViewCommands
{
    [CliCommand("ui", Name = "assembly_view", Description = "Test only: the assembly view's state: open, model (the engine's independent assembly "
        + "model shown), its objects (name, instance positions, parts with filament and source prepare object / part) and the selection. "
        + "--select N selects assembly object N like a click in the view; --move DX,DY,DZ then moves the selected instances by that many mm "
        + "like a drag. Waits for the view's running operation first. Refused on the owner's instance unless --allow-owner-instance.", Tags = ["test"])]
    [CliArg("select", "Select this assembly object (index) like a click in the view.")]
    [CliArg("move", "DX,DY,DZ in mm: move the selected instances like a drag.")]
    [CliArg("dump", "Write the prepare scene summary and the assembly scene to this .json file.")]
    [CliArg("allow_owner_instance", "Allow this on an instance slicer-cli did not start.", Flag = true)]
    private static async Task<CliReply> AssemblyView(CliContext c)
    {
        if (!DeviceCommands.IsolatedInstance && !c.Flag("allow_owner_instance"))
            return CliContext.Refused(ErrorCode.Unsupported, "owner_instance", "ui.assembly_view runs on isolated instances only (or give --allow-owner-instance).");
        var (window, error) = c.Workspace();
        if (error is not null) return error;
        var w = window!;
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
        if (c.Arg("dump") is { } dump)
            await File.WriteAllTextAsync(dump, new JsonObject { ["prepare"] = JsonNode.Parse(editor.Document.Snapshot().Geometry?.Json.GetRawText() ?? "null"),
                ["assembly"] = JsonNode.Parse(editor.AssemblyModel?.Json.GetRawText() ?? "null") }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        var result = new JsonObject { ["open"] = w.AssemblyViewActive, ["model"] = w.AssemblyModelShown, ["status"] = w.CliStatusText };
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
        }
        result["selection"] = new JsonArray([.. editor.Selection.Items.Select(x => (JsonNode)new JsonArray(x.ObjectIndex, x.InstanceIndex, x.VolumeIndex))]);
        result["assembly_undo"] = editor.CanUndoAssemblyModel; result["assembly_redo"] = editor.CanRedoAssemblyModel;
        return CliContext.Ok(result);
    }
}
