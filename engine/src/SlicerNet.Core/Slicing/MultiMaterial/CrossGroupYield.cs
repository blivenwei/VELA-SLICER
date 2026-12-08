using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Pipeline;

namespace SlicerNet.Core.Slicing.MultiMaterial;

/// <summary>
/// P4 第 ② 步：跨层集合的让出（较厚一方让出）。只在多头独立层高启用时运行，M4 不经过这里。
/// 层区间与 (b, t] 完全相同的层不计入 O（不在 Y(u) 中），按 S-MT-002 零件归属（P4 第 ① 步）；层顶相同而层区间不同的属于让出。
/// Y(u) 由 <see cref="YieldRelation.Compute"/> 求出（<see cref="YieldRelation.AssertMembers"/> 另行核对），写入槽位 <c>YieldSet</c>。
/// 减数是对方在 P3 规划中的实际范围（<see cref="UnitParts"/>，闭运算后），不是对方的 P4 结果；层厚不同时 u 整体让出：R_u′ = SubtractWithMargin(R_u, ⋃O_v)。
/// 等厚错开时按零件对：u 的零件 P 只对胜过它的零件 Q 让出，R_u′ = SubtractWithMargin(R_u, W) ∪ (R_u ∩ ⋃_P SubtractWithMargin(O_P, W_P))，
/// W_P 为胜过 P 的零件截面之并、W = ⋃_P W_P；
/// 这样 P2 胜出的 P2 ∩ Q 不会因为 P1 输给 Q 而被删。D(u) = R_u − R_u′（等厚错开时再去掉保留部分），写入槽位 <c>YieldedDomain</c>，供 P5a 的范围界；不另做偏置。
/// W-MT-008 的面积不计余量带。运算计数与血统按 <see cref="TrackedRegion"/>；断言在调用方完成全部运算之后做。
/// </summary>
internal static class CrossGroupYield
{
    /// <summary>P3 截面已经过的运算次数 k_P3：求截面 1 次、闭运算两次偏置；有负体积时另加差集 1 次。</summary>
    internal const int SectionOpCount = 3;

    /// <param name="Entries">Y(u)（单元级）。</param>
    /// <param name="Edges">P4 实际用到的让出边，写入槽位 <c>YieldSet</c>。</param>
    /// <param name="ConflictArea2">减除面积（二倍），不带余量的 area(R − (R − O))，不计余量带；W-MT-008 的阈值按它判定。</param>
    /// <param name="IntersectArea2">减除前与 O 的交集面积（二倍）area(R ∩ O)；层厚不同时与减除面积相同，等厚错开时多出 u 合法保留的部分。</param>
    internal readonly record struct Outcome(TrackedRegion Region, YieldEntry[] Entries, YieldEdge[] Edges, PolygonSet Domain, Int128 ConflictArea2, Int128 IntersectArea2, PolygonSet[] Receivers);

    internal static Outcome Apply(SlicePlan plan, IReadOnlyList<SliceRawResult> p3, int slot, TrackedRegion region)
    {
        OwnershipTable ownership = plan.Ownership ?? throw new InvalidOperationException("internal error: no ownership table on a multi-head plan (ADR-040 D13.4)");
        RegionOptions options = GeoRegionBoolean.Options;
        MultiMaterialRules.AssertPipelineOptions(options);
        LayerPlan layers = plan.Layers;
        IReadOnlyList<PartIndex> PartsOf(RegionGroupId g) => plan.GroupInfos[g.Value].PrintableParts;

        YieldEntry[] y = YieldRelation.Compute(layers, slot, PartsOf, ownership);
        YieldRelation.AssertMembers(layers, slot, y, PartsOf, ownership);
        if (y.Length == 0)
        {
            return new Outcome(region, y, [], PolygonSet.Empty, Int128.Zero, Int128.Zero, []);
        }

        RegionGroupKey key = layers.GroupKey(layers.UnitOfSlot(slot).Group);
        var receivers = new (YieldEntry Entry, List<(PartIndex Part, TrackedRegion Section)> Parts)[y.Length];
        for (int e = 0; e < y.Length; e++)
        {
            receivers[e] = (y[e], UnitParts(plan, p3, y[e].Slot));
        }

        return Core(region, UnitParts(plan, p3, slot), receivers, (q, p) => ownership.Beats(key.ObjectIndex, key.Instance, q, p), options);
    }

    /// <summary>单元在 P3 规划中的实际零件范围：适用实例中只跨一个细层的单元取 Π；其余单元取 P3 槽位的零件截面（多细层粗层单元已与公共形状求交，即 <c>MaskedSection</c> 结果）。
    /// P4 ② 的接收方、P5a 的核对都经这一个函数。</summary>
    internal static List<(PartIndex Part, TrackedRegion Section)> UnitParts(SlicePlan plan, IReadOnlyList<SliceRawResult> p3, int slot) =>
        plan.AttributedPartsOf(slot) is { } pi ? [.. pi] : PartSections(p3[slot]);

    /// <summary>让出的几何核心（与 <see cref="Apply"/> 同一份）：单元级门禁用它从直接构造的输入求出合法的 P4 结果；P5a 的核对不调用它（保持独立）。</summary>
    internal static Outcome Core(TrackedRegion region, List<(PartIndex Part, TrackedRegion Section)> uParts,
        IReadOnlyList<(YieldEntry Entry, List<(PartIndex Part, TrackedRegion Section)> Parts)> receiverParts, Func<PartIndex, PartIndex, bool> beats, in RegionOptions options)
    {
        YieldEntry[] y = [.. receiverParts.Select(r => r.Entry)];
        if (y.Length == 0)
        {
            return new Outcome(region, y, [], PolygonSet.Empty, Int128.Zero, Int128.Zero, []);
        }

        var edges = new List<YieldEdge>();

        var wholeV = new List<TrackedRegion>();
        var perPart = new List<TrackedRegion>[uParts.Count];
        for (int k = 0; k < uParts.Count; k++)
        {
            perPart[k] = [];
        }

        var receivers = new PolygonSet[y.Length];
        bool staggered = false;
        for (int e = 0; e < y.Length; e++)
        {
            List<(PartIndex Part, TrackedRegion Section)> vParts = receiverParts[e].Parts;
            var winners = new List<TrackedRegion>();
            if (y[e].Kind == YieldKind.Thinner)
            {
                edges.Add(new YieldEdge(y[e].Slot, -1, -1));
                foreach ((_, TrackedRegion s) in vParts)
                {
                    wholeV.Add(s);
                    winners.Add(s);
                }
            }
            else
            {
                staggered = true;
                var pairs = new List<YieldEdge>();
                foreach ((PartIndex q, TrackedRegion s) in vParts)
                {
                    bool wins = false;
                    for (int k = 0; k < uParts.Count; k++)
                    {
                        if (beats(q, uParts[k].Part))
                        {
                            perPart[k].Add(s);
                            pairs.Add(new YieldEdge(y[e].Slot, uParts[k].Part.Value, q.Value));
                            wins = true;
                        }
                    }

                    if (wins)
                    {
                        winners.Add(s);
                    }
                }

                Collections.StableSort.Sort(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(pairs), Comparer<YieldEdge>.Create(YieldRelation.ComparePairs));
                edges.AddRange(pairs);
            }

            receivers[e] = y[e].Kind == YieldKind.Thinner
                ? TrackedRegion.Union([.. winners], options).Region
                : StaggeredReceiverRange(uParts, vParts, beats, options);
        }

        var all = new List<TrackedRegion>(wholeV);
        foreach (List<TrackedRegion> list in perPart)
        {
            all.AddRange(list);
        }

        TrackedRegion w = TrackedRegion.Union([.. all], options);
        TrackedRegion yielded = TrackedRegion.SubtractWithMargin(region, w, options, out Int128 conflict);
        Int128 intersect = conflict;
        if (staggered)
        {
            var keep = new List<TrackedRegion>(uParts.Count);
            for (int k = 0; k < uParts.Count; k++)
            {
                TrackedRegion wp = TrackedRegion.Union([.. wholeV, .. perPart[k]], options);
                keep.Add(wp.Region.Count == 0 ? uParts[k].Section : TrackedRegion.SubtractWithMargin(uParts[k].Section, wp, options, out _));
            }

            TrackedRegion kept = TrackedRegion.Intersect(region, TrackedRegion.Union([.. keep], options), options);
            yielded = TrackedRegion.Union([yielded, kept], options);
            PolygonSet before = Intersection(region.Region, w.Region, options);
            intersect = before.Area2();
            conflict = Difference(before, kept.Region, options).Area2();
        }

        PolygonSet domain = Difference(region.Region, yielded.Region, options);
        return new Outcome(yielded, y, [.. edges], domain, conflict, intersect, receivers);
    }

    /// <summary>
    /// 等厚错开时让出单元 u 对接收方 v 的不重叠断言的比较对象：v 在 P3 口径下合法的最大打印范围 ⋃_Q (O_Q − ⋃_{P ∈ u, P 胜过 Q} O_P)。
    /// u 保留点 x，当且仅当含 x 的某个零件 P 附近没有胜过 P 的零件；对 v 中含 x 的任一零件 Q，Q 不胜 P，按包围盒相交零件对胜负的全序即 P 胜 Q，
    /// 所以 x 不在 O_Q − O_P 中：合法结果不会被判重叠。让出不足（u 保留了胜者 Q 的部分）时，那部分在本范围内，深度 &gt; d 即报出。
    /// 不能用"胜过 u 任一零件者"的整块截面：u 合法保留的 P2 ∩ Q（P2 胜 Q）也在其中，会误报。
    /// </summary>
    private static PolygonSet StaggeredReceiverRange(List<(PartIndex Part, TrackedRegion Section)> uParts, List<(PartIndex Part, TrackedRegion Section)> vParts, Func<PartIndex, PartIndex, bool> beats, in RegionOptions options)
    {
        var pieces = new List<Point2[]>();
        foreach ((PartIndex q, TrackedRegion oq) in vParts)
        {
            var beaters = new List<Point2[]>();
            foreach ((PartIndex p, TrackedRegion op) in uParts)
            {
                if (beats(p, q))
                {
                    for (int i = 0; i < op.Region.Count; i++)
                    {
                        beaters.AddRange(op.Region[i].Rings());
                    }
                }
            }

            PolygonSet range = beaters.Count == 0 ? oq.Region
                : RegionOps.Difference(RingInput.FromSet(oq.Region), FillRule.NonZero, RingInput.FromRings(beaters), FillRule.NonZero, options);
            for (int i = 0; i < range.Count; i++)
            {
                pieces.AddRange(range[i].Rings());
            }
        }

        return pieces.Count == 0 ? PolygonSet.Empty : RegionOps.Union(RingInput.FromRings(pieces), FillRule.NonZero, options);
    }

    /// <summary>单元的各可打印零件截面 O_P = 零件截面 − ⋃ 负体积截面（按零件）。</summary>
    internal static List<(PartIndex Part, TrackedRegion Section)> PartSections(SliceRawResult unit) => PartSections(unit.Parts);

    /// <summary>同上，输入为零件截面表（细层预切与 P3 槽位同一口径）。</summary>
    internal static List<(PartIndex Part, TrackedRegion Section)> PartSections(ReadOnlySpan<PartSection> sections)
    {
        var negatives = new List<(int Index, Point2[][] Rings)>();
        foreach (PartSection s in sections)
        {
            if (s.Role == PartRole.Negative)
            {
                var rings = new List<Point2[]>();
                for (int p = 0; p < s.Section.Count; p++)
                {
                    rings.AddRange(s.Section[p].Rings());
                }

                negatives.Add((s.Part.Value, [.. rings]));
            }
        }

        var result = new List<(PartIndex, TrackedRegion)>();
        foreach (PartSection s in sections)
        {
            if (s.Role != PartRole.Printable || s.Section.Count == 0)
            {
                continue;
            }

            // 负体积只减去零件序号在它之前的可打印零件（与 SlicingStages.OwnOf 同一口径）。
            var negative = new List<Point2[]>();
            foreach ((int index, Point2[][] rings) in negatives)
            {
                if (index > s.Part.Value)
                {
                    negative.AddRange(rings);
                }
            }

            PolygonSet o = negative.Count == 0 ? s.Section
                : RegionOps.Difference(RingInput.FromSet(s.Section), FillRule.NonZero, RingInput.FromRings(negative), FillRule.NonZero, GeoRegionBoolean.Options);
            result.Add((s.Part, new TrackedRegion(o, SectionOpCount + (negative.Count == 0 ? 0 : 1), RegionLineage.None)));
        }

        return result;
    }

    /// <summary>W-MT-008 的消息（<c>SlicingWarnings.MultiHeadYield</c> 的四个字段）：层号、组号、减除面积 area(R − (R − O))（不计余量带）、减除前与 O 的交集面积（mm²，
    /// 6 位小数）。</summary>
    internal static Messages.MessageText YieldWarning(RegionGroupId group, int layer, Int128 yieldedArea2, Int128 intersectArea2) => Messages.MessageTable.Text(
        "W-MT-008",
        ("layer", layer.ToString(CultureInfo.InvariantCulture)),
        ("group", group.Value.ToString(CultureInfo.InvariantCulture)),
        ("yielded_mm2", string.Create(CultureInfo.InvariantCulture, $"{(double)yieldedArea2 / 2e12:F6}")),
        ("intersect_mm2", string.Create(CultureInfo.InvariantCulture, $"{(double)intersectArea2 / 2e12:F6}")));

    private static PolygonSet Intersection(PolygonSet a, PolygonSet b, RegionOptions o) =>
        RegionOps.Intersection(RingInput.FromSet(a), FillRule.NonZero, RingInput.FromSet(b), FillRule.NonZero, o);

    private static PolygonSet Difference(PolygonSet a, PolygonSet b, RegionOptions o) =>
        RegionOps.Difference(RingInput.FromSet(a), FillRule.NonZero, RingInput.FromSet(b), FillRule.NonZero, o);
}
