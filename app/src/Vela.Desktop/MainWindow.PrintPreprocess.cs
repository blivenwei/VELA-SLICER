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
        var source = new NamedUploadSource(captured.Value!, PrintFileName.Base(captured.Value!.ProjectName, summary.Value!, editor.GcodeFileName(slice.Preview)));
        // The file's per-slot presets and pressure advance K, kept with a send that calibrates flow.
        var gcodePath = slice.GcodePath;
        var filaments = await Task.Run(() => GcodeFilamentSettings.ReadGcode(gcodePath));
        if (!filaments.IsSuccess) Vela.Application.Diagnostics.AppLog.Warning("print", "filament settings not read: " + filaments.Message);
        if (closing) return new(ErrorCode.Cancelled);
        EnsurePrintMonitor(address);
        var thumbnail = await PrintPictureAsync(gcodePath);
        if (closing) return new(ErrorCode.Cancelled);
        // What the print history keeps of the project (D-HOME-004), taken now: the dialog is modal.
        var historyDraft = CapturePrintHistoryDraft(summary.Value!, source.RemoteFileName, thumbnail);
        // The bed mesh time and the machine values come from the calibration the slice really used.
        var calibration = slice.TcoJob?.CopyCalibrationUtf8();
        var flowRecords = (await Task.Run(FlowCalibrationStore.InDirectory(CalibrationRoot).Load)).Value;
        if (closing) return new(ErrorCode.Cancelled);
        var input = new PrintPreprocessInput(summary.Value!, source.RemoteFileName, thumbnail, PrinterThumbnail(CurrentPrinterName(editor.Document.Snapshot())),
            address, PrintPreferences.Default, PrintHeadMapper,   // all off on every open, nothing remembered
            StartMeshTime.FromCalibration(calibration), Vela.Application.Tco.Switches.TcoEstimateSource.Of(calibration))
        {
            Warnings = PrintDialogWarnings(slice.Preview.Warnings, slice.Preview.Conflict),
            Calibration = head => deviceMonitor is { } m && m.Address == address ? FlowCalibrationOf(flowRecords, m, head) : null,
        };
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
        Vela.Application.Device.Control.HeadRefillJob? refill = null;
        var summary = window.Summary;
        var runner = new PrintSendRunner(EnsureUploadService(), PrintStartChannelFactory)
        {
            StartRecords = editor.PrintTimeTables, FlowStarts = FlowStarts, FilamentSettings = filaments,
            // Under the printer's send lock and only once this send may go ahead: another window's print keeps its record. Until the start
            // request goes out the record only says that the printer's own refill has to be put back.
            BeforeConfiguring = () => KeepHeadRefill(refill = Dispatcher.UIThread.Invoke(() => PrepareHeadRefill(address, source.RemoteFileName, map, preferences, summary))),
            KeepRefill = (file, _, _) => KeepHeadRefill(refill is null ? null : refill with { File = file, SentAt = DateTimeOffset.UtcNow }),
        };
        PrintSendCheck Check() => Dispatcher.UIThread.CheckAccess() ? Evaluate() : Dispatcher.UIThread.Invoke(Evaluate);
        PrintSendCheck Evaluate() => PrintSendGate.Evaluate(PrintDialogSummary(window), window.Mapping,
            deviceMonitor is { } m && m.Address == address ? m.Current : null, address, PrintClock(),
            source.CheckCurrent().IsSuccess, editor.LastUploadVerdict is { Allowed: false, Binding: { } b } && b.JobId == source.SliceJobId);
        var progress = new Progress<PrintSendProgress>(p =>
        { if (!ReferenceEquals(PrintDialog, window)) return; pendingPrintProgress = p; if (IsPresentationActive && pendingPrintResult is null) window.ShowProgress(p); });
        var result = new PrintSendResult(PrintSendStage.Failed, "");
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
        finally
        {
            if (result.Stage is PrintSendStage.Failed or PrintSendStage.Cancelled) KeepHeadRefill(refill is null ? null : refill with { SentAt = DateTimeOffset.UnixEpoch });
            if (entered) connection!.PrintSending.Release();
            NotifyWorkspaceState();
        }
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

    internal static Vela.Application.Device.Control.HeadRefillStore HeadRefills { get; set; } = Vela.Application.Device.Control.HeadRefillStore.Default();

    /// <summary>The refill the user chose for this print, with what the heads hold now; null when everything is automatic: then nothing
    /// is kept and no printer setting changes. A choice kept from an earlier print no longer counts, also when the same file is sent
    /// again; only what has to be put back stays in it.</summary>
    private Vela.Application.Device.Control.HeadRefillJob? PrepareHeadRefill(PrinterAddress address, string file, IReadOnlyList<FilamentHead> map, PrintPreferences preferences, PrintJobSummary summary)
    {
        var earlier = HeadRefills.Of(address.PrinterKey);
        if (!preferences.Refill.AnyFor(map.Select(m => m.Head)) || deviceMonitor is not { } monitor || monitor.Address != address || monitor.Current.Status is not { } status)
        {
            if (earlier is not null) KeepHeadRefill(earlier with { File = "", Seen = true });
            return null;
        }
        return new(address.PrinterKey, file, preferences.Refill.Packed, status.AutoRefill == true || earlier is { Restore: true }, false, DateTimeOffset.UtcNow, [.. status.Filaments],
            [.. map.Select(m => new Vela.Application.Device.Control.HeadAssignment(m.Filament, summary.Filaments.FirstOrDefault(f => f.Index == m.Filament)?.Type ?? "", m.Head))]);
    }

    private static void KeepHeadRefill(Vela.Application.Device.Control.HeadRefillJob? job)
    {
        if (job is null) return;   // nothing chosen: nothing to keep
        var kept = HeadRefills.Set(job.PrinterKey, job);
        if (!kept.IsSuccess) Vela.Application.Diagnostics.AppLog.Warning("refill", "chosen refill not kept: " + kept.ErrorCode + " " + kept.Message);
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
    /// (blocking) ones are left out: they already refuse Send. So are the notes on what the slice already put right (the tower moved
    /// away from a model): nothing is left to decide before printing. A path conflict comes first: its banner in the preview goes by
    /// itself, and nothing else tells it.</summary>
    internal IReadOnlyList<string> PrintDialogWarnings(IReadOnlyList<SliceWarning>? warnings, SliceConflict? conflict = null)
    {
        var (slicing, validation) = Vela.Desktop.Notifications.NotificationSources.SliceWarnings(
            warnings?.Where(w => !Vela.Desktop.Notifications.NotificationSources.IsSettled(w)).ToArray(),
            Vela.Desktop.Notifications.NotificationSources.Objects(editor.Document.Snapshot().Geometry?.Json), _ => false,
            Vela.Desktop.Notifications.NotificationSources.LayerLookup(viewport.PreviewSummary));
        // Debug-only warnings (D-UI-029) are listed only while debug mode is on.
        string[] conflicts = conflict is null ? [] : [FormatSliceConflict(conflict)];
        return [.. conflicts, .. slicing.Concat(validation).Where(n => n.Level != Vela.Desktop.Notifications.NotificationLevel.Error && (!n.DebugOnly || DebugSettings.Enabled))
            .Select(n => n.Text)];
    }

    /// <summary>The picture of the print (dialog and print history): the largest PNG the slice embedded in its G-code, the very picture
    /// the printer shows; without one, the active plate's model picture drawn off screen (parts fitted to the square, as the plate
    /// toolbar); only when that has nothing to draw, the old capture of the 3D view (<see cref="PlateThumbnailFactory"/>), which
    /// shows whatever the camera looks at. The original never uses the live view either: Snapmaker Orca 2.4.1 SelectMachine.cpp:3208
    /// (and SendToPrinter.cpp:1309) show the plate's thumbnail_data, an off-screen render zoomed to the plate's objects (Plater.cpp:21011).</summary>
    internal async Task<Bitmap?> PrintPictureAsync(string gcodePath)
    {
        // Largest first; a block that does not decode gives way to the next one.
        foreach (var png in await Task.Run(() => Vela.Application.Thumbnails.GcodeThumbnails.ReadPngs(gcodePath)))
            if (DecodePng(png) is { } fromGcode) return fromGcode;
        try
        {
            var source = ActivePlatePictureSource();
            if (source is { Meshes.Count: > 0 }) return await Task.Run(() => RenderPlatePicture(source, CancellationToken.None));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
        { Vela.Application.Diagnostics.AppLog.Warning("print", "plate picture: " + ex.Message); }
        try { return await (PlateThumbnailFactory ?? CapturePlateThumbnailAsync)(); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
        {
            Vela.Application.Diagnostics.AppLog.Warning("print", "plate thumbnail: " + ex.Message);
            return null;
        }
    }

    private Vela.Application.Thumbnails.PlateThumbnailSource? ActivePlatePictureSource()
    {
        var sources = Vela.Application.Thumbnails.PlateThumbnailSource.From(editor.Document.Snapshot());
        if (sources.Count <= 1) return sources.FirstOrDefault();
        var plates = editor.Plates;
        if (plates.Count == 0) return null;
        var index = plates[Math.Clamp(editor.ActivePlateIndex, 0, plates.Count - 1)].Index;
        return sources.FirstOrDefault(s => s.Plate == index);
    }

    private static Bitmap? DecodePng(byte[] png)
    {
        try { using var stream = new MemoryStream(png); return new Bitmap(stream); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or NullReferenceException)
        {
            Vela.Application.Diagnostics.AppLog.Warning("print", "G-code picture not decoded: " + ex.Message);
            return null;
        }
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
