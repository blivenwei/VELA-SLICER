using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
namespace Vela.Desktop;

// Native preview supplies every mixed-colour stop; this control only displays and picks ratios (absolute pointer position and
// pointer capture, as Lix).
internal sealed class MixedRatioTrack : Control
{
    private double value = 50;
    private bool dragging;
    public double Minimum { get; set; }
    public double Maximum { get; set; } = 100;
    public event Action<double>? Changed;
    public Color SourceA { get; set; } = Colors.Gray;
    public Color SourceB { get; set; } = Colors.Gray;
    public IBrush? TrackBrush { get; set; }
    public double Value { get => value; set { this.value = Math.Clamp(value, Minimum, Maximum); InvalidateVisual(); } }
    public MixedRatioTrack()
    {
        Height = 32; MinHeight = 32; Focusable = true; Cursor = new Cursor(StandardCursorType.SizeWestEast);
        Avalonia.Automation.AutomationProperties.SetName(this, LocalText.Get("B proportion (%)"));
    }
    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var rect = new Rect(1, 4, Math.Max(0, Bounds.Width - 2), Math.Max(0, Bounds.Height - 8));
        if (rect.Width <= 4 || rect.Height <= 0) return;
        var brush = TrackBrush ?? new LinearGradientBrush {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
            GradientStops = new GradientStops { new GradientStop(SourceA, 0), new GradientStop(SourceB, 1) } };
        context.DrawRectangle(brush, new Pen(ThemePalette.Brush("#E7E8EA")), rect, 4, 4);
        var x = Math.Clamp(rect.X + rect.Width * value / 100, 4, Bounds.Width - 4);
        context.DrawRectangle(Brush.Parse("#22000000"), null, new Rect(x - 4, 1, 9, Bounds.Height - 1), 2, 2);
        context.DrawRectangle(Brushes.White, new Pen(ThemePalette.Brush("#A8ADB5")), new Rect(x - 3.5, .5, 7, Bounds.Height - 1), 2, 2);
        if (IsKeyboardFocusWithin) context.DrawRectangle(null, new Pen(ShellStyles.Accent, 2), rect, 4, 4);
    }
    private void Move(double x) { Value = Math.Round((x - 1) * 100 / Math.Max(1, Bounds.Width - 2)); Changed?.Invoke(Value); }
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e); if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        Focus(); dragging = true; e.Pointer.Capture(this); Move(e.GetPosition(this).X); e.Handled = true;
    }
    protected override void OnPointerMoved(PointerEventArgs e) { base.OnPointerMoved(e); if (dragging) { Move(e.GetPosition(this).X); e.Handled = true; } }
    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e); if (!dragging) return;
        Move(e.GetPosition(this).X); dragging = false; e.Pointer.Capture(null); e.Handled = true;
    }
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e) { dragging = false; base.OnPointerCaptureLost(e); }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e); var step = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 10 : 1;
        switch (e.Key) { case Key.Left: case Key.Down: Value -= step; break; case Key.Right: case Key.Up: Value += step; break; case Key.Home: Value = Minimum; break; case Key.End: Value = Maximum; break; default: return; }
        Changed?.Invoke(Value); e.Handled = true;
    }
}

// Schematic 20-segment layer preview, not sliced geometry.
internal sealed class MixedStripePreview : Control
{
    public Color[] Colors { get; set; } = [];
    public int[] Pattern { get; set; } = [];
    public override void Render(DrawingContext context)
    {
        base.Render(context); if (Colors.Length == 0 || Pattern.Length == 0) return;
        var rect = new Rect(Bounds.Size);
        for (var i = 0; i < 20; i++)
        {
            var top = i * rect.Height / 20;
            context.DrawRectangle(new SolidColorBrush(Colors[Math.Clamp(Pattern[i % Pattern.Length], 0, Colors.Length - 1)]), null, new Rect(0, top, rect.Width, (i + 1) * rect.Height / 20 - top));
        }
        context.DrawRectangle(null, new Pen(ThemePalette.Brush("#B4B4B4")), rect.Deflate(.5));
    }
}
