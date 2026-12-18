using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Svg.Skia;
using Avalonia.Threading;
using Vela.Contracts;
using Vela.Desktop.Plugins;

namespace Vela.Desktop.PluginUi;

internal sealed record PluginViewportButton(PluginInstance Instance, ViewportButtonSpec Spec);

/// <summary>
/// The plugin buttons of one project tab's 3D view: a row right of "Zoom to fit", each button drawn like it (32 px,
/// transparent, the plugin's monochrome SVG), with a badge dot and an optional popup. It shows on the prepare and preview
/// pages only and raises the plugin's on_workspace / on_page events as the tab and page change.
/// </summary>
internal sealed class PluginViewportBar : StackPanel
{
    private static readonly List<PluginViewportBar> Bars = [];
    private readonly Grid sceneGrid;
    private readonly Func<Guid> workspace;
    private readonly Func<bool> active;
    private readonly Func<string?> page;
    private readonly Func<string?> scene;
    private readonly IPluginHomeServices services;
    private readonly List<Item> items = [];
    private readonly DispatcherTimer watch;
    private string? lastPage, lastScene;
    private bool lastActive, closed;

    private sealed class Item
    {
        internal required PluginViewportButton Button;
        internal required Button Control;
        internal required Ellipse Dot;
        internal required Panel Host;
        internal string Badge = "none";
        internal PluginViewportPopup? Popup;
        /// <summary>Open as far as the user is concerned: kept while the page has no 3D view, restored on return.</summary>
        internal bool Open;
    }

    internal PluginViewportBar(Grid scene, Func<Guid> workspace, Func<bool> active, Func<string?> page, IPluginHomeServices services,
        Func<string?>? sceneState = null)
    {
        this.sceneGrid = scene; this.workspace = workspace; this.active = active; this.page = page; this.services = services;
        this.scene = sceneState ?? (() => null);
        Name = "PluginViewportButtons";
        Orientation = Orientation.Horizontal;
        Spacing = 8;
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Bottom;
        lock (Bars) Bars.Add(this);
        if (PluginHost.Current is { } host) host.Changed += Refresh;
        LocalText.Current.Changed += OnLanguageChanged;
        watch = new DispatcherTimer(TimeSpan.FromMilliseconds(300), DispatcherPriority.Background, (_, _) => Follow());
        watch.Start();
        Refresh();
    }

    internal IReadOnlyList<Button> Buttons => items.Select(i => i.Control).ToArray();

    internal static PluginViewportBar? For(Guid? workspaceId)
    {
        lock (Bars)
        {
            if (workspaceId is { } id && Bars.FirstOrDefault(b => !b.closed && b.workspace() == id) is { } own) return own;
            return Bars.FirstOrDefault(b => !b.closed && b.active()) ?? Bars.FirstOrDefault(b => !b.closed);
        }
    }

    internal static Guid? ActiveWorkspace() => For(null)?.workspace();

    /// <summary>Follows the loaded plugins; buttons of plugins turned off, reloaded or removed go (their popups close, their web pages
    /// end).</summary>
    internal void Refresh()
    {
        if (closed) return;
        if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(Refresh); return; }
        lastScene = null;                             // plugins loaded, reloaded or turned on: they get the scene again
        var wanted = PluginHost.Current?.ViewportButtons ?? [];
        foreach (var gone in items.Where(i => !wanted.Any(w => ReferenceEquals(w.Instance, i.Button.Instance) && w.Spec == i.Button.Spec)).ToArray())
        {
            items.Remove(gone);
            gone.Popup?.Retire();
        }
        foreach (var w in wanted.Where(w => !items.Any(i => ReferenceEquals(i.Button.Instance, w.Instance) && i.Button.Spec == w.Spec)))
            items.Add(Create(w));
        items.Sort((a, b) => a.Button.Spec.Order != b.Button.Spec.Order ? a.Button.Spec.Order.CompareTo(b.Button.Spec.Order)
            : string.CompareOrdinal(a.Button.Instance.Entry.Id, b.Button.Instance.Entry.Id));
        Children.Clear();
        foreach (var i in items) Children.Add(i.Host);
        Follow();
    }

    private Item Create(PluginViewportButton b)
    {
        var icon = new Image { Width = 20, Height = 20, Source = Icon(b), IsHitTestVisible = false };
        // The same round white backing as the zoom-to-fit button beside it, so a plugin icon stays readable over the dark plate.
        var backing = new Ellipse { Width = 30, Height = 30, Fill = new SolidColorBrush(Colors.White, 0.8), IsHitTestVisible = false };
        var face = new Grid { Width = 32, Height = 32, IsHitTestVisible = false, Children = { backing, icon } };
        var control = new Button
        {
            Name = "PluginViewportButton_" + b.Instance.Entry.Id + "_" + b.Spec.Id, Content = face, Width = 32, Height = 32, MinWidth = 32, MinHeight = 32,
            Padding = new Thickness(0), Background = Brushes.Transparent, HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        control.Classes.Add("tool");
        if (b.Spec.Tooltip.Length > 0) ToolTip.SetTip(control, b.Instance.Strings.Text(b.Spec.Tooltip));
        Avalonia.Automation.AutomationProperties.SetName(control, b.Instance.Strings.Text(b.Spec.Tooltip.Length > 0 ? b.Spec.Tooltip : b.Spec.Id));
        var dot = new Ellipse { Width = 9, Height = 9, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 1, 1, 0), IsHitTestVisible = false, IsVisible = false, Stroke = ShellStyles.Surface, StrokeThickness = 1.5 };
        var host = new Grid { Children = { control, dot } };
        var item = new Item { Button = b, Control = control, Dot = dot, Host = host };
        control.Click += (_, _) => Clicked(item);
        return item;
    }

    private static IImage? Icon(PluginViewportButton b)
    {
        var path = System.IO.Path.Combine(b.Instance.Directory, b.Spec.Icon);
        var color = "#666666";   // on the white backing in both themes, as fit_camera.svg strokes
        try
        {
            var source = SvgSource.Load(path, null, new Svg.Model.SvgParameters(null, "svg { color: " + color + "; }"));
            return source is null ? null : new SvgImage { Source = source };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or FormatException)
        {
            b.Instance.Entry.Log.Warning(PluginLog.L("The button icon could not be read."), ex.Message);
            return null;
        }
    }

    private void Clicked(Item item)
    {
        if (item.Button.Spec.Popup is null) { Raise(item.Button, "on_click", null); return; }
        if (item.Open) Close(item); else Open(item);
    }

    // ---- popups ----

    private KernelResult Open(Item item)
    {
        if (item.Button.Spec.Popup is null) return new(ErrorCode.Unsupported, "this button has no popup.");
        if (item.Button.Instance.Retired) return new(ErrorCode.Cancelled, "the plugin is turned off.");
        if (item.Popup is null)
        {
            var made = PluginViewportPopup.Create(item.Button, services, workspace(), item.Control, () => Close(item));
            if (!made.IsSuccess) return new(made.ErrorCode, made.Message);
            item.Popup = made.Value!;
        }
        item.Open = true;
        if (active()) item.Popup.ShowFor(activate: true);
        item.Dot.IsVisible = false;
        return new(ErrorCode.Success);
    }

    private void Close(Item item)
    {
        item.Open = false;
        item.Popup?.HideFromUser();
        ShowBadge(item);
    }

    private void ShowBadge(Item item)
    {
        var (visible, brush) = item.Badge switch
        {
            "busy" => (true, ThemePalette.Brush("#9AA0A6")),
            "attention" => (true, ThemePalette.Brush("#F08C00")),
            "unread" => (true, ThemePalette.Brush("#2F80ED")),
            _ => (false, (IBrush)Brushes.Transparent),
        };
        item.Dot.Fill = brush;
        item.Dot.IsVisible = visible && !(item.Open && item.Popup is { IsVisible: true });
    }

    private Item? Find(PluginInstance instance, string component) =>
        items.FirstOrDefault(i => ReferenceEquals(i.Button.Instance, instance) && i.Button.Spec.Id == component)
        ?? items.FirstOrDefault(i => i.Button.Instance.Entry.Id == instance.Entry.Id && i.Button.Spec.Id == component);

    internal KernelResult<JsonNode?> Popup(PluginInstance instance, string component, string action)
    {
        if (Find(instance, component) is not { } item) return new(ErrorCode.InvalidArgument, null, "no viewport-button " + component + " of this plugin.");
        if (item.Button.Spec.Popup is null) return new(ErrorCode.Unsupported, null, "viewport-button " + component + " has no popup.");
        switch (action)
        {
            case "open": { var r = Open(item); if (!r.IsSuccess) return new(r.ErrorCode, null, r.Message); break; }
            case "close": Close(item); break;
            case "toggle": if (item.Open) Close(item); else { var r = Open(item); if (!r.IsSuccess) return new(r.ErrorCode, null, r.Message); } break;
            case "state": break;
            default: return new(ErrorCode.InvalidArgument, null, "unknown popup action " + action + ".");
        }
        return new(ErrorCode.Success, new JsonObject { ["open"] = item.Open, ["visible"] = item.Popup is { IsVisible: true } or { Suspended: true }, ["page"] = page(),
            ["workspace"] = workspace().ToString() });
    }

    /// <summary>ctx.ui.set_badge (UI thread): none, busy, attention, unread; not drawn while the popup is open.</summary>
    internal KernelResult Badge(PluginInstance instance, string component, string kind)
    {
        if (kind is not ("none" or "busy" or "attention" or "unread")) return new(ErrorCode.InvalidArgument, "badge must be none, busy, attention or unread.");
        if (Find(instance, component) is not { } item) return new(ErrorCode.InvalidArgument, "no viewport-button " + component + " of this plugin.");
        item.Badge = kind;
        ShowBadge(item);
        return new(ErrorCode.Success);
    }

    // ---- pages and tabs ----

    private void Follow()
    {
        if (closed) return;
        var p = page();
        var a = active();
        foreach (var item in items)
        {
            var shown = a && p is { } pg && item.Button.Spec.Pages.Contains(pg);
            item.Host.IsVisible = shown;
            // The window stays over every page of its project tab; another tab in front hides it and brings back that tab's own.
            if (item.Popup is { } popup)
            {
                if (a && item.Open && !popup.IsVisible) popup.ShowFor(activate: false);
                else if (!a && popup.IsVisible) popup.HideFromUser(raise: false);
            }
            ShowBadge(item);
        }
        if (a && !lastActive)
            foreach (var b in items.Select(i => i.Button).DistinctBy(b => b.Instance)) Raise(b, "on_workspace", workspace().ToString());
        if (a && p != lastPage)
            foreach (var b in items.Select(i => i.Button).DistinctBy(b => b.Instance)) Raise(b, "on_page", p ?? "");
        if (!a) lastScene = null;                     // back in front: the objects and selection are sent again
        else if (items.Count > 0 && scene() is { } s && s != lastScene)
        {
            lastScene = s;
            foreach (var b in items.Select(i => i.Button).DistinctBy(b => b.Instance)) Raise(b, "on_scene", s);
        }
        lastActive = a; lastPage = p;
    }

    private void OnLanguageChanged()
    {
        if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(OnLanguageChanged); return; }
        if (closed) return;
        foreach (var i in items)
        {
            var tip = i.Button.Instance.Strings.Text(i.Button.Spec.Tooltip.Length > 0 ? i.Button.Spec.Tooltip : i.Button.Spec.Id);
            ToolTip.SetTip(i.Control, tip);
            Avalonia.Automation.AutomationProperties.SetName(i.Control, tip);
        }
        foreach (var b in items.Select(i => i.Button).DistinctBy(b => b.Instance)) Raise(b, "on_language", LocalText.Current.Language);
    }

    internal void CloseWorkspace()
    {
        if (closed) return;
        foreach (var b in items.Select(i => i.Button).DistinctBy(b => b.Instance)) Raise(b, "on_workspace_closed", workspace().ToString());
        closed = true;
        watch.Stop();
        if (PluginHost.Current is { } host) host.Changed -= Refresh;
        LocalText.Current.Changed -= OnLanguageChanged;
        foreach (var i in items) i.Popup?.Retire();
        items.Clear();
        Children.Clear();
        lock (Bars) Bars.Remove(this);
    }

    private void Raise(PluginViewportButton b, string name, string? value)
    {
        if (PluginHost.Current is not { } host || b.Instance.Retired) return;
        var info = new Dictionary<string, object?>
        {
            ["language"] = PluginSourceContext.Language, ["plugin_id"] = b.Instance.Entry.Id, ["component"] = b.Spec.Id,
            ["data_dir"] = host.DataDirectory(b.Instance.Entry.Id), ["workspace"] = workspace().ToString(),
        };
        var args = new JsonObject { ["event"] = name, ["value"] = value };
        _ = host.InvokeAsync(b.Instance, "viewport", b.Spec.Id, info, args, new Services(services), null, CancellationToken.None);
    }

    private sealed class Services(IPluginHomeServices home) : IPluginCallServices
    {
        public Task<KernelResult> DownloadAsync(PluginInstance instance, string url, string name, IReadOnlyDictionary<string, string> headers, CancellationToken ct) =>
            Task.FromResult(new KernelResult(ErrorCode.Unsupported, "ctx.download works in pages and dialogs only."));
        public Task<KernelResult> NotifyAsync(string text, CancellationToken ct) =>
            Dispatcher.UIThread.InvokeAsync(() => { home.Notify(text); return new KernelResult(ErrorCode.Success); }).GetTask();
        public async Task<KernelResult<IReadOnlyList<string>>> ChooseAsync(IReadOnlyList<string> items, string title, CancellationToken ct)
        {
            var chosen = await Dispatcher.UIThread.InvokeAsync(() => home.ChooseAsync(items, title, ct));
            return chosen is null ? new(ErrorCode.Cancelled, null) : new(ErrorCode.Success, chosen);
        }
    }
}

/// <summary>
/// The popup of a viewport button: a <c>&lt;Popup&gt;</c> layout in a window of its own with the dialogs' frame. It is not
/// modal: the main window, the 3D view and slicer-cli changes go on while it is open (slicer-cli only refuses while a modal
/// dialog is open), and project tabs switch, open and close as usual (a project tool window: it follows its tab; a dialog it
/// opens still blocks them). It belongs to the main window and can be dragged anywhere, also onto another screen; its place and size
/// are remembered in the plugin's data folder. The close button, the button again or Esc only hide it: the plugin's work
/// and its web page go on.
/// </summary>
internal sealed class PluginViewportPopup : Window, IUiControlHost, IUiSessionHost, IProjectToolWindow
{
    private const double Gap = 8;
    private readonly PluginViewportButton button;
    private readonly ViewportPopupSpec spec;
    private readonly Control anchor;
    private readonly Action closeByUser;
    private readonly Grid overlay = new() { Name = "PluginPopupOverlay" };
    private readonly UiNode root;
    private readonly string memory;
    private bool retired, placed;

    private PluginViewportPopup(PluginViewportButton button, IPluginHomeServices services, Guid workspace, Control anchor, Action closeByUser, UiDocument document)
    {
        this.button = button; spec = button.Spec.Popup!; this.anchor = anchor; this.closeByUser = closeByUser;
        root = document.Root!;
        var host = PluginHost.Current!;
        var instance = button.Instance;
        memory = System.IO.Path.Combine(host.DataDirectory(instance.Entry.Id), "viewport-" + button.Spec.Id + ".json");
        var component = new HomeSourceSpec(button.Spec.Id, instance.Strings.Text(spec.Title), "", spec.Layout, "", [], "own", LinkSpec.None);
        Page = new UiPageHost(new PluginHomeSource(instance, component), host, services, System.IO.Path.Combine(Vela.Application.DataRoot.Root, "WebView2"));
        Session = new UiSession(host, instance, component, spec.Layout, dialog: true, this)
        {
            ExtraInfo = new Dictionary<string, object?> { ["workspace"] = workspace.ToString(), ["popup"] = button.Spec.Id },
        };
        Name = "PluginPopup_" + instance.Entry.Id + "_" + button.Spec.Id;
        ShowInTaskbar = false;
        CanResize = spec.Resizable;
        Width = spec.Width; Height = spec.Height; MinWidth = spec.MinWidth; MinHeight = spec.MinHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;
        FontFamily = ShellStyles.SourceFont;
        FontSize = ShellStyles.PluginFontSize;
        Classes.Add(ShellStyles.PluginLook);
        Background = ShellStyles.Surface;
        Builder = new UiBuilder(Session, this, document.Templates);
        ShowTitle();
        LocalText.Current.Changed += OnLanguageChanged;
        Content = Body(Builder.Build(root), overlay, spec.Resizable ? this : null);
        DialogChrome.Apply(this, resizeInside: EdgeInset);
        KeyDown += (_, e) => { if (!e.Handled && e.Key == Key.Escape) { closeByUser(); e.Handled = true; } };
        // The frame's close button closes the window: here it only hides (the conversation stays).
        Closing += (_, e) => { if (!retired) { e.Cancel = true; closeByUser(); } };
        PositionChanged += (_, _) => { if (IsVisible && placed) Remember(); };
        Resized += (_, _) => { if (IsVisible && placed) Remember(); };
        host.ViewOpened(instance.Entry.Id);
    }

    /// <summary>The strip along the card's left, right and lower edges kept free of the layout. A web page is a native window: it
    /// takes the pointer before any control, so the resize band must reach this far into the card. In device pixels that is 6 at
    /// 100 %, 7.5 at 125 % and 9 at 150 % (the page's native window starts 9 px inside the card's edges at 150 %).</summary>
    internal const double EdgeInset = 6;

    /// <summary>The strip below the layout: the lower corners stay round and uncovered by a web page, and the resize grip sits in it.</summary>
    internal const double BottomInset = 16, GripSize = 16;

    /// <summary>The layout in the card, <see cref="EdgeInset"/> from its sides and <see cref="BottomInset"/> above its lower edge;
    /// with <paramref name="resizeBy"/> (a resizable popup) a visible grip in the lower right corner resizes that window.</summary>
    internal static Grid Body(Control layout, Panel overlay, Window? resizeBy = null)
    {
        var body = new Grid { Name = "PluginPopupBody", Margin = new Thickness(EdgeInset, 0, EdgeInset, BottomInset), Children = { layout, overlay } };
        var card = new Grid { Name = "PluginPopupCard", Children = { body } };
        if (resizeBy is null) return card;
        var grip = new Border { Name = "PluginPopupResizeGrip", Width = GripSize, Height = GripSize, Background = Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
            Cursor = new Cursor(StandardCursorType.BottomRightCorner),
            Child = new TextBlock { Text = "◢", FontSize = 10, Foreground = ShellStyles.MutedInk,
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 3, 2) } };
        ToolTip.SetTip(grip, LocalText.Get("Drag to resize"));
        grip.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed || resizeBy.WindowState != WindowState.Normal) return;
            e.Handled = true;
            FramelessResize.Begin(resizeBy, WindowEdge.SouthEast, e);
        };
        card.Children.Add(grip);
        return card;
    }

    private void ShowTitle() =>
        Title = button.Instance.Strings.Text(root["title"] is { Length: > 0 } t && !t.StartsWith('{') ? t : spec.Title);

    private void OnLanguageChanged()
    {
        if (!retired) Dispatcher.UIThread.Post(ShowTitle);
    }

    internal static KernelResult<PluginViewportPopup> Create(PluginViewportButton button, IPluginHomeServices services, Guid workspace, Control anchor, Action closeByUser)
    {
        if (PluginHost.Current is not { } host) return new(ErrorCode.Unsupported, null, "plugins are not running.");
        var document = UiPageHost.Read(host, button.Instance, button.Spec.Popup!.Layout);
        if (!document.Ok) return new(ErrorCode.ConfigurationInvalid, null, "layout " + button.Spec.Popup.Layout + " has errors (see the plugin's log).");
        if (document.Root!.Name != "Popup") return new(ErrorCode.ConfigurationInvalid, null, "layout " + button.Spec.Popup.Layout + " is not a <Popup>.");
        return new(ErrorCode.Success, new PluginViewportPopup(button, services, workspace, anchor, closeByUser, document));
    }

    internal UiPageHost Page { get; }
    internal UiSession Session { get; }
    internal UiBuilder Builder { get; }

    /// <summary>Shown over its main window (owned: minimized with it). <paramref name="activate"/> only when the user asked for it,
    /// so a popup coming back with its project tab does not take the focus.</summary>
    internal void ShowFor(bool activate)
    {
        if (retired || IsVisible || suspended) return;
        if (TopLevel.GetTopLevel(anchor) is not Window owner) return;
        // Never while slicer-cli drives the app (an isolated test instance must not come over what the owner is doing).
        ShowActivated = activate && !NoActivateHook.Engaged;
        if (!placed) Place(owner);
        Show(owner);
        placed = true;
        if (root["on_open"] is { } open) Session.Raise(open, "drop");
    }

    /// <summary>Hidden (its close button, the button, Esc, ctx.ui.popup_close, or its project tab went to the back); on_close
    /// when the user closed it. Nothing stops.</summary>
    internal void HideFromUser(bool raise = true)
    {
        suspended = false;
        if (retired || !IsVisible) return;
        Hide();
        if (raise && root["on_close"] is { } close) Session.Raise(close, "queue");
    }

    internal void Retire()
    {
        if (retired) return;
        retired = true;
        LocalText.Current.Changed -= OnLanguageChanged;
        Session.Close();
        _ = Page.RetireAsync();
        Close();
        PluginHost.Current?.ViewReleased(button.Instance.Entry.Id);
    }

    // ---- picture viewer ----

    private bool suspended;

    internal bool Suspended => suspended;

    internal void Suspend()
    {
        if (retired || !IsVisible) return;
        suspended = true;
        Hide();
    }

    internal void Resume(bool activate)
    {
        if (!suspended) return;
        suspended = false;
        if (retired || IsVisible || TopLevel.GetTopLevel(anchor) is not Window owner) return;
        ShowActivated = activate && !NoActivateHook.Engaged;
        Show(owner);
    }

    private void Place(Window owner)
    {
        var scale = owner.RenderScaling;
        if (Recall() is { } r && owner.Screens.All.Any(s => s.WorkingArea.Contains(new PixelPoint(r.X + 60, r.Y + 40))))
        {
            Position = new PixelPoint(r.X, r.Y);
            if (spec.Resizable && r.Width > 0 && r.Height > 0) { Width = r.Width; Height = r.Height; }
            return;
        }
        var at = anchor.PointToScreen(new Point(0, 0));
        var margin = DialogChrome.ShadowMargin;
        var x = at.X - (int)(margin * scale);
        var y = at.Y - (int)((Gap + Height - margin) * scale);
        if (owner.Screens.ScreenFromPoint(at) is { } screen)
        {
            var area = screen.WorkingArea;
            x = Math.Clamp(x, area.X, Math.Max(area.X, area.Right - (int)(Width * scale)));
            y = Math.Clamp(y, area.Y, Math.Max(area.Y, area.Bottom - (int)(Height * scale)));
        }
        Position = new PixelPoint(x, y);
    }

    internal void ResetPlace()
    {
        try { File.Delete(memory); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        if (TopLevel.GetTopLevel(anchor) is Window owner) Place(owner);
    }

    private (int X, int Y, double Width, double Height)? Recall()
    {
        if (!spec.Remember) return null;
        try
        {
            if (!File.Exists(memory)) return null;
            using var json = JsonDocument.Parse(File.ReadAllText(memory));
            var r = json.RootElement;
            if (!r.TryGetProperty("x", out var x)) return null;
            return (x.GetInt32(), r.GetProperty("y").GetInt32(), r.GetProperty("width").GetDouble(), r.GetProperty("height").GetDouble());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException) { return null; }
    }

    private void Remember()
    {
        if (!spec.Remember) return;
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(memory)!);
            File.WriteAllText(memory, JsonSerializer.Serialize(new { x = Position.X, y = Position.Y, width = Width, height = Height }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { button.Instance.Entry.Log.Detail("popup place not saved: " + ex.Message); }
    }

    public Task<Bitmap?> ImageAsync(string source, int width) => Page.ImageAsync(source, width);
    public Task<byte[]?> AnimationAsync(string source) => Page.AnimationAsync(source);
    public Control WebView(UiNode node) => Page.WebView(node, Session);
    public Control WebToolbar(string forId) => Page.WebToolbar(Session, forId);
    public Panel? Overlay => overlay;

    TopLevel? IUiSessionHost.Owner => this;
    public IPluginHomeServices Services => Page.Services;
    public Task<KernelResult<string?>> OpenDialogAsync(UiSession parent, PluginUiCall call, string layout, string stateJson, bool fromItem) =>
        Page.OpenDialogAsync(parent, call, layout, stateJson, this, fromItem);
    public void CloseDialog(string resultJson) => closeByUser();
    public KernelResult Post(string view, string dataJson) => Page.Post(Session, view, dataJson);
}
