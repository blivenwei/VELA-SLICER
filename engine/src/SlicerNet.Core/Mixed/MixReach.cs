using System;
using System.Collections.Generic;
using System.Globalization;

namespace SlicerNet.Core.Mixed;

/// <summary>一种物理料在配方里占的层数（侧面候选的配方项）。</summary>
internal readonly record struct MixReachPart(int Filament, int Layers);

/// <summary>侧面最近可达色：颜色、与目标的 ΔE76、配方（1–3 项物理料与层数）。</summary>
internal sealed record MixReachSide(string Color, double DeltaE, IReadOnlyList<MixReachPart> Parts);

/// <summary>顶面最近可达色：颜色、ΔE76、下层料、上层料与上层子层厚度（纯色时上下同号、厚度 0）。</summary>
internal sealed record MixReachTop(string Color, double DeltaE, int Bottom, int Top, double TopThicknessMm);

/// <summary>建议加装的料：英文色名（app 本地化）、颜色、加装后的最近 ΔE、是否已降到门槛以下。</summary>
internal sealed record MixReachSuggestion(string Name, string Color, double DeltaE, bool CloseEnough);

internal sealed record MixReachResult(string Target, bool Reachable, MixReachSide Side, MixReachTop Top, MixReachSuggestion? Suggestion);

/// <summary>一行的侧面提示：外墙最长连续同料层数、是否出条纹提示、是否两分量行、明度极差、是否出反差提示。</summary>
internal sealed record MixRowHint(ulong StableId, int LongestRun, bool Stripes, bool TwoComponent, double LightnessSpread, bool Contrast);

/// <summary>
/// 混色可达提示。我方扩展，原版没有；门槛来自本项目实测。
/// 侧面颜色用现有显示色公式（<see cref="FilamentMixer.BlendColorMulti"/>）；顶面用分层 KM（X-REF-004），子层厚度取切片侧两遍规划。
/// </summary>
internal static class MixReach
{
    /// <summary>保留 n 位小数（四舍五入远离零）。</summary>
    public static double Round(double v, int digits)
    {
        double f = Math.Pow(10, digits);
        return CText.RoundHalfAway(v * f) / f;
    }

    /// <summary>外墙同一种料连续达到这么多层就提示条纹（目测：2:1 可以，3:1 起看得出）。</summary>
    public const int StripeRun = 3;

    /// <summary>明度极差超过此值提示反差（白/红 55 可以，白/黑 94 不行）。</summary>
    public const double ContrastLightness = 55.0;

    /// <summary>目标色到最近可达色 ΔE76 达到此值算混不出。</summary>
    public const double UnreachableDeltaE = 20.0;

    /// <summary>判定条纹时连续解析的层数。</summary>
    public const int HintLayers = 60;

    /// <summary>顶面上层子层最薄可用厚度（mm，thin_v1 / 色卡：此厚度起线条连续）。</summary>
    public const double MinTopPass = 0.10;

    /// <summary>KM 散射系数 S = c / TD 中的 c（split_err.py 拟合）。</summary>
    private const double KmC = 12.8;

    /// <summary>常用料色表：英文名由 app 本地化。</summary>
    public static readonly IReadOnlyList<(string Name, string Color)> CommonColors =
    [
        ("White", "#FFFFFF"), ("Black", "#1A1A1A"), ("Gray", "#8C8C8C"), ("Red", "#D32F2F"),
        ("Orange", "#F57C00"), ("Yellow", "#FBC02D"), ("Green", "#388E3C"), ("Light green", "#9CCC65"),
        ("Cyan", "#00ACC1"), ("Blue", "#1976D2"), ("Navy", "#1A237E"), ("Purple", "#7B1FA2"),
        ("Pink", "#F48FB1"), ("Brown", "#6D4C41"), ("Skin", "#F1C6A8"), ("Beige", "#F5F0E1"),
    ];

    // ---- 行提示 ----

    /// <summary>由外墙逐层物理料序列算行提示；<paramref name="sequence"/> 为空时不提示。</summary>
    public static MixRowHint RowHint(ulong stableId, IReadOnlyList<uint> sequence, IReadOnlyList<string> physicalColors, bool layerSplit)
    {
        ArgumentNullException.ThrowIfNull(sequence);
        ArgumentNullException.ThrowIfNull(physicalColors);
        int longest = 0, run = 0;
        uint prev = 0;
        var distinct = new SortedSet<uint>();
        foreach (uint f in sequence)
        {
            run = f == prev ? run + 1 : 1;
            prev = f;
            longest = Math.Max(longest, run);
            if (f >= 1 && f <= physicalColors.Count)
            {
                distinct.Add(f);
            }
        }

        double lo = double.MaxValue, hi = double.MinValue;
        foreach (uint f in distinct)
        {
            double l = Lab(Parse(physicalColors[(int)f - 1])).L;
            lo = Math.Min(lo, l);
            hi = Math.Max(hi, l);
        }

        double spread = distinct.Count >= 2 ? hi - lo : 0;
        bool alternates = distinct.Count >= 2 && !layerSplit;
        return new MixRowHint(stableId, longest, alternates && longest >= StripeRun, distinct.Count == 2, spread, alternates && spread > ContrastLightness);
    }

    // ---------------------------------------------------------------- 可达

    /// <summary>目标色到已装料可达集合的最近色与建议料。<paramref name="layerHeight"/>、<paramref name="lower"/>、<paramref name="upper"/> 为切片用的层高与子层上下界。</summary>
    public static MixReachResult Reach(string target, IReadOnlyList<string> physicalColors, double layerHeight, double lower, double upper, bool layerSplit = true)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(physicalColors);
        (double, double, double) t = Lab(Parse(target));
        (MixReachSide side, MixReachTop top) = Nearest(t, physicalColors, layerHeight, lower, upper, layerSplit);
        double best = Math.Min(side.DeltaE, top.DeltaE);
        bool reachable = best < UnreachableDeltaE;
        MixReachSuggestion? suggestion = null;
        if (!reachable)
        {
            var extended = new List<string>(physicalColors) { string.Empty };
            foreach ((string name, string color) in CommonColors)
            {
                extended[^1] = color;
                (MixReachSide s, MixReachTop p) = Nearest(t, extended, layerHeight, lower, upper, layerSplit);
                double d = Math.Min(s.DeltaE, p.DeltaE);
                if (d < best - 1e-9 && (suggestion is null || d < suggestion.DeltaE - 1e-9))
                {
                    suggestion = new MixReachSuggestion(name, color, d, d < UnreachableDeltaE);
                }
            }
        }

        return new MixReachResult(Hex(Parse(target)), reachable, side, top, suggestion);
    }

    private static (MixReachSide Side, MixReachTop Top) Nearest((double L, double A, double B) t, IReadOnlyList<string> colors, double layerHeight, double lower, double upper, bool layerSplit)
    {
        int n = colors.Count;
        MixReachSide? side = null;
        void Side(string color, params MixReachPart[] parts)
        {
            double d = DeltaE(t, Lab(Parse(color)));
            if (side is null || d < side.DeltaE - 1e-12)
            {
                side = new MixReachSide(Hex(Parse(color)), d, parts);
            }
        }

        for (int a = 0; a < n; a++)
        {
            Side(colors[a], new MixReachPart(a + 1, 1));
        }

        for (int a = 0; a < n; a++)
        {
            for (int b = a + 1; b < n; b++)
            {
                foreach ((int wa, int wb) in (ReadOnlySpan<(int, int)>)[(2, 1), (1, 1), (1, 2)])
                {
                    Side(FilamentMixer.BlendColorMulti([colors[a], colors[b]], [wa, wb]), new MixReachPart(a + 1, wa), new MixReachPart(b + 1, wb));
                }

                for (int c = b + 1; c < n; c++)
                {
                    Side(FilamentMixer.BlendColorMulti([colors[a], colors[b], colors[c]], [1, 1, 1]),
                        new MixReachPart(a + 1, 1), new MixReachPart(b + 1, 1), new MixReachPart(c + 1, 1));
                }
            }
        }

        MixReachTop? top = null;
        for (int a = 0; a < n; a++)
        {
            double d = DeltaE(t, Lab(Parse(colors[a])));
            if (top is null || d < top.DeltaE - 1e-12)
            {
                top = new MixReachTop(Hex(Parse(colors[a])), d, a + 1, a + 1, 0);
            }
        }

        foreach ((int bottom, int over, double low, double thick) in TopCandidates(n, layerHeight, lower, upper, layerSplit))
        {
            (double R, double G, double B) rgb = Stack(Parse(colors[bottom - 1]), Parse(colors[over - 1]), low, thick);
            double d = DeltaE(t, LabLinear(rgb));
            if (d < top!.DeltaE - 1e-12)
            {
                top = new MixReachTop(HexLinear(rgb), d, bottom, over, thick);
            }
        }

        return (side!, top!);
    }

    /// <summary>
    /// 顶面候选（下层号、上层号、每周期下层厚、上层厚）。开子层拆分时按 <see cref="TopPasses"/>（层循环行走两遍规划，同 LocalZPlanner）；
    /// 不拆分时只能整层交替：上层 1 层叠在 1 层或 2 层下层上，或上层 2 层叠在 1 层下层上（比例 1:1、1:2、2:1，与侧面三档一致）。
    /// 非层循环行的 <c>Alternating</c> 规划与首选子层高度不建模。
    /// </summary>
    public static List<(int Bottom, int Top, double Low, double Thickness)> TopCandidates(int filamentCount, double layerHeight, double lower, double upper, bool layerSplit)
    {
        var result = new List<(int, int, double, double)>();
        if (layerSplit)
        {
            foreach ((int b, int t, double th) in TopPasses(filamentCount, layerHeight, lower, upper))
            {
                result.Add((b, t, Math.Max(0, layerHeight - th), th));
            }

            return result;
        }

        for (int a = 1; a <= filamentCount; a++)
        {
            for (int b = 1; b <= filamentCount; b++)
            {
                if (a != b)
                {
                    result.Add((a, b, layerHeight, layerHeight));
                    result.Add((a, b, 2 * layerHeight, layerHeight));
                    result.Add((a, b, layerHeight, 2 * layerHeight));
                }
            }
        }

        return result;
    }

    /// <summary>
    /// 顶面候选：每个有序料对（下 A、上 B），B 的比例 50–95 %（步长 5），按切片侧两遍规划（<see cref="LocalZPassHeights.TwoPass"/>）拆层；
    /// 自动两遍时薄遍在下（同 LocalZPlanner），上层是期望高度较大的分量。只收两遍且上层 ≥ <see cref="MinTopPass"/> 的结果，同厚度去重。
    /// </summary>
    public static List<(int Bottom, int Top, double Thickness)> TopPasses(int filamentCount, double layerHeight, double lower, double upper)
    {
        var result = new List<(int, int, double)>();
        var seen = new HashSet<(int, int, long)>();
        for (int a = 1; a <= filamentCount; a++)
        {
            for (int b = 1; b <= filamentCount; b++)
            {
                if (a == b)
                {
                    continue;
                }

                for (int pct = 50; pct <= 95; pct += 5)
                {
                    (double hA, double hB) = LocalZPassHeights.GradientComponentHeights(pct, lower, upper);
                    List<double> passes = LocalZPassHeights.TwoPass(layerHeight, lower, upper, hA, hB);
                    if (passes.Count != 2)
                    {
                        continue;
                    }

                    double thick = Math.Max(passes[0], passes[1]);
                    (int bottom, int over) = hB >= hA ? (a, b) : (b, a);
                    if (thick < MinTopPass - 1e-9 || !seen.Add((bottom, over, (long)CText.RoundHalfAway(thick * 1e6))))
                    {
                        continue;
                    }

                    result.Add((bottom, over, thick));
                }
            }
        }

        return result;
    }

    /// <summary>某顶面候选（下层号、上层号、上层厚度）的颜色（测试用）。</summary>
    internal static string TopColourForTest(IReadOnlyList<string> colors, int bottom, int top, double layerHeight, double thickness) =>
        HexLinear(Stack(Parse(colors[bottom - 1]), Parse(colors[top - 1]), Math.Max(0, layerHeight - thickness), thickness));

    /// <summary>分层 KM（每通道、线性 sRGB）：下层料与上层料按（每周期下层厚, t）重复 5 个周期，叠在下层料的厚底上。</summary>
    private static (double R, double G, double B) Stack((double R, double G, double B) bottom, (double R, double G, double B) over, double lowThickness, double t)
    {
        (double R, double G, double B) rb = (Lin(bottom.R), Lin(bottom.G), Lin(bottom.B));
        (double R, double G, double B) ro = (Lin(over.R), Lin(over.G), Lin(over.B));
        double sb = KmC / Td(bottom), so = KmC / Td(over);
        double low = Math.Max(0, lowThickness);
        (double R, double G, double B) r = (Clamp(rb.R), Clamp(rb.G), Clamp(rb.B));
        for (int i = 0; i < 5; i++)
        {
            r = (Km(r.R, Clamp(rb.R), sb, low), Km(r.G, Clamp(rb.G), sb, low), Km(r.B, Clamp(rb.B), sb, low));
            r = (Km(r.R, Clamp(ro.R), so, t), Km(r.G, Clamp(ro.G), so, t), Km(r.B, Clamp(ro.B), so, t));
        }

        return r;
    }

    /// <summary>透光距离 TD（mm）按明度粗估：黑 0.7、白 4.5、其余 7.5。</summary>
    private static double Td((double R, double G, double B) c)
    {
        double l = Lab(c).L;
        return l < 25 ? 0.7 : l > 90 ? 4.5 : 7.5;
    }

    private static double Clamp(double r) => Math.Clamp(r, 0.004, 0.97);

    private static double Km(double rg, double ri, double s, double x)
    {
        if (x <= 0)
        {
            return rg;
        }

        double ks = (1 - ri) * (1 - ri) / (2 * ri);
        double a = 1 + ks, b = Math.Sqrt((a * a) - 1), cth = 1 / Math.Tanh(b * s * x);
        return (1 - (rg * (a - (b * cth)))) / (a - rg + (b * cth));
    }

    // ---- 颜色工具 ----

    /// <summary>"#RRGGBB" → sRGB 0..1；解析失败按中灰（与 FilamentMixer 的缺省一致）。</summary>
    internal static (double R, double G, double B) Parse(string hex)
    {
        string s = (hex ?? string.Empty).Trim().TrimStart('#');
        if (s.Length == 6 && int.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int v))
        {
            return (((v >> 16) & 255) / 255.0, ((v >> 8) & 255) / 255.0, (v & 255) / 255.0);
        }

        return (128 / 255.0, 128 / 255.0, 128 / 255.0);
    }

    internal static bool IsHex(string? hex)
    {
        string s = (hex ?? string.Empty).Trim();
        return s.Length == 7 && s[0] == '#' && int.TryParse(s.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _);
    }

    private static string Hex((double R, double G, double B) c) =>
        string.Create(CultureInfo.InvariantCulture, $"#{B8(c.R):X2}{B8(c.G):X2}{B8(c.B):X2}");

    private static string HexLinear((double R, double G, double B) l) => Hex((Gamma(l.R), Gamma(l.G), Gamma(l.B)));

    private static int B8(double v) => (int)CText.RoundHalfAway(Math.Clamp(v, 0, 1) * 255);

    private static double Lin(double s) => s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);

    private static double Gamma(double l) => l <= 0.0031308 ? 12.92 * l : (1.055 * Math.Pow(Math.Max(0, l), 1 / 2.4)) - 0.055;

    internal static (double L, double A, double B) Lab((double R, double G, double B) c) => LabLinear((Lin(c.R), Lin(c.G), Lin(c.B)));

    private static (double L, double A, double B) LabLinear((double R, double G, double B) l)
    {
        double r = Math.Clamp(l.R, 0, 1), g = Math.Clamp(l.G, 0, 1), b = Math.Clamp(l.B, 0, 1);
        double x = ((0.4124564 * r) + (0.3575761 * g) + (0.1804375 * b)) / 0.95047;
        double y = (0.2126729 * r) + (0.7151522 * g) + (0.0721750 * b);
        double z = ((0.0193339 * r) + (0.1191920 * g) + (0.9503041 * b)) / 1.08883;
        static double F(double v) => v > 0.008856 ? Math.Cbrt(v) : (7.787 * v) + (16.0 / 116.0);
        double fx = F(x), fy = F(y), fz = F(z);
        return ((116 * fy) - 16, 500 * (fx - fy), 200 * (fy - fz));
    }

    private static double DeltaE((double L, double A, double B) p, (double L, double A, double B) q) =>
        Math.Sqrt(((p.L - q.L) * (p.L - q.L)) + ((p.A - q.A) * (p.A - q.A)) + ((p.B - q.B) * (p.B - q.B)));
}
