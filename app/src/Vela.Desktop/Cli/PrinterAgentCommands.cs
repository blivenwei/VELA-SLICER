using System.Text.Json.Nodes;
using Vela.Application.Device.Agents;
using Vela.Contracts;
namespace Vela.Desktop.Cli;

/// <summary>Printer agents provided by plugins (read-only). Nothing here sends a command, file or print to a printer; an action that
/// asks the user needs --yes.</summary>
internal static class PrinterAgentCommands
{
    [CliCommand("agent", Description = "Printer agents: built-in and plugin-provided (id, name, plugin, capabilities, state). Starts nothing.", Tags = ["read"])]
    private static Task<CliReply> List(CliContext c)
    {
        var (window, error) = c.Workspace();
        if (error is not null) return Task.FromResult(error);
        var registry = window!.PluginAgentRegistry;
        return Task.FromResult(CliContext.Ok(new JsonObject
        {
            ["default"] = registry.DefaultAgentId,
            ["agents"] = new JsonArray(registry.Registered.Select(i => (JsonNode?)new JsonObject
            {
                ["id"] = i.Id, ["name"] = i.DisplayName, ["version"] = i.Version, ["plugin"] = i.PluginIdentifier,
                ["capabilities"] = registry.TryGet(i.Id)?.Capabilities.ToString(),
                ["state"] = (registry.TryGet(i.Id) as PluginPrinterAgent)?.Session.State.ToString(),
            }).ToArray()),
        }));
    }

    [CliCommand("agent", Description = "A plugin agent's state: setup texts, printers found by its discovery, connected printer and its read-only status. Starts nothing.", Tags = ["read"])]
    [CliArg("agent", "The agent id (agent.list).", Required = true)]
    private static Task<CliReply> Status(CliContext c)
    {
        var (window, error) = c.Workspace();
        if (error is not null) return Task.FromResult(error);
        if (window!.PluginAgentRegistry.TryGet(c.Arg("agent")) is not PluginPrinterAgent agent)
            return Task.FromResult(CliContext.Refused(ErrorCode.InvalidArgument, "agent", "No plugin printer agent " + c.Arg("agent") + " is registered."));
        var session = agent.Session;
        var s = session.Status;
        return Task.FromResult(CliContext.Ok(new JsonObject
        {
            ["state"] = session.State.ToString(),
            ["error"] = session.Error,
            ["setup"] = new JsonObject
            {
                ["title"] = session.Setup.Title, ["detail"] = session.Setup.Detail, ["info"] = session.Setup.Info,
                ["actions"] = new JsonArray(session.Setup.Actions.Select(a => (JsonNode?)new JsonObject { ["id"] = a.Id, ["label"] = a.Label }).ToArray()),
            },
            ["printers"] = new JsonArray(session.Printers.Select(p => (JsonNode?)new JsonObject
                { ["id"] = p.Id, ["name"] = p.Name, ["model"] = p.Model, ["address"] = p.Address, ["detail"] = p.Detail }).ToArray()),
            ["connection"] = session.Connection.ToString(),
            ["connected"] = session.Connected?.Id,
            ["status"] = new JsonObject
            {
                ["job"] = s.JobState, ["name"] = s.JobName, ["percent"] = s.Percent, ["remaining_min"] = s.RemainingMinutes, ["layer"] = s.Layer, ["layers"] = s.TotalLayers,
                ["firmware"] = s.Firmware,
                ["temperatures"] = new JsonArray(s.Temperatures.Select(t => (JsonNode?)new JsonObject { ["key"] = t.Key, ["current"] = t.Current, ["target"] = t.Target }).ToArray()),
                ["slots"] = new JsonArray(s.Slots.Select(t => (JsonNode?)new JsonObject
                    { ["label"] = t.Label, ["material"] = t.Material, ["name"] = t.Name, ["color"] = t.ColorHex, ["remain"] = t.RemainPercent, ["active"] = t.Active }).ToArray()),
            },
        }));
    }

    [CliCommand("agent", Description = "Start a plugin agent (as opening its device page section): its discovery listens for printers.", Tags = ["read", "long"])]
    [CliArg("agent", "The agent id.", Required = true)]
    private static async Task<CliReply> Start(CliContext c)
    {
        var (window, error) = c.Workspace();
        if (error is not null) return error;
        var id = c.Arg("agent") ?? "";
        if (window!.PluginAgentRegistry.TryGet(id) is not PluginPrinterAgent agent)
            return CliContext.Refused(ErrorCode.InvalidArgument, "agent", "No plugin printer agent " + id + " is registered.");
        await window.CliStartAgentAsync(id);
        return CliContext.Ok(new JsonObject { ["state"] = agent.Session.State.ToString(), ["title"] = agent.Session.Setup.Title });
    }

    [CliCommand("agent", Description = "Run a setup action a plugin agent offers (e.g. installing a component it needs). Needs --yes "
        + "when the action asks the user (that question is answered yes).", Tags = ["mutating", "long"])]
    [CliArg("agent", "The agent id.", Required = true)]
    [CliArg("name", "The action id (agent.status lists them).", Required = true)]
    [CliArg("yes", "Answer the action's questions with yes.", Flag = true)]
    private static async Task<CliReply> Action(CliContext c)
    {
        var (window, error) = c.Workspace();
        if (error is not null) return error;
        var id = c.Arg("agent") ?? "";
        if (window!.PluginAgentRegistry.TryGet(id) is not PluginPrinterAgent agent)
            return CliContext.Refused(ErrorCode.InvalidArgument, "agent", "No plugin printer agent " + id + " is registered.");
        if (!c.Flag("yes")) return CliContext.Refused(ErrorCode.InvalidArgument, "yes", "Add --yes: the action may ask before it changes anything.");
        await window.CliRunAgentActionAsync(id, c.Arg("name") ?? "");
        return CliContext.Ok(new JsonObject { ["state"] = agent.Session.State.ToString(), ["title"] = agent.Session.Setup.Title, ["info"] = agent.Session.Setup.Info });
    }
}
