using System.Numerics;
using Vela.Contracts;
namespace Vela.Application.FilamentSync;

/// <summary>A plate rendered for the sync previews: per pixel the 0-based filament slot (-1 = background) and the
/// lighting factor, at <see cref="Supersample"/> times the output size. Recolouring it is cheap, so the
/// 原模型 / 匹配后模型 pair and every mapping change reuse one render.</summary>
public sealed class FilamentSlotRaster
{
    internal FilamentSlotRaster(int size, int supersample, short[] slots, float[] shades, float[] heights)
    { Size = size; Supersample = supersample; Slots = slots; Shades = shades; Heights = heights; }
    public int Size { get; }
    public int Supersample { get; }
    internal short[] Slots { get; }
    internal float[] Shades { get; }
    /// <summary>Height above the bed of what a pixel shows, in mm.</summary>
    internal float[] Heights { get; }
    public IReadOnlySet<int> VisibleSlots => Slots.Where(s => s >= 0).Select(s => (int)s).ToHashSet();
}

/// <summary>Software renderer of the sync dialog's model previews. Lix colours the plate thumbnail per pixel from a second, unlit
/// thumbnail whose alpha encodes the filament; the C# viewport has no offscreen GL, so this rasterises the scene meshes (and their
/// paint overlays) into a slot-id + lighting buffer and colours that with the project or the mapped colours. Orthographic, z-buffered,
/// flat shaded, 2x supersampled.</summary>
public static class FilamentSyncPreview
{
    private static readonly Vector3 ViewFrom = Vector3.Normalize(new(0.55f, -1.0f, 0.85f));
    private static readonly Vector3 Light = Vector3.Normalize(new(0.3f, -0.6f, 1.0f));

    /// <summary>Renders <paramref name="meshes"/> (and <paramref name="overlays"/>: painted facets by state = 1-based
    /// slot) into a <paramref name="size"/> x <paramref name="size"/> slot raster; the model fills the square with a margin.</summary>
    public static FilamentSlotRaster Rasterize(IReadOnlyList<RenderMesh> meshes, IReadOnlyList<PaintOverlay>? overlays, int size, int supersample = 2)
    {
        if (size <= 0 || supersample <= 0) throw new ArgumentOutOfRangeException(nameof(size));
        var n = checked(size * supersample);
        var slots = new short[n * n]; Array.Fill(slots, (short)-1);
        var shades = new float[n * n];
        var heights = new float[n * n];
        var depth = new float[n * n]; Array.Fill(depth, float.PositiveInfinity);
        var forward = -ViewFrom;
        var right = Vector3.Normalize(Vector3.Cross(forward, Vector3.UnitZ));
        var up = Vector3.Cross(right, forward);
        float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
        foreach (var mesh in meshes)
        {
            var v = mesh.Mesh.Vertices.AsSpan();
            for (var i = 0; i + 2 < v.Length; i += 3)
            {
                var w = World(mesh.Transform, v[i], v[i + 1], v[i + 2]);
                float x = Vector3.Dot(w, right), y = Vector3.Dot(w, up), z = Vector3.Dot(w, forward);
                minX = Math.Min(minX, x); maxX = Math.Max(maxX, x); minY = Math.Min(minY, y); maxY = Math.Max(maxY, y); minZ = Math.Min(minZ, z); maxZ = Math.Max(maxZ, z);
            }
        }
        if (minX > maxX) return new(size, supersample, slots, shades, heights);
        var extent = Math.Max(maxX - minX, maxY - minY);
        if (extent <= 0) extent = 1;
        var scale = n * 0.84f / extent;
        float cx = (minX + maxX) / 2, cy = (minY + maxY) / 2;
        var bias = Math.Max(1e-4f, (maxZ - minZ) * 2e-4f);
        Vector3 Screen(Vector3 w) => new(n / 2f + (Vector3.Dot(w, right) - cx) * scale, n / 2f - (Vector3.Dot(w, up) - cy) * scale, Vector3.Dot(w, forward));

        void Triangle(Vector3 a, Vector3 b, Vector3 c, int slot, float zBias)
        {
            var normal = Vector3.Cross(b - a, c - a);
            if (normal.LengthSquared() < 1e-20f) return;
            normal = Vector3.Normalize(normal);
            if (Vector3.Dot(normal, ViewFrom) < 0) normal = -normal;
            var shade = 0.42f + 0.58f * Math.Max(0, Vector3.Dot(normal, Light));
            Vector3 p0 = Screen(a), p1 = Screen(b), p2 = Screen(c);
            var area = Edge(p0, p1, p2.X, p2.Y);
            if (Math.Abs(area) < 1e-12f) return;
            int x0 = Math.Max(0, (int)MathF.Floor(Math.Min(p0.X, Math.Min(p1.X, p2.X)))), x1 = Math.Min(n - 1, (int)MathF.Ceiling(Math.Max(p0.X, Math.Max(p1.X, p2.X))));
            int y0 = Math.Max(0, (int)MathF.Floor(Math.Min(p0.Y, Math.Min(p1.Y, p2.Y)))), y1 = Math.Min(n - 1, (int)MathF.Ceiling(Math.Max(p0.Y, Math.Max(p1.Y, p2.Y))));
            for (var y = y0; y <= y1; y++)
                for (var x = x0; x <= x1; x++)
                {
                    float px = x + 0.5f, py = y + 0.5f;
                    float w0 = Edge(p1, p2, px, py) / area, w1 = Edge(p2, p0, px, py) / area, w2 = 1 - w0 - w1;
                    if (w0 < 0 || w1 < 0 || w2 < 0) continue;
                    var z = w0 * p0.Z + w1 * p1.Z + w2 * p2.Z - zBias;
                    var k = y * n + x;
                    if (z >= depth[k]) continue;
                    depth[k] = z; slots[k] = (short)slot; shades[k] = shade; heights[k] = w0 * a.Z + w1 * b.Z + w2 * c.Z;
                }
        }

        foreach (var mesh in meshes)
        {
            var v = mesh.Mesh.Vertices.AsSpan(); var idx = mesh.Mesh.Indices.AsSpan();
            for (var t = 0; t + 2 < idx.Length; t += 3)
            {
                uint i0 = idx[t], i1 = idx[t + 1], i2 = idx[t + 2];
                if (Math.Max(i0, Math.Max(i1, i2)) * 3 + 2 >= v.Length) continue;
                Triangle(World(mesh.Transform, v[(int)i0 * 3], v[(int)i0 * 3 + 1], v[(int)i0 * 3 + 2]), World(mesh.Transform, v[(int)i1 * 3], v[(int)i1 * 3 + 1], v[(int)i1 * 3 + 2]),
                    World(mesh.Transform, v[(int)i2 * 3], v[(int)i2 * 3 + 1], v[(int)i2 * 3 + 2]), mesh.MaterialSlot, 0);
            }
        }
        // Painted facets lie on the part's triangles: drawn after them, a little in front.
        foreach (var overlay in overlays ?? [])
            foreach (var mesh in meshes.Where(m => m.ObjectIndex == overlay.ObjectIndex && m.VolumeIndex == overlay.VolumeIndex))
                foreach (var group in overlay.Groups)
                {
                    if (group.State <= 0) continue;
                    var v = group.Vertices; var idx = group.Indices;
                    for (var t = 0; t + 2 < idx.Length; t += 3)
                    {
                        uint i0 = idx[t], i1 = idx[t + 1], i2 = idx[t + 2];
                        if (Math.Max(i0, Math.Max(i1, i2)) * 3 + 2 >= v.Length) continue;
                        Triangle(World(mesh.Transform, v[i0 * 3], v[i0 * 3 + 1], v[i0 * 3 + 2]), World(mesh.Transform, v[i1 * 3], v[i1 * 3 + 1], v[i1 * 3 + 2]),
                            World(mesh.Transform, v[i2 * 3], v[i2 * 3 + 1], v[i2 * 3 + 2]), group.State - 1, bias);
                    }
                }
        return new(size, supersample, slots, shades, heights);
    }

    /// <summary>The raster in <paramref name="slotColours"/> (index = 0-based slot, "#RRGGBB"): straight-alpha BGRA, transparent
    /// background. A slot without a colour keeps <paramref name="fallback"/>'s colour for it. <paramref name="bands"/> (a print that
    /// changes heads on the way): below each height in mm, from the bottom up, the colours it is printed with there.</summary>
    public static byte[] Colourize(FilamentSlotRaster raster, IReadOnlyList<string> slotColours, IReadOnlyList<string>? fallback = null,
        IReadOnlyList<(double Below, IReadOnlyList<string> Colours)>? bands = null)
    {
        var size = raster.Size; var s = raster.Supersample; var n = size * s;
        var palette = Palette(slotColours, fallback);
        var below = (bands ?? []).Select(b => (b.Below, Colours: Palette(b.Colours, fallback))).ToArray();
        var output = new byte[size * size * 4];
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
            {
                Vector3 sum = default; var covered = 0;
                for (var sy = 0; sy < s; sy++)
                    for (var sx = 0; sx < s; sx++)
                    {
                        var k = (y * s + sy) * n + x * s + sx;
                        var slot = raster.Slots[k];
                        if (slot < 0) continue;
                        var colours = palette;
                        foreach (var band in below) if (raster.Heights[k] < band.Below) { colours = band.Colours; break; }
                        var c = colours[Math.Min(slot, colours.Length - 1)];
                        var shade = raster.Shades[k];
                        var lit = c * shade + (new Vector3(255) - c) * MathF.Pow(Math.Max(0, shade - 0.8f) / 0.2f, 2) * 0.18f;
                        sum += lit; covered++;
                    }
                var o = (y * size + x) * 4;
                if (covered == 0) continue;
                var avg = sum / covered;
                output[o] = (byte)Math.Clamp(avg.Z, 0, 255); output[o + 1] = (byte)Math.Clamp(avg.Y, 0, 255); output[o + 2] = (byte)Math.Clamp(avg.X, 0, 255);
                output[o + 3] = (byte)(255 * covered / (s * s));
            }
        return output;
    }

    private static Vector3[] Palette(IReadOnlyList<string> slotColours, IReadOnlyList<string>? fallback)
    {
        var palette = new Vector3[Math.Max(slotColours.Count, fallback?.Count ?? 0) + 1];
        for (var i = 0; i < palette.Length - 1; i++)
        {
            var hex = i < slotColours.Count && FilamentSlots.IsColour(slotColours[i]) ? slotColours[i] : fallback is not null && i < fallback.Count ? fallback[i] : FilamentSyncAlgorithm.DefaultColour;
            var (r, g, b) = FilamentSyncAlgorithm.MainColour(hex);
            palette[i] = new(r, g, b);
        }
        palette[^1] = new(0x26, 0xA6, 0x9A);
        return palette;
    }

    // Row-major 3x4 part transform (MeshPicker.Transform).
    private static Vector3 World(FrozenBuffer<float> m, float x, float y, float z) =>
        new(m[0] * x + m[1] * y + m[2] * z + m[3], m[4] * x + m[5] * y + m[6] * z + m[7], m[8] * x + m[9] * y + m[10] * z + m[11]);

    private static float Edge(Vector3 a, Vector3 b, float px, float py) => (b.X - a.X) * (py - a.Y) - (b.Y - a.Y) * (px - a.X);
}
