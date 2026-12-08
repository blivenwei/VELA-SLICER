using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Vela.Contracts;
namespace Vela.Desktop.Cli;

/// <summary>The filament settings window opened as a slot's "Edit" does, on a chosen page.</summary>
internal static class FilamentSettingsCommands
{
    [CliCommand("ui", Name = "filament_settings", Description = "Test only: open the filament settings window of slot --slot (1-based) like the "
        + "slot's Edit menu item, or switch the open window to it; show page --tab (0-based or the page name, e.g. Cooling) and reply with "
        + "the slot and the page names; --close closes it. Refused on the owner's instance unless --allow-owner-instance.", Tags = ["test"])]
    [CliArg("slot", "The filament slot to edit (1-based).")]
    [CliArg("tab", "The page to show: 0-based or its name (Filament, Cooling, Setting Overrides, Advanced, Notes, Multimaterial).")]
    [CliArg("list_screenshot", "Open the window's slot list, save the window with the open list to this .png, close the list.")]
    [CliArg("close", "Close the filament settings window.", Flag = true)]
    [CliArg("allow_owner_instance", "Allow this on an instance slicer-cli did not start.", Flag = true)]
    private static async Task<CliReply> FilamentSettings(CliContext c)
    {
        if (!DeviceCommands.IsolatedInstance && !c.Flag("allow_owner_instance"))
            return CliContext.Refused(ErrorCode.Unsupported, "owner_instance", "ui.filament_settings runs on isolated instances only (or give --allow-owner-instance).");
        var (window, error) = c.Workspace();
        if (error is not null) return error;
        var w = window!;
        if (c.Flag("close"))
        {
            if (w.FilamentSettingsWindow is null) return CliContext.Failed(ErrorCode.InvalidArgument, "not_open", "The filament settings window is not open.");
            w.CloseFilamentSettings();
            await ContextMenuCommands.Settle();
            return CliContext.Ok(new JsonObject { ["closed"] = true });
        }
        var slot = c.Int("slot");
        if (!slot.IsSuccess) return CliContext.Usage(slot.Message!);
        if (w.FilamentSettingsWindow is null)
        {
            if (slot.Value is not { } first) return CliContext.Usage("--slot is needed to open the window.");
            if (CliContext.Admit(w) is { } refused) return refused;
            if (w.SlotCountForCli is var count && (first < 1 || first > count)) return CliContext.Usage("--slot takes 1-" + count + ".");
            // Shown for real, as the menu does: outside this command's flow. The task ends when the window closes.
            using (ExecutionContext.SuppressFlow()) Avalonia.Threading.Dispatcher.UIThread.Post(() => w.EditFilament(first - 1));
            for (var i = 0; i < 50 && w.FilamentSettingsWindow is not { IsVisible: true }; i++) await ContextMenuCommands.Settle();
            if (w.FilamentSettingsWindow is not { IsVisible: true }) return CliContext.Failed(ErrorCode.InternalError, "not_opened", "The filament settings window did not open.");
        }
        else if (slot.Value is { } other)
        {
            if (w.SlotCountForCli is var count && (other < 1 || other > count)) return CliContext.Usage("--slot takes 1-" + count + ".");
            if (w.CliBusy) return CliContext.Busy("The project is busy.");
            w.EditFilament(other - 1);
            await ContextMenuCommands.Settle();
        }
        var open = w.FilamentSettingsWindow;
        if (open is null) return CliContext.Failed(ErrorCode.InternalError, "closed", "The filament settings window closed.");
        var tabs = open.GetLogicalDescendants().OfType<TabControl>().First(t => t.Name == "FilamentParameterTabs");
        var pages = tabs.Items.OfType<TabItem>().ToArray();
        if (c.Arg("tab") is { Length: > 0 } tab)
        {
            var index = int.TryParse(tab, out var n) ? n : Array.FindIndex(pages, p => string.Equals(p.Name, "FilamentTab_" + tab, StringComparison.OrdinalIgnoreCase));
            if (index < 0 || index >= pages.Length) return CliContext.Usage("--tab takes 0-" + (pages.Length - 1) + " or a page name.");
            if (!pages[index].IsEnabled) return CliContext.Refused(ErrorCode.Unsupported, "unavailable", "Page " + tab + " has nothing to show.");
            tabs.SelectedIndex = index;
            await ContextMenuCommands.Settle();
            open = w.FilamentSettingsWindow ?? open;
            tabs = open.GetLogicalDescendants().OfType<TabControl>().First(t => t.Name == "FilamentParameterTabs");
            pages = tabs.Items.OfType<TabItem>().ToArray();
        }
        var reply = new JsonObject
        {
            ["dialog"] = CliContext.DialogName(open), ["slot"] = w.EditingFilamentSlot + 1, ["selected"] = tabs.SelectedIndex,
            ["pages"] = new JsonArray(pages.Select(p => (JsonNode?)(p.Name!["FilamentTab_".Length..])).ToArray()),
        };
        // the open slot list (a window of its own) with the dialog, e.g. to check its colours in the dark theme
        if (c.Arg("list_screenshot") is { Length: > 0 } path)
        {
            var list = open.GetLogicalDescendants().OfType<ComboBox>().First(x => x.Name == "FilamentSettingsSlot");
            list.IsDropDownOpen = true;
            try
            {
                await ContextMenuCommands.Settle();
                var popup = list.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.Popup>().FirstOrDefault(x => x.Name == "PART_Popup");
                IReadOnlyList<TopLevel> tops = popup?.Child is { } child && TopLevel.GetTopLevel(child) is { } top ? [top] : [];
                var saved = WindowCapture.SaveWithPopups(open, tops, path);
                if (!saved.IsSuccess) return CliContext.Failed(new Vela.Contracts.KernelResult(saved.ErrorCode, saved.Message));
                reply["list_screenshot"] = path;
            }
            finally { list.IsDropDownOpen = false; }
        }
        return CliContext.Ok(reply);
    }
}
