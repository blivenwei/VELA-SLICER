using System.Text.Json.Nodes;
using Vela.Contracts;
using Vela.Desktop.Plugins;
namespace Vela.Desktop.Cli;

/// <summary>Test a plugin package the way a user installs it: the same two steps as the plugin manager's "Install plugin from disk…"
/// (check the zip, including the 200 MB / 5000 files limits, then install) without the file picker and the confirmation card.
/// Isolated instances only.</summary>
internal static class PluginInstallCommands
{
    [CliCommand("plugin", Name = "install", Description = "Test only: install a plugin package (.zip) like the plugin manager's "
        + "\"Install plugin from disk…\": the same check (size and file limits, plugin.json, dependencies) and the same install, "
        + "without the file picker and the confirmation card. A package the check refuses is reported with the reason. "
        + "Isolated instances only.", Tags = ["test", "mutating"])]
    [CliArg("path", "The plugin package (.zip).", Required = true)]
    private static async Task<CliReply> Install(CliContext c)
    {
        if (!DeviceCommands.IsolatedInstance)
            return CliContext.Refused(ErrorCode.Unsupported, "owner_instance", "plugin.install runs on isolated instances only.");
        if (PluginHost.Current is not { } host) return CliContext.Failed(ErrorCode.InvalidArgument, "no_plugins", "Plugins are not running.");
        var path = Path.GetFullPath(c.Arg("path")!);
        var candidate = await host.InspectAsync(path, CancellationToken.None);
        if (!candidate.CanInstall)
        {
            PluginHost.Discard(candidate);
            return CliContext.Refused(candidate.Check.ErrorCode, "refused", candidate.Check.Message ?? "The package was refused.",
                new JsonObject { ["path"] = path });
        }
        var id = candidate.Manifest!.Id;
        var version = candidate.Manifest.Version;
        var result = await host.InstallAsync(candidate);
        if (!result.IsSuccess) return CliContext.Failed(result, "install_failed");
        return CliContext.Ok(new JsonObject
        {
            ["id"] = id, ["version"] = version, ["update"] = candidate.IsUpdate,
            ["restart"] = result.Message == PluginHost.RestartMessage,
        });
    }
}
