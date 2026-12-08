using System;
using System.Collections.Generic;
using System.Linq;
using SlicerNet.Core.Paths;

namespace SlicerNet.Core.Pipeline;

/// <summary>
/// 输出层编排：P5a 阶段体末尾调用。合并全序中 <c>TopNm</c> 相同的连续一段为一个候选输出层；全部单元"不输出"的为空层；删除末尾连续的空层；
/// 其余按 Z 连续编号，层间距为与上一输出层的 Z 差。
/// </summary>
public static class OutputLayerPlanner
{
    /// <param name="rafts">有筏物体的筏规划（物体下标）：各筏层层顶作为只有支撑的输出层并入；与物体层 Z 相同（≤ ε）的并入该层。</param>
    /// <param name="headerOnlyTops">P3 求出的多头合层跳过的细层层顶；null 或空时没有只写层头的层。</param>
    /// <param name="fineTops">P3 求出的各实例细网格层顶（<see cref="OutputLayerPlan.FineTopsByInstance"/>），原样带给 P8。</param>
    public static OutputLayerPlan Build(LayerPlan plan, ReadOnlySpan<bool> notOutputBySlot, IReadOnlyDictionary<int, Slicing.RaftPlan>? rafts = null, IReadOnlyList<long>? headerOnlyTops = null, IReadOnlyDictionary<(int Obj, int Inst), long[]>? fineTops = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (notOutputBySlot.Length != plan.UnitCount)
        {
            throw new ArgumentException("one flag per slot", nameof(notOutputBySlot));
        }

        var candidates = new List<(long Z, int FirstRank, int Count, bool Empty)>();
        int m = 0;
        while (m < plan.UnitCount)
        {
            long z = plan.LayerOfSlot(plan.SlotAtRank(m)).TopNm;
            int start = m;
            bool empty = true;
            while (m < plan.UnitCount && plan.LayerOfSlot(plan.SlotAtRank(m)).TopNm == z)
            {
                empty &= notOutputBySlot[plan.SlotAtRank(m)];
                m++;
            }

            candidates.Add((z, start, m - start, empty));
        }

        int keep = candidates.Count;
        while (keep > 0 && candidates[keep - 1].Empty)
        {
            keep--;
        }

        var objectLayers = new List<(long Z, UnitRef[] Units, int FirstObject)>(keep);
        for (int k = 0; k < keep; k++)
        {
            (long z, int first, int count, _) = candidates[k];
            var units = new UnitRef[count];
            int firstObject = -1;
            for (int j = 0; j < count; j++)
            {
                units[j] = plan.UnitOfSlot(plan.SlotAtRank(first + j));
                int o = plan.GroupKey(units[j].Group).ObjectIndex.Value;
                firstObject = firstObject < 0 ? o : Math.Min(firstObject, o);
            }

            objectLayers.Add((z, units, firstObject));
        }

        List<(long Z, UnitRef[] Units, int FirstObject)> all = rafts is { Count: > 0 } ? WithRaft(objectLayers, rafts) : objectLayers;
        var layers = new OutputLayer[all.Count];
        long previousZ = 0;
        for (int k = 0; k < all.Count; k++)
        {
            (long z, UnitRef[] units, int firstObject) = all[k];
            layers[k] = new OutputLayer(k, z, z - previousZ, units) { FirstObject = firstObject };
            previousZ = z;
        }

        return new OutputLayerPlan(layers)
        {
            HeaderOnlyZs = HeaderOnly(layers, headerOnlyTops), RaftLiftsNm = rafts?.ToDictionary(r => r.Key, r => r.Value.LiftNm), FineTopsByInstance = fineTops,
        };
    }

    /// <summary>只写层头的层：严格位于首末输出层 Z 之间、与任一输出层 Z 相差大于 ε（100 nm）的细层层顶。原版只去掉开头没有挤出的层〔Lix GCode.cpp〕。</summary>
    private static long[] HeaderOnly(OutputLayer[] layers, IReadOnlyList<long>? tops)
    {
        const long Eps = 100;
        if (tops is null || tops.Count == 0 || layers.Length < 2)
        {
            return [];
        }

        var result = new List<long>();
        int k = 0;
        foreach (long z in tops)
        {
            if (z <= layers[0].ZNm + Eps || z >= layers[^1].ZNm - Eps)
            {
                continue;
            }

            while (k < layers.Length && layers[k].ZNm < z - Eps)
            {
                k++;
            }

            if (k < layers.Length && Math.Abs(layers[k].ZNm - z) <= Eps)
            {
                continue;
            }

            result.Add(z);
        }

        return [.. result];
    }

    /// <summary>筏层并入（Z 升序；与已有层 |Δz| ≤ 100 nm 的取已有层，第一个物体取两者较小）。</summary>
    private static List<(long Z, UnitRef[] Units, int FirstObject)> WithRaft(List<(long Z, UnitRef[] Units, int FirstObject)> objectLayers, IReadOnlyDictionary<int, Slicing.RaftPlan> rafts)
    {
        const long Eps = 100;
        var raft = new List<(long Z, int Object)>();
        foreach (KeyValuePair<int, Slicing.RaftPlan> r in rafts)
        {
            foreach (long z in r.Value.Tops)
            {
                raft.Add((z, r.Key));
            }
        }

        (long Z, int Object)[] ordered = [.. raft];
        Collections.StableSort.Sort(ordered.AsSpan());
        var result = new List<(long Z, UnitRef[] Units, int FirstObject)>(objectLayers.Count + ordered.Length);
        int m = 0;
        void AddRaft(long z, int o)
        {
            if (result.Count > 0 && Math.Abs(z - result[^1].Z) <= Eps)
            {
                (long pz, UnitRef[] pu, int po) = result[^1];
                result[^1] = (pz, pu, po < 0 ? o : Math.Min(po, o));
            }
            else
            {
                result.Add((z, [], o));
            }
        }

        foreach ((long z, UnitRef[] units, int firstObject) in objectLayers)
        {
            for (; m < ordered.Length && ordered[m].Z < z - Eps; m++)
            {
                AddRaft(ordered[m].Z, ordered[m].Object);
            }

            int fo = firstObject;
            for (; m < ordered.Length && ordered[m].Z <= z + Eps; m++)
            {
                fo = Math.Min(fo, ordered[m].Object); // 与物体层同 Z：并入该层
            }

            result.Add((z, units, fo));
        }

        for (; m < ordered.Length; m++)
        {
            AddRaft(ordered[m].Z, ordered[m].Object);
        }

        return result;
    }

    /// <summary>
    /// 最终输出层表：P6s 结束时把不在已有输出层上的支撑层 print_z 并入。|Δz| ≤ ε（100 nm）的并入已有层；其余（相距 ≤ ε 的先并为一个，取最低者）
    /// 插入为只有支撑的层（单元表为空，第一个物体取该 Z 上支撑所属物体的最小序号）。没有离网格支撑层时返回 null（不替换）。
    /// 生成时断言（违反为内部错误 70）：只有支撑的层不低于输出层 0、其上必有带单元的层，层厚不超过 <paramref name="maxStepNm"/> + ε。
    /// </summary>
    public static OutputLayerPlan? WithSupport(OutputLayerPlan baseline, Support.SupportPlan support, long maxStepNm)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(support);
        const long Eps = 100;
        var extra = new List<(long Z, int Object)>();
        foreach (Support.InstanceSupport inst in support.Instances)
        {
            foreach (Support.SupportLayer l in inst.Layers)
            {
                if (l.Units.Count > 0 && Find(baseline, l.PrintZNm, Eps) < 0)
                {
                    extra.Add((l.PrintZNm, inst.ObjectIndex.Value));
                }
            }
        }

        if (extra.Count == 0)
        {
            return null;
        }

        (long Z, int Object)[] ordered = [.. extra];
        Collections.StableSort.Sort(ordered.AsSpan());
        var merged = new List<(long Z, int Object)>();
        foreach ((long z, int o) in ordered)
        {
            if (merged.Count > 0 && z - merged[^1].Z <= Eps)
            {
                merged[^1] = (merged[^1].Z, Math.Min(merged[^1].Object, o));
            }
            else
            {
                merged.Add((z, o));
            }
        }

        if (baseline.Count == 0 || merged[0].Z < baseline[0].ZNm)
        {
            throw new InvalidOperationException("support layer at Z " + Nm(merged[0].Z) + " is below output layer 1 (ADR-048 item 7)");
        }

        if (merged[^1].Z > baseline[baseline.Count - 1].ZNm)
        {
            throw new InvalidOperationException("support layer at Z " + Nm(merged[^1].Z) + " is above the last object layer (ADR-048 item 5)");
        }

        var layers = new List<OutputLayer>(baseline.Count + merged.Count);
        long previousZ = 0;
        int m = 0;
        foreach (OutputLayer b in baseline.Layers)
        {
            for (; m < merged.Count && merged[m].Z < b.ZNm; m++)
            {
                (long z, int o) = merged[m];
                if (z - previousZ > maxStepNm + Eps)
                {
                    throw new InvalidOperationException("support-only output layer at Z " + Nm(z) + " is " + Nm(z - previousZ) + " above the previous layer, more than the maximum layer height " + Nm(maxStepNm) + " (ADR-048 item 10)");
                }

                layers.Add(new OutputLayer(layers.Count, z, z - previousZ, []) { FirstObject = o });
                previousZ = z;
            }

            var units = new UnitRef[b.Units.Length];
            b.Units.CopyTo(units);
            layers.Add(new OutputLayer(layers.Count, b.ZNm, b.ZNm - previousZ, units) { FirstObject = b.FirstObject });
            previousZ = b.ZNm;
        }

        return new OutputLayerPlan(layers);
    }

    /// <summary>
    /// 有塔且有筏时补只有塔片的输出层〔照 Lix ToolOrdering.cpp 筏间隙补层、相邻塔层间距超限补层〕：
    /// (1) 物体底以下最后一层与其上一层的 Z 差大于 <paramref name="maxLayerNm"/> + ε 时，在两者中点补一层；
    /// (2) 其后，层底在物体底以下的相邻两层 Z 差仍大于它时，反复在中点补层。
    /// 补出的层单元表为空、没有支撑；原版的塔层在塔顶之下全部相邻，我方 (2) 只在物体底以下做。没有补层时返回 null。
    /// </summary>
    public static OutputLayerPlan? WithTowerGapLayers(OutputLayerPlan plan, long objectBottomNm, long maxLayerNm)
    {
        ArgumentNullException.ThrowIfNull(plan);
        const long Eps = 100;
        if (plan.OffGridTowerBridgeNm is not null || plan.Count < 2 || maxLayerNm <= 0)
        {
            return null;
        }

        var z = new List<long>(plan.Count);
        var src = new List<int>(plan.Count); // 原层号，补出的层为 −1 − 其上一层原层号
        for (int j = 0; j < plan.Count; j++)
        {
            z.Add(plan[j].ZNm);
            src.Add(j);
        }

        // (1) 物体底以下最后一层与其上一层（原版：其上第一个有塔片的层，我方各层都有塔片）。
        for (int i = 0; i + 1 < z.Count; i++)
        {
            if (z[i] < objectBottomNm + Eps && z[i + 1] >= objectBottomNm + Eps)
            {
                if (z[i + 1] - z[i] > maxLayerNm + Eps)
                {
                    z.Insert(i + 1, (z[i] + z[i + 1]) / 2);
                    src.Insert(i + 1, -1 - src[i + 1]);
                }

                break;
            }
        }

        // (2) 相邻层间距超限：同一处补后再判，直到不超。
        for (int i = 0; i + 1 < z.Count && z[i] < objectBottomNm + Eps;)
        {
            if (z[i + 1] - z[i] > maxLayerNm + Eps)
            {
                int above = src[i + 1] >= 0 ? src[i + 1] : -1 - src[i + 1];
                z.Insert(i + 1, (z[i] + z[i + 1]) / 2);
                src.Insert(i + 1, -1 - above);
            }
            else
            {
                i++;
            }
        }

        if (z.Count == plan.Count)
        {
            return null;
        }

        var layers = new OutputLayer[z.Count];
        long previousZ = 0;
        for (int k = 0; k < z.Count; k++)
        {
            UnitRef[] units;
            int firstObject;
            if (src[k] >= 0)
            {
                OutputLayer b = plan[src[k]];
                units = new UnitRef[b.Units.Length];
                b.Units.CopyTo(units);
                firstObject = b.FirstObject;
            }
            else
            {
                units = [];
                firstObject = plan[-1 - src[k]].FirstObject;
            }

            layers[k] = new OutputLayer(k, z[k], z[k] - previousZ, units) { FirstObject = firstObject, TowerGap = src[k] < 0 };
            previousZ = z[k];
        }

        return new OutputLayerPlan(layers);
    }

    public static int Find(OutputLayerPlan plan, long z, long eps)
    {
        ArgumentNullException.ThrowIfNull(plan);
        int lo = 0, hi = plan.Count - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >>> 1;
            long zm = plan[mid].ZNm;
            if (zm < z - eps)
            {
                lo = mid + 1;
            }
            else if (zm > z + eps)
            {
                hi = mid - 1;
            }
            else
            {
                return mid;
            }
        }

        return -1;
    }

    private static string Nm(long nm) => Walls.WallFootprint.Mm(nm) + " mm";
}
