using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.LogicalTree;
using Avalonia.Styling;
using Vela.Desktop.Web;

namespace Vela.Desktop.PluginUi;

/// <summary>
/// A plugin dialog: a <c>&lt;Dialog&gt;</c> layout in the filament dialogs' frame. It has its own state and session; on_open runs
/// once it is shown; close(result) closes it with that result (closing by hand gives null); every call is cancelled when it closes.
/// </summary>
internal sealed class PluginDialogWindow : Window, IUiControlHost
{
    /// <summary>The size without "width" / "height".</summary>
    internal static readonly Size DefaultSize = new(1100, 700);
    internal static readonly double ShadowMargin = DialogChrome.ShadowMargin;
    private readonly UiPageHost page;
    private readonly Grid overlay = new() { Name = "PluginDialogOverlay" };
    private string? result;

    internal PluginDialogWindow(UiPageHost page, string layout, UiDocument document, string stateJson)
    {
        this.page = page;
        var root = document.Root!;
        Session = new UiSession(page.Host, page.Instance, page.Component, layout, dialog: true, page.WindowFor(this));
        try
        {
            if (JsonNode.Parse(stateJson) is JsonObject initial)
                foreach (var (k, v) in initial.ToArray()) if (!UiState.Reserved.Contains(k)) Session.State.Set(k, v?.DeepClone());
        }
        catch (System.Text.Json.JsonException) { }
        var width = root["width"] is { } w && !w.StartsWith('{') ? UiBuilder.Number(w) : DefaultSize.Width;
        var height = root["height"] is { } h && !h.StartsWith('{') ? UiBuilder.Number(h) : DefaultSize.Height;
        ContentSize = new Size(width, height);
        // Card sizes (min_width / min_height too): the shared frame adds the shadow margin.
        Width = width; Height = height;
        MinWidth = root["min_width"] is { } mw ? UiBuilder.Number(mw) : 0;
        MinHeight = root["min_height"] is { } mh ? UiBuilder.Number(mh) : 0;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontFamily = ShellStyles.SourceFont;
        FontSize = ShellStyles.PluginFontSize;   // as the plugin page (Bambu's 14 px)
        Classes.Add(ShellStyles.PluginLook);
        Background = ShellStyles.Surface;
        Name = "PluginDialog";
        Builder = new UiBuilder(Session, this, document.Templates);
        Title = "";
        var titleBar = DialogChrome.TitleBar(this, () => Close());
        var label = titleBar.GetLogicalDescendants().OfType<TextBlock>().FirstOrDefault();
        Builder.BindText(root, "title", null, t => { Title = t; if (label is not null) label.Text = t; });
        DockPanel.SetDock(titleBar, Dock.Top);
        var body = new Grid { Children = { Builder.Build(root), overlay } };
        AddOverlayScrollBars();
        Content = DialogChrome.Frame(this, new DockPanel { Children = { titleBar, body } }, ShellStyles.Surface);
        KeyDown += (_, e) => { if (!e.Handled && e.Key == Avalonia.Input.Key.Escape) { Close(); e.Handled = true; } };
        Opened += (_, _) => { if (root["on_open"] is { } open) Session.Raise(open, "drop"); };
        Closed += (_, _) => { Session.Close(); _ = page.ReleaseViewsAsync(Session); };
    }

    internal UiSession Session { get; }
    internal UiBuilder Builder { get; }
    internal Size ContentSize { get; }
    internal string? Result => result;

    internal void CloseWith(string resultJson)
    {
        result = resultJson;
        Close(resultJson);
    }

    public Task<Avalonia.Media.Imaging.Bitmap?> ImageAsync(string source, int width) => page.ImageAsync(source, width);
    public Task<byte[]?> AnimationAsync(string source) => page.AnimationAsync(source);
    public Control WebView(UiNode node) => page.WebView(node, Session);
    public Control WebToolbar(string forId) => page.WebToolbar(Session, forId);
    public Panel? Overlay => overlay;

    private void AddOverlayScrollBars()
    {
        var template = new Avalonia.Controls.Templates.FuncControlTemplate<Avalonia.Controls.Primitives.ScrollBar>((bar, _) => new Avalonia.Controls.Primitives.Track
        {
            Name = "PART_Track",
            [!Avalonia.Controls.Primitives.Track.MinimumProperty] = bar[!Avalonia.Controls.Primitives.RangeBase.MinimumProperty],
            [!Avalonia.Controls.Primitives.Track.MaximumProperty] = bar[!Avalonia.Controls.Primitives.RangeBase.MaximumProperty],
            [!!Avalonia.Controls.Primitives.Track.ValueProperty] = bar[!!Avalonia.Controls.Primitives.RangeBase.ValueProperty],
            [!Avalonia.Controls.Primitives.Track.ViewportSizeProperty] = bar[!Avalonia.Controls.Primitives.ScrollBar.ViewportSizeProperty],
            [!Avalonia.Controls.Primitives.Track.OrientationProperty] = bar[!Avalonia.Controls.Primitives.ScrollBar.OrientationProperty],
            IsDirectionReversed = bar.Orientation == Avalonia.Layout.Orientation.Vertical,
            Thumb = new Avalonia.Controls.Primitives.Thumb
            {
                Template = new Avalonia.Controls.Templates.FuncControlTemplate<Avalonia.Controls.Primitives.Thumb>((_, _) =>
                    new Border { Background = ThemePalette.Brush("#B4B9BF"), CornerRadius = new CornerRadius(3), Margin = new Thickness(1) }),
            },
        });
        var theme = new ControlTheme(typeof(Avalonia.Controls.Primitives.ScrollBar))
        {
            Setters = { new Setter(TemplateProperty, template), new Setter(BackgroundProperty, Brushes.Transparent), new Setter(OpacityProperty, 0.0) },
            Children =
            {
                new Style(x => x.Nesting().Class(":vertical")) { Setters = { new Setter(WidthProperty, 8.0) } },
                new Style(x => x.Nesting().Class(":horizontal")) { Setters = { new Setter(HeightProperty, 8.0) } },
            },
        };
        Resources[typeof(Avalonia.Controls.Primitives.ScrollBar)] = theme;
        Styles.Add(new Style(x => x.OfType<ScrollViewer>().Class(":pointerover").Descendant().OfType<Avalonia.Controls.Primitives.ScrollBar>())
        { Setters = { new Setter(OpacityProperty, 1.0) } });
    }
}
