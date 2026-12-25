using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Vela.Desktop.PluginUi.Controls;
using Vela.Desktop.Web;

namespace Vela.Desktop.PluginUi;

internal interface IUiControlHost
{
    Task<Bitmap?> ImageAsync(string source, int width);
    /// <summary>The file of an animated picture (GIF, animated WebP), null for a still one (owner 12-17).</summary>
    Task<byte[]?> AnimationAsync(string source) => Task.FromResult<byte[]?>(null);
    Control WebView(UiNode node);
    Control WebToolbar(string forId);
    Panel? Overlay { get; }
}

/// <summary>
/// Draws a layout with native controls bound to the session's state: each bound attribute follows only its own state key and is
/// set again only when its value changed; list controls add the appended items only. Events go to <see cref="UiSession.Raise"/>
/// with the control's run rule.
/// </summary>
internal sealed class UiBuilder
{
    private readonly UiSession session;
    private readonly IUiControlHost host;
    private readonly IReadOnlyDictionary<string, UiNode> templates;
    private int useDepth;

    internal UiBuilder(UiSession session, IUiControlHost host, IReadOnlyDictionary<string, UiNode>? templates = null)
    {
        this.session = session; this.host = host; this.templates = templates ?? new Dictionary<string, UiNode>();
    }

    internal UiSession Session => session;
    internal IUiControlHost Host => host;
    internal int Applied { get; private set; }

    internal string T(string text) => session.Translate(text);

    internal UiNode? TemplateOf(UiNode node) =>
        node["template"] is { } name ? templates.GetValueOrDefault(name)?.Children.FirstOrDefault() : node.Children.FirstOrDefault()?.Children.FirstOrDefault();

    // ---- bindings ----

    internal void Bind(UiNode node, string attribute, UiScope? scope, Action<object?> apply)
    {
        if (node[attribute] is not { } raw) return;
        var binding = UiBinding.Of(raw);
        object? last = null;
        var first = true;
        void Update()
        {
            var value = binding.Evaluate(session.State, scope, T);
            if (!first && Same(value, last)) return;
            first = false;
            last = value is JsonNode n ? n.DeepClone() : value;
            Applied++;
            apply(value);
        }
        Update();
        if (binding.StateKey is { } key) Keep(scope, session.Watch(key, (_, _) => Update()));
        if (binding.ReadsCell && scope is not null) scope.CellChanged += Update;
    }

    /// <summary>Follows a list attribute: <paramref name="reset"/> with the whole list, <paramref name="append"/> with new items.</summary>
    internal void BindList(UiNode node, string attribute, UiScope? scope, Action<JsonArray> reset, Action<JsonArray>? append)
    {
        if (node[attribute] is not { } raw) { reset([]); return; }
        var binding = UiBinding.Of(raw);
        JsonArray Read() => binding.Evaluate(session.State, scope, T) is JsonArray a ? a : [];
        reset(Read());
        if (binding.StateKey is not { } key) return;
        Keep(scope, session.Watch(key, (kind, added) =>
        {
            Applied++;
            if (kind == UiChangeKind.Append && added is not null && append is not null && binding.Segments!.Length == 1) append(added);
            else reset(Read());
        }));
    }

    private static void Keep(UiScope? scope, Action stop) => scope?.OnDispose(stop);

    private static bool Same(object? a, object? b) => a is JsonNode x && b is JsonNode y ? JsonNode.DeepEquals(x, y) : Equals(a, b) || a is null && b is null;

    internal string Text(object? value) => UiBinding.Text(value, T);

    /// <summary>A text attribute with its args (%1% / {0}, %2% / {1}, %3% / {2}).</summary>
    internal void BindText(UiNode node, string attribute, UiScope? scope, Action<string> apply)
    {
        if (node[attribute] is null) return;
        var args = new[] { "arg", "arg2", "arg3" }.Select(a => node[a] is { } v ? UiBinding.Of(v) : null).ToArray();
        void Apply(object? value)
        {
            var text = Text(value);
            for (var i = 0; i < args.Length; i++)
            {
                if (args[i] is not { } arg) continue;
                var argText = Text(arg.Evaluate(session.State, scope, T));
                text = text.Replace("%" + (i + 1) + "%", argText, StringComparison.Ordinal).Replace("{" + i + "}", argText, StringComparison.Ordinal);
            }
            apply(text);
        }
        Bind(node, attribute, scope, Apply);
        void Again() => Apply(UiBinding.Of(node[attribute]!).Evaluate(session.State, scope, T));
        foreach (var arg in args.OfType<UiBinding>())
        {
            if (arg.StateKey is { } key) Keep(scope, session.Watch(key, (_, _) => Again()));
            if (arg.ReadsCell && scope is not null) scope.CellChanged += Again;
        }
    }

    internal static string? Writable(UiNode node, string attribute) => node[attribute] is { } raw ? UiBinding.Of(raw).WritableKey : null;

    /// <summary>Raises the event of <paramref name="attribute"/> with the control's run rule; false when it was dropped (no handler,
    /// or run="drop" while a call still runs).</summary>
    internal bool Fire(UiNode node, string attribute, JsonNode? value = null, bool hasValue = false, JsonNode? item = null, Control? from = null)
    {
        if (node[attribute] is not { Length: > 0 } handler) return false;
        return session.Raise(handler, node["run"] ?? UiSchema.DefaultRun(attribute), value, hasValue, item, from);
    }

    internal static double Number(string text) => UiDocument.ParseNumber(text);

    internal static Thickness Thick(string text)
    {
        var parts = text.Split(',').Select(p => Number(p)).ToArray();
        return parts.Length switch { 1 => new Thickness(parts[0]), 2 => new Thickness(parts[0], parts[1]), 4 => new Thickness(parts[0], parts[1], parts[2], parts[3]), _ => default };
    }

    internal static CornerRadius Corners(object? value)
    {
        if (UiBinding.Number(value) is { } one) return new CornerRadius(one);
        var text = value as string ?? (value as JsonValue)?.ToString() ?? "";
        var parts = text.Split(',').Select(p => double.TryParse(p.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0).ToArray();
        return parts.Length == 4 ? new CornerRadius(parts[0], parts[1], parts[2], parts[3]) : parts.Length == 1 ? new CornerRadius(parts[0]) : default;
    }

    internal static IBrush? Brush(string? text) => text switch
    {
        null or "" => null,
        "accent" => ShellStyles.Accent, "muted" => ShellStyles.MutedInk, "canvas" => ShellStyles.Canvas, "outline" => ShellStyles.Outline,
        "ink" => ShellStyles.Ink, "white" or "surface" => ShellStyles.Surface, "transparent" => Brushes.Transparent, "accent_soft" => ShellStyles.AccentSoft,
        "error" => Plugins.PluginStyles.ErrorInk, "warning" => Plugins.PluginStyles.WarningEdge,
        _ when Color.TryParse(Vela.Application.OnlineModels.OnlineColor.ToArgb(text), out var c) => new SolidColorBrush(c),
        _ => null,
    };

    // ---- building ----

    internal Control Build(UiNode node, UiScope? scope = null)
    {
        var control = node.Name switch
        {
            "Page" or "Dialog" or "Popup" or "Template" or "Templates" => Layers(node, scope),
            "Use" => UseOf(node, scope),
            "Stack" => Stack(node, scope),
            "Row" => Row(node, scope),
            "Grid" => Grid(node, scope),
            "Scroll" => new ScrollViewer
            {
                Content = node.Children.Count > 0 ? Build(node.Children[0], scope) : null,
                HorizontalScrollBarVisibility = node["horizontal"] == "true" ? Avalonia.Controls.Primitives.ScrollBarVisibility.Auto : Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            },
            "Border" => BorderOf(node, scope),
            "Spacer" => new Border { Width = node["size"] is { } w ? Number(w) : 8, Height = node["size"] is { } h ? Number(h) : 8 },
            "Divider" => node["orientation"] == "vertical" ? new Border { Width = 1, Background = ShellStyles.Outline } : new Border { Height = 1, Background = ShellStyles.Outline },
            "Text" => TextOf(node, scope),
            "Image" => ImageOf(node, scope),
            "Icon" => IconOf(node, scope),
            "Button" => ButtonOf(node, scope),
            "TextBox" => TextBoxOf(node, scope),
            "Select" => SelectOf(node, scope),
            "Toggle" => ToggleOf(node, scope),
            "Tabs" => TabsOf(node, scope),
            "Badge" => BadgeOf(node, scope),
            "ColorDot" => DotOf(node, scope),
            "Progress" => ProgressOf(node, scope),
            "Repeat" => RepeatOf(node, scope),
            "WebView" => host.WebView(node),
            "WebToolbar" => host.WebToolbar(node["for"] ?? ""),
            "ItemGrid" => new ItemGrid(this, node, scope),
            "List" => new ItemList(this, node, scope),
            "StatusLine" => new StatusLine(this, node, scope),
            "ImageGallery" => new ImageGallery(this, node, scope),
            "Markdown" => MarkdownText.Create(this, node, scope),
            "Favourite" => new FavouriteButton(this, node, scope),
            _ => new TextBlock { Text = "<" + node.Name + ">" },
        };
        ApplyCommon(control, node, scope);
        return control;
    }

    private Control UseOf(UiNode node, UiScope? scope)
    {
        if (node["template"] is not { } name || templates.GetValueOrDefault(name)?.Children.FirstOrDefault() is not { } template || useDepth > 16) return new Border();
        useDepth++;
        try { return Build(template, scope); }
        finally { useDepth--; }
    }

    private void ApplyCommon(Control control, UiNode node, UiScope? scope)
    {
        if (node["id"] is { } id) control.Name = "ui:" + id;
        if (node["margin"] is { } m) control.Margin = Thick(m);
        if (node["min_width"] is { } minW) control.MinWidth = Number(minW);
        if (node["min_height"] is { } minH) control.MinHeight = Number(minH);
        if (node["max_width"] is { } maxW) control.MaxWidth = Number(maxW);
        if (node["col"] is { } col) Avalonia.Controls.Grid.SetColumn(control, int.Parse(col, CultureInfo.InvariantCulture));
        if (node["row"] is { } row) Avalonia.Controls.Grid.SetRow(control, int.Parse(row, CultureInfo.InvariantCulture));
        if (node["span"] is { } span) Avalonia.Controls.Grid.SetColumnSpan(control, Math.Max(1, int.Parse(span, CultureInfo.InvariantCulture)));
        if (node["rowspan"] is { } rowspan) Avalonia.Controls.Grid.SetRowSpan(control, Math.Max(1, int.Parse(rowspan, CultureInfo.InvariantCulture)));
        if (node["dock"] is { } dock) DockPanel.SetDock(control, dock switch { "right" => Dock.Right, "top" => Dock.Top, "bottom" => Dock.Bottom, _ => Dock.Left });
        if (node["align"] is { } align) control.HorizontalAlignment = align switch { "left" => HorizontalAlignment.Left, "center" => HorizontalAlignment.Center, "right" => HorizontalAlignment.Right, _ => HorizontalAlignment.Stretch };
        if (node["valign"] is { } valign) control.VerticalAlignment = valign switch { "top" => VerticalAlignment.Top, "center" => VerticalAlignment.Center, "bottom" => VerticalAlignment.Bottom, _ => VerticalAlignment.Stretch };
        if (node.Name is "Page" or "Dialog" or "Popup" or "Use") return;
        Bind(node, "width", scope, v => control.Width = UiBinding.Number(v) ?? double.NaN);
        Bind(node, "height", scope, v => control.Height = UiBinding.Number(v) ?? double.NaN);
        Bind(node, "visible", scope, v => control.IsVisible = UiBinding.Truthy(v));
        Bind(node, "invisible", scope, v => { var hide = UiBinding.Truthy(v); control.Opacity = hide ? 0 : 1; control.IsHitTestVisible = !hide; });
        Bind(node, "enabled", scope, v => control.IsEnabled = UiBinding.Truthy(v));
        BindText(node, "tooltip", scope, t => ToolTip.SetTip(control, t.Length > 0 ? t : null));
    }

    private Panel Layers(UiNode node, UiScope? scope)
    {
        var grid = new Grid();
        foreach (var child in node.Children) grid.Children.Add(Build(child, scope));
        return grid;
    }

    private StackPanel Stack(UiNode node, UiScope? scope)
    {
        var panel = new StackPanel
        {
            Orientation = node["orientation"] == "horizontal" ? Orientation.Horizontal : Orientation.Vertical,
            Spacing = node["spacing"] is { } s ? Number(s) : 0,
        };
        if (node["padding"] is { } p) panel.Margin = Thick(p);
        foreach (var child in node.Children) panel.Children.Add(Build(child, scope));
        return panel;
    }

    private Control Row(UiNode node, UiScope? scope)
    {
        var panel = new DockPanel { LastChildFill = false };
        var spacing = node["spacing"] is { } s ? Number(s) : 0;
        UiNode? filler = null;
        foreach (var child in node.Children)
        {
            if (child["fill"] == "true" && filler is null) { filler = child; continue; }
            var built = Build(child, scope);
            if (child["dock"] is null) DockPanel.SetDock(built, Dock.Left);
            if (spacing > 0 && child["margin"] is null)
                built.Margin = DockPanel.GetDock(built) == Dock.Right ? new Thickness(spacing, 0, 0, 0) : new Thickness(0, 0, spacing, 0);
            panel.Children.Add(built);
        }
        if (filler is not null) { panel.Children.Add(Build(filler, scope)); panel.LastChildFill = true; }
        if (node["padding"] is { } p) return new Border { Padding = Thick(p), Child = panel };
        return panel;
    }

    private Grid Grid(UiNode node, UiScope? scope)
    {
        var grid = new Grid();
        if (node["columns"] is { } c) grid.ColumnDefinitions = new ColumnDefinitions(c.Replace("auto", "Auto", StringComparison.Ordinal));
        if (node["rows"] is { } r) grid.RowDefinitions = new RowDefinitions(r.Replace("auto", "Auto", StringComparison.Ordinal));
        if (node["spacing"] is { } s) { grid.ColumnSpacing = Number(s); grid.RowSpacing = Number(s); }
        if (node["padding"] is { } p) grid.Margin = Thick(p);
        foreach (var child in node.Children) grid.Children.Add(Build(child, scope));
        return grid;
    }

    private Border BorderOf(UiNode node, UiScope? scope)
    {
        var border = new Border { Child = node.Children.Count > 0 ? Build(node.Children[0], scope) : null };
        if (node["padding"] is { } p) border.Padding = Thick(p);
        if (node["border_width"] is { } bw) border.BorderThickness = new Thickness(Number(bw));
        if (node["shadow"] == "true") border.BoxShadow = BoxShadows.Parse("0 4 14 0 #22000000");
        Bind(node, "radius", scope, v => { border.CornerRadius = Corners(v); border.ClipToBounds = border.CornerRadius != default; });
        Bind(node, "background", scope, v => border.Background = Brush(Text(v)));
        Bind(node, "border", scope, v => { border.BorderBrush = Brush(Text(v)); if (node["border_width"] is null) border.BorderThickness = new Thickness(1); });
        return border;
    }

    private Control TextOf(UiNode node, UiScope? scope)
    {
        TextBlock block = node["selectable"] == "true" ? new SelectableTextBlock() : new TextBlock();
        block.Foreground = ShellStyles.Ink;
        BindText(node, "text", scope, t => block.Text = t);
        var titled = false;
        Bind(node, "style", scope, v =>
        {
            var style = Text(v);
            // Only a title has a size of its own; the others keep the window's. Cleared only when it was set: with the macOS font scale
            // (PlatformUi) a cleared size does not go back to the inherited one.
            if (style == "title") { block.FontSize = 18; titled = true; }
            else if (titled) { block.ClearValue(TextBlock.FontSizeProperty); titled = false; }
            block.FontWeight = style is "title" or "caption" ? FontWeight.SemiBold : FontWeight.Normal;
            block.Foreground = style == "muted" ? ShellStyles.MutedInk : ShellStyles.Ink;
        });
        Bind(node, "wrap", scope, v => block.TextWrapping = UiBinding.Truthy(v) ? TextWrapping.Wrap : TextWrapping.NoWrap);
        Bind(node, "max_lines", scope, v =>
        {
            block.MaxLines = (int)(UiBinding.Number(v) ?? 0);
            block.TextTrimming = block.MaxLines > 0 ? TextTrimming.CharacterEllipsis : TextTrimming.None;
            if (block.MaxLines > 1) block.TextWrapping = TextWrapping.Wrap;
        });
        Bind(node, "color", scope, v => { if (Brush(Text(v)) is { } b) block.Foreground = b; });
        Bind(node, "size", scope, v => { if (UiBinding.Number(v) is { } n and > 0) block.FontSize = n; });
        Bind(node, "weight", scope, v => block.FontWeight = Text(v) switch { "semibold" => FontWeight.SemiBold, "bold" => FontWeight.Bold, _ => FontWeight.Normal });
        Bind(node, "text_align", scope, v => block.TextAlignment = Text(v) switch { "center" => TextAlignment.Center, "right" => TextAlignment.Right, _ => TextAlignment.Left });
        return block;
    }

    /// <summary>The newest request wins (an older picture arriving later does not replace it). An animation playing on the image
    /// stops. The task ends once the picture shows (or failed).</summary>
    internal Task LoadImage(Image image, string source, int width)
    {
        AnimatedPlayer.StopOn(image);
        var mine = new object();
        image.Tag = mine;
        image.Source = null;
        if (source.Length == 0) { loads.Remove(image); return Task.CompletedTask; }
        var done = Load();
        loads.AddOrUpdate(image, new ImageLoad(source, width, done));
        return done;
        async Task Load()
        {
            var bitmap = await host.ImageAsync(source, width);
            if (bitmap is not null && ReferenceEquals(image.Tag, mine)) image.Source = bitmap;
        }
    }

    /// <summary>What an image of a layout was last asked to show (<see cref="LoadImage"/>).</summary>
    internal sealed record ImageLoad(string Source, int Width, Task Done);

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Image, ImageLoad> loads = new();

    /// <summary>The card under the pointer plays its animated cover here: one card at a time in the whole app (owner 12-17).</summary>
    internal static AnimationSlot Hover { get; } = new();

    internal static ImageLoad? LoadOf(Image image) => loads.TryGetValue(image, out var load) ? load : null;

    /// <summary>Plays the image's picture in the slot when it is animated (stopping what the slot played); a still one stays.</summary>
    internal void Animate(AnimationSlot slot, Image image)
    {
        if (!loads.TryGetValue(image, out var load)) { slot.Stop(); return; }
        slot.Play(image, load.Width, load.Done, () => host.AnimationAsync(load.Source), () => loads.TryGetValue(image, out var now) && ReferenceEquals(now, load));
    }

    private Control ImageOf(UiNode node, UiScope? scope)
    {
        var image = new Image { Stretch = Stretch.Uniform };
        var frame = new Border { Child = image, ClipToBounds = true };
        Bind(node, "fit", scope, v => image.Stretch = Text(v) == "cover" ? Stretch.UniformToFill : Stretch.Uniform);
        Bind(node, "radius", scope, v => frame.CornerRadius = Corners(v));
        Bind(node, "circle", scope, v => { if (UiBinding.Truthy(v)) frame.CornerRadius = new CornerRadius(9999); });
        Bind(node, "background", scope, v => frame.Background = Brush(Text(v)));
        if (node["width"] is { } w && !w.StartsWith('{')) image.Width = Number(w);
        if (node["height"] is { } h && !h.StartsWith('{')) image.Height = Number(h);
        var width = node["width"] is { } pw && !pw.StartsWith('{') ? (int)Math.Max(16, Number(pw) * 2) : 600;
        Bind(node, "src", scope, v => LoadImage(image, Text(v), width));
        return frame;
    }

    private Control IconOf(UiNode node, UiScope? scope)
    {
        var size = node["size"] is { } s ? Number(s) : node["path"] is null ? 18 : 14;
        // The icon name comes from the layout; only the fallback is a literal (the avares scan reads the first literal of Icon(...)).
        var iconName = node["name"] ?? "ui_plugins";
        if (node["path"] is not { } data) return ShellStyles.Icon(iconName, size);
        Geometry geometry;
        try { geometry = Geometry.Parse(data); }
        catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException) { return new Border { Width = size, Height = size }; }
        var path = new Avalonia.Controls.Shapes.Path { Data = geometry, Stroke = ShellStyles.Ink, StrokeThickness = 1.3, Width = size, Height = size, Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center };
        Bind(node, "color", scope, v => { if (Brush(Text(v)) is { } b) path.Stroke = b; });
        return path;
    }

    private Control ButtonOf(UiNode node, UiScope? scope)
    {
        var label = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        if (node["icon"] is { } icon && !icon.StartsWith('{')) content.Children.Add(ShellStyles.Icon(icon, 16));
        content.Children.Add(label);
        var button = new Button { Content = content, VerticalAlignment = VerticalAlignment.Center };
        BindText(node, "text", scope, t => { label.Text = t; label.IsVisible = t.Length > 0; Avalonia.Automation.AutomationProperties.SetName(button, t); });
        var variant = "secondary";
        var selected = false;
        void Style()
        {
            switch (variant)
            {
                case "primary":
                    button.Background = ShellStyles.PrimaryButton; button.Foreground = Brushes.White; button.Padding = new Thickness(24, 10); button.FontWeight = FontWeight.SemiBold;
                    if (node["align"] is null) button.HorizontalAlignment = HorizontalAlignment.Right;
                    break;
                case "tab":
                    button.Padding = new Thickness(14, 6);
                    if (node["margin"] is null) button.Margin = new Thickness(0, 0, 6, 0);
                    button.Background = selected ? ShellStyles.AccentSoft : Brushes.Transparent;
                    break;
                case "link":
                    button.Background = Brushes.Transparent; button.BorderThickness = new Thickness(0); button.Foreground = ShellStyles.AccentText; button.Padding = new Thickness(2, 0);
                    break;
            }
        }
        Bind(node, "variant", scope, v => { variant = Text(v) is { Length: > 0 } x ? x : "secondary"; Style(); });
        Bind(node, "selected", scope, v => { selected = UiBinding.Truthy(v); Style(); });
        button.Click += (_, _) => Fire(node, "on_click", item: scope?.Item, from: button);
        return button;
    }

    private Control TextBoxOf(UiNode node, UiScope? scope)
    {
        var box = new TextBox { VerticalAlignment = VerticalAlignment.Center };
        if (node["password"] == "true") box.PasswordChar = '•';
        BindText(node, "placeholder", scope, t => box.Watermark = t);
        var key = Writable(node, "value");
        var applying = false;
        Bind(node, "value", scope, v => { var t = Text(v); if (box.Text != t) { applying = true; box.Text = t; applying = false; } });
        Avalonia.Threading.DispatcherTimer? debounce = null;
        // TextChanging, not TextChanged: that one is raised after the new text was drawn, when applying is over
        box.TextChanging += (_, _) =>
        {
            if (applying) return;
            if (key is not null) session.WriteLocal(key, JsonValue.Create(box.Text ?? ""));
            if (node["on_change"] is null) return;
            var wait = node["debounce"] is { } d ? int.Parse(d, CultureInfo.InvariantCulture) : 0;
            if (wait <= 0) { Fire(node, "on_change", JsonValue.Create(box.Text ?? ""), true, scope?.Item); return; }
            debounce ??= new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(wait) };
            debounce.Stop();
            debounce.Tick -= Tick;
            debounce.Tick += Tick;
            debounce.Start();
        };
        void Tick(object? sender, EventArgs e) { debounce!.Stop(); Fire(node, "on_change", JsonValue.Create(box.Text ?? ""), true, scope?.Item); }
        // A hidden page (or a closed dialog, a redrawn layout) sends no late on_change.
        void StopDebounce() => debounce?.Stop();
        session.Hidden += StopDebounce;
        box.DetachedFromVisualTree += (_, _) => { debounce?.Stop(); session.Hidden -= StopDebounce; };
        box.AttachedToVisualTree += (_, _) => { session.Hidden -= StopDebounce; session.Hidden += StopDebounce; };
        box.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Enter || node["on_submit"] is null) return;
            e.Handled = true;
            Fire(node, "on_submit", JsonValue.Create(box.Text ?? ""), true, scope?.Item);
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        return box;
    }

    internal (string Key, string Label)[] Options(JsonArray items) => items.Select(i => i switch
    {
        JsonObject o => (Text(o["key"]), Text(o["label"] ?? o["key"])),
        _ => (Text(i), Text(i)),
    }).ToArray();

    private Control SelectOf(UiNode node, UiScope? scope)
    {
        var box = new ComboBox { MinWidth = 120, VerticalAlignment = VerticalAlignment.Center };
        var keys = Array.Empty<string>();
        string? value = null;
        var applying = false;
        void Mark() { applying = true; box.SelectedIndex = value is null ? -1 : Array.IndexOf(keys, value); applying = false; }
        BindList(node, "items", scope, list => { var o = Options(list); keys = o.Select(x => x.Key).ToArray(); applying = true; box.ItemsSource = o.Select(x => x.Label).ToArray(); applying = false; Mark(); }, null);
        Bind(node, "value", scope, v => { value = Text(v); Mark(); });
        var key = Writable(node, "value");
        box.SelectionChanged += (_, _) =>
        {
            if (applying || box.SelectedIndex < 0 || box.SelectedIndex >= keys.Length) return;
            value = keys[box.SelectedIndex];
            if (key is not null) session.WriteLocal(key, JsonValue.Create(value));
            Fire(node, "on_select", JsonValue.Create(value), true, scope?.Item);
        };
        return box;
    }

    private Control ToggleOf(UiNode node, UiScope? scope)
    {
        var check = new CheckBox { VerticalAlignment = VerticalAlignment.Center };
        BindText(node, "text", scope, t => check.Content = t);
        Bind(node, "value", scope, v => check.IsChecked = UiBinding.Truthy(v));
        var key = Writable(node, "value");
        check.Click += (_, _) =>
        {
            var on = check.IsChecked == true;
            if (key is not null) session.WriteLocal(key, JsonValue.Create(on));
            Fire(node, "on_select", JsonValue.Create(on), true, scope?.Item);
        };
        return check;
    }

    private Control TabsOf(UiNode node, UiScope? scope)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var value = "";
        var key = Writable(node, "value");
        void Mark()
        {
            foreach (var b in panel.Children.OfType<Button>()) b.Background = (string?)b.Tag == value ? ShellStyles.AccentSoft : Brushes.Transparent;
        }
        BindList(node, "items", scope, list =>
        {
            panel.Children.Clear();
            foreach (var (k, label) in Options(list))
            {
                var b = new Button { Content = label, Margin = new Thickness(0, 0, 6, 0), Padding = new Thickness(14, 6), Tag = k, VerticalAlignment = VerticalAlignment.Center, Name = "ui-tab:" + k };
                Avalonia.Automation.AutomationProperties.SetName(b, label);
                b.Click += (_, _) =>
                {
                    value = k;
                    if (key is not null) session.WriteLocal(key, JsonValue.Create(k));
                    Mark();
                    Fire(node, "on_select", JsonValue.Create(k), true, scope?.Item);
                };
                panel.Children.Add(b);
            }
            Mark();
        }, null);
        Bind(node, "value", scope, v => { value = Text(v); Mark(); });
        return panel;
    }

    private Control BadgeOf(UiNode node, UiScope? scope)
    {
        var text = new TextBlock { FontSize = node["size"] is { } fs ? Number(fs) : 11, Foreground = Brushes.White };
        var border = new Border { CornerRadius = new CornerRadius(node["radius"] is { } r ? Number(r) : 4), Padding = node["padding"] is { } p ? Thick(p) : new Thickness(6, 2),
            Background = ShellStyles.Accent, Child = text, VerticalAlignment = VerticalAlignment.Center, Name = "PluginBadge" };
        BindText(node, "text", scope, t => text.Text = t);
        Bind(node, "color", scope, v =>
        {
            // A colour that does not read stays a white chip with black text and a hairline.
            var b = Brush(Text(v)) as ISolidColorBrush ?? new SolidColorBrush(Colors.White);
            var opaque = Color.FromRgb(b.Color.R, b.Color.G, b.Color.B);
            border.Background = new SolidColorBrush(opaque);
            text.Foreground = ShellStyles.BadgeText(opaque);
            // A near-white badge keeps a hairline so it does not vanish into a white card.
            var light = opaque.R * 0.299 + opaque.G * 0.587 + opaque.B * 0.114 > 235;
            border.BorderBrush = light ? ShellStyles.Outline : null;
            border.BorderThickness = new Thickness(light ? 1 : 0);
        });
        return border;
    }

    private Control DotOf(UiNode node, UiScope? scope)
    {
        var size = node["size"] is { } s ? Number(s) : 12;
        var dot = new Ellipse { Width = size, Height = size, Fill = ShellStyles.Outline, Stroke = ShellStyles.Outline, StrokeThickness = 1, VerticalAlignment = VerticalAlignment.Center };
        Bind(node, "color", scope, v => { if (Brush(Text(v)) is { } b) dot.Fill = b; });
        return dot;
    }

    private Control ProgressOf(UiNode node, UiScope? scope)
    {
        var bar = new ProgressBar { Minimum = 0, Maximum = 1, Height = 4, MinHeight = 4 };
        Bind(node, "value", scope, v => bar.Value = Math.Clamp(UiBinding.Number(v) ?? 0, 0, 1));
        Bind(node, "indeterminate", scope, v => bar.IsIndeterminate = UiBinding.Truthy(v));
        return bar;
    }

    private Control RepeatOf(UiNode node, UiScope? scope)
    {
        Panel panel = node["wrap"] == "true"
            ? new WrapPanel { Orientation = node["orientation"] == "vertical" ? Orientation.Vertical : Orientation.Horizontal }
            : new StackPanel { Orientation = node["orientation"] == "horizontal" ? Orientation.Horizontal : Orientation.Vertical, Spacing = node["spacing"] is { } s ? Number(s) : 0 };
        var template = TemplateOf(node);
        var scopes = new List<UiScope>();
        void Add(JsonNode? entry)
        {
            if (template is null) return;
            var itemScope = new UiScope(entry);
            scopes.Add(itemScope);
            var built = Build(template, itemScope);
            if (node["on_item_click"] is null) { panel.Children.Add(built); return; }
            var button = new Button { Content = built, Padding = new Thickness(0), Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Cursor = new Cursor(StandardCursorType.Hand) };
            button.Click += (_, _) => Fire(node, "on_item_click", item: entry, from: button);
            panel.Children.Add(button);
        }
        BindList(node, "items", scope, list =>
        {
            foreach (var old in scopes) old.Dispose();
            scopes.Clear();
            panel.Children.Clear();
            foreach (var e in list) Add(e);
        }, added => { foreach (var e in added) Add(e); });
        scope?.OnDispose(() => { foreach (var old in scopes) old.Dispose(); scopes.Clear(); });
        return panel;
    }
}
