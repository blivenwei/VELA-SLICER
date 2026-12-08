using System.Numerics;
using Vela.Contracts;

namespace Vela.Application;

/// <summary>The faces offered by the place-on-face tool in its convex hull mode, after Bambu Studio GLGizmoFlatten::update_planes:
/// the convex hull of the object's model parts, its facets grouped by normal over shared edges; tiny faces dropped; outlines
/// shrunk 10 % towards the centre, rounded and lifted 0.1 mm; sorted by area, at most 30 kept when any face is under 5 mm², at
/// most 254 otherwise. Works in world coordinates of the shown instance, which measure the same as Bambu's object
/// coordinates.</summary>
public static class FlattenPlanes
{
    private const double MinimalArea = 1.0, ExpectedMinimalArea = 5.0, MinimalSide = 1.0, MinimalAngleDegrees = 1.0;
    private const int PlaneCount = 30, MaximumPlanes = 254;

    /// <summary>The faces of the convex hull of <paramref name="parts"/> (each mesh with its world matrix, System.Numerics
    /// row-vector convention). Empty when the hull is degenerate or every face is too small.</summary>
    public static IReadOnlyList<FlattenPlane> Compute(IReadOnlyList<(MeshData Mesh, Matrix4x4 World)> parts, CancellationToken ct = default)
    {
        var count = parts.Sum(p => p.Mesh.Vertices.Length / 3);
        var xyz = new float[count * 3];
        var at = 0;
        foreach (var (mesh, world) in parts)
        {
            var v = mesh.Vertices.AsSpan();
            for (var i = 0; i + 2 < v.Length; i += 3)
            {
                var w = Vector3.Transform(new Vector3(v[i], v[i + 1], v[i + 2]), world);
                xyz[at++] = w.X; xyz[at++] = w.Y; xyz[at++] = w.Z;
            }
        }
        ct.ThrowIfCancellationRequested();
        var (hv, ht) = ConvexHull3D.Compute(xyz.AsSpan(0, at));
        ct.ThrowIfCancellationRequested();
        return FromHull(hv, ht);
    }

    internal static IReadOnlyList<FlattenPlane> FromHull(float[] hv, int[] ht)
    {
        var facets = ht.Length / 3;
        if (facets == 0) return [];
        Vector3d P(int k) => new(hv[3 * k], hv[3 * k + 1], hv[3 * k + 2]);
        Vector3 F(int k) => new(hv[3 * k], hv[3 * k + 1], hv[3 * k + 2]);
        var normals = new Vector3[facets];
        for (var f = 0; f < facets; f++)
        {
            var a = F(ht[3 * f]); var b = F(ht[3 * f + 1]); var c = F(ht[3 * f + 2]);
            var n = Vector3.Cross(b - a, c - a);
            normals[f] = n.LengthSquared() > 0 ? Vector3.Normalize(n) : Vector3.Zero;
        }
        var owner = new Dictionary<long, int>(facets * 3, EdgeKeyComparer.Instance);
        static long Key(int a, int b) => ((long)a << 32) | (uint)b;
        for (var f = 0; f < facets; f++)
            for (var j = 0; j < 3; j++) owner[Key(ht[3 * f + j], ht[3 * f + (j + 1) % 3])] = f;
        var visited = new bool[facets];
        var queue = new Stack<int>();
        var groups = new List<(List<Vector3d> Points, Vector3 Normal)>();
        for (var seed = 0; seed < facets; seed++)
        {
            if (visited[seed]) continue;
            var normal = normals[seed];
            var points = new List<Vector3d>();
            queue.Push(seed);
            var first = true;
            while (queue.Count > 0)
            {
                var f = queue.Pop();
                if (!first && visited[f]) continue;
                first = false;
                var n = normals[f];
                if (Math.Abs(n.X - normal.X) >= 0.001 || Math.Abs(n.Y - normal.Y) >= 0.001 || Math.Abs(n.Z - normal.Z) >= 0.001) continue;
                visited[f] = true;
                for (var j = 0; j < 3; j++) points.Add(P(ht[3 * f + j]));
                for (var j = 0; j < 3; j++)
                    if (owner.TryGetValue(Key(ht[3 * f + (j + 1) % 3], ht[3 * f + j]), out var neighbour) && !visited[neighbour]) queue.Push(neighbour);
            }
            if (points.Count == 3 && ((points[0] - points[1]).Length < MinimalSide || (points[0] - points[2]).Length < MinimalSide
                || (points[1] - points[2]).Length < MinimalSide)) continue;
            groups.Add((points, normal));
        }

        var planes = new List<FlattenPlane>();
        var angleThreshold = Math.Cos(MinimalAngleDegrees * Math.PI / 180.0);
        foreach (var (points, normal) in groups)
        {
            if (normal == Vector3.Zero) continue;
            var toZ = RotationBetween(new Vector3d(normal.X, normal.Y, normal.Z), new Vector3d(0, 0, 1));
            var polygon = ConvexHull2D(points.Select(toZ.Apply).ToList());
            if (polygon.Count < 3) continue;
            var area = 0.0;
            for (var i = 0; i < polygon.Count; i++)
            {
                var q = polygon[(i + 1) % polygon.Count];
                area += polygon[i].X * q.Y - q.X * polygon[i].Y;
            }
            area = 0.5 * Math.Abs(area);
            if (area < MinimalArea) continue;
            var thin = false;
            for (var i = 0; i < polygon.Count && !thin; i++)
            {
                var prec = polygon[i == 0 ? polygon.Count - 1 : i - 1];
                var curr = polygon[i];
                var next = polygon[i == polygon.Count - 1 ? 0 : i + 1];
                thin = (prec - curr).Normalized().Dot((next - curr).Normalized()) > angleThreshold;
            }
            if (thin) continue;
            var centroid = new Vector3d(0, 0, 0);
            foreach (var p in polygon) centroid += p;
            centroid /= polygon.Count;
            for (var i = 0; i < polygon.Count; i++) polygon[i] = 0.9 * polygon[i] + 0.1 * centroid;
            polygon = Round(polygon);
            var back = toZ.Inverse();
            var outline = polygon.Select(p => back.Apply(new Vector3d(p.X, p.Y, p.Z + 0.1)).ToVector3()).ToArray();
            planes.Add(new FlattenPlane(outline, normal, (float)area));
        }
        // the largest first; Bambu's trimming keeps 30 once a face under 5 mm² is in the list
        planes.Sort((a, b) => b.Area.CompareTo(a.Area));
        if (planes.Count > PlaneCount && planes.Any(p => p.Area < ExpectedMinimalArea)) planes.RemoveRange(PlaneCount, planes.Count - PlaneCount);
        if (planes.Count > MaximumPlanes) planes.RemoveRange(MaximumPlanes, planes.Count - MaximumPlanes);
        return planes;
    }

    /// <summary>The planes moved by a rigid <paramref name="delta"/> (row-vector convention): a turned or moved instance keeps its
    /// faces (Bambu recomputes only on a change of scale, mirror or the volumes).</summary>
    public static IReadOnlyList<FlattenPlane> Moved(IReadOnlyList<FlattenPlane> planes, Matrix4x4 delta) =>
        planes.Select(p => new FlattenPlane(p.Outline.Select(v => Vector3.Transform(v, delta)).ToArray(),
            Vector3.Normalize(Vector3.TransformNormal(p.Normal, delta)), p.Area)).ToArray();

    public static bool IsRigid(Matrix4x4 m, float tolerance = 1e-4f)
    {
        var x = new Vector3(m.M11, m.M12, m.M13); var y = new Vector3(m.M21, m.M22, m.M23); var z = new Vector3(m.M31, m.M32, m.M33);
        return Math.Abs(m.M14) < tolerance && Math.Abs(m.M24) < tolerance && Math.Abs(m.M34) < tolerance && Math.Abs(m.M44 - 1) < tolerance
            && Math.Abs(x.Length() - 1) < tolerance && Math.Abs(y.Length() - 1) < tolerance && Math.Abs(z.Length() - 1) < tolerance
            && Math.Abs(Vector3.Dot(x, y)) < tolerance && Math.Abs(Vector3.Dot(y, z)) < tolerance && Math.Abs(Vector3.Dot(x, z)) < tolerance
            && Vector3.Dot(Vector3.Cross(x, y), z) > 0;
    }

    // Andrew's monotone chain in XY, counter-clockwise, z kept.
    private static List<Vector3d> ConvexHull2D(List<Vector3d> points)
    {
        points.Sort((a, b) => a.X != b.X ? a.X.CompareTo(b.X) : a.Y.CompareTo(b.Y));
        var n = points.Count;
        if (n < 3) return points;
        var hull = new Vector3d[2 * n];
        var k = 0;
        static double Cross(Vector3d o, Vector3d a, Vector3d b) => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);
        for (var i = 0; i < n; i++)
        {
            while (k >= 2 && Cross(hull[k - 2], hull[k - 1], points[i]) <= 0) k--;
            hull[k++] = points[i];
        }
        for (int i = n - 2, t = k + 1; i >= 0; i--)
        {
            while (k >= t && Cross(hull[k - 2], hull[k - 1], points[i]) <= 0) k--;
            hull[k++] = points[i];
        }
        return hull.Take(Math.Max(0, k - 1)).ToList();
    }

    // The corner rounding of update_planes: each vertex moves towards the average of points on its two sides, the side points taken
    // nearer to it in later passes.
    private static List<Vector3d> Round(List<Vector3d> polygon)
    {
        const int k = 10;
        const double aggressivity = 0.2;
        var n = polygon.Count;
        var output = new Vector3d[2 * k * n];
        var neighbours = new (int First, int Second)[n];
        for (var j = 0; j < n; j++)
        {
            output[j * 2 * k] = polygon[j];
            neighbours[j] = (j * 2 * k - k < 0 ? (n - 1) * 2 * k + k : j * 2 * k - k, j * 2 * k + k);
        }
        for (var i = 0; i < k; i++)
        {
            for (var j = 0; j < n; j++)
                if (i == 0) output[j * 2 * k + k] = 0.5 * (output[j * 2 * k] + output[j == n - 1 ? 0 : (j + 1) * 2 * k]);
                else
                {
                    var r = 0.2 + 0.3 / (k - 1) * i;
                    output[neighbours[j].First] = r * output[j * 2 * k] + (1 - r) * output[neighbours[j].First - 1];
                    output[neighbours[j].Second] = r * output[j * 2 * k] + (1 - r) * output[neighbours[j].Second + 1];
                }
            for (var j = 0; j < n; j++)
                output[2 * k * j] = (1 - aggressivity) * output[2 * k * j] + aggressivity * 0.5 * (output[neighbours[j].First] + output[neighbours[j].Second]);
            for (var j = 0; j < n; j++) neighbours[j] = (neighbours[j].First + 1, neighbours[j].Second - 1);
        }
        return [.. output];
    }

    private static Rotation RotationBetween(Vector3d from, Vector3d to)
    {
        var c = from.Dot(to);
        if (c < -1 + 1e-12)
        {
            var axis = Math.Abs(from.X) < 0.9 ? from.Cross(new Vector3d(1, 0, 0)) : from.Cross(new Vector3d(0, 1, 0));
            return Rotation.About(axis.Normalized(), Math.PI);
        }
        var v = from.Cross(to);
        var s = v.Length;
        return s < 1e-15 ? Rotation.Identity : Rotation.About(v / s, Math.Atan2(s, c));
    }

    private readonly record struct Rotation(Vector3d X, Vector3d Y, Vector3d Z)
    {
        public static Rotation Identity => new(new(1, 0, 0), new(0, 1, 0), new(0, 0, 1));
        public static Rotation About(Vector3d u, double angle)
        {
            var c = Math.Cos(angle); var s = Math.Sin(angle); var t = 1 - c;
            return new(new(t * u.X * u.X + c, t * u.X * u.Y - s * u.Z, t * u.X * u.Z + s * u.Y),
                new(t * u.X * u.Y + s * u.Z, t * u.Y * u.Y + c, t * u.Y * u.Z - s * u.X),
                new(t * u.X * u.Z - s * u.Y, t * u.Y * u.Z + s * u.X, t * u.Z * u.Z + c));
        }
        public Vector3d Apply(Vector3d p) => new(X.Dot(p), Y.Dot(p), Z.Dot(p));
        public Rotation Inverse() => new(new(X.X, Y.X, Z.X), new(X.Y, Y.Y, Z.Y), new(X.Z, Y.Z, Z.Z));
    }

    private readonly record struct Vector3d(double X, double Y, double Z)
    {
        public static Vector3d operator +(Vector3d a, Vector3d b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static Vector3d operator -(Vector3d a, Vector3d b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static Vector3d operator *(double s, Vector3d a) => new(s * a.X, s * a.Y, s * a.Z);
        public static Vector3d operator /(Vector3d a, double s) => new(a.X / s, a.Y / s, a.Z / s);
        public double Dot(Vector3d b) => X * b.X + Y * b.Y + Z * b.Z;
        public Vector3d Cross(Vector3d b) => new(Y * b.Z - Z * b.Y, Z * b.X - X * b.Z, X * b.Y - Y * b.X);
        public double Length => Math.Sqrt(Dot(this));
        public Vector3d Normalized() { var l = Length; return l > 0 ? this / l : this; }
        public Vector3 ToVector3() => new((float)X, (float)Y, (float)Z);
    }
}
