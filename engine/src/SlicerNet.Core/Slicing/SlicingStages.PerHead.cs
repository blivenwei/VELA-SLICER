using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.Slicing;

/// <summary>多头独立层高时同一实例各组层序不同的 P4 辅助。原版在物体统一的细层上做全部区域工作（分区域、锥体、XY 补偿），之后才把倍数 N 的区域合成 N 层一段〔照 Lix PrintObjectSlice.cpp〕。这里按细层求补偿，再对粗层所跨细层求交。</summary>
public static partial class SlicingStages
{
    /// <summary>与 <paramref name="g"/> 同一实例的全部组（组序）。</summary>
    private static List<GroupPlan> InstanceGroups(SlicePlan plan, GroupPlan g)
    {
        var list = new List<GroupPlan>();
        foreach (GroupPlan h in plan.Groups)
        {
            if (h.FirstGroupOfInstance == g.FirstGroupOfInstance)
            {
                list.Add(h);
            }
        }

        return list;
    }

    /// <summary>同一实例中有组的层序与 <paramref name="g"/> 不同（多头独立层高的按头层序）。</summary>
    internal static bool InstanceLayersDiffer(SlicePlan plan, GroupPlan g)
    {
        foreach (GroupPlan h in plan.Groups)
        {
            if (h.FirstGroupOfInstance == g.FirstGroupOfInstance && h.Id != g.Id && !h.Layers.Layers.SequenceEqual(g.Layers.Layers))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>层序中层区间恰为 (<paramref name="bottom"/>, <paramref name="top"/>] 的层号；没有时为 −1。</summary>
    private static int LayerIndexOf(LayerSet set, long bottom, long top)
    {
        int lo = 0, hi = set.Count - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >>> 1;
            long t = set[mid].TopNm;
            if (t == top)
            {
                return set[mid].BottomNm == bottom ? mid : -1;
            }

            if (t < top)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return -1;
    }

    /// <summary>
    /// 组 <paramref name="h"/> 在细层 (<paramref name="bottom"/>, <paramref name="top"/>]（细层号 <paramref name="fine"/>）的区域：本组有恰为该细层的层时取该层 P3 槽位的
    /// 可打印 − 负体积并施加锥体改动；否则取规划时的细层区域（倍数 &gt; 1 的组，锥体之后）。
    /// </summary>
    private static PolygonSet FineRegionOf(SlicePlan plan, IReadOnlyList<SliceRawResult> p3, GroupPlan h, int fine, long bottom, long top, Func<int, PolygonSet, PolygonSet> withCone, bool reclaimed)
    {
        int k = LayerIndexOf(h.Layers, bottom, top);
        if (k >= 0)
        {
            int slot = plan.Layers.Slot(new RegionGroupId(h.Id), k);
            // 适用实例中该细层施加过归属时，起点取 Π（本组零件归属之后之并），否则取 P3 槽位。
            return withCone(slot, plan.AttributedPartsOf(slot) is { } pi ? AttributedRegion(pi) : Own(plan.Settings.Boolean, p3[slot]).Region);
        }

        if (h.FineSections is { } fs && fine < fs.Length && fs[fine] is { } f)
        {
            if (reclaimed)
            {
                // 本细层有 Π 时，跨多个细层的粗层只打印 F ∩ 公共形状 M（与 Reclaim 定形的输入相同）；补偿输入取同一表示，
                // 否则按组序减除会把 Π 收回的条带再减掉。
                int c = LayerCoveringTop(h.Layers, top);
                PolygonSet mask = c >= 0 ? h.MaskOf(c) ?? PolygonSet.Empty : PolygonSet.Empty;
                return f.Count == 0 || mask.Count == 0 ? PolygonSet.Empty : Intersect(plan.Settings.Boolean, f, mask);
            }

            return f;
        }

        throw new InvalidOperationException("internal error: region group " + h.Id.ToString(CultureInfo.InvariantCulture) + " has no layer or fine section at fine layer "
                + fine.ToString(CultureInfo.InvariantCulture) + " (S-SLC-001 3.5.2)");
    }

    /// <summary>层序中层顶 ≥ <paramref name="top"/> 的第一层；没有时为 −1。</summary>
    private static int LayerCoveringTop(LayerSet set, long top)
    {
        int lo = 0, hi = set.Count - 1, found = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >>> 1;
            if (set[mid].TopNm >= top)
            {
                found = mid;
                hi = mid - 1;
            }
            else
            {
                lo = mid + 1;
            }
        }

        return found;
    }

    /// <summary>本实例某组在细层 (<paramref name="bottom"/>, <paramref name="top"/>] 恰有一层且该层带 Π。</summary>
    private static bool HasReclaim(SlicePlan plan, List<GroupPlan> inst, long bottom, long top)
    {
        foreach (GroupPlan h in inst)
        {
            int k = LayerIndexOf(h.Layers, bottom, top);
            if (k >= 0 && plan.AttributedPartsOf(plan.Layers.Slot(new RegionGroupId(h.Id), k)) is not null)
            {
                return true;
            }
        }

        return false;
    }

    private static PolygonSet AttributedRegion(IReadOnlyList<(PartIndex Part, MultiMaterial.TrackedRegion Section)> pi) =>
        pi.Count == 0 ? PolygonSet.Empty : pi.Count == 1 ? pi[0].Section.Region : MultiMaterial.TrackedRegion.Union([.. pi.Select(x => x.Section)], GeoRegionBoolean.Options).Region;

    /// <summary>
    /// 按细层的 XY 补偿与象脚：对粗层 <paramref name="layer"/> 所跨的每个细层 f，取本实例全部组在 f 上的区域（按组序，即原版区域序），以与同层区间同一个函数 <see cref="CompensateLayer"/>
    /// 补偿（象脚按细层号 f），取本组的结果；
    /// 粗层结果为各细层结果之交〔照 Lix PrintObjectSlice.cpp、apply_extruder_layer_heights〕。全部组（含本组）用同一份输入，不混用本单元的归属结果，各组单元求出的区域表相同、补偿结果互不重叠。
    /// </summary>
    private static (PolygonSet Xy, PolygonSet Final, int Protected, int Vanished) FineCompensation(SlicePlan plan, IReadOnlyList<SliceRawResult> p3,
        Func<RegionGroupKey, RegionParameters> parametersOf, RegionParameters rp, GroupPlan g, LayerSpec layer, Func<int, PolygonSet, PolygonSet> withCone)
    {
        SliceSettings s = plan.Settings;
        IRegionBoolean boolean = s.Boolean;
        List<GroupPlan> inst = InstanceGroups(plan, g);
        int self = inst.FindIndex(h => h.Id == g.Id);
        long[] fineTops = plan.FineTopsByInstance.TryGetValue((g.Key.ObjectIndex.Value, g.Key.Instance.Value), out long[]? tops) ? tops
            : throw new InvalidOperationException("internal error: no fine grid for a multi-head instance (D-EBR-001)");
        RegionParameters rpFirst = self == 0 ? rp : parametersOf(inst[0].Key); // w_min 取区域顺序第一个区域的参数（原版 regions.front()）
        bool[]? merge = inst.Count > 1 ? UniformMergeMask(s, g.Key, [], inst.Count) : null; // 减料体不并入 Layer::merged（同组合路径）
        PolygonSet? xyAcc = null, finalAcc = null;
        int protectedCount = 0, vanished = 0;
        int f = Array.BinarySearch(fineTops, layer.BottomNm);
        f = f < 0 ? ~f : f + 1;
        for (; f < fineTops.Length && fineTops[f] <= layer.TopNm; f++)
        {
            long bottom = f == 0 ? g.LiftNm : fineTops[f - 1]; // 有筏时第 0 层底 = 抬升
            long top = fineTops[f];
            var ordered = new PolygonSet[inst.Count];
            var prior = new List<Point2[]>();
            bool reclaimed = HasReclaim(plan, inst, bottom, top);
            for (int h = 0; h < inst.Count; h++)
            {
                PolygonSet r = FineRegionOf(plan, p3, inst[h], f, bottom, top, withCone, reclaimed);
                if (prior.Count > 0 && r.Count > 0)
                {
                    r = boolean.Combine(BooleanKind.Difference, RingsOf(r), FillRule.NonZero, prior, FillRule.NonZero);
                }

                AddRings(prior, r);
                ordered[h] = r;
            }

            bool ef = NeedsCompensation(rp, f);
            XyOutcome o = CompensateLayer(s.Offset, boolean, ordered, rp.XyContourNm, rp.XyHoleNm, ef, ef ? ElephantFootAt(rp, f) : 0,
                ElephantFootMinWidth(rpFirst, f, top - bottom), s.SliceOf(g.Key.ObjectIndex).ClosingRadiusNm, plan.FrameOrigin(g.Key), merge);
            xyAcc = xyAcc is null ? o.Xy[self] : Intersect(boolean, xyAcc, o.Xy[self]);
            finalAcc = finalAcc is null ? o.Final[self] : Intersect(boolean, finalAcc, o.Final[self]);
            protectedCount += o.Protected;
            vanished += o.Vanished;
        }

        return (xyAcc ?? PolygonSet.Empty, finalAcc ?? PolygonSet.Empty, protectedCount, vanished);
    }
}
