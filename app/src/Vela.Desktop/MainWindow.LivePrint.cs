using Avalonia.Controls;
using Avalonia.Threading;
using Vela.Application;
using Vela.Application.Device;
using Vela.Application.Diagnostics;
using Vela.Application.Upload;
using Vela.Desktop.Device;
using Vela.Rendering;
namespace Vela.Desktop;

// The live print window (printer camera + a preview following the print) and its sources.
public sealed partial class MainWindow
{
    private const int MaximumLivePreviewRequests = 16;
    private readonly Dictionary<Guid, PreviewRenderRequest> livePreviewRequests = [];
    private readonly Queue<Guid> livePreviewOrder = new();
    private LivePrintWindow? liveWindowField;
    private bool liveWindowOpen;   // read by the camera decoder thread
    private LivePrintWindow? liveWindow { get => liveWindowField; set { liveWindowField = value; Volatile.Write(ref liveWindowOpen, value is not null); } }

    internal LivePrintWindow? LiveWindow => liveWindow;
    internal bool IsLiveWindowOpen => liveWindow is not null;

    /// <summary>The render request a preview of <paramref name="jobId"/> was shown with (the palette and engine identity the live window
    /// reloads the same preview with). Kept for the last <see cref="MaximumLivePreviewRequests"/> jobs.</summary>
    private void RememberLivePreviewRequest(Guid jobId, PreviewRenderRequest request)
    {
        if (!livePreviewRequests.ContainsKey(jobId)) livePreviewOrder.Enqueue(jobId);
        livePreviewRequests[jobId] = request;
        while (livePreviewOrder.Count > MaximumLivePreviewRequests) livePreviewRequests.Remove(livePreviewOrder.Dequeue());
    }

    /// <summary>Closing the workspace closes its live print window.</summary>
    private void DetachLivePrint() => liveWindow?.Close();

    /// <summary>Opens (or brings forward) the live print window for the connected printer. With <paramref name="printerKey"/> only for
    /// that printer: another saved printer is not switched to silently, the user is told to switch on the device page; false then.</summary>
    internal bool OpenLivePrintWindow(string? printerKey = null)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (closing) return false;
        if (printerKey is not null)
        {
            var saved = PrinterAddresses.Load();
            if (!saved.IsSuccess || saved.Value?.PrinterKey != printerKey || deviceMonitor?.Address is { } connected && connected.PrinterKey != printerKey)
            {
                _ = ShowError(Vela.Contracts.ErrorCode.InvalidArgument, LocalText.Get("This job was sent to another printer: switch to it on the device page first."));
                return false;
            }
            if (deviceMonitor?.Address is null) ShowDevicePage();
        }
        if (liveWindow is { } open) { open.Activate(); return true; }
        if (deviceMonitor?.Address is not { } address) return false;
        var window = new LivePrintWindow(address, name => ResolveLivePrint(address, name), ConfigureLiveBed);
        window.CameraStartRequested += () =>
        {
            if (closing || !ReferenceEquals(liveWindow, window)) return;
            cameraRequested = true; devicePage?.Camera.SetIdle(false, null); UpdateCamera();
        };
        window.PartAt = LivePartAt;
        window.SkipPartsRequested += name => PartSkipTask = OpenPartSkipAsync(name, window);
        window.Closed += (_, _) =>
        {
            if (!ReferenceEquals(liveWindow, window)) return;
            liveWindow = null;
            // back to the device page's own rule: no camera outside its status section
            if (!IsDevicePageShown || devicePage?.Section != DeviceSection.Status) StopCameraByUser(null); else UpdateCamera();
        };
        liveWindow = window;
        UpdateCamera();
        RenderPartSkip(deviceMonitor.Current);
        window.ShowCamera(deviceCamera is not null, null);
        _ = ShowWorkspaceModelessAsync(window);
        return true;
    }

    /// <summary>The camera card's live view button: enabled when the printed file can be followed (or the window is open); otherwise
    /// greyed, the reason in plain words in its tip.</summary>
    private void UpdateLiveViewEntry(Vela.Application.Upload.PrinterAddress? address, PrinterStatusSnapshot? status)
    {
        if (devicePage is null) return;
        var reason = liveWindow is not null ? null
            : address is null ? LocalText.Get("No printer is connected.")
            : status is not { State: PrintJobState.Printing or PrintJobState.Paused } || string.IsNullOrEmpty(status.Filename)
                ? LocalText.Get("The printer is not printing now: nothing to simulate.")
            : editor.UploadedPrint(address.PrinterKey, status.Filename) is not { } upload
                ? LocalText.Get("This file was not sent from this software in this session: there is no simulation data for it.")
            : status.FileSize is { } size && size != upload.GcodeLength
                ? LocalText.Get("The file on the printer differs in size from the one sent: it cannot be simulated.")
            : upload.Stamp is null ? LocalText.Get("It is not confirmed yet that the file on the printer is the one sent.")
            : null;
        var button = devicePage.Camera.LiveViewButton;
        button.IsEnabled = reason is null;
        ToolTip.SetTip(button, reason ?? LocalText.Get("Camera beside a preview that follows the print"));
    }

    /// <summary>An upload queue row this session recorded as delivered for sure (not uncertain, not confirmed by hand) can open the live
    /// view of its printer.</summary>
    private bool CanOpenLiveView(UploadJobView job) =>
        !closing && job is { State: UploadJobState.Uploaded, UnknownDeliveryObserved: false, ManuallyConfirmed: false }
        && editor.UploadedPrint(job.PrinterKey, job.RemoteFileName) is not null;

    private LivePrintSource? ResolveLivePrint(PrinterAddress address, string remoteFileName)
    {
        if (closing || editor.UploadedPrint(address.PrinterKey, remoteFileName) is not { } upload) return null;
        if (!livePreviewRequests.TryGetValue(upload.SliceJobId, out var request) || request.Path != upload.Preview.Path) return null;
        // the live view shows the printer's one bed: the G-code's own coordinates, not the plate's cell of the scene grid
        return new(upload, request with { PlateOrigin = default }, upload.Stamp);
    }

    internal const string LivePrintTestVariable = "VELA_TEST_LIVE_PRINT";
    private bool livePrintTestStarted;

    /// <summary>VELA_TEST_LIVE_PRINT=1 (docs/test-hooks.md): once a slice is current, uploads it, shows the device page, opens the live
    /// print window and starts the camera. Refused unless the saved printer is this computer (the FakeMoonraker; the one loopback
    /// rule, <see cref="RealPrinterAccess.IsLoopback"/>): a test run never sends a file to a real printer.</summary>
    private async Task TestLivePrintAsync()
    {
        if (livePrintTestStarted || Environment.GetEnvironmentVariable(LivePrintTestVariable) != "1") return;
        livePrintTestStarted = true;
        var saved = PrinterAddresses.Load();
        if (!saved.IsSuccess || saved.Value is not { } address || !RealPrinterAccess.IsLoopback(address))
        { AppLog.Warning("test-hook", LivePrintTestVariable + ": refused, the saved printer is not on this computer"); return; }
        AppLog.Warning("test-hook", "test hook active: " + LivePrintTestVariable + "=1 uploads the slice to " + address.PrinterKey + " and opens the live print window");
        var deadline = DateTime.UtcNow.AddMinutes(5);
        while (!closing && (editor.CurrentSlice is null || editor.IsSlicing || busy))
        {
            if (DateTime.UtcNow > deadline) { AppLog.Warning("test-hook", LivePrintTestVariable + ": no slice"); return; }
            await Task.Delay(500);
        }
        if (closing) return;
        var queued = await UploadCurrentPlateAsync();
        AppLog.Info("test-hook", LivePrintTestVariable + ": upload queued: " + queued.ErrorCode);
        deadline = DateTime.UtcNow.AddMinutes(2);
        while (!closing && editor.UploadedPrints.IsEmpty)
        {
            if (DateTime.UtcNow > deadline) { AppLog.Warning("test-hook", LivePrintTestVariable + ": the upload was not recorded"); return; }
            await Task.Delay(500);
        }
        if (closing) return;
        AppLog.Info("test-hook", LivePrintTestVariable + ": recorded " + editor.UploadedPrints[0].RemoteFileName);
        ShowDevicePage();
        deadline = DateTime.UtcNow.AddSeconds(30);
        while (!closing && deviceMonitor?.Current is not { EverConnected: true })
        {
            if (DateTime.UtcNow > deadline) { AppLog.Warning("test-hook", LivePrintTestVariable + ": the printer did not answer"); return; }
            await Task.Delay(250);
        }
        if (closing) return;
        OpenLivePrintWindow();
        cameraRequested = true; devicePage?.Camera.SetIdle(false, null); UpdateCamera();
    }

    /// <summary>The live print window's bed: the printer's one bed at the origin, where its G-code's coordinates are (the scene's plate
    /// grid and the workspace's active plate do not apply).</summary>
    internal void ConfigureLiveBed(SceneViewport target) { if (!closing) TryConfigureBedFromNativeConfig(target, printerBed: true); }
}
