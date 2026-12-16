using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using static Vela.Desktop.Device.DeviceVisuals;

namespace Vela.Desktop.Device;

/// <summary>Bambu Studio's print speed popup (StatusPanel::on_switch_speed with Widgets/StepCtrl, 2.9.2.62): the hint at the top left,
/// a grey bar with one dot per level, the level names under the dots (the shown one in the accent colour) and the step_thumb knob on
/// the selected level. Dragging the knob and releasing picks the level under it; a press elsewhere on the bar moves one level toward
/// the press. Differences: no level is selected (no knob) when the printer runs at a speed between the levels, and a press then picks
/// the nearest level.</summary>
internal sealed class SpeedStepControl : Panel
{
    // StepCtrl: bar 4 px #ACACAC, dots radius 7 #ACACAC, 36 px knob, labels 20 px under the bar centre, hint 20 px above it.
    private const double BarWidth = 4, DotRadius = 7, KnobSize = 36, LabelGap = 14, BandHeight = 60;
    private static readonly IBrush BarBrush = ThemePalette.Brush("#ACACAC"), LabelBrush = ThemePalette.Brush("#6B6B6B"), HintBrush = ThemePalette.Brush("#828280");
    private static readonly IBrush KnobFill = ThemePalette.Brush("#747671"), KnobLine = ThemePalette.Brush("#3B3B3A");
    private static readonly IPen KnobBorder = new Pen(ThemePalette.Brush("#828280"), 1), KnobPen = new Pen(KnobLine, 2, lineCap: PenLineCap.Round);
    private readonly TextBlock hint;
    private readonly Track track;
    private readonly List<TextBlock> labels = [];
    private readonly List<TextBlock> names = [];
    private int selected = -1, dragIndex = -1;
    private double dragOffset;

    public SpeedStepControl(IReadOnlyList<int> levels, int standard, string hintText, string standardName)
    {
        Levels = levels;
        Name = "DeviceSpeedSteps";
        Height = 96;
        Width = 380;
        Background = Brushes.Transparent; // hit-testable everywhere, like the wx control
        track = new Track(this) { IsHitTestVisible = false };
        Children.Add(track);
        hint = new TextBlock { Text = hintText, FontSize = 12, Foreground = HintBrush, Name = "DeviceSpeedStepsHint" };
        Children.Add(hint);
        foreach (int level in levels)
        {
            var label = new TextBlock { Text = level.ToString(CultureInfo.InvariantCulture) + "%", FontSize = 12, Foreground = LabelBrush, Name = "DeviceSpeedLevel_" + level };
            labels.Add(label); Children.Add(label);
            var name = new TextBlock { Text = level == standard ? standardName : "", FontSize = 10, Foreground = HintBrush, IsVisible = level == standard };
            names.Add(name); Children.Add(name);
        }
        UpdateLabels();
    }

    public IReadOnlyList<int> Levels { get; }

    /// <summary>The level the printer runs at (-1: none, the speed is between the levels).</summary>
    public int Selected
    {
        get => selected;
        set
        {
            int v = value < -1 || value >= Levels.Count ? -1 : value;
            if (v == selected) return;
            selected = v;
            UpdateLabels();
            track.InvalidateVisual();
        }
    }

    /// <summary>The level drawn as chosen: the one under the knob while dragging, else <see cref="Selected"/>.</summary>
    public int Shown => dragIndex >= 0 ? dragIndex : selected;

    /// <summary>A level was picked by the user (index into <see cref="Levels"/>); not raised for the level already selected.</summary>
    public event Action<int>? Picked;
    public event Action? ShownChanged;

    /// <summary>StepCtrl::SelectItem: picking the selected level again does nothing.</summary>
    public void Pick(int index)
    {
        if (index < 0 || index >= Levels.Count || index == selected) return;
        Selected = index;
        Picked?.Invoke(index);
    }

    /// <summary>Level whose slot contains <paramref name="x"/> (slots of width/count, as StepCtrl::mouseMove), clamped.</summary>
    public static int IndexAt(double x, double width, int count) =>
        count <= 0 || width <= 0 ? -1 : Math.Clamp((int)Math.Floor(x / (width / count)), 0, count - 1);

    /// <summary>StepCtrl::mouseDown outside the knob: one level toward the press; with no level selected, the level under it.</summary>
    public static int StepToward(double x, double width, int count, int selected)
    {
        if (count <= 0) return -1;
        if (selected < 0) return IndexAt(x, width, count);
        double centre = width / count * (selected + 0.5);
        return x < centre ? Math.Max(0, selected - 1) : Math.Min(count - 1, selected + 1);
    }

    private double CentreY => 42;
    private double ItemWidth => Bounds.Width / Math.Max(1, Levels.Count);
    private double CentreX(int index) => ItemWidth * (index + 0.5);

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var child in Children) child.Measure(Size.Infinity);
        return new Size(Width, Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double item = finalSize.Width / Math.Max(1, Levels.Count);
        track.Arrange(new Rect(finalSize));
        hint.Arrange(new Rect(8, Math.Max(0, CentreY - 20 - hint.DesiredSize.Height), hint.DesiredSize.Width, hint.DesiredSize.Height));
        for (int i = 0; i < labels.Count; i++)
        {
            double cx = item * (i + 0.5);
            var l = labels[i].DesiredSize;
            labels[i].Arrange(new Rect(cx - l.Width / 2, CentreY + LabelGap, l.Width, l.Height));
            var n = names[i].DesiredSize;
            names[i].Arrange(new Rect(cx - n.Width / 2, CentreY + LabelGap + l.Height, n.Width, n.Height));
        }
        return finalSize;
    }

    /// <summary>Panel.Render is sealed: the bar, dots and knob are drawn by this first child, under the labels.</summary>
    private sealed class Track(SpeedStepControl owner) : Control
    {
        public override void Render(DrawingContext context) => owner.DrawTrack(context);
    }

    private void DrawTrack(DrawingContext context)
    {
        if (Levels.Count == 0) return;
        double cy = CentreY, item = ItemWidth;
        context.FillRectangle(BarBrush, new Rect(item / 2, cy - BarWidth / 2, Bounds.Width - item, BarWidth));
        for (int i = 0; i < Levels.Count; i++)
            context.DrawEllipse(BarBrush, null, new Point(CentreX(i), cy), DotRadius, DotRadius);
        if (Shown < 0) return;
        // step_thumb.svg (47 px drawn at 36): grey disc with a border and three dark lines.
        double scale = KnobSize / 47, cx = dragIndex >= 0 ? Math.Clamp(dragX, item / 2, Bounds.Width - item / 2) : CentreX(Shown);
        context.DrawEllipse(new SolidColorBrush(Color.FromArgb(38, 0, 0, 0)), null, new Point(cx, cy), 20 * scale, 20 * scale);
        context.DrawEllipse(KnobFill, KnobBorder, new Point(cx, cy), 16.83 * scale, 16.83 * scale);
        foreach (double dy in new[] { -5.9, 0, 5.9 })
            context.DrawLine(KnobPen, new Point(cx - 6.39 * scale, cy + dy * scale), new Point(cx + 6.39 * scale, cy + dy * scale));
    }

    private double dragX;

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!IsEnabled || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var p = e.GetPosition(this);
        if (selected >= 0 && Math.Abs(p.X - CentreX(selected)) <= KnobSize / 2 && Math.Abs(p.Y - CentreY) <= KnobSize / 2)
        {
            dragOffset = CentreX(selected) - p.X;
            dragX = CentreX(selected);
            dragIndex = selected;
            e.Pointer.Capture(this);
            e.Handled = true;
        }
        else if (Math.Abs(p.Y - CentreY) <= BandHeight / 2)
        {
            e.Handled = true;
            Pick(StepToward(p.X, Bounds.Width, Levels.Count, selected));
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (dragIndex < 0) return;
        dragX = e.GetPosition(this).X + dragOffset;
        int index = IndexAt(dragX, Bounds.Width, Levels.Count);
        if (index != dragIndex) { dragIndex = index; UpdateLabels(); }
        track.InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (dragIndex < 0) return;
        int index = IndexAt(e.GetPosition(this).X + dragOffset, Bounds.Width, Levels.Count);
        dragIndex = -1;
        e.Pointer.Capture(null);
        UpdateLabels();
        track.InvalidateVisual();
        Pick(index);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (dragIndex < 0) return;
        dragIndex = -1;
        UpdateLabels();
        track.InvalidateVisual();
    }

    private void UpdateLabels()
    {
        int shown = Shown;
        for (int i = 0; i < labels.Count; i++)
        {
            labels[i].Foreground = i == shown ? Accent : LabelBrush;
            labels[i].FontWeight = i == shown ? FontWeight.SemiBold : FontWeight.Normal;
        }
        ShownChanged?.Invoke();
    }
}
