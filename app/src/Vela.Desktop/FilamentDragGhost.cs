using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
namespace Vela.Desktop;

/// <summary>Visual feedback for filament drags. The overlay never participates in hit testing or owns a mapping. The finishing
/// animations never hold the drag: the mapping is already committed, and a new <see cref="Show(Control, Point, Control)"/> ends a
/// running one at once.</summary>
internal sealed class FilamentDragGhost(Canvas overlay)
{
    /// <summary>The ghost's opacity: the dragged item shows through, semi-transparent, under the pointer.</summary>
    public const double GhostOpacity = 0.65;
    public static readonly TimeSpan Duration = TimeSpan.FromMilliseconds(200);
    private Border? ghost;
    private Border? caption;
    private readonly List<Control> finishing = [];
    private Point origin;

    /// <summary>Animations follow the "Reduce motion" preference and Windows' animation setting (tests force them on).</summary>
    internal Func<bool> MotionEnabled { get; set; } = () => UiMotionSettings.Enabled;
    /// <summary>The last finishing animation: "return", "fly" or "pop", and the ghost's top-left where it ends (tests).</summary>
    internal (string Kind, Point End)? LastFinish { get; private set; }

    public void Show(Control source, Point pointer, Color colour, string label) =>
        Show(source, pointer, new Border { Width = 72, Height = 38, CornerRadius = new CornerRadius(4), Background = new SolidColorBrush(colour),
            BorderBrush = Brushes.White, BorderThickness = new Thickness(1),
            Child = new TextBlock { Text = label, FontSize = 14, FontWeight = FontWeight.Bold, Foreground = ShellStyles.BadgeText(colour),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } });

    /// <summary>A semi-transparent copy of the dragged item (<paramref name="visual"/> must have a fixed Width and Height).
    /// Its home (where it flies back to) is centred on <paramref name="source"/>.</summary>
    public void Show(Control source, Point pointer, Control visual)
    {
        Remove();
        origin = source.TranslatePoint(new Point((source.Bounds.Width - visual.Width) / 2, (source.Bounds.Height - visual.Height) / 2), overlay) ?? pointer;
        ghost = new Border { Name = "FilamentDragGhost", Width = visual.Width, Height = visual.Height, Child = visual,
            Opacity = GhostOpacity, IsHitTestVisible = false };
        Canvas.SetLeft(ghost, origin.X);
        Canvas.SetTop(ghost, origin.Y);
        overlay.Children.Add(ghost);
        Move(pointer);
    }

    public void Move(Point pointer)
    {
        if (ghost is null) return;
        Canvas.SetLeft(ghost, pointer.X - ghost.Width / 2);
        Canvas.SetTop(ghost, pointer.Y - ghost.Height / 2);
        PlaceCaption();
    }

    public void Caption(string? text)
    {
        if (ghost is null || text is null) { RemoveCaption(); return; }
        if (caption?.Child is TextBlock shown && shown.Text == text) return;
        RemoveCaption();
        caption = new Border { Name = "FilamentDragGhostCaption", IsHitTestVisible = false, CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 2),
            Background = ShellStyles.Accent, MaxWidth = 220,
            Child = new TextBlock { Text = text, FontSize = 11, Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap } };
        overlay.Children.Add(caption);
        PlaceCaption();
    }

    private void PlaceCaption()
    {
        if (ghost is null || caption is null) return;
        caption.Measure(Size.Infinity);
        Canvas.SetLeft(caption, Canvas.GetLeft(ghost) + ghost.Width / 2 - caption.DesiredSize.Width / 2);
        Canvas.SetTop(caption, Canvas.GetTop(ghost) + ghost.Height + 4);
    }

    private void RemoveCaption()
    {
        if (caption is not null) overlay.Children.Remove(caption);
        caption = null;
    }

    public void ReturnHome() => Fly(origin, "return");

    public void FlyInto(Rect target)
    {
        if (ghost is null) return;
        Fly(new Point(target.Center.X - ghost.Width / 2, target.Center.Y - ghost.Height / 2), "fly");
    }

    public void Pop()
    {
        if (ghost is not { } popping) return;
        var at = new Point(Canvas.GetLeft(popping), Canvas.GetTop(popping));
        LastFinish = ("pop", at);
        if (!MotionEnabled()) { Remove(); return; }
        Detach(popping);
        const double ring = 44;
        var bubble = new Ellipse { Name = "FilamentDragPop", Width = ring, Height = ring, Stroke = ShellStyles.Accent,
            StrokeThickness = 3, Opacity = 0.9, IsHitTestVisible = false, RenderTransform = TransformOperations.Parse("scale(0.5)") };
        Canvas.SetLeft(bubble, at.X + popping.Width / 2 - ring / 2);
        Canvas.SetTop(bubble, at.Y + popping.Height / 2 - ring / 2);
        overlay.Children.Add(bubble);
        finishing.Add(bubble);
        popping.RenderTransform = TransformOperations.Parse("scale(1)");
        foreach (var part in new Control[] { popping, bubble })
            part.Transitions = [
                new TransformOperationsTransition { Property = Visual.RenderTransformProperty, Duration = Duration, Easing = new CubicEaseOut() },
                new DoubleTransition { Property = Visual.OpacityProperty, Duration = Duration, Easing = new CubicEaseOut() }];
        popping.RenderTransform = TransformOperations.Parse("scale(1.3)"); popping.Opacity = 0;
        bubble.RenderTransform = TransformOperations.Parse("scale(1.8)"); bubble.Opacity = 0;
        Expire(popping, bubble);
    }

    /// <summary>The fly back of <see cref="MainWindow"/>'s recipe drag, awaited there.</summary>
    public async Task ReturnAsync()
    {
        ReturnHome();
        if (finishing.Count > 0) await Task.Delay(Duration);
    }

    public void Remove()
    {
        RemoveCaption();
        foreach (var part in finishing) overlay.Children.Remove(part);
        finishing.Clear();
        if (ghost is null) return;
        overlay.Children.Remove(ghost);
        ghost = null;
    }

    private void Fly(Point end, string kind)
    {
        if (ghost is not { } flying) return;
        LastFinish = (kind, end);
        if (!MotionEnabled()) { Remove(); return; }
        Detach(flying);
        flying.Transitions = [
            new DoubleTransition { Property = Canvas.LeftProperty, Duration = Duration, Easing = new CubicEaseOut() },
            new DoubleTransition { Property = Canvas.TopProperty, Duration = Duration, Easing = new CubicEaseOut() }];
        Canvas.SetLeft(flying, end.X);
        Canvas.SetTop(flying, end.Y);
        Expire(flying);
    }

    private void Detach(Border part) { RemoveCaption(); ghost = null; finishing.Add(part); }

    private void Expire(params Control[] parts) => DispatcherTimer.RunOnce(() =>
    {
        foreach (var part in parts) if (finishing.Remove(part)) overlay.Children.Remove(part);
    }, Duration);
}
