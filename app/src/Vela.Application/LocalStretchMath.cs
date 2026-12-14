using Vela.Contracts;
namespace Vela.Application;

/// <summary>One object for the local stretch tool: the world positions of its model-part vertices (part and instance matrices
/// applied), their triangles (indices into the vertices) and the principal axes of its footprint on the bed (PCA of the
/// vertices' XY; <see cref="Major"/> the longer).</summary>
public sealed record LocalStretchFrame(int ObjectIndex, int InstanceIndex, double[] World, int[] Triangles, (double X, double Y) Major, (double X, double Y) Minor)
{
    private (LocalStretchDirection Direction, double Lo, double Hi)? lastRange;

    /// <summary>The range of t = D·p over the model-part vertices (world mm along <paramref name="d"/>); the last direction's range
    /// is kept, so repeated checks walk the vertices once per direction.</summary>
    public (double Lo, double Hi) Range(LocalStretchDirection d)
    {
        if (lastRange is { } last && last.Direction == d) return (last.Lo, last.Hi);
        // the other arrow stretches along -D: its range is the negated one, no second walk
        if (lastRange is { } back && back.Direction == new LocalStretchDirection(-d.X, -d.Y, -d.Z)) return (-back.Hi, -back.Lo);
        var (lo, hi) = Walk(d);
        lastRange = (d, lo, hi);
        return (lo, hi);
    }

    /// <summary>The convex hull of the vertices' XY (counter-clockwise, flat x, y pairs) and their Z range, built with the frame: a
    /// stroke's changing direction does not walk all vertices on the UI thread.</summary>
    public double[] HullXY { get; init; } = [];
    public (double Lo, double Hi) ZRange { get; init; }
    /// <summary>The centre of the vertices' world bounding box.</summary>
    public (double X, double Y, double Z) BoxCentre { get; init; }
    /// <summary>The size of the vertices' world bounding box.</summary>
    public (double X, double Y, double Z) BoxSize { get; init; }

    private (double Lo, double Hi) Walk(LocalStretchDirection d)
    {
        if (d.Vertical && ZRange.Lo <= ZRange.Hi) return d.Z > 0 ? ZRange : (-ZRange.Hi, -ZRange.Lo);
        var points = Math.Abs(d.Z) < 1e-12 && HullXY.Length > 0 ? HullXY : null;
        double lo = double.MaxValue, hi = double.MinValue;
        if (points is not null)
            for (var i = 0; i + 1 < points.Length; i += 2)
            {
                var t = d.X * points[i] + d.Y * points[i + 1];
                lo = Math.Min(lo, t); hi = Math.Max(hi, t);
            }
        else
            for (var i = 0; i + 2 < World.Length; i += 3)
            {
                var t = d.Dot(World[i], World[i + 1], World[i + 2]);
                lo = Math.Min(lo, t); hi = Math.Max(hi, t);
            }
        return (lo, hi);
    }
}

public readonly record struct LocalStretchDirection(double X, double Y, double Z)
{
    public static LocalStretchDirection Up { get; } = new(0, 0, 1);
    public double Dot(double x, double y, double z) => X * x + Y * y + Z * z;
    public bool Vertical => Math.Abs(Z) > .999999;
    public double BedAngle => Math.Atan2(Y, X) * 180 / Math.PI;
    /// <summary>On the bed (no Z component).</summary>
    public bool OnBed => Math.Abs(Z) < 1e-9;
    /// <summary>The angle above the bed in degrees (negative below it).</summary>
    public double Elevation => Math.Asin(Math.Clamp(Z, -1, 1)) * 180 / Math.PI;
}

/// <summary>The stretch as sent to the engine: a unit world direction, the two planes as positions t = D·p (world mm) and the
/// new section length (world mm).</summary>
public readonly record struct LocalStretchRequest(LocalStretchDirection Direction, double From, double To, double Length);

/// <summary>The translucent selection box: its 8 world corners (the first four on the start plane, the other four on the end
/// plane, same order) and the cross-section axes.</summary>
public sealed record LocalStretchBox((double X, double Y, double Z)[] Corners, LocalStretchDirection Across, LocalStretchDirection Up);

/// <summary>
/// The local stretch tool's arithmetic: the direction picked from a stroke (vertical → world Z, else the stroke on the bed,
/// snapped to the footprint's principal axes or world X / Y within 10°), displayed millimetres from the object's low end ↔
/// positions along the direction, percentage ↔ length, the engine's checks, the piecewise-linear map, the selection box and the
/// client-side preview meshes. Pure: no UI, no engine.
/// </summary>
public static class LocalStretchMath
{
    public const double SnapDegrees = 10;

    /// <summary>The frame of an object instance: its model-part vertices through their world matrix, and the PCA of their XY. Null
    /// when the object has no model-part vertex.</summary>
    public static LocalStretchFrame? Frame(IReadOnlyList<RenderMesh> meshes, int objectIndex, int instanceIndex)
    {
        ArgumentNullException.ThrowIfNull(meshes);
        var world = new List<double>();
        var triangles = new List<int>();
        foreach (var mesh in meshes)
        {
            if (mesh.ObjectIndex != objectIndex || mesh.InstanceIndex != instanceIndex || !mesh.IsModelPart) continue;
            var v = mesh.Mesh.Vertices; var m = mesh.Transform;
            var first = world.Count / 3; var count = v.Length / 3;
            var indices = mesh.Mesh.Indices;
            for (var k = 0; k + 2 < indices.Length; k += 3)
                if (indices[k] < count && indices[k + 1] < count && indices[k + 2] < count)
                    triangles.AddRange([first + (int)indices[k], first + (int)indices[k + 1], first + (int)indices[k + 2]]);
            for (var i = 0; i + 2 < v.Length; i += 3)
            {
                double x = v[i], y = v[i + 1], z = v[i + 2];
                double wx = m[0] * x + m[1] * y + m[2] * z + m[3], wy = m[4] * x + m[5] * y + m[6] * z + m[7], wz = m[8] * x + m[9] * y + m[10] * z + m[11];
                if (!double.IsFinite(wx) || !double.IsFinite(wy) || !double.IsFinite(wz)) return null;
                world.Add(wx); world.Add(wy); world.Add(wz);
            }
        }
        if (world.Count == 0) return null;
        var (major, minor) = Principal(world);
        double[] lo = [double.MaxValue, double.MaxValue, double.MaxValue], hi = [double.MinValue, double.MinValue, double.MinValue];
        for (var i = 0; i + 2 < world.Count; i += 3)
            for (var k = 0; k < 3; k++) { lo[k] = Math.Min(lo[k], world[i + k]); hi[k] = Math.Max(hi[k], world[i + k]); }
        return new(objectIndex, instanceIndex, [.. world], [.. triangles], major, minor)
        {
            HullXY = Hull(world), ZRange = (lo[2], hi[2]), BoxCentre = ((lo[0] + hi[0]) / 2, (lo[1] + hi[1]) / 2, (lo[2] + hi[2]) / 2),
            BoxSize = (hi[0] - lo[0], hi[1] - lo[1], hi[2] - lo[2]),
        };
    }

    internal static double[] Hull(IReadOnlyList<double> world)
    {
        var points = new List<(double X, double Y)>(world.Count / 3);
        for (var i = 0; i + 2 < world.Count; i += 3) points.Add((world[i], world[i + 1]));
        points.Sort((a, b) => a.X != b.X ? a.X.CompareTo(b.X) : a.Y.CompareTo(b.Y));
        if (points.Count < 3) return [.. points.SelectMany(p => new[] { p.X, p.Y })];
        static double Cross((double X, double Y) o, (double X, double Y) a, (double X, double Y) b) => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);
        var hull = new (double X, double Y)[2 * points.Count];
        var k = 0;
        foreach (var p in points) { while (k >= 2 && Cross(hull[k - 2], hull[k - 1], p) <= 0) k--; hull[k++] = p; }
        for (int i = points.Count - 2, lower = k + 1; i >= 0; i--) { var p = points[i]; while (k >= lower && Cross(hull[k - 2], hull[k - 1], p) <= 0) k--; hull[k++] = p; }
        return [.. hull.Take(Math.Max(1, k - 1)).SelectMany(p => new[] { p.X, p.Y })];
    }

    /// <summary>The principal axes of the points' XY (eigenvectors of the 2×2 covariance, the major one with the larger spread); a
    /// footprint without a preferred axis gives world X and Y.</summary>
    internal static ((double X, double Y) Major, (double X, double Y) Minor) Principal(IReadOnlyList<double> world)
    {
        double mx = 0, my = 0; var n = world.Count / 3;
        for (var i = 0; i < n; i++) { mx += world[3 * i]; my += world[3 * i + 1]; }
        mx /= n; my /= n;
        double sxx = 0, syy = 0, sxy = 0;
        for (var i = 0; i < n; i++) { var dx = world[3 * i] - mx; var dy = world[3 * i + 1] - my; sxx += dx * dx; syy += dy * dy; sxy += dx * dy; }
        if (Math.Abs(sxy) <= 1e-12 * Math.Max(1, sxx + syy)) return sxx >= syy ? ((1, 0), (0, 1)) : ((0, 1), (1, 0));
        var angle = 0.5 * Math.Atan2(2 * sxy, sxx - syy);
        (double X, double Y) major = (Math.Cos(angle), Math.Sin(angle));
        return (major, (-major.Y, major.X));
    }

    /// <summary>The default direction before a stroke: the footprint's longer principal axis, or straight up when the object is
    /// taller than it is long on the bed.</summary>
    public static LocalStretchDirection DefaultDirection(LocalStretchFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var flat = new LocalStretchDirection(frame.Major.X, frame.Major.Y, 0);
        var (lo, hi) = frame.Range(flat);
        var (zlo, zhi) = frame.Range(LocalStretchDirection.Up);
        return zhi - zlo > hi - lo ? LocalStretchDirection.Up : flat;
    }

    /// <summary>The direction of a stroke: mostly vertical (rising more than it runs on the bed) gives world +Z, else the stroke on
    /// the bed, snapped within <see cref="SnapDegrees"/> to the footprint's principal axes first, then to world X / Y, signed along
    /// the stroke. Null for a stroke shorter than 0.5 mm.</summary>
    public static LocalStretchDirection? StrokeDirection(LocalStretchFrame frame, (double X, double Y, double Z) start, (double X, double Y, double Z) end)
    {
        ArgumentNullException.ThrowIfNull(frame);
        double dx = end.X - start.X, dy = end.Y - start.Y, dz = end.Z - start.Z;
        var run = Math.Sqrt(dx * dx + dy * dy);
        if (Math.Sqrt(run * run + dz * dz) < .5) return null;
        if (Math.Abs(dz) > run) return LocalStretchDirection.Up;
        (double X, double Y) h = (dx / run, dy / run);
        var limit = Math.Cos(SnapDegrees * Math.PI / 180);
        foreach (var (ax, ay) in new[] { frame.Major, frame.Minor, (1d, 0d), (0d, 1d) })
        {
            var dot = h.X * ax + h.Y * ay;
            if (Math.Abs(dot) >= limit) { var s = Math.Sign(dot); return new(s * ax, s * ay, 0); }
        }
        return new(h.X, h.Y, 0);
    }

    public static (double A, double B, double Length) StrokeSection(LocalStretchFrame frame, LocalStretchDirection d, (double X, double Y, double Z) start, (double X, double Y, double Z) end)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var (lo, hi) = frame.Range(d);
        var t0 = Math.Clamp(d.Dot(start.X, start.Y, start.Z), lo, hi) - lo;
        var t1 = Math.Clamp(d.Dot(end.X, end.Y, end.Z), lo, hi) - lo;
        var (a, b) = t0 <= t1 ? (t0, t1) : (t1, t0);
        return (a, b, b - a);
    }

    public static (double A, double B, double Length) Defaults(LocalStretchFrame frame, LocalStretchDirection d)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var (lo, hi) = frame.Range(d);
        var extent = hi - lo;
        return (extent / 3, extent * 2 / 3, extent / 3);
    }

    public static double Percent(double a, double b, double length) => b > a ? length / (b - a) * 100 : double.NaN;

    public static double LengthOf(double a, double b, double percent) => (b - a) * percent / 100;

    /// <summary>The engine request for displayed positions <paramref name="a"/>, <paramref name="b"/> (mm from the object's low end
    /// along <paramref name="d"/>) and the new length.</summary>
    /// <param name="side">+1: the part beyond the section end moves on along <paramref name="d"/> (the + arrow); -1: the part before
    /// the section start moves back along -<paramref name="d"/> (the - arrow), sent as the same stretch along -D.</param>
    public static LocalStretchRequest Request(LocalStretchFrame frame, LocalStretchDirection d, double a, double b, double length, int side = 1)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var lo = frame.Range(d).Lo;
        return side >= 0 ? new(d, lo + a, lo + b, length) : new(new(-d.X, -d.Y, -d.Z), -(lo + b), -(lo + a), length);
    }

    /// <summary>The rotation (row-major 3 x 3) of the section frame for direction <paramref name="d"/>: columns the box's cross axes
    /// (<see cref="CrossAxes"/>) and the direction, right-handed; the tool's rings turn it.</summary>
    public static double[] Basis(LocalStretchFrame frame, LocalStretchDirection d)
    {
        var (u, w) = CrossAxes(frame, d);
        return [u.X, w.X, d.X, u.Y, w.Y, d.Y, u.Z, w.Z, d.Z];
    }

    /// <summary>The direction of a section frame (its third column), unit; components within 1e-12 of 0 or of +-1 are made exact.</summary>
    public static LocalStretchDirection DirectionOf(IReadOnlyList<double> r)
    {
        ArgumentNullException.ThrowIfNull(r);
        var l = Math.Sqrt(r[2] * r[2] + r[5] * r[5] + r[8] * r[8]);
        static double Clean(double v) => Math.Abs(v) < 1e-12 ? 0 : Math.Abs(Math.Abs(v) - 1) < 1e-12 ? Math.Sign(v) : v;
        return new(Clean(r[2] / l), Clean(r[5] / l), Clean(r[8] / l));
    }

    /// <summary>The section turned to a new direction: its centre point <paramref name="centre"/> (world) stays, the section keeps its
    /// length (clamped into the object along the new direction, at least <paramref name="gap"/>), the new length keeps the
    /// percentage.</summary>
    public static (double A, double B, double Length) Reoriented(LocalStretchFrame frame, LocalStretchDirection d, (double X, double Y, double Z) centre,
        double a, double b, double length, double gap = .1)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var percent = Percent(a, b, length);
        var (lo, hi) = frame.Range(d);
        var extent = hi - lo;
        var half = Math.Min((b - a) / 2, extent / 2);
        var mid = Math.Clamp(d.Dot(centre.X, centre.Y, centre.Z) - lo, half, Math.Max(half, extent - half));
        var na = Math.Max(0, mid - half); var nb = Math.Min(extent, mid + half);
        if (nb - na < gap) { na = Math.Max(0, Math.Min(na, extent - gap)); nb = Math.Min(extent, na + gap); }
        return (na, nb, double.IsFinite(percent) ? LengthOf(na, nb, percent) : nb - na);
    }

    /// <summary>The world point on the line through the object's box centre along <paramref name="d"/>, in the middle of the section
    /// (displayed positions <paramref name="a"/>, <paramref name="b"/>): the rings turn the section about it.</summary>
    public static (double X, double Y, double Z) SectionCentre(LocalStretchFrame frame, LocalStretchDirection d, double a, double b)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var c = frame.BoxCentre;
        var t = frame.Range(d).Lo + (a + b) / 2 - d.Dot(c.X, c.Y, c.Z);
        return (c.X + d.X * t, c.Y + d.Y * t, c.Z + d.Z * t);
    }

    /// <summary>The world shift along Z that puts the stretched object's lowest model-part point on the bed, as the engine does after
    /// a stretch (ensure_on_bed).</summary>
    public static double BedDrop(LocalStretchFrame frame, LocalStretchRequest r)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var w = frame.World; var d = r.Direction;
        var low = double.MaxValue;
        for (var i = 0; i + 2 < w.Length; i += 3)
        {
            var t = d.Dot(w[i], w[i + 1], w[i + 2]);
            low = Math.Min(low, w[i + 2] + (Map(r, t) - t) * d.Z);
        }
        return low == double.MaxValue || !double.IsFinite(low) ? 0 : -low;
    }

    /// <summary>The two stretch arrows: their base points (world) on the line through <paramref name="middle"/> along the direction,
    /// just past the stretched object at either end (the + arrow past the high end, pointing along D; the - arrow past the low end,
    /// pointing along -D), with the preview's bed drop <paramref name="drop"/>. An arrow pointing steeply down (more than 60 degrees
    /// below the bed) is not offered (null): growing that way pushes into the bed and the engine lifts the object back, so the
    /// other arrow gives the same shape.</summary>
    public static ((double X, double Y, double Z)? Plus, (double X, double Y, double Z)? Minus) Arrows(LocalStretchFrame frame, LocalStretchDirection d,
        (double X, double Y, double Z) middle, double a, double b, double length, int side, double drop)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var (lo, hi) = frame.Range(d);
        var grow = length - (b - a);
        (double X, double Y, double Z) At(double t)
        {
            var s = t - d.Dot(middle.X, middle.Y, middle.Z);
            return (middle.X + d.X * s, middle.Y + d.Y * s, middle.Z + d.Z * s + drop);
        }
        const double steep = -.866;
        return (d.Z < steep ? null : At(hi + (side >= 0 ? grow : 0)), -d.Z < steep ? null : At(lo - (side < 0 ? grow : 0)));
    }

    /// <summary>The new length equals the section length (within <see cref="LocalStretchProtocol.PlaneTolerance"/>): the shape would not change.</summary>
    public const string UnchangedText = "The new length equals the section length, so nothing would change.";

    /// <summary>The engine's checks on the request: planes within the object's extent (cut tolerance), section and length at least
    /// <see cref="LocalStretchProtocol.MinimumLength"/>, a new length that differs from the section, coordinates and new extent within the bound. Null when accepted, else the
    /// reason (English source text for <c>LocalText.Get</c>).</summary>
    public static string? Refusal(LocalStretchFrame frame, LocalStretchRequest r)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (!double.IsFinite(r.From) || !double.IsFinite(r.To) || !double.IsFinite(r.Length)) return "Enter finite numbers.";
        if (Math.Abs(r.From) > LocalStretchProtocol.MaximumCoordinate || Math.Abs(r.To) > LocalStretchProtocol.MaximumCoordinate
            || Math.Abs(r.Length) > LocalStretchProtocol.MaximumCoordinate) return "The stretched object would be too large.";
        if (!(r.From < r.To)) return "The section end must lie after its start.";
        var (lo, hi) = frame.Range(r.Direction);
        if (r.From < lo - LocalStretchProtocol.PlaneTolerance || r.To > hi + LocalStretchProtocol.PlaneTolerance) return "Both planes must lie within the object.";
        if (r.To - r.From < LocalStretchProtocol.MinimumLength) return "The section is too short.";
        if (!(r.Length >= LocalStretchProtocol.MinimumLength)) return "The new length is too short.";
        if (Math.Abs(r.Length - (r.To - r.From)) < LocalStretchProtocol.PlaneTolerance) return UnchangedText;
        var grown = Math.Max(hi, r.To) + (r.Length - (r.To - r.From)) - lo;
        return grown <= LocalStretchProtocol.MaximumCoordinate ? null : "The stretched object would be too large.";
    }

    public static double Unmap(LocalStretchRequest r, double shown)
    {
        double a = r.From, b = r.To;
        var d = r.Length - (b - a);
        return shown <= a ? shown : shown >= a + r.Length ? shown - d : a + (shown - a) * (b - a) / r.Length;
    }

    public static double Map(LocalStretchRequest r, double t)
    {
        double a = r.From, b = r.To;
        var d = r.Length - (b - a);
        return t <= a ? t : t >= b ? t + d : a + (t - a) * r.Length / (b - a);
    }

    /// <summary>The preview: every mesh of the frame's object instance with its world vertices moved along the direction by the map
    /// (p + (f(t) − t)·D), as world-space meshes. Triangles are not split at the planes. <paramref name="ct"/> stops a long
    /// build.</summary>
    public static IReadOnlyList<(int SceneIndex, RenderMesh Mesh)> Preview(IReadOnlyList<RenderMesh> meshes, LocalStretchFrame frame,
        LocalStretchRequest r, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(meshes);
        ArgumentNullException.ThrowIfNull(frame);
        var result = new List<(int, RenderMesh)>();
        float[] identity = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
        var d = r.Direction;
        // the engine puts the stretched object back on the bed: the preview shows it there too
        var drop = BedDrop(frame, r);
        for (var k = 0; k < meshes.Count; k++)
        {
            var mesh = meshes[k];
            if (mesh.ObjectIndex != frame.ObjectIndex || mesh.InstanceIndex != frame.InstanceIndex) continue;
            ct.ThrowIfCancellationRequested();
            var v = mesh.Mesh.Vertices; var m = mesh.Transform;
            var world = new float[v.Length];
            for (var i = 0; i + 2 < v.Length; i += 3)
            {
                if ((i & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
                double x = v[i], y = v[i + 1], z = v[i + 2];
                double wx = m[0] * x + m[1] * y + m[2] * z + m[3], wy = m[4] * x + m[5] * y + m[6] * z + m[7], wz = m[8] * x + m[9] * y + m[10] * z + m[11];
                var t = d.Dot(wx, wy, wz);
                var shift = Map(r, t) - t;
                world[i] = (float)(wx + shift * d.X); world[i + 1] = (float)(wy + shift * d.Y); world[i + 2] = (float)(wz + shift * d.Z + drop);
            }
            result.Add((k, new RenderMesh(new MeshData(world, mesh.Mesh.Indices.AsSpan().ToArray()), identity, mesh.Color, mesh.MaterialSlot)
            { ObjectIndex = mesh.ObjectIndex, VolumeIndex = mesh.VolumeIndex, InstanceIndex = mesh.InstanceIndex, VolumeType = mesh.VolumeType }));
        }
        return result;
    }

    public static (LocalStretchDirection Across, LocalStretchDirection Up) CrossAxes(LocalStretchFrame frame, LocalStretchDirection d)
    {
        ArgumentNullException.ThrowIfNull(frame);
        // across: the footprint's major axis for a vertical direction, else on the bed and square to the direction; up = direction x
        // across (right-handed with the direction: world Z for a direction on the bed, the minor axis for +Z)
        var h = Math.Sqrt(d.X * d.X + d.Y * d.Y);
        LocalStretchDirection u = d.Vertical || h < 1e-9 ? new(frame.Major.X, frame.Major.Y, 0) : new(-d.Y / h, d.X / h, 0);
        return (u, new(d.Y * u.Z - d.Z * u.Y, d.Z * u.X - d.X * u.Z, d.X * u.Y - d.Y * u.X));
    }

    /// <summary>The selection box between the planes: its cross-section covers the object's surface in that slab (the vertices in
    /// it and the points where the triangles' edges cross it; all vertices when nothing lies in it), widened by 5 % (at least
    /// 0.5 mm).</summary>
    /// <param name="axes">The cross-section axes (the section frame's turned X / Y); null: <see cref="CrossAxes"/>.</param>
    public static LocalStretchBox Box(LocalStretchFrame frame, LocalStretchDirection d, double from, double to, CancellationToken ct = default,
        (LocalStretchDirection Across, LocalStretchDirection Up)? axes = null)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var (u, w) = axes ?? CrossAxes(frame, d);
        double ulo = double.MaxValue, uhi = double.MinValue, wlo = double.MaxValue, whi = double.MinValue;
        var world = frame.World;
        void Add(double x, double y, double z)
        {
            var pu = u.Dot(x, y, z); var pw = w.Dot(x, y, z);
            ulo = Math.Min(ulo, pu); uhi = Math.Max(uhi, pu); wlo = Math.Min(wlo, pw); whi = Math.Max(whi, pw);
        }
        double T(int i) => d.Dot(world[3 * i], world[3 * i + 1], world[3 * i + 2]);
        for (var k = 0; k + 2 < frame.Triangles.Length; k += 3)
        {
            if (k % 30000 == 0) ct.ThrowIfCancellationRequested();
            for (var e = 0; e < 3; e++)
            {
                int i = frame.Triangles[k + e], j = frame.Triangles[k + (e + 1) % 3];
                double ti = T(i), tj = T(j);
                double lo = Math.Max(Math.Min(ti, tj), from), hi = Math.Min(Math.Max(ti, tj), to);
                if (lo > hi + 1e-9) continue;
                foreach (var t in new[] { lo, hi })
                {
                    var f = Math.Abs(tj - ti) < 1e-12 ? 0 : Math.Clamp((t - ti) / (tj - ti), 0, 1);
                    Add(world[3 * i] + (world[3 * j] - world[3 * i]) * f, world[3 * i + 1] + (world[3 * j + 1] - world[3 * i + 1]) * f,
                        world[3 * i + 2] + (world[3 * j + 2] - world[3 * i + 2]) * f);
                }
            }
        }
        for (var pass = 0; pass < 2 && (pass == 0 || ulo > uhi); pass++)
            for (var i = 0; i + 2 < world.Length; i += 3)
            {
                if (i % 90000 == 0) ct.ThrowIfCancellationRequested();
                var t = d.Dot(world[i], world[i + 1], world[i + 2]);
                if (pass == 1 || t >= from - 1e-6 && t <= to + 1e-6) Add(world[i], world[i + 1], world[i + 2]);
            }
        var mu = Math.Max((uhi - ulo) * .05, .5); var mw = Math.Max((whi - wlo) * .05, .5);
        ulo -= mu; uhi += mu; wlo -= mw; whi += mw;
        (double X, double Y, double Z) P(double t, double pu, double pw) =>
            (d.X * t + u.X * pu + w.X * pw, d.Y * t + u.Y * pu + w.Y * pw, d.Z * t + u.Z * pu + w.Z * pw);
        return new([P(from, ulo, wlo), P(from, uhi, wlo), P(from, uhi, whi), P(from, ulo, whi),
            P(to, ulo, wlo), P(to, uhi, wlo), P(to, uhi, whi), P(to, ulo, whi)], u, w);
    }
}
