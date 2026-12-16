namespace Vela.Application;

/// <summary>A solid for <see cref="MeshInterference"/>: one or more closed shells (world triangles, 9 floats each: x,y,z per corner);
/// the solid is the union of its shells (an object of several parts).</summary>
public sealed record InterferenceBody(int Object, int Part, IReadOnlyList<float[]> Shells);

/// <summary>Two solids that overlap: the overlap's volume (mm³), its thickness (the thinnest of the three axis directions: per axis
/// the longest overlap along a line parallel to it, then the smallest of the three; a side-by-side overlap of 0.3 mm gives 0.3) and
/// the box the overlap lies in.</summary>
public sealed record InterferencePair(int A, int B, double Volume, double Thickness, double[] Min, double[] Max);

/// <summary>Pairwise overlap of closed meshes by ray parity on a grid of parallel lines: along each line the inside of a solid is
/// between its sorted crossings taken in pairs, the overlap is where both solids are inside. Volume from the lines along Z (cell area
/// times overlap length), thickness from the lines along X, Y and Z. Accuracy about one cell; a mesh with holes gives an approximate
/// answer. Pairs whose boxes do not overlap are skipped.</summary>
public static class MeshInterference
{
    /// <summary>At most this many lines per pair and axis; the cell grows for a large overlap box.</summary>
    public const int MaximumLines = 250_000;
    // Lines run a little off the cell centre, by a different fraction across and along, so that they rarely pass exactly through a
    // vertex or along an edge (a face diagonal) of a regular mesh.
    private const double OffsetU = 0.5137, OffsetV = 0.4719;

    public static IReadOnlyList<InterferencePair> Find(IReadOnlyList<InterferenceBody> bodies, double cell, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(bodies);
        if (!(cell > 0) || !double.IsFinite(cell)) throw new ArgumentOutOfRangeException(nameof(cell));
        var boxes = bodies.Select(Box).ToArray();
        var candidates = new List<(int, int)>();
        for (var a = 0; a < bodies.Count; a++)
            for (var b = a + 1; b < bodies.Count; b++)
                if (boxes[a] is { } ba && boxes[b] is { } bb && Enumerable.Range(0, 3).All(k => Math.Min(ba.Max[k], bb.Max[k]) > Math.Max(ba.Min[k], bb.Min[k])))
                    candidates.Add((a, b));
        var found = new InterferencePair?[candidates.Count];
        Parallel.For(0, candidates.Count, new ParallelOptions { CancellationToken = ct }, i =>
        {
            var (a, b) = candidates[i];
            found[i] = Pair(bodies[a], bodies[b], boxes[a]!.Value, boxes[b]!.Value, cell, a, b);
        });
        return [.. found.Where(x => x is not null).Select(x => x!)];
    }

    private static (double[] Min, double[] Max)? Box(InterferenceBody body)
    {
        double[] lo = [double.MaxValue, double.MaxValue, double.MaxValue], hi = [double.MinValue, double.MinValue, double.MinValue];
        foreach (var shell in body.Shells)
            for (var i = 0; i + 2 < shell.Length; i += 3)
                for (var k = 0; k < 3; k++) { lo[k] = Math.Min(lo[k], shell[i + k]); hi[k] = Math.Max(hi[k], shell[i + k]); }
        return lo[0] <= hi[0] ? (lo, hi) : null;
    }

    private static InterferencePair? Pair(InterferenceBody a, InterferenceBody b, (double[] Min, double[] Max) ba, (double[] Min, double[] Max) bb, double cell, int ia, int ib)
    {
        double[] min = [Math.Max(ba.Min[0], bb.Min[0]), Math.Max(ba.Min[1], bb.Min[1]), Math.Max(ba.Min[2], bb.Min[2])];
        double[] max = [Math.Min(ba.Max[0], bb.Max[0]), Math.Min(ba.Max[1], bb.Max[1]), Math.Min(ba.Max[2], bb.Max[2])];
        // Along Z first: no overlap there, none at all.
        var z = Lines(a, b, min, max, 2, cell);
        if (z.Volume <= 0) return null;
        var x = Lines(a, b, min, max, 0, cell);
        var y = Lines(a, b, min, max, 1, cell);
        var thickness = Math.Min(z.Longest, Math.Min(x.Longest, y.Longest));
        return new(ia, ib, z.Volume, thickness, z.Min, z.Max);
    }

    /// <summary>The lines along axis <paramref name="w"/> through the overlap box: overlap volume, the longest overlap on one line and
    /// the box of the overlap.</summary>
    private static (double Volume, double Longest, double[] Min, double[] Max) Lines(InterferenceBody a, InterferenceBody b, double[] min, double[] max, int w, double cell)
    {
        int u = (w + 1) % 3, v = (w + 2) % 3;
        double su = max[u] - min[u], sv = max[v] - min[v];
        var size = Math.Max(cell, Math.Sqrt(su * sv / MaximumLines));
        int nu = Math.Max(1, (int)Math.Ceiling(su / size)), nv = Math.Max(1, (int)Math.Ceiling(sv / size));
        var crossA = Crossings(a, min, u, v, w, size, nu, nv);
        var crossB = Crossings(b, min, u, v, w, size, nu, nv);
        double volume = 0, longest = 0;
        double[] lo = [double.MaxValue, double.MaxValue, double.MaxValue], hi = [double.MinValue, double.MinValue, double.MinValue];
        var area = size * size;
        var ia = new List<(double, double)>(); var ib = new List<(double, double)>();
        for (var j = 0; j < nv; j++)
            for (var i = 0; i < nu; i++)
            {
                var index = j * nu + i;
                if (crossA[index] is null || crossB[index] is null) continue;
                Inside(crossA[index]!, ia); Inside(crossB[index]!, ib);
                double length = 0, first = double.MaxValue, last = double.MinValue;
                int p = 0, q = 0;
                while (p < ia.Count && q < ib.Count)
                {
                    var from = Math.Max(ia[p].Item1, ib[q].Item1); var to = Math.Min(ia[p].Item2, ib[q].Item2);
                    if (to > from) { length += to - from; first = Math.Min(first, from); last = Math.Max(last, to); }
                    if (ia[p].Item2 < ib[q].Item2) p++; else q++;
                }
                if (length <= 0) continue;
                volume += length * area;
                longest = Math.Max(longest, length);
                lo[u] = Math.Min(lo[u], min[u] + i * size); hi[u] = Math.Max(hi[u], min[u] + (i + 1) * size);
                lo[v] = Math.Min(lo[v], min[v] + j * size); hi[v] = Math.Max(hi[v], min[v] + (j + 1) * size);
                lo[w] = Math.Min(lo[w], first); hi[w] = Math.Max(hi[w], last);
            }
        for (var k = 0; k < 3; k++) { lo[k] = Math.Max(lo[k], min[k]); hi[k] = Math.Min(hi[k], max[k]); }
        return (volume, longest, lo, hi);
    }

    /// <summary>Per line, the crossings of each shell (kept apart so that the shells' insides can be joined).</summary>
    private static List<float>?[]?[] Crossings(InterferenceBody body, double[] min, int u, int v, int w, double size, int nu, int nv)
    {
        var lines = new List<float>?[]?[nu * nv];
        for (var s = 0; s < body.Shells.Count; s++)
        {
            var t = body.Shells[s];
            for (var k = 0; k + 8 < t.Length; k += 9)
            {
                double u0 = t[k + u], v0 = t[k + v], u1 = t[k + 3 + u], v1 = t[k + 3 + v], u2 = t[k + 6 + u], v2 = t[k + 6 + v];
                var i0 = (int)Math.Ceiling((Math.Min(u0, Math.Min(u1, u2)) - min[u]) / size - OffsetU);
                var i1 = (int)Math.Floor((Math.Max(u0, Math.Max(u1, u2)) - min[u]) / size - OffsetU);
                var j0 = (int)Math.Ceiling((Math.Min(v0, Math.Min(v1, v2)) - min[v]) / size - OffsetV);
                var j1 = (int)Math.Floor((Math.Max(v0, Math.Max(v1, v2)) - min[v]) / size - OffsetV);
                i0 = Math.Max(i0, 0); j0 = Math.Max(j0, 0); i1 = Math.Min(i1, nu - 1); j1 = Math.Min(j1, nv - 1);
                if (i0 > i1 || j0 > j1) continue;
                var det = (u1 - u0) * (v2 - v0) - (u2 - u0) * (v1 - v0);
                if (Math.Abs(det) < 1e-18) continue;   // seen edge-on: no crossing
                double w0 = t[k + w], w1 = t[k + 3 + w], w2 = t[k + 6 + w];
                for (var j = j0; j <= j1; j++)
                {
                    var pv = min[v] + (j + OffsetV) * size;
                    for (var i = i0; i <= i1; i++)
                    {
                        var pu = min[u] + (i + OffsetU) * size;
                        var l1 = ((pu - u0) * (v2 - v0) - (u2 - u0) * (pv - v0)) / det;
                        var l2 = ((u1 - u0) * (pv - v0) - (pu - u0) * (v1 - v0)) / det;
                        var l0 = 1 - l1 - l2;
                        if (l0 < 0 || l1 < 0 || l2 < 0) continue;
                        var line = lines[j * nu + i] ??= new List<float>?[body.Shells.Count];
                        (line[s] ??= []).Add((float)(l0 * w0 + l1 * w1 + l2 * w2));
                    }
                }
            }
        }
        return lines;
    }

    /// <summary>The inside of the solid along one line: each shell's crossings sorted and taken in pairs (an odd last one, from a mesh
    /// with a hole, is dropped), then the shells' intervals joined.</summary>
    private static void Inside(List<float>?[] shells, List<(double, double)> result)
    {
        result.Clear();
        foreach (var crossings in shells)
        {
            if (crossings is null) continue;
            crossings.Sort();
            for (var i = 0; i + 1 < crossings.Count; i += 2) result.Add((crossings[i], crossings[i + 1]));
        }
        if (result.Count < 2) return;
        result.Sort((x, y) => x.Item1.CompareTo(y.Item1));
        var merged = 0;
        for (var i = 1; i < result.Count; i++)
        {
            if (result[i].Item1 <= result[merged].Item2) result[merged] = (result[merged].Item1, Math.Max(result[merged].Item2, result[i].Item2));
            else result[++merged] = result[i];
        }
        result.RemoveRange(merged + 1, result.Count - merged - 1);
    }
}
