using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Vela.Contracts;
namespace Vela.Desktop.Cli;

/// <summary>The search behind the magnifier of the process preset.</summary>
internal static class ParameterSearchCommands
{
    [CliCommand("ui", Name = "param_search", Description = "Test only: the parameter search of the process preset like the user: click the magnifier, type --text, "
        + "list the results it shows; --pick N then clicks result N (0-based), which shows the parameter on its page, else the search is closed again. "
        + "Refused on the owner's instance unless --allow-owner-instance.", Tags = ["test"])]
    [CliArg("text", "The text to type (empty: list everything).")]
    [CliArg("pick", "Click this result (0-based).")]
    [CliArg("allow_owner_instance", "Allow this on an instance slicer-cli did not start.", Flag = true)]
    private static async Task<CliReply> ParamSearch(CliContext c)
    {
        if (!DeviceCommands.IsolatedInstance && !c.Flag("allow_owner_instance"))
            return CliContext.Refused(ErrorCode.Unsupported, "owner_instance", "ui.param_search runs on isolated instances only (or give --allow-owner-instance).");
        var (window, error) = c.Workspace();
        if (error is not null) return error;
        if (CliContext.Admit(window!) is { } refused) return refused;
        var w = window!;
        w.OpenParameterSearch();
        await ContextMenuCommands.Settle();
        var box = c.Host.CliRoots(w).Append(w).SelectMany(r => r.GetVisualDescendants().OfType<TextBox>()).FirstOrDefault(x => x.Name == "ParameterSearchBox" && x.IsEffectivelyVisible);
        if (box is null) return CliContext.Failed(ErrorCode.InvalidArgument, "not_found", "The parameter search did not open (no parameters loaded, or the process card is folded).");
        box.Text = c.Arg("text") ?? "";
        await ContextMenuCommands.Settle();
        var results = w.ParameterSearchResults;
        var reply = new JsonObject { ["results"] = new JsonArray(results.Select(r => (JsonNode?)new JsonObject
            { ["key"] = r.Option.Key, ["text"] = r.Option.Text, ["page"] = r.Option.Page, ["score"] = r.Score }).ToArray()) };
        if (c.Arg("pick") is not { } pick) { w.CloseParameterSearch(); return CliContext.Ok(reply); }
        if (!int.TryParse(pick, out var index) || index < 0 || index >= results.Count) { w.CloseParameterSearch(); return CliContext.Usage("--pick is a result number."); }
        await w.JumpToParameterAsync(results[index].Option);
        await ContextMenuCommands.Settle();
        reply["picked"] = results[index].Option.Key;
        return CliContext.Ok(reply);
    }
}
