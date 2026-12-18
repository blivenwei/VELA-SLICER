using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Vela.Desktop.Web;

namespace Vela.Desktop.PluginUi.Controls;

/// <summary>
/// A wrap grid of equally sized items (the first item's size is every cell's) that draws only the rows in view plus one each
/// side. <c>create</c> builds a control per item and drops it when it leaves the view; <c>make</c> / <c>bind</c> / <c>unbind</c>
/// recycle controls, so only about one screen of controls ever exists (1,200 loaded cards once took 1.1 GB).
/// </summary>
internal sealed class VirtualWrapPanel : Panel
{
    private readonly Func<int, Control>? create;
    private readonly Func<Control>? make;
    private readonly Action<Control, int>? bind;
    private readonly Action<Control>? unbind;
    private readonly Stack<Control> spare = new();
    internal event Action<Control>? Dropped;
    private readonly Dictionary<int, Control> drawn = [];
    private int count;
    private Size cell;
    private ScrollViewer? scroller;

    internal VirtualWrapPanel(Func<int, Control> create) => this.create = create;

    /// <param name="make">A new, unbound control (only when no spare one is left).</param>
    /// <param name="bind">Shows item <c>index</c> on a control (new or recycled).</param>
    /// <param name="unbind">The control left the view: let go of the item (pictures, pending loads).</param>
    internal VirtualWrapPanel(Func<Control> make, Action<Control, int> bind, Action<Control> unbind)
    {
        this.make = make; this.bind = bind; this.unbind = unbind;
    }

    internal int Made => Children.Count;

    internal int Count => count;
    internal IReadOnlyDictionary<int, Control> Drawn => drawn;

    internal void Reset(int items)
    {
        count = items;
        foreach (var control in drawn.Values) Drop(control);
        drawn.Clear();
        cell = default;
        InvalidateMeasure();
    }

    internal void Grow(int items)
    {
        count = items;
        InvalidateMeasure();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        scroller = this.FindAncestorOfType<ScrollViewer>();
        if (scroller is not null) scroller.ScrollChanged += Scrolled;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (scroller is not null) scroller.ScrollChanged -= Scrolled;
        scroller = null;
    }

    private void Scrolled(object? sender, ScrollChangedEventArgs e) { if (e.OffsetDelta.Y != 0 || e.ViewportDelta.Y != 0 || e.ExtentDelta.Y != 0) InvalidateMeasure(); }

    private Control Draw(int index)
    {
        if (drawn.TryGetValue(index, out var control)) return control;
        if (make is not null)
        {
            if (!spare.TryPop(out control)) { control = make(); Children.Add(control); }
            bind!(control, index);
            control.IsVisible = true;
            // Recycled children are not in item order: Tab follows the items.
            KeyboardNavigation.SetTabIndex(control, index);
            drawn[index] = control;
            return control;
        }
        control = create!(index);
        drawn[index] = control;
        // Children in item order: the lift's stacking and keyboard order follow the items.
        var at = 0;
        while (at < Children.Count && drawn.FirstOrDefault(p => ReferenceEquals(p.Value, Children[at])).Key < index) at++;
        Children.Insert(at, control);
        return control;
    }

    private void Drop(Control control)
    {
        if (make is null) { Children.Remove(control); Dropped?.Invoke(control); return; }
        unbind!(control);
        control.IsVisible = false;
        spare.Push(control);
    }

    private (int First, int Last) Rows(int columns, double width)
    {
        var rows = (int)Math.Ceiling((double)count / columns);
        if (scroller is null || cell.Height <= 0 || scroller.Content is not Visual content || this.TranslatePoint(default, content) is not { } top)
            return (0, Math.Min(rows - 1, 40));
        var from = scroller.Offset.Y - top.Y;
        var to = from + Math.Max(scroller.Viewport.Height, 1);
        var first = Math.Max(0, (int)Math.Floor(from / cell.Height) - 1);
        var last = Math.Min(rows - 1, (int)Math.Floor(to / cell.Height) + 1);
        return (first, Math.Max(first, last));
    }

    protected override Size MeasureOverride(Size available)
    {
        if (count == 0) return default;
        var first = Draw(0);
        first.Measure(Size.Infinity);
        cell = first.DesiredSize;
        if (cell.Width <= 0 || cell.Height <= 0) return default;
        var width = double.IsInfinity(available.Width) ? cell.Width * Math.Min(count, 4) : available.Width;
        var columns = Math.Max(1, (int)Math.Floor((width + 0.01) / cell.Width));
        var (r0, r1) = Rows(columns, width);
        var from = r0 * columns;
        var to = Math.Min(count - 1, (r1 + 1) * columns - 1);
        // Out-of-view items go first, so a recycling panel reuses their controls for the items coming in.
        foreach (var (index, control) in drawn.Where(p => p.Key != 0 && (p.Key < from || p.Key > to)).ToArray())
        {
            drawn.Remove(index);
            Drop(control);
        }
        for (var i = from; i <= to; i++) Draw(i).Measure(Size.Infinity);
        var rows = (int)Math.Ceiling((double)count / columns);
        return new Size(Math.Min(width, columns * cell.Width), rows * cell.Height);
    }

    protected override Size ArrangeOverride(Size final)
    {
        if (cell.Width <= 0) return final;
        var columns = Math.Max(1, (int)Math.Floor((final.Width + 0.01) / cell.Width));
        foreach (var (index, control) in drawn)
            control.Arrange(new Rect(index % columns * cell.Width, index / columns * cell.Height, cell.Width, cell.Height));
        return final;
    }
}

/// <summary>
/// ItemGrid: items drawn with their template in a wrap grid that draws only what is in view; hover="dock" lifts the item under
/// the pointer (<see cref="CardDock"/>); scale draws items smaller and the template reads {cell.small}, {cell.lifted} and
/// {cell.compact}; on_reach_end fires within 600 pixels of the scroll end or when the items do not fill the view. While a download
/// an item's dialog handed over runs, that item is dimmed and no item opens another one.
/// </summary>
internal sealed class ItemGrid : Grid
{
    internal const double ReachEnd = 600;
    private readonly UiBuilder builder;
    private readonly UiNode node;
    private readonly UiNode? template;
    private readonly VirtualWrapPanel panel;
    private readonly CardDock? dock;
    private readonly List<JsonNode?> items = [];
    private readonly Dictionary<Control, UiScope> scopes = new(ReferenceEqualityComparer.Instance);
    private ScrollViewer? scroller;
    private double scale = 1;
    private bool inZone, downloading, askDropped;
    private int askedAt = -1;
    private JsonNode? busyItem;

    internal ItemGrid(UiBuilder builder, UiNode node, UiScope? scope)
    {
        this.builder = builder; this.node = node;
        Name = "PluginItemGrid";
        template = builder.TemplateOf(node);
        panel = new VirtualWrapPanel(Create);
        panel.Dropped += control => { StopHoverIn(control); if (scopes.Remove(control, out var gone)) gone.Dispose(); };
        Children.Add(panel);
        if (node["hover"] != "none") dock = new CardDock(panel);
        builder.Bind(node, "scale", scope, v =>
        {
            var wanted = UiBinding.Number(v) is { } s and > 0 and <= 4 ? s : 1;
            if (wanted == scale) return;
            scale = wanted;
            panel.Reset(items.Count);
            dock?.Relax();
        });
        builder.BindList(node, "items", scope, Reset, Append);
    }

    internal IReadOnlyList<Control> Cards => panel.Children;
    internal int Count => items.Count;
    internal int Redraws { get; private set; }
    internal double Scale => scale;

    private void Reset(JsonArray list)
    {
        Redraws++;
        items.Clear();
        items.AddRange(list.Select(i => i));
        panel.Reset(items.Count);
        inZone = false;
        askedAt = -1;
        askDropped = false;
        if (items.Count == 0) { if (scroller is not null) scroller.Offset = default; return; }   // nothing loaded: not "at the end"
        CheckFill();
    }

    private void Append(JsonArray list)
    {
        items.AddRange(list.Select(i => i));
        panel.Grow(items.Count);
        CheckFill();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        scroller = this.FindAncestorOfType<ScrollViewer>();
        if (scroller is not null) scroller.ScrollChanged += OnScroll;
        builder.Session.Ended += OnCallEnded;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (scroller is not null) scroller.ScrollChanged -= OnScroll;
        scroller = null;
        builder.Session.Ended -= OnCallEnded;
        StopHoverIn(this);
    }

    /// <summary>The hovered card's animation stops when its card leaves (pointer, recycling, the page going away).</summary>
    private static void StopHoverIn(Control root)
    {
        if (UiBuilder.Hover.Target is { } playing && (ReferenceEquals(playing, root) || playing.GetLogicalAncestors().Contains(root))) UiBuilder.Hover.Stop();
    }

    /// <summary>The ask was dropped because the previous on_reach_end call still ran: a page the handler sends before it ends reaches
    /// the grid while the call still runs, so the fill check is dropped and, with no scroll bar, nothing else would ask again. Once
    /// that call has ended the grid checks again.</summary>
    private void OnCallEnded(string handler)
    {
        if (!askDropped || handler != node["on_reach_end"]) return;
        askDropped = false;
        askedAt = -1;
        CheckFill();
    }

    private void OnScroll(object? sender, ScrollChangedEventArgs e)
    {
        if (e.OffsetDelta.Y != 0) dock?.Relax();   // items moving under a still pointer: rest until it moves again
        MaybeReachEnd();
    }

    /// <summary>Near the end: asks for more on entering the zone, and again once items came in since the last ask. A failed or
    /// finished list adds nothing, so it is not asked again.</summary>
    private void MaybeReachEnd()
    {
        var near = Near();
        if (near && items.Count > 0 && IsEffectivelyVisible && (!inZone || items.Count != askedAt)) { askedAt = items.Count; askDropped = !ReachedEnd(); }
        inZone = near;
    }

    private bool Near() => scroller is { } s && s.Offset.Y + s.Viewport.Height > s.Extent.Height - ReachEnd;

    /// <summary>A short page does not fill the view, so no scroll would ask for the next one: checked after layout.</summary>
    private void CheckFill() => Dispatcher.UIThread.Post(MaybeReachEnd, DispatcherPriority.Background);

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Control, Func<bool>> activators = new();

    internal static bool Activate(Control card) => activators.TryGetValue(card, out var activate) && activate();

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Control, Action<bool>> hovers = new();

    /// <summary>The pointer coming onto (or leaving) a card, as the command line's ui.hover does it.</summary>
    internal static bool Hover(Control card, bool on)
    {
        if (!hovers.TryGetValue(card, out var hovered)) return false;
        hovered(on);
        return true;
    }

    internal Control? ItemControl(int index) => panel.Drawn.TryGetValue(index, out var host) ? host.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Name == "PluginItem") : null;

    internal void ClickItem(int index)
    {
        if (downloading || ItemControl(index) is not { IsEffectivelyEnabled: true } target) return;
        builder.Fire(node, "on_item_click", item: items[index], from: target);
    }

    internal bool ReachedEnd() => builder.Fire(node, "on_reach_end");

    private Control Create(int index)
    {
        var item = items[index];
        var cell = new JsonObject { ["small"] = scale < 1, ["lifted"] = false, ["compact"] = scale < 1 };
        var scope = new UiScope(item, cell);
        var content = template is not null ? builder.Build(template, scope) : new TextBlock { Text = builder.Text(item?["title"]) };
        if (node["item_width"] is { } w) content.Width = UiBuilder.Number(w);
        var click = new Border { Child = content, Background = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.Hand), Name = "PluginItem" };
        Avalonia.Automation.AutomationProperties.SetName(click, builder.Text(item?["title"]));
        bool Activate()
        {
            if (downloading || !click.IsEffectivelyEnabled) return false;
            builder.Fire(node, "on_item_click", item: item, from: click);
            return true;
        }
        click.PointerReleased += (_, e) => { if (e.InitialPressMouseButton == MouseButton.Left) Activate(); };
        // An animated cover (GIF, animated WebP) plays while the pointer is on the card and goes back to its first frame after (owner 12-17).
        void Hovered(bool on)
        {
            if (!on) StopHoverIn(click);
            else if ((content as Image ?? content.GetLogicalDescendants().OfType<Image>().FirstOrDefault()) is { } cover) builder.Animate(UiBuilder.Hover, cover);
        }
        click.PointerEntered += (_, _) => Hovered(true);
        click.PointerExited += (_, _) => Hovered(false);
        hovers.AddOrUpdate(click, Hovered);
        activators.AddOrUpdate(click, Activate);
        if (item is not null && ReferenceEquals(item, busyItem)) { click.IsEnabled = false; click.Opacity = 0.55; }
        var frame = new LayoutTransformControl { Child = click, LayoutTransform = scale != 1 ? new ScaleTransform(scale, scale) : null };
        var gap = (node["gap"] is { } g ? UiBuilder.Number(g) : 16) * scale;
        if (dock is null)
        {
            var plain = new Border { Child = frame, Margin = new Thickness(0, 0, gap, gap) };
            scopes[plain] = scope;
            return plain;
        }
        var host = new CardDock.Card(frame) { CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 0, gap, gap), Peak = scale < 1 ? CardDock.SmallPeak : CardDock.Peak };
        host.Expanded += up => { scope.SetCell("lifted", up); scope.SetCell("compact", scale < 1 && !up); };
        scopes[host] = scope;
        return host;
    }

    internal async Task BusyWhileAsync(Control? from, Task download)
    {
        downloading = true;
        var drawnFrom = from;
        busyItem = items.FirstOrDefault(i => i is not null && FromItem(i, from));
        if (drawnFrom is not null) { drawnFrom.IsEnabled = false; drawnFrom.Opacity = 0.55; }
        try { await download; }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or InvalidOperationException) { }
        finally
        {
            downloading = false;
            busyItem = null;
            if (drawnFrom is not null) { drawnFrom.IsEnabled = true; drawnFrom.Opacity = 1; }
        }
    }

    private bool FromItem(JsonNode item, Control? from) => from is not null && panel.Drawn.TryGetValue(items.IndexOf(item), out var host) && host.GetVisualDescendants().Contains(from);
}
