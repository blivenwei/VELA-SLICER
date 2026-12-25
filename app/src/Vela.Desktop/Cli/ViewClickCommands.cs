using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Vela.Contracts;
namespace Vela.Desktop.Cli;

/// <summary>A left click (or only a pointer move) on the 3D view through its own pointer handlers, as the mouse does: selects an object,
/// or with the measure tool open hovers and picks its features.</summary>
internal static class ViewClickCommands
{
    [CliCommand("ui", Name = "view_click", Description = "Test only: a left click like the user's on the 3D view at --world X,Y,Z (mm, where that "
        + "point is drawn) or --at X,Y (view DIPs): the pointer moves there, then presses and releases. --shift holds Shift, --alt holds Alt (a part is "
        + "picked), --drag-to-world X,Y,Z drags with the left button to where that point is drawn before releasing (a move of the "
        + "selection; replies once it is applied), --move-only only moves the pointer (a hover). Replies with the selection and, with the measure tool open, its selected features. "
        + "Refused on the owner's instance unless --allow-owner-instance.", Tags = ["test"])]
    [CliArg("world", "Click where this point X,Y,Z (mm) is drawn in the 3D view.")]
    [CliArg("at", "Click this point of the 3D view: X,Y in DIPs from its top left.")]
    [CliArg("shift", "Hold Shift.", Flag = true)]
    [CliArg("alt", "Hold Alt.", Flag = true)]
    [CliArg("drag_to_world", "Drag with the left button to where this point X,Y,Z (mm) is drawn before releasing.")]
    [CliArg("move_only", "Only move the pointer there (no press).", Flag = true)]
    [CliArg("drag_to", "Drag with the left button to this point X,Y of the 3D view (DIPs) before releasing.")]
    [CliArg("held_screenshot", "With a drag: save the window to this .png while the button is still held (after the last move).")]
    [CliArg("held_read", "With a drag: text boxes (Names, comma separated) read while the button is still held; replied as held.")]
    [CliArg("hold_ms", "With a drag: wait this many milliseconds with the button held before reading and the screenshot (a tooltip shows after 500 ms).")]
    [CliArg("allow_owner_instance", "Allow this on an instance slicer-cli did not start.", Flag = true)]
    private static async Task<CliReply> ViewClick(CliContext c)
    {
        if (!DeviceCommands.IsolatedInstance && !c.Flag("allow_owner_instance"))
            return CliContext.Refused(ErrorCode.Unsupported, "owner_instance", "ui.view_click runs on isolated instances only (or give --allow-owner-instance).");
        var (window, error) = c.Workspace();
        if (error is not null) return error;
        if (CliContext.Admit(window!) is { } refused) return refused;
        var w = window!;
        var viewport = w.PaintViewport;
        Point at;
        if (c.Arg("world") is { } world)
        {
            var xyz = world.Split(',').Select(t => float.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : float.NaN).ToArray();
            if (xyz.Length != 3 || xyz.Any(float.IsNaN)) return CliContext.Usage("--world takes X,Y,Z.");
            if (viewport.ProjectToViewport(new(xyz[0], xyz[1], xyz[2])) is not { } projected) return CliContext.Usage("That point is not in front of the camera.");
            at = projected;
        }
        else if (c.Arg("at") is { } text)
        {
            var parts = text.Split(',');
            if (parts.Length != 2 || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x)
                || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y)) return CliContext.Usage("--at takes X,Y.");
            at = new(x, y);
        }
        else return CliContext.Usage("Give --world or --at.");
        if (TopLevel.GetTopLevel(viewport) is not { } top) return CliContext.Failed(ErrorCode.InvalidArgument, "not_found", "The 3D view is not shown.");
        var keys = (c.Flag("shift") ? KeyModifiers.Shift : KeyModifiers.None) | (c.Flag("alt") ? KeyModifiers.Alt : KeyModifiers.None);
        var raw = (c.Flag("shift") ? RawInputModifiers.Shift : RawInputModifiers.None) | (c.Flag("alt") ? RawInputModifiers.Alt : RawInputModifiers.None);
        Point? dragTo = null;
        if (c.Arg("drag_to_world") is { } dragWorld)
        {
            var xyz = dragWorld.Split(',').Select(t => float.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : float.NaN).ToArray();
            if (xyz.Length != 3 || xyz.Any(float.IsNaN)) return CliContext.Usage("--drag-to-world takes X,Y,Z.");
            if (viewport.ProjectToViewport(new(xyz[0], xyz[1], xyz[2])) is not { } projected) return CliContext.Usage("That point is not in front of the camera.");
            dragTo = projected;
        }
        if (c.Arg("drag_to") is { } dragText)
        {
            var parts = dragText.Split(',');
            if (parts.Length != 2 || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var dx)
                || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var dy)) return CliContext.Usage("--drag-to takes X,Y.");
            dragTo = new(dx, dy);
        }
        JsonObject? held = null;
        var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
        var root = viewport.TranslatePoint(at, top) ?? at;
        ulong time = 0;
        viewport.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, viewport, pointer, top, root, time++, new(raw, PointerUpdateKind.Other), keys));
        await ContextMenuCommands.Settle();
        if (!c.Flag("move_only"))
        {
            viewport.RaiseEvent(new PointerPressedEventArgs(viewport, pointer, top, root, time++, new(raw | RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), keys));
            if (dragTo is { } end)
            {
                await ContextMenuCommands.Settle();
                var endRoot = viewport.TranslatePoint(end, top) ?? end;
                const int Steps = 12;
                for (var k = 1; k <= Steps; k++)
                {
                    root = new(root.X + (endRoot.X - root.X) / (Steps - k + 1), root.Y + (endRoot.Y - root.Y) / (Steps - k + 1));
                    viewport.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, viewport, pointer, top, root, time++, new(raw | RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other), keys));
                }
                await ContextMenuCommands.Settle();
                if (int.TryParse(c.Arg("hold_ms"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var hold) && hold > 0)
                {
                    await Task.Delay(Math.Min(hold, 10000));
                    await ContextMenuCommands.Settle();
                }
                held = new JsonObject();
                foreach (var name in (c.Arg("held_read") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    held[name] = c.Host.CliRoots(w).Append(w).SelectMany(r => Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(r).OfType<TextBox>()).FirstOrDefault(b => b.Name == name)?.Text;
                if (c.Arg("held_screenshot") is { } shot)
                {
                    var saved = WindowCapture.SaveWithPopups(w.CliShownWindow, [], Path.GetFullPath(shot));
                    held["screenshot"] = saved.IsSuccess ? Path.GetFullPath(shot) : saved.Message;
                }
            }
            viewport.RaiseEvent(new PointerReleasedEventArgs(viewport, pointer, top, root, time++, new(raw, PointerUpdateKind.LeftButtonReleased), keys, MouseButton.Left));
            await ContextMenuCommands.Settle();
            if (dragTo is not null && w.ModelEditOperation is { } edit) { await edit; await ContextMenuCommands.Settle(); }
        }
        var reply = new JsonObject
        {
            ["at"] = new JsonArray(Math.Round(at.X, 1), Math.Round(at.Y, 1)),
            ["selection"] = new JsonArray(w.CliEditor.Selection.Items.Select(x => (JsonNode?)new JsonObject
                { ["object"] = x.ObjectIndex, ["instance"] = x.InstanceIndex, ["part"] = x.VolumeIndex }).ToArray()),
        };
        if (held is not null) reply["held"] = held;
        if (w.MeasureScope is not null)
        {
            var s = w.MeasureSelectionState;
            reply["measure_first"] = s.First?.Feature.Type.ToString();
            reply["measure_second"] = s.Second?.Feature.Type.ToString();
            reply["measure_hover"] = w.MeasureHoverItem?.Feature.Type.ToString();
        }
        return CliContext.Ok(reply);
    }

    [CliCommand("ui", Name = "cut_handles", Description = "With the cut tool open: where its handles are on the 3D view (DIPs, for ui.view_click "
        + "--at / --drag-to): the pivot, a point on each rotate ring that takes it (x, y, z), the grabber on the normal, in Dovetail mode the "
        + "grabber on the plane's X axis (grabber_x, else null), and a spot of the plane where neither a ring nor a grabber is; plus the "
        + "plane's normal and centre.", Tags = ["read"])]
    private static Task<CliReply> CutHandles(CliContext c)
    {
        var (window, error) = c.Workspace();
        if (error is not null) return Task.FromResult(error);
        var viewport = window!.PaintViewport;
        if (viewport.CutGizmoSet is not { } g) return Task.FromResult(CliContext.Failed(ErrorCode.InvalidArgument, "not_open", "The cut tool is not open."));
        static JsonNode? P(Point? p) => p is { } q ? new JsonArray(Math.Round(q.X, 1), Math.Round(q.Y, 1)) : null;
        var reply = new JsonObject { ["pivot"] = P(viewport.TransformPivotOnScreen), ["grabber"] = P(viewport.CutGrabberOnScreen), ["grabber_x"] = P(viewport.CutGrabberXOnScreen) };
        for (var axis = 0; axis < 3; axis++)
        {
            // a point of the ring that its own hit test takes (rings cross each other on screen)
            Point? taken = null;
            for (var k = 0; k < 24 && taken is null; k++)
                if (viewport.RotateHandleOnScreen(axis, k * MathF.Tau / 24) is { } p && viewport.TransformHitAt(p) == axis && viewport.CutHitAt(p) is not (1 or 2)) taken = p;
            reply["ring_" + "xyz"[axis]] = P(taken);
        }
        Point? free = null;
        for (var i = -9; i <= 9 && free is null; i++)
            for (var j = -9; j <= 9 && free is null; j++)
                if (viewport.ProjectToViewport(g.Center + g.AxisX * (g.HalfSize * i / 10f) + g.AxisY * (g.HalfSize * j / 10f)) is { } p
                    && viewport.CutHitAt(p) == 0 && viewport.TransformHitAt(p) < 0) free = p;
        reply["plane"] = P(free);
        reply["normal"] = new JsonArray(Math.Round(g.Normal.X, 4), Math.Round(g.Normal.Y, 4), Math.Round(g.Normal.Z, 4));
        reply["center"] = new JsonArray(Math.Round(g.Center.X, 3), Math.Round(g.Center.Y, 3), Math.Round(g.Center.Z, 3));
        return Task.FromResult(CliContext.Ok(reply));
    }

    [CliCommand("ui", Name = "camera", Description = "Test only: point the 3D view's camera like turning and zooming it by hand: look from "
        + "--look-from X,Y,Z (a direction from the target to the eye) and frame the selection with --margin (default 1.25; "
        + "smaller is closer); --perspective / --orthographic pick the projection. Replies with the camera.", Tags = ["test"])]
    [CliArg("look_from", "Direction X,Y,Z from the target toward the eye.")]
    [CliArg("margin", "Framing margin factor (default 1.25).")]
    [CliArg("orthographic", "Orthographic projection.", Flag = true)]
    private static async Task<CliReply> CameraCommand(CliContext c)
    {
        var (window, error) = c.Workspace();
        if (error is not null) return error;
        var viewport = window!.PaintViewport;
        var xyz = (c.Arg("look_from") ?? "").Split(',').Select(t => float.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : float.NaN).ToArray();
        if (xyz.Length != 3 || xyz.Any(float.IsNaN)) return CliContext.Usage("--look-from takes X,Y,Z.");
        var margin = double.TryParse(c.Arg("margin"), NumberStyles.Float, CultureInfo.InvariantCulture, out var m) && m > 0 ? m : 1.25;
        if (viewport.SelectionBounds is not { } bounds) return CliContext.Usage("Select what to frame first.");
        viewport.Camera.Perspective = !c.Flag("orthographic");
        viewport.LookFrom(new(xyz[0], xyz[1], xyz[2]));
        viewport.Camera.Fit(bounds, (int)Math.Round(viewport.Bounds.Width * (TopLevel.GetTopLevel(viewport)?.RenderScaling ?? 1)),
            (int)Math.Round(viewport.Bounds.Height * (TopLevel.GetTopLevel(viewport)?.RenderScaling ?? 1)), margin);
        viewport.RequestNextFrameRendering();
        await ContextMenuCommands.Settle();
        var s = viewport.Camera;
        return CliContext.Ok(new JsonObject { ["target"] = new JsonArray(s.Target.X, s.Target.Y, s.Target.Z), ["zoom"] = Math.Round(s.Zoom, 4), ["perspective"] = s.Perspective });
    }

    [CliCommand("ui", Name = "rotate_rings", Description = "With the Rotate tool or the cut tool open: its rotate rings on the 3D view (DIPs, for "
        + "ui.view_click --at / --drag-to): the pivot, each ring's grabber, a point of each ring's plane at --angle (degrees from the ring's zero "
        + "direction, default 90) and --fraction of its radius (default 1.05), the rings drawn now (axis, hovered or held) and the cursor tip.", Tags = ["read"])]
    [CliArg("angle", "Degrees from each ring's zero direction for the reply's points (default 90).")]
    [CliArg("fraction", "Fraction of the ring's radius for the reply's points (default 1.05).")]
    private static Task<CliReply> RotateRings(CliContext c)
    {
        var (window, error) = c.Workspace();
        if (error is not null) return Task.FromResult(error);
        var w = window!;
        var viewport = w.PaintViewport;
        if (viewport.TransformRingPointOnScreen(0, 0, 1) is null)
            return Task.FromResult(CliContext.Failed(ErrorCode.InvalidArgument, "not_open", "Neither the Rotate tool nor the cut tool shows its rings."));
        var angle = double.TryParse(c.Arg("angle"), NumberStyles.Float, CultureInfo.InvariantCulture, out var a) ? a : 90;
        var fraction = float.TryParse(c.Arg("fraction"), NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : 1.05f;
        static JsonNode? P(Point? p) => p is { } q ? new JsonArray(Math.Round(q.X, 1), Math.Round(q.Y, 1)) : null;
        var reply = new JsonObject { ["pivot"] = P(viewport.TransformPivotOnScreen), ["radius_mm"] = Math.Round(viewport.RotateRingRadius, 3) };
        for (var axis = 0; axis < 3; axis++)
        {
            reply["grabber_" + "xyz"[axis]] = P(viewport.RotateHandleOnScreen(axis));
            reply["point_" + "xyz"[axis]] = P(viewport.TransformRingPointOnScreen(axis, angle * Math.PI / 180, fraction));
        }
        reply["shown"] = new JsonArray(viewport.TransformRingsShown.Select(r => (JsonNode?)new JsonObject { ["axis"] = "XYZ"[r.Axis].ToString(), ["hot"] = r.Hot }).ToArray());
        reply["tip"] = w.CliGizmoCursorTip;
        return Task.FromResult(CliContext.Ok(reply));
    }

    [CliCommand("ui", Name = "flatten_faces", Description = "With place on face open: its mode, the faces it offers (once computed) with their "
        + "normal, area and a point on the 3D view where its own hit test takes them (DIPs, for ui.view_click --at; null when hidden from the "
        + "camera), the hovered face and the highlighted triangle of the triangle mode.", Tags = ["read"])]
    private static async Task<CliReply> FlattenFaces(CliContext c)
    {
        var (window, error) = c.Workspace();
        if (error is not null) return error;
        var w = window!;
        if (!w.FlattenToolOpen) return CliContext.Failed(ErrorCode.InvalidArgument, "not_open", "Place on face is not open.");
        await w.FlattenFacesOperation;
        var viewport = w.PaintViewport;
        static JsonNode? P(Point? p) => p is { } q ? new JsonArray(Math.Round(q.X, 1), Math.Round(q.Y, 1)) : null;
        var faces = new JsonArray();
        var shown = viewport.FlattenPlanesShown;
        for (var i = 0; i < shown.Count; i++)
        {
            var at = viewport.FlattenPlaneOnScreen(i) is { } p && viewport.FlattenPlaneAt(p) == i ? p : (Point?)null;
            var n = shown[i].Normal;
            faces.Add(new JsonObject { ["index"] = i, ["normal"] = new JsonArray(Math.Round(n.X, 4), Math.Round(n.Y, 4), Math.Round(n.Z, 4)),
                ["area"] = Math.Round(shown[i].Area, 2), ["at"] = P(at) });
        }
        var triangle = viewport.FlattenTriangleShown;
        return CliContext.Ok(new JsonObject
        {
            ["mode"] = w.FlattenTriangleMode ? "triangle" : "convex_hull",
            ["faces"] = faces,
            ["hovered"] = viewport.FlattenHover,
            ["triangle"] = triangle is null ? null : new JsonArray(triangle.Select(t => (JsonNode)new JsonArray(Math.Round(t.X, 3), Math.Round(t.Y, 3), Math.Round(t.Z, 3))).ToArray()),
        });
    }
}
