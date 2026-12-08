using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Vela.Contracts;
namespace Vela.Desktop.Cli;

/// <summary>The Preferences dialog opened as File > Preferences does, on a chosen page (then `ui screenshot --dialog`).</summary>
internal static class PreferencesCommands
{
    [CliCommand("ui", Name = "preferences", Description = "Test only: open Preferences like the menu (or use the open one), show page --tab "
        + "(0-3 or general / user / 3d / other) and reply with the page names; --close closes it. Changes nothing stored. Refused on the "
        + "owner's instance unless --allow-owner-instance.", Tags = ["test"])]
    [CliArg("tab", "The page to show: 0-3 or general, user, 3d, other.")]
    [CliArg("close", "Close the Preferences dialog.", Flag = true)]
    [CliArg("allow_owner_instance", "Allow this on an instance slicer-cli did not start.", Flag = true)]
    private static async Task<CliReply> Preferences(CliContext c)
    {
        if (!DeviceCommands.IsolatedInstance && !c.Flag("allow_owner_instance"))
            return CliContext.Refused(ErrorCode.Unsupported, "owner_instance", "ui.preferences runs on isolated instances only (or give --allow-owner-instance).");
        var (window, error) = c.Workspace();
        if (error is not null) return error;
        var open = CliContext.OpenDialog() as PreferencesWindow;
        if (c.Flag("close"))
        {
            if (open is null) return CliContext.Failed(ErrorCode.InvalidArgument, "not_open", "Preferences is not open.");
            open.Close();
            await ContextMenuCommands.Settle();
            return CliContext.Ok(new JsonObject { ["closed"] = true });
        }
        if (open is null)
        {
            if (CliContext.Admit(window!) is { } refused) return refused;
            // Shown for real, as the menu does: outside this command's flow (CliCall would answer a dialog of the flow instead of showing it).
            // The task ends when the dialog closes.
            var target = window!;
            using (ExecutionContext.SuppressFlow()) Avalonia.Threading.Dispatcher.UIThread.Post(() => _ = target.ShowWorkspacePreferencesAsync());
            for (var i = 0; i < 50 && (open = CliContext.OpenDialog() as PreferencesWindow) is null; i++) await ContextMenuCommands.Settle();
            if (open is null) return CliContext.Failed(ErrorCode.InternalError, "not_opened", "Preferences did not open.");
        }
        var tabs = open.GetLogicalDescendants().OfType<TabControl>().First(t => t.Name == "PreferenceTabs");
        var pages = tabs.Items.OfType<TabItem>().ToArray();
        if (c.Arg("tab") is { Length: > 0 } tab)
        {
            var index = tab.ToLowerInvariant() switch { "general" => 0, "user" => 1, "3d" => 2, "other" => 3, _ => int.TryParse(tab, out var n) ? n : -1 };
            if (index < 0 || index >= pages.Length) return CliContext.Usage("--tab takes 0-" + (pages.Length - 1) + " or general / user / 3d / other.");
            tabs.SelectedIndex = index;
            await ContextMenuCommands.Settle();
        }
        return CliContext.Ok(new JsonObject
        {
            ["dialog"] = CliContext.DialogName(open), ["selected"] = tabs.SelectedIndex,
            ["pages"] = new JsonArray(pages.Select(p => (JsonNode?)(p.Header as string ?? "")).ToArray()),
        });
    }
}
