using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Styling;
using Avalonia.VisualTree;
namespace Vela.Desktop;

/// <summary>A non-modal tool window owned by the project window that follows its project tab (hidden while another tab is in
/// front, shown again with its own): it never blocks switching, opening or closing tabs, nor quitting. A modal dialog does,
/// also one the tool window opened.</summary>
internal interface IProjectToolWindow;

/// <summary>The only native project window; project adapters retain their own document state.</summary>
internal sealed class ProjectTabWindow : Window
{
    private readonly StackPanel tabs = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly Button addProject = new();
    private readonly Dictionary<Guid, TabCard> tabCards = [];
    private readonly ContentControl tools = new();
    private readonly ContentControl workspace = new();
    private readonly LocalizedBindings localized = new();
    private readonly List<(Button Button,string Label)> chromeLabels = [];
    private MainWindow[] projects = [];
    private string? reportedMessage;
    private MainWindow[]? closeBlockedProjects;
    private readonly SelectionIndicator tabIndicator;
    private readonly TextBlock message = new() { Foreground = ShellStyles.ErrorText, IsVisible = false, Margin = new Thickness(12, 3), TextWrapping = TextWrapping.Wrap };
    // The shown project's file in the title bar: shortened in the middle, never a hit target, so the title bar stays a caption under
    // it (no hover tip).
    private readonly PathTextBlock path = new() { Name = "ProjectPathText", Foreground = ShellStyles.TopbarText, FontSize = ShellStyles.SmallFontSize,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(16, 0), IsHitTestVisible = false };
    private readonly Dictionary<Guid, string> customNames = [];
    private bool allowClose;
    internal event Action<Guid>? SelectRequested;
    internal event Action<Guid>? CloseRequested;
    internal event Action? CreateRequested;
    internal event Action? CloseAllRequested;
    internal event Action? SettingsRequested;
    internal event Action? PluginsRequested;
    internal event Action? HelpRequested;
    private bool transitionBusy;
    private double tabAvailableWidth;
    /// <summary>No transition runs and no owned window is in the way. A <see cref="IProjectToolWindow"/> (non-modal, it follows its
    /// project tab) is not; a window it owns itself (its dialog) is.</summary>
    internal bool CanNavigate => !transitionBusy && IsEnabled && !OwnedWindows.Any(BlocksNavigation);
    private static bool BlocksNavigation(Window w) =>
        w.IsVisible && (w is not IProjectToolWindow || w.OwnedWindows.Any(o => o.IsVisible));
    /// <summary>The owned window that is in the way of navigation now, or null (slicer-cli names it when it refuses a tab change).</summary>
    internal Window? NavigationBlocker => OwnedWindows.LastOrDefault(BlocksNavigation);
    internal bool IsTransitionBusy => transitionBusy;
    internal void SetTransitionBusy(bool value) { transitionBusy=value; workspace.IsEnabled=!value; tools.IsEnabled=!value; }

    internal ProjectTabWindow() : this(NoActivateHook.TestInstance) { }

    /// <param name="testInstance">The title bar carries <see cref="TestInstanceMark"/> (D-AUT-001 20.6).</param>
    internal ProjectTabWindow(bool testInstance)
    {
        Title = Vela.Application.ProductBrand.DisplayName; Width = 1585; Height = 992; MinWidth = 960; MinHeight = 640;
        FontFamily = ShellStyles.SourceFont; FontSize = ShellStyles.BodyFontSize; Icon = DialogIcon.AppIcon();
        Classes.Add(ShellStyles.OwnLook);
        Styles.Add(new Style(x => x.OfType<Button>().Class("project-chrome"))
        {
            Setters = { new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(0)),
                new Setter(TemplatedControl.PaddingProperty, new Thickness(0)),
                new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(4)) }
        });
        Styles.Add(new Style(x => x.OfType<Button>().Class("project-chrome").Template().OfType<ContentPresenter>())
        { Setters = { new Setter(ContentPresenter.BorderThicknessProperty, new Thickness(0)) } });
        ExtendClientAreaToDecorationsHint = true;
        // macOS: the system's window buttons (traffic lights) at the left of the title bar, as OrcaSlicer and Bambu Studio on the Mac
        // (owner 12-15); Windows draws its own minimize / maximize / close at the right.
        ExtendClientAreaChromeHints = PlatformUi.Mac ? Avalonia.Platform.ExtendClientAreaChromeHints.SystemChrome
            : Avalonia.Platform.ExtendClientAreaChromeHints.NoChrome;
        // The system caption covers the title bar and tab row; buttons are client.
        ExtendClientAreaTitleBarHeightHint = ShellStyles.ProjectHeaderHeight + ShellStyles.ProjectTabRowHeight;
        ExtendedClientAreaWindow.UseClientMinimumSize(this);
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*") };
        var top = new Grid { RowDefinitions = new RowDefinitions(ShellStyles.ProjectHeaderHeight + "," + ShellStyles.ProjectTabRowHeight) };
        Win32Properties.SetNonClientHitTestResult(top, Win32Properties.Win32HitTestValue.Caption);
        top.Styles.Add(new Style(x => x.OfType<Button>())
        { Setters = { new Setter(Win32Properties.NonClientHitTestResultProperty, Win32Properties.Win32HitTestValue.Client) } });
        top.Styles.Add(new Style(x => x.OfType<ScrollBar>())
        { Setters = { new Setter(Win32Properties.NonClientHitTestResultProperty, Win32Properties.Win32HitTestValue.Client) } });
        top.Styles.Add(new Style(x => x.OfType<TextBox>())
        { Setters = { new Setter(Win32Properties.NonClientHitTestResultProperty, Win32Properties.Win32HitTestValue.Client) } });
        var titleBar = new Grid { ColumnDefinitions = new ColumnDefinitions(PlatformUi.Mac ? "Auto,*,Auto,8" : "Auto,*,Auto,132"), Name = "ProjectTitleBar" };
        titleBar.Children.Add(new Border { Background = ShellStyles.TopbarBackground, IsHitTestVisible = false });
        Grid.SetColumnSpan(titleBar.Children[^1], 4);
        top.Children.Add(titleBar);
        var tabRow = new Grid { Background = ShellStyles.TopbarBackground, Name = "ProjectTabRow" };
        Grid.SetRow(tabRow, 1); top.Children.Add(tabRow);
        // macOS: the traffic lights take the left end of the title bar (OrcaSlicer's Mac title bar leaves them the same room).
        if (PlatformUi.Mac) tools.Margin = new Thickness(MacTrafficLightsWidth, 0, 0, 0);
        titleBar.Children.Add(tools);
        Grid.SetColumn(path, 1); titleBar.Children.Add(path);
        if (testInstance)
        {
            // At the right end of the path's cell, just before the utilities: a second child of that cell. At the window's minimum
            // width it is whole in every UI language; only with the update arrow in the bar do the utilities reach over the window
            // buttons there, by up to 39 in seven languages (D-AUT-001 20.6, measured; a test instance looks for no update by
            // itself). While it shows, the path leaves it its room (a wider right margin). Hidden, it takes none, and the path is laid
            // out by the very arithmetic of a window without the note. It was not so with the path and the note in a panel of their
            // own: a panel's place is rounded before the place of what it holds, and the path stood one pixel off wherever its cell
            // started at an odd pixel (a real instance at 150 %, 2026-12-23).
            TestInstanceMark = new TestInstanceMark();
            localized.Bind(TestInstanceMark.Label, Vela.Desktop.TestInstanceMark.Text, LocalizedTarget.Text);
            var free = path.Margin;
            TestInstanceMark.RoomChanged += room => path.Margin = new Thickness(free.Left, free.Top, free.Right + room, free.Bottom);
            Grid.SetColumn(TestInstanceMark, 1); titleBar.Children.Add(TestInstanceMark);
        }
        var tabSurface = new Panel { Margin = new Thickness(10, 4, 10, 0) };
        addProject.Content = ShellStyles.Icon("ui_plus", 16, ShellStyles.TopbarStrokeCss);
        addProject.Width = addProject.Height = 32; addProject.MinHeight = 0;
        addProject.BorderThickness = new Thickness(0); addProject.Padding = new Thickness(0);
        addProject.VerticalAlignment = VerticalAlignment.Center; addProject.Background = Brushes.Transparent;
        addProject.Classes.Add("project-chrome"); addProject.Classes.Add("topbar-action");
        addProject.Click += (_, _) => { if (CanNavigate) CreateRequested?.Invoke(); };
        tabs.Children.Add(addProject);
        tabIndicator = new SelectionIndicator(tabSurface, ShellStyles.Accent, topLine: true);
        tabSurface.Children.Add(tabs); tabSurface.Children.Add(tabIndicator);
        var tabScroll = new ScrollViewer { Content = tabSurface, FontSize = ShellStyles.SmallFontSize, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        tabScroll.SizeChanged += (_, _) => ResizeTabs(Math.Max(0, tabScroll.Bounds.Width - tabSurface.Margin.Left - tabSurface.Margin.Right));
        tabRow.Children.Add(tabScroll);
        var utilities = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        void Utility(string icon, string label, Action action, string css)
        {
            var button = new Button { Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
                Children = { ShellStyles.Icon(icon, 18, css), localized.Bind(new TextBlock { FontSize = ShellStyles.SmallFontSize, Foreground = ShellStyles.TopbarText, VerticalAlignment = VerticalAlignment.Center }, label, LocalizedTarget.Text) } },
                Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(6, 4), MinHeight = 32 };
            button.Classes.Add("tool"); button.Classes.Add("topbar-action"); button.Click += (_, _) => action(); utilities.Children.Add(button);
        }
        // A newer version is out (D-PKG-003 5, owner 12-15): a green download arrow left of "Plugins", nothing else; a click opens the
        // update dialog. Hidden while no newer version is known.
        UpdateIndicator = new Button
        {
            Name = "UpdateIndicator", IsVisible = false, Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(6, 4), MinHeight = 32,
            Content = new Avalonia.Controls.Shapes.Path
            {
                Data = Geometry.Parse(UpdateArrowIcon), Stroke = UpdateArrowBrush, StrokeThickness = 2.2, Width = 18, Height = 18, Stretch = Stretch.Uniform,
                StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round, VerticalAlignment = VerticalAlignment.Center,
            },
        };
        UpdateIndicator.Classes.Add("tool"); UpdateIndicator.Classes.Add("topbar-action");
        UpdateIndicator.Click += (_, _) => _ = Updates.UpdateCoordinator.OpenFromIndicatorAsync();
        utilities.Children.Add(UpdateIndicator);
        Updates.UpdateCoordinator.IndicatorChanged += RefreshUpdateIndicator;
        Closed += (_, _) => Updates.UpdateCoordinator.IndicatorChanged -= RefreshUpdateIndicator;
        RefreshUpdateIndicator();
        Utility("ui_plugins", "Plugins", () => PluginsRequested?.Invoke(), ShellStyles.TopbarStrokeCss);
        Utility("ui_settings", "Settings", () => SettingsRequested?.Invoke(), ShellStyles.TopbarStrokeCss);
        Utility("help", "Help", () => HelpRequested?.Invoke(), ShellStyles.TopbarFillCss);
        Grid.SetColumn(utilities, 2); titleBar.Children.Add(utilities);
        var chrome = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 0, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0) };
        Button Chrome(string icon, string label, Action action)
        {
            var b = new Button { Content = ShellStyles.Icon(icon + "_light", 16), Width = 44, Height = 32, MinHeight = 0, MinWidth = 0,
                VerticalAlignment = VerticalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center, BorderThickness = new Thickness(0), Padding = new Thickness(0), Background = Brushes.Transparent };
            b.Classes.Add("project-chrome");
            b.Classes.Add("topbar-action");
            localized.Bind(b, label, LocalizedTarget.Tooltip);
            chromeLabels.Add((b,label));
            Avalonia.Automation.AutomationProperties.SetName(b, LocalText.Get(label));
            b.Click += (_, _) => action(); chrome.Children.Add(b); return b;
        }
        Chrome("topbar_min", "Minimize", () => WindowState = WindowState.Minimized);
        var maximize = Chrome("topbar_max", "Maximize", () => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized);
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty)
                maximize.Content = ShellStyles.Icon(WindowState == WindowState.Maximized ? "topbar_win_light" : "topbar_max_light", 16);
        };
        Chrome("topbar_close", "Close", Close);
        Grid.SetColumn(chrome, 3); if (!PlatformUi.Mac) titleBar.Children.Add(chrome);
        top.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            for (var hit = e.Source as Visual; hit is not null && hit != top; hit = hit.GetVisualParent())
                if (hit is Button or ScrollBar or TextBox) return;
            if (e.ClickCount == 2) WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            else BeginMoveDrag(e);
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        root.Children.Add(top); Grid.SetRow(message, 1); root.Children.Add(message);
        Grid.SetRow(workspace, 2); root.Children.Add(workspace); Content = root;
        PropertyChanged += (_, e) => { if(e.Property == OffScreenMarginProperty) root.Margin = OffScreenMargin; };
        Closing += (_, e) => { if(allowClose) return; e.Cancel = true; if(CanNavigate) CloseAllRequested?.Invoke(); };
        LocalText.Current.Changed += OnLanguageChanged;
        Closed += (_, _) => LocalText.Current.Changed -= OnLanguageChanged;
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if(!CanNavigate || (e.KeyModifiers & KeyModifiers.Control) == 0 || ImageViewerOverlay.On(this) is not null) return;
            if(e.Key == Key.W) { if(active is { } id) CloseRequested?.Invoke(id); e.Handled = true; }
            else if(e.Key == Key.Tab && ids.Count > 1)
            {
                var index = active is { } current ? ids.IndexOf(current) : 0;
                var step = (e.KeyModifiers & KeyModifiers.Shift) != 0 ? -1 : 1;
                SelectRequested?.Invoke(ids[(index + step + ids.Count) % ids.Count]); e.Handled = true;
            }
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
    }
    /// <summary>Room for the macOS window buttons at the left of the title bar (three 14 DIP buttons from 20 DIP in, 6 apart, plus a gap).</summary>
    internal const double MacTrafficLightsWidth = 78;
    private readonly List<Guid> ids = [];
    private Guid? active;
    internal void Present(Control root, Control activeTools) { workspace.Content = null; tools.Content = null; workspace.Content = root; tools.Content = activeTools; }
    internal void DetachWorkspace() { workspace.Content = null; tools.Content = null; }
    internal void Report(string? text) { closeBlockedProjects=null; reportedMessage=text; RefreshMessage(); }
    internal string? ReportedMessage => reportedMessage;
    internal Button? TabCloseButton(Guid id) => tabCards.TryGetValue(id, out var tab) ? tab.Close : null;
    internal void ReportCloseBlocked(string text,IEnumerable<MainWindow> affectedProjects)
    {
        Report(text);
        closeBlockedProjects=affectedProjects.ToArray();
        RefreshCloseBlockedMessage();
    }
    private void RefreshMessage()
    {
        message.Text=reportedMessage is null?null:LocalText.Get(reportedMessage);
        message.IsVisible=!string.IsNullOrWhiteSpace(reportedMessage);
    }
    private void RefreshCloseBlockedMessage()
    {
        // A refused close is relevant only while one of its projects still has work.
        // Do not keep a stale banner after completion, or let another project's task prolong it.
        if(closeBlockedProjects is { } affected&&!affected.Any(p=>p.WorkspaceHasRunningTask))Report(null);
    }
    /// <summary>The title bar's "update available" arrow (left of "Plugins").</summary>
    internal Button UpdateIndicator { get; }
    /// <summary>The title bar's note of a test instance; none in any other process.</summary>
    internal TestInstanceMark? TestInstanceMark { get; }
    /// <summary>A downward arrow into a tray, drawn in green on the dark title bar.</summary>
    internal const string UpdateArrowIcon = "M12,3.5 L12,15 M7,10 L12,15 L17,10 M4,14.5 L4,20 L20,20 L20,14.5";
    private static readonly IBrush UpdateArrowBrush = new SolidColorBrush(Color.Parse("#3DDC84"));
    private void RefreshUpdateIndicator()
    {
        if (!Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) { Avalonia.Threading.Dispatcher.UIThread.Post(RefreshUpdateIndicator); return; }
        var version = Updates.UpdateCoordinator.IndicatorVersion;
        UpdateIndicator.IsVisible = version is not null;
        var tip = Updates.UpdateCoordinator.IndicatorTip;
        ToolTip.SetTip(UpdateIndicator, tip.Length > 0 ? tip : null);
        Avalonia.Automation.AutomationProperties.SetName(UpdateIndicator, tip);
    }
    private void OnLanguageChanged()
    {
        localized.Refresh();
        RefreshUpdateIndicator();
        foreach(var (button,label) in chromeLabels) Avalonia.Automation.AutomationProperties.SetName(button,LocalText.Get(label));
        RefreshTabs(projects,active);
        RefreshMessage();
    }
    private Avalonia.Threading.DispatcherTimer? runningRecheckTimer;
    private Avalonia.Threading.DispatcherTimer runningRecheck => runningRecheckTimer ??= CreateRunningRecheck();

    private Avalonia.Threading.DispatcherTimer CreateRunningRecheck()
    {
        var timer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        timer.Tick += (_, _) => RefreshTabs(projects, active);
        Closed += (_, _) => timer.Stop();
        return timer;
    }

    internal void RefreshTabs(IEnumerable<MainWindow> projects, Guid? selected)
    {
        this.projects=projects.ToArray();
        RefreshCloseBlockedMessage();
        var selectionChanged = active != selected;
        active = selected; ids.Clear();
        var retained = this.projects.Select(p => p.WorkspaceSessionId).ToHashSet();
        foreach (var id in tabCards.Keys.Where(id => !retained.Contains(id)).ToArray())
        {
            tabs.Children.Remove(tabCards[id].Card);
            tabCards.Remove(id); customNames.Remove(id);
        }
        Control? selectedCard = null;
        MainWindow? shown = null;
        foreach(var project in this.projects)
        {
            var id = project.WorkspaceSessionId;
            var index = ids.Count; ids.Add(id);
            if (!tabCards.TryGetValue(id, out var tab))
            {
                tab = CreateTabCard(id); tabCards.Add(id, tab);
                tabs.Children.Insert(index, tab.Card);
            }
            else if (tabs.Children.IndexOf(tab.Card) != index)
                tabs.Children.Move(tabs.Children.IndexOf(tab.Card), index);
            UpdateTabCard(tab, project, id == selected, TabName(id, project));
            if (id == selected) { selectedCard = tab.Card; shown = project; }
        }
        path.Text = shown?.WorkspaceHeaderPath ?? "";
        ToolTip.SetTip(addProject, LocalText.Get("New Project"));
        Avalonia.Automation.AutomationProperties.SetName(addProject, LocalText.Get("New Project"));
        ResizeTabs(tabAvailableWidth);
        // Not every tracked operation notifies when it completes (parameter commits, plate edits, ...): while a tab shows a
        // running task, look again shortly so the bar goes away once everything has finished.
        if (this.projects.Any(p => p.WorkspaceHasRunningTask)) runningRecheck.Start(); else runningRecheck.Stop();
        tabIndicator.Select(selectedCard, scrollIntoView: selectionChanged);
    }

    // Native caption hit testing uses the last rendered hit tree. Retain the buttons across
    // progress/state updates: replacing them leaves their visible positions as caption until
    // the next rendered frame, even if UpdateLayout has already arranged the replacements.
    private sealed class TabCard(Border card, Button select, Button close, ContentControl icon,
        TextBlock name, TextBlock dirty, ProgressBar progress, TextBlock task, TextBox rename)
    {
        internal readonly Border Card = card;
        internal readonly Button Select = select, Close = close;
        internal readonly ContentControl Icon = icon;
        internal readonly TextBlock Name = name, Dirty = dirty, Task = task;
        internal readonly ProgressBar Progress = progress;
        internal readonly TextBox Rename = rename;
        internal bool? Selected;
    }

    private string TabName(Guid id, MainWindow project) => customNames.TryGetValue(id, out var name) ? name : project.WorkspaceTabTitle;
    internal string? TabText(Guid id) => tabCards.TryGetValue(id, out var tab) ? tab.Name.Text : null;
    internal TextBox? TabRenameBox(Guid id) => tabCards.TryGetValue(id, out var tab) ? tab.Rename : null;
    internal (bool Unsaved, bool TaskMark, string? TaskText, bool Progress, bool Bold)? TabMarks(Guid id) => tabCards.TryGetValue(id, out var tab)
        ? (tab.Dirty.IsVisible, tab.Task.IsVisible, tab.Task.Text, tab.Progress.IsVisible, tab.Name.FontWeight == Avalonia.Media.FontWeight.Bold) : null;
    internal string ProjectPathText => path.Text ?? "";

    /// <summary>Tab menu "Rename": edits the name in place; Enter or leaving the box keeps it, Esc drops the edit.</summary>
    internal void BeginRename(Guid id)
    {
        if (!tabCards.TryGetValue(id, out var tab) || projects.FirstOrDefault(p => p.WorkspaceSessionId == id) is not { } project) return;
        tab.Rename.Text = TabName(id, project);
        tab.Name.IsVisible = false; tab.Rename.IsVisible = true;
        tab.Rename.Focus(); tab.Rename.SelectAll();
    }
    internal void EndRename(Guid id, bool keep)
    {
        if (!tabCards.TryGetValue(id, out var tab) || !tab.Rename.IsVisible) return;
        tab.Rename.IsVisible = false; tab.Name.IsVisible = true;
        if (keep)
        {
            var name = (tab.Rename.Text ?? "").Trim();
            if (name.Length == 0) customNames.Remove(id); else customNames[id] = name;
        }
        RefreshTabs(projects, active);
    }

    private TabCard CreateTabCard(Guid id)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"), ColumnSpacing = 5, VerticalAlignment = VerticalAlignment.Center };
        var icon = new ContentControl(); row.Children.Add(icon);
        var name = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(name, 1); row.Children.Add(name);
        var rename = new TextBox { IsVisible = false, MinHeight = 0, Padding = new Thickness(4, 1), VerticalAlignment = VerticalAlignment.Center,
            FontSize = ShellStyles.SmallFontSize, Name = "ProjectTabRename" };
        rename.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { EndRename(id, true); e.Handled = true; }
            else if (e.Key == Key.Escape) { EndRename(id, false); e.Handled = true; }
        };
        rename.LostFocus += (_, _) => EndRename(id, true);
        Grid.SetColumn(rename, 1); row.Children.Add(rename);
        var dirty = new TextBlock { Text = "\u25cf", Foreground = Brushes.Teal, IsVisible = false, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(dirty, 2); row.Children.Add(dirty);
        var progress = new ProgressBar { Width = 20, MinWidth = 0, Height = 3, MinHeight = 0, Minimum = 0, Maximum = 100, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(progress, 3); row.Children.Add(progress);
        var task = new TextBlock { Text = "!", Foreground = ShellStyles.ErrorText, IsVisible = false, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(task, 3); row.Children.Add(task);
        var select = new Button { Content = row, Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(8, 5), MinHeight = 32, ClipToBounds = true };
        select.Click += (_, _) => { if (CanNavigate) SelectRequested?.Invoke(id); };
        var renameItem = localized.Bind(new MenuItem { Name = "ProjectTabRenameMenu" }, "Rename tab", LocalizedTarget.Header);
        renameItem.Click += (_, _) => BeginRename(id);
        var closeItem = localized.Bind(new MenuItem { Name = "ProjectTabCloseMenu" }, "Close", LocalizedTarget.Header);
        closeItem.Click += (_, _) => { if (CanNavigate) CloseRequested?.Invoke(id); };
        select.ContextMenu = new ContextMenu { ItemsSource = new object[] { renameItem, closeItem } };
        var close = new Button { Width = 32, Height = 32, MinWidth = 0, MinHeight = 0, Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center, BorderThickness = new Thickness(0), Background = Brushes.Transparent };
        close.Classes.Add("project-chrome");
        close.Click += (_, _) => { if (CanNavigate) CloseRequested?.Invoke(id); };
        var card = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(4, 0) };
        card.Children.Add(select); Grid.SetColumn(close, 1); card.Children.Add(close);
        var surface = new Border { Child = card, Width = 224, MinWidth = 128, MaxWidth = 260, MinHeight = 32, CornerRadius = new CornerRadius(8, 8, 0, 0) };
        return new(surface, select, close, icon, name, dirty, progress, task, rename);
    }

    private static void UpdateTabCard(TabCard tab, MainWindow project, bool selected, string title)
    {
        if (tab.Selected != selected)
        {
            tab.Selected = selected;
            tab.Icon.Content = ShellStyles.Icon(selected ? "tab_3d_accent" : "ui_cube", 18, selected ? null : ShellStyles.TopbarStrokeCss);
            tab.Close.Content = ShellStyles.Icon("ui_close", 14, selected ? null : ShellStyles.TopbarStrokeCss);
            foreach (var button in new[] { tab.Select, tab.Close })
            {
                if (selected) button.Classes.Remove("topbar-action");
                else if (!button.Classes.Contains("topbar-action")) button.Classes.Add("topbar-action");
            }
            tab.Card.Background = selected ? ShellStyles.Surface : ShellStyles.TopbarHover;
            tab.Card.BoxShadow = selected ? BoxShadows.Parse("0 0 6 0 #26000000") : default;
            tab.Card.ZIndex = selected ? 1 : 0;
            tab.Name.Foreground = selected ? ShellStyles.Ink : ShellStyles.TopbarText;
        }
        tab.Name.Text = title;
        Avalonia.Automation.AutomationProperties.SetName(tab.Name, title);
        // Tab marks: the teal dot means unsaved changes and goes away once a save succeeds. A running task shows the progress dash instead
        // of the dot (the dot comes back after); a failed task shows the red "!" until the next task; finished and cancelled tasks leave no mark.
        var showsProgress = project.WorkspaceShowsTaskProgress;
        tab.Dirty.IsVisible = project.WorkspaceDirty && !showsProgress;
        tab.Progress.IsVisible = showsProgress;
        tab.Progress.Value = project.WorkspaceTaskProgress;
        tab.Progress.IsIndeterminate = project.WorkspaceTaskProgress <= 0;
        tab.Task.IsVisible = project.WorkspaceShowsTaskFailure;
        var hint = project.WorkspaceProjectPath is null ? title : project.WorkspaceHeaderPath;
        if (project.WorkspaceDirty) hint += "\n" + LocalText.Get("Unsaved changes");
        if (project.WorkspaceTaskStatus is { } status) hint += "\n" + LocalText.Get(status);
        ToolTip.SetTip(tab.Select, hint); ToolTip.SetTip(tab.Card, hint);
        Avalonia.Automation.AutomationProperties.SetName(tab.Select, title + (project.WorkspaceDirty ? ", " + LocalText.Get("Unsaved changes") : ""));
        ToolTip.SetTip(tab.Close, LocalText.Get("Close project"));
        Avalonia.Automation.AutomationProperties.SetName(tab.Close, LocalText.Get("Close project"));
    }
    private void ResizeTabs(double availableWidth)
    {
        tabAvailableWidth = availableWidth;
        var cards = tabs.Children.OfType<Border>().ToArray();
        if (cards.Length == 0 || availableWidth <= 0) return;
        var rawWidth = (availableWidth - 32 - tabs.Spacing * cards.Length - 1 / RenderScaling) / cards.Length;
        var width = Math.Clamp(Math.Floor(rawWidth * RenderScaling) / RenderScaling, 128, 260);
        foreach (var card in cards) card.Width = width;
        tabIndicator.InvalidateVisual();
    }
    internal void CloseAfterCleanup() { allowClose = true; Close(); }
}
