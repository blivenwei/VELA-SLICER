using Avalonia.Controls;
using Avalonia.Threading;
using Vela.Rendering;
namespace Vela.Desktop;

/// <summary>The stored mouse, grabber and tooltip offset preferences on this window's 3D view and its model toolbar; a stored
/// change applies at once.</summary>
public sealed partial class MainWindow
{
    private readonly List<(Control Control, double X, double Y)> viewTooltipTargets = [];

    private void InitializeViewPreferences()
    {
        AppPreferences.Changed += OnAppPreferencesChanged;
        _ = AppPreferences.WarmAsync().ContinueWith(_ => Dispatcher.UIThread.Post(ApplyViewPreferences), TaskScheduler.Default);
    }

    /// <summary>"Maximum recent projects", read from the file the first time when not read yet.</summary>
    internal static int RecentLimit() => AppPreferences.Loaded?.MaxRecent ?? AppPreferences.Current.MaxRecent;

    private void DetachViewPreferences() => AppPreferences.Changed -= OnAppPreferencesChanged;

    private void OnAppPreferencesChanged() => Dispatcher.UIThread.Post(ApplyViewPreferences);

    private void AddViewTooltipTarget(Control control)
    {
        viewTooltipTargets.Add((control, ToolTip.GetHorizontalOffset(control), ToolTip.GetVerticalOffset(control)));
        if (AppPreferences.Loaded is { } values) ApplyTooltipOffset(control, values, viewTooltipTargets[^1].X, viewTooltipTargets[^1].Y);
    }

    internal void ApplyViewPreferences()
    {
        if (AppPreferences.Loaded is not { } values) return;
        ApplyViewPreferences(viewport, values);
        foreach (var (control, x, y) in viewTooltipTargets) ApplyTooltipOffset(control, values, x, y);
    }

    internal static void ApplyViewPreferences(SceneViewport target, AppPreferences.Values values)
    {
        target.ZoomToMouse = values.ZoomToMouse;
        target.ReverseWheelZoom = values.ReverseWheelZoom;
        target.DragToMove = values.DragToMove;
        target.OrbitRadiansPerDip = AppPreferences.RadiansPerDip(values.RotateSensitivity);
        target.TransformGrabberScale = (float)values.GrabberSize;
        target.RequestNextFrameRendering();
    }

    private static void ApplyTooltipOffset(Control control, AppPreferences.Values values, double x, double y)
    {
        ToolTip.SetHorizontalOffset(control, x + values.TooltipOffsetX);
        ToolTip.SetVerticalOffset(control, y + values.TooltipOffsetY);
    }
}
