namespace Vela.Application.Measure;

/// <summary>PlanarOBB: the minimum area rectangle of a planar patch; the major axis is the longer side, signed so that the first
/// non-zero of z, y, x is positive.</summary>
public readonly record struct PlanarObbResult(Vec3d MajorAxis, Vec3d MinorAxis, double MajorExtent, double MinorExtent);

/// <summary>min_area_obb with convex_hull(Pointfs) (the 2D points scaled to 32-bit integer coordinates, SCALING_FACTOR 1e-5, as
/// the original). The assemble tool rests the grabber of its turn about the centre on the longer side of face 2.</summary>
public static class PlanarObb
{
    private const double Epsilon = 1e-4;
    private const double ScalingFactor = 0.00001;

    public static PlanarObbResult? MinAreaObb(IReadOnlyList<Vec3d> points, Vec3d planeNormal)
    {
        if (points.Count < 2) return null;
        var normalLen = planeNormal.Norm();
        if (normalLen < Epsilon) return null;
        var normal = planeNormal / normalLen;
        var seed = Math.Abs(normal.X) < Math.Abs(normal.Y)
            ? (Math.Abs(normal.X) < Math.Abs(normal.Z) ? Vec3d.UnitX : Vec3d.UnitZ)
            : (Math.Abs(normal.Y) < Math.Abs(normal.Z) ? Vec3d.UnitY : Vec3d.UnitZ);
        var e0 = (seed - normal * seed.Dot(normal)).Normalized();
        var e1 = normal.Cross(e0);
        var projected = points.Select(p => (X: p.Dot(e0), Y: p.Dot(e1))).ToList();
        var hull = ConvexHull(projected);
        if (hull.Count < 2) return null;

        double bestArea = 0, bestUExtent = 0, bestVExtent = 0;
        (double X, double Y) bestU = (1, 0);
        var found = false;
        for (var i = 0; i < hull.Count; i++)
        {
            var next = hull[(i + 1) % hull.Count];
            (double X, double Y) u = (next.X - hull[i].X, next.Y - hull[i].Y);
            var edgeLen = Math.Sqrt(u.X * u.X + u.Y * u.Y);
            if (edgeLen < Epsilon) continue;
            u = (u.X / edgeLen, u.Y / edgeLen);
            (double X, double Y) v = (-u.Y, u.X);
            double minU = double.MaxValue, maxU = -double.MaxValue, minV = double.MaxValue, maxV = -double.MaxValue;
            foreach (var p in hull)
            {
                var pu = p.X * u.X + p.Y * u.Y; var pv = p.X * v.X + p.Y * v.Y;
                minU = Math.Min(minU, pu); maxU = Math.Max(maxU, pu); minV = Math.Min(minV, pv); maxV = Math.Max(maxV, pv);
            }
            double uExtent = maxU - minU, vExtent = maxV - minV, area = uExtent * vExtent;
            if (!found || area + Epsilon < bestArea) { bestArea = area; bestU = u; bestUExtent = uExtent; bestVExtent = vExtent; found = true; }
        }
        if (!found) return null;
        var u3 = e0 * bestU.X + e1 * bestU.Y;
        var v3 = normal.Cross(u3);
        Vec3d major; double majorExtent, minorExtent;
        if (bestUExtent >= bestVExtent) { major = u3; majorExtent = bestUExtent; minorExtent = bestVExtent; }
        else { major = v3; majorExtent = bestVExtent; minorExtent = bestUExtent; }
        var a = major;
        if (a.Z < -Epsilon || Math.Abs(a.Z) <= Epsilon && (a.Y < -Epsilon || Math.Abs(a.Y) <= Epsilon && a.X < 0)) major = -a;
        return new PlanarObbResult(major, normal.Cross(major), majorExtent, minorExtent);
    }

    /// <summary>min_area_obb over triangles: the corners of the triangles (each vertex once) and their area-weighted normal, in the
    /// mesh's own coordinates.</summary>
    public static PlanarObbResult? MinAreaObb(IReadOnlyList<Vec3d> vertices, IReadOnlyList<int> indices, IEnumerable<int> triangles)
    {
        var ids = new List<int>();
        var normal = Vec3d.Zero;
        foreach (var t in triangles)
        {
            if (t < 0 || t * 3 + 2 >= indices.Count) continue;
            int a = indices[t * 3], b = indices[t * 3 + 1], c = indices[t * 3 + 2];
            var usable = true;
            foreach (var vi in new[] { a, b, c }) { if (vi >= 0 && vi < vertices.Count) ids.Add(vi); else usable = false; }
            if (usable) normal += (vertices[b] - vertices[a]).Cross(vertices[c] - vertices[a]);
        }
        ids.Sort();
        var points = ids.Distinct().Select(i => vertices[i]).ToList();
        return MinAreaObb(points, normal);
    }

    /// <summary>Andrew's monotone chain on points scaled to coord_t (int32, truncated), duplicates removed, counter-clockwise,
    /// unscaled back.</summary>
    internal static List<(double X, double Y)> ConvexHull(IEnumerable<(double X, double Y)> points)
    {
        var pts = points.Select(p => (X: (long)(int)(p.X / ScalingFactor), Y: (long)(int)(p.Y / ScalingFactor))).ToList();
        pts.Sort((a, b) => a.X != b.X ? a.X.CompareTo(b.X) : a.Y.CompareTo(b.Y));
        pts = pts.Where((p, i) => i == 0 || p != pts[i - 1]).ToList();
        var result = new List<(double X, double Y)>();
        var n = pts.Count;
        if (n < 3) return result;
        var hull = new (long X, long Y)[2 * n];
        var k = 0;
        static bool Ccw((long X, long Y) a, (long X, long Y) b, (long X, long Y) c)
        {
            var u = b.X * c.Y - b.Y * c.X; var v = a.X * c.Y - a.Y * c.X; var w = a.X * b.Y - a.Y * b.X;
            return u - v + w > 0;
        }
        for (var i = 0; i < n; i++) { while (k >= 2 && !Ccw(pts[i], hull[k - 2], hull[k - 1])) k--; hull[k++] = pts[i]; }
        for (int i = n - 2, t = k + 1; i >= 0; i--) { while (k >= t && !Ccw(pts[i], hull[k - 2], hull[k - 1])) k--; hull[k++] = pts[i]; }
        for (var i = 0; i < k - 1; i++) result.Add((hull[i].X * ScalingFactor, hull[i].Y * ScalingFactor));
        return result;
    }
}
