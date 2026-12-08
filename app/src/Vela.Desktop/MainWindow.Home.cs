using Avalonia.Controls;
using Vela.Contracts;
using Vela.Desktop.Web;
using Vela.Localization;

namespace Vela.Desktop;

/// <summary>Home tab: laid over the work area like the Device page; shown at start-up, hidden by Prepare / Preview / Device. A model
/// downloaded from the online page opens like a recent file (unsaved changes asked first, foreign printer projects converted to U1)
/// and ends in Prepare.</summary>
public partial class MainWindow
{
    private ContentControl? homeHost;
    private HomePage? homePage;
    private Button? homeTab;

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

    private static bool homeShownAtStart;

    private void ShowHomeAtStartOnce()
    {
        if (homeShownAtStart) return;
        homeShownAtStart = true;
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
        // The page's texts and the sites' language follow the UI language: rebuild it when the language changes.
        LocalText.Current.Changed += RebuildHomePage;
        Closed += (_, _) => { LocalText.Current.Changed -= RebuildHomePage; homePage?.ReleasePlugins(); };
    }

    private void RebuildHomePage()
    {
        if (homePage is null || homeHost is null || closing) return;
        homePage.ReleasePlugins();
        homePage = null;
        homeHost.Content = null;
        CreateHomePageContent();
    }

    private void CreateHomePageContent()
    {
        homePage = new HomePage(Path.Combine(Vela.Application.DataRoot.Root, "WebView2"),
            Vela.Desktop.Plugins.PluginHost.Current, Vela.Desktop.Plugins.PluginHost.Current is null ? null : PluginHomeServices);
        homeHost!.Content = homePage;
        homePage.SetShown(homeHost.IsVisible);
        homePage.SetCovered(ShownBusyTask is not null || ImageViewerOverlay.AnyOpen);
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
        if (homePage is null) CreateHomePageContent();
        homePage!.SetShown(true);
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
