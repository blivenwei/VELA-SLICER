using System.Diagnostics;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Vela.Application;
using Vela.Application.Device;
using Vela.Application.Upload;
using Vela.Contracts;
using Vela.Desktop.Upload;
namespace Vela.Desktop;

/// <summary>"Print plate" opens the print preprocessing dialog before anything is sent. Its Send runs
/// <see cref="PrintSendRunner"/>: pre-print configuration, the upload through the upload queue gate, then the start request,
/// only on that explicit click and only while <see cref="PrintSendGate"/> allows (printer connected, fresh, idle; heads mapped
/// and matching; verdict not blocked; slice current), re-checked right before the start. Nothing starts automatically.</summary>
public sealed partial class MainWindow
{
    internal PrintPreprocessWindow? PrintDialog { get; private set; }
    internal Task<PrintSendResult>? PrintSendTask { get; private set; }
    internal Func<PrinterAddress, IPrintStartChannel> PrintStartChannelFactory { get; set; } = address => PrinterAgents.For(address).CreatePrintStartChannel(address);
    /// <summary>Default head per file filament.</summary>
    internal IPrintHeadMapper PrintHeadMapper { get; set; } = LixPrintHeadMapper.Instance;
    internal Func<Task<Bitmap?>>? PlateThumbnailFactory { get; set; }
    internal Func<DateTimeOffset> PrintClock { get; set; } = () => DateTimeOffset.UtcNow;
    internal FlowStartStore? FlowStarts { get; set; } = FlowStartStore.Default();
    private CancellationTokenSource? printSendCancel;
    private Vela.Application.Device.Agents.IPrinterMonitor? printHookedMonitor;
    private Action<DeviceSnapshot>? printMonitorObserver;
    private PrintSendProgress? pendingPrintProgress;
    private PrintSendResult? pendingPrintResult;

    internal async Task<KernelResult> OpenPrintPreprocessAsync()
    {
        Dispatcher.UIThread.VerifyAccess();
        if (closing) return new(ErrorCode.Cancelled);
        if (PrintDialog is { } open) { open.Activate(); return new(ErrorCode.Success); }
        var loaded = PrinterAddresses.Load();
        var address = loaded.IsSuccess ? loaded.Value : null;
        if (address is null)
        {
            address = await EditPrinterAddressAsync();
            if (address is null || closing) return new(ErrorCode.Cancelled);
        }
        await editor.RefreshDimensionCalibrationAsync();
        if (closing) return new(ErrorCode.Cancelled);
        var slice = editor.CurrentSlice;
        var captured = editor.CaptureUploadSource();
        if (!captured.IsSuccess || slice is null)
        {
            await ShowError(captured.ErrorCode, captured.ErrorCode == ErrorCode.InvalidArgument ? LocalText.Get("Slice the plate before uploading.") : captured.Message);
            return new(captured.ErrorCode, captured.Message);
        }
        var summary = PrintJobSummary.ReadGcode(slice.GcodePath, slice.Preview.Info.NormalTimeSeconds);
        if (!summary.IsSuccess) { await ShowError(summary.ErrorCode, summary.Message); return new(summary.ErrorCode, summary.Message); }
        var source = new NamedUploadSource(captured.Value!, PrintFileName.Base(captured.Value!.ProjectName, summary.Value!, slice.Preview.OutputName));
        // The file's per-slot presets and pressure advance K, kept with a send that calibrates flow.
        var gcodePath = slice.GcodePath;
        var filaments = await Task.Run(() => GcodeFilamentSettings.ReadGcode(gcodePath));
        if (!filaments.IsSuccess) Vela.Application.Diagnostics.AppLog.Warning("print", "filament settings not read: " + filaments.Message);
        if (closing) return new(ErrorCode.Cancelled);
        EnsurePrintMonitor(address);
        Bitmap? thumbnail = null;
        try { thumbnail = await (PlateThumbnailFactory ?? CapturePlateThumbnailAsync)(); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
        { Vela.Application.Diagnostics.AppLog.Warning("print", "plate thumbnail: " + ex.Message); }
        if (closing) return new(ErrorCode.Cancelled);
        // What the print history keeps of the project (D-HOME-004), taken now: the dialog is modal.
        var historyDraft = CapturePrintHistoryDraft(summary.Value!, source.RemoteFileName, thumbnail);
        // The bed mesh time and the machine values come from the calibration the slice really used.
        var calibration = slice.TcoJob?.CopyCalibrationUtf8();
        var input = new PrintPreprocessInput(summary.Value!, source.RemoteFileName, thumbnail, PrinterThumbnail(CurrentPrinterName(editor.Document.Snapshot())),
            address, PrintPreferences.Default, PrintHeadMapper,   // all off on every open, nothing remembered
            StartMeshTime.FromCalibration(calibration), Vela.Application.Tco.Switches.TcoEstimateSource.Of(calibration))
        { Warnings = PrintDialogWarnings(slice.Preview.Warnings) };
        var printer = address;
        var window = new PrintPreprocessWindow(input, () => deviceMonitor is { } m && m.Address == printer ? m.Current : null,
            () => (source.CheckCurrent().IsSuccess, editor.LastUploadVerdict is { Allowed: false, Binding: { } b } && b.JobId == source.SliceJobId), PrintClock);
        window.AddressButton.Click += async (_, _) =>
        {
            var edited = await EditPrinterAddressAsync(window);
            if (edited is null || closing || edited == printer) return;
            window.Close();
            await OpenPrintPreprocessAsync();
        };
        window.SendRequested += (map, preferences) => PrintSendTask = RunPrintSendAsync(window, printer, source, map, preferences, filaments.Value, historyDraft);
        window.CancelSendRequested += () => printSendCancel?.Cancel();
        window.Closed += (_, _) =>
        {
            // Closing during a send cancels it before the start request (never after: that request is already out).
            printSendCancel?.Cancel();
            if (ReferenceEquals(PrintDialog, window)) PrintDialog = null;
            DetachPrintMonitor();
            RefreshSharedDevicePresentation();
        };
        PrintDialog = window;
        pendingPrintResult = null; pendingPrintProgress = null;
        RefreshSharedDevicePresentation();
        // Modal; not awaited so the caller returns once it is open.
        _ = ShowWorkspaceDialogAsync(window);
        return new(ErrorCode.Success);
    }

    private void EnsurePrintMonitor(PrinterAddress address)
    {
        if (deviceMonitor?.Address != address) RestartDeviceMonitor(address);
        if (deviceMonitor is not { } monitor) return;
        if (ReferenceEquals(printHookedMonitor, monitor)) return;
        DetachPrintMonitor();
        printHookedMonitor = monitor;
        printMonitorObserver = _ => Dispatcher.UIThread.Post(() =>
        { if (IsPresentationActive && ReferenceEquals(printHookedMonitor, monitor)) PrintDialog?.Refresh(); });
        monitor.Changed += printMonitorObserver;
    }

    private void DetachPrintMonitor()
    {
        if (printHookedMonitor is { } monitor && printMonitorObserver is { } observer) monitor.Changed -= observer;
        printHookedMonitor = null; printMonitorObserver = null;
    }

    private async Task<PrintSendResult> RunPrintSendAsync(PrintPreprocessWindow window, PrinterAddress address, NamedUploadSource source,
        IReadOnlyList<FilamentHead> map, PrintPreferences preferences, GcodeFilamentSettings? filaments = null, PrintHistoryDraft? history = null)
    {
        Dispatcher.UIThread.VerifyAccess();
        printSendCancel?.Dispose();
        var cancel = printSendCancel = new CancellationTokenSource();
        pendingPrintResult = null; pendingPrintProgress = null;
        RefreshSharedDevicePresentation();
        NotifyWorkspaceState();
        window.SetSending(true);
        var runner = new PrintSendRunner(EnsureUploadService(), PrintStartChannelFactory)
        { StartRecords = editor.PrintTimeTables, FlowStarts = FlowStarts, FilamentSettings = filaments };
        PrintSendCheck Check() => Dispatcher.UIThread.CheckAccess() ? Evaluate() : Dispatcher.UIThread.Invoke(Evaluate);
        PrintSendCheck Evaluate() => PrintSendGate.Evaluate(PrintDialogSummary(window), window.Mapping,
            deviceMonitor is { } m && m.Address == address ? m.Current : null, address, PrintClock(),
            source.CheckCurrent().IsSuccess, editor.LastUploadVerdict is { Allowed: false, Binding: { } b } && b.JobId == source.SliceJobId);
        var progress = new Progress<PrintSendProgress>(p =>
        { if (!ReferenceEquals(PrintDialog, window)) return; pendingPrintProgress = p; if (IsPresentationActive && pendingPrintResult is null) window.ShowProgress(p); });
        PrintSendResult result;
        var connection = sharedDevice;
        var entered = false;
        try
        {
            if (connection is null || connection.Monitor.Address.PrinterKey != address.PrinterKey)
                throw new InvalidOperationException("No current shared printer connection.");
            // Configuration, upload and start form one physical-printer operation across all projects.
            await connection.PrintSending.WaitAsync(cancel.Token); entered = true;
            result = await runner.RunAsync(address, source, map, preferences, Check, progress, cancel.Token);
        }
        catch (OperationCanceledException) { result = new(PrintSendStage.Cancelled, "cancelled"); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or ObjectDisposedException)
        { result = new(PrintSendStage.Failed, ex.Message); }
        finally { if (entered) connection!.PrintSending.Release(); NotifyWorkspaceState(); }
        if (result.Stage == PrintSendStage.Started && history is not null) RecordPrintHistory(history, address, map, PrintClock());
        if (closing) return result;
        pendingPrintResult = result;
        RenderPrintPresentation();
        if (!IsPresentationActive) return result;
        if (result.Blocked is { } blocked) ShowUploadBlocked(blocked);
        // A started print needs nothing more from the dialog: close it so the device page with the live progress is what the user sees.
        if (result.Stage == PrintSendStage.Started)
        {
            PrintDialog?.Close();
            ShowDevicePage();
        }
        return result;
    }

    private void RenderPrintPresentation()
    {
        if (!IsPresentationActive || PrintDialog is not { } window) return;
        if (pendingPrintResult is { } result)
        {
            window.ShowResult(result);
            status.Text = result.Stage == PrintSendStage.Started ? LocalText.Get("Print Started", PrintPreprocessWindow.Context)
                : PrintPreprocessWindow.BlockText(result.RefusedBy) is { Length: > 0 } text ? text : result.Detail;
        }
        else if (pendingPrintProgress is { } progress) window.ShowProgress(progress);
    }

    private static PrintJobSummary PrintDialogSummary(PrintPreprocessWindow window) => window.Summary;

    /// <summary>The slice's non-blocking warnings for the print dialog, in the summarised card form of the notification stack. Red
    /// (blocking) ones are left out: they already refuse Send.</summary>
    internal IReadOnlyList<string> PrintDialogWarnings(IReadOnlyList<SliceWarning>? warnings)
    {
        var (slicing, validation) = Vela.Desktop.Notifications.NotificationSources.SliceWarnings(warnings,
            Vela.Desktop.Notifications.NotificationSources.Objects(editor.Document.Snapshot().Geometry?.Json), _ => false,
            Vela.Desktop.Notifications.NotificationSources.LayerLookup(viewport.PreviewSummary));
        // Debug-only warnings (D-UI-029) are listed only while debug mode is on.
        return [.. slicing.Concat(validation).Where(n => n.Level != Vela.Desktop.Notifications.NotificationLevel.Error && (!n.DebugOnly || DebugSettings.Enabled))
            .Select(n => n.Text)];
    }

    private async Task<Bitmap?> CapturePlateThumbnailAsync()
    {
        var path = Vela.Contracts.AppTemp.NewFilePath("vela-print-thumb-", ".png");
        try
        {
            var capture = viewport.CaptureNextFrameAsync(path);
            if (await Task.WhenAny(capture, Task.Delay(TimeSpan.FromSeconds(2))) != capture || !await capture || !File.Exists(path)) return null;
            await using var stream = File.OpenRead(path);
            return Bitmap.DecodeToWidth(stream, 240);
        }
        finally { try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }
}
