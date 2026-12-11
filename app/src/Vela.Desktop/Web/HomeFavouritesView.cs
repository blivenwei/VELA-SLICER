using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Vela.Desktop.PluginUi;
using Vela.Desktop.PluginUi.Controls;
using Vela.Localization;

namespace Vela.Desktop.Web;

/// <summary>
/// The favourites page of Home (D-HOME-003 4.4): the saved models of every source as cards (cached cover, title, creator, counts when
/// saved, source), newest first, filtered by source; only the rows in view are drawn. A card opens the model window through its source
/// (the source page's on_favourite, live data); its bookmark takes it out. The filter and the scroll stay while Home is left; after
/// "Download and Open" the model window opens again on its profile when the page is shown again.
/// </summary>
internal sealed class HomeFavouritesView : Grid
{
    internal const double CardWidth = 230;
    private readonly HomeFavourites store;
    private readonly Func<string, string, PluginLayoutView?> sourceOf;
    private readonly Action<string> notify;
    private readonly TextBlock count = new() { Name = "HomeFavouritesCount", Foreground = ShellStyles.MutedInk, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
    private readonly ComboBox filter = new() { Name = "HomeFavouritesFilter", MinWidth = 160, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock empty = new()
    {
        Name = "HomeFavouritesEmpty", Foreground = ShellStyles.MutedInk, TextWrapping = TextWrapping.Wrap, MaxWidth = 520, Margin = new Thickness(16, 24),
        HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center,
        Text = LocalText.Get("No saved models yet. Click the bookmark on a model card or in a model window to save it."),
    };
    private readonly VirtualWrapPanel panel;
    private readonly ScrollViewer scroller;
    private List<HomeFavourite> shown = [];
    private string[] sources = [];
    private string chosenSource = "";
    private bool applyingFilter, visible;
    private (HomeFavourite Favourite, string Profile)? reopen;

    internal HomeFavouritesView(HomeFavourites store, Func<string, string, PluginLayoutView?> sourceOf, Action<string> notify)
    {
        this.store = store; this.sourceOf = sourceOf; this.notify = notify;
        Name = "HomeFavouritesView";
        Background = ShellStyles.Surface;
        Avalonia.Controls.Documents.TextElement.SetFontSize(this, ShellStyles.PluginFontSize);
        RowDefinitions = new RowDefinitions("52,*");
        var title = new TextBlock { Text = LocalText.Get("Favourites"), FontWeight = FontWeight.SemiBold, FontSize = 16, Foreground = ShellStyles.Ink, VerticalAlignment = VerticalAlignment.Center };
        var header = new DockPanel { Margin = new Thickness(16, 8), LastChildFill = false };
        DockPanel.SetDock(filter, Dock.Right);
        header.Children.Add(filter);
        header.Children.Add(title);
        header.Children.Add(count);
        Children.Add(header);
        panel = new VirtualWrapPanel(Card) { Margin = new Thickness(16, 8) };
        scroller = new ScrollViewer { Name = "HomeFavouritesScroll", Content = new StackPanel { Children = { panel, empty } },
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        SetRow(scroller, 1);
        Children.Add(scroller);
        filter.SelectionChanged += (_, _) =>
        {
            if (applyingFilter || filter.SelectedIndex < 0) return;
            chosenSource = filter.SelectedIndex == 0 ? "" : sources[filter.SelectedIndex - 1];
            Refresh();
        };
        AttachedToVisualTree += (_, _) => { store.Changed -= Refresh; store.Changed += Refresh; Refresh(); };
        DetachedFromVisualTree += (_, _) => store.Changed -= Refresh;
        Refresh();
    }

    internal IReadOnlyList<HomeFavourite> Shown => shown;
    internal VirtualWrapPanel Panel => panel;
    internal ScrollViewer Scroller => scroller;
    internal ComboBox Filter => filter;
    internal string ChosenSource => chosenSource;
    internal (HomeFavourite Favourite, string Profile)? Reopen => reopen;

    /// <summary>Shown or hidden with Home and the sidebar: shown again after "Download and Open", the model window opens again.</summary>
    internal void SetShown(bool value)
    {
        if (visible == value) return;
        visible = value;
        if (value && reopen is { } again) Open(again.Favourite, null, again.Profile);
    }

    internal void ChooseSource(string source)
    {
        chosenSource = source;
        Refresh();
    }

    private void Refresh()
    {
        sources = store.Items.Select(f => f.SourceName).Where(s => s.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        if (chosenSource.Length > 0 && !sources.Contains(chosenSource, StringComparer.Ordinal)) chosenSource = "";
        applyingFilter = true;
        filter.ItemsSource = new[] { LocalText.Get("All sources") }.Concat(sources).ToArray();
        filter.SelectedIndex = chosenSource.Length == 0 ? 0 : Array.IndexOf(sources, chosenSource) + 1;
        applyingFilter = false;
        filter.IsVisible = sources.Length > 1;
        shown = store.Items.Where(f => chosenSource.Length == 0 || f.SourceName == chosenSource).ToList();
        count.Text = string.Format(System.Globalization.CultureInfo.CurrentCulture, LocalText.Get("{0} models"), shown.Count);
        empty.IsVisible = store.Count == 0;
        var offset = scroller.Offset;
        panel.Reset(shown.Count);
        scroller.Offset = offset;
    }

    /// <summary>Opens a saved model through its source (live data); a source that is off or removed says so.</summary>
    internal bool Open(HomeFavourite favourite, Control? from, string profile = "")
    {
        if (sourceOf(favourite.Plugin, favourite.Component) is not { } source || source.FavouriteHandler is not { } handler)
        {
            notify(LocalText.Get("The source of this model is not available now (its plugin is off or removed)."));
            reopen = null;
            return false;
        }
        var item = favourite.Item();
        if (profile.Length > 0) item["profile"] = profile;
        return source.Session.Raise(handler, "drop", item: item, from: from, dialogClosed: result => Closed(favourite, result));
    }

    /// <summary>The model window closed: after "Download and Open" it is remembered (with its profile) to open again when the page shows
    /// again, as a source page keeps its model window; closed by hand it is forgotten.</summary>
    private void Closed(HomeFavourite favourite, string? result)
    {
        JsonObject? read = null;
        try { read = result is null ? null : JsonNode.Parse(result) as JsonObject; }
        catch (System.Text.Json.JsonException) { }
        reopen = read?["$download"] is JsonObject && read["profile"] is JsonValue p && p.TryGetValue<string>(out var profile) && profile.Length > 0
            ? (favourite, profile) : null;
    }

    private Control Card(int index)
    {
        var favourite = shown[index];
        var cover = new Image { Width = CardWidth - 2, Height = 171, Stretch = Stretch.UniformToFill };
        _ = LoadCover(cover, favourite);
        var remove = new Button
        {
            Name = "HomeFavouriteRemove", Width = 32, Height = 32, Padding = new Thickness(0), CornerRadius = new CornerRadius(16), Cursor = new Cursor(StandardCursorType.Hand),
            Background = ShellStyles.Surface, BorderBrush = ShellStyles.Outline, BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 8, 8, 0),
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
            Content = new Avalonia.Controls.Shapes.Path { Data = Geometry.Parse(FavouriteButton.BookmarkPath), Fill = ShellStyles.Accent, Stroke = ShellStyles.Accent,
                StrokeThickness = 1.4, Height = 16, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };
        ToolTip.SetTip(remove, LocalText.Get("Remove from favourites"));
        Avalonia.Automation.AutomationProperties.SetName(remove, LocalText.Get("Remove from favourites"));
        remove.Click += (_, e) => { e.Handled = true; store.Remove(favourite.Plugin, favourite.Component, favourite.Id); };
        var top = new Grid { Children = { new Border { Child = cover, CornerRadius = new CornerRadius(8, 8, 0, 0), ClipToBounds = true, Background = ShellStyles.Canvas }, remove } };
        var counts = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, Children =
        {
            ShellStyles.Icon("card_downloads", 14), Small(Count(favourite.Downloads)),
            new Border { Width = 4 }, ShellStyles.Icon("card_likes", 14), Small(Count(favourite.Likes)),
        } };
        var creatorRow = new DockPanel { Children = { counts, new TextBlock { Text = favourite.Creator, Foreground = ShellStyles.MutedInk, TextTrimming = TextTrimming.CharacterEllipsis } } };
        DockPanel.SetDock(counts, Dock.Right);
        var text = new StackPanel { Margin = new Thickness(10, 8), Spacing = 4, Children =
        {
            new TextBlock { Text = favourite.Title, FontWeight = FontWeight.SemiBold, Foreground = ShellStyles.Ink, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 },
            creatorRow,
            Small(favourite.SourceName),
        } };
        var card = new Border
        {
            Name = "HomeFavouriteCard", Width = CardWidth, Background = ShellStyles.Surface, BorderBrush = ShellStyles.Outline, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Cursor = new Cursor(StandardCursorType.Hand), Child = new StackPanel { Children = { top, text } },
        };
        Avalonia.Automation.AutomationProperties.SetName(card, favourite.Title);
        card.PointerReleased += (_, e) => { if (e.InitialPressMouseButton == MouseButton.Left) Open(favourite, card); };
        return new Border { Child = card, Margin = new Thickness(0, 0, 16, 16), Tag = favourite };
    }

    private static TextBlock Small(string text) => new() { Text = text, FontSize = 12, Foreground = ShellStyles.MutedInk, VerticalAlignment = VerticalAlignment.Center };

    private static string Count(long value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The cached cover (works offline); without one the cover online through its source.</summary>
    private async Task LoadCover(Image image, HomeFavourite favourite)
    {
        Bitmap? bitmap = null;
        if (store.ThumbPath(favourite) is { } path)
        {
            try { bitmap = await Task.Run(() => { using var stream = File.OpenRead(path); return new Bitmap(stream); }); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NullReferenceException) { bitmap = null; }
        }
        if (bitmap is null && favourite.Cover.Length > 0 && sourceOf(favourite.Plugin, favourite.Component) is { } source)
            bitmap = await source.Page.ImageAsync(favourite.Cover, (int)CardWidth * 2);
        if (bitmap is not null) image.Source = bitmap;
    }
}
