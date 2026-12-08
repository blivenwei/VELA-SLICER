using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Mixed;

/// <summary>
/// 切片期接口，由 Lix 原样翻译〔Lix MixedFilament.cpp〕：渐变设置、按层 / 按墙圈解析虚拟号、表面偏置、用料展开、自动配对行。
/// 自动配对行按宿主开关 <c>u1tco_auto_generate_gradients</c>（原版静态开关缺省 false，只有 GUI 按 app_config 打开，命令行恒为假）。
/// 点彩（SameLayerPointillisme）已由解析强制改掉，相关分支照原版保留判断、不另实现。运算照原版 float。
/// </summary>
internal sealed partial class MixedFilamentManager
{
    /// <summary>libslic3r <c>EPSILON</c>〔libslic3r.h〕。</summary>
    private const float SlicerEpsilon = 1e-4f;

    /// <summary>
    /// 宿主开关键：代替原版进程级开关〔Lix MixedFilament.cpp <c>s_mixed_filament_auto_generate_enabled</c>；
    /// AppConfig.cpp 偏好 <c>auto_generate_gradients</c> 缺省 false〕。缺省 0：只保留自定义行（同原版命令行）。
    /// </summary>
    public const string AutoGenerateKey = "u1tco_auto_generate_gradients";

    /// <summary>开关取值：只认 1 / true（可带引号与空白）为开，其余（含缺键）为关。</summary>
    public static bool AutoGenerateOn(string? text)
    {
        if (text is null)
        {
            return false;
        }

        string t = text.Trim();
        if (t.Length >= 2 && t[0] == '"' && t[^1] == '"')
        {
            t = t[1..^1].Trim();
        }

        return t == "1" || string.Equals(t, "true", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>〔Lix MixedFilament.hpp <c>m_gradient_mode</c>〕0 = 层循环，1 = 高度加权。</summary>
    public int GradientMode { get; private set; }

    public float HeightLowerBound { get; private set; } = 0.04f;

    public float HeightUpperBound { get; private set; } = 0.16f;

    public bool AdvancedDithering { get; private set; }

    // ---- 内部工具 ----

    public static float CanonicalSignedBiasValue(float componentASurfaceOffset, float componentBSurfaceOffset)
    {
        float offsetA = ClampSurfaceOffset(componentASurfaceOffset);
        float offsetB = ClampSurfaceOffset(componentBSurfaceOffset);
        if (Math.Abs(offsetB) > SlicerEpsilon)
        {
            return offsetB;
        }

        if (Math.Abs(offsetA) > SlicerEpsilon)
        {
            return offsetA >= 0f ? -Math.Abs(offsetA) : Math.Abs(offsetA);
        }

        return 0f;
    }

    private static int SafeRatioFromHeight(float h, float unit)
    {
        if (unit <= 1e-6f)
        {
            return 1;
        }

        float q = h / unit;
        return Math.Max(0, (int)CText.RoundHalfAway(q));
    }

    private static (float A, float B) ComputeGradientHeights(MixedFilament mf, float lowerBound, float upperBound)
    {
        int mixB = ClampInt(mf.MixBPercent, 0, 100);
        float pctB = mixB / 100f;
        float pctA = 1f - pctB;
        float lo = Math.Max(0.01f, lowerBound);
        float hi = Math.Max(lo, upperBound);
        float hA = lo + pctA * (hi - lo);
        float hB = lo + pctB * (hi - lo);
        return (hA, hB);
    }

    public static void NormalizeRatioPair(ref int a, ref int b)
    {
        a = Math.Max(0, a);
        b = Math.Max(0, b);
        if (a == 0 && b == 0)
        {
            a = 1;
            return;
        }

        if (a > 0 && b > 0)
        {
            int g = Gcd(a, b);
            if (g > 1)
            {
                a /= g;
                b /= g;
            }
        }
    }

    private static void ComputeGradientRatios(MixedFilament mf, int gradientMode, float lowerBound, float upperBound)
    {
        int ratioA;
        int ratioB;
        if (gradientMode == 1)
        {
            // 高度加权：比例映射到 [下界, 上界]，以较小高度为量化单位求整数节拍。
            (float hA, float hB) = ComputeGradientHeights(mf, lowerBound, upperBound);
            float unit = Math.Max(0.01f, Math.Min(hA, hB));
            ratioA = Math.Max(1, SafeRatioFromHeight(hA, unit));
            ratioB = Math.Max(1, SafeRatioFromHeight(hB, unit));
        }
        else
        {
            // 层循环：少数方固定 1 层，多数方按比例放大。
            int mixB = ClampInt(mf.MixBPercent, 0, 100);
            if (mixB <= 0)
            {
                ratioA = 1;
                ratioB = 0;
            }
            else if (mixB >= 100)
            {
                ratioA = 0;
                ratioB = 1;
            }
            else
            {
                int pctB = mixB;
                int pctA = 100 - pctB;
                bool bIsMajor = pctB >= pctA;
                int majorPct = bIsMajor ? pctB : pctA;
                int minorPct = bIsMajor ? pctA : pctB;
                int majorLayers = Math.Max(1, (int)CText.RoundHalfAway((double)majorPct / (double)Math.Max(1, minorPct)));
                ratioA = bIsMajor ? 1 : majorLayers;
                ratioB = bIsMajor ? majorLayers : 1;
            }
        }

        NormalizeRatioPair(ref ratioA, ref ratioB);
        mf.RatioA = ratioA;
        mf.RatioB = ratioB;
    }

    public static int SafeMod(int x, int m)
    {
        if (m <= 0)
        {
            return 0;
        }

        int r = x % m;
        return r < 0 ? r + m : r;
    }

    private static int DitheringPhaseStep(int cycle)
    {
        if (cycle <= 1)
        {
            return 0;
        }

        int step = cycle / 2 + 1;
        while (Gcd(step, cycle) != 1)
        {
            ++step;
        }

        return step % cycle;
    }

    /// <summary>〔Lix <c>use_component_b_advanced_dither</c>〕有序抖动，每周期旋转相位。</summary>
    private static bool UseComponentBAdvancedDither(int layerIndex, int ratioA, int ratioB)
    {
        ratioA = Math.Max(0, ratioA);
        ratioB = Math.Max(0, ratioB);
        int cycle = ratioA + ratioB;
        if (cycle <= 0 || ratioB <= 0)
        {
            return false;
        }

        if (ratioA <= 0)
        {
            return true;
        }

        int pos = SafeMod(layerIndex, cycle);
        int cycleIdx = (layerIndex - pos) / cycle;
        int phase = SafeMod(cycleIdx * DitheringPhaseStep(cycle), cycle);
        int p = SafeMod(pos + phase, cycle);
        int bBefore = p * ratioB / cycle;
        int bAfter = (p + 1) * ratioB / cycle;
        return bAfter > bBefore;
    }

    private static string FlattenManualPatternGroups(string pattern) => pattern.Replace(",", string.Empty, StringComparison.Ordinal);

    // ---- 行表维护 ----

    /// <summary>
    /// 定义串中有能读出的非自定义行（<c>custom</c> = 0，持久化的自动配对行）。不是原版函数：守卫按 RC2 应用〔RC2 <c>bridge_mixed_legacy_auto</c>〕
    /// 拒绝这类工程，读行照 <see cref="LoadCustomEntries"/> 的 <c>ParseRowDefinition</c>。
    /// </summary>
    public static bool HasNonCustomRows(string serialized)
    {
        ArgumentNullException.ThrowIfNull(serialized);
        var f = new RowFields();
        foreach (string row in CText.GetlineSplit(serialized, ';'))
        {
            if (row.Length > 0 && ParseRowDefinition(row, f) && !f.Custom)
            {
                return true;
            }
        }

        return false;
    }

    public void ClearCustomEntries() => MixedFilaments.RemoveAll(mf => mf.Custom);

    /// <summary>
    /// 〔Lix <c>auto_generate</c>〕原版的进程级开关改为参数 <paramref name="enabled"/>，由宿主开关 <c>u1tco_auto_generate_gradients</c> 给出。
    /// 旧表中组分合法（1..N、不相同）的自定义行保留在后；开关开且物理耗材 ≥ 2 时先生成 C(N, 2) 配对行（各 50 %、
    /// <c>custom</c> = 0、<c>origin_auto</c>），同一配对的旧自动行保留 enabled / deleted / stable_id（已删则不启用）。
    /// </summary>
    public void AutoGenerate(IReadOnlyList<string> filamentColours, bool enabled)
    {
        ArgumentNullException.ThrowIfNull(filamentColours);
        var old = new List<MixedFilament>(MixedFilaments);
        MixedFilaments.Clear();
        int n = filamentColours.Count;
        var customRows = new List<MixedFilament>(old.Count);
        var oldAutoRows = new Dictionary<ulong, MixedFilament>(old.Count);
        foreach (MixedFilament prev in old)
        {
            if (!prev.Custom)
            {
                // unordered_map::emplace：同一配对只记第一行。
                oldAutoRows.TryAdd(CanonicalPairKey(prev.ComponentA, prev.ComponentB), prev);
                continue;
            }

            if (prev.ComponentA == 0 || prev.ComponentB == 0 || prev.ComponentA > n || prev.ComponentB > n || prev.ComponentA == prev.ComponentB)
            {
                continue;
            }

            MixedFilament custom = prev.Clone();
            custom.StableId = NormalizeStableId(custom.StableId);
            customRows.Add(custom);
        }

        if (n < 2 || !enabled)
        {
            MixedFilaments.AddRange(customRows);
            RefreshDisplayColors(filamentColours);
            return;
        }

        // 生成全部 C(N, 2) 两两配对（1 起物理号）。
        for (int i = 0; i < n; ++i)
        {
            for (int j = i + 1; j < n; ++j)
            {
                var mf = new MixedFilament
                {
                    ComponentA = (uint)(i + 1),
                    ComponentB = (uint)(j + 1),
                    RatioA = 1,
                    RatioB = 1,
                    MixBPercent = 50,
                    Enabled = true,
                    Deleted = false,
                    Custom = false,
                    OriginAuto = true,
                };
                if (oldAutoRows.TryGetValue(CanonicalPairKey(mf.ComponentA, mf.ComponentB), out MixedFilament? prev))
                {
                    mf.Enabled = prev.Enabled;
                    mf.Deleted = prev.Deleted;
                    mf.StableId = prev.StableId;
                    if (mf.Deleted)
                    {
                        mf.Enabled = false;
                    }
                }

                mf.StableId = NormalizeStableId(mf.StableId);
                MixedFilaments.Add(mf);
            }
        }

        MixedFilaments.AddRange(customRows);
        RefreshDisplayColors(filamentColours);
    }

    public void ApplyGradientSettings(int gradientMode, float lowerBound, float upperBound, bool advancedDithering)
    {
        GradientMode = gradientMode != 0 ? 1 : 0;
        HeightLowerBound = Math.Max(0.01f, lowerBound);
        HeightUpperBound = Math.Max(HeightLowerBound, upperBound);
        AdvancedDithering = advancedDithering;
        foreach (MixedFilament mf in MixedFilaments)
        {
            DisablePointillismMode(mf);
            if (!mf.Custom)
            {
                mf.RatioA = 1;
                mf.RatioB = 1;
                continue;
            }

            ComputeGradientRatios(mf, GradientMode, HeightLowerBound, HeightUpperBound);
        }
    }

    /// <summary>
    /// 〔Lix <c>fill_continuous_layer_range</c>〕有序层号表补成首尾之间的连续层段（Z 渐变行在一个物体中的层段，
    /// 供 Local-Z 计划按段内位置插值）。原版 <c>resolve</c> 的 <c>current_object</c> 参数未使用，
    /// 按（物体，层）查渐变层段只在 Local-Z 计划里做。
    /// </summary>
    public static List<int> FillContinuousLayerRange(List<int> sortedLayers)
    {
        ArgumentNullException.ThrowIfNull(sortedLayers);
        if (sortedLayers.Count == 0)
        {
            return [];
        }

        int first = sortedLayers[0];
        int last = sortedLayers[^1];
        var result = new List<int>(last - first + 1);
        for (int layer = first; layer <= last; ++layer)
        {
            result.Add(layer);
        }

        return result;
    }

    // ---- 切片期解析 ----

    /// <summary>启用的虚拟号展开为 A、B 与渐变分量（不去重，同原版）。</summary>
    public void ExpandVirtualExtruderIds(List<int> ids, int numPhysical)
    {
        if (numPhysical == 0)
        {
            return;
        }

        var expanded = new List<int>(ids.Count * 2);
        foreach (int id in ids)
        {
            if (id > numPhysical && MixedFilamentFromId((uint)id, numPhysical) is { Enabled: true } mf)
            {
                expanded.Add((int)mf.ComponentA);
                expanded.Add((int)mf.ComponentB);
                foreach (uint gid in DecodeGradientComponentIds(mf.GradientComponentIds, numPhysical))
                {
                    expanded.Add((int)gid);
                }
            }
            else
            {
                expanded.Add(id);
            }
        }

        ids.Clear();
        ids.AddRange(expanded);
    }

    /// <summary>
    /// 〔Lix <c>resolve</c>〕虚拟号在某层解析成的物理耗材；不是虚拟号原样返回。
    /// 次序：手动图案 → 非 Simple 且渐变分量 ≥ 3 的权重序列 → 高度加权（Local-Z 强制或高度模式下的自定义行）→ 按比例循环（层循环模式的自定义行可开有序抖动）。
    /// </summary>
    public uint Resolve(uint filamentId, int numPhysical, int layerIndex, float layerPrintZ, float layerHeight, bool forceHeightWeighted = false)
    {
        int mixedIdx = MixedIndexFromFilamentId(filamentId, numPhysical);
        if (mixedIdx < 0)
        {
            return filamentId;
        }

        MixedFilament mf = MixedFilaments[mixedIdx];

        // 手动图案优先：'1' 取 A，'2' 取 B，'3'..'9' 与 '/n/' 直指物理号。
        if (mf.ManualPattern.Length > 0)
        {
            string flattened = FlattenManualPatternGroups(mf.ManualPattern);
            if (flattened.Length > 0)
            {
                List<string> tokens = SplitPatternGroupToTokens(flattened, numPhysical);
                if (tokens.Count > 0)
                {
                    int pos = SafeMod(layerIndex, tokens.Count);
                    uint resolved = PhysicalFilamentFromToken(tokens[pos], mf, numPhysical);
                    if (resolved >= 1 && resolved <= numPhysical)
                    {
                        return resolved;
                    }
                }
            }

            return mf.ComponentA;
        }

        bool useSimpleMode = mf.DistributionMode == (int)MixedDistributionMode.Simple;
        List<uint> gradientIds = DecodeGradientComponentIds(mf.GradientComponentIds, numPhysical);
        if (!useSimpleMode && gradientIds.Count >= 3)
        {
            int[] gradientWeights = DecodeGradientComponentWeights(mf.GradientComponentWeights, gradientIds.Count);
            if (gradientWeights.Length == 0)
            {
                gradientWeights = new int[gradientIds.Count];
                Array.Fill(gradientWeights, 1);
            }

            List<uint> sequence = BuildWeightedGradientSequence(gradientIds, gradientWeights);
            if (sequence.Count > 0)
            {
                return sequence[SafeMod(layerIndex, sequence.Count)];
            }
        }

        // 高度加权节拍可由 Local-Z 计划强制；常规高度模式只对自定义行。
        bool useHeightWeighted = forceHeightWeighted || (GradientMode == 1 && mf.Custom);
        if (useHeightWeighted)
        {
            (float hA, float hB) = ComputeGradientHeights(mf, HeightLowerBound, HeightUpperBound);
            float cycleH = Math.Max(0.01f, hA + hB);
            float zAnchor = layerHeight > 1e-6f ? Math.Max(0f, layerPrintZ - 0.5f * layerHeight) : Math.Max(0f, layerPrintZ);
            float phase = zAnchor % cycleH;
            if (phase < 0f)
            {
                phase += cycleH;
            }

            return phase < hA ? mf.ComponentA : mf.ComponentB;
        }

        int cycle = mf.RatioA + mf.RatioB;
        if (cycle <= 0)
        {
            return mf.ComponentA;
        }

        if (GradientMode == 0 && AdvancedDithering && mf.Custom)
        {
            return UseComponentBAdvancedDither(layerIndex, mf.RatioA, mf.RatioB) ? mf.ComponentB : mf.ComponentA;
        }

        int p = ((layerIndex % cycle) + cycle) % cycle;
        return p < mf.RatioA ? mf.ComponentA : mf.ComponentB;
    }

    /// <summary>
    /// 〔Lix <c>resolve_perimeter</c>〕手动图案按逗号分组时，第 k 圈墙取第 min(k, 组数 − 1) 组；否则同 <see cref="Resolve"/>。
    /// </summary>
    public uint ResolvePerimeter(uint filamentId, int numPhysical, int layerIndex, int perimeterIndex, float layerPrintZ, float layerHeight, bool forceHeightWeighted = false)
    {
        int mixedIdx = MixedIndexFromFilamentId(filamentId, numPhysical);
        if (mixedIdx < 0)
        {
            return filamentId;
        }

        MixedFilament mf = MixedFilaments[mixedIdx];
        if (mf.ManualPattern.Length > 0)
        {
            List<string> groups = SplitManualPatternGroups(mf.ManualPattern);
            if (groups.Count > 0)
            {
                int groupIdx = Math.Max(0, perimeterIndex);
                string group = groups[Math.Min(groupIdx, groups.Count - 1)];
                if (group.Length > 0)
                {
                    List<string> tokens = SplitPatternGroupToTokens(group, numPhysical);
                    if (tokens.Count > 0)
                    {
                        int pos = SafeMod(layerIndex, tokens.Count);
                        uint resolved = PhysicalFilamentFromToken(tokens[pos], mf, numPhysical);
                        if (resolved >= 1 && resolved <= numPhysical)
                        {
                            return resolved;
                        }
                    }
                }
            }
        }

        return Resolve(filamentId, numPhysical, layerIndex, layerPrintZ, layerHeight, forceHeightWeighted);
    }

    /// <summary>
    /// 〔Lix <c>effective_painted_region_filament_id</c>〕涂色区按层收缩成的耗材：按墙分组的图案不收缩（原样返回虚拟号）；
    /// 非自定义行设了固定层高 a / b 时按 max(1, lround(h ÷ 基础层高)) 求节拍。
    /// </summary>
    public uint EffectivePaintedRegionFilamentId(
        uint filamentId, int numPhysical, int layerIndex, float layerPrintZ, float layerHeight, float layerHeightA, float layerHeightB, float baseLayerHeight)
    {
        int mixedIdx = MixedIndexFromFilamentId(filamentId, numPhysical);
        if (mixedIdx < 0)
        {
            return filamentId;
        }

        MixedFilament mf = MixedFilaments[mixedIdx];
        if (mf.DistributionMode == (int)MixedDistributionMode.SameLayerPointillisme)
        {
            return filamentId;
        }

        if (NormalizeManualPattern(mf.ManualPattern).Contains(',', StringComparison.Ordinal))
        {
            return filamentId;
        }

        if (!mf.Custom && (layerHeightA > 0f || layerHeightB > 0f))
        {
            float safeBase = Math.Max(0.01f, baseLayerHeight);
            float qa = (layerHeightA > 0f ? layerHeightA : safeBase) / safeBase;
            float qb = (layerHeightB > 0f ? layerHeightB : safeBase) / safeBase;
            int ratioA = Math.Max(1, (int)CText.RoundHalfAway(qa));
            int ratioB = Math.Max(1, (int)CText.RoundHalfAway(qb));
            int cycle = ratioA + ratioB;
            if (cycle > 0)
            {
                int pos = ((layerIndex % cycle) + cycle) % cycle;
                return pos < ratioA ? mf.ComponentA : mf.ComponentB;
            }
        }

        return Resolve(filamentId, numPhysical, layerIndex, layerPrintZ, layerHeight);
    }

    /// <summary>
    /// 〔Lix <c>component_surface_offset</c>〕本层解析到的组分对应的表面偏置（mm，≥ 0）；按墙分组的图案为 0。
    /// </summary>
    public float ComponentSurfaceOffset(uint filamentId, int numPhysical, int layerIndex, float layerPrintZ, float layerHeight, bool forceHeightWeighted = false)
    {
        if (MixedFilamentFromId(filamentId, numPhysical) is not MixedFilament row)
        {
            return 0f;
        }

        if (row.DistributionMode == (int)MixedDistributionMode.SameLayerPointillisme)
        {
            return 0f;
        }

        if (NormalizeManualPattern(row.ManualPattern).Contains(',', StringComparison.Ordinal))
        {
            return 0f;
        }

        uint resolved = Resolve(filamentId, numPhysical, layerIndex, layerPrintZ, layerHeight, forceHeightWeighted);
        float signedBias = CanonicalSignedBiasValue(row.ComponentASurfaceOffset, row.ComponentBSurfaceOffset);
        if (signedBias > SlicerEpsilon && resolved == row.ComponentB)
        {
            return signedBias;
        }

        if (signedBias < -SlicerEpsilon && resolved == row.ComponentA)
        {
            return -signedBias;
        }

        return 0f;
    }

    /// <summary>
    /// 〔Lix <c>ordered_perimeter_extruders</c>〕本层由外到内各墙组解析到的物理耗材（去重、保序）；无分组时为 <see cref="Resolve"/> 一个。
    /// </summary>
    public List<uint> OrderedPerimeterExtruders(uint filamentId, int numPhysical, int layerIndex, float layerPrintZ, float layerHeight, bool forceHeightWeighted = false)
    {
        var ordered = new List<uint>();
        int mixedIdx = MixedIndexFromFilamentId(filamentId, numPhysical);
        if (mixedIdx < 0)
        {
            ordered.Add(filamentId);
            return ordered;
        }

        MixedFilament mf = MixedFilaments[mixedIdx];
        if (mf.ManualPattern.Length > 0)
        {
            List<string> groups = SplitManualPatternGroups(mf.ManualPattern);
            if (groups.Count > 0)
            {
                for (int groupIdx = 0; groupIdx < groups.Count; ++groupIdx)
                {
                    uint resolved = ResolvePerimeter(filamentId, numPhysical, layerIndex, groupIdx, layerPrintZ, layerHeight, forceHeightWeighted);
                    if (resolved < 1 || resolved > numPhysical)
                    {
                        continue;
                    }

                    if (!ordered.Contains(resolved))
                    {
                        ordered.Add(resolved);
                    }
                }

                if (ordered.Count > 0)
                {
                    return ordered;
                }
            }
        }

        ordered.Add(Resolve(filamentId, numPhysical, layerIndex, layerPrintZ, layerHeight, forceHeightWeighted));
        return ordered;
    }
}
