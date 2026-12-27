using System.Numerics;
using Vela.Contracts;

namespace Vela.Rendering;

public readonly record struct PickRay(Vector3 Origin, Vector3 Direction, Vector3? Eye);

/// <summary>A hit with what the decal solid preview needs: the hit triangle (picker order), its outward normal by the original
/// winding (not turned toward the ray; the mesh-to-world determinant's sign applied, so a mirrored part still points out) and the
/// barycentric (u, v) of the hit.</summary>
public readonly record struct PickerHit(PaintHit Hit, int Entry, int Triangle, Vector3 OutwardNormal, float U, float V);

/// <summary>The chunks of the picker a decal card window can reach; built once per placement and scene. Kept chunks are bucketed by
/// card box in a grid over the window, so a ray only tests the chunks whose box holds its card point (every point of a parallel
/// ray, or of a perspective ray in front of the eye, maps to the same card point).</summary>
public sealed class PickerWindow
{
    internal PickerWindow((int Entry, int[] Chunks)[] parts, int total, Func<Vector3, Vector2?> toCard, Vector2 min, Vector2 max, int columns, int rows,
        (int Entry, int Chunk)[][] cells, (int Entry, int Chunk)[] always)
    { Parts = parts; TotalChunks = total; ToCard = toCard; Min = min; Max = max; Columns = columns; Rows = rows; Cells = cells; Always = always; }
    internal (int Entry, int[] Chunks)[] Parts { get; }
    internal Func<Vector3, Vector2?> ToCard { get; }
    internal Vector2 Min { get; }
    internal Vector2 Max { get; }
    internal int Columns { get; }
    internal int Rows { get; }
    internal (int Entry, int Chunk)[][] Cells { get; }
    internal (int Entry, int Chunk)[] Always { get; }
    public int ChunkCount => Parts.Sum(p => p.Chunks.Length);
    public int TotalChunks { get; }
}

/// <summary>
/// GL-free closest-hit ray cast over scene meshes. Triangles are cached in world space with the same float transform as
/// SceneViewport geometry, Morton-sorted by centroid in fixed-size chunk AABBs. Immutable; safe to share across threads.
/// </summary>
public sealed class MeshPicker
{
    private const int ChunkSize = 32;
    private const float OrthographicEyeDistance = 1000;
    private sealed class Entry
    {
        public required RenderMesh Mesh;
        public required Matrix4x4 WorldToLocal;
        public required float[] Triangles; // v0, e1, e2 per triangle (9 floats)
        public required int[] Facets;
        public required float[] ChunkBounds; // min xyz, max xyz per chunk
        public Vector3 Minimum, Maximum;
        public float Orientation = 1;
        public Matrix4x4 NormalMap; // |det A|·A⁻ᵀ (row-vector form): local edge cross → outward world cross, area-weighted
    }
    /// <summary>Faces around each vertex of one mesh (welded by position) and the local face vectors (cross of the edges, twice the
    /// area) per original face. Depends on the mesh data only, so it is kept per MeshData across scene publications.</summary>
    private sealed record VertexFaces(int[] Weld, int[] Start, int[] Faces, Vector3[] FaceCross, uint[] Indices);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<MeshData, Lazy<VertexFaces>> Adjacencies = new();
    private readonly Entry[] entries;
    public int TriangleCount { get; }

    public MeshPicker(IReadOnlyList<RenderMesh> meshes)
    {
        var list = new List<Entry>(meshes.Count);
        foreach (var mesh in meshes)
        {
            if (!Matrix4x4.Invert(ToMatrix(mesh.Transform), out var inverse)) continue;
            var source = mesh.Mesh.Vertices.AsSpan(); var indices = mesh.Mesh.Indices.AsSpan();
            var world = new Vector3[source.Length / 3];
            for (var i = 0; i < world.Length; i++) world[i] = Transform(source.Slice(i * 3, 3), mesh.Transform);
            var count = indices.Length / 3;
            var order = new int[count]; var codes = new uint[count]; var n = 0;
            Vector3 lowest = new(float.MaxValue), highest = new(float.MinValue);
            foreach (var p in world) { lowest = Vector3.Min(lowest, p); highest = Vector3.Max(highest, p); }
            var scale = new Vector3(1023) / Vector3.Max(highest - lowest, new(1e-12f));
            for (var f = 0; f < count; f++)
            {
                uint a = indices[f * 3], b = indices[f * 3 + 1], c = indices[f * 3 + 2];
                if (a >= world.Length || b >= world.Length || c >= world.Length) continue;
                var q = Vector3.Clamp(((world[a] + world[b] + world[c]) / 3 - lowest) * scale, Vector3.Zero, new(1023));
                codes[n] = Morton((uint)q.X) | Morton((uint)q.Y) << 1 | Morton((uint)q.Z) << 2;
                order[n++] = f;
            }
            // Morton-sorted centroids keep chunk boxes tight regardless of native triangle order.
            Array.Sort(codes, order, 0, n);
            var triangles = new float[n * 9]; var facets = new int[n];
            for (var i = 0; i < n; i++)
            {
                var f = order[i];
                Vector3 p0 = world[indices[f * 3]], e1 = world[indices[f * 3 + 1]] - p0, e2 = world[indices[f * 3 + 2]] - p0;
                var t = triangles.AsSpan(i * 9, 9);
                t[0] = p0.X; t[1] = p0.Y; t[2] = p0.Z; t[3] = e1.X; t[4] = e1.Y; t[5] = e1.Z; t[6] = e2.X; t[7] = e2.Y; t[8] = e2.Z;
                facets[i] = f;
            }
            if (n == 0) continue;
            var chunks = (n + ChunkSize - 1) / ChunkSize;
            var bounds = new float[chunks * 6];
            Vector3 minimum = new(float.MaxValue), maximum = new(float.MinValue);
            for (var k = 0; k < chunks; k++)
            {
                Vector3 lo = new(float.MaxValue), hi = new(float.MinValue);
                for (int i = k * ChunkSize, end = Math.Min(n, i + ChunkSize); i < end; i++)
                {
                    var p0 = new Vector3(triangles[i * 9], triangles[i * 9 + 1], triangles[i * 9 + 2]);
                    var p1 = p0 + new Vector3(triangles[i * 9 + 3], triangles[i * 9 + 4], triangles[i * 9 + 5]);
                    var p2 = p0 + new Vector3(triangles[i * 9 + 6], triangles[i * 9 + 7], triangles[i * 9 + 8]);
                    lo = Vector3.Min(lo, Vector3.Min(p0, Vector3.Min(p1, p2))); hi = Vector3.Max(hi, Vector3.Max(p0, Vector3.Max(p1, p2)));
                }
                bounds[k * 6] = lo.X; bounds[k * 6 + 1] = lo.Y; bounds[k * 6 + 2] = lo.Z;
                bounds[k * 6 + 3] = hi.X; bounds[k * 6 + 4] = hi.Y; bounds[k * 6 + 5] = hi.Z;
                minimum = Vector3.Min(minimum, lo); maximum = Vector3.Max(maximum, hi);
            }
            var linear = ToMatrix(mesh.Transform);
            var orientation = new Matrix4x4(linear.M11, linear.M12, linear.M13, 0, linear.M21, linear.M22, linear.M23, 0, linear.M31, linear.M32, linear.M33, 0, 0, 0, 0, 1).GetDeterminant() < 0 ? -1f : 1f;
            var linear3 = new Matrix4x4(linear.M11, linear.M12, linear.M13, 0, linear.M21, linear.M22, linear.M23, 0, linear.M31, linear.M32, linear.M33, 0, 0, 0, 0, 1);
            var normalMap = Matrix4x4.Invert(linear3, out var inv3) ? Matrix4x4.Transpose(inv3) * MathF.Abs(linear3.GetDeterminant()) : Matrix4x4.Identity;
            list.Add(new Entry { Mesh = mesh, WorldToLocal = inverse, Triangles = triangles, Facets = facets, ChunkBounds = bounds, Minimum = minimum, Maximum = maximum,
                Orientation = orientation, NormalMap = normalMap });
            TriangleCount += n;
        }
        entries = list.ToArray();
    }

    private static uint Morton(uint x)
    {
        x = (x | x << 16) & 0x030000FF; x = (x | x << 8) & 0x0300F00F;
        x = (x | x << 4) & 0x030C30C3; return (x | x << 2) & 0x09249249;
    }

    public static Matrix4x4 ToMatrix(FrozenBuffer<float> m) => new(
        m[0], m[4], m[8], 0,
        m[1], m[5], m[9], 0,
        m[2], m[6], m[10], 0,
        m[3], m[7], m[11], 1);

    internal static Vector3 Transform(ReadOnlySpan<float> p, FrozenBuffer<float> m) => new(
        m[0] * p[0] + m[1] * p[1] + m[2] * p[2] + m[3],
        m[4] * p[0] + m[5] * p[1] + m[6] * p[2] + m[7],
        m[8] * p[0] + m[9] * p[1] + m[10] * p[2] + m[11]);

    public static PickRay CreateRay(Matrix4x4 view, Matrix4x4 projection, Vector2 pixel, int width, int height)
    {
        if (!Matrix4x4.Invert(view * projection, out var inverse)) throw new ArgumentException("View projection is singular.", nameof(view));
        var x = 2 * pixel.X / Math.Max(1, width) - 1; var y = 1 - 2 * pixel.Y / Math.Max(1, height);
        var near = Unproject(new(x, y, -1, 1), inverse); var far = Unproject(new(x, y, 1, 1), inverse);
        var direction = Vector3.Normalize(far - near);
        Vector3? eye = null;
        // Perspective projections carry -z into w (M34 = -1); orthographic keeps w = 1.
        if (projection.M34 != 0 && Matrix4x4.Invert(view, out var camera)) eye = camera.Translation;
        return new(near, direction, eye);
    }
    private static Vector3 Unproject(Vector4 clip, Matrix4x4 inverse)
    { var p = Vector4.Transform(clip, inverse); return new Vector3(p.X, p.Y, p.Z) / p.W; }

    public PaintHit? Pick(PickRay ray) => Pick(ray, null);

    /// <summary>Closest hit on the model parts <paramref name="accept"/> admits by (object, instance, volume); others are
    /// transparent. Modifier-like volumes are not hit.</summary>
    public PaintHit? Pick(PickRay ray, Func<int, int, int, bool>? accept) => Pick(ray, accept, volumes: false);

    /// <summary>As <see cref="Pick(PickRay, Func{int, int, int, bool}?)"/>; <paramref name="volumes"/> also hits the modifier-like
    /// volumes (a selection click).</summary>
    public PaintHit? Pick(PickRay ray, Func<int, int, int, bool>? accept, bool volumes) => Pick(ray, accept, volumes, null);

    /// <summary>As above; hits at world points <paramref name="clipped"/> admits are passed through (the painting tools' section view).</summary>
    public PaintHit? Pick(PickRay ray, Func<int, int, int, bool>? accept, bool volumes, Func<Vector3, bool>? clipped)
    {
        var origin = ray.Origin; var direction = ray.Direction;
        var inverseDirection = new Vector3(1 / direction.X, 1 / direction.Y, 1 / direction.Z);
        var best = float.PositiveInfinity; Entry? hitEntry = null; var hitTriangle = -1;
        foreach (var entry in entries)
        {
            if (!volumes && !entry.Mesh.IsModelPart) continue;
            if (accept is not null && !accept(entry.Mesh.ObjectIndex, entry.Mesh.InstanceIndex, entry.Mesh.VolumeIndex)) continue;
            if (!Slab(origin, inverseDirection, entry.Minimum, entry.Maximum, best)) continue;
            var tris = entry.Triangles; var bounds = entry.ChunkBounds; var n = entry.Facets.Length;
            for (var k = 0; k * ChunkSize < n; k++)
            {
                if (!Slab(origin, inverseDirection, new(bounds[k * 6], bounds[k * 6 + 1], bounds[k * 6 + 2]),
                    new(bounds[k * 6 + 3], bounds[k * 6 + 4], bounds[k * 6 + 5]), best)) continue;
                for (int i = k * ChunkSize, end = Math.Min(n, i + ChunkSize); i < end; i++)
                {
                    var t = Intersect(origin, direction, tris.AsSpan(i * 9, 9));
                    if (t < best && (clipped is null || !clipped(origin + direction * t))) { best = t; hitEntry = entry; hitTriangle = i; }
                }
            }
        }
        if (hitEntry is null) return null;
        var tri = hitEntry.Triangles.AsSpan(hitTriangle * 9, 9);
        var normal = Vector3.Normalize(Vector3.Cross(new(tri[3], tri[4], tri[5]), new(tri[6], tri[7], tri[8])));
        if (Vector3.Dot(normal, direction) > 0) normal = -normal;
        var world = origin + direction * best;
        var eye = ray.Eye ?? world - direction * OrthographicEyeDistance;
        var mesh = hitEntry.Mesh;
        return new PaintHit(mesh.ObjectIndex, mesh.VolumeIndex, mesh.InstanceIndex, hitEntry.Facets[hitTriangle],
            Vector3.Transform(world, hitEntry.WorldToLocal), Vector3.Transform(eye, hitEntry.WorldToLocal), world, normal);
    }

    /// <summary>The chunks whose box, mapped to the card plane by <paramref name="toCard"/>, meets the rectangle
    /// [<paramref name="min"/>, <paramref name="max"/>]: the eight box corners are mapped and their 2D box tested; a chunk with a corner
    /// that does not map (behind the eye) is kept. Model parts only, filtered by <paramref name="accept"/>.</summary>
    public PickerWindow Window(Func<Vector3, Vector2?> toCard, Vector2 min, Vector2 max, Func<int, int, int, bool>? accept, CancellationToken ct = default)
    {
        var parts = new List<(int, int[])>(); var total = 0;
        const int Grid = 64;
        int columns = Grid, rows = Grid;
        var size = max - min;
        var cellBuckets = new List<(int, int)>?[columns * rows];
        var always = new List<(int, int)>();
        Vector2 a = default, b = default;
        bool Meets(Vector3 lo, Vector3 hi, out bool unbounded)
        {
            unbounded = false;
            a = new(float.MaxValue); b = new(float.MinValue);
            for (var c = 0; c < 8; c++)
            {
                if (toCard(new((c & 1) == 0 ? lo.X : hi.X, (c & 2) == 0 ? lo.Y : hi.Y, (c & 4) == 0 ? lo.Z : hi.Z)) is not { } q) { unbounded = true; return true; }
                a = Vector2.Min(a, q); b = Vector2.Max(b, q);
            }
            return !(b.X < min.X || a.X > max.X || b.Y < min.Y || a.Y > max.Y);
        }
        int Cell(float v, float lo, float extent, int n) => extent > 0 ? Math.Clamp((int)((v - lo) / extent * n), 0, n - 1) : 0;
        for (var e = 0; e < entries.Length; e++)
        {
            var entry = entries[e];
            if (!entry.Mesh.IsModelPart || accept is not null && !accept(entry.Mesh.ObjectIndex, entry.Mesh.InstanceIndex, entry.Mesh.VolumeIndex)) continue;
            var chunks = (entry.Facets.Length + ChunkSize - 1) / ChunkSize;
            total += chunks;
            if (!Meets(entry.Minimum, entry.Maximum, out _)) continue;
            var kept = new List<int>();
            var bounds = entry.ChunkBounds;
            for (var k = 0; k < chunks; k++)
            {
                if ((k & 4095) == 0) ct.ThrowIfCancellationRequested();
                if (!Meets(new(bounds[k * 6], bounds[k * 6 + 1], bounds[k * 6 + 2]), new(bounds[k * 6 + 3], bounds[k * 6 + 4], bounds[k * 6 + 5]), out var unbounded)) continue;
                kept.Add(k);
                if (unbounded) { always.Add((e, k)); continue; }
                // the cells its card box covers (a hair wider: float rounding at a cell border must not lose it)
                int x0 = Cell(a.X - 1e-4f, min.X, size.X, columns), x1 = Cell(b.X + 1e-4f, min.X, size.X, columns);
                int y0 = Cell(a.Y - 1e-4f, min.Y, size.Y, rows), y1 = Cell(b.Y + 1e-4f, min.Y, size.Y, rows);
                for (var y = y0; y <= y1; y++)
                    for (var x = x0; x <= x1; x++) (cellBuckets[y * columns + x] ??= []).Add((e, k));
            }
            if (kept.Count > 0) parts.Add((e, kept.ToArray()));
        }
        return new(parts.ToArray(), total, toCard, min, max, columns, rows, cellBuckets.Select(c => c?.ToArray() ?? []).ToArray(), always.ToArray());
    }

    /// <summary>The closest hit among the chunks <paramref name="window"/> kept (a ray that starts in the window and runs along the
    /// projection only reaches those chunks), with the hit triangle, its outward normal and barycentric coordinates.</summary>
    public PickerHit? PickInWindow(PickRay ray, PickerWindow window)
    {
        var origin = ray.Origin; var direction = ray.Direction;
        var inverseDirection = new Vector3(1 / direction.X, 1 / direction.Y, 1 / direction.Z);
        var best = float.PositiveInfinity; var hitEntry = -1; var hitTriangle = -1;
        void Chunk(int e, int k)
        {
            var entry = entries[e];
            var tris = entry.Triangles; var bounds = entry.ChunkBounds; var n = entry.Facets.Length;
            if (!Slab(origin, inverseDirection, new(bounds[k * 6], bounds[k * 6 + 1], bounds[k * 6 + 2]),
                new(bounds[k * 6 + 3], bounds[k * 6 + 4], bounds[k * 6 + 5]), best)) return;
            for (int i = k * ChunkSize, end = Math.Min(n, i + ChunkSize); i < end; i++)
            {
                var t = Intersect(origin, direction, tris.AsSpan(i * 9, 9));
                if (t < best) { best = t; hitEntry = e; hitTriangle = i; }
            }
        }
        // the ray's card point: its cell's chunks (and the unbounded ones); a ray whose point is outside the window (or
        // does not map) tests every kept chunk
        if (window.ToCard(origin + direction) is { } q && q.X >= window.Min.X && q.X <= window.Max.X && q.Y >= window.Min.Y && q.Y <= window.Max.Y)
        {
            var size = window.Max - window.Min;
            int cx = size.X > 0 ? Math.Clamp((int)((q.X - window.Min.X) / size.X * window.Columns), 0, window.Columns - 1) : 0;
            int cy = size.Y > 0 ? Math.Clamp((int)((q.Y - window.Min.Y) / size.Y * window.Rows), 0, window.Rows - 1) : 0;
            foreach (var (e, k) in window.Cells[cy * window.Columns + cx]) Chunk(e, k);
            foreach (var (e, k) in window.Always) Chunk(e, k);
        }
        else
        {
            foreach (var (e, chunks) in window.Parts)
            {
                var entry = entries[e];
                if (!Slab(origin, inverseDirection, entry.Minimum, entry.Maximum, best)) continue;
                foreach (var k in chunks) Chunk(e, k);
            }
        }
        if (hitEntry < 0) return null;
        var hit = entries[hitEntry];
        var tri = hit.Triangles.AsSpan(hitTriangle * 9, 9);
        var e1 = new Vector3(tri[3], tri[4], tri[5]); var e2 = new Vector3(tri[6], tri[7], tri[8]);
        var outward = Vector3.Normalize(Vector3.Cross(e1, e2)) * hit.Orientation;
        var normal = Vector3.Dot(outward, direction) > 0 ? -outward : outward;
        var world = origin + direction * best;
        var rel = world - new Vector3(tri[0], tri[1], tri[2]);
        float d11 = Vector3.Dot(e1, e1), d12 = Vector3.Dot(e1, e2), d22 = Vector3.Dot(e2, e2), r1 = Vector3.Dot(rel, e1), r2 = Vector3.Dot(rel, e2);
        var den = d11 * d22 - d12 * d12;
        float u = den != 0 ? (d22 * r1 - d12 * r2) / den : 0, v = den != 0 ? (d11 * r2 - d12 * r1) / den : 0;
        var eye = ray.Eye ?? world - direction * OrthographicEyeDistance;
        var mesh = hit.Mesh;
        return new(new PaintHit(mesh.ObjectIndex, mesh.VolumeIndex, mesh.InstanceIndex, hit.Facets[hitTriangle],
            Vector3.Transform(world, hit.WorldToLocal), Vector3.Transform(eye, hit.WorldToLocal), world, normal), hitEntry, hitTriangle, outward, u, v);
    }

    /// <summary>The world vertex normal at a hit: at each corner of the hit triangle the area-weighted outward normal of the faces
    /// around it that face <paramref name="facing"/> (n·d &gt; 0), interpolated by the barycentric coordinates. Null when a corner has
    /// no such face. The first call on a mesh builds its vertex-face table (cached with the picker).</summary>
    public Vector3? VertexNormal(PickerHit hit, Vector3 facing)
    {
        var entry = entries[hit.Entry];
        var data = entry.Mesh.Mesh;
        var adjacency = Adjacencies.GetValue(data, d => new(() => BuildAdjacency(d), LazyThreadSafetyMode.ExecutionAndPublication)).Value;
        var face = entry.Facets[hit.Triangle];
        var sum = Vector3.Zero;
        Span<float> w = [1 - hit.U - hit.V, hit.U, hit.V];
        for (var c = 0; c < 3; c++)
        {
            var vertex = adjacency.Weld[adjacency.Indices[face * 3 + c]];
            var n = Vector3.Zero;
            for (var k = adjacency.Start[vertex]; k < adjacency.Start[vertex + 1]; k++)
            {
                var f = Vector3.TransformNormal(adjacency.FaceCross[adjacency.Faces[k]], entry.NormalMap);
                if (Vector3.Dot(f, facing) > 0) n += f;
            }
            if (!(n.LengthSquared() > 0)) return null;
            sum += Vector3.Normalize(n) * w[c];
        }
        return sum.LengthSquared() > 0 ? Vector3.Normalize(sum) : null;
    }

    private static VertexFaces BuildAdjacency(MeshData mesh)
    {
        var source = mesh.Vertices.AsSpan(); var indices = mesh.Indices.AsSpan().ToArray();
        var count = source.Length / 3;
        var weld = new int[count]; var ids = new Dictionary<(float, float, float), int>(count);
        var world = new Vector3[count];
        for (var i = 0; i < count; i++)
        {
            var key = (source[i * 3], source[i * 3 + 1], source[i * 3 + 2]);
            if (!ids.TryGetValue(key, out var id)) ids[key] = id = ids.Count;
            weld[i] = id;
            world[i] = new(source[i * 3], source[i * 3 + 1], source[i * 3 + 2]);   // local: the entry NormalMap takes it to the world
        }
        var faces = indices.Length / 3;
        var cross = new Vector3[faces];
        var degree = new int[ids.Count + 1];
        for (var f = 0; f < faces; f++)
        {
            uint a = indices[f * 3], b = indices[f * 3 + 1], c = indices[f * 3 + 2];
            if (a >= count || b >= count || c >= count) continue;
            cross[f] = Vector3.Cross(world[b] - world[a], world[c] - world[a]);
            degree[weld[a] + 1]++; degree[weld[b] + 1]++; degree[weld[c] + 1]++;
        }
        for (var i = 1; i < degree.Length; i++) degree[i] += degree[i - 1];
        var fill = (int[])degree.Clone();
        var list = new int[degree[^1]];
        for (var f = 0; f < faces; f++)
        {
            uint a = indices[f * 3], b = indices[f * 3 + 1], c = indices[f * 3 + 2];
            if (a >= count || b >= count || c >= count) continue;
            list[fill[weld[a]]++] = f; list[fill[weld[b]]++] = f; list[fill[weld[c]]++] = f;
        }
        return new(weld, degree, list, cross, indices);
    }

    // Möller–Trumbore, both faces; returns +inf on miss or t <= 0.
    internal static float Intersect(Vector3 origin, Vector3 direction, ReadOnlySpan<float> t)
    {
        var e1 = new Vector3(t[3], t[4], t[5]); var e2 = new Vector3(t[6], t[7], t[8]);
        var p = Vector3.Cross(direction, e2);
        var det = Vector3.Dot(e1, p);
        if (det == 0 || !float.IsFinite(det)) return float.PositiveInfinity;
        var inv = 1 / det;
        var s = origin - new Vector3(t[0], t[1], t[2]);
        var u = Vector3.Dot(s, p) * inv;
        if (u < 0 || u > 1) return float.PositiveInfinity;
        var q = Vector3.Cross(s, e1);
        var v = Vector3.Dot(direction, q) * inv;
        if (v < 0 || u + v > 1) return float.PositiveInfinity;
        var distance = Vector3.Dot(e2, q) * inv;
        return distance > 0 ? distance : float.PositiveInfinity;
    }

    /// <summary>Whether <paramref name="point"/> lies inside a model part <paramref name="accept"/> admits (crossings of the ray straight
    /// up).</summary>
    public bool Contains(Vector3 point, Func<int, int, int, bool>? accept)
    {
        var inverseDirection = new Vector3(float.PositiveInfinity, float.PositiveInfinity, 1);
        foreach (var entry in entries)
        {
            if (!entry.Mesh.IsModelPart || accept is not null && !accept(entry.Mesh.ObjectIndex, entry.Mesh.InstanceIndex, entry.Mesh.VolumeIndex)) continue;
            if (!Slab(point, inverseDirection, entry.Minimum, entry.Maximum, float.PositiveInfinity)) continue;
            var inside = false; var bounds = entry.ChunkBounds; var n = entry.Facets.Length;
            for (var k = 0; k * ChunkSize < n; k++)
            {
                if (!Slab(point, inverseDirection, new(bounds[k * 6], bounds[k * 6 + 1], bounds[k * 6 + 2]),
                    new(bounds[k * 6 + 3], bounds[k * 6 + 4], bounds[k * 6 + 5]), float.PositiveInfinity)) continue;
                for (int i = k * ChunkSize, end = Math.Min(n, i + ChunkSize); i < end; i++)
                    if (float.IsFinite(Intersect(point, Vector3.UnitZ, entry.Triangles.AsSpan(i * 9, 9)))) inside = !inside;
            }
            if (inside) return true;
        }
        return false;
    }

    private static bool Slab(Vector3 origin, Vector3 inverseDirection, Vector3 minimum, Vector3 maximum, float limit)
    {
        var a = (minimum - origin) * inverseDirection; var b = (maximum - origin) * inverseDirection;
        var lo = Vector3.Min(a, b); var hi = Vector3.Max(a, b);
        // NaN (0 * inf on a slab face) fails every comparison, so the box is conservatively kept.
        var enter = MathF.Max(MathF.Max(lo.X, lo.Y), lo.Z); var exit = MathF.Min(MathF.Min(hi.X, hi.Y), hi.Z);
        return !(enter > exit) && !(exit < 0) && !(enter > limit);
    }
}
