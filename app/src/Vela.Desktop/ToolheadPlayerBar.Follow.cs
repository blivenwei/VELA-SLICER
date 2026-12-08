using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
namespace Vela.Desktop;

// The live print view's read-only bar: one compact row (eye button, grip, current line / layer / coordinates), draggable inside the
// preview (kept inside after a resize); the eye button folds it down and back (short fade, none under reduced motion). In place of
// the progress track: the "show nozzle" box and the head's opacity slider.
internal sealed partial class ToolheadPlayerBar
{
    private DockPanel? followContent;
    private Button? followEye;
    private Point? followPosition;
    private Point dragOffset;
    private bool dragging, followCollapsed;
    internal static readonly TimeSpan FollowFade = TimeSpan.FromMilliseconds(160);
    internal const double FollowBottomGap = 128;
    internal const double FollowOpacityWidth = 120;

    internal bool FollowCollapsed => followCollapsed;
    internal double FollowSeconds => seconds;
    internal Point? FollowPosition => followPosition;
    internal Control? FollowContent => followContent;

    private void BuildFollowLayout()
    {
        trackGroup.Children.Remove(progress);
        var fields = status.Children.OfType<WrapPanel>().First();
        status.Children.Remove(fields);
        // the nozzle box and the opacity slider leave the options panel for the row: one line, no end labels
        if (showNozzle.Parent is Panel nozzleRow) { nozzleRow.Children.Remove(showNozzle); nozzleRow.Children.Remove(opacityPanel); }
        showNozzle.VerticalAlignment = VerticalAlignment.Center; showNozzle.Margin = new Thickness(2, 0, 8, 0);
        if (showNozzle.Content is TextBlock label) label.FontSize = 12;
        opacityLabels.IsVisible = false;
        nozzleOpacity.Width = FollowOpacityWidth;
        opacityPanel.Margin = new Thickness(0, 0, 10, 0);
        foreach (var text in fields.GetLogicalDescendants().OfType<TextBlock>()) { text.FontSize = 12; text.MinWidth = Math.Min(text.MinWidth, 40); }
        foreach (var field in fields.Children) field.Margin = new Thickness(0, 1, 10, 1);
        foreach (var divider in statusDividers) divider.IsVisible = false;
        fields.VerticalAlignment = VerticalAlignment.Center;
        var grip = new Border
        {
            Name = "LiveBarGrip", Child = ShellStyles.Icon("toolbar_move", 14), Padding = new Thickness(2), Cursor = new Cursor(StandardCursorType.SizeAll),
            VerticalAlignment = VerticalAlignment.Center, Background = Avalonia.Media.Brushes.Transparent,
        };
        ToolTip.SetTip(grip, LocalText.Get("Drag to move the status bar"));
        // the fields wrap onto a second line only when the preview is too narrow for one
        DockPanel.SetDock(grip, Dock.Left); DockPanel.SetDock(showNozzle, Dock.Left); DockPanel.SetDock(opacityPanel, Dock.Left);
        followContent = new DockPanel { VerticalAlignment = VerticalAlignment.Center, Children = { grip, showNozzle, opacityPanel, fields } };
        if (UiMotionSettings.Enabled)
            followContent.Transitions = [new DoubleTransition { Property = OpacityProperty, Duration = FollowFade }];
        followEye = new Button
        {
            Name = "LiveBarToggle", Width = 24, MinWidth = 24, Height = 22, MinHeight = 22, Padding = new Thickness(2, 0), BorderThickness = new Thickness(0),
            Background = Avalonia.Media.Brushes.Transparent, Cursor = new Cursor(StandardCursorType.Hand), VerticalAlignment = VerticalAlignment.Center,
        };
        followEye.Classes.Add("tool");
        followEye.Click += (_, _) => ToggleFollowCollapsed();
        ShowEye();
        DockPanel.SetDock(followEye, Dock.Left);
        Child = new DockPanel { Children = { followEye, followContent } };
        Padding = new Thickness(6, 3, 10, 3); CornerRadius = new CornerRadius(8);
        HorizontalAlignment = HorizontalAlignment.Left; VerticalAlignment = VerticalAlignment.Top; Margin = new Thickness(0);
        SizeChanged += (_, _) => PlaceFollow();
        AttachedToVisualTree += (_, _) => { if (Parent is Control parent) parent.SizeChanged += (_, _) => PlaceFollow(); PlaceFollow(); };
    }

    private void ShowEye()
    {
        if (followEye is null) return;
        followEye.Content = ShellStyles.Icon(followCollapsed ? "im_hidden" : "im_visible", 16);
        ToolTip.SetTip(followEye, LocalText.Get(followCollapsed ? "Show the status bar" : "Hide the status bar"));
    }

    internal void ToggleFollowCollapsed()
    {
        if (followContent is not { } content) return;
        followCollapsed = !followCollapsed;
        ShowEye();
        var animate = content.Transitions is { Count: > 0 };
        if (followCollapsed)
        {
            content.Opacity = 0;
            if (!animate) content.IsVisible = false;
            else DispatcherTimer.RunOnce(() => { if (followCollapsed) content.IsVisible = false; }, FollowFade);
        }
        else
        {
            content.IsVisible = true;
            content.Opacity = 1;
        }
    }

    internal void MoveFollowTo(Point position)
    {
        followPosition = position;
        PlaceFollow();
    }

    /// <summary>The bar inside its parent: the default place until moved, then the kept place, always clamped to the parent.</summary>
    private void PlaceFollow()
    {
        if (!FollowMode || Parent is not Control parent || parent.Bounds.Width <= 0) return;
        MaxWidth = Math.Max(60, parent.Bounds.Width);
        if (Bounds.Width <= 0) return;
        var wanted = followPosition ?? new Point((parent.Bounds.Width - Bounds.Width) / 2, parent.Bounds.Height - Bounds.Height - FollowBottomGap);
        var x = Math.Clamp(wanted.X, 0, Math.Max(0, parent.Bounds.Width - Bounds.Width));
        var y = Math.Clamp(wanted.Y, 0, Math.Max(0, parent.Bounds.Height - Bounds.Height));
        followPosition = new Point(x, y);
        var margin = new Thickness(x, y, 0, 0);
        if (Margin != margin) Margin = margin;
    }

    // dragging anywhere except the eye button; the pointer is captured and the event handled, so the viewport never sees it (no orbit or pan)
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!FollowMode || e.Handled || Parent is not Control parent || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.Source is Visual source && new Visual?[] { followEye, showNozzle, nozzleOpacity }.Any(c => c is not null && (ReferenceEquals(source, c) || c.IsVisualAncestorOf(source)))) return;
        dragging = true;
        dragOffset = e.GetPosition(parent) - new Point(Margin.Left, Margin.Top);
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!dragging || Parent is not Control parent) return;
        var at = e.GetPosition(parent) - dragOffset;
        MoveFollowTo(new Point(at.X, at.Y));
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!dragging) return;
        dragging = false;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e) { base.OnPointerCaptureLost(e); dragging = false; }
}
