using System.Numerics;
using Avalonia;
using Avalonia.Input;
using Vela.Contracts;

namespace Vela.Rendering;

/// <summary>What a right click (no drag) in the 3D view landed on: the nearest of a model, the wipe tower placeholder, a plate's
/// controls / number / name, or the bed plane (<see cref="BedPoint"/>: where the ray meets z 0; the window decides whether a plate
/// is there). <see cref="Alt"/> was held at the press (the part, not the instance, is picked).</summary>
public sealed record ViewportContextRequest(Point Position, ViewportContextTarget Target, PaintHit? Model, int? Plate, Vector2? BedPoint, bool Alt);

public enum ViewportContextTarget { None, Model, WipeTower, PlateControl }

// As GLCanvas3D: a right press only records; the first move records the start; from the second move on the view pans and the
// release is no click any more. A release without that raises ContextRequested with the hit; the window applies the selection
// rules and shows the menu. The press changes no selection.
public sealed partial class SceneViewport
{
    private enum RightGesture { None, Pressed, Recorded, Panning }
    private RightGesture rightGesture;
    private bool rightAlt;

    public event Action<ViewportContextRequest>? ModelContextRequested;

    /// <summary>A right click (no drag) while the view shows toolpaths; nothing is picked.</summary>
    public event Action<Point>? ToolpathContextRequested;

    public bool RightButtonDragged => rightGesture == RightGesture.Panning;

    private void BeginRightGesture(PointerEventArgs e, PointerPoint point)
    {
        if (rightGesture != RightGesture.None || rotating || point.Properties.IsMiddleButtonPressed || !point.Properties.IsRightButtonPressed) return;
        rightGesture = RightGesture.Pressed;
        rightAlt = (e.KeyModifiers & KeyModifiers.Alt) != 0;
    }

    private bool RightGestureMoved(PointerEventArgs e, Point position)
    {
        if (rightGesture is RightGesture.None or RightGesture.Panning) return false;
        if (position == lastPointer) return true;
        if (rightGesture == RightGesture.Pressed) { rightGesture = RightGesture.Recorded; lastPointer = position; e.Handled = true; return true; }
        rightGesture = RightGesture.Panning; panning = true;
        return false;
    }

    private ViewportContextRequest? RightGestureReleased(PointerReleasedEventArgs e, out Point? toolpaths)
    {
        toolpaths = null;
        if (e.InitialPressMouseButton != MouseButton.Right || rightGesture == RightGesture.None) return null;
        var clicked = rightGesture != RightGesture.Panning;
        rightGesture = RightGesture.None;
        e.Handled = true;
        if (!clicked || paintMode) return null;
        if (showToolpaths) { toolpaths = e.GetPosition(this); return null; }
        return HitForContext(e.GetPosition(this), rightAlt);
    }

    public ViewportContextRequest HitForContext(Point position, bool alt)
    {
        var ray = PickRayAt(position);
        var hit = ShownPick(position, volumes: true);
        var tower = ray is { } r ? WipeTowerHit(r) : null;
        if (tower is { } t && (hit is null || t <= Vector3.Distance(hit.Value.WorldHit, ray!.Value.Origin)))
            return new(position, ViewportContextTarget.WipeTower, null, null, null, alt);
        if (hit is { } model) return new(position, ViewportContextTarget.Model, model, null, null, alt);
        if (PickPlateControl(position, labels: true) is { } control) return new(position, ViewportContextTarget.PlateControl, null, control.Plate, null, alt);
        Vector2? bed = null;
        if (ray is { } down && Math.Abs(down.Direction.Z) > 1e-6f)
        {
            var distance = -down.Origin.Z / down.Direction.Z;
            if (distance > 0) { var p = down.Origin + down.Direction * distance; bed = new(p.X, p.Y); }
        }
        return new(position, ViewportContextTarget.None, null, null, bed, alt);
    }

    public Point? ScreenPointOf(int objectIndex, int volumeIndex = -1)
    {
        var minimum = new Vector3(float.MaxValue); var maximum = new Vector3(float.MinValue);
        foreach (var mesh in scene)
        {
            if (mesh.ObjectIndex != objectIndex || volumeIndex >= 0 && mesh.VolumeIndex != volumeIndex) continue;
            for (var i = 0; i < mesh.Mesh.Vertices.Length; i += 3)
            {
                var p = MeshPicker.Transform(mesh.Mesh.Vertices.AsSpan(i, 3), mesh.Transform);
                minimum = Vector3.Min(minimum, p); maximum = Vector3.Max(maximum, p);
            }
        }
        if (minimum.X > maximum.X) return null;
        return ProjectToViewport(new((minimum.X + maximum.X) / 2, (minimum.Y + maximum.Y) / 2, maximum.Z));
    }
}
