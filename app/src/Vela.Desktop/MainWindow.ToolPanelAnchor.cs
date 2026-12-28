using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace Vela.Desktop;

// One placement for every tool panel opened from the top toolbar, as Bambu: the window's top left goes to the icon's left edge
// just below the toolbar; moved left to end at the view's right edge when it would leave the view, and lifted when it would
// leave at the bottom. A collapsed icon anchors at the collapse button; this toolbar scrolls sideways instead, so an icon
// scrolled out of sight anchors at the toolbar's nearer visible edge.
public sealed partial class MainWindow
{
    private (double X, double Top)? ToolPanelAnchor(Control scene, Control button, double panelWidth)
    {
        if (prepareToolbar is null || scene.Bounds.Width <= 0 || scene.Bounds.Height <= 0
            || button.TranslatePoint(new Point(0, 0), scene) is not { } icon
            || prepareToolbar.TranslatePoint(new Point(0, 0), scene) is not { } toolbarTopLeft) return null;
        var toolbarRight = toolbarTopLeft.X + prepareToolbar.Bounds.Width - button.Bounds.Width;
        var left = Math.Clamp(icon.X, toolbarTopLeft.X, Math.Max(toolbarTopLeft.X, toolbarRight));
        var x = Math.Clamp(left, 0, Math.Max(0, scene.Bounds.Width - panelWidth));
        return (x, toolbarTopLeft.Y + prepareToolbar.Bounds.Height);
    }

    /// <summary>The placement for a tool panel in a canvas layer filling <paramref name="scene"/>: under the top toolbar at
    /// <paramref name="button"/>'s left edge, moved up only when it would leave the view at the bottom, never above the view's top.</summary>
    private void PlaceUnderToolButton(Control panel, Control scene, Control button)
    {
        if (scene.Bounds.Width <= 0 || scene.Bounds.Height <= 0) return;
        panel.Measure(new Size(scene.Bounds.Width, scene.Bounds.Height));
        var size = panel.DesiredSize;
        if (ToolPanelAnchor(scene, button, size.Width) is not { } anchor) return;
        var y = Math.Max(0, Math.Min(ClearOfReturnButton(anchor.X, anchor.Top), scene.Bounds.Height - size.Height));
        if (Canvas.GetLeft(panel) != anchor.X) Canvas.SetLeft(panel, anchor.X);
        if (Canvas.GetTop(panel) != y) Canvas.SetTop(panel, y);
    }

    /// <summary>A canvas layer filling the view that keeps <paramref name="panel"/> under <paramref name="button"/> while the panel is
    /// shown (window resize, sidebar width, toolbar scroll: every layout pass).</summary>
    private Canvas AnchoredToolPanelLayer(string name, Control panel, Func<Control?> button)
    {
        panel.Margin = default;
        var layer = new Canvas { Name = name, ClipToBounds = true };
        layer.Children.Add(panel);
        Control? scene = null;
        void Place()
        {
            if (panel.IsVisible && scene is not null && button() is { } anchor) PlaceUnderToolButton(panel, scene, anchor);
        }
        void OnLayout(object? sender, EventArgs e) => Place();
        layer.AttachedToVisualTree += (_, _) =>
        {
            scene = layer.GetVisualParent() as Control;
            if (scene is not null) scene.LayoutUpdated += OnLayout;
            Place();
        };
        layer.DetachedFromVisualTree += (_, _) =>
        {
            if (scene is not null) scene.LayoutUpdated -= OnLayout;
            scene = null;
        };
        panel.PropertyChanged += (_, e) => { if (e.Property == Visual.IsVisibleProperty && panel.IsVisible) Place(); };
        return layer;
    }
}
