using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace SlicerNet.Core.Config;

/// <summary>The flushing-volumes dialog defaults.</summary>
public sealed record FlushDefaultsResult(int Heads, int Filaments, IReadOnlyList<int> PhysicalSlots, IReadOnlyList<double[]> DefaultMatrices, IReadOnlyList<int> MinFlushVolumes)
{
    public const int MaxFlushVolume = FlushVolumes.MaxFlushVolume;
}

/// <summary>Why <see cref="FlushVolumes.Defaults"/> failed: the request is malformed (<see cref="InvalidArgument"/>) or the configuration is not usable.</summary>
public sealed class FlushDefaultsException(bool invalidArgument, string message) : Exception(message)
{
    public bool InvalidArgument { get; } = invalidArgument;
}

/// <summary>
/// Flushing volumes from slot colours, following the original's design〔Lix：FlushVolCalc.cpp、FlushVolPredictor.cpp、
/// WipingDialog::CalcFlushingVolumes、Plater get_min_flush_volumes〕; code written here. The arithmetic keeps the original's
/// float / double steps so each cell equals the original's integer exactly: the app compares the stored matrix with these defaults cell by cell.
/// Datasets are the original's flush/*.txt tables, read once per process.
/// </summary>
public static class FlushVolumes
{
    public const int MinFromSupport = 700;
    public const int ToSupport = 230;
    public const int MaxFlushVolume = 20000;

    private static readonly object Gate = new();
    private static readonly Dictionary<(string Dir, int Dataset), Predictor> Predictors = [];

    /// <summary>
    /// Per head the N×N default matrix over the physical (non-mixed) slots, mixed slots and the diagonal 0, and the head's lower bound.
    /// <paramref name="configuration"/> maps keys to serialized values; unknown keys are ignored as in the original.
    /// </summary>
    public static FlushDefaultsResult Defaults(IReadOnlyDictionary<string, string> configuration, string flushDataDir)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(flushDataDir);
        var config = new Values(configuration);

        // 原版对每个已知键都按其原版类型严格解析，任一解析不出即失败；未知键忽略。
        // 只查数值类与布尔类，按原版类型表，宁宽勿严：原版接受的配置一个都不能拒。
        foreach (KeyValuePair<string, string> kv in configuration)
        {
            if (LixDefaults.TryGet(kv.Key, out LixDefaults.Entry entry) && !NativeTypeAccepts(entry.Type, kv.Value))
            {
                throw new FlushDefaultsException(false, "The configuration value of " + kv.Key + " cannot be parsed.");
            }
        }

        IReadOnlyList<string>? colours = config.Strings("filament_colour");
        IReadOnlyList<string>? nozzles = config.Strings("nozzle_diameter");
        if (colours is null || nozzles is null || nozzles.Count == 0 || config.Strings("filament_diameter") is null)
        {
            throw new FlushDefaultsException(false, "The configuration needs filament_colour, nozzle_diameter and filament_diameter.");
        }

        int n = colours.Count;
        int heads = nozzles.Count;
        IReadOnlyList<string> mixed = config.Strings("filament_is_mixed") ?? [];
        IReadOnlyList<string> support = config.Strings("filament_is_support") ?? [];
        IReadOnlyList<string> datasets = config.Strings("nozzle_flush_dataset") ?? [];
        bool IsSupport(int i) => i < support.Count && Values.Bool(support[i]);

        var physical = new List<int>();
        for (int i = 0; i < n; i++)
        {
            if (!(i < mixed.Count && Values.Bool(mixed[i])))
            {
                physical.Add(i);
            }
        }

        var matrices = new List<double[]>(heads);
        var minimums = new List<int>(heads);
        for (int head = 0; head < heads; head++)
        {
            int dataset = head < datasets.Count ? Values.Int(datasets[head]) : 0;
            List<int> minimum = MinFlushVolumes(config, head);
            var matrix = new double[n * n];
            foreach (int from in physical)
            {
                foreach (int to in physical)
                {
                    if (from == to)
                    {
                        continue;
                    }

                    int volume = 0;
                    if (IsSupport(to))
                    {
                        volume = ToSupport;
                    }
                    else
                    {
                        if (ParseColour(colours[from], out Rgba a) && ParseColour(colours[to], out Rgba b))
                        {
                            volume = Volume(from < minimum.Count ? minimum[from] : 0, dataset, a, b, flushDataDir);
                        }

                        if (IsSupport(from))
                        {
                            volume = Math.Max(MinFromSupport, volume);
                        }
                    }

                    matrix[(from * n) + to] = volume;
                }
            }

            matrices.Add(matrix);
            int fromNozzle = 0;
            if (minimum.Count != 0)
            {
                fromNozzle = int.MaxValue;
                foreach (int m in minimum)
                {
                    fromNozzle = Math.Min(fromNozzle, m);
                }
            }

            minimums.Add(Math.Min(PredictorFor(flushDataDir, dataset).MinFlushVolume, fromNozzle));
        }

        return new FlushDefaultsResult(heads, n, physical, matrices, minimums);
    }

    /// <summary>One cell (the original's <c>FlushVolCalculator(min, 20000, dataset).calc_flush_vol</c>).</summary>
    public static int Volume(int minimum, int dataset, Rgba from, Rgba to, string flushDataDir)
    {
        // 透明耗材按白色算。
        if (from.A == 0)
        {
            from = new Rgba(255, 255, 255, 0);
        }

        if (to.A == 0)
        {
            to = new Rgba(255, 255, 255, 0);
        }

        Predictor predictor = PredictorFor(flushDataDir, dataset);
        if (dataset != 0 && predictor.TryPredict(from, to, out float measured))
        {
            return Math.Min((int)measured, MaxFlushVolume);
        }

        float volume = VolumeRgb(dataset, from, to, predictor);
        const float DarkThreshold = 180f / 255f;
        const float LightThreshold = 75f / 255f;

        // 原版这里把 0–255 的通道值直接代入亮度公式，阈值按 0–1 定，结果几乎总为"深色起点"；照原版。
        bool fromDark = Luminance(from.R, from.G, from.B) > DarkThreshold;
        bool toLight = Luminance(to.R, to.G, to.B) < LightThreshold;
        if (dataset != 0 && fromDark && toLight)
        {
            volume = (float)(volume * 1.3);
        }

        volume += minimum;
        return Math.Min((int)volume, MaxFlushVolume);
    }

    /// <summary>The original's <c>calc_flush_vol_rgb</c>: the measured table for dataset 0, else the HSV / luminance estimate; truncated to int.</summary>
    private static int VolumeRgb(int dataset, Rgba src, Rgba dst, Predictor predictor)
    {
        if (dataset == 0 && predictor.TryPredict(src, dst, out float measured))
        {
            return (int)measured;
        }

        float sr = src.R / 255f, sg = src.G / 255f, sb = src.B / 255f;
        float dr = dst.R / 255f, dg = dst.G / 255f, db = dst.B / 255f;
        (float fh, float fs, float fv) = Hsv(sr, sg, sb);
        (float th, float ts, float tv) = Hsv(dr, dg, db);
        float hsDistance = DeltaHs(fh, fs, fv, th, ts, tv);
        float fromLumi = Luminance(sr, sg, sb);
        float toLumi = Luminance(dr, dg, db);
        float lumiFlush;
        if (toLumi >= fromLumi)
        {
            lumiFlush = MathF.Pow(toLumi - fromLumi, 0.7f) * 560f;
        }
        else
        {
            lumiFlush = (fromLumi - toLumi) * 80f;
            float interV = (float)((0.67 * tv) + (0.33 * fv));
            hsDistance = Math.Min(interV, hsDistance);
        }

        float hsFlush = 230f * hsDistance;
        float volume = ThirdEdge(hsFlush, lumiFlush, 120f);
        volume = Math.Max(volume, 60f);
        return (int)volume;
    }

    private static float Radians(float degree) => (float)(degree / 180f * Math.PI);

    private static float Luminance(float r, float g, float b) => (float)((r * 0.3) + (g * 0.59) + (b * 0.11));

    private static float ThirdEdge(float a, float b, float degree) =>
        MathF.Sqrt((a * a) + (b * b) - (2 * a * b * MathF.Cos(Radians(degree))));

    private static float DeltaHs(float h1, float s1, float v1, float h2, float s2, float v2)
    {
        float r1 = Radians(h1);
        float r2 = Radians(h2);
        float dx = (MathF.Cos(r1) * s1 * v1) - (MathF.Cos(r2) * s2 * v2);
        float dy = (MathF.Sin(r1) * s1 * v1) - (MathF.Sin(r2) * s2 * v2);
        float dxy = MathF.Sqrt((dx * dx) + (dy * dy));
        return Math.Min(1.2f, dxy);
    }

    private static (float H, float S, float V) Hsv(float r, float g, float b)
    {
        float max = Math.Max(Math.Max(r, g), b);
        float min = Math.Min(Math.Min(r, g), b);
        float delta = max - min;
        float h;
        if (Math.Abs(delta) < 0.001)
        {
            h = 0f;
        }
        else if (max == r)
        {
            h = 60f * ((g - b) / delta % 6f);
        }
        else if (max == g)
        {
            h = 60f * (((b - r) / delta) + 2);
        }
        else
        {
            h = 60f * (((r - g) / delta) + 4);
        }

        float s = Math.Abs(max) < 0.001 ? 0f : delta / max;
        return (h, s, max);
    }

    /// <summary>
    /// The original's per-filament minimum on one head (Plater <c>get_min_flush_volumes</c>): the head's nozzle volume less the
    /// cut-retraction length's filament volume (1.75 mm filament), the retraction taken from the machine or the filament as configured.
    /// </summary>
    private static List<int> MinFlushVolumes(Values config, int nozzle)
    {
        IReadOnlyList<string>? volumes = config.Strings("nozzle_volume");
        int volume = volumes is { Count: > 0 } ? (int)Values.Double(volumes[nozzle < volumes.Count ? nozzle : 0]) : 0;
        int level = config.Strings("enable_long_retraction_when_cut") is { Count: > 0 } l ? Values.Int(l[0]) : 0;
        IReadOnlyList<string> active = config.Strings("long_retractions_when_cut") ?? [];
        bool machineActive = nozzle < active.Count && Values.Bool(active[nozzle]);
        int filaments = config.Strings("filament_diameter")!.Count;
        IReadOnlyList<string>? filamentDistance = config.Strings("filament_retraction_distances_when_cut");
        IReadOnlyList<string>? printerDistance = config.Strings("retraction_distances_when_cut");
        IReadOnlyList<string>? filamentLong = config.Strings("filament_long_retractions_when_cut");
        double FilamentDistance(int i) => filamentDistance is null ? 18 : Values.Double(filamentDistance[i]);
        int printerCount = printerDistance?.Count ?? filaments;
        double PrinterDistance(int i) => printerDistance is null ? 18 : Values.Double(printerDistance[i]);
        int filamentDistanceCount = filamentDistance?.Count ?? filaments;
        var result = new List<int>(filaments);
        for (int i = 0; i < filaments; i++)
        {
            int retract = level != 0 && machineActive && nozzle < printerCount ? (int)PrinterDistance(nozzle) : 0;
            int flag = filamentLong is null ? 0 : (i < filamentLong.Count ? Values.BoolByte(filamentLong[i]) : 0);
            if (flag == 0)
            {
                retract = 0;
            }
            else if (flag == 1 && level == 2 && i < filamentDistanceCount)
            {
                double d = FilamentDistance(i);
                retract = !double.IsNaN(d) ? (int)d : (nozzle < printerCount ? (int)PrinterDistance(nozzle) : 0);
            }

            result.Add((int)(volume - (Math.PI * 1.75 * 1.75 / 4 * retract)));
        }

        return result;
    }

    /// <summary>
    /// Whether the original's strict deserialization accepts <paramref name="text"/> for an option of native type <paramref name="type"/>:
    /// numbers are read as a leading numeric prefix (stream extraction), vectors split on commas, <c>nil</c> allowed; bools are
    /// 0/1/true/false. String, enum and point types are not checked here (accepting more than the original is safe; rejecting is not).
    /// </summary>
    internal static bool NativeTypeAccepts(string type, string text)
    {
        static bool Number(string e, bool integer, bool percent)
        {
            ReadOnlySpan<char> t = e.AsSpan().TrimStart();
            int i = 0;
            if (i < t.Length && (t[i] == '+' || t[i] == '-'))
            {
                i++;
            }

            int digits = 0;
            while (i < t.Length && char.IsAsciiDigit(t[i]))
            {
                i++;
                digits++;
            }

            if (!integer && i < t.Length && t[i] == '.')
            {
                i++;
                while (i < t.Length && char.IsAsciiDigit(t[i]))
                {
                    i++;
                    digits++;
                }
            }

            return digits > 0 || (percent && t.Length == 0);
        }

        static bool Each(string text, Func<string, bool> element)
        {
            if (text.Length == 0)
            {
                return true;
            }

            foreach (string e in text.Split(','))
            {
                if (e.Trim() != "nil" && !element(e))
                {
                    return false;
                }
            }

            return true;
        }

        static bool Bool(string e) => e.Trim() is "0" or "1" or "true" or "false";
        return type switch
        {
            "coFloat" => Number(text, false, false),
            "coInt" => Number(text, true, false),
            "coPercent" or "coFloatOrPercent" => Number(text, false, true),
            "coBool" => Bool(text),
            "coFloats" => Each(text, e => Number(e, false, false)),
            "coInts" => Each(text, e => Number(e, true, false)),
            "coPercents" or "coFloatsOrPercents" => Each(text, e => Number(e, false, true)),
            "coBools" => Each(text, Bool),
            _ => true,
        };
    }

    /// <summary><c>#RRGGBB</c> or <c>#RRGGBBAA</c>; alpha 255 when absent.</summary>
    public static bool ParseColour(string text, out Rgba colour)
    {
        colour = default;
        if ((text.Length != 7 && text.Length != 9) || text[0] != '#')
        {
            return false;
        }

        Span<byte> c = [0, 0, 0, 255];
        for (int i = 0; i < text.Length / 2; i++)
        {
            if (!byte.TryParse(text.AsSpan(1 + (2 * i), 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out c[i]))
            {
                return false;
            }
        }

        colour = new Rgba(c[0], c[1], c[2], c[3]);
        return true;
    }

    private static Predictor PredictorFor(string dir, int dataset)
    {
        lock (Gate)
        {
            if (!Predictors.TryGetValue((dir, dataset), out Predictor? p))
            {
                string? file = dataset switch
                {
                    0 => "flush_data_standard.txt",
                    1 => "flush_data_dual_standard.txt",
                    2 => "flush_data_dual_highflow.txt",
                    _ => null,
                };
                Predictors[(dir, dataset)] = p = Predictor.Load(file is null ? null : Path.Combine(dir, file));
            }

            return p;
        }
    }

    /// <summary>An RGBA colour.</summary>
    public readonly record struct Rgba(byte R, byte G, byte B, byte A);

    /// <summary>
    /// A measured flushing table: the reference colours (line 2) and "from to volume" rows. A colour is looked up by its first reference
    /// colour within CIEDE2000 distance 5; a table that cannot be read is invalid (no prediction, minimum <see cref="int.MaxValue"/>).
    /// </summary>
    private sealed class Predictor
    {
        private readonly List<Rgba> colours = [];
        private readonly Dictionary<long, float> volumes = [];
        private bool valid;
        private float minimum = float.MaxValue;

        /// <summary>The smallest measured volume (the original's minimum over its table), truncated; <see cref="int.MaxValue"/> when invalid or empty.</summary>
        public int MinFlushVolume => valid && volumes.Count != 0 ? (int)minimum : int.MaxValue;

        public static Predictor Load(string? path)
        {
            var p = new Predictor();
            if (path is null || !File.Exists(path))
            {
                return p;
            }

            string[] lines = File.ReadAllLines(path);
            if (lines.Length < 3)
            {
                // 原版读到文件尾即结束：缺行时颜色或数据为空，仍算有效。
                p.valid = lines.Length >= 2 ? p.ReadColours(lines[1]) : true;
                return p;
            }

            if (!p.ReadColours(lines[1]))
            {
                return p;
            }

            for (int i = 3; i < lines.Length; i++)
            {
                string[] parts = lines[i].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 3 || !Hex(parts[0], out Rgba from) || !Hex(parts[1], out Rgba to)
                    || !float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float value))
                {
                    return p;
                }

                if (p.volumes.TryAdd(Key(from, to), value))
                {
                    p.minimum = Math.Min(p.minimum, value);
                }
            }

            p.valid = true;
            return p;
        }

        public bool TryPredict(Rgba from, Rgba to, out float volume)
        {
            volume = 0;
            if (!valid)
            {
                return false;
            }

            Rgba? f = Similar(from);
            Rgba? t = Similar(to);
            return f is { } a && t is { } b && volumes.TryGetValue(Key(a, b), out volume);
        }

        private Rgba? Similar(Rgba c)
        {
            foreach (Rgba r in colours)
            {
                if (ColourDistance.Ciede2000(r, c) <= 5.0f)
                {
                    return r;
                }
            }

            return null;
        }

        private bool ReadColours(string line)
        {
            foreach (string s in line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!Hex(s, out Rgba c))
                {
                    return false;
                }

                colours.Add(c);
            }

            return true;
        }

        private static bool Hex(string s, out Rgba c)
        {
            c = default;
            if (s.Length != 7 || s[0] != '#')
            {
                return false;
            }

            // 原版逐字节读十六进制，读不出时取 0，不判失败。
            static byte B(string t) => byte.TryParse(t, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out byte v) ? v : (byte)0;
            c = new Rgba(B(s.Substring(1, 2)), B(s.Substring(3, 2)), B(s.Substring(5, 2)), 255);
            return true;
        }

        private static long Key(Rgba from, Rgba to) =>
            ((long)from.R << 40) | ((long)from.G << 32) | ((long)from.B << 24) | ((long)to.R << 16) | ((long)to.G << 8) | to.B;
    }

    /// <summary>CIE Lab and the CIEDE2000 difference in double, the result narrowed to float as in the original.</summary>
    private static class ColourDistance
    {
        private static readonly double Pow25To7 = Math.Pow(25, 7);

        public static float Ciede2000(Rgba c1, Rgba c2)
        {
            (double l1, double a1, double b1) = Lab(c1);
            (double l2, double a2, double b2) = Lab(c2);
            double cc1 = Math.Sqrt((a1 * a1) + (b1 * b1));
            double cc2 = Math.Sqrt((a2 * a2) + (b2 * b2));
            double cMean = (cc1 + cc2) / 2.0;
            double cMean7 = Math.Pow(cMean, 7);
            double g = 0.5 * (1 - Math.Sqrt(cMean7 / (cMean7 + Pow25To7)));
            double pa1 = (1.0 + g) * a1;
            double pa2 = (1.0 + g) * a2;
            double pc1 = Math.Sqrt((pa1 * pa1) + (b1 * b1));
            double pc2 = Math.Sqrt((pa2 * pa2) + (b2 * b2));
            double ph1 = Hue(pa1, b1);
            double ph2 = Hue(pa2, b2);
            double dL = l2 - l1;
            double dC = pc2 - pc1;
            double cProduct = pc1 * pc2;
            double dH;
            if (cProduct == 0)
            {
                dH = 0;
            }
            else
            {
                dH = ph2 - ph1;
                if (dH < -Math.PI)
                {
                    dH += 2 * Math.PI;
                }
                else if (dH > Math.PI)
                {
                    dH -= 2 * Math.PI;
                }

                dH = 2 * Math.Sqrt(cProduct) * Math.Sin(dH / 2.0);
            }

            double lMean = (l1 + l2) / 2.0;
            double pcMean = (pc1 + pc2) / 2.0;
            double hSum = ph1 + ph2;
            double hMean;
            if (pc1 * pc2 == 0)
            {
                hMean = hSum;
            }
            else if (Math.Abs(ph1 - ph2) <= Math.PI)
            {
                hMean = hSum / 2;
            }
            else
            {
                hMean = hSum < 2 * Math.PI ? (hSum + (2 * Math.PI)) / 2.0 : (hSum - (2 * Math.PI)) / 2.0;
            }

            double t = 1 - (0.17 * Math.Cos(hMean - Rad(30))) + (0.24 * Math.Cos(2 * hMean)) + (0.32 * Math.Cos((3 * hMean) + Rad(6)))
                - (0.2 * Math.Cos((4 * hMean) - Rad(63)));
            double dTheta = Rad(30) * Math.Exp(-Math.Pow((hMean - Rad(275)) / Rad(25), 2));
            double pcMean7 = Math.Pow(pcMean, 7);
            double rc = 2 * Math.Sqrt(pcMean7 / (pcMean7 + Pow25To7));
            double l50 = Math.Pow(lMean - 50, 2);
            double sl = 1 + (0.015 * l50 / Math.Sqrt(20 + l50));
            double sc = 1 + (0.045 * pcMean);
            double sh = 1 + (0.015 * pcMean * t);
            double rt = -Math.Sin(2 * dTheta) * rc;
            double de = Math.Sqrt(Math.Pow(dL / sl, 2) + Math.Pow(dC / sc, 2) + Math.Pow(dH / sh, 2) + (rt * (dC / sc) * (dH / sh)));
            return (float)de;
        }

        private static double Rad(double deg) => deg * Math.PI / 180.0;

        private static double Hue(double a, double b)
        {
            if (a == 0 && b == 0)
            {
                return 0;
            }

            double h = Math.Atan2(b, a);
            return h < 0 ? h + (Math.PI * 2) : h;
        }

        private static (double L, double A, double B) Lab(Rgba c)
        {
            static double Gamma(double x) => x > 0.04045 ? Math.Pow((x + 0.055) / 1.055, 2.4) : x / 12.92;
            double r = Gamma(c.R / 255.0) * 100;
            double g = Gamma(c.G / 255.0) * 100;
            double b = Gamma(c.B / 255.0) * 100;
            double x = (0.412453 * r) + (0.357580 * g) + (0.180423 * b);
            double y = (0.212671 * r) + (0.715160 * g) + (0.072169 * b);
            double z = (0.019334 * r) + (0.119193 * g) + (0.950227 * b);

            // 阈值是原版写成 float 字面量再存为 double 的值。
            const double Threshold = (double)0.008856f;
            static double F(double v) => v > Threshold ? Math.Pow(v, 1.0 / 3.0) : (7.787 * v) + 0.137931;
            double xn = F(x / 95.0489);
            double yn = F(y / 100);
            double zn = F(z / 108.8840);
            return ((116.0 * yn) - 16.0, 500.0 * (xn - yn), 200.0 * (yn - zn));
        }
    }

    /// <summary>The request's serialized values, parsed with the engine's config codec on first use.</summary>
    private sealed class Values(IReadOnlyDictionary<string, string> raw)
    {
        private readonly Dictionary<string, IReadOnlyList<string>?> parsed = new(StringComparer.Ordinal);

        /// <summary>The value's elements (a scalar is one element); null when the key is absent. Throws when the text does not parse.</summary>
        public IReadOnlyList<string>? Strings(string key)
        {
            if (parsed.TryGetValue(key, out IReadOnlyList<string>? cached))
            {
                return cached;
            }

            IReadOnlyList<string>? result = null;
            if (raw.TryGetValue(key, out string? text))
            {
                var diagnostics = new ConfigDiagnostics();
                ConfigValue v = ConfigLineFormat.ParseValue(key, text, ParseMode.Strict, "flush-defaults", diagnostics);
                if (diagnostics.HasErrors)
                {
                    throw new FlushDefaultsException(false, "The configuration value of " + key + " cannot be parsed.");
                }

                result = v.Shape == ValueShape.Vector ? v.Elements : [v.Text];
            }

            parsed[key] = result;
            return result;
        }

        /// <summary>A float element read as the original's stream extraction does (leading numeric prefix, trailing text ignored); nil is NaN, no number 0.</summary>
        public static double Double(string s) => s.Trim() == "nil" ? double.NaN : Prefix(s, integer: false);

        /// <summary>An int element (leading integer prefix); the original's nil int is <see cref="int.MaxValue"/>, no number 0.</summary>
        public static int Int(string s)
        {
            if (s.Trim() == "nil")
            {
                return int.MaxValue;
            }

            double v = Prefix(s, integer: true);
            return v > int.MaxValue ? int.MaxValue : v < int.MinValue ? int.MinValue : (int)v;
        }

        /// <summary>A bool element as the original reads it (trimmed 1 / true).</summary>
        public static bool Bool(string s) => s.Trim() is "1" or "true";

        /// <summary>A bool element as the original stores it (0, 1; nil as 0xFF).</summary>
        public static int BoolByte(string s) => s.Trim() switch
        {
            "1" or "true" => 1,
            "nil" => 0xFF,
            _ => 0,
        };

        private static double Prefix(string s, bool integer)
        {
            ReadOnlySpan<char> t = s.AsSpan().Trim();
            int i = 0;
            if (i < t.Length && (t[i] == '+' || t[i] == '-'))
            {
                i++;
            }

            while (i < t.Length && char.IsAsciiDigit(t[i]))
            {
                i++;
            }

            if (!integer)
            {
                if (i < t.Length && t[i] == '.')
                {
                    i++;
                    while (i < t.Length && char.IsAsciiDigit(t[i]))
                    {
                        i++;
                    }
                }

                // 指数部分只在后面确有数字时计入（流读取遇到 "1e" 之类会失败，这里按前缀取 1，不比原版更严）。
                if (i < t.Length && (t[i] == 'e' || t[i] == 'E'))
                {
                    int j = i + 1;
                    if (j < t.Length && (t[j] == '+' || t[j] == '-'))
                    {
                        j++;
                    }

                    if (j < t.Length && char.IsAsciiDigit(t[j]))
                    {
                        while (j < t.Length && char.IsAsciiDigit(t[j]))
                        {
                            j++;
                        }

                        i = j;
                    }
                }
            }

            return double.TryParse(t[..i], NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : 0;
        }
    }
}
