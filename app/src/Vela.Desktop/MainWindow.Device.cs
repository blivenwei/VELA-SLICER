using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Vela.Application.Device;
using Vela.Application.Device.Agents;
using Vela.Application.Device.Camera;
using Vela.Application.Device.Control;
using Vela.Application.Upload;
using Vela.Contracts;
using Vela.Desktop.Device;
namespace Vela.Desktop;

/// <summary>"Device" notebook tab: printer status, camera and F7 remaining time (see <see cref="PrinterMonitor"/>).
/// The page covers the Prepare/Preview area while selected. Polling starts the first time the tab is opened and continues
/// (slower) while it is hidden, so remaining-time samples are recorded for the whole print. The camera streams only while the
/// page shows the status section and the video is not paused. Commands go through one <see cref="DeviceController"/> per
/// printer, whose gate re-checks each one against the newest status; stop and load/unload ask for a confirmation first.</summary>
public sealed partial class MainWindow
{
    internal TimeSpan DeviceVisiblePollInterval { get; set; } = TimeSpan.FromSeconds(1);
    internal TimeSpan DeviceHiddenPollInterval { get; set; } = TimeSpan.FromSeconds(5);
    private Button? deviceTab;
    private ContentControl? deviceHost;
    private DevicePage? devicePage;
    private IPrinterMonitor? deviceMonitor;
    private IDeviceCommandController? deviceController;
    private DesktopDeviceRuntime.Connection? sharedDevice;
    private readonly Guid deviceObserverId = Guid.NewGuid();
    private Action<DeviceSnapshot>? deviceChangedObserver;
    private Action<DeviceCommandRecord>? deviceLogObserver;
    private ICameraFeed? deviceCamera;
    private bool cameraRequested;
    private IReadOnlyList<string> lastCameraDiagnostics = [];
    private byte[]? cameraLastJpeg;
    private int cameraDecoding;
    private byte[]? cameraPending;
    internal DevicePage? DevicePageView => devicePage;
    internal IPrinterMonitor? DeviceMonitor => deviceMonitor;
    internal IDeviceCommandController? DeviceControl => deviceController;
    internal Task? DeviceCommandTask { get; private set; }
    internal static PrinterAgentRegistry PrinterAgents => PrinterAgentRegistry.Default;
    internal Func<IPrinterMonitor, IDeviceCommandController> DeviceControllerFactory { get; set; } = monitor => PrinterAgents.For(monitor.Address).CreateController(monitor);
    internal ICameraFeed? DeviceCamera => deviceCamera;
    internal bool IsDevicePageShown => deviceHost?.IsVisible == true;
    internal Func<PrinterAddress, IPrinterMonitor> DeviceMonitorFactory { get; set; } = address => PrinterAgents.For(address).CreateMonitor(address, new PrinterMonitorOptions
    {
        TimeTables = PrintTimeTableStore.Default(), Recorder = PrintSessionRecorder.Default(), FlowCalibration = FlowCalibrationWatcher.Default(),
    });
    /// <summary>Creates the camera reader for an endpoint (tests shorten its intervals). The endpoint's printer picks the agent;
    /// an endpoint without one belongs to the default agent.</summary>
    internal Func<CameraEndpoint, ICameraFeed> DeviceCameraFactory { get; set; } = endpoint => PrinterAgents.For(endpoint.Printer).CreateCamera(endpoint);
    internal string DeviceSnapshotDirectory { get; set; } = Path.Combine(Vela.Application.DataRoot.Root, "device-snapshots");

    private void InitializeDeviceTab(Button button)
    {
        deviceTab = button;
        button.Name = "DeviceTab";
        button.IsEnabled = true;
        button.Click += (_, _) => ShowDevicePage();
        editor.PrintTimeTables ??= PrintTimeTableStore.Default();
        // slices before the printer is reached use its values of the last connection (U1 factory values if none)
        editor.TcoSwitches.UsePrinter(LoadDeviceAddress()?.PrinterKey);
        LocalText.Current.Changed += RebuildDevicePage;
        Closed += (_, _) =>
        {
            LocalText.Current.Changed -= RebuildDevicePage;
            devicePage?.Storage.Present(null, false);
            DetachSharedDevice();
            StopCamera();
        };
    }

    private Control CreateDevicePage()
    {
        deviceHost = new ContentControl { Name = "DevicePage", IsVisible = false, Background = ShellStyles.Surface };
        RebuildDevicePage();
        return deviceHost;
    }

    private void RebuildDevicePage()
    {
        if (deviceHost is null) return;
        devicePage?.Storage.Present(null, false);
        var page = new DevicePage();
        page.AddressButton.Click += async (_, _) => await EditDeviceAddressAsync();
        page.SetupButton.Click += async (_, _) => await EditDeviceAddressAsync();
        page.ReconnectButton.Click += (_, _) => RestartDeviceMonitor(LoadDeviceAddress());
        page.Camera.LiveViewButton.Click += (_, _) => OpenLivePrintWindow();
        page.SectionChanged += () => { UpdateCamera(); UpdateDeviceStorage(); };
        page.Storage.Confirm = Confirm;
        page.Camera.StartButton.Click += (_, _) => { cameraRequested = true; page.Camera.SetIdle(false, null); UpdateCamera(); };
        page.Camera.PlayButton.Click += (_, _) => StopCameraByUser(null);
        page.Camera.SnapshotButton.Click += (_, _) => SaveCameraSnapshot();
        page.Camera.DiagnosticsButton.Click += async (_, _) => await CopyCameraDiagnosticsAsync();
        page.Camera.SetIdle(!cameraRequested, null);
        page.CommandRequested += command => DeviceCommandTask = RunDeviceCommandAsync(command);
        page.FilamentSlotRequested += head => { if (DeviceFilamentTask is not { IsCompleted: false }) DeviceFilamentTask = OpenDeviceFilamentAsync(head); };
        page.SkipPartsRequested += () => PartSkipTask = OpenPartSkipAsync(null);
        page.ChangeHeadsRequested += ShowHeadChange;
        page.HeadRefilledClosed += CloseHeadRefilled;
        page.SelectionChanged += () => page.ApplyGate(CheckDeviceCommand);
        devicePage = page;
        HookAgentViews(page);
        HookDeviceSelector(page);
        deviceHost.Content = page;
        RenderDevice();
    }

    internal void ShowDevicePage()
    {
        if (closing || deviceHost is null) return;
        if (!CloseOtherModelTools(retry: ShowDevicePage)) return;
        HideHomePage();
        HideProjectInfoPage();
        HideCalibrationPage();
        if (!deviceHost.IsVisible) devicePage?.ResetHeadSelection();
        deviceHost.IsVisible = true;
        if (slicePrintActions is not null) slicePrintActions.IsVisible = false;
        SideMenu?.Close();
        foreach (var (button, _) in notebookTabs) button.Classes.Remove("selected");
        deviceTab?.Classes.Add("selected");
        EnsureAgentsStarted();
        var address = LoadDeviceAddress();
        if (address is null) { RestartDeviceMonitor(null); return; }
        if (deviceMonitor?.Address != address) RestartDeviceMonitor(address);
        RefreshSharedDevicePresentation();
        RenderDevice();
    }

    private void HideDevicePage()
    {
        if (deviceHost is not { IsVisible: true }) return;
        deviceHost.IsVisible = false;
        UpdateDeviceStorage();
        if (slicePrintActions is not null) slicePrintActions.IsVisible = true;
        deviceTab?.Classes.Remove("selected");
        RefreshSharedDevicePresentation();
        if (liveWindow is null) StopCameraByUser(null);
    }

    private void StopCameraByUser(string? reason)
    {
        cameraRequested = false;
        StopCamera();
        devicePage?.Camera.SetIdle(true, reason);
    }

    private PrinterAddress? LoadDeviceAddress()
    {
        var loaded = PrinterAddresses.Load();
        return loaded.IsSuccess ? loaded.Value : null;
    }

    private async Task EditDeviceAddressAsync(string? host = null)
    {
        var address = await EditPrinterAddressAsync(host: host);
        if (closing) return;
        if (address is not null) RestartDeviceMonitor(address);
        else RenderDevice();
    }

    internal void RestartDeviceMonitor(PrinterAddress? address)
    {
        if (address is not null && sharedDevice is { } current && current.Monitor.Address.PrinterKey == address.PrinterKey
            && current.Monitor.Address.ApiKey == address.ApiKey)
        { RefreshSharedDevicePresentation(); RenderDevice(); UpdateFilamentSyncButton(); return; }
        DetachSharedDevice();
        StopCamera();
        liveWindow?.Close();
        if (address is not null && !closing)
        {
            DesktopDeviceRuntime.Connection connection;
            try { connection = DesktopDeviceRuntime.Shared.Acquire(address, DeviceMonitorFactory, DeviceControllerFactory); }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            { status.Text = ErrorCode.InvalidArgument + ": " + LocalText.Get(ex.Message); RenderDevice(); return; }
            sharedDevice = connection;
            var monitor = connection.Monitor;
            // until this printer answers, its values of the last connection (or the U1 factory values) apply
            editor.TcoSwitches.UsePrinter(address.PrinterKey);
            Vela.Application.Tco.Switches.TcoPrinterParameters? applied = null;
            deviceChangedObserver = snapshot => Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(deviceMonitor, monitor) || closing) return;
                // The connected printer's tool change speeds pick the factory table; its [printer] motion limits go into the U1 time model
                // and both are cached for when it is offline.
                if (snapshot.MachineSpeeds is not null || snapshot.MachineMotion is not null)
                {
                    var read = new Vela.Application.Tco.Switches.TcoPrinterParameters(monitor.Address.PrinterKey,
                        snapshot.Info.Hostname is { Length: > 0 } host ? host : monitor.Address.BaseUri.Host, DateTimeOffset.Now,
                        snapshot.MachineSpeeds, snapshot.MachineMotion);
                    if (!read.SameValues(applied)) { applied = read; editor.TcoSwitches.SetPrinterParameters(read); }
                }
                if (!IsPresentationActive) return;
                RenderDevice();
                UpdateFilamentSyncButton();
            });
            monitor.Changed += deviceChangedObserver;
            deviceMonitor = monitor;
            var controller = connection.Controller;
            deviceLogObserver = _ => Dispatcher.UIThread.Post(() => { if (IsPresentationActive && ReferenceEquals(deviceController, controller)) devicePage?.RenderCommandLog(controller.Log); });
            controller.Logged += deviceLogObserver;
            deviceController = controller;
            RefreshSharedDevicePresentation();
        }
        else if (address is null && !closing) editor.TcoSwitches.UsePrinter(null);
        RenderDevice();
        UpdateFilamentSyncButton();
    }

    private void DetachSharedDevice()
    {
        DetachPrintMonitor();
        if (deviceMonitor is { } monitor && deviceChangedObserver is { } changed) monitor.Changed -= changed;
        if (deviceController is { } controller && deviceLogObserver is { } logged) controller.Logged -= logged;
        if (sharedDevice is { } connection) DesktopDeviceRuntime.Shared.SetPollDemand(connection, deviceObserverId, null);
        deviceMonitor = null; deviceController = null; sharedDevice = null;
        FollowHeadChanges();
        deviceChangedObserver = null; deviceLogObserver = null;
    }

    internal void RefreshSharedDevicePresentation()
    {
        UpdateDeviceStorage();
        if (sharedDevice is { } connection)
            DesktopDeviceRuntime.Shared.SetPollDemand(connection, deviceObserverId, closing ? null
                : PrintSendTask is { IsCompleted: false } || IsPresentationActive && (IsDevicePageShown || PrintDialog is not null || OpenPartSkipDialog is not null || OpenHeadChangeDialog is not null)
                    ? DeviceVisiblePollInterval : DeviceHiddenPollInterval);
        if (IsPresentationActive) { RenderDevice(); RenderUploadQueue(); RenderPrintPresentation(); }
    }

    private void RenderDevice()
    {
        if (!IsPresentationActive || devicePage is null) return;
        var monitor = deviceMonitor;
        devicePage.Render(monitor?.Address ?? LoadDeviceAddress(), monitor?.Current);
        UpdateLiveViewEntry(monitor?.Address, monitor?.Current?.Status);
        devicePage.ApplyGate(CheckDeviceCommand);
        RenderPartSkip(monitor?.Current);
        RenderHeadChange(monitor?.Current);
        if (deviceController is { } controller) devicePage.RenderCommandLog(controller.Log);
        if (devicePage.Selector.IsOpen) RefreshDeviceSelector();
        UpdateCamera();
        UpdateDeviceStorage();
    }

    private void UpdateDeviceStorage()
    {
        if (devicePage is { } page) page.Storage.Present(deviceMonitor?.Address,
            !closing && IsPresentationActive && IsDevicePageShown && page.Section == DeviceSection.Storage);
    }

    private GateDecision CheckDeviceCommand(DeviceCommand command) =>
        deviceController?.Check(command) ?? GateDecision.Refuse(GateRefusal.Disconnected, "no printer");

    private async Task<DeviceCommandRecord?> RunDeviceCommandAsync(DeviceCommand command)
    {
        var controller = deviceController;
        if (controller is null || devicePage is null || closing) return null;
        if (command.Kind is DeviceCommandKind.Cancel or DeviceCommandKind.LoadFilament or DeviceCommandKind.UnloadFilament && !command.Confirmed)
        {
            var preview = controller.Check(command with { Confirmed = true });
            if (!preview.Allowed) { devicePage.SetCommandStatus(DeviceControlPanel.RefusalText(preview.Refusal), true); return null; }
            string head = DevicePageHead(command);
            var (title, message) = command.Kind switch
            {
                DeviceCommandKind.Cancel => (LocalText.Get("Stop printing"), LocalText.Get("Are you sure you want to cancel this print?")),
                DeviceCommandKind.LoadFilament => (LocalText.Get("Load filament"), string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    LocalText.Get("{0} moves to the purge position and loads filament from its feeder. Make sure the build area is clear."), head)),
                _ => (LocalText.Get("Unload filament"), string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    LocalText.Get("{0} moves to the purge position and unloads its filament. Make sure the build area is clear."), head)),
            };
            if (!await Confirm(title, message) || closing || !ReferenceEquals(deviceController, controller)) return null;
            command = command with { Confirmed = true };
        }
        var record = await controller.ExecuteAsync(command);
        if (closing || devicePage is null) return record;
        if (!IsPresentationActive) return record;
        var text = record.Outcome switch
        {
            DeviceCommandOutcome.Sent when command.Kind == DeviceCommandKind.SkipParts => string.Format(System.Globalization.CultureInfo.CurrentCulture,
                LocalText.Get("The printer was told to skip {0} parts."), command.Parts.Length),
            DeviceCommandOutcome.Failed when record.NoAnswer && command.Kind is DeviceCommandKind.Pause or DeviceCommandKind.Resume or DeviceCommandKind.Cancel => LocalText.Get("Sent. The printer is working on it."),
            DeviceCommandOutcome.Sent => string.Format(System.Globalization.CultureInfo.CurrentCulture, LocalText.Get("Sent: {0}"), (record.Script ?? command.ToString()).Replace("\n", "; ", StringComparison.Ordinal)),
            DeviceCommandOutcome.Refused => DeviceControlPanel.RefusalText(record.Refusal),
            _ => string.Format(System.Globalization.CultureInfo.CurrentCulture, LocalText.Get("The printer did not accept the command: {0}"), record.Detail),
        };
        devicePage.SetCommandStatus(text, record.Outcome != DeviceCommandOutcome.Sent && !record.NoAnswer);
        RenderDevice();
        return record;
    }

    private static string DevicePageHead(DeviceCommand command) => DeviceVisuals.HeadLabel((int)command.Value);

    private void UpdateCamera()
    {
        if (!IsPresentationActive || devicePage is null) return;
        // the open live print window keeps the camera running outside the device page
        if (cameraRequested && liveWindow is null && (!IsDevicePageShown || devicePage.Section != DeviceSection.Status)) { StopCameraByUser(null); return; }
        var monitor = deviceMonitor;
        var snapshot = monitor?.Current;
        bool wanted = (IsDevicePageShown && devicePage.Section == DeviceSection.Status || liveWindow is not null) && cameraRequested && monitor is not null && snapshot is { EverConnected: true };
        CameraEndpoint? endpoint = monitor is not null && snapshot is { EverConnected: true } ? PrinterAgents.For(monitor.Address).ResolveCamera(monitor.Address, snapshot.Info.Webcams ?? []) : null;
        if (!wanted || endpoint is null) StopCamera();
        else if (deviceCamera is null || deviceCamera.Endpoint != endpoint)
        {
            StopCamera();
            var camera = DeviceCameraFactory(endpoint);
            camera.FrameReceived += jpeg => OnCameraFrame(camera, jpeg);
            camera.StatusChanged += _ => Dispatcher.UIThread.Post(() => { if (IsPresentationActive && ReferenceEquals(deviceCamera, camera)) devicePage?.Camera.Render(camera.ActiveEndpoint, camera.Status, true); });
            deviceCamera = camera;
            camera.Start();
        }
        devicePage.Camera.Render(deviceCamera?.ActiveEndpoint ?? endpoint, deviceCamera?.Status, snapshot is { Connection: DeviceConnectionState.Connected });
        if (deviceCamera is null) liveWindow?.ShowCamera(false, null);
        if (endpoint is not null) liveWindow?.SetCameraImageOrientation(endpoint.FlipHorizontal, endpoint.FlipVertical, endpoint.Rotation);
    }

    private void OnCameraFrame(ICameraFeed camera, byte[] jpeg)
    {
        if (!IsPresentationActive || !ReferenceEquals(deviceCamera, camera)) return;
        Volatile.Write(ref cameraPending, jpeg);
        if (Interlocked.Exchange(ref cameraDecoding, 1) == 1) return;
        _ = Task.Run(() =>
        {
            try
            {
                while (Interlocked.Exchange(ref cameraPending, null) is { } next)
                {
                    Bitmap bitmap;
                    Bitmap? live = null;
                    try
                    {
                        using (var stream = new MemoryStream(next)) bitmap = new Bitmap(stream);
                        // the live print window gets its own copy: neither view disposes the other's bitmap
                        if (Volatile.Read(ref liveWindowOpen)) { using var copy = new MemoryStream(next); live = new Bitmap(copy); }
                    }
                    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or NotSupportedException) { continue; }
                    var bytes = next;
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!IsPresentationActive || !ReferenceEquals(deviceCamera, camera) || devicePage is null) { bitmap.Dispose(); live?.Dispose(); return; }
                        if (live is not null) { if (liveWindow is { } window) window.ShowFrame(live); else live.Dispose(); }
                        cameraLastJpeg = bytes;
                        devicePage.Camera.ShowFrame(bitmap);
                        devicePage.Camera.Render(camera.ActiveEndpoint, camera.Status, true);
                    });
                }
            }
            finally { Volatile.Write(ref cameraDecoding, 0); if (Volatile.Read(ref cameraPending) is not null) OnCameraFrame(camera, Volatile.Read(ref cameraPending)!); }
        });
    }

    private void StopCamera()
    {
        var camera = deviceCamera; deviceCamera = null;
        liveWindow?.ShowCamera(false, null);
        if (camera is null) return;
        lastCameraDiagnostics = camera.Diagnostics;
        CameraStopTask = Task.Run(async () =>
        {
            try { await camera.DisposeAsync(); }
            catch (Exception ex) { Trace.WriteLine(ErrorCode.InternalError + ": camera cleanup: " + ex); }
            lastCameraDiagnostics = camera.Diagnostics;
        });
    }

    internal Task? CameraStopTask { get; private set; }
    internal string? LastCameraDiagnostics { get; private set; }
    internal Func<string, Task>? CameraDiagnosticsClipboard { get; set; }

    private async Task CopyCameraDiagnosticsAsync()
    {
        var monitor = deviceMonitor;
        var snapshot = monitor?.Current;
        var text = new System.Text.StringBuilder();
        text.AppendLine("VelaSlicer camera diagnostics " + DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz", System.Globalization.CultureInfo.InvariantCulture));
        text.AppendLine("app " + typeof(MainWindow).Assembly.GetName().Version);
        text.AppendLine("printer " + (monitor?.Address is { } a ? a.Host + ":" + a.Port + (a.ApiKey is null ? "" : " (API key set)") : "none"));
        text.AppendLine("connection " + snapshot?.Connection + (snapshot?.LastError is { } e ? " last error: " + e : "") + ", moonraker " + snapshot?.MoonrakerVersion + ", klipper " + snapshot?.Info.SoftwareVersion);
        if (snapshot?.Status is { } st)
            text.AppendLine("motion: state " + st.RawState + ", klippy " + st.KlippyState + ", idle " + st.IdleState + ", machine " + st.MachineMainState + "/" + st.MachineAction
                + ", homed '" + st.Toolhead?.HomedAxes + "', position [" + string.Join(", ", st.Toolhead?.Position ?? []) + "], min [" + string.Join(", ", st.Toolhead?.Minimum ?? [])
                + "], max [" + string.Join(", ", st.Toolhead?.Maximum ?? []) + "], bed row: " + CheckDeviceCommand(DeviceCommand.Jog('Z', -1)).Refusal + "/" + CheckDeviceCommand(DeviceCommand.Jog('Z', 1)).Refusal);
        text.AppendLine("webcams list " + (snapshot?.Info.Webcams is { } cams ? cams.Length == 0 ? "empty" : string.Join("; ", cams.Select(c => c.Name + " " + c.Service + " enabled=" + c.Enabled + " stream=" + c.StreamUrl + " snapshot=" + c.SnapshotUrl)) : "not read"));
        var camera = deviceCamera;
        if (camera is not null)
        {
            text.AppendLine("camera running: " + camera.ActiveEndpoint.Mode + ", state " + camera.Status.State + ", frames " + camera.Status.Frames + (camera.Status.Error is { } ce ? ", error " + ce : ""));
            foreach (var line in camera.Diagnostics) text.AppendLine("  " + line);
        }
        else
        {
            text.AppendLine("camera not running" + (lastCameraDiagnostics.Count > 0 ? "; last run:" : " (press play first)"));
            foreach (var line in lastCameraDiagnostics) text.AppendLine("  " + line);
        }
        LastCameraDiagnostics = text.ToString();
        string? saved = null;
        try
        {
            var dir = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(DeviceSnapshotDirectory) ?? DeviceSnapshotDirectory, "device-logs")).FullName;
            saved = Path.Combine(dir, "camera-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture) + ".txt");
            await File.WriteAllTextAsync(saved, LastCameraDiagnostics);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Trace.WriteLine(ErrorCode.IoError + ": camera diagnostics: " + ex.Message); saved = null; }
        try
        {
            if (CameraDiagnosticsClipboard is { } write) await write(LastCameraDiagnostics);
            else if (DialogOwner.Clipboard is { } clipboard) await clipboard.SetTextAsync(LastCameraDiagnostics);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { Trace.WriteLine(ErrorCode.IoError + ": clipboard: " + ex.Message); }
        devicePage?.SetCommandStatus(saved is null ? LocalText.Get("Camera diagnostics copied to the clipboard.")
            : string.Format(System.Globalization.CultureInfo.CurrentCulture, LocalText.Get("Camera diagnostics copied to the clipboard and saved to {0}"), saved), false);
    }

    private void SaveCameraSnapshot()
    {
        if (cameraLastJpeg is not { } jpeg || devicePage is null) return;
        try
        {
            Directory.CreateDirectory(DeviceSnapshotDirectory);
            var path = Path.Combine(DeviceSnapshotDirectory, "snapshot-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture) + ".jpg");
            File.WriteAllBytes(path, jpeg);
            ToolTip.SetTip(devicePage.Camera.SnapshotButton, string.Format(System.Globalization.CultureInfo.CurrentCulture, LocalText.Get("Saved to {0}"), path));
            LastCameraSnapshot = path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Trace.WriteLine(ErrorCode.IoError + ": camera snapshot: " + ex.Message); }
    }

    internal string? LastCameraSnapshot { get; private set; }

}
