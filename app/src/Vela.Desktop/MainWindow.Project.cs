using Avalonia.Controls;
using Vela.Desktop.Web;
using Vela.Localization;

namespace Vela.Desktop;

/// <summary>
/// Project tab: laid over the work area like Home and Device; the project information is read again each time the tab is shown,
/// so it follows opened and saved projects.
/// </summary>
public partial class MainWindow
{
    private ContentControl? projectInfoHost;
    private ProjectInfoPage? projectInfoPage;
    private Button? projectInfoTab;

    private Control CreateProjectInfoPage()
    {
        projectInfoHost = new ContentControl { Name = "ProjectInfoHost", IsVisible = false, Background = ShellStyles.Surface };
        return projectInfoHost;
    }

    private void InitializeProjectInfoTab(Button button)
    {
        projectInfoTab = button;
        button.Name = "ProjectInfoTab";
        button.IsEnabled = HasProjectInfo;
        button.Click += (_, _) => ShowProjectInfoPage();
        LocalText.Current.Changed += ReloadProjectInfoLanguage;
        Closed += (_, _) =>
        {
            LocalText.Current.Changed -= ReloadProjectInfoLanguage;
            projectInfoPage?.DeleteFiles();
        };
    }

    /// <summary>The Project tab has something to show only with a model or an opened project (an empty project greys it out, like
    /// Calibration).</summary>
    private bool HasProjectInfo => editor.Document.Snapshot() is { } scene && (scene.Geometry is not null || scene.ProjectAuthority is not null);

    private void RefreshProjectInfoAvailability()
    {
        if (projectInfoTab is null) return;
        var available = HasProjectInfo && !closing;
        projectInfoTab.IsEnabled = available;
        if (!available && projectInfoTab.Classes.Contains("selected") && !closing) SelectMode(false);
    }

    private void ReloadProjectInfoLanguage()
    {
        if (!closing) projectInfoPage?.ReloadLanguage();
    }

    internal void ShowProjectInfoPage()
    {
        if (closing || projectInfoHost is null) return;
        if (!CloseOtherModelTools(retry: ShowProjectInfoPage)) return;
        HideDevicePage();
        HideHomePage();
        HideCalibrationPage();
        projectInfoPage ??= new ProjectInfoPage(Path.Combine(Vela.Application.DataRoot.Root, "WebView2"),
            managedManager?.GuideResourcesPath, text => Confirm(LocalText.Get("Open attachment"), text));
        projectInfoHost.Content ??= projectInfoPage;
        var scene = editor.Document.Snapshot();
        projectInfoPage.Refresh([scene.ProjectPath, scene.KernelInputPath]);
        projectInfoHost.IsVisible = true;
        if (slicePrintActions is not null) slicePrintActions.IsVisible = false;
        SideMenu?.Close();
        foreach (var (tab, _) in notebookTabs) tab.Classes.Remove("selected");
        projectInfoTab?.Classes.Add("selected");
    }

    private void HideProjectInfoPage()
    {
        if (projectInfoHost is not { IsVisible: true }) return;
        projectInfoHost.IsVisible = false;
        if (slicePrintActions is not null) slicePrintActions.IsVisible = true;
        projectInfoTab?.Classes.Remove("selected");
    }
}
