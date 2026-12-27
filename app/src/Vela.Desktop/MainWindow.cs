using System.Text.Json;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Vela.Application;
using Vela.Contracts;
using Vela.Rendering;
using Vela.Desktop.Notifications;

namespace Vela.Desktop;

/// <summary>Source-derived shell. Only import, scene rendering and validated native slicing are enabled.</summary>
public sealed partial class MainWindow : Window
{
    private readonly EditorSession editor;
    private readonly ProjectSessionManager? managedManager;
    private readonly Func<Task<KernelResult>>? closeManagedSession;
    internal Task? CloseOperation {get;private set;}
    private readonly LocalizedBindings localized = new();
    private bool preferencesOpen;
    internal Func<ProjectOpenIntent,Task<string?>>? LocalInputPicker { get; set; }
    internal Task? InputOperation { get; private set; }
    internal bool IsPreviewMode { get; private set; }
    private Control? prepareToolbar;
    private PreviewOverlay? previewOverlay;
    private Guid? loadedPreviewJob;
    private MenuItem? exportMenuItem;
    private readonly SceneViewport viewport = new();
    private WebGpuToolpathLayer? webGpuLayer;
    private ViewNavigator? viewNavigator;
    // Sidebar sections stack edge to edge: no outer margin, a 4 DIP gap of the workspace colour as the divider.
    private readonly StackPanel sidebar = new() { Spacing = 4, Margin = new Thickness(0) };
    private readonly TextBlock title = new() { Text = ProductBrand.DisplayName, Foreground = ShellStyles.Ink, FontSize = ShellStyles.BodyFontSize,
        TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 300,
        HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
    private Control? projectStripTools;
    private readonly TextBlock status = new() { Name = "StatusText", FontSize = ShellStyles.SmallFontSize, VerticalAlignment = VerticalAlignment.Center };
    private readonly ProgressBar progress = new() { Minimum = 0, Maximum = 100, Width = 180, Height = 5, IsVisible = false };
    private readonly Button sliceButton;
    private StackPanel? slicePrintActions;
    private readonly Button cancelButton;
    private Button? undoButton, redoButton;
    private readonly List<Button> importButtons = [];
    /// <summary>Open / Import entries: also off while the engine declares import unsupported (<see cref="EditorSession.EngineServes"/>).</summary>
    private readonly List<(Control Control, object? Tip)> engineImportControls = [];
    private readonly List<(Button Button, TextBlock Label)> notebookTabs = [];
    private SelectionIndicator? navigationIndicator, processScopeIndicator;
    private Control? notebookNavigationSurface;
    private bool busy;
    private bool closing;
    private bool readyToClose;
    private bool preserveManagedSessionOnClose;
    internal bool IsSessionClosing=>closing;
    internal Task StopPresentationLoadsAsync()=>viewport.StopPreviewLoadsAsync();
    internal async Task CloseBorrowedPresentationAsync()
    {
        if(managedManager is null)throw new InvalidOperationException("Only a borrowed managed presentation may retain its session.");
        preserveManagedSessionOnClose=true;Close();
        if(CloseOperation is { } operation)await operation;
    }
    internal void ReportPresentationError(KernelResult result)=>status.Text=result.ErrorCode+": "+result.Message;
    private JsonElement configuration;
    private const double WindowsSourceEmDip = 10;

    public MainWindow(EditorSession editor) : this(editor,new RecentProjectStore(Path.Combine(DataRoot.Root,"recent-projects.json"),RecentLimit)) { InitializeDimensionCalibration(); }

    public MainWindow(EditorSession editor,string[] startupArgs) : this(editor,new RecentProjectStore(Path.Combine(DataRoot.Root,"recent-projects.json"),RecentLimit),startupArgs) { InitializeDimensionCalibration(); }

    /// <summary>Borrowed presentation; close goes through the manager instead of disposing its editor independently.</summary>
    public MainWindow(ProjectSessionManager manager,ProjectSession session)
        :this(RequireManagedEditor(manager,session),new RecentProjectStore(Path.Combine(DataRoot.Root,"recent-projects.json"),RecentLimit),[],()=>manager.CloseAsync(session.SessionId),manager)
    { InitializeDimensionCalibration(); }

    private static EditorSession RequireManagedEditor(ProjectSessionManager manager,ProjectSession session)
    {
        ArgumentNullException.ThrowIfNull(manager);
        var borrowed=manager.BorrowPresentationEditor(session);
        return borrowed.IsSuccess?borrowed.Value!:throw new InvalidOperationException(borrowed.ErrorCode+": "+borrowed.Message);
    }

    internal MainWindow(EditorSession editor,RecentProjectStore recentProjects) : this(editor,recentProjects,[]) { }

    internal MainWindow(EditorSession editor,RecentProjectStore recentProjects,string[] startupArgs)
        :this(editor,recentProjects,startupArgs,null) { }

    private MainWindow(EditorSession editor,RecentProjectStore recentProjects,string[] startupArgs,Func<Task<KernelResult>>? closeManagedSession,ProjectSessionManager? managedManager=null)
    {
        this.closeManagedSession=closeManagedSession;
        this.managedManager=managedManager;
        this.editor = editor;
        editor.Clipboard = SharedClipboard;   // one clipboard for every project tab
        presentationActive = managedManager is null;
        Classes.Add(ShellStyles.OwnLook);   // not a dialog
        AttachProjectImportChoice();
        AttachCustomizedPresetsNotice();
        AttachFilamentMerge();
        InitializeTcoSafety();
        InitializeNozzleRules();
        InitializeAutoGradients();
        // Debug mode shows the debug-only switch rows (TcoSwitchMatrix.DebugOnlySwitches); the stored values alone decide the slice.
        editor.TcoSwitches.DebugMode = DebugSettings.Enabled;
        DebugSettings.EnabledChanged += OnDebugModeChanged;
        InitializeViewPreferences();
        AddViewTooltipTarget(viewport);
        this.recentProjects = recentProjects;
        var initialInputs=startupArgs.ToArray();
        if(initialInputs.Length!=0)
        {
            void DispatchStartup(object? sender,EventArgs e)
            {
                Opened-=DispatchStartup;
                InputOperation=OpenStartupInputsAsync(initialInputs);
            }
            Opened+=DispatchStartup;
        }
        else
        {
            // A start without a file opens on the Home tab.
            void ShowHomeAtStart(object? sender,EventArgs e){Opened-=ShowHomeAtStart;ShowHomeAtStartOnce();}
            Opened+=ShowHomeAtStart;
        }
        Title = ProductBrand.DisplayName;
        Width = 1585; Height = 992; MinWidth = 960; MinHeight = 640;
        // System window without the system title bar: the OS keeps resize borders, snapping and caption behaviour; the topbar row is the
        // caption (empty topbar points hit-test as HTCAPTION).
        ExtendClientAreaToDecorationsHint = true;
        ExtendClientAreaChromeHints = Avalonia.Platform.ExtendClientAreaChromeHints.NoChrome;
        ExtendClientAreaTitleBarHeightHint = TopbarHeight;
        ExtendedClientAreaWindow.UseClientMinimumSize(this);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = ShellStyles.SourceFont;
        FontSize = ShellStyles.BodyFontSize;
        Icon = DialogIcon.AppIcon();
        Avalonia.Controls.Documents.TextElement.SetFontSize(sidebar, ShellStyles.SidebarFontSize);
        sidebar.Styles.Add(ShellStyles.CreateSidebar());
        sliceButton = SideLabelButton("Slice plate", "SliceButton");
        sliceButton.IsEnabled = false;
        sliceButton.Click += async (_, _) => await RunSliceSelection();
        cancelButton = TextButton("Cancel", CancelSlice);
        cancelButton.IsVisible = false;
        InitializeFullSave();
        var root = workspaceRoot = new Grid { RowDefinitions = new RowDefinitions(TopbarHeight + ",42,*,24") };
        // The page background stays off the topbar row: anything hit-testable there would take the caption away.
        var page = new Border { Background = ShellStyles.Workspace };
        Grid.SetRowSpan(page, 3);
        AddAt(root, page, row: 1);
        root.Children.Add(workspaceTopbar = CreateTopbar());
        AddAt(root, workspaceProjectStrip = CreateProjectStrip(), row: 1);
        InitializeTcoPanel();
        AddAt(root, CreatePrepare(), row: 2);
        AddAt(root, CreateDevicePage(), row: 2);
        AddAt(root, CreateHomePage(), row: 2);
        AddAt(root, CreateProjectInfoPage(), row: 2);
        AddAt(root, CreateCalibrationPage(), row: 2);
        AddAt(root, CreateLoadingOverlay(), row: 2);
        AddAt(root, CreateStatus(), row: 3);
        Content = root;
        PropertyChanged += (_, e) => { if (e.Property == OffScreenMarginProperty) root.Margin = OffScreenMargin; };
        InitializeModelDrop();
        InitializeImageViewerCover();
        InitializeMixedFilamentDrop();
        if (managedManager is not null)
        {
            var resources = managedManager.GetGuideResourcesPath();
            var guideBinding = resources.IsSuccess
                ? InitializeGuideCatalogFromLaunchPath(resources.Value)
                : PublishGuideCatalogFailure(new(resources.ErrorCode, resources.Message));
            if (!guideBinding.IsSuccess) ReportPresentationError(guideBinding);
        }
        editor.Progress += OnProgress;
        editor.DecalProgress += OnDecalProgress;
        AttachWorkerRecovery();
        LocalText.Current.Changed += OnLanguageChanged;
        viewport.RenderError += message =>
        {
            Vela.Application.Diagnostics.AppLog.Error("viewport", ErrorCode.InternalError + ": " + message);
            Dispatcher.UIThread.Post(() => { if (!closing) status.Text = ErrorCode.InternalError + ": " + message; });
        };
        viewport.Diagnostic += message => Vela.Application.Diagnostics.AppLog.Info("viewport", message);
        // VELA_TEST_NO_ACTIVATE: the window becomes active only when the owner clicks or switches to it (NoActivateHook); any other
        // activation is logged with who did it.
        if (Environment.GetEnvironmentVariable(DesktopUiHost.NoActivateVariable) == "1")
            Activated += (_, _) =>
            {
                if (NoActivateHook.RecentlyAllowed) Vela.Application.Diagnostics.AppLog.Info("test-hook", "window activated by the owner");
                else Vela.Application.Diagnostics.AppLog.Warning("test-hook", "window activated despite VELA_TEST_NO_ACTIVATE: "
                    + Environment.StackTrace.Replace(Environment.NewLine, " | "));
            };
        viewport.PreviewChanged += summary => Dispatcher.UIThread.Post(() => { if (IsPresentationActive) { previewOverlay?.Update(summary); LayoutNotificationStack(); } });
        viewport.PreviewProfileChanged += () => Dispatcher.UIThread.Post(async () =>
        {
            if(!IsPresentationActive) return;
            try
            {
                var result = await LoadCurrentPreviewAsync(force:true);
                if (!closing && !result.IsSuccess) SelectMode(false);
            }
            catch(Exception ex) { if(!closing) status.Text=ErrorCode.InternalError+": "+ex.Message; }
        });
        root.KeyDown += OnKeyDown;
        AttachSelection(); AttachContextMenus();
        EngineText.DecalSceneMessage = RewriteDecalSceneMessage;
        AttachSceneValidation();
        AttachModelEdit();
        Closing += OnClosing;
        root.SizeChanged += (_, _) => FitNotebookLabels();
        RefreshScene();
        if (editor.Document.Snapshot().Geometry is not null)
        {
            viewport.FitPlate();
            void SelfCheckOnOpen(object? sender, EventArgs e) { Opened -= SelfCheckOnOpen; StartPresentationTestHooks(); }
            Opened += SelfCheckOnOpen;
        }
    }

    internal const int TopbarHeight = ShellStyles.ProjectHeaderHeight;

    private Control CreateTopbar()
    {
        // No background on the grid itself: the colour is painted by a border the hit test skips, so the empty topbar reaches the OS as caption.
        var root = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        root.Children.Add(new Border { Background = ShellStyles.TopbarBackground, IsHitTestVisible = false });
        Grid.SetColumnSpan(root.Children[^1], 3);
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(5, 0) };
        var file = Tool("topbar_file", "File", enabled: true);
        file.Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5,
            Children = { ShellStyles.Icon("topbar_file_light", 18), Label("File", ShellStyles.TopbarText), ShellStyles.Icon("ui_chevron_down", 16, ShellStyles.TopbarStrokeCss) } };
        file.FontSize = ShellStyles.SmallFontSize;
        file.MinWidth = 90; file.MinHeight = 32; file.Background = Brushes.Transparent;
        file.Classes.Add("topbar-action");
        var open = localized.Bind(new MenuItem { InputGesture = new KeyGesture(Key.O, KeyModifiers.Control) }, "Open", LocalizedTarget.Header);
        open.Name="OpenProjectMenu";
        open.Click += (_, _) => InputOperation=Import(ProjectOpenIntent.OpenProject);
        var import = localized.Bind(new MenuItem { InputGesture = new KeyGesture(Key.I, KeyModifiers.Control) }, "Import", LocalizedTarget.Header);
        import.Name="ImportGeometryMenu";
        import.Click += (_, _) => InputOperation=AddModel();
        importButtons.Add(file);
        engineImportControls.Add((open, null)); engineImportControls.Add((import, null));
        exportMenuItem = localized.Bind(new MenuItem { IsEnabled = false }, "Export G-code file", LocalizedTarget.Header);
        exportMenuItem.Click += async (_, _) => await ExportGcode();
        var saveMenuItems=CreateFullSaveMenuItems();
        foreach(var item in saveMenuItems)item.Icon=ShellStyles.Icon("menu_save",16);
        var fileMenu = new ContextMenu { ItemsSource = new object[] { CreateNewProjectMenuItem(), open, CreateRecentProjectsMenu() }
            .Concat(saveMenuItems).Concat(new object[] { import, exportMenuItem }).ToArray() };
        file.ContextMenu = fileMenu;
        fileMenu.Opening += (_, _) => ReloadRecentProjectsMenu();
        file.Click += (_, _) => { ReloadRecentProjectsMenu(); fileMenu.Open(file); };
        tools.Children.Add(file);
        var dropdown = Tool("topbar_dropdown", "File", enabled: true);
        var preferences = localized.Bind(new MenuItem { InputGesture = new KeyGesture(Key.P, KeyModifiers.Control) }, "Preferences", LocalizedTarget.Header);
        preferences.Click += async (_, _) => await ShowPreferences();
        var topMenu = new ContextMenu { ItemsSource = new object[] { preferences, CreateSetupGuideMenuItem(), CreateAboutMenuItem(), CreateCheckUpdatesMenuItem(), CreateDiagnosticsMenuItem() } };
        dropdown.ContextMenu = topMenu;
        dropdown.Click += (_, _) => topMenu.Open(dropdown);
        importButtons.Add(dropdown);
        tools.Children.Add(dropdown);
        tools.Children.Add(new Border { Width = 1, Height = 18, Background = ThemePalette.Brush("#6B6B6B"),
            VerticalAlignment = VerticalAlignment.Center });
        tools.Children.Add(CreateFullSaveButton());
        undoButton = Tool("topbar_undo_inactive", "Undo");
        redoButton = Tool("topbar_redo_inactive", "Redo");
        undoButton.Click += (_, _) => HistoryOperation = RunHistoryAsync(SceneHistoryCommand.Undo);
        redoButton.Click += (_, _) => HistoryOperation = RunHistoryAsync(SceneHistoryCommand.Redo);
        tools.Children.Add(undoButton);
        tools.Children.Add(redoButton);
        tools.Children.Clear(); tools.Children.Add(file);
        topMenu.ItemsSource = null;
        var undo = localized.Bind(new MenuItem(), "Undo", LocalizedTarget.Header);
        undo.Bind(MenuItem.IsEnabledProperty, undoButton.GetObservable(IsEnabledProperty));
        undo.Click += (_, _) => HistoryOperation = RunHistoryAsync(SceneHistoryCommand.Undo);
        var redo = localized.Bind(new MenuItem(), "Redo", LocalizedTarget.Header);
        redo.Bind(MenuItem.IsEnabledProperty, redoButton.GetObservable(IsEnabledProperty));
        redo.Click += (_, _) => HistoryOperation = RunHistoryAsync(SceneHistoryCommand.Redo);
        // Copy / Paste after Undo / Redo as in 2.4.1's menu (MainFrame.cpp 2738-2761, Ctrl+C / Ctrl+V); Cut is not offered.
        var copy = localized.Bind(new MenuItem { Name = "FileMenuCopy", InputGesture = new KeyGesture(Key.C, KeyModifiers.Control) }, "Copy", LocalizedTarget.Header);
        copy.Click += (_, _) => CopySelection();
        var paste = localized.Bind(new MenuItem { Name = "FileMenuPaste", InputGesture = new KeyGesture(Key.V, KeyModifiers.Control) }, "Paste", LocalizedTarget.Header);
        paste.Click += (_, _) => PasteClipboard();
        void RefreshClipboardItems() { copy.IsEnabled = CopyAvailable; paste.IsEnabled = PasteAvailable; }
        fileMenu.Opening += (_, _) => RefreshClipboardItems();
        file.Click += (_, _) => RefreshClipboardItems();
        fileMenu.ItemsSource = ((IEnumerable<object>)fileMenu.ItemsSource!).Concat(new object[] { new Separator(), undo, redo, copy, paste, new Separator(), preferences, CreateSetupGuideMenuItem(), CreateAboutMenuItem(), CreateCheckUpdatesMenuItem(), CreateDiagnosticsMenuItem() }).ToArray();
        tools.HorizontalAlignment = HorizontalAlignment.Center;
        projectStripTools = tools;
        AddAt(root, CreateNotebook(), column: 1);
        var chrome = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        var minimize = Tool("topbar_min", "Minimize", enabled: true);
        minimize.Content = ShellStyles.Icon("topbar_min_light", 16);
        minimize.Click += (_, _) => WindowState = WindowState.Minimized;
        var maximize = Tool("topbar_max", "Maximize", enabled: true);
        maximize.Content = ShellStyles.Icon("topbar_max_light", 16);
        maximize.Click += (_, _) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty)
                maximize.Content = ShellStyles.Icon(WindowState == WindowState.Maximized ? "topbar_win_light" : "topbar_max_light", 16);
        };
        var close = Tool("topbar_close", "Close", enabled: true);
        close.Content = ShellStyles.Icon("topbar_close_light", 16);
        foreach (var button in new[] { minimize, maximize, close })
        {
            button.Classes.Add("topbar-action"); button.Width = 44; button.Height = 32;
            button.MinWidth = button.MinHeight = 0;
        }
        close.Click += (_, _) => Close();
        chrome.Children.Add(minimize); chrome.Children.Add(maximize); chrome.Children.Add(close);
        AddAt(root, chrome, column: 2);
        return root;
    }

    private Control CreateNotebook()
    {
        var root = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Background = ThemePalette.Brush("#FCFCFC") };
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        var navigation = new Panel { ClipToBounds = true };
        notebookNavigationSurface = navigation;
        navigation.SizeChanged += (_, _) => FitNotebookLabels();
        navigationIndicator = new SelectionIndicator(navigation, ShellStyles.Accent, liquid: true);
        navigation.Children.Add(navigationIndicator); navigation.Children.Add(tabs);
        foreach (var (name, icon) in new[]
        {
            ("Home", "tab_home"), ("Prepare", "tab_3d_active"), ("Preview", "tab_preview_active"),
            ("Device", "tab_monitor_active"),
            ("Project", "tab_auxiliary_active"), ("Calibration", "tab_calibration_active")
        })
        {
            var label = Label(name);
            label.FontWeight = FontWeight.SemiBold;
            // A ShellIcon, so the grey line icon gets its light dark-mode sprite.
            var image = new ContentControl { Width = 20, Height = 20, Content = ShellStyles.Icon(icon, 20) };
            label.FontSize = 16;
            var button = new Button { Height = 36, MinWidth = 104,
                Name = name + "Tab",
                IsEnabled = name is "Prepare" or "Preview", Content = new StackPanel { Orientation = Orientation.Horizontal,
                    Spacing = 6, VerticalAlignment = VerticalAlignment.Center, Children = { image, label } } };
            void RefreshTabAppearance()
            {
                var selected = button.Classes.Contains("selected");
                label.Foreground = selected ? Brushes.White : ShellStyles.Ink;
                var shown = icon + (selected ? "_selected" : "");
                if ((image.Content as ShellIcon)?.IconPath.EndsWith("/" + shown + ".svg", StringComparison.Ordinal) != true) image.Content = ShellStyles.Icon(shown, 20);
                if (selected) navigationIndicator.Select(button);
            }
            button.Classes.CollectionChanged += (_, _) => RefreshTabAppearance();
            button.Classes.Add("notebook");
            button.Classes.Add("motion-nav");
            ToolTip.SetTip(button, LocalText.Get(name));
            if (name == "Prepare") button.Classes.Add("selected");
            RefreshTabAppearance();
            tabs.Children.Add(button);
            notebookTabs.Add((button, label));
            if (name is "Prepare" or "Preview") button.Click += (_, _) =>
            {
                SelectMode(name == "Preview");
                // The active plate's kept result is drawn unless it already is: another plate's toolpaths may still be loaded, or none at all
                // (a plate without a result shown in Prepare cleared them; owner 12-09: sliced plate 1 came back as an empty plate).
                if (name == "Preview" && IsPreviewMode && !busy && editor.CurrentPreview is { } shown && loadedPreviewJob != shown.JobId)
                    _ = ShowActivePlatePreviewAsync();
            };
            if (name == "Device") InitializeDeviceTab(button);
            if (name == "Home") InitializeHomeTab(button);
            if (name == "Project") InitializeProjectInfoTab(button);
            if (name == "Calibration") InitializeCalibrationTab(button);
        }
        root.Children.Add(navigation);
        var actions = slicePrintActions = new StackPanel { Name = "SlicePrintActions", Orientation = Orientation.Horizontal, Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 12, 0) };
        actions.Children.Add(CreateSliceSplitButton());
        var print = SideLabelButton(PrintLabel(PrintSelection), "PrintPlateButton"); print.IsEnabled = false;
        InitializePrinterUpload(print);
        actions.Children.Add(CreatePrintSplitButton(print));
        AddAt(root, actions, column: 1);
        AddAt(root, sideMenuHost, column: 1);
        workspaceNavigation = root;
        return root;
    }

    private Control CreatePrepare()
    {
        var root = new Grid { Background = ShellStyles.Workspace };
        root.ColumnDefinitions.Add(new ColumnDefinition(DefaultSidebarWidth, GridUnitType.Pixel));
        root.ColumnDefinitions.Add(new ColumnDefinition(6, GridUnitType.Pixel));
        root.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        var scroller = new ScrollViewer { Content = sidebar, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Hidden, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        // The sidebar also covers the 6 DIP splitter column (the splitter, added after it, stays on top and keeps its grip); a 1 DIP
        // outline closes the sidebar against the 3D view.
        var sidebarFrame = new Border { Child = scroller, Background = ShellStyles.Workspace, Name = "SidebarFrame",
            BorderBrush = ShellStyles.Outline, BorderThickness = new Thickness(0, 0, 1, 0) };
        Grid.SetColumnSpan(sidebarFrame, 2);
        root.Children.Add(sidebarFrame);
        root.Children.Add(CreateSidebarSplitter(root, root.ColumnDefinitions[0]));
        var scene = new Grid();
        scene.Children.Add(viewport);
        if (WebGpuToolpathLayer.RequestedGeometry is { } geometry)
        {
            Vela.Application.Diagnostics.AppLog.Info("webgpu", "experimental WebGPU preview enabled: " + geometry);
            if (Environment.GetEnvironmentVariable("VELA_TEST_WEBGPU_FAULT") is { Length: > 0 } fault)
                Vela.Application.Diagnostics.AppLog.Warning("test-hook", "test hook active: VELA_TEST_WEBGPU_FAULT=" + fault);
            webGpuLayer = new WebGpuToolpathLayer(geometry);
            webGpuLayer.Diagnostic += message => Vela.Application.Diagnostics.AppLog.Info("webgpu", message);
            webGpuLayer.Unavailable += message => Vela.Application.Diagnostics.AppLog.Error("webgpu", "WebGPU preview stopped, GLES toolpaths take over: " + message);
            viewport.ToolpathPresenter = webGpuLayer;
            scene.Children.Add(webGpuLayer);
        }
        scene.Children.Add(CreateObjectLabels());
        previewOverlay = new PreviewOverlay(viewport);
        previewOverlay.PlayerBoundsChanged += LayoutNotificationStack;
        scene.Children.Add(previewOverlay);
        scene.Children.Add(CreateModelToolbar(scene));
        scene.Children.Add(CreatePlateToolbar());
        scene.Children.Add(CreateTcoResultsCard());
        CreateAllPlatesStatsPanel();
        scene.SizeChanged += (_, _) => LayoutTcoResultsCard();
        previewOverlay.LegendBoundsChanged += LayoutTcoResultsCard;
        // Lix's 3D navigator in the lower left corner, the fit camera button 8 px to its right, 20 px above the bottom.
        var navigator = viewNavigator = new ViewNavigator(viewport) { Name = "ViewNavigator", Localize = label => LocalText.Get(label, "Camera View"),
            Margin = new Thickness(-17, 0, 0, -7) };
        scene.Children.Add(navigator);
        var fit = Tool("fit_camera", "Zoom to fit", enabled: true, size: 32); fit.Name = "ZoomToFit";
        fit.HorizontalAlignment = HorizontalAlignment.Left; fit.VerticalAlignment = VerticalAlignment.Bottom;
        fit.Margin = new Thickness(ViewNavigator.CubeSize + 8, 0, 0, 20); fit.Padding = new Thickness(0); fit.Background = Brushes.Transparent;
        fit.Click += (_, _) => viewport.FitScene(); scene.Children.Add(fit);
        scene.Children.Add(CreatePluginViewportBar(scene));
        AttachPlateEvents();
        scene.Children.Add(CreatePreparePlateControls());
        CreateSeriousWarnings();
        scene.Children.Add(CreateNotificationStack());
        scene.Children.Add(CreateNozzleFollowBanner());
        scene.Children.Add(CreateWorkerRecoveryBanner());
        scene.Children.Add(CreatePaintPanel());
        scene.Children.Add(CreateDecalPanel());
        scene.Children.Add(CreateTextToolLayer());
        scene.Children.Add(CreateDecalPreviewModeBar());
        scene.Children.Add(CreateGizmoPanel());
        scene.Children.Add(CreateCutPanel());
        scene.Children.Add(CreateStretchPanel());
        scene.Children.Add(CreateMeshBooleanPanel());
        scene.Children.Add(CreateSimplifyPanel());
        AddAt(root, scene, column: 2);
        return root;
    }

    private Control CreateStatus()
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), Background = ThemePalette.Brush("#F8F8F8"), Margin = new Thickness(8, 0) };
        grid.Children.Add(status); AddAt(grid, progress, column: 1); AddAt(grid, cancelButton, column: 2);
        return grid;
    }

    /// <summary>Diagnostics: the duration (ms) of each step of a scene refresh / preparation.</summary>
    internal Action<string, double>? SceneStageObserver { get; set; }

    private void RefreshScene() => RefreshScene(sceneEdit: false);

    /// <summary>Shows the Document's scene. <paramref name="sceneEdit"/>: a scene operation's result; keeps a sidebar whose inputs are
    /// unchanged.</summary>
    private void RefreshScene(bool sceneEdit)
    {
        if (!IsPresentationActive) { workspaceSceneDirty = true; NotifyWorkspaceState(); return; }
        // The transient assembly scene must restore its view state before model geometry is refreshed. The assembly view stays, and so
        // does the assemble tool in the prepare view: it follows the new scene as the measure tool does.
        if (AssemblyToolActive && !AssemblyViewActive && !AssembleActive) CloseAssemblyTool();
        var tStage = System.Diagnostics.Stopwatch.GetTimestamp();
        void Mark(string what) { if (SceneStageObserver is { } o) { o("refresh: " + what, System.Diagnostics.Stopwatch.GetElapsedTime(tStage).TotalMilliseconds); tStage = System.Diagnostics.Stopwatch.GetTimestamp(); } }
        var sceneSnapshot = editor.Document.Snapshot();
        using var json = JsonDocument.Parse(sceneSnapshot.ConfigurationJson);
        configuration = json.RootElement.Clone();
        Mark("configuration = json.RootElement.Clone");
        if (editor.CurrentPreview is null) { viewport.ClearPreview(); loadedPreviewJob = null; if (previewOverlay is not null) previewOverlay.IsVisible = false; }
        UpdateSliceConflictBanner();
        UpdateDimensionCalibrationBanner();
        Mark("UpdateSliceConflictBanner");
        UpdateNozzleFollowBanner();
        Mark("UpdateNozzleFollowBanner");
        RefreshNotifications();
        Mark("RefreshNotifications");
        viewport.SetScene(editor.Meshes);
        NoteDisplayedScene();
        // A scene change that is not an undo / redo brings the assembly positions the assembly history goes on from
        if (!assemblyHistoryRunning) editor.CaptureAssemblyLayer();
        if (AssemblyViewActive) RenderAssemblyView();   // the assembly view shows the new scene in assembly positions
        Mark("viewport.SetScene");
        RefreshPaint();
        Mark("RefreshPaint");
        ConfigureBedFromNativeConfig();
        Mark("ConfigureBedFromNativeConfig");
        RefreshPlateBar();
        Mark("RefreshPlateBar");
        RefreshPlateToolbar();
        Mark("RefreshPlateToolbar");
        RefreshProjectTitle();
        RefreshProjectInfoAvailability();
        Mark("RefreshProjectTitle");
        if (sceneEdit && SidebarCurrentFor(sceneSnapshot)) { RefreshSidebarObjects(sceneSnapshot); Mark("sidebar objects only"); }
        else { RebuildSidebar(sceneSnapshot); Mark("RebuildSidebar"); }
        ApplySelection();
        Mark("ApplySelection");
        UpdateAvailability();
        Mark("UpdateAvailability");
        QueueWipeTowerRefresh();
        Mark("QueueWipeTowerRefresh");
        QueueTcoContextRefresh();
        Mark("QueueTcoContextRefresh");
        QueueDecalRead();
    }

    // Sidebar controls take the busy state when built; one built during an operation is rebuilt when it ends, or it stays greyed out.
    private bool sidebarBuiltBusy;

    private void RebuildSidebar(SceneSnapshot sceneSnapshot)
    {
        sidebarBuiltBusy = busy || closing;
        RecordSidebarInputs(sceneSnapshot);
        rebuildingSidebar = true;
        try { sidebar.Children.Clear(); } finally { rebuildingSidebar = false; }
        BeginSidebarCards();
        var printerHeader = Header("Printer", "ui_printer");
        printerHeader.Margin = new Thickness(0, 0, 0, 2);
        printerHeader.Name = SectionHeaderName(PrinterSection);
        var printerBody = new StackPanel();
        var printer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,28"), MinHeight = 34, Margin = new Thickness(26, 0, 0, 6) };
        printer.Children.Add(CreatePrinterSelector(sceneSnapshot));
        AddAt(printer, Tool("settings", "Printer", size: 16), column: 1);
        // Orca never shows a sidebar without a printer. Without one here, the printer card is marked, a hint points at its drop-down and
        // everything below stays locked until a printer is chosen. A complete project carries its own settings: no hint or lock there.
        var noPrinter = sceneSnapshot.Presets is null && sceneSnapshot.ProjectAuthority is null;
        printerBody.Children.Add(printer);
        if (noPrinter)
            printerBody.Children.Add(localized.Bind(new TextBlock { Name = "PresetHint", Foreground = ThemePalette.Brush("#B35900"), TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(12, 2, 12, 4) }, SelectPrinterFirstText, LocalizedTarget.Text));
        var bedRow = CreateGlobalBedTypeRow(sceneSnapshot); bedRow.IsEnabled = !noPrinter;
        printerBody.Children.Add(bedRow);
        MakeCollapsible(printerHeader, printerHeader.Children[^1], PrinterSection, [printerBody]);
        var printerCard = SidebarCard(printerHeader, printerBody);
        if (noPrinter) { printerCard.BorderBrush = ShellStyles.Accent; printerCard.BorderThickness = new Thickness(1); }
        AddSidebarCard("Printer", printerCard);
        var filamentHeader = Header("Filament Management", "filament_group");
        filamentHeader.Name = SectionHeaderName(FilamentSection);
        var filamentList = CreateFilamentList(sceneSnapshot, (Panel)filamentHeader.Children[^1]);
        AddSidebarCard("Filament", SidebarCard(filamentHeader, filamentList));
        MakeCollapsible(filamentHeader, filamentHeader.Children[^1], FilamentSection, [filamentList]);
        var nozzleHeader = Header("Nozzle settings", "ui_nozzle");
        nozzleHeader.Name = SectionHeaderName("Nozzles");
        var headCards = CreateHeadCards(sceneSnapshot);
        MakeCollapsible(nozzleHeader, nozzleHeader.Children[^1], "Nozzles", [headCards]);
        AddSidebarCard("Nozzles", SidebarCard(nozzleHeader, headCards));
        WatchTcoSwitches();
        AddSidebarCard("Process", SidebarCard(null, CreateProcess(sceneSnapshot)));
        foreach (var card in sidebar.Children.Skip(1)) { card.IsEnabled = !noPrinter; card.Opacity = noPrinter ? .45 : 1; }
        ApplySidebarOrder();
        // The filament settings window follows every sidebar rebuild.
        RefreshFilamentSettingsWindow(sceneSnapshot);
        RestoreLanguageDrafts();
    }

    internal const string SelectPrinterFirstText = "Select a printer in the Printer drop-down above first. The settings below are locked until then.";

    internal Task? HistoryOperation { get; private set; }
    internal Task RunHistoryFromCli(bool redo) => HistoryOperation = RunHistoryAsync(redo ? SceneHistoryCommand.Redo : SceneHistoryCommand.Undo);
    /// <summary>What the status line said about the last undo / redo of an engine step: empty when the step ran whole, else the
    /// notice of a step the engine could only take part of, that the engine refused the moves that go to it with the step
    /// (<see cref="FollowTransformFlushAsync"/>), or why the step did not run.</summary>
    internal string CliHistoryNotice { get; private set; } = "";
    /// <summary>Whether the last undo / redo ran a step. Moves that go to the engine before it are no step, taken or refused.</summary>
    internal bool CliHistoryRan => (editor.Document.Revision, CliUndoDepth) != historyStart;
    private (long Revision, int Depth) historyStart;
    private async Task RunHistoryAsync(SceneHistoryCommand command)
    {
        CliHistoryNotice = "";
        historyStart = (editor.Document.Revision, CliUndoDepth);
        // With the text tool open its own steps go first.
        if (TryDecalSessionHistory(command)) return;
        if (busy || closing) return;
        // undo / redo across the assemble tool's session close or reopen it (in the assembly view too)
        var assemble = AssembleHistoryPlan(command);
        // In the assembly view undo / redo walk the steps made there.
        if (AssemblyViewActive) { await RunAssemblyViewHistoryAsync(command); AssembleHistoryDone(assemble); return; }
        // A prime tower drop still being applied is the newest step: it is in the history before undo looks at it.
        if (TowerMoveOperation is { IsCompleted: false } towers) { await towers; if (busy || closing) return; }
        // A step that differs only in moves not synchronised yet: in the application, no engine command.
        if (editor.ApplyTransformHistory(command)) { status.Text = ""; AssembleHistoryDone(assemble); UpdateAvailability(); ShowObjectInfo(); return; }
        // Across an engine step: the moves shown go to the engine first, then history runs as before.
        var synchronised = await FlushTransformsAsync();
        historyStart = (editor.Document.Revision, CliUndoDepth);
        if (!synchronised.IsSuccess || busy || closing) return;
        if (editor.ApplyTransformHistory(command)) { status.Text = ""; AssembleHistoryDone(assemble); UpdateAvailability(); ShowObjectInfo(); return; }
        var snapshot = editor.Document.Snapshot();
        var card = command == SceneHistoryCommand.Undo ? UndoingText : RedoingText;
        var plateOrder = PlateOrder();
        if (snapshot.ProjectAuthority is null)
        {
            if (!(command == SceneHistoryCommand.Undo ? editor.Document.Undo() : editor.Document.Redo())) return;
            assemblyHistoryRunning = true;
            // The Document switched at once; the scene it shows is prepared off the UI thread (busy meanwhile).
            busy = true; UpdateAvailability();
            try { await SceneWorkAsync(card, () => Task.FromResult(new KernelResult(ErrorCode.Success))); }
            finally { busy = false; }
            if (closing) { assemblyHistoryRunning = false; return; }
            DropPlateMarksOfOtherPlates(plateOrder);
            ApplySceneChange();
            await ReconcileAssemblyAfterHistoryAsync();
            AssembleHistoryDone(assemble);
            // The nozzle rules are preferences, not history: a state made under other rules takes the stored ones, in place (no history
            // step: the next undo still goes to the entry before, redo stays).
            if (editor.ModelOffNozzleRules()) await FollowNozzleRulesAsync();
            return;
        }
        busy = true; UpdateAvailability();
        KernelResult result;
        assemblyHistoryRunning = true;
        try { result = await SceneWorkAsync(card, () => editor.ExecuteHistoryAsync(command, snapshot.Revision)); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { result = new(ErrorCode.WorkerExited, ex.Message); }
        if (closing) return;
        busy = false;
        if (!result.IsSuccess) Vela.Application.Diagnostics.AppLog.Warning("ui-error", "History failed: " + result.ErrorCode + (string.IsNullOrWhiteSpace(result.Message) ? "" : ": " + result.Message));
        status.Text = CliHistoryNotice = result.IsSuccess ? HistoryNotice(result) : OperationFailureText.Line(SceneOperation.History, result.ErrorCode, result.Message);
        DropPlateMarksOfOtherPlates(plateOrder);
        ApplySceneChange();
        await ReconcileAssemblyAfterHistoryAsync();
        if (result.IsSuccess) AssembleHistoryDone(assemble);
    }

    private Control CreateProcess(SceneSnapshot sceneSnapshot)
    {
        processParameterTarget = null; objectParameterConfiguration = null;
        var section = new StackPanel { Name = "ProcessSection" };
        var content = new StackPanel { Spacing = 4, Name = "ProcessContent" };
        var header = new ResponsiveProcessHeader();
        PopulateHeader(header, "Process", "process");
        header.Name = SectionHeaderName(ProcessSection); header.Margin = new Thickness(0);
        var modes = (StackPanel)header.Children[^1];
        var extraOptions = new StackPanel { Spacing = 12, Margin = new Thickness(12), MinWidth = 280 };
        var scopeButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 0 };
        scopeButtons.Children.Add(CreateReadonlyPlateScopeButton(false)); scopeButtons.Children.Add(CreateReadonlyPlateScopeButton(true));
        var scopeSurface = new Panel();
        processScopeIndicator = new SelectionIndicator(scopeSurface, ShellStyles.PrimaryButton, liquid: true);
        scopeSurface.Children.Add(processScopeIndicator); scopeSurface.Children.Add(scopeButtons);
        scopeSurface.HorizontalAlignment = HorizontalAlignment.Left;
        var scopeControl = new Border { Child = scopeSurface, Background = ThemePalette.Brush("#EEEEEE"), Name = "ProcessControls",
            CornerRadius = new CornerRadius(13), Padding = new Thickness(2), VerticalAlignment = VerticalAlignment.Center };
        var visibilityControl = CreateParameterModeSwitch();
        scopeControl.PointerReleased += (_, e) => e.Handled = true;
        visibilityControl.PointerReleased += (_, e) => e.Handled = true;
        header.SetControls(scopeControl, visibilityControl);
        RefreshReadonlyPlateScopeAvailability();
        section.Children.Add(header); section.Children.Add(content);
        MakeCollapsible(header, modes, ProcessSection, [content]);
        var optionsButton = Tool("settings", "More settings", enabled: true, size: 16); optionsButton.Name = "ProcessOptions";
        optionsButton.Flyout = new Avalonia.Controls.Flyout { Content = extraOptions };
        modes.Children.Insert(0, optionsButton);
        content.Children.Add(CreateProcessPresetRow(sceneSnapshot));
        EnsureParameterSchema();
        if (configuration.ValueKind == JsonValueKind.Object && configuration.EnumerateObject().Any() && ParameterReadOnlyReason(sceneSnapshot) is { } readOnly)
            content.Children.Add(new TextBlock { Text = readOnly, Name = "ParameterReadOnlyHint", Foreground = Brushes.Gray, FontSize = 11,
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12, 0) });
        JsonElement? baseline = null;
        if (sceneSnapshot.PresetBaselineJson is { } presetJson)
            try { using var parsed = JsonDocument.Parse(presetJson); baseline = parsed.RootElement.Clone(); }
            catch (JsonException) { /* No modified markers without a readable preset baseline. */ }
        if (sceneSnapshot.ProjectAuthority is not null && ParameterReadOnlyReason(sceneSnapshot) is null)
            content.Children.Add(new TextBlock { Text = LocalText.Get("Global settings"), Name = "ProjectGlobalHint",
                Foreground = Brushes.Gray, FontSize = 11, Margin = new Thickness(12, 0) });
        if (CreateHeadSelector(sceneSnapshot) is { } headSelector) extraOptions.Children.Add(headSelector);
        var tabs = new TabControl { Margin = new Thickness(0), FontSize = ShellStyles.SidebarFontSize, Name = "ParameterTabs" };
        tabs.Resources["TabItemHeaderSelectedBackground"] = Brushes.Transparent;
        tabs.ItemsPanel = new Avalonia.Controls.Templates.FuncTemplate<Panel?>(() => new WrapPanel { ItemSpacing = 2, LineSpacing = 2 });
        tabs.Classes.Add("parameter-tabs"); tabs.Classes.Add(SettingsControls.CheckScope);
        AddLazyParameterPages(tabs, sceneSnapshot, baseline);
        var categorySurface = new Panel { ClipToBounds = true };
        var categoryIndicator = new SelectionIndicator(categorySurface, ShellStyles.AccentSoft, pill: true);
        categorySurface.Children.Add(categoryIndicator); categorySurface.Children.Add(tabs);
        tabs.SelectionChanged += (_, e) => { if (ReferenceEquals(e.Source, tabs)) categoryIndicator.Select(tabs.SelectedItem as Control); };
        categoryIndicator.Select(tabs.SelectedItem as Control);
        content.Children.Add(categorySurface);
        AttachReadonlyPlateScopeSurface(content, bodyFrom: 1);
        return section;
    }

    /// <summary>Real-desktop render check (VELA_VIEWPORT_SELF_CHECK=png path): after a load, saves a read-back of the viewport frame.
    /// VELA_VIEWPORT_SELF_CHECK_BLANK=1 draws nothing (reverse case).</summary>
    private async Task ViewportSelfCheckAsync()
    {
        var path = Environment.GetEnvironmentVariable("VELA_VIEWPORT_SELF_CHECK");
        if (string.IsNullOrWhiteSpace(path) || closing) return;
        Vela.Application.Diagnostics.AppLog.Warning("test-hook", "test hook active: VELA_VIEWPORT_SELF_CHECK saves the viewport frame to " + path);
        viewport.SelfCheckBlank = Environment.GetEnvironmentVariable("VELA_VIEWPORT_SELF_CHECK_BLANK") == "1";
        await Task.Delay(2000);
        if (closing) return;
        var saved = await viewport.CaptureNextFrameAsync(Path.GetFullPath(path));
        Vela.Application.Diagnostics.AppLog.Info("viewport", "self-check capture " + (saved ? "saved " : "failed ") + path + " active=" + IsActive);
    }

    private void ConfigureBedFromNativeConfig()
    {
        if(!TryConfigureBedFromNativeConfig()) { viewport.ClearBedBounds(); viewport.SetBedPlate(null); }
    }

    private bool TryConfigureBedFromNativeConfig() => TryConfigureBedFromNativeConfig(viewport);

    /// <summary>The printer's bed on <paramref name="target"/> (the workspace viewport, or the live print window's).
    /// <paramref name="printerBed"/>: the printer's one bed at the origin, without the scene's plate grid (the live print view:
    /// the printed G-code is in its own bed's coordinates whichever plate it was sliced from).</summary>
    private bool TryConfigureBedFromNativeConfig(SceneViewport target, bool printerBed = false)
    {
        var points=Config("printable_area").Split([',',';'],StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);
        var parsed=new List<System.Numerics.Vector2>();
        foreach(var point in points)
        {
            var xy=point.Split('x');
            if(xy.Length!=2 || !float.TryParse(xy[0],System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.InvariantCulture,out var x)
                || !float.TryParse(xy[1],System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.InvariantCulture,out var y)
                || !float.IsFinite(x) || !float.IsFinite(y)) return false;
            parsed.Add(new(x,y));
        }
        if(parsed.Count<3) return false;
        if(!float.TryParse(Config("printable_height"),System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.InvariantCulture,out var height)
            || !float.IsFinite(height) || height<0) return false;
        // Multi-plate scenes: the active plate's box (printable area + plate origin) bounds the outside shading, as Lix moves the bed.
        // Selecting a plate keeps the camera fixed.
        var (origins,active)=printerBed ? ((IReadOnlyList<System.Numerics.Vector2>)[System.Numerics.Vector2.Zero],0) : PlateGrid();
        var offset=origins[active];
        target.SetBedBounds(new(new(parsed.Min(x=>x.X)+offset.X,parsed.Min(x=>x.Y)+offset.Y,0),new(parsed.Max(x=>x.X)+offset.X,parsed.Max(x=>x.Y)+offset.Y,0)),height);
        // Every way a printer becomes active (preset selection, a project open, a conversion to the U1) ends here (as Plater::set_bed_shape).
        var printerModel=Config("printer_model");
        var paths=PrinterBedAssets.Resolve(BedResourceRoot,printerModel,Config("bed_custom_model"),Config("bed_custom_texture"),
            PrintableAreaIsPresetArea(Config("printable_area")));
        target.SetBedPlates(parsed,origins,active,PrinterBedAssets.Load(paths,printerModel));
        return true;
    }

    private string? bedResourceRoot;
    internal string? BedResourceRoot
    {
        get => bedResourceRoot ?? launchGuideCatalog?.ResourceRoot ?? editor.ResourcesDirectory;
        set { bedResourceRoot=value; ConfigureBedFromNativeConfig(); }
    }

    // The system bed model is drawn only while the bed shape is the selected preset's (as Bed3D::detect_type): here the printable
    // area as the last import or preset selection published it (an edit of the area leaves the default plate).
    private bool PrintableAreaIsPresetArea(string area)
    {
        if(editor.Document.Snapshot().PresetBaselineJson is not { } baseline) return true;
        try
        {
            using var json=JsonDocument.Parse(baseline);
            if(!json.RootElement.TryGetProperty("printable_area",out var value)) return true;
            var preset=value.ValueKind==JsonValueKind.String ? value.GetString() ?? "" : value.ToString();
            static string Normal(string s)=>string.Join(",",s.Split([",",";"],StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries));
            return Normal(preset)==Normal(area);
        }
        catch(JsonException) { return true; }
    }

    /// <summary>Orca's Sidebar::update_printer_thumbnail: resources/images/"&lt;model&gt;_cover.png", the model being the Snapmaker
    /// preset name without its " (nozzle)" suffix; other printers and missing files show the placeholder. A renamed user preset
    /// falls back to its printer_model.</summary>
    internal static string? PrinterCoverPath(string? resourceRoot, string? printerPreset, string? printerModel)
    {
        if (string.IsNullOrEmpty(resourceRoot)) return null;
        foreach (var candidate in new[] { printerPreset, printerModel })
        {
            if (string.IsNullOrEmpty(candidate) || !candidate.Contains("Snapmaker", StringComparison.Ordinal)) continue;
            var cut = candidate.LastIndexOf('(');
            var file = (cut > 0 ? candidate[..cut].TrimEnd() : candidate) + "_cover.png";
            if (file != Path.GetFileName(file) || file.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) continue;
            var path = Path.Combine(resourceRoot, "images", file);
            if (File.Exists(path)) return path;
        }
        return null;
    }

    private Bitmap PrinterThumbnail(string? printer)
    {
        var model = presetCatalog?.Printers.FirstOrDefault(p => p.Name == printer)?.PrinterModel ?? Config("printer_model");
        if (PrinterCoverPath(launchGuideCatalog?.ResourceRoot, printer, model) is { } cover)
            try { return new Bitmap(cover); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
            { Vela.Application.Diagnostics.AppLog.Warning("sidebar", "printer cover " + cover + ": " + ex.Message); }
        using var stream = AssetLoader.Open(new Uri("avares://Vela.Desktop/Assets/Images/printer_placeholder.png"));
        return new Bitmap(stream);
    }

    internal string CliConfigValue(string key) => Config(key);

    private string Config(string key) => configuration.ValueKind == JsonValueKind.Object && configuration.TryGetProperty(key, out var value)
        ? value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : value.ToString() : "";

    private Task Import(ProjectOpenIntent intent=ProjectOpenIntent.ImportGeometry) =>
        OpenFromUserAsync(() => PickLocalInputAsync(intent), intent, ProjectOpenOrigin.Menu);

    /// <summary>Open / Import as the menu does it (busy check, pending field edits, busy while it runs); the command line uses the
    /// same entry with a given path. The busy check is repeated after the drafts are committed, right before busy is taken, so
    /// nothing else can start in between.</summary>
    internal async Task<KernelResult> OpenFromUserAsync(Func<Task<string?>> pickPath, ProjectOpenIntent intent, ProjectOpenOrigin origin)
    {
        if (busy || closing) return new(ErrorCode.Busy);
        var prepared = await PrepareWorkspaceNavigationAsync();
        if (!prepared.IsSuccess) return prepared;
        if (busy || closing) return new(ErrorCode.Busy);
        busy = true; UpdateAvailability();
        try
        {
            var path = await pickPath();
            if (path is null) return new(ErrorCode.Cancelled);
            return await OpenInputWithRecoveryAsync(path,intent,origin);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || Cli.CliCall.Current is null)
        {
            if (!closing) await ShowError(ErrorCode.IoError, ex.Message);
            return new(ErrorCode.IoError, ex.Message);
        }
        finally { busy = false; if (!closing) UpdateAvailability(); }
    }

    private TimeSpan lastProgressAt;
    private TimeSpan? firstProgressAt;
    private string? lastProgressMessage;
    private readonly System.Diagnostics.Stopwatch progressClock = System.Diagnostics.Stopwatch.StartNew();
    private bool sliceRunning;
    /// <summary>Stops the running slice also before the Worker has the job (scene gate, output reservation, TCO request).</summary>
    private CancellationTokenSource? sliceCancel;

    internal Func<bool, CancellationToken, Task<KernelResult>>? SliceRunner { get; set; }
    internal Func<Task<KernelResult>>? SlicePreviewLoader { get; set; }

    /// <summary>The result of the last Slice() run (the slice, not its preview), and its Slice all outcome.</summary>
    internal KernelResult? LastSliceResult { get; private set; }
    internal SliceAllOutcome? LastSliceAllOutcome { get; private set; }
    internal (Guid? Job, KernelResult Error)? LastPreviewFailure { get; private set; }

    internal async Task Slice()
    {
        if (busy || closing || editor.Meshes.Count == 0 || !HasComposedConfiguration) return;
        // Safety: the slice uses the engine's model after the moves shown were synchronised; when that fails, nothing is sliced (the
        // refusal already put the objects back and said so).
        if (TransformsPending) { if (!(await FlushTransformsAsync()).IsSuccess || busy || closing) return; }
        // The button greys out and the progress card shows at the click, before any await. Before the first progress the session admits
        // the job and the Worker re-imports the model, which takes seconds.
        busy = true; sliceRunning = true;
        LastSliceResult = null; LastSliceAllOutcome = null;
        using var cancel = new CancellationTokenSource();
        sliceCancel = cancel;
        NoteSlicingBegan();
        UpdateAvailability();
        KernelResult? firstFailure = null;
        try
        {
            workspaceTaskStatus = "Slicing"; workspaceTaskProgress = 0; NotifyWorkspaceState();
            status.Text = LocalText.Get(SliceLabel(SliceSelection));
            var sliceClock = System.Diagnostics.Stopwatch.StartNew();
            var sliceStart = progressClock.Elapsed;
            firstProgressAt = null; sliceAllPosition = null;
            var all = SliceSelection == SliceAction.SliceAll;
            slicingPlate = all ? null : editor.ActivePlateIndex;
            KernelResult result;
            if (all)
            {
                // Slice all (as Lix on_action_slice_all): every plate in turn; the plate statistics item is selected and shows once every plate
                // is sliced.
                AllPlatesStatsSelected = editor.IsMultiPlate;
                if (SliceRunner is { } runAll) result = await runAll(true, cancel.Token);
                else
                {
                    var outcome = await editor.SliceAllAsync(cancel.Token, BlockedPlates);
                    result = outcome.Result; LastSliceAllOutcome = outcome;
                    Vela.Application.Diagnostics.AppLog.Info("slice", "slice all: sliced " + string.Join(",", outcome.Sliced.Select(p => p + 1))
                        + ", already sliced " + string.Join(",", outcome.AlreadySliced.Select(p => p + 1)) + (outcome.StoppedAt is { } stop ? ", stopped at plate " + (stop + 1) : ""));
                }
            }
            else if (SliceRunner is { } runPlate) result = await runPlate(false, cancel.Token);
            else
            {
                var plate = await editor.SliceForPreviewAsync(cancel.Token);
                result = new(plate.ErrorCode, plate.Message);
            }
            var sliced = sliceClock.Elapsed;
            LastSliceResult = result;
            if (closing) return;
            NoteBackgroundSlice(result);
            if (result.IsSuccess && IsPresentationActive) NoteSlicePreviewLoading();
            else NoteSlicingFinished(result.ErrorCode);
            NotePlateSliceFinished(result.ErrorCode);
            if (!IsPresentationActive) return;
            if (!result.IsSuccess)
            {
                SelectMode(false);
                // A SliceCore failure is shown in the UI language and in plain words (no error code, stage name or option key);
                // the result, the log and the dialog's details keep the engine's English.
                var failureText = EngineText.SliceFailureReason(editor.LastSliceFailure, result.Message);
                var shownText = failureText;
                if (EngineText.AutoGradientsHintFor(result.Message) is { } autoGradientsHint && EngineText.AutoGradientsHintFor(failureText) is null)
                    shownText += "\n" + autoGradientsHint;
                status.Text = result.ErrorCode == ErrorCode.Cancelled ? LocalText.Get("Cancel") : SliceFailureLine(result.ErrorCode, shownText);
                if (result.ErrorCode != ErrorCode.Cancelled)
                { firstFailure = new(result.ErrorCode, shownText); await ShowError(result.ErrorCode, result.Message, reason: failureText == result.Message ? null : failureText); }
                return;
            }
            QueueTcoContextRefresh();
            status.Text = LocalText.Get("Loading preview…");
            var presentation = SlicePreviewLoader is { } loadPreview ? await loadPreview()
                : editor.CurrentPreview is null && all ? new KernelResult(ErrorCode.Success) : await LoadCurrentPreviewAsync();
            Vela.Application.Diagnostics.AppLog.Info("slice", $"slice {sliced.TotalSeconds:0.0} s, first progress at "
                + (firstProgressAt is { } first ? $"{(first - sliceStart).TotalSeconds:0.0} s" : "none") + $", last progress at {(lastProgressAt - sliceStart).TotalSeconds:0.0} s ('{lastProgressMessage}'), "
                + $"preview load {(sliceClock.Elapsed - sliced).TotalSeconds:0.0} s");
            if (closing) return;
            // The preview is published (or this project went to the background): the slice is complete, before the slicing warnings.
            if (presentation.IsSuccess || !IsPresentationActive) SlicingProgressCard.Complete(); else SlicingProgressCard.Hide();
            QueueWipeTowerRefresh();   // the real tower of the slice replaces the estimate
            PublishSliceNotifications();
            if (IsPresentationActive && SliceArrivedOutdated())
            {
                // In the preview page the page stays and the slice-again card shows (UpdateAvailability below); from Prepare it stays there.
                if (IsPreviewMode) KeepPreviewAfterOutdatedSlice();
                else { SelectMode(false); status.Text = LocalText.Get(PreviewOutdatedText); }
            }
            else if (presentation.IsSuccess && IsPresentationActive) { status.Text = LocalText.Get("Preview"); SelectMode(true); }
            else
            {
                SelectMode(false);
                status.Text = presentation.ErrorCode == ErrorCode.Cancelled ? LocalText.Get("Cancel") : SliceFailureLine(presentation.ErrorCode, EngineText.Message(presentation.Message));
            }
        }
        catch (OperationCanceledException)
        {
            LastSliceResult ??= new(ErrorCode.Cancelled);
            if (!closing)
            {
                NoteBackgroundSlice(new(ErrorCode.Cancelled));
                NoteSlicingFinished(ErrorCode.Cancelled); NotePlateSliceFinished(ErrorCode.Cancelled);
                if (IsPresentationActive) { SelectMode(false); status.Text = LocalText.Get("Cancel"); }
            }
        }
        catch (Exception ex)
        {
            if (!closing)
            {
                var code = firstFailure?.ErrorCode ?? (ex is IOException or UnauthorizedAccessException ? ErrorCode.IoError : ErrorCode.InternalError);
                var message = firstFailure?.Message ?? ex.Message;
                LastSliceResult ??= new(code, message);
                NoteBackgroundSlice(new(code, message));
                NoteSlicingFinished(code); NotePlateSliceFinished(code);
                if (IsPresentationActive) { SelectMode(false); status.Text = SliceFailureLine(code, message); }
                if (firstFailure is null) await ShowError(code, message);
            }
        }
        finally
        {
            sliceCancel = null;
            busy = false; sliceRunning = false; progress.IsVisible = false; cancelButton.IsVisible = false;
            if (!closing) HideRunningSlicingCard();
            if (!closing) { UpdateAvailability(); RefreshPlateToolbar(); }
        }
    }

    private void SelectMode(bool preview)
    {
        if (!IsPresentationActive) { workspaceSceneDirty = true; return; }
        if (!CloseOtherModelTools(retry: () => SelectMode(preview))) return;
        // Slicing with text changes that were not generated asks first.
        if (preview && DecalRetainedCount > 0) { _ = AskRetainedThenAsync(() => SelectMode(preview)); return; }
        HideDevicePage();
        HideHomePage();
        HideProjectInfoPage();
        HideCalibrationPage();
        IsPreviewMode = preview;
        RefreshSurgeryAvailability();
        RefreshAdditionalModelTools();
        viewport.ShowToolpaths = preview;
        if (prepareToolbar is not null) prepareToolbar.IsVisible = !preview;
        UpdateTcoResultsCard();
        UpdateSliceConflictBanner();
        UpdateDimensionCalibrationBanner();
        UpdateNozzleFollowBanner();
        LayoutNotificationStack();
        if (previewOverlay is not null) previewOverlay.IsVisible = preview && editor.CurrentPreview is not null && viewport.PreviewSummary is not null;
        foreach (var (button, _) in notebookTabs)
        {
            button.Classes.Remove("selected");
            if (button.Name == (preview ? "PreviewTab" : "PrepareTab")) button.Classes.Add("selected");
        }
        RefreshPaintAvailability();
        // Moving and the tools depend on the mode too.
        RefreshModelEditAvailability();
        RefreshGizmoAvailability();
        RefreshArrangeAvailability();
        RefreshPlateBar();
        RefreshPlateToolbar();
        RefreshActionContext();
        sliceButton.IsEnabled = SliceEnabled;
        WatchShownPreviewResult();
    }

    /// <summary>Tests: runs when the active plate's preview starts loading (after the presentation check).</summary>
    internal Action? PreviewLoadStarted { get; set; }

    private async Task<KernelResult> LoadCurrentPreviewAsync(bool force = false)
    {
        if (!IsPresentationActive) { pendingWorkspacePreview = true; return new(ErrorCode.Cancelled); }
        PreviewLoadStarted?.Invoke();
        var generation = presentationGeneration;
        KernelResult Failure(ErrorCode code, string? message)
        {
            if (!IsPresentationActive || generation != presentationGeneration) return new(ErrorCode.Cancelled);
            LastPreviewFailure = (editor.CurrentPreview?.JobId, new(code, message));
            viewport.ClearPreview(); loadedPreviewJob = null;
            if (previewOverlay is not null) previewOverlay.IsVisible = false;
            if (!closing)
            {
                SelectMode(false);
                status.Text = code == ErrorCode.Cancelled ? LocalText.Get("Cancel") : SliceFailureLine(code, EngineText.Message(message));
            }
            return new(code, message);
        }
        if (closing) return new(ErrorCode.Cancelled);
        if (editor.CurrentPreviewPlacement() is not var (preview, origin)) return Failure(ErrorCode.InvalidArgument, "No current preview.");
        if (!force && loadedPreviewJob == preview.JobId && viewport.PreviewOrigin == origin) return new(ErrorCode.Success);
        var snapshot = editor.Document.Snapshot();
        if (snapshot.Revision != preview.SceneRevision) return Failure(ErrorCode.Cancelled, "Preview no longer matches the scene.");
        try
        {
            using var config = JsonDocument.Parse(snapshot.ConfigurationJson);
            if (!config.RootElement.TryGetProperty("filament_colour", out var colorValue) || colorValue.ValueKind != JsonValueKind.String)
                return Failure(ErrorCode.ConfigurationInvalid, "Missing filament colours.");
            var colors = FilamentSlots.SplitColours(colorValue.GetString());
            if (colors.Length == 0) return Failure(ErrorCode.ConfigurationInvalid, "Missing filament colours.");
            var rgb = new List<byte>();
            foreach (var color in colors)
            {
                var hex = color.TrimStart('#');
                if (hex.Length != 6 || !uint.TryParse(hex, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var number))
                    return Failure(ErrorCode.ConfigurationInvalid, "Invalid filament colour.");
                rgb.Add((byte)(number >> 16)); rgb.Add((byte)(number >> 8)); rgb.Add((byte)number);
            }
            // The colour-print palette (as Lix get_colors_for_color_print): the slots, the plate's colour changes, grey for pauses and
            // custom G-code; a manual colour change (M600) moves past the slots.
            var colorPrint = new List<byte>();
            foreach (var color in ColorPrintPalette.Build(colors.Select(c => "#" + c.TrimStart('#')).ToArray(), preview.CustomGcodes ?? ColorPrintPalette.OfProject(snapshot)))
            {
                var number = uint.Parse(color.AsSpan(1), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);
                colorPrint.Add((byte)(number >> 16)); colorPrint.Add((byte)(number >> 8)); colorPrint.Add((byte)number);
            }
            var spiral = config.RootElement.TryGetProperty("spiral_mode", out var vase) && vase.ToString() is "1" or "true";
            var silk = config.RootElement.TryGetProperty("filament_settings_id", out var presets) && presets.ValueKind == JsonValueKind.String
                ? presets.GetString()!.Split(';').Select(name => name.Contains("silk", StringComparison.OrdinalIgnoreCase)).ToArray() : null;
            // The native preview renderer must match the engine that wrote the file. A standalone SliceCore worker has no native engine and
            // reports no identity: its preview is read by the managed WebGPU presenter, which needs neither.
            string expectedHead;
            string? expectedManifestSha;
            if (editor.EngineIdentity is { ValueKind: JsonValueKind.Object } identity)
            {
                if (!identity.TryGetProperty("kernel", out var kernel) || kernel.ValueKind != JsonValueKind.Object
                    || !kernel.TryGetProperty("sourceHeadAtBuild", out var head) || head.ValueKind != JsonValueKind.String
                    || string.IsNullOrWhiteSpace(head.GetString()))
                    return Failure(ErrorCode.ProtocolMismatch, "Missing slicing engine identity.");
                if(!identity.TryGetProperty("sdk",out var sdk) || sdk.ValueKind!=JsonValueKind.Object
                    || !sdk.TryGetProperty("coreManifestSha256",out var manifestSha) || manifestSha.ValueKind!=JsonValueKind.String
                    || manifestSha.GetString() is not {Length:64} verifiedManifestSha
                    || verifiedManifestSha.Any(c=>!Uri.IsHexDigit(c)))
                    return Failure(ErrorCode.ProtocolMismatch,"Missing verified Worker SDK manifest identity.");
                expectedHead = head.GetString()!;
                expectedManifestSha = verifiedManifestSha;
            }
            else if (editor.SliceCore is not null) { expectedHead = ""; expectedManifestSha = null; }
            else return Failure(ErrorCode.ProtocolMismatch, "Missing slicing engine identity.");
            previewOverlay?.BeginJob(preview.JobId);
            var request = new PreviewRenderRequest(preview.Path, preview.SceneRevision, preview.JobId, preview.Info.Generation, rgb.ToArray(), colorPrint.ToArray(), spiral, expectedHead,
                new(new(preview.Info.MinX, preview.Info.MinY, preview.Info.MinZ), new(preview.Info.MaxX, preview.Info.MaxY, preview.Info.MaxZ)), expectedManifestSha,
                editor.DeploymentDirectory, silk) { PlateOrigin = origin };
            // The load stages move the slicing card while it waits for the preview; posted, never run on the render thread. Only the
            // request handed to the viewport carries the callback.
            var result = await viewport.LoadPreviewAsync(request with
            {
                LoadProgress = stage => Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (!closing) NotePreviewLoadStage(stage); })
            }, presentationLoads.Token);
            if (!IsPresentationActive || generation != presentationGeneration) return new(ErrorCode.Cancelled);
            if (!editor.Document.IsCurrent(preview.SceneRevision) || editor.CurrentPreview?.JobId != preview.JobId)
                return Failure(ErrorCode.Cancelled, "Preview no longer matches the scene.");
            if (!result.IsSuccess) return Failure(result.ErrorCode, result.Message);
            loadedPreviewJob = preview.JobId;
            RememberLivePreviewRequest(preview.JobId, request);
            previewOverlay?.SetPlaybackSource(preview.JobId, preview.Path, preview.Collisions);
            _ = CapturePlateThumbnailAsync(editor.ActivePlateIndex, preview.JobId);
            return new(ErrorCode.Success);
        }
        catch (OperationCanceledException) { return Failure(ErrorCode.Cancelled, null); }
        catch (JsonException ex) { return Failure(ErrorCode.ConfigurationInvalid, ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Failure(ErrorCode.IoError, ex.Message); }
        catch (Exception ex) { return Failure(ErrorCode.InternalError, ex.Message); }
    }

    private Task ExportGcode() => ExportGcodeFromUserAsync(async () =>
    {
        var project = editor.Document.Snapshot().ProjectPath;
        // Official export_gcode suggests the name filename_format gives (SliceCore reply "outputName"). Without it, as Lix
        // get_export_gcode_filename: the project name with the active plate's name or number.
        var slice = editor.CurrentSlice;
        var engineBase = Vela.Application.Upload.PrintFileName.EngineBase(slice?.Preview.OutputName, slice?.Preview.Info.NormalTimeSeconds ?? 0);
        var target = await PresentationStorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = LocalText.Get("Export G-code file"), DefaultExtension = "gcode",
            SuggestedFileName = (engineBase ?? Path.GetFileNameWithoutExtension(project ?? "plate") + editor.PlateFileSuffix()) + ".gcode",
            FileTypeChoices = [new FilePickerFileType("G-code") { Patterns = ["*.gcode"] }]
        });
        if (target is null) return null;
        return target.TryGetLocalPath() ?? throw new ArgumentException("A local file is required.");
    });

    internal const string ExportedWithRedWarningsNotice = "Exported with a not-printable mark: this slice has red warnings, so this app will not upload or start it.";

    /// <summary>"Export G-code file" (the menu with its picker; the command line with a given path).</summary>
    internal async Task<KernelResult> ExportGcodeFromUserAsync(Func<Task<string?>> pickPath)
    {
        if (busy || closing) return new(ErrorCode.Busy);
        if (editor.CurrentSlice is null) return new(ErrorCode.InvalidArgument, "The active plate has no current slice.");
        busy = true; UpdateAvailability();
        try
        {
            string? path;
            try { path = await pickPath(); }
            catch (ArgumentException ex) { await ShowError(ErrorCode.InvalidArgument, ex.Message); return new(ErrorCode.InvalidArgument, ex.Message); }
            if (path is null) return new(ErrorCode.Cancelled);
            // Red warnings no longer stop a disk export; the written copy carries the not-printable mark.
            bool marked = Vela.Application.SliceWarningColours.Blocking(editor.CurrentSlice?.Preview.Warnings).Count > 0;
            var result = await ExportSafeGcodeFromUiAsync(path);
            if (!result.IsSuccess && result.ErrorCode != ErrorCode.Cancelled) await ShowError(result.ErrorCode, result.Message);
            if (!closing && result.IsSuccess) status.Text = marked ? path + "  " + LocalText.Get(ExportedWithRedWarningsNotice) : path;
            return new(result.ErrorCode, result.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || Cli.CliCall.Current is null)
        {
            if (!closing) await ShowError(ErrorCode.IoError, ex.Message);
            return new(ErrorCode.IoError, ex.Message);
        }
        finally { busy = false; if (!closing) UpdateAvailability(); }
    }

    private async Task CancelSlice()
    {
        cancelButton.IsEnabled = false;
        try
        {
            // Preparing (no Worker job yet): the token stops the session; once the job runs it also cancels it in the Worker.
            try { sliceCancel?.Cancel(); } catch (ObjectDisposedException) { }
            var result = await editor.CancelSliceAsync();
            if (!result.IsSuccess && !closing) await ShowError(result.ErrorCode, result.Message);
        }
        catch (Exception ex) { if (!closing) await ShowError(ErrorCode.WorkerExited, ex.Message); }
        finally { if (!closing) cancelButton.IsEnabled = true; }
    }

    private void OnProgress(WorkerResponse response) => ReceiveWorkspaceProgress(response);

    /// <summary>Native formats the per-layer G-code message itself ("Generating G-code: layer %1%"), so the catalog entry is looked
    /// up by its template and the layer put back in.</summary>
    internal static string SliceProgressText(string? message)
    {
        if (message is null) return "";
        const string layerPrefix = "Generating G-code: layer ";
        if (message.StartsWith(layerPrefix, StringComparison.Ordinal) && long.TryParse(message.AsSpan(layerPrefix.Length),
                System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _))
            return LocalText.Get("Generating G-code: layer %1%").Replace("%1%", message[layerPrefix.Length..], StringComparison.Ordinal);
        return LocalText.Get(message);
    }

    /// <summary>Only a composed configuration slices (native preset result or a complete project's own settings): the defaults would
    /// slice a wrong slot count.</summary>
    internal bool HasComposedConfiguration => editor.Document.Snapshot() is { } scene && (scene.Presets is not null || scene.ProjectAuthority is not null);

    /// <summary>Null when the engine serves <paramref name="command"/>; otherwise why the tool is off. A SliceCore that owns the
    /// document answers Unsupported for state commands it does not implement.</summary>
    private string? EngineReason(string command) =>
        editor.EngineServes(command) ? null : LocalText.Get("This engine does not support this tool yet.");

    private string? EngineReason(string model, string? project) =>
        editor.Document.Snapshot().ProjectAuthority is null ? EngineReason(model) : project is null ? null : EngineReason(project);

    private void UpdateAvailability()
    {
        NotifyWorkspaceState();
        NoteAssemblyViewDocumentStep();   // a painting step made in the assembly view joins its undo order
        if (!IsPresentationActive) return;
        RefreshMixedFilamentAvailability();
        UpdateRecentAvailability();
        RefreshProjectInfoAvailability();
        ApplyPendingNozzleRules();
        if (exportMenuItem is not null) exportMenuItem.IsEnabled = !busy && !closing && editor.CurrentSlice is not null;
        foreach (var button in importButtons) button.IsEnabled = !busy && !closing;
        var engineImports = editor.EngineServes("import");
        foreach (var (control, tip) in engineImportControls)
        {
            control.IsEnabled = !busy && !closing && engineImports;
            ToolTip.SetTip(control, engineImports ? tip : LocalText.Get("This engine cannot import models yet."));
        }
        RefreshHistoryButtons();   // the text tool's own steps count while it is open
        sliceButton.IsEnabled = SliceEnabled;
        RefreshFullSaveAvailability();
        RefreshReadonlyPlateScopeAvailability();
        RefreshUploadAvailability();
        RefreshPaintAvailability();
        RefreshArrangeAvailability();
        RefreshModelEditAvailability();
        RefreshGizmoAvailability();
        RefreshPreparePlateControls();
        RefreshSurgeryAvailability();
        RefreshAdditionalModelTools();
        RefreshActionContext();
        if (sidebarBuiltBusy && !busy && !closing) RebuildSidebar(editor.Document.Snapshot());
        UpdatePreviewOutdatedPrompt();
    }

    /// <summary>A failed slice on the status line: what did not finish and the plain reason, no error code.</summary>
    private static string SliceFailureLine(ErrorCode code, string? reason)
    {
        var title = OperationFailureText.Explain(SceneOperation.None, code, null).Title;
        return string.IsNullOrWhiteSpace(reason) ? title : string.Format(System.Globalization.CultureInfo.CurrentCulture, LocalText.Get("{0}: {1}"), title, reason);
    }

    /// <summary>The failure dialog: what did not finish and what to try in plain words; the code and <paramref name="message"/> go to
    /// the log and the dialog's collapsed details.</summary>
    /// <param name="reason">The plain reason to show instead of the one derived from <paramref name="message"/> (which then only goes
    /// to the log and the collapsed details).</param>
    private async Task ShowError(ErrorCode code, string? message, CancellationToken ct=default, SceneOperation operation=SceneOperation.None, string? reason=null)
    {
        Vela.Application.Diagnostics.AppLog.Warning("ui-error", (operation == SceneOperation.None ? "" : operation + " failed: ") + code
            + (string.IsNullOrWhiteSpace(message) ? "" : ": " + message));
        if (!IsPresentationActive)
        {
            WorkspaceTaskFailed = true; workspaceTaskStatus = reason is null ? OperationFailureText.Line(operation, code, message) : string.Format(System.Globalization.CultureInfo.CurrentCulture, LocalText.Get("{0}: {1}"), OperationFailureText.Explain(operation, code, null).Title, reason); NotifyWorkspaceState(); return;
        }
        if (closing || ct.IsCancellationRequested) return;
        if (code == ErrorCode.Cancelled && message == EditorSession.U1ConversionCancelled) return;
        var dialog = new ErrorRecoveryDialog(code, message, reason: reason, operation: operation);
        using var registration=ct.Register(()=>Dispatcher.UIThread.Post(()=>dialog.Close()));
        await ShowWorkspaceDialogAsync(dialog);
    }

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (readyToClose) return;
        e.Cancel = true;
        if (closing) return;
        if (InterceptCloseForUploads()) return;
        if (InterceptCloseForUnsavedChanges()) return;
        BeginWorkspaceCleanup();
    }

    private async Task CloseOwnedSessionAsync()
    {
        try { await StopFullSaveAsync(); }
        catch(Exception ex) { Trace.WriteLine(ErrorCode.InternalError+": save presentation cleanup: "+ex); }
        try { await StopTcoPanelAsync(); }
        catch(Exception ex) { Trace.WriteLine(ErrorCode.InternalError+": TCO presentation cleanup: "+ex); }
        try { await StopPrinterUploadAsync(); }
        catch(Exception ex) { Trace.WriteLine(ErrorCode.InternalError+": upload cleanup: "+ex); }
        try { await viewport.StopPreviewLoadsAsync(); }
        catch(Exception ex) { Trace.WriteLine(ErrorCode.InternalError+": preview cleanup: "+ex); }
        finally
        {
            // A failed viewport cleanup must still release the window's owned session.
            try
            {
                if(preserveManagedSessionOnClose) { }
                else if(closeManagedSession is null)await editor.DisposeAsync();
                else
                {
                    var result=await closeManagedSession();
                    if(!result.IsSuccess)Trace.WriteLine(result.ErrorCode+": "+result.Message);
                }
            }
            catch(Exception ex) { Trace.WriteLine(ErrorCode.WorkerExited+": session cleanup: "+ex); }
            finally { readyToClose=true;Close(); }
        }
    }

    private async void OnKeyDown(object? sender, KeyEventArgs e)
    {
        // In the assembly view the tool letters do nothing: their icons are grey there. Move (M), rotate (R) and measure (U) work there,
        // with the explosion ratio at 1.
        if(AssemblyViewActive&&e.KeyModifiers==KeyModifiers.None&&e.Key is >= Key.A and <= Key.Z&&!(e.Key is Key.M or Key.R or Key.U or Key.Y&&AssemblyToolsAtRest||e.Key==Key.N)
            &&FocusManager?.GetFocusedElement() is not TextBox&&e.Source is not TextBox){e.Handled=true;return;}
        if(TryHandleSurfaceToolKey(e) || TryHandleAssemblyToolKey(e) || TryHandleGeometryToolKey(e) || TryHandleMeshBooleanKey(e) || TryHandleDecalToolKey(e) || TryHandleDecalPreviewKey(e) || TryHandleTextToolKey(e))return;
        if(TryHandleLayerHeightToolKey(e.Key)){e.Handled=true;return;}
        if(TryHandleSurgeryKey(e))return;
        if(TryHandlePaintKey(e))return;
        if(TryHandlePaintShortcut(e))return;
        if(TryHandleFilamentKey(e))return;   // digits set the selection's filament
        if(TryHandleFullSaveKey(e))return;
        if(TryHandleNewProjectKey(e))return;
        if(e.Key == Key.Escape && TryHandleGizmoKey(e))return;
        if(TryHandleSelectionKey(e))return;
        if(TryHandleDeleteKey(e))return;
        if(TryHandleClipboardKey(e))return;
        if(TryHandleArrangeKey(e))return;
        if(TryHandleMoveKey(e))return;
        if(TryHandleGizmoKey(e))return;
        if (e.KeyModifiers == KeyModifiers.Control && e.Key is Key.Z or Key.Y && !busy && !closing)
        {
            e.Handled = true;
            HistoryOperation = RunHistoryAsync(e.Key == Key.Z ? SceneHistoryCommand.Undo : SceneHistoryCommand.Redo);
            return;
        }
        if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.P)
        { e.Handled = true; await ShowPreferences(); return; }
        if (e.KeyModifiers == KeyModifiers.Control && e.Key is Key.O or Key.I)
        { e.Handled = true; await (InputOperation=e.Key==Key.O?Import(ProjectOpenIntent.OpenProject):AddModel()); }
    }

    private void RefreshProjectTitle()
    {
        if (closing) return;
        NotifyWorkspaceState();
        var result = TitleParity.ProjectTitleFormatter.Format(editor.Document.SaveState, UnnamedProjectTitle);
        if (!result.IsSuccess) { status.Text = result.ErrorCode + ": " + result.Message; return; }
        title.Text = CalibrationProjectTitle ?? (editor.Document.SaveState.CurrentLocation is { } location ? ProjectFileTitle(location) : UnnamedProjectTitle);
        if (projectDirtyDot is not null) projectDirtyDot.IsVisible = editor.Document.SaveState.IsDirty;
        Title = CalibrationProjectTitle is { } calibration ? (editor.Document.SaveState.IsDirty ? "*" : "") + calibration + " - " + ProductBrand.DisplayName : result.Value!.WindowTitle;
    }

    private void OnLanguageChanged()
    {
        languageDrafts = (editor.Document.Revision, CaptureParameterDrafts());
        if (!IsPresentationActive) { workspaceLanguageDirty = true; NotifyWorkspaceState(); return; }
        localized.Refresh();
        RefreshDecalPanelLanguage();
        viewNavigator?.InvalidateVisual();
        RefreshProjectTitle();
        RefreshGlobalBedTypePresentation();
        RefreshFullSaveAvailability();
        RefreshArrangeAvailability();
        RefreshGizmoAvailability();
        RefreshGizmoPanel();
        RefreshPaintPanelLanguage();
        RefreshPreparePlateControls();
        RefreshTcoLanguage();
        RefreshReadonlyPlateScopeLanguage();
        previewOverlay?.RefreshLanguage();
        NotificationStack?.RefreshProgress();
        RepublishValidation();
        if (viewport.PreviewSummary is { } summary) previewOverlay?.Update(summary);
        // The sidebar's texts (head names, parameter labels) are made when it is built: build it again.
        if (!busy && !closing) RebuildSidebar(editor.Document.Snapshot());
        FitNotebookLabels();
        RefreshActionContext();
        RefreshSurgeryAvailability();
        RefreshAdditionalModelTools();
    }

    private MenuItem CreateAboutMenuItem()
    {
        var about = new MenuItem { Name = "AboutMenu", Header = LocalText.Get("About %s").Replace("%s", AboutWindow.ProductName, StringComparison.Ordinal) };
        about.Click += async (_, _) => await ShowAbout();
        return about;
    }

    internal AboutWindow CreateAboutWindow() => new(ProductRelease.Current, editor.TcoDiagnosticIdentity, editor.SliceCore, Updates.UpdateCoordinator.CheckManuallyAsync);

    /// <summary>"Check for updates" beside "About" (D-PKG-003 5): opens "About", where the check runs and says what it found.</summary>
    private MenuItem CreateCheckUpdatesMenuItem()
    {
        var item = new MenuItem { Name = "CheckUpdatesMenu", Header = LocalText.Get(AboutWindow.CheckUpdatesText) };
        item.Click += async (_, _) =>
        {
            if (closing) return;
            var about = CreateAboutWindow();
            about.Opened += (_, _) => _ = about.StartUpdateCheck();
            await ShowWorkspaceDialogAsync(about);
        };
        return item;
    }

    private async Task ShowAbout()
    {
        if (closing) return;
        await ShowWorkspaceDialogAsync(CreateAboutWindow());
    }

    private async Task ShowPreferences()
    {
        if (busy || closing || preferencesOpen) return;
        preferencesOpen = true;
        try
        {
            PreferencesWindow preferences;
            do
            {
                preferences = new PreferencesWindow(Rules(NozzleRuleStore.Load()), ChangeNozzleRule, () => Rules(NozzleRuleStore.Load()),
                    AutoGradientStore.Load(), ChangeAutoGradients, PhysicalFilamentCount, GcodeWarningStore.Load(), ChangeGcodeWarnings);
                await ShowWorkspaceDialogAsync(preferences);
            }
            while (preferences.LanguageChanged && !closing);
        }
        finally { preferencesOpen = false; }
    }

    private void FitNotebookLabels()
    {
        var available = (notebookNavigationSurface?.Bounds.Width ?? 0) - 12;
        if (available <= 0) return;
        foreach (var (button, label) in notebookTabs)
        {
            label.IsVisible = !string.IsNullOrEmpty(label.Text);
            label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            button.MinWidth = label.IsVisible ? Math.Max(104, label.DesiredSize.Width + 52) : 40;
            if (label.Text is { } text) ToolTip.SetTip(button, text);
        }
        var width = notebookTabs.Sum(x => x.Button.MinWidth) + Math.Max(0, notebookTabs.Count - 1) * 6;
        for (var index = notebookTabs.Count - 1; index >= 0 && width > available; index--)
        {
            width -= notebookTabs[index].Button.MinWidth - 40;
            notebookTabs[index].Label.IsVisible = false;
            notebookTabs[index].Button.MinWidth = 40;
        }
    }

    private Grid Header(string text, string icon, params string[] tools)
    {
        var grid = new Grid();
        PopulateHeader(grid, text, icon, tools);
        return grid;
    }

    private void PopulateHeader(Grid grid, string text, string icon, params string[] tools)
    {
        grid.ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto"); grid.MinHeight = 30;
        grid.Margin = new Thickness(0, 0, 0, 4);
        var picture = ShellStyles.Icon(icon, 18); picture.Margin = new Thickness(0, 0, 8, 0);
        picture.Classes.Add(SidebarDragHandleClass);
        AddAt(grid, picture, column: 1);
        var caption = Label(text); caption.FontSize = ShellStyles.SidebarTitleFontSize; caption.FontWeight = FontWeight.SemiBold;
        caption.TextWrapping = TextWrapping.Wrap;
        caption.HorizontalAlignment = HorizontalAlignment.Left; caption.Classes.Add(SidebarDragHandleClass);
        AddAt(grid, caption, column: 2);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Margin = new Thickness(4, 0) };
        foreach (var tool in tools) buttons.Children.Add(Tool(tool, text, size: 16));
        AddAt(grid, buttons, column: 3);
    }

    private Control ValueRow(string name, string value)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,150"), Margin = new Thickness(12, 4) };
        row.Children.Add(Label(name)); AddAt(row, new TextBox { Text = value, IsReadOnly = true, MinHeight = 26 }, column: 1); return row;
    }

    private TextBlock Label(string source, IBrush? foreground = null) => localized.Bind(new TextBlock
    { VerticalAlignment = VerticalAlignment.Center, Foreground = foreground ?? ShellStyles.Ink }, source, LocalizedTarget.Text);

    private Button Tool(string icon, string tooltip, bool enabled = false, double size = 18)
    {
        // the icon turns into the original's grey sprite while the tool is unavailable
        var button = new Button { Content = new ShellIcon(icon, size, null) { GreyWhenDisabled = true }, IsEnabled = enabled,
            MinWidth = Math.Max(24, size + 10), MinHeight = Math.Max(24, size + 4), VerticalAlignment = VerticalAlignment.Center };
        button.Classes.Add("tool"); return localized.Bind(button, tooltip, LocalizedTarget.Tooltip);
    }

    private Button TextButton(string source, Func<Task>? action = null)
    {
        var button = new Button { Content = LocalText.Get(source), IsEnabled = action is not null,
            VerticalAlignment = VerticalAlignment.Center, Padding = new Thickness(10, 3) };
        if (action is not null) button.Click += async (_, _) => await action();
        return localized.Bind(button, source, LocalizedTarget.Content);
    }

    private static void AddAt(Grid grid, Control control, int row = 0, int column = 0)
    { Grid.SetRow(control, row); Grid.SetColumn(control, column); grid.Children.Add(control); }
}
