using System.Collections.Immutable;
using Vela.Application.Device.Camera;
using Vela.Application.Device.Control;
using Vela.Application.Preview;
using Vela.Application.Upload;
using Vela.Contracts;

namespace Vela.Application.Device.Agents;

// The printer/device layer split as upstream OrcaSlicer 2.5: the device page, live print window, print send flow and filament
// sync talk to these interfaces only; one IPrinterAgent per printer family creates the objects that speak its protocol.

/// <summary>Agent identity (upstream <c>AgentInfo</c> plus <c>plugin_identifier</c>). <see cref="PluginIdentifier"/> is null for
/// agents built into the app; an agent provided by a plugin carries its plugin reference here.</summary>
public sealed record PrinterAgentInfo(string Id, string DisplayName, string Version, string Description)
{
    public string? PluginIdentifier { get; init; }
    public bool IsPlugin => PluginIdentifier is not null;
}

/// <summary>What a printer family supports. The UI may hide what an agent lacks; the built-in Snapmaker U1 agent has every flag
/// the app uses today.</summary>
[Flags]
public enum PrinterCapabilities : long
{
    None = 0,
    StatusMonitor = 1 << 0,
    LiveStatusFeed = 1 << 1,
    Commands = 1 << 2,
    Camera = 1 << 3,
    FileStorage = 1 << 4,
    Upload = 1 << 5,
    StartPrint = 1 << 6,
    FilamentSync = 1 << 7,
    LanDiscovery = 1 << 8,
    /// <summary>Machine motion and tool change parameters read from the printer (D-EST-002).</summary>
    MachineParameters = 1 << 9,
    FlowCalibration = 1 << 10,
    MultiHead = 1 << 11,
    AccessCode = 1 << 12,
    /// <summary>Cloud account binding (placeholder; no agent implements it).</summary>
    CloudBinding = 1 << 13,
}

/// <summary>Status of one printer for the device page. <see cref="DeviceSnapshot"/> is the app's printer-neutral model; an agent
/// fills it from its protocol.</summary>
public interface IPrinterMonitor : IAsyncDisposable
{
    PrinterAddress Address { get; }
    event Action<DeviceSnapshot>? Changed;
    DeviceSnapshot Current { get; }
    TimeSpan PollInterval { get; set; }
    LiveRemainingTimeTracker Tracker { get; }
    void Start();
    void Pause();
    void Resume();
}

/// <summary>Device page commands through the agent's safety gate.</summary>
public interface IDeviceCommandController : IDisposable
{
    PrinterAddress Address { get; }
    event Action<DeviceCommandRecord>? Logged;
    IReadOnlyList<DeviceCommandRecord> Log { get; }
    bool IsSending { get; }
    GateDecision Check(DeviceCommand command);
    Task<DeviceCommandRecord> ExecuteAsync(DeviceCommand command, CancellationToken ct = default);
}

/// <summary>Camera frames.</summary>
public interface ICameraFeed : IAsyncDisposable
{
    CameraEndpoint Endpoint { get; }
    CameraEndpoint ActiveEndpoint { get; }
    event Action<byte[]>? FrameReceived;
    event Action<CameraStatus>? StatusChanged;
    CameraStatus Status { get; }
    IReadOnlyList<string> Diagnostics { get; }
    void Start();
    Task StopAsync();
}

/// <summary>High-rate status for the live print window.</summary>
public interface ILivePrintFeed : IAsyncDisposable
{
    PrinterAddress Address { get; }
    event Action<LivePrintSample, long>? Sampled;
    Action<string>? Log { get; set; }
    void Start();
}

/// <summary>Finds the printing file in the printer's file list.</summary>
public interface ILivePrintFileLookup : IDisposable
{
    PrinterAddress Address { get; }
    Task<GcodeFileEntry?> FindFileAsync(string remoteFileName, CancellationToken ct = default);
    /// <summary>A piece of a G-code file on the printer; null: this printer family cannot read one.</summary>
    Task<byte[]?> ReadPieceAsync(string remoteFileName, long offset, int count, CancellationToken ct = default) => Task.FromResult<byte[]?>(null);
}

/// <summary>Read side of the printer's file storage.</summary>
public interface IDeviceStorageReader : IDisposable
{
    Task<StorageListing?> ListAsync(bool timelapse, CancellationToken ct);
    Task<byte[]?> ThumbnailAsync(GcodeFileEntry file, string root, IReadOnlyList<GcodeFileEntry> files, CancellationToken ct);
}

/// <summary>Download and delete in the printer's file storage.</summary>
public interface IDeviceStorageEditor : IDisposable
{
    Task DownloadAsync(string root, string path, string destination, IProgress<long>? progress, CancellationToken ct);
    Task<StorageDeleteResult> DeleteAsync(string root, IReadOnlyList<string> paths, CancellationToken ct);
}

/// <summary>LAN scan of one printer family.</summary>
public interface IPrinterDiscovery
{
    Task<IReadOnlyList<LanPrinter>> FindAsync(Action<LanPrinter>? found, CancellationToken ct);
}

/// <summary>One printer family. Stateless: it creates the per-printer objects; the shared device runtime owns them (one monitor
/// and one command gate per physical printer).</summary>
public interface IPrinterAgent
{
    PrinterAgentInfo Info { get; }
    PrinterCapabilities Capabilities { get; }
    IPrinterDiscovery? Discovery { get; }
    /// <summary>"Test connection" in the printer address dialog: a short human-readable answer.</summary>
    Task<KernelResult<string>> ProbeAsync(PrinterAddress address, CancellationToken ct = default);
    IPrinterMonitor CreateMonitor(PrinterAddress address, PrinterMonitorOptions? options = null);
    IDeviceCommandController CreateController(IPrinterMonitor monitor);
    CameraEndpoint ResolveCamera(PrinterAddress address, ImmutableArray<WebcamInfo> webcams);
    ICameraFeed CreateCamera(CameraEndpoint endpoint);
    ILivePrintFeed CreateLiveFeed(PrinterAddress address);
    ILivePrintFileLookup CreateFileLookup(PrinterAddress address);
    IDeviceStorageReader CreateStorageReader(PrinterAddress address);
    IDeviceStorageEditor CreateStorageEditor(PrinterAddress address);
    IPrintStartChannel CreatePrintStartChannel(PrinterAddress address);
}
