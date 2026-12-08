using System.Text.Json.Nodes;
using Vela.Application.Measure;
using Vela.Contracts;
namespace Vela.Desktop.Cli;

/// <summary>The assemble tool read for tests and screenshots, and its mode picked like its drop-down.</summary>
internal static class AssembleCommands
{
    [CliCommand("ui", Name = "assemble", Description = "Test only: with the assemble tool open, its mode (face / point), the fixed and the moving "
        + "feature (type, object, instance, part) and what the panel offers (center coincidence, parallel, parallel distance, turn about the "
        + "centre). --mode face|point picks the mode like the panel's drop-down (the selection is cleared). Refused on the owner's instance "
        + "unless --allow-owner-instance.", Tags = ["test"])]
    [CliArg("mode", "face or point: pick this mode first.")]
    [CliArg("allow_owner_instance", "Allow this on an instance slicer-cli did not start.", Flag = true)]
    private static async Task<CliReply> Assemble(CliContext c)
    {
        if (!DeviceCommands.IsolatedInstance && !c.Flag("allow_owner_instance"))
            return CliContext.Refused(ErrorCode.Unsupported, "owner_instance", "ui.assemble runs on isolated instances only (or give --allow-owner-instance).");
        var (window, error) = c.Workspace();
        if (error is not null) return error;
        var w = window!;
        if (!w.AssembleOpen) return CliContext.Failed(ErrorCode.InvalidArgument, "not_open", "The assemble tool is not open.");
        if (c.Arg("mode") is { } mode)
        {
            if (mode is not ("face" or "point")) return CliContext.Usage("--mode takes face or point.");
            w.SetAssembleMode(mode == "face" ? AssemblyMode.FaceFace : AssemblyMode.PointPoint);
            await ContextMenuCommands.Settle();
        }
        // the turn ring: its grabber and a point a quarter turn on at 0.85 R, on the 3D view (DIPs, for ui.view_click --at / --drag-to), its
        // angle in degrees and the cursor tip
        static JsonNode? Ring(MainWindow w)
        {
            var v = w.PaintViewport;
            if (v.AssembleRing is null) return null;
            static JsonNode? P(Avalonia.Point? p) => p is { } q ? new JsonArray(Math.Round(q.X, 1), Math.Round(q.Y, 1)) : null;
            return new JsonObject
            {
                ["grabber"] = P(v.AssembleRingGrabberOnScreen), ["quarter"] = P(v.AssembleRingPointOnScreen(v.AssembleRingAngle + Math.PI / 2, .85f)),
                ["angle"] = Math.Round(v.AssembleRingAngle * 180 / Math.PI, 3), ["active"] = v.AssembleRingActive, ["tip"] = w.AssembleCursorTipText(),
            };
        }
        static JsonNode? Item(MeasureItem? item) => item is null ? null : new JsonObject
        {
            ["type"] = item.Feature.Type.ToString(), ["object"] = item.Volume.Object, ["instance"] = item.Volume.Instance, ["part"] = item.Volume.Volume,
        };
        var s = w.MeasureSelectionState; var a = w.AssembleActionState;
        return CliContext.Ok(new JsonObject
        {
            ["mode"] = w.AssembleModeState == AssemblyMode.FaceFace ? "face" : "point",
            ["fixed"] = Item(s.First), ["moving"] = Item(s.Second),
            ["center_coincidence"] = a.CanSetToCenterCoincidence, ["parallel"] = a.CanSetToParallel,
            ["parallel_distance"] = a.HasParallelDistance ? Math.Round(a.ParallelDistance, 3) : null,
            ["around_center"] = a.CanAroundCenterOfFaces,
            ["first_name"] = s.First is { } f1 ? MeasureSelection.Describe(f1, MainWindow.MeasureText) : null,
            ["second_name"] = s.Second is { } f2 ? MeasureSelection.Describe(f2, MainWindow.MeasureText) : null,
            ["ring"] = Ring(w),
        });
    }
}
