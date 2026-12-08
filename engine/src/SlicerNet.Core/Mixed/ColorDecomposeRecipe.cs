using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Mixed;

internal enum ColorDecomposeRecipeMode
{
    /// <summary>由现有耗材列表配出。</summary>
    MaterialList,

    /// <summary>青品黄白标准色。</summary>
    Cmyw,

    /// <summary>红黄蓝白标准色。</summary>
    Rybw,
}

internal readonly record struct ColorDecomposeRgb(byte R, byte G, byte B);

internal sealed record ColorDecomposePhysicalFilament(string ColorHex, string Name, string Type, bool IsMixed, uint FilamentIndex);

/// <summary>配方的一个分量〔Lix ColorDecomposeRecipe.hpp〕；<see cref="FilamentIndex"/> 为 1 起始物理耗材号，标准色为 0。</summary>
internal sealed record ColorDecomposeRecipeComponent(string ColorHex, string BaseColor, int Ratio, uint FilamentIndex);

internal sealed class ColorDecomposeRecipeResult
{
    /// <summary>是否找到配方。</summary>
    public bool Valid { get; set; }

    /// <summary>配方来源模式。</summary>
    public ColorDecomposeRecipeMode Mode { get; set; } = ColorDecomposeRecipeMode.MaterialList;

    /// <summary>配出的颜色 "#RRGGBB"。</summary>
    public string MatchedColorHex { get; set; } = string.Empty;

    /// <summary>分量（比例和为 100）。</summary>
    public List<ColorDecomposeRecipeComponent> Components { get; } = [];
}

/// <summary>
/// 目标色分解为现有耗材的混合配方，由 Lix 原样翻译〔Lix ColorDecomposeRecipe.cpp 全文件（不含 lookup_standard_recipe）〕。
/// 标准配色实测表（resources/filament_mixing/standard_color_recipes.json）构建期嵌入，内容与 Lix 逐字节相同。
/// 乘加不融合（各乘积分别舍入），照 Windows 构建（MSVC / clang-cl x64，SSE2，没有 FMA 指令）。
/// </summary>
internal static class ColorDecomposeRecipe
{
    private const string TableResource = "SlicerNet.Core.Mixed.standard_color_recipes.json";

    private readonly record struct LabColor(double L, double A, double B);

    private sealed record StandardRecipeEntry(
        string Source,
        List<string> ComponentHexes,
        List<int> Ratios,
        string MeasuredHex,
        LabColor MeasuredLab);

    private static readonly Lazy<List<StandardRecipeEntry>> Entries = new(LoadStandardEntries);

    private static double SrgbToLinear(double v)
    {
        v /= 255.0;
        return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
    }

    /// <summary>〔Lix ColorDecomposeRecipe.cpp <c>xyz_to_lab_component</c>〕参照构建：kappa * v + 16 融合。</summary>
    private static double XyzToLabComponent(double v)
    {
        const double Eps = 216.0 / 24389.0;
        const double Kappa = 24389.0 / 27.0;
        return v > Eps ? Math.Cbrt(v) : ((Kappa * v) + 16.0) / 116.0;
    }

    /// <summary>
    /// 〔Lix ColorDecomposeRecipe.cpp <c>rgb_to_lab</c>〕参照构建：三项和为 fma(c0, r, c1 * g) 再 fma(c2, b, ·)；
    /// L = fma(116, fy, -16)。
    /// </summary>
    private static LabColor RgbToLab(ColorDecomposeRgb rgb)
    {
        double r = SrgbToLinear(rgb.R);
        double g = SrgbToLinear(rgb.G);
        double b = SrgbToLinear(rgb.B);

        double x = ((0.4124564 * r) + (0.3575761 * g) + (0.1804375 * b)) / 0.95047;
        double y = (0.2126729 * r) + (0.7151522 * g) + (0.0721750 * b);
        double z = ((0.0193339 * r) + (0.1191920 * g) + (0.9503041 * b)) / 1.08883;

        double fx = XyzToLabComponent(x);
        double fy = XyzToLabComponent(y);
        double fz = XyzToLabComponent(z);

        return new LabColor((116.0 * fy) - 16.0, 500.0 * (fx - fy), 200.0 * (fy - fz));
    }

    private static string LabToSrgbHex(LabColor lab)
    {
        const double Xn = 0.95047, Zn = 1.08883;

        static double FInv(double t)
        {
            const double Eps = 216.0 / 24389.0;
            const double Kappa = 24389.0 / 27.0;
            double t3 = t * t * t;
            return t3 > Eps ? t3 : ((t * 116.0) - 16.0) / Kappa;
        }

        double fy = (lab.L + 16.0) / 116.0;
        double fx = (lab.A / 500.0) + fy;
        double fz = fy - (lab.B / 200.0);

        double bigX = Xn * FInv(fx);
        double bigY = FInv(fy);
        double bigZ = Zn * FInv(fz);

        double r = (3.2406 * bigX) - (1.5372 * bigY) - (0.4986 * bigZ);
        double g = (-0.9689 * bigX) + (1.8758 * bigY) + (0.0415 * bigZ);
        double b = (0.0557 * bigX) - (0.2040 * bigY) + (1.0570 * bigZ);

        static double Gamma(double c)
        {
            c = Math.Max(0.0, Math.Min(1.0, c));
            return c <= 0.0031308 ? 12.92 * c : (1.055 * Math.Pow(c, 1.0 / 2.4)) - 0.055;
        }

        static int U8(double c) => Math.Max(0, Math.Min(255, (int)CText.RoundHalfAway(Gamma(c) * 255.0)));

        return CText.HexRgb(U8(r), U8(g), U8(b));
    }

    /// <summary>〔Lix ColorDecomposeRecipe.cpp <c>delta_e76</c>〕pow(·, 2) 在参照构建中为平方，和不融合。</summary>
    private static double DeltaE76(LabColor a, LabColor b)
    {
        double dl = a.L - b.L;
        double da = a.A - b.A;
        double db = a.B - b.B;
        double s = (dl * dl) + (da * da);
        s += db * db;
        return Math.Sqrt(s);
    }

    private static bool MaterialMatches(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0)
        {
            return false;
        }

        return string.Equals(a, b, StringComparison.Ordinal)
            || string.Equals(a, b + " Basic", StringComparison.Ordinal)
            || string.Equals(b, a + " Basic", StringComparison.Ordinal);
    }

    private static List<int[]> RatioGrid(int n)
    {
        var output = new List<int[]>();
        if (n == 2)
        {
            for (int a = 20; a <= 80; a += 5)
            {
                output.Add([a, 100 - a]);
            }
        }
        else if (n == 3)
        {
            for (int a = 20; a <= 60; a += 5)
            {
                for (int b = 20; b <= 80 - a; b += 5)
                {
                    int c = 100 - a - b;
                    if (c >= 20)
                    {
                        output.Add([a, b, c]);
                    }
                }
            }
        }

        return output;
    }

    /// <summary>
    /// 〔Lix ColorDecomposeRecipe.cpp <c>load_standard_entries</c>〕只保留 <see cref="LookupMeasuredBlendColor"/> 用到的字段；
    /// 入选条件同原版（分量 ≥ 2、分量数 = 比例数、measured_rgb 非空；measured_lab 缺失时由 measured_rgb 换算，换算失败跳过）。
    /// </summary>
    private static List<StandardRecipeEntry> LoadStandardEntries()
    {
        var entries = new List<StandardRecipeEntry>();
        using Stream? stream = typeof(ColorDecomposeRecipe).Assembly.GetManifestResourceStream(TableResource);
        if (stream is null)
        {
            return entries;
        }

        using JsonDocument doc = JsonDocument.Parse(stream);
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("entries", out JsonElement items) || items.ValueKind != JsonValueKind.Array)
        {
            return entries;
        }

        foreach (JsonElement item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            string source = StringOr(item, "source");
            string measuredHex = StringOr(item, "measured_rgb");
            var hexes = new List<string>();
            var ratios = new List<int>();
            if (item.TryGetProperty("components", out JsonElement comps) && comps.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement comp in comps.EnumerateArray())
                {
                    if (comp.ValueKind == JsonValueKind.Object)
                    {
                        hexes.Add(StringOr(comp, "rgb"));
                    }
                }
            }

            if (item.TryGetProperty("ratios", out JsonElement rs) && rs.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement ratio in rs.EnumerateArray())
                {
                    if (ratio.ValueKind == JsonValueKind.Number && ratio.TryGetInt32(out int rv))
                    {
                        ratios.Add(rv);
                    }
                }
            }

            LabColor lab;
            if (item.TryGetProperty("measured_lab", out JsonElement ml) && ml.ValueKind == JsonValueKind.Array && ml.GetArrayLength() >= 3)
            {
                lab = new LabColor(ml[0].GetDouble(), ml[1].GetDouble(), ml[2].GetDouble());
            }
            else
            {
                if (!HexToRgb(measuredHex, out ColorDecomposeRgb measuredRgb))
                {
                    continue;
                }

                lab = RgbToLab(measuredRgb);
            }

            if (hexes.Count >= 2 && hexes.Count == ratios.Count && measuredHex.Length != 0)
            {
                entries.Add(new StandardRecipeEntry(source, hexes, ratios, measuredHex, lab));
            }
        }

        return entries;
    }

    private static string StringOr(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;

    /// <summary>〔Lix ColorDecomposeRecipe.cpp <c>evaluate_candidate</c>〕严格更优才替换（同分取先到者）。</summary>
    private static void EvaluateCandidate(
        ColorDecomposeRgb target,
        List<string> hexes,
        int[] ratios,
        List<uint> indices,
        ColorDecomposeRecipeMode mode,
        ref double bestScore,
        ColorDecomposeRecipeResult best)
    {
        string mixed = FilamentMixer.BlendColorMulti(hexes, ratios);
        if (!HexToRgb(mixed, out ColorDecomposeRgb mixedRgb))
        {
            return;
        }

        double score = DeltaE76(RgbToLab(target), RgbToLab(mixedRgb));
        if (score >= bestScore)
        {
            return;
        }

        bestScore = score;
        best.Valid = true;
        best.Mode = mode;
        best.MatchedColorHex = mixed;
        best.Components.Clear();
        for (int i = 0; i < hexes.Count; ++i)
        {
            best.Components.Add(new ColorDecomposeRecipeComponent(hexes[i], string.Empty, ratios[i], i < indices.Count ? indices[i] : 0));
        }
    }

    public static string RgbToHex(ColorDecomposeRgb rgb) => CText.HexRgb(rgb.R, rgb.G, rgb.B);

    /// <summary>
    /// 〔Lix ColorDecomposeRecipe.cpp <c>color_decompose_hex_to_rgb</c>〕UTF-8 字节长度 ≥ 7、首字符 '#'、sscanf "#%02x%02x%02x" 读满 3 个。
    /// </summary>
    public static bool HexToRgb(string hex, out ColorDecomposeRgb rgb)
    {
        ArgumentNullException.ThrowIfNull(hex);
        rgb = default;
        if (System.Text.Encoding.UTF8.GetByteCount(hex) < 7 || hex[0] != '#')
        {
            return false;
        }

        if (!CText.ScanHexTriplet(hex, out uint r, out uint g, out uint b))
        {
            return false;
        }

        rgb = new ColorDecomposeRgb(unchecked((byte)r), unchecked((byte)g), unchecked((byte)b));
        return true;
    }

    /// <summary>
    /// 由物理耗材两两、三三组合配出最接近目标色的配方〔Lix ColorDecomposeRecipe.cpp <c>recommend_from_physical_filaments</c>〕。
    /// 候选超过 8 个时按色差排序截断：这里用稳定排序，原版 std::sort 对色差相等者的次序未定义（U1 只有 4 个物理耗材，到不了此分支）。
    /// </summary>
    public static ColorDecomposeRecipeResult RecommendFromPhysicalFilaments(
        ColorDecomposeRgb target,
        IReadOnlyList<ColorDecomposePhysicalFilament> physicalFilaments,
        string preferredMaterialType)
    {
        ArgumentNullException.ThrowIfNull(physicalFilaments);
        ArgumentNullException.ThrowIfNull(preferredMaterialType);
        var candidates = new List<ColorDecomposePhysicalFilament>();
        foreach (ColorDecomposePhysicalFilament filament in physicalFilaments)
        {
            if (filament.IsMixed)
            {
                continue;
            }

            if (!HexToRgb(filament.ColorHex, out _))
            {
                continue;
            }

            if (preferredMaterialType.Length == 0 || MaterialMatches(filament.Type, preferredMaterialType))
            {
                candidates.Add(filament);
            }
        }

        // 材料匹配的候选中已有与目标完全同色者：直接返回 100%（下游拒绝单分量结果，即不新建混色槽）。
        string targetHex = RgbToHex(target);
        foreach (ColorDecomposePhysicalFilament cand in candidates)
        {
            if (!HexToRgb(cand.ColorHex, out ColorDecomposeRgb candRgb))
            {
                continue;
            }

            if (string.Equals(RgbToHex(candRgb), targetHex, StringComparison.Ordinal))
            {
                var exact = new ColorDecomposeRecipeResult
                {
                    Valid = true,
                    Mode = ColorDecomposeRecipeMode.MaterialList,
                    MatchedColorHex = cand.ColorHex,
                };
                exact.Components.Add(new ColorDecomposeRecipeComponent(cand.ColorHex, string.Empty, 100, cand.FilamentIndex));
                return exact;
            }
        }

        if (candidates.Count < 2)
        {
            candidates = [.. physicalFilaments];
        }

        candidates.RemoveAll(f => f.IsMixed || !HexToRgb(f.ColorHex, out _));

        const int MaxCandidates = 8;
        if (candidates.Count > MaxCandidates)
        {
            LabColor targetLab = RgbToLab(target);
            ColorDecomposePhysicalFilament[] arr = [.. candidates];
            StableSort.Sort<ColorDecomposePhysicalFilament>(arr, Comparer<ColorDecomposePhysicalFilament>.Create((a, b) =>
            {
                HexToRgb(a.ColorHex, out ColorDecomposeRgb rgbA);
                HexToRgb(b.ColorHex, out ColorDecomposeRgb rgbB);
                return DeltaE76(targetLab, RgbToLab(rgbA)).CompareTo(DeltaE76(targetLab, RgbToLab(rgbB)));
            }));
            candidates = [.. arr.AsSpan(0, MaxCandidates)];
        }

        var best = new ColorDecomposeRecipeResult();
        double bestScore = double.MaxValue;
        List<int[]> grid2 = RatioGrid(2);
        List<int[]> grid3 = RatioGrid(3);
        for (int i = 0; i < candidates.Count; ++i)
        {
            for (int j = i + 1; j < candidates.Count; ++j)
            {
                List<string> hexes = [candidates[i].ColorHex, candidates[j].ColorHex];
                List<uint> indices = [candidates[i].FilamentIndex, candidates[j].FilamentIndex];
                foreach (int[] ratios in grid2)
                {
                    EvaluateCandidate(target, hexes, ratios, indices, ColorDecomposeRecipeMode.MaterialList, ref bestScore, best);
                }

                for (int k = j + 1; k < candidates.Count; ++k)
                {
                    List<string> hexes3 = [candidates[i].ColorHex, candidates[j].ColorHex, candidates[k].ColorHex];
                    List<uint> indices3 = [candidates[i].FilamentIndex, candidates[j].FilamentIndex, candidates[k].FilamentIndex];
                    foreach (int[] ratios in grid3)
                    {
                        EvaluateCandidate(target, hexes3, ratios, indices3, ColorDecomposeRecipeMode.MaterialList, ref bestScore, best);
                    }
                }
            }
        }

        return best;
    }

    private sealed class Anchor(List<int> ratios, LabColor lab, string hex)
    {
        public List<int> Ratios { get; } = ratios;

        public LabColor Lab { get; } = lab;

        public string Hex { get; } = hex;
    }

    private static int ComparePairs((string Hex, int Ratio) a, (string Hex, int Ratio) b)
    {
        int c = string.CompareOrdinal(a.Hex, b.Hex);
        return c != 0 ? c : a.Ratio.CompareTo(b.Ratio);
    }

    /// <summary>
    /// 标准配色实测表中查混合色〔Lix ColorDecomposeRecipe.cpp <c>lookup_measured_blend_color</c>〕：
    /// 分量集合相同且比例完全相同时返回实测色；否则二色按比例线性插值、多色取最近 3 个锚点反距离加权（Lab 空间）；查不到返回空串。
    /// 二色锚点排序用稳定排序（原版 std::sort 对比例相同的锚点次序未定义），多色最近 3 点按 MSVC STL partial_sort 原算法选取（<see cref="MsvcStl.PartialSort{T}"/>）。
    /// 由 <see cref="RecommendFromPhysicalFilaments"/> 调用时比例都取自 5% 网格，而表中各集合覆盖整张网格，只会走“完全相同”分支。
    /// </summary>
    public static string LookupMeasuredBlendColor(IReadOnlyList<string> componentHexes, IReadOnlyList<int> ratios)
    {
        ArgumentNullException.ThrowIfNull(componentHexes);
        ArgumentNullException.ThrowIfNull(ratios);
        if (componentHexes.Count < 2 || componentHexes.Count != ratios.Count)
        {
            return string.Empty;
        }

        static string NormalizeHex(string hex) => HexToRgb(hex, out ColorDecomposeRgb rgb) ? RgbToHex(rgb) : string.Empty;

        // 第 1 步：按 (色, 比例) 排序规范化输入，与调用方的分量顺序无关。
        int n = componentHexes.Count;
        var inPairs = new (string Hex, int Ratio)[n];
        for (int i = 0; i < n; ++i)
        {
            string nh = NormalizeHex(componentHexes[i]);
            if (nh.Length == 0)
            {
                return string.Empty;
            }

            inPairs[i] = (nh, ratios[i]);
        }

        StableSort.Sort<(string Hex, int Ratio)>(inPairs, Comparer<(string Hex, int Ratio)>.Create(ComparePairs));
        var inHexes = new string[n];
        var inRatios = new int[n];
        for (int i = 0; i < n; ++i)
        {
            inHexes[i] = inPairs[i].Hex;
            inRatios[i] = inPairs[i].Ratio;
        }

        // 比例归一到和为 100（调用方可能给任意权重）。
        {
            int sum = 0;
            foreach (int r in inRatios)
            {
                sum += r;
            }

            if (sum > 0 && sum != 100)
            {
                int newSum = 0;
                for (int i = 0; i < inRatios.Length; ++i)
                {
                    inRatios[i] = (int)CText.RoundHalfAway((double)inRatios[i] * 100.0 / (double)sum);
                    newSum += inRatios[i];
                }

                if (newSum != 100)
                {
                    int maxIdx = 0;
                    for (int i = 1; i < inRatios.Length; ++i)
                    {
                        if (inRatios[i] > inRatios[maxIdx])
                        {
                            maxIdx = i;
                        }
                    }

                    inRatios[maxIdx] += 100 - newSum;
                }
            }
        }

        // 比例超出实测范围时交回多项式模型。
        {
            bool outOfRange = false;
            if (n == 2)
            {
                foreach (int r in inRatios)
                {
                    if (r < 20 || r > 80)
                    {
                        outOfRange = true;
                        break;
                    }
                }
            }
            else
            {
                foreach (int r in inRatios)
                {
                    if (r < 20)
                    {
                        outOfRange = true;
                        break;
                    }
                }
            }

            if (outOfRange)
            {
                return string.Empty;
            }
        }

        // 第 2 步：收集分量集合相同的锚点，先试完全相同。
        var anchors = new List<Anchor>();
        foreach (StandardRecipeEntry entry in Entries.Value)
        {
            if (!string.Equals(entry.Source, "measured", StringComparison.Ordinal) && !string.Equals(entry.Source, "interpolated", StringComparison.Ordinal))
            {
                continue;
            }

            if (entry.ComponentHexes.Count != n)
            {
                continue;
            }

            var ePairs = new (string Hex, int Ratio)[n];
            for (int i = 0; i < n; ++i)
            {
                ePairs[i] = (NormalizeHex(entry.ComponentHexes[i]), entry.Ratios[i]);
            }

            StableSort.Sort<(string Hex, int Ratio)>(ePairs, Comparer<(string Hex, int Ratio)>.Create(ComparePairs));
            bool sameSet = true;
            for (int i = 0; i < n; ++i)
            {
                if (!string.Equals(ePairs[i].Hex, inHexes[i], StringComparison.Ordinal))
                {
                    sameSet = false;
                    break;
                }
            }

            if (!sameSet)
            {
                continue;
            }

            var aRatios = new List<int>(n);
            foreach ((string _, int ratio) in ePairs)
            {
                aRatios.Add(ratio);
            }

            bool equal = true;
            for (int i = 0; i < n; ++i)
            {
                if (aRatios[i] != inRatios[i])
                {
                    equal = false;
                    break;
                }
            }

            if (equal)
            {
                return entry.MeasuredHex;
            }

            anchors.Add(new Anchor(aRatios, entry.MeasuredLab, entry.MeasuredHex));
        }

        if (anchors.Count < 2)
        {
            return string.Empty;
        }

        // 第 3 步：Lab 空间插值。
        if (n == 2)
        {
            Anchor[] sorted = [.. anchors];
            StableSort.Sort<Anchor>(sorted, Comparer<Anchor>.Create((a, b) => a.Ratios[0].CompareTo(b.Ratios[0])));
            double x = inRatios[0];
            int lo = 0;
            while (lo + 2 < sorted.Length && (double)sorted[lo + 1].Ratios[0] <= x)
            {
                ++lo;
            }

            Anchor a0 = sorted[lo];
            Anchor a1 = sorted[lo + 1];
            double span = a1.Ratios[0] - a0.Ratios[0];
            double t = span > 0.0 ? (x - a0.Ratios[0]) / span : 0.0;
            return LabToSrgbHex(new LabColor(
                (t * (a1.Lab.L - a0.Lab.L)) + a0.Lab.L,
                (t * (a1.Lab.A - a0.Lab.A)) + a0.Lab.A,
                (t * (a1.Lab.B - a0.Lab.B)) + a0.Lab.B));
        }

        // 多色：(ratio[0], ratio[1]) 平面上最近 3 个锚点，p = 2 反距离加权。
        double ra = inRatios[0];
        double rb = inRatios[1];
        var dists = new List<(double D, Anchor A)>(anchors.Count);
        foreach (Anchor a in anchors)
        {
            double dx = ra - a.Ratios[0];
            double dy = rb - a.Ratios[1];
            double sq = (dx * dx) + (dy * dy);
            if (sq == 0.0)
            {
                return a.Hex;
            }

            dists.Add((Math.Sqrt(sq), a));
        }

        int k = Math.Min(3, dists.Count);
        MsvcStl.PartialSort(CollectionsMarshal.AsSpan(dists), k, static (a, b) => a.D < b.D);
        double numL = 0.0, numA = 0.0, numB = 0.0, den = 0.0;
        for (int j = 0; j < k; ++j)
        {
            double w = 1.0 / (dists[j].D * dists[j].D);
            numL += w * dists[j].A.Lab.L;
            numA += w * dists[j].A.Lab.A;
            numB += w * dists[j].A.Lab.B;
            den += w;
        }

        return LabToSrgbHex(new LabColor(numL / den, numA / den, numB / den));
    }
}
