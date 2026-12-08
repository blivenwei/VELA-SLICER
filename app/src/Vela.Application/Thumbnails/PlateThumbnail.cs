using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using Vela.Contracts;
namespace Vela.Application.Thumbnails;

/// <summary>The plate picture a project 3MF carries (Metadata/plate_N.png, 512 x 512): printable parts seen isometrically from
/// the front right, flat shaded in their filament colours, transparent background, the model filling 90 % of the square. Drawn
/// from the Document's meshes because SliceCore has no renderer. No GL: headless, same bytes for the same scene.</summary>
public static class PlateThumbnail
{
    public const int Size = 512;
    private static readonly Vector3 DefaultEye = new(1f, -1f, 0.8f);   // towards the viewer (front right)
    /// <summary>OrcaSlicer 2.5's thumbnail view (camera front left, 45° up), used by the preview plate toolbar.</summary>
    public static readonly Vector3 OrcaIsoEye = new(-0.5f, -0.5f, 0.70710678f);
    // OrcaSlicer 2.5 thumbnail shader: two directional lights in camera space.
    private static readonly Vector3 OrcaLightTop = new(-0.4574957f, 0.4574957f, 0.7624929f);
    private static readonly Vector3 OrcaLightFront = new(0.6985074f, 0.1397015f, 0.6985074f);

    /// <summary>PNG bytes of <paramref name="meshes"/> (printable parts, colour = <see cref="RenderMesh.Color"/> ARGB). An empty
    /// list gives a fully transparent picture. <paramref name="eye"/>: towards the viewer; <paramref name="fill"/>: share of the
    /// square the model's larger side takes. <paramref name="ct"/> is checked between meshes and every 4096 triangles.
    /// <paramref name="orcaLighting"/>: Orca's thumbnail shader terms per face (ambient 0.3, top and front diffuse, emission 0.1,
    /// top specular; near-black lifted to grey 0.2) instead of the flat shade.</summary>
    public static byte[] RenderPng(IReadOnlyList<RenderMesh> meshes, int size = Size, Vector3? eye = null, float fill = 0.9f, CancellationToken ct = default,
        bool orcaLighting = false)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 1);
        if (!(fill > 0 && fill <= 1)) throw new ArgumentOutOfRangeException(nameof(fill));
        var toViewer = Vector3.Normalize(eye ?? DefaultEye);
        var right = Vector3.Normalize(Vector3.Cross(-toViewer, Vector3.UnitZ));
        var up = Vector3.Normalize(Vector3.Cross(right, -toViewer));
        var lightDir = Vector3.Normalize(toViewer + up * 0.6f);
        var rgba = new byte[size * size * 4];
        var depth = new float[size * size]; Array.Fill(depth, float.NegativeInfinity);
        float minX = float.MaxValue, maxX = float.MinValue, minY = float.MaxValue, maxY = float.MinValue;
        foreach (var mesh in meshes)
        {
            ct.ThrowIfCancellationRequested();
            var v = mesh.Mesh.Vertices;
            for (var i = 0; i + 2 < v.Length; i += 3)
            {
                var p = View(World(mesh.Transform, v[i], v[i + 1], v[i + 2]));
                minX = Math.Min(minX, p.X); maxX = Math.Max(maxX, p.X); minY = Math.Min(minY, p.Y); maxY = Math.Max(maxY, p.Y);
            }
        }
        if (maxX > minX && maxY > minY)
        {
            var scale = fill * size / Math.Max(maxX - minX, maxY - minY);
            float ox = (size - (maxX - minX) * scale) / 2 - minX * scale, oy = (size - (maxY - minY) * scale) / 2 - minY * scale;
            var light = new Vector3(Vector3.Dot(lightDir, right), Vector3.Dot(lightDir, up), Vector3.Dot(lightDir, toViewer));
            foreach (var mesh in meshes)
            {
                ct.ThrowIfCancellationRequested();
                var v = mesh.Mesh.Vertices; var f = mesh.Mesh.Indices;
                for (var t = 0; t + 2 < f.Length; t += 3)
                {
                    if (t > 0 && t % 12288 == 0) ct.ThrowIfCancellationRequested();
                    Vector3 a = Vertex(f[t]), b = Vertex(f[t + 1]), c = Vertex(f[t + 2]);
                    var normal = Vector3.Cross(b - a, c - a);
                    if (normal.LengthSquared() == 0) continue;
                    float shade, specular = 0;
                    if (orcaLighting)
                    {
                        var n = Vector3.Normalize(normal);
                        if (n.Z < 0) n = -n;
                        shade = 0.3f + 0.1f + Math.Max(Vector3.Dot(n, OrcaLightTop), 0) * 0.48f + Math.Max(Vector3.Dot(n, OrcaLightFront), 0) * 0.18f;
                        specular = 0.075f * MathF.Pow(Math.Max(Vector3.Dot(Vector3.UnitZ, Vector3.Reflect(-OrcaLightTop, n)), 0), 20f);
                    }
                    else shade = 0.35f + 0.65f * Math.Abs(Vector3.Dot(Vector3.Normalize(normal), light));
                    Fill(Screen(a), Screen(b), Screen(c), orcaLighting ? LiftBlack(mesh.Color) : mesh.Color, shade, specular * 255f);
                }
                Vector3 Vertex(uint index)
                {
                    var at = checked((int)index * 3);
                    if (at + 2 >= v.Length) throw new InvalidDataException("Mesh index out of range.");
                    return View(World(mesh.Transform, v[at], v[at + 1], v[at + 2]));
                }
            }
            Vector3 Screen(Vector3 p) => new(p.X * scale + ox, p.Y * scale + oy, p.Z);
        }
        return EncodePng(rgba, size);

        Vector3 View(Vector3 w) => new(Vector3.Dot(w, right), Vector3.Dot(w, up), Vector3.Dot(w, toViewer));

        void Fill(Vector3 a, Vector3 b, Vector3 c, uint argb, float shade, float add)
        {
            var area = (b.X - a.X) * (c.Y - a.Y) - (c.X - a.X) * (b.Y - a.Y);
            if (Math.Abs(area) < 1e-12f) return;
            int x0 = Math.Max(0, (int)MathF.Floor(Math.Min(a.X, Math.Min(b.X, c.X)))), x1 = Math.Min(size - 1, (int)MathF.Ceiling(Math.Max(a.X, Math.Max(b.X, c.X))));
            int y0 = Math.Max(0, (int)MathF.Floor(Math.Min(a.Y, Math.Min(b.Y, c.Y)))), y1 = Math.Min(size - 1, (int)MathF.Ceiling(Math.Max(a.Y, Math.Max(b.Y, c.Y))));
            byte r = Shade(argb >> 16), g = Shade(argb >> 8), bl = Shade(argb);
            for (var y = y0; y <= y1; y++)
            for (var x = x0; x <= x1; x++)
            {
                float px = x + 0.5f, py = y + 0.5f;
                var w0 = ((b.X - px) * (c.Y - py) - (c.X - px) * (b.Y - py)) / area;
                var w1 = ((c.X - px) * (a.Y - py) - (a.X - px) * (c.Y - py)) / area;
                var w2 = 1 - w0 - w1;
                if (w0 < 0 || w1 < 0 || w2 < 0) continue;
                var z = w0 * a.Z + w1 * b.Z + w2 * c.Z;
                var at = (size - 1 - y) * size + x;
                if (z <= depth[at]) continue;
                depth[at] = z;
                rgba[at * 4] = r; rgba[at * 4 + 1] = g; rgba[at * 4 + 2] = bl; rgba[at * 4 + 3] = 255;
            }
            byte Shade(uint channel) => (byte)Math.Min(255f, (channel & 255) * shade + add);
        }
    }

    /// <summary>Samples per pixel edge of <see cref="RenderGcodePng"/>: the original uses a multisampled framebuffer whose resolve
    /// averages the samples with the cleared background (0, 0, 0, 0); 4 x 4 samples do the same here.</summary>
    internal const int GcodeSupersample = 4;

    /// <summary>The G-code picture as Orca draws it for the "; thumbnail begin" blocks: orthographic "iso" view (front left, 45° up),
    /// zoom to the parts' bounding box (bottom at the bed, grown 1 % per side) with margin 1.025, the thumbnail shader's lighting
    /// (fragments below the bed discarded), black lifted to grey 0.2, transparent background, multisampled edges. Each part takes its
    /// filament colour (<see cref="RenderMesh.Color"/>); painted facets show their filament colours: <paramref name="overlays"/> are
    /// the parts' colour-paint overlays (part-local, state &gt;= 1, state k = filament k) and <paramref name="stateColor"/> gives
    /// the ARGB colour of a state.</summary>
    public static byte[] RenderGcodePng(IReadOnlyList<RenderMesh> meshes, IReadOnlyList<PaintOverlay>? overlays, Func<int, uint> stateColor, int size,
        CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 1);
        const int ss = GcodeSupersample;
        var n = checked(size * ss);
        var toViewer = Vector3.Normalize(OrcaIsoEye);
        var right = Vector3.Normalize(Vector3.Cross(-toViewer, Vector3.UnitZ));
        var up = Vector3.Normalize(Vector3.Cross(right, -toViewer));
        Vector3 boxMin = new(float.MaxValue), boxMax = new(float.MinValue);
        foreach (var mesh in meshes)
        {
            var v = mesh.Mesh.Vertices;
            if (v.Length < 3) continue;
            Vector3 lo = new(float.MaxValue), hi = new(float.MinValue);
            for (var i = 0; i + 2 < v.Length; i += 3) { var p = new Vector3(v[i], v[i + 1], v[i + 2]); lo = Vector3.Min(lo, p); hi = Vector3.Max(hi, p); }
            for (var corner = 0; corner < 8; corner++)
            {
                var w = World(mesh.Transform, (corner & 1) == 0 ? lo.X : hi.X, (corner & 2) == 0 ? lo.Y : hi.Y, (corner & 4) == 0 ? lo.Z : hi.Z);
                boxMin = Vector3.Min(boxMin, w); boxMax = Vector3.Max(boxMax, w);
            }
        }
        var samples = new byte[n * n * 4];
        if (boxMin.X <= boxMax.X)
        {
            boxMin.Z = -1e-4f;
            var grow = (boxMax - boxMin) * 0.01f;
            boxMin -= grow; boxMax += grow;
            var centre = (boxMin + boxMax) * 0.5f;
            // Camera::calc_zoom_to_bounding_box_factor: the box corners on the view plane, times the margin factor.
            float minX = float.MaxValue, maxX = float.MinValue, minY = float.MaxValue, maxY = float.MinValue;
            for (var corner = 0; corner < 8; corner++)
            {
                var c = new Vector3((corner & 1) == 0 ? boxMin.X : boxMax.X, (corner & 2) == 0 ? boxMin.Y : boxMax.Y, (corner & 4) == 0 ? boxMin.Z : boxMax.Z) - centre;
                float x = Vector3.Dot(c, right), y = Vector3.Dot(c, up);
                minX = Math.Min(minX, x); maxX = Math.Max(maxX, x); minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
            }
            float dx = (maxX - minX) * 1.025f, dy = (maxY - minY) * 1.025f;
            if (dx > 0 && dy > 0)
            {
                var zoom = Math.Min(n / dx, n / dy);
                var depth = new float[n * n]; Array.Fill(depth, float.NegativeInfinity);
                var bias = Math.Max(1e-4f, Vector3.Distance(boxMin, boxMax) * 2e-4f);
                Vector3 Screen(Vector3 w) { var c = w - centre; return new(n / 2f + Vector3.Dot(c, right) * zoom, n / 2f + Vector3.Dot(c, up) * zoom, Vector3.Dot(c, toViewer)); }
                foreach (var mesh in meshes)
                {
                    ct.ThrowIfCancellationRequested();
                    var v = mesh.Mesh.Vertices; var f = mesh.Mesh.Indices;
                    var colour = LiftBlack(mesh.Color);
                    for (var t = 0; t + 2 < f.Length; t += 3)
                    {
                        if (t > 0 && t % 12288 == 0) ct.ThrowIfCancellationRequested();
                        Triangle(Vertex(v, mesh.Transform, f[t]), Vertex(v, mesh.Transform, f[t + 1]), Vertex(v, mesh.Transform, f[t + 2]), colour, 0);
                    }
                }
                foreach (var overlay in overlays ?? [])
                    foreach (var mesh in meshes.Where(m => m.ObjectIndex == overlay.ObjectIndex && m.VolumeIndex == overlay.VolumeIndex))
                        foreach (var group in overlay.Groups)
                        {
                            if (group.State <= 0) continue;
                            ct.ThrowIfCancellationRequested();
                            var colour = LiftBlack(stateColor(group.State));
                            var v = group.Vertices; var f = group.Indices;
                            for (var t = 0; t + 2 < f.Length; t += 3)
                            {
                                if (t > 0 && t % 12288 == 0) ct.ThrowIfCancellationRequested();
                                if (Math.Max(f[t], Math.Max(f[t + 1], f[t + 2])) * 3L + 2 >= v.Length) continue;
                                Triangle(World(mesh.Transform, v[f[t] * 3], v[f[t] * 3 + 1], v[f[t] * 3 + 2]), World(mesh.Transform, v[f[t + 1] * 3], v[f[t + 1] * 3 + 1], v[f[t + 1] * 3 + 2]),
                                    World(mesh.Transform, v[f[t + 2] * 3], v[f[t + 2] * 3 + 1], v[f[t + 2] * 3 + 2]), colour, bias);
                            }
                        }

                void Triangle(Vector3 wa, Vector3 wb, Vector3 wc, uint argb, float zBias)
                {
                    Vector3 a = Screen(wa), b = Screen(wb), c = Screen(wc);
                    var world = Vector3.Cross(wb - wa, wc - wa);
                    if (world.LengthSquared() == 0) return;
                    var nrm = Vector3.Normalize(new Vector3(Vector3.Dot(world, right), Vector3.Dot(world, up), Vector3.Dot(world, toViewer)));
                    if (nrm.Z < 0) nrm = -nrm;
                    var shade = 0.3f + 0.1f + Math.Max(Vector3.Dot(nrm, OrcaLightTop), 0) * 0.48f + Math.Max(Vector3.Dot(nrm, OrcaLightFront), 0) * 0.18f;
                    var add = 255f * 0.075f * MathF.Pow(Math.Max(Vector3.Dot(Vector3.UnitZ, Vector3.Reflect(-OrcaLightTop, nrm)), 0), 20f);
                    byte r = Lit(argb >> 16), g = Lit(argb >> 8), bl = Lit(argb);
                    var area = (b.X - a.X) * (c.Y - a.Y) - (c.X - a.X) * (b.Y - a.Y);
                    if (Math.Abs(area) < 1e-12f) return;
                    int x0 = Math.Max(0, (int)MathF.Floor(Math.Min(a.X, Math.Min(b.X, c.X)))), x1 = Math.Min(n - 1, (int)MathF.Ceiling(Math.Max(a.X, Math.Max(b.X, c.X))));
                    int y0 = Math.Max(0, (int)MathF.Floor(Math.Min(a.Y, Math.Min(b.Y, c.Y)))), y1 = Math.Min(n - 1, (int)MathF.Ceiling(Math.Max(a.Y, Math.Max(b.Y, c.Y))));
                    for (var y = y0; y <= y1; y++)
                    for (var x = x0; x <= x1; x++)
                    {
                        float px = x + 0.5f, py = y + 0.5f;
                        var w0 = ((b.X - px) * (c.Y - py) - (c.X - px) * (b.Y - py)) / area;
                        var w1 = ((c.X - px) * (a.Y - py) - (a.X - px) * (c.Y - py)) / area;
                        var w2 = 1 - w0 - w1;
                        if (w0 < 0 || w1 < 0 || w2 < 0) continue;
                        if (w0 * wa.Z + w1 * wb.Z + w2 * wc.Z < 0) continue;   // thumbnail.fs: world_pos.z < 0 discarded
                        var z = w0 * a.Z + w1 * b.Z + w2 * c.Z + zBias;
                        var at = (n - 1 - y) * n + x;
                        if (z <= depth[at]) continue;
                        depth[at] = z;
                        samples[at * 4] = r; samples[at * 4 + 1] = g; samples[at * 4 + 2] = bl; samples[at * 4 + 3] = 255;
                    }
                    byte Lit(uint channel) => (byte)Math.Min(255f, (channel & 255) * shade + add);
                }
            }
        }
        var rgba = new byte[size * size * 4];
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
        {
            int r = 0, g = 0, b = 0, a = 0;
            for (var sy = 0; sy < ss; sy++)
            for (var sx = 0; sx < ss; sx++)
            {
                var at = ((y * ss + sy) * n + x * ss + sx) * 4;
                r += samples[at]; g += samples[at + 1]; b += samples[at + 2]; a += samples[at + 3];
            }
            var o = (y * size + x) * 4;
            const int count = ss * ss;
            rgba[o] = (byte)((r + count / 2) / count); rgba[o + 1] = (byte)((g + count / 2) / count);
            rgba[o + 2] = (byte)((b + count / 2) / count); rgba[o + 3] = (byte)((a + count / 2) / count);
        }
        return EncodePng(rgba, size);

        static Vector3 Vertex(FrozenBuffer<float> v, FrozenBuffer<float> transform, uint index)
        {
            var at = checked((int)index * 3);
            if (at + 2 >= v.Length) throw new InvalidDataException("Mesh index out of range.");
            return World(transform, v[at], v[at + 1], v[at + 2]);
        }
    }

    /// <summary>An opaque colour with every channel below 0.2 is drawn grey 0.2 so its shading shows (as Orca adjust_color_for_rendering).</summary>
    private static uint LiftBlack(uint argb)
    {
        const uint threshold = 51;
        return (argb >> 16 & 255) < threshold && (argb >> 8 & 255) < threshold && (argb & 255) < threshold
            ? (argb & 0xFF000000u) | threshold << 16 | threshold << 8 | threshold : argb;
    }

    private static Vector3 World(FrozenBuffer<float> m, float x, float y, float z) =>
        new(m[0] * x + m[1] * y + m[2] * z + m[3], m[4] * x + m[5] * y + m[6] * z + m[7], m[8] * x + m[9] * y + m[10] * z + m[11]);

    internal static byte[] EncodePng(byte[] rgba, int size)
    {
        using var raw = new MemoryStream();
        using (var zlib = new ZLibStream(raw, CompressionLevel.Optimal, leaveOpen: true))
            for (var y = 0; y < size; y++) { zlib.WriteByte(0); zlib.Write(rgba, y * size * 4, size * 4); }
        using var png = new MemoryStream();
        png.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, size); BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), size);
        header[8] = 8; header[9] = 6;
        Chunk(png, "IHDR", header);
        Chunk(png, "IDAT", raw.ToArray());
        Chunk(png, "IEND", []);
        return png.ToArray();
    }

    private static void Chunk(Stream png, string type, byte[] data)
    {
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(word, data.Length); png.Write(word);
        var typed = new byte[4 + data.Length];
        for (var i = 0; i < 4; i++) typed[i] = (byte)type[i];
        data.CopyTo(typed, 4);
        png.Write(typed);
        BinaryPrimitives.WriteUInt32BigEndian(word, Crc32(typed)); png.Write(word);
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n =>
    {
        var c = (uint)n;
        for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    private static uint Crc32(byte[] bytes)
    {
        var c = 0xFFFFFFFFu;
        foreach (var b in bytes) c = CrcTable[(c ^ b) & 255] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }
}
