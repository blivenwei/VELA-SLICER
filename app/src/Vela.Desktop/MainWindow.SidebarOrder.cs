using System.Diagnostics;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Avalonia.Threading;
using Vela.Application;
using Vela.Contracts;
namespace Vela.Desktop;

public sealed partial class MainWindow
{
    private static readonly string[] DefaultSidebarOrder = ["Printer", "Filament", "Nozzles", "Process", "Objects"];
    private static readonly DataFormat<string> SidebarCardDragFormat = DataFormat.CreateStringApplicationFormat("Vela.Sidebar.Card");
    private static readonly IBrush SidebarInsertBrush = ShellStyles.Accent;
    private readonly Dictionary<string, SidebarCardRegistration> sidebarCards = new(StringComparer.Ordinal);
    private sealed record SidebarCardRegistration(string Key, Control Card);
    private SidebarLayoutPreferenceStore? sidebarLayoutStore;
    private IReadOnlyList<string>? sidebarOrder;
    private bool sidebarDragHandlersInstalled;
    private bool SidebarCardWasDragged;
    private SidebarCardRegistration? sidebarPressedCard;
    private Point? sidebarPressedAt;
    private Point sidebarGrabPoint;
    private IPointer? sidebarPressedPointer;
    private SidebarCardDragState? sidebarCardDrag;
    private DispatcherTimer? sidebarEdgeScrollTimer;
    private ScrollViewer? sidebarEdgeScrollViewer;
    private Point sidebarPointerInScroll;
    private double sidebarEdgeScrollStep;
    private string? sidebarEdgeScrollToken;

    private sealed class SidebarCardMotion(Control card)
    {
        internal Control Card { get; } = card;
        internal ITransform? OriginalTransform { get; } = card.RenderTransform;
        internal TranslateTransform Translation { get; } = new();
        internal Vector Start;
        internal long Started;
        internal bool Animating;
    }
    private sealed class SidebarCardDragState(SidebarCardRegistration source, TopLevel host, OverlayLayer layer, Canvas overlay,
        RenderTargetBitmap bitmap, Border ghost, Point grab, IReadOnlyList<string> originalOrder, ScrollViewer? scroll)
    {
        internal string Token { get; } = Guid.NewGuid().ToString("N");
        internal SidebarCardRegistration Source { get; } = source;
        internal TopLevel Host { get; } = host;
        internal OverlayLayer Layer { get; } = layer;
        internal Canvas Overlay { get; } = overlay;
        internal RenderTargetBitmap Bitmap { get; } = bitmap;
        internal Border Ghost { get; } = ghost;
        internal Border Insertion { get; } = new() { Height = 3, Background = SidebarInsertBrush, IsHitTestVisible = false };
        internal Point Grab { get; } = grab;
        internal IReadOnlyList<string> OriginalOrder { get; } = originalOrder;
        internal ScrollViewer? Scroll { get; } = scroll;
        internal Vector OriginalScrollOffset { get; } = scroll?.Offset ?? default;
        internal double OriginalOpacity { get; } = source.Card.Opacity;
        internal bool OriginalAllowDrop { get; } = DragDrop.GetAllowDrop(host);
        internal List<SidebarCardMotion> Motions { get; } = [];
        internal CancellationTokenSource Cancel { get; } = new();
        internal EventHandler<DragEventArgs>? HostOver, HostLeave, HostDrop;
        internal EventHandler<VisualTreeAttachmentEventArgs>? SidebarDetached;
        internal DispatcherTimer? MotionTimer;
        internal bool Committed, Completing, Disposed;
    }

    private void BeginSidebarCards()
    {
        sidebarPressedPointer?.Capture(null); sidebarPressedPointer = null;
        sidebarPressedAt = null; sidebarPressedCard = null;
        if (sidebarCardDrag is { } old) ReleaseSidebarCardDrag(old);
        StopSidebarEdgeScroll(); SidebarCardWasDragged = false;
        sidebarCards.Clear(); EnsureSidebarOrder(); InstallSidebarDragHandlers();
    }

    private void AddSidebarCard(string key, Control card)
    {
        if (sidebarCards.ContainsKey(key)) throw new ArgumentException("Duplicate sidebar card key.", nameof(key));
        var registration = new SidebarCardRegistration(key, card);
        sidebarCards.Add(key, registration); sidebar.Children.Add(card);
        card.Focusable = true; AutomationProperties.SetName(card, SidebarCardTitle(key));
        card.AddHandler(PointerPressedEvent, (_, e) =>
        {
            SidebarCardWasDragged = false; sidebarPressedAt = null; sidebarPressedCard = null;
            if (closing || sidebarCardDrag is not null || !e.GetCurrentPoint(card).Properties.IsLeftButtonPressed
                || SidebarInteractiveSource(e.Source, card) || !OnSidebarDragHandle(card, e)) return;
            sidebarPressedCard = registration; sidebarPressedAt = e.GetPosition(sidebar); sidebarGrabPoint = e.GetPosition(card);
            sidebarPressedPointer = e.Pointer;
            // Keep the title's normal release route, including an ordinary click without dragging.
            e.Pointer.Capture(e.Source as IInputElement ?? card);
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        // A click on a spot of the card that takes no focus itself (the object list's header, a label) focuses the card (Avalonia
        // focuses the nearest focusable ancestor), and the sidebar's ScrollViewer then brings the whole card into view: a card taller
        // than the sidebar jumped to its title. Only a keyboard focus (Alt+Up/Down moving the card) brings it into view.
        var focusedByPointer = false;
        card.AddHandler(GotFocusEvent, (_, e) =>
        {
            focusedByPointer = ReferenceEquals(e.Source, card) && e.NavigationMethod == NavigationMethod.Pointer;
            if (focusedByPointer) Dispatcher.UIThread.Post(() => focusedByPointer = false);
        }, RoutingStrategies.Bubble);
        card.AddHandler(RequestBringIntoViewEvent, (_, e) =>
        {
            if (focusedByPointer && ReferenceEquals(e.TargetObject, card)) e.Handled = true;
            focusedByPointer = false;
        }, RoutingStrategies.Bubble);
        card.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (!ReferenceEquals(e.Source, card) || e.KeyModifiers != KeyModifiers.Alt || e.Key is not (Key.Up or Key.Down)
                || sidebarCardDrag is not null || closing) return;
            var visible = CurrentSidebarCards().Where(x => x.Card.IsVisible).ToArray();
            var from = Array.FindIndex(visible, x => x.Key == key); var to = from + (e.Key == Key.Up ? -1 : 1);
            if (from < 0 || to < 0 || to >= visible.Length) return;
            if (MoveSidebarCard(key, visible[to].Key, e.Key == Key.Down)) card.Focus();
            e.Handled = true;
        }, RoutingStrategies.Bubble);
    }

    private void ApplySidebarOrder()
    {
        EnsureSidebarOrder();
        ApplySidebarVisualOrder(sidebarOrder!, animate: false);
    }
    private void ApplySidebarVisualOrder(IReadOnlyList<string> order, bool animate)
    {
        var ordered = order.Where(sidebarCards.ContainsKey).Select(x => sidebarCards[x]).ToList();
        ordered.AddRange(sidebarCards.Values.Where(x => !order.Contains(x.Key, StringComparer.Ordinal)));
        var registered = sidebarCards.Values.Select(x => x.Card).ToHashSet();
        var slots = sidebar.Children.Select((child, index) => (child, index)).Where(x => registered.Contains(x.child)).Select(x => x.index).ToArray();
        if (slots.Select(i => sidebar.Children[i]).SequenceEqual(ordered.Select(x => x.Card))) return;
        var drag = sidebarCardDrag;
        var before = animate && drag is not null ? drag.Motions.ToDictionary(x => x.Card, x => x.Card.TranslatePoint(default, sidebar) ?? x.Card.Bounds.Position) : null;
        foreach (var item in sidebarCards.Values) sidebar.Children.Remove(item.Card);
        for (var i = 0; i < Math.Min(slots.Length, ordered.Count); i++) sidebar.Children.Insert(slots[i], ordered[i].Card);
        if (before is null || drag is null) return;
        sidebar.UpdateLayout();
        foreach (var motion in drag.Motions)
        {
            if (ReferenceEquals(motion.Card, drag.Source.Card)) continue;
            var offset = before[motion.Card] - motion.Card.Bounds.Position;
            motion.Start = new Vector(offset.X, offset.Y); motion.Started = Stopwatch.GetTimestamp(); motion.Animating = true;
            motion.Translation.X = offset.X; motion.Translation.Y = offset.Y;
        }
        if (drag.MotionTimer is null)
        {
            drag.MotionTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            drag.MotionTimer.Tick += (_, _) => AnimateSidebarCards(drag);
        }
        if (!drag.MotionTimer.IsEnabled) drag.MotionTimer.Start();
    }
    private void AnimateSidebarCards(SidebarCardDragState drag)
    {
        if (!SidebarDragIsCurrent(drag)) { drag.MotionTimer?.Stop(); return; }
        var moving = false;
        foreach (var motion in drag.Motions.Where(x => x.Animating))
        {
            var progress = Math.Clamp(Stopwatch.GetElapsedTime(motion.Started).TotalMilliseconds / 190, 0, 1);
            var remaining = Math.Pow(1 - progress, 3);
            motion.Translation.X = motion.Start.X * remaining; motion.Translation.Y = motion.Start.Y * remaining;
            motion.Animating = progress < 1; moving |= motion.Animating;
        }
        if (!moving) drag.MotionTimer?.Stop();
    }

    private void EnsureSidebarOrder()
    {
        if (sidebarOrder is not null) return;
        sidebarLayoutStore ??= new(Path.Combine(DataRoot.Root, "sidebar-layout.json"));
        var loaded = sidebarLayoutStore.Load();
        sidebarOrder = (loaded.Value ?? []).Where(x => DefaultSidebarOrder.Contains(x, StringComparer.Ordinal))
            .Concat(DefaultSidebarOrder).Distinct(StringComparer.Ordinal).ToArray();
        if (!loaded.IsSuccess) status.Text = loaded.ErrorCode + ": " + loaded.Message;
    }
    private List<SidebarCardRegistration> CurrentSidebarCards()
    {
        var byControl = sidebarCards.Values.ToDictionary(x => x.Card);
        return sidebar.Children.Where(byControl.ContainsKey).Select(x => byControl[x]).ToList();
    }

    private void InstallSidebarDragHandlers()
    {
        if (sidebarDragHandlersInstalled) return;
        sidebarDragHandlersInstalled = true; DragDrop.SetAllowDrop(sidebar, true);
        sidebar.AddHandler(PointerReleasedEvent, (_, _) =>
        {
            sidebarPressedPointer?.Capture(null); sidebarPressedPointer = null;
            sidebarPressedAt = null; sidebarPressedCard = null;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        sidebar.AddHandler(PointerMovedEvent, async (_, e) =>
        {
            if (closing || sidebarCardDrag is not null || sidebarPressedAt is not { } start || sidebarPressedCard is not { } source) return;
            if (!e.GetCurrentPoint(sidebar).Properties.IsLeftButtonPressed) { sidebarPressedAt = null; sidebarPressedCard = null; return; }
            var delta = e.GetPosition(sidebar) - start;
            if (delta.X * delta.X + delta.Y * delta.Y < 36) return;
            sidebarPressedAt = null; sidebarPressedCard = null; SidebarCardWasDragged = true;
            if (!sidebarCards.TryGetValue(source.Key, out var current) || !ReferenceEquals(current, source)) return;
            SidebarCardDragState? drag = null;
            try
            {
                drag = CreateSidebarCardDrag(source, sidebarGrabPoint);
                e.Pointer.Capture(null); sidebarPressedPointer = null; e.Handled = true;
                MoveSidebarGhost(drag, e.GetPosition(drag.Overlay));
                var data = new DataTransfer(); data.Add(DataTransferItem.Create(SidebarCardDragFormat, drag.Token));
                await DragDrop.DoDragDropAsync(e, data, DragDropEffects.Move);
                if (SidebarDragIsCurrent(drag)) await FinishSidebarCardDragAsync(drag);
            }
            catch (Exception ex)
            {
                if (!closing) status.Text = ErrorCode.InternalError + ": " + ex.Message;
                if (drag is not null && SidebarDragIsCurrent(drag))
                {
                    // A successful atomic publication remains committed even if later visual cleanup fails.
                    try { await FinishSidebarCardDragAsync(drag); }
                    catch (OperationCanceledException) { }
                }
            }
            finally
            {
                if (drag is not null) ReleaseSidebarCardDrag(drag);
                if (sidebarCards.TryGetValue(source.Key, out var registered) && ReferenceEquals(registered, source))
                { sidebarPressedPointer?.Capture(null); sidebarPressedPointer = null; }
            }
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        sidebar.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            if (!TrySidebarDrag(e, out var drag)) return;
            UpdateSidebarEdgeScroll(e, drag);
            var target = SidebarDropTarget(e.GetPosition(sidebar), drag);
            if (target is { } slot) PreviewSidebarCardSlot(drag, slot.Card.Key, slot.After);
            ShowSidebarInsertion(drag, target is not null);
            e.DragEffects = target is not null ? DragDropEffects.Move : DragDropEffects.None; e.Handled = true;
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        sidebar.AddHandler(DragDrop.DragLeaveEvent, (_, e) =>
        {
            if (!TrySidebarDrag(e, out var drag)) return;
            if (!SidebarPointerInViewport(e.GetPosition(sidebar)))
            { StopSidebarEdgeScroll(); drag.Insertion.IsVisible = false; }
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        sidebar.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            if (!TrySidebarDrag(e, out var drag)) return;
            StopSidebarEdgeScroll();
            var target = SidebarDropTarget(e.GetPosition(sidebar), drag);
            if (target is { } slot)
            {
                PreviewSidebarCardSlot(drag, slot.Card.Key, slot.After);
                drag.Committed = CommitSidebarCardPreview(drag);
            }
            drag.Insertion.IsVisible = false;
            e.DragEffects = drag.Committed ? DragDropEffects.Move : DragDropEffects.None; e.Handled = true;
        }, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private SidebarCardDragState CreateSidebarCardDrag(SidebarCardRegistration source, Point grab)
    {
        var host = TopLevel.GetTopLevel(sidebar) ?? throw new InvalidOperationException("The sidebar has no visual host.");
        var layer = OverlayLayer.GetOverlayLayer(sidebar) ?? throw new InvalidOperationException("The sidebar has no overlay layer.");
        var size = source.Card.Bounds.Size;
        if (size.Width <= 0 || size.Height <= 0) throw new InvalidOperationException("The sidebar card has no rendered size.");
        var scale = Math.Min(host.RenderScaling, 8192 / Math.Max(size.Width, size.Height));
        var bitmap = new RenderTargetBitmap(new PixelSize(Math.Max(1, (int)Math.Ceiling(size.Width * scale)), Math.Max(1, (int)Math.Ceiling(size.Height * scale))), new Vector(96 * scale, 96 * scale));
        try { bitmap.Render(source.Card); }
        catch { bitmap.Dispose(); throw; }
        var overlay = new Canvas { Width = layer.Bounds.Width, Height = layer.Bounds.Height, IsHitTestVisible = false, ClipToBounds = false };
        var ghost = new Border { Width = size.Width, Height = size.Height, IsHitTestVisible = false, Opacity = .94,
            Child = new Image { Source = bitmap, Stretch = Stretch.Fill } };
        var drag = new SidebarCardDragState(source, host, layer, overlay, bitmap, ghost, grab,
            CurrentSidebarCards().Select(x => x.Key).ToArray(), sidebar.GetVisualAncestors().OfType<ScrollViewer>().FirstOrDefault());
        sidebarCardDrag = drag;
        try
        {
            overlay.Children.Add(drag.Insertion); overlay.Children.Add(ghost); layer.Children.Add(overlay);
            drag.Insertion.IsVisible = false;
            foreach (var item in sidebarCards.Values)
            {
                var motion = new SidebarCardMotion(item.Card); drag.Motions.Add(motion); item.Card.RenderTransform = motion.Translation;
            }
            source.Card.Opacity = 0;
            DragDrop.SetAllowDrop(host, true);
            drag.HostOver = (_, e) =>
            {
                if (!TrySidebarDrag(e, out var active) || !ReferenceEquals(active, drag)) return;
                MoveSidebarGhost(drag, e.GetPosition(overlay));
                if (!SidebarPointerInViewport(e.GetPosition(sidebar)))
                { StopSidebarEdgeScroll(); drag.Insertion.IsVisible = false; e.DragEffects = DragDropEffects.None; e.Handled = true; }
            };
            drag.HostLeave = (_, e) =>
            {
                if (!TrySidebarDrag(e, out var active) || !ReferenceEquals(active, drag)) return;
                if (!new Rect(host.Bounds.Size).Contains(e.GetPosition(host)))
                { StopSidebarEdgeScroll(); drag.Insertion.IsVisible = false; }
            };
            drag.HostDrop = (_, e) =>
            {
                if (!TrySidebarDrag(e, out var active) || !ReferenceEquals(active, drag) || e.Handled) return;
                // Releasing outside a valid sidebar slot is cancellation, including other tabs or the viewport.
                StopSidebarEdgeScroll(); drag.Insertion.IsVisible = false; e.DragEffects = DragDropEffects.None; e.Handled = true;
            };
            drag.SidebarDetached = (_, _) => ReleaseSidebarCardDrag(drag);
            sidebar.DetachedFromVisualTree += drag.SidebarDetached;
            host.AddHandler(DragDrop.DragOverEvent, drag.HostOver, RoutingStrategies.Bubble, handledEventsToo: true);
            host.AddHandler(DragDrop.DragLeaveEvent, drag.HostLeave, RoutingStrategies.Bubble, handledEventsToo: true);
            host.AddHandler(DragDrop.DropEvent, drag.HostDrop, RoutingStrategies.Bubble, handledEventsToo: true);
            return drag;
        }
        catch { ReleaseSidebarCardDrag(drag); throw; }
    }
    private bool SidebarDragIsCurrent(SidebarCardDragState drag) => !closing && !drag.Disposed && ReferenceEquals(sidebarCardDrag, drag)
        && sidebarCards.TryGetValue(drag.Source.Key, out var source) && ReferenceEquals(source, drag.Source)
        && ReferenceEquals(TopLevel.GetTopLevel(sidebar), drag.Host);
    private bool TrySidebarDrag(DragEventArgs e, out SidebarCardDragState drag)
    {
        drag = sidebarCardDrag!;
        return drag is not null && !drag.Completing && SidebarDragIsCurrent(drag) && e.DataTransfer.TryGetValue(SidebarCardDragFormat) == drag.Token;
    }
    private bool SidebarPointerInViewport(Point position)
    {
        if (!new Rect(sidebar.Bounds.Size).Contains(position)) return false;
        var scroll = sidebar.GetVisualAncestors().OfType<ScrollViewer>().FirstOrDefault();
        return scroll is null || sidebar.TranslatePoint(position, scroll) is { } point && new Rect(scroll.Bounds.Size).Contains(point);
    }
    private (SidebarCardRegistration Card, bool After)? SidebarDropTarget(Point position, SidebarCardDragState drag)
    {
        if (!SidebarPointerInViewport(position)) return null;
        var visible = CurrentSidebarCards().Where(x => x.Card.IsVisible && x.Card.Bounds.Height > 0).ToArray();
        if (visible.Length == 0) return null;
        var sourceIndex = Array.FindIndex(visible, x => x.Key == drag.Source.Key);
        if (sourceIndex >= 0 && drag.Source.Card.Bounds.Contains(position))
            return sourceIndex + 1 < visible.Length ? (visible[sourceIndex + 1], false) : (visible[sourceIndex], true);
        foreach (var card in visible)
            if (card.Key != drag.Source.Key && position.Y < card.Card.Bounds.Center.Y) return (card, false);
        var last = visible.LastOrDefault(x => x.Key != drag.Source.Key);
        return last is null ? (drag.Source, true) : (last, true);
    }
    private void PreviewSidebarCardSlot(SidebarCardDragState drag, string anchor, bool after)
    {
        if (!SidebarDragIsCurrent(drag) || drag.Source.Key == anchor) return;
        var keys = CurrentSidebarCards().Select(x => x.Key).ToList();
        keys.Remove(drag.Source.Key); var index = keys.IndexOf(anchor); if (index < 0) return;
        keys.Insert(index + (after ? 1 : 0), drag.Source.Key);
        ApplySidebarVisualOrder(keys, animate: true);
    }
    private void MoveSidebarGhost(SidebarCardDragState drag, Point pointer)
    {
        if (drag.Disposed || drag.Completing) return;
        Canvas.SetLeft(drag.Ghost, pointer.X - drag.Grab.X); Canvas.SetTop(drag.Ghost, pointer.Y - drag.Grab.Y);
    }
    private void ShowSidebarInsertion(SidebarCardDragState drag, bool valid)
    {
        drag.Insertion.IsVisible = valid;
        if (!valid || drag.Source.Card.TranslatePoint(default, drag.Overlay) is not { } point) return;
        drag.Insertion.Width = drag.Source.Card.Bounds.Width;
        Canvas.SetLeft(drag.Insertion, point.X); Canvas.SetTop(drag.Insertion, point.Y);
    }
    private bool CommitSidebarCardPreview(SidebarCardDragState drag)
    {
        EnsureSidebarOrder();
        var preview = CurrentSidebarCards().Select(x => x.Key).ToArray();
        // Keep absent sections in their original slots, so a temporarily unavailable section retains its preference.
        var visible = preview.ToHashSet(StringComparer.Ordinal); var queue = new Queue<string>(preview);
        var proposed = sidebarOrder!.Select(x => visible.Contains(x) ? queue.Dequeue() : x).ToList();
        proposed.AddRange(queue);
        if (!proposed.SequenceEqual(sidebarOrder!))
        {
            var saved = sidebarLayoutStore!.Save(proposed);
            if (!saved.IsSuccess) { status.Text = saved.ErrorCode + ": " + saved.Message; return false; }
            sidebarOrder = proposed;
        }
        AnnounceSidebarCardPosition(drag.Source.Key);
        return true;
    }
    private async Task FinishSidebarCardDragAsync(SidebarCardDragState drag)
    {
        if (!SidebarDragIsCurrent(drag)) return;
        drag.Completing = true; StopSidebarEdgeScroll(); drag.Insertion.IsVisible = false;
        if (!drag.Committed)
        {
            ApplySidebarVisualOrder(drag.OriginalOrder, animate: true);
            if (drag.Scroll is { } scroll) scroll.Offset = drag.OriginalScrollOffset;
        }
        sidebar.UpdateLayout();
        if (drag.Source.Card.TranslatePoint(default, drag.Overlay) is not { } destination) return;
        drag.Ghost.Transitions = new Transitions
        {
            new DoubleTransition { Property = Canvas.LeftProperty, Duration = TimeSpan.FromMilliseconds(220), Easing = new CubicEaseOut() },
            new DoubleTransition { Property = Canvas.TopProperty, Duration = TimeSpan.FromMilliseconds(220), Easing = new CubicEaseOut() },
        };
        Canvas.SetLeft(drag.Ghost, destination.X); Canvas.SetTop(drag.Ghost, destination.Y);
        try { await Task.Delay(220, drag.Cancel.Token); }
        catch (OperationCanceledException) { }
    }
    private void ReleaseSidebarCardDrag(SidebarCardDragState drag)
    {
        if (drag.Disposed) return;
        // Detaching a project tab can finish the drag without the normal return animation: roll back its unsaved placeholder order first.
        if (!drag.Committed && ReferenceEquals(sidebarCardDrag, drag)
            && sidebarCards.TryGetValue(drag.Source.Key, out var registered) && ReferenceEquals(registered, drag.Source))
        {
            ApplySidebarVisualOrder(drag.OriginalOrder, animate: false);
            if (drag.Scroll is { } scroll) scroll.Offset = drag.OriginalScrollOffset;
        }
        drag.Disposed = true; drag.Cancel.Cancel(); drag.MotionTimer?.Stop();
        if (ReferenceEquals(sidebarCardDrag, drag)) { StopSidebarEdgeScroll(); sidebarCardDrag = null; }
        if (drag.SidebarDetached is { } detached) sidebar.DetachedFromVisualTree -= detached;
        if (drag.HostOver is { } over) drag.Host.RemoveHandler(DragDrop.DragOverEvent, over);
        if (drag.HostLeave is { } leave) drag.Host.RemoveHandler(DragDrop.DragLeaveEvent, leave);
        if (drag.HostDrop is { } drop) drag.Host.RemoveHandler(DragDrop.DropEvent, drop);
        DragDrop.SetAllowDrop(drag.Host, drag.OriginalAllowDrop);
        foreach (var motion in drag.Motions)
        {
            motion.Animating = false; motion.Translation.X = 0; motion.Translation.Y = 0;
            if (ReferenceEquals(motion.Card.RenderTransform, motion.Translation)) motion.Card.RenderTransform = motion.OriginalTransform;
        }
        drag.Source.Card.Opacity = drag.OriginalOpacity;
        drag.Ghost.Transitions = null; drag.Layer.Children.Remove(drag.Overlay); drag.Overlay.Children.Clear();
        if (drag.Ghost.Child is Image image) image.Source = null;
        drag.Bitmap.Dispose(); drag.Cancel.Dispose();
    }

    private void UpdateSidebarEdgeScroll(DragEventArgs e, SidebarCardDragState drag)
    {
        var scroll = drag.Scroll;
        if (scroll is null || scroll.Viewport.Height <= 0 || scroll.Extent.Height <= scroll.Viewport.Height)
        { StopSidebarEdgeScroll(); return; }
        var point = e.GetPosition(scroll);
        if (!new Rect(scroll.Bounds.Size).Contains(point)) { StopSidebarEdgeScroll(); return; }
        var edge = Math.Min(44, scroll.Bounds.Height / 3);
        var distance = point.Y < edge ? point.Y - edge : point.Y > scroll.Bounds.Height - edge ? point.Y - (scroll.Bounds.Height - edge) : 0;
        if (distance == 0 || edge <= 0) { StopSidebarEdgeScroll(); return; }
        sidebarEdgeScrollViewer = scroll; sidebarPointerInScroll = point; sidebarEdgeScrollToken = drag.Token;
        sidebarEdgeScrollStep = Math.Sign(distance) * (2 + 18 * Math.Min(1, Math.Abs(distance) / edge));
        if (sidebarEdgeScrollTimer is null)
        {
            sidebarEdgeScrollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
            sidebarEdgeScrollTimer.Tick += (_, _) => ScrollSidebarDragEdge();
        }
        if (!sidebarEdgeScrollTimer.IsEnabled) sidebarEdgeScrollTimer.Start();
    }
    private void ScrollSidebarDragEdge()
    {
        if (sidebarCardDrag is not { } drag || drag.Completing || sidebarEdgeScrollToken != drag.Token || !SidebarDragIsCurrent(drag)
            || sidebarEdgeScrollViewer is not { } scroll || !sidebar.GetVisualAncestors().Contains(scroll))
        { StopSidebarEdgeScroll(); return; }
        var maximum = Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height);
        var offset = Math.Clamp(scroll.Offset.Y + sidebarEdgeScrollStep, 0, maximum);
        if (Math.Abs(offset - scroll.Offset.Y) < .01) { StopSidebarEdgeScroll(); return; }
        scroll.Offset = new Vector(scroll.Offset.X, offset); sidebar.UpdateLayout();
        if (scroll.TranslatePoint(sidebarPointerInScroll, sidebar) is not { } position) return;
        var target = SidebarDropTarget(position, drag);
        if (target is { } slot) PreviewSidebarCardSlot(drag, slot.Card.Key, slot.After);
        ShowSidebarInsertion(drag, target is not null);
        if (scroll.TranslatePoint(sidebarPointerInScroll, drag.Overlay) is { } overlayPoint) MoveSidebarGhost(drag, overlayPoint);
    }
    private void StopSidebarEdgeScroll()
    {
        sidebarEdgeScrollTimer?.Stop(); sidebarEdgeScrollViewer = null; sidebarEdgeScrollToken = null; sidebarEdgeScrollStep = 0;
    }

    private bool MoveSidebarCard(string key, string anchor, bool after)
    {
        EnsureSidebarOrder();
        if (key == anchor) return true;
        if (!sidebarCards.ContainsKey(key) || !sidebarCards.ContainsKey(anchor)) return false;
        var proposed = sidebarOrder!.Concat(sidebarCards.Keys).Distinct(StringComparer.Ordinal).ToList();
        proposed.Remove(key); var index = proposed.IndexOf(anchor); if (index < 0) return false;
        proposed.Insert(index + (after ? 1 : 0), key);
        if (proposed.SequenceEqual(sidebarOrder!)) return true;
        var saved = sidebarLayoutStore!.Save(proposed);
        if (!saved.IsSuccess) { status.Text = saved.ErrorCode + ": " + saved.Message; return false; }
        sidebarOrder = proposed; ApplySidebarOrder(); AnnounceSidebarCardPosition(key); return true;
    }
    private void AnnounceSidebarCardPosition(string key)
    {
        var message = SidebarCardTitle(key) + " → " + (CurrentSidebarCards().FindIndex(x => x.Key == key) + 1);
        status.Text = message; AutomationProperties.SetItemStatus(sidebarCards[key].Card, message);
    }
    private static bool SidebarInteractiveSource(object? source, Control card)
    {
        for (var visual = source as Visual; visual is not null && !ReferenceEquals(visual, card); visual = visual.GetVisualParent())
        {
            if (visual is TabControl or ScrollViewer) continue;
            if (visual is Button or TextBox or TabItem or SelectingItemsControl or RangeBase or ToggleSwitch or Spinner or Calendar or DatePicker or TimePicker
                || visual is Control { Focusable: true }) return true;
        }
        return false;
    }
    // A card is dragged only by its title (header icon and caption), not by any blank spot of the card.
    internal const string SidebarDragHandleClass = "sidebar-drag-handle";
    internal string? SidebarPressedCardKey => sidebarPressedCard?.Key;
    private static bool OnSidebarDragHandle(Control card, PointerEventArgs e) => card.GetLogicalDescendants().OfType<Control>()
        .Where(x => x.Classes.Contains(SidebarDragHandleClass) && x.IsEffectivelyVisible)
        .Any(x => new Rect(x.Bounds.Size).Contains(e.GetPosition(x)));
    private static string SidebarCardTitle(string key) => LocalText.Get(key switch
    { "Filament" => "Filament Management", "Nozzles" => "Nozzle settings", "Objects" => "Objects", _ => key });
}
