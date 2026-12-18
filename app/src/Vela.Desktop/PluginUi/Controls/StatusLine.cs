using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Application.OnlineModels;
using Vela.Desktop.Web;

namespace Vela.Desktop.PluginUi.Controls;

/// <summary>
/// The state of a list, loading / empty / end / error / none, each with the text its attribute gives. An error shows at most the
/// failure's code (an HTTP status, "timeout" or "network", never the server's text) and a Retry button that rests for its cooldown
/// with a countdown; the button stays while that try loads and goes once the state is no longer an error. A failing handler of
/// the page shows its code here too; Retry is offered for it only when the failed handler is the retry handler itself. Hiding the
/// page ends the countdown.
/// </summary>
internal sealed class StatusLine : StackPanel
{
    /// <summary>Seconds Retry stays greyed after a failed try when the layout gives no "cooldown".</summary>
    internal const int DefaultCooldownSeconds = 5;
    /// <summary>Test seam: the one-second steps of the countdown.</summary>
    internal static Func<TimeSpan, CancellationToken, Task> Tick { get; set; } = Task.Delay;
    private readonly UiBuilder builder;
    private readonly UiNode node;
    private readonly UiScope? scope;
    private readonly TextBlock text = new() { Name = "PluginStatusText", Foreground = ShellStyles.MutedInk, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button retry;
    private readonly int cooldownSeconds;
    private CancellationTokenSource? cooldown;
    private string state = "none", error = "", custom = "";
    private string? handlerFailure, failedHandler;
    private bool manual;

    internal StatusLine(UiBuilder builder, UiNode node, UiScope? scope)
    {
        this.builder = builder; this.node = node; this.scope = scope;
        Name = "PluginStatus";
        Spacing = 12;
        VerticalAlignment = VerticalAlignment.Center;
        cooldownSeconds = node["cooldown"] is { } c ? Math.Clamp(int.Parse(c, System.Globalization.CultureInfo.InvariantCulture), 0, 120) : DefaultCooldownSeconds;
        retry = new Button { Name = "PluginStatusRetry", IsVisible = false, HorizontalAlignment = HorizontalAlignment.Left };
        retry.Click += (_, _) => RetryOnce();
        Children.Add(text);
        Children.Add(retry);
        ResetRetry();
        builder.Bind(node, "state", scope, v => { state = builder.Text(v) is { Length: > 0 } s ? s : "none"; handlerFailure = failedHandler = null; Show(); });
        builder.Bind(node, "error", scope, v => { error = builder.Text(v); Show(); });
        builder.BindText(node, "text", scope, t => { custom = t; Show(); });
        foreach (var a in new[] { "loading_text", "empty_text", "end_text", "error_text", "error_plain", "retry_text", "countdown_text" })
            builder.BindText(node, a, scope, _ => { Show(); if (cooldown is null) ResetRetry(); });
        builder.Session.Failed += OnFailed;
        builder.Session.Raised += OnRaised;
        builder.Session.Hidden += StopCooldown;
        DetachedFromVisualTree += (_, _) => { builder.Session.Failed -= OnFailed; builder.Session.Raised -= OnRaised; builder.Session.Hidden -= StopCooldown; StopCooldown(); };
        Show();
    }

    internal string Shown => text.Text ?? "";
    internal Button RetryButton => retry;

    private string Attribute(string name) => node[name] is { } raw ? builder.Text(UiBinding.Of(raw).Evaluate(builder.Session.State, scope, builder.T)) : "";

    private void OnFailed(string handler, string detail) { handlerFailure = detail; failedHandler = handler; Show(); }

    private void OnRaised(string handler) { if (handlerFailure is null) return; handlerFailure = failedHandler = null; Show(); }

    private bool RetryFits => node["retry"] is { } r && (state == "error" || state == "loading" && manual || handlerFailure is not null && failedHandler == r);

    private string ErrorText(string detail)
    {
        var reason = OnlineModelHelpers.ReasonOf(detail);
        if (reason is null) return Attribute("error_plain") is { Length: > 0 } plain ? plain : LocalText.Get("Loading failed.");
        var shown = reason switch { OnlineModelHelpers.TimeoutReason => LocalText.Get("timed out"), OnlineModelHelpers.NetworkReason => LocalText.Get("network"), _ => reason };
        var format = Attribute("error_text") is { Length: > 0 } f ? f : LocalText.Get("Loading failed ({0}).");
        return format.Replace("{0}", shown, StringComparison.Ordinal).Replace("%1%", shown, StringComparison.Ordinal);
    }

    private void Show()
    {
        var failed = handlerFailure is not null || state == "error";
        text.Text = custom.Length > 0 ? custom : failed ? ErrorText(handlerFailure ?? error) : state switch
        {
            "loading" => Attribute("loading_text"),
            "empty" => Attribute("empty_text"),
            "end" => Attribute("end_text"),
            _ => "",
        };
        text.IsVisible = text.Text.Length > 0;
        var hasRetry = node["retry"] is not null;
        if (failed) retry.IsVisible = RetryFits;
        else if (state == "loading") retry.IsVisible = hasRetry && manual;
        else { retry.IsVisible = false; manual = false; StopCooldown(); }
    }

    private void RetryOnce()
    {
        if (cooldown is not null || !RetryFits) return;
        manual = true;
        handlerFailure = failedHandler = null;
        _ = CooldownAsync();
        builder.Fire(node, "retry");
    }

    private async Task CooldownAsync()
    {
        var cts = cooldown = new CancellationTokenSource();
        retry.IsEnabled = false;
        try
        {
            for (var remaining = cooldownSeconds; remaining > 0; remaining--)
            {
                var format = Attribute("countdown_text") is { Length: > 0 } f ? f : LocalText.Get("Retry ({0})");
                retry.Content = format.Replace("{0}", remaining.ToString(System.Globalization.CultureInfo.CurrentCulture), StringComparison.Ordinal);
                await Tick(TimeSpan.FromSeconds(1), cts.Token);
                if (cts.IsCancellationRequested) return;
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (cooldown == cts) { cooldown = null; ResetRetry(); }
            cts.Dispose();
        }
    }

    private void StopCooldown()
    {
        cooldown?.Cancel();
        cooldown = null;
        ResetRetry();
    }

    private void ResetRetry()
    {
        retry.IsEnabled = true;
        retry.Content = Attribute("retry_text") is { Length: > 0 } r ? r : LocalText.Get("Retry");
    }
}

/// <summary>A vertical list of items drawn with their template; a click chooses an item (written back, and on_select with its id).</summary>
internal sealed class ItemList : StackPanel
{
    private readonly UiBuilder builder;
    private readonly UiNode node;
    private readonly UiNode? template;
    private readonly string? valueKey;
    private readonly string idField;
    private readonly List<UiScope> scopes = [];
    private string? value;

    internal ItemList(UiBuilder builder, UiNode node, UiScope? scope)
    {
        this.builder = builder; this.node = node;
        Name = "PluginList";
        Spacing = node["spacing"] is { } s ? UiBuilder.Number(s) : 6;
        template = builder.TemplateOf(node);
        valueKey = UiBuilder.Writable(node, "value");
        idField = node["key"] ?? "id";
        builder.BindList(node, "items", scope, list =>
        {
            foreach (var old in scopes) old.Dispose();
            scopes.Clear();
            Children.Clear();
            foreach (var p in list) Children.Add(Row(p));
            Mark();
        }, added => { foreach (var p in added) Children.Add(Row(p)); Mark(); });
        scope?.OnDispose(() => { foreach (var old in scopes) old.Dispose(); scopes.Clear(); });
        builder.Bind(node, "value", scope, v => { value = builder.Text(v); Mark(); });
    }

    private void Mark()
    {
        foreach (var row in Children.OfType<Button>())
        {
            var on = (string?)row.Tag == value;
            row.Background = on ? ShellStyles.AccentSoft : Brushes.Transparent;
            row.BorderBrush = on ? ShellStyles.Accent : ShellStyles.Outline;
        }
    }

    private Control Row(JsonNode? item)
    {
        var id = builder.Text(item?[idField]);
        var itemScope = new UiScope(item);
        scopes.Add(itemScope);
        var content = template is not null ? builder.Build(template, itemScope) : new TextBlock { Text = builder.Text(item?["title"] ?? item) };
        var row = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = node["item_padding"] is { } p ? UiBuilder.Thick(p) : new Thickness(10, 8), Background = Brushes.Transparent, BorderBrush = ShellStyles.Outline,
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(node["item_radius"] is { } r ? UiBuilder.Number(r) : 6), Tag = id, Content = content,
            Name = "PluginListItem:" + id,
        };
        row.Click += (_, _) =>
        {
            value = id;
            if (valueKey is not null) builder.Session.WriteLocal(valueKey, JsonValue.Create(id));
            Mark();
            builder.Fire(node, "on_select", JsonValue.Create(id), true, item);
        };
        return row;
    }
}

/// <summary>Plain text plus simple Markdown: "# " headings, "- " / "* " list items and **bold** runs.</summary>
internal static class MarkdownText
{
    internal static Control Create(UiBuilder builder, UiNode node, UiScope? scope)
    {
        var panel = new StackPanel { Spacing = 6, Name = "PluginMarkdown" };
        builder.BindText(node, "text", scope, t => Fill(panel, t));
        return panel;
    }

    internal static void Fill(StackPanel panel, string text)
    {
        panel.Children.Clear();
        var paragraph = new List<string>();
        void Flush()
        {
            if (paragraph.Count == 0) return;
            panel.Children.Add(Block(string.Join("\n", paragraph), 0, FontWeight.Normal));
            paragraph.Clear();
        }
        foreach (var raw in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var line = raw.TrimEnd();
            var heading = line.TakeWhile(c => c == '#').Count();
            if (heading is > 0 and <= 6 && line.Length > heading && line[heading] == ' ') { Flush(); panel.Children.Add(Block(line[(heading + 1)..], heading, FontWeight.SemiBold)); continue; }
            if (line.TrimStart().StartsWith("- ", StringComparison.Ordinal) || line.TrimStart().StartsWith("* ", StringComparison.Ordinal))
            { Flush(); panel.Children.Add(Block("•  " + line.TrimStart()[2..], 0, FontWeight.Normal)); continue; }
            if (line.Length == 0) { Flush(); continue; }
            paragraph.Add(line);
        }
        Flush();
    }

    private static TextBlock Block(string text, int heading, FontWeight weight)
    {
        var block = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = ShellStyles.Ink, FontWeight = weight };
        if (heading is 1 or 2) block.FontSize = heading == 1 ? 20 : 17;
        var parts = text.Split("**");
        if (parts.Length < 3) { block.Text = text; return block; }
        block.Inlines = [];
        for (var i = 0; i < parts.Length; i++)
            block.Inlines.Add(new Avalonia.Controls.Documents.Run(parts[i]) { FontWeight = i % 2 == 1 ? FontWeight.SemiBold : weight });
        return block;
    }
}

/// <summary>
/// The big picture (a click opens the full-size viewer) and thumbnails of the first images below it; the viewer covers the whole
/// dialog with previous / next, close, a thumbnail strip, Esc and the arrow keys. current is the picture shown big. The picture shown
/// big plays when it is animated (the viewer's while it is open); showing another stops it (owner 12-17).
/// </summary>
internal sealed class ImageGallery : DockPanel
{
    private readonly UiBuilder builder;
    private readonly Image picture = new() { Stretch = Stretch.Uniform, Name = "PluginGalleryPicture" };
    private readonly WrapPanel thumbnails = new() { Orientation = Orientation.Horizontal, Name = "PluginGalleryThumbnails" };
    private readonly Grid viewer = new() { IsVisible = false, Background = ShellStyles.Surface, RowDefinitions = new RowDefinitions("*,Auto"), Name = "PluginGalleryViewer" };
    private readonly Image viewerImage = new() { Stretch = Stretch.Uniform };
    private readonly StackPanel viewerStrip = new() { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(16, 8, 16, 16) };
    private readonly List<string> images = [], pictures = [];
    private readonly AnimationSlot playing = new();
    private readonly string? currentKey;
    private string? shownUrl;
    private int viewerIndex;

    internal ImageGallery(UiBuilder builder, UiNode node, UiScope? scope)
    {
        this.builder = builder;
        Name = "PluginGallery";
        currentKey = UiBuilder.Writable(node, "current");
        var most = node["thumbnails"] is { } t ? int.Parse(t, System.Globalization.CultureInfo.InvariantCulture) : 12;
        DockPanel.SetDock(thumbnails, Dock.Bottom);
        Children.Add(thumbnails);
        var frame = new Border { Background = ShellStyles.Canvas, CornerRadius = new CornerRadius(8), ClipToBounds = true, Child = picture, Cursor = new Cursor(StandardCursorType.Hand) };
        frame.PointerReleased += (_, _) => OpenViewer();
        ToolTip.SetTip(frame, LocalText.Get("View full size"));
        builder.BindText(node, "viewer_tip", scope, tip => ToolTip.SetTip(frame, tip.Length > 0 ? tip : LocalText.Get("View full size")));
        Children.Add(frame);
        BuildViewer();
        builder.BindList(node, "images", scope, list =>
        {
            images.Clear(); images.AddRange(list.Select(builder.Text).Where(u => u.Length > 0));
            thumbnails.Children.Clear();
            foreach (var url in images.Take(Math.Max(0, most))) thumbnails.Children.Add(Thumbnail(url));
        }, null);
        builder.BindList(node, "pictures", scope, list => { pictures.Clear(); pictures.AddRange(list.Select(builder.Text).Where(u => u.Length > 0)); }, null);
        builder.Bind(node, "current", scope, v => Show(builder.Text(v)));
        AttachedToVisualTree += (_, _) => Attach();
        DetachedFromVisualTree += (_, _) =>
        {
            playing.Stop();
            viewer.IsVisible = false;
            (viewer.Parent as Panel)?.Children.Remove(viewer);
            keys?.RemoveHandler(KeyDownEvent, OnKey);
            keys = null;
        };
    }

    private TopLevel? keys;

    internal bool ViewerOpen => viewer.IsVisible;
    internal AnimationSlot Playing => playing;
    internal string? Shown => shownUrl;

    private void Attach()
    {
        if (viewer.Parent is null && builder.Host.Overlay is { } overlay) overlay.Children.Add(viewer);
        if (keys is null && TopLevel.GetTopLevel(this) is { } top) { keys = top; top.AddHandler(KeyDownEvent, OnKey, Avalonia.Interactivity.RoutingStrategies.Tunnel); }
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (!viewer.IsVisible) return;
        if (e.Key == Key.Escape) { CloseViewer(); e.Handled = true; }
        else if (e.Key == Key.Left) { Step(-1); e.Handled = true; }
        else if (e.Key == Key.Right) { Step(1); e.Handled = true; }
    }

    private void Show(string url)
    {
        if (url.Length == 0) { if (!viewer.IsVisible) playing.Stop(); return; }
        shownUrl = url;
        builder.LoadImage(picture, url, 1200);
        if (!viewer.IsVisible) builder.Animate(playing, picture);
    }

    internal void CloseViewer()
    {
        viewer.IsVisible = false;
        playing.Stop();
        if (shownUrl is not null) builder.Animate(playing, picture);
    }

    private Control Thumbnail(string url)
    {
        var image = new Image { Width = 72, Height = 54, Stretch = Stretch.UniformToFill };
        builder.LoadImage(image, url, 144);
        var button = new Button { Padding = new Thickness(0), Margin = new Thickness(0, 8, 8, 0), Content = image, Background = ShellStyles.Canvas };
        button.Click += (_, _) =>
        {
            Show(url);
            if (currentKey is not null) builder.Session.WriteLocal(currentKey, JsonValue.Create(url));
        };
        return button;
    }

    private void BuildViewer()
    {
        static Button Glyph(string text, double size) => new()
        {
            Content = new TextBlock { Text = text, FontSize = size, Foreground = ShellStyles.Ink }, Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            Padding = new Thickness(12), VerticalAlignment = VerticalAlignment.Center, Cursor = new Cursor(StandardCursorType.Hand),
        };
        var previous = Glyph("‹", 48); var next = Glyph("›", 48); var close = Glyph("✕", 22);
        previous.HorizontalAlignment = HorizontalAlignment.Left; next.HorizontalAlignment = HorizontalAlignment.Right;
        close.HorizontalAlignment = HorizontalAlignment.Right; close.VerticalAlignment = VerticalAlignment.Top;
        ToolTip.SetTip(close, LocalText.Get("Close"));
        previous.Click += (_, _) => Step(-1);
        next.Click += (_, _) => Step(1);
        close.Click += (_, _) => CloseViewer();
        var stage = new Grid { Margin = new Thickness(8), Children = { new Border { Margin = new Thickness(64, 16), Child = viewerImage }, previous, next, close } };
        viewer.Children.Add(stage);
        var strip = new ScrollViewer { Content = viewerStrip, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        Grid.SetRow(strip, 1);
        viewer.Children.Add(strip);
    }

    internal void OpenViewer()
    {
        var gallery = (pictures.Count > 0 ? pictures : images).ToList();
        if (gallery.Count == 0 && shownUrl is { } only) gallery.Add(only);
        if (gallery.Count == 0 || viewer.Parent is null) return;
        viewerStrip.Children.Clear();
        for (var i = 0; i < gallery.Count; i++)
        {
            var index = i;
            var image = new Image { Width = 120, Height = 90, Stretch = Stretch.UniformToFill };
            builder.LoadImage(image, gallery[i], 240);
            var thumb = new Button { Padding = new Thickness(0), Content = image, BorderThickness = new Thickness(2), BorderBrush = Brushes.Transparent, Background = ShellStyles.Canvas, Tag = gallery[i] };
            thumb.Click += (_, _) => ShowInViewer(index);
            viewerStrip.Children.Add(thumb);
        }
        viewer.IsVisible = true;
        ShowInViewer(Math.Max(0, shownUrl is null ? 0 : gallery.IndexOf(shownUrl)));
        Focus();
    }

    private void Step(int delta) { if (viewerStrip.Children.Count > 0) ShowInViewer((viewerIndex + delta + viewerStrip.Children.Count) % viewerStrip.Children.Count); }

    private void ShowInViewer(int index)
    {
        viewerIndex = index;
        for (var i = 0; i < viewerStrip.Children.Count; i++)
            if (viewerStrip.Children[i] is Button b) { b.BorderBrush = i == index ? ShellStyles.Accent : Brushes.Transparent; b.Opacity = i == index ? 1 : 0.6; }
        if (viewerStrip.Children.Count > index)
        {
            viewerStrip.Children[index].BringIntoView();
            if (viewerStrip.Children[index] is Button { Tag: string url })
            {
                builder.LoadImage(viewerImage, url, 2000);
                builder.Animate(playing, viewerImage);
            }
        }
    }
}
