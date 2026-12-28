using System.Numerics;

namespace Vela.Rendering.WebGpu;

/// <summary>The procedural studio the surface styles reflect (image-based lighting), in eye space like the key and fill lights
/// so reflections agree from every camera angle. Generated once on the CPU: a specular cube map with mips prefiltered for rising
/// roughness (GGX, importance sampled) and a small diffuse irradiance cube normalised to a mean of 1 over the directions facing
/// the camera. Deterministic. Cube faces in WebGPU order (+X, -X, +Y, -Y, +Z, -Z), rows top first, RGBA floats.</summary>
public static class PreviewEnvironment
{
    public const int SpecularSize = 128, SpecularLevels = 5, DiffuseSize = 16;
    private static readonly (Vector3 Centre, Vector3 Across, Vector3 Along, float Width, float Height, float Soft, float Light)[] boxes =
    [
        Box(new(-0.4574957f, 0.4574957f, 0.7624929f), 0.42f, 0.26f, 0.05f, 7f),   // key (Shaders LTOP)
        Box(new(0.6985074f, 0.1397015f, 0.6985074f), 0.6f, 0.42f, 0.12f, 1.8f),   // fill (Shaders LFRONT)
        // kickers behind, broad and soft: a glow toward the outline (narrow strips drew a white line down every round part, owner 12-28)
        Box(new(0.68f, 0.3f, -0.67f), 0.24f, 0.6f, 0.22f, 1.5f),
        Box(new(-0.74f, 0.22f, -0.63f), 0.2f, 0.5f, 0.2f, 0.8f),
    ];
    private static (Vector3, Vector3, Vector3, float, float, float, float) Box(Vector3 centre, float width, float height, float soft, float light)
    {
        var c = Vector3.Normalize(centre);
        var across = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, c));
        return (c, across, Vector3.Cross(c, across), width, height, soft, light);
    }
    private static readonly Lazy<(float[][] Specular, float[] Diffuse)> cached = new(Generate);

    /// <summary>The specular levels (level 0 sharp, last roughness 1) and the diffuse cube, generated on first use.</summary>
    public static (float[][] Specular, float[] Diffuse) Maps => cached.Value;

    /// <summary>Generates the maps (a few hundred ms of CPU; <see cref="Maps"/> keeps one copy per process).</summary>
    public static (float[][] Specular, float[] Diffuse) Generate() => (Specular(), Diffuse());

    /// <summary>Radiance of the studio in eye-space direction <paramref name="d"/> (unit), linear, above 1 in the soft boxes.</summary>
    public static Vector3 Radiance(Vector3 d)
    {
        var up = Math.Clamp(d.Y, -1f, 1f);
        var light = Lerp(0.2f, 0.5f, Smooth(-0.25f, 0.1f, up)) + 0.25f * Smooth(0.2f, 0.9f, up);
        var room = new Vector3(light, light, light * 1.03f);
        foreach (var (centre, across, along, width, height, soft, brightness) in boxes)
        {
            var cosine = Vector3.Dot(d, centre);
            if (cosine <= 0) continue;
            var x = MathF.Abs(MathF.Atan2(Vector3.Dot(d, across), cosine));
            var y = MathF.Abs(MathF.Atan2(Vector3.Dot(d, along), cosine));
            if (x >= width + soft || y >= height + soft) continue;
            room += new Vector3(brightness * Smooth(width + soft, width - soft, x) * Smooth(height + soft, height - soft, y));
        }
        return room;
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;

    private static float Smooth(float edge0, float edge1, float x)
    {
        var t = Math.Clamp((x - edge0) / (edge1 - edge0), 0f, 1f);
        return t * t * (3 - 2 * t);
    }

    /// <summary>Eye-space direction of texel (x, y) of a cube face (WebGPU / D3D cube convention).</summary>
    public static Vector3 Direction(int face, int x, int y, int size) => Direction(face, x + 0.5f, y + 0.5f, size);

    private static Vector3 Direction(int face, float px, float py, int size)
    {
        float u = 2 * px / size - 1, v = 2 * py / size - 1;
        var d = face switch
        {
            0 => new Vector3(1, -v, -u), 1 => new Vector3(-1, -v, u), 2 => new Vector3(u, 1, v),
            3 => new Vector3(u, -1, -v), 4 => new Vector3(u, -v, 1), _ => new Vector3(-u, -v, -1),
        };
        return Vector3.Normalize(d);
    }

    private static Vector2 Hammersley(int i, int n) => new((i + 0.5f) / n, (float)(BitReverse((uint)i) * 2.3283064365386963e-10));
    private static uint BitReverse(uint b)
    {
        b = (b << 16) | (b >> 16);
        b = ((b & 0x55555555u) << 1) | ((b & 0xAAAAAAAAu) >> 1);
        b = ((b & 0x33333333u) << 2) | ((b & 0xCCCCCCCCu) >> 2);
        b = ((b & 0x0F0F0F0Fu) << 4) | ((b & 0xF0F0F0F0u) >> 4);
        return ((b & 0x00FF00FFu) << 8) | ((b & 0xFF00FF00u) >> 8);
    }

    private static (Vector3 T, Vector3 B) Frame(Vector3 n)
    {
        var t = Vector3.Normalize(Vector3.Cross(MathF.Abs(n.Z) < 0.999f ? Vector3.UnitZ : Vector3.UnitX, n));
        return (t, Vector3.Cross(n, t));
    }

    /// <summary>Roughness of a specular level: 0 at level 0, 1 at the last (the shader samples lod = roughness x (levels - 1)).</summary>
    public static float LevelRoughness(int level) => level / (float)(SpecularLevels - 1);

    private static float[][] Specular()
    {
        var levels = new float[SpecularLevels][];
        for (var level = 0; level < SpecularLevels; level++)
        {
            var size = SpecularSize >> level;
            var data = levels[level] = new float[6 * size * size * 4];
            var alpha = MathF.Max(LevelRoughness(level) * LevelRoughness(level), 1e-4f);
            var samples = level == 0 ? 1 : 128;
            Parallel.For(0, 6 * size, row =>
            {
                int face = row / size, y = row % size;
                for (var x = 0; x < size; x++)
                {
                    var n = Direction(face, x, y, size);
                    Vector3 sum;
                    if (level == 0)
                    {
                        sum = Vector3.Zero;
                        for (var k = 0; k < 4; k++) sum += Radiance(Direction(face, x + 0.25f + 0.5f * (k & 1), y + 0.25f + 0.5f * (k >> 1), size));
                        sum /= 4;
                    }
                    else
                    {
                        // split-sum prefilter (N = V = R), GGX importance samples weighted by n.l
                        var (t, b) = Frame(n);
                        sum = Vector3.Zero;
                        var weight = 0f;
                        for (var i = 0; i < samples; i++)
                        {
                            var e = Hammersley(i, samples);
                            var phi = 2 * MathF.PI * e.X;
                            var cosTheta = MathF.Sqrt((1 - e.Y) / (1 + (alpha * alpha - 1) * e.Y));
                            var sinTheta = MathF.Sqrt(1 - cosTheta * cosTheta);
                            var h = t * (sinTheta * MathF.Cos(phi)) + b * (sinTheta * MathF.Sin(phi)) + n * cosTheta;
                            var l = 2 * Vector3.Dot(n, h) * h - n;
                            var nl = Vector3.Dot(n, l);
                            if (nl <= 0) continue;
                            sum += Radiance(Vector3.Normalize(l)) * nl;
                            weight += nl;
                        }
                        sum /= MathF.Max(weight, 1e-6f);
                    }
                    var o = ((face * size + y) * size + x) * 4;
                    data[o] = sum.X; data[o + 1] = sum.Y; data[o + 2] = sum.Z; data[o + 3] = 1;
                }
            });
        }
        return levels;
    }

    private static float[] Diffuse()
    {
        const int size = DiffuseSize, samples = 512;
        var data = new float[6 * size * size * 4];
        Parallel.For(0, 6 * size, row =>
        {
            int face = row / size, y = row % size;
            for (var x = 0; x < size; x++)
            {
                var n = Direction(face, x, y, size);
                var (t, b) = Frame(n);
                var sum = Vector3.Zero;
                for (var i = 0; i < samples; i++)
                {
                    // cosine-weighted hemisphere: the mean is the irradiance / pi
                    var e = Hammersley(i, samples);
                    var r = MathF.Sqrt(e.X);
                    var phi = 2 * MathF.PI * e.Y;
                    var l = t * (r * MathF.Cos(phi)) + b * (r * MathF.Sin(phi)) + n * MathF.Sqrt(MathF.Max(0, 1 - e.X));
                    sum += Radiance(Vector3.Normalize(l));
                }
                sum /= samples;
                var o = ((face * size + y) * size + x) * 4;
                data[o] = sum.X; data[o + 1] = sum.Y; data[o + 2] = sum.Z; data[o + 3] = 1;
            }
        });
        // normalised to a mean luminance of 1 over the directions facing the camera (eye z > 0), so the ambient keeps its level on screen
        double luminance = 0;
        var count = 0;
        for (var face = 0; face < 6; face++)
            for (var y = 0; y < size; y++)
                for (var x = 0; x < size; x++)
                {
                    if (Direction(face, x, y, size).Z <= 0) continue;
                    var o = ((face * size + y) * size + x) * 4;
                    luminance += 0.2126 * data[o] + 0.7152 * data[o + 1] + 0.0722 * data[o + 2];
                    count++;
                }
        var scale = (float)(count / luminance);
        for (var o = 0; o < data.Length; o += 4) { data[o] *= scale; data[o + 1] *= scale; data[o + 2] *= scale; }
        return data;
    }
}
