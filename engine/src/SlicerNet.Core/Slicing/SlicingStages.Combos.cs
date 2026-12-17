using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Pipeline.Warnings;
using SlicerNet.Core.Slicing.MultiMaterial;
using SlicerNet.Core.Slicing.Paint;

namespace SlicerNet.Core.Slicing;

public static partial class SlicingStages
{
    /// <summary>剖分中的一个单元：所属零件、区域、组合键中的修饰体（按 π 升序）与解析结果。</summary>
    private sealed record ComboCell(PartIndex Part, TrackedRegion Region, PartIndex[] Modifiers, ComboResult Combo);

    private sealed record ComboRegion(ComboResult Combo, TrackedRegion Region, PartIndex[] Parts)
    {
        /// <summary>合并进来的各单元的组合键（零件，修饰体），按单元次序；涂色转移按它找父区域的体积。改写新增的区域为空。</summary>
        public (PartIndex Part, PartIndex[] Modifiers)[] Sources { get; init; } = [];

        /// <summary>锥体或互锁梁改写新增的区域（没有组合键来源）；表面浮雕按贡献零件认定其成员。</summary>
        public bool Rewritten { get; init; }
    }

    /// <summary>一个墙组：成员区域、并集、生墙所用的表项（领头）与贡献零件。</summary>
    private sealed record WallGroupRegion(FilamentId Filament, RegionConfigRef Lead, TrackedRegion Region, PartIndex[] Parts, List<ComboRegion> Members)
    {
        /// <summary>领头成员的用途耗材（墙按它的外墙、内墙耗材；同一墙组外墙、内墙耗材相同）。</summary>
        public RoleFilaments LeadRoles { get; init; }
    }

    /// <summary>
    /// 有组合的物体的 P4 单元。同一（实例，层）的全部同伴用同一函数求出整个实例本层的剖分，各取自己耗材的区域：
    /// 零件截面减负体积后按胜负表做同层归属；按 π 依次用修饰体剖分每个零件；解析结果相同的单元合并为区域，耗材与墙兼容签名相同的区域合并为墙组（填充按成员切回 <see cref="FillPart"/>）；
    /// 墙组按规范序依次带余量减去前面的墙组；最后做运算链上限与血统自查，编号最小的同伴另做不重叠 / 不外长 / 不漏块三条断言（红线；失败 70）。
    /// 多头独立层高启用时同伴只取层区间与本单元完全相同的，剖分之后本组的区域再对层区间不同的同伴按"较厚一方让出"让出
    /// 〔照 Lix：slices_to_regions 在细层上分区域，apply_extruder_layer_heights 按区域合层；区域耗材不变的组合才放行，见 P3 规划〕。
    /// </summary>
    private static SliceUnitResult RegionUnitCombos(SlicePlan plan, IReadOnlyList<SliceRawResult> p3, RegionParameters rp, UnitContext ctx, IRegionCombos combos,
        Func<RegionGroupKey, RegionParameters> parametersOf, IReadOnlyDictionary<int, ConicalOverhang.Delta>? cones = null, Interlocking.InterlockingOverrides? beams = null, Interlocking.InterlockingStep.ComboSink? sink = null,
        PaintInstance? painted = null, Func<RegionGroupKey, RegionConfigRef?, int, RegionParameters>? embossParametersOf = null)
    {
        int slot = ctx.Index;
        UnitRef u = plan.Layers.UnitOfSlot(slot);
        GroupPlan g = plan.Groups[u.Group.Value];
        int i = u.GroupLayer;
        SliceSettings s = plan.Settings;
        IRegionBoolean boolean = s.Boolean;
        RegionOptions options = GeoRegionBoolean.Options;
        RegionGroupKey key = g.Key;
        bool multiHead = s.MultiHead is { Enabled: true };
        int[] peers = plan.Peers[slot];
        if (multiHead)
        {
            LayerSpec selfLayer = plan.Layers.LayerOfSlot(slot);
            peers = Array.FindAll(peers, q => plan.Layers.LayerOfSlot(q) is { } l && l.BottomNm == selfLayer.BottomNm && l.TopNm == selfLayer.TopNm);
        }

        var raws = new SliceRawResult[peers.Length];
        for (int q = 0; q < peers.Length; q++)
        {
            raws[q] = p3[peers[q]];
        }

        int self = Array.IndexOf(peers, slot);

        // 只跨一个细层的单元有 Π 时，归属结果取 Π，与无组合物体的 ① 同一路径（PlannedAttribution）；再在其上做修饰体剖分。
        List<(int Group, PartIndex Part, TrackedRegion Section)>? planned = multiHead ? PlannedAttribution(plan, peers, Enumerable.Range(0, peers.Length)) : null;
        (PolygonSet[] own, PartIndex[][] contributing, List<ComboRegion> regions) = SplitCombos(boolean, plan.Ownership, combos, key, g.Layers[i].SliceZNm - g.LiftNm, i, raws, multiHead, planned);

        // 悬垂可打印化：按打印区域预算的锥体结果先换入〔照 PrintObjectSlice.cpp：早于涂色、互锁梁〕；本层锥体增量之并并入断言的 U_0。
        PolygonSet coneAdd = PolygonSet.Empty;
        PolygonSet coneGiven = PolygonSet.Empty;
        bool coneRegionsApplied = false;
        if (cones is not null && cones.TryGetValue(peers[0], out ConicalOverhang.Delta? coned) && coned.Regions is { } coneRegions)
        {
            coneAdd = coned.Add;
            coneGiven = coned.GivenAway;
            coneRegionsApplied = true;
            ReplaceRegions(regions, coneRegions);
        }

        // 多色涂色：锥体之后、互锁梁之前按打印区域转移〔照 PrintObjectSlice.cpp〕。预算互锁梁的调用带涂色时交出转移之后的区域；预算锥体的调用不带涂色。
        PolygonSet biasGap = PolygonSet.Empty;
        var paintThin = new List<PolygonSet>(); // 涂色开运算删掉的细碎部分：只并入不漏块的覆盖一侧
        if (painted?.Masks[i] is { } masks)
        {
            PolygonSet? bias = painted.BiasGeometry?[i];
            PolygonSet? before = bias is null ? null : UnionOfRegions(regions);
            PaintCombos(plan, combos, key, g.Layers[i].SliceZNm - g.LiftNm, peers, regions, masks, painted.Boxes[i]!, painted.PaintedParts, ctx.Cancellation, bias, paintThin);

            // 混色组分偏置让出的区域照原版留空、不退回父耗材，是有意的让出，在断言的不漏块一条中作合法让出（与锥体分给别组的 coneGiven 不同，它在本单元截面之内）。
            if (before is not null)
            {
                biasGap = RegionOps.Difference(RingInput.FromSet(before), FillRule.NonZero, RingInput.FromSet(UnionOfRegions(regions)), FillRule.NonZero, GeoRegionBoolean.Options);
            }
        }

        // 表面浮雕混色夺取〔照 PrintObjectSlice.cpp：涂色之后、互锁梁之前〕：按打印区域（墙组合并之前）夺取，壳厚按区域表项的 P4 视图（<paramref name="embossParametersOf"/>；为 null 时不夺取）。
        // opening / closing 照原版留下的细缝不归任何区域，在断言的不漏块一条中作合法让出。夺取的物体照原版先做区域级混色偏置：按打印区域的外墙耗材内缩，
        // 墙组分开之后那次偏置不再做，内缩让出的区域同样作合法让出（同 biasGap）。其余物体的偏置仍在墙组分开之后（与原版不同）。
        PolygonSet embossGap = PolygonSet.Empty;
        bool biasedEarly = false;
        if (embossParametersOf is { } embossParameters && EmbossObject(s, key.ObjectIndex))
        {
            // 涂色物体同样提前偏置：PaintCombos 只按 BiasGeometry 夹取转移，区域级偏置原在墙组分开之后。
            if (s.Mixed is { BiasOn: true })
            {
                PolygonSet? beforeBias = self == 0 ? UnionOfRegions(regions) : null;
                for (int k = 0; k < regions.Count; k++)
                {
                    TrackedRegion old = regions[k].Region;
                    PolygonSet biased = MixedRegionBias(s, regions[k].Combo.Roles.OuterWall, g.Layers[i], old.Region);
                    if (!ReferenceEquals(biased, old.Region))
                    {
                        regions[k] = regions[k] with { Region = new TrackedRegion(biased, old.OpCount, old.Lineage) };
                    }
                }

                regions.RemoveAll(r => r.Region.Region.Count == 0);
                biasedEarly = true;
                if (beforeBias is not null)
                {
                    PolygonSet earlyGap = RegionOps.Difference(RingInput.FromSet(beforeBias), FillRule.NonZero, RingInput.FromSet(UnionOfRegions(regions)), FillRule.NonZero, GeoRegionBoolean.Options);
                    biasGap = biasGap.Count == 0 ? earlyGap : Support.ClassicGeo.UnionEx(biasGap, earlyGap);
                }
            }

            PolygonSet[]? stolen = EmbossTable(s, key.ObjectIndex, regions.Count, (g.Layers[i].TopNm - g.Layers[i].BottomNm) / 1e6, i == 0, k =>
            {
                ComboRegion cr = regions[k];
                FilamentId outer = cr.Combo.Roles.OuterWall;

                // 零件属于该打印区域（原版 volume_regions，不含涂色区域）：区域的解析结果等于该零件连同其某个修饰体子集的解析结果，或等于零件不带修饰体在本层高度的解析结果；
                // 锥体改写新增的区域没有来源，按贡献零件认定。涂色产生的区域不算。
                long zObj = g.Layers[i].SliceZNm - g.LiftNm;
                bool Member(int p) =>
                    Array.Exists(cr.Sources, src => src.Part.Value == p && combos.Resolve(key.ObjectIndex, zObj, src.Part, src.Modifiers) is { } viaSource && viaSource == cr.Combo)
                    || combos.Resolve(key.ObjectIndex, zObj, new PartIndex(p), []) is { } own && own == cr.Combo
                    || (cr.Rewritten && Array.IndexOf(cr.Parts, new PartIndex(p)) >= 0);
                return (cr.Region.Region, outer, Member, () => EmbossParameters(s, head => embossParameters(key, cr.Combo.Config, head), outer, cr.Combo.Roles.InnerWall));
            });
            if (stolen is not null)
            {
                PolygonSet? beforeEmboss = self == 0 ? UnionOfRegions(regions) : null;
                for (int k = 0; k < regions.Count; k++)
                {
                    if (!ReferenceEquals(stolen[k], regions[k].Region.Region))
                    {
                        TrackedRegion old = regions[k].Region;
                        regions[k] = regions[k] with { Region = new TrackedRegion(stolen[k], old.OpCount, old.Lineage | RegionLineage.Boolean) };
                    }
                }

                regions.RemoveAll(r => r.Region.Region.Count == 0);
                if (beforeEmboss is not null)
                {
                    embossGap = RegionOps.Difference(RingInput.FromSet(beforeEmboss), FillRule.NonZero, RingInput.FromSet(UnionOfRegions(regions)), FillRule.NonZero, GeoRegionBoolean.Options);
                }
            }
        }

        // 互锁梁：墙组合并之前的各区域即原版的打印区域。预算时交出本层的区域即返回；正式运行时用改写后的截面替换（本层原本没有、只分到梁的区域新增）。
        // 运算计数取改写后的 k（BeamOpDepth）；血统只加"布尔"：梁内的开 / 闭运算是原版互锁梁本身的边界，改写结果由下面的三条断言直接查。锥体同此。
        if (sink is not null)
        {
            sink(slot, [.. regions.Select(r => new Interlocking.ComboSlice(r.Combo, r.Region.Region, r.Region.OpCount, r.Parts))]);
            return new SliceUnitResult([], [], PolygonSet.Empty);
        }

        // 互锁梁改写照原版可能在多区域交汇处留下不归任何区域的小块〔照 InterlockingGenerator.cpp：每对区域各自减去对方的梁、
        // 只并入落在两者并集闭运算内的本方梁〕，原版不补；这块在断言的不漏块一条中作合法让出（照原版），其余漏块照旧拦。
        PolygonSet beamGap = PolygonSet.Empty;
        if (beams is not null && beams.Combos.TryGetValue(peers[0], out Dictionary<Interlocking.ComboKey, Interlocking.ComboBeam>? beamed))
        {
            PolygonSet? beforeBeams = self == 0 ? UnionOfRegions(regions) : null;
            ReplaceRegions(regions, beamed);
            if (beforeBeams is not null)
            {
                beamGap = RegionOps.Difference(RingInput.FromSet(beforeBeams), FillRule.NonZero, RingInput.FromSet(UnionOfRegions(regions)), FillRule.NonZero, GeoRegionBoolean.Options);
            }
        }

        List<WallGroupRegion> groups = WallGroups(regions, null);

        // (4) 墙组之间带余量分开。
        TrackedRegion[] finals = Separate(groups, options, s.FinalRegionTestHook is { } hook ? r => hook(slot, r) : null);

        // (5) 逐块自查，编号最小的同伴做三条断言。
        for (int j = 0; j < finals.Length; j++)
        {
            CheckChainAndLineage(slot, key, i, j, finals[j]);
        }

        if (self == 0)
        {
            // 有 Π 时 U_0′ = U_0 − ⋃ M_w（同 AssertInterval）：细组在层集合不同的粗层公共形状内合法地让出。
            PolygonSet given = planned is null ? coneGiven : WithCoarseMasks(plan, slot, coneGiven);
            AssertCombos(slot, i, own, finals, coneAdd, given, YieldedInUnit(biasGap, beamGap, embossGap, paintThin), ctx);
        }

        // 多头独立层高：本组的墙组对层区间不同的同伴让出（较厚一方让出，与原写法同一函数）；让出域从本组各墙组中减去。
        CrossGroupYield.Outcome? yield = null;
        if (multiHead)
        {
            var mine = new List<TrackedRegion>();
            for (int j = 0; j < groups.Count; j++)
            {
                if (groups[j].Filament == key.Filament && finals[j].Region.Count > 0)
                {
                    mine.Add(finals[j]);
                }
            }

            TrackedRegion union = mine.Count switch
            {
                0 => new TrackedRegion(PolygonSet.Empty, 0, RegionLineage.None),
                1 => mine[0],
                _ => TrackedRegion.Union([.. mine], options),
            };
            if (coneRegionsApplied && self >= 0 && union.Region.Count > 0)
            {
                // 锥体增量不参与让出（让出按归属之后、锥体之前的区域求，锥体之后再施加）：让出的输入限在本组 P3 截面之内。
                union = TrackedRegion.Intersect(union, TrackedRegion.FromP3(own[self], CrossGroupYield.SectionOpCount), options);
            }

            CrossGroupYield.Outcome y = CrossGroupYield.Apply(plan, p3, slot, union);
            yield = y;
            if (y.Domain.Count > 0)
            {
                var domain = new TrackedRegion(y.Domain, y.Region.OpCount, RegionLineage.Boolean);
                for (int j = 0; j < groups.Count; j++)
                {
                    if (groups[j].Filament == key.Filament && finals[j].Region.Count > 0)
                    {
                        finals[j] = TrackedRegion.Subtract(finals[j], domain, options);
                        CheckChainAndLineage(slot, key, i, j, finals[j]);
                    }
                }
            }

            AssertReceivers(slot, y.Domain.Count > 0 ? y.Region : union, y);
            if (s.MultiHeadMinNozzleNm is long dMin && y.ConflictArea2 > 2 * (Int128)dMin * dMin)
            {
                Warn(plan, ctx, SlicingWarnings.MultiHeadYield, new WarningLocation(key.ObjectIndex, null, key.Instance), CrossGroupYield.YieldWarning(new RegionGroupId(g.Id), i, y.ConflictArea2, y.IntersectArea2));
            }
        }

        // 混色区域级分量偏置〔照 PrintObjectSlice.cpp〕：外墙耗材为虚拟号的墙组，各成员在墙组区域内按本层偏置内缩后求并。原版在互锁梁之前对打印区域施加；
        // 本路径放在墙组分开与三条断言之后、XY 补偿之前（内缩留下的空缺不是剖分漏块，不进断言），只在偏置与互锁梁同开时互锁梁的输入不同（与原版不同）。
        if (s.Mixed is { BiasOn: true } && !biasedEarly)
        {
            for (int j = 0; j < groups.Count; j++)
            {
                WallGroupRegion wg = groups[j];
                if (finals[j].Region.Count == 0 || !s.Mixed.IsVirtual(wg.LeadRoles.OuterWall))
                {
                    continue;
                }

                PolygonSet biased;
                if (wg.Members.Count == 1)
                {
                    biased = MixedRegionBias(s, wg.LeadRoles.OuterWall, g.Layers[i], finals[j].Region);
                }
                else
                {
                    var pieces = new List<Polygon>();
                    foreach (ComboRegion m in wg.Members)
                    {
                        Append(pieces, MixedRegionBias(s, m.Combo.Roles.OuterWall, g.Layers[i], Intersect(boolean, m.Region.Region, finals[j].Region)));
                    }

                    biased = pieces.Count > 1 ? Support.ClassicGeo.UnionEx(PolygonSet.Create(pieces)) : PolygonSet.Create(pieces);
                }

                finals[j] = new TrackedRegion(biased, finals[j].OpCount, finals[j].Lineage);
            }
        }

        // 写入者（重叠警告与补偿记录）：同伴中最终区域非空、编号最小的组。
        int writer = -1;
        for (int q = 0; q < peers.Length && writer < 0; q++)
        {
            FilamentId f = plan.Groups[plan.Layers.UnitOfSlot(peers[q]).Group.Value].Key.Filament;
            for (int j = 0; j < groups.Count; j++)
            {
                if (groups[j].Filament == f && finals[j].Region.Count > 0)
                {
                    writer = q;
                    break;
                }
            }
        }

        PolygonSet union0 = PolygonSet.Empty;
        if (peers.Length == 1)
        {
            union0 = own[0];
        }
        else if (writer == self)
        {
            var all = new List<Point2[]>();
            Int128 sum = Int128.Zero;
            for (int q = 0; q < peers.Length; q++)
            {
                sum += own[q].Area2();
                AddRings(all, own[q]);
            }

            union0 = all.Count == 0 ? PolygonSet.Empty : boolean.Combine(BooleanKind.Union, all, FillRule.NonZero, [], FillRule.NonZero);
            if (writer == self && sum != union0.Area2())
            {
                var partIds = new List<int>();
                for (int q = 0; q < peers.Length; q++)
                {
                    foreach (PartIndex pi in contributing[q])
                    {
                        partIds.Add(pi.Value);
                    }
                }

                StableSort.Sort(partIds);
                Warn(plan, ctx, SlicingWarnings.PartOverlap, new WarningLocation(key.ObjectIndex, null, key.Instance),
                    PartOverlapMessage(partIds, g.Layers[i].TopNm, sum - union0.Area2()));
            }
        }

        // XY 补偿与象脚照原版：本实例本层的全部墙组按成员切回打印区域、按原版区域号排序后为"多个区域"（CompensateByRegion）。
        bool xyOn = rp.XyContourNm != 0 || rp.XyHoleNm != 0;
        bool efOn = NeedsCompensation(rp, i);
        (PolygonSet Xy, PolygonSet Final)?[]? fine = null;
        int fineProtected = 0, fineVanished = 0;
        if (xyOn && multiHead && InstanceLayersDiffer(plan, g))
        {
            // 多头独立层高、同一实例各组层序不同：照原版在细层上按组合剖分补偿、再按区域身份对所跨细层求交
            // 〔照 Lix PrintObjectSlice.cpp：slice_volumes 内对每个细层的各打印区域做，早于 apply_extruder_layer_heights〕。
            fine = FineComboCompensation(plan, parametersOf, rp, g, i, groups, out fineProtected, out fineVanished, ctx.Cancellation);
        }

        XyOutcome? outcome = null;
        bool coarseNeeded = fine is null ? xyOn || efOn : Array.Exists(fine, x => x is null);
        if (coarseNeeded)
        {
            // 按原版打印区域次序补偿：修饰体派生的区域按父项倒序建立，交界处外扩归区域号小的一方〔照 Lix PrintApply.cpp、PrintObjectSlice.cpp〕。
            outcome = CompensateByRegion(combos, key.ObjectIndex, s.Offset, boolean, groups, finals, rp.XyContourNm, rp.XyHoleNm, efOn, efOn ? ElephantFootAt(rp, i) : 0,
                ElephantFootMinWidth(rp, i, g.Layers[i].TopNm - g.Layers[i].BottomNm), s.SliceOf(g.Key.ObjectIndex).ClosingRadiusNm, plan.FrameOrigin(g.Key), perMember: s.OnlyObjects is not null);

            // 界面壳：开启的物体另给墙组成员单独补偿后的截面，墙组截面照上面的分支、不变。只在有多成员墙组时求。
            if (rp.InterfaceShells && outcome is { Members: null } o0 && groups.Exists(x => x.Members.Count > 1))
            {
                XyOutcome members = CompensateByRegion(combos, key.ObjectIndex, s.Offset, boolean, groups, finals, rp.XyContourNm, rp.XyHoleNm, efOn, efOn ? ElephantFootAt(rp, i) : 0,
                    ElephantFootMinWidth(rp, i, g.Layers[i].TopNm - g.Layers[i].BottomNm), s.SliceOf(g.Key.ObjectIndex).ClosingRadiusNm, plan.FrameOrigin(g.Key), perMember: true);
                outcome = o0 with { Members = members.Members };
            }
        }
        else if (rp.InterfaceShells && fine is not null)
        {
            // 细层补偿只在各组层序不同（有合层区域）时走，这样的物体开界面壳已由 P2 拒切。
            throw new InvalidOperationException("internal error: interface_shells on an object with per-extruder combined regions (MTV-4)");
        }

        var output = new List<LayerRegion>();
        for (int j = 0; j < groups.Count; j++)
        {
            WallGroupRegion wg = groups[j];
            PolygonSet region = finals[j].Region;
            if (wg.Filament != key.Filament || region.Count == 0)
            {
                continue;
            }

            PolygonSet compensated = region;
            PolygonSet xyCompensated = region;
            CompensationRecord record = default;
            if (fine is not null && fine[j] is { } fj)
            {
                compensated = fj.Final;
                xyCompensated = fj.Xy;
                bool first = writer == self && output.Count == 0;
                record = new CompensationRecord(efOn ? ElephantFootAt(rp, i) : 0, rp.XyContourNm, rp.XyHoleNm, first ? fineProtected : 0, first ? fineVanished : 0);
            }
            else if (outcome is { } o)
            {
                compensated = o.Final[j];
                xyCompensated = o.Xy[j];
                bool first = writer == self && output.Count == 0;
                record = new CompensationRecord(efOn ? ElephantFootAt(rp, i) : 0, rp.XyContourNm, rp.XyHoleNm, first ? o.Protected : 0, first ? o.Vanished : 0);
            }

            RoleFilaments leadRoles = wg.LeadRoles;
            (FilamentId regionFilament, ToolId regionTool) = RegionFilament(s, g, i, key.Filament);
            var descriptor = new RegionDescriptor(key.ObjectIndex, key.Instance, new RegionGroupId(g.Id), g.Layers[i], regionFilament, regionTool, wg.Parts, wg.Lead, record)
            {
                Roles = RegionRolesOf(s, g, i, leadRoles, regionFilament, wg.Lead),
                Configured = ConfiguredOf(s, key.Filament, leadRoles),
            };
            var fillParts = new List<FillPart>(wg.Members.Count > 1 ? wg.Members.Count : 0);
            if (wg.Members.Count > 1)
            {
                foreach (ComboRegion m in wg.Members)
                {
                    // 影子 P4：带上本成员单独补偿后的截面，成段按打印区域取它；无补偿时为分开后的墙组截面 ∩ 成员面（由成段一方求）。
                    (int Group, ComboRegion Member, PolygonSet Final, PolygonSet Xy)? mc = null;
                    if (outcome is { Members: { } ms })
                    {
                        foreach ((int Group, ComboRegion Member, PolygonSet Final, PolygonSet Xy) x in ms)
                        {
                            if (x.Group == j && ReferenceEquals(x.Member, m))
                            {
                                mc = x;
                                break;
                            }
                        }
                    }

                    fillParts.Add(new FillPart(m.Combo.Config, m.Region.Region)
                    {
                        Roles = RegionRolesOf(s, g, i, m.Combo.Roles, regionFilament, m.Combo.Config),
                        ConfiguredRoles = ConfiguredOf(s, key.Filament, m.Combo.Roles)?.Roles,
                        MemberCompensated = outcome is { Members: not null } ? mc?.Final ?? PolygonSet.Empty : null,
                        MemberXyCompensated = outcome is { Members: not null } ? mc?.Xy ?? PolygonSet.Empty : null,
                    });
                }
            }

            output.Add(new LayerRegion(descriptor, compensated, xyCompensated, region) { FillParts = fillParts });
        }

        PolygonSet? efLslices = fine is null ? outcome?.Lslices : null; // 细层补偿（多头独立层高）不出这一份，照常按区域求
        return yield is { } yo ? new SliceUnitResult(output, yo.Edges, yo.Domain) { ElephantFootLslices = efLslices } : new SliceUnitResult(output) { ElephantFootLslices = efLslices };
    }

    /// <summary>
    /// 一个（实例，层）的组合剖分：<paramref name="raws"/> 为参与的各组本层切片结果（组序），返回各组的（可打印 − 负体积）、贡献零件与按解析结果合并后的区域。
    /// P4 单元与多头独立层高的细层剖分都调用这一个函数〔照 Lix：slices_to_regions〕。<paramref name="lookupZ"/> 为查组合表所用的切片高度（物体坐标），
    /// <paramref name="attributed"/> 非空时为 P3 规划已求出的归属结果（Π，按零件序，组号为 <paramref name="raws"/> 的下标），归属步直接取它。
    /// </summary>
    private static (PolygonSet[] Own, PartIndex[][] Contributing, List<ComboRegion> Regions) SplitCombos(IRegionBoolean boolean, OwnershipTable? ownership, IRegionCombos combos,
        RegionGroupKey key, long lookupZ, int layer, SliceRawResult[] raws, bool multiHead,
        IReadOnlyList<(int Group, PartIndex Part, TrackedRegion Section)>? attributed = null)
    {
        RegionOptions options = GeoRegionBoolean.Options;
        var own = new PolygonSet[raws.Length];
        var contributing = new PartIndex[raws.Length][];
        var parts = new List<(int Group, PartIndex Part, TrackedRegion Section)>();
        var mods = new List<(PartIndex Part, TrackedRegion Section)>();
        var volumes = new SameLayerAttribution.LayerVolumes { Entries = combos.VolumeRegions(key.ObjectIndex, lookupZ) };
        for (int q = 0; q < raws.Length; q++)
        {
            SliceRawResult raw = raws[q];
            volumes.Add(raw);
            (own[q], contributing[q]) = Own(boolean, raw);
            foreach ((PartIndex part, TrackedRegion section) in CrossGroupYield.PartSections(raw))
            {
                parts.Add((q, part, section));
            }

            foreach (PartSection ps in raw.Parts)
            {
                // 多头路径每个组都切修饰体：同一层区间的同伴截面相同，只取第一份。
                if (ps.Role == PartRole.Modifier && ps.Section.Count > 0 && !(multiHead && mods.Exists(x => x.Part == ps.Part)))
                {
                    mods.Add((ps.Part, TrackedRegion.FromP3(ps.Section, CrossGroupYield.SectionOpCount)));
                }
            }
        }

        StableSort.Sort(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(parts), Comparer<(int Group, PartIndex Part, TrackedRegion Section)>.Create((x, y) => x.Part.CompareTo(y.Part)));
        StableSort.Sort(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(mods), Comparer<(PartIndex Part, TrackedRegion Section)>.Create((x, y) => x.Part.CompareTo(y.Part)));

        // 同层归属（不同组的零件之间，与原写法同一函数）；区域号按零件自身的区域配置（SameLayerAttribution.ComboRegionIds，照原版 PrintApply.cpp）。
        // P3 规划给出 Π 时直接取 Π。
        TrackedRegion[] sections;
        if (attributed is not null)
        {
            parts = [.. attributed];
            sections = [.. parts.Select(x => x.Section)];
        }
        else
        {
            sections = [.. parts.Select(x => x.Section)];
            if (parts.Count > 1 && ownership is not null)
            {
                (sections, _) = SameLayerAttribution.Apply(parts, ownership, key.ObjectIndex, key.Instance, options, null,
                    SameLayerAttribution.ComboRegionIds(combos, ownership, key.ObjectIndex, key.Instance, lookupZ, parts.Select(x => x.Part)), volumes);
            }
        }

        // (2) 修饰体剖分。
        ComboResult Lookup(PartIndex part, PartIndex[] modifiers) =>
            combos.Resolve(key.ObjectIndex, lookupZ, part, modifiers)
            ?? throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture,
                $"internal error: object {key.ObjectIndex.Value} part {part.Value} with modifiers [{string.Join(",", modifiers.Select(m => m.Value))}] meet at layer {layer} but the combination was not enumerated in P1 (D-MT-002 14.2)"));

        var cells = new List<ComboCell>();
        for (int k = 0; k < parts.Count; k++)
        {
            if (sections[k].Region.Count == 0)
            {
                continue;
            }

            PartIndex part = parts[k].Part;
            var list = new List<ComboCell> { new(part, sections[k], [], Lookup(part, [])) };
            foreach ((PartIndex m, TrackedRegion section) in mods)
            {
                if (m.Value < part.Value)
                {
                    // 排在零件之前的修饰体对它不起作用〔照 Lix PrintApply.cpp：修饰体只以排在它之前的项为父项〕。
                    continue;
                }

                var next = new List<ComboCell>(list.Count + 1);
                foreach (ComboCell c in list)
                {
                    if (!Predicates.InteriorsIntersect(c.Region.Region, section.Region))
                    {
                        next.Add(c);
                        continue;
                    }

                    PartIndex[] withM = [.. c.Modifiers, m];
                    ComboResult r = Lookup(part, withM);
                    if (r.Config == c.Combo.Config && r.Filament == c.Combo.Filament && r.Roles == c.Combo.Roles)
                    {
                        next.Add(c); // 不改变解析结果：不切开、不记入组合键（解析是左折叠）
                        continue;
                    }

                    TrackedRegion inside = TrackedRegion.Intersect(c.Region, section, options);
                    TrackedRegion outside = TrackedRegion.Subtract(c.Region, section, options);
                    if (inside.Region.Count > 0)
                    {
                        next.Add(new ComboCell(part, inside, withM, r));
                    }

                    if (outside.Region.Count > 0)
                    {
                        next.Add(c with { Region = outside });
                    }
                }

                list = next;
            }

            cells.AddRange(list);
        }

        // (3) 区域。
        var regions = new List<ComboRegion>();
        foreach (IGrouping<(int, FilamentId, RoleFilaments), ComboCell> grp in cells.GroupBy(c => (c.Combo.Config.Index, c.Combo.Filament, c.Combo.Roles)))
        {
            ComboCell[] members = [.. grp];
            TrackedRegion union = members.Length == 1 ? members[0].Region : TrackedRegion.Union([.. members.Select(c => c.Region)], options);
            regions.Add(new ComboRegion(members[0].Combo, union, SortedParts(members.Select(c => c.Part))) { Sources = [.. members.Select(c => (c.Part, c.Modifiers))] });
        }

        return (own, contributing, regions);
    }

    /// <summary>区域合并为墙组并按规范序排序。<paramref name="classOf"/> 非空时（多头独立层高的细层剖分）墙组另按它分开：层序不同的组的区域不进同一墙组（同一层区间的同伴才同墙，与 P4 单元一致）。</summary>
    private static List<WallGroupRegion> WallGroups(List<ComboRegion> regions, Func<ComboRegion, int>? classOf)
    {
        RegionOptions options = GeoRegionBoolean.Options;
        var groups = new List<WallGroupRegion>();
        foreach (IGrouping<(int, int), ComboRegion> grp in regions.GroupBy(r => (classOf is null ? 0 : classOf(r), r.Combo.WallSignature)))
        {
            // 墙组按墙签名分（签名含解析后的外墙、内墙耗材，不含区域耗材），可跨区域耗材〔照 Lix Layer.cpp〕；墙组归规范序第一个成员的耗材所在单元输出，
            // 同原版墙圈挂在第一个兼容区域上，其余成员的填充随 FillPart 按各自用途耗材打印。
            List<ComboRegion> members = [.. grp];
            StableSort.Sort(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(members), Comparer<ComboRegion>.Create(CompareRegions));

            // 生墙配置取组内稀疏密度最大的区域，相同取规范序靠前者〔照 Lix Layer.cpp：间隙填充的取舍看有无填充〕。
            ComboRegion lead = members[0];
            foreach (ComboRegion m in members)
            {
                if (m.Combo.SparseDensityPercent > lead.Combo.SparseDensityPercent)
                {
                    lead = m;
                }
            }

            TrackedRegion union = members.Count == 1 ? members[0].Region : TrackedRegion.Union([.. members.Select(r => r.Region)], options);
            groups.Add(new WallGroupRegion(members[0].Combo.Filament, lead.Combo.Config, union, SortedParts(members.SelectMany(r => r.Parts)), members) { LeadRoles = lead.Combo.Roles });
        }

        StableSort.Sort(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(groups), Comparer<WallGroupRegion>.Create((a, b) =>
        {
            int c = a.Parts[0].CompareTo(b.Parts[0]);
            if (c != 0)
            {
                return c;
            }

            c = a.Filament.CompareTo(b.Filament);
            return c != 0 ? c : a.Lead.Index.CompareTo(b.Lead.Index);
        }));
        return groups;
    }

    /// <summary>墙组按规范序依次带余量减去前面的墙组；<paramref name="hook"/> 为测试钩子（只在 P4 单元上接）。</summary>
    private static TrackedRegion[] Separate(List<WallGroupRegion> groups, in RegionOptions options, Func<TrackedRegion, TrackedRegion>? hook)
    {
        var finals = new TrackedRegion[groups.Count];
        for (int j = 0; j < groups.Count; j++)
        {
            if (j == 0)
            {
                finals[j] = groups[j].Region;
                continue;
            }

            TrackedRegion prior = j == 1 ? finals[0] : TrackedRegion.Union(finals.AsSpan(0, j), options);
            finals[j] = prior.Region.Count == 0 ? groups[j].Region : TrackedRegion.SubtractWithMargin(groups[j].Region, prior, options, out _);
            if (hook is not null)
            {
                finals[j] = hook(finals[j]);
            }
        }

        return finals;
    }

    /// <summary>两个区域的环逐个、顶点逐个相同。</summary>
    private static bool SameRings(PolygonSet a, PolygonSet b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        var ra = new List<Point2[]>();
        var rb = new List<Point2[]>();
        AddRings(ra, a);
        AddRings(rb, b);
        if (ra.Count != rb.Count)
        {
            return false;
        }

        for (int i = 0; i < ra.Count; i++)
        {
            if (!ra[i].AsSpan().SequenceEqual(rb[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool[] CreateFilled(int n)
    {
        var a = new bool[n];
        Array.Fill(a, true);
        return a;
    }

    /// <summary>
    /// 墙组分开之后的 XY 补偿与象脚按原版打印区域次序做：原版的补偿对象是打印区域、不是墙组〔照 Lix Layer.cpp、PrintObjectSlice.cpp："priority is given to the first regions"〕，
    /// 区域按建立次序（见 <see cref="IRegionCombos.RegionOrder"/>），后面的区域减去前面的区域。所以每个墙组 j 按成员区域切开，全部区域块按原版区域号排序后交给 <see cref="CompensateLayer"/>，
    /// 结果再按墙组求并。任一区域查不到区域号时按墙组的规范序。只有一个墙组时不切开；切开只改变两墙组交界处外扩归谁。
    /// </summary>
    private static XyOutcome CompensateByRegion(IRegionCombos combos, ObjectIndex obj, IRegionOffset offset, IRegionBoolean boolean, List<WallGroupRegion> groups, TrackedRegion[] finals,
        long a, long h, bool ef, long e, double wMin, long closingNm, Point2 origin, bool perMember = false)
    {
        // perMember（按区域成段的影子 P4）：成段要每个打印区域补偿后的截面，单墙组也按成员切开、走原版多区域分支〔照 PrintObjectSlice.cpp 按打印区域〕。
        if (groups.Count == 1 && !(perMember && groups[0].Members.Count > 1))
        {
            return CompensateLayer(offset, boolean, [finals[0].Region], a, h, ef, e, wMin, closingNm, origin);
        }

        var pieces = new List<(int Group, int Rank, PolygonSet Region)>(groups.Count);
        var pieceMembers = new List<ComboRegion?>(groups.Count);
        bool ranked = true;
        for (int j = 0; j < groups.Count; j++)
        {
            WallGroupRegion wg = groups[j];
            PolygonSet fj = finals[j].Region;
            if (fj.Count == 0)
            {
                pieces.Add((j, int.MaxValue, fj));
                pieceMembers.Add(null);
                continue;
            }

            if (wg.Members.Count == 1)
            {
                int rank = combos.RegionOrder(obj, wg.Members[0].Combo);
                ranked &= rank >= 0;
                pieces.Add((j, rank, fj));
                pieceMembers.Add(wg.Members[0]);
                continue;
            }

            bool whole = ReferenceEquals(fj, wg.Region.Region); // 未被前面的墙组减过：成员截面即区域块
            foreach (ComboRegion m in wg.Members)
            {
                PolygonSet piece = whole ? m.Region.Region : Intersect(boolean, m.Region.Region, fj);
                if (piece.Count > 0)
                {
                    int rank = combos.RegionOrder(obj, m.Combo);
                    ranked &= rank >= 0;
                    pieces.Add((j, rank, piece));
                    pieceMembers.Add(m);
                }
            }
        }

        if (ranked)
        {
            var order = new int[pieces.Count];
            for (int k = 0; k < order.Length; k++)
            {
                order[k] = k;
            }

            StableSort.Sort(order, Comparer<int>.Create((x, y) => pieces[x].Rank.CompareTo(pieces[y].Rank)));
            var sortedPieces = new List<(int Group, int Rank, PolygonSet Region)>(pieces.Count);
            var sortedMembers = new List<ComboRegion?>(pieces.Count);
            foreach (int k in order)
            {
                sortedPieces.Add(pieces[k]);
                sortedMembers.Add(pieceMembers[k]);
            }

            pieces = sortedPieces;
            pieceMembers = sortedMembers;
        }

        var regions = new PolygonSet[pieces.Count];
        bool[]? merge = null;
        for (int k = 0; k < pieces.Count; k++)
        {
            regions[k] = pieces[k].Region;
            if (pieceMembers[k] is { Combo.EmptyVolume: true })
            {
                // 减料体（四键都不 > 0）不进原版 Layer::merged〔照 Lix Layer.cpp〕。
                merge ??= CreateFilled(pieces.Count);
                merge[k] = false;
            }
        }

        var final = new PolygonSet[groups.Count];
        var xy = new PolygonSet[groups.Count];
        Array.Fill(final, PolygonSet.Empty);
        Array.Fill(xy, PolygonSet.Empty);
        XyOutcome o = CompensateLayer(offset, boolean, regions, a, h, ef, e, wMin, closingNm, origin, merge);
        var finalParts = new List<PolygonSet>?[groups.Count];
        var xyParts = new List<PolygonSet>?[groups.Count];
        for (int k = 0; k < pieces.Count; k++)
        {
            int j = pieces[k].Group;
            (finalParts[j] ??= []).Add(o.Final[k]);
            (xyParts[j] ??= []).Add(o.Xy[k]);
        }

        for (int j = 0; j < groups.Count; j++)
        {
            if (finalParts[j] is { } fp)
            {
                final[j] = fp.Count == 1 ? fp[0] : Merged(offset, boolean, [.. fp], 0, null);
                xy[j] = xyParts[j]!.Count == 1 ? xyParts[j]![0] : Merged(offset, boolean, [.. xyParts[j]!], 0, null);
            }
        }

        (int Group, ComboRegion Member, PolygonSet Final, PolygonSet Xy)[]? members = null;
        if (perMember)
        {
            var list = new List<(int Group, ComboRegion Member, PolygonSet Final, PolygonSet Xy)>(pieces.Count);
            for (int k = 0; k < pieces.Count; k++)
            {
                if (pieceMembers[k] is { } m)
                {
                    list.Add((pieces[k].Group, m, o.Final[k], o.Xy[k]));
                }
            }

            members = [.. list];
        }

        return new XyOutcome(final, xy, o.Protected, o.Vanished) { Members = members, Lslices = o.Lslices };
    }

    /// <summary>
    /// 组合路径的涂色转移〔照 PrintObjectSlice.cpp apply_mm_segmentation 非混色路径〕：父区域为本（实例，层）的各打印区域（锥体之后），区域中任一零件带涂色即为涂色父区域。
    /// 目标区域取该父区域第一个涂色体积的涂色区域（<see cref="IRegionCombos.Painted"/>），别名或本实例没有该耗材的组时跳过；转移之后按（表项，区域耗材，用途耗材）合并。
    /// 运算计数：k 取来源区域的最大值加转移深度；血统只加"布尔"：5ε 开运算与 10ε 闭运算是原版涂色转移本身的边界，只改动 ≤ 1 µm 的细条与缝，三条断言不放宽。
    /// </summary>
    private static void PaintCombos(SlicePlan plan, IRegionCombos combos, RegionGroupKey key, long lookupZ, int[] peers, List<ComboRegion> regions, PolygonSet[] masks, PaintSides.Box[] boxes,
        HashSet<PartIndex> paintedParts, System.Threading.CancellationToken ct, PolygonSet? biasGeometry = null, List<PolygonSet>? thinLoss = null)
    {
        var filaments = new HashSet<FilamentId>();
        foreach (int q in peers)
        {
            filaments.Add(plan.Groups[plan.Layers.UnitOfSlot(q).Group.Value].Key.Filament);
        }

        // 各父区域的涂色体积：零件体积优先（原版体积区域先列零件再列修饰体），再按单元次序；改写新增、没有来源的区域取其贡献零件。
        var source = new (PartIndex Part, PartIndex[] Modifiers)?[regions.Count];
        for (int r = 0; r < regions.Count; r++)
        {
            (PartIndex Part, PartIndex[] Modifiers)[] sources = regions[r].Sources.Length > 0 ? regions[r].Sources : [.. regions[r].Parts.Select(x => (x, Array.Empty<PartIndex>()))];
            foreach ((PartIndex part, PartIndex[] mods) in sources)
            {
                if (paintedParts.Contains(part) && (source[r] is null || (source[r]!.Value.Modifiers.Length > 0 && mods.Length == 0)))
                {
                    source[r] = (part, mods);
                }
            }
        }

        var comboOf = new Dictionary<(int Config, FilamentId Filament, RoleFilaments Roles), ComboResult>();
        (int Config, FilamentId Filament, RoleFilaments Roles) Identity(ComboResult c) => (c.Config.Index, c.Filament, c.Roles);
        (int, FilamentId, RoleFilaments) SelfOf(int r)
        {
            var id = Identity(regions[r].Combo);
            comboOf.TryAdd(id, regions[r].Combo);
            return id;
        }

        bool Target(int r, int e, out (int, FilamentId, RoleFilaments) target)
        {
            target = default;
            var filament = new FilamentId(e - 1);
            (PartIndex part, PartIndex[] mods) = source[r]!.Value;
            ComboResult? found = regions[r].Sources.Length > 0
                ? combos.Painted(key.ObjectIndex, lookupZ, part, mods, filament)
                : combos.PaintedOf(key.ObjectIndex, lookupZ, regions[r].Combo, paintedParts.Contains, filament); // 锥体新增的区域没有组合键来源：按其解析结果找
            if (!filaments.Contains(filament) || found is not { } painted)
            {
                return false; // 找不到目标（原版记日志跳过）或涂色配置即父区域（别名）
            }

            target = Identity(painted);
            comboOf.TryAdd(target, painted);
            return true;
        }

        // 别名：本实例有该耗材的组、但找不到不同于父区域的涂色区域（涂色表不登记与父区域相同的配置）。
        bool Alias(int r, int e)
        {
            var filament = new FilamentId(e - 1);
            if (!filaments.Contains(filament))
            {
                return false;
            }

            (PartIndex part, PartIndex[] mods) = source[r]!.Value;
            ComboResult? found = regions[r].Sources.Length > 0
                ? combos.Painted(key.ObjectIndex, lookupZ, part, mods, filament)
                : combos.PaintedOf(key.ObjectIndex, lookupZ, regions[r].Combo, paintedParts.Contains, filament);
            return found is null;
        }

        var split = PaintSplit(regions.Count, r => regions[r].Region.Region, SelfOf, r => source[r] is not null, Target, masks, boxes, ct, biasGeometry, Alias, thinLoss);
        int depth = masks.Length + 4; // 差（每状态 1）、开运算 2、并 1、闭运算 2 的最长链上界
        var output = new List<ComboRegion>(split.Count);
        foreach (((int, FilamentId, RoleFilaments) id, PolygonSet region, List<int> from) in split)
        {
            ComboRegion first = regions[from[0]];
            if (from.Count == 1 && ReferenceEquals(region, first.Region.Region) && Identity(first.Combo) == id)
            {
                output.Add(first); // 整块保留的区域不变
                continue;
            }

            int k = 0;
            RegionLineage lineage = RegionLineage.Boolean;
            foreach (int r in from)
            {
                k = Math.Max(k, regions[r].Region.OpCount);
                lineage |= regions[r].Region.Lineage;
            }

            // 解析结果不变的来源（父区域余下部分、同配置的涂色别名）保留组合键来源，供表面浮雕按 volume_regions 认定区域；涂色区域为空。
            ComboResult combo = comboOf[id];
            output.Add(new ComboRegion(combo, new TrackedRegion(region, k + depth, lineage), SortedParts(from.SelectMany(r => regions[r].Parts)))
            {
                Sources = [.. from.Where(r => regions[r].Combo == combo).SelectMany(r => regions[r].Sources)],
                Rewritten = from.Exists(r => regions[r].Combo == combo && regions[r].Rewritten),
            });
        }

        regions.Clear();
        regions.AddRange(output);
        regions.RemoveAll(r => r.Region.Region.Count == 0);
    }

    /// <summary>用预算的改写结果（锥体或互锁梁）替换各区域：有的换截面与贡献零件（k 取两者较大，血统只加"布尔"），本层原本没有的按表项序新增，空区域删去。</summary>
    /// <summary>各打印区域截面之并（混色偏置让出域用）。</summary>
    private static PolygonSet UnionOfRegions(List<ComboRegion> regions)
    {
        var rings = new List<Point2[]>();
        foreach (ComboRegion r in regions)
        {
            AddRings(rings, r.Region.Region);
        }

        return rings.Count == 0 ? PolygonSet.Empty : RegionOps.Union(RingInput.FromRings(rings), FillRule.NonZero, GeoRegionBoolean.Options);
    }

    private static void ReplaceRegions(List<ComboRegion> regions, Dictionary<Interlocking.ComboKey, Interlocking.ComboBeam> rewritten)
    {
        var seen = new HashSet<Interlocking.ComboKey>();
        for (int r = 0; r < regions.Count; r++)
        {
            var id = Interlocking.ComboKey.Of(regions[r].Combo);
            seen.Add(id);
            if (rewritten.TryGetValue(id, out Interlocking.ComboBeam? b))
            {
                TrackedRegion old = regions[r].Region;
                regions[r] = regions[r] with { Region = new TrackedRegion(b.Region, Math.Max(old.OpCount, b.OpCount), old.Lineage | RegionLineage.Boolean), Parts = b.Parts.Length > 0 ? b.Parts : regions[r].Parts };
            }
        }

        foreach (KeyValuePair<Interlocking.ComboKey, Interlocking.ComboBeam> kv in rewritten.OrderBy(kv => kv.Value.Combo.Config.Index).ThenBy(kv => kv.Key.Filament))
        {
            if (!seen.Contains(kv.Key) && kv.Value.Region.Count > 0 && kv.Value.Parts.Length > 0)
            {
                regions.Add(new ComboRegion(kv.Value.Combo, new TrackedRegion(kv.Value.Region, kv.Value.OpCount, RegionLineage.Boolean), kv.Value.Parts) { Rewritten = true });
            }
        }

        regions.RemoveAll(r => r.Region.Region.Count == 0);
    }

    private static int CompareRegions(ComboRegion a, ComboRegion b)
    {
        int c = a.Parts[0].CompareTo(b.Parts[0]);
        return c != 0 ? c : a.Combo.Config.Index.CompareTo(b.Combo.Config.Index);
    }

    private static PartIndex[] SortedParts(IEnumerable<PartIndex> parts)
    {
        var set = new SortedSet<PartIndex>(parts);
        return [.. set];
    }

    /// <summary>运算链上限（k &gt; 170 判 <c>GEO_OP_CHAIN_LIMIT</c>）与血统不变式 (b)，同 <see cref="AssertChainAndLineage"/>，带区域号。</summary>
    private static void CheckChainAndLineage(int slot, RegionGroupKey key, int layer, int region, TrackedRegion final)
    {
        if (final.OpCount > MultiMaterialRules.GeoOpChainLimit)
        {
            throw SlicingException.Unsupported("GEO_OP_CHAIN_LIMIT.chain", "geo_op_chain_limit", string.Create(CultureInfo.InvariantCulture, $"k={final.OpCount};object={key.ObjectIndex.Value};instance={key.Instance.Value};layer={layer};region={region}"), ("object", key.ObjectIndex.Value.ToString(CultureInfo.InvariantCulture)), ("instance", key.Instance.Value.ToString(CultureInfo.InvariantCulture)), ("layer", layer.ToString(CultureInfo.InvariantCulture)), ("region", region.ToString(CultureInfo.InvariantCulture)), ("k", final.OpCount.ToString(CultureInfo.InvariantCulture)), ("max", MultiMaterialRules.GeoOpChainLimit.ToString(CultureInfo.InvariantCulture)));
        }

        if ((final.Lineage & RegionLineage.Offset) != 0)
        {
            throw new InvalidOperationException("internal error: final region of unit slot " + slot.ToString(CultureInfo.InvariantCulture) + " has an offset in its lineage after P3 (ADR-040 D13.4 invariant (b))");
        }
    }

    /// <summary>
    /// 本单元截面之内的合法让出之并：偏置让出、互锁梁留空、浮雕夺取留缝与涂色开运算的细碎部分。只交给 <see cref="AssertCombos"/> 的不漏块一条作减数，不从 U_0 扣去：
    /// 区域本身是 Clipper1 的非规范输出，与差集在边上可有几 µm 宽的细条重叠，从 U_0 扣去会在 U_0 边上误报纳米宽的细缝，或把伸进让出区的细条报成外长。
    /// </summary>
    internal static PolygonSet YieldedInUnit(PolygonSet biasGap, PolygonSet beamGap, PolygonSet embossGap, IEnumerable<PolygonSet> paintThin)
    {
        var rings = new List<Point2[]>();
        AddRings(rings, biasGap);
        AddRings(rings, beamGap);
        AddRings(rings, embossGap);
        foreach (PolygonSet thin in paintThin)
        {
            AddRings(rings, thin);
        }

        return rings.Count == 0 ? PolygonSet.Empty : RegionOps.Union(RingInput.FromRings(rings), FillRule.NonZero, GeoRegionBoolean.Options);
    }

    /// <summary>
    /// 整个实例本层的三条断言（红线，失败 70）：不同墙组的最终区域两两不重叠超过 d；每块不外长出 U_0；U_0 不漏块（w）。
    /// U_0 = 各同伴的（可打印 − 负体积）之并，并上本层锥体增量 <paramref name="coneAdd"/>，减去锥体分给层序不同的组的部分 <paramref name="coneGiven"/>；比较补偿前的区域。
    /// <paramref name="yielded"/>（偏置让出、梁留空、浮雕夺取留缝、涂色开运算细碎部分）只在不漏块一条里另作一块减数；不外长一条不扣它们。
    /// 不漏块为真时出黄色 <c>E-SELFCHECK.region_gap</c> 后继续（<paramref name="sink"/> 为 null 时照旧抛异常）；不外长为真时生产中出黄色
    /// <c>E-SELFCHECK.region_outside</c> 后继续，<paramref name="sink"/> 为 null 或严格模式（测试 / CI）照旧抛异常。
    /// </summary>
    internal static void AssertCombos(int slot, int layer, PolygonSet[] own, TrackedRegion[] finals, PolygonSet coneAdd, PolygonSet coneGiven, PolygonSet yielded, IWarningSink? sink = null)
    {
        // 唯一的最终区域逐点就是唯一的同伴截面（单零件、无锥体改写）时三条都必然成立，不再求 U_0（同 AssertInterval 的短路）：
        // 求并会把截面里一端贴在外轮廓上的纳米宽细刺当作毛刺删去，而区域照原版保留它，误报外长。
        if (finals.Length == 1 && own.Length == 1 && coneAdd.Count == 0 && coneGiven.Count == 0 && yielded.Count == 0 && SameRings(finals[0].Region, own[0]))
        {
            return;
        }

        var u0Rings = new List<Point2[]>();
        foreach (PolygonSet o in own)
        {
            AddRings(u0Rings, o);
        }

        AddRings(u0Rings, coneAdd); // 本层锥体增量（只并入锥体这一步的直接输出，不加余量）

        if (u0Rings.Count == 0)
        {
            return;
        }

        PolygonSet u0 = RegionOps.Union(RingInput.FromRings(u0Rings), FillRule.NonZero, GeoRegionBoolean.Options);
        if (coneGiven.Count > 0)
        {
            // 多头独立层高：锥体分给层序不同的组的区域的部分不在本单元（ConicalOverhang.Delta.GivenAway）。
            u0 = RegionOps.Difference(RingInput.FromSet(u0), FillRule.NonZero, RingInput.FromSet(coneGiven), FillRule.NonZero, GeoRegionBoolean.Options);
        }

        string where = "unit slot " + slot.ToString(CultureInfo.InvariantCulture) + " layer " + layer.ToString(CultureInfo.InvariantCulture);
        for (int a = 0; a < finals.Length; a++)
        {
            for (int b = a + 1; b < finals.Length; b++)
            {
                if (RegionChecks.OverlapsBeyondTolerance(finals[a].Region, finals[b].Region, MultiMaterialRules.RegionOverlapTolerance))
                {
                    throw new InvalidOperationException("internal error: modifier regions " + a.ToString(CultureInfo.InvariantCulture) + " and " + b.ToString(CultureInfo.InvariantCulture)
                        + " overlap beyond d at " + where + " (S-MT-002 3.6.4; D-MT-002 14)");
                }
            }

            if (RegionChecks.GrowsOutside(finals[a].Region, u0, MultiMaterialRules.RegionOverlapTolerance))
            {
                string detail = "internal error: modifier region " + a.ToString(CultureInfo.InvariantCulture) + " grows outside U0 at " + where + " (S-MT-002 3.6.4; D-MT-002 14)";
                if (sink is null || Pipeline.Warnings.SelfCheckWarnings.Strict)
                {
                    throw new InvalidOperationException(detail);
                }

                RegionOutsideWarning(sink, layer, finals[a].Region, u0); // 生产：黄色警告（仅调试可见）；测试 / CI 照旧抛
            }
        }

        PolygonSet[] covered = yielded.Count == 0 ? [.. finals.Select(f => f.Region)] : [.. finals.Select(f => f.Region), yielded];
        if (RegionChecks.LeavesGap(u0, covered, MultiMaterialRules.RegionGapTolerance))
        {
            if (sink is null)
            {
                throw new InvalidOperationException("internal error: modifier regions leave a gap in U0 at " + where + " (S-MT-002 3.6.4; D-MT-002 14)");
            }

            RegionGapWarning(sink, layer, u0, covered);
        }
    }
}
