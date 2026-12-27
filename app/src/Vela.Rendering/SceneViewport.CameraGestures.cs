using System.Numerics;
using Avalonia;
using Avalonia.Input;
using Vela.Contracts;

namespace Vela.Rendering;

/// <summary>What the camera gestures turn about, zoom at and pan by, after Bambu Studio 2.9.2.62 (D-UI-032; line numbers of
/// GLCanvas3D.cpp).</summary>
public sealed partial class SceneViewport
{
    /// <summary>Pixels a notch of Shift + wheel pans (5524).</summary>
    private const double WheelPanPixels = 20;
    private Vector3? orbitPivot, controlPivot;

    /// <summary>The pivot of the rotation drag in progress; null outside one.</summary>
    internal Vector3? OrbitPivot => orbitPivot;

    /// <summary>The centre of a rotation (_get_camera_orbit_target, 8758-8780): of the selection's box; without one, of all model parts
    /// while painting or in the assembly view, else of the current plate. The preview has no selection of its own.</summary>
    public Vector3 RotationCentre()
    {
        if (!showToolpaths)
        {
            if (ShownSelectionBounds is { } selected) return selected.Center;
            if (towerSelected && !assemblyView && WipeTowerBounds is { } tower) return tower.Center;
            if (FreeRotation && ModelPartBounds() is { } parts) return parts.Center;
        }
        return !assemblyView && bedBounds is { } bed ? bed.Center with { Z = 0 } : Camera.Target;
    }

    /// <summary>Painting and the assembly view turn without a limit, about the screen's axes (6209-6218).</summary>
    private bool FreeRotation => !showToolpaths && (PaintMode || assemblyView);

    /// <summary>Starts a rotation (a drag on the view or on the view cube): its centre holds until <see cref="EndOrbit"/>.</summary>
    public void BeginOrbit() { orbitPivot = RotationCentre(); controlPivot = null; }
    public void EndOrbit() => orbitPivot = controlPivot = null;

    private void RotateDragged(KeyModifiers keys, double azimuth, double elevation)
    {
        var pivot = orbitPivot ?? RotationCentre();
        if (FreeRotation) { Camera.OrbitFree(pivot, azimuth, elevation); return; }
        // Ctrl at any time of the drag: about what the view centre shows, brought to the bed plane; taken once a drag (6236-6244).
        if ((keys & (KeyModifiers.Control | KeyModifiers.Meta)) != 0)
            pivot = controlPivot ??= ScenePointAt(new(Bounds.Width * .5, Bounds.Height * .5)) is { } centre ? centre with { Z = 0 } : pivot;
        Camera.OrbitAbout(pivot, azimuth, elevation);
    }

    /// <summary>The scene point a view point (DIPs) shows: the nearest of the model surface, a wipe tower and a plate that is drawn; else
    /// the point on the far plane, which is what the original reads from the depth buffer there. Null when no frame can be made.</summary>
    internal Vector3? ScenePointAt(Point position)
    {
        try { PrimePickFrame(); }
        catch (ArgumentOutOfRangeException) { return null; }
        if (PickRayAt(position) is not { } ray) return null;
        var along = -Vector3.Dot(ray.Direction, Camera.Backward);
        if (!(along > 1e-6f)) return null;
        var eye = Camera.Target + Camera.Backward * (float)Camera.Distance;
        var nearest = ((float)Camera.Far + Vector3.Dot(ray.Origin - eye, Camera.Backward)) / along;
        // The move, rotate and scale tools clear the depth buffer to draw their handles over the scene: only the far plane is left.
        if (showToolpaths || transformMode is not (TransformGizmoMode.Move or TransformGizmoMode.Rotate or TransformGizmoMode.Scale))
        {
            if (ScenePickerIfReady is { } picker)
            {
                if (showToolpaths) nearest = Math.Min(nearest, PreviewHit(picker, ray));
                else if (ShownPick(position) is { } hit) nearest = Math.Min(nearest, Vector3.Dot(hit.WorldHit - ray.Origin, ray.Direction));
            }
            if (!showToolpaths && WipeTowerHit(ray) is { } tower) nearest = Math.Min(nearest, tower);
            if (PlateHit(ray) is { } plate) nearest = Math.Min(nearest, plate);
        }
        var point = ray.Origin + ray.Direction * nearest;
        return CameraBounds.IsFinite(point) ? point : null;
    }

    /// <summary>The height of the highest layer the preview shows (mm); null: all of the models.</summary>
    public double? PreviewTop { get; set; }

    /// <summary>The toolpaths under a ray, taken from the models they were sliced from: those of the current plate, cut off at the
    /// highest layer shown. Infinite on a miss.</summary>
    private float PreviewHit(MeshPicker picker, PickRay ray)
    {
        var shown = new HashSet<(int, int, int)>();
        lock (paintGate)
            for (var m = 0; m < scene.Count; m++)
                if (bedBounds is { } bed && ShownBounds(m, withOffset: false) is { } b && b.Minimum.X < bed.Maximum.X && b.Maximum.X > bed.Minimum.X
                    && b.Minimum.Y < bed.Maximum.Y && b.Maximum.Y > bed.Minimum.Y) shown.Add((scene[m].ObjectIndex, scene[m].InstanceIndex, scene[m].VolumeIndex));
        bool Accept(int o, int i, int v) => shown.Contains((o, i, v));
        var top = (float)(PreviewTop ?? double.PositiveInfinity);
        var hit = picker.Pick(ray, Accept, volumes: false, clipped: p => p.Z > top) is { } h ? Vector3.Dot(h.WorldHit - ray.Origin, ray.Direction) : float.PositiveInfinity;
        // from above, the face the cut leaves on a part
        var cut = (top - ray.Origin.Z) / ray.Direction.Z;
        return ray.Direction.Z < 0 && float.IsFinite(cut) && cut > 0 && cut < hit && picker.Contains(ray.Origin + ray.Direction * cut, Accept) ? cut : hit;
    }

    private float? PlateHit(PickRay ray)
    {
        if (assemblyView || bedBounds is not { } bed || Math.Abs(ray.Direction.Z) < 1e-6f) return null;
        var t = -ray.Origin.Z / ray.Direction.Z;
        if (!(t > 0) || !float.IsFinite(t)) return null;
        var p = ray.Origin + ray.Direction * t;
        Vector2[] origins; int current; ShownPlates shown; lock (paintGate) { origins = bedPlateOrigins; current = bedSelectedPlate; shown = platesShown; }
        for (var k = 0; k < origins.Length; k++)
        {
            if (showToolpaths ? k != current : !shown.Includes(k)) continue;
            var offset = current >= 0 && current < origins.Length ? origins[k] - origins[current] : Vector2.Zero;
            if (p.X >= bed.Minimum.X + offset.X && p.X <= bed.Maximum.X + offset.X && p.Y >= bed.Minimum.Y + offset.Y && p.Y <= bed.Maximum.Y + offset.Y) return t;
        }
        return null;
    }

    /// <summary>From the scene point at the view centre to the one a wheel zoom keeps (_update_camera_zoom, 8725-8756): the one under the
    /// cursor; with "zoom to mouse" off the current plate's centre in the preview and none (the view centre) elsewhere.</summary>
    private Vector3? ZoomDisplacement(Point cursor)
    {
        if (ZoomToMouse)
            return ScenePointAt(cursor) is { } at && ScenePointAt(new(Bounds.Width * .5, Bounds.Height * .5)) is { } centre ? at - centre : null;
        if (!showToolpaths || bedBounds is not { } bed) return null;
        var offset = (bed.Center with { Z = 0 }) - Camera.Target;
        return offset - Vector3.Dot(offset, Camera.Backward) * Camera.Backward;
    }

    /// <summary>Shift + wheel pans (5519-5537, Windows only): a notch up moves the view up, one to the right moves it right. "Reverse
    /// wheel zoom" does not count here.</summary>
    private bool WheelPanned(PointerWheelEventArgs e)
    {
        if (!OperatingSystem.IsWindows() || (e.KeyModifiers & KeyModifiers.Shift) == 0) return false;
        // Avalonia reports a horizontal wheel turned to the right as negative X.
        Camera.Pan(e.Delta.X * WheelPanPixels, e.Delta.Y * WheelPanPixels);
        return true;
    }
}
