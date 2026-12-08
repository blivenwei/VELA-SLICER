using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Vela.Contracts;
namespace Vela.Desktop.Cli;

/// <summary>A sidebar preset box opened like a click shows the grouped menu; its rows, a submenu opened, a picture with the menu open
/// and a row clicked.</summary>
internal static class PresetMenuCommands
{
    [CliCommand("ui", Name = "preset_menu", Description = "Test only: open a sidebar preset box (--box FilamentPreset_<n> or ProcessPreset) like a "
        + "click and reply with its grouped menu (D-FIL-UI-001). --expand <label> opens a submenu, --screenshot <png> saves the window with the "
        + "menu, --choose <label> clicks a row. The menu closes afterwards unless --keep-open. Refused on the owner's instance unless "
        + "--allow-owner-instance.", Tags = ["test"])]
    [CliArg("box", "The preset box: FilamentPreset_<n> or ProcessPreset.")]
    [CliArg("expand", "Open the submenu with this label before the screenshot.")]
    [CliArg("screenshot", "Save the window with the open menu to this .png.")]
    [CliArg("choose", "Click the row with this label.")]
    [CliArg("keep_open", "Leave the menu open.", Flag = true)]
    [CliArg("allow_owner_instance", "Allow this on an instance slicer-cli did not start.", Flag = true)]
    private static async Task<CliReply> PresetMenu(CliContext c)
    {
        if (!DeviceCommands.IsolatedInstance && !c.Flag("allow_owner_instance"))
            return CliContext.Refused(ErrorCode.Unsupported, "owner_instance", "ui.preset_menu runs on isolated instances only (or give --allow-owner-instance).");
        var (window, error) = c.Workspace();
        if (error is not null) return error;
        if (CliContext.Admit(window!) is { } refused) return refused;
        var w = window!;
        if (c.Arg("box") is not { } name) return CliContext.Usage("Give --box FilamentPreset_<n> or ProcessPreset.");
        var box = c.Host.CliRoots(w).Append(w).SelectMany(r => r.GetLogicalDescendants().OfType<ComboBox>()).FirstOrDefault(b => b.Name == name && b.IsEffectivelyVisible);
        if (box is null) return CliContext.Failed(ErrorCode.InvalidArgument, "not_found", "No visible preset box " + name + ".");
        if (!box.IsEffectivelyEnabled) return CliContext.Refused(ErrorCode.Unsupported, "unavailable", name + " is disabled.");
        box.IsDropDownOpen = true;
        await ContextMenuCommands.Settle();
        if (w.LastPresetMenu is not { IsOpen: true } menu) return CliContext.Failed(ErrorCode.InternalError, "no_menu", name + " opened no menu.");
        var reply = new JsonObject { ["box"] = name, ["items"] = Rows(menu.Items.OfType<MenuItem>()) };
        try
        {
            if (c.Arg("expand") is { } expand)
            {
                if (Find(menu, expand) is not { } parent) return CliContext.Failed(ErrorCode.InvalidArgument, "not_found", "No menu row " + expand + ".");
                parent.IsSubMenuOpen = true;
                await ContextMenuCommands.Settle();
            }
            if (c.Arg("screenshot") is { } shot)
            {
                string path;
                try { path = Path.GetFullPath(shot); }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return CliContext.Usage("screenshot: " + ex.Message); }
                var saved = WindowCapture.SaveWithPopups(w.CliShownWindow, ContextMenuCommands.OpenPopups(menu), path);
                if (!saved.IsSuccess) return CliContext.Failed(new KernelResult(saved.ErrorCode, saved.Message));
                reply["screenshot"] = path;
            }
            if (c.Arg("choose") is { } choose)
            {
                if (Find(menu, choose) is not { } item) return CliContext.Failed(ErrorCode.InvalidArgument, "not_found", "No menu row " + choose + ".");
                if (!item.IsEffectivelyEnabled) return CliContext.Refused(ErrorCode.Unsupported, "unavailable", choose + " is disabled.");
                item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                reply["chosen"] = choose;
                await ContextMenuCommands.Settle();
            }
        }
        finally { if (!c.Flag("keep_open")) menu.Close(); }
        return CliContext.Ok(reply);
    }

    private static string Label(MenuItem item) => item.Header switch { TextBlock t => t.Text ?? "", var h => h?.ToString() ?? "" };

    private static JsonArray Rows(IEnumerable<MenuItem> items) => new(items.Select(i => (JsonNode?)new JsonObject
    {
        ["label"] = Label(i), ["kind"] = (i.Tag as MainWindow.PresetMenuEntry)?.Kind.ToString(), ["enabled"] = i.IsEnabled,
        ["ticked"] = i.Icon is TextBlock { Text: "✓" }, ["items"] = i.Items.Count == 0 ? null : Rows(i.Items.OfType<MenuItem>()),
    }).ToArray());

    private static MenuItem? Find(ContextMenu menu, string label) => menu.Items.OfType<MenuItem>().SelectMany(Flatten).FirstOrDefault(x => Label(x) == label);
    private static IEnumerable<MenuItem> Flatten(MenuItem item) => item.Items.OfType<MenuItem>().SelectMany(Flatten).Prepend(item);
}
