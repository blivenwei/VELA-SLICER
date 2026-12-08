using LibTessDotNet.Double;
using Vela.Contracts;
namespace Vela.Application.Decals;

/// <summary>A ray hit of the solid preview in object coordinates: the surface point, the hit face's outward normal (original
/// winding, not turned toward the ray) and the vertex normal interpolated at the hit (null: use the face normal).</summary>
public readonly record struct DecalSolidHit(DecalVector Point, DecalVector FaceNormal, DecalVector? VertexNormal);

/// <summary>A filtered ray cast in object coordinates (unit direction): the nearest hit on the host parts, either face side, or null.</summary>
public delegate DecalSolidHit? DecalSolidCast(DecalVector origin, DecalVector direction);

/// <summary>What the surface stage depends on. <see cref="Placement"/> has the running size factor folded into L;
/// <see cref="InstanceLinear"/> is the working instance's row-major 3x3 linear part the edge lengths are measured through;
/// <see cref="Delta"/> the main group's signed distance (graphic mm, positive inside; null: straight profile);
/// <see cref="RayLift"/> how far above the card a parallel ray starts (object mm).</summary>
public sealed record DecalSolidInput(DecalOutline Outline, int MainGroup, int PlateGroup, DecalProjectionPlacement Placement, double[] InstanceLinear,
    double RayLift, string Profile, double Width, Func<double, double, double>? Delta, double SampleLength = DecalSolidBuilder.SampleLength);

/// <summary>The height parameters: only these change without new rays.</summary>
public sealed record DecalSolidParams(string Effect, double Height, double Depth, string Profile, double Width, bool Flat, double Drop, double PlateHeight)
{
    public bool Straight => Profile is not ("chamfer" or "round");

    /// <summary>The profile function e = c(min(δ/w, 1)).</summary>
    public double E(double delta)
    {
        if (Straight) return 1;
        var t = Math.Min(delta / Width, 1);
        if (!(t > 0)) return 0;
        if (Profile == "chamfer") return t;
        var u = 1 - t;
        return Math.Sqrt(Math.Max(0, 1 - u * u));
    }

    public static DecalSolidParams From(string effect, DecalShapeParams p, bool plate)
    {
        bool S(string key) => DecalShapeParams.Shows(key, effect, plate, projected: true, p);
        var profile = S("profile") ? p.Profile ?? "straight" : "straight";
        var width = S("width") ? p.Width ?? 0 : 0;
        return new(effect, S("height") ? p.Height ?? 1 : 0, S("depth") ? p.Depth ?? 1 : 0, profile, width, S("top") && p.Flat,
            S("drop") ? p.Drop ?? 0 : 0, S("plateHeight") ? p.PlateHeight ?? 1 : 0);
    }
}

/// <summary>The preview solid in object coordinates, SceneGeometry layout (position, face normal, colour; three vertices per
/// triangle): opaque parts, the engraved cavity and the inlay modifier.</summary>
public sealed record DecalSolidMesh(float[] Opaque, float[] Engrave, float[] Modifier)
{
    public const int Stride = 9;
    public int TriangleCount => (Opaque.Length + Engrave.Length + Modifier.Length) / (3 * Stride);
}

/// <summary>The surface stage's result: each group's subdivided card mesh with every vertex cast onto the host, and the
/// triangles that survived. Immutable; the heights are recomputed from it without new rays.</summary>
public sealed class DecalSolidSurface
{
    internal DecalSolidSurface(DecalSolidInput input, double[] gx, double[] gy, double[] delta, DecalSolidHit?[] hits, double[] k, int[] main, int[] plate,
        int dropped, int rays, Dictionary<(double, double), DecalSolidHit?> cache, Dictionary<(int, int), int> mids)
    {
        Input = input; Gx = gx; Gy = gy; Delta = delta; Hits = hits; K = k; Main = main; Plate = plate; Dropped = dropped; Rays = rays; Cache = cache; Mids = mids;
    }
    public DecalSolidInput Input { get; }
    internal double[] Gx { get; }
    internal double[] Gy { get; }
    internal double[] Delta { get; }
    internal DecalSolidHit?[] Hits { get; }
    internal double[] K { get; }
    internal int[] Main { get; }
    internal int[] Plate { get; }
    internal Dictionary<(double, double), DecalSolidHit?> Cache { get; }
    /// <summary>Every midpoint made (edge (low, high) → vertex): tells a retried triangle's split edge beside a kept neighbour's
    /// whole edge from a real boundary.</summary>
    internal Dictionary<(int, int), int> Mids { get; }
    public int VertexCount => Gx.Length;
    public int TriangleCount => (Main.Length + Plate.Length) / 3;
    public int Dropped { get; }
    public int Rays { get; }
    public DecalVector? SurfacePoint(int i) => Hits[i]?.Point;
}

/// <summary>The solid preview of a decal edit: the outline triangulated, subdivided to <see cref="SampleLength"/> world mm, each
/// vertex dropped onto the host along the projection and raised by the height formula, closed with side walls. No boolean
/// with the host. Pure: the caller supplies the ray cast.</summary>
public static class DecalSolidBuilder
{
    public const double SampleLength = 0.5;
    public const double Sink = 0.05, Lift = 0.4, KMax = 2;
    /// <summary>How far the shown engraved cavity's outer skin stands above the surface (world mm): Orca's SAFE_SURFACE_OFFSET, not
    /// <see cref="Lift"/>. The cavity is drawn depth tested, so a 0.4 mm skin stood out as grey letters that read as raised text.</summary>
    public const double EngraveShownLift = 0.015;
    public const int VertexBudget = 20000;
    /// <summary>Hard stop: more vertices than this and no solid is built (the stand-in shows).</summary>
    public const int VertexLimit = 400000;
    private const int CancelEvery = 512;

    /// <summary><paramref name="previous"/>: an earlier surface of the same placement, instance and host, whose hits are reused for
    /// vertices at the same graphic point. Null when no vertex hit or the budget is exceeded.</summary>
    public static DecalSolidSurface? Surface(DecalSolidInput input, DecalSolidCast cast, DecalSolidSurface? previous, CancellationToken ct)
    {
        var p = input.Placement;
        var detL = p.L00 * p.L11 - p.L01 * p.L10;
        if (!(Math.Abs(detL) > 1e-12) || !double.IsFinite(detL)) return null;
        var dir = p.Dir.Normalized(); var up = p.Up.Normalized(); var right = DecalPlacementMath.Right(p);
        var a = input.InstanceLinear;
        DecalVector W(DecalVector v) => new(a[0] * v.X + a[1] * v.Y + a[2] * v.Z, a[3] * v.X + a[4] * v.Y + a[5] * v.Z, a[6] * v.X + a[7] * v.Y + a[8] * v.Z);
        var cx = right * p.L00 + up * p.L10; var cy = right * p.L01 + up * p.L11;
        var wx = W(cx); var wy = W(cy);
        double WorldLength(double dx, double dy) => (wx * dx + wy * dy).Length;
        double CardLength(double dx, double dy) => (cx * dx + cy * dy).Length;

        var gx = new List<double>(); var gy = new List<double>();
        var index = new Dictionary<(double, double), int>();
        int Vertex(double x, double y)
        {
            if (index.TryGetValue((x, y), out var i)) return i;
            i = gx.Count; gx.Add(x); gy.Add(y); index[(x, y)] = i;
            if (i >= VertexLimit) throw new BudgetExceeded();
            return i;
        }
        try
        {
            var groups = new[] { input.MainGroup, input.PlateGroup };
            var raw = new List<int>[2];
            double area = 0;
            for (var gi = 0; gi < 2; gi++)
            {
                raw[gi] = [];
                var g = groups[gi];
                if (g < 0 || g >= input.Outline.Groups.Count) continue;
                foreach (var polygon in input.Outline.Groups[g])
                {
                    var tess = new Tess { NoEmptyPolygons = true };
                    foreach (var ring in new[] { polygon.Contour }.Concat(polygon.Holes))
                    {
                        if (ring.Length < 6) continue;
                        var verts = new ContourVertex[ring.Length / 2];
                        for (var k = 0; k < verts.Length; k++) verts[k].Position = new Vec3(ring[2 * k], ring[2 * k + 1], 0);
                        tess.AddContour(verts, ContourOrientation.Original);
                    }
                    tess.Tessellate(WindingRule.EvenOdd, ElementType.Polygons, 3);
                    var vs = tess.Vertices; var el = tess.Elements;
                    for (var t = 0; t + 2 < tess.ElementCount * 3; t += 3)
                    {
                        if (el[t] < 0 || el[t + 1] < 0 || el[t + 2] < 0) continue;
                        int i0 = Vertex(vs[el[t]].Position.X, vs[el[t]].Position.Y), i1 = Vertex(vs[el[t + 1]].Position.X, vs[el[t + 1]].Position.Y),
                            i2 = Vertex(vs[el[t + 2]].Position.X, vs[el[t + 2]].Position.Y);
                        if (i0 == i1 || i1 == i2 || i0 == i2) continue;
                        raw[gi].AddRange([i0, i1, i2]);
                        area += Math.Abs((gx[i1] - gx[i0]) * (gy[i2] - gy[i0]) - (gx[i2] - gx[i0]) * (gy[i1] - gy[i0])) / 2;
                    }
                }
            }
            ct.ThrowIfCancellationRequested();
            if (raw[0].Count == 0 && raw[1].Count == 0) return null;
            // The vertex count is estimated from the world area; a large text gets a longer edge.
            var length = input.SampleLength;
            var worldArea = area * wx.Cross(wy).Length;
            var estimate = worldArea / (Math.Sqrt(3) / 2 * length * length);
            if (estimate > VertexBudget) length *= Math.Sqrt(estimate / VertexBudget);

            var band = input.Delta is not null && input.Profile is "chamfer" or "round" && input.Width > 0;
            var delta = new List<double>();
            double Delta(int v)
            {
                while (delta.Count <= v) delta.Add(double.NaN);
                if (double.IsNaN(delta[v])) delta[v] = input.Delta is { } f ? f(gx[v], gy[v]) : double.PositiveInfinity;
                return delta[v];
            }
            var mids = new Dictionary<(int, int), int>();
            int Mid(int i, int j)
            {
                var key = i < j ? (i, j) : (j, i);
                if (!mids.TryGetValue(key, out var m)) mids[key] = m = Vertex((gx[i] + gx[j]) / 2, (gy[i] + gy[j]) / 2);
                return m;
            }
            bool Long(int i, int j, bool profiled)
            {
                double dx = gx[j] - gx[i], dy = gy[j] - gy[i];
                var world = WorldLength(dx, dy);
                if (world > length) return true;
                // the profile band (δ < w): card edges down to w/4, never below 0.1 mm in the world
                return profiled && world > 0.1 && CardLength(dx, dy) > input.Width / 4 && (Delta(i) < input.Width || Delta(j) < input.Width);
            }
            var tris = new int[2][];
            for (var gi = 0; gi < 2; gi++) tris[gi] = Subdivide(raw[gi], (i, j) => Long(i, j, band && gi == 0), Mid, ct);

            // One ray per vertex, cached by graphic point.
            var cache = previous is not null && SameRays(previous.Input, input) ? new Dictionary<(double, double), DecalSolidHit?>(previous.Cache) : [];
            var hits = new List<DecalSolidHit?>(); var ks = new List<double>();
            var perspective = p.Perspective && p.EyeDistance > 0;
            var eye = p.Centre + dir * p.EyeDistance;
            var rays = 0;
            void Cast(int upTo)
            {
                for (var v = hits.Count; v < upTo; v++)
                {
                    if (v % CancelEvery == 0) ct.ThrowIfCancellationRequested();
                    if (!cache.TryGetValue((gx[v], gy[v]), out var hit))
                    {
                        var q = DecalPlacementMath.CardPoint(p, gx[v], gy[v]);
                        hit = perspective ? cast(eye, (q - eye).Normalized()) : cast(q + dir * input.RayLift, -dir);
                        rays++;
                        // Face selection: facing the projection, and the eye in perspective.
                        if (hit is { } h && (!(h.FaceNormal.Dot(dir) > 0) || perspective && !(h.FaceNormal.Dot(eye - h.Point) > 0))) hit = null;
                        cache[(gx[v], gy[v])] = hit;
                    }
                    hits.Add(hit);
                    ks.Add(hit is { } x ? KOf(x.VertexNormal ?? x.FaceNormal, dir) : double.NaN);
                }
            }
            Cast(gx.Count);
            if (hits.All(h => h is null)) return null;

            // Drop a triangle with a vertex missed or an edge crossing to another surface; up to two more subdivision levels are tried first.
            var dropped = 0;
            // Each retry level splits the edges of every bad triangle in one conforming round (a kept neighbour sharing a split edge is
            // split along it too), so the kept mesh stays conforming: no T junction, no crack.
            int[] Keep(int[] list)
            {
                var current = list;
                for (var level = 0; ; level++)
                {
                    Cast(gx.Count);
                    var marked = new HashSet<(int, int)>();
                    for (var t = 0; t + 2 < current.Length; t += 3)
                    {
                        int i = current[t], j = current[t + 1], k = current[t + 2];
                        if (Good(i, j) && Good(j, k) && Good(k, i)) continue;
                        marked.Add(i < j ? (i, j) : (j, i)); marked.Add(j < k ? (j, k) : (k, j)); marked.Add(k < i ? (k, i) : (i, k));
                    }
                    if (marked.Count == 0 || level >= 2) break;
                    current = Subdivide(new List<int>(current), (i, j) => marked.Contains((i, j)), Mid, ct);
                }
                Cast(gx.Count);
                var kept = new List<int>(current.Length);
                for (var t = 0; t + 2 < current.Length; t += 3)
                {
                    int i = current[t], j = current[t + 1], k = current[t + 2];
                    if (Good(i, j) && Good(j, k) && Good(k, i)) kept.AddRange([i, j, k]); else dropped++;
                }
                return kept.ToArray();
            }
            bool Good(int i, int j)
            {
                if (hits[i] is not { } a1 || hits[j] is not { } b1) return false;
                var cardLength = CardLength(gx[j] - gx[i], gy[j] - gy[i]);
                return Math.Abs(a1.Point.Dot(dir) - b1.Point.Dot(dir)) <= 4 * cardLength;
            }
            var main = Keep(tris[0]); var plate = Keep(tris[1]);
            if (main.Length == 0 && plate.Length == 0) return null;
            for (var v = 0; v < gx.Count; v++) Delta(v);
            // Orientation: the top faces +Dir when the graphic triangle runs counter-clockwise and L keeps the handedness.
            Orient(main, gx, gy, detL); Orient(plate, gx, gy, detL);
            return new(input, gx.ToArray(), gy.ToArray(), delta.ToArray(), hits.ToArray(), ks.ToArray(), main, plate, dropped, rays, cache, mids);
        }
        catch (BudgetExceeded) { return null; }
    }

    private sealed class BudgetExceeded : Exception;

    private static bool SameRays(DecalSolidInput a, DecalSolidInput b) =>
        a.Placement == b.Placement && a.InstanceLinear.SequenceEqual(b.InstanceLinear) && a.RayLift == b.RayLift;

    /// <summary>K = 1/cos θ, θ the angle between the normal and Dir, at most <see cref="KMax"/>.</summary>
    public static double KOf(DecalVector normal, DecalVector dir)
    {
        var cos = normal.Normalized().Dot(dir.Normalized());
        return cos >= 1 / KMax ? 1 / cos : KMax;
    }

    /// <summary>Conforming midpoint subdivision until no edge is long: an edge is split in both triangles that share it. An edge's
    /// verdict depends on its two ends only, so a triangle with no long edge is final; each round looks only at the triangles the
    /// round before made.</summary>
    internal static int[] Subdivide(List<int> triangles, Func<int, int, bool> isLong, Func<int, int, int> mid, CancellationToken ct)
    {
        var final = new List<int>(triangles.Count * 4);
        var current = triangles;
        var decided = new Dictionary<(int, int), bool>();
        bool Split(int i, int j)
        {
            var key = i < j ? (i, j) : (j, i);
            if (!decided.TryGetValue(key, out var s)) decided[key] = s = isLong(key.Item1, key.Item2);
            return s;
        }
        for (var round = 0; round < 64 && current.Count > 0; round++)
        {
            ct.ThrowIfCancellationRequested();
            var next = new List<int>(current.Count * 2);
            for (var t = 0; t + 2 < current.Count; t += 3)
            {
                int a = current[t], b = current[t + 1], c = current[t + 2];
                bool ab = Split(a, b), bc = Split(b, c), ca = Split(c, a);
                var n = (ab ? 1 : 0) + (bc ? 1 : 0) + (ca ? 1 : 0);
                if (n == 0) { final.Add(a); final.Add(b); final.Add(c); continue; }
                if (n == 3)
                {
                    int m0 = mid(a, b), m1 = mid(b, c), m2 = mid(c, a);
                    next.AddRange([a, m0, m2, m0, b, m1, m2, m1, c, m0, m1, m2]);
                    continue;
                }
                while (!(n == 1 ? ab : ab && bc))
                {
                    (a, b, c) = (b, c, a);
                    (ab, bc, ca) = (bc, ca, ab);
                }
                if (n == 1) { var m = mid(a, b); next.AddRange([a, m, c, m, b, c]); }
                else { int m0 = mid(a, b), m1 = mid(b, c); next.AddRange([m0, b, m1, a, m0, m1, a, m1, c]); }
            }
            current = next;
        }
        final.AddRange(current);   // past the round limit: kept as they are
        return final.ToArray();
    }

    private static void Orient(int[] t, List<double> gx, List<double> gy, double detL)
    {
        for (var i = 0; i + 2 < t.Length; i += 3)
        {
            var cross = (gx[t[i + 1]] - gx[t[i]]) * (gy[t[i + 2]] - gy[t[i]]) - (gx[t[i + 2]] - gx[t[i]]) * (gy[t[i + 1]] - gy[t[i]]);
            if (cross * detL < 0) (t[i + 1], t[i + 2]) = (t[i + 2], t[i + 1]);
        }
    }

    /// <summary>Tops and bottoms by the engine's formula, closed with walls on the boundary edges. Null for a colour-only effect.
    /// Milliseconds; no rays.</summary>
    public static DecalSolidMesh? Heights(DecalSolidSurface surface, DecalSolidParams p, uint mainColour, uint plateColour)
    {
        if (p.Effect is not (DecalProtocol.Raise or DecalProtocol.Engrave or DecalProtocol.Inlay)) return null;
        var dir = surface.Input.Placement.Dir.Normalized();
        var hits = surface.Hits; var k = surface.K;
        double Sigma(int v) => hits[v]!.Value.Point.Dot(dir);
        DecalVector S(int v) => hits[v]!.Value.Point;
        double E(int v) => p.E(surface.Delta[v]);
        var hasPlate = surface.Plate.Length > 0 && p.Effect == DecalProtocol.Raise;
        var raised = p.Effect is DecalProtocol.Raise or DecalProtocol.Inlay;
        double sigmaMax = double.NegativeInfinity, plateSigmaMax = double.NegativeInfinity;
        if (raised) foreach (var v in surface.Main) { sigmaMax = Math.Max(sigmaMax, Sigma(v)); plateSigmaMax = Math.Max(plateSigmaMax, Sigma(v)); }
        if (hasPlate) foreach (var v in surface.Plate) plateSigmaMax = Math.Max(plateSigmaMax, Sigma(v));
        var zPlate = plateSigmaMax + p.PlateHeight;
        var zTop = (hasPlate ? zPlate : sigmaMax) + p.Height;
        // the plate's top B(s) at a vertex: flat at zPlate, else plateHeight·K above s
        DecalVector B(int v) => p.Flat ? S(v) + dir * (zPlate - Sigma(v)) : S(v) + dir * (p.PlateHeight * k[v]);

        var opaque = new List<float>(); var engrave = new List<float>(); var modifier = new List<float>();
        if (raised)
        {
            Close(opaque, surface.Main, surface.Mids, v =>
            {
                var b0 = hasPlate ? B(v) : S(v);
                var top = p.Flat ? S(v) + dir * (zTop - p.Drop * (1 - E(v)) - Sigma(v)) : b0 + dir * (p.Height * E(v) * k[v]);
                return (top, b0 - dir * Sink);
            }, SceneColour(mainColour), surface.VertexCount);
        }
        if (hasPlate) Close(opaque, surface.Plate, surface.Mids, v => (B(v), S(v) - dir * Sink), SceneColour(plateColour), surface.VertexCount);
        if (p.Effect is DecalProtocol.Engrave or DecalProtocol.Inlay)
        {
            var target = p.Effect == DecalProtocol.Engrave ? engrave : modifier;
            var colour = p.Effect == DecalProtocol.Engrave ? 0x4D4D4Du : 0xFFFF00u;
            var lift = p.Effect == DecalProtocol.Engrave ? EngraveShownLift / WorldPerObject(surface.Input.InstanceLinear, dir) : Lift;
            Close(target, surface.Main, surface.Mids, v => (S(v) + dir * lift, S(v) - dir * (p.Depth * E(v) * k[v])), colour, surface.VertexCount);
        }
        return new(opaque.ToArray(), engrave.ToArray(), modifier.ToArray());
    }

    /// <summary>World mm per object mm along <paramref name="dir"/> through the instance's linear part; 1 when degenerate.</summary>
    private static double WorldPerObject(double[] a, DecalVector dir)
    {
        var w = new DecalVector(a[0] * dir.X + a[1] * dir.Y + a[2] * dir.Z, a[3] * dir.X + a[4] * dir.Y + a[5] * dir.Z, a[6] * dir.X + a[7] * dir.Y + a[8] * dir.Z).Length;
        return w > 1e-9 && double.IsFinite(w) ? w : 1;
    }

    /// <summary>Lix adjust_color_for_rendering (SceneGeometry.ForRendering): a near-black colour draws as grey 0.2.</summary>
    private static uint SceneColour(uint c)
    {
        const uint threshold = 51;
        return ((c >> 16) & 255) < threshold && ((c >> 8) & 255) < threshold && (c & 255) < threshold ? threshold << 16 | threshold << 8 | threshold : c & 0xFFFFFF;
    }

    /// <summary>Top skin, bottom skin (reversed) and the walls of edges only one triangle has. Runs on the UI thread on a height
    /// change (budget 5 ms), so it writes straight into one array.</summary>
    private static void Close(List<float> o, int[] tris, Dictionary<(int, int), int> mids, Func<int, (DecalVector Top, DecalVector Bottom)> at, uint colour, int vertexCount)
    {
        if (tris.Length == 0) return;
        var top = new DecalVector[vertexCount]; var bottom = new DecalVector[vertexCount]; var known = new bool[vertexCount];
        foreach (var v in tris) if (!known[v]) { known[v] = true; (top[v], bottom[v]) = at(v); }
        var edges = new Dictionary<(int, int), int>(tris.Length);
        static (int, int) Key(int i, int j) => i < j ? (i, j) : (j, i);
        for (var t = 0; t + 2 < tris.Length; t += 3)
            for (var e = 0; e < 3; e++)
            {
                var key = Key(tris[t + e], tris[t + (e + 1) % 3]);
                edges[key] = edges.GetValueOrDefault(key) + 1;
            }
        var walls = 0;
        foreach (var c in edges.Values) if (c == 1) walls++;
        var data = new float[(tris.Length / 3 * 2 + walls * 2) * 3 * DecalSolidMesh.Stride];
        var w = 0;
        float r = ((colour >> 16) & 255) / 255f, g = ((colour >> 8) & 255) / 255f, b = (colour & 255) / 255f;
        void Tri(in DecalVector a, in DecalVector bb, in DecalVector c)
        {
            var n = (bb - a).Cross(c - a);
            var l = n.Length;
            n = l > 0 && double.IsFinite(l) ? n * (1 / l) : new(0, 0, 1);
            Put(a, n); Put(bb, n); Put(c, n);
        }
        void Put(in DecalVector x, in DecalVector n)
        {
            data[w++] = (float)x.X; data[w++] = (float)x.Y; data[w++] = (float)x.Z;
            data[w++] = (float)n.X; data[w++] = (float)n.Y; data[w++] = (float)n.Z;
            data[w++] = r; data[w++] = g; data[w++] = b;
        }
        for (var t = 0; t + 2 < tris.Length; t += 3)
        {
            int i = tris[t], j = tris[t + 1], c = tris[t + 2];
            Tri(top[i], top[j], top[c]);
            Tri(bottom[i], bottom[c], bottom[j]);
            for (var e = 0; e < 3; e++)
            {
                int a = tris[t + e], bb = tris[t + (e + 1) % 3];
                if (edges[Key(a, bb)] != 1) continue;
                Tri(bottom[a], bottom[bb], top[bb]);
                Tri(bottom[a], top[bb], top[a]);
            }
        }
        o.AddRange(data);
    }
}
