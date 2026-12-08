namespace Vela.Rendering.WebGpu;

/// <summary>CPU mirror of the edge tests the surface styles filter with (Shaders.SurfaceEdges; a test keeps the constants in
/// step). Two neighbouring depth samples lie on one surface when the depth step stays under a floor (a share of the smoothing
/// distance) plus a slope x their sideways distance; a larger step is a silhouette and the filters stop there.</summary>
public static class SurfaceEdge
{
    /// <summary>Raw depth (same_surface): the floor covers the layer bumps, also seen at a slant; the slope a surface turned up to
    /// about 76 degrees from the eye.</summary>
    public const float Slope = 4.0f, Floor = 0.6f;
    /// <summary>Smoothed depth (same_smoothed_surface): no bumps left, so a tighter floor and about 63 degrees.</summary>
    public const float SmoothedSlope = 2.0f, SmoothedFloor = 0.4f;

    public static bool SameSurface(float jumpMm, float sidewaysMm, float smoothingMm) =>
        jumpMm <= Floor * smoothingMm + Slope * sidewaysMm;

    public static bool SameSmoothedSurface(float jumpMm, float sidewaysMm, float smoothingMm) =>
        jumpMm <= SmoothedFloor * smoothingMm + SmoothedSlope * sidewaysMm;
}
