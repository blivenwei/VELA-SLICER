using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Vela.Application;
using Vela.Application.Diagnostics;
using Vela.Contracts;
namespace Vela.Desktop;

// Presentation of the session-owned Worker recovery. The session decides; this only shows the state (banner over the viewport
// plus the status line), keeps the project view, reloads Worker-backed presentation and offers the manual restart and, when the
// project could not be restored, reopening the saved project. The banner says in plain words what happened, whether unsaved
// changes may be lost and what to do; the ErrorCode and the session's English message stay in the collapsed details and in the log.
public sealed partial class MainWindow
{
    private Border? workerRecoveryBanner;
    private TextBlock? workerRecoveryText;
    private Expander? workerRecoveryDetails;
    private SelectableTextBlock? workerRecoveryDetailsText;
    private Button? workerRestartButton;
    private Button? workerReopenButton;
    private Button? workerRecoveryDismiss;
    internal Border? WorkerRecoveryBanner => workerRecoveryBanner;
    internal TextBlock? WorkerRecoveryBannerText => workerRecoveryText;
    internal Expander? WorkerRecoveryDetails => workerRecoveryDetails;
    internal SelectableTextBlock? WorkerRecoveryDetailsText => workerRecoveryDetailsText;
    internal Button? WorkerRestartButton => workerRestartButton;
    internal Button? WorkerReopenProjectButton => workerReopenButton;
    internal Button? WorkerRecoveryDismissButton => workerRecoveryDismiss;
    internal Task? WorkerRestartOperation { get; private set; }
    internal Task? WorkerReopenOperation { get; private set; }

    internal const string RestartEngineText = "Restart slicing engine";
    internal const string ReopenProjectText = "Reopen the saved project";
    internal const string EngineStillRecoveringText = "The slicing engine is still recovering by itself. Please wait a moment.";

    private static readonly IBrush AmberBackground = ThemePalette.Brush("#FFF4D6"), AmberBorder = ThemePalette.Brush("#E0A100");
    private static readonly IBrush RedBackground = ThemePalette.Brush("#FDECEA"), RedBorder = ThemePalette.Brush("#D93025");

    private Control CreateWorkerRecoveryBanner()
    {
        workerRecoveryText = new TextBlock { Name = "WorkerRecoveryText", FontSize = 13, FontWeight = FontWeight.SemiBold,
            Foreground = ThemePalette.Brush("#262E30"), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        workerRecoveryDetailsText = new SelectableTextBlock { Name = "WorkerRecoveryDetailsText", FontSize = 11,
            Foreground = ThemePalette.Brush("#4A5558"), TextWrapping = TextWrapping.Wrap };
        workerRecoveryDetails = new Expander { Name = "WorkerRecoveryDetails", Header = LocalText.Get("Error details"), IsExpanded = false,
            IsVisible = false, Margin = new Thickness(0, 4, 0, 0), HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = workerRecoveryDetailsText };
        workerRestartButton = new Button { Name = "WorkerRestartButton", Content = LocalText.Get(RestartEngineText), IsVisible = false,
            VerticalAlignment = VerticalAlignment.Top, Padding = new Thickness(12, 3), Margin = new Thickness(8, 0, 0, 0) };
        workerRestartButton.Click += (_, _) => WorkerRestartOperation = RestartWorkerFromUiAsync();
        workerReopenButton = new Button { Name = "WorkerReopenProjectButton", Content = LocalText.Get(ReopenProjectText), IsVisible = false,
            VerticalAlignment = VerticalAlignment.Top, Padding = new Thickness(12, 3), Margin = new Thickness(12, 0, 0, 0) };
        workerReopenButton.Click += (_, _) => WorkerReopenOperation = ReopenSavedProjectFromBannerAsync();
        workerRecoveryDismiss = new Button { Name = "WorkerRecoveryDismiss", Content = "×", IsVisible = false, FontSize = 14,
            VerticalAlignment = VerticalAlignment.Top, Padding = new Thickness(8, 0), Margin = new Thickness(8, 0, 0, 0),
            Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
        ToolTip.SetTip(workerRecoveryDismiss, LocalText.Get("Close"));
        workerRecoveryDismiss.Click += (_, _) => { if (workerRecoveryBanner is not null) workerRecoveryBanner.IsVisible = false; };
        var message = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { workerRecoveryText, workerRecoveryDetails } };
        var row = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(workerRecoveryDismiss, Dock.Right); DockPanel.SetDock(workerRestartButton, Dock.Right); DockPanel.SetDock(workerReopenButton, Dock.Right);
        row.Children.Add(workerRecoveryDismiss); row.Children.Add(workerRestartButton); row.Children.Add(workerReopenButton); row.Children.Add(message);
        workerRecoveryBanner = new Border { Name = "WorkerRecoveryBanner", Child = row, IsVisible = false, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4), Padding = new Thickness(14, 8), Margin = new Thickness(12, 54, 12, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Top, MaxWidth = 900 };
        return workerRecoveryBanner;
    }

    private void AttachWorkerRecovery() => editor.WorkerRecovery += OnWorkerRecovery;
    private void DetachWorkerRecovery() => editor.WorkerRecovery -= OnWorkerRecovery;

    private void OnWorkerRecovery(WorkerRecoveryNotice notice) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (closing) return;
            if (IsPresentationActive) ApplyWorkerRecovery(notice);
            else { pendingWorkspaceRecovery = notice; workspaceTaskStatus = FormatWorkerRecovery(notice); workspaceSceneDirty = true; NotifyWorkspaceState(); }
        });

    internal static bool IsProjectNotRestored(WorkerRecoveryNotice notice) => notice.Stage == WorkerRecoveryStage.Stopped && notice.RestoreFailed;

    // A refused restore is refused again by a restart (same document, same way); only reopening helps.
    private static bool RestartCanHelp(WorkerRecoveryNotice notice) => !(IsProjectNotRestored(notice) && notice.ErrorCode == ErrorCode.Unsupported);

    internal static string FormatWorkerRecovery(WorkerRecoveryNotice notice) => notice.Stage switch
    {
        WorkerRecoveryStage.Restarting => string.Format(System.Globalization.CultureInfo.CurrentCulture,
            LocalText.Get("The slicing engine quit unexpectedly and is restarting (attempt {0} of {1})…"), notice.Attempt, notice.Limit),
        WorkerRecoveryStage.Restored => notice.ActiveSliceFailed
            ? LocalText.Get("The slicing engine was restarted and your project is back. The slice that was running did not finish; please slice again.")
            : LocalText.Get("The slicing engine was restarted and your project is back. The previous slice result is gone; please slice again."),
        WorkerRecoveryStage.Unresponsive => string.IsNullOrWhiteSpace(notice.Message)
            ? LocalText.Get("The slicing engine is not responding. Click \"Restart slicing engine\" to start it again.")
            : LocalText.Get("The slicing engine is not responding and restarting it did not work. Click \"Restart slicing engine\" to try again; if that keeps failing, close the software and open it again."),
        WorkerRecoveryStage.Responsive => "",
        _ when IsProjectNotRestored(notice) && notice.ErrorCode == ErrorCode.Unsupported =>
            LocalText.Get("The slicing engine quit unexpectedly. To keep your changes from being overwritten, the software did not restore this project automatically. Unsaved changes may have been lost. Click \"Reopen the saved project\" before you continue editing."),
        _ when IsProjectNotRestored(notice) =>
            LocalText.Get("The slicing engine quit unexpectedly and was restarted, but this project could not be restored, so automatic restarts have stopped. Unsaved changes may have been lost. Click \"Reopen the saved project\" before you continue editing, or \"Restart slicing engine\" to try again."),
        _ when notice.ErrorCode == ErrorCode.WorkerExited => string.Format(System.Globalization.CultureInfo.CurrentCulture,
            LocalText.Get("The slicing engine quit unexpectedly {0} times in a row, so automatic restarts have stopped. Click \"Restart slicing engine\" to try again; if that keeps failing, close the software and open it again."), notice.Limit),
        _ => LocalText.Get("The slicing engine quit unexpectedly and could not be restarted automatically. Click \"Restart slicing engine\" to try again; if that keeps failing, close the software and open it again."),
    };

    /// <summary>The technical part for the collapsed details: ErrorCode, the unresponsive reason and the engine message.</summary>
    internal static string FormatWorkerRecoveryDetails(WorkerRecoveryNotice notice)
    {
        if (notice.Stage is WorkerRecoveryStage.Restarting or WorkerRecoveryStage.Restored or WorkerRecoveryStage.Responsive) return "";
        var text = notice.ErrorCode.ToString();
        if (notice.Reason != WorkerUnresponsiveReason.None) text += " (" + notice.Reason + ")";
        return string.IsNullOrWhiteSpace(notice.Message) ? text : text + ": " + notice.Message;
    }

    internal void ApplyWorkerRecovery(WorkerRecoveryNotice notice)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (notice.Stage == WorkerRecoveryStage.Responsive)
        {
            if (workerRecoveryBanner is not null) workerRecoveryBanner.IsVisible = false;
            if (status.Text == FormatWorkerRecovery(notice with { Stage = WorkerRecoveryStage.Unresponsive, Message = null })) status.Text = "";
            return;
        }
        var text = FormatWorkerRecovery(notice);
        var details = FormatWorkerRecoveryDetails(notice);
        var failed = notice.Stage is WorkerRecoveryStage.Stopped or WorkerRecoveryStage.Unresponsive;
        if (workerRecoveryBanner is not null)
        {
            workerRecoveryBanner.Background = failed ? RedBackground : AmberBackground;
            workerRecoveryBanner.BorderBrush = failed ? RedBorder : AmberBorder;
            workerRecoveryBanner.IsVisible = true;
            workerRecoveryText!.Text = text;
            workerRecoveryDetailsText!.Text = details;
            workerRecoveryDetails!.IsVisible = details.Length != 0;
            workerRecoveryDetails.IsExpanded = false;
            workerRestartButton!.IsVisible = failed && editor.CanRestartWorker && RestartCanHelp(notice);
            workerReopenButton!.IsVisible = IsProjectNotRestored(notice);
            workerRecoveryDismiss!.IsVisible = notice.Stage == WorkerRecoveryStage.Restored;
        }
        SafeOutputLastVerdict = null;
        if (notice.Stage == WorkerRecoveryStage.Restored)
        {
            parameterSchema = null; parameterSchemaFailure = null; skipSchemaRetryOnce = false;
        }
        if (IsPreviewMode && editor.CurrentPreview is null) SelectMode(false);
        RefreshScene();
        QueueTcoContextRefresh();
        status.Text = text;
    }

    private async Task RestartWorkerFromUiAsync()
    {
        if (closing || workerRestartButton is null) return;
        workerRestartButton.IsEnabled = false;
        try
        {
            var result = await editor.RestartWorkerAsync();
            if (!closing && result.ErrorCode == ErrorCode.Busy)
            {
                AppLog.Write(AppLogLevel.Info, "worker recovery", "manual restart refused: " + result.ErrorCode + " " + result.Message);
                status.Text = LocalText.Get(EngineStillRecoveringText);
            }
        }
        finally { if (!closing) workerRestartButton.IsEnabled = true; }
    }

    // The banner's "reopen the saved project": the file this tab was opened from or last saved to, opened again into this tab.
    private async Task ReopenSavedProjectFromBannerAsync()
    {
        if (closing || busy || editor.IsSlicing || workerReopenButton is null) return;
        var saved = editor.Document.SaveState.CurrentLocation;
        if (saved is null || !File.Exists(saved)) { await Import(ProjectOpenIntent.OpenProject); return; }
        // Pending text edits are offered to the engine first; they may fail against the engine that lost the project, the reopen
        // replaces the document either way.
        await PrepareWorkspaceNavigationAsync();
        if (closing || busy) return;
        busy = true; UpdateAvailability(); workerReopenButton.IsEnabled = false;
        try
        {
            var result = await OpenLocalInputAsync(saved, ProjectOpenIntent.OpenProject, ProjectOpenOrigin.RecentFile, intoCurrentSession: true);
            if (closing) return;
            if (result.IsSuccess) { if (workerRecoveryBanner is not null) workerRecoveryBanner.IsVisible = false; }
            else if (result.ErrorCode != ErrorCode.Cancelled)
            {
                AppLog.Write(AppLogLevel.Warning, "worker recovery", "reopen saved project failed: " + result.ErrorCode + " " + result.Message);
                await ShowError(result.ErrorCode, result.Message);
            }
        }
        catch (Exception ex) { if (!closing) await ShowError(ErrorCode.IoError, ex.Message); }
        finally { busy = false; if (!closing) { UpdateAvailability(); workerReopenButton.IsEnabled = true; } }
    }
}
