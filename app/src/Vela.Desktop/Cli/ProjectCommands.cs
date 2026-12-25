using System.Text.Json.Nodes;
using Vela.Contracts;
namespace Vela.Desktop.Cli;

/// <summary>Group project: open, select, close, save through the menu's and the tab's own entries.</summary>
internal static class ProjectCommands
{
    [CliCommand("project", Description = "Open a project or model like File > Open (a project opens in its own tab). Replies with the tab it is shown in.",
        Tags = ["mutating"])]
    [CliArg("path", "The file (.3mf, .stl, ...).", Positional = true, Required = true)]
    [CliArg("as", "project (default) | geometry: open the project, or import only its geometry into this tab.")]
    private static async Task<CliReply> Open(CliContext c)
    {
        var (window, error) = c.Workspace();
        if (error is not null) return error;
        string path;
        try { path = Path.GetFullPath(c.Arg("path")!); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return CliContext.Usage("path: " + ex.Message); }
        if (!File.Exists(path)) return CliContext.Failed(ErrorCode.InvalidArgument, "not_found", "No file " + path + ".");
        var intent = c.Arg("as") switch
        {
            null or "project" => ProjectOpenIntent.OpenProject,
            "geometry" => ProjectOpenIntent.ImportGeometry,
            _ => (ProjectOpenIntent?)null,
        };
        if (intent is null) return CliContext.Usage("--as is project or geometry.");
        if (CliCall.Current is { } call)
            call.Answers.TryAdd("ProjectImportChoiceDialog", intent == ProjectOpenIntent.OpenProject ? "ProjectImportOpenAsProject" : "ProjectImportGeometryOnly");
        if (CliContext.Admit(window!) is { } refused) return refused;
        var replacesEmpty = window!.CliEditor.Document.Snapshot().Geometry is null && !window.CliEditor.Document.SaveState.IsDirty;
        var result = await window.OpenFromUserAsync(() => Task.FromResult<string?>(path), intent.Value, ProjectOpenOrigin.Menu);
        if (!result.IsSuccess) return CliContext.Failed(result);
        var shown = c.Host.ActiveWorkspace ?? window;
        // The reply comes when the project is ready to work on: the open's follow-ups (sidebar, presets, replacing an
        // untouched empty tab) have ended.
        if (replacesEmpty && shown != window)
            for (var waited = 0; waited < 300 && c.Host.Windows.Contains(window) && !CliHost.Stopping.IsCompleted; waited++) await Task.Delay(100);
        await shown.CliSettleAsync(TimeSpan.FromSeconds(60));
        var info = shown.CliProjectInfo();
        if (!string.IsNullOrWhiteSpace(result.Message)) info["message"] = result.Message;
        return CliContext.Ok(info);
    }

    [CliCommand("project", Description = "Make a project tab the one in front, like clicking its tab; --session names the tab (slicer-cli status "
        + "lists the tabs). Refused where the click does nothing: a dialog or another window of the app is open, or a tab is closing. "
        + "The app's window is not brought to the front of the desktop. Replies with every tab (\"sessions\", each with \"active\"), "
        + "the tab in front (\"active_session\"), the one in front before (\"previous_session\") and \"changed\".", Tags = ["mutating"])]
    private static async Task<CliReply> Select(CliContext c)
    {
        if (c.Arg("session") is null) return CliContext.Usage("Give --session <id> of the tab to put in front (slicer-cli status lists the tabs).");
        var (window, error) = c.Workspace();
        if (error is not null) return error;
        // Where the user's click on the tab does nothing, the command is refused and says what is in the way. A busy project does
        // not stop the click, so it does not stop the command either.
        if (CliContext.OpenDialog() is { } dialog)
            return CliContext.Refused(ErrorCode.Busy, "blocked_by_dialog", "A dialog is open: " + CliContext.DialogName(dialog) + ".",
                new JsonObject { ["dialog"] = CliContext.DialogName(dialog) });
        if (c.Host.CliNavigationBlocker is { } owned)
            return CliContext.Refused(ErrorCode.Busy, "blocked_by_window", "A window is open: " + CliContext.DialogName(owned)
                + ". Close it first (test instances: slicer-cli ui window --name <name> --close).", new JsonObject { ["window"] = CliContext.DialogName(owned) });
        if (ImageViewerOverlay.On(c.Host.HostWindow) is { } viewer)
            return CliContext.Refused(ErrorCode.Busy, "blocked_by_window", "The picture viewer is open over the tabs. Close it first "
                + "(test instances: slicer-cli ui image_viewer --close).", new JsonObject { ["window"] = viewer.Name });
        var before = c.Host.ActiveWorkspace?.WorkspaceSessionId;
        var shown = await c.Host.CliSelectTabAsync(window!.WorkspaceSessionId);
        if (!shown.IsSuccess) return CliContext.Failed(shown);
        var active = c.Host.ActiveWorkspace?.WorkspaceSessionId;
        var sessions = new JsonArray();
        foreach (var tab in c.Host.Windows)
        {
            var info = tab.CliProjectInfo();
            info["active"] = tab.WorkspaceSessionId == active;
            sessions.Add(info);
        }
        return CliContext.Ok(new JsonObject
        {
            ["active_session"] = active?.ToString(),
            ["previous_session"] = before?.ToString(),
            ["changed"] = active != before,
            ["sessions"] = sessions,
        });
    }

    [CliCommand("project", Description = "Close a project tab like its close button. Unsaved changes need --save or --discard. Closing the last tab quits the app.",
        Tags = ["mutating", "destructive"])]
    [CliArg("save", "Save unsaved changes first (to its project file, or --as).", Flag = true)]
    [CliArg("discard", "Drop unsaved changes.", Flag = true)]
    [CliArg("as", "Where to save when the project has no project file yet.")]
    private static async Task<CliReply> Close(CliContext c)
    {
        var (window, error) = c.Workspace();
        if (error is not null) return error;
        bool save = c.Flag("save"), discard = c.Flag("discard");
        if (save && discard) return CliContext.Usage("Give --save or --discard, not both.");
        var call = CliCall.Current!;
        if (save) call.Answers.TryAdd("UnsavedChangesPrompt", "UnsavedSave");
        if (discard) call.Answers.TryAdd("UnsavedChangesPrompt", "UnsavedDontSave");
        if (c.Arg("as") is { } target) call.SavePath = Path.GetFullPath(target);
        if (CliContext.Admit(window!) is { } refused) return refused;
        // A tab does not close while one of the program window's own windows is open (for example "Output blocked" after a refused
        // export): say which, instead of the bare Busy the close would return.
        if (c.Host.HostWindow?.OwnedWindows.LastOrDefault(w => w.IsVisible) is { } owned)
            return CliContext.Refused(ErrorCode.Busy, "blocked_by_window", "A window is open: " + CliContext.DialogName(owned)
                + ". Close it first (test instances: slicer-cli ui window --name <name> --close).", new JsonObject { ["window"] = CliContext.DialogName(owned) });
        var id = window!.WorkspaceSessionId;
        var last = c.Host.Windows.Count == 1;
        var closed = await c.Host.CliCloseTabAsync(id);
        if (!closed.IsSuccess)
        {
            if (call.NeedsAnswer is null && closed.ErrorCode == ErrorCode.Cancelled && window.CliEditor.Document.SaveState.IsDirty && !save && !discard)
                return CliContext.Refused(ErrorCode.Cancelled, "needs_answer", "The project has unsaved changes: give --save or --discard.");
            return CliContext.Failed(closed);
        }
        return CliContext.Ok(new JsonObject { ["closed"] = id.ToString(), ["app_closing"] = last });
    }

    [CliCommand("project", Description = "Save like File > Save (Ctrl+S), or to another file with --as (Save as).", Tags = ["mutating"])]
    [CliArg("as", "Save as this .3mf file.")]
    private static async Task<CliReply> Save(CliContext c)
    {
        var (window, error) = c.Workspace();
        if (error is not null) return error;
        string? target = null;
        if (c.Arg("as") is { } given)
        {
            try { target = Path.GetFullPath(given); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return CliContext.Usage("--as: " + ex.Message); }
            CliCall.Current!.SavePath = target;
        }
        if (CliContext.Admit(window!) is { } refused) return refused;
        var saved = await window!.SaveFullProjectFromUiAsync(saveAs: target is not null);
        if (!saved.IsSuccess) return CliContext.Failed(saved);
        return CliContext.Ok(window.CliProjectInfo());
    }
}
