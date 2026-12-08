using Vela.Contracts;

namespace Vela.Application.Measure;

/// <summary>The feature under the cursor: <see cref="MeasureFeatures.GetFeature"/> on the hit facet, the cylinder-side circle when
/// only a small plane was found, and with Shift a point on the feature.</summary>
/// <summary>Which hover detection may still show its result: every pointer move, sphere hover, miss or leaving the view takes
/// a new ticket (or invalidates); a detection finishing with an older ticket is dropped.</summary>
public sealed class MeasureHoverGate
{
    private int current;
    public int Next() => ++current;
    /// <summary>The pointer moved where no detection runs (a sphere, blank space, outside the view): all tickets stale.</summary>
    public void Invalidate() => current++;
    public bool IsCurrent(int ticket) => ticket == current;
}

public static class MeasureHover
{
    /// <summary>Planes with at most this many facets are tried as a cylinder side (a side quad is two triangles).</summary>
    public const int CylinderSideMaxFacets = 4;

    public static MeasureItem? Detect(MeasureFeatures features, int facet, Vec3d point, MeasureVolume volume, bool pointSelection,
        Func<MeasureFeature?>? cylinder = null, bool onlySelectPlane = false)
    {
        // onlySelectPlane: the assemble tool's face assembly, the whole plane under the cursor, no border feature and no cylinder circle.
        if (features.GetFeature(facet, point, onlySelectPlane) is not { } feature) return null;
        if (!onlySelectPlane && feature.Type == MeasureFeatureType.Plane && cylinder is not null
            && features.PlaneFacets(features.PlaneOf(facet)).Count <= CylinderSideMaxFacets && cylinder() is { } circle)
            feature = circle;
        return pointSelection ? PointOn(feature, point, volume) : MeasureItem.Of(feature, volume);
    }

    /// <summary>The circle of the cylinder whose side <paramref name="hit"/> lies on, by <see cref="SurfaceFeatureGeometry"/>'s rule
    /// (two closed rims with a common axis and radius, the facet on that radius, its normal across the axis); null when the facet is
    /// not on such a side.</summary>
    public static MeasureFeature? CylinderCircle(SurfaceFeatureGeometry geometry, PaintHit hit)
    {
        try
        {
            var f = geometry.Pick(hit, SurfaceFeatureKind.Circle);
            if (f.Kind == SurfaceFeatureKind.Circle && f.End != f.Center)
                return MeasureFeature.Circle(Vec3d.From(f.Center), f.Radius, Vec3d.From(f.Direction).Normalized());
        }
        catch (InvalidOperationException) { }
        return null;
    }

    public static MeasureItem PointOn(MeasureFeature feature, Vec3d point, MeasureVolume volume)
    {
        switch (feature.Type)
        {
            case MeasureFeatureType.Point: return MeasureItem.Of(feature, volume);
            case MeasureFeatureType.Edge:
            {
                var (a, b) = feature.GetEdge(); var d = b - a; var len = d.SquaredNorm();
                var t = len > 0 ? Math.Clamp((point - a).Dot(d) / len, 0, 1) : 0;
                return MeasureItem.PointOn(feature, a + t * d, volume);
            }
            case MeasureFeatureType.Circle:
            {
                var (center, radius, normal) = feature.GetCircle();
                var n = normal.Normalized();
                var proj = point - (point - center).Dot(n) * n;
                var dir = (proj - center).Norm() > 1e-12 ? (proj - center).Normalized() : MeasureCompute.GetOrthogonal(n, true);
                return MeasureItem.PointOn(feature, center + radius * dir, volume);
            }
            default:
            {
                var (_, normal, origin) = feature.GetPlane();
                var n = normal.Normalized();
                return MeasureItem.PointOn(feature, point - (point - origin).Dot(n) * n, volume);
            }
        }
    }
}
