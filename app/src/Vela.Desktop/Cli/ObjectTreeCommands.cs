using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Vela.Contracts;
namespace Vela.Desktop.Cli;

/// <summary>The process card's object list driven like the user (test only): a left click or double-click on a row or a named control
/// in it, a key press, and the search box with its result list.</summary>
internal static class ObjectTreeCommands
{
    [CliCommand("ui", Name = "tree_click", Description = "Test only: a left click like the user's on a row of the process card's object list "
        + "(ObjectRow_1, ObjectRow_0_1, ProcessPlate_0, LayerRow_0_0, InstanceRow_0_1, ...) or a named control in it (ObjectName_1); --ctrl holds Ctrl, --shift holds Shift, "
        + "--double makes it a double-click (on a name: rename in place). Replies with the selection. Refused on the owner's instance unless "
        + "--allow-owner-instance.", Tags = ["test"])]
    [CliArg("target", "The row's or control's Name.", Positional = true, Required = true)]
    [CliArg("ctrl", "Hold Ctrl.", Flag = true)]
    [CliArg("shift", "Hold Shift.", Flag = true)]
    [CliArg("double", "A double-click.", Flag = true)]
    [CliArg("allow_owner_instance", "Allow this on an instance slicer-cli did not start.", Flag = true)]
    private static async Task<CliReply> TreeClick(CliContext c)
    {
        if (!DeviceCommands.IsolatedInstance && !c.Flag("allow_owner_instance"))
            return CliContext.Refused(ErrorCode.Unsupported, "owner_instance", "ui.tree_click runs on isolated instances only (or give --allow-owner-instance).");
        var (window, error) = c.Workspace();
        if (error is not null) return error;
        if (CliContext.Admit(window!) is { } refused) return refused;
        var w = window!;
        var name = c.Arg("target")!;
        var target = c.Host.CliRoots(w).Append(w).Concat(c.Host.HostWindow is { } tabs ? [tabs] : []).SelectMany(r => r.GetVisualDescendants().OfType<Control>()).FirstOrDefault(x => x.Name == name && x.IsEffectivelyVisible);
        if (target is null || TopLevel.GetTopLevel(target) is not { } top) return CliContext.Failed(ErrorCode.InvalidArgument, "not_found", "No visible control " + name + ".");
        target.BringIntoView();
        await ContextMenuCommands.Settle();
        var keys = (c.Flag("ctrl") ? KeyModifiers.Control : KeyModifiers.None) | (c.Flag("shift") ? KeyModifiers.Shift : KeyModifiers.None);
        var raw = (c.Flag("ctrl") ? RawInputModifiers.Control : RawInputModifiers.None) | (c.Flag("shift") ? RawInputModifiers.Shift : RawInputModifiers.None);
        var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
        var centre = new Point(target.Bounds.Width / 2, target.Bounds.Height / 2);
        var root = target.TranslatePoint(centre, top) ?? centre;
        ulong time = 0;
        target.RaiseEvent(new PointerPressedEventArgs(target, pointer, top, root, time++, new(raw | RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), keys));
        target.RaiseEvent(new PointerReleasedEventArgs(target, pointer, top, root, time++, new(raw, PointerUpdateKind.LeftButtonReleased), keys, MouseButton.Left));
        await ContextMenuCommands.Settle();
        if (c.Flag("double"))
        {
            target.RaiseEvent(new TappedEventArgs(InputElement.DoubleTappedEvent, new PointerEventArgs(InputElement.PointerReleasedEvent, target, pointer, top, root, time++,
                new(raw, PointerUpdateKind.LeftButtonReleased), keys)));
            await ContextMenuCommands.Settle();
        }
        if (w.SelectionConflictOperation is { IsCompleted: false })
        {
            // Bambu's "Selection conflicts" information: answered with OK, reported in the reply.
            foreach (var dialog in w.OwnedWindows.Where(x => x.Name == "ModelFileMessage").ToArray()) dialog.Close();
            await ContextMenuCommands.Settle();
        }
        return CliContext.Ok(new JsonObject
        {
            ["clicked"] = name,
            ["conflict"] = w.TakeSelectionConflict(),
            ["selection"] = new JsonArray(w.CliEditor.Selection.Items.Select(x => (JsonNode?)new JsonObject
                { ["object"] = x.ObjectIndex, ["instance"] = x.InstanceIndex, ["part"] = x.VolumeIndex }).ToArray()),
        });
    }

    [CliCommand("ui", Name = "key", Description = "Test only: a key press like the user's on the control that has the keyboard focus (else the window), "
        + "e.g. D2, NumPad3, Escape; --ctrl holds Ctrl; --wait waits the filament keys' 500 ms; --release also releases them. Refused on the owner's instance unless --allow-owner-instance.",
        Tags = ["test"])]
    [CliArg("key", "The key (Avalonia Key name).", Positional = true, Required = true)]
    [CliArg("ctrl", "Hold Ctrl.", Flag = true)]
    [CliArg("wait", "Wait 0.7 s and for the change the keys started.", Flag = true)]
    [CliArg("release", "Release the keys afterwards (key up) and wait for the move an arrow key applies on release.", Flag = true)]
    [CliArg("allow_owner_instance", "Allow this on an instance slicer-cli did not start.", Flag = true)]
    private static async Task<CliReply> KeyPress(CliContext c)
    {
        if (!DeviceCommands.IsolatedInstance && !c.Flag("allow_owner_instance"))
            return CliContext.Refused(ErrorCode.Unsupported, "owner_instance", "ui.key runs on isolated instances only (or give --allow-owner-instance).");
        var (window, error) = c.Workspace();
        if (error is not null) return error;
        if (CliContext.Admit(window!) is { } refused) return refused;
        var w = window!;
        var keyList = new List<Key>();
        foreach (var part in c.Arg("key")!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Enum.TryParse<Key>(part, ignoreCase: true, out var parsed)) return CliContext.Usage("Unknown key " + part + ".");
            keyList.Add(parsed);
        }
        var root = w.CliWorkspaceRoot;
        var focused = TopLevel.GetTopLevel(root)?.FocusManager?.GetFocusedElement() as Control;
        var target = focused is not null && (focused == root || focused.GetVisualAncestors().Contains(root)) ? focused : root;
        foreach (var key in keyList)
            target.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = c.Flag("ctrl") ? KeyModifiers.Control : KeyModifiers.None, Source = target });
        await ContextMenuCommands.Settle();
        if (c.Flag("release"))
        {
            // The key up as the user's release: an arrow key's move is applied on it (OnModelEditKeyUp).
            foreach (var key in keyList)
                target.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyUpEvent, Key = key, KeyModifiers = c.Flag("ctrl") ? KeyModifiers.Control : KeyModifiers.None, Source = target });
            await ContextMenuCommands.Settle();
            if (w.ModelEditOperation is { } edit) await edit;
            await ContextMenuCommands.Settle();
        }
        if (c.Flag("wait"))
        {
            await Task.Delay(MainWindow.FilamentKeyDelayMilliseconds + 200);
            if (w.FilamentKeyOperation is { } op) await op;
            await ContextMenuCommands.Settle();
        }
        return CliContext.Ok(new JsonObject { ["key"] = string.Join(",", keyList), ["focused"] = target.Name ?? target.GetType().Name });
    }

    [CliCommand("ui", Name = "tree_search", Description = "Test only: the object list's search box like the user: focus it, type --text, list the "
        + "results it shows; --pick N then clicks result N (0-based). Refused on the owner's instance unless --allow-owner-instance.", Tags = ["test"])]
    [CliArg("text", "The text to type (empty: list everything).")]
    [CliArg("pick", "Click this result (0-based).")]
    [CliArg("close", "Close the list afterwards (Esc).", Flag = true)]
    [CliArg("allow_owner_instance", "Allow this on an instance slicer-cli did not start.", Flag = true)]
    private static async Task<CliReply> TreeSearch(CliContext c)
    {
        if (!DeviceCommands.IsolatedInstance && !c.Flag("allow_owner_instance"))
            return CliContext.Refused(ErrorCode.Unsupported, "owner_instance", "ui.tree_search runs on isolated instances only (or give --allow-owner-instance).");
        var (window, error) = c.Workspace();
        if (error is not null) return error;
        if (CliContext.Admit(window!) is { } refused) return refused;
        var w = window!;
        var box = c.Host.CliRoots(w).Append(w).Concat(c.Host.HostWindow is { } tabs ? [tabs] : []).SelectMany(r => r.GetVisualDescendants().OfType<TextBox>()).FirstOrDefault(x => x.Name == "ProcessObjectSearch" && x.IsEffectivelyVisible);
        if (box is null) return CliContext.Failed(ErrorCode.InvalidArgument, "not_found", "The object list's search box is not shown (process card, Object mode).");
        box.Focus();
        box.Text = c.Arg("text") ?? "";
        await ContextMenuCommands.Settle();
        w.ShowObjectTreeSearch();
        await ContextMenuCommands.Settle();
        var results = w.ObjectTreeSearchResults;
        var reply = new JsonObject { ["results"] = new JsonArray(results.Select(r => (JsonNode?)r.Path).ToArray()),
            ["open"] = box.Parent is Panel host && host.Children.OfType<Avalonia.Controls.Primitives.Popup>().Any(p => p.IsOpen) };
        if (c.Arg("pick") is { } pick)
        {
            if (!int.TryParse(pick, out var index) || index < 0 || index >= results.Count) return CliContext.Usage("--pick is a result number.");
            w.JumpToObjectTreeEntry(results[index]);
            await ContextMenuCommands.Settle();
            await Task.Delay(300);
            await ContextMenuCommands.Settle();
            reply["picked"] = results[index].Path;
            reply["selection"] = new JsonArray(w.CliEditor.Selection.Items.Select(x => (JsonNode?)new JsonObject
                { ["object"] = x.ObjectIndex, ["instance"] = x.InstanceIndex, ["part"] = x.VolumeIndex }).ToArray());
        }
        else if (c.Flag("close")) box.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape, Source = box });
        return CliContext.Ok(reply);
    }

    [CliCommand("ui", Name = "render", Description = "Test only: save one named control as a PNG as it is drawn now, also a control inside an open popup "
        + "(the object list's search list ProcessObjectSearchFrame, a filament combo's list ObjectTreeFilamentList), which the window screenshot does not show.",
        Tags = ["test"])]
    [CliArg("control", "The control's Name.", Positional = true, Required = true)]
    [CliArg("path", "Target .png file.", Required = true)]
    [CliArg("open", "First open this combo box's list (its Name).")]
    private static async Task<CliReply> Render(CliContext c)
    {
        var (window, error) = c.Workspace();
        if (error is not null) return error;
        var w = window!;
        var roots = c.Host.CliRoots(w).Append(w).Concat(c.Host.HostWindow is { } tabs ? [tabs] : []).ToArray();
        if (c.Arg("open") is { } comboName)
        {
            if (roots.SelectMany(r => r.GetVisualDescendants().OfType<ComboBox>()).FirstOrDefault(x => x.Name == comboName && x.IsEffectivelyVisible) is not { } combo)
                return CliContext.Failed(ErrorCode.InvalidArgument, "not_found", "No visible combo box " + comboName + ".");
            // The window may not be the active one (isolated instances stay behind): a light-dismiss popup would close at once, so the
            // list is kept open while it is drawn.
            var popup = combo.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.Popup>().FirstOrDefault();
            var dismiss = popup?.IsLightDismissEnabled ?? false;
            if (popup is not null) popup.IsLightDismissEnabled = false;
            combo.IsDropDownOpen = true;
            await ContextMenuCommands.Settle(); await Task.Delay(300); await ContextMenuCommands.Settle();
            if (popup is not null) popup.IsLightDismissEnabled = dismiss;
            if (!combo.IsDropDownOpen) return CliContext.Failed(ErrorCode.InvalidArgument, "not_open", comboName + " did not stay open.");
        }
        IEnumerable<Control> All(Visual root) => root.GetVisualDescendants().OfType<Control>()
            .Concat(root.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.Popup>().Where(p => p.IsOpen && p.Child is not null).SelectMany(p => All(p.Child!).Prepend(p.Child!)));
        var name = c.Arg("control")!;
        if (roots.SelectMany(All).FirstOrDefault(x => x.Name == name && x.Bounds.Width >= 1) is not { } target)
            return CliContext.Failed(ErrorCode.InvalidArgument, "not_found", "No drawn control " + name + ".");
        var scale = TopLevel.GetTopLevel(w)?.RenderScaling ?? 1;
        var size = new PixelSize((int)Math.Ceiling(target.Bounds.Width * scale), (int)Math.Ceiling(target.Bounds.Height * scale));
        using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(size, new Vector(96 * scale, 96 * scale));
        bitmap.Render(target);
        bitmap.Save(c.Arg("path")!);
        if (c.Arg("open") is { } opened && roots.SelectMany(r => r.GetVisualDescendants().OfType<ComboBox>()).FirstOrDefault(x => x.Name == opened) is { } shown) shown.IsDropDownOpen = false;
        return CliContext.Ok(new JsonObject { ["path"] = c.Arg("path"), ["width"] = size.Width, ["height"] = size.Height });
    }
}
