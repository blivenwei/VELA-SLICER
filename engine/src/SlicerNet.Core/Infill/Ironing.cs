using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Infill;

public enum IroningType
{
    /// <summary>no ironing。</summary>
    None,

    /// <summary>top：各层顶面。</summary>
    Top,

    /// <summary>topmost：只在物体最高层（没有上层）。</summary>
    Topmost,

    /// <summary>solid：顶面、底面与内部实心（无非实心填充时整层）。</summary>
    Solid,
}

/// <summary>一个区域的熨烫参数（已按顶面耗材取 <c>filament_ironing_*</c> 覆盖）。长度为 nm；流量为百分数；角度为度。
/// <paramref name="ObjectLayerHeightNm"/> 为物体 <c>layer_height</c>（原版熨烫厚度按它，不按本层层厚）。</summary>
public readonly record struct IroningSettings(
    IroningType Type,
    bool Concentric,
    long SpacingNm,
    long InsetNm,
    double FlowPercent,
    double SpeedMmS,
    double AngleDeg,
    bool AngleFixed,
    long NozzleNm,
    int Filament,
    long ObjectLayerHeightNm);

/// <summary>
/// 一层的熨烫〔照 Lix Fill.cpp choose_ironing_extruder、make_ironing〕：
/// 各区域按开关定是否熨烫，参数相同的区域合成一组，组内面合并后与（层轮廓 ⊖ 内缩）求交，逐块出单调直线，记入组内第一个区域。
/// </summary>
internal static class Ironing
{
    /// <summary>原版 ClipperSafetyOffset（10 个缩放单位 = 10 nm）。</summary>
    private const long SafetyNm = 10;

    private readonly record struct Member(int Region, int Part, IroningSettings S, double AngleDeg, bool Fixed);

    /// <summary>
    /// 产出各区域追加的熨烫路径（按区域序；没有为 null）。有墙组成员的区域按成员各自的参数与成员面熨烫（<see cref="Member"/>）。
    /// <paramref name="roles"/> 给出区域（成员）写回后的角色划分（solid 判"整层熨烫"与取内部实心用）；
    /// <paramref name="hasVoid"/> 给出区域（成员）本层是否有多层合并留下的空面（原版 stInternalVoid，solid 判"整层熨烫"用）。成员号 −1 为整个区域。
    /// </summary>
    internal static List<InfillPath>?[]? Generate(InfillGeometry geo, InfillUnitInput input, int k, Func<int, int, RolePartition> roles, Func<int, int, bool> hasVoid)
    {
        ReadOnlySpan<LayerRegion> regions = input.Own.Regions;
        InfillWindow window = input.Window;
        bool topmost = k == window.LayerCount - 1;
        var members = new List<Member>();
        for (int r = 0; r < regions.Length; r++)
        {
            if (regions[r].Compensated.Count == 0)
            {
                continue;
            }

            IReadOnlyList<InfillParameters> parts = PartsOf(input, r);
            for (int j = parts.Count == 0 ? -1 : 0; j < parts.Count; j++)
            {
                AddMember(members, r, j, j < 0 ? input.Parameters[r] : parts[j], topmost);
            }
        }

        if (members.Count == 0)
        {
            return null;
        }

        // 按原版 operator< 的字段排序（耗材、线距、厚度、速度、角度、固定、内缩；不含图案），再把与前一项全等（含图案）的连成一组。
        Member[] sorted = [.. members];
        StableSort.Sort(sorted, Comparer<Member>.Create(static (a, b) =>
        {
            int c = a.S.Filament.CompareTo(b.S.Filament);
            c = c != 0 ? c : a.S.SpacingNm.CompareTo(b.S.SpacingNm);
            c = c != 0 ? c : (a.S.ObjectLayerHeightNm * a.S.FlowPercent).CompareTo(b.S.ObjectLayerHeightNm * b.S.FlowPercent);
            c = c != 0 ? c : a.S.SpeedMmS.CompareTo(b.S.SpeedMmS);
            c = c != 0 ? c : a.AngleDeg.CompareTo(b.AngleDeg);
            c = c != 0 ? c : a.Fixed.CompareTo(b.Fixed);
            return c != 0 ? c : a.S.InsetNm.CompareTo(b.S.InsetNm);
        }));

        PolygonSet lslices = LayerUnion(geo, window, k);
        PolygonSet? upper = null;
        PolygonSet? lower = null;
        Dictionary<PrintingRegionId, PolygonSet>? upperSame = null, lowerSame = null;
        Dictionary<(int Region, int Part), PrintingRegionSlice>? split = null;
        var extra = new List<InfillPath>?[regions.Length];
        for (int i = 0; i < sorted.Length;)
        {
            int j = i + 1;
            while (j < sorted.Length && Same(sorted[i], sorted[j]))
            {
                j++;
            }

            Member head = sorted[i];
            var polys = new List<PolygonSet>();
            var infills = new List<PolygonSet>();
            for (int m = i; m < j; m++)
            {
                int r = sorted[m].Region;
                int part = sorted[m].Part;
                InfillParameters p = part < 0 ? input.Parameters[r] : input.FillPartParameters[r][part];
                PolygonSet slice = part < 0 ? regions[r].Compensated : geo.Inter(regions[r].Compensated, PrintingRegions.MemberFace(geo, regions[r], part, p.ClassifyByRegion, compensated: true));
                bool everything = sorted[m].S.Type == IroningType.Solid;
                RolePartition rp = everything ? roles(r, part) : null!;
                // 稀疏面只计有宽度的块：小稀疏转实心按布尔差扣除，沿填充区边界会留下宽不足 2·SafetyNm 的残条；
                // 原版是把整块 stInternal 改类型，不留残条，这些层整层熨烫〔照 Lix Fill.cpp、LayerRegion.cpp〕。
                bool completely = everything
                    && !(p.DensityPercent <= 95 && HasWidth(geo, rp.Sparse)) && rp.InternalBridges.Count == 0 && rp.ForeignInternalBridges.Count == 0 && !hasVoid(r, part);
                if (completely)
                {
                    polys.Add(slice); // 无非实心填充：整层熨烫〔照 Lix Fill.cpp〕
                    continue;
                }

                if (p.ClassifyByRegion)
                {
                    // 顶面按同一打印区域的上层判；实心熨烫另熨首层以上的托底（原版 stBottom）。
                    bool hasUpper = k + 1 < window.LayerCount && k + 1 <= window.LastLayer;
                    lower ??= k > 0 ? LayerUnion(geo, window, k - 1) : PolygonSet.Empty;
                    upperSame ??= hasUpper ? PrintingRegions.SlicesAt(geo, window.RegionsAt(k + 1)) : [];
                    lowerSame ??= k > 0 ? PrintingRegions.SlicesAt(geo, window.RegionsAt(k - 1)) : [];
                    split ??= [];
                    if (!split.TryGetValue((r, part), out PrintingRegionSlice? pr))
                    {
                        foreach (PrintingRegionSlice x in PrintingRegions.Split(geo, regions[r]))
                        {
                            split[(r, x.Part)] = x;
                        }

                        pr = split.TryGetValue((r, part), out PrintingRegionSlice? found) ? found
                            : new PrintingRegionSlice(PrintingRegions.Lead(regions[r]), -1, regions[r].XyCompensated, regions[r].Compensated); // 成员参数不全时按整个区域
                        split[(r, part)] = pr;
                    }

                    (PolygonSet top, PolygonSet supported) = TopAndSupported(geo, pr.Compensated, p, hasUpper ? PrintingRegions.Get(upperSame, pr.Id) : null, lower,
                        k > 0 ? PrintingRegions.Get(lowerSame, pr.Id) : null);
                    if (p.TopShellLayers > 0)
                    {
                        polys.Add(top);
                    }

                    if (everything && p.BottomShellLayers > 0 && supported.Count > 0)
                    {
                        polys.Add(supported);
                    }
                }
                else if (p.TopShellLayers > 0)
                {
                    upper ??= k + 1 < window.LayerCount && k + 1 <= window.LastLayer ? LayerUnion(geo, window, k + 1) : PolygonSet.Empty;
                    lower ??= k > 0 ? LayerUnion(geo, window, k - 1) : PolygonSet.Empty;
                    polys.Add(TopSlices(geo, slice, p, upper, lower, k > 0));
                }

                // stBottom 只出现在第 0 层（其上的底面为 stBottomBridge，原版有意不熨烫）〔照 Lix Fill.cpp、PrintObject.cpp〕。
                if (everything && p.BottomShellLayers > 0 && k == 0)
                {
                    polys.Add(slice);
                }

                if (everything && rp.Solid.Count > 0)
                {
                    infills.Add(rp.Solid);
                }
            }

            PolygonSet merged;
            if (infills.Count > 0 || j > i + 1)
            {
                polys.AddRange(infills);
                merged = geo.OffsetMiter(geo.Union(polys), SafetyNm); // union_safety_offset
            }
            else
            {
                merged = geo.Union(polys);
            }

            long inset = head.S.InsetNm == 0 ? (long)Numerics.Rounding.HalfUp(head.S.NozzleNm, 2) : head.S.InsetNm;
            PolygonSet areas = geo.Inter(merged, geo.OffsetMiter(lslices, -inset));
            if (areas.Count > 0)
            {
                Emit(geo, input, sorted, i, j, areas, extra);
            }

            i = j;
        }

        return extra;
    }

    /// <summary>面内缩 <see cref="SafetyNm"/> 后仍非空（排除布尔运算留下的零宽残条）。</summary>
    private static bool HasWidth(InfillGeometry geo, PolygonSet a) => a.Count > 0 && geo.OffsetMiter(a, -SafetyNm).Count > 0;

    private static void AddMember(List<Member> members, int r, int j, in InfillParameters p, bool topmost)
    {
        IroningSettings s = p.Ironing;
        if (s.Type == IroningType.None)
        {
            return;
        }

        // 开关〔照 Lix Fill.cpp〕：solid 恒熨烫；top / topmost 要求 top_shell_layers > 0（旋转花瓶判不支持，不计其分支）。
        bool gate = s.Type == IroningType.Solid || (p.TopShellLayers > 0 && (s.Type == IroningType.Top || (s.Type == IroningType.Topmost && topmost)));
        if (!gate)
        {
            return;
        }

        // 角度〔照 OrcaSlicer Fill.cpp〕：基准角 = top_layer_direction（已设）或本层实心模板角（模板空时 solid_infill_direction）；
        // ironing_angle_fixed 时基准取 0；固定（不逐层加 90°）= ironing_angle_fixed 或 top_layer_direction 已设或实心模板非空。
        // 按模型对齐：在 ironing_angle_fixed 取舍之后加实例旋转（double atan2）；基准角取不含对齐偏置的模板角。
        bool topSet = p.TopLayerDirectionDeg >= 0;
        if (!topSet)
        {
            p.RequireSolidAngle(); // 熨烫未设顶面方向时求实心模板角，用到才拒切
        }

        double baseDeg = topSet ? p.TopLayerDirectionDeg : p.SolidAngleDeg - p.AlignOffsetDeg;
        double angle = (s.AngleFixed ? 0 : baseDeg) + s.AngleDeg + p.AlignOffsetDegExact;
        members.Add(new Member(r, j, s, angle, s.AngleFixed || topSet || p.SolidFixedAngle));
    }

    internal static IReadOnlyList<InfillParameters> PartsOf(InfillUnitInput input, int r) =>
        input.Own.Regions[r].FillParts.Count > 0 && r < input.FillPartParameters.Count && input.FillPartParameters[r].Count == input.Own.Regions[r].FillParts.Count
            ? input.FillPartParameters[r]
            : [];

    private static bool Same(in Member a, in Member b) =>
        a.S.Filament == b.S.Filament && a.S.SpacingNm == b.S.SpacingNm && a.S.ObjectLayerHeightNm * a.S.FlowPercent == b.S.ObjectLayerHeightNm * b.S.FlowPercent
        && a.S.SpeedMmS == b.S.SpeedMmS && a.AngleDeg == b.AngleDeg && a.Fixed == b.Fixed && a.S.Concentric == b.S.Concentric && a.S.InsetNm == b.S.InsetNm;

    /// <summary>
    /// 层轮廓（原版 lslices）：该层本实例全部区域之并。象脚补偿层取补偿前的截面 R^xy：原版这些层的 lslices 换回未补偿的轮廓〔照 Lix PrintObjectSlice.cpp〕，区域切片仍是补偿后的。
    /// </summary>
    private static PolygonSet LayerUnion(InfillGeometry geo, InfillWindow window, int j)
    {
        if (window.SharedLslices(j) is { } shared)
        {
            return shared; // 原版 this->lslices，共用表
        }

        var sets = new List<PolygonSet>();
        foreach (LayerRegion r in window.RegionsAt(j))
        {
            sets.Add(r.XyCompensated);
        }

        return geo.Union(sets);
    }

    /// <summary>
    /// 区域切片中的顶面（原版 detect_surfaces_type 的 stTop）〔照 Lix PrintObject.cpp〕：
    /// 顶 = opening(切片 − (上层轮廓 ⊕ 10 nm), w_ext/10)，没有上层时整片；底同理用下层轮廓。顶底重叠（薄膜）处归底面，小裂缝见 <see cref="CracksToBottom"/>；
    /// 再按本成员参数做顶面扩展（<see cref="TopSurfaceExpansion"/>）。<paramref name="slice"/> 为成员的切片（墙组成员为区域切片 ∩ 成员面），原版逐打印区域求。
    /// </summary>
    internal static PolygonSet TopSlices(InfillGeometry geo, PolygonSet slice, in InfillParameters p, PolygonSet upper, PolygonSet lower, bool hasLower)
    {
        (PolygonSet top, PolygonSet bottom) = TopBottom(geo, slice, p, upper, lower, hasLower);
        return TopSurfaceExpansion.Apply(geo, slice, top, bottom, p);
    }

    /// <summary>
    /// 区域切片中的底面（原版 detect_surfaces_type 的 stBottom / stBottomBridge 部分，同 <see cref="TopSlices"/> 的底面口径，含薄膜裂缝细则）。
    /// 经典树的底部接触带用；哪些层算 stBottom 由调用方按原版判定。
    /// </summary>
    internal static PolygonSet BottomSlices(InfillGeometry geo, PolygonSet slice, in InfillParameters p, PolygonSet upper, PolygonSet lower, bool hasLower) =>
        TopBottom(geo, slice, p, upper, lower, hasLower).Bottom;

    /// <summary>
    /// 支撑底部接触用的逐打印区域顶面与托底：区域 <paramref name="region"/> 按打印区域切开（墙组成员按成员截面与成员参数 <paramref name="paramsOf"/>），
    /// 各自按同区域上 / 下层判（<see cref="TopAndSupported"/>）。<paramref name="topGate"/> 为真时才计顶面。
    /// 严格模式下核对各打印区域截面之并等于区域截面（<see cref="Pipeline.Warnings.SelfCheckWarnings.Strict"/>）。
    /// </summary>
    /// <summary>（测试用）改写 <see cref="SupportContactsByRegion"/> 参与分类的打印区域表，核对成员参与断言。</summary>
    internal static Func<IReadOnlyList<PrintingRegionSlice>, IReadOnlyList<PrintingRegionSlice>>? SupportSplitHook { get; set; }

    internal static (List<PolygonSet> Tops, List<PolygonSet> Supported) SupportContactsByRegion(
        InfillGeometry geo, LayerRegion region, InfillParameters regionParams, Func<RegionConfigRef, InfillParameters> paramsOf, Func<InfillParameters, bool> topGate,
        IReadOnlyDictionary<PrintingRegionId, PolygonSet>? upperSame, PolygonSet lower, IReadOnlyDictionary<PrintingRegionId, PolygonSet>? lowerSame)
    {
        ArgumentNullException.ThrowIfNull(geo);
        ArgumentNullException.ThrowIfNull(region);
        ArgumentNullException.ThrowIfNull(paramsOf);
        ArgumentNullException.ThrowIfNull(topGate);
        var tops = new List<PolygonSet>();
        var supported = new List<PolygonSet>();
        IReadOnlyList<PrintingRegionSlice> split = PrintingRegions.Split(geo, region);
        split = SupportSplitHook?.Invoke(split) ?? split;
        var seen = new List<PolygonSet>(split.Count);
        foreach (PrintingRegionSlice pr in split)
        {
            InfillParameters q = pr.Part < 0 ? regionParams : paramsOf(region.FillParts[pr.Part].Config);
            (PolygonSet top, PolygonSet supp) = TopAndSupported(geo, pr.Xy, q, upperSame is null ? null : PrintingRegions.Get(upperSame, pr.Id), lower,
                lowerSame is null ? null : PrintingRegions.Get(lowerSame, pr.Id));
            if (topGate(q))
            {
                tops.Add(top);
            }

            supported.Add(supp);
            seen.Add(pr.Xy);
        }

        if (Pipeline.Warnings.SelfCheckWarnings.Strict)
        {
            PolygonSet all = geo.Union(seen);
            if (geo.Diff(region.XyCompensated, all).Count + geo.Diff(all, region.XyCompensated).Count > 0)
            {
                throw new InvalidOperationException("internal error: a wall-group member did not take part in the support contact classification (D-FIL-003 3.6)");
            }
        }

        return (tops, supported);
    }

    /// <summary>
    /// 界面壳的顶面（含顶面扩张）与托底：顶 = opening(切片 − (同区域上层 ⊕ 10 nm), w_ext/10)（<paramref name="upperSame"/> 为 null 即没有上层，整片），
    /// 托底 = opening((切片 ∩ 下层轮廓) − (同区域下层 ⊕ 10 nm), w_ext/10)（<paramref name="lowerSame"/> 为 null 即空集）；悬空底照 <see cref="TopBottom"/>，
    /// 小裂缝对两类底面之并做，托底随之扣减。
    /// </summary>
    internal static (PolygonSet Top, PolygonSet Supported) TopAndSupported(InfillGeometry geo, PolygonSet slice, in InfillParameters p, PolygonSet? upperSame, PolygonSet lower, PolygonSet? lowerSame)
    {
        ArgumentNullException.ThrowIfNull(geo);
        long o = (long)Numerics.Rounding.HalfUp(p.OuterWallWidthNm, 10);
        PolygonSet top = upperSame is null ? slice : Opening(geo, geo.Diff(slice, geo.OffsetMiter(upperSame, SafetyNm)), o);
        bool hasLower = lowerSame is not null;
        PolygonSet voidBottom = hasLower ? Opening(geo, geo.Diff(slice, geo.OffsetMiter(lower, SafetyNm)), o) : slice;
        PolygonSet supported = hasLower ? Opening(geo, geo.Diff(geo.Inter(slice, lower), geo.OffsetMiter(lowerSame!, SafetyNm)), o) : PolygonSet.Empty;
        PolygonSet bottom = supported.Count == 0 ? voidBottom : geo.Union([voidBottom, supported]);
        if (top.Count > 0 && bottom.Count > 0 && geo.Inter(top, bottom) is { Count: > 0 } cracks)
        {
            if (hasLower)
            {
                bottom = CracksToBottom(geo, cracks, bottom, p.OuterWallWidthNm);
                supported = supported.Count == 0 ? supported : geo.Inter(supported, bottom);
            }

            top = geo.Diff(top, bottom);
        }

        return (TopSurfaceExpansion.Apply(geo, slice, top, bottom, p), supported);
    }

    private static (PolygonSet Top, PolygonSet Bottom) TopBottom(InfillGeometry geo, PolygonSet slice, in InfillParameters p, PolygonSet upper, PolygonSet lower, bool hasLower)
    {
        long o = (long)Numerics.Rounding.HalfUp(p.OuterWallWidthNm, 10);
        PolygonSet top = upper.Count == 0 ? slice : Opening(geo, geo.Diff(slice, geo.OffsetMiter(upper, SafetyNm)), o);
        PolygonSet bottom = hasLower ? Opening(geo, geo.Diff(slice, geo.OffsetMiter(lower, SafetyNm)), o) : slice;
        if (top.Count > 0 && bottom.Count > 0 && geo.Inter(top, bottom) is { Count: > 0 } cracks)
        {
            if (hasLower)
            {
                bottom = CracksToBottom(geo, cracks, bottom, p.OuterWallWidthNm);
            }

            top = geo.Diff(top, bottom);
        }

        return (top, bottom);
    }

    /// <summary>
    /// 薄膜的小裂缝〔照 Lix PrintObject.cpp，只在有下层时〕：顶底之交逐块看，⊖ 1.5·w_ext 后为空的小块，若不被某块"面积超过它两倍、
    /// 去掉它后 ⊖ 1.5·w_ext 仍不空"的底面包住，就从底面中减去（该块 ⊕ 1.5·w_ext），留作顶面；其余重叠仍归底面。
    /// </summary>
    internal static PolygonSet CracksToBottom(InfillGeometry geo, PolygonSet cracks, PolygonSet bottom, long outerWallWidthNm)
    {
        long t = (long)Numerics.Rounding.HalfUp(3 * outerWallWidthNm, 2);
        for (int c = 0; c < cracks.Count; c++)
        {
            PolygonSet crack = InfillGeometry.Island(cracks, c);
            if (geo.OffsetMiter(crack, -t).Count > 0)
            {
                continue;
            }

            Int128 crackArea2 = Exact.Area2(crack);
            bool inLargeBottom = false;
            for (int b = 0; b < bottom.Count && !inLargeBottom; b++)
            {
                PolygonSet se = InfillGeometry.Island(bottom, b);
                inLargeBottom = geo.Diff(crack, geo.OffsetMiter(se, SafetyNm)).Count == 0 && Exact.Area2(se) > 2 * crackArea2
                    && geo.OffsetMiter(geo.Diff(se, crack), -t).Count > 0;
            }

            if (!inLargeBottom)
            {
                bottom = geo.Diff(bottom, geo.OffsetMiter(crack, t));
            }
        }

        return bottom;
    }

    private static PolygonSet Opening(InfillGeometry geo, PolygonSet a, long d) => geo.OffsetMiter(geo.OffsetMiter(a, -d), d);

    /// <summary>
    /// 逐块出线并归到组内区域的岛（原版记入组内第一个区域，G 代码按首点所在 lslice 归岛〔照 Lix GCode.cpp〕）：
    /// 取组内（按组序）第一个有岛与该块相交的区域与岛；集合号、链号接在该区域已有路径之后。
    /// </summary>
    private static void Emit(InfillGeometry geo, InfillUnitInput input, Member[] group, int i, int j, PolygonSet areas, List<InfillPath>?[] extra)
    {
        IroningSettings s = group[i].S;
        ReadOnlySpan<LayerRegion> regions = input.Own.Regions;

        // 厚度 = 物体层高 × 流量% × 线距 / 喷嘴直径；线宽 = 喷嘴直径 + 厚度·(1 − π/4)，截面积恰为 喷嘴直径 × 厚度〔照 Lix Fill.cpp〕。
        double eh = s.ObjectLayerHeightNm * s.FlowPercent / 100.0 * s.SpacingNm / s.NozzleNm;
        long heightNm = (long)Math.Floor(eh + 0.5);
        long widthNm = (long)Math.Floor(s.NozzleNm + (eh * (1 - (Math.PI / 4))) + 0.5);
        if (s.SpacingNm <= 0 || heightNm <= 0)
        {
            return;
        }

        foreach (PolygonSet comp in InfillGenerator.ComponentsOf(areas))
        {
            (int region, int part, int island) = OwnerOf(geo, input, group, i, j, comp);
            if (region < 0)
            {
                continue;
            }

            InfillParameters p = input.Parameters[region];
            Point2 anchor = InfillUnit.Anchor(input.Objects, regions[region].Descriptor);
            // 同心熨烫：环从物体原点（实例锚点）起找最近点切开。
            List<InfillPath> paths = s.Concentric
                ? InfillGenerator.IroningConcentricPaths(NarrowSolid.IroningConcentric(geo, comp, s.SpacingNm, anchor), widthNm, heightNm, island)
                : InfillGenerator.GenerateIroning(geo, comp, s.SpacingNm, widthNm, heightNm, group[i].AngleDeg, group[i].Fixed, p.AngleLayer, anchor, p.ResolutionNm, island);
            if (paths.Count == 0)
            {
                continue;
            }

            // 墙组成员的熨烫带上成员的用途耗材（同 GenerateParts），P7 按它分到成员的顶面耗材块。
            RegionRoles? tag = part < 0 ? null : InfillUnit.MemberRoleTag(regions[region], part);
            RegionConfigRef? cfg = part < 0 || regions[region].FillParts[part].Config == regions[region].Descriptor.Config ? null : regions[region].FillParts[part].Config;
            List<InfillPath> into = extra[region] ??= [];
            foreach (InfillPath x in paths)
            {
                InfillPath y = tag is null ? x : x.WithRoles(tag);
                into.Add(cfg is null ? y : y.WithConfig(cfg));
            }
        }
    }

    private static (int Region, int Part, int Island) OwnerOf(InfillGeometry geo, InfillUnitInput input, Member[] group, int i, int j, PolygonSet comp)
    {
        ReadOnlySpan<LayerRegion> regions = input.Own.Regions;
        for (int m = i; m < j; m++)
        {
            int r = group[m].Region;
            int part = group[m].Part;
            PolygonSet slice = regions[r].Compensated;
            bool byRegion = part >= 0 && input.FillPartParameters[r][part].ClassifyByRegion;
            PolygonSet mine = part < 0 ? comp : geo.Inter(comp, PrintingRegions.MemberFace(geo, regions[r], part, byRegion, compensated: true));
            for (int q = 0; q < slice.Count && mine.Count > 0; q++)
            {
                if (geo.Inter(mine, InfillGeometry.Island(slice, q)).Count > 0)
                {
                    return (r, part, q);
                }
            }
        }

        return (-1, -1, -1);
    }
}
