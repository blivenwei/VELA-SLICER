using Avalonia.Controls;
using Vela.Contracts;
using Vela.Desktop.Web;
using Vela.Localization;

namespace Vela.Desktop;

/// <summary>Home tab: laid over the work area like the Device page; shown at a start without a file, hidden by Prepare / Preview / Device. A model
/// downloaded from the online page opens like a recent file (unsaved changes asked first, foreign printer projects converted to U1)
/// and ends in Prepare.</summary>
public partial class MainWindow
{
    private ContentControl? homeHost;
    private Button? homeTab;
    private HomePageShare? homeShare;

    /// <summary>The Home page of every project tab of one tab window (owner 12-09): one page whose online sources keep their state (tab,
    /// keyword, loaded pages, scroll, the open model window) like a browser tab, moved into the tab that shows Home. A window without
    /// tabs has its own.</summary>
    private HomePageShare HomeShare => homeShare ??= JoinShare(new HomePageShare());

    private HomePageShare JoinShare(HomePageShare share) { share.Join(this); return share; }

    /// <summary>The tab host's page for all its tabs; set before the tab shows Home for the first time.</summary>
    internal void ShareHomePage(HomePageShare share)
    {
        if (ReferenceEquals(homeShare, share)) return;
        homeShare?.Leave(this);
        homeShare = JoinShare(share);
    }

    /// <summary>The page while this window holds it, else null.</summary>
    private HomePage? homePage => homeShare is { } share && ReferenceEquals(share.Holder, this) ? share.Page : null;

    internal HomePage? HomePageView => homePage;

    /// <summary>Downloaded models land here: user-data\downloads or the folder chosen in the settings.</summary>
    internal static string HomeDownloadFolder() => DownloadFolderSetting.Current;

    /// <summary>A slicer link from the command line or the single-instance pipe: Home in front, then the plugin web source that takes
    /// the link (once the plugins have loaded) downloads its file and opens it like a model downloaded from the page.</summary>
    internal async Task<KernelResult> OpenSlicerLinkAsync(string link, CancellationToken ct)
    {
        if (closing) return new(ErrorCode.Cancelled);
        ShowHomePage();
        if (homePage is null) return new(ErrorCode.Busy, "Home is not available now.");
        var result = await homePage.OpenLinkAsync(link, ct);
        if (!result.IsSuccess && result.ErrorCode != ErrorCode.Cancelled && !closing)
        {
            Vela.Application.Diagnostics.AppLog.Warning("home", "link not opened: " + result.ErrorCode + " " + result.Message);
            status.Text = string.Format(System.Globalization.CultureInfo.CurrentCulture, LocalText.Get("Download failed ({0})."), (int)result.ErrorCode);
        }
        return result;
    }

    /// <summary>The start page of the process is settled: only the first tab of a start without a file opens on Home, every other tab in
    /// Prepare. A start with a file (double click, "Open with", command line) settles it before its tab is shown (D-HOME-001).</summary>
    internal static bool HomeShownAtStart { get; set; }

    private void ShowHomeAtStartOnce()
    {
        if (HomeShownAtStart) return;
        HomeShownAtStart = true;
        ShowHomePage();
    }

    private Control CreateHomePage()
    {
        homeHost = new ContentControl { Name = "HomeHost", IsVisible = false, Background = ShellStyles.Surface };
        return homeHost;
    }

    private void InitializeHomeTab(Button button)
    {
        homeTab = button;
        button.Name = "HomeTab";
        button.IsEnabled = true;
        button.Click += (_, _) => ShowHomePage();
        // The page is released with the last window of its share; a language change rebuilds it (HomePageShare).
        Closed += (_, _) => homeShare?.Leave(this);
    }

    /// <summary>Moves the shared page into this window's Home host (out of the tab that held it, where it is hidden first), creating it
    /// the first time or after a language change.</summary>
    private HomePage ClaimHomePage()
    {
        var share = HomeShare;
        if (!ReferenceEquals(share.Holder, this)) share.Detach();
        share.Page ??= new HomePage(Path.Combine(Vela.Application.DataRoot.Root, "WebView2"),
            Vela.Desktop.Plugins.PluginHost.Current, Vela.Desktop.Plugins.PluginHost.Current is null ? null : share.Services, share.LocalServices);
        if (!ReferenceEquals(homeHost!.Content, share.Page)) homeHost.Content = share.Page;
        share.Holder = this;
        share.Page.SetCovered(ShownBusyTask is not null || ImageViewerOverlay.AnyOpen);
        return share.Page;
    }

    /// <summary>The tab leaves the front (another tab is shown): its Home, if shown, hides like leaving Home.</summary>
    private void SuspendHomePage() => homePage?.SetShown(false);

    /// <summary>The tab comes back to the front on Home: the page comes back here (if another tab took it) and is shown again.</summary>
    private void ResumeHomePage()
    {
        if (closing || homeHost is not { IsVisible: true } || homeShare is null) return;
        ClaimHomePage().SetShown(true);
    }

    /// <summary>
    /// One Home page for the tabs of a tab window (owner 12-09: the online pages keep their state like a browser tab): the window
    /// showing Home holds it (its Home host is the page's parent); another tab takes it with <see cref="ClaimHomePage"/>. Plugin
    /// services go to the holder, else to the last open window. A language change rebuilds the page; the last window leaving
    /// releases it (downloads cancelled and awaited, browsers closed).
    /// </summary>
    internal sealed class HomePageShare
    {
        private readonly List<MainWindow> members = [];

        internal HomePageShare()
        {
            Services = new RoutedHomeServices(this);
            LocalServices = new RoutedLocalServices(this);
        }

        internal HomePage? Page { get; set; }
        internal MainWindow? Holder { get; set; }
        internal Vela.Desktop.Plugins.IPluginHomeServices Services { get; }
        internal IHomeLocalServices LocalServices { get; }
        internal int Members => members.Count;

        private MainWindow? Target => Holder is { closing: false } holder ? holder : members.LastOrDefault(m => !m.closing) ?? Holder ?? members.LastOrDefault();

        internal void Join(MainWindow window)
        {
            if (members.Contains(window)) return;
            members.Add(window);
            if (members.Count == 1) LocalText.Current.Changed += Rebuild;
        }

        internal void Leave(MainWindow window)
        {
            if (!members.Remove(window)) return;
            if (ReferenceEquals(Holder, window)) Detach();
            if (members.Count > 0) return;
            LocalText.Current.Changed -= Rebuild;
            Page?.ReleasePlugins();
            Page = null;
        }

        /// <summary>Takes the page out of its holder's Home host; it is hidden (running handlers stop, the state stays).</summary>
        internal void Detach()
        {
            if (Holder is not { } holder) return;
            Holder = null;
            Page?.SetShown(false);
            var top = Page is { } page ? TopLevel.GetTopLevel(page) : null;
            if (holder.homeHost is { } host && ReferenceEquals(host.Content, Page)) host.Content = null;
            // Layout still queued for the page in its old window would run there after the move (another top level).
            top?.UpdateLayout();
        }

        /// <summary>The page's texts and the sites' language follow the UI language: a new page, in the holder if there is one.</summary>
        private void Rebuild()
        {
            if (Page is null) return;
            var holder = Holder;
            Detach();
            Page.ReleasePlugins();
            Page = null;
            if (holder is { closing: false, homeHost: not null }) holder.ClaimHomePage().SetShown(holder.homeHost.IsVisible && holder.IsPresentationActive);
        }

        private sealed class RoutedHomeServices(HomePageShare share) : Vela.Desktop.Plugins.IPluginHomeServices
        {
            private Vela.Desktop.Plugins.IPluginHomeServices? To => share.Target?.PluginHomeServices;
            public Vela.Desktop.Plugins.IPluginProgress BeginProgress(string title, string detail, Action cancel) =>
                To?.BeginProgress(title, detail, cancel) ?? NoProgress.Instance;
            public Task<Vela.Desktop.Plugins.PluginOpenOutcome> OpenAsync(IReadOnlyList<string> paths) =>
                To?.OpenAsync(paths) ?? Task.FromResult(Vela.Desktop.Plugins.PluginOpenOutcome.NotNow);
            public string DownloadFolder() => HomeDownloadFolder();
            public void Notify(string text) => To?.Notify(text);
            public Task<IReadOnlyList<string>?> ChooseAsync(IReadOnlyList<string> items, string title, CancellationToken ct) =>
                To?.ChooseAsync(items, title, ct) ?? Task.FromResult<IReadOnlyList<string>?>(null);
            public Task OpenModelAsync(ModelFileDownload download)
            {
                if (To is { } to) return to.OpenModelAsync(download);
                download.Discard();
                return Task.CompletedTask;
            }
            public bool ModelDownloadBusy => To?.ModelDownloadBusy ?? true;
        }

        /// <summary>The recent files and print history pages (D-HOME-004) act through the window showing Home.</summary>
        private sealed class RoutedLocalServices(HomePageShare share) : IHomeLocalServices
        {
            private IHomeLocalServices? To => share.Target?.HomeLocalServices;
            public Vela.Application.RecentProjectStore RecentProjects => To?.RecentProjects
                ?? new Vela.Application.RecentProjectStore(Path.Combine(Vela.Application.DataRoot.Root, "recent-projects.json"), RecentLimit);
            public Vela.Application.PrintHistory.PrintHistoryStore PrintHistory => MainWindow.PrintHistory;
            public Task OpenProjectAsync(string path) => To?.OpenProjectAsync(path) ?? Task.CompletedTask;
            public Task<bool> ConfirmAsync(string title, string message) => To?.ConfirmAsync(title, message) ?? Task.FromResult(false);
            public void Notify(string text) => To?.Notify(text);
            public Vela.Application.Upload.PrinterAddress? ConfiguredPrinter() => To?.ConfiguredPrinter();
            public bool ReadsJobHistory(Vela.Application.Upload.PrinterAddress address) => To?.ReadsJobHistory(address) ?? false;
            public Task OpenOnlinePluginsAsync() => To?.OpenOnlinePluginsAsync() ?? Task.CompletedTask;
        }

        private sealed class NoProgress : Vela.Desktop.Plugins.IPluginProgress
        {
            internal static readonly NoProgress Instance = new();
            public void Report(double value) { }
            public void End() { }
            public void Fail(string text) { }
        }
    }

    private bool modelDownloadRunning;

    /// <summary>A model from Home: the busy card shows "Downloading model…" with the percent and Cancel at once, then "Opening …". A
    /// failure keeps the card with "Download failed (code)." only. One model at a time: another one handed over meanwhile is dropped.</summary>
    internal async Task DownloadAndOpenModelAsync(ModelFileDownload download)
    {
        if (closing || modelDownloadRunning) { download.Discard(); return; }
        modelDownloadRunning = true;
        try
        {
            using var cancel = new CancellationTokenSource();
            var task = BeginBusyTask(LocalText.Get(DownloadingModelText), Path.GetFileName(download.Path), cancel.Cancel);
            KernelResult saved;
            try { saved = await download.Save(new Progress<double>(v => UpdateBusyTask(task, v)), cancel.Token); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException or OperationCanceledException)
            { saved = ex is OperationCanceledException ? new(ErrorCode.Cancelled) : new(ErrorCode.IoError, ex.Message); }
            if (!saved.IsSuccess && saved.ErrorCode != ErrorCode.Cancelled && !closing) { FailBusyTask(task, OnlineFailureText.Download(saved.Message)); return; }
            EndBusyTask(task);
            if (saved.IsSuccess) await OpenDownloadedModelAsync(download.Path);
        }
        finally { modelDownloadRunning = false; }
    }

    internal void ShowHomePage()
    {
        if (closing || homeHost is null) return;
        if (!CloseOtherModelTools(retry: ShowHomePage)) return;
        HideDevicePage();
        HideProjectInfoPage();
        HideCalibrationPage();
        homeHost.IsVisible = true;
        ClaimHomePage().SetShown(true);
        if (slicePrintActions is not null) slicePrintActions.IsVisible = false;
        SideMenu?.Close();
        foreach (var (tab, _) in notebookTabs) tab.Classes.Remove("selected");
        homeTab?.Classes.Add("selected");
    }

    private void HideHomePage()
    {
        if (homeHost is not { IsVisible: true }) return;
        homeHost.IsVisible = false;
        homePage?.SetShown(false);
        if (slicePrintActions is not null) slicePrintActions.IsVisible = true;
        homeTab?.Classes.Remove("selected");
    }

    private async Task OpenDownloadedModelAsync(string path)
    {
        if (closing) return;
        if (busy || editor.IsSlicing) { status.Text = Path.GetFileName(path) + " — " + LocalText.Get("Downloaded; open it when the current task has finished."); return; }
        if (!(await PrepareWorkspaceNavigationAsync()).IsSuccess) return;
        busy = true; UpdateAvailability();
        try
        {
            await OpenInputWithRecoveryAsync(path, ProjectOpenIntent.OpenProject, ProjectOpenOrigin.Menu);
        }
        catch (Exception ex) { if (!closing) await ShowError(ErrorCode.IoError, ex.Message); }
        finally { busy = false; if (!closing) UpdateAvailability(); }
    }
}
