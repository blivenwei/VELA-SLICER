using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Vela.Application;
using Vela.Contracts;
using Vela.Rendering;

namespace Vela.Desktop;

// The cut tool for the command line (object.cut): every step goes through the control the user would use (the mode list, the plane
// boxes, the groove boxes, the tick boxes, Reset, Perform cut). A step the panel would not let the user take (a greyed control) is
// refused with what the panel shows.
public sealed partial class MainWindow
{
    internal async Task<KernelResult> CliOpenCutAsync()
    {
        if (EngineReason(ModelCutProtocol.Command, ModelCutProtocol.ProjectCutCommand) is { } reason) return new(ErrorCode.Unsupported, reason);
        // open for this very selection and model: what it shows stays (a command with --preview_only before); open for anything else: close it first
        if (CutPanelActive && (cutRevision != editor.Document.Revision || cutSelection != editor.Selection)) { CloseCutPanel(); UpdateAvailability(); }
        if (CutPanelActive) return new(ErrorCode.Success);
        if (TransformsPending && await FlushTransformsAsync() is { IsSuccess: false } failed) return failed;
        if (SurgerySelectionReason(true) is { } refused) return new(ErrorCode.InvalidArgument, refused);
        OpenCutPanel();
        for (var i = 0; i < 40 && !CutPanelActive && !closing; i++) await Task.Delay(50);   // another tool may have to close first; it then opens this one
        return CutPanelActive ? new(ErrorCode.Success) : new(ErrorCode.Unsupported, status.Text is { Length: > 0 } shown ? shown : "The cut tool cannot be opened now.");
    }

    private KernelResult CliCutReady() =>
        CutPanelActive && cutPlane is not null ? new(ErrorCode.Success) : new(ErrorCode.Cancelled, "The cut tool is not open.");

    /// <summary>A number as the user may type it: every digit kept (the boxes show two decimals but take what is typed).</summary>
    private static string CliTyped(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    /// <summary>The panel takes a move only while the plane stays on the object, or comes back toward it, and shows the old value
    /// again otherwise: a script must not cut at a place it did not ask for, so that is a refusal here.</summary>
    private KernelResult CliCutMovedTo((double X, double Y, double Z) asked)
    {
        var (x, y, z) = cutPlane!.Center;
        return Math.Abs(x - asked.X) <= 1e-6 && Math.Abs(y - asked.Y) <= 1e-6 && Math.Abs(z - asked.Z) <= 1e-6 ? new(ErrorCode.Success)
            : new(ErrorCode.InvalidArgument, "The cut plane did not move there: it stays on the object, or only comes back toward it.");
    }

    internal KernelResult CliResetCut()
    {
        if (CliCutReady() is { IsSuccess: false } closed) return closed;
        ResetCut();
        return new(ErrorCode.Success);
    }

    /// <summary>The mode picked in the list.</summary>
    internal KernelResult CliCutMode(bool dovetail)
    {
        if (CliCutReady() is { IsSuccess: false } closed) return closed;
        if (cutModeChoice is not { IsEnabled: true } list) return new(ErrorCode.Unsupported, "The mode cannot be changed now.");
        if (dovetail && !editor.CutGrooveSupported) return new(ErrorCode.Unsupported, LocalText.Get("This engine does not support this tool yet."));
        list.SelectedIndex = dovetail ? 1 : 0;
        return cutDovetail == dovetail ? new(ErrorCode.Success) : new(ErrorCode.Unsupported, "The mode did not change.");
    }

    /// <summary>The three Rotation boxes typed (degrees), then entered at once.</summary>
    internal KernelResult CliTypeCutRotation(double x, double y, double z)
    {
        if (CliCutReady() is { IsSuccess: false } closed) return closed;
        cutSync = true;
        try { cutRotationBoxes[0].Text = CliTyped(x); cutRotationBoxes[1].Text = CliTyped(y); cutRotationBoxes[2].Text = CliTyped(z); }
        finally { cutSync = false; }
        CommitCutRotation();
        return new(ErrorCode.Success);
    }

    /// <summary>Movement typed and entered: the plane moves along its normal.</summary>
    internal KernelResult CliTypeCutMovement(double mm)
    {
        if (CliCutReady() is { IsSuccess: false } closed) return closed;
        if (cutMovementBox is not { } box) return new(ErrorCode.Unsupported, "The Movement box is not available.");
        var (cx, cy, cz) = cutPlane!.Center; var (nx, ny, nz) = cutPlane.Normal;
        cutSync = true;
        try { box.Text = CliTyped(mm); }
        finally { cutSync = false; }
        CommitCutMovement();
        return CliCutMovedTo((cx + nx * mm, cy + ny * mm, cz + nz * mm));
    }

    /// <summary>Height typed and entered: the plane centre's world Z; the box is greyed while the plane is not horizontal.</summary>
    internal KernelResult CliTypeCutHeight(double z)
    {
        if (CliCutReady() is { IsSuccess: false } closed) return closed;
        if (cutHeightBox is not { IsEnabled: true } box) return new(ErrorCode.InvalidArgument, "Height can be typed only while the cut plane is horizontal.");
        var (cx, cy, _) = cutPlane!.Center;
        cutSync = true;
        try { box.Text = CliTyped(z); }
        finally { cutSync = false; }
        CommitCutHeight();
        return CliCutMovedTo((cx, cy, z));
    }

    /// <summary>The Dovetail mode's grabber on the plane's X axis dragged by <paramref name="mm"/> and released.</summary>
    internal KernelResult CliShiftCut(double mm)
    {
        if (CliCutReady() is { IsSuccess: false } closed) return closed;
        if (!cutDovetail) return new(ErrorCode.InvalidArgument, "The plane is moved along its X axis only in Dovetail mode.");
        var (cx, cy, cz) = cutPlane!.Center; var (ax, ay, az) = cutPlane.AxisX; var d = (float)mm;
        OnCutPlaneDragged(new(2, StretchDragKind.Move, 0));
        OnCutPlaneDragged(new(2, StretchDragKind.Move, d));
        OnCutPlaneDragged(new(2, StretchDragKind.End, d));
        return CliCutMovedTo((cx + ax * d, cy + ay * d, cz + az * d));
    }

    /// <summary>A groove box typed and entered (<paramref name="name"/>: the box's name; lengths in mm, angles in degrees, as shown).</summary>
    internal KernelResult CliTypeCutGroove(string name, double value)
    {
        if (CliCutReady() is { IsSuccess: false } closed) return closed;
        if (!cutDovetail || cutGrooveInputs.FirstOrDefault(i => i.Name == name) is not { } input)
            return new(ErrorCode.InvalidArgument, "The groove is set only in Dovetail mode.");
        cutSync = true;
        try { input.Box.Text = CliTyped(value); }
        finally { cutSync = false; }
        CommitCutGrooveBox(input, typed: true);
        return new(ErrorCode.Success);
    }

    private static KernelResult CliTick(CheckBox? box, bool on, string what)
    {
        if (box is null) return new(ErrorCode.Unsupported, what + " is not available.");
        if (box.IsChecked == on) return new(ErrorCode.Success);
        if (!box.IsEnabled) return new(ErrorCode.InvalidArgument, what + " cannot be changed now: the box is greyed.");
        box.IsChecked = on;
        return new(ErrorCode.Success);
    }

    internal KernelResult CliCutToParts(bool on) =>
        CliCutReady() is { IsSuccess: false } closed ? closed : CliTick(cutToPartsBox, on, "Cut to parts");

    /// <summary>The two "keep" boxes of the "After cut" rows.</summary>
    internal KernelResult CliCutKeep(bool upper, bool lower)
    {
        if (CliCutReady() is { IsSuccess: false } closed) return closed;
        return CliTick(keepCutUpper, upper, "Object A") is { IsSuccess: false } a ? a : CliTick(keepCutLower, lower, "Object B");
    }

    /// <summary>One of the three boxes of a half's row ticked: <paramref name="choice"/> keep (Keep orientation), place (Place on
    /// cut) or flip (Flip); <paramref name="half"/> 0 the upper half (A), 1 the lower (B).</summary>
    internal KernelResult CliCutOrientation(int half, string choice)
    {
        if (CliCutReady() is { IsSuccess: false } closed) return closed;
        var box = choice switch { "place" => cutPlaceOnCut[half], "flip" => cutFlip[half], _ => cutKeepOrientation[half] };
        return CliTick(box, true, (half == 0 ? "Object A: " : "Object B: ") + (choice == "place" ? "Place on cut" : choice == "flip" ? "Flip" : "Keep orientation"));
    }

    /// <summary>What the cut panel shows, null while it is closed.</summary>
    internal JsonObject? CliCutPanelState()
    {
        if (!CutPanelActive || cutPlane is not { } plane) return null;
        static JsonArray Triple(double x, double y, double z, int digits) => new(Math.Round(x, digits) + 0.0, Math.Round(y, digits) + 0.0, Math.Round(z, digits) + 0.0);
        var (rx, ry, rz) = plane.EulerDegrees;
        var r = plane.Rotation;
        var (upper, lower) = plane.Heights;
        string Choice(int half) => cutPlace[half] ? "place" : cutFlipHalf[half] ? "flip" : "keep";
        var state = new JsonObject
        {
            ["mode"] = cutDovetail ? "dovetail" : "planar",
            ["rotation"] = Triple(rx, ry, rz, 4),
            ["center"] = Triple(plane.Center.X, plane.Center.Y, plane.Center.Z, 4),
            ["normal"] = Triple(r[2], r[5], r[8], 6),
            ["axis_x"] = Triple(r[0], r[3], r[6], 6),
            ["height_enabled"] = cutHeightBox?.IsEnabled == true,
            ["heights"] = new JsonObject { ["upper"] = Math.Round(upper, 4), ["lower"] = Math.Round(lower, 4) },
            ["connectors_button_shown"] = cutConnectorsButton?.IsVisible == true,
            ["keep_upper"] = keepCutUpper?.IsChecked == true,
            ["keep_lower"] = keepCutLower?.IsChecked == true,
            ["upper"] = Choice(0),
            ["lower"] = Choice(1),
            ["cut_to_parts"] = cutToParts,
            ["cut_to_parts_enabled"] = cutToPartsBox?.IsEnabled == true,
            ["validation"] = cutValidation?.Text ?? "",
            ["can_apply"] = applyCutButton?.IsEnabled == true,
            // the plane's colour in 3D (false: the error colour; null: Dovetail mode and not known yet, the scene is still being
            // prepared for the groove check) and whether the object is coloured as the Dovetail cut will part it
            ["plane_valid"] = cutDovetail && CutGrooveReach(plane, plane.Rotation) is null ? null : viewport.CutGizmoSet?.Valid,
            ["dovetail_colours"] = viewport.CutDovetailClip is not null,
            // while the tool is open the 3D view draws the cut object alone (a screenshot shows no other object and no wipe
            // tower); how many of the scene's meshes are not drawn
            ["only_cut_object_shown"] = CutOnlyObjectShown,
            ["meshes_hidden"] = viewport.HiddenMeshCount,
        };
        if (cutDovetail && cutGroove is { } groove)
        {
            var rows = new JsonObject();
            foreach (var input in cutGrooveInputs)
                rows[input.Name] = new JsonObject
                {
                    ["text"] = input.Box.Text, ["unit"] = input.Degrees ? "°" : "mm",
                    // text: what the box shows (the format: the number, then the unit after two spaces for mm and one for the
                    // degree sign); value: the value itself, with the digits a typed value keeps
                    ["value"] = Math.Round(input.Value(groove), 4), ["minimum"] = input.Slider.Minimum, ["maximum"] = Math.Round(input.Slider.Maximum, 4),
                };
            state["groove"] = rows;
        }
        return state;
    }

    private static JsonArray CliCutResults(IReadOnlyList<CutResultPart> parts) =>
        new([.. parts.GroupBy(p => p.ObjectIndex).OrderBy(g => g.Key)
            .Select(g => (JsonNode?)new JsonObject { ["object"] = g.Key, ["name"] = g.First().ObjectName, ["open_edges"] = g.Sum(p => p.OpenEdges) })]);

    /// <summary>What the last cut made and what followed (object.cut): <c>Results</c>, every object of the result with the open edges
    /// of its parts as the cut left them; <c>Repair</c>, the question (not_needed, unavailable, no, yes) and after a yes the repaired
    /// and failed names, or the error, and the objects counted again after a repair that changed a mesh.</summary>
    internal (JsonArray Results, JsonObject Repair)? CliCutAftermath()
    {
        if (LastCutAftermath is not { } done) return null;
        var repair = new JsonObject { ["question"] = done.Question };
        if (done.Repair is { } result)
        {
            if (result.IsSuccess && result.Value is { } outcome)
            {
                repair["repaired"] = new JsonArray([.. outcome.Repaired.Select(name => (JsonNode?)name)]);
                repair["failed"] = new JsonArray([.. outcome.Failed.Select(f => (JsonNode?)new JsonObject { ["name"] = f.Name, ["reason"] = f.Reason })]);
            }
            else repair["error"] = new JsonObject { ["code"] = result.ErrorCode.ToString(), ["message"] = result.Message };
            if (done.After is { } after) repair["results"] = CliCutResults(after);
        }
        return (CliCutResults(done.Parts), repair);
    }

    // What the last Perform cut did (null: it stopped before asking the engine); object.cut reports it instead of guessing from the panel.
    private KernelResult? cutApplied;
    // Why the last Perform cut stopped before asking the engine, where it has a reason of its own to tell: "timeout" (the scene's
    // picker did not come in time), "picker_failed" (its build failed) or "answered_no" (the question before a painted object is cut).
    private (string Reason, KernelResult Result)? cutStopped;

    /// <summary>Perform cut clicked. <c>Asked</c>: the engine was asked (a failure then went to the failure dialog); else the panel
    /// did not allow the cut and the result carries what it shows. <c>Stop</c>: the reason of a stop that has one of its own.</summary>
    internal async Task<(KernelResult Result, bool Asked, string? Stop)> CliApplyCutAsync()
    {
        if (applyCutButton is not { IsEnabled: true })
            return (new(ErrorCode.InvalidArgument, cutValidation?.Text is { Length: > 0 } shown ? shown : "Perform cut is not available."), false, null);
        ModelEditOperation = ApplyModelCutAsync();
        await ModelEditOperation;
        if (cutApplied is { } done) return (done, true, null);
        if (cutStopped is { } stopped) return (stopped.Result, false, stopped.Reason);
        return (new(ErrorCode.Cancelled, CutPanelActive && cutValidation?.Text is { Length: > 0 } text ? text : "The model changed before the cut was applied; nothing was cut."), false, null);
    }
}
