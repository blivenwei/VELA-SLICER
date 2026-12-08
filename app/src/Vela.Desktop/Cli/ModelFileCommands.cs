using System.Text.Json.Nodes;
using Vela.Contracts;
namespace Vela.Desktop.Cli;

/// <summary>The open-file dialogs of replace / reload and the export dialogs of "Export as one STL..." / "Export as STLs..." are system
/// dialogs the command line cannot press; this answers the next one, then ui.context --choose ContextMenu_export_as_one_stl runs the
/// menu row as the user does.</summary>
internal static class ModelFileCommands
{
    [CliCommand("ui", Name = "answer_export", Description = "Test only: the next STL export dialog (save file or choose folder) answers this path "
        + "instead of opening. Refused on the owner's instance unless --allow-owner-instance.", Tags = ["test"])]
    [CliArg("path", "The .stl file (Export as one STL...) or the folder (Export as STLs...).", Positional = true, Required = true)]
    [CliArg("allow_owner_instance", "Allow this on an instance slicer-cli did not start.", Flag = true)]
    private static Task<CliReply> AnswerExport(CliContext c)
    {
        if (!DeviceCommands.IsolatedInstance && !c.Flag("allow_owner_instance"))
            return Task.FromResult(CliContext.Refused(ErrorCode.Unsupported, "owner_instance", "ui.answer_export runs on isolated instances only (or give --allow-owner-instance)."));
        var (window, error) = c.Workspace();
        if (error is not null) return Task.FromResult(error);
        string path;
        try { path = Path.GetFullPath(c.Arg("path")!); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return Task.FromResult(CliContext.Usage("path: " + ex.Message)); }
        window!.NextExportAnswer = path;
        return Task.FromResult(CliContext.Ok(new JsonObject { ["answer"] = path }));
    }

    [CliCommand("ui", Name = "export_wait", Description = "Test only: wait for the STL export started from the menu and reply with its files.", Tags = ["test"])]
    [CliArg("path", "The file or folder the export wrote to.", Positional = true, Required = true)]
    private static async Task<CliReply> ExportWait(CliContext c)
    {
        var (window, error) = c.Workspace();
        if (error is not null) return error;
        if (window!.ModelFileOperation is { } running) await running;
        var path = Path.GetFullPath(c.Arg("path")!);
        var files = Directory.Exists(path) ? Directory.GetFiles(path, "*.stl").Order(StringComparer.Ordinal).ToArray() : File.Exists(path) ? [path] : [];
        return CliContext.Ok(new JsonObject
        {
            ["files"] = new JsonArray(files.Select(f => (JsonNode?)new JsonObject { ["path"] = f, ["bytes"] = new FileInfo(f).Length }).ToArray()),
        });
    }

    [CliCommand("ui", Name = "answer_model_file", Description = "Test only: the next open-file dialog of Replace with STL / Reload from disk answers this "
        + "path (an empty path cancels). Several calls queue answers in order. Refused on the owner's instance unless --allow-owner-instance.", Tags = ["test"])]
    [CliArg("path", "The model file to answer with, or \"\" to cancel the dialog.", Positional = true, Required = true)]
    [CliArg("allow_owner_instance", "Allow this on an instance slicer-cli did not start.", Flag = true)]
    private static Task<CliReply> AnswerModelFile(CliContext c)
    {
        if (!DeviceCommands.IsolatedInstance && !c.Flag("allow_owner_instance"))
            return Task.FromResult(CliContext.Refused(ErrorCode.Unsupported, "owner_instance", "ui.answer_model_file runs on isolated instances only (or give --allow-owner-instance)."));
        var (window, error) = c.Workspace();
        if (error is not null) return Task.FromResult(error);
        var raw = c.Arg("path") ?? "";
        string path;
        try { path = raw.Length == 0 ? "" : Path.GetFullPath(raw); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return Task.FromResult(CliContext.Usage("path: " + ex.Message)); }
        window!.NextModelFileAnswers.Enqueue(path);
        return Task.FromResult(CliContext.Ok(new JsonObject { ["answer"] = path, ["queued"] = window.NextModelFileAnswers.Count }));
    }

    [CliCommand("ui", Name = "drop", Description = "Test only: drop model files onto the 3D view like dragging them from Explorer (an empty scene "
        + "opens them in this tab, a scene with a model asks Add / Replace / Open in new tab / Cancel). Replies at once; the prompt shows as "
        + "for the user (ui.dialog_answer answers it). Refused on the owner's instance unless --allow-owner-instance.", Tags = ["test"])]
    [CliArg("path", "The model file(s), separated by ';'.", Positional = true, Required = true)]
    [CliArg("allow_owner_instance", "Allow this on an instance slicer-cli did not start.", Flag = true)]
    private static Task<CliReply> Drop(CliContext c)
    {
        if (!DeviceCommands.IsolatedInstance && !c.Flag("allow_owner_instance"))
            return Task.FromResult(CliContext.Refused(ErrorCode.Unsupported, "owner_instance", "ui.drop runs on isolated instances only (or give --allow-owner-instance)."));
        var (window, error) = c.Workspace();
        if (error is not null) return Task.FromResult(error);
        if (CliContext.Admit(window!) is { } refused) return Task.FromResult(refused);
        string[] paths;
        try { paths = c.Arg("path")!.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Path.GetFullPath).ToArray(); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return Task.FromResult(CliContext.Usage("path: " + ex.Message)); }
        var accepted = MainWindow.DroppableModelPaths(paths);
        if (accepted.Count == 0) return Task.FromResult(CliContext.Usage("No droppable model file."));
        CliCall.Detached(() => window!.StartDrop(accepted));
        return Task.FromResult(CliContext.Ok(new JsonObject { ["dropped"] = new JsonArray(accepted.Select(p => (JsonNode?)p).ToArray()) }));
    }

    [CliCommand("ui", Name = "model_file_wait", Description = "Test only: wait for the replace / reload / export / Fix model started from a menu to finish. "
        + "Replies with the last Fix model notification text (repair_notice).", Tags = ["test"])]
    private static async Task<CliReply> ModelFileWait(CliContext c)
    {
        var (window, error) = c.Workspace();
        if (error is not null) return error;
        if (window!.ModelFileOperation is { } running) await running;
        return CliContext.Ok(new JsonObject { ["done"] = true, ["repair_notice"] = window.LastRepairNotice });
    }
}
