using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Pipeline;

namespace SlicerNet.Core.Slicing.MultiMaterial;

/// <summary>P5a 看到的一个 P4 单元：各区域（每个 RegionId 一份）的补偿前 / 补偿后区域、YieldSet 与 YieldedDomain；
/// <see cref="XyCompensated"/> 为 XY 补偿之后、象脚之前的区域（R^xy），只用于不变式 (c)，null 时同 <see cref="Uncompensated"/>。</summary>
public sealed record P4UnitView(IReadOnlyList<PolygonSet> Uncompensated, IReadOnlyList<PolygonSet> Compensated, IReadOnlyList<YieldEdge> YieldSet, PolygonSet YieldedDomain, IReadOnlyList<PolygonSet>? XyCompensated = null)
{
    /// <summary>由 P4 槽位取出（只读）。</summary>
    public static P4UnitView Of(SliceUnitResult unit)
    {
        ArgumentNullException.ThrowIfNull(unit);
        LayerRegion[] regions = unit.Regions.ToArray();
        return new P4UnitView([.. regions.Select(r => r.Uncompensated)], [.. regions.Select(r => r.Compensated)], unit.YieldSet.ToArray(), unit.YieldedDomain,
            [.. regions.Select(r => r.XyCompensated)]);
    }
}

/// <summary>P5a 多材料检查的输入（只读）：<see cref="LayerPlan"/>、P3 的胜负表、区域组的零件、P3 槽位的零件截面 O_P 与 P4 槽位。
/// 生产路径由 <see cref="FromPipeline"/> 构造；单元级门禁直接构造。</summary>
public sealed class MultiMaterialCheckInput
{
    public MultiMaterialCheckInput(LayerPlan layers, OwnershipTable ownership, Func<RegionGroupId, IReadOnlyList<PartIndex>> partsOf,
        Func<int, IReadOnlyList<(PartIndex Part, PolygonSet Section)>> p3Parts, Func<int, P4UnitView> p4)
    {
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(ownership);
        ArgumentNullException.ThrowIfNull(partsOf);
        ArgumentNullException.ThrowIfNull(p3Parts);
        ArgumentNullException.ThrowIfNull(p4);
        Layers = layers;
        Ownership = ownership;
        PartsOf = partsOf;
        P3Parts = p3Parts;
        P4 = p4;
    }

    public LayerPlan Layers { get; }

    public OwnershipTable Ownership { get; }

    public Func<RegionGroupId, IReadOnlyList<PartIndex>> PartsOf { get; }

    public Func<int, IReadOnlyList<(PartIndex Part, PolygonSet Section)>> P3Parts { get; }

    public Func<int, P4UnitView> P4 { get; }

    /// <summary>测试钩子：替换闭包扩展所用的让出关系（单元级构造"闭包成员比直接接收方厚"等合法链上不出现的输入）。</summary>
    internal Func<int, YieldEntry[]>? ClosureRelationOverride { get; init; }

    /// <summary>
    /// 按区域合层的区域组：区域在细层影子规划上求出、按原版成段，不让出。双检对它们不按层集合是否相同筛（同层集合的区域组也查），
    /// 其余各项（让出一致性、D(u)、不漏块、补偿核对）不查：原版保留的单行、台阶与丢掉的悬空碎块照收。为 null 时没有。
    /// </summary>
    internal Func<RegionGroupId, bool>? Planned { get; init; }

    /// <summary>按区域合层且涂到按层收缩的混色虚拟通道的物体的区域组（<see cref="MultiHead.RegionRunPlan.CollapsedPaintObjects"/>）：双检对含这样区域组的组对不判，
    /// 照原版保留合层段与收缩区域在 z 上的重叠。为 null 时没有。</summary>
    internal Func<RegionGroupId, bool>? CollapsedPaintRun { get; init; }

    internal bool PlannedSlot(int slot) => Planned is { } p && p(Layers.UnitOfSlot(slot).Group);

    /// <summary>由 P3 规划、P3 槽位与 P4 槽位构造（dev-4 在 P5a 阶段体中调用）。</summary>
    public static MultiMaterialCheckInput FromPipeline(SlicePlan plan, IReadOnlyList<SliceRawResult> p3, IReadOnlyList<SliceUnitResult> p4)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(p3);
        ArgumentNullException.ThrowIfNull(p4);
        OwnershipTable ownership = plan.Ownership ?? throw new InvalidOperationException("internal error: no ownership table (ADR-040 D13.4)");
        // 零件范围与 P4 ② 同一个函数（CrossGroupYield.UnitParts）：适用实例的单细层单元取 Π，其余取 P3 槽位。
        bool anyPlanned = plan.Groups.Any(g => g.Planned is not null);
        return new MultiMaterialCheckInput(plan.Layers, ownership, g => plan.GroupInfos[g.Value].PrintableParts,
            t => [.. CrossGroupYield.UnitParts(plan, p3, t).Select(x => (x.Part, x.Section.Region))], t => P4UnitView.Of(p4[t]))
        {
            Planned = anyPlanned ? g => plan.Groups[g.Value].Planned is not null : null,
            CollapsedPaintRun = anyPlanned && plan.Settings.RegionRuns is { CollapsedPaintObjects.Count: > 0 } runs
                ? g => plan.Groups[g.Value].Planned is not null && runs.CollapsedPaintObjects.Contains(plan.Groups[g.Value].Key.ObjectIndex.Value)
                : null,
        };
    }

    internal YieldEntry[] Relation(int slot) => YieldRelation.Compute(Layers, slot, PartsOf, Ownership);

    internal YieldEntry[] ClosureRelation(int slot) => ClosureRelationOverride?.Invoke(slot) ?? Relation(slot);

    /// <summary>P5a 重算的让出边（与 P4 记录实际用到的边分开写）。</summary>
    internal YieldEdge[] Edges(int slot)
    {
        RegionGroupKey key = Layers.GroupKey(Layers.UnitOfSlot(slot).Group);
        return YieldRelation.Edges(Relation(slot), slot, t => [.. P3Parts(t).Select(x => x.Part)], (q, p) => Ownership.Beats(key.ObjectIndex, key.Instance, q, p));
    }
}

/// <summary>一个（实例，层区间）I 的不漏块判定记录（诊断，不影响退出码）。</summary>
public sealed record GapCheckRecord(int ObjectOrder, int Instance, long BottomNm, long TopNm, long TMaxNm, bool Capped, bool UsedClosure, int ClosureMembers, int Participating);

/// <summary>P5a 的多材料检查。纯检查：只读槽位，只可能以内部错误（<see cref="InvalidOperationException"/> → 退出码 70）结束，不改输出；按固定次序检查，失败取次序最小的一处。
/// 只在多头独立层高启用时运行。</summary>
public static class MultiMaterialAssertions
{
    private const long D = MultiMaterialRules.RegionOverlapTolerance;
    private const long W = MultiMaterialRules.RegionGapTolerance;

    private static RegionOptions Exact => new() { MinArea = 0, MinHoleArea = 0, SimplifyTolerance = 0 };

    /// <summary>全部检查，次序：层集合不同的单元不重叠（双检，红线）→ YieldSet 一致性 → D(u) 独立核对 → 有跨组让出的不漏块 → 补偿结果核对 (c)。返回不漏块的诊断记录。</summary>
    public static IReadOnlyList<GapCheckRecord> CheckAll(MultiMaterialCheckInput input)
    {
        CheckCrossLayerSetOverlap(input);
        CheckYieldSets(input);
        CheckYieldedDomain(input);
        List<GapCheckRecord> records = [];
        CheckGapWithYield(input, MultiMaterialRules.YieldClosureEnabled, records);
        CheckCompensation(input);
        return records;
    }

    /// <summary>双检（硬件红线门禁）：同一实例、z 向有正长度重叠、所属组层集合不同的每对单元，两者各区域的 <c>Compensated</c>（最终打印的区域）
    /// 两两 <see cref="RegionChecks.OverlapsBeyondTolerance"/> 为真即报 70。组对按层集合是否相同先筛，单元对按层区间双指针求 z 向重叠，再按区域包围盒相交预筛。只读 P4 槽位，
    /// 不调用 P4 代码。</summary>
    public static void CheckCrossLayerSetOverlap(MultiMaterialCheckInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        LayerPlan layers = input.Layers;
        var views = new Dictionary<int, (IReadOnlyList<PolygonSet> Regions, (long X0, long Y0, long X1, long Y1)? Box)>();
        (IReadOnlyList<PolygonSet> Regions, (long X0, long Y0, long X1, long Y1)? Box) View(int slot)
        {
            if (!views.TryGetValue(slot, out var v))
            {
                IReadOnlyList<PolygonSet> regions = input.P4(slot).Compensated;
                v = (regions, BoxOf(regions));
                views[slot] = v;
            }

            return v;
        }

        for (int a = 0; a < layers.GroupCount; a++)
        {
            var ga = new RegionGroupId(a);
            RegionGroupKey ka = layers.GroupKey(ga);
            for (int b = a + 1; b < layers.GroupCount; b++)
            {
                var gb = new RegionGroupId(b);
                RegionGroupKey kb = layers.GroupKey(gb);
                bool planned = input.Planned is { } pl && (pl(ga) || pl(gb));
                if (input.CollapsedPaintRun is { } collapsed && (collapsed(ga) || collapsed(gb)))
                {
                    continue; // 合层段 + 涂色混色收缩：照原版保留 z 向重叠
                }

                if (ka.ObjectIndex != kb.ObjectIndex || ka.Instance != kb.Instance || (!planned && YieldRelation.SameLayerSet(layers.LayerSet(ga), layers.LayerSet(gb))))
                {
                    continue;
                }

                ReadOnlySpan<LayerSpec> la = layers.LayerSet(ga).Layers, lb = layers.LayerSet(gb).Layers;
                int j0 = 0;
                for (int i = 0; i < la.Length; i++)
                {
                    while (j0 < lb.Length && lb[j0].TopNm <= la[i].BottomNm)
                    {
                        j0++;
                    }

                    for (int j = j0; j < lb.Length && lb[j].BottomNm < la[i].TopNm; j++)
                    {
                        int sa = layers.Slot(ga, i), sb = layers.Slot(gb, j);
                        var va = View(sa);
                        var vb = View(sb);
                        if (va.Box is not { } ba || vb.Box is not { } bb || ba.X0 > bb.X1 || bb.X0 > ba.X1 || ba.Y0 > bb.Y1 || bb.Y0 > ba.Y1)
                        {
                            continue;
                        }

                        foreach (PolygonSet ra in va.Regions)
                        {
                            foreach (PolygonSet rb in vb.Regions)
                            {
                                if (RegionChecks.OverlapsBeyondTolerance(ra, rb, D))
                                {
                                    Fail("Compensated regions of unit slots " + Str(sa) + " and " + Str(sb) + " (groups with different layer sets, overlapping in z) overlap beyond d (ADR-040 D13.4 double check; D13.7)");
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    private static (long X0, long Y0, long X1, long Y1)? BoxOf(IReadOnlyList<PolygonSet> regions)
    {
        long x0 = long.MaxValue, y0 = long.MaxValue, x1 = long.MinValue, y1 = long.MinValue;
        foreach (PolygonSet r in regions)
        {
            for (int p = 0; p < r.Count; p++)
            {
                foreach (Point2[] ring in r[p].Rings())
                {
                    foreach (Point2 pt in ring)
                    {
                        x0 = Math.Min(x0, pt.X);
                        y0 = Math.Min(y0, pt.Y);
                        x1 = Math.Max(x1, pt.X);
                        y1 = Math.Max(y1, pt.Y);
                    }
                }
            }
        }

        return x0 > x1 ? null : (x0, y0, x1, y1);
    }

    /// <summary>Y(u) 一致性：P5a 用与 P4 同一个函数重算每个单元的 Y(u)，按零件展开为边（<see cref="YieldRelation.Edges"/>），与槽位的 <c>YieldSet</c> 逐边相等，否则报 70。
    /// 成员断言只能证明 P4 用到的成员合法，证明不了没漏成员，所以要这一条。</summary>
    public static void CheckYieldSets(MultiMaterialCheckInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        for (int t = 0; t < input.Layers.UnitCount; t++)
        {
            int slot = input.Layers.SlotAtRank(t);
            if (input.PlannedSlot(slot))
            {
                continue;
            }

            YieldEdge[] expected = input.Edges(slot);
            IReadOnlyList<YieldEdge> stored = input.P4(slot).YieldSet;
            if (!expected.SequenceEqual(stored))
            {
                Fail("YieldSet of unit slot " + Str(slot) + " differs from the recomputed Y(u): stored {" + string.Join(",", stored.Select(Edge))
                    + "}, recomputed {" + string.Join(",", expected.Select(Edge)) + "} (ADR-040 D13.4)");
            }
        }
    }

    /// <summary>
    /// D(u) 的独立核对：只读 P3 槽位的零件截面、胜负表、<see cref="LayerPlan"/> 与槽位的 <c>YieldedDomain</c>，不调用 P4 求 D(u) 的代码。对每个让出单元 u：
    /// (1) D(u) ⊆ ⋃_P B_P，B_P = offset(O_P, d) ∩ offset(W_P, d)，W_P 为 u 的零件 P 实际让出的对象；(2) D(u) ⊆ offset(O_u, d)。任一不成立报 70；
    /// 非让出单元的 D(u) 必须为空。
    /// </summary>
    public static void CheckYieldedDomain(MultiMaterialCheckInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        for (int t = 0; t < input.Layers.UnitCount; t++)
        {
            int slot = input.Layers.SlotAtRank(t);
            if (input.PlannedSlot(slot))
            {
                continue;
            }

            PolygonSet domain = input.P4(slot).YieldedDomain;
            YieldEntry[] y = input.Relation(slot);
            if (y.Length == 0)
            {
                if (domain.Count > 0)
                {
                    Fail("unit slot " + Str(slot) + " has a YieldedDomain but yields to nobody (ADR-040 D13.4)");
                }

                continue;
            }

            if (DomainOutsidePartBounds(input, slot, y, domain))
            {
                Fail("YieldedDomain of unit slot " + Str(slot) + " is not within the per-part bound ⋃ offset(O_P, d) ∩ offset(W_P, d) (ADR-040 D13.4 check 1)");
            }

            if (DomainOutsideOwn(input, slot, domain))
            {
                Fail("YieldedDomain of unit slot " + Str(slot) + " is not within offset(O_u, d) (ADR-040 D13.4 check 2)");
            }
        }
    }

    /// <summary>D(u) 核对第 1 条：D(u) − ⋃_P B_P 非空。</summary>
    internal static bool DomainOutsidePartBounds(MultiMaterialCheckInput input, int slot, YieldEntry[] y, PolygonSet domain)
    {
        RegionGroupKey key = input.Layers.GroupKey(input.Layers.UnitOfSlot(slot).Group);
        IReadOnlyList<(PartIndex Part, PolygonSet Section)> uParts = input.P3Parts(slot);
        var bounds = new List<PolygonSet>(uParts.Count);
        foreach ((PartIndex p, PolygonSet op) in uParts)
        {
            PolygonSet wp = Union(WinnersOver(input, key, p, y));
            bounds.Add(wp.Count == 0 ? PolygonSet.Empty : Intersection(RegionChecks.Expand(op, D), RegionChecks.Expand(wp, D)));
        }

        return RegionChecks.GrowsOutsideAny(domain, [.. bounds], 0);
    }

    /// <summary>D(u) 核对第 2 条：D(u) − offset(O_u, d) 非空。</summary>
    internal static bool DomainOutsideOwn(MultiMaterialCheckInput input, int slot, PolygonSet domain) =>
        RegionChecks.GrowsOutside(domain, Union([.. input.P3Parts(slot).Select(x => x.Section)]), D);

    /// <summary>
    /// 有跨组让出的（实例，层区间）I 的不漏块：U_0 − (⋃ offset(A_i, w) ∪ ⋃_{y∈Y(I)} 掩盖项 ∪ ⋃_{x∈Y*(I)−Y(I)} (offset(S_x, w) ∩ D(I))) = ∅，
    /// 一次差集（<see cref="RegionChecks.LeavesGapExpanded"/>），否则报 70。
    /// A_i 为 I 内各单元区域的 <c>Uncompensated</c>，U_0 为它们 P3 零件截面之并；Y(I) 为各单元 Y(u) 之并，S_y 为 y 各区域 <c>Uncompensated</c> 之并。
    /// 层厚不同的取 offset(S_y, w)；等厚错开的按零件：对 u 的每个零件 P，取 offset(S_y ∩ offset(⋃_{Q 胜过 P} O_Q, d), w) ∩ offset(O_P, d)。
    /// 闭包：从 Y(I) 沿让出关系在同一实例内扩展；成员 x 只在其层区间与 I 的 z 距离 ≤ t_y（I 的直接接收方中最小的层厚）时参与掩盖，且只在 D(I) 内起作用。
    /// 封顶：T 为 I 的层厚，t_max 为 I 内各单元直接接收方中最大的层厚（不取闭包成员的）；2 · (T + t_max) 严格大于 1.2 mm 时不用闭包（fail-closed）。
    /// </summary>
    public static void CheckGapWithYield(MultiMaterialCheckInput input, bool closureEnabled, List<GapCheckRecord>? records = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        LayerPlan layers = input.Layers;
        var intervals = new List<(RegionGroupKey Key, LayerSpec Layer, List<int> Slots)>();
        var index = new Dictionary<(int, int, long, long), int>();
        for (int t = 0; t < layers.UnitCount; t++)
        {
            int slot = layers.SlotAtRank(t);
            if (input.PlannedSlot(slot))
            {
                continue;
            }

            RegionGroupKey k = layers.GroupKey(layers.UnitOfSlot(slot).Group);
            LayerSpec l = layers.LayerOfSlot(slot);
            var id = (k.ObjectIndex.Value, k.Instance.Value, l.BottomNm, l.TopNm);
            if (!index.TryGetValue(id, out int at))
            {
                at = intervals.Count;
                index[id] = at;
                intervals.Add((k, l, []));
            }

            intervals[at].Slots.Add(slot);
        }

        foreach ((RegionGroupKey key, LayerSpec interval, List<int> slots) in intervals)
        {
            var direct = new List<(int U, YieldEntry E)>();
            foreach (int u in slots)
            {
                foreach (YieldEntry e in input.Relation(u))
                {
                    direct.Add((u, e));
                }
            }

            if (direct.Count == 0)
            {
                continue; // 没有跨组让出：不漏块在 P4 做
            }

            PolygonSet u0 = Union([.. slots.SelectMany(u => input.P3Parts(u).Select(x => x.Section))]);
            var expanded = new List<PolygonSet>();
            foreach (int u in slots)
            {
                foreach (PolygonSet a in input.P4(u).Uncompensated)
                {
                    expanded.Add(RegionChecks.Expand(a, W));
                }
            }

            long tY = long.MaxValue, tMax = 0;
            var directSlots = new SortedSet<int>();
            foreach ((int u, YieldEntry e) in direct)
            {
                LayerSpec ly = layers.LayerOfSlot(e.Slot);
                tY = Math.Min(tY, ly.ThicknessNm);
                tMax = Math.Max(tMax, ly.ThicknessNm);
                directSlots.Add(e.Slot);
                PolygonSet sy = Union([.. input.P4(e.Slot).Uncompensated]);
                if (e.Kind == YieldKind.Thinner)
                {
                    expanded.Add(RegionChecks.Expand(sy, W));
                    continue;
                }

                foreach ((PartIndex p, PolygonSet op) in input.P3Parts(u))
                {
                    PolygonSet winners = Union(WinnersOver(input, key, p, [e]));
                    if (winners.Count == 0)
                    {
                        continue;
                    }

                    PolygonSet near = Intersection(sy, RegionChecks.Expand(winners, D));
                    expanded.Add(Intersection(RegionChecks.Expand(near, W), RegionChecks.Expand(op, D)));
                }
            }

            bool capped = 2 * (interval.ThicknessNm + tMax) > MultiMaterialRules.YieldClosureCapNm;
            bool useClosure = closureEnabled && !capped;
            int members = 0, participating = 0;
            if (useClosure)
            {
                PolygonSet domainI = Union([.. slots.Select(u => input.P4(u).YieldedDomain)]);
                var visited = new HashSet<int>(directSlots);
                visited.UnionWith(slots); // I 自身的单元不作为闭包成员
                var queue = new Queue<int>(directSlots);
                var closure = new List<int>();
                while (queue.Count > 0)
                {
                    foreach (YieldEntry x in input.ClosureRelation(queue.Dequeue()))
                    {
                        if (visited.Add(x.Slot))
                        {
                            closure.Add(x.Slot);
                            queue.Enqueue(x.Slot);
                        }
                    }
                }

                members = closure.Count;
                foreach (int x in closure.OrderBy(layers.RankOfSlot))
                {
                    LayerSpec lx = layers.LayerOfSlot(x);
                    long distance = Math.Max(0, Math.Max(lx.BottomNm - interval.TopNm, interval.BottomNm - lx.TopNm));
                    if (distance > tY || domainI.Count == 0)
                    {
                        continue; // z 向界：只作闭包的中间环节，不参与掩盖
                    }

                    participating++;
                    expanded.Add(Intersection(RegionChecks.Expand(Union([.. input.P4(x).Uncompensated]), W), domainI)); // 范围界
                }
            }

            records?.Add(new GapCheckRecord(key.ObjectIndex.Value, key.Instance.Value, interval.BottomNm, interval.TopNm, tMax, capped, useClosure, members, participating));
            if (RegionChecks.LeavesGapExpanded(u0, [.. expanded]))
            {
                Fail(string.Create(CultureInfo.InvariantCulture, $"gap in object {key.ObjectIndex.Value} instance {key.Instance.Value} layer interval ({interval.BottomNm}, {interval.TopNm}] nm with cross-group yield (capped {capped}, closure {useClosure}) (ADR-040 D13.4)"));
            }
        }
    }

    /// <summary>设计不变式 (c) 补偿结果核对：每项 <c>Compensated</c> ⊆ offset(基准, ε)，ε = 1 µm，否则报 70。
    /// 基准为 XY 补偿之后的区域 <c>XyCompensated</c>（没有时为 <c>Uncompensated</c>）：XY 补偿可以外扩，P4 只在本层同伴层区间全同时放行；象脚补偿只内缩。
    /// 单区域时 P4 直接取 U′（peers = 1 的写法，U = R），同样在本条范围内。</summary>
    public static void CheckCompensation(MultiMaterialCheckInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        for (int t = 0; t < input.Layers.UnitCount; t++)
        {
            int slot = input.Layers.SlotAtRank(t);
            if (input.PlannedSlot(slot))
            {
                continue;
            }

            P4UnitView v = input.P4(slot);
            for (int r = 0; r < v.Compensated.Count; r++)
            {
                PolygonSet basis = v.XyCompensated is { } xy ? xy[r] : v.Uncompensated[r];
                if (RegionChecks.GrowsOutside(v.Compensated[r], basis, MultiMaterialRules.CompensationTolerance))
                {
                    Fail("Compensated region " + Str(r) + " of unit slot " + Str(slot) + " grows beyond offset(XyCompensated, 1 µm) (ADR-040 D13.4 invariant (c))");
                }
            }
        }
    }

    /// <summary>P3 槽位的零件截面 O_P = 零件截面 − ⋃ 负体积截面（与 P4 同一口径；U_0 由 P5a 从 P3 槽位重算）。</summary>
    public static IReadOnlyList<(PartIndex Part, PolygonSet Section)> PartSections(SliceRawResult unit)
    {
        ArgumentNullException.ThrowIfNull(unit);
        return [.. CrossGroupYield.PartSections(unit).Select(x => (x.Part, x.Section.Region))];
    }

    /// <summary>u 的零件 P 实际让出的对象：层厚不同的接收方的全部零件截面，等厚错开的接收方中胜过 P 的零件截面。</summary>
    private static List<PolygonSet> WinnersOver(MultiMaterialCheckInput input, RegionGroupKey key, PartIndex p, IReadOnlyList<YieldEntry> y)
    {
        var result = new List<PolygonSet>();
        foreach (YieldEntry e in y)
        {
            foreach ((PartIndex q, PolygonSet oq) in input.P3Parts(e.Slot))
            {
                if (e.Kind == YieldKind.Thinner || input.Ownership.Beats(key.ObjectIndex, key.Instance, q, p))
                {
                    result.Add(oq);
                }
            }
        }

        return result;
    }

    private static PolygonSet Union(IReadOnlyList<PolygonSet> sets)
    {
        var rings = new List<Point2[]>();
        foreach (PolygonSet s in sets)
        {
            for (int i = 0; i < s.Count; i++)
            {
                rings.AddRange(s[i].Rings());
            }
        }

        return rings.Count == 0 ? PolygonSet.Empty : RegionOps.Union(RingInput.FromRings(rings), FillRule.NonZero, Exact);
    }

    private static PolygonSet Intersection(PolygonSet a, PolygonSet b) =>
        a.Count == 0 || b.Count == 0 ? PolygonSet.Empty : RegionOps.Intersection(RingInput.FromSet(a), FillRule.NonZero, RingInput.FromSet(b), FillRule.NonZero, Exact);

    private static string Str(int v) => v.ToString(CultureInfo.InvariantCulture);

    private static string Edge(YieldEdge e) => "(" + Str(e.ReceiverSlot) + " " + Str(e.YieldingPart) + "→" + Str(e.ReceivingPart) + ")";

    private static void Fail(string message) => throw new InvalidOperationException("internal error: " + message);
}
