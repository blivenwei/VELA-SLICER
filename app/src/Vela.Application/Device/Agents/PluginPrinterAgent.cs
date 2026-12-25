using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Vela.Application.Device.Camera;
using Vela.Application.Upload;
using Vela.Contracts;

namespace Vela.Application.Device.Agents;

// Printer agents provided by plugins, as upstream OrcaSlicer 2.5's Python printer agents: the plugin declares the agent
// (plugin.json component "printer-agent") and implements it in Python; the app registers it while the plugin is loaded and
// drives it through a channel. Only what LAN read-only use needs: start (discovery), a printer list pushed by the plugin,
// connect with a credential, a status push, disconnect, stop and setup actions.

public static class PluginAgentCapabilityNames
{
    public const string LanDiscovery = "lan-discovery";
    public const string Status = "status";
    public const string Credential = "credential";

    public static readonly IReadOnlyDictionary<string, PrinterCapabilities> Known = new Dictionary<string, PrinterCapabilities>(StringComparer.Ordinal)
    {
        [LanDiscovery] = PrinterCapabilities.LanDiscovery,
        [Status] = PrinterCapabilities.StatusMonitor,
        [Credential] = PrinterCapabilities.AccessCode,
    };
}

/// <summary>A plugin's agent as plugin.json declares it. <see cref="Section"/> is the device page entry; the credential texts are
/// the prompt's (empty: the app's generic access-code texts). The texts are kept as declared ("@key" or plain) and shown through
/// <paramref name="Localize"/> each time they are read, so a language switch shows them in the new language without reloading
/// the plugin. Without it they show as given.</summary>
public sealed record PluginAgentDeclaration(string AgentId, string PluginId, string PluginVersion, string Name, string Description, string Section,
    PrinterCapabilities Capabilities, string CredentialLabel = "", string CredentialHint = "", string CredentialNote = "", Func<string, string>? Localize = null)
{
    private readonly string name = Name, description = Description, section = Section;
    private readonly string credentialLabel = CredentialLabel, credentialHint = CredentialHint, credentialNote = CredentialNote;

    private string Shown(string text) => Localize is null || text.Length == 0 ? text : Localize(text);

    public string Name { get => Shown(name); init => name = value; }
    public string Description { get => Shown(description); init => description = value; }
    public string Section { get => Shown(section); init => section = value; }
    public string CredentialLabel { get => Shown(credentialLabel); init => credentialLabel = value; }
    public string CredentialHint { get => Shown(credentialHint); init => credentialHint = value; }
    public string CredentialNote { get => Shown(credentialNote); init => credentialNote = value; }

    public string PluginIdentifier => "plugin:" + PluginId;
}

/// <summary>How the app reaches the plugin's agent object (the Python host implements it; tests fake it). Methods: start, stop,
/// connect {printer, credential}, disconnect {printer}, refresh {printer}, action {name}.</summary>
public interface IPluginAgentChannel
{
    Task<KernelResult<JsonNode?>> CallAsync(string method, JsonObject? args, CancellationToken ct);
}

/// <summary>A printer agent a plugin provides (registered with <c>plugin_identifier</c> as upstream). Its capabilities are the
/// declared ones; the Moonraker-shaped factory methods of <see cref="IPrinterAgent"/> are not offered (they throw
/// <see cref="NotSupportedException"/>): everything goes through <see cref="Session"/>. <see cref="Discovery"/> is null on
/// purpose: the registry's combined LAN scan feeds the Moonraker printer address dialog.</summary>
public sealed class PluginPrinterAgent : IPrinterAgent
{
    /// <param name="connectionsWithheld">Null: this process's rule (see <see cref="PluginPrinterSession.ConnectionsWithheld"/>).</param>
    public PluginPrinterAgent(PluginAgentDeclaration declaration, IPluginAgentChannel channel, PrinterCredentialStore credentials, bool? connectionsWithheld = null)
    {
        Declaration = declaration;
        Info = new PrinterAgentInfo(declaration.AgentId, declaration.Name, declaration.PluginVersion, declaration.Description) { PluginIdentifier = declaration.PluginIdentifier };
        Session = new PluginPrinterSession(declaration, channel, credentials, connectionsWithheld);
    }

    public PluginAgentDeclaration Declaration { get; }
    public PluginPrinterSession Session { get; }
    public PrinterAgentInfo Info { get; }
    public PrinterCapabilities Capabilities => Declaration.Capabilities;
    public IPrinterDiscovery? Discovery => null;

    public Task<KernelResult<string>> ProbeAsync(PrinterAddress address, CancellationToken ct = default) =>
        Task.FromResult(new KernelResult<string>(ErrorCode.Unsupported, null, "Printers of a plugin agent are connected from the device page."));

    private NotSupportedException Unsupported(string what) => new("The plugin printer agent " + Declaration.AgentId + " does not support " + what + ".");
    public IPrinterMonitor CreateMonitor(PrinterAddress address, PrinterMonitorOptions? options = null) => throw Unsupported("the Moonraker status monitor");
    public IDeviceCommandController CreateController(IPrinterMonitor monitor) => throw Unsupported("printer commands");
    public CameraEndpoint ResolveCamera(PrinterAddress address, ImmutableArray<WebcamInfo> webcams) => throw Unsupported("the camera");
    public ICameraFeed CreateCamera(CameraEndpoint endpoint) => throw Unsupported("the camera");
    public ILivePrintFeed CreateLiveFeed(PrinterAddress address) => throw Unsupported("the live print feed");
    public ILivePrintFileLookup CreateFileLookup(PrinterAddress address) => throw Unsupported("file lookup");
    public IDeviceStorageReader CreateStorageReader(PrinterAddress address) => throw Unsupported("printer storage");
    public IDeviceStorageEditor CreateStorageEditor(PrinterAddress address) => throw Unsupported("printer storage");
    public IPrintStartChannel CreatePrintStartChannel(PrinterAddress address) => throw Unsupported("starting prints");
}
