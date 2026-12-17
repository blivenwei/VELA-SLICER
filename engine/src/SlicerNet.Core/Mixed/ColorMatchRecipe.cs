using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Collections;

namespace SlicerNet.Core.Mixed;

/// <summary>
/// 匹配模式求得的配方〔Snapmaker Orca 2.4.1 MixedColorMatchHelpers.hpp 86–98 <c>MixedColorMatchRecipeResult</c>〕。
/// 二色时 <see cref="GradientComponentIds"/> 为空，比例为 A 占 100 − <see cref="MixBPercent"/>；三色时为 ID 升序的三个耗材与各自权重。
/// </summary>
internal sealed class ColorMatchRecipeResult
{
    public bool Valid { get; set; }

    public uint ComponentA { get; set; } = 1;

    public uint ComponentB { get; set; } = 2;

    public int MixBPercent { get; set; } = 50;

    public string GradientComponentIds { get; set; } = string.Empty;

    public string GradientComponentWeights { get; set; } = string.Empty;

    public ColorDecomposeRgb PreviewColor { get; set; } = new(0x26, 0xA6, 0x9A);

    public double DeltaE { get; set; } = double.PositiveInfinity;

    internal ColorMatchRecipeResult Clone() => (ColorMatchRecipeResult)MemberwiseClone();

    /// <summary>
    /// 各物理耗材的权重（下标 0 起）〔MixedColorMatchHelpers.cpp 116–140 <c>expand_color_match_recipe_weights</c>；
    /// 本类求出的三色权重本就规范，不再走 <c>normalize_color_match_weights</c>〕。
    /// </summary>
    public int[] ExpandWeights(int numPhysical)
    {
        var weights = new int[numPhysical];
        if (!Valid || numPhysical == 0)
        {
            return weights;
        }

        if (GradientComponentIds.Length != 0)
        {
            List<uint> ids = MixedFilamentManager.DecodeGradientComponentIds(GradientComponentIds);
            string[] raw = GradientComponentWeights.Split('/');
            for (int i = 0; i < ids.Count && i < raw.Length; ++i)
            {
                if (ids[i] >= 1 && ids[i] <= numPhysical)
                {
                    weights[ids[i] - 1] = int.Parse(raw[i], CultureInfo.InvariantCulture);
                }
            }

            return weights;
        }

        int mixB = Math.Clamp(MixBPercent, 0, 100);
        if (ComponentA >= 1 && ComponentA <= numPhysical)
        {
            weights[ComponentA - 1] = Math.Max(0, 100 - mixB);
        }

        if (ComponentB >= 1 && ComponentB <= numPhysical)
        {
            weights[ComponentB - 1] = Math.Max(0, mixB);
        }

        return weights;
    }
}

/// <summary>
/// 匹配模式按目标色求配方，由官方 Snapmaker Orca 2.4.1 原样翻译（D-MIX-007）：
/// MixedColorMatchHelpers.cpp 188–199 <c>build_compatibility_matrix</c>、272–361（查找表、CIELab、ΔE00 包装）、363–619
/// <c>build_best_color_match_recipe</c>；颜色空间 ColorSpaceConvert.cpp 22–31、79–111、142–209；两色混合 MixedGradientSelector.cpp 6–24，
/// 多色混合 MixedFilamentColorMapPanel.cpp 9–51；材料兼容 MixedColorMatchHelpers.cpp 1030–1255 与 resources/profiles/Snapmaker/filament/filament_compatibility.json。
/// float / double 的取舍逐句照原版；<c>std::priority_queue</c> 的出入堆次序照 MSVC STL（同色差时次序决定谁先占位）。
/// </summary>
internal static class ColorMatchRecipe
{
    private static readonly ColorDecomposeRgb Fallback = new(0x26, 0xA6, 0x9A);

    private readonly record struct Lab(double L, double A, double B);

    // ---- 颜色空间（ColorSpaceConvert.cpp） ----

    private static double PivotRgb(double n) => (n > 0.04045 ? Math.Pow((n + 0.055) / 1.055, 2.4) : n / 12.92) * 100.0;

    private static double PivotXyz(double n)
    {
        double i = Math.Cbrt(n);
        return n > 0.008856 ? i : (7.787 * n) + (16.0 / 116.0);
    }

    /// <summary><c>RGB2Lab</c>：输入 [0, 1]。</summary>
    private static (float L, float A, float B) Rgb2Lab(float r, float g, float b)
    {
        r = (float)PivotRgb(r);
        g = (float)PivotRgb(g);
        b = (float)PivotRgb(b);
        float x = (0.412453f * r) + (0.357580f * g) + (0.180423f * b);
        float y = (0.212671f * r) + (0.715160f * g) + (0.072169f * b);
        float z = (0.019334f * r) + (0.119193f * g) + (0.950227f * b);

        double px = PivotXyz(x / 95.047);
        double py = PivotXyz(y / 100.000);
        double pz = PivotXyz(z / 108.883);
        return ((float)((116.0 * py) - 16.0), (float)(500.0 * (px - py)), (float)(200.0 * (py - pz)));
    }

    private static double Rad2Deg(float rad) => 360.0 * rad / (2.0 * Math.PI);

    private static double Deg2Rad(float deg) => 2.0 * Math.PI * deg / 360.0;

    /// <summary>
    /// <c>DeltaE00</c>：变量为 float，<c>std::pow</c>(float, int) 升为 double；<c>std::atan2</c> 与 <c>std::sqrt(c1p * c2p)</c> 取 float 重载；
    /// 两个角度换算 lambda 的形参是 float（传入的 double 先截为 float）。
    /// </summary>
    internal static float DeltaE00(float l1, float a1, float b1, float l2, float a2, float b2)
    {
        float avgL = (float)((l1 + l2) / 2.0);
        float c1 = (float)Math.Sqrt(Math.Pow(a1, 2) + Math.Pow(b1, 2));
        float c2 = (float)Math.Sqrt(Math.Pow(a2, 2) + Math.Pow(b2, 2));
        float avgC = (float)((c1 + c2) / 2.0);
        float g = (float)((1.0 - Math.Sqrt(Math.Pow(avgC, 7) / (Math.Pow(avgC, 7) + Math.Pow(25.0, 7)))) / 2.0);

        float a1p = (float)(a1 * (1.0 + g));
        float a2p = (float)(a2 * (1.0 + g));

        float c1p = (float)Math.Sqrt(Math.Pow(a1p, 2) + Math.Pow(b1, 2));
        float c2p = (float)Math.Sqrt(Math.Pow(a2p, 2) + Math.Pow(b2, 2));

        float avgCp = (float)((c1p + c2p) / 2.0);

        float h1p = (float)Rad2Deg(MathF.Atan2(b1, a1p));
        if (h1p < 0.0)
        {
            h1p = (float)(h1p + 360.0);
        }

        float h2p = (float)Rad2Deg(MathF.Atan2(b2, a2p));
        if (h2p < 0.0)
        {
            h2p = h2p + 360;
        }

        float avghp = MathF.Abs(h1p - h2p) > 180.0 ? (float)((h1p + h2p + 360.0) / 2.0) : (float)((h1p + h2p) / 2.0);

        float t = (float)(1.0 - (0.17 * Math.Cos(Deg2Rad((float)(avghp - 30.0)))) + (0.24 * Math.Cos(Deg2Rad((float)(2.0 * avghp))))
            + (0.32 * Math.Cos(Deg2Rad((float)((3.0 * avghp) + 6.0)))) - (0.2 * Math.Cos(Deg2Rad((float)((4.0 * avghp) - 63.0)))));

        float deltahp = h2p - h1p;
        if (MathF.Abs(deltahp) > 180.0)
        {
            if (h2p <= h1p)
            {
                deltahp = (float)(deltahp + 360.0);
            }
            else
            {
                deltahp = (float)(deltahp - 360.0);
            }
        }

        float deltalp = l2 - l1;
        float deltacp = c2p - c1p;

        deltahp = (float)(2.0 * MathF.Sqrt(c1p * c2p) * Math.Sin(Deg2Rad(deltahp) / 2.0));

        float sl = (float)(1.0 + (0.015 * Math.Pow(avgL - 50.0, 2) / Math.Sqrt(20.0 + Math.Pow(avgL - 50.0, 2))));
        float sc = (float)(1.0 + (0.045 * avgCp));
        float sh = (float)(1.0 + (0.015 * avgCp * t));

        float deltaro = (float)(30.0 * Math.Exp(-Math.Pow((avghp - 275.0) / 25.0, 2)));
        float rc = (float)(2.0 * Math.Sqrt(Math.Pow(avgCp, 7) / (Math.Pow(avgCp, 7) + Math.Pow(25.0, 7))));
        float rt = (float)(-rc * Math.Sin(2.0 * Deg2Rad(deltaro)));

        const float kl = 1, kc = 1, kh = 1;
        float lTerm = deltalp / (kl * sl);
        float cTerm = deltacp / (kc * sc);
        float hTerm = deltahp / (kh * sh);
        float cross = rt * cTerm * hTerm;
        return (float)Math.Sqrt(Math.Pow(lTerm, 2) + Math.Pow(cTerm, 2) + Math.Pow(hTerm, 2) + cross);
    }

    /// <summary><c>sRGB_to_CIELab</c>：先以 double 除 255 再截为 float。</summary>
    private static Lab ToLab(ColorDecomposeRgb c)
    {
        (float l, float a, float b) = Rgb2Lab((float)(c.R / 255.0), (float)(c.G / 255.0), (float)(c.B / 255.0));
        return new Lab(l, a, b);
    }

    private static double DeltaELab(Lab x, Lab y) =>
        DeltaE00((float)x.L, (float)x.A, (float)x.B, (float)y.L, (float)y.A, (float)y.B);

    /// <summary><c>color_delta_e00</c>：以 float 除 255。</summary>
    internal static double ColorDeltaE00(ColorDecomposeRgb lhs, ColorDecomposeRgb rhs)
    {
        (float ll, float la, float lb) = Rgb2Lab(lhs.R / 255f, lhs.G / 255f, lhs.B / 255f);
        (float rl, float ra, float rb) = Rgb2Lab(rhs.R / 255f, rhs.G / 255f, rhs.B / 255f);
        return DeltaE00(ll, la, lb, rl, ra, rb);
    }

    // ---- 混合 ----

    /// <summary><c>blend_pair_filament_mixer</c>：t 夹到 [0, 1]。</summary>
    internal static ColorDecomposeRgb BlendPair(ColorDecomposeRgb left, ColorDecomposeRgb right, float t)
    {
        (byte r, byte g, byte b) = FilamentMixer.Lerp(left.R, left.G, left.B, right.R, right.G, right.B, Math.Clamp(t, 0f, 1f), MixerDotRounding.Standalone);
        return new ColorDecomposeRgb(r, g, b);
    }

    /// <summary><c>blend_multi_filament_mixer</c>：按给定次序逐个累加混合。</summary>
    internal static ColorDecomposeRgb BlendMulti(IReadOnlyList<ColorDecomposeRgb> colors, IReadOnlyList<double> weights)
    {
        if (colors.Count == 0 || weights.Count == 0)
        {
            return Fallback;
        }

        byte r = 0, g = 0, b = 0;
        double accumulated = 0.0;
        bool hasColor = false;
        for (int i = 0; i < colors.Count && i < weights.Count; ++i)
        {
            double weight = Math.Max(0.0, weights[i]);
            if (weight <= 0.0)
            {
                continue;
            }

            ColorDecomposeRgb c = colors[i];
            if (!hasColor)
            {
                (r, g, b) = (c.R, c.G, c.B);
                accumulated = weight;
                hasColor = true;
                continue;
            }

            double newTotal = accumulated + weight;
            if (newTotal <= 0.0)
            {
                continue;
            }

            float t = (float)(weight / newTotal);
            (r, g, b) = FilamentMixer.Lerp(r, g, b, c.R, c.G, c.B, t, MixerDotRounding.Standalone);
            accumulated = newTotal;
        }

        return hasColor ? new ColorDecomposeRgb(r, g, b) : Fallback;
    }

    /// <summary><c>blend_weighted_lab_accurate</c>：按耗材号升序累加混合后转 CIELab（调用方的三个号已升序）。</summary>
    private static Lab BlendWeightedLab(ColorDecomposeRgb[] palette, uint a, uint b, uint c, int wa, int wb, int wc) =>
        ToLab(BlendMulti([palette[(int)a - 1], palette[(int)b - 1], palette[(int)c - 1]], [Math.Max(0, wa), Math.Max(0, wb), Math.Max(0, wc)]));

    // ---- 材料兼容（MixedColorMatchHelpers.cpp 1030–1255） ----

    private enum Category
    {
        Pla,
        Petg,
        Tpu,
        Pet,
        Abs,
        Asa,
        Pc,
        Pa,
        Support,
        Unknown,
    }

    private static readonly Dictionary<string, Category> TypeCategory = new(StringComparer.Ordinal)
    {
        ["PLA"] = Category.Pla, ["PLA-CF"] = Category.Pla,
        ["ABS"] = Category.Abs,
        ["ASA"] = Category.Asa,
        ["PETG"] = Category.Petg, ["PETG-CF"] = Category.Petg, ["PCTG"] = Category.Petg,
        ["TPU"] = Category.Tpu,
        ["PET"] = Category.Pet,
        ["PA"] = Category.Pa, ["PA-CF"] = Category.Pa,
        ["PC"] = Category.Pc,
        ["BVOH"] = Category.Support, ["PVA"] = Category.Support,
    };

    /// <summary>filament_compatibility.json 的 compatibility 表（按两向写入）；各类与自身兼容。</summary>
    private static readonly bool[,] CategoryCompatible = BuildCategoryTable();

    private static bool[,] BuildCategoryTable()
    {
        var m = new bool[(int)Category.Unknown + 1, (int)Category.Unknown + 1];
        for (int i = 0; i < (int)Category.Unknown; ++i)
        {
            m[i, i] = true;
        }

        (Category, Category[])[] json =
        [
            (Category.Pla, [Category.Pc]),
            (Category.Petg, [Category.Tpu, Category.Pet, Category.Abs, Category.Asa, Category.Pc]),
            (Category.Tpu, [Category.Petg, Category.Pet]),
            (Category.Pet, [Category.Petg, Category.Tpu, Category.Abs, Category.Asa, Category.Pc]),
            (Category.Abs, [Category.Petg, Category.Pet, Category.Asa, Category.Pc, Category.Pa]),
            (Category.Asa, [Category.Petg, Category.Pet, Category.Abs, Category.Pc, Category.Pa]),
            (Category.Pc, [Category.Pla, Category.Petg, Category.Pet, Category.Abs, Category.Asa, Category.Pa]),
            (Category.Pa, [Category.Abs, Category.Asa, Category.Pc]),
            (Category.Support, []),
        ];
        foreach ((Category a, Category[] partners) in json)
        {
            foreach (Category b in partners)
            {
                m[(int)a, (int)b] = true;
                m[(int)b, (int)a] = true;
            }
        }

        return m;
    }

    /// <summary><c>normalize_filament_type</c> + <c>get_filament_category</c>：去首尾空白（空格、\t、\r、\n）、ASCII 转大写后查表。</summary>
    private static Category CategoryOf(string type)
    {
        string s = type;
        int start = s.AsSpan().IndexOfAnyExcept(" \t\r\n");
        int end = s.AsSpan().LastIndexOfAnyExcept(" \t\r\n");
        if (start >= 0 && end >= 0)
        {
            s = s.Substring(start, end - start + 1);
        }

        var upper = new char[s.Length];
        for (int i = 0; i < s.Length; ++i)
        {
            char ch = s[i];
            upper[i] = ch is >= 'a' and <= 'z' ? (char)(ch - 32) : ch;
        }

        return TypeCategory.TryGetValue(new string(upper), out Category c) ? c : Category.Unknown;
    }

    /// <summary>
    /// <c>is_filament_compatible</c>（两个 0 起下标）：类型取不到（<paramref name="types"/> 为 null、越界或该项为 null，即原版找不到预设或没有类型选项）者跳过；
    /// 任一为未知类别（含空串）即不兼容；余下同类或两两兼容才兼容。
    /// </summary>
    private static bool PairCompatible(IReadOnlyList<string?>? types, int i, int j)
    {
        var resolved = new List<Category>(2);
        foreach (int id in (int[])[i, j])
        {
            if (types is null || id >= types.Count || types[id] is not { } type)
            {
                continue;
            }

            resolved.Add(CategoryOf(type));
        }

        foreach (Category c in resolved)
        {
            if (c == Category.Unknown)
            {
                return false;
            }
        }

        return resolved.Count <= 1 || resolved[0] == resolved[1] || CategoryCompatible[(int)resolved[0], (int)resolved[1]];
    }

    // ---- MSVC std::priority_queue（push_heap / pop_heap 的空位下沉写法） ----

    private sealed class MsvcMaxHeap<T>(Comparison<T> less)
    {
        private readonly List<T> items = [];

        public int Count => items.Count;

        public T Top => items[0];

        public void Push(T value)
        {
            items.Add(value);
            PushByIndex(items.Count - 1, 0, value);
        }

        public void Pop()
        {
            int count = items.Count;
            if (count >= 2)
            {
                T val = items[count - 1];
                items[count - 1] = items[0];
                int bottom = count - 1;
                int hole = 0, idx = 0;
                int maxNonLeaf = (bottom - 1) >> 1;
                while (idx < maxNonLeaf)
                {
                    idx = (2 * idx) + 2;
                    if (less(items[idx], items[idx - 1]) < 0)
                    {
                        --idx;
                    }

                    items[hole] = items[idx];
                    hole = idx;
                }

                if (idx == maxNonLeaf && bottom % 2 == 0)
                {
                    items[hole] = items[bottom - 1];
                    hole = bottom - 1;
                }

                PushByIndex(hole, 0, val);
            }

            items.RemoveAt(count - 1);
        }

        private void PushByIndex(int hole, int top, T val)
        {
            for (int idx = (hole - 1) >> 1; top < hole && less(items[idx], val) < 0; idx = (hole - 1) >> 1)
            {
                items[hole] = items[idx];
                hole = idx;
            }

            items[hole] = val;
        }
    }

    private static string EncodeWeights(int wa, int wb, int wc) =>
        string.Create(CultureInfo.InvariantCulture, $"{wa}/{wb}/{wc}");

    /// <summary><c>std::lround(100.0 * wb / (wa + wb))</c>（非负，半数远离零）。</summary>
    private static int RoundedMixB(int wa, int wb)
    {
        if (wa + wb <= 0)
        {
            return 50;
        }

        double v = 100.0 * wb / (wa + wb);
        double floor = Math.Floor(v);
        return (int)(v - floor >= 0.5 ? floor + 1 : floor);
    }

    /// <summary>
    /// <c>build_best_color_match_recipe</c>（max_component_percent = 100、check_compatible = true，即匹配面板的调用）。
    /// <paramref name="physicalColors"/> 中解析不了的颜色照 <c>parse_mixed_color</c> 取 #26A69A；<paramref name="filamentTypes"/> 为各槽 filament_type，
    /// 取不到的槽为 null 或不给（跳过，不参与兼容判断）。
    /// </summary>
    public static ColorMatchRecipeResult BuildBest(IReadOnlyList<string> physicalColors, IReadOnlyList<string?>? filamentTypes, ColorDecomposeRgb target, int minComponentPercent)
    {
        ArgumentNullException.ThrowIfNull(physicalColors);
        const int MaxComponentPercent = 100;
        var best = new ColorMatchRecipeResult();
        if (physicalColors.Count < 2)
        {
            return best;
        }

        // Step 1
        int n = physicalColors.Count;
        var palette = new ColorDecomposeRgb[n];
        var paletteLab = new Lab[n];
        for (int i = 0; i < n; ++i)
        {
            palette[i] = ColorDecomposeRecipe.HexToRgb(physicalColors[i], out ColorDecomposeRgb c) ? c : Fallback;
            paletteLab[i] = ToLab(palette[i]);
        }

        Lab targetLab = ToLab(target);
        int loopMinWeight = Math.Max(1, Math.Clamp(minComponentPercent, 0, 50));

        var compat = new bool[n, n];
        for (int i = 0; i < n; ++i)
        {
            compat[i, i] = true;
            for (int j = i + 1; j < n; ++j)
            {
                compat[i, j] = compat[j, i] = PairCompatible(filamentTypes, i, j);
            }
        }

        // Step 2：二色查找表 lut[a][b - a][pct]
        var lut = new Lab[n][][];
        for (int a = 0; a < n; ++a)
        {
            lut[a] = new Lab[n - a][];
            for (int b = a; b < n; ++b)
            {
                var row = new Lab[101];
                for (int pct = 0; pct <= 100; ++pct)
                {
                    row[pct] = ToLab(BlendPair(palette[a], palette[b], pct / 100f));
                }

                lut[a][b - a] = row;
            }
        }

        void UpdateBestPair(uint a, uint b, int pct, double de)
        {
            if (!best.Valid || de + 1e-6 < best.DeltaE)
            {
                best.Valid = true;
                best.ComponentA = a;
                best.ComponentB = b;
                best.MixBPercent = pct;
                best.PreviewColor = BlendPair(palette[a - 1], palette[b - 1], pct / 100f);
                best.DeltaE = de;
                best.GradientComponentIds = string.Empty;
                best.GradientComponentWeights = string.Empty;
            }
        }

        // Step 3：二色粗扫（步长 5%），留色差最小的 30 个
        const int CoarseStep = 5;
        const int TopCoarse = 30;
        var heap = new MsvcMaxHeap<(double De, uint A, uint B, int Pct)>((x, y) => x.De < y.De ? -1 : 0);
        for (int a = 0; a < n; ++a)
        {
            for (int b = a + 1; b < n; ++b)
            {
                if (!compat[a, b])
                {
                    continue;
                }

                for (int pct = Math.Max(loopMinWeight, 100 - MaxComponentPercent); pct <= Math.Min(100 - loopMinWeight, MaxComponentPercent); pct += CoarseStep)
                {
                    double de = DeltaELab(targetLab, lut[a][b - a][pct]);
                    UpdateBestPair((uint)(a + 1), (uint)(b + 1), pct, de);
                    if (heap.Count < TopCoarse)
                    {
                        heap.Push((de, (uint)(a + 1), (uint)(b + 1), pct));
                    }
                    else if (de < heap.Top.De)
                    {
                        heap.Pop();
                        heap.Push((de, (uint)(a + 1), (uint)(b + 1), pct));
                    }
                }
            }
        }

        // Step 4：二色细搜（步长 1%）
        while (heap.Count > 0)
        {
            (_, uint a, uint b, int coarsePct) = heap.Top;
            heap.Pop();
            int fineMin = Math.Max(Math.Max(loopMinWeight, 100 - MaxComponentPercent), coarsePct - CoarseStep + 1);
            int fineMax = Math.Min(Math.Min(100 - loopMinWeight, MaxComponentPercent), coarsePct + CoarseStep - 1);
            for (int pct = fineMin; pct <= fineMax; ++pct)
            {
                if ((pct - loopMinWeight) % CoarseStep == 0)
                {
                    continue;
                }

                UpdateBestPair(a, b, pct, DeltaELab(targetLab, lut[a - 1][b - a][pct]));
            }
        }

        ColorMatchRecipeResult bestPair = best.Clone();

        // Step 5
        if (bestPair.Valid && bestPair.DeltaE <= 0.5)
        {
            return bestPair;
        }

        // Step 6：按单色色差取前 8 个为候选
        var ranked = new List<(double De, uint Id)>(n);
        for (int i = 0; i < n; ++i)
        {
            ranked.Add((DeltaELab(targetLab, paletteLab[i]), (uint)(i + 1)));
        }

        StableSort.Sort(ranked, Comparer<(double De, uint Id)>.Create((x, y) => x.De != y.De ? x.De.CompareTo(y.De) : x.Id.CompareTo(y.Id)));
        int poolSize = Math.Min(n, 8);
        var pool = new List<uint>(poolSize);
        for (int i = 0; i < poolSize; ++i)
        {
            pool.Add(ranked[i].Id);
        }

        if (pool.Count < 3)
        {
            return best;
        }

        StableSort.Sort(pool);

        void UpdateBestTriple(uint a, uint b, uint c, int wa, int wb, int wc, double de)
        {
            if (!best.Valid || de + 1e-6 < best.DeltaE)
            {
                best.Valid = true;
                best.ComponentA = a;
                best.ComponentB = b;
                best.MixBPercent = RoundedMixB(wa, wb);
                best.GradientComponentIds = MixedFilamentManager.EncodeGradientComponentIds([a, b, c]);
                best.GradientComponentWeights = EncodeWeights(wa, wb, wc);
                best.PreviewColor = BlendMulti([palette[a - 1], palette[b - 1], palette[c - 1]], [wa, wb, wc]);
                best.DeltaE = de;
            }
        }

        // Step 7：三色粗扫（步长 10%），留 20 个
        const int TripleCoarseStep = 10;
        const int TopTriple = 20;
        var tripleHeap = new MsvcMaxHeap<(double De, uint A, uint B, uint C, int Wa, int Wb)>((x, y) => x.De < y.De ? -1 : 0);
        for (int fi = 0; fi + 2 < pool.Count; ++fi)
        {
            for (int fj = fi + 1; fj + 1 < pool.Count; ++fj)
            {
                for (int fk = fj + 1; fk < pool.Count; ++fk)
                {
                    uint a = pool[fi], b = pool[fj], c = pool[fk];
                    if (!compat[a - 1, b - 1] || !compat[b - 1, c - 1] || !compat[a - 1, c - 1])
                    {
                        continue;
                    }

                    for (int wa = loopMinWeight; wa <= Math.Min(100 - (2 * loopMinWeight), MaxComponentPercent); wa += TripleCoarseStep)
                    {
                        for (int wb = loopMinWeight; wb <= Math.Min(100 - wa - loopMinWeight, MaxComponentPercent); wb += TripleCoarseStep)
                        {
                            int wc = 100 - wa - wb;
                            if (wc < loopMinWeight || wc > MaxComponentPercent)
                            {
                                continue;
                            }

                            double de = DeltaELab(targetLab, BlendWeightedLab(palette, a, b, c, wa, wb, wc));
                            UpdateBestTriple(a, b, c, wa, wb, wc, de);
                            if (tripleHeap.Count < TopTriple)
                            {
                                tripleHeap.Push((de, a, b, c, wa, wb));
                            }
                            else if (de < tripleHeap.Top.De)
                            {
                                tripleHeap.Pop();
                                tripleHeap.Push((de, a, b, c, wa, wb));
                            }
                        }
                    }
                }
            }
        }

        // 三色细搜（步长 1%，粗点 ±9）
        while (tripleHeap.Count > 0)
        {
            (double _, uint a, uint b, uint c, int teWa, int teWb) = tripleHeap.Top;
            tripleHeap.Pop();
            int waMin = Math.Max(loopMinWeight, teWa - TripleCoarseStep + 1);
            int waMax = Math.Min(Math.Min(100 - (2 * loopMinWeight), MaxComponentPercent), teWa + TripleCoarseStep - 1);
            for (int wa = waMin; wa <= waMax; ++wa)
            {
                if ((wa - loopMinWeight) % TripleCoarseStep == 0)
                {
                    continue;
                }

                int wbMin = Math.Max(loopMinWeight, teWb - TripleCoarseStep + 1);
                int wbMax = Math.Min(Math.Min(100 - wa - loopMinWeight, MaxComponentPercent), teWb + TripleCoarseStep - 1);
                for (int wb = wbMin; wb <= wbMax; ++wb)
                {
                    if ((wb - loopMinWeight) % TripleCoarseStep == 0)
                    {
                        continue;
                    }

                    int wc = 100 - wa - wb;
                    if (wc < loopMinWeight || wc > MaxComponentPercent)
                    {
                        continue;
                    }

                    UpdateBestTriple(a, b, c, wa, wb, wc, DeltaELab(targetLab, BlendWeightedLab(palette, a, b, c, wa, wb, wc)));
                }
            }
        }

        // 统一用 color_delta_e00 重算；三色优势不超过 0.5 时取二色
        if (best.Valid)
        {
            best.DeltaE = ColorDeltaE00(target, best.PreviewColor);
        }

        if (bestPair.Valid)
        {
            bestPair.DeltaE = ColorDeltaE00(target, bestPair.PreviewColor);
            if (!best.Valid || bestPair.DeltaE + 1e-6 < best.DeltaE)
            {
                best = bestPair;
            }
            else if (best.GradientComponentIds.Length != 0 && bestPair.DeltaE <= best.DeltaE + 0.5)
            {
                best = bestPair;
            }
        }

        return best;
    }
}
