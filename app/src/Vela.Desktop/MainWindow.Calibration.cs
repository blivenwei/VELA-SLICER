using Avalonia.Controls;
using Vela.Desktop.Calibration;

namespace Vela.Desktop;

/// <summary>Calibration tab: laid over the work area like Home, Device and Project. The page belongs to this workspace and works on
/// its session; the calibration data it shows are the application's shared files.</summary>
public partial class MainWindow
{
    internal const string DimensionCalibrationKindKey = "dimension", FlowCalibrationKindKey = "flow";
    /// <summary>Whether the Calibration tab lists dimension calibration.</summary>
    internal const bool ShowDimensionCalibration = true;
    /// <summary>Whether this window's page lists dimension calibration (tests turn it on before the page is first shown).</summary>
    internal bool DimensionCalibrationListed { get; set; } = ShowDimensionCalibration;
    private ContentControl? calibrationHost;
    private CalibrationPage? calibrationPage;
    private Button? calibrationTab;
    private string? calibrationSelected;   // null: the first listed kind

    internal CalibrationPage? CalibrationPageView => calibrationPage;
    internal bool IsCalibrationPageShown => calibrationHost?.IsVisible == true;

    private Control CreateCalibrationPage()
    {
        calibrationHost = new ContentControl { Name = "CalibrationHost", IsVisible = false, Background = ShellStyles.Surface };
        return calibrationHost;
    }

    private void InitializeCalibrationTab(Button button)
    {
        calibrationTab = button;
        button.Name = "CalibrationTab";
        button.IsEnabled = true;
        button.Click += (_, _) => ShowCalibrationPage();
        LocalText.Current.Changed += RebuildCalibrationPage;
        Closed += (_, _) => { LocalText.Current.Changed -= RebuildCalibrationPage; calibrationPage?.Dispose(); };
    }

    private IReadOnlyList<CalibrationKind> CalibrationKinds()
    {
        var kinds = new List<CalibrationKind>();
        if (DimensionCalibrationListed)
            kinds.Add(new(DimensionCalibrationKindKey, LocalText.Get("Dimension calibration"), LocalText.Get("Shrinkage and size compensation"), CreateDimensionCalibrationView));
        kinds.Add(new(FlowCalibrationKindKey, LocalText.Get("Flow calibration"), LocalText.Get("Results measured before prints"), CreateFlowCalibrationView));
        foreach (var (kind, title, subtitle, description) in CalibrationSuiteKinds())
            kinds.Add(new("suite-" + kind, title, subtitle, () => CreateCalibrationSuiteView(kind, title, description)));
        return kinds;
    }

    private void RebuildCalibrationPage()
    {
        if (calibrationPage is null || calibrationHost is null || closing) return;
        calibrationPage.Dispose();
        calibrationPage = null;
        calibrationHost.Content = null;
        CreateCalibrationPageContent();
    }

    private void CreateCalibrationPageContent()
    {
        calibrationPage = new CalibrationPage(CalibrationKinds(), calibrationSelected);
        calibrationPage.SelectionChanged += key => calibrationSelected = key;
        calibrationHost!.Content = calibrationPage;
    }

    internal void ShowCalibrationPage()
    {
        if (closing || calibrationHost is null) return;
        if (!CloseOtherModelTools(retry: ShowCalibrationPage)) return;
        HideDevicePage();
        HideHomePage();
        HideProjectInfoPage();
        calibrationHost.IsVisible = true;
        if (calibrationPage is null) CreateCalibrationPageContent();
        if (slicePrintActions is not null) slicePrintActions.IsVisible = false;
        SideMenu?.Close();
        foreach (var (tab, _) in notebookTabs) tab.Classes.Remove("selected");
        calibrationTab?.Classes.Add("selected");
        (calibrationPage!.ViewOf(DimensionCalibrationKindKey) as DimensionCalibrationView)?.Refresh();
        (calibrationPage.ViewOf(FlowCalibrationKindKey) as FlowCalibrationView)?.Refresh();
    }

    private void HideCalibrationPage()
    {
        if (calibrationHost is not { IsVisible: true }) return;
        calibrationHost.IsVisible = false;
        if (slicePrintActions is not null) slicePrintActions.IsVisible = true;
        calibrationTab?.Classes.Remove("selected");
    }
}
