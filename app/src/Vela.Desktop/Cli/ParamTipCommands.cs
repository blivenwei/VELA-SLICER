using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Vela.Contracts;
using Vela.Desktop.ParamTips;
namespace Vela.Desktop.Cli;

/// <summary>The hover card of a sidebar parameter row, opened as the pointer would, with a picture of the window.</summary>
internal static class ParamTipCommands
{
    [CliCommand("ui", Name = "param_tip", Description = "Test only: open the hover card of a sidebar parameter row (--key <option>) as the "
        + "pointer resting on its label would (D-UI-012) and reply with its content; --screenshot <png> saves the window with the card. "
        + "Selects the parameter page holding the row. The card closes afterwards. Refused on the owner's instance unless "
        + "--allow-owner-instance.", Tags = ["test"])]
    [CliArg("key", "The row id of an editable row: the option key on the process pages (layer_height, or a U1 switch row's u1tco_* key), fil<slot>_<key> on the filament pages.")]
    [CliArg("screenshot", "Save the window with the open card to this .png.")]
    [CliArg("allow_owner_instance", "Allow this on an instance slicer-cli did not start.", Flag = true)]
    private static async Task<CliReply> ParamTip(CliContext c)
    {
        if (!DeviceCommands.IsolatedInstance && !c.Flag("allow_owner_instance"))
            return CliContext.Refused(ErrorCode.Unsupported, "owner_instance", "ui.param_tip runs on isolated instances only (or give --allow-owner-instance).");
        var (window, error) = c.Workspace();
        if (error is not null) return error;
        if (CliContext.Admit(window!) is { } refused) return refused;
        var w = window!;
        if (c.Arg("key") is not { Length: > 0 } key) return CliContext.Usage("Give --key <option>.");
        var label = await FindLabel(c, w, key);
        if (label is null) return CliContext.Failed(ErrorCode.InvalidArgument, "not_found", "No visible parameter row " + key + ".");
        if (ToolTip.GetTip(label) is not ToolTip { Content: ParamTipCard card }) return CliContext.Failed(ErrorCode.InvalidArgument, "no_card", key + " has no hover card.");
        label.BringIntoView();
        await ContextMenuCommands.Settle();
        ToolTip.SetIsOpen(label, true);   // raises ToolTipOpening like a hover, so the card builds and places itself
        await ContextMenuCommands.Settle();
        try
        {
            var reply = new JsonObject
            {
                ["key"] = key, ["bambu_key"] = card.Tip?.BambuKey, ["open"] = ToolTip.GetIsOpen(label),
                ["texts"] = new JsonArray(card.GetLogicalDescendants().OfType<TextBlock>().Select(t => (JsonNode?)(t.Text ?? "")).ToArray()),
                ["image"] = card.GetLogicalDescendants().OfType<Image>().FirstOrDefault()?.Tag as string,
            };
            if (c.Arg("screenshot") is { } shot)
            {
                string path;
                try { path = Path.GetFullPath(shot); }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return CliContext.Usage("screenshot: " + ex.Message); }
                var popups = TopLevel.GetTopLevel(card) is { } top && top != w.CliShownWindow ? new[] { top } : [];
                var saved = WindowCapture.SaveWithPopups(w.CliShownWindow, popups, path);
                if (!saved.IsSuccess) return CliContext.Failed(new KernelResult(saved.ErrorCode, saved.Message));
                reply["screenshot"] = path;
            }
            return CliContext.Ok(reply);
        }
        finally { ToolTip.SetIsOpen(label, false); }
    }

    /// <summary>The label of the row whose editor is Parameter_<paramref name="key"/>, visiting the parameter pages in turn (unbuilt
    /// pages).</summary>
    private static async Task<TextBlock?> FindLabel(CliContext c, MainWindow w, string key)
    {
        TextBlock? Visible() => c.Host.CliRoots(w).Append(w).SelectMany(r => r.GetLogicalDescendants().OfType<Control>())
            .FirstOrDefault(x => (x.Name == "Parameter_" + key || x.Name == "TcoSwitch_" + key) && x.IsEffectivelyVisible && x.GetVisualRoot() is not null)?.Parent is Panel { Children.Count: > 0 } row
            && row.Children[0] is TextBlock label ? label : null;
        if (Visible() is { } found) return found;
        foreach (var tabs in c.Host.CliRoots(w).Append(w).SelectMany(r => r.GetLogicalDescendants().OfType<TabControl>()).Where(x => x.Name is "ParameterTabs" or "FilamentParameterTabs").Distinct().ToArray())
            foreach (var page in tabs.Items.OfType<TabItem>().Where(x => x.IsEnabled).ToArray())
            {
                tabs.SelectedItem = page;
                await ContextMenuCommands.Settle();
                if (Visible() is { } label) return label;
            }
        return null;
    }
}
