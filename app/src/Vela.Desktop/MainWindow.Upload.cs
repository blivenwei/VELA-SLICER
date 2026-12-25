using System.Globalization;
using Avalonia.Controls;
using Avalonia.Threading;
using Vela.Application.Upload;
using Vela.Contracts;
using Vela.Desktop.Upload;
namespace Vela.Desktop;

/// <summary>The upload queue. Every attempt goes through EditorSession's gate, then the per-printer queue; nothing here can
/// start a print. "Print plate" opens the print dialog first, whose explicit Send uploads through this queue and only then may
/// start the print.</summary>
public sealed partial class MainWindow
{
    private Button? printButton;
    private PrinterUploadService? uploadService;
    private UploadQueueWindow? uploadWindow;
    private Action? uploadChangedObserver;
    private readonly HashSet<Guid> projectUploadJobs = new();
    private readonly HashSet<Task<KernelResult<Guid>>> uploadAdmissions = new();
    private int pendingUploadAdmissions;
    internal bool HasProjectUploads => pendingUploadAdmissions > 0 || uploadService?.Jobs.Any(j => projectUploadJobs.Contains(j.JobId)
        && j.State is UploadJobState.Queued or UploadJobState.Uploading) == true;
    private int ProjectUploadCount => pendingUploadAdmissions + (uploadService?.Jobs.Count(j => projectUploadJobs.Contains(j.JobId)
        && j.State is UploadJobState.Queued or UploadJobState.Uploading) ?? 0);
    internal PrinterAddressStore PrinterAddresses { get; set; } = PrinterAddressStore.Default();
    /// <summary>Test seam: the LAN scan of the printer address dialog (default: the registered agents' scans).</summary>
    internal Func<Action<LanPrinter>, CancellationToken, Task<IReadOnlyList<LanPrinter>>> PrinterDiscovery { get; set; } = PrinterAgents.FindLanPrintersAsync;
    internal PrinterUploadService? UploadService => uploadService;

    private const string UploadTip = "Choose the print options, then send to the printer and start printing";

    private void InitializePrinterUpload(Button print)
    {
        printButton = print;
        localized.Bind(print, UploadTip, LocalizedTarget.Tooltip);
        print.Click += async (_, _) => await RunPrintSelection();
    }

    private void RefreshUploadAvailability()
    {
        if (printButton is not null) printButton.IsEnabled = PrintEnabled;
    }

    internal async Task<KernelResult> UploadCurrentPlateAsync()
    {
        Dispatcher.UIThread.VerifyAccess();
        if (closing) return new(ErrorCode.Cancelled);
        var loaded = PrinterAddresses.Load();
        var address = loaded.IsSuccess ? loaded.Value : null;
        if (address is null)
        {
            address = await EditPrinterAddressAsync();
            if (address is null || closing) return new(ErrorCode.Cancelled);
        }
        await editor.RefreshDimensionCalibrationAsync();   // another program's calibration write outdates the result
        if (closing) return new(ErrorCode.Cancelled);
        var captured = editor.CaptureUploadSource();
        if (!captured.IsSuccess)
        {
            await ShowError(captured.ErrorCode, captured.ErrorCode == ErrorCode.InvalidArgument ? LocalText.Get("Slice the plate before uploading.") : captured.Message);
            return new(captured.ErrorCode, captured.Message);
        }
        var service = EnsureUploadService();
        ShowUploadQueue();
        pendingUploadAdmissions++; NotifyWorkspaceState();
        KernelResult<Guid> queued;
        var admission = service.EnqueueAsync(address, captured.Value!);
        uploadAdmissions.Add(admission);
        try
        {
            queued = await admission;
            if (queued.Value != Guid.Empty) projectUploadJobs.Add(queued.Value);
        }
        finally { uploadAdmissions.Remove(admission); pendingUploadAdmissions--; NotifyWorkspaceState(); }
        if (IsPresentationActive) status.Text = queued.IsSuccess ? LocalText.Get("Added to the upload queue")
            : string.Format(CultureInfo.CurrentCulture, LocalText.Get("Upload could not be queued: {0}"), queued.ErrorCode);
        return new(queued.ErrorCode, queued.Message);
    }

    private PrinterUploadService EnsureUploadService()
    {
        if (uploadService is not null) return uploadService;
        uploadService = DesktopDeviceRuntime.Shared.Uploads;
        uploadChangedObserver = () => Dispatcher.UIThread.Post(() => { NotifyWorkspaceState(); if (IsPresentationActive) RenderUploadQueue(); });
        uploadService.Changed += uploadChangedObserver;
        return uploadService;
    }

    private void ShowUploadQueue()
    {
        if (uploadWindow is { } open) { open.Activate(); RenderUploadQueue(); return; }
        var window = new UploadQueueWindow();
        var view = window.View;
        view.AddressButton.Click += async (_, _) => { await EditPrinterAddressAsync(window); RenderUploadQueue(); };
        view.RetryRequested = async id => { if (uploadService is { } s) await s.RetryAsync(id); };
        view.ConfirmRequested = id => uploadService?.ConfirmDelivered(id);
        view.CancelRequested = id => uploadService?.Cancel(id);
        view.ShowBlockedRequested = job => { if (job.BlockedVerdict is { Allowed: false } verdict && !closing) ShowUploadBlocked(verdict); };
        view.LiveViewAvailable = CanOpenLiveView;
        view.LiveViewRequested = job => { if (CanOpenLiveView(job)) OpenLivePrintWindow(job.PrinterKey); };
        window.Closed += (_, _) => { if (ReferenceEquals(uploadWindow, window)) uploadWindow = null; };
        uploadWindow = window;
        RenderUploadQueue();
        _ = ShowWorkspaceModelessAsync(window);
    }

    private void RenderUploadQueue()
    {
        if (uploadWindow is null || !IsPresentationActive) return;
        var loaded = PrinterAddresses.Load();
        uploadWindow.View.Render(loaded.IsSuccess ? loaded.Value : null, uploadService?.Jobs ?? []);
    }

    /// <summary>The printer address dialog; <paramref name="host"/> pre-fills the host (a printer picked from the device selector's
    /// "Other Device").</summary>
    private async Task<PrinterAddress?> EditPrinterAddressAsync(Window? owner = null, string? host = null)
    {
        var loaded = PrinterAddresses.Load();
        var dialog = new PrinterAddressWindow(PrinterAddresses, loaded.IsSuccess ? loaded.Value : null) { Discover = PrinterDiscovery };
        if (host is { Length: > 0 }) dialog.View.HostBox.Text = host;
        if (!loaded.IsSuccess) dialog.View.ShowMessage(false, string.Format(CultureInfo.CurrentCulture, LocalText.Get("The saved printer address could not be read: {0}"), loaded.Message));
        else if (loaded.Message is not null) dialog.View.ShowMessage(false, LocalText.Get("The saved API key could not be read. Enter it again."));
        DialogChrome.Apply(dialog);
        var edited = await dialog.ShowDialog<PrinterAddress?>(owner ?? DialogOwner);
        // Removed in the dialog (it closes with null like Cancel, the store is empty now): every entry point stops using the old
        // printer, not only the device page: this workspace detaches from it and an open print window bound to it closes. The shared
        // runtime keeps an established connection as after any address change (presenters borrow it; it never stops monitoring under
        // another workspace) until the application exits.
        if (edited is null && loaded is { IsSuccess: true, Value: not null } && !closing && PrinterAddresses.Load() is { IsSuccess: true, Value: null })
        {
            PrintDialog?.Close();
            RestartDeviceMonitor(null);
        }
        return edited;
    }

    private bool uploadCloseConfirmed, uploadCloseDialogOpen;

    /// <summary>Close hook: with queued/active uploads ask first. Returns true when this close attempt is held
    /// for the dialog (the caller keeps e.Cancel). A borrowed-presentation close is programmatic and not asked.</summary>
    private bool InterceptCloseForUploads()
    {
        if (uploadCloseConfirmed || preserveManagedSessionOnClose || !HasProjectUploads) return false;
        if (!uploadCloseDialogOpen) { uploadCloseDialogOpen = true; _ = ConfirmCloseWithUploadsAsync(ProjectUploadCount); }
        return true;
    }

    private async Task ConfirmCloseWithUploadsAsync(int count)
    {
        try
        {
            var built = BuildUploadCloseConfirmation(count);
            await ShowWorkspaceDialogAsync(built.Window);
            if (!await built.Decision) return;
            uploadCloseConfirmed = true;
        }
        finally { uploadCloseDialogOpen = false; }
        Close();
    }

    internal static (Window Window, Task<bool> Decision) BuildUploadCloseConfirmation(int count)
    {
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new Window { Title = LocalText.Get("Upload incomplete"), Name = "UploadCloseConfirm", Width = 420, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = ShellStyles.SourceFont, FontSize = 12 };
        var panel = new StackPanel { Margin = new Avalonia.Thickness(20), Spacing = 18 };
        panel.Children.Add(new TextBlock { Name = "UploadCloseMessage", TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            Text = string.Format(CultureInfo.CurrentCulture, LocalText.Get("{0} uploads are still unfinished. Closing will cancel them."), count) });
        var keep = new Button { Name = "UploadCloseKeep", Content = LocalText.Get("Keep open"), IsDefault = true, IsCancel = true, Padding = new Avalonia.Thickness(14, 4) };
        var close = new Button { Name = "UploadCloseAnyway", Content = LocalText.Get("Close anyway"), Padding = new Avalonia.Thickness(14, 4) };
        keep.Click += (_, _) => { decision.TrySetResult(false); window.Close(); };
        close.Click += (_, _) => { decision.TrySetResult(true); window.Close(); };
        window.Closed += (_, _) => decision.TrySetResult(false);
        panel.Children.Add(new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right, Children = { keep, close } });
        window.Content = panel;
        return (window, decision.Task);
    }

    private async Task StopPrinterUploadAsync()
    {
        // Only this project's explicit send is cancelled. Its source editor stays alive until the gate settles.
        printSendCancel?.Cancel();
        if (DeviceCommandTask is { IsCompleted: false } command)
            try { await command; } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ErrorCode.InternalError + ": device command cleanup: " + ex); }
        if (PrintSendTask is { IsCompleted: false } send)
            try { await send; } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ErrorCode.InternalError + ": print send cleanup: " + ex); }
        foreach (var admission in uploadAdmissions.ToArray())
        {
            try { var admitted = await admission; if (admitted.Value != Guid.Empty) projectUploadJobs.Add(admitted.Value); }
            catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ErrorCode.InternalError + ": upload admission cleanup: " + ex); }
        }
        if (uploadService is { } ownedQueue)
            foreach (var id in ownedQueue.Jobs.Where(j => projectUploadJobs.Contains(j.JobId)
                && j.State is UploadJobState.Queued or UploadJobState.Uploading).Select(j => j.JobId))
            {
                // A force-close cancels only work captured from this editor, never another project's queue rows.
                ownedQueue.Cancel(id);
                await ownedQueue.WaitSettledAsync(id);
            }
        PrintDialog?.Close();
        uploadWindow?.Close();
        uploadWindow = null;
        if (uploadService is { } service && uploadChangedObserver is { } changed) service.Changed -= changed;
        uploadChangedObserver = null; uploadService = null;
        DetachSharedDevice();
    }
}
