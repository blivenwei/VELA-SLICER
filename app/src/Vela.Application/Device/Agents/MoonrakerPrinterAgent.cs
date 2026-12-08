using System.Collections.Immutable;
using Vela.Application.Device.Camera;
using Vela.Application.Device.Control;
using Vela.Application.Upload;
using Vela.Contracts;

namespace Vela.Application.Device.Agents;

/// <summary>Klipper/Moonraker protocol base (as upstream MoonrakerPrinterAgent). Creates the existing Moonraker classes
/// unchanged: the read-only client behind <see cref="PrinterMonitor"/>, the <see cref="DeviceCommandGate"/> behind
/// <see cref="DeviceController"/>, the whitelisted websocket RPC of the camera, live feed and print start. Not registered on its
/// own: every method here carries Snapmaker U1 semantics (print_task_config, AUTO_FEEDING, start_local_print), so only
/// <see cref="SnapmakerU1PrinterAgent"/> is offered.</summary>
public abstract class MoonrakerPrinterAgent : IPrinterAgent
{
    public abstract PrinterAgentInfo Info { get; }
    public abstract PrinterCapabilities Capabilities { get; }
    public virtual IPrinterDiscovery? Discovery => null;

    public virtual Task<KernelResult<string>> ProbeAsync(PrinterAddress address, CancellationToken ct = default) =>
        MoonrakerConnectionProbe.ProbeAsync(address, ct);

    public virtual IPrinterMonitor CreateMonitor(PrinterAddress address, PrinterMonitorOptions? options = null) => new PrinterMonitor(address, options);

    public virtual IDeviceCommandController CreateController(IPrinterMonitor monitor)
    {
        ArgumentNullException.ThrowIfNull(monitor);
        return new DeviceController(monitor.Address, () => monitor.Current);
    }

    public virtual CameraEndpoint ResolveCamera(PrinterAddress address, ImmutableArray<WebcamInfo> webcams) => CameraEndpoint.Resolve(address, webcams);
    public virtual ICameraFeed CreateCamera(CameraEndpoint endpoint) => new CameraStream(endpoint);
    public virtual ILivePrintFeed CreateLiveFeed(PrinterAddress address) => new LivePrintSubscription(address);
    public virtual ILivePrintFileLookup CreateFileLookup(PrinterAddress address) => new LivePrintFileList(address);
    public virtual IDeviceStorageReader CreateStorageReader(PrinterAddress address) => new DeviceStorageReader(address);
    public virtual IDeviceStorageEditor CreateStorageEditor(PrinterAddress address) => new DeviceStorageEditor(address);
    public virtual IPrintStartChannel CreatePrintStartChannel(PrinterAddress address) => new PrintStartChannel(address);
}

/// <summary>Snapmaker U1 (upstream's generic Snapmaker agent has id "snapmaker"). Our id is "snapmaker-u1": the device layer
/// assumes the U1's four heads, feeders, tool change and firmware macros, which the generic agent does not.</summary>
public sealed class SnapmakerU1PrinterAgent : MoonrakerPrinterAgent
{
    public const string AgentId = "snapmaker-u1";
    public const string AgentVersion = "1.0.0";
    public static PrinterAgentInfo InfoStatic { get; } = new(AgentId, "Snapmaker U1", AgentVersion, "Snapmaker U1 printer agent (Moonraker)");
    private static readonly IPrinterDiscovery LanScan = new SnapmakerLanDiscovery();

    public override PrinterAgentInfo Info => InfoStatic;
    public override PrinterCapabilities Capabilities =>
        PrinterCapabilities.StatusMonitor | PrinterCapabilities.LiveStatusFeed | PrinterCapabilities.Commands | PrinterCapabilities.Camera
        | PrinterCapabilities.FileStorage | PrinterCapabilities.Upload | PrinterCapabilities.StartPrint | PrinterCapabilities.FilamentSync
        | PrinterCapabilities.LanDiscovery | PrinterCapabilities.MachineParameters | PrinterCapabilities.FlowCalibration
        | PrinterCapabilities.MultiHead | PrinterCapabilities.AccessCode;
    public override IPrinterDiscovery? Discovery => LanScan;
}

public sealed class SnapmakerLanDiscovery : IPrinterDiscovery
{
    public Task<IReadOnlyList<LanPrinter>> FindAsync(Action<LanPrinter>? found, CancellationToken ct) => LanPrinterDiscovery.FindAsync(found, ct);
}
