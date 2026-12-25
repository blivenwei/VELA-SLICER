using System.Numerics;

namespace Vela.Rendering;

/// <summary>The left-drag rotation turns about the scene point at the centre of the view (D-UI-030): the point is taken once, when the
/// button goes down, and held for the whole drag, so the middle of the view stays where it is on the screen.</summary>
public sealed partial class SceneViewport
{
    private Vector3? orbitPivot;

    /// <summary>The pivot of the rotation drag in progress; null outside one.</summary>
    internal Vector3? OrbitPivot => orbitPivot;

    /// <summary>The scene point the view centre shows now: the nearest model surface on the view axis; else, where a bed is drawn, the
    /// bed plane (z 0), no farther outside the plates' and models' footprint than its larger side; in the assembly view (no bed) the
    /// depth of the model parts' centre; else the camera target. Always on the view axis.</summary>
    public Vector3 ViewCentrePoint()
    {
        var target = Camera.Target;
        var forward = -Camera.Backward;
        if (!CameraBounds.IsFinite(target) || !CameraBounds.IsFinite(forward)) return target;
        var bounds = ClippingBounds();
        // Start behind everything drawn: the first frame already keeps the eye in front of these bounds.
        var reach = 1f;
        Span<Vector3> corners = stackalloc Vector3[8]; bounds.CopyCorners(corners);
        foreach (var corner in corners) reach = Math.Max(reach, Vector3.Distance(corner, target) + 1);
        var origin = target - forward * reach;
        if (!CameraBounds.IsFinite(origin)) return target;
        if (ScenePickerIfReady is { } picker && picker.Pick(new PickRay(origin, forward, null), OnlyShown(null)) is { } hit && CameraBounds.IsFinite(hit.WorldHit))
            return origin + forward * Vector3.Dot(hit.WorldHit - origin, forward);
        if (assemblyView)
            return ModelPartBounds(shownOnly: true) is { } parts ? target + forward * Vector3.Dot(parts.Center - target, forward) : target;
        if (bedBounds is null || Math.Abs(forward.Z) < 1e-4f) return target;
        var t = -origin.Z / forward.Z;
        if (!float.IsFinite(t) || t <= 0) return target;
        var onBed = origin + forward * t;
        // A near-level view meets the plane far away: such a point would swing the plates more than the target does.
        var margin = Math.Max(bounds.Maximum.X - bounds.Minimum.X, bounds.Maximum.Y - bounds.Minimum.Y);
        return onBed.X >= bounds.Minimum.X - margin && onBed.X <= bounds.Maximum.X + margin
            && onBed.Y >= bounds.Minimum.Y - margin && onBed.Y <= bounds.Maximum.Y + margin ? onBed : target;
    }

    /// <summary>Starts a rotation about the view centre's scene point (a rotation drag on the view or on the view navigator).</summary>
    public void BeginOrbit() => orbitPivot = ViewCentrePoint();
    public void EndOrbit() => orbitPivot = null;
}
