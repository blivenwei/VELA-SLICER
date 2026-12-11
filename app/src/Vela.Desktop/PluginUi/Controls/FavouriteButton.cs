using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Desktop.Web;
using Vela.Localization;

namespace Vela.Desktop.PluginUi.Controls;

/// <summary>
/// <c>&lt;Favourite item="{item}"/&gt;</c> (D-HOME-003 4.2): the bookmark that saves a model of this page's source in the local
/// favourites, or takes it out again. The app handles the click (no plugin code); the source is the page's or dialog's own. A filled
/// bookmark means saved; the same model shows the same state on every card, model window and the favourites page. hover="{cell.lifted}"
/// shows it only while that is true or the model is saved; style="button" adds its text.
/// </summary>
internal sealed class FavouriteButton : Button
{
    /// <summary>A bookmark in a 16 × 16 box.</summary>
    internal const string BookmarkPath = "M4,1.5 H12 V14.5 L8,11.2 L4,14.5 Z";
    private readonly UiBuilder builder;
    private readonly HomeFavourites store;
    private readonly string plugin, component;
    private readonly bool labelled, hoverOnly;
    private readonly Avalonia.Controls.Shapes.Path mark;
    private readonly TextBlock label = new() { VerticalAlignment = VerticalAlignment.Center };
    private JsonObject? item;
    private bool hovering;

    internal FavouriteButton(UiBuilder builder, UiNode node, UiScope? scope)
    {
        this.builder = builder;
        var session = builder.Session;
        store = HomeFavourites.For(session.UserData);
        plugin = session.Instance.Entry.Id;
        component = session.Component.Id;
        labelled = node["style"] == "button";
        hoverOnly = node["hover"] is not null;
        Name = "PluginFavourite";
        Cursor = new Cursor(StandardCursorType.Hand);
        VerticalAlignment = VerticalAlignment.Center;
        mark = new Avalonia.Controls.Shapes.Path { Data = Geometry.Parse(BookmarkPath), StrokeThickness = 1.4, Stretch = Stretch.Uniform, Height = 16,
            // No fixed width: the bookmark is narrower than tall, and a 16-wide box drew it at the box's left edge (off centre in the round button).
            StrokeJoin = PenLineJoin.Round, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        if (labelled)
        {
            Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { mark, label } };
        }
        else
        {
            // Round white button on the cover, as the site's bookmark.
            Content = mark;
            Width = 32; Height = 32; Padding = new Thickness(0);
            HorizontalContentAlignment = HorizontalAlignment.Center; VerticalContentAlignment = VerticalAlignment.Center;
            CornerRadius = new CornerRadius(16);
            Background = ShellStyles.Surface; BorderBrush = ShellStyles.Outline; BorderThickness = new Thickness(1);
        }
        builder.Bind(node, "item", scope, v => { item = v as JsonObject; Show(); });
        if (hoverOnly) builder.Bind(node, "hover", scope, v => { hovering = UiBinding.Truthy(v); Show(); });
        Click += (_, e) => { e.Handled = true; Toggle(); };
        AttachedToVisualTree += (_, _) => { store.Changed -= Show; store.Changed += Show; Show(); };
        DetachedFromVisualTree += (_, _) => store.Changed -= Show;
    }

    internal string ModelId => Text(item, "id");
    internal bool Saved => ModelId.Length > 0 && store.Contains(plugin, component, ModelId);

    private static string Text(JsonObject? o, string key) => o?[key] switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonValue v => v.ToJsonString(),
        _ => "",
    };

    private static long Number(JsonObject? o, string key)
    {
        if (o?[key] is not JsonValue v) return 0;
        if (v.TryGetValue<long>(out var whole)) return whole;
        return v.TryGetValue<double>(out var real) && double.IsFinite(real) ? (long)real : 0;
    }

    private void Show()
    {
        var saved = Saved;
        IsEnabled = ModelId.Length > 0;
        mark.Fill = saved ? ShellStyles.Accent : Brushes.Transparent;
        mark.Stroke = saved ? ShellStyles.Accent : ShellStyles.Ink;
        label.Text = saved ? LocalText.Get("In favourites") : LocalText.Get("Save to favourites");
        var tip = saved ? LocalText.Get("Remove from favourites") : LocalText.Get("Save to favourites");
        ToolTip.SetTip(this, tip);
        Avalonia.Automation.AutomationProperties.SetName(this, tip);
        if (hoverOnly) Opacity = saved || hovering ? 1 : 0;
        if (hoverOnly) IsHitTestVisible = saved || hovering;
    }

    internal void Toggle()
    {
        var id = ModelId;
        if (id.Length == 0) return;
        if (store.Contains(plugin, component, id)) { store.Remove(plugin, component, id); return; }
        var session = builder.Session;
        var source = session.Instance.Strings.Text(session.Component.Subtitle) is { Length: > 0 } subtitle ? subtitle : session.Instance.Strings.Text(session.Component.Title);
        var cover = Text(item, "cover");
        var added = store.Add(new HomeFavourite(plugin, component, source, id, Text(item, "url"), Text(item, "title"), cover, "", Text(item, "creator"),
            Number(item, "downloads"), Number(item, "likes"), DateTimeOffset.UtcNow));
        if (added.ErrorCode == Vela.Contracts.ErrorCode.Busy)
        {
            session.Window.Services.Notify(string.Format(System.Globalization.CultureInfo.CurrentCulture, LocalText.Get("The favourites are full ({0} models). Remove some first."), HomeFavourites.Limit));
            return;
        }
        if (!added.IsSuccess) return;
        var context = PluginSourceContext.For(session.Instance, session.UserData);
        var http = context.Http(context.UserAgent(component));
        _ = store.SaveThumbnailAsync(plugin, component, id, cover, url => http.GetByteArrayAsync(url));
    }
}
