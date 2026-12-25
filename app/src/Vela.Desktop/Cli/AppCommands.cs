using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Vela.Application;
using Vela.Application.Tco;
using Vela.Contracts;
namespace Vela.Desktop.Cli;

/// <summary>Group app: what is running, which build, quit.</summary>
internal static class AppCommands
{
    [CliCommand("app", Description = "List the commands (all, or one group) with their arguments and tags.", Tags = ["read"])]
    [CliArg("group", "Only this group.", Positional = true)]
    private static Task<CliReply> Commands(CliContext c)
    {
        var group = c.Arg("group");
        var list = new JsonArray();
        foreach (var command in CliRegistry.All.Values.Where(x => group is null || x.Group == group))
            list.Add(new JsonObject
            {
                ["id"] = command.Id,
                ["description"] = command.Description,
                ["tags"] = new JsonArray(command.Tags.Select(t => (JsonNode?)t).ToArray()),
                ["args"] = new JsonArray(command.Args.Select(a => (JsonNode?)new JsonObject
                {
                    ["name"] = a.Name, ["description"] = a.Description, ["required"] = a.Required, ["positional"] = a.Positional, ["flag"] = a.Flag,
                }).ToArray()),
            });
        if (group is not null && list.Count == 0) return Task.FromResult(CliContext.Usage("Unknown group " + group + "."));
        return Task.FromResult(CliContext.Ok(new JsonObject { ["commands"] = list }));
    }

    [CliCommand("app", Description = "State of every project tab: busy, open dialog, tool, tab, project, plates and their slice state. "
        + "Also whether the app is a test instance and whether it may reach real printers.", Tags = ["read"])]
    private static Task<CliReply> Status(CliContext c)
    {
        var dialog = CliContext.OpenDialog();
        var sessions = new JsonArray(c.Host.Windows.Select(w => (JsonNode?)w.CliStatus()).ToArray());
        return Task.FromResult(CliContext.Ok(StatusReply(c.Host.ActiveWorkspace?.WorkspaceSessionId.ToString(), dialog is null ? null : CliContext.DialogName(dialog), sessions,
            Vela.Application.Upload.RealPrinterAccess.TestInstance, Vela.Application.Upload.RealPrinterAccess.Withheld)));
    }

    /// <summary><c>test_instance</c>: the process was started with VELA_TEST_NO_ACTIVATE=1 (as <c>slicer-cli instance start</c> does).
    /// <c>real_printer</c>: it may reach real printers, which is false only in a test instance started without
    /// <c>--real-printer</c> (D-AUT-001 20.7). A session that drives an instance checks both before its first other command.</summary>
    internal static JsonObject StatusReply(string? activeSession, string? dialog, JsonArray sessions, bool testInstance, bool realPrintersWithheld) => new()
    {
        ["active_session"] = activeSession,
        ["dialog"] = dialog,
        ["sessions"] = sessions,
        ["data_root"] = DataRoot.Root,
        ["pid"] = Environment.ProcessId,
        ["test_instance"] = testInstance,
        ["real_printer"] = !realPrintersWithheld,
    };

    [CliCommand("app", Description = "App build, engine build, message table hash and the validator versions the app accepts.", Tags = ["read"])]
    private static Task<CliReply> Version(CliContext c)
    {
        var deployment = ProductRelease.DeploymentDirectory;
        var engine = Path.Combine(deployment, "slicecore");
        string? build = null, messagesSha = null;
        try
        {
            var buildFile = Path.Combine(engine, "BUILD.txt");
            if (File.Exists(buildFile)) build = File.ReadAllText(buildFile);
            var messages = Path.Combine(engine, "assets", "i18n", "messages.json");
            if (File.Exists(messages)) messagesSha = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(messages)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { build ??= "unreadable: " + ex.Message; }
        var release = ProductRelease.Current;
        return Task.FromResult(CliContext.Ok(new JsonObject
        {
            ["app"] = ProductRelease.DisplayVersion,
            ["app_assembly"] = ProductRelease.AssemblyVersion,
            ["release"] = release is null ? null : new JsonObject { ["version"] = release.Version, ["csharp_commit"] = release.CSharpCommit, ["core"] = release.Core,
                ["engine_commit"] = release.EngineCommit },
            ["deployment"] = deployment,
            ["engine_build"] = build,
            ["engine_messages_sha256"] = messagesSha,
            ["accepted_validator_versions"] = new JsonArray(SliceCoreFileValidationProvider.AcceptedVersions
                .OrderBy(v => v.ValidatorVersion).Select(v => (JsonNode?)(v.ValidatorVersion + "/" + v.RulesVersion)).ToArray()),
        }));
    }

    [CliCommand("app", Description = "Close the app like its close button, only when nothing is busy, no dialog is open and nothing is unsaved.",
        Tags = ["destructive"])]
    [CliArg("if_idle", "Required: quit only when idle (there is no other mode).", Flag = true, Required = true)]
    private static async Task<CliReply> Quit(CliContext c)
    {
        if (CliContext.OpenDialog() is { } dialog)
            return CliContext.Refused(ErrorCode.Busy, "blocked_by_dialog", "A dialog is open: " + CliContext.DialogName(dialog) + ".");
        if (c.Host.Windows.FirstOrDefault(w => w.CliBusy) is { } busy) return CliContext.Busy("Session " + busy.WorkspaceSessionId + " is busy.");
        if (c.Host.Windows.FirstOrDefault(w => w.CliEditor.Document.SaveState.IsDirty) is { } dirty)
            return CliContext.Refused(ErrorCode.Busy, "needs_answer", "Session " + dirty.WorkspaceSessionId + " has unsaved changes; close it with project.close --save or --discard first.");
        if (c.Host.Windows.FirstOrDefault(w => w.CliHasOwnerEdits) is { } edited)
            return CliContext.Refused(ErrorCode.Cancelled, "pending_edits", "Session " + edited.WorkspaceSessionId
                + " has values typed but not submitted, or text-tool changes not generated; they are the owner's: finish them in the app first.");
        if (Avalonia.Application.Current is not App app) return CliContext.Failed(new KernelResult(ErrorCode.InternalError, "No app."));
        var closed = await app.RequestQuitFromCommandAsync();
        return closed.IsSuccess ? CliContext.Ok(new JsonObject { ["quitting"] = true }) : CliContext.Failed(closed);
    }
}
