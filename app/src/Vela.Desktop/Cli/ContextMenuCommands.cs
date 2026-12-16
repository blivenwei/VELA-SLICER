using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Vela.Contracts;
using Vela.Desktop.ContextMenus;
namespace Vela.Desktop.Cli;

/// <summary>UI checks: a right click / right drag sent through the 3D view's and the object list's own pointer handlers, the menu it
/// shows, a row clicked, and a picture with the menu open.</summary>
internal static class ContextMenuCommands
{
    [CliCommand("ui", Name = "context", Description = "Test only: a right click like the user's on the 3D view (--object N [--part V], or --at X,Y "
        + "in view DIPs) or on an object list row (--row <Name>, e.g. ObjectRow_0, ObjectRow_0_1, ProcessPlate_0, or --row blank). "
        + "--drag-to X,Y / --drag-object N makes it a right drag ending there. Replies with the menu shown (none when null) and the selection "
        + "after it; --expand <item> opens a submenu, --screenshot <png> saves the window with the menu, --choose <item> clicks a row "
        + "(item names: ContextMenu_<id>, e.g. ContextMenu_mirror_x). The menu closes afterwards unless --keep-open. When no menu is shown, "
        + "\"blocked\" says why (reason tool_open with the open tool, busy, preview, closing; or no_menu: nothing offers one there). "
        + "Refused on the owner's instance unless --allow-owner-instance.", Tags = ["test"])]
    [CliArg("object", "Right-click the top of this object (scene index) in the 3D view.")]
    [CliArg("part", "With --object: that part's top.")]
    [CliArg("at", "Right-click this point of the 3D view: X,Y in DIPs from its top left.")]
    [CliArg("world", "Right-click where this bed point X,Y,Z (mm) is drawn in the 3D view.")]
    [CliArg("row", "Right-click this object list row by Name, or 'blank' for the list's empty area.")]
    [CliArg("alt", "Hold Alt at the press (a part is picked).", Flag = true)]
    [CliArg("drag_to", "Drag with the right button to X,Y (view DIPs) before releasing.")]
    [CliArg("drag_object", "Drag with the right button to the top of this object before releasing.")]
    [CliArg("expand", "Open this submenu item before the screenshot.")]
    [CliArg("screenshot", "Save the window with the open menu to this .png.")]
    [CliArg("choose", "Click this menu item.")]
    [CliArg("keep_open", "Leave the menu open.", Flag = true)]
    [CliArg("allow_owner_instance", "Allow this on an instance slicer-cli did not start.", Flag = true)]
    private static async Task<CliReply> Context(CliContext c)
    {
        if (!DeviceCommands.IsolatedInstance && !c.Flag("allow_owner_instance"))
            return CliContext.Refused(ErrorCode.Unsupported, "owner_instance", "ui.context runs on isolated instances only (or give --allow-owner-instance).");
        var (window, error) = c.Workspace();
        if (error is not null) return error;
        if (CliContext.Admit(window!) is { } refused) return refused;
        var w = window!;
        var requests = w.ContextMenuRequests;
        // Taken before the click: the click itself cannot open a tool, and a tool left open by an earlier command (object.move opens
        // the Move panel and leaves it open like the user) is the usual reason.
        var blockedBefore = w.ContextMenuBlockedReason;
        var keys = c.Flag("alt") ? KeyModifiers.Alt : KeyModifiers.None;
        if (c.Arg("row") is { } rowName)
        {
            var roots = c.Host.CliRoots(w).Append(w);
            Control? row = rowName == "blank"
                ? roots.SelectMany(r => r.GetLogicalDescendants().OfType<Control>()).FirstOrDefault(x => x.Name == "ProcessObjectTree" && x.IsEffectivelyVisible)
                : roots.SelectMany(r => r.GetLogicalDescendants().OfType<Control>()).FirstOrDefault(x => x.Name == rowName && x.IsEffectivelyVisible);
            if (row is null) return CliContext.Failed(ErrorCode.InvalidArgument, "not_found", "No visible object list row " + rowName + " (show the objects list: ui click ProcessScopeObjects).");
            if (TopLevel.GetTopLevel(row) is not { } top) return CliContext.Failed(ErrorCode.InvalidArgument, "not_found", rowName + " is not shown.");
            var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
            var point = row.TranslatePoint(rowName == "blank" ? new Point(2, 2) : new Point(row.Bounds.Width / 3, row.Bounds.Height / 2), top) ?? default;
            row.RaiseEvent(new PointerPressedEventArgs(row, pointer, top, point, 0, new(RawInputModifiers.RightMouseButton, PointerUpdateKind.RightButtonPressed), keys));
            row.RaiseEvent(new PointerReleasedEventArgs(row, pointer, top, point, 1, new(RawInputModifiers.None, PointerUpdateKind.RightButtonReleased), keys, MouseButton.Right));
        }
        else
        {
            var viewport = w.PaintViewport;
            var from = Target(c, viewport, "object", "at");
            if (c.Arg("world") is { } world)
            {
                var xyz = world.Split(',').Select(t => float.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : float.NaN).ToArray();
                if (xyz.Length != 3 || xyz.Any(float.IsNaN)) return CliContext.Usage("--world takes X,Y,Z.");
                from = viewport.ProjectToViewport(new(xyz[0], xyz[1], xyz[2])) is { } projected ? new(ErrorCode.Success, projected)
                    : new(ErrorCode.InvalidArgument, null, "That point is not in front of the camera.");
            }
            if (!from.IsSuccess) return CliContext.Usage(from.Message!);
            if (from.Value is not { } start) return CliContext.Usage("Give --object, --at or --row.");
            var to = Target(c, viewport, "drag_object", "drag_to");
            if (!to.IsSuccess) return CliContext.Usage(to.Message!);
            if (TopLevel.GetTopLevel(viewport) is not { } top) return CliContext.Failed(ErrorCode.InvalidArgument, "not_found", "The 3D view is not shown.");
            var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
            ulong time = 0;
            Point Root(Point p) => viewport.TranslatePoint(p, top) ?? p;
            viewport.RaiseEvent(new PointerPressedEventArgs(viewport, pointer, top, Root(start), time++, new(RawInputModifiers.RightMouseButton, PointerUpdateKind.RightButtonPressed), keys));
            var end = start;
            if (to.Value is { } target)
            {
                for (var i = 1; i <= 4; i++)
                {
                    end = start + (target - start) * (i / 4.0);
                    viewport.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, viewport, pointer, top, Root(end), time++, new(RawInputModifiers.RightMouseButton, PointerUpdateKind.Other), keys));
                }
            }
            viewport.RaiseEvent(new PointerReleasedEventArgs(viewport, pointer, top, Root(end), time++, new(RawInputModifiers.None, PointerUpdateKind.RightButtonReleased), keys, MouseButton.Right));
        }
        await Settle();
        if (w.ContextMenuPending is { } pending) await pending;
        await Settle();
        var requested = w.ContextMenuRequests != requests;   // false: the release was a pan (or the preview), no request at all
        var reply = new JsonObject
        {
            ["requested"] = requested,
            ["menu"] = requested ? w.LastContextMenuKind?.ToString() : null,
            ["open"] = w.OpenContextMenu?.IsOpen == true,
            ["items"] = Items(requested ? w.LastContextMenuEntries : []),
            ["selection"] = new JsonArray(w.CliEditor.Selection.Items.Select(x => (JsonNode?)new JsonObject
                { ["object"] = x.ObjectIndex, ["instance"] = x.InstanceIndex, ["part"] = x.VolumeIndex }).ToArray()),
            ["active_plate"] = w.CliEditor.ActivePlateIndex,
        };
        if (requested && w.LastContextMenuKind is null) reply["blocked"] = Blocked(blockedBefore ?? w.ContextMenuBlockedReason);
        var menu = w.OpenContextMenu;
        try
        {
            if (c.Arg("expand") is { } expand)
            {
                if (menu is null || Find(menu, expand) is not { } parent) return CliContext.Failed(ErrorCode.InvalidArgument, "not_found", "No menu item " + expand + ".");
                parent.IsSubMenuOpen = true;
                await Settle();
            }
            if (c.Arg("screenshot") is { } shot)
            {
                string path;
                try { path = Path.GetFullPath(shot); }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return CliContext.Usage("screenshot: " + ex.Message); }
                var popups = menu is null ? [] : OpenPopups(menu);
                var saved = WindowCapture.SaveWithPopups(w.CliShownWindow, popups, path);
                if (!saved.IsSuccess) return CliContext.Failed(new KernelResult(saved.ErrorCode, saved.Message));
                reply["screenshot"] = path;
            }
            if (c.Arg("choose") is { } choose)
            {
                if (menu is null || Find(menu, choose) is not { } item) return CliContext.Failed(ErrorCode.InvalidArgument, "not_found", "No menu item " + choose + ".");
                if (!item.IsEffectivelyEnabled) return CliContext.Refused(ErrorCode.Unsupported, "unavailable", choose + " is disabled.");
                item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                reply["chosen"] = choose;
                await Settle();
            }
        }
        finally { if (!c.Flag("keep_open")) w.OpenContextMenu?.Close(); }
        return CliContext.Ok(reply);
    }

    [CliCommand("ui", Description = "Test only: Undo (or Redo with --redo) like File > Undo / Ctrl+Z. Replies once the step is shown. "
        + "Refused on the owner's instance unless --allow-owner-instance.", Tags = ["test"])]
    [CliArg("redo", "Redo instead of Undo.", Flag = true)]
    [CliArg("allow_owner_instance", "Allow this on an instance slicer-cli did not start.", Flag = true)]
    private static async Task<CliReply> History(CliContext c)
    {
        if (!DeviceCommands.IsolatedInstance && !c.Flag("allow_owner_instance"))
            return CliContext.Refused(ErrorCode.Unsupported, "owner_instance", "ui.history runs on isolated instances only (or give --allow-owner-instance).");
        var (window, error) = c.Workspace();
        if (error is not null) return error;
        if (CliContext.Admit(window!) is { } refused) return refused;
        var before = window!.CliEditor.Document.Revision;
        await window.RunHistoryFromCli(c.Flag("redo"));
        return CliContext.Ok(new JsonObject { ["revision_before"] = before, ["revision"] = window.CliEditor.Document.Revision });
    }

    internal static JsonObject Blocked((string Reason, string? Tool)? why) => why switch
    {
        ("tool_open", var tool) => new JsonObject
        {
            ["reason"] = "tool_open", ["tool"] = tool,
            ["message"] = "The " + tool + " tool is open; a right click shows no menu while a tool is open (as in the original). "
                + "Close it first: ui.key --key Escape (object.move / rotate / scale leave their panel open like the user does).",
        },
        ("busy", _) => new JsonObject { ["reason"] = "busy", ["tool"] = null, ["message"] = "The project is busy; try again when it is idle." },
        ("preview", _) => new JsonObject { ["reason"] = "preview", ["tool"] = null, ["message"] = "The Preview view shows no model menu; switch to Prepare (view.tab prepare)." },
        ("closing", _) => new JsonObject { ["reason"] = "closing", ["tool"] = null, ["message"] = "The project tab is closing." },
        _ => new JsonObject { ["reason"] = "no_menu", ["tool"] = null, ["message"] = "Nothing at that place offers a menu (e.g. the prime tower, a layer or decal row)." },
    };

    private static KernelResult<Point?> Target(CliContext c, Vela.Rendering.SceneViewport viewport, string objectArg, string atArg)
    {
        if (c.Arg(atArg) is { } at)
        {
            var parts = at.Split(',');
            return parts.Length == 2 && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x)
                && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y) && double.IsFinite(x) && double.IsFinite(y)
                ? new(ErrorCode.Success, new Point(x, y)) : new(ErrorCode.InvalidArgument, null, "--" + atArg.Replace('_', '-') + " takes X,Y.");
        }
        if (c.Arg(objectArg) is null) return new(ErrorCode.Success, null);
        var o = c.Int(objectArg);
        if (!o.IsSuccess) return new(ErrorCode.InvalidArgument, null, o.Message);
        var part = objectArg == "object" ? c.Int("part") : new(ErrorCode.Success, null);
        if (!part.IsSuccess) return new(ErrorCode.InvalidArgument, null, part.Message);
        return viewport.ScreenPointOf(o.Value!.Value, part.Value ?? -1) is { } point
            ? new(ErrorCode.Success, point) : new(ErrorCode.InvalidArgument, null, "Object " + o.Value + " is not drawn in the 3D view.");
    }

    private static JsonArray Items(IReadOnlyList<ContextMenuEntry> entries) => new(entries.Select(e => (JsonNode?)(e.IsSeparator
        ? new JsonObject { ["separator"] = true }
        : new JsonObject
        {
            ["id"] = e.Id, ["label"] = e.Verbatim ? e.Label : LocalText.Get(e.Label), ["english"] = e.Label, ["enabled"] = e.Enabled,
            ["checked"] = e.Checked, ["argument"] = ContextMenuTables.IdTakesArgument(e.Id) ? e.Argument : null, ["shortcut"] = e.Shortcut,
            ["items"] = e.Children.Count == 0 ? null : Items(e.Children), ["source_line"] = e.SourceLine,
        })).ToArray());

    private static MenuItem? Find(ContextMenu menu, string name) =>
        menu.Items.OfType<MenuItem>().SelectMany(Flatten).FirstOrDefault(x => x.Name == name);
    private static IEnumerable<MenuItem> Flatten(MenuItem item) => item.Items.OfType<MenuItem>().SelectMany(Flatten).Prepend(item);

    internal static IReadOnlyList<TopLevel> OpenPopups(ContextMenu menu)
    {
        var tops = new List<TopLevel>();
        if (TopLevel.GetTopLevel(menu) is { } own) tops.Add(own);
        foreach (var item in menu.Items.OfType<MenuItem>().SelectMany(Flatten).Where(x => x.IsSubMenuOpen))
            foreach (var child in item.Items.OfType<MenuItem>().Take(1))
                if (TopLevel.GetTopLevel(child) is { } sub && !tops.Contains(sub)) tops.Add(sub);
        return tops;
    }

    internal static async Task Settle()
    {
        for (var i = 0; i < 5; i++) await Task.Delay(40);
    }
}
