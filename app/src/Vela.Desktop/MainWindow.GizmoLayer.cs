using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using Vela.Application;
using Vela.Contracts;
namespace Vela.Desktop;

// The Move / Rotate / Scale panel in its own canvas layer under the tool's button, and the drag values in a tooltip at the pointer
// as Bambu Studio shows them while a handle is hovered or dragged: dark 0.13 at 0.94, white text, padding 8, no border or rounding,
// 16 below the pointer, kept in the view, shown 500 ms after it got text.
public sealed partial class MainWindow
{
    private Canvas? gizmoLayer;
    private Control? gizmoSceneHost;
    private Border? gizmoCursorTip;
    private TextBlock? gizmoCursorTipText;
    private Point? gizmoPointer;
    private DateTime gizmoCursorTipSince;
    private Avalonia.Threading.DispatcherTimer? gizmoCursorTipTimer;
    // The selection's world box centre, refreshed with the panel.
    private (double X, double Y, double Z)? gizmoWorldCenter;

    private Control CreateGizmoLayer()
    {
        gizmoCursorTipText = new TextBlock { Name = "GizmoCursorTipText", Foreground = Brushes.White, FontSize = GizmoFontSize };
        gizmoCursorTip = new Border { Name = "GizmoCursorTip", Child = gizmoCursorTipText, Padding = new Thickness(8), IsVisible = false, IsHitTestVisible = false,
            Background = new SolidColorBrush(Color.FromArgb((byte)(0.94 * 255), 33, 33, 33)) };
        var layer = gizmoLayer = new Canvas { Name = "GizmoPanelLayer", ClipToBounds = true };
        layer.Children.Add(GizmoPanel);
        layer.Children.Add(gizmoCursorTip);
        layer.AttachedToVisualTree += (_, _) =>
        {
            gizmoSceneHost = layer.GetVisualParent() as Control;
            if (gizmoSceneHost is not null) gizmoSceneHost.LayoutUpdated += OnGizmoSceneLayout;
            PositionGizmoPanel();
        };
        layer.DetachedFromVisualTree += (_, _) =>
        {
            if (gizmoSceneHost is not null) gizmoSceneHost.LayoutUpdated -= OnGizmoSceneLayout;
            gizmoSceneHost = null;
        };
        // After the viewport's own pointer handling (its hover pick runs in OnPointerMoved), also for handled moves.
        viewport.AddHandler(PointerMovedEvent, (_, e) => { gizmoPointer = e.GetPosition(viewport); RefreshGizmoCursorTip(); }, RoutingStrategies.Bubble, handledEventsToo: true);
        viewport.AddHandler(PointerExitedEvent, (_, _) => { gizmoPointer = null; RefreshGizmoCursorTip(); }, RoutingStrategies.Direct | RoutingStrategies.Bubble, handledEventsToo: true);
        return layer;
    }

    private void OnGizmoSceneLayout(object? sender, EventArgs e) => PositionGizmoPanel();

    private void PositionGizmoPanel()
    {
        if (GizmoLegacy || GizmoPanel is not { IsVisible: true } panel || gizmoSceneHost is not { } scene
            || !gizmoButtons.TryGetValue(ActiveGizmo, out var button)) return;
        PlaceUnderToolButton(panel, scene, button);
    }

    internal string? GizmoCursorTipText()
    {
        if (GizmoLegacy || ActiveGizmo == GizmoKind.None || DecalHandleActive || TextHandleActive || GizmoPanel is not { IsVisible: true }) return null;
        var handle = viewport.TransformGizmoActiveHandle;
        if (handle < 0) return null;
        var p = viewport.TransformGizmoPreview;
        (double X, double Y, double Z)? position = gizmoPose?.Kind == "instance" && gizmoWorldCenter is { } c ? (c.X + p.M41, c.Y + p.M42, c.Z + p.M43) : null;
        return FormatGizmoCursorTip(ActiveGizmo, handle, viewport.TransformGizmoCurrentFeedback, position,
            ActiveGizmo == GizmoKind.Scale ? GizmoScalePercent() : (100, 100, 100));
    }

    /// <summary>Tooltip text as Bambu's Move (one full instance: its box centre, else the displacement), Rotate (angle 0..360 degrees)
    /// and Scale (one axis, or all three for a corner); two decimals.</summary>
    internal static string? FormatGizmoCursorTip(GizmoKind tool, int handle, TransformGizmoFeedback? feedback,
        (double X, double Y, double Z)? position, (double X, double Y, double Z) scalePercent)
    {
        static string F(double v) => v.ToString("0.00", CultureInfo.InvariantCulture);
        double Of(int axis) => feedback is { } f ? axis switch { 0 => f.X, 1 => f.Y, _ => f.Z } : 0;
        static double Pick((double X, double Y, double Z) v, int axis) => axis switch { 0 => v.X, 1 => v.Y, _ => v.Z };
        switch (tool)
        {
            case GizmoKind.Move when handle is >= 0 and <= 2:
                return "XYZ"[handle] + ": " + F(position is { } at ? Pick(at, handle) : Of(handle));
            case GizmoKind.Rotate when handle is >= 0 and <= 2:
            {
                var degrees = (Of(handle) % 360 + 360) % 360;
                if (degrees >= 360 - 0.005) degrees = 0;
                return "XYZ"[handle] + ": " + F(degrees);
            }
            case GizmoKind.Scale when handle is >= 0 and < 6:
                return "XYZ"[handle / 2] + ": " + F(Pick(scalePercent, handle / 2)) + "%";
            case GizmoKind.Scale when handle is >= 6 and <= 9:
                return "X: " + F(scalePercent.X) + "%\nY: " + F(scalePercent.Y) + "%\nZ: " + F(scalePercent.Z) + "%";
        }
        return null;
    }

    /// <summary>The instance's scale for one full instance, the part's own scale for one part, else 100 %, with the drag held so far.</summary>
    private (double X, double Y, double Z) GizmoScalePercent()
    {
        if (ShownSceneJson is not { } scene) return (100, 100, 100);
        var m = viewport.TransformGizmoPreview;
        double[] world = [m.M11, m.M21, m.M31, m.M41, m.M12, m.M22, m.M32, m.M42, m.M13, m.M23, m.M33, m.M43, m.M14, m.M24, m.M34, m.M44];
        try
        {
            double[]? matrix = null;
            if (ModelTransforms.SingleInstance(scene, editor.Selection) is { } one)
                matrix = ModelTransforms.Multiply(world, ModelTransforms.InstanceMatrix(scene, one.Object, one.Instance));
            else if (ModelTransforms.SinglePart(editor.Selection) is { } part)
            {
                var instance = ModelTransforms.InstanceMatrix(scene, part.Object, part.Instance);
                matrix = ModelTransforms.Multiply(ModelTransforms.Multiply(ModelTransforms.Multiply(ModelTransforms.Invert(instance), world), instance),
                    ModelTransforms.VolumeMatrix(scene, part.Object, part.Volume));
            }
            if (matrix is null) return (100, 100, 100);
            var (sx, sy, sz) = ModelTransforms.ScaleOf(matrix);
            return (sx * 100, sy * 100, sz * 100);
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or KeyNotFoundException or IndexOutOfRangeException)
        { return (100, 100, 100); }
    }

    private void RefreshGizmoCursorTip()
    {
        if (gizmoCursorTip is not { } tip || gizmoCursorTipText is not { } text || gizmoLayer is not { } layer) return;
        var content = gizmoPointer is null ? null : CutPanelActive ? CutCursorTipText() : StretchToolActive ? StretchCursorTipText() : GizmoCursorTipText();
        if (content is null || viewport.TranslatePoint(gizmoPointer!.Value, layer) is not { } at)
        { tip.IsVisible = false; gizmoCursorTipSince = default; gizmoCursorTipTimer?.Stop(); return; }
        text.Text = content;
        if (gizmoCursorTipSince == default) gizmoCursorTipSince = DateTime.UtcNow;
        if (DateTime.UtcNow - gizmoCursorTipSince < TimeSpan.FromMilliseconds(500))
        {   // drawn hidden until the delay has passed
            tip.IsVisible = false;
            gizmoCursorTipTimer ??= new Avalonia.Threading.DispatcherTimer(TimeSpan.FromMilliseconds(50), Avalonia.Threading.DispatcherPriority.Background, (_, _) => RefreshGizmoCursorTip());
            gizmoCursorTipTimer.Start();
            return;
        }
        gizmoCursorTipTimer?.Stop();
        tip.IsVisible = true;
        tip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = tip.DesiredSize;
        // At the pointer's x, 16 below it, padding 8 (style-scaled: DIP); kept in the view.
        var x = Math.Clamp(at.X, 0, Math.Max(0, layer.Bounds.Width - size.Width));
        var y = Math.Clamp(at.Y + 16, 0, Math.Max(0, layer.Bounds.Height - size.Height));
        Canvas.SetLeft(tip, x); Canvas.SetTop(tip, y);
    }

    internal string? CliGizmoCursorTip => gizmoCursorTip is { IsVisible: true } ? gizmoCursorTipText?.Text : null;

    private void RefreshGizmoWorldCenter()
    {
        gizmoWorldCenter = null;
        if (GizmoLegacy || ShownSceneJson is not { } scene || editor.Selection.IsEmpty) return;
        if (gizmoCoordinateSystem == TransformCoordinateSystem.World) { gizmoWorldCenter = gizmoPose?.Center; return; }
        try { gizmoWorldCenter = SelectionPose.Of(scene, ShownMeshes, editor.Selection)?.Center; }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException) { }
    }
}
