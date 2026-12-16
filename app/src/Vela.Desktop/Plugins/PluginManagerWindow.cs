using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Vela.Contracts;

namespace Vela.Desktop.Plugins;

/// <summary>Colours of the plugin notice bars (the amber and red bars of the worker-recovery notice).</summary>
internal static class PluginStyles
{
    internal static readonly IBrush WarningBack = ThemePalette.Brush("#FFF4D6"), WarningEdge = ThemePalette.Brush("#E0A100");
    internal static readonly IBrush ErrorBack = ThemePalette.Brush("#FDECEA"), ErrorEdge = ThemePalette.Brush("#D93025"), ErrorInk = ThemePalette.Brush("#B3261E");
    internal static readonly FontFamily Mono = new("Consolas, Cascadia Mono, monospace");
}

/// <summary>The plugin manager: a centred dialog; every action runs off the UI thread behind a busy card.</summary>
internal sealed class PluginManagerWindow : Window
{
    private readonly PluginHost host;
    private readonly Grid layers = new();
    private readonly Panel overlay = new() { Name = "PluginOverlay", IsVisible = false, Background = new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF)) };
    private readonly Border dropHint;
    private readonly StackPanel list = new() { Name = "PluginList", Spacing = 2, Margin = new Thickness(8, 4, 8, 8) };
    private readonly ContentControl detail = new() { Name = "PluginDetail" };
    private readonly StackPanel filters = new() { Orientation = Orientation.Horizontal, Spacing = 4 };
    private readonly StackPanel banners = new() { Spacing = 0 };
    private readonly TextBox search;
    private readonly Grid body;
    private readonly ContentControl storeView = new() { Name = "PluginStoreView", IsVisible = false };
    private readonly PluginStore store;
    private string filter = "all";
    private string? selected;
    private bool showLog;
    private bool working;
    private bool closed;
    private CancellationTokenSource? downloadCancel;
    private SelectableTextBlock? logText;
    private ScrollViewer? logScroll;
    private PluginEntry? logEntry;
    private Button? logTab;
    // Release notes (D-PLG-007 10): which "What's new" panels are open and which show everything, kept across redraws.
    private readonly HashSet<string> notesOpen = new(StringComparer.Ordinal), notesMore = new(StringComparer.Ordinal);

    /// <param name="onlinePage">Opens on the Online plugins page (Home's hint when no plugin gives an online source, owner 12-14).</param>
    internal PluginManagerWindow(PluginHost host, bool onlinePage = false)
    {
        this.host = host;
        if (onlinePage) filter = "online";
        Title = LocalText.Get("Plugins");
        Name = "PluginManagerWindow";
        Width = 960; Height = 640; MinWidth = 760; MinHeight = 520;
        CanResize = true;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontFamily = ShellStyles.SourceFont; FontSize = ShellStyles.SmallFontSize;
        Background = ShellStyles.Surface;

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*") };
        root.Children.Add(DialogChrome.TitleBar(this, Close));
        Grid.SetRow(banners, 1); root.Children.Add(banners);

        search = new TextBox { Name = "PluginSearch", Width = 240, Watermark = LocalText.Get("Search plugins"), VerticalAlignment = VerticalAlignment.Center };
        search.TextChanged += (_, _) => RefreshList();
        var gear = new Button { Name = "PluginGear", Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2,
            Children = { ShellStyles.Icon("ui_settings", 18), ShellStyles.Icon("ui_chevron_down", 14) } },
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(6, 4), VerticalAlignment = VerticalAlignment.Center };
        gear.Classes.Add("tool");
        ToolTip.SetTip(gear, C("More"));
        var installItem = new MenuItem { Header = LocalText.Get("Install plugin from disk…"), Name = "PluginInstallFromDisk" };
        installItem.Click += async (_, _) => await PickAndInstallAsync();
        var folderItem = new MenuItem { Header = LocalText.Get("Open plugin folder") };
        folderItem.Click += (_, _) => OpenFolder(host.UserPlugins);
        var restoreItem = new MenuItem { Header = LocalText.Get("Restore preinstalled plugins"), Name = "PluginRestorePreinstalled" };
        restoreItem.Click += async (_, _) => await RestorePreinstalledAsync();
        gear.ContextMenu = new ContextMenu { ItemsSource = new object[] { installItem, folderItem, restoreItem } };
        // Release packages carry no seed plugins (owner 12-14): "Restore preinstalled plugins" shows only when there is a seed.
        gear.Click += (_, _) => { restoreItem.IsVisible = host.SeedIds().Count > 0; gear.ContextMenu.Open(gear); };
        var top = new DockPanel { Margin = new Thickness(16, 10, 12, 6), LastChildFill = false };
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { search, gear } };
        DockPanel.SetDock(right, Dock.Right); top.Children.Add(right);
        DockPanel.SetDock(filters, Dock.Left); top.Children.Add(filters);
        var topBorder = new Border { BorderBrush = ShellStyles.Outline, BorderThickness = new Thickness(0, 0, 0, 1), Child = top };
        Grid.SetRow(topBorder, 2); root.Children.Add(topBorder);

        body = new Grid { ColumnDefinitions = new ColumnDefinitions("300,1,*") };
        dropHint = new Border { Name = "PluginDropHint", Margin = new Thickness(8), Padding = new Thickness(8, 10), CornerRadius = new CornerRadius(6),
            BorderBrush = ShellStyles.Outline, BorderThickness = new Thickness(1),
            Child = new TextBlock { Text = LocalText.Get("Drop a plugin zip here to install it"), Foreground = ShellStyles.MutedInk, HorizontalAlignment = HorizontalAlignment.Center, TextWrapping = TextWrapping.Wrap } };
        var left = new DockPanel();
        DockPanel.SetDock(dropHint, Dock.Bottom); left.Children.Add(dropHint);
        left.Children.Add(new ScrollViewer { Content = list, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        body.Children.Add(left);
        var line = new Border { Background = ShellStyles.Outline }; Grid.SetColumn(line, 1); body.Children.Add(line);
        Grid.SetColumn(detail, 2); body.Children.Add(detail);
        Grid.SetRow(body, 3); root.Children.Add(body);
        Grid.SetRow(storeView, 3); root.Children.Add(storeView);

        var grip = new Border { Width = 14, Height = 14, Background = Brushes.Transparent, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
            Cursor = new Cursor(StandardCursorType.BottomRightCorner), Child = new TextBlock { Text = "◢", FontSize = 9, Foreground = ShellStyles.Outline, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom } };
        grip.PointerPressed += (_, e) => { if (e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed) FramelessResize.Begin(this, WindowEdge.SouthEast, e); };

        layers.Children.Add(root);
        layers.Children.Add(grip);
        layers.Children.Add(overlay);
        Content = DialogChrome.Frame(this, layers, ShellStyles.Surface);

        DragDrop.SetAllowDrop(this, true);
        // A drop is taken only while nothing else is on the overlay: a card waiting for an answer (install, uninstall, a
        // question) is never replaced by the drop cover or another install, so its awaiter always completes.
        AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            var zip = DroppedZip(e);
            var free = zip is not null && AcceptsDrop;
            e.DragEffects = free ? DragDropEffects.Copy : DragDropEffects.None;
            if (free && ShownCard?.Name != "PluginDropCover") ShowCard(DropCover(), dim: true);
        });
        // DragLeave bubbles up from every child the pointer leaves, including the moment the cover appears under it: hiding then
        // made the cover blink (owner 12-13). Hide only when the pointer has really left the window.
        AddHandler(DragDrop.DragLeaveEvent, (_, e) =>
        {
            var at = e.GetPosition(this);
            if (at.X <= 0 || at.Y <= 0 || at.X >= Bounds.Width || at.Y >= Bounds.Height) HideDropCover();
        });
        AddHandler(DragDrop.DropEvent, async (_, e) =>
        {
            var zip = DroppedZip(e);
            var free = AcceptsDrop;
            HideDropCover();
            if (zip is null || !free) return;
            e.Handled = true;
            await InstallFromAsync(zip);
        });

        store = host.Store;
        host.Changed += Refresh;
        store.Changed += OnStoreChanged;
        Closed += (_, _) =>
        {
            closed = true;
            downloadCancel?.Cancel();
            host.Changed -= Refresh; store.Changed -= OnStoreChanged; if (logEntry is not null) logEntry.Log.Changed -= OnLogChanged;
        };
        Refresh();
        // The saved online list shows at once; an old one is read again in the background (D-PLG-007 section 2).
        if (!host.SafeMode) _ = store.RefreshAsync(force: false);
    }

    private static string T(string text) => LocalText.Get(text);
    private static string C(string text) => LocalText.Get(text, "plugins");
    private static string F(string format, params object?[] args) => string.Format(CultureInfo.CurrentCulture, LocalText.Get(format), args);

#pragma warning disable CS0618 // IDataObject file list (Avalonia 11.3 keeps it as the documented drop source, as MainWindow.AppendModel.cs)
    private static string? DroppedZip(DragEventArgs e) => (e.Data.GetFiles() ?? []).Select(x => x.TryGetLocalPath()).OfType<string>()
        .FirstOrDefault(p => p.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));
#pragma warning restore CS0618

    // ---- list ----

    private void Refresh()
    {
        banners.Children.Clear();
        if (host.SafeMode) banners.Children.Add(Banner(T("Plugins were not loaded in this run (safe mode)."), warning: true, "PluginSafeModeBanner"));
        if (host.RuntimeError is { } runtime) banners.Children.Add(Banner(T("The plugin runtime could not start.") + " " + runtime, warning: false, "PluginRuntimeBanner"));
        RefreshList();
        RefreshDetail();
    }

    private static bool IsError(PluginEntry e) => e.Status == PluginStatus.Error;

    private void RefreshList()
    {
        var all = host.Entries;
        filters.Children.Clear();
        foreach (var (key, label, count) in new[]
        {
            ("all", C("All"), all.Count),
            ("enabled", C("Enabled"), all.Count(e => e.Enabled && !IsError(e))),
            ("disabled", C("Disabled"), all.Count(e => !e.Enabled && !IsError(e))),
            ("error", C("Errors"), all.Count(IsError)),
            ("online", T("Online plugins"), UpdateCount()),
        })
        {
            var shown = key == "online" ? (count > 0 ? label + " " + count.ToString(CultureInfo.CurrentCulture) : label) : label + " " + count.ToString(CultureInfo.CurrentCulture);
            var button = new Button { Name = "PluginFilter-" + key, Content = shown, Padding = new Thickness(10, 4),
                Background = filter == key ? ShellStyles.AccentSoft : Brushes.Transparent, BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(4),
                Foreground = filter == key ? ShellStyles.AccentText : ShellStyles.DialogText };
            button.Classes.Add("tool");
            button.Click += (_, _) => { filter = key; RefreshList(); };
            filters.Children.Add(button);
        }
        var text = search.Text?.Trim() ?? "";
        bool Show(PluginEntry e) => filter switch
        {
            "enabled" => e.Enabled && !IsError(e), "disabled" => !e.Enabled && !IsError(e), "error" => IsError(e), _ => true,
        } && (text.Length == 0 || e.Name.Contains(text, StringComparison.CurrentCultureIgnoreCase) || (e.Manifest?.Author ?? "").Contains(text, StringComparison.CurrentCultureIgnoreCase)
            || e.Description.Contains(text, StringComparison.CurrentCultureIgnoreCase) || e.Id.Contains(text, StringComparison.OrdinalIgnoreCase));
        list.Children.Clear();
        // One list in install order (preinstalled plugins are ordinary plugins).
        foreach (var e in all.OrderBy(e => e.Order).ThenBy(e => e.Id, StringComparer.Ordinal).Where(Show)) list.Children.Add(Row(e));
        if (all.Count == 0) list.Children.Add(new TextBlock { Name = "PluginNoPlugins", Text = T("No plugins installed yet"), Foreground = ShellStyles.MutedInk, Margin = new Thickness(12, 10) });
        if (selected is not null && all.All(e => e.Id != selected)) selected = null;
        var online = filter == "online";
        body.IsVisible = !online;
        storeView.IsVisible = online;
        if (online) RefreshStore();
    }

    private Control PluginIcon(PluginEntry e, double size)
    {
        if (e.Manifest?.Icon is { } icon)
        {
            var path = Path.Combine(e.Directory, icon);
            try { if (File.Exists(path) && path.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) return new Image { Source = new Bitmap(path), Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center }; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        }
        return ShellStyles.Icon("ui_plugins", size);
    }

    private Control Row(PluginEntry e)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 10 };
        grid.Children.Add(PluginIcon(e, 24));
        var subtitle = e.Crashed && !e.Enabled ? T("Off · stopped the app last time") : e.Subtitle;
        var text = new StackPanel { Spacing = 2, Children =
        {
            new TextBlock { Text = e.Name, FontWeight = FontWeight.SemiBold, Foreground = ShellStyles.Ink, TextTrimming = TextTrimming.CharacterEllipsis },
            new TextBlock { Text = subtitle, FontSize = 12, Foreground = ShellStyles.MutedInk, TextTrimming = TextTrimming.CharacterEllipsis },
        } };
        Grid.SetColumn(text, 1); grid.Children.Add(text);
        Control state;
        if (IsError(e)) state = new TextBlock { Name = "PluginRowError", Text = "⚠ " + C("Error"), Foreground = PluginStyles.ErrorInk, VerticalAlignment = VerticalAlignment.Center };
        else
        {
            var check = new CheckBox { Name = "PluginRowSwitch", IsChecked = e.Enabled, IsEnabled = !host.SafeMode && !working, VerticalAlignment = VerticalAlignment.Center, MinWidth = 0 };
            check.Click += async (_, _) => await ToggleAsync(e, check.IsChecked == true);
            state = check;
        }
        Grid.SetColumn(state, 2); grid.Children.Add(state);
        var row = new Button { Name = "PluginRow:" + e.Id, Content = grid, Padding = new Thickness(10, 8), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(0),
            Background = e.Id == selected ? ShellStyles.AccentSoft : Brushes.Transparent, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        row.Classes.Add("tool");
        Avalonia.Automation.AutomationProperties.SetName(row, e.Name);
        row.Click += (_, _) => { selected = e.Id; showLog = false; RefreshList(); RefreshDetail(); };
        return row;
    }

    // ---- detail ----

    private void RefreshDetail()
    {
        if (logEntry is not null) { logEntry.Log.Changed -= OnLogChanged; logEntry = null; }
        logText = null; logScroll = null; logTab = null;
        if (selected is null || host.Find(selected) is not { } e) { detail.Content = Empty(); return; }
        var panel = new DockPanel { Margin = new Thickness(20, 16, 20, 12) };
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 14 };
        head.Children.Add(PluginIcon(e, 44));
        var lines = new StackPanel { Spacing = 3 };
        lines.Children.Add(new TextBlock { Name = "PluginDetailName", Text = e.Name, FontSize = 18, FontWeight = FontWeight.SemiBold, Foreground = ShellStyles.Ink });
        lines.Children.Add(new TextBlock { Text = string.Join(" · ", new[] { e.Subtitle, e.Manifest?.Version ?? "", e.Manifest?.Author ?? "" }.Where(s => s.Length > 0)), Foreground = ShellStyles.MutedInk });
        if (e.InstalledAt is { } at) lines.Children.Add(new TextBlock { Text = F("installed {0}", at), Foreground = ShellStyles.MutedInk, FontSize = 12 });
        Grid.SetColumn(lines, 1); head.Children.Add(lines);
        var top = new StackPanel { Spacing = 10 };
        top.Children.Add(head);
        top.Children.Add(new Border { Height = 1, Background = ShellStyles.Outline });
        if (IsError(e))
        {
            var bar = Banner(F("{0} (code {1})", e.Error ?? T("The plugin could not be loaded."), (int)e.ErrorCode), warning: false, "PluginErrorBanner");
            if (bar.Child is DockPanel dock)
            {
                var link = new Button { Content = T("View log"), Background = Brushes.Transparent, BorderThickness = new Thickness(0), Foreground = ShellStyles.AccentText, Padding = new Thickness(6, 0), VerticalAlignment = VerticalAlignment.Center };
                link.Classes.Add("tool");
                link.Click += (_, _) => { showLog = true; RefreshDetail(); };
                DockPanel.SetDock(link, Dock.Right); dock.Children.Insert(0, link);
            }
            top.Children.Add(bar);
        }
        else if (e.Crashed && !e.Enabled) top.Children.Add(Banner(T("Turned off because the app stopped while loading it last time."), warning: true, "PluginCrashedBanner"));
        if (e.RestartVersion is { } waiting)
        {
            var bar = Banner(F("Version {0} is installed and takes effect after a restart.", waiting), warning: true, "PluginRestartBanner");
            if (bar.Child is DockPanel dock)
            {
                var restart = new Button { Name = "PluginRestartNowBanner", Content = T("Restart now"), Padding = new Thickness(10, 2), VerticalAlignment = VerticalAlignment.Center };
                restart.Click += async (_, _) => await RestartNowAsync();
                DockPanel.SetDock(restart, Dock.Right); dock.Children.Insert(0, restart);
            }
            top.Children.Add(bar);
        }
        if (store.Find(e.Id) is { } newer && PluginStore.Decide(newer, InstalledVersion(e.Id)) == StoreAction.Update && !host.SafeMode)
        {
            var bar = Banner(F("Version {0} is available on GitHub.", newer.Version), warning: true, "PluginUpdateBanner");
            if (bar.Child is DockPanel dock)
            {
                var update = new Button { Name = "PluginUpdateFromBanner", Content = T("Update plugin"), Padding = new Thickness(10, 2), VerticalAlignment = VerticalAlignment.Center, IsEnabled = !working };
                update.Click += async (_, _) => await StoreInstallAsync(newer);
                DockPanel.SetDock(update, Dock.Right); dock.Children.Insert(0, update);
                var (toggle, notesPanel) = WhatsNew(newer, InstalledVersion(e.Id), "detail:" + e.Id);
                toggle.Margin = new Thickness(0, 0, 12, 0);
                DockPanel.SetDock(toggle, Dock.Right); dock.Children.Insert(1, toggle);
                top.Children.Add(bar);
                notesPanel.Margin = new Thickness(16, 0, 16, 4);
                top.Children.Add(notesPanel);
            }
            else top.Children.Add(bar);
        }
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        var enabled = new CheckBox { Name = "PluginEnabled", Content = C("Enabled"), IsChecked = e.Enabled, IsEnabled = !host.SafeMode && !working && e.Manifest is not null, VerticalAlignment = VerticalAlignment.Center };
        enabled.Click += async (_, _) => await ToggleAsync(e, enabled.IsChecked == true);
        var reload = new Button { Name = "PluginReload", Content = T("Reload"), IsEnabled = !host.SafeMode && !working };
        reload.Click += async (_, _) => await RunAsync(T("Reloading…"), () => host.ReloadAsync(e.Id));
        var uninstall = new Button { Name = "PluginUninstall", Content = T("Uninstall"), IsEnabled = !working };
        uninstall.Click += (_, _) => ConfirmUninstall(e);
        actions.Children.Add(enabled); actions.Children.Add(reload); actions.Children.Add(uninstall);
        top.Children.Add(actions);
        top.Children.Add(new Border { Height = 1, Background = ShellStyles.Outline });
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        Button Tab(string text, bool on, Action click, string name)
        {
            var b = new Button { Name = name, Content = text, Padding = new Thickness(12, 4), BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(4),
                Background = on ? ShellStyles.AccentSoft : Brushes.Transparent, Foreground = on ? ShellStyles.AccentText : ShellStyles.DialogText };
            b.Classes.Add("tool"); b.Click += (_, _) => click(); return b;
        }
        tabs.Children.Add(Tab(T("Details"), !showLog, () => { showLog = false; RefreshDetail(); }, "PluginTabDetails"));
        logTab = Tab(LogTabText(e), showLog, () => { showLog = true; RefreshDetail(); }, "PluginTabLog");
        tabs.Children.Add(logTab);
        // The tab's count of unread warnings and errors follows the log while the details show.
        if (!showLog) { logEntry = e; e.Log.Changed += OnLogChanged; }
        top.Children.Add(tabs);
        DockPanel.SetDock(top, Dock.Top); panel.Children.Add(top);
        panel.Children.Add(showLog ? LogView(e) : Details(e));
        detail.Content = panel;
    }

    private Control Empty()
    {
        var install = new Button { Name = "PluginEmptyInstall", Content = T("Install plugin from disk…"), HorizontalAlignment = HorizontalAlignment.Center, IsEnabled = !host.SafeMode && !working };
        install.Click += async (_, _) => await PickAndInstallAsync();
        var online = new Button { Name = "PluginEmptyOnline", Content = T("Browse online plugins"), HorizontalAlignment = HorizontalAlignment.Center, IsEnabled = !host.SafeMode };
        online.Click += (_, _) => { filter = "online"; RefreshList(); };
        return new StackPanel { Spacing = 14, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Children =
        {
            new TextBlock { Text = T("Plugins add features to the app, such as online model sources on the home page."), Foreground = ShellStyles.MutedInk, TextWrapping = TextWrapping.Wrap, MaxWidth = 420, TextAlignment = TextAlignment.Center },
            online,
            install,
        } };
    }

    private Control Details(PluginEntry e)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 16, RowSpacing = 8, Margin = new Thickness(0, 12, 0, 0) };
        var row = 0;
        void Add(string label, Control value)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var l = new TextBlock { Text = label, Foreground = ShellStyles.MutedInk, VerticalAlignment = VerticalAlignment.Top };
            Grid.SetRow(l, row); grid.Children.Add(l);
            Grid.SetRow(value, row); Grid.SetColumn(value, 1); grid.Children.Add(value);
            row++;
        }
        TextBlock Value(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = ShellStyles.DialogText };
        var description = new TextBlock { Text = e.Description, TextWrapping = TextWrapping.Wrap, Foreground = ShellStyles.DialogText, Margin = new Thickness(0, 12, 0, 0) };
        var places = e.Manifest is { } m ? string.Join("\n", m.HomeSources.Select(s => T("Home") + " › " + e.Strings.Text(s.Title))) : "";
        Add(T("Appears in"), Value(places.Length > 0 ? places : "—"));
        Add(T("Dependencies"), Value(e.Manifest is { Dependencies.Count: > 0 } d ? string.Join(", ", d.Dependencies) : T("None")));
        Add(T("Network"), Value(e.Manifest is { Network.Count: > 0 } n ? string.Join(", ", n.Network) : T("None")));
        Add(C("License"), Value(e.Manifest?.License is { Length: > 0 } lic ? lic : "—"));
        // A short label instead of the absolute path; "Open" opens the version folder in use.
        var open = new Button { Name = "PluginOpenFolder", Content = C("Open"), Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0), Foreground = ShellStyles.AccentText,
            VerticalAlignment = VerticalAlignment.Top };
        open.Classes.Add("tool");
        open.Click += (_, _) => OpenFolder(e.Directory);
        Add(T("Folder"), new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children =
        {
            new TextBlock { Name = "PluginFolderLabel", Text = FolderLabel(e), Foreground = ShellStyles.DialogText, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Top },
            open,
        } });
        return new ScrollViewer { Content = new StackPanel { Children = { description, grid } }, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    }

    internal static string FolderLabel(PluginEntry e) => T("Plugin folder") + " › " + e.Id;

    private Control LogView(PluginEntry e)
    {
        e.Log.MarkReadQuiet();
        var copy = new Button { Content = T("Copy all"), Name = "PluginLogCopy" };
        copy.Click += async (_, _) => { if (Clipboard is { } c) await c.SetTextAsync(string.Join(Environment.NewLine, e.Log.Lines)); };
        var clear = new Button { Content = C("Clear"), Name = "PluginLogClear" };
        clear.Click += (_, _) => e.Log.Clear();
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 10, 0, 8), Children = { copy, clear } };
        logText = new SelectableTextBlock { Name = "PluginLogText", FontFamily = PluginStyles.Mono, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = ShellStyles.DialogText };
        logScroll = new ScrollViewer { Content = logText, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Background = ThemePalette.Brush("#F7F8FA"), Padding = new Thickness(8) };
        logEntry = e;
        e.Log.Changed += OnLogChanged;
        FillLog();
        var dock = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top); dock.Children.Add(bar); dock.Children.Add(logScroll);
        return dock;
    }

    private string LogTabText(PluginEntry e) => T("Log") + (e.Log.UnreadProblems is var n and > 0 && !showLog ? " " + n.ToString(CultureInfo.CurrentCulture) : "");

    private void OnLogChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (logEntry is null) return;
        if (showLog) { logEntry.Log.MarkReadQuiet(); FillLog(); }
        else if (logTab is not null) logTab.Content = LogTabText(logEntry);
    });

    private void FillLog()
    {
        if (logEntry is null || logText is null) return;
        logText.Text = string.Join("\n", logEntry.Log.Lines);
        logScroll?.ScrollToEnd();
    }

    private static Border Banner(string text, bool warning, string name)
    {
        var dock = new DockPanel { Children = { new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = warning ? ShellStyles.Ink : PluginStyles.ErrorInk, VerticalAlignment = VerticalAlignment.Center } } };
        return new Border { Name = name, Background = warning ? PluginStyles.WarningBack : PluginStyles.ErrorBack, BorderBrush = warning ? PluginStyles.WarningEdge : PluginStyles.ErrorEdge,
            BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(16, 8), Child = dock };
    }

    // ---- actions ----

    private async Task ToggleAsync(PluginEntry e, bool on)
    {
        if (working || CardOpen) { RefreshList(); RefreshDetail(); return; }
        if (on && e.Crashed && !await ConfirmAsync(F("{0} stopped the app while loading last time. Turn it on anyway?", e.Name), C("Turn on"), "PluginCrashConfirm"))
        { RefreshList(); RefreshDetail(); return; }
        await RunAsync(on ? T("Turning on…") : T("Turning off…"), () => host.SetEnabledAsync(e.Id, on));
    }

    private async Task RunAsync(string busyText, Func<Task<KernelResult>> operation)
    {
        if (working || CardOpen) return;
        working = true;
        ShowCard(Busy(busyText), dim: true);
        KernelResult result;
        try { result = await operation(); }
        catch (Exception ex) { result = new(ErrorCode.InternalError, ex.Message); }
        finally { working = false; HideCard(); }
        Refresh();
        if (!result.IsSuccess && result.ErrorCode != ErrorCode.Cancelled) ShowMessage(T("The plugin could not be changed."), F("Code {0}. Details are in the plugin's log.", (int)result.ErrorCode));
    }

    /// <summary>A card waits for an answer (install, uninstall, a question): another operation would replace it.</summary>
    private bool CardOpen => ShownCard is { Name: not "PluginDropCover" };

    internal async Task RestorePreinstalledAsync()
    {
        if (working || host.SafeMode || CardOpen) return;
        working = true;
        ShowCard(Busy(T("Restoring…")), dim: true);
        KernelResult result;
        try { result = await host.RestorePreinstalledAsync(); }
        catch (Exception ex) { result = new(ErrorCode.InternalError, ex.Message); }
        finally { working = false; HideCard(); }
        Refresh();
        if (!result.IsSuccess) ShowMessage(T("The plugin could not be installed."), F("Code {0}. Details are in the plugin's log.", (int)result.ErrorCode));
        else if (result.Message == "0") ShowMessage(T("Restore preinstalled plugins"), T("All preinstalled plugins are installed."));
    }

    private async Task PickAndInstallAsync()
    {
        if (working || host.SafeMode || CardOpen) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        { Title = T("Install plugin from disk…"), AllowMultiple = false, FileTypeFilter = [new FilePickerFileType(T("Plugin package")) { Patterns = ["*.zip"] }] });
        if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path) return;
        await InstallFromAsync(path);
    }

    /// <summary>Install from a zip: check (busy card) -> confirmation card -> install (busy card) -> select it.</summary>
    /// <param name="from">The online list's entry when the zip was downloaded from it: the card says where it came from and the
    /// package must be that plugin and version.</param>
    internal async Task InstallFromAsync(string zip, StoreItem? from = null)
    {
        if (working) return;
        working = true;
        ShowCard(Busy(T("Checking the plugin…")), dim: true);
        PluginInstallCandidate candidate;
        try { candidate = await host.InspectAsync(zip, CancellationToken.None); }
        catch (Exception ex) { candidate = new(zip, null, null, new(ErrorCode.InternalError, ex.Message), null, PluginStrings.Empty); }
        finally { working = false; }
        var origin = from?.Origin ?? Path.GetFileName(zip);
        if (from is not null && candidate.CanInstall && (candidate.Manifest!.Id != from.Id || candidate.Manifest.Version != from.Version))
        {
            PluginHost.Discard(candidate);
            candidate = candidate with { StagingDirectory = null, Check = new(ErrorCode.InvalidArgument,
                F("The package is {0} {1}, not the version listed on GitHub.", candidate.Manifest.Id, candidate.Manifest.Version)) };
        }
        if (!candidate.CanInstall) { ShowCard(RefusedCard(candidate, origin), dim: true); return; }
        var install = await ShowInstallCardAsync(candidate, origin, from);
        if (!install) { PluginHost.Discard(candidate); HideCard(); return; }
        working = true;
        var withDependencies = candidate.Manifest!.Dependencies.Count > 0;
        using var cancel = new CancellationTokenSource();
        TextBlock? line = null;
        if (withDependencies) { var (card, text) = DependencyCard(candidate, cancel); line = text; ShowCard(card, dim: true); }
        else ShowCard(Busy(T("Installing…")), dim: true);
        var progress = new Progress<string>(text => { if (line is not null) line.Text = text; });
        KernelResult result;
        try { result = await host.InstallAsync(candidate, progress, cancel.Token); }
        catch (Exception ex) { result = new(ErrorCode.InternalError, ex.Message); }
        finally { working = false; HideCard(); }
        if (result.IsSuccess) selected = candidate.Manifest!.Id;
        Refresh();
        if (result.IsSuccess && result.Message == PluginHost.RestartMessage) { ShowRestartCard(candidate.Strings.Text(candidate.Manifest!.Name), candidate.Manifest.Version); return; }
        if (result.IsSuccess || result.ErrorCode == ErrorCode.Cancelled) return;
        if (withDependencies && host.LastDependencyOutput.Length > 0) ShowDependencyFailure(host.LastDependencyOutput, result);
        else ShowMessage(T("The plugin could not be installed."), F("Code {0}. Details are in the plugin's log.", (int)result.ErrorCode) + "\n" + result.Message);
    }

    /// <summary>The install card while uv installs the dependencies (uv's latest line, Cancel).</summary>
    private (Border Card, TextBlock Line) DependencyCard(PluginInstallCandidate candidate, CancellationTokenSource cancel)
    {
        var line = new TextBlock { Name = "PluginDependencyLine", Text = string.Join(", ", candidate.Manifest!.Dependencies), Foreground = ShellStyles.MutedInk, FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis, FontFamily = PluginStyles.Mono };
        var stop = new Button { Name = "PluginDependencyCancel", Content = T("Cancel"), IsCancel = true };
        stop.Click += (_, _) => { stop.IsEnabled = false; cancel.Cancel(); };
        var card = Card(T("Install plugin"), new StackPanel { Spacing = 10, Children =
        {
            new TextBlock { Text = candidate.Strings.Text(candidate.Manifest.Name) + " " + candidate.Manifest.Version, FontWeight = FontWeight.SemiBold, Foreground = ShellStyles.Ink },
            new TextBlock { Name = "PluginDependencyTitle", Text = T("Installing dependencies…"), Foreground = ShellStyles.DialogText },
            new ProgressBar { IsIndeterminate = true, Height = 4, MinHeight = 4 },
            line,
        } }, stop);
        card.Name = "PluginDependencyCard";
        return (card, line);
    }

    /// <summary>A failed dependency install shows a summary of uv's output and "Copy details"; the plugin is not installed.</summary>
    private void ShowDependencyFailure(string output, KernelResult result)
    {
        var close = new Button { Content = T("Close"), IsDefault = true, Name = "PluginCardClose" };
        close.Click += (_, _) => HideCard();
        var copy = new Button { Content = T("Copy details"), Name = "PluginCopyDetails" };
        copy.Click += async (_, _) => { if (Clipboard is { } c) await c.SetTextAsync(output); };
        var summary = string.Join("\n", output.Split('\n').TakeLast(8));
        var card = Card(T("The plugin could not be installed."), new StackPanel { Spacing = 8, Children =
        {
            new TextBlock { Name = "PluginDependencyFailure", TextWrapping = TextWrapping.Wrap, Foreground = ShellStyles.DialogText,
                Text = result.Message?.StartsWith(PluginHost.DownloadFailedMessage, StringComparison.Ordinal) == true
                    ? F("The dependencies could not be downloaded (code {0}): this plugin needs the internet for them. Check the connection, or ask its author for a package with its wheels. The plugin was not installed.", (int)result.ErrorCode)
                    : F("Its dependencies could not be installed (code {0}). The plugin was not installed.", (int)result.ErrorCode) },
            new ScrollViewer { MaxHeight = 180, Background = ThemePalette.Brush("#F7F8FA"), Padding = new Thickness(8), HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = new SelectableTextBlock { Name = "PluginDependencyOutput", Text = summary, FontFamily = PluginStyles.Mono, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = ShellStyles.DialogText } },
        } }, copy, close);
        ShowCard(card, dim: true);
    }

    /// <summary>Test seam: what "Restart now" does once the manager has closed (closes as by the user, unsaved work asked first).</summary>
    internal static Func<Task<KernelResult>> RestartAction { get; set; } = () => Avalonia.Application.Current is App app ? app.RequestRestartAsync() : Task.FromResult(new KernelResult(ErrorCode.Unsupported));

    private bool restarting;

    /// <summary>"Restart now": the app's close refuses while a child window is open, so the manager closes first.</summary>
    internal async Task<KernelResult> RestartNowAsync()
    {
        if (restarting || working) return new(ErrorCode.Busy);
        restarting = true;
        HideCard();
        if (IsVisible)
        {
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Closed += (_, _) => closed.TrySetResult();
            Close();
            await closed.Task;
        }
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        KernelResult result;
        try { result = await RestartAction(); }
        catch (Exception ex) { result = new(ErrorCode.InternalError, ex.Message); }
        if (!result.IsSuccess) Vela.Application.Diagnostics.AppLog.Info("plugins", "restart now: not restarted (" + result.ErrorCode + ") " + result.Message);
        return result;
    }

    /// <summary>An update whose dependencies changed takes effect after a restart.</summary>
    private void ShowRestartCard(string name, string version)
    {
        var later = new Button { Content = T("Later"), IsCancel = true, Name = "PluginCardClose" };
        later.Click += (_, _) => HideCard();
        var now = new Button { Content = T("Restart now"), IsDefault = true, Name = "PluginRestartNow" };
        now.Click += async (_, _) => await RestartNowAsync();
        ShowCard(Card(T("Update installed"), new TextBlock { Name = "PluginRestartText", TextWrapping = TextWrapping.Wrap, Foreground = ShellStyles.DialogText,
            Text = F("{0} {1} takes effect after a restart: its dependencies changed. Until then the current version keeps running.", name, version) }, later, now), dim: true);
    }

    private Control RefusedCard(PluginInstallCandidate candidate, string origin)
    {
        // Not for this system: platforms say so, or (a release before platforms) the package carries Windows program files (PluginHost.RunsHere).
        var reason = candidate.Manifest is { } wanted && (!wanted.RunsOn(host.Platform)
                || candidate.Check.ErrorCode == ErrorCode.Unsupported && candidate.Check.Message?.StartsWith("plugin.json ", StringComparison.Ordinal) == true)
            ? F("This plugin is not available on {0}.", PluginRuntime.SystemName(host.Platform))
            : candidate.Check.ErrorCode switch
        {
            ErrorCode.Unsupported => T("This plugin needs a newer version of the app."),
            ErrorCode.ConfigurationInvalid => T("The plugin's plugin.json is not valid."),
            ErrorCode.IoError => T("The file could not be read."),
            _ => T("The plugin package did not pass the checks."),
        };
        var close = new Button { Content = T("Close"), Name = "PluginCardClose", IsDefault = true };
        close.Click += (_, _) => HideCard();
        return Card(T("Install plugin"), new StackPanel { Spacing = 8, Children =
        {
            new TextBlock { Name = "PluginRefusedReason", Text = reason, TextWrapping = TextWrapping.Wrap, Foreground = ShellStyles.DialogText },
            new TextBlock { Text = candidate.Check.Message ?? "", TextWrapping = TextWrapping.Wrap, Foreground = ShellStyles.MutedInk, FontSize = 12 },
            new TextBlock { Text = F("From {0}", origin), TextWrapping = TextWrapping.Wrap, Foreground = ShellStyles.MutedInk, FontSize = 12 },
        } }, close);
    }

    private Task<bool> ShowInstallCardAsync(PluginInstallCandidate c, string origin, StoreItem? from = null)
    {
        // Closed while the check ran: nobody can answer the card.
        if (closed) return Task.FromResult(false);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var m = c.Manifest!;
        var title = !c.IsUpdate ? T("Install plugin") : c.IsDowngrade ? T("Downgrade plugin") : T("Update plugin");
        var display = c.Strings.Text(m.Name);
        var name = !c.IsUpdate ? display + " " + m.Version : display + " " + c.InstalledVersion + " → " + m.Version + (c.IsDowngrade ? " (" + T("downgrade") + ")" : "");
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 12 };
        head.Children.Add(ShellStyles.Icon("ui_plugins", 36));
        var lines = new StackPanel { Spacing = 2, Children =
        {
            new TextBlock { Name = "PluginCardName", Text = name, FontWeight = FontWeight.SemiBold, FontSize = 16, Foreground = ShellStyles.Ink, TextWrapping = TextWrapping.Wrap },
            new TextBlock { Text = string.Join(" · ", new[] { m.Author.Length > 0 ? F("by {0}", m.Author) : "", m.License }.Where(s => s.Length > 0)), Foreground = ShellStyles.MutedInk },
            new TextBlock { Name = "PluginCardFrom", Text = F("From {0}", origin), Foreground = ShellStyles.MutedInk, FontSize = 12, TextWrapping = TextWrapping.Wrap },
        } };
        Grid.SetColumn(lines, 1); head.Children.Add(lines);
        var facts = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 16, RowSpacing = 6 };
        var r = 0;
        void Fact(string label, string value)
        {
            facts.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var l = new TextBlock { Text = label, Foreground = ShellStyles.MutedInk }; Grid.SetRow(l, r); facts.Children.Add(l);
            var v = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, Foreground = ShellStyles.DialogText }; Grid.SetRow(v, r); Grid.SetColumn(v, 1); facts.Children.Add(v);
            r++;
        }
        Fact(T("Will appear in"), string.Join("\n", m.HomeSources.Select(s => T("Home") + " › " + c.Strings.Text(s.Title))));
        Fact(T("Needs to install"), m.Dependencies.Count > 0 ? string.Join(", ", m.Dependencies) : T("None"));
        if (c.NeedsNetwork) Fact("", "⚠ " + T("The dependencies need to be downloaded from the internet."));
        else if (m.Dependencies.Count > 0) Fact("", T("The dependencies come with the plugin (no internet needed)."));
        Fact(T("Will connect to"), m.Network.Count > 0 ? string.Join(", ", m.Network) : T("None"));
        var cancel = new Button { Name = "PluginCardCancel", Content = T("Cancel"), IsCancel = true };
        var install = new Button { Name = "PluginCardInstall", Content = c.IsDowngrade ? T("Install anyway") : T("Install"), IsDefault = true };
        cancel.Click += (_, _) => done.TrySetResult(false);
        install.Click += (_, _) => done.TrySetResult(true);
        Closed += (_, _) => done.TrySetResult(false);
        var cardBody = new StackPanel { Spacing = 12, Children = { head, new Border { Height = 1, Background = ShellStyles.Outline } } };
        // An update from the online list: the first lines of what it brings (D-PLG-007 10.4).
        if (from is not null && c.IsUpdate && !c.IsDowngrade)
        {
            cardBody.Children.Add(CardNotes(from, c.InstalledVersion!, m.Version));
            cardBody.Children.Add(new Border { Height = 1, Background = ShellStyles.Outline });
        }
        cardBody.Children.Add(facts);
        cardBody.Children.Add(new Border { Height = 1, Background = ShellStyles.Outline });
        cardBody.Children.Add(new TextBlock { Text = "⚠ " + T("Plugins have the same rights as the app. Only install plugins you trust."), TextWrapping = TextWrapping.Wrap, Foreground = ShellStyles.DialogText });
        ShowCard(Card(title, cardBody, cancel, install), dim: true);
        return done.Task;
    }

    private void ConfirmUninstall(PluginEntry e)
    {
        if (working || CardOpen) return;
        var keep = new CheckBox { Name = "PluginKeepData", IsChecked = true, Content = T("Keep plugin data (sign-in, cache)") };
        var cancel = new Button { Content = T("Cancel"), IsCancel = true, Name = "PluginCardCancel" };
        var ok = new Button { Content = T("Uninstall"), IsDefault = true, Name = "PluginCardUninstall" };
        cancel.Click += (_, _) => HideCard();
        ok.Click += async (_, _) => { HideCard(); var keepData = keep.IsChecked == true; await RunAsync(T("Uninstalling…"), () => host.UninstallAsync(e.Id, keepData)); };
        ShowCard(Card(F("Uninstall {0}?", e.Name), new StackPanel { Spacing = 8, Children =
        {
            keep,
            new TextBlock { Text = T("Without it, the sign-in and cache are deleted too."), Foreground = ShellStyles.MutedInk, FontSize = 12, TextWrapping = TextWrapping.Wrap },
        } }, cancel, ok), dim: true);
    }

    private Task<bool> ConfirmAsync(string text, string yes, string name)
    {
        if (closed) return Task.FromResult(false);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancel = new Button { Content = T("Cancel"), IsCancel = true };
        var ok = new Button { Content = yes, IsDefault = true, Name = name };
        cancel.Click += (_, _) => { HideCard(); done.TrySetResult(false); };
        ok.Click += (_, _) => { HideCard(); done.TrySetResult(true); };
        Closed += (_, _) => done.TrySetResult(false);
        ShowCard(Card(T("Plugins"), new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = ShellStyles.DialogText }, cancel, ok), dim: true);
        return done.Task;
    }

    private void ShowMessage(string title, string text)
    {
        var close = new Button { Content = T("Close"), IsDefault = true, Name = "PluginCardClose" };
        close.Click += (_, _) => HideCard();
        ShowCard(Card(title, new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = ShellStyles.DialogText }, close), dim: true);
    }

    // ---- online plugins (D-PLG-007) ----

    private void OnStoreChanged() => Dispatcher.UIThread.Post(() => { if (!closed) { RefreshList(); RefreshDetail(); } });

    /// <summary>The installed version as the online list compares it: a waiting update counts; "?" when its plugin.json is unreadable.</summary>
    private string? InstalledVersion(string id) => host.Find(id) is not { } e ? null : e.RestartVersion ?? e.Manifest?.Version ?? "?";

    private int UpdateCount() => host.SafeMode ? 0 : store.State.Items.Count(i => PluginStore.Decide(i, InstalledVersion(i.Id)) == StoreAction.Update);

    internal static string ProblemText(StoreProblem problem, int status, DateTimeOffset? retry) => problem switch
    {
        StoreProblem.Offline => T("Could not reach GitHub. Check the internet connection."),
        StoreProblem.Timeout => T("GitHub did not answer in time."),
        StoreProblem.RateLimited => retry is { } at ? F("GitHub limits how often the list can be read. Try again after {0}.", at.ToLocalTime().ToString("t", CultureInfo.CurrentCulture))
            : T("GitHub limits how often the list can be read. Try again later."),
        StoreProblem.Server => status > 0 ? F("GitHub answered with an error (HTTP {0}).", status) : T("GitHub's answer could not be read."),
        StoreProblem.Mismatch => T("The downloaded file does not match the one listed on GitHub. Nothing was installed."),
        StoreProblem.TooLarge => T("The file is larger than plugins may be. Nothing was installed."),
        StoreProblem.Untrusted => T("The download pointed to a site other than GitHub. Nothing was installed."),
        StoreProblem.Disk => T("The download could not be saved on this computer."),
        _ => "",
    };

    private static Button Link(string text, string name, Action click)
    {
        var b = new Button { Name = name, Content = text, Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0),
            Foreground = ShellStyles.AccentText, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left, Cursor = new Cursor(StandardCursorType.Hand) };
        b.Classes.Add("tool");
        b.Click += (_, _) => click();
        return b;
    }

    /// <summary>Test seam: opens a GitHub page in the browser (GitHub addresses only).</summary>
    internal static Action<string> OpenPage { get; set; } = url =>
    {
        if (!PluginStore.Trusted(url)) return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        { Vela.Application.Diagnostics.AppLog.Warning("plugins", "open page failed: " + ex.Message); }
    };

    private void RefreshStore()
    {
        var state = store.State;
        var status = new StackPanel { Spacing = 4 };
        var failed = state.Problem != StoreProblem.None && !state.Refreshing;
        string line;
        if (state.Refreshing) line = T("Reading the plugin list from GitHub…");
        else if (failed) line = ProblemText(state.Problem, state.HttpStatus, state.RetryAfter);
        else line = state.ReadAt is { } at ? F("Read from GitHub at {0}.", at.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)) : "";
        status.Children.Add(new TextBlock { Name = "StoreStatus", Text = line, TextWrapping = TextWrapping.Wrap, Foreground = failed ? PluginStyles.ErrorInk : ShellStyles.MutedInk });
        if (failed)
        {
            var shownFrom = state.ReadAt is { } saved ? F("Showing the list saved at {0}.", saved.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)) : T("No saved list yet.");
            status.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children =
            {
                new TextBlock { Name = "StoreSaved", Text = shownFrom, Foreground = ShellStyles.MutedInk, VerticalAlignment = VerticalAlignment.Center },
                Link(T("Open the GitHub page"), "StoreOpenOrganisation", () => OpenPage(PluginStore.OrganisationUrl)),
            } });
        }
        var refresh = new Button { Name = "StoreRefresh", Content = T("Refresh"), IsEnabled = !state.Refreshing && !host.SafeMode, VerticalAlignment = VerticalAlignment.Top };
        refresh.Click += (_, _) => _ = store.RefreshAsync(force: true);
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(refresh, Dock.Right); head.Children.Add(refresh);
        head.Children.Add(status);

        var text = search.Text?.Trim() ?? "";
        var cards = new StackPanel { Name = "StoreList", Spacing = 8 };
        foreach (var item in state.Items.Where(i => text.Length == 0 || i.Name.Contains(text, StringComparison.CurrentCultureIgnoreCase)
            || i.Author.Contains(text, StringComparison.CurrentCultureIgnoreCase) || i.Description.Contains(text, StringComparison.CurrentCultureIgnoreCase)
            || i.Id.Contains(text, StringComparison.OrdinalIgnoreCase)))
            cards.Children.Add(StoreCard(item));
        if (state.Items.Count == 0 && !state.Refreshing && !failed)
            cards.Children.Add(new TextBlock { Name = "StoreEmpty", Text = T("No plugins found on GitHub."), Foreground = ShellStyles.MutedInk, Margin = new Thickness(4, 6) });
        var panel = new DockPanel { Margin = new Thickness(16, 12, 16, 12) };
        DockPanel.SetDock(head, Dock.Top); panel.Children.Add(head);
        panel.Children.Add(new ScrollViewer { Content = cards, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        storeView.Content = panel;
    }

    private Control StoreCard(StoreItem item)
    {
        var installed = InstalledVersion(item.Id);
        var action = PluginStore.Decide(item, installed);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 12 };
        var icon = ShellStyles.Icon("ui_plugins", 32);
        icon.VerticalAlignment = VerticalAlignment.Top;
        grid.Children.Add(icon);
        // The id tells apart plugins with the same name (two "Online models" sources).
        var facts = string.Join(" · ", new[]
        {
            item.Id,
            item.Author.Length > 0 ? F("by {0}", item.Author) : "",
            F("GitHub version {0}", item.Version),
            installed is null ? T("Not installed") : F("Installed version {0}", installed),
        }.Where(s => s.Length > 0));
        var lines = new StackPanel { Spacing = 3, Children =
        {
            new TextBlock { Text = item.Name, FontWeight = FontWeight.SemiBold, FontSize = 14, Foreground = ShellStyles.Ink, TextTrimming = TextTrimming.CharacterEllipsis },
            new TextBlock { Name = "StoreFacts", Text = facts, FontSize = 12, Foreground = ShellStyles.MutedInk, TextWrapping = TextWrapping.Wrap },
        } };
        if (item.Description.Length > 0) lines.Children.Add(new TextBlock { Text = item.Description, Foreground = ShellStyles.DialogText, TextWrapping = TextWrapping.Wrap });
        var links = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, Children = { Link(T("View on GitHub"), "StoreRepo:" + item.Id, () => OpenPage(item.RepoUrl)) } };
        Control? notesPanel = null;
        if (action == StoreAction.Update)
        {
            var (toggle, panel) = WhatsNew(item, installed, "card:" + item.Id);
            links.Children.Add(toggle);
            notesPanel = panel;
        }
        lines.Children.Add(links);
        Grid.SetColumn(lines, 1); grid.Children.Add(lines);
        Control right;
        if (action is StoreAction.Incompatible or StoreAction.NotAvailable)
            right = new TextBlock { Name = "StoreReason:" + item.Id, MaxWidth = 180, TextWrapping = TextWrapping.Wrap, Foreground = ShellStyles.MutedInk, FontSize = 12,
                Text = action == StoreAction.NotAvailable ? F("Not available on {0}", PluginRuntime.SystemName(store.Platform))
                    : item.Compatibility.ErrorCode == ErrorCode.Unsupported ? T("This plugin needs a newer version of the app.") : T("This version of the app cannot read its plugin.json.") };
        else
        {
            var button = new Button { Name = "StoreAction:" + item.Id, MinWidth = 84, HorizontalContentAlignment = HorizontalAlignment.Center,
                Content = action switch { StoreAction.Install => T("Install"), StoreAction.Update => T("Update plugin"), _ => T("Installed") },
                IsEnabled = action != StoreAction.Installed && !working && !host.SafeMode };
            button.Click += async (_, _) => await StoreInstallAsync(item);
            right = button;
        }
        right.VerticalAlignment = VerticalAlignment.Top;
        Grid.SetColumn(right, 2); grid.Children.Add(right);
        // The notes open under the card's text (left edge of the name), across the button column.
        if (notesPanel is not null) { notesPanel.Margin = new Thickness(44, 8, 0, 0); }
        return new Border { Name = "StoreCard:" + item.Id, Child = notesPanel is null ? grid : new StackPanel { Children = { grid, notesPanel } }, Padding = new Thickness(14, 12), CornerRadius = new CornerRadius(6),
            BorderBrush = ShellStyles.Outline, BorderThickness = new Thickness(1), Background = ShellStyles.Surface };
    }

    /// <summary>Install or update from the online list: download and check (cancellable card), then the same path as a zip from disk.</summary>
    internal async Task StoreInstallAsync(StoreItem item)
    {
        if (working || host.SafeMode || restarting || closed || CardOpen) return;
        working = true;
        // The confirmation card shows what the update brings: read it while the package downloads.
        if (InstalledVersion(item.Id) is { } before && PluginStore.Decide(item, before) == StoreAction.Update) _ = store.ReleaseNotesAsync(item, before);
        using var cancel = new CancellationTokenSource();
        downloadCancel = cancel;
        var (card, line, bar) = DownloadCard(item, cancel);
        ShowCard(card, dim: true);
        var progress = new Progress<(long Done, long Total)>(p =>
        {
            line.Text = p.Total > 0 ? F("{0} of {1}", Size(p.Done), Size(p.Total)) : Size(p.Done);
            if (p.Total > 0) { bar.IsIndeterminate = false; bar.Maximum = p.Total; bar.Value = p.Done; }
        });
        StoreDownload download;
        try { download = await Task.Run(() => store.DownloadAsync(item, progress, cancel.Token)); }
        catch (Exception ex) { download = new(StoreProblem.Disk, null, null, ex.Message); }
        finally { working = false; downloadCancel = null; HideCard(); }
        try
        {
            if (closed) return;
            // The buttons were drawn while busy (a list refresh may have landed meanwhile).
            RefreshList(); RefreshDetail();
            if (download.Problem == StoreProblem.Cancelled || cancel.IsCancellationRequested) return;
            if (download.Zip is null) { ShowDownloadFailure(item, download.Problem); return; }
            await InstallFromAsync(download.Zip, item);
        }
        finally { if (download.Folder is { } folder) await Task.Run(() => PluginArchive.TryDelete(folder)); }
    }

    private static string Size(long bytes) => bytes >= 1024 * 1024
        ? (bytes / (1024.0 * 1024)).ToString("0.0", CultureInfo.CurrentCulture) + " MB"
        : Math.Max(1, (bytes + 1023) / 1024).ToString(CultureInfo.CurrentCulture) + " KB";

    private (Border Card, TextBlock Line, ProgressBar Bar) DownloadCard(StoreItem item, CancellationTokenSource cancel)
    {
        var line = new TextBlock { Name = "StoreDownloadLine", Text = Size(Math.Max(0, item.Zip.Size)), Foreground = ShellStyles.MutedInk, FontSize = 12 };
        var bar = new ProgressBar { IsIndeterminate = true, Height = 4, MinHeight = 4 };
        var stop = new Button { Name = "StoreDownloadCancel", Content = T("Cancel"), IsCancel = true };
        stop.Click += (_, _) => { stop.IsEnabled = false; cancel.Cancel(); };
        var card = Card(T("Downloading plugin"), new StackPanel { Spacing = 10, Children =
        {
            new TextBlock { Text = item.Name + " " + item.Version, FontWeight = FontWeight.SemiBold, Foreground = ShellStyles.Ink },
            new TextBlock { Text = F("From {0}", item.Origin), Foreground = ShellStyles.MutedInk, FontSize = 12, TextWrapping = TextWrapping.Wrap },
            bar, line,
        } }, stop);
        card.Name = "StoreDownloadCard";
        return (card, line, bar);
    }

    private void ShowDownloadFailure(StoreItem item, StoreProblem problem)
    {
        var close = new Button { Content = T("Close"), IsDefault = true, Name = "PluginCardClose" };
        close.Click += (_, _) => HideCard();
        var page = new Button { Content = T("Open the release page"), Name = "StoreOpenRelease" };
        page.Click += (_, _) => OpenPage(item.ReleaseUrl);
        var card = Card(T("The plugin could not be downloaded."), new StackPanel { Spacing = 8, Children =
        {
            new TextBlock { Name = "StoreDownloadFailure", Text = ProblemText(problem, 0, null), TextWrapping = TextWrapping.Wrap, Foreground = ShellStyles.DialogText },
            new TextBlock { Text = T("You can download the zip from the release page and install it with \"Install plugin from disk…\"."), TextWrapping = TextWrapping.Wrap,
                Foreground = ShellStyles.MutedInk, FontSize = 12 },
        } }, page, close);
        ShowCard(card, dim: true);
    }

    // ---- release notes (D-PLG-007 10) ----

    private static string Language => LocalText.Current.Language;

    private static string NotesToggleText(bool open) => (open ? "▾ " : "▸ ") + T("What's new");

    /// <summary>The "What's new" link and the panel it opens with the notes of the releases newer than <paramref name="installed"/> up to
    /// <paramref name="item"/>'s. The notes are read only when the panel opens; the panel is filled in place when they arrive.</summary>
    private (Button Toggle, ContentControl Panel) WhatsNew(StoreItem item, string? installed, string key)
    {
        var open = notesOpen.Contains(key);
        var panel = new ContentControl { Name = "NotesPanel:" + key, IsVisible = open };
        var toggle = Link(NotesToggleText(open), "NotesToggle:" + key, () => { });
        toggle.Click += (_, _) =>
        {
            if (!notesOpen.Remove(key)) notesOpen.Add(key);
            var nowOpen = notesOpen.Contains(key);
            toggle.Content = NotesToggleText(nowOpen);
            panel.IsVisible = nowOpen;
            if (nowOpen) FillNotes(panel, item, installed, key);
        };
        if (open) FillNotes(panel, item, installed, key);
        return (toggle, panel);
    }

    private void FillNotes(ContentControl panel, StoreItem item, string? installed, string key)
    {
        var task = store.ReleaseNotesAsync(item, installed);
        if (!task.IsCompleted)
        {
            panel.Content = ReleaseNotesView.Muted(T("Reading what's new from GitHub…"));
            _ = task.ContinueWith(_ => Dispatcher.UIThread.Post(() => { if (!closed && panel.IsVisible) FillNotes(panel, item, installed, key); }), TaskScheduler.Default);
            return;
        }
        var result = task.Result;
        var stack = new StackPanel { Spacing = 6 };
        if (result.Notes.Count > 0)
            stack.Children.Add(ReleaseNotesView.Build(result.Notes, Language, notesMore.Contains(key), () =>
            {
                if (!notesMore.Remove(key)) notesMore.Add(key);
                FillNotes(panel, item, installed, key);
            }, "Notes:" + key));
        if (result.Problem != StoreProblem.None)
        {
            var why = ProblemText(result.Problem, result.Status, result.RetryAfter);
            stack.Children.Add(ReleaseNotesView.Muted(result.OnlyLatest ? F("Only the notes of version {0} could be read. {1}", item.Version, why)
                : F("What's new could not be read. {0} You can still update.", why)));
            stack.Children.Add(Link(T("Open the release page"), "NotesRelease:" + key, () => OpenPage(item.ReleaseUrl)));
        }
        else if (result.Notes.Count == 0) stack.Children.Add(ReleaseNotesView.Muted(T("No release notes were found for this update.")));
        panel.Content = stack;
    }

    /// <summary>The confirmation card's short summary: the version range and the first lines of the notes (newest release first).</summary>
    private Control CardNotes(StoreItem from, string shownFrom, string shownTo)
    {
        var line = new TextBlock { Name = "PluginCardNotes", TextWrapping = TextWrapping.Wrap, Foreground = ShellStyles.DialogText, MaxHeight = 120 };
        void Fill(ReleaseNotesResult result)
        {
            var blocks = result.Notes.SelectMany(n => ReleaseNotesText.Parse(ReleaseNotesText.Section(n.Body, Language))).ToList();
            line.Foreground = blocks.Count > 0 ? ShellStyles.DialogText : ShellStyles.MutedInk;
            line.Text = blocks.Count > 0 ? ReleaseNotesText.Summary(blocks, 4)
                : result.Problem != StoreProblem.None ? T("What's new could not be read.") : T("No release notes were found for this update.");
        }
        var task = store.ReleaseNotesAsync(from, InstalledVersion(from.Id));
        if (task.IsCompleted) Fill(task.Result);
        else
        {
            line.Text = T("Reading what's new from GitHub…");
            line.Foreground = ShellStyles.MutedInk;
            _ = task.ContinueWith(t => Dispatcher.UIThread.Post(() => { if (!closed) Fill(t.Result); }), TaskScheduler.Default);
        }
        return new StackPanel { Spacing = 4, Children =
        {
            new TextBlock { Name = "PluginCardNotesTitle", Text = F("What's new ({0} → {1})", shownFrom, shownTo), FontWeight = FontWeight.SemiBold, Foreground = ShellStyles.Ink },
            line,
        } };
    }

    // ---- cards ----

    private static Border Card(string title, Control body, params Button[] buttons)
    {
        var row = ShellStyles.DialogButtonRow(8);
        foreach (var b in buttons) row.Children.Add(b);
        return new Border
        {
            Name = "PluginCard", Width = 480, Background = ShellStyles.Surface, CornerRadius = new CornerRadius(8), BorderBrush = ShellStyles.Outline, BorderThickness = new Thickness(1),
            BoxShadow = BoxShadows.Parse("0 6 24 0 #33000000"), Padding = new Thickness(20, 16), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Child = new StackPanel { Spacing = 14, Children =
            {
                new TextBlock { Name = "PluginCardTitle", Text = title, FontSize = 16, FontWeight = FontWeight.SemiBold, Foreground = ShellStyles.Ink },
                body, row,
            } },
        };
    }

    private static Border Busy(string text) => new()
    {
        Name = "PluginBusy", Background = ShellStyles.Surface, CornerRadius = new CornerRadius(8), BorderBrush = ShellStyles.Outline, BorderThickness = new Thickness(1),
        BoxShadow = BoxShadows.Parse("0 6 24 0 #33000000"), Padding = new Thickness(24, 18), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        Child = new StackPanel { Spacing = 10, Width = 260, Children =
        {
            new TextBlock { Text = text, HorizontalAlignment = HorizontalAlignment.Center, Foreground = ShellStyles.Ink },
            new ProgressBar { IsIndeterminate = true, Height = 4, MinHeight = 4 },
        } },
    };

    private static Control DropCover() => new Border
    {
        Name = "PluginDropCover", Margin = new Thickness(16, 54, 16, 16), CornerRadius = new CornerRadius(10), BorderBrush = ShellStyles.Accent, BorderThickness = new Thickness(2),
        Background = new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xF0, 0xE5)),
        Child = new TextBlock { Text = LocalText.Get("Release to install"), FontSize = 18, FontWeight = FontWeight.SemiBold, Foreground = ShellStyles.AccentText, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
    };

    private void ShowCard(Control card, bool dim)
    {
        overlay.Children.Clear();
        overlay.Children.Add(card);
        overlay.Background = dim ? new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF)) : Brushes.Transparent;
        overlay.IsVisible = true;
    }

    private void HideCard() { overlay.Children.Clear(); overlay.IsVisible = false; }

    private void HideDropCover() { if (ShownCard?.Name == "PluginDropCover") HideCard(); }

    internal bool AcceptsDrop => !working && !restarting && !host.SafeMode && (ShownCard is null || ShownCard.Name == "PluginDropCover");

    internal Task DropAsync(string zip) => AcceptsDrop ? InstallFromAsync(zip) : Task.CompletedTask;

    internal Control? ShownCard => overlay.IsVisible ? overlay.Children.FirstOrDefault() : null;

    private static void OpenFolder(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(folder) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        { Vela.Application.Diagnostics.AppLog.Warning("plugins", "open folder failed: " + ex.Message); }
    }
}
