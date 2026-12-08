using Vela.Contracts;
namespace Vela.Application.Decals;

/// <summary>A signed distance field of a decal outline: <see cref="Channels"/> half floats per texel (channel 0 the text
/// group, 1 the plate), mm, positive inside; row 0 at <see cref="Y1"/>; texel (i, j) centre is (X0 + (i + ½)·t, Y1 − (j + ½)·t).
/// <see cref="Width"/> is a multiple of 4 (8-bit fallback unpack alignment). Values are clamped to ±<see cref="Cap"/>.</summary>
public sealed record DecalField(Half[] Texels, int Channels, int Width, int Height, double X0, double Y0, double X1, double Y1, double Texel, double Cap)
{
    public double At(int i, int j, int channel = 0) => (double)Texels[(j * Width + i) * Channels + channel];

    /// <summary>Bilinear sample at graphic (x, y) mm, as the GPU's linear filter with clamp to edge.</summary>
    public double Sample(double x, double y, int channel = 0)
    {
        var u = (x - X0) / Texel - 0.5; var v = (Y1 - y) / Texel - 0.5;
        var i0 = (int)Math.Floor(u); var j0 = (int)Math.Floor(v);
        var fu = u - i0; var fv = v - j0;
        double T(int i, int j) => At(Math.Clamp(i, 0, Width - 1), Math.Clamp(j, 0, Height - 1), channel);
        return (1 - fv) * ((1 - fu) * T(i0, j0) + fu * T(i0 + 1, j0)) + fv * ((1 - fu) * T(i0, j0 + 1) + fu * T(i0 + 1, j0 + 1));
    }

    /// <summary>The 8-bit coverage mask of channel 0 for a device without float textures: 0.5 + d / t clamped to 0..1.</summary>
    public byte[] Coverage()
    {
        var bytes = new byte[Width * Height];
        for (var k = 0; k < bytes.Length; k++)
            bytes[k] = (byte)Math.Round(255 * Math.Clamp(0.5 + (double)Texels[k * Channels] / Texel, 0, 1));
        return bytes;
    }
}

/// <summary>Builds the signed distance field of the engine's outline: texel t = max(ε, D / 4096), D the longer side; exact
/// distances within the cut-off (shading cap, at least two texels), each edge visiting only the x interval of each row within
/// the cut-off; sign by an even-odd scanline fill. Runs off the UI thread.</summary>
public static class DecalDistanceField
{
    public const int MaxSide = 4096;
    /// <summary>Texels of padding around the outline (the clamp-to-edge border stays outside).</summary>
    public const int Pad = 3;
    private const int Band = 2;

    /// <summary>Tests: called with "bucket", "bucket-edge", "row" and "edge" stages after the cancellation check, so a test can count
    /// work done after a cancel.</summary>
    internal static readonly AsyncLocal<Action<string>?> StageHook = new();

    /// <summary>t = max(ε, D / (4096 − 2·Pad)) (ε the edge precision, default 0.05 mm).</summary>
    public static double TexelFor(double edge, double longSide) =>
        Math.Max(edge > 0 && double.IsFinite(edge) ? edge : 0.05, longSide / (MaxSide - 2 * Pad));

    /// <summary>The field of group <paramref name="main"/> (and <paramref name="plate"/> as channel 1 when ≥ 0) of
    /// <paramref name="outline"/>. <paramref name="cap"/>: the largest distance the shading reads (mm; the profile width),
    /// at least two texels. Null when the main group has no polygon.</summary>
    public static DecalField? Build(DecalOutline outline, int main, int plate, double edge, double cap, CancellationToken ct = default)
    {
        if (main < 0 || main >= outline.Groups.Count || outline.Groups[main].Count == 0) return null;
        var groups = plate >= 0 && plate < outline.Groups.Count && outline.Groups[plate].Count > 0 ? new[] { outline.Groups[main], outline.Groups[plate] } : new[] { outline.Groups[main] };
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        foreach (var g in groups)
            foreach (var ring in Rings(g))
                for (var k = 0; k + 1 < ring.Length; k += 2)
                {
                    minX = Math.Min(minX, ring[k]); maxX = Math.Max(maxX, ring[k]);
                    minY = Math.Min(minY, ring[k + 1]); maxY = Math.Max(maxY, ring[k + 1]);
                }
        if (!(maxX > minX) || !(maxY > minY) || !double.IsFinite(maxX - minX) || !double.IsFinite(maxY - minY)) return null;
        var t = TexelFor(edge, Math.Max(maxX - minX, maxY - minY));
        var width = (int)Math.Ceiling((maxX - minX) / t) + 2 * Pad;
        width = (width + 3) / 4 * 4;
        var height = (int)Math.Ceiling((maxY - minY) / t) + 2 * Pad;
        double x0 = minX - Pad * t, y1 = maxY + Pad * t;
        var limit = Math.Max(2 * t, double.IsFinite(cap) ? cap : 0);
        var channels = groups.Length;
        var texels = new Half[width * height * channels];
        var nearest = new int[width * height];
        var inside = new bool[width * height];
        for (var c = 0; c < channels; c++)
        {
            ct.ThrowIfCancellationRequested();
            var edges = Edges(groups[c], x0, y1, t);
            Fill(edges, width, height, inside, ct);
            Distances(edges, width, height, nearest, limit / t, ct);
            var channel = c;
            Parallel.For(0, height, new ParallelOptions { CancellationToken = ct }, j =>
            {
                for (var k = j * width; k < (j + 1) * width; k++)
                {
                    var d = nearest[k] < 0 ? limit / t : Math.Min(limit / t, Distance(edges, nearest[k], k % width + 0.5, j + 0.5));
                    texels[k * channels + channel] = (Half)((inside[k] ? d : -d) * t);
                }
            });
        }
        return new(texels, channels, width, height, x0, y1 - height * t, x0 + width * t, y1, t, limit);
    }

    private static IEnumerable<double[]> Rings(IReadOnlyList<DecalOutlinePolygon> polygons)
    {
        foreach (var p in polygons)
        {
            yield return p.Contour;
            foreach (var h in p.Holes) yield return h;
        }
    }

    private static double[] Edges(IReadOnlyList<DecalOutlinePolygon> polygons, double x0, double y1, double t)
    {
        var list = new List<double>();
        foreach (var ring in Rings(polygons))
        {
            var n = ring.Length / 2;
            if (n < 2) continue;
            for (var k = 0; k < n; k++)
            {
                var m = (k + 1) % n;
                list.Add((ring[2 * k] - x0) / t); list.Add((y1 - ring[2 * k + 1]) / t);
                list.Add((ring[2 * m] - x0) / t); list.Add((y1 - ring[2 * m + 1]) / t);
            }
        }
        return [.. list];
    }

    /// <summary>Even-odd fill at texel centres: each edge adds its crossing to the rows whose centre line it spans
    /// (half-open in v, so a shared vertex counts once).</summary>
    private static void Fill(double[] edges, int width, int height, bool[] inside, CancellationToken ct)
    {
        Array.Clear(inside);
        var rows = new List<double>?[height];
        long entries = 0;
        for (var e = 0; e < edges.Length; e += 4)
        {
            // Cancellation every 256 edges or about 64K row entries.
            if ((e & 1023) == 0 || entries > 65536) { ct.ThrowIfCancellationRequested(); entries = 0; }
            double ua = edges[e], va = edges[e + 1], ub = edges[e + 2], vb = edges[e + 3];
            if (va == vb) continue;
            if (va > vb) (ua, va, ub, vb) = (ub, vb, ua, va);
            var j0 = Math.Max(0, (int)Math.Ceiling(va - 0.5)); var j1 = Math.Min(height - 1, (int)Math.Ceiling(vb - 0.5) - 1);
            entries += Math.Max(0, j1 - j0 + 1);
            for (var j = j0; j <= j1; j++)
            {
                var v = j + 0.5;
                (rows[j] ??= []).Add(ua + (ub - ua) * (v - va) / (vb - va));
            }
        }
        for (var j = 0; j < height; j++)
        {
            if (rows[j] is not { Count: > 1 } xs) continue;
            if ((j & 63) == 0) ct.ThrowIfCancellationRequested();
            xs.Sort();
            for (var k = 0; k + 1 < xs.Count; k += 2)
            {
                var i0 = Math.Max(0, (int)Math.Ceiling(xs[k] - 0.5)); var i1 = Math.Min(width - 1, (int)Math.Ceiling(xs[k + 1] - 0.5) - 1);
                for (var i = i0; i <= i1; i++) inside[j * width + i] = true;
            }
        }
    }

    /// <summary>Nearest edge per texel, exact within <paramref name="limit"/> texels of the outline (at least two): each edge
    /// visits only the x interval of each row within the limit, not its bounding box. Edges are bucketed by row and rows run in
    /// parallel (each writes only its own texels); cancellation is checked per row and every 64 edges.</summary>
    private static void Distances(double[] edges, int width, int height, int[] nearest, double limit, CancellationToken ct)
    {
        Array.Fill(nearest, -1);
        var b = Math.Max(Band, limit);
        var rows = new List<int>?[height];
        ct.ThrowIfCancellationRequested();
        var stageHook = StageHook.Value;
        stageHook?.Invoke("bucket");
        long entries = 0;
        for (var e = 0; e < edges.Length; e += 4)
        {
            // Cancellation every 256 edges or about 64K row entries.
            if ((e & 1023) == 0 || entries > 65536) { ct.ThrowIfCancellationRequested(); entries = 0; }
            stageHook?.Invoke("bucket-edge");
            var j0 = Math.Max(0, (int)Math.Floor(Math.Min(edges[e + 1], edges[e + 3]) - b - 0.5)); var j1 = Math.Min(height - 1, (int)Math.Ceiling(Math.Max(edges[e + 1], edges[e + 3]) + b - 0.5));
            entries += Math.Max(0, j1 - j0 + 1);
            for (var j = j0; j <= j1; j++) (rows[j] ??= []).Add(e);
        }
        Parallel.For(0, height, new ParallelOptions { CancellationToken = ct }, j =>
        {
            if (rows[j] is not { } list) return;
            ct.ThrowIfCancellationRequested();
            var hook = StageHook.Value;
            hook?.Invoke("row");
            var v = j + 0.5;
            var best = new float[width];
            Array.Fill(best, float.PositiveInfinity);
            for (var n = 0; n < list.Count; n++)
            {
                if ((n & 63) == 63) ct.ThrowIfCancellationRequested();   // every 64 edges of a crowded row
                hook?.Invoke("edge");
                var e = list[n];
                double ax = edges[e], ay = edges[e + 1], bx = edges[e + 2], dy = edges[e + 3] - ay;
                // The part of the segment within the strip |y - v| <= b, then its x range widened by b.
                double s0 = 0, s1 = 1;
                if (dy != 0)
                {
                    double sa = (v - b - ay) / dy, sb = (v + b - ay) / dy;
                    s0 = Math.Max(0, Math.Min(sa, sb)); s1 = Math.Min(1, Math.Max(sa, sb));
                    if (s0 > s1) continue;
                }
                else if (Math.Abs(ay - v) > b) continue;
                double xa = ax + (bx - ax) * s0, xb = ax + (bx - ax) * s1;
                var i0 = Math.Max(0, (int)Math.Floor(Math.Min(xa, xb) - b - 0.5)); var i1 = Math.Min(width - 1, (int)Math.Ceiling(Math.Max(xa, xb) + b - 0.5));
                for (var i = i0; i <= i1; i++)
                {
                    var d = (float)Distance(edges, e, i + 0.5, v);
                    if (d < best[i]) { best[i] = d; nearest[j * width + i] = e; }
                }
            }
        });
    }

    private static double Distance(double[] edges, int e, double u, double v)
    {
        double ax = edges[e], ay = edges[e + 1], bx = edges[e + 2], by = edges[e + 3];
        double dx = bx - ax, dy = by - ay, l2 = dx * dx + dy * dy;
        var s = l2 > 0 ? Math.Clamp(((u - ax) * dx + (v - ay) * dy) / l2, 0, 1) : 0;
        double px = ax + s * dx - u, py = ay + s * dy - v;
        return Math.Sqrt(px * px + py * py);
    }
}
