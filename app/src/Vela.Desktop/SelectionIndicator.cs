using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace Vela.Desktop;

internal sealed class SelectionIndicator : Control
{
    private readonly Control host;
    private readonly IBrush brush;
    private readonly bool liquid, topLine, pill;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private Control? target;
    private Window? window;
    private Rect current, start, destination;
    private long started;
    private bool positioned, movingRight;
    private bool bringIntoView;
    private readonly double duration, inset;

    /// <param name="inset">The space a filled mark leaves inside its target; 0 where the track around the targets has the gap.</param>
    internal SelectionIndicator(Control host, IBrush brush, bool liquid = false, bool topLine = false, bool pill = false, double inset = 2)
    {
        this.host = host; this.brush = brush; this.liquid = liquid; this.topLine = topLine; this.pill = pill; this.inset = inset;
        duration = liquid ? 260 : 180;
        IsHitTestVisible = false;
        timer.Tick += (_, _) => Advance();
        AttachedToVisualTree += (_, _) =>
        {
            host.LayoutUpdated += LayoutChanged;
            window = TopLevel.GetTopLevel(this) as Window;
            if (window is not null) { window.Deactivated += WindowDeactivated; window.Activated += WindowActivated; }
            UiMotionSettings.Changed += MotionChanged;
            MeasureTarget(false);
        };
        DetachedFromVisualTree += (_, _) =>
        {
            timer.Stop(); host.LayoutUpdated -= LayoutChanged;
            if (window is not null) { window.Deactivated -= WindowDeactivated; window.Activated -= WindowActivated; }
            UiMotionSettings.Changed -= MotionChanged; window = null;
            if (positioned) current = destination;
        };
    }

    internal void Select(Control? control, bool scrollIntoView = false)
    {
        bringIntoView |= scrollIntoView;
        target = control;
        if (control is null) { timer.Stop(); positioned = false; InvalidateVisual(); return; }
        MeasureTarget(true);
    }
    private bool CanAnimate => UiMotionSettings.Enabled && IsEffectivelyVisible && window is { IsActive: true };
    private void LayoutChanged(object? sender, EventArgs e) => MeasureTarget(true);
    private void WindowDeactivated(object? sender, EventArgs e) => Snap();
    private void WindowActivated(object? sender, EventArgs e) => MeasureTarget(false);
    private void MotionChanged() { if (!UiMotionSettings.Enabled) Snap(); }
    private void MeasureTarget(bool animate)
    {
        if (target is not { IsEffectivelyVisible: true } item || item.Bounds.Width <= 0 || item.Bounds.Height <= 0
            || item.TranslatePoint(default, this) is not { } point) return;
        if (bringIntoView) { bringIntoView = false; item.BringIntoView(); }
        var rect = new Rect(point, item.Bounds.Size);
        if (positioned && Near(rect, destination)) return;
        if (timer.IsEnabled) Advance();
        start = current; destination = rect;
        movingRight = rect.Center.X >= current.Center.X;
        if (!positioned || !animate || !CanAnimate) { positioned = true; Snap(); return; }
        started = Stopwatch.GetTimestamp(); timer.Start();
    }
    private static bool Near(Rect a, Rect b) => Math.Abs(a.X - b.X) < .1 && Math.Abs(a.Y - b.Y) < .1
        && Math.Abs(a.Width - b.Width) < .1 && Math.Abs(a.Height - b.Height) < .1;
    private void Snap()
    {
        timer.Stop(); current = destination; InvalidateVisual();
    }
    private void Advance()
    {
        if (!CanAnimate) { Snap(); return; }
        var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (elapsed >= duration) { Snap(); return; }
        static double Ease(double value) => 1 - Math.Pow(1 - Math.Clamp(value, 0, 1), 3);
        static double Lerp(double a, double b, double p) => a + (b - a) * p;
        var fast = Ease(elapsed / duration);
        var slow = liquid ? Ease((elapsed - 45) / (duration - 45)) : fast;
        var left = Lerp(start.Left, destination.Left, movingRight ? slow : fast);
        var right = Lerp(start.Right, destination.Right, movingRight ? fast : slow);
        current = new Rect(left, Lerp(start.Y, destination.Y, fast), Math.Max(0, right - left), Lerp(start.Height, destination.Height, fast));
        InvalidateVisual();
    }
    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (!positioned || target is not { IsEffectivelyVisible: true }) return;
        if (topLine && target is Border card)
        {
            var accentRect = current.Deflate(1);
            if (accentRect.Width <= 0 || accentRect.Height <= 0) return;
            var leftRadius = Math.Clamp(card.CornerRadius.TopLeft - 1, 0, Math.Min(accentRect.Width / 2, accentRect.Height));
            var rightRadius = Math.Clamp(card.CornerRadius.TopRight - 1, 0, Math.Min(accentRect.Width / 2, accentRect.Height));
            var geometry = new StreamGeometry();
            using (var path = geometry.Open())
            {
                path.BeginFigure(new Point(accentRect.Left, accentRect.Top + leftRadius), false);
                path.ArcTo(new Point(accentRect.Left + leftRadius, accentRect.Top), new Size(leftRadius, leftRadius), 0, false, SweepDirection.Clockwise);
                path.LineTo(new Point(accentRect.Right - rightRadius, accentRect.Top));
                path.ArcTo(new Point(accentRect.Right, accentRect.Top + rightRadius), new Size(rightRadius, rightRadius), 0, false, SweepDirection.Clockwise);
                path.EndFigure(false);
            }
            context.DrawGeometry(null, new Pen(brush, 2), geometry);
            return;
        }
        var rect = liquid || pill ? current.Deflate(inset) : new Rect(current.Left, topLine ? current.Top : current.Bottom - 2, current.Width, 2);
        var radius = liquid || pill ? Math.Min(10, rect.Height / 2) : 1;
        if (rect.Width > 0 && rect.Height > 0) context.DrawRectangle(brush, null, rect, radius, radius);
    }
}
