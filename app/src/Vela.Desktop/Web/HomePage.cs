using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Contracts;
using Vela.Localization;

namespace Vela.Desktop.Web;

/// <summary>
/// The Home tab: the left sidebar lists the home sources of the loaded plugins; the source in front fills the rest. Without a
/// loaded source the page says the online sources come from plugins. A slicer link from outside the app goes to the first web
/// source whose rules take it (<see cref="OpenLinkAsync"/>), once the plugins have loaded. Below the sources the sidebar has the local
/// favourites (D-HOME-003), shown once a source is loaded: the saved models of every source on one page. With the window's local
/// services (D-HOME-004) the sidebar also has "Recently opened" on top and "Print history" at the bottom, with or without plugins;
/// without an online source the recent files are shown and the plugin notice moves into the sidebar.
/// </summary>
internal sealed class HomePage : Grid
{
    private readonly Vela.Desktop.Plugins.PluginHost? plugins;
    private readonly Vela.Desktop.Plugins.IPluginHomeServices? pluginServices;
    private readonly string sharedProfile;
    private readonly StackPanel pluginSources = new() { Name = "PluginSources", Spacing = 2, Margin = new Thickness(8, 12) };
    private readonly StackPanel pluginNotices = new() { Name = "PluginNotices", Spacing = 6, Margin = new Thickness(8, 12, 8, 0) };
    private readonly TextBlock noSources = new()
    {
        Name = "HomeNoSources", TextWrapping = TextWrapping.Wrap, MaxWidth = 520, Foreground = ShellStyles.MutedInk,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center, IsVisible = false,
        Text = LocalText.Get("Online sources are provided by plugins; no plugin is loaded now."),
    };
    private readonly Dictionary<string, (Button Button, Control View)> pluginViews = new(StringComparer.Ordinal);
    /// <summary>The key of the favourites page in <see cref="ShowPluginSource"/> (no plugin source has a "$").</summary>
    internal const string FavouritesKey = "$favourites";
    private readonly HomeFavourites? favourites;
    private readonly Button? favouritesButton;
    private readonly TextBlock? favouritesCount;
    private readonly HomeFavouritesView? favouritesView;
    /// <summary>The keys of the recent files and print history pages (D-HOME-004).</summary>
    internal const string RecentKey = "$recent", HistoryKey = "$history";
    private readonly Button? recentButton, historyButton;
    private readonly HomeRecentView? recentView;
    private readonly HomeHistoryView? historyView;
    private readonly TextBlock noSourcesNote = new()
    {
        Name = "HomeNoSourcesNote", TextWrapping = TextWrapping.Wrap, FontSize = ShellStyles.SmallFontSize, Foreground = ShellStyles.MutedInk,
        Margin = new Thickness(12, 4), IsVisible = false, Text = LocalText.Get("Online sources are provided by plugins; no plugin is loaded now."),
    };
    /// <summary>Under <see cref="noSourcesNote"/>: opens the plugin manager on its Online plugins page (the packages carry no plugins, owner 12-14).</summary>
    private readonly Button? getPlugins;
    /// <summary>The recent files went to the front by themselves (no online source): the first source that comes takes it back.</summary>
    private bool recentByDefault;
    private string? shownPlugin;
    private bool shown = true, covered, released;

    public HomePage(string userDataFolder, Vela.Desktop.Plugins.PluginHost? plugins = null, Vela.Desktop.Plugins.IPluginHomeServices? pluginServices = null,
        IHomeLocalServices? local = null)
    {
        this.plugins = plugins;
        this.pluginServices = pluginServices;
        sharedProfile = userDataFolder;
        Name = "HomePage";
        Background = ShellStyles.Surface;
        ColumnDefinitions = new ColumnDefinitions("200,1,*");
        RowDefinitions = new RowDefinitions("44,*");

        var sidebar = new DockPanel();
        DockPanel.SetDock(pluginNotices, Dock.Top); sidebar.Children.Add(pluginNotices);
        if (local is not null)
        {
            recentButton = LocalSource(LocalText.Get("Recently opened"), "HomeRecentButton", RecentKey);
            historyButton = LocalSource(LocalText.Get("Print history"), "HomeHistoryButton", HistoryKey);
            var top = new StackPanel { Name = "HomeLocalTop", Margin = new Thickness(8, 12, 8, 0), Children = { recentButton } };
            var bottom = new StackPanel { Name = "HomeLocalBottom", Margin = new Thickness(8, 0, 8, 12), Children = { historyButton } };
            DockPanel.SetDock(top, Dock.Top); DockPanel.SetDock(bottom, Dock.Bottom); DockPanel.SetDock(noSourcesNote, Dock.Top);
            sidebar.Children.Add(top);
            sidebar.Children.Add(bottom);
            sidebar.Children.Add(noSourcesNote);
            if (plugins is not null)
            {
                getPlugins = new Button { Name = "HomeGetPlugins", Content = LocalText.Get("Browse online plugins"), IsVisible = false,
                    Margin = new Thickness(12, 2, 12, 4), HorizontalAlignment = HorizontalAlignment.Left };
                getPlugins.Click += (_, _) => _ = local.OpenOnlinePluginsAsync();
                DockPanel.SetDock(getPlugins, Dock.Top);
                sidebar.Children.Add(getPlugins);
            }
            recentView = new HomeRecentView(local) { IsVisible = false };
            historyView = new HomeHistoryView(local) { IsVisible = false };
            foreach (var view in new Control[] { recentView, historyView }) { SetColumn(view, 2); SetRowSpan(view, 2); Children.Add(view); }
        }
        sidebar.Children.Add(pluginSources);
        SetRowSpan(sidebar, 2);
        Children.Add(sidebar);
        var divider = new Border { Background = ShellStyles.Outline };
        SetColumn(divider, 1); SetRowSpan(divider, 2);
        Children.Add(divider);
        SetColumn(noSources, 2); SetRowSpan(noSources, 2);
        Children.Add(noSources);
        if (plugins is not null && pluginServices is not null)
        {
            favourites = HomeFavourites.For(plugins.UserData);
            favouritesButton = Source(LocalText.Get("Favourites"), "");
            favouritesButton.Name = "HomeFavouritesButton";
            favouritesCount = ((StackPanel)favouritesButton.Content!).Children.OfType<TextBlock>().Last();
            favouritesButton.Click += (_, _) => ShowPluginSource(FavouritesKey);
            favouritesView = new HomeFavouritesView(favourites, LayoutSource, text => pluginServices.Notify(text)) { IsVisible = false };
            SetColumn(favouritesView, 2); SetRowSpan(favouritesView, 2);
            Children.Add(favouritesView);
            CountFavourites();
            AttachedToVisualTree += (_, _) => { if (released) return; favourites.Changed -= CountFavourites; favourites.Changed += CountFavourites; CountFavourites(); };
            DetachedFromVisualTree += (_, _) => favourites.Changed -= CountFavourites;
            AttachedToVisualTree += (_, _) => { if (released) return; plugins.Changed -= SyncPlugins; plugins.Changed += SyncPlugins; SyncPlugins(); };
            DetachedFromVisualTree += (_, _) => plugins.Changed -= SyncPlugins;
        }
        SyncPlugins();
    }

    internal void ShowPluginSource(string key)
    {
        if (key == FavouritesKey)
        {
            if (favouritesView is null || pluginViews.Count == 0) return;
        }
        else if (key is RecentKey or HistoryKey)
        {
            if (recentView is null) return;
        }
        else if (!pluginViews.TryGetValue(key, out var shownView) || ((Vela.Desktop.Plugins.IPluginSourceView)shownView.View).Retiring) return;
        shownPlugin = key;
        foreach (var (k, (button, view)) in pluginViews)
        {
            button.Background = k == key ? ShellStyles.AccentSoft : Brushes.Transparent;
            view.IsVisible = k == key;
        }
        if (favouritesButton is not null) favouritesButton.Background = key == FavouritesKey ? ShellStyles.AccentSoft : Brushes.Transparent;
        if (favouritesView is not null) favouritesView.IsVisible = key == FavouritesKey;
        if (recentButton is not null) recentButton.Background = key == RecentKey ? ShellStyles.AccentSoft : Brushes.Transparent;
        if (historyButton is not null) historyButton.Background = key == HistoryKey ? ShellStyles.AccentSoft : Brushes.Transparent;
        if (recentView is not null) recentView.IsVisible = key == RecentKey;
        if (historyView is not null) historyView.IsVisible = key == HistoryKey;
        recentByDefault = false;
        SetShown(shown);
    }

    internal HomeRecentView? RecentView => recentView;
    internal HomeHistoryView? HistoryView => historyView;
    internal Button? RecentButton => recentButton;
    internal Button? HistoryButton => historyButton;

    internal HomeFavouritesView? FavouritesView => favouritesView;
    internal Button? FavouritesButton => favouritesButton;

    /// <summary>The layout source of a saved model (by plugin and component), when it is loaded.</summary>
    private Vela.Desktop.PluginUi.PluginLayoutView? LayoutSource(string plugin, string component) =>
        pluginViews.Values.Select(p => p.View).OfType<Vela.Desktop.PluginUi.PluginLayoutView>()
            .FirstOrDefault(v => !v.Retiring && v.Source.Instance.Entry.Id == plugin && v.Source.Spec.Id == component);

    private void CountFavourites()
    {
        if (favouritesCount is null || favourites is null) return;
        favouritesCount.Text = string.Format(System.Globalization.CultureInfo.CurrentCulture, LocalText.Get("Local · {0}"), favourites.Count);
        if (favouritesButton is not null)
            Avalonia.Automation.AutomationProperties.SetName(favouritesButton, LocalText.Get("Favourites") + " " + favouritesCount.Text);
    }

    /// <summary>The page is replaced or its window closes: stops following the plugin host and retires every plugin view
    /// (downloads cancelled and awaited, finished files kept, then the browsers released).</summary>
    internal void ReleasePlugins()
    {
        if (plugins is null) return;
        plugins.Changed -= SyncPlugins;
        if (favourites is not null) favourites.Changed -= CountFavourites;
        released = true;
        foreach (var (_, view) in pluginViews.Values) _ = ((Vela.Desktop.Plugins.IPluginSourceView)view).RetireAsync();
    }

    internal string? ShownPluginSource => shownPlugin;

    internal bool ShowsNoSources => noSources.IsVisible || noSourcesNote.IsVisible;

    internal IReadOnlyDictionary<string, Vela.Desktop.Plugins.WebSourceView> PluginViews =>
        pluginViews.Where(p => p.Value.View is Vela.Desktop.Plugins.WebSourceView).ToDictionary(p => p.Key, p => (Vela.Desktop.Plugins.WebSourceView)p.Value.View);

    internal IReadOnlyDictionary<string, Control> PluginSourceViews => pluginViews.ToDictionary(p => p.Key, p => p.Value.View);

    /// <summary>Follows the plugin host (UI thread): new sources get a button, sources of retired instances leave the sidebar
    /// at once and their views close once their downloads have stopped. With nothing in front the first source is shown.</summary>
    private void SyncPlugins()
    {
        if (plugins is not null && pluginServices is not null && !released)
        {
            var wanted = plugins.HomeSources;
            foreach (var key in pluginViews.Keys.Where(k => wanted.All(w => w.Key != k)).ToArray())
            {
                var (button, view) = pluginViews[key];
                pluginViews.Remove(key);
                pluginSources.Children.Remove(button);
                if (shownPlugin == key) shownPlugin = null;
                _ = ((Vela.Desktop.Plugins.IPluginSourceView)view).RetireAsync().ContinueWith(_ => Children.Remove(view), TaskScheduler.FromCurrentSynchronizationContext());
            }
            foreach (var source in wanted.Where(w => !pluginViews.ContainsKey(w.Key)))
            {
                var button = Source(source.Title, source.Subtitle);
                button.Name = "PluginSource:" + source.Key;
                var key = source.Key;
                button.Click += (_, _) => ShowPluginSource(key);
                Control view = source.Spec.UsesLayoutEngine
                    ? new Vela.Desktop.PluginUi.PluginLayoutView(source, plugins, pluginServices, sharedProfile) { IsVisible = false }
                    : new Vela.Desktop.Plugins.WebSourceView(source, plugins, pluginServices, sharedProfile) { IsVisible = false };
                ((Vela.Desktop.Plugins.IPluginSourceView)view).SetCovered(covered);
                SetColumn(view, 2); SetRowSpan(view, 2);
                Children.Add(view);
                pluginViews[key] = (button, view);
            }
            foreach (var (_, view) in pluginViews.Values) if (view is Vela.Desktop.PluginUi.PluginLayoutView layout) layout.RedrawIfChanged();
            pluginSources.Children.Clear();
            foreach (var source in wanted) if (pluginViews.TryGetValue(source.Key, out var pair)) pluginSources.Children.Add(pair.Button);
            // The favourites below the sources, while there is a source to open them with.
            if (favouritesButton is not null && pluginViews.Count > 0) pluginSources.Children.Add(favouritesButton);
            if (shownPlugin == FavouritesKey && pluginViews.Count == 0)
            {
                shownPlugin = null;
                favouritesView?.SetShown(false);
                if (favouritesView is not null) favouritesView.IsVisible = false;
            }
            foreach (var notice in plugins.TakeNotices()) AddNotice(notice);
            if ((shownPlugin is null || (recentByDefault && shownPlugin == RecentKey)) && wanted.FirstOrDefault(w => pluginViews.ContainsKey(w.Key)) is { } first)
                ShowPluginSource(first.Key);
        }
        // Still starting: blank for that moment rather than a notice that flashes.
        var none = pluginViews.Count == 0 && (plugins is null || pluginServices is null || plugins.Started);
        if (recentView is null) noSources.IsVisible = none;
        else
        {
            // The local pages need no plugin: the notice goes into the sidebar and the recent files fill the page.
            noSources.IsVisible = false;
            noSourcesNote.IsVisible = none;
            if (getPlugins is not null) getPlugins.IsVisible = none;
            if (none && shownPlugin is null)
            {
                ShowPluginSource(RecentKey);
                recentByDefault = true;
            }
        }
    }

    private void AddNotice(string text)
    {
        var close = new Button { Content = "×", Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(4, 0), VerticalAlignment = VerticalAlignment.Top };
        var row = new DockPanel { Children = { close, new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = ShellStyles.SmallFontSize, Foreground = ShellStyles.Ink } } };
        DockPanel.SetDock(close, Dock.Right);
        var bar = new Border { Name = "PluginNotice", Background = Vela.Desktop.Plugins.PluginStyles.WarningBack, BorderBrush = Vela.Desktop.Plugins.PluginStyles.WarningEdge,
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 6), Child = row };
        close.Click += (_, _) => pluginNotices.Children.Remove(bar);
        pluginNotices.Children.Add(bar);
    }

    internal void SetShown(bool value)
    {
        shown = value;
        foreach (var (k, (_, view)) in pluginViews)
            ((Vela.Desktop.Plugins.IPluginSourceView)view).SetShown(value && k == shownPlugin);
        favouritesView?.SetShown(value && shownPlugin == FavouritesKey);
        recentView?.SetShown(value && shownPlugin == RecentKey);
        historyView?.SetShown(value && shownPlugin == HistoryKey);
    }

    internal static (string Url, string Name)? SlicerLink(string? link) =>
        Vela.Application.SlicerLinks.Parse(link) is { } file ? (file.Url, file.Name) : null;

    /// <summary>
    /// A slicer link from the command line or the pipe: waits until the plugins have loaded, shows the first web source (sidebar
    /// order) whose rules take the link and hands it over there (its on_link downloads the file with the page's cookies).
    /// </summary>
    internal async Task<KernelResult> OpenLinkAsync(string link, CancellationToken ct)
    {
        if (SlicerLink(link) is null) return new(ErrorCode.InvalidArgument, "Not a slicer link.");
        if (plugins is null || pluginServices is null) return new(ErrorCode.NativeUnavailable, "No plugin host.");
        try { await plugins.WhenStarted.WaitAsync(ct); }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled); }
        if (released) return new(ErrorCode.Cancelled);
        SyncPlugins();
        Vela.Desktop.Plugins.WebSourceView? target = null;
        foreach (var source in plugins.HomeSources)
            if (pluginViews.TryGetValue(source.Key, out var pair) && pair.View is Vela.Desktop.Plugins.WebSourceView { Retiring: false } web && web.TakesExternalLink(link))
            { target = web; break; }
        if (target is null) return new(ErrorCode.Unsupported, "No plugin source takes slicer links.");
        ShowPluginSource(target.Source.Key);
        return await target.OpenLinkAsync(link, ct);
    }

    internal void SetCovered(bool value)
    {
        if (covered == value) return;
        covered = value;
        foreach (var (_, view) in pluginViews.Values) ((Vela.Desktop.Plugins.IPluginSourceView)view).SetCovered(value);
    }

    internal static string UniquePath(string folder, string fileName)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string(Path.GetFileName(fileName).Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
        if (safe.Length == 0) safe = "model.3mf";
        var stem = Path.GetFileNameWithoutExtension(safe);
        var extension = Path.GetExtension(safe);
        var path = Path.Combine(folder, safe);
        for (var n = 1; File.Exists(path); n++) path = Path.Combine(folder, stem + " (" + n + ")" + extension);
        return path;
    }

    private Button LocalSource(string title, string name, string key)
    {
        var button = new Button
        {
            Name = name, Padding = new Thickness(12, 8), CornerRadius = new CornerRadius(6), Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
            Content = new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, Foreground = ShellStyles.Ink },
        };
        Avalonia.Automation.AutomationProperties.SetName(button, title);
        button.Click += (_, _) => ShowPluginSource(key);
        return button;
    }

    private static Button Source(string title, string subtitle)
    {
        var text = new StackPanel { Spacing = 2, Children =
        {
            new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, Foreground = ShellStyles.Ink },
            new TextBlock { Text = subtitle, FontSize = ShellStyles.SmallFontSize, Foreground = ShellStyles.MutedInk, TextWrapping = TextWrapping.Wrap },
        } };
        var button = new Button { Padding = new Thickness(12, 8), CornerRadius = new CornerRadius(6), Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Content = text };
        Avalonia.Automation.AutomationProperties.SetName(button, title + " " + subtitle);
        return button;
    }
}
