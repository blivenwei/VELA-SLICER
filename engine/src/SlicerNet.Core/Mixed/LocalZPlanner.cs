using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Support;

namespace SlicerNet.Core.Mixed;

/// <summary>
/// Local-Z 与 Z 渐变行的计划〔Lix PrintObjectSlice.cpp〕。输入为涂色分割（通道 c 即耗材 c，通道 0 为父区域），输出每层的区间与子层遍（<see cref="LocalZPlan"/>）。
/// 只产出计划，不改分割、不改输出；由 P8 子 Z 输出、塔换刀收集与预留消费。点彩已失效（<c>pointillism_sequence_for_row</c> 恒空），相关分支恒不触发，不译。日志与调试导出不译。
/// </summary>
internal static class LocalZPlanner
{
    private const double Epsilon = 1e-4; // 原版 EPSILON

    /// <summary>scaled&lt;float&gt;(5·EPSILON)（nm）。</summary>
    private const float FiveEpsilonScaled = 500f;

    /// <summary>〔LOCAL_Z_WHOLE_OBJECT_FIXED_GUARD_MM〕整物体模式下混色区域避开物理涂色的保护距离（mm）。</summary>
    private const double WholeObjectFixedGuardMm = 0.10;

    /// <summary>有 Z 渐变行（<c>gradient_enabled</c> 且 A ≠ B；原版不看行是否启用）。</summary>
    public static bool HasGradientRow(MixedFilamentManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);
        foreach (MixedFilament mf in manager.MixedFilaments)
        {
            if (mf.GradientEnabled && mf.ComponentA != mf.ComponentB)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>计划是否会建（Local-Z 开，或有 Z 渐变行；渐变行即使 Local-Z 关也要拆子层）。</summary>
    public static bool Wanted(MixedSlicing mixed, MixedLocalZSettings settings)
    {
        ArgumentNullException.ThrowIfNull(mixed);
        ArgumentNullException.ThrowIfNull(settings);
        return settings.Mode || HasGradientRow(mixed.Setup.Manager);
    }

    // ---- 行判定与配对 ----

    /// <summary>〔<c>local_z_eligible_mixed_row</c>〕启用、无手动图案、非点彩的行参与 Local-Z。</summary>
    public static bool EligibleRow(MixedFilament mf) =>
        mf.Enabled && mf.ManualPattern.Length == 0 && mf.DistributionMode != (int)MixedDistributionMode.SameLayerPointillisme;

    /// <summary>〔<c>decode_gradient_component_weights</c>〕逐段数字取 max(0, atoi)；个数不符或总和 ≤ 0 时为空（本地版本，不归一到百分比）。</summary>
    private static List<int> DecodeGradientComponentWeights(MixedFilament mf, int expectedComponents)
    {
        if (mf.GradientComponentWeights.Length == 0 || expectedComponents == 0)
        {
            return [];
        }

        List<int> output = MixedFilamentManager.ParseGradientWeightTokens(mf.GradientComponentWeights);
        if (output.Count != expectedComponents)
        {
            return [];
        }

        int sum = 0;
        foreach (int v in output)
        {
            sum += Math.Max(0, v);
        }

        return sum <= 0 ? [] : output;
    }

    /// <summary>〔<c>local_z_direct_multicolor_row</c>〕合格且渐变分量 ≥ 3 的行；权重缺省全为 1。</summary>
    private static bool DirectMulticolorRow(MixedFilament mf, int numPhysical, out List<uint> componentIds, out List<int> componentWeights)
    {
        componentIds = [];
        componentWeights = [];
        if (!EligibleRow(mf))
        {
            return false;
        }

        List<uint> ids = MixedFilamentManager.DecodeGradientComponentIds(mf.GradientComponentIds, numPhysical);
        if (ids.Count < 3)
        {
            return false;
        }

        componentIds = ids;
        List<int> weights = DecodeGradientComponentWeights(mf, ids.Count);
        if (weights.Count == 0)
        {
            for (int i = 0; i < ids.Count; i++)
            {
                weights.Add(1);
            }
        }

        componentWeights = weights;
        return true;
    }

    internal readonly record struct ActivePair(uint ComponentA, uint ComponentB, int MixBPercent, bool UsesLayerCycleSequence)
    {
        public static ActivePair Default => new(0, 0, 50, false);

        public bool ValidPair(int numPhysical) =>
            ComponentA > 0 && ComponentA <= numPhysical && ComponentB > 0 && ComponentB <= numPhysical && ComponentA != ComponentB;
    }

    /// <summary>〔<c>append_local_z_pair_option</c>〕b% = lround(100·w_b / max(1, w_a + w_b)) 夹到 [1, 99]。</summary>
    private static void AppendPairOption(List<ActivePair> output, uint a, uint b, int weightA, int weightB)
    {
        if (a == 0 || b == 0 || a == b)
        {
            return;
        }

        int safeA = Math.Max(0, weightA);
        int safeB = Math.Max(0, weightB);
        int pairTotal = Math.Max(1, safeA + safeB);
        int mixB = Math.Clamp((int)CText.RoundHalfAway(100.0 * safeB / pairTotal), 1, 99);
        output.Add(new ActivePair(a, b, mixB, true));
    }

    /// <summary>
    /// 〔<c>build_local_z_pair_cycle_for_row</c>〕非 Simple、渐变分量 ≥ 3 的行按层轮换分量对：4 色以上取 (1,2)、(3,4)，3 色取 (1,2)、(1,3)、(2,3)，
    /// 对的权重为两分量权重和，按权重序列排（行字段 <c>z</c> ≥ 2 时周期上限 z / 2）。
    /// </summary>
    private static List<ActivePair> PairCycleForRow(MixedFilament mf, int numPhysical)
    {
        var pairOptions = new List<ActivePair>();
        if (!mf.Enabled || numPhysical == 0 || mf.DistributionMode == (int)MixedDistributionMode.Simple)
        {
            return pairOptions;
        }

        List<uint> ids = MixedFilamentManager.DecodeGradientComponentIds(mf.GradientComponentIds, numPhysical);
        if (ids.Count < 3)
        {
            return pairOptions;
        }

        List<int> w = DecodeGradientComponentWeights(mf, ids.Count);
        if (w.Count == 0)
        {
            for (int i = 0; i < ids.Count; i++)
            {
                w.Add(1);
            }
        }

        var pairWeights = new List<int>();
        if (ids.Count >= 4)
        {
            AppendPairOption(pairOptions, ids[0], ids[1], w[0], w[1]);
            AppendPairOption(pairOptions, ids[2], ids[3], w[2], w[3]);
            pairWeights.Add(Math.Max(1, w[0] + w[1]));
            pairWeights.Add(Math.Max(1, w[2] + w[3]));
        }
        else
        {
            AppendPairOption(pairOptions, ids[0], ids[1], w[0], w[1]);
            AppendPairOption(pairOptions, ids[0], ids[2], w[0], w[2]);
            AppendPairOption(pairOptions, ids[1], ids[2], w[1], w[2]);
            pairWeights.Add(Math.Max(1, w[0] + w[1]));
            pairWeights.Add(Math.Max(1, w[0] + w[2]));
            pairWeights.Add(Math.Max(1, w[1] + w[2]));
        }

        if (pairOptions.Count < 2 || pairOptions.Count != pairWeights.Count)
        {
            return [];
        }

        var pairIds = new List<uint>(pairOptions.Count);
        for (int i = 0; i < pairOptions.Count; i++)
        {
            pairIds.Add((uint)(i + 1));
        }

        int maxPairLayers = mf.LocalZMaxSublayers >= 2 ? Math.Max(1, mf.LocalZMaxSublayers / 2) : 0;
        List<uint> pairSequence = BuildWeightedGradientSequence(pairIds, pairWeights, maxPairLayers);
        if (pairSequence.Count == 0)
        {
            return [];
        }

        var output = new List<ActivePair>(pairSequence.Count);
        foreach (uint token in pairSequence)
        {
            if (token < 1 || token > pairOptions.Count)
            {
                continue;
            }

            output.Add(pairOptions[(int)token - 1]);
        }

        return output;
    }

    /// <summary>
    /// 〔<c>build_local_z_direct_multicolor_sequence</c>〕直接多色：各遍贪心取"剩余需求 − 与上一遍同色的 0.35·遍高罚分"最大的分量（相等时需求大、号小者先），
    /// 剩余误差带到下一层并减去均值。
    /// </summary>
    private static List<uint> DirectMulticolorSequence(List<uint> componentIds, List<int> componentWeights, List<double> passHeights, List<double> carryErrorMm)
    {
        if (componentIds.Count == 0 || passHeights.Count == 0)
        {
            return [];
        }

        var filteredIds = new List<uint>(componentIds.Count);
        var filteredWeights = new List<int>(componentIds.Count);
        for (int i = 0; i < componentIds.Count; ++i)
        {
            int weight = i < componentWeights.Count ? Math.Max(0, componentWeights[i]) : 0;
            if (weight <= 0)
            {
                continue;
            }

            filteredIds.Add(componentIds[i]);
            filteredWeights.Add(weight);
        }

        if (filteredIds.Count == 0)
        {
            filteredIds = [.. componentIds];
            filteredWeights.Clear();
            for (int i = 0; i < componentIds.Count; i++)
            {
                filteredWeights.Add(1);
            }
        }

        if (filteredIds.Count == 0)
        {
            return [];
        }

        if (carryErrorMm.Count != filteredIds.Count)
        {
            carryErrorMm.Clear();
            for (int i = 0; i < filteredIds.Count; i++)
            {
                carryErrorMm.Add(0.0);
            }
        }

        double totalHeight = 0.0;
        foreach (double h in passHeights)
        {
            totalHeight += h;
        }

        int weightSum = 0;
        foreach (int w in filteredWeights)
        {
            weightSum += w;
        }

        int totalWeight = Math.Max(1, weightSum);
        var desired = new double[filteredIds.Count];
        for (int i = 0; i < filteredIds.Count; ++i)
        {
            desired[i] = (totalHeight * filteredWeights[i] / totalWeight) + carryErrorMm[i];
        }

        var assigned = new double[filteredIds.Count];
        var sequence = new List<uint>(passHeights.Count);
        int previousChoice = -1;
        foreach (double passHeight in passHeights)
        {
            int bestIdx = 0;
            double bestScore = double.NegativeInfinity;
            double bestNeed = double.NegativeInfinity;
            for (int i = 0; i < filteredIds.Count; ++i)
            {
                double remainingNeed = desired[i] - assigned[i];
                double score = remainingNeed;
                if (i == previousChoice)
                {
                    score -= 0.35 * passHeight;
                }

                if (score > bestScore + 1e-9
                    || (Math.Abs(score - bestScore) <= 1e-9
                        && (remainingNeed > bestNeed + 1e-9 || (Math.Abs(remainingNeed - bestNeed) <= 1e-9 && filteredIds[i] < filteredIds[bestIdx]))))
                {
                    bestIdx = i;
                    bestScore = score;
                    bestNeed = remainingNeed;
                }
            }

            assigned[bestIdx] += passHeight;
            previousChoice = bestIdx;
            sequence.Add(filteredIds[bestIdx]);
        }

        for (int i = 0; i < filteredIds.Count; ++i)
        {
            carryErrorMm[i] = desired[i] - assigned[i];
        }

        double errorSum = 0.0;
        foreach (double e in carryErrorMm)
        {
            errorSum += e;
        }

        if (carryErrorMm.Count > 0 && Math.Abs(errorSum) > 1e-9)
        {
            double correction = errorSum / carryErrorMm.Count;
            for (int i = 0; i < carryErrorMm.Count; i++)
            {
                carryErrorMm[i] -= correction;
            }
        }

        return sequence;
    }

    /// <summary>〔<c>derive_local_z_active_pair</c>〕有分量对轮换时按节拍取（安全取模），否则取行的 A、B 与 b%。</summary>
    private static ActivePair DeriveActivePair(MixedFilament mf, List<ActivePair> pairCycle, int cadenceIndex)
    {
        if (pairCycle.Count > 0)
        {
            int cycle = pairCycle.Count;
            int pos = ((cadenceIndex % cycle) + cycle) % cycle;
            return pairCycle[pos];
        }

        return new ActivePair(mf.ComponentA, mf.ComponentB, Math.Clamp(mf.MixBPercent, 0, 100), false);
    }

    /// <summary>
    /// 〔<c>reduce_weight_counts_to_cycle_limit</c>〕计数之和超过周期上限时压缩：上限小于正计数个数时取计数最大的若干个各 1；
    /// 否则每个正计数先得 1，余下名额按"计数 − 1"比例取整、按余数（相同时多者、下标小者）补齐。
    /// </summary>
    private static void ReduceWeightCountsToCycleLimit(List<int> counts, int cycleLimit)
    {
        if (counts.Count == 0 || cycleLimit == 0)
        {
            return;
        }

        int total = 0;
        foreach (int c in counts)
        {
            total += c;
        }

        if (total <= 0 || total <= cycleLimit)
        {
            return;
        }

        var positive = new List<int>(counts.Count);
        for (int i = 0; i < counts.Count; ++i)
        {
            if (counts[i] > 0)
            {
                positive.Add(i);
            }
        }

        if (positive.Count == 0)
        {
            for (int i = 0; i < counts.Count; i++)
            {
                counts[i] = 0;
            }

            return;
        }

        var reduced = new int[counts.Count];
        if (cycleLimit < positive.Count)
        {
            int[] snapshot = [.. counts];
            StableSort.Sort(positive, Comparer<int>.Create((l, r) => snapshot[l] != snapshot[r] ? snapshot[r].CompareTo(snapshot[l]) : l.CompareTo(r)));
            for (int i = 0; i < cycleLimit; ++i)
            {
                reduced[positive[i]] = 1;
            }

            Assign(counts, reduced);
            return;
        }

        int remainingSlots = cycleLimit;
        foreach (int idx in positive)
        {
            reduced[idx] = 1;
            --remainingSlots;
        }

        int totalExtras = 0;
        var extra = new int[counts.Count];
        foreach (int idx in positive)
        {
            extra[idx] = Math.Max(0, counts[idx] - 1);
            totalExtras += extra[idx];
        }

        if (remainingSlots == 0 || totalExtras <= 0)
        {
            Assign(counts, reduced);
            return;
        }

        var remainders = new double[counts.Count];
        Array.Fill(remainders, -1.0);
        int assignedSlots = 0;
        foreach (int idx in positive)
        {
            if (extra[idx] == 0)
            {
                continue;
            }

            double exact = (double)remainingSlots * extra[idx] / totalExtras;
            int got = (int)Math.Floor(exact);
            reduced[idx] += got;
            assignedSlots += got;
            remainders[idx] = exact - got;
        }

        int missing = remainingSlots > assignedSlots ? remainingSlots - assignedSlots : 0;
        while (missing > 0)
        {
            int bestIdx = -1;
            double bestRemainder = -1.0;
            int bestExtra = -1;
            foreach (int idx in positive)
            {
                if (extra[idx] == 0)
                {
                    continue;
                }

                // 原版 best_idx 初值 size_t(-1)（最大值），"idx < best_idx" 恒真；这里以 -1 表示，按无符号比较。
                if (remainders[idx] > bestRemainder
                    || (Math.Abs(remainders[idx] - bestRemainder) <= 1e-9 && extra[idx] > bestExtra)
                    || (Math.Abs(remainders[idx] - bestRemainder) <= 1e-9 && extra[idx] == bestExtra && (uint)idx < (uint)bestIdx))
                {
                    bestIdx = idx;
                    bestRemainder = remainders[idx];
                    bestExtra = extra[idx];
                }
            }

            if (bestIdx == -1)
            {
                break;
            }

            ++reduced[bestIdx];
            remainders[bestIdx] = -1.0;
            --missing;
        }

        Assign(counts, reduced);

        static void Assign(List<int> target, int[] source)
        {
            for (int i = 0; i < target.Count; i++)
            {
                target[i] = source[i];
            }
        }
    }

    /// <summary>
    /// 〔<c>build_weighted_gradient_sequence</c>（PrintObjectSlice.cpp 的本地版本，带周期上限；与 MixedFilament.cpp 的同名函数不同）〕
    /// 权重约去公因数，按 min(48, 上限) 压缩，再按"目标 − 已出"最大者逐位排出。
    /// </summary>
    private static List<uint> BuildWeightedGradientSequence(List<uint> ids, List<int> weights, int maxCycleLimit = 0)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        var filteredIds = new List<uint>(ids.Count);
        var counts = new List<int>(ids.Count);
        for (int i = 0; i < ids.Count; ++i)
        {
            int w = i < weights.Count ? Math.Max(0, weights[i]) : 0;
            if (w <= 0)
            {
                continue;
            }

            filteredIds.Add(ids[i]);
            counts.Add(w);
        }

        if (filteredIds.Count == 0)
        {
            filteredIds = [.. ids];
            counts.Clear();
            for (int i = 0; i < ids.Count; i++)
            {
                counts.Add(1);
            }
        }

        int g = 0;
        foreach (int c in counts)
        {
            g = Gcd(g, Math.Max(1, c));
        }

        if (g > 1)
        {
            for (int i = 0; i < counts.Count; i++)
            {
                counts[i] = Math.Max(1, counts[i] / g);
            }
        }

        const int MaxCycle = 48;
        int effectiveLimit = maxCycleLimit > 0 ? Math.Min(MaxCycle, Math.Max(1, maxCycleLimit)) : MaxCycle;
        ReduceWeightCountsToCycleLimit(counts, effectiveLimit);

        var reducedIds = new List<uint>(filteredIds.Count);
        var reducedCounts = new List<int>(counts.Count);
        for (int i = 0; i < counts.Count; ++i)
        {
            if (counts[i] <= 0)
            {
                continue;
            }

            reducedIds.Add(filteredIds[i]);
            reducedCounts.Add(counts[i]);
        }

        if (reducedIds.Count == 0)
        {
            return [];
        }

        filteredIds = reducedIds;
        counts = reducedCounts;
        int total = 0;
        foreach (int c in counts)
        {
            total += c;
        }

        if (total <= 0)
        {
            return [];
        }

        var sequence = new List<uint>(total);
        var emitted = new int[counts.Count];
        for (int pos = 0; pos < total; ++pos)
        {
            int bestIdx = 0;
            double bestScore = -1e9;
            for (int i = 0; i < counts.Count; ++i)
            {
                double target = (double)(pos + 1) * counts[i] / total;
                double score = target - emitted[i];
                if (score > bestScore)
                {
                    bestScore = score;
                    bestIdx = i;
                }
            }

            ++emitted[bestIdx];
            sequence.Add(filteredIds[bestIdx]);
        }

        return sequence;
    }

    private static int Gcd(int a, int b)
    {
        a = Math.Abs(a);
        b = Math.Abs(b);
        while (b != 0)
        {
            (a, b) = (b, a % b);
        }

        return a;
    }

    // ---- 掩码小工具 ----
    // 原版 "append(x, y)" 后 "if (x.size() > 1) x = union_ex(x)"。

    private static PolygonSet Chan(PolygonSet[]? layer, int c) => layer is null || c >= layer.Length ? PolygonSet.Empty : layer[c];

    private static int Polys(List<PolygonSet> parts)
    {
        int n = 0;
        foreach (PolygonSet p in parts)
        {
            n += p.Count;
        }

        return n;
    }

    private static void Append(List<PolygonSet> parts, PolygonSet add)
    {
        if (add.Count > 0)
        {
            parts.Add(add);
        }
    }

    /// <summary>多于一块时求并；返回结果集合。</summary>
    private static PolygonSet UnionIfMany(List<PolygonSet> parts)
    {
        int n = Polys(parts);
        if (n == 0)
        {
            return PolygonSet.Empty;
        }

        if (parts.Count == 1 && n == 1)
        {
            return parts[0];
        }

        return n > 1 ? ClassicGeo.UnionEx([.. parts]) : parts.Find(p => p.Count > 0)!;
    }

    private static PolygonSet UnionIfMany(PolygonSet set) => set.Count > 1 ? ClassicGeo.UnionEx(set) : set;

    private static PolygonSet Union(List<PolygonSet> parts) => Polys(parts) == 0 ? PolygonSet.Empty : ClassicGeo.UnionEx([.. parts]);

    private static PolygonSet[] Empties(int n)
    {
        var a = new PolygonSet[n];
        Array.Fill(a, PolygonSet.Empty);
        return a;
    }

    private static bool AnyNonEmpty(PolygonSet[] sets)
    {
        foreach (PolygonSet s in sets)
        {
            if (s.Count > 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>原版 <c>opening(to_polygons(x), 5ε, 5ε)</c> 后 <c>union_ex</c>；同涂色转移的 5ε 开运算按 <c>offset2_ex(−5ε, +5ε)</c> 求。</summary>
    private static PolygonSet Opening5Eps(PolygonSet set) => set.Count == 0 ? set : ClassicGeo.Offset2Ex(set, -FiveEpsilonScaled, FiveEpsilonScaled);

    // ---- 整物体与过渡掩码 ----

    /// <summary>
    /// 〔<c>whole_object_local_z_segmentation_by_mixed_wall</c>〕整物体模式：外墙耗材为虚拟号的区域整块放进该虚拟号的通道（通道数 = 总数 + 1），
    /// 有这类区域的层把各虚拟通道多于一块时求并；全物体没有这类区域时返回 null。
    /// <paramref name="regionsByLayer"/>：每层各打印区域的（外墙耗材号，1 起；区域）。
    /// </summary>
    public static PolygonSet[]?[]? WholeObjectSegmentation(MixedSlicing mixed, IReadOnlyList<IReadOnlyList<(uint OuterWall1, PolygonSet Slices)>> regionsByLayer)
    {
        ArgumentNullException.ThrowIfNull(mixed);
        ArgumentNullException.ThrowIfNull(regionsByLayer);
        int numPhysical = mixed.Physical;
        int numTotal = mixed.Total;
        if (regionsByLayer.Count == 0 || numTotal <= numPhysical)
        {
            return null;
        }

        var segmentation = new PolygonSet[]?[regionsByLayer.Count];
        int mixedRegionCount = 0;
        for (int i = 0; i < regionsByLayer.Count; i++)
        {
            var channels = new List<PolygonSet>[numTotal + 1];
            for (int c = 0; c <= numTotal; c++)
            {
                channels[c] = [];
            }

            bool layerHasMixedRegion = false;
            foreach ((uint filamentId, PolygonSet slices) in regionsByLayer[i])
            {
                if (slices.Count == 0 || !mixed.IsMixed1(filamentId) || filamentId >= channels.Length)
                {
                    continue;
                }

                Append(channels[filamentId], slices);
                layerHasMixedRegion = true;
                ++mixedRegionCount;
            }

            var layer = new PolygonSet[numTotal + 1];
            for (int c = 0; c <= numTotal; c++)
            {
                // 非混色层的通道原版不求并；同一通道只会收到多个区域时才多于一块，此时该层必有混色区域。
                layer[c] = layerHasMixedRegion && c >= numPhysical + 1 ? UnionIfMany(channels[c]) : Concat(channels[c]);
            }

            segmentation[i] = layer;
        }

        return mixedRegionCount == 0 ? null : segmentation;
    }

    /// <summary>不求并的拼接（只在至多一块或调用方随后求并时用）。</summary>
    private static PolygonSet Concat(List<PolygonSet> parts)
    {
        int n = Polys(parts);
        if (n == 0)
        {
            return PolygonSet.Empty;
        }

        if (parts.Count == 1)
        {
            return parts[0];
        }

        var all = new List<Polygon>(n);
        foreach (PolygonSet p in parts)
        {
            for (int k = 0; k < p.Count; k++)
            {
                all.Add(p[k]);
            }
        }

        return PolygonSet.Create(all);
    }

    /// <summary>
    /// 〔<c>local_z_planner_segmentation_with_whole_object_mixed_wall</c>〕整物体掩码叠加涂色：涂色（通道 1 起之并）覆盖的部分从整物体虚拟通道中扣除，
    /// 涂色的虚拟状态并入对应通道，虚拟通道多于一块时求并。整物体没有混色区域时原样返回涂色分割。
    /// </summary>
    public static IReadOnlyList<PolygonSet[]?> PlannerSegmentationWithWholeObjectMixedWall(MixedSlicing mixed,
        IReadOnlyList<IReadOnlyList<(uint OuterWall1, PolygonSet Slices)>> regionsByLayer, IReadOnlyList<PolygonSet[]?> paintSegmentation)
    {
        ArgumentNullException.ThrowIfNull(mixed);
        ArgumentNullException.ThrowIfNull(paintSegmentation);
        if (paintSegmentation.Count == 0)
        {
            return paintSegmentation;
        }

        PolygonSet[]?[]? augmented = WholeObjectSegmentation(mixed, regionsByLayer);
        if (augmented is null)
        {
            return paintSegmentation;
        }

        int numPhysical = mixed.Physical;
        for (int i = 0; i < augmented.Length && i < paintSegmentation.Count; i++)
        {
            PolygonSet[]? paint = paintSegmentation[i];
            int paintChannels = paint?.Length ?? 0;
            PolygonSet[] aug = augmented[i]!;
            if (aug.Length < paintChannels)
            {
                PolygonSet[] grown = Empties(paintChannels);
                Array.Copy(aug, grown, aug.Length);
                aug = grown;
            }

            var overrides = new List<PolygonSet>();
            for (int c = 1; c < paintChannels; c++)
            {
                Append(overrides, Chan(paint, c));
            }

            PolygonSet paintedOverrides = UnionIfMany(overrides);
            if (paintedOverrides.Count > 0)
            {
                for (int c = numPhysical + 1; c < aug.Length; c++)
                {
                    if (aug[c].Count == 0)
                    {
                        continue;
                    }

                    aug[c] = ClassicGeo.DifferenceEx(aug[c], paintedOverrides);
                }
            }

            var pending = new List<PolygonSet>?[aug.Length];
            for (int c = 1; c < paintChannels; c++)
            {
                PolygonSet state = Chan(paint, c);
                if (state.Count == 0 || !mixed.IsMixed1((uint)c))
                {
                    continue;
                }

                (pending[c] ??= [aug[c]]).Add(state);
            }

            for (int c = numPhysical + 1; c < aug.Length; c++)
            {
                aug[c] = pending[c] is { } parts ? UnionIfMany(parts) : UnionIfMany(aug[c]);
            }

            augmented[i] = aug;
        }

        return augmented;
    }

    private static PolygonSet[] FixedStateMasksByExtruder(PolygonSet[]? layer, int numPhysical)
    {
        var parts = new List<PolygonSet>[numPhysical];
        for (int e = 0; e < numPhysical; e++)
        {
            parts[e] = [];
        }

        int channels = layer?.Length ?? 0;
        for (int c = 1; c < channels; c++)
        {
            PolygonSet state = Chan(layer, c);
            if (state.Count == 0 || c > numPhysical)
            {
                continue;
            }

            Append(parts[c - 1], state);
        }

        var output = new PolygonSet[numPhysical];
        for (int e = 0; e < numPhysical; e++)
        {
            output[e] = UnionIfMany(parts[e]);
        }

        return output;
    }

    /// <summary>
    /// 〔<c>build_local_z_transition_fixed_masks_for_pass</c>〕整物体模式下物理涂色在子层间的分配：与上下层都重合的部分每遍都给；
    /// 只与下层重合（离开）的给最低一遍；只与上层重合（进入）与孤立的给最高一遍。只有一遍时原样。
    /// </summary>
    private static PolygonSet[] TransitionFixedMasksForPass(PolygonSet[] current, PolygonSet[] prev, PolygonSet[] next, int passIdx, int passCount)
    {
        if (passCount <= 1)
        {
            return current;
        }

        PolygonSet[] output = Empties(current.Length);
        bool isLowest = passIdx == 0;
        bool isHighest = passIdx + 1 >= passCount;
        for (int e = 0; e < current.Length; e++)
        {
            PolygonSet cur = current[e];
            if (cur.Count == 0)
            {
                continue;
            }

            PolygonSet prevMasks = e < prev.Length ? prev[e] : PolygonSet.Empty;
            PolygonSet nextMasks = e < next.Length ? next[e] : PolygonSet.Empty;
            PolygonSet curAndPrev = prevMasks.Count == 0 ? PolygonSet.Empty : ClassicGeo.IntersectEx(cur, prevMasks);
            PolygonSet curAndNext = nextMasks.Count == 0 ? PolygonSet.Empty : ClassicGeo.IntersectEx(cur, nextMasks);
            PolygonSet persistent = curAndPrev.Count == 0 || curAndNext.Count == 0 ? PolygonSet.Empty : ClassicGeo.IntersectEx(curAndPrev, curAndNext);

            PolygonSet entering = curAndNext;
            if (entering.Count > 0 && curAndPrev.Count > 0)
            {
                entering = ClassicGeo.DifferenceEx(entering, curAndPrev);
            }

            PolygonSet exiting = curAndPrev;
            if (exiting.Count > 0 && curAndNext.Count > 0)
            {
                exiting = ClassicGeo.DifferenceEx(exiting, curAndNext);
            }

            var covered = new List<PolygonSet>();
            Append(covered, persistent);
            Append(covered, entering);
            Append(covered, exiting);
            PolygonSet coveredSet = UnionIfMany(covered);
            PolygonSet isolated = coveredSet.Count == 0 ? cur : ClassicGeo.DifferenceEx(cur, coveredSet);

            var assigned = new List<PolygonSet>();
            Append(assigned, persistent);
            if (isLowest)
            {
                Append(assigned, exiting);
            }

            if (isHighest)
            {
                Append(assigned, entering);
                Append(assigned, isolated);
            }

            output[e] = UnionIfMany(assigned);
        }

        return output;
    }

    /// <summary>〔<c>append_fixed_masks_for_pass</c>〕把本遍分到的物理涂色并入子层的固定掩码；有并入时返回 true。</summary>
    private static bool AppendFixedMasksForPass(List<PolygonSet>[] planFixed, PolygonSet[] fixedState, PolygonSet[] prevFixed, PolygonSet[] nextFixed, int passIdx, int numPasses)
    {
        PolygonSet[] forPass = TransitionFixedMasksForPass(fixedState, prevFixed, nextFixed, passIdx, numPasses);
        bool appended = false;
        for (int e = 0; e < forPass.Length && e < planFixed.Length; e++)
        {
            if (forPass[e].Count == 0)
            {
                continue;
            }

            planFixed[e].Add(forPass[e]);
            appended = true;
        }

        return appended;
    }

    // ---- 计划〔<c>build_local_z_plan</c>〕 ----

    /// <summary>建计划时的子层（掩码按物理耗材先收集、按原版时机求并）。</summary>
    private sealed class Draft
    {
        public int LayerId;
        public int PassIndex;
        public bool SplitInterval;
        public double ZLo;
        public double ZHi;
        public double PrintZ;
        public double FlowHeight;
        public int DependencyGroup;
        public int DependencyOrder;
        public List<PolygonSet>[] Painted = [];
        public List<PolygonSet>[] Fixed = [];
        public PolygonSet BaseMasks = PolygonSet.Empty;

        public static Draft Create(int numPhysical)
        {
            var d = new Draft { Painted = new List<PolygonSet>[numPhysical], Fixed = new List<PolygonSet>[numPhysical] };
            for (int e = 0; e < numPhysical; e++)
            {
                d.Painted[e] = [];
                d.Fixed[e] = [];
            }

            return d;
        }

        public static void UnionEach(List<PolygonSet>[] masks)
        {
            for (int e = 0; e < masks.Length; e++)
            {
                if (Polys(masks[e]) > 1)
                {
                    masks[e] = [ClassicGeo.UnionEx([.. masks[e]])];
                }
            }
        }

        public bool AnyFixed()
        {
            foreach (List<PolygonSet> m in Fixed)
            {
                if (Polys(m) > 0)
                {
                    return true;
                }
            }

            return false;
        }

        public LocalZSubLayer Seal()
        {
            var painted = new PolygonSet[Painted.Length];
            var fixedMasks = new PolygonSet[Fixed.Length];
            for (int e = 0; e < Painted.Length; e++)
            {
                painted[e] = Concat(Painted[e]);
                fixedMasks[e] = Concat(Fixed[e]);
            }

            return new LocalZSubLayer
            {
                LayerId = LayerId, PassIndex = PassIndex, SplitInterval = SplitInterval, ZLo = ZLo, ZHi = ZHi, PrintZ = PrintZ, FlowHeight = FlowHeight,
                DependencyGroup = DependencyGroup, DependencyOrder = DependencyOrder, PaintedMasksByExtruder = painted, FixedPaintedMasksByExtruder = fixedMasks, BaseMasks = BaseMasks,
            };
        }
    }

    /// <summary>
    /// 〔<c>build_local_z_plan</c>〕按层建 Local-Z 区间与子层遍。条件：Local-Z 开或有 Z 渐变行；层数与分割层数一致；N ≥ 1。
    /// 每层：合格混色行的状态区域（首层不拆）决定"主行"（面积最大）；多个合格行同层且至少一行要拆时各行独立拆（隔离模式），否则按主行拆一套公共遍高；
    /// 各遍把混色状态区域分到物理耗材。Z 渐变行按其在物体中的连续层段取 t = (2k + 1) / 2N 插值 A 的比例。
    /// 结果的 Z 为 mm（double）：区间 z_lo = 层顶 − 层厚，层顶 / 层厚由 nm 除以 1e6 得到（本库层边界已按 nm 取整，原版为 double 累加，差在 1e-6 mm 以内）。计划为空时返回 null。
    /// </summary>
    public static LocalZPlan? Build(MixedSlicing mixed, MixedLocalZSettings settings, IReadOnlyList<PolygonSet[]?> segmentation, IReadOnlyList<LocalZLayerInput> layers, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(mixed);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(segmentation);
        ArgumentNullException.ThrowIfNull(layers);
        if (layers.Count == 0 || segmentation.Count != layers.Count)
        {
            return null;
        }

        bool localZMode = settings.Mode;
        bool wholeObjects = settings.WholeObjects;
        bool directMulticolor = settings.DirectMulticolor;
        MixedFilamentManager mgr = mixed.Setup.Manager;
        if (!localZMode && !HasGradientRow(mgr))
        {
            return null;
        }

        // coordf_t 读入后夹值：max(0.01f, lo)（0.01f 按 float 转 double）、max(lo, hi)、首选层高 ≥ 0。
        double mixedLower = Math.Max((double)0.01f, settings.MixedLower);
        double mixedUpper = Math.Max(mixedLower, settings.MixedUpper);
        double preferredA = Math.Max(0.0, settings.PreferredA);
        double preferredB = Math.Max(0.0, settings.PreferredB);
        int numPhysical = mixed.Physical;
        if (numPhysical == 0)
        {
            return null;
        }

        List<MixedFilament> rows = mgr.MixedFilaments;
        int rowCount = rows.Count;
        var rowDirectIds = new List<uint>[rowCount];
        var rowDirectWeights = new List<int>[rowCount];
        var rowDirectError = new List<double>[rowCount];
        var rowDirect = new bool[rowCount];
        for (int r = 0; r < rowCount; r++)
        {
            rowDirectIds[r] = [];
            rowDirectWeights[r] = [];
            rowDirectError[r] = [];
        }

        if (directMulticolor && preferredA <= Epsilon && preferredB <= Epsilon)
        {
            for (int r = 0; r < rowCount; r++)
            {
                if (DirectMulticolorRow(rows[r], numPhysical, out List<uint> ids, out List<int> weights))
                {
                    rowDirectIds[r] = ids;
                    rowDirectWeights[r] = weights;
                    rowDirect[r] = true;
                    for (int k = 0; k < ids.Count; k++)
                    {
                        rowDirectError[r].Add(0.0);
                    }
                }
            }
        }

        // 点彩行检查：pointillism_sequence_for_row 恒空，点彩行数恒为 0，不跳过。

        var rowPairCycles = new List<ActivePair>[rowCount];
        var rowUsesLayerCyclePair = new bool[rowCount];
        for (int r = 0; r < rowCount; r++)
        {
            rowPairCycles[r] = rowDirect[r] ? [] : PairCycleForRow(rows[r], numPhysical);
            rowUsesLayerCyclePair[r] = rowPairCycles[r].Count > 0;
        }

        var intervals = new List<LocalZInterval>(layers.Count);
        var plans = new List<LocalZSubLayer>();
        var rowCadenceIndex = new int[rowCount];
        var rowLayerCycleIndex = new int[rowCount];
        var rowActivePrevLayer = new bool[rowCount];

        var perRowGradientLayers = new List<int>[rowCount];
        for (int r = 0; r < rowCount; r++)
        {
            perRowGradientLayers[r] = [];
        }

        for (int scan = 0; scan < segmentation.Count; scan++)
        {
            var activeScan = new bool[rowCount];
            PolygonSet[]? layerSeg = segmentation[scan];
            int channels = layerSeg?.Length ?? 0;
            for (int c = 0; c < channels; c++)
            {
                if (Chan(layerSeg, c).Count == 0 || !mixed.IsMixed1((uint)c))
                {
                    continue;
                }

                int mixedIdx = mgr.MixedIndexFromFilamentId((uint)c, numPhysical);
                if (mixedIdx < 0 || mixedIdx >= rowCount)
                {
                    continue;
                }

                activeScan[mixedIdx] = true;
            }

            for (int r = 0; r < rowCount; r++)
            {
                MixedFilament mf = rows[r];
                if (!mf.GradientEnabled || mf.ComponentA == mf.ComponentB || !activeScan[r])
                {
                    continue;
                }

                perRowGradientLayers[r].Add(scan);
            }
        }

        for (int r = 0; r < rowCount; r++)
        {
            MixedFilament mf = rows[r];
            if (!mf.GradientEnabled || mf.ComponentA == mf.ComponentB)
            {
                continue;
            }

            // 扫描按层升序加入，已有序且无重复（原版再 sort + unique）。
            perRowGradientLayers[r] = MixedFilamentManager.FillContinuousLayerRange(perRowGradientLayers[r]);
        }

        // Z 渐变行本层的 A / B 子层高度：t = (2·idx + 1) / (2·N)，r_a = start + (end − start)·t 夹到 [0.01, 0.99]。
        bool GradientHeights(int r, int layerId, double baseHeight, out double hA, out double hB)
        {
            hA = 0.0;
            hB = 0.0;
            if (r >= rowCount || baseHeight <= Epsilon)
            {
                return false;
            }

            MixedFilament mf = rows[r];
            if (!mf.GradientEnabled || mf.ComponentA == mf.ComponentB)
            {
                return false;
            }

            List<int> run = perRowGradientLayers[r];
            if (run.Count == 0)
            {
                return false;
            }

            int first = run[0];
            int last = run[^1];
            if (layerId < first || layerId > last)
            {
                return false;
            }

            int idx = layerId - first;
            int count = last - first + 1;
            double t = count > 0 ? ((2.0 * idx) + 1.0) / (2.0 * count) : 0.5;
            double rA = (double)mf.GradientStart + (((double)mf.GradientEnd - (double)mf.GradientStart) * t);
            rA = Math.Max(0.01, Math.Min(0.99, rA));
            hA = rA * baseHeight;
            hB = (1.0 - rA) * baseHeight;
            return true;
        }

        const bool ForceHeightResolve = true;
        for (int layerId = 0; layerId < layers.Count; layerId++)
        {
            ct.ThrowIfCancellationRequested();
            LocalZLayerInput layer = layers[layerId];
            PolygonSet[]? seg = segmentation[layerId];
            int channels = seg?.Length ?? 0;
            double printZ = layer.TopNm / 1e6;
            double height = (layer.TopNm - layer.BottomNm) / 1e6;
            var interval = new LocalZInterval
            {
                LayerId = layerId, ZLo = printZ - height, ZHi = printZ, BaseHeight = height, SublayerHeight = height, FirstSublayerIdx = plans.Count,
            };

            var mixedParts = new List<PolygonSet>();
            var rowActive = new bool[rowCount];
            int dominantIdx = -1;
            double dominantArea = -1.0;
            double dominantHA = 0.0;
            double dominantHB = 0.0;
            bool dominantValid = false;
            bool dominantIsGradient = false;
            for (int c = 0; c < channels; c++)
            {
                PolygonSet state = Chan(seg, c);
                if (state.Count == 0 || !mixed.IsMixed1((uint)c))
                {
                    continue;
                }

                int mixedIdx = mgr.MixedIndexFromFilamentId((uint)c, numPhysical);
                if (mixedIdx < 0 || mixedIdx >= rowCount || !EligibleRow(rows[mixedIdx]))
                {
                    continue;
                }

                interval.HasMixedPaint = true;
                rowActive[mixedIdx] = true;
                Append(mixedParts, state);
                double area = Math.Abs((double)state.Area2() / 2.0);
                if (area > dominantArea)
                {
                    dominantArea = area;
                    dominantIdx = mixedIdx;
                }
            }

            for (int r = 0; r < rowCount; r++)
            {
                if (rowActive[r] && !rowActivePrevLayer[r])
                {
                    if (rowDirect[r] && rowDirectError[r].Count == rowDirectIds[r].Count)
                    {
                        for (int k = 0; k < rowDirectError[r].Count; k++)
                        {
                            rowDirectError[r][k] = 0.0;
                        }
                    }

                    rowCadenceIndex[r] = 0;
                    rowLayerCycleIndex[r] = 0;
                }
            }

            var rowActivePairs = new ActivePair[rowCount];
            Array.Fill(rowActivePairs, ActivePair.Default);
            for (int r = 0; r < rowCount; r++)
            {
                if (!rowActive[r] || !EligibleRow(rows[r]) || rowDirect[r])
                {
                    continue;
                }

                int cadence = rowUsesLayerCyclePair[r] ? rowLayerCycleIndex[r] : rowCadenceIndex[r];
                rowActivePairs[r] = DeriveActivePair(rows[r], rowPairCycles[r], cadence);
            }

            if (dominantIdx >= 0)
            {
                ActivePair dp = rowActivePairs[dominantIdx];
                int dominantMixB = dp.ValidPair(numPhysical) ? dp.MixBPercent : rows[dominantIdx].MixBPercent;
                if (!rowDirect[dominantIdx])
                {
                    dominantIsGradient = GradientHeights(dominantIdx, layerId, interval.BaseHeight, out dominantHA, out dominantHB);
                    if (!dominantIsGradient)
                    {
                        (dominantHA, dominantHB) = LocalZPassHeights.GradientComponentHeights(dominantMixB, mixedLower, mixedUpper);
                    }

                    dominantValid = true;
                }
            }

            PolygonSet mixedMasks = Union(mixedParts);
            if (layerId == 0)
            {
                interval.HasMixedPaint = false;
            }

            PolygonSet baseMasks = layer.Slices;
            if (interval.HasMixedPaint && baseMasks.Count > 0 && mixedMasks.Count > 0)
            {
                baseMasks = ClassicGeo.DifferenceEx(baseMasks, mixedMasks);
                if (baseMasks.Count > 0)
                {
                    baseMasks = Opening5Eps(baseMasks);
                }
            }

            int activeMixedRows = 0;
            foreach (bool a in rowActive)
            {
                activeMixedRows += a ? 1 : 0;
            }

            // 各行的状态区域（非渐变行只在 Local-Z 开时参与拆分）与物理涂色（整物体或主行为渐变时不入拆分域）。
            var rowStateParts = new List<PolygonSet>[rowCount];
            var rowStateIds = new uint[rowCount];
            var fixedParts = new List<PolygonSet>[numPhysical];
            for (int r = 0; r < rowCount; r++)
            {
                rowStateParts[r] = [];
            }

            for (int e = 0; e < numPhysical; e++)
            {
                fixedParts[e] = [];
            }

            for (int c = 0; c < channels; c++)
            {
                PolygonSet state = Chan(seg, c);
                if (state.Count == 0)
                {
                    continue;
                }

                if (c >= 1 && c <= numPhysical)
                {
                    if (!wholeObjects && !dominantIsGradient)
                    {
                        Append(fixedParts[c - 1], state);
                    }

                    continue;
                }

                if (!mixed.IsMixed1((uint)c))
                {
                    continue;
                }

                int mixedIdx = mgr.MixedIndexFromFilamentId((uint)c, numPhysical);
                if (mixedIdx < 0 || mixedIdx >= rowCount || !rowActive[mixedIdx] || !EligibleRow(rows[mixedIdx]))
                {
                    continue;
                }

                bool rowIsGradient = GradientHeights(mixedIdx, layerId, interval.BaseHeight, out _, out _);
                if (!rowIsGradient && !localZMode)
                {
                    continue; // 非渐变行在 Local-Z 关时走普通路径
                }

                rowStateIds[mixedIdx] = (uint)c;
                Append(rowStateParts[mixedIdx], state);
            }

            var rowStateMasks = new PolygonSet[rowCount];
            for (int r = 0; r < rowCount; r++)
            {
                rowStateMasks[r] = UnionIfMany(rowStateParts[r]);
            }

            var fixedState = new PolygonSet[numPhysical];
            for (int e = 0; e < numPhysical; e++)
            {
                fixedState[e] = UnionIfMany(fixedParts[e]);
            }

            PolygonSet[] prevFixed = layerId > 0 ? FixedStateMasksByExtruder(segmentation[layerId - 1], numPhysical) : Empties(numPhysical);
            PolygonSet[] nextFixed = layerId + 1 < segmentation.Count ? FixedStateMasksByExtruder(segmentation[layerId + 1], numPhysical) : Empties(numPhysical);

            var fixedUnionParts = new List<PolygonSet>();
            foreach (PolygonSet s in fixedState)
            {
                Append(fixedUnionParts, s);
            }

            PolygonSet fixedUnion = UnionIfMany(fixedUnionParts);
            if (interval.HasMixedPaint && wholeObjects && fixedUnion.Count > 0)
            {
                if (baseMasks.Count > 0)
                {
                    baseMasks = ClassicGeo.DifferenceEx(baseMasks, fixedUnion);
                    if (baseMasks.Count > 0)
                    {
                        baseMasks = Opening5Eps(baseMasks);
                    }
                }

                var withFixed = new List<PolygonSet>();
                Append(withFixed, mixedMasks);
                Append(withFixed, fixedUnion);
                mixedMasks = UnionIfMany(withFixed);
            }

            if (wholeObjects && fixedUnion.Count > 0)
            {
                PolygonSet guard = ClassicGeo.OffsetEx(fixedUnion, (float)(WholeObjectFixedGuardMm / 1e-6));
                guard = guard.Count == 0 ? fixedUnion : UnionIfMany(guard);
                for (int r = 0; r < rowCount; r++)
                {
                    if (rowStateMasks[r].Count == 0)
                    {
                        continue;
                    }

                    rowStateMasks[r] = UnionIfMany(ClassicGeo.DifferenceEx(rowStateMasks[r], guard));
                }
            }

            var isolatedRowPasses = new List<double>[rowCount];
            bool isolatedMultiRowMode = false;
            if (interval.HasMixedPaint && activeMixedRows > 1)
            {
                int isolatedRowsWithSplit = 0;
                for (int r = 0; r < rowCount; r++)
                {
                    if (!rowActive[r])
                    {
                        continue;
                    }

                    List<double> rowPasses;
                    if (preferredA > Epsilon || preferredB > Epsilon)
                    {
                        rowPasses = LocalZPassHeights.Preferred(interval.BaseHeight, mixedLower, mixedUpper, preferredA, preferredB);
                    }
                    else if (rowDirect[r])
                    {
                        rowPasses = LocalZPassHeights.DirectMulticolor(rows[r], rowDirectWeights[r], interval.BaseHeight, mixedLower, mixedUpper, rowDirectIds[r].Count);
                    }
                    else
                    {
                        ActivePair ap = rowActivePairs[r];
                        int rowMixB = ap.ValidPair(numPhysical) ? ap.MixBPercent : rows[r].MixBPercent;
                        bool rowIsGradient = GradientHeights(r, layerId, interval.BaseHeight, out double rowHA, out double rowHB);
                        if (!rowIsGradient)
                        {
                            (rowHA, rowHB) = LocalZPassHeights.GradientComponentHeights(rowMixB, mixedLower, mixedUpper);
                        }

                        if (rowIsGradient)
                        {
                            (rowHA, rowHB) = (rowHB, rowHA);
                        }

                        rowPasses = rowIsGradient || ap.UsesLayerCycleSequence
                            ? LocalZPassHeights.TwoPass(interval.BaseHeight, mixedLower, mixedUpper, rowHA, rowHB)
                            : LocalZPassHeights.Alternating(interval.BaseHeight, mixedLower, mixedUpper, rowHA, rowHB);
                    }

                    if (rowPasses.Count == 0)
                    {
                        rowPasses.Add(interval.BaseHeight);
                    }

                    if (!LocalZPassHeights.Sanitize(rowPasses, interval.BaseHeight, mixedLower, mixedUpper))
                    {
                        rowPasses = LocalZPassHeights.Uniform(interval.BaseHeight, mixedLower, mixedUpper);
                    }

                    if (rowPasses.Count > 1)
                    {
                        ++isolatedRowsWithSplit;
                    }

                    isolatedRowPasses[r] = rowPasses;
                }

                isolatedMultiRowMode = isolatedRowsWithSplit > 0;
            }

            List<double> passHeights = [];
            if (interval.HasMixedPaint && !isolatedMultiRowMode)
            {
                if (preferredA <= Epsilon && preferredB <= Epsilon)
                {
                    if (dominantIdx >= 0 && rowDirect[dominantIdx])
                    {
                        passHeights = LocalZPassHeights.DirectMulticolor(rows[dominantIdx], rowDirectWeights[dominantIdx], interval.BaseHeight, mixedLower, mixedUpper, rowDirectIds[dominantIdx].Count);
                    }
                    else if (dominantValid)
                    {
                        if (dominantIsGradient)
                        {
                            // 渐变：固定两遍、先 B，高度互换。
                            passHeights = LocalZPassHeights.TwoPass(interval.BaseHeight, mixedLower, mixedUpper, dominantHB, dominantHA);
                        }
                        else
                        {
                            bool dominantUsesPairCycle = dominantIdx >= 0 && rowActivePairs[dominantIdx].UsesLayerCycleSequence;
                            passHeights = dominantUsesPairCycle
                                ? LocalZPassHeights.TwoPass(interval.BaseHeight, mixedLower, mixedUpper, dominantHA, dominantHB)
                                : LocalZPassHeights.Alternating(interval.BaseHeight, mixedLower, mixedUpper, dominantHA, dominantHB);
                        }
                    }
                    else
                    {
                        passHeights = LocalZPassHeights.Uniform(interval.BaseHeight, mixedLower, mixedUpper);
                    }
                }
                else
                {
                    passHeights = LocalZPassHeights.Preferred(interval.BaseHeight, mixedLower, mixedUpper, preferredA, preferredB);
                }
            }
            else
            {
                passHeights.Add(interval.BaseHeight);
            }

            if (interval.HasMixedPaint && !LocalZPassHeights.Sanitize(passHeights, interval.BaseHeight, mixedLower, mixedUpper))
            {
                passHeights = LocalZPassHeights.Uniform(interval.BaseHeight, mixedLower, mixedUpper);
            }

            // 自动两遍时薄遍在下，节拍顺序跨层稳定（渐变行除外）。
            if (!dominantIsGradient && interval.HasMixedPaint && preferredA <= Epsilon && preferredB <= Epsilon && passHeights.Count == 2 && passHeights[0] > passHeights[1])
            {
                (passHeights[0], passHeights[1]) = (passHeights[1], passHeights[0]);
            }

            bool splitInterval = interval.HasMixedPaint && (isolatedMultiRowMode || passHeights.Count > 1);

            List<Draft> WholeObjectFixedPlans(int firstPassIndex)
            {
                var fixedPlans = new List<Draft>();
                if (!wholeObjects || fixedUnion.Count == 0 || interval.BaseHeight <= Epsilon)
                {
                    return fixedPlans;
                }

                double[] cuts = [interval.ZLo, interval.ZLo + (0.5 * interval.BaseHeight), interval.ZHi];
                int fixedPassCount = cuts.Length - 1;
                int fixedDependencyGroup = rowCount + 1;
                for (int fp = 0; fp < fixedPassCount; fp++)
                {
                    double zLo = cuts[fp];
                    double zHi = cuts[fp + 1];
                    double ph = zHi - zLo;
                    if (ph <= Epsilon)
                    {
                        continue;
                    }

                    PolygonSet[] forPass = TransitionFixedMasksForPass(fixedState, prevFixed, nextFixed, fp, fixedPassCount);
                    Draft d = Draft.Create(numPhysical);
                    d.LayerId = layerId;
                    d.PassIndex = firstPassIndex + fixedPlans.Count;
                    d.SplitInterval = true;
                    d.ZLo = zLo;
                    d.ZHi = zHi;
                    d.PrintZ = zHi;
                    d.FlowHeight = ph;
                    d.DependencyGroup = fixedDependencyGroup;
                    d.DependencyOrder = fp;
                    bool has = false;
                    for (int e = 0; e < forPass.Length && e < d.Fixed.Length; e++)
                    {
                        if (forPass[e].Count == 0)
                        {
                            continue;
                        }

                        d.Fixed[e].Add(forPass[e]);
                        has = true;
                    }

                    if (!has)
                    {
                        continue;
                    }

                    Draft.UnionEach(d.Fixed);
                    fixedPlans.Add(d);
                }

                return fixedPlans;
            }

            if (splitInterval)
            {
                if (isolatedMultiRowMode)
                {
                    BuildIsolated();
                }
                else
                {
                    BuildShared();
                }
            }
            else
            {
                BuildSingle();
            }

            rowActivePrevLayer = rowActive;
            intervals.Add(interval);

            void BuildIsolated()
            {
                var isolated = new List<Draft>(Math.Max(2, activeMixedRows * 2));
                for (int r = 0; r < rowCount; r++)
                {
                    if (!rowActive[r] || rowStateMasks[r].Count == 0)
                    {
                        continue;
                    }

                    PolygonSet stateMasks = rowStateMasks[r];
                    List<double> rowPasses = isolatedRowPasses[r] is { Count: > 0 } raw ? raw : [interval.BaseHeight];
                    ActivePair ap = rowActivePairs[r];
                    bool usesDirect = rowDirect[r];
                    bool validPair = ap.ValidPair(numPhysical);
                    int orientationCadence = ap.UsesLayerCycleSequence ? rowLayerCycleIndex[r] : rowCadenceIndex[r];
                    List<uint> directSequence = usesDirect ? DirectMulticolorSequence(rowDirectIds[r], rowDirectWeights[r], rowPasses, rowDirectError[r]) : [];

                    bool startWithA = true;
                    if (!usesDirect && validPair && preferredA <= Epsilon && preferredB <= Epsilon)
                    {
                        bool rowIsGradient = GradientHeights(r, layerId, interval.BaseHeight, out double rowHA, out double rowHB);
                        if (!rowIsGradient)
                        {
                            (rowHA, rowHB) = LocalZPassHeights.GradientComponentHeights(ap.MixBPercent, mixedLower, mixedUpper);
                        }

                        startWithA = !rowIsGradient && LocalZPassHeights.ChooseStartWithComponentA(rowPasses, rowHA, rowHB, orientationCadence);
                    }

                    double zCursor = interval.ZLo;
                    bool rowUsed = false;
                    int rowDependencyOrder = 0;
                    for (int p = 0; p < rowPasses.Count; p++)
                    {
                        if (zCursor >= interval.ZHi - Epsilon)
                        {
                            break;
                        }

                        double ph = Math.Min(rowPasses[p], interval.ZHi - zCursor);
                        if (ph <= Epsilon)
                        {
                            continue;
                        }

                        double zNext = Math.Min(interval.ZHi, zCursor + ph);
                        Draft d = Draft.Create(numPhysical);
                        d.LayerId = layerId;
                        d.PassIndex = isolated.Count;
                        d.SplitInterval = true;
                        d.ZLo = zCursor;
                        d.ZHi = zNext;
                        d.PrintZ = zNext;
                        d.FlowHeight = ph;
                        d.DependencyGroup = r + 1;
                        d.DependencyOrder = rowDependencyOrder++;

                        uint target = 0;
                        if (usesDirect)
                        {
                            if (p < directSequence.Count)
                            {
                                target = directSequence[p];
                            }
                        }
                        else if (validPair)
                        {
                            bool even = (p % 2) == 0;
                            target = even ? (startWithA ? ap.ComponentA : ap.ComponentB) : (startWithA ? ap.ComponentB : ap.ComponentA);
                        }

                        if (target == 0 && rowStateIds[r] != 0)
                        {
                            int cadence = ap.UsesLayerCycleSequence ? rowLayerCycleIndex[r] : rowCadenceIndex[r];
                            target = mgr.Resolve(rowStateIds[r], numPhysical, cadence, (float)d.PrintZ, (float)d.FlowHeight, ForceHeightResolve);
                        }

                        if (target != 0 && target <= numPhysical)
                        {
                            d.Painted[target - 1].Add(stateMasks);
                        }

                        Draft.UnionEach(d.Painted);
                        isolated.Add(d);
                        rowUsed = true;
                        if (!usesDirect && !ap.UsesLayerCycleSequence)
                        {
                            ++rowCadenceIndex[r];
                        }

                        zCursor = zNext;
                    }

                    if (rowUsed && !usesDirect && ap.UsesLayerCycleSequence)
                    {
                        ++rowLayerCycleIndex[r];
                    }
                }

                if (isolated.Count == 0)
                {
                    return;
                }

                Comparison<Draft> byZ = (l, rr) =>
                {
                    if (Math.Abs(l.PrintZ - rr.PrintZ) > Epsilon)
                    {
                        return l.PrintZ.CompareTo(rr.PrintZ);
                    }

                    if (Math.Abs(l.ZLo - rr.ZLo) > Epsilon)
                    {
                        return l.ZLo.CompareTo(rr.ZLo);
                    }

                    return l.PassIndex.CompareTo(rr.PassIndex);
                };
                StableSort.Sort(isolated, Comparer<Draft>.Create(byZ));
                List<Draft> fixedPlans = WholeObjectFixedPlans(isolated.Count);
                if (fixedPlans.Count > 0)
                {
                    isolated.AddRange(fixedPlans);
                    StableSort.Sort(isolated, Comparer<Draft>.Create(byZ));
                }

                double minFlow = isolated[0].FlowHeight;
                for (int k = 0; k < isolated.Count; k++)
                {
                    Draft d = isolated[k];
                    d.PassIndex = k;
                    minFlow = Math.Min(minFlow, d.FlowHeight);
                    if (wholeObjects)
                    {
                        AppendFixedMasksForPass(d.Fixed, fixedState, prevFixed, nextFixed, k, isolated.Count);
                    }

                    Draft.UnionEach(d.Painted);
                    Draft.UnionEach(d.Fixed);
                }

                isolated[^1].BaseMasks = baseMasks;
                interval.SublayerHeight = minFlow;
                foreach (Draft d in isolated)
                {
                    plans.Add(d.Seal());
                    ++interval.SublayerCount;
                }
            }

            void BuildShared()
            {
                var startWithA = new bool[rowCount];
                Array.Fill(startWithA, true);
                var rowIsGradientVec = new bool[rowCount];
                var rowDirectPassSequences = new List<uint>[rowCount];
                int singleDependencyGroup = 0;
                int activeDependencyRows = 0;
                for (int r = 0; r < rowCount; r++)
                {
                    if (rowStateMasks[r].Count == 0 || rowStateIds[r] == 0)
                    {
                        continue;
                    }

                    ++activeDependencyRows;
                    singleDependencyGroup = r + 1;
                }

                if (activeDependencyRows != 1)
                {
                    singleDependencyGroup = 0;
                }

                if (preferredA <= Epsilon && preferredB <= Epsilon)
                {
                    for (int r = 0; r < rowCount; r++)
                    {
                        if (!rowActive[r] || !EligibleRow(rows[r]))
                        {
                            continue;
                        }

                        if (rowDirect[r])
                        {
                            rowDirectPassSequences[r] = DirectMulticolorSequence(rowDirectIds[r], rowDirectWeights[r], passHeights, rowDirectError[r]);
                            continue;
                        }

                        ActivePair ap = rowActivePairs[r];
                        if (!ap.ValidPair(numPhysical))
                        {
                            continue;
                        }

                        int orientationCadence = ap.UsesLayerCycleSequence ? rowLayerCycleIndex[r] : rowCadenceIndex[r];
                        bool rowIsGradient = GradientHeights(r, layerId, interval.BaseHeight, out double rowHA, out double rowHB);
                        if (!rowIsGradient)
                        {
                            (rowHA, rowHB) = LocalZPassHeights.GradientComponentHeights(ap.MixBPercent, mixedLower, mixedUpper);
                        }

                        rowIsGradientVec[r] = rowIsGradient;
                        startWithA[r] = !rowIsGradient && LocalZPassHeights.ChooseStartWithComponentA(passHeights, rowHA, rowHB, orientationCadence);
                    }
                }

                // 主行为渐变时，非渐变行整层预解析一次（渐变的互换遍高会让高度加权解析逐遍跳动）。
                var nonGradientExtruder = new uint[rowCount];
                if (dominantIsGradient)
                {
                    for (int r = 0; r < rowCount; r++)
                    {
                        if (!rowActive[r] || rowIsGradientVec[r] || rowStateIds[r] == 0)
                        {
                            continue;
                        }

                        nonGradientExtruder[r] = mgr.Resolve(rowStateIds[r], numPhysical, rowCadenceIndex[r], (float)interval.ZHi, (float)interval.BaseHeight, ForceHeightResolve);
                    }
                }

                double zCursor = interval.ZLo;
                int passIdx = 0;
                double minPass = passHeights[0];
                foreach (double h in passHeights)
                {
                    minPass = Math.Min(minPass, h);
                }

                interval.SublayerHeight = minPass;
                var rowSeenSequenceInInterval = new bool[rowCount];
                var nonGradientRowDone = new bool[rowCount];
                foreach (double nominal in passHeights)
                {
                    if (zCursor >= interval.ZHi - Epsilon)
                    {
                        break;
                    }

                    double ph = Math.Min(nominal, interval.ZHi - zCursor);
                    double zNext = Math.Min(interval.ZHi, zCursor + ph);
                    Draft d = Draft.Create(numPhysical);
                    d.LayerId = layerId;
                    d.PassIndex = passIdx;
                    d.SplitInterval = true;
                    d.ZLo = zCursor;
                    d.ZHi = zNext;
                    d.PrintZ = zNext;
                    d.FlowHeight = ph;
                    d.DependencyGroup = singleDependencyGroup;
                    d.DependencyOrder = passIdx;
                    var rowSeenInPass = new bool[rowCount];
                    for (int r = 0; r < rowCount; r++)
                    {
                        PolygonSet stateMasks = rowStateMasks[r];
                        uint stateId = rowStateIds[r];
                        if (stateMasks.Count == 0 || stateId == 0 || !EligibleRow(rows[r]))
                        {
                            continue;
                        }

                        ActivePair ap = rowActivePairs[r];
                        bool usesDirect = rowDirect[r];

                        // 主行为渐变时非渐变行只进第一遍。
                        if (dominantIsGradient && !rowIsGradientVec[r] && nonGradientRowDone[r])
                        {
                            continue;
                        }

                        rowSeenInPass[r] = true;
                        if (!usesDirect && ap.UsesLayerCycleSequence)
                        {
                            rowSeenSequenceInInterval[r] = true;
                        }

                        uint target = 0;
                        if (usesDirect)
                        {
                            if (rowDirectPassSequences[r] is { } seq && passIdx < seq.Count)
                            {
                                target = seq[passIdx];
                            }
                        }
                        else if (ap.ValidPair(numPhysical) && (rowIsGradientVec[r] || !dominantIsGradient))
                        {
                            bool startA = startWithA[r];
                            bool even = (passIdx % 2) == 0;
                            target = even ? (startA ? ap.ComponentA : ap.ComponentB) : (startA ? ap.ComponentB : ap.ComponentA);
                        }

                        if (target == 0)
                        {
                            if (!rowIsGradientVec[r] && nonGradientExtruder[r] != 0)
                            {
                                target = nonGradientExtruder[r];
                            }
                            else
                            {
                                int cadence = ap.UsesLayerCycleSequence ? rowLayerCycleIndex[r] : rowCadenceIndex[r];
                                target = mgr.Resolve(stateId, numPhysical, cadence, (float)d.PrintZ, (float)d.FlowHeight, ForceHeightResolve);
                            }
                        }

                        if (target == 0 || target > numPhysical)
                        {
                            continue;
                        }

                        d.Painted[target - 1].Add(stateMasks);
                        if (!rowIsGradientVec[r])
                        {
                            nonGradientRowDone[r] = true;
                        }
                    }

                    if (wholeObjects)
                    {
                        AppendFixedMasksForPass(d.Fixed, fixedState, prevFixed, nextFixed, passIdx, passHeights.Count);
                    }

                    Draft.UnionEach(d.Painted);
                    Draft.UnionEach(d.Fixed);
                    if (zNext >= interval.ZHi - Epsilon)
                    {
                        d.BaseMasks = baseMasks;
                    }

                    plans.Add(d.Seal());
                    ++interval.SublayerCount;
                    ++passIdx;
                    for (int r = 0; r < rowCount; r++)
                    {
                        if (rowSeenInPass[r] && (rowIsGradientVec[r] || !dominantIsGradient) && !rowUsesLayerCyclePair[r] && !rowDirect[r])
                        {
                            ++rowCadenceIndex[r];
                        }
                    }

                    zCursor = zNext;
                }

                foreach (Draft fixedPlan in WholeObjectFixedPlans(passIdx))
                {
                    interval.SublayerHeight = Math.Min(interval.SublayerHeight, fixedPlan.FlowHeight);
                    plans.Add(fixedPlan.Seal());
                    ++interval.SublayerCount;
                }

                for (int r = 0; r < rowCount; r++)
                {
                    if (rowSeenSequenceInInterval[r] && !rowDirect[r])
                    {
                        ++rowLayerCycleIndex[r];
                    }
                }
            }

            // 不拆：整层一遍，混色状态按强制高度加权解析（直接多色取序列第一项）。
            void BuildSingle()
            {
                Draft d = Draft.Create(numPhysical);
                d.LayerId = layerId;
                d.PassIndex = 0;
                d.SplitInterval = false;
                d.ZLo = interval.ZLo;
                d.ZHi = interval.ZHi;
                d.PrintZ = interval.ZHi;
                d.FlowHeight = interval.BaseHeight;
                d.DependencyOrder = 0;
                d.BaseMasks = baseMasks;
                var rowSeenInInterval = new bool[rowCount];
                for (int r = 0; r < rowCount; r++)
                {
                    PolygonSet stateMasks = rowStateMasks[r];
                    uint stateId = rowStateIds[r];
                    if (stateMasks.Count == 0 || stateId == 0 || !EligibleRow(rows[r]))
                    {
                        continue;
                    }

                    rowSeenInInterval[r] = true;
                    uint target = 0;
                    if (rowDirect[r])
                    {
                        List<uint> seq = DirectMulticolorSequence(rowDirectIds[r], rowDirectWeights[r], [interval.BaseHeight], rowDirectError[r]);
                        if (seq.Count > 0)
                        {
                            target = seq[0];
                        }
                    }
                    else
                    {
                        int cadence = rowUsesLayerCyclePair[r] ? rowLayerCycleIndex[r] : rowCadenceIndex[r];
                        target = mgr.Resolve(stateId, numPhysical, cadence, (float)d.PrintZ, (float)d.FlowHeight, ForceHeightResolve);
                    }

                    if (target == 0 || target > numPhysical)
                    {
                        continue;
                    }

                    d.Painted[target - 1].Add(stateMasks);
                }

                for (int e = 0; e < fixedState.Length; e++)
                {
                    if (fixedState[e].Count > 0)
                    {
                        d.Fixed[e].Add(fixedState[e]);
                    }
                }

                Draft.UnionEach(d.Painted);
                Draft.UnionEach(d.Fixed);
                plans.Add(d.Seal());
                interval.SublayerCount = 1;
                for (int r = 0; r < rowCount; r++)
                {
                    if (rowSeenInInterval[r] && !rowDirect[r])
                    {
                        if (rowUsesLayerCyclePair[r])
                        {
                            ++rowLayerCycleIndex[r];
                        }
                        else
                        {
                            ++rowCadenceIndex[r];
                        }
                    }
                }
            }
        }

        return intervals.Count > 0 && plans.Count > 0 ? new LocalZPlan(intervals, plans) : null;
    }
}
