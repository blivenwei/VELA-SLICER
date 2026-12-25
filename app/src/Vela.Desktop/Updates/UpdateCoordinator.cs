using Avalonia.Controls;
using Avalonia.Threading;
using Vela.Application;
using Vela.Contracts;
using Vela.Desktop.Notifications;
using Vela.Desktop.Plugins;
using Vela.Update;
namespace Vela.Desktop.Updates;

/// <summary>
/// The update on the UI side (D-PKG-003 5): the check after every start and again every day while the app stays open (switchable, not
/// in command-line isolated instances), the green download arrow left of "Plugins" in the title bar while a newer version is out (owner 12-15: no pop-up, no
/// card, nothing downloaded until the user clicks "Update now"), the update dialog it opens, the download that goes on when the dialog
/// is closed, and "Restart and update" / "Update when I close". Everything slow runs off the UI thread in <see cref="AppUpdateService"/>.
/// </summary>
internal static class UpdateCoordinator
{
    internal const string NoticeKey = "app-update";
    /// <summary>The title-bar arrow's tooltip: a newer version is out / its files are downloaded.</summary>
    internal const string IndicatorText = "Vela Slicer.NET %1% is out. Click to see what's new and update.";
    internal const string DownloadedText = "The update to Vela Slicer.NET %1% is downloaded.";
    internal const string UpdatedText = "Vela Slicer.NET was updated to %1%.";
    internal const string RolledBackText = "The update to %1% did not work (%2%). Vela Slicer.NET %3% was put back; this version will not be offered again.";
    internal const string NotInstalledText = "The update to %1% was not installed: %2%";
    internal const string OnCloseText = "Vela Slicer.NET will be updated to %1% when you close it.";

    private static DesktopUiHost? host;
    private static UpdateOffer? offer;
    private static Task<UpdateDownloadResult>? download;
    private static CancellationTokenSource? downloadCancel;
    private static UpdateDialog? dialog;

    /// <summary>Raised on the UI thread when the download's progress or result changes.</summary>
    internal static event Action? Changed;
    internal static (long Done, long Total) Progress { get; private set; }
    internal static UpdateDownloadResult? LastDownload { get; private set; }
    /// <summary>A download runs: started and no result yet (the result is set before its task completes).</summary>
    internal static bool Downloading => download is not null && LastDownload is null;
    private static readonly CancellationTokenSource startupCancel = new();

    /// <summary>The app is closing: the automatic check stops waiting for GitHub and the daily re-check ends.</summary>
    internal static void CancelStartupCheck()
    {
        try { startupCancel.Cancel(); } catch (ObjectDisposedException) { }
    }
    internal static UpdateOffer? Offer => offer;
    internal static AppUpdateService Service => AppUpdateService.Current;

    internal static void Attach(DesktopUiHost attached) => host = attached;

    internal static void ResetForTests()
    {
        host = null; offer = null; download = null; downloadCancel = null; dialog = null; LastDownload = null; Progress = default; Changed = null;
        available = null; stagedVersion = null; IndicatorChanged = null; Recheck = null;
    }

    // ---- the title-bar arrow (owner 12-15) ----

    private static ReleaseInfo? available;
    private static UpdateVersion? stagedVersion;

    /// <summary>Raised on the UI thread when the arrow appears, disappears or its version changes.</summary>
    internal static event Action? IndicatorChanged;

    /// <summary>The version the arrow offers, or null when no newer version is known (the arrow is hidden).</summary>
    internal static UpdateVersion? IndicatorVersion => available?.Version ?? stagedVersion;

    /// <summary>The arrow's tooltip.</summary>
    internal static string IndicatorTip => IndicatorVersion is not { } v ? ""
        : F(available is null || LastDownload is { Success: true } && offer?.Release.Version == v ? DownloadedText : IndicatorText, v.ToString());

    /// <summary>A newer release is out: the arrow offers it (nothing else is shown, nothing is downloaded). The latest check is what
    /// counts: a release withdrawn since an earlier check, or a version an earlier run downloaded that is no longer the latest, is not
    /// offered any more.</summary>
    internal static void ShowIndicator(ReleaseInfo release)
    {
        available = release;
        if (stagedVersion is { } s && s != release.Version) stagedVersion = null;
        IndicatorChanged?.Invoke();
    }

    /// <summary>A newer version is downloaded (an earlier run staged it): the arrow offers to install it.</summary>
    internal static void ShowIndicator(UpdateVersion staged)
    {
        stagedVersion = staged;
        IndicatorChanged?.Invoke();
    }

    /// <summary>A check the user asked for found nothing newer: the arrow goes, unless a download is running or finished.</summary>
    private static void HideIndicator()
    {
        if (Downloading || LastDownload is { Success: true } || stagedVersion is not null) return;
        if (available is null) return;
        available = null;
        IndicatorChanged?.Invoke();
    }

    /// <summary>The arrow was clicked: the update dialog for the offered version.</summary>
    internal static Task OpenFromIndicatorAsync()
    {
        if (available is { } release) return ShowDialogAsync(release);
        if (stagedVersion is { } staged) return ShowReadyAsync(staged);
        return Task.CompletedTask;
    }

    private static MainWindow? Active => host?.ActiveWorkspace;
    internal static Window? Owner => host?.HostWindow;
    internal static bool WorkspaceBusy => host?.Windows.Any(w => w.WorkspaceHasRunningTask) == true;

    /// <summary>After start-up (the guide and the WebView2 offer are done): confirms a start after an update, shows the updater's outcome
    /// once, offers an already downloaded update, else checks; then starts the re-check every <see cref="AppUpdateService.RecheckInterval"/>
    /// while the app stays open (D-PKG-003 v0.4).</summary>
    internal static Task StartupAsync() =>
        StartupAsync(Vela.Desktop.Cli.DeviceCommands.IsolatedInstance || NoActivateHook.TestInstance, AppUpdateService.RecheckInterval, Task.Delay, startupCancel.Token);

    /// <summary>The re-check that runs while the app stays open; null until the start-up check started it. Tests wait on it.</summary>
    internal static Task? Recheck { get; private set; }

    /// <summary><see cref="StartupAsync()"/> with the instance kind, the re-check interval, the wait and the app's closing token given
    /// (tests drive the wait).</summary>
    internal static async Task StartupAsync(bool isolated, TimeSpan interval, Func<TimeSpan, CancellationToken, Task> wait, CancellationToken ct)
    {
        var service = Service;
        UpdateOutcome? outcome = null;
        UpdateVersion? staged = null;
        bool due = false;
        try
        {
            (outcome, staged, due) = await Task.Run(() =>
            {
                service.ConfirmStarted();
                var o = service.Installed is null ? null : service.TakeOutcome();
                if (o?.Result == UpdateOutcome.RolledBack && UpdateVersion.TryParse(o.To, out var failed)) service.Skip(failed);
                if (service.Installed is not null) service.CleanStaging();
                var s = service.Installed is null ? null : service.Staged();
                return (o, s, !isolated && service.AutomaticCheckEnabled());
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Vela.Application.Diagnostics.AppLog.Warning("update", "start-up check: " + ex.Message); return; }
        if (outcome is not null) ShowOutcome(outcome);
        if (staged is { } v) { ShowIndicator(v); return; }
        // An isolated or test instance never checks; a user who switched the check off is not checked for while the app runs either (the
        // switch is read again before every re-check, so switching it off later also stops the re-check).
        if (!due) return;
        await CheckAutomaticallyAsync(service, recheck: false, ct);
        if (ct.IsCancellationRequested) return;
        Recheck = RecheckAsync(service, interval, wait, ct);
    }

    /// <summary>One automatic check: an available version shows the arrow (no pop-up, nothing downloaded). A failed check (offline,
    /// GitHub's 60-an-hour limit for unsigned-in clients, a connection cut while reading) is only logged; the user is not told.
    /// <paramref name="recheck"/>: the re-check while the app is open, where the latest answer counts (a withdrawn release's arrow goes,
    /// as after a manual check) and a download started while GitHub was answering keeps its arrow.</summary>
    private static async Task CheckAutomaticallyAsync(AppUpdateService service, bool recheck, CancellationToken ct)
    {
        CheckResult result;
        try { result = await service.CheckAsync(manual: false, ct); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException or ArgumentException)
        { Vela.Application.Diagnostics.AppLog.Warning("update", "automatic check: " + ex.Message); return; }
        if (ct.IsCancellationRequested) return;
        if (recheck && UpdateInHand) return;
        if (result.Kind == CheckKind.Available && result.Release is { } release) ShowIndicator(release);
        else if (recheck && result.Kind == CheckKind.UpToDate) HideIndicator();
    }

    /// <summary>An update is downloading, downloaded or about to be installed: the arrow already offers it.</summary>
    private static bool UpdateInHand => Downloading || LastDownload is { Success: true } || stagedVersion is not null || AppUpdateService.PendingApply is not null;

    /// <summary>The app stays open: every <paramref name="interval"/> the check runs again (one GitHub request a day, far below the
    /// limit), while the switch is on and no update is downloading, downloaded or about to be installed (the arrow already offers it;
    /// the next start checks again). Runs on the caller's (UI) context; ends when the app closes. Never throws.</summary>
    private static async Task RecheckAsync(AppUpdateService service, TimeSpan interval, Func<TimeSpan, CancellationToken, Task> wait, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await wait(interval, ct);
                if (ct.IsCancellationRequested) return;
                if (UpdateInHand) continue;
                if (!await Task.Run(service.AutomaticCheckEnabled, ct)) continue;
                await CheckAutomaticallyAsync(service, recheck: true, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException or ArgumentException or OperationCanceledException)
            { Vela.Application.Diagnostics.AppLog.Warning("update", "re-check: " + ex.Message); }
        }
    }

    private static void ShowOutcome(UpdateOutcome outcome)
    {
        var text = outcome.Result switch
        {
            UpdateOutcome.Updated => F(UpdatedText, outcome.To ?? ""),
            UpdateOutcome.RolledBack => F(RolledBackText, outcome.To ?? "", outcome.Reason ?? "", outcome.From ?? ""),
            _ => F(NotInstalledText, outcome.To ?? "", outcome.Reason ?? ""),
        };
        Vela.Application.Diagnostics.AppLog.Info("update", "outcome: " + outcome.Result + " " + outcome.From + " -> " + outcome.To + " " + outcome.Reason);
        Active?.Notifications.Push(new Notification
        {
            Kind = NotificationKind.Custom, Key = NoticeKey + "-outcome", Text = text,
            Level = outcome.Result == UpdateOutcome.Updated ? NotificationLevel.Regular : NotificationLevel.Warning,
            DurationSeconds = outcome.Result == UpdateOutcome.Updated ? 20 : 0,
        });
    }

    /// <summary>"Check for updates" (About window, menu): the result for the caller to show (the About window says "You have the latest
    /// version" when nothing is newer); an available version shows the arrow and opens the dialog, as the user asked.</summary>
    internal static async Task<CheckResult> CheckManuallyAsync(Window? owner)
    {
        var result = await Service.CheckAsync(manual: true, CancellationToken.None);
        if (result.Kind == CheckKind.Available && result.Release is { } release) { ShowIndicator(release); _ = ShowDialogAsync(release, owner); }
        else if (result.Kind == CheckKind.UpToDate) HideIndicator();
        return result;
    }

    internal static async Task ShowDialogAsync(ReleaseInfo release, Window? owner = null)
    {
        if (dialog is { } open) { open.Activate(); return; }
        var window = owner ?? Owner;
        if (window is null) return;
        dialog = new UpdateDialog(release);
        DialogChrome.Apply(dialog);
        try { await dialog.ShowDialog(window); }
        finally { dialog = null; }
    }

    /// <summary>The dialog for a downloaded version (from the "downloaded" card or after a restart).</summary>
    internal static async Task ShowReadyAsync(UpdateVersion version)
    {
        var result = await Service.CheckAsync(manual: true, CancellationToken.None);
        if (result.Release is { } release && release.Version == version) await ShowDialogAsync(release);
        else if (result.Release is { } newer && newer.Version > version) { ShowIndicator(newer); await ShowDialogAsync(newer); }
        else if (result.Kind == CheckKind.Failed && Owner is { } owner)
        {
            // Offline: the staged files are still good; offer to install them without the notes.
            var info = new ReleaseInfo(version, "v" + version, Service.Endpoints.ReleasesPage, null, "", new Dictionary<string, StoreAsset>());
            await ShowDialogAsync(info, owner);
        }
    }

    internal static Task<UpdateOffer> PrepareAsync(ReleaseInfo release) => Task.Run(() => Service.PrepareAsync(release, CancellationToken.None));

    /// <summary>Starts (or joins) the download of <paramref name="prepared"/>; it goes on when the dialog is closed; afterwards the arrow
    /// opens the dialog at "Restart and update".</summary>
    internal static Task<UpdateDownloadResult> StartDownload(UpdateOffer prepared)
    {
        if (download is { IsCompleted: false } running) return running;
        offer = prepared;
        downloadCancel = new CancellationTokenSource();
        var token = downloadCancel.Token;
        var progress = new Progress<(long Done, long Total)>(p => { Progress = p; Changed?.Invoke(); });
        LastDownload = null;
        download = Run();
        Changed?.Invoke();
        return download;

        async Task<UpdateDownloadResult> Run()
        {
            UpdateDownloadResult result;
            try { result = await Task.Run(() => Service.DownloadAsync(prepared, progress, token), token); }
            catch (OperationCanceledException) { result = new(false, StoreProblem.Cancelled); }
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                LastDownload = result;
                Changed?.Invoke();
                if (result.Success) ShowIndicator(prepared.Release);
                IndicatorChanged?.Invoke();
            });
            return result;
        }
    }

    internal static void CancelDownload() => downloadCancel?.Cancel();

    /// <summary>"Restart and update": refused while a project task runs; closes the app as the close button does (unsaved work is asked
    /// first) and the updater takes over. Cancelled when the user kept the app open.</summary>
    internal static async Task<KernelResult> RestartAndUpdateAsync(UpdateVersion version)
    {
        if (WorkspaceBusy) return new(ErrorCode.Busy);
        if (Avalonia.Application.Current is not App app) return new(ErrorCode.InternalError, "No app.");
        AppUpdateService.PendingApply = new PendingUpdate(version, Relaunch: true);
        var result = await app.RequestUpdateRestartAsync();
        if (!result.IsSuccess) AppUpdateService.PendingApply = null;
        return result;
    }

    /// <summary>"Update when I close": the updater runs when the app is closed next; the new version starts the next time the user starts it.</summary>
    internal static void UpdateOnClose(UpdateVersion version)
    {
        AppUpdateService.PendingApply = new PendingUpdate(version, Relaunch: false);
        Vela.Application.Diagnostics.AppLog.Info("update", version + " will be installed when the app closes");
        Active?.Notifications.Push(new Notification
        {
            Kind = NotificationKind.Custom, Level = NotificationLevel.Regular, Key = NoticeKey, DurationSeconds = 10, Text = F(OnCloseText, version.ToString()),
        });
    }

    internal static void OpenPage(string url)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        { Vela.Application.Diagnostics.AppLog.Warning("update", "browser not opened: " + ex.Message); }
    }

    internal static string F(string template, params string[] values)
    {
        var text = LocalText.Get(template);
        for (var i = 0; i < values.Length; i++) text = text.Replace("%" + (i + 1) + "%", values[i], StringComparison.Ordinal);
        return text;
    }
}
