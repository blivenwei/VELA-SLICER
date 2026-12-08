namespace Vela.Application.Measure;

// D-UI-008 第 1 期：Bambu Studio 2.8.4.57（external/refs/BambuStudio，提交 79df7ae）src/libslic3r/Measure.hpp、
// Measure.cpp、MeasureUtils.hpp 的直译（AGPL-3.0，PrusaSlicer 起源）。行号下称 H:（Measure.hpp）、M:（Measure.cpp）、
// U:（MeasureUtils.hpp）。本文件只有计算，不含本库差异；差异在 SurfaceFeatureGeometry.Measure 一处处理（设计稿第 5 节）。

public readonly record struct Vec3d(double X, double Y, double Z)
{
    public static readonly Vec3d Zero = new(0, 0, 0);
    public static readonly Vec3d UnitX = new(1, 0, 0), UnitY = new(0, 1, 0), UnitZ = new(0, 0, 1);
    public double this[int i] => i == 0 ? X : i == 1 ? Y : Z;
    public static Vec3d operator +(Vec3d a, Vec3d b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static Vec3d operator -(Vec3d a, Vec3d b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static Vec3d operator -(Vec3d a) => new(-a.X, -a.Y, -a.Z);
    public static Vec3d operator *(double s, Vec3d a) => new(s * a.X, s * a.Y, s * a.Z);
    public static Vec3d operator *(Vec3d a, double s) => new(s * a.X, s * a.Y, s * a.Z);
    public static Vec3d operator /(Vec3d a, double s) => new(a.X / s, a.Y / s, a.Z / s);
    public double Dot(Vec3d b) => X * b.X + Y * b.Y + Z * b.Z;
    public Vec3d Cross(Vec3d b) => new(Y * b.Z - Z * b.Y, Z * b.X - X * b.Z, X * b.Y - Y * b.X);
    public double SquaredNorm() => Dot(this);
    public double Norm() => Math.Sqrt(SquaredNorm());
    public Vec3d Normalized() { var n = Norm(); return n > 0 ? this / n : this; }
    public bool IsApproxAbs(Vec3d b, double eps = MeasureCompute.Epsilon) => Math.Abs(X - b.X) < eps && Math.Abs(Y - b.Y) < eps && Math.Abs(Z - b.Z) < eps;
    /// <summary>Eigen isApprox (relative, dummy precision 1e-12): ‖a−b‖ ≤ p·min(‖a‖,‖b‖).</summary>
    public bool IsApproxEigen(Vec3d b) => (this - b).SquaredNorm() <= 1e-24 * Math.Min(SquaredNorm(), b.SquaredNorm());
    public System.Numerics.Vector3 ToVector3() => new((float)X, (float)Y, (float)Z);
    public static Vec3d From(System.Numerics.Vector3 v) => new(v.X, v.Y, v.Z);
}

/// <summary>The numeric order drives the pair swap in GetMeasurement.</summary>
public enum MeasureFeatureType { Undef = 0, Point = 1 << 0, Edge = 1 << 1, Circle = 1 << 2, Plane = 1 << 3 }

/// <summary>Edge: Pt1/Pt2 endpoints, Pt3 optional polygon centre. Circle: Pt1 centre, Pt2 normal, Value radius. Plane: Pt1 normal,
/// Pt2 origin (border centroid), Value plane index + 0.0001. <see cref="PlaneFeatures"/> is the plane's own features, used by
/// edge-plane and circle-plane.</summary>
public sealed record MeasureFeature(MeasureFeatureType Type, Vec3d Pt1, Vec3d Pt2, Vec3d? Pt3 = null, double Value = 0)
{
    public IReadOnlyList<MeasureFeature>? PlaneFeatures { get; init; }
    public static MeasureFeature Point(Vec3d p) => new(MeasureFeatureType.Point, p, Vec3d.Zero);
    public static MeasureFeature Edge(Vec3d a, Vec3d b, Vec3d? centre = null) => new(MeasureFeatureType.Edge, a, b, centre);
    public static MeasureFeature Circle(Vec3d centre, double radius, Vec3d normal) => new(MeasureFeatureType.Circle, centre, normal, null, radius);
    public static MeasureFeature Plane(int index, Vec3d normal, Vec3d origin) => new(MeasureFeatureType.Plane, normal, origin, null, index + 0.0001);
    public Vec3d GetPoint() => Pt1;
    public (Vec3d First, Vec3d Second) GetEdge() => (Pt1, Pt2);
    public (Vec3d Center, double Radius, Vec3d Normal) GetCircle() => (Pt1, Value, Pt2);
    public (int Index, Vec3d Normal, Vec3d Origin) GetPlane() => ((int)Value, Pt1, Pt2);
}

public readonly record struct DistAndPoints(double Dist, Vec3d From, Vec3d To);

/// <summary>Angle in radians.</summary>
public readonly record struct AngleAndEdges(double Angle, Vec3d Center, (Vec3d, Vec3d) E1, (Vec3d, Vec3d) E2, double Radius, bool Coplanar)
{
    public static readonly AngleAndEdges Dummy = new(0, Vec3d.Zero, (Vec3d.Zero, Vec3d.Zero), (Vec3d.Zero, Vec3d.Zero), 0, true);
}

public sealed record MeasurementResult
{
    public AngleAndEdges? Angle { get; set; }
    public DistAndPoints? DistanceInfinite { get; set; }
    public DistAndPoints? DistanceStrict { get; set; }
    public Vec3d? DistanceXyz { get; set; }
    public bool HasDistanceData => DistanceInfinite.HasValue || DistanceStrict.HasValue;
    public bool HasAnyData => Angle.HasValue || DistanceInfinite.HasValue || DistanceStrict.HasValue || DistanceXyz.HasValue;
}

public static class MeasureCompute
{
    public const double Epsilon = 1e-4;

    public static Vec3d EdgeDirection(Vec3d from, Vec3d to) => (to - from).Normalized();
    public static Vec3d EdgeDirection((Vec3d, Vec3d) e) => EdgeDirection(e.Item1, e.Item2);
    public static bool AreParallel(Vec3d v1, Vec3d v2) => Math.Abs(Math.Abs(v1.Dot(v2)) - 1.0) < Epsilon;
    public static bool ArePerpendicular(Vec3d v1, Vec3d v2) => Math.Abs(v1.Dot(v2)) < Epsilon;
    public static bool AreParallel((Vec3d, Vec3d) e1, (Vec3d, Vec3d) e2) => AreParallel(e1.Item2 - e1.Item1, e2.Item2 - e2.Item1);

    // Eigen::Hyperplane<double,3>(n, p): offset = -n·p.
    private static double SignedDistance(Vec3d n, Vec3d origin, Vec3d p) => n.Dot(p) - n.Dot(origin);
    internal static double PlaneAbsDistance(Vec3d n, Vec3d origin, Vec3d p) => Math.Abs(SignedDistance(n, origin, p));
    internal static Vec3d PlaneProjection(Vec3d n, Vec3d origin, Vec3d p) => p - SignedDistance(n, origin, p) * n;
    private static Vec3d LineProjection(Vec3d o, Vec3d d, Vec3d p) => o + d * d.Dot(p - o);
    private static double LineDistance(Vec3d o, Vec3d d, Vec3d p) { var v = p - o; return (v - d * d.Dot(v)).Norm(); }
    private static Vec3d LinePlaneIntersection(Vec3d a, Vec3d b, Vec3d n, Vec3d origin)
    {
        var d = (b - a).Normalized();
        var t = -(n.Dot(a) - n.Dot(origin)) / n.Dot(d);
        return a + t * d;
    }

    internal static Vec3d[] OrthonormalBasis(Vec3d v)
    {
        var r2 = v.Normalized(); var a = new[] { Math.Abs(r2.X), Math.Abs(r2.Y), Math.Abs(r2.Z) };
        var index = 0; for (var i = 1; i < 3; i++) if (a[i] > a[index]) index = i;
        var r0 = index switch
        {
            0 => new Vec3d(r2.Y, -r2.X, 0.0).Normalized(),
            1 => new Vec3d(0.0, r2.Z, -r2.Y).Normalized(),
            _ => new Vec3d(-r2.Z, 0.0, r2.X).Normalized(),
        };
        return [r0, r2.Cross(r0).Normalized(), r2];
    }

    internal static Vec3d GetOrthogonal(Vec3d v, bool unitLength)
    {
        var c = new[] { v.X, v.Y, v.Z }; var cmax = Math.Abs(c[0]); var imax = 0;
        for (var i = 1; i < 3; i++) { var x = Math.Abs(c[i]); if (x > cmax) { cmax = x; imax = i; } }
        var r = new double[3]; var inext = imax + 1; if (inext == 3) inext = 0;
        r[imax] = c[inext]; r[inext] = -c[imax];
        if (unitLength) { var inv = 1.0 / Math.Sqrt(r[imax] * r[imax] + r[inext] * r[inext]); r[imax] *= inv; r[inext] *= inv; }
        return new(r[0], r[1], r[2]);
    }

    /// <summary>Plane frame: any rotation taking the normal to Z gives the same 3D results here, because only in-plane
    /// intersections are taken and mapped back.</summary>
    internal readonly struct PlaneFrame(Vec3d normal)
    {
        private readonly Vec3d[] b = OrthonormalBasis(normal);
        public (double X, double Y, double Z) To(Vec3d p) => (b[0].Dot(p), b[1].Dot(p), b[2].Dot(p));
        public Vec3d From(double x, double y, double z) => x * b[0] + y * b[1] + z * b[2];
    }

    private static (double X, double Y) Intersect2d((double X, double Y) p0, (double X, double Y) p1, (double X, double Y) q0, (double X, double Y) q1)
    {
        static (double A, double B, double C) Through((double X, double Y) a, (double X, double Y) b)
        {
            var dx = b.X - a.X; var dy = b.Y - a.Y; var len = Math.Sqrt(dx * dx + dy * dy);
            var nx = len > 0 ? -dy / len : -dy; var ny = len > 0 ? dx / len : dx;
            return (nx, ny, -(a.X * nx + a.Y * ny));
        }
        var l = Through(p0, p1); var o = Through(q0, q1);
        var det = l.A * o.B - l.B * o.A;
        if (Math.Abs(det) <= 1e-12)
            return Math.Abs(l.B) > Math.Abs(l.A) ? (l.B, -l.C / l.B - l.A) : (-l.C / l.A - l.B, l.A);
        var inv = 1 / det;
        return (inv * (l.B * o.C - o.B * l.C), inv * (o.A * l.C - l.A * o.C));
    }

    public static AngleAndEdges AngleEdgeEdge((Vec3d First, Vec3d Second) e1, (Vec3d First, Vec3d Second) e2)
    {
        if (AreParallel(e1, e2)) return AngleAndEdges.Dummy;
        var e1Unit = EdgeDirection(e1.First, e1.Second);
        var e2Unit = EdgeDirection(e2.First, e2.Second);
        var normal = e1Unit.Cross(e2Unit).Normalized();
        var e11Proj = PlaneProjection(normal, e1.First, e1.First);
        var e12Proj = PlaneProjection(normal, e1.First, e1.Second);
        var e21Proj = PlaneProjection(normal, e1.First, e2.First);
        var e22Proj = PlaneProjection(normal, e1.First, e2.Second);
        var coplanar = (e2.First - e21Proj).Norm() < Epsilon && (e2.Second - e22Proj).Norm() < Epsilon;
        var frame = new PlaneFrame(normal);
        var e11 = frame.To(e11Proj); var e12 = frame.To(e12Proj); var e21 = frame.To(e21Proj); var e22 = frame.To(e22Proj);
        var c2 = Intersect2d((e11.X, e11.Y), (e12.X, e12.Y), (e21.X, e21.Y), (e22.X, e22.Y));
        var center = frame.From(c2.X, c2.Y, e11.Z);
        static double Sq((double X, double Y) c, (double X, double Y, double Z) p) => (c.X - p.X) * (c.X - p.X) + (c.Y - p.Y) * (c.Y - p.Y);
        var outE1 = e1; var outE2 = e2;
        if (Sq(c2, e11) > Sq(c2, e12)) { (e11Proj, e12Proj) = (e12Proj, e11Proj); outE1 = (e1.Second, e1.First); e1Unit = -e1Unit; }
        if (Sq(c2, e21) > Sq(c2, e22)) { (e21Proj, e22Proj) = (e22Proj, e21Proj); outE2 = (e2.Second, e2.First); e2Unit = -e2Unit; }
        var angle = Math.Acos(Math.Clamp(e1Unit.Dot(e2Unit), -1.0, 1.0));
        var e1Mid = 0.5 * (e11Proj + e12Proj); var e2Mid = 0.5 * (e21Proj + e22Proj);
        var radius = Math.Min((center - e1Mid).Norm(), (center - e2Mid).Norm());
        return new(angle, center, outE1, outE2, radius, coplanar);
    }

    public static AngleAndEdges AngleEdgePlane((Vec3d First, Vec3d Second) e, (int Index, Vec3d Normal, Vec3d Origin) p)
    {
        var (_, normal, origin) = p;
        var e1e2Unit = EdgeDirection(e);
        if (ArePerpendicular(e1e2Unit, normal)) return AngleAndEdges.Dummy;
        var inters = LinePlaneIntersection(e.First, e.Second, normal, origin);
        var e1 = e.First; var e2 = e.Second;
        if ((e1 - inters).SquaredNorm() > (e2 - inters).SquaredNorm()) { (e1, e2) = (e2, e1); e1e2Unit = -e1e2Unit; }
        if (AreParallel(e1e2Unit, normal))
        {
            var basis = OrthonormalBasis(e1e2Unit);
            var r = (0.5 * (e1 + e2) - inters).Norm();
            var dir = basis[1].Dot(origin - inters) >= 0.0 ? basis[1] : -basis[1];
            var onPlane = (inters, inters + r * dir);
            if (!inters.IsApproxEigen(e1)) onPlane = (onPlane.Item1 + r * dir, onPlane.Item2 + r * dir);
            return new(0.5 * Math.PI, inters, (e1, e2), onPlane, r, inters.IsApproxEigen(e1));
        }
        var e1e2 = e2 - e1; var len = e1e2.Norm();
        var temp = normal.Cross(e1e2);
        var unit = normal.Cross(temp).Normalized();
        var edgeOnPlane = (origin, origin + len * unit);
        var test = (edgeOnPlane.Item2 - edgeOnPlane.Item1).Cross(e1e2);
        if (test.Dot(temp) < 0.0) edgeOnPlane = (origin, origin - len * unit);
        var ret = AngleEdgeEdge((e1, e2), edgeOnPlane);
        return ret with { Radius = (inters - 0.5 * (e1 + e2)).Norm() };
    }

    public static AngleAndEdges AnglePlanePlane((int Index, Vec3d Normal, Vec3d Origin) p1, (int Index, Vec3d Normal, Vec3d Origin) p2)
    {
        var (_, n1, o1) = p1; var (_, n2, o2) = p2;
        if (AreParallel(n1, n2)) return AngleAndEdges.Dummy;
        // Intersection line between planes. Any point on the line gives the same projections below, so the minimum-norm point is used
        // (the original solves the 2x3 system by colPivHouseholderQr).
        var cross = n1.Cross(n2); var dot = n1.Dot(n2); var d1 = o1.Dot(n1); var d2 = o2.Dot(n2);
        var lineOrigin = (n1 * (d1 - dot * d2) + n2 * (d2 - dot * d1)) / cross.SquaredNorm();
        var lineDir = cross.Normalized();
        var o1Proj = LineProjection(lineOrigin, lineDir, o1);
        var o2Proj = LineProjection(lineOrigin, lineDir, o2);
        var u1 = (o1 - o1Proj).Normalized(); var u2 = (o2 - o2Proj).Normalized();
        var radius = Math.Max(10.0, Math.Max((o1 - o1Proj).Norm(), (o2 - o2Proj).Norm()));
        var ret = AngleEdgeEdge((o1Proj + radius * u1, o1Proj + 2.0 * radius * u1), (o2Proj + radius * u2, o2Proj + 2.0 * radius * u2));
        return ret with { Radius = radius };
    }

    /// <summary><paramref name="dealCircleResult"/> as the original (circle results go to the centre, used by the assembly gizmo).
    /// <paramref name="segmentClosestPoints"/> takes the edge-edge distance from the analytic closest points of the two segments
    /// instead of the endpoint combinations; false gives the original.</summary>
    public static MeasurementResult GetMeasurement(MeasureFeature a, MeasureFeature b, bool dealCircleResult = false, bool segmentClosestPoints = false)
    {
        if (a.Type == MeasureFeatureType.Undef || b.Type == MeasureFeatureType.Undef) throw new ArgumentException("Undefined measure feature.");
        var swap = (int)a.Type > (int)b.Type;
        var f1 = swap ? b : a; var f2 = swap ? a : b;
        var result = new MeasurementResult();

        if (f1.Type == MeasureFeatureType.Point)
        {
            if (f2.Type == MeasureFeatureType.Point)
            {
                var diff = f2.GetPoint() - f1.GetPoint();
                result.DistanceStrict = new(diff.Norm(), f1.GetPoint(), f2.GetPoint());
                result.DistanceXyz = diff;
            }
            else if (f2.Type == MeasureFeatureType.Edge)
            {
                var (s, e) = f2.GetEdge(); var dir = (e - s).Normalized();
                var distInf = LineDistance(s, dir, f1.GetPoint());
                var proj = LineProjection(s, dir, f1.GetPoint());
                var lenSq = (e - s).SquaredNorm(); var dsSq = (proj - s).SquaredNorm(); var deSq = (proj - e).SquaredNorm();
                if (dsSq < lenSq && deSq < lenSq) result.DistanceStrict = new(distInf, f1.GetPoint(), proj);
                else
                {
                    var sCloser = dsSq < deSq;
                    result.DistanceStrict = new(Math.Sqrt(Math.Min(dsSq, deSq) + distInf * distInf), f1.GetPoint(), sCloser ? s : e);
                }
                result.DistanceInfinite = new(distInf, f1.GetPoint(), proj);
            }
            else if (f2.Type == MeasureFeatureType.Circle)
            {
                var (c, radius, n) = f2.GetCircle();
                var proj = PlaneProjection(n, c, f1.GetPoint());
                if (dealCircleResult)
                    result.DistanceStrict = new((f1.GetPoint() - c).Norm(), f1.GetPoint(), c);
                else if (proj.IsApproxEigen(c))
                {
                    // The original measures from the centre and drops the point's height above the circle plane; every rim point is
                    // sqrt(r^2 + h^2) away.
                    var rim = c + radius * GetOrthogonal(n, true);
                    result.DistanceStrict = new((f1.GetPoint() - rim).Norm(), f1.GetPoint(), rim);
                }
                else
                {
                    var dist = Math.Sqrt(Math.Pow((proj - c).Norm() - radius, 2.0) + (f1.GetPoint() - proj).SquaredNorm());
                    result.DistanceStrict = new(dist, f1.GetPoint(), c + radius * (proj - c).Normalized());
                }
            }
            else if (f2.Type == MeasureFeatureType.Plane)
            {
                var (_, normal, pt) = f2.GetPlane();
                result.DistanceInfinite = new(PlaneAbsDistance(normal, pt, f1.GetPoint()), f1.GetPoint(), PlaneProjection(normal, pt, f1.GetPoint()));
            }
        }
        else if (f1.Type == MeasureFeatureType.Edge)
        {
            if (f2.Type == MeasureFeatureType.Edge)
            {
                var e1 = f1.GetEdge(); var e2 = f2.GetEdge();
                if (segmentClosestPoints) result.DistanceInfinite = SegmentSegment(e1, e2);
                else
                {
                    var distances = new List<DistAndPoints>
                    {
                        new((e2.First - e1.First).Norm(), e1.First, e2.First),
                        new((e2.Second - e1.First).Norm(), e1.First, e2.Second),
                        new((e2.First - e1.Second).Norm(), e1.Second, e2.First),
                        new((e2.Second - e1.Second).Norm(), e1.Second, e2.Second),
                    };
                    void AddPointEdge(Vec3d v, (Vec3d First, Vec3d Second) e)
                    {
                        var res = GetMeasurement(MeasureFeature.Point(v), MeasureFeature.Edge(e.First, e.Second));
                        var distance = res.DistanceStrict!.Value.Dist; var v2 = res.DistanceStrict.Value.To;
                        var e1e2 = e.Second - e.First; var e1v2 = v2 - e.First;
                        if (e1v2.Dot(e1e2) >= 0.0 && e1v2.Norm() < e1e2.Norm()) distances.Add(new(distance, v, v2));
                    }
                    AddPointEdge(e1.First, e2); AddPointEdge(e1.Second, e2); AddPointEdge(e2.First, e1); AddPointEdge(e2.Second, e1);
                    result.DistanceInfinite = MinByDist(distances);
                }
                result.Angle = AngleEdgeEdge(f1.GetEdge(), f2.GetEdge());
            }
            else if (f2.Type == MeasureFeatureType.Circle)
            {
                var e = f1.GetEdge(); var (center, _, _) = f2.GetCircle();
                var e1e2 = e.Second - e.First; var e1e2Unit = e1e2.Normalized();
                var distances = new List<DistAndPoints>
                {
                    GetMeasurement(MeasureFeature.Point(e.First), f2).DistanceStrict!.Value,
                    GetMeasurement(MeasureFeature.Point(e.Second), f2).DistanceStrict!.Value,
                };
                var inter = LinePlaneIntersection(e.First, e.Second, e1e2Unit, center);
                var e1Inter = inter - e.First;
                if (e1Inter.Dot(e1e2) >= 0.0 && e1Inter.Norm() < e1e2.Norm()) distances.Add(GetMeasurement(MeasureFeature.Point(inter), f2).DistanceStrict!.Value);
                var it = MinByDist(distances);
                result.DistanceInfinite = !dealCircleResult ? it : new((it.From - center).Norm(), it.From, center);
            }
            else if (f2.Type == MeasureFeatureType.Plane)
            {
                var (from, to) = f1.GetEdge(); var plane = f2.GetPlane();
                var edgeUnit = (to - from).Normalized();
                if (ArePerpendicular(edgeUnit, plane.Normal))
                    result.DistanceInfinite = MinByDist([
                        new(PlaneAbsDistance(plane.Normal, plane.Origin, from), from, PlaneProjection(plane.Normal, plane.Origin, from)),
                        new(PlaneAbsDistance(plane.Normal, plane.Origin, to), to, PlaneProjection(plane.Normal, plane.Origin, to))]);
                else if (DistanceToPlaneEdges(f2, f1, segmentClosestPoints) is { } d) result.DistanceInfinite = d;
                result.Angle = AngleEdgePlane(f1.GetEdge(), plane);
            }
        }
        else if (f1.Type == MeasureFeatureType.Circle)
        {
            if (f2.Type == MeasureFeatureType.Circle) CircleCircle(f1, f2, dealCircleResult, result);
            else if (f2.Type == MeasureFeatureType.Plane)
            {
                var (center, _, normal1) = f1.GetCircle(); var (_, normal2, origin2) = f2.GetPlane();
                var coplanar = AreParallel(normal1, normal2) && PlaneAbsDistance(normal1, center, origin2) < Epsilon;
                if (!coplanar)
                    result.DistanceInfinite = DistanceToPlaneEdges(f2, f1, segmentClosestPoints)
                        ?? new(PlaneAbsDistance(normal2, origin2, center), center, PlaneProjection(normal2, origin2, center));
                else result.DistanceStrict = new(0, center, origin2);
            }
        }
        else if (f1.Type == MeasureFeatureType.Plane)
        {
            var (_, normal1, pt1) = f1.GetPlane(); var (_, normal2, pt2) = f2.GetPlane();
            if (AreParallel(normal1, normal2))
                result.DistanceInfinite = new(PlaneAbsDistance(normal2, pt2, pt1), pt1, PlaneProjection(normal2, pt2, pt1));
            else result.Angle = AnglePlanePlane(f1.GetPlane(), f2.GetPlane());
        }

        if (swap)
        {
            if (result.DistanceInfinite is { } di) result.DistanceInfinite = di with { From = di.To, To = di.From };
            if (result.DistanceStrict is { } ds) result.DistanceStrict = ds with { From = ds.To, To = ds.From };
        }
        return result;
    }

    /// <summary>Minimum distance_infinite from the plane's edges to the other feature; any edge without one clears the list
    /// (original). A plane without plane features gives none.</summary>
    private static DistAndPoints? DistanceToPlaneEdges(MeasureFeature plane, MeasureFeature other, bool segmentClosestPoints)
    {
        if (plane.PlaneFeatures is not { } features) return null;
        var distances = new List<DistAndPoints>();
        foreach (var sf in features)
        {
            if (sf.Type != MeasureFeatureType.Edge) continue;
            var m = GetMeasurement(sf, other, false, segmentClosestPoints);
            if (m.DistanceInfinite is not { } d) { distances.Clear(); break; }
            distances.Add(d);
        }
        return distances.Count == 0 ? null : MinByDist(distances);
    }

    private static DistAndPoints MinByDist(List<DistAndPoints> d)
    {   // std::min_element: first minimum wins
        var best = d[0]; for (var i = 1; i < d.Count; i++) if (d[i].Dist < best.Dist) best = d[i];
        return best;
    }

    /// <summary>Exact closest points between two segments (clamped parametric solution).</summary>
    private static DistAndPoints SegmentSegment((Vec3d First, Vec3d Second) e1, (Vec3d First, Vec3d Second) e2)
    {
        var p = e1.First; var q = e2.First; var u = e1.Second - p; var v = e2.Second - q; var w = p - q;
        var aa = u.Dot(u); var bb = u.Dot(v); var cc = v.Dot(v); var dd = u.Dot(w); var ee = v.Dot(w); var den = aa * cc - bb * bb;
        var s = den > 1e-15 ? Math.Clamp((bb * ee - cc * dd) / den, 0, 1) : 0;
        var t = Math.Clamp((bb * s + ee) / Math.Max(cc, 1e-20), 0, 1);
        s = Math.Clamp((bb * t - dd) / Math.Max(aa, 1e-20), 0, 1);
        var a = p + s * u; var b = q + t * v;
        return new((b - a).Norm(), a, b);
    }

    /// <summary>Circle-circle distance (GTE DistCircle3Circle3 adaptation).</summary>
    private static void CircleCircle(MeasureFeature f1, MeasureFeature f2, bool dealCircleResult, MeasurementResult result)
    {
        var (c0, r0, n0) = f1.GetCircle(); var (c1, r1, n1) = f2.GetCircle();
        var candidates = new (double SqrDistance, Vec3d Circle0Closest, Vec3d Circle1Closest)[16];
        const double zero = 0.0;
        var D = c1 - c0;
        if (!AreParallel(n0, n1))
        {
            const double one = 1.0, two = 2.0;
            var r0sqr = r0 * r0; var r1sqr = r1 * r1;
            var basis = OrthonormalBasis(n1); var U1 = basis[0]; var V1 = basis[1];
            var N0xD = n0.Cross(D); var N0xU1 = n0.Cross(U1); var N0xV1 = n0.Cross(V1);
            var a0 = r1 * D.Dot(U1); var a1 = r1 * D.Dot(V1); var a2 = N0xD.Dot(N0xD); var a3 = r1 * N0xD.Dot(N0xU1);
            var a4 = r1 * N0xD.Dot(N0xV1); var a5 = r1sqr * N0xU1.Dot(N0xU1); var a6 = r1sqr * N0xU1.Dot(N0xV1); var a7 = r1sqr * N0xV1.Dot(N0xV1);
            var p0 = new Polynomial1(a2 + a7, two * a3, a5 - a7);
            var p1 = new Polynomial1(two * a4, two * a6);
            var p2 = new Polynomial1(zero, a1);
            var p3 = new Polynomial1(-a0);
            var p4 = new Polynomial1(-a6, a4, two * a6);
            var p5 = new Polynomial1(-a3, a7 - a5);
            var tmp0 = new Polynomial1(one, zero, -one);
            var tmp1 = p2 * p2 + tmp0 * p3 * p3;
            var tmp2 = two * p2 * p3;
            var tmp3 = p4 * p4 + tmp0 * p5 * p5;
            var tmp4 = two * p4 * p5;
            var p6 = p0 * tmp1 + tmp0 * p1 * tmp2 - r0sqr * tmp3;
            var p7 = p0 * tmp2 + p1 * tmp1 - r0sqr * tmp4;

            const uint maxIterations = 128;
            var roots = new double[8];
            var uniqueRoots = new SortedSet<double>();
            var numPairs = 0; var pairs = new (double Cs, double Sn)[16];
            if (p7.Degree > 0 || p7[0] != zero)
            {
                var phi = p6 * p6 - tmp0 * p7 * p7;
                var numRoots = RootsPolynomial.Find((int)phi.Degree, phi.Coefficients, maxIterations, roots);
                for (var i = 0; i < numRoots; i++) uniqueRoots.Add(roots[i]);
                foreach (var cs in uniqueRoots)
                {
                    if (Math.Abs(cs) > one) continue;
                    var temp = p7.Evaluate(cs);
                    if (temp != zero) pairs[numPairs++] = (cs, -p6.Evaluate(cs) / temp);
                    else
                    {
                        var sn = Math.Sqrt(Math.Max(one - cs * cs, zero));
                        pairs[numPairs++] = (cs, sn);
                        if (sn != zero) pairs[numPairs++] = (cs, -sn);
                    }
                }
            }
            else
            {
                var numRoots = RootsPolynomial.Find((int)p6.Degree, p6.Coefficients, maxIterations, roots);
                for (var i = 0; i < numRoots; i++) uniqueRoots.Add(roots[i]);
                foreach (var cs in uniqueRoots)
                {
                    if (Math.Abs(cs) > one) continue;
                    var sn = Math.Sqrt(Math.Max(one - cs * cs, zero));
                    pairs[numPairs++] = (cs, sn);
                    if (sn != zero) pairs[numPairs++] = (cs, -sn);
                }
            }

            for (var i = 0; i < numPairs; i++)
            {
                var delta = D + r1 * (pairs[i].Cs * U1 + pairs[i].Sn * V1);
                var circle1Closest = c0 + delta;
                var n0dDelta = n0.Dot(delta);
                var lenN0xDelta = n0.Cross(delta).Norm();
                if (lenN0xDelta > 0.0)
                {
                    var diff = lenN0xDelta - r0;
                    delta -= n0dDelta * n0;
                    candidates[i] = (n0dDelta * n0dDelta + diff * diff, c0 + r0 * delta.Normalized(), circle1Closest);
                }
                else
                {
                    var r0U0 = r0 * GetOrthogonal(n0, true);
                    var diff = delta - r0U0;
                    candidates[i] = (diff.Dot(diff), c0 + r0U0, circle1Closest);
                }
            }
            // std::sort on the first numPairs (strict weak order on sqrDistance; ties keep no defined order — stable here).
            Array.Sort(candidates.Select(c => c.SqrDistance).Take(numPairs).ToArray(), candidates, 0, numPairs);
        }
        else
        {
            var n0dD = n0.Dot(D);
            var normProj = n0dD * n0;
            var compProj = D - normProj;
            var U = compProj; var d = U.Norm(); U = U.Normalized();
            var dmr1 = d - r1; double distance; Vec3d cc0, cc1;
            if (dmr1 >= r0) { distance = dmr1 - r0; cc0 = c0 + r0 * U; cc1 = c1 - r1 * U; }
            else
            {
                var dpr1 = d + r1;
                if (dpr1 <= r0)
                {
                    distance = r0 - dpr1;
                    if (d > 0.0) { cc0 = c0 + r0 * U; cc1 = c1 + r1 * U; }
                    else { U = GetOrthogonal(n0, true); cc0 = c0 + r0 * U; cc1 = c1 + r1 * U; }
                }
                else if (dmr1 <= -r0)
                {
                    distance = -r0 - dmr1;
                    if (d > 0.0) { cc0 = c0 - r0 * U; cc1 = c1 - r1 * U; }
                    else { U = GetOrthogonal(n0, true); cc0 = c0 + r0 * U; cc1 = c1 + r1 * U; }
                }
                else
                {
                    // The projected circles cross: the closest points sit over a crossing point, one axial gap apart.
                    var V = n0.Cross(d > 0.0 ? U : GetOrthogonal(n0, true)).Normalized();
                    if (d <= 0.0) U = GetOrthogonal(n0, true);
                    var a = d > 0.0 ? (d * d + r0 * r0 - r1 * r1) / (2.0 * d) : r0;
                    var b = Math.Sqrt(Math.Max(0.0, r0 * r0 - a * a));
                    cc0 = c0 + a * U + b * V; cc1 = cc0 + normProj;
                    distance = 0.0;
                }
            }
            // The original keeps only the in-plane distance and, for crossing circles, measures centre to centre; the axial gap
            // between the two parallel planes is part of the distance here.
            distance = (cc1 - cc0).Norm();
            candidates[0] = (distance * distance, cc0, cc1);
        }
        if (!dealCircleResult)
            result.DistanceInfinite = new(Math.Sqrt(candidates[0].SqrDistance), candidates[0].Circle0Closest, candidates[0].Circle1Closest);
        else result.DistanceStrict = new((c0 - c1).Norm(), c0, c1);
    }
}

/// <summary>Polynomial1 (GTE adaptation).</summary>
internal sealed class Polynomial1
{
    private double[] c;
    public Polynomial1(params double[] values) { c = (double[])values.Clone(); EliminateLeadingZeros(); }
    private Polynomial1(uint degree, bool _) { c = new double[degree + 1]; }
    public double[] Coefficients => c;
    public uint Degree => (uint)(c.Length - 1);
    public double this[uint i] { get => c[i]; set => c[i] = value; }
    private void EliminateLeadingZeros()
    {
        if (c.Length <= 1) return;
        int leading; for (leading = c.Length - 1; leading > 0; --leading) if (c[leading] != 0.0) break;
        Array.Resize(ref c, leading + 1);
    }
    public double Evaluate(double t)
    {
        var i = c.Length; var result = c[--i];
        for (--i; i >= 0; --i) { result *= t; result += c[i]; }
        return result;
    }
    public static Polynomial1 operator *(Polynomial1 p0, Polynomial1 p1)
    {   // the original does not eliminate leading zeros here
        var r = new Polynomial1(p0.Degree + p1.Degree, true);
        for (uint i0 = 0; i0 <= p0.Degree; ++i0) for (uint i1 = 0; i1 <= p1.Degree; ++i1) r[i0 + i1] += p0[i0] * p1[i1];
        return r;
    }
    public static Polynomial1 operator +(Polynomial1 p0, Polynomial1 p1) => AddSub(p0, p1, 1);
    public static Polynomial1 operator -(Polynomial1 p0, Polynomial1 p1) => AddSub(p0, p1, -1);
    private static Polynomial1 AddSub(Polynomial1 p0, Polynomial1 p1, double sign)
    {
        var r = new Polynomial1(Math.Max(p0.Degree, p1.Degree), true);
        for (uint i = 0; i <= r.Degree; ++i) r[i] = (i <= p0.Degree ? p0[i] : 0) + sign * (i <= p1.Degree ? p1[i] : 0);
        r.EliminateLeadingZeros();
        return r;
    }
    public static Polynomial1 operator *(double s, Polynomial1 p)
    {
        var r = new Polynomial1(p.Degree, true);
        for (uint i = 0; i <= p.Degree; ++i) r[i] = s * p[i];
        return r;
    }
}

/// <summary>RootsPolynomial (GTE adaptation).</summary>
internal static class RootsPolynomial
{
    public static int Find(int degree, double[] c, uint maxIterations, double[] roots)
    {
        if (degree < 0) return 0;
        while (degree >= 0 && c[degree] == 0.0) --degree;
        if (degree > 0)
        {
            var invLeading = 1.0 / c[degree]; var maxValue = 0.0;
            for (var i = 0; i < degree; ++i) { var v = Math.Abs(c[i] * invLeading); if (v > maxValue) maxValue = v; }
            var bound = 1.0 + maxValue;
            return FindRecursive(degree, c, -bound, bound, maxIterations, roots);
        }
        if (degree == 0) return 0;
        roots[0] = 0.0; return 1;
    }

    /// <summary>Bisection on [tmin,tmax] when p(tmin)·p(tmax) ≤ 0.</summary>
    private static bool Find(int degree, double[] c, double tmin, double tmax, uint maxIterations, out double root)
    {
        root = 0;
        var pmin = Evaluate(degree, c, tmin);
        if (pmin == 0.0) { root = tmin; return true; }
        var pmax = Evaluate(degree, c, tmax);
        if (pmax == 0.0) { root = tmax; return true; }
        if (pmin * pmax > 0.0) return false;
        if (tmin >= tmax) return false;
        for (uint i = 1; i <= maxIterations; ++i)
        {
            root = 0.5 * (tmin + tmax);
            if (root == tmin || root == tmax) break;
            var p = Evaluate(degree, c, root);
            var product = p * pmin;
            if (product < 0.0) { tmax = root; pmax = p; }
            else if (product > 0.0) { tmin = root; pmin = p; }
            else break;
        }
        return true;
    }

    private static int FindRecursive(int degree, double[] c, double tmin, double tmax, uint maxIterations, double[] roots)
    {
        double root;
        if (degree == 1)
        {
            int numRoots;
            if (c[1] != 0.0) { root = -c[0] / c[1]; numRoots = 1; }
            else if (c[0] == 0.0) { root = 0.0; numRoots = 1; }
            else { root = 0.0; numRoots = 0; }
            if (numRoots > 0 && tmin <= root && root <= tmax) { roots[0] = root; return 1; }
            return 0;
        }
        var derivDegree = degree - 1;
        var derivCoeff = new double[derivDegree + 1];
        var derivRoots = new double[derivDegree];
        for (int i = 0, ip1 = 1; i <= derivDegree; ++i, ++ip1) derivCoeff[i] = c[ip1] * ip1 / degree;
        var numDerivRoots = FindRecursive(degree - 1, derivCoeff, tmin, tmax, maxIterations, derivRoots);
        var count = 0;
        if (numDerivRoots > 0)
        {
            if (Find(degree, c, tmin, derivRoots[0], maxIterations, out root)) roots[count++] = root;
            for (int i = 0, ip1 = 1; i <= numDerivRoots - 2; ++i, ++ip1)
                if (Find(degree, c, derivRoots[i], derivRoots[ip1], maxIterations, out root)) roots[count++] = root;
            if (Find(degree, c, derivRoots[numDerivRoots - 1], tmax, maxIterations, out root)) roots[count++] = root;
        }
        else if (Find(degree, c, tmin, tmax, maxIterations, out root)) roots[count++] = root;
        return count;
    }

    private static double Evaluate(int degree, double[] c, double t)
    {
        var i = degree; var result = c[i];
        while (--i >= 0) result = t * result + c[i];
        return result;
    }
}
