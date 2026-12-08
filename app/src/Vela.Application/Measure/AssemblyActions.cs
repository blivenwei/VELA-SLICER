namespace Vela.Application.Measure;

/// <summary>Which features the assemble tool picks (as Bambu Studio GLGizmoMeasure).</summary>
public enum AssemblyMode { FaceFace, PointPoint }

/// <summary>What the assemble panel offers for two selected features (as Bambu Measure.hpp AssemblyAction).</summary>
public sealed record AssemblyAction(bool CanSetToParallel, bool CanSetToCenterCoincidence, bool CanSetFeature1ReverseRotation,
    bool CanSetFeature2ReverseRotation, bool CanAroundCenterOfFaces, bool HasParallelDistance, double ParallelDistance, double AngleRadian)
{
    public static readonly AssemblyAction None = new(false, false, false, false, false, false, 0, 0);
}

/// <summary>The assemble tool's rules and moves, without rendering (ported from Bambu Studio Measure.cpp and GLGizmoMeasure.cpp).
/// Every move is a world transform (row-major 4x4, applied after the current pose) of the moving feature's part or object; feature 1
/// stays fixed.</summary>
public static class AssemblyActions
{
    public static AssemblyAction Of(MeasureFeature f1, MeasureFeature f2)
    {
        if (f1.Type != MeasureFeatureType.Plane) return AssemblyAction.None;
        if (f2.Type != MeasureFeatureType.Plane) return AssemblyAction.None with { CanSetFeature1ReverseRotation = true };
        var (_, normal1, pt1) = f1.GetPlane();
        var (_, normal2, pt2) = f2.GetPlane();
        if (AreParallel(normal1, normal2))
        {
            var proj = ProjectToPlane(pt2, pt1, normal1);
            var distance = (pt2 - proj).Norm();
            if ((pt2 - proj).Dot(normal1) < 0) distance = -distance;
            return new(false, true, true, true, true, true, distance, 0);
        }
        return new(true, true, true, true, false, false, 0, Math.Acos(Math.Clamp(normal2.Dot(-normal1), -1.0, 1.0)));
    }

    /// <summary>Two points or two circles.</summary>
    public static bool CanSetXyzDistance(MeasureFeature a, MeasureFeature b) =>
        a.Type == b.Type && a.Type is MeasureFeatureType.Point or MeasureFeatureType.Circle;

    /// <summary>A face for face assembly, a point or a circle for point assembly.</summary>
    public static bool MeetsMode(AssemblyMode mode, MeasureFeature feature) => mode == AssemblyMode.FaceFace
        ? feature.Type == MeasureFeatureType.Plane
        : feature.Type is MeasureFeatureType.Point or MeasureFeatureType.Circle;

    /// <summary>The hovered feature kept in each mode (null: nothing is highlighted). Point assembly keeps a point or a circle, and with
    /// Shift (point selection) also a face or an edge a point is taken on.</summary>
    public static bool HoverMeetsMode(AssemblyMode mode, MeasureFeature feature, bool pointSelection) => mode == AssemblyMode.FaceFace
        ? feature.Type == MeasureFeatureType.Plane
        : feature.Type is MeasureFeatureType.Point or MeasureFeatureType.Circle
          || pointSelection && feature.Type is MeasureFeatureType.Plane or MeasureFeatureType.Edge;

    public static bool AreParallel(Vec3d a, Vec3d b) => Math.Abs(Math.Abs(a.Dot(b)) - 1.0) < MeasureCompute.Epsilon;

    public static Vec3d ProjectToPlane(Vec3d pt, Vec3d origin, Vec3d normal)
    {
        var n = normal.Normalized();
        return pt + (origin - pt).Dot(n) * n;
    }

    public static Vec3d OnePointInPlane(Vec3d origin, Vec3d normal)
    {
        var dir = Math.Abs(normal.Dot(Vec3d.UnitX)) > 1 - 1e-3 ? Vec3d.UnitY : Vec3d.UnitX;
        return ProjectToPlane(origin + dir, origin, normal);
    }

    /// <summary>Face 2 turned so its normal points against face 1's (the faces look at each other), about the moving part's or object's
    /// own origin <paramref name="pivot"/>. Identity when the normals already point the same way (as the original; the button is offered
    /// only for faces that are not parallel).</summary>
    public static double[] Parallel(MeasureFeature f1, MeasureFeature f2, Vec3d pivot)
    {
        var (_, normal1, _) = f1.GetPlane(); var (_, normal2, _) = f2.GetPlane();
        if (normal1.Dot(normal2) >= 1 - 1e-3) return ModelTransforms.Identity();
        return About(FromTwoVectors(normal2, -normal1), pivot);
    }

    /// <summary>Face 2 turned against face 1 (anti-parallel), then moved so the faces' centres meet: one move, one undo step.</summary>
    public static double[] CenterCoincidence(MeasureFeature f1, MeasureFeature f2, Vec3d pivot)
    {
        var (_, normal1, pt1) = f1.GetPlane(); var (_, normal2, pt2) = f2.GetPlane();
        var turn = normal1.Dot(normal2) > -1 + 1e-3 ? About(FromTwoVectors(normal2, -normal1), pivot) : ModelTransforms.Identity();
        var moved = Apply(turn, pt2);
        return ModelTransforms.Multiply(ModelTransforms.Translation(pt1.X - moved.X, pt1.Y - moved.Y, pt1.Z - moved.Z), turn);
    }

    /// <summary>The "Flip by Face 2" box: a half turn about a line in face 2 through its centre.</summary>
    public static double[] FlipByFace(MeasureFeature face)
    {
        var (_, normal, center) = face.GetPlane();
        var axis = (OnePointInPlane(center, normal) - center).Normalized();
        return About(AxisAngle(axis, Math.PI), center);
    }

    /// <summary>Face 2's centre moved to <paramref name="distance"/> above face 1's plane (along face 1's normal), straight across.</summary>
    public static double[] ParallelDistance(MeasureFeature f1, MeasureFeature f2, double distance)
    {
        var (_, normal1, pt1) = f1.GetPlane(); var (_, _, pt2) = f2.GetPlane();
        var target = ProjectToPlane(pt2, pt1, normal1) + normal1 * distance;
        return ModelTransforms.Translation(target.X - pt2.X, target.Y - pt2.Y, target.Z - pt2.Z);
    }

    /// <summary>A turn of <paramref name="degrees"/> about face 2's normal through its centre.</summary>
    public static double[] AroundCenterOfFace(MeasureFeature face, double degrees)
    {
        var (_, normal, center) = face.GetPlane();
        return About(AxisAngle(normal.Normalized(), degrees * Math.PI / 180), center);
    }

    /// <summary>The distance the point assembly edits: the XYZ distance, else the perpendicular, else the direct one; zero without one.</summary>
    public static Vec3d EditableDistance(MeasurementResult m) =>
        m.DistanceXyz is { } xyz && xyz.Norm() > MeasureCompute.Epsilon ? xyz
        : m.DistanceInfinite is { } inf ? inf.To - inf.From
        : m.DistanceStrict is { } strict ? strict.To - strict.From : Vec3d.Zero;

    /// <summary>Geometry::rotation_from_two_vectors: Eigen's setFromTwoVectors (<see cref="EigenRotation"/>), including the axis it picks
    /// for opposite vectors, as a row-major 4x4.</summary>
    public static double[] FromTwoVectors(Vec3d from, Vec3d to) => EigenRotation.FromTwoVectors4(from, to);

    /// <summary>The turn ring's frame on face 2: its centre, and the axes the ring's zero direction (X), growing angle (Y) and normal (Z)
    /// take, rotation_from_two_vectors(UnitZ, normal2).</summary>
    public static (Vec3d Center, Vec3d X, Vec3d Y, Vec3d Z) RingFrame(MeasureFeature face)
    {
        var (_, normal, center) = face.GetPlane();
        var r = EigenRotation.FromTwoVectors(Vec3d.UnitZ, normal);
        return (center, new(r[0], r[3], r[6]), new(r[1], r[4], r[7]), new(r[2], r[5], r[8]));
    }

    /// <summary>The angle in the ring's frame (0..2π) where the grabber rests, the longer side of face 2's minimum area rectangle
    /// (<paramref name="worldMajorAxis"/>: its major axis turned by the part's world transform); null without one.</summary>
    public static double? RestAngle(MeasureFeature face, Vec3d worldMajorAxis)
    {
        var (_, x, y, _) = RingFrame(face);
        var angle = Math.Atan2(worldMajorAxis.Dot(y), worldMajorAxis.Dot(x));
        if (angle < 0) angle += 2 * Math.PI;
        return angle;
    }

    /// <summary>As the original's tooltip relative to upright: "Z: " and the angle from the upright pose (+π/2) in -180..180 with a sign
    /// and two decimals.</summary>
    public static string RingTooltip(double angle)
    {
        var rel = angle - 0.5 * Math.PI;
        if (rel > Math.PI || rel <= -Math.PI) rel -= Math.Round(rel / (2 * Math.PI), MidpointRounding.AwayFromZero) * 2 * Math.PI;
        var degrees = 180.0 * rel / Math.PI;
        return "Z: " + (degrees >= 0 ? "+" : "") + degrees.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Rodrigues: a turn of <paramref name="angle"/> radians about the unit <paramref name="axis"/> (row-major 4x4).</summary>
    public static double[] AxisAngle(Vec3d axis, double angle)
    {
        var (x, y, z) = (axis.X, axis.Y, axis.Z);
        double c = Math.Cos(angle), s = Math.Sin(angle), t = 1 - c;
        return [t * x * x + c, t * x * y - s * z, t * x * z + s * y, 0,
                t * x * y + s * z, t * y * y + c, t * y * z - s * x, 0,
                t * x * z - s * y, t * y * z + s * x, t * z * z + c, 0,
                0, 0, 0, 1];
    }

    public static double[] About(double[] m, Vec3d p) => ModelTransforms.About(m, p.X, p.Y, p.Z);

    public static Vec3d Apply(IReadOnlyList<double> m, Vec3d p) =>
        new(m[0] * p.X + m[1] * p.Y + m[2] * p.Z + m[3], m[4] * p.X + m[5] * p.Y + m[6] * p.Z + m[7], m[8] * p.X + m[9] * p.Y + m[10] * p.Z + m[11]);
}
