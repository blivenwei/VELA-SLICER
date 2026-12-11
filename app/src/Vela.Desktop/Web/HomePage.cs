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
/// favourites (D-HOME-003), shown once a source is loaded: the saved models of every source on one page.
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
    private string? shownPlugin;
    private bool shown = true, covered, released;

    public HomePage(string userDataFolder, Vela.Desktop.Plugins.PluginHost? plugins = null, Vela.Desktop.Plugins.IPluginHomeServices? pluginServices = null)
    {
        this.plugins = plugins;
        this.pluginServices = pluginServices;
        sharedProfile = userDataFolder;
        Name = "HomePage";
        Background = ShellStyles.Surface;
        ColumnDefinitions = new ColumnDefinitions("200,1,*");
        RowDefinitions = new RowDefinitions("44,*");

        var sidebar = new DockPanel { Children = { pluginSources } };
        DockPanel.SetDock(pluginNotices, Dock.Top); sidebar.Children.Insert(0, pluginNotices);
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
        else if (!pluginViews.TryGetValue(key, out var shownView) || ((Vela.Desktop.Plugins.IPluginSourceView)shownView.View).Retiring) return;
        shownPlugin = key;
        foreach (var (k, (button, view)) in pluginViews)
        {
            button.Background = k == key ? ShellStyles.AccentSoft : Brushes.Transparent;
            view.IsVisible = k == key;
        }
        if (favouritesButton is not null) favouritesButton.Background = key == FavouritesKey ? ShellStyles.AccentSoft : Brushes.Transparent;
        if (favouritesView is not null) favouritesView.IsVisible = key == FavouritesKey;
        SetShown(shown);
    }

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

    internal bool ShowsNoSources => noSources.IsVisible;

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
            if (shownPlugin is null && wanted.FirstOrDefault(w => pluginViews.ContainsKey(w.Key)) is { } first) ShowPluginSource(first.Key);
        }
        // Still starting: blank for that moment rather than a notice that flashes.
        noSources.IsVisible = pluginViews.Count == 0 && (plugins is null || pluginServices is null || plugins.Started);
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
