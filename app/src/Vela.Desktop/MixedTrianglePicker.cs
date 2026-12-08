using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
namespace Vela.Desktop;

// Three source vertices, barycentric picking, source-colour gradient, pointer capture and minimum component shares. A schematic
// selector: native preview remains the authority for the estimated recipe colour.
internal sealed class MixedTrianglePicker : Control
{
    private int[] weights = [33, 33, 34];
    private Color a = Colors.Gray, b = Colors.Gray, c = Colors.Gray;
    private WriteableBitmap? bitmap;
    private bool dragging;
    public int MinimumPercent { get; set; } = 10;
    public int[] Weights => [.. weights];
    public event Action? Changed;

    public MixedTrianglePicker()
    {
        Width = Height = 160; HorizontalAlignment = HorizontalAlignment.Left;
        Focusable = true; Cursor = new Cursor(StandardCursorType.Cross);
        Avalonia.Automation.AutomationProperties.SetName(this, LocalText.Get("Mixing Ratio"));
    }

    public void SetWeights(IReadOnlyList<int> values)
    {
        if (values.Count != 3 || values.Any(w => w is < 0 or > 100) || values.Sum() != 100)
            throw new ArgumentException("Three component percentages must sum to 100.");
        if (weights.SequenceEqual(values)) return;
        weights = values.ToArray(); InvalidateVisual();
    }

    public void SetColors(Color first, Color second, Color third)
    {
        if ((a, b, c) == (first, second, third)) return;
        (a, b, c) = (first, second, third);
        bitmap?.Dispose(); bitmap = null; InvalidateVisual();
    }

    private (Point A, Point B, Point C) Vertices()
    {
        var side = Math.Max(1, Math.Min(Bounds.Width, Bounds.Height) - 6);
        var height = side * Math.Sqrt(3) / 2;
        var top = (Bounds.Height - height) / 2;
        return (new(Bounds.Width / 2, top), new((Bounds.Width - side) / 2, top + height),
            new((Bounds.Width + side) / 2, top + height));
    }

    private static (double A, double B, double C) Barycentric(Point point, (Point A, Point B, Point C) v)
    {
        var first = (v.B.Y - point.Y) / (v.B.Y - v.A.Y);
        var second = (v.C.X - point.X - first * (v.C.X - v.A.X)) / (v.C.X - v.B.X);
        return (first, second, 1 - first - second);
    }

    private Point Selection((Point A, Point B, Point C) v) =>
        new((weights[0] * v.A.X + weights[1] * v.B.X + weights[2] * v.C.X) / 100,
            (weights[0] * v.A.Y + weights[1] * v.B.Y + weights[2] * v.C.Y) / 100);

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Bounds.Width <= 6 || Bounds.Height <= 6) return;
        var v = Vertices();
        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        var size = new PixelSize((int)Math.Ceiling(Bounds.Width * scale), (int)Math.Ceiling(Bounds.Height * scale));
        if (bitmap is null || bitmap.PixelSize != size)
        {
            bitmap?.Dispose(); bitmap = CreateGradient(size, scale, v);
        }
        // Avalonia 11.3.9 Bitmap.Draw forwards the source rectangle in pixels. The two-argument
        // DrawImage overload uses bitmap.Size (DIPs), which crops and enlarges a high-DPI bitmap.
        context.DrawImage(bitmap, new Rect(0, 0, bitmap.PixelSize.Width, bitmap.PixelSize.Height), new Rect(Bounds.Size));
        var outline = new StreamGeometry();
        using (var path = outline.Open()) { path.BeginFigure(v.A, false); path.LineTo(v.B); path.LineTo(v.C); path.EndFigure(true); }
        var border = new Pen(ThemePalette.Brush("#D9D9D9"));
        context.DrawGeometry(null, border, outline);
        context.DrawEllipse(new SolidColorBrush(a), border, v.A, 3, 3);
        context.DrawEllipse(new SolidColorBrush(b), border, v.B, 3, 3);
        context.DrawEllipse(new SolidColorBrush(c), border, v.C, 3, 3);
        context.DrawEllipse(null, new Pen(ThemePalette.Brush("#808080"), 2), Selection(v), 5, 5);
        context.DrawEllipse(null, new Pen(Brushes.White), Selection(v), 5, 5);
        if (IsKeyboardFocusWithin)
            context.DrawRectangle(null, new Pen(ShellStyles.Accent), new Rect(Bounds.Size).Deflate(.5));
    }

    private WriteableBitmap CreateGradient(PixelSize size, double scale, (Point A, Point B, Point C) vertices)
    {
        var pixels = new byte[size.Width * size.Height * 4];
        for (var y = 0; y < size.Height; y++) for (var x = 0; x < size.Width; x++)
        {
            var (wa, wb, wc) = Barycentric(new Point(x / scale, y / scale), vertices);
            if (wa < -.001 || wb < -.001 || wc < -.001) continue;
            var offset = (y * size.Width + x) * 4;
            pixels[offset] = (byte)Math.Clamp((int)(a.B * wa + b.B * wb + c.B * wc), 0, 255);
            pixels[offset + 1] = (byte)Math.Clamp((int)(a.G * wa + b.G * wb + c.G * wc), 0, 255);
            pixels[offset + 2] = (byte)Math.Clamp((int)(a.R * wa + b.R * wb + c.R * wc), 0, 255);
            pixels[offset + 3] = 255;
        }
        var result = new WriteableBitmap(size, new Vector(96 * scale, 96 * scale), PixelFormat.Bgra8888, AlphaFormat.Unpremul);
        using var locked = result.Lock();
        for (var y = 0; y < size.Height; y++)
            System.Runtime.InteropServices.Marshal.Copy(pixels, y * size.Width * 4, locked.Address + y * locked.RowBytes, size.Width * 4);
        return result;
    }

    private void Pick(Point point)
    {
        var (wa, wb, wc) = Barycentric(point, Vertices());
        var minimum = Math.Clamp(MinimumPercent, 1, 33);
        var floor = minimum / 100.0;
        // Follow Lix's clamp/renormalize interaction. Resolve integer rounding once at the UI boundary
        // so the marker, percentage legend and serialized recipe always share an exact 100% total.
        for (var i = 0; i < 4; i++)
        {
            wa = Math.Clamp(wa, floor, 1 - floor); wb = Math.Clamp(wb, floor, 1 - floor); wc = Math.Clamp(wc, floor, 1 - floor);
            var total = wa + wb + wc; wa /= total; wb /= total; wc /= total;
        }
        var first = Math.Clamp((int)Math.Round(wa * 100), minimum, 100 - 2 * minimum);
        var second = Math.Clamp((int)Math.Round(wb * 100), minimum, 100 - first - minimum);
        var next = new[] { first, second, 100 - first - second };
        if (weights.SequenceEqual(next)) return;
        SetWeights(next); Changed?.Invoke();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e); if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        Focus(); dragging = true; e.Pointer.Capture(this); Pick(e.GetPosition(this)); e.Handled = true;
    }
    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e); if (dragging) { Pick(e.GetPosition(this)); e.Handled = true; }
    }
    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e); if (!dragging) return;
        Pick(e.GetPosition(this)); dragging = false; e.Pointer.Capture(null); e.Handled = true;
    }
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e) { dragging = false; base.OnPointerCaptureLost(e); }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e); var point = Selection(Vertices()); var step = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 10 : 1;
        switch (e.Key)
        {
            case Key.Left: Pick(new Point(point.X - step, point.Y)); break;
            case Key.Right: Pick(new Point(point.X + step, point.Y)); break;
            case Key.Up: Pick(new Point(point.X, point.Y - step)); break;
            case Key.Down: Pick(new Point(point.X, point.Y + step)); break;
            case Key.Home: SetWeights([33, 33, 34]); Changed?.Invoke(); break;
            default: return;
        }
        e.Handled = true;
    }
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        bitmap?.Dispose(); bitmap = null; base.OnDetachedFromVisualTree(e);
    }
}
