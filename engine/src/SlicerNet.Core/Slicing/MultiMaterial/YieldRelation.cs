using System;
using System.Collections.Generic;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Pipeline;

namespace SlicerNet.Core.Slicing.MultiMaterial;

/// <summary>让出关系的种类。</summary>
public enum YieldKind : byte
{
    /// <summary>thick(v) &lt; thick(u)：u 整体让出 v。</summary>
    Thinner = 0,

    /// <summary>thick(v) = thick(u) 且边界错开：按零件对判先后，u 的零件 P 只对胜过它的 v 的零件 Q 让出。</summary>
    Staggered = 1,
}

/// <summary>Y(u) 的一项（单元级）：让出对象 v 的 P4 槽位与种类。供求 Y(u)、成员断言与闭包；槽位中按零件逐边记录，见 <see cref="YieldEdge"/>。</summary>
public readonly record struct YieldEntry(int Slot, YieldKind Kind);

/// <summary><c>YieldSet</c> 的一条边：接收单元的 P4 槽位、u 中让出的零件、接收单元中胜过它的零件。层厚不同、整组让出时两个零件号都取 −1。按（接收单元合并序，让出零件，接收零件）升序。</summary>
public readonly record struct YieldEdge(int ReceiverSlot, int YieldingPart, int ReceivingPart);

/// <summary>单元的覆盖集 Cov(u) 与让出集 Y(u)。P4 求 Y(u)、P5a 重算用同一个函数、同样的输入，结果按 v 的合并序升序，与调度无关。<see cref="AssertMembers"/> 是另外写的成员断言，
/// 不调用本类的求法。</summary>
public static class YieldRelation
{
    /// <summary>Cov(u)：同一物体实例中层区间与 (b_u, t_u] 有正长度重叠的全部单元，含 u 自身，按合并序（<c>TopNm</c>，r，i）升序。
    /// M4 各组层集合相同时恰为 <see cref="LayerPlan.SameInstanceSlotsAtTop"/> 的同伴集。</summary>
    public static int[] Cover(LayerPlan plan, int slot)
    {
        ArgumentNullException.ThrowIfNull(plan);
        UnitRef u = plan.UnitOfSlot(slot);
        RegionGroupKey key = plan.GroupKey(u.Group);
        LayerSpec self = plan.LayerOfSlot(slot);
        var result = new List<int>();
        for (int r = 0; r < plan.GroupCount; r++)
        {
            var g = new RegionGroupId(r);
            RegionGroupKey k = plan.GroupKey(g);
            if (k.ObjectIndex != key.ObjectIndex || k.Instance != key.Instance)
            {
                continue;
            }

            ReadOnlySpan<LayerSpec> layers = plan.LayerSet(g).Layers;
            for (int i = 0; i < layers.Length; i++)
            {
                if (Math.Min(self.TopNm, layers[i].TopNm) - Math.Max(self.BottomNm, layers[i].BottomNm) > 0)
                {
                    result.Add(plan.Slot(g, i));
                }
            }
        }

        Collections.StableSort.Sort(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(result), Comparer<int>.Create((a, b) => plan.RankOfSlot(a).CompareTo(plan.RankOfSlot(b))));
        return [.. result];
    }

    /// <summary>
    /// Y(u)：Cov(u) 中满足 (1) v 所属组的层集合与 u 所属组不同；(2) thick(v) &lt; thick(u)，或 thick(v) = thick(u) 且 (b_v, t_v] ≠ (b_u, t_u] 的单元。
    /// 层区间与 u 完全相同的单元不入 Y(u)（情形 (A) 按 S-MT-002 零件归属）。
    /// 等厚错开时，v 只在它至少有一个零件胜过 u 的某个零件时计入（没有这样的零件时 u 对 v 无可让）。
    /// <paramref name="partsOf"/> 给出区域组的可打印零件序（P3 规划的组成员）。
    /// </summary>
    public static YieldEntry[] Compute(LayerPlan plan, int slot, Func<RegionGroupId, IReadOnlyList<PartIndex>> partsOf, OwnershipTable ownership)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(partsOf);
        ArgumentNullException.ThrowIfNull(ownership);
        UnitRef u = plan.UnitOfSlot(slot);
        LayerSpec su = plan.LayerOfSlot(slot);
        RegionGroupKey key = plan.GroupKey(u.Group);
        var result = new List<YieldEntry>();
        foreach (int v in Cover(plan, slot))
        {
            UnitRef uv = plan.UnitOfSlot(v);
            if (SameLayerSet(plan.LayerSet(uv.Group), plan.LayerSet(u.Group)))
            {
                continue;
            }

            LayerSpec sv = plan.LayerOfSlot(v);
            if (sv.ThicknessNm < su.ThicknessNm)
            {
                result.Add(new YieldEntry(v, YieldKind.Thinner));
            }
            else if (sv.ThicknessNm == su.ThicknessNm && (sv.BottomNm != su.BottomNm || sv.TopNm != su.TopNm)
                && AnyBeats(ownership, key, partsOf(uv.Group), partsOf(u.Group)))
            {
                result.Add(new YieldEntry(v, YieldKind.Staggered));
            }
        }

        return [.. result];
    }

    /// <summary>
    /// Y(u) 成员断言：逐个核对 v ∈ Y(u) 与 u 同一实例、z 向有正长度重叠、层集合不同，且
    /// thick(v) &lt; thick(u)（种类 Thinner），或 thick(v) = thick(u)、边界错开、v 有零件胜过 u 的零件（种类 Staggered）；集合按合并序严格升序、无重复。
    /// 只读 <see cref="LayerPlan"/> 的层区间与胜负表，与 <see cref="Compute"/> 分开写。失败为内部错误（退出码 70）。
    /// </summary>
    public static void AssertMembers(LayerPlan plan, int slot, ReadOnlySpan<YieldEntry> yieldSet, Func<RegionGroupId, IReadOnlyList<PartIndex>> partsOf, OwnershipTable ownership)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(partsOf);
        ArgumentNullException.ThrowIfNull(ownership);
        UnitRef u = plan.UnitOfSlot(slot);
        RegionGroupKey ku = plan.GroupKey(u.Group);
        LayerSpec a = plan.LayerOfSlot(slot);
        int previousRank = -1;
        foreach (YieldEntry e in yieldSet)
        {
            if (e.Slot < 0 || e.Slot >= plan.UnitCount)
            {
                Fail(slot, e, "slot out of range");
            }

            UnitRef v = plan.UnitOfSlot(e.Slot);
            RegionGroupKey kv = plan.GroupKey(v.Group);
            LayerSpec b = plan.LayerOfSlot(e.Slot);
            int rank = plan.RankOfSlot(e.Slot);
            if (rank <= previousRank)
            {
                Fail(slot, e, "not in strictly increasing merge order");
            }

            previousRank = rank;
            if (kv.ObjectIndex != ku.ObjectIndex || kv.Instance != ku.Instance)
            {
                Fail(slot, e, "different object instance");
            }

            long overlap = (b.TopNm < a.TopNm ? b.TopNm : a.TopNm) - (b.BottomNm > a.BottomNm ? b.BottomNm : a.BottomNm);
            if (overlap <= 0)
            {
                Fail(slot, e, "no positive z overlap");
            }

            ReadOnlySpan<LayerSpec> la = plan.LayerSet(u.Group).Layers, lb = plan.LayerSet(v.Group).Layers;
            bool sameSet = la.Length == lb.Length;
            for (int i = 0; sameSet && i < la.Length; i++)
            {
                sameSet = la[i].BottomNm == lb[i].BottomNm && la[i].TopNm == lb[i].TopNm;
            }

            if (sameSet)
            {
                Fail(slot, e, "same layer set");
            }

            long ta = a.TopNm - a.BottomNm, tb = b.TopNm - b.BottomNm;
            bool ok = e.Kind switch
            {
                YieldKind.Thinner => tb < ta,
                YieldKind.Staggered => tb == ta && (a.BottomNm != b.BottomNm || a.TopNm != b.TopNm) && AnyBeats(ownership, ku, partsOf(v.Group), partsOf(u.Group)),
                _ => false,
            };
            if (!ok)
            {
                Fail(slot, e, "thickness / winner condition does not hold");
            }
        }
    }

    /// <summary>
    /// 由 Y(u) 的各项展开为逐零件的边（P5a 重算用；与 P4 记录实际用到的边分开写）：层厚不同的接收方记一条 (v, −1, −1)；
    /// 等厚错开的接收方，对 u 中本层截面非空的零件 P 与 v 中本层截面非空的零件 Q，Q 胜过 P 时记 (v, P, Q)。按 v 的合并序，再按 (P, Q) 升序。
    /// </summary>
    public static YieldEdge[] Edges(IReadOnlyList<YieldEntry> entries, int slot, Func<int, IReadOnlyList<PartIndex>> nonEmptyParts, Func<PartIndex, PartIndex, bool> beats)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(nonEmptyParts);
        ArgumentNullException.ThrowIfNull(beats);
        var result = new List<YieldEdge>();
        IReadOnlyList<PartIndex> uParts = nonEmptyParts(slot);
        foreach (YieldEntry e in entries)
        {
            if (e.Kind == YieldKind.Thinner)
            {
                result.Add(new YieldEdge(e.Slot, -1, -1));
                continue;
            }

            var pairs = new List<YieldEdge>();
            foreach (PartIndex p in uParts)
            {
                foreach (PartIndex q in nonEmptyParts(e.Slot))
                {
                    if (beats(q, p))
                    {
                        pairs.Add(new YieldEdge(e.Slot, p.Value, q.Value));
                    }
                }
            }

            Collections.StableSort.Sort(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(pairs), Comparer<YieldEdge>.Create(ComparePairs));
            result.AddRange(pairs);
        }

        return [.. result];
    }

    /// <summary>同一接收单元内的边按（让出零件，接收零件）升序。</summary>
    internal static int ComparePairs(YieldEdge a, YieldEdge b)
    {
        int c = a.YieldingPart.CompareTo(b.YieldingPart);
        return c != 0 ? c : a.ReceivingPart.CompareTo(b.ReceivingPart);
    }

    /// <summary>两个组的层集合相同（逐层层区间相同）。</summary>
    internal static bool SameLayerSet(LayerSet a, LayerSet b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        for (int i = 0; i < a.Count; i++)
        {
            if (a[i].BottomNm != b[i].BottomNm || a[i].TopNm != b[i].TopNm)
            {
                return false;
            }
        }

        return true;
    }

    private static bool AnyBeats(OwnershipTable ownership, RegionGroupKey key, IReadOnlyList<PartIndex> winners, IReadOnlyList<PartIndex> losers)
    {
        foreach (PartIndex q in winners)
        {
            foreach (PartIndex p in losers)
            {
                if (ownership.Beats(key.ObjectIndex, key.Instance, q, p))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static void Fail(int slot, YieldEntry e, string why) =>
        throw new InvalidOperationException("internal error: Y(u) member assertion failed for unit slot " + slot.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + ", v = slot " + e.Slot.ToString(System.Globalization.CultureInfo.InvariantCulture) + " (" + e.Kind + "): " + why + " (ADR-040 D13.4)");
}
