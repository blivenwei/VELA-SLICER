using System.Numerics;
using Avalonia;
using Avalonia.Input;

namespace Vela.Rendering;

// The assemble tool's "Rotate around center" ring, the Z-axis rotate gizmo that Bambu's measure gizmo embeds. Drawn, picked and
// dragged by the shared ring (SceneViewport.RotateRing.cs); the assemble tool's own parts:
// - its frame: face 2's centre, X angle 0, Y growing angle, Normal face 2's normal;
// - its colours: highlight grey 0.6 with alpha 0.3, the grabber dark blue when hovered or held;
// - the drag reports the change since the last move and rests the grabber at pi/2 after it.
public sealed partial class SceneViewport
{
    private RotateRingFrame? assembleRing;
    private double assembleRingAngle, assembleRingLast;
    private bool assembleRingHover, assembleRingDragging;
    private IPointer? assembleRingPointer;

    /// <summary>The highlight colour the assemble gizmo gives its ring.</summary>
    public static readonly Vector4 AssembleRingGrey = new(.6f, .6f, .6f, .3f);
    public static readonly Vector4 AssembleRingWhite = new(1, 1, 1, 1);
    public static readonly Vector4 AssembleRingHoverBlue = new(0, 0, .7f, 1);

    /// <summary>A drag on the ring started (one undo step is taken for it).</summary>
    public event Action? AssembleRingDragStarted;
    /// <summary>The ring turned by this many radians since the last report.</summary>
    public event Action<double>? AssembleRingTurned;
    public event Action? AssembleRingDragEnded;
    public event Action? AssembleRingHoverChanged;

    public RotateRingFrame? AssembleRing => assembleRing;
    public bool AssembleRingActive => assembleRingHover || assembleRingDragging;
    public bool AssembleRingDragging => assembleRingDragging;
    public double AssembleRingAngle => assembleRingAngle;

    /// <summary>Shows the ring with its grabber at <paramref name="restAngle"/> (null hides it). While a drag runs the angle is the drag's.</summary>
    public void SetAssembleRing(RotateRingFrame? frame, double restAngle)
    {
        assembleRing = frame;
        if (frame is null) { CancelAssembleRing(); if (assembleRingHover) { assembleRingHover = false; AssembleRingHoverChanged?.Invoke(); } }
        else if (!assembleRingDragging) assembleRingAngle = restAngle;
        RequestNextFrameRendering();
    }

    public float AssembleRingRadius => RotateRingRadius;

    public Point? AssembleRingGrabberOnScreen => assembleRing is { } f ? ProjectToViewport(RotateRingGrabber(f, assembleRingAngle)) : null;
    public Point? AssembleRingPointOnScreen(double angle, float fraction) => assembleRing is { } f ? ProjectToViewport(RingPoint(f, angle, RotateRingRadius * fraction)) : null;

    /// <summary>The pointer is on the grabber (its cube or cones as projected; the original picks them by colour, depth off).</summary>
    public bool AssembleRingHit(Point p) => assembleRing is { } f && RotateRingGrabberHit(f, assembleRingAngle, p);

    /// <summary>The ring as the shared drawing takes it: grey 0.6 at 0.3, the grabber dark blue when hot.</summary>
    private RotateRingLook? AssembleRingLook() => assembleRing is { } f
        ? new RotateRingLook(f, assembleRingAngle, AssembleRingGrey, AssembleRingHoverBlue, AssembleRingActive) : null;

    private bool AssembleRingPressed(PointerPressedEventArgs e)
    {
        var point = e.GetCurrentPoint(this);
        if (assembleRing is null || showToolpaths || !point.Properties.IsLeftButtonPressed || (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0
            || !AssembleRingHit(point.Position)) return false;
        assembleRingDragging = true; assembleRingLast = assembleRingAngle;
        assembleRingPointer = e.Pointer; e.Pointer.Capture(this); e.Handled = true;
        AssembleRingDragStarted?.Invoke();
        RequestNextFrameRendering();
        return true;
    }

    private bool AssembleRingMoved(PointerEventArgs e)
    {
        if (assembleRing is not { } f) { SetAssembleHover(false); return false; }
        var position = e.GetPosition(this);
        if (!assembleRingDragging) { SetAssembleHover(!showToolpaths && AssembleRingHit(position)); return false; }
        if (RotateRingAngleAt(f, position) is not { } angle) return true;
        assembleRingAngle = angle;
        var delta = assembleRingAngle - assembleRingLast;
        assembleRingLast = assembleRingAngle;
        if (Math.Abs(delta) > 1e-4) AssembleRingTurned?.Invoke(delta);
        e.Handled = true;
        RequestNextFrameRendering();
        return true;
    }

    private bool AssembleRingReleased(PointerReleasedEventArgs e)
    {
        if (!assembleRingDragging) return false;
        EndAssembleRingDrag();
        e.Pointer.Capture(null);
        e.Handled = true;
        return true;
    }

    private void EndAssembleRingDrag()
    {
        assembleRingDragging = false; assembleRingPointer = null;
        assembleRingAngle = Math.PI / 2;   // the next frame rests it on face 2's longer side again
        AssembleRingDragEnded?.Invoke();
        RequestNextFrameRendering();
    }

    private void CancelAssembleRing() { if (assembleRingDragging) { assembleRingPointer?.Capture(null); EndAssembleRingDrag(); } }

    private void SetAssembleHover(bool hover)
    {
        if (assembleRingHover == hover) return;
        assembleRingHover = hover;
        AssembleRingHoverChanged?.Invoke();
        RequestNextFrameRendering();
    }
}
