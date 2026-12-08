using System.Numerics;

namespace Vela.Rendering;

/// <summary>The direction a printer's own camera looks at its bed from, for the live print view's "camera view" preset. Only the
/// direction: the preview keeps its own field of view and frames the bed. An approximation from where the U1 camera is mounted
/// (in front, above the bed, looking down); adjust the constant from a real camera picture.</summary>
public static class PrinterCameraViews
{
    public static Vector3 SnapmakerU1 { get; } = Vector3.Normalize(new Vector3(0, -1, 0.85f));
}
