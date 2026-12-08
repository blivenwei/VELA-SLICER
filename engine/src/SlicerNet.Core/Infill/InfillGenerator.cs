using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.SegmentVoronoi;
using SlicerNet.Core.Geo.Simplification;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.Infill;

/// <summary>本实例在层 k 的角色划分，单元内各区域共用。</summary>
/// <summary>跨区域内部桥的一块：越出部分、桥向（度）与整块候选（定岛用）。</summary>
internal sealed record ForeignBridge(PolygonSet Area, double AngleDeg, PolygonSet Owner);

internal sealed record RolePartition(PolygonSet Bottom, PolygonSet Top, PolygonSet Bridge, PolygonSet Solid, PolygonSet Sparse)
{
    /// <summary>外部桥接面与桥向；其余各项已扣除这些面。</summary>
    public IReadOnlyList<ExternalBridge.Surface> ExternalBridges { get; init; } = [];

    /// <summary>界面壳：<see cref="Bottom"/> 中托在别的打印区域上的底面（原版 stBottom），按底面出线、做底面扩张，不出外部桥。没有开界面壳时为空。</summary>
    public PolygonSet SupportedBottom { get; init; } = PolygonSet.Empty;

    /// <summary>内部桥面与方向（跨层判定写回）；<see cref="Bridge"/> 不再使用。其余各项已扣除这些面。</summary>
    public IReadOnlyList<ExternalBridge.Surface> InternalBridges { get; init; } = [];

    /// <summary>本区域候选跨入相邻区域填充面的内部桥部分（原版整块记在候选所在区域、由它的工具打印〔照 Lix PrintObject.cpp〕）：
    /// 不按本区域岛面裁，归 <see cref="ForeignBridge.Owner"/> 相交的第一个岛。</summary>
    public IReadOnlyList<ForeignBridge> ForeignInternalBridges { get; init; } = [];

    public int SmallSparseComponents { get; init; }

    /// <summary>多层合并的稀疏面：只在合并组的最上一层非空，与 <see cref="Sparse"/> 不相交，按 <see cref="CombinedHeightNm"/> 的厚度出稀疏线〔照 Lix PrintObject.cpp〕。</summary>
    public PolygonSet Combined { get; init; } = PolygonSet.Empty;

    /// <summary>合并面的挤出厚度（组内各层厚度之和，nm）。</summary>
    public long CombinedHeightNm { get; init; }

    /// <summary>合并组的层数：合并面的方向按 层号 / 层数 交替〔照 Lix FillBase.cpp _infill_direction〕。</summary>
    public int CombinedLayers { get; init; } = 1;

    /// <summary>按用途合并的厚面：只在合并组顶层非空，与同角色面不相交。</summary>
    public IReadOnlyList<CombinedPiece> Pieces { get; init; } = [];

    /// <summary>顶面已是扩张后闭运算的结果：原版的顶面就是 <c>closing_ex(expanded, closing_radius)</c>，不再按 fill_expolygons 裁〔照 Lix LayerRegion.cpp〕，
    /// 出线时直接用（只按岛、成员切）。未扩张时为 false，顶面仍是区域口径（含墙带），用时裁到填充区。</summary>
    public bool TopClosed { get; init; }

    /// <summary>底面已是底面扩张（底面完全支撑的例外）闭运算的结果，同 <see cref="TopClosed"/>。</summary>
    public bool BottomClosed { get; init; }

    /// <summary>角色面 <paramref name="x"/> 在本次出线中所用的部分：闭运算结果原样用，给出 <paramref name="island"/> 时只取本岛内的；其余裁到填充区 <paramref name="fill"/>。</summary>
    public PolygonSet InFill(InfillGeometry geo, PolygonSet x, PolygonSet fill, ExtrusionRole role, PolygonSet? island = null)
    {
        if (!IsClosed(role))
        {
            return geo.Inter(x, fill);
        }

        return island is null ? x : geo.Inter(x, island);
    }

    public bool IsClosed(ExtrusionRole role) => role switch
    {
        ExtrusionRole.TopSurface => TopClosed,
        ExtrusionRole.BottomSurface => BottomClosed,
        _ => false,
    };

    public PolygonSet Of(ExtrusionRole role) => role switch
    {
        ExtrusionRole.BottomSurface => Bottom,
        ExtrusionRole.TopSurface => Top,
        ExtrusionRole.InternalBridge => Bridge,
        ExtrusionRole.InternalSolidInfill => Solid,
        _ => Sparse,
    };
}

/// <summary>按用途合并的一块厚面〔照 Lix PrintObject.cpp〕：角色、面、挤出厚度（组内层厚之和）与层数。</summary>
internal sealed record CombinedPiece(ExtrusionRole Role, PolygonSet Area, long HeightNm, int Layers);

/// <summary>岛的墙内边界（适配层）。</summary>
/// <remarks><paramref name="Extra"/>：沉孔桥直接交填充的区域，与按墙内边界内缩所得的填充区求并，不内缩、不裁到岛；没有时为 null 或空集。</remarks>
internal readonly record struct IslandBoundary(int Island, PolygonSet InnerBoundary, long InnerWidthNm, PolygonSet? Extra = null)
{
    /// <summary>本岛有填充区可出（墙内边界非空，或有沉孔桥填充，或有顶面单墙拆分的顶面填充区）。</summary>
    public bool HasFill => InnerBoundary.Count > 0 || Extra is { Count: > 0 } || Top is { Count: > 0 } || Reclaimed is { Count: > 0 } || Fill is { Count: > 0 };

    /// <summary>顶面单墙拆分的顶面填充区 (P ⊕ s_ext/2) ∩ K，未外扩 o_top；没有时为 null 或空集。</summary>
    public PolygonSet? Top { get; init; }

    /// <summary>从外扩、求交后的顶面填充区扣去的悬垂额外外墙占区；没有时为 null 或空集。</summary>
    public PolygonSet? TopCut { get; init; }

    /// <summary>顶面填充替代内墙的回收带：直接并入填充区与无重叠填充区；没有时为 null 或空集。</summary>
    public PolygonSet? Reclaimed { get; init; }

    public int Loops { get; init; } = 2;

    /// <summary>变线宽墙已算出的填充区：给出时直接与岛求交，不按墙内边界内缩。</summary>
    public PolygonSet? Fill { get; init; }

    public PolygonSet? NoOverlap { get; init; }
}

internal static class InfillGenerator
{
    /// <summary>角色序：稀疏、内部实心、内部桥、底面、顶面。</summary>
    public static readonly ExtrusionRole[] RoleOrder =
    [
        ExtrusionRole.SparseInfill,
        ExtrusionRole.InternalSolidInfill,
        ExtrusionRole.InternalBridge,
        ExtrusionRole.BottomSurface,
        ExtrusionRole.TopSurface,
    ];

    private sealed class Unit
    {
        public int Island;
        public int RoleRank;
        public required List<Point2[]> Paths;
        public bool IsChain;
        public bool ChainReversible;
        public bool Closed;
        public ExtrusionRole Role;
        public long Width;
        public InfillPattern Pattern;
        public CrossSection Section;

        /// <summary>挤出厚度；0 为取层厚（多层合并的稀疏填充）。</summary>
        public long Height;

        /// <summary>所属填充集合；−1 为未分配。</summary>
        public int Collection = -1;

        /// <summary>本单元第一条路径在集合内的生成次序。</summary>
        public int CollectionIndex = -1;

        /// <summary>所属集合不排序（原版 no_sort）。</summary>
        public bool NoSort;

        public double? BridgeAngleDeg;
    }

    /// <summary>
    /// 把 <paramref name="units"/>[<paramref name="firstUnit"/>..] 记为一个新的填充集合（原版一次 fill_surface_extrusion 的产出，含面内间隙）：
    /// 集合内次序 = 生成次序；no_sort 照原版（monotonic、monotonicline、内部同心、同心、螺旋内收）。
    /// <paramref name="keepOrder"/> 为流量校准的顶面特殊顺序：集合不排序、成员不反向〔照 Lix FillBase.cpp is_flow_calib〕。
    /// </summary>
    /// <summary>给 <paramref name="units"/>[<paramref name="firstUnit"/>..]（一块桥接面的出线）记上该面的桥向（P7 跨区域归组用）。</summary>
    private static void SetBridgeAngle(List<Unit> units, int firstUnit, double angleDeg)
    {
        for (int u = firstUnit; u < units.Count; u++)
        {
            units[u].BridgeAngleDeg = angleDeg;
        }
    }

    private static void Tag(List<Unit> units, int firstUnit, ref int collection, bool keepOrder = false)
    {
        if (units.Count <= firstUnit)
        {
            return;
        }

        bool noSort = keepOrder;
        for (int u = firstUnit; u < units.Count; u++)
        {
            noSort |= units[u].Pattern is InfillPattern.Monotonic or InfillPattern.MonotonicLine or InfillPattern.ConcentricInternal or InfillPattern.Concentric or InfillPattern.SpiralInset;
        }

        int index = 0;
        for (int u = firstUnit; u < units.Count; u++)
        {
            units[u].Collection = collection;
            units[u].CollectionIndex = index;
            units[u].NoSort = noSort;
            index += units[u].Paths.Count;
        }

        collection++;
    }

    /// <summary>区域的连通块（每个外环连同其孔，原版逐 ExPolygon 填充）。</summary>
    private static IEnumerable<PolygonSet> Components(PolygonSet area)
    {
        if (area.Count <= 1)
        {
            yield return area;
            yield break;
        }

        for (int i = 0; i < area.Count; i++)
        {
            yield return PolygonSet.Create([area[i]]);
        }
    }

    public static long RoleWidth(in InfillParameters p, ExtrusionRole role) => role switch
    {
        ExtrusionRole.SparseInfill => p.SparseWidthNm,
        ExtrusionRole.TopSurface => p.TopWidthNm,
        ExtrusionRole.InternalBridge => p.BridgeWidthNm,
        ExtrusionRole.BottomSurface when p.BottomWidthNm > 0 => p.BottomWidthNm,
        _ => p.SolidWidthNm,
    };

    /// <summary>
    /// 本岛的填充区 A = ((F_N ⊖ (i₀ − o + m/2)) ⊕ m/2) ⊓ I_q（同层全部角色共用）；偏置照原版 offset2_ex 缺省用 miter、斜接限 3〔照 Lix PerimeterGenerator.cpp〕，
    /// 并上沉孔桥填充（原版 fill_surfaces 中 process_no_bridge 追加的面与墙内填充面同属一个集合）。
    /// </summary>
    public static PolygonSet ComputeFillArea(InfillGeometry geo, PolygonSet island, in IslandBoundary b, in InfillParameters p)
    {
        PolygonSet a = PolygonSet.Empty;
        if (b.Fill is { } arachne)
        {
            // 变线宽墙：P5 已按原版 process_arachne 求出 infill_exp。
            a = arachne.Count == 0 ? PolygonSet.Empty : geo.Inter(arachne, island);
        }
        else if (b.InnerBoundary.Count > 0)
        {
            (long inset, _, double halfOpening) = InfillSpacing.FillInset(p, b.Loops, b.InnerWidthNm);
            a = geo.Inter(InfillSpacing.FillArea(SimplifiedBoundary(geo, b.InnerBoundary, p.ResolutionNm), inset, halfOpening), island);
        }

        // 顶面单墙拆分的顶面填充区〔照 Lix：top_infill_exp ⊕ top_infill_peri_overlap 并入 infill_exp〕：外扩 o_top 后与岛求交（只更严：越出岛的部分不出）。
        if (b.Top is { Count: > 0 } top)
        {
            PolygonSet t = geo.Inter(p.TopFillOverlapNm > 0 ? geo.OffsetMiter(top, p.TopFillOverlapNm) : top, island);
            if (b.TopCut is { Count: > 0 } cut && t.Count > 0)
            {
                t = geo.Diff(t, cut);
            }

            a = a.Count == 0 ? t : geo.Union([a, t]);
        }

        // 顶面填充替代内墙的回收带：不内缩、不外扩，直接并入。
        if (b.Reclaimed is { Count: > 0 } back)
        {
            a = a.Count == 0 ? back : geo.Union([a, back]);
        }

        return b.Extra is { Count: > 0 } extra ? geo.Union([a, extra]) : a;
    }

    /// <summary>本岛的无重叠填充区（原版 fill_no_overlap）：m/2 &gt; o 时 (F_N ⊖ (i₀ − o + m/2)) ⊕ (m/2 − o)，否则 F_N ⊖ i₀（均含墙带保护）；再与岛求交。面内间隙用它扣除已覆盖部分。</summary>
    private static PolygonSet NoOverlapArea(InfillGeometry geo, PolygonSet island, in IslandBoundary b, in InfillParameters p)
    {
        PolygonSet f = PolygonSet.Empty;
        if (b.NoOverlap is { } arachne)
        {
            f = arachne;
        }
        else if (b.InnerBoundary.Count > 0)
        {
            (long inset, long o, double halfOpening) = InfillSpacing.FillInset(p, b.Loops, b.InnerWidthNm);
            f = InfillSpacing.NoOverlapArea(SimplifiedBoundary(geo, b.InnerBoundary, p.ResolutionNm), inset, o, halfOpening);
        }

        // 顶面单墙拆分的顶面填充区不外扩并入〔照 Lix：polyWithoutOverlap ∪ top_infill_exp〕。
        if (b.Top is { Count: > 0 } top)
        {
            f = f.Count == 0 ? top : geo.Union([f, top]);
        }

        // 回收带同样并入。
        if (b.Reclaimed is { Count: > 0 } back)
        {
            f = f.Count == 0 ? back : geo.Union([f, back]);
        }

        return geo.Inter(f, island);
    }

    /// <summary>F_N 按 <c>resolution</c> 简化：与墙的 R′ 同一做法——各环自原版 Clipper 输出的首点起逐环 Douglas–Peucker、不足 3 点的环丢弃、再按非零规则求并
    /// 〔照 Lix PerimeterGenerator.cpp simplify_p + union_ex〕。</summary>
    private static PolygonSet SimplifiedBoundary(InfillGeometry geo, PolygonSet fn, long resolutionNm) =>
        Walls.WallGenerator.SimplifiedRegion(fn, resolutionNm, geo.Options, geo.Cancellation);

    /// <summary>同上，供 P5（悬垂额外外墙）按同一口径求填充区。</summary>
    internal static PolygonSet SimplifiedBoundary(PolygonSet fn, long resolutionNm, RegionOptions ro, CancellationToken ct) =>
        Walls.WallGenerator.SimplifiedRegion(fn, resolutionNm, ro, ct);

    /// <summary>生成一个区域的路径、区域与窄条报告。<paramref name="extendedHalfNm"/> 为物体包围盒的扩展半边长 R（<see cref="TrapezoidGrid.ExtendedHalf"/>），
    /// 只用于 grid 多线的行原点；缺省 0。<paramref name="objectHalfNm"/> 为物体包围盒半宽 / 半高（<see cref="InfillUnit.ObjectHalf"/>），
    /// 只用于稀疏平面路径族的对齐包围盒（<see cref="PlanePathPattern"/>）；缺省 0。</summary>
    public static (List<InfillPath> Paths, List<FillArea> Areas, int NarrowCount, Int128 NarrowArea2) Generate(
        InfillGeometry geo,
        PolygonSet region,
        IReadOnlyList<IslandBoundary> islands,
        RolePartition roles,
        in InfillParameters p,
        Point2 anchor,
        long extendedHalfNm = 0,
        Point2 objectHalfNm = default,
        IReadOnlyList<PolygonSet?>? islandFills = null)
    {
        var units = new List<Unit>();
        var areas = new List<FillArea>();
        int collection = 0;
        int narrow = 0;
        Int128 narrowArea = 0;
        int[] sortedIslands = new int[islands.Count];
        for (int i = 0; i < sortedIslands.Length; i++)
        {
            sortedIslands[i] = i;
        }

        StableSort.Sort(sortedIslands, Comparer<int>.Create((a, b) => islands[a].Island.CompareTo(islands[b].Island)));
        foreach (int bi in sortedIslands)
        {
            IslandBoundary b = islands[bi];
            geo.Cancellation.ThrowIfCancellationRequested();
            if (!b.HasFill || b.Island < 0 || b.Island >= region.Count)
            {
                continue;
            }

            PolygonSet island = InfillGeometry.Island(region, b.Island);

            // 调用方已按同一岛、同一边界与参数求过的填充区（P6 第一段的区域填充区，ComputeFillArea 是输入的纯函数）直接沿用。
            PolygonSet a = islandFills is not null && bi < islandFills.Count && islandFills[bi] is { } known ? known : ComputeFillArea(geo, island, b, p);
            PolygonSet? noOverlap = null;

            // 外部桥接：每块桥接面按自己的桥向出线，序在内部桥与底面之间。
            if (roles.ExternalBridges.Count > 0)
            {
                foreach (ExternalBridge.Surface sfc in roles.ExternalBridges)
                {
                    PolygonSet roleArea = geo.Inter(sfc.Area, a);
                    if (roleArea.Count == 0)
                    {
                        continue;
                    }

                    areas.Add(new FillArea(b.Island, ExtrusionRole.Bridge, roleArea));
                    foreach (PolygonSet comp in Components(roleArea))
                    {
                        int first = units.Count;
                        if (!GenerateBridge(geo, comp, p, sfc.AngleDeg, BridgeAnchor(geo, comp, p, anchor), b.Island, BridgeRank, units))
                        {
                            narrow++;
                            narrowArea += Exact.Area2(comp);
                        }

                        SetBridgeAngle(units, first, sfc.AngleDeg);

                        Tag(units, first, ref collection);
                    }
                }
            }

            for (int rank = 0; rank < RoleOrder.Length; rank++)
            {
                ExtrusionRole role = RoleOrder[rank];
                if (role == ExtrusionRole.InternalBridge && roles.InternalBridges.Count > 0)
                {
                    // 内部桥：每块按自己的方向出线，线对齐到实例格栅、不调线距。
                    foreach (ExternalBridge.Surface sfc in roles.InternalBridges)
                    {
                        PolygonSet ibArea = geo.Inter(sfc.Area, a);
                        if (ibArea.Count == 0)
                        {
                            continue;
                        }

                        areas.Add(new FillArea(b.Island, role, ibArea));
                        foreach (PolygonSet comp in Components(ibArea))
                        {
                            int first = units.Count;
                            if (!GenerateInternalBridge(geo, comp, p, sfc.AngleDeg, BridgeAnchor(geo, comp, p, anchor), b.Island, 2 * rank, units))
                            {
                                narrow++;
                                narrowArea += Exact.Area2(comp);
                            }

                            SetBridgeAngle(units, first, sfc.AngleDeg);

                            Tag(units, first, ref collection);
                        }
                    }
                }

                // 按用途合并的厚面〔照 Lix Fill.cpp〕：同角色序、接在本层同角色面之后，按合并厚度求流量（实心类线距随之），方向按 层号 / 层数。
                for (int pass = -1; pass < roles.Pieces.Count; pass++)
                {
                    InfillParameters q = p;
                    long pieceHeight = 0;
                    PolygonSet x;
                    if (pass < 0)
                    {
                        x = roles.Of(role);
                    }
                    else if (roles.Pieces[pass] is { } piece && piece.Role == role)
                    {
                        x = piece.Area;
                        pieceHeight = piece.HeightNm;
                        q = PieceParameters(p, piece);
                    }
                    else
                    {
                        continue;
                    }

                    int passFirst = units.Count;
                    if (x.Count == 0)
                    {
                        continue;
                    }

                    PolygonSet roleArea = roles.InFill(geo, x, a, role, island);
                    if (roleArea.Count == 0)
                    {
                        continue;
                    }

                    areas.Add(new FillArea(b.Island, role, roleArea));

                    // 窄内部实心拆分〔照 Lix Fill.cpp〕先于逐块填充：常规区照原写法出线，窄区打内部同心（各自成集合）。
                    PolygonSet normal = roleArea;
                    PolygonSet narrowPart = PolygonSet.Empty;
                    long sSolid = Walls.WallSpacing.LixSpacingNm(q.SolidWidthNm, q.LayerHeightNm); // 原版 scaled<coord_t>(params.spacing)：float 线距向零截断
                    if (role == ExtrusionRole.InternalSolidInfill && q.DetectNarrowSolid)
                    {
                        q.RequireSolidAngle();
                        // 直线族按线扫描拆分；其余图案（同心、螺旋内收、平面路径族）按开运算"核心"拆分〔照 Lix Fill.cpp〕。
                        NarrowSolid.Result split = q.Solid is InfillPattern.Rectilinear or InfillPattern.AlignedRectilinear or InfillPattern.Monotonic or InfillPattern.MonotonicLine
                            ? NarrowSolid.Split(geo, roleArea, sSolid, LayerDegrees(q.SolidAngleDeg, q.Solid, q.AlternateLayer)) // 原版 split_solid_surface 自算角度、不看不交替
                            : NarrowSolid.SplitCore(geo, roleArea, sSolid);
                        normal = split.Normal;
                        narrowPart = split.Narrow;
                    }

                    // 逐连通块出线（原版逐 ExPolygon 调 fill_surface_extrusion），每块的路径连同其面内间隙为一个集合。
                    foreach (PolygonSet comp in normal.Count > 0 ? Components(normal) : [])
                    {
                        int firstUnit = units.Count;
                        if (role == ExtrusionRole.SparseInfill)
                        {
                            GenerateSparse(geo, comp, q, SparseAnchor(geo, comp, q, anchor), extendedHalfNm, objectHalfNm, b.Island, 2 * rank, units);
                        }
                        else if (!GenerateSolid(geo, comp, q, role, anchor, objectHalfNm, b.Island, 2 * rank, units))
                        {
                            narrow++;
                            narrowArea += Exact.Area2(comp);
                        }
                        else
                        {
                            CheckSolidFlow(units, firstUnit, role, q);
                        }

                        // 面内间隙〔照 Lix FillBase.cpp fill_surface_extrusion → _create_gap_fill〕：本面出了线才做，接在本面路径之后（角色序 2·rank + 1）。
                        if (units.Count > firstUnit && SurfaceGapApplies(role, q))
                        {
                            noOverlap ??= NoOverlapArea(geo, island, b, p);
                            SurfaceGapFill(geo, units, firstUnit, geo.Inter(comp, noOverlap), role, q, b.Island, (2 * rank) + 1);
                        }

                        Tag(units, firstUnit, ref collection, (role == ExtrusionRole.TopSurface && q.CalibTopSpecialOrder) || q.FillOrderOf(role, SurfacePatternOf(q, role)) != SurfaceFillOrder.Default); // 填充顺序非 default 同样不排序、不反向
                    }

                    foreach (PolygonSet comp in narrowPart.Count > 0 ? Components(narrowPart) : [])
                    {
                        // 窄区 Arachne 变宽同心：轮廓 = 窄块 ∩ 无重叠区（原版 no_overlap_expolygons 与窄块之交，安全偏置 10 nm）。
                        int firstUnit = units.Count;
                        noOverlap ??= NoOverlapArea(geo, island, b, p);
                        PolygonSet outline = geo.Inter(noOverlap, geo.OffsetMiter(comp, 10));
                        foreach (GapFillLine line in NarrowSolid.Concentric(geo, outline, sSolid, q.LayerHeightNm, q.ArachneLayerHeightNm, q.MinNozzleNm > 0 ? q.MinNozzleNm : q.SolidWidthNm, q.LoopClippingNm, anchor))
                        {
                            units.Add(new Unit
                            {
                                Island = b.Island,
                                RoleRank = 2 * rank,
                                Paths = [line.Points],
                                Closed = line.Closed,
                                Role = role,
                                Width = line.WidthNm,
                                Pattern = InfillPattern.ConcentricInternal,
                                Section = CrossSection.RoundedRectangle,
                            });
                        }

                        CheckSolidFlow(units, firstUnit, role, q);
                        Tag(units, firstUnit, ref collection);
                    }

                    for (int u = passFirst; u < units.Count; u++)
                    {
                        units[u].Height = pieceHeight > 0 ? pieceHeight : units[u].Height;
                    }
                }
            }

            // 多层合并的稀疏面：与本层稀疏分开出线（原版按挤出厚度另成一组填充，组内线距仍按对象层高），同角色序、排在本层稀疏之后。
            if (roles.Combined.Count > 0)
            {
                PolygonSet combined = geo.Inter(roles.Combined, a);
                if (combined.Count > 0)
                {
                    int rank = Array.IndexOf(RoleOrder, ExtrusionRole.SparseInfill);
                    areas.Add(new FillArea(b.Island, ExtrusionRole.SparseInfill, combined));
                    InfillParameters pc = p with { LayerIndex = p.LayerIndex / Math.Max(1, roles.CombinedLayers), ShiftLayerIndex = p.LayerIndex, ObjectLayerSpan = p.ObjectLayerSpan * Math.Max(1, roles.CombinedLayers) }; // 方向按组交替（原版 layer_id / thickness_layers）
                    foreach (PolygonSet comp in Components(combined))
                    {
                        int firstUnit = units.Count;
                        GenerateSparse(geo, comp, pc, SparseAnchor(geo, comp, pc, anchor), extendedHalfNm, objectHalfNm, b.Island, 2 * rank, units);
                        for (int u = firstUnit; u < units.Count; u++)
                        {
                            units[u].Height = roles.CombinedHeightNm;
                        }

                        Tag(units, firstUnit, ref collection);
                    }
                }
            }
        }

        // 跨区域内部桥：越出本区域的部分由本区域（候选所在区域）的工具打印，归候选相交的第一个岛，序同内部桥。
        int ibRank = Array.IndexOf(RoleOrder, ExtrusionRole.InternalBridge);
        foreach (ForeignBridge fb in roles.ForeignInternalBridges)
        {
            int owner = -1;
            foreach (int bi in sortedIslands)
            {
                IslandBoundary b = islands[bi];
                if (b.Island >= 0 && b.Island < region.Count && geo.Inter(fb.Owner, InfillGeometry.Island(region, b.Island)).Count > 0)
                {
                    owner = b.Island;
                    break;
                }
            }

            if (owner < 0 || fb.Area.Count == 0)
            {
                continue;
            }

            areas.Add(new FillArea(owner, ExtrusionRole.InternalBridge, fb.Area));
            foreach (PolygonSet comp in Components(fb.Area))
            {
                int first = units.Count;
                if (!GenerateInternalBridge(geo, comp, p, fb.AngleDeg, BridgeAnchor(geo, comp, p, anchor), owner, 2 * ibRank, units))
                {
                    narrow++;
                    narrowArea += Exact.Area2(comp);
                }

                SetBridgeAngle(units, first, fb.AngleDeg);

                Tag(units, first, ref collection);
            }
        }

        return (Assemble(units, p.InternalBridgeFlatRatio, p.ExternalBridgeFlatRatio, p.LayerHeightNm), areas, narrow, narrowArea);
    }

    /// <summary>
    /// 分离填充的稀疏原点〔照 Lix Fill.cpp infill_bounding_box〕：开了分离填充、物体可能多于一块（<see cref="InfillParameters.Separated"/> 非空；
    /// 该表也可能因 each_model 挂上，故另判 <see cref="InfillParameters.SeparatedInfills"/>）且稀疏图案可分块时取本块所在连通体的中心，否则为 P_I。旋转模板两键由 P2 判不支持，不另判。
    /// </summary>
    private static Point2 SparseAnchor(InfillGeometry geo, PolygonSet comp, in InfillParameters q, Point2 anchor) =>
        q.SeparatedInfills && q.Separated is { } s && SeparatedBodies.IsSeparable(q.Sparse) ? s.For(geo, comp, anchor) : anchor;

    /// <summary>
    /// 分离填充的桥原点（同上）：外部桥与内部桥都不是顶 / 底面角色，写法为 rectilinear（顶面图案不是 monotonic / monotonicline）时可分块。
    /// 内部实心不改原点：原版满密度且不保持线距时按块包围盒调线距、不对齐参考点，平面路径族实心取块紧包围盒，原点不起作用。
    /// </summary>
    private static Point2 BridgeAnchor(InfillGeometry geo, PolygonSet comp, in InfillParameters p, Point2 anchor) =>
        p.SeparatedInfills && p.Separated is { } s && InternalBridgePattern(p) == InfillPattern.Rectilinear ? s.For(geo, comp, anchor) : anchor;

    /// <summary>面内间隙的适用条件〔照 Lix FillBase.cpp _create_gap_fill〕：<c>gap_fill_target</c> = nowhere 不做；内部实心面只在 everywhere 时做；
    /// 桥接角色不出（原版 is_bridge 时整段不追加）；还要求本面密度 ≥ 100%（内部实心看象脚层密度 <see cref="InfillParameters.SolidDensity"/>，稀疏面看
    /// <c>sparse_infill_density</c>）。</summary>
    private static bool SurfaceGapApplies(ExtrusionRole role, in InfillParameters p)
    {
        if (p.GapFillTarget == GapFillTarget.Nowhere || role is ExtrusionRole.Bridge or ExtrusionRole.InternalBridge)
        {
            return false;
        }

        if (role == ExtrusionRole.InternalSolidInfill)
        {
            return p.GapFillTarget == GapFillTarget.Everywhere && p.SolidDensity >= 1f; // 象脚层密度 < 1 不做（原版 params.density >= 1）
        }

        // 非满密度的顶 / 底面不做（原版 _create_gap_fill 只在 density ≥ 1 时出线）。
        return role switch
        {
            ExtrusionRole.SparseInfill => p.DensityPercent >= 100,
            ExtrusionRole.TopSurface => p.TopDensityPercent >= 100,
            ExtrusionRole.BottomSurface => p.BottomDensityPercent >= 100,
            _ => true,
        };
    }

    /// <summary>原版面内间隙的简化容差 SCALED_RESOLUTION·0.1（nm）。</summary>
    private const double SurfaceGapSimplifyNm = 1_250;

    /// <summary>面内间隙填充〔照 Lix FillBase.cpp〕：未出线区 = 无重叠填充区 − 本面各路径按线距覆盖之并（<see cref="GapFill.CoveredBySpacing"/>，安全偏置 10 nm）；
    /// 以本角色名义线距 s 取 min = 0.2·s·(1 − 0.4)、max = 2·s，整形、按块首点串接排序（<see cref="ChainedByFirstPoint"/>）、逐块中轴线、按 <c>filter_out_gap_fill</c> 删短、分段定宽，
    /// 出 Gap infill 路径（闭合环不可反向，开折线可反向；不成链；圆角矩形截面；岛同本面）。</summary>
    private static void SurfaceGapFill(InfillGeometry geo, List<Unit> units, int firstUnit, PolygonSet bound, ExtrusionRole role, in InfillParameters p, int island, int rank)
    {
        if (bound.Count == 0)
        {
            return;
        }

        var covered = new List<(Point2[] Points, long SpacingNm)>();
        for (int i = firstUnit; i < units.Count; i++)
        {
            Unit u = units[i];
            long s = u.Section == CrossSection.Circle ? u.Width + InfillSpacing.BridgeSpacingExtraNm : InfillSpacing.LineSpacingNm(u.Width, p.LayerHeightNm);
            foreach (Point2[] path in u.Paths)
            {
                covered.Add((path, s));
            }
        }

        PolygonSet gaps = geo.Diff(bound, GapFill.CoveredBySpacing(covered, GapFill.SafetyOffsetNm, geo.Options));
        if (gaps.Count == 0)
        {
            return;
        }

        double spacing = InfillSpacing.LineSpacingNm(RoleWidth(p, role), p.LayerHeightNm);
        double min = 0.2 * spacing * (1 - GapFill.InsetOverlapTolerance);
        double max = 2.0 * spacing;
        PolygonSet area = GapFill.Collapse(gaps, min, max, geo.Options);
        if (area.Count == 0)
        {
            return;
        }

        area = ChainedByFirstPoint(area);

        List<ThickPolyline> medial = GapFill.FilterShort(GapFill.Medial(area, min, max, SurfaceGapSimplifyNm, geo.Options, geo.Cancellation), p.GapFilterNm);
        foreach (GapFillLine l in GapFill.VariableWidth(medial, p.LayerHeightNm))
        {
            units.Add(new Unit
            {
                Island = island,
                RoleRank = rank,
                Paths = [l.Points],
                Closed = l.Closed,
                Role = ExtrusionRole.GapInfill,
                Width = l.WidthNm,
                Pattern = InfillPattern.Rectilinear,
                Section = CrossSection.RoundedRectangle,
            });
        }
    }

    /// <summary>间隙块按外轮廓首点串接重排（原版"sort the gap_ex to avoid mess travel"：<c>chain_points(contour.first_point())</c>，无起点），中轴线与出线按此次序。</summary>
    private static PolygonSet ChainedByFirstPoint(PolygonSet area)
    {
        if (area.Count < 2)
        {
            return area;
        }

        var first = new Point2[area.Count];
        for (int i = 0; i < first.Length; i++)
        {
            first[i] = area[i].Outer[0];
        }

        var sorted = new List<Polygon>(area.Count);
        foreach (int i in Paths.ShortestPath.ChainPoints(first))
        {
            sorted.Add(area[i]);
        }

        return PolygonSet.Create(sorted);
    }

    /// <summary>厚面的出线参数：方向层号除以层数（原版 layer_id / thickness_layers）；实心类层厚取合并厚度（稀疏线距仍按对象层高）。</summary>
    private static InfillParameters PieceParameters(in InfillParameters p, CombinedPiece piece) =>
        piece.Role == ExtrusionRole.SparseInfill
            ? p with { LayerIndex = p.LayerIndex / Math.Max(1, piece.Layers), ShiftLayerIndex = p.LayerIndex, ObjectLayerSpan = p.ObjectLayerSpan * Math.Max(1, piece.Layers) }
            : p with { LayerHeightNm = piece.HeightNm, FineLayerHeightNm = p.ArachneLayerHeightNm, LayerIndex = p.LayerIndex / Math.Max(1, piece.Layers), ShiftLayerIndex = p.LayerIndex, ObjectLayerSpan = p.ObjectLayerSpan * Math.Max(1, piece.Layers) };

    private static void GenerateSparse(InfillGeometry geo, PolygonSet area, in InfillParameters p, Point2 anchor, long extendedHalfNm, Point2 objectHalfNm, int island, int rank, List<Unit> units)
    {
        if (!(p.DensityPercent > 0))
        {
            return;
        }

        p.RequireSparseAngle(); // 本层稀疏模板在原版出坏件或崩溃时，用到才拒切

        bool grid = p.Sparse == InfillPattern.Grid;
        long sf = p.SparseFlowSpacingNm > 0 ? p.SparseFlowSpacingNm : InfillSpacing.LineSpacingNm(p.SparseWidthNm, p.LayerHeightNm);
        if (p.SparseOpening)
        {
            area = geo.OffsetMiter(geo.OffsetMiter(area, -(sf / 2)), sf / 2); // 稀疏由别的头打印时的开运算
            if (area.Count == 0)
            {
                return;
            }
        }

        if (PlanePathPattern.Is(p.Sparse))
        {
            // 平面路径族照原版 FillPlanePath：按物体包围盒对齐、紧包围盒裁点、多线复制、裁剪后按 chain_or_connect 连接。
            var options = new PlanePathOptions(true, objectHalfNm, p.Multiline, Math.Min(p.SparseAnchorNm, p.AnchorMaxNm), p.AnchorMaxNm)
            {
                SmoothFactor = p.SmoothFactor,
                SmoothTolerance = CornerSmoother.ScaledResolution(p.ResolutionNm),
            };
            List<Point2[]> planePath = PlanePathPattern.Generate(geo, area, p.Sparse, p.SparseAngleDeg, sf, p.DensityPercent, p.ResolutionNm, anchor, options);
            AssertInsideSparse(geo, area, planePath, "internal error: a plane path infill path leaves the sparse area of its island (S-FIL-001 4.0 item 3)");
            AddSparse(units, planePath, island, rank, p.SparseWidthNm, p.Sparse);
            return;
        }

        long spacing = InfillSpacing.LixSparseSpacingNm(SparseSpacingMm(p), p.DensityPercent, grid ? 2 : 1, 1);
        if (p.Sparse is InfillPattern.Rectilinear or InfillPattern.AlignedRectilinear && p.Multiline > 1)
        {
            GenerateRectilinearMultiline(geo, area, p, anchor, sf, island, rank, units);
            return;
        }

        if (grid && p.Multiline > 1)
        {
            // grid 多线照原版改走梯形不交叉格〔照 Lix FillRectilinear.cpp〕，逐连通块（原版逐 ExPolygon）。
            var trapezoid = new List<Point2[]>();
            for (int part = 0; part < area.Count; part++)
            {
                trapezoid.AddRange(TrapezoidGrid.Component(geo, PolygonSet.Create([area[part]]), p, anchor, sf, extendedHalfNm));
            }

            AssertInsideSparse(geo, area, trapezoid, "internal error: a multi-line grid infill path leaves the sparse area of its island (S-FIL-001 4.0 item 3; D-GML-001)");
            AddSparse(units, trapezoid, island, rank, p.SparseWidthNm, InfillPattern.Grid);
            return;
        }

        if (p.Sparse == InfillPattern.Line)
        {
            // line 照原版 FillLine：斜摆竖线、chain_polylines、近邻相连；稀疏区 Q 断言同其他图案。
            List<Point2[]> lp = LinePattern.Generate(geo, area, p, anchor, sf);
            AssertInsideSparse(geo, area, lp, "internal error: a line infill path leaves the sparse area of its island (S-FIL-001 4.0 item 3)");
            AddSparse(units, lp, island, rank, p.SparseWidthNm, InfillPattern.Line);
            return;
        }

        if (p.Sparse == InfillPattern.Concentric)
        {
            // 稀疏同心〔照 Lix FillConcentric.cpp；Fill.cpp use_arachne〕：非满密度走经典偏置环（带 fill_multiline），满密度走 Arachne 一支；
            // 集合不排序（原版 FillConcentric no_sort），线宽按 variable_width 由线距定。
            List<GapFillLine> conc = NarrowSolid.SparseConcentric(
                geo, area, sf, p.DensityPercent, p.Multiline, p.LayerHeightNm, p.ArachneLayerHeightNm, p.MinNozzleNm > 0 ? p.MinNozzleNm : p.SparseWidthNm, p.SparseLoopClippingNm, anchor,
                p.SmoothFactor, CornerSmoother.ScaledResolution(p.ResolutionNm));
            var concPaths = new List<Point2[]>(conc.Count);
            foreach (GapFillLine line in conc)
            {
                concPaths.Add(line.Points);
            }

            AssertInsideSparse(geo, area, concPaths, "internal error: a concentric infill path leaves the sparse area of its island (S-FIL-001 4.0 item 3)");
            foreach (GapFillLine line in conc)
            {
                units.Add(new Unit
                {
                    Island = island,
                    RoleRank = rank,
                    Paths = [line.Points],
                    Closed = line.Closed,
                    Role = ExtrusionRole.SparseInfill,
                    Width = line.WidthNm,
                    Pattern = InfillPattern.Concentric,
                    Section = CrossSection.RoundedRectangle,
                });
            }

            return;
        }

        if (p.Sparse is InfillPattern.CrossZag or InfillPattern.LockedZag || (p.Sparse == InfillPattern.ZigZag && p.Zag.SymmetricYAxis))
        {
            // crosszag / lockedzag 与 symmetric_infill_y_axis 的 zigzag：原版 fill_surface_by_lines 的层间一致一支，逐块。
            GenerateZag(geo, area, p, anchor, sf, extendedHalfNm, island, rank, units);
            return;
        }

        if (p.Sparse is InfillPattern.Rectilinear or InfillPattern.AlignedRectilinear or InfillPattern.ZigZag)
        {
            // rectilinear 照原版 traverse_graph：两圈 O / C，link_max_length 为 0 即不限长（照原版实际行为），不加锚固短段。
            // alignedrectilinear 层间不转 90°；zigzag 线位不变（原版扩展包围盒对格栅后线仍在同一格栅上），游走按线下标 − ⌊−R/S⌋ 的奇偶交替方向、不回连前一条线
            // 〔照 Lix FillRectilinear.cpp；R 见 TrapezoidGrid.ExtendedHalf〕。
            (List<Point2[]> outer, List<Point2[]> inner) = TwoRings(geo, area, (long)Numerics.Rounding.HalfUp(sf, 2));
            if (inner.Count == 0)
            {
                return;
            }

            FillDirection rdir = FillDirection.Of(LayerDegrees(p.SparseAngleDeg, p.Sparse, p.SparseAngleLayer)); // 模板非空不交替
            long? consistentBase = p.Sparse == InfillPattern.ZigZag ? (long)Exact.FloorDiv(-extendedHalfNm, spacing) : null;
            List<Point2[]> rpaths = TraverseConnect.Connect(
                outer, inner, rdir, SparseLevels(inner, rdir, anchor, spacing), 0, DontConnect(p), geo.Cancellation, consistentBase);
            AddSparse(units, rpaths, island, rank, p.SparseWidthNm, p.Sparse);
            return;
        }

        PolygonSet c = geo.OffsetMiter(area, -(long)Numerics.Rounding.HalfUp(sf, 2)); // 内圈照原版 ExPolygonWithOffset 用 miter
        List<Point2[]> rings = SimplifiedRings(c, p.ResolutionNm, geo.Cancellation);
        if (rings.Count == 0 && p.Sparse is InfillPattern.Grid or InfillPattern.Triangles or InfillPattern.Stars or InfillPattern.Cubic or InfillPattern.QuarterCubic)
        {
            rings = SimplifiedRings(area, p.ResolutionNm, geo.Cancellation); // C 为空时用 A 本身（原版 contracted 为空用原区）
        }

        if (rings.Count == 0)
        {
            return;
        }

        if (p.Sparse == InfillPattern.CrossHatch)
        {
            // crosshatch：原版逐个 ExPolygon 调用（Fill::fill_surface），每个连通块各自求包围盒、裁剪与连接。
            var crosshatch = new List<Point2[]>();
            for (int q = 0; q < c.Count; q++)
            {
                List<Point2[]> part = SimplifiedRings(PolygonSet.Create([c[q]]), p.ResolutionNm, geo.Cancellation);
                crosshatch.AddRange(CrossHatchPattern.Generate(
                    part, sf, p.DensityPercent / 100.0, p.LayerTopNm, p.SparseAngleDeg, anchor, p.SparseAnchorNm, p.AnchorMaxNm, p.Multiline, geo.Cancellation,
                    p.SmoothFactor, CornerSmoother.ScaledResolution(p.ResolutionNm)));
            }

            AssertInsideSparse(geo, area, crosshatch, "internal error: a crosshatch infill path leaves the sparse area of its island (S-FIL-001 4.0 item 3)");
            AddSparse(units, crosshatch, island, rank, p.SparseWidthNm, InfillPattern.CrossHatch);
            return;
        }

        if (p.Sparse is InfillPattern.Honeycomb or InfillPattern.Honeycomb3D)
        {
            // honeycomb / 3dhoneycomb：原版逐个 ExPolygon 调用（Fill::fill_surface），每个连通块各自求包围盒、裁剪与连接；
            // 取格用原版单精度线距 scale_(spacing)，连接用 s_f。
            double sMm = p.SparseFlowSpacingMm > 0 ? p.SparseFlowSpacingMm : InfillParameters.LixSpacingMm(p.SparseWidthNm, p.LayerHeightNm);
            float density = (float)(0.01 * p.DensityPercent); // 原版 params.density = float(0.01 · density)
            double smoothTolerance = CornerSmoother.ScaledResolution(p.ResolutionNm);
            var honeycomb = new List<Point2[]>();
            for (int q = 0; q < c.Count; q++)
            {
                List<Point2[]> part = SimplifiedRings(PolygonSet.Create([c[q]]), p.ResolutionNm, geo.Cancellation);
                honeycomb.AddRange(p.Sparse == InfillPattern.Honeycomb
                    ? HoneycombPattern.Generate(part, sMm, sf, density, p.SparseAngleDeg, p.AngleLayer, anchor, p.SparseAnchorNm, p.AnchorMaxNm, p.Multiline, geo.Cancellation, p.SmoothFactor, smoothTolerance)
                    : Honeycomb3DPattern.Generate(part, sMm, sf, density, p.LayerTopNm / 1e6, p.SparseAngleDeg, anchor, p.SparseAnchorNm, p.AnchorMaxNm, p.Multiline, geo.Cancellation, p.SmoothFactor, smoothTolerance));
            }

            AssertInsideSparse(geo, area, honeycomb, "internal error: a honeycomb infill path leaves the sparse area of its island (S-FIL-001 4.0 item 3)");
            AddSparse(units, honeycomb, island, rank, p.SparseWidthNm, p.Sparse);
            return;
        }

        if (p.Sparse is InfillPattern.TpmsD or InfillPattern.TpmsFK)
        {
            // tpmsd / tpmsfk：原版逐个 ExPolygon 调用（Fill::fill_surface），每个连通块各自求包围盒、裁剪与连接；线距、密度、角度同 3dhoneycomb 口径（原版 this->spacing、float
            // density、float angle）。
            double sMm = p.SparseFlowSpacingMm > 0 ? p.SparseFlowSpacingMm : InfillParameters.LixSpacingMm(p.SparseWidthNm, p.LayerHeightNm);
            float density = (float)(0.01 * p.DensityPercent); // 原版 params.density = float(0.01 · density)
            bool fk = p.Sparse == InfillPattern.TpmsFK;
            var tpms = new List<Point2[]>();
            for (int q = 0; q < c.Count; q++)
            {
                List<Point2[]> part = SimplifiedRings(PolygonSet.Create([c[q]]), p.ResolutionNm, geo.Cancellation);
                tpms.AddRange(TpmsPattern.Generate(fk, part, sMm, sf, density, p.LayerTopNm / 1e6, p.SparseAngleDeg, anchor, p.SparseAnchorNm, p.AnchorMaxNm, p.Multiline, geo.Cancellation));
            }

            AssertInsideSparse(geo, area, tpms, "internal error: a TPMS infill path leaves the sparse area of its island (S-FIL-001 4.0 item 3)");
            AddSparse(units, tpms, island, rank, p.SparseWidthNm, p.Sparse);
            return;
        }

        if (p.Sparse == InfillPattern.Lightning)
        {
            // 闪电：本实例在本层的树转折线，逐连通块（原版逐 ExPolygon）裁剪、多线复制、连接。
            (Lightning.LightningLayer? Layer, Point2 Origin)? trees = (p.Lightning ?? throw new InvalidOperationException("internal error: lightning infill without a tree source (D-LTN-001 3.3)"))
                .Layer(p.LayerTopNm);
            if (trees is not { Layer: { } treeLayer } t)
            {
                return; // 本实例前段失败、未建树（作业在 (C) 段按原错误失败），或本层不在树的层序中
            }

            var lightning = new List<Point2[]>();
            for (int q = 0; q < c.Count; q++)
            {
                PolygonSet part = PolygonSet.Create([c[q]]);
                lightning.AddRange(Lightning.LightningFill.Generate(
                    geo, treeLayer, t.Origin, part, InfillGeometry.Rings(part), sf, p.Multiline, p.SparseAnchorNm, p.AnchorMaxNm, geo.Cancellation, // 原版连接沿偏置后的面走、不再简化
                    p.SmoothFactor, CornerSmoother.ScaledResolution(p.ResolutionNm),
                    p.SparseFlowSpacingMm > 0 ? p.SparseFlowSpacingMm : InfillParameters.LixSpacingMm(p.SparseWidthNm, p.LayerHeightNm), (float)(0.01 * p.DensityPercent)));
            }

            AssertInsideSparse(geo, area, lightning, "internal error: a lightning infill path leaves the sparse area of its island (S-FIL-001 4.0 item 3)");
            AddSparse(units, lightning, island, rank, p.SparseWidthNm, p.Sparse);
            return;
        }

        if (p.Sparse is InfillPattern.AdaptiveCubic or InfillPattern.SupportCubic)
        {
            // 自适应立方 / 支撑立方：本实例八叉树在本层顶的三族线，逐连通块（原版逐 ExPolygon）裁剪、接钩、连接。
            List<Point2[]>? octreeLines = (p.Adaptive ?? throw new InvalidOperationException("internal error: adaptive cubic infill without an octree source (D-ADC-001 3.3)"))
                .Lines(p.Sparse == InfillPattern.SupportCubic, p.LayerTopNm);
            if (octreeLines is null)
            {
                return; // 本实例前段失败、未建树：作业在 (C) 段按原错误失败
            }

            var parts = new List<List<Point2[]>>(c.Count);
            for (int q = 0; q < c.Count; q++)
            {
                parts.Add(SimplifiedRings(PolygonSet.Create([c[q]]), p.ResolutionNm, geo.Cancellation));
            }

            List<Point2[]> adaptive = AdaptiveFill.Generate(parts, octreeLines, sf, p.SparseAnchorNm, p.AnchorMaxNm, geo.Cancellation);
            AssertInsideSparse(geo, area, adaptive, "internal error: an adaptive cubic infill path leaves the sparse area of its island (S-FIL-001 4.0 item 3)");
            AddSparse(units, adaptive, island, rank, p.SparseWidthNm, p.Sparse);
            return;
        }

        if (p.Sparse == InfillPattern.Gyroid)
        {
            // Gyroid：照原版生成波线、裁剪、去短段，沿边界按原版 connect_infill 连接。
            // fill_multiline、gyroid_optimized：多线数与等值线做法随参数传入。
            List<Point2[]> gyroid = GyroidPattern.Generate(
                rings, sf, p.DensityPercent / 100.0, p.LayerTopNm, p.SparseAngleDeg, anchor, p.SparseAnchorNm, p.AnchorMaxNm,
                p.Multiline, p.GyroidOptimized, p.LayerHeightNm, geo.Cancellation);

            // 断言：每条链的每条边都须在本岛稀疏区 Q ⊕ 1 µm 内，按多段线与多边形的差集判（不按顶点）；Q 取本函数入参（P5 墙内边界求出），不复用生成器内部对象。失败为内部错误 70。
            AssertInsideSparse(geo, area, gyroid, "internal error: a gyroid infill path leaves the sparse area of its island (S-FIL-001 4.0 item 3)");

            foreach (Point2[] path in gyroid)
            {
                units.Add(new Unit
                {
                    Island = island,
                    RoleRank = rank,
                    Paths = [path],
                    Role = ExtrusionRole.SparseInfill,
                    Width = p.SparseWidthNm,
                    Pattern = InfillPattern.Gyroid,
                    Section = CrossSection.RoundedRectangle,
                });
            }

            return;
        }

        // 多族线（grid 两族；triangles / tri-hexagon / cubic 三族；quartercubic 四族）照原版 fill_surface_by_multilines〔照 Lix FillRectilinear.cpp〕，
        // 原版逐个 ExPolygon 调用填充：每个连通块各自求 C、取线范围、裁剪与连接。
        (double Base, long ShiftNm)[] sweeps = Sweeps(p, sf);
        if (sweeps.Length != 2)
        {
            spacing = InfillSpacing.LixSparseSpacingNm(SparseSpacingMm(p), p.DensityPercent, sweeps.Length, 1);
        }

        if (p.Sparse is InfillPattern.LateralLattice or InfillPattern.LateralHoneycomb)
        {
            // lateral-lattice / lateral-honeycomb：竖线族走 fill_surface_by_multilines，线距与平移照原版类型逐句求（见 LateralSweeps）；
            // 多线时偏移复制后照原版 remove_overlapped 去掉中点过近的线；原版按 f->layer_id（物理层号）奇数层把全部折线反向〔照 Lix FillRectilinear.cpp〕。
            (double Base, long ShiftNm)[] lateral = LateralSweeps(p, out long lateralSpacing, out long lateralLineWidth);
            bool lateralReverse = p.ShiftLayer % 2 == 1;
            for (int q = 0; q < area.Count; q++)
            {
                PolygonSet part = PolygonSet.Create([area[q]]);
                if (p.Multiline > 1)
                {
                    MultiFamilyMultilineComponent(geo, part, p, anchor, sf, lateral, island, rank, units, lateralSpacing, lateralLineWidth, lateralReverse);
                }
                else
                {
                    MultiFamilyComponent(geo, part, p, anchor, sf, lateralSpacing, lateral, lateralReverse, island, rank, units);
                }
            }

            return;
        }

        if (p.Sparse == InfillPattern.QuarterCubic && p.Multiline > 1)
        {
            // quartercubic 多线：原版没有梯形变体，仍走 fill_surface_by_multilines，线族取出后偏移复制再裁剪、连接。
            for (int q = 0; q < area.Count; q++)
            {
                MultiFamilyMultilineComponent(geo, PolygonSet.Create([area[q]]), p, anchor, sf, sweeps, island, rank, units);
            }

            return;
        }

        // grid 单线奇数层全部折线反向按 f->layer_id（物理层号；多层合并时方向仍按组交替，反向不按组）。
        bool gridReverse = grid && p.ShiftLayer % 2 == 1;
        // 只有一块时（逐块出线的常态），块的 C 与上面求出的 rings 相同（库直调后端下 PolygonSet.Create 原样共用多边形，偏置是输入的纯函数），直接交给它。
        List<Point2[]>? oneRings = area.Count == 1 && GeoBackendSelection.IsLibrary ? rings : null;
        for (int q = 0; q < area.Count; q++)
        {
            MultiFamilyComponent(geo, PolygonSet.Create([area[q]]), p, anchor, sf, spacing, sweeps, gridReverse, island, rank, units, oneRings);
        }
    }

    /// <summary>多族稀疏的一个连通块：族角 θ + base，线位按锚点对齐后减去平移量 shift（原版 refpt.x −= shift mod S）；只取法向坐标落在本块 A（未内缩）投影范围
    /// 两端各内收 s_f + 100 nm 之内的线（make_fill_lines）；裁剪到 C = A ⊖ s_f/2（miter；为空时用 A）且不设长度门槛；按原版 connect_infill
    /// 沿边界连接（BoundaryConnect）；<paramref name="reverse"/> 时（grid、lateral-lattice、lateral-honeycomb 的奇数层）把全部折线反向。线段次序取裁剪输出的确定次序（族、线、沿线）。</summary>
    private static void MultiFamilyComponent(
        InfillGeometry geo, PolygonSet comp, in InfillParameters p, Point2 anchor, long sf, long spacing, (double Base, long ShiftNm)[] sweeps, bool reverse, int island, int rank, List<Unit> units,
        List<Point2[]>? knownRings = null)
    {
        (double, double)? lixGrid = p.Sparse == InfillPattern.Grid
            ? (p.SparseFlowSpacingMm > 0 ? p.SparseFlowSpacingMm : InfillParameters.LixSpacingMm(p.SparseWidthNm, p.LayerHeightNm), p.DensityPercent)
            : null;
        List<Point2[]> paths = MultiFamilyPaths(geo, comp, p.ResolutionNm, p.SparseAngleDeg, anchor, sf, spacing, sweeps, p.SparseAnchorNm, p.AnchorMaxNm, lixGrid, knownRings);
        if (reverse)
        {
            foreach (Point2[] path in paths)
            {
                Array.Reverse(path);
            }
        }

        AddSparse(units, paths, island, rank, p.SparseWidthNm, p.Sparse);
    }

    /// <summary>支撑的网格写法（支撑界面 grid）〔照 Lix FillRectilinear.cpp FillGrid（fill_multiline = 1）；SupportCommon.cpp FillParams 缺省锚长 1000 mm〕：
    /// 一个连通块按 {0°, 90°} 两族、同方向线距 ⌊s ÷ (d/2)⌋（d 为单精度密度，按族数均分），不简化、沿边界连接；支撑的填充器不设层号（size_t(−1) 为奇数），全部折线反向。</summary>
    internal static List<Point2[]> SupportGrid(InfillGeometry geo, PolygonSet area, double degrees, long spacingNm, double density, Point2 anchor)
    {
        float d = (float)density;
        if (spacingNm <= 0 || !(d > 0.0001f) || area.Count == 0)
        {
            return [];
        }

        float half = (float)(d / 2.0);
        long spacing = (long)(spacingNm / (double)half);
        const long AnchorNm = 1_000_000_000;
        var result = new List<Point2[]>();
        for (int q = 0; q < area.Count; q++)
        {
            List<Point2[]> paths = MultiFamilyPaths(geo, PolygonSet.Create([area[q]]), 0, degrees, anchor, spacingNm, spacing, [(0, 0), (90, 0)], AnchorNm, AnchorNm);
            foreach (Point2[] path in paths)
            {
                Array.Reverse(path);
            }

            result.AddRange(paths);
        }

        return result;
    }

    /// <summary>支撑的蜂窝写法（基体 honeycomb）〔照 Lix SupportCommon.cpp、FillHoneycomb.cpp〕：填充区按 −s/2 内缩（斜接）后逐个连通块按 <see cref="HoneycombPattern.Generate"/> 出线，
    /// 单精度密度、线距 s（mm）；支撑出线的填充器不设层号（size_t(−1)），不按层转角（<paramref name="layerIndex"/> 取 0）；有机树尖端采样的填充器设层号，按层号转角；
    /// FillParams 缺省锚长 1000 mm，沿边界连接；区域不简化。</summary>
    internal static List<Point2[]> SupportHoneycomb(InfillGeometry geo, PolygonSet area, double degrees, long spacingNm, double density, Point2 anchor, int layerIndex = 0)
    {
        float d = (float)density;
        if (spacingNm <= 0 || !(d > 0) || area.Count == 0)
        {
            return [];
        }

        const long AnchorNm = 1_000_000_000;
        PolygonSet c = geo.OffsetMiter(area, -(long)Numerics.Rounding.HalfUp(spacingNm, 2));
        var result = new List<Point2[]>();
        for (int q = 0; q < c.Count; q++)
        {
            List<Point2[]> part = SimplifiedRings(PolygonSet.Create([c[q]]), 0, geo.Cancellation);
            result.AddRange(HoneycombPattern.Generate(part, spacingNm / 1_000_000.0, spacingNm, d, degrees, layerIndex, anchor, AnchorNm, AnchorNm, 1, geo.Cancellation));
        }

        return result;
    }

    /// <summary>多族线一个连通块的折线（见 <see cref="MultiFamilyComponent"/>），未按层号反向。<paramref name="lixGrid"/>（稀疏 grid 的线距 mm、密度 %）非空时单线 grid 照原版逐句出线。</summary>
    private static List<Point2[]> MultiFamilyPaths(
        InfillGeometry geo, PolygonSet comp, long resolutionNm, double angleDeg, Point2 anchor, long sf, long spacing, (double Base, long ShiftNm)[] sweeps, long anchorNm, long anchorMaxNm,
        (double SpacingMm, double DensityPercent)? lixGrid = null, List<Point2[]>? knownRings = null)
    {
        List<Point2[]> rings = knownRings ?? SimplifiedRings(geo.OffsetMiter(comp, -(long)Numerics.Rounding.HalfUp(sf, 2)), resolutionNm, geo.Cancellation);
        if (rings.Count == 0)
        {
            rings = SimplifiedRings(comp, resolutionNm, geo.Cancellation); // C 为空时用 A 本身
        }

        if (rings.Count == 0)
        {
            return [];
        }

        // grid 单线照原版 fill_surface_by_multilines 逐句出线（旋转系竖线、Clipper1 裁剪的次序与走向、原版的取整），connect_infill 的输入与边界环与原版相同（LixMultilines）。
        if (lixGrid is { } lg && comp.Count == 1)
        {
            double[] families = new double[sweeps.Length];
            for (int f = 0; f < sweeps.Length; f++)
            {
                families[f] = sweeps[f].Base;
            }

            if (LixMultilines.Lines(comp[0], lg.SpacingMm, lg.DensityPercent, angleDeg, families, anchor, geo.Cancellation) is { } lix)
            {
                if (lix.Lines.Count == 0)
                {
                    return [];
                }

                return anchorMaxNm < 50_000
                    ? (lix.Lines.Count > 1 ? Paths.ShortestPath.ChainPolylines(lix.Lines) : lix.Lines)
                    : BoundaryConnect.Connect(lix.Lines, lix.Boundary, sf, anchorNm, anchorMaxNm);
            }
        }

        List<Point2[]> source = InfillGeometry.Rings(comp);
        var segments = new List<ClippedSegment>();
        for (int f = 0; f < sweeps.Length; f++)
        {
            FillDirection dir = FillDirection.Of(angleDeg + sweeps[f].Base);
            (Int128 aMin, Int128 aMax) = LambdaRange(source, dir);
            Int128 margin = checked((sf + 100) * dir.Scale);
            var levels = new List<LineLevel>();
            foreach (LineLevel lv in SparseLevels(rings, dir, anchor, spacing, sweeps[f].ShiftNm))
            {
                if (lv.Value.CompareTo(aMin + margin) >= 0 && lv.Value.CompareTo(aMax - margin) <= 0)
                {
                    levels.Add(lv);
                }
            }

            segments.AddRange(LineClipper.Clip(rings, dir, f, levels, 0, geo.Cancellation));
        }

        var lines = new List<Point2[]>(segments.Count);
        foreach (ClippedSegment seg in segments)
        {
            if (seg.A != seg.B)
            {
                lines.Add([seg.A, seg.B]);
            }
        }

        // 原版 params.dont_connect()（锚长上限 < 0.05 mm）时只按 chain_polylines 串接、不沿边界连接〔照 Lix FillRectilinear.cpp〕。
        return anchorMaxNm < 50_000
            ? (lines.Count > 1 ? Paths.ShortestPath.ChainPolylines(lines) : lines)
            : BoundaryConnect.Connect(lines, rings, sf, anchorNm, anchorMaxNm);
    }

    /// <summary>多族稀疏的扫描参数（族角，平移 nm）〔照 Lix FillRectilinear.cpp〕：grid {0°, 90°}；triangles {0°, 60°, 120°}；
    /// tri-hexagon 同 triangles，第三族平移 1.5·s_f·m/d；cubic 三族各平移 +dx、−dx、+dx，dx = √0.5·z（z 为层顶）。</summary>
    private static (double Base, long ShiftNm)[] Sweeps(in InfillParameters p, long sf) => p.Sparse switch
    {
        InfillPattern.Triangles => [(0, 0), (60, 0), (120, 0)],
        InfillPattern.Stars => [(0, 0), (60, 0), (120, (long)Math.Floor((1.5 * sf * p.Multiline / (p.DensityPercent / 100.0)) + 0.5))],
        InfillPattern.Cubic => CubicSweeps(p.LayerTopNm),
        InfillPattern.QuarterCubic => QuarterCubicSweeps(p),
        _ => [(0, 0), (90, 0)],
    };

    /// <summary>quartercubic 的四族〔照 Lix FillRectilinear.cpp FillQuarterCubic::fill_surface〕：{0°, +dx₁}、{0°, −dx₁}、{90°, +dx₂}、{90°, −dx₂}。
    /// 照原版类型逐句：w = (coord_t)scale_(s)·n，P = (coord_t)(scale_(s)·n ÷ ρ)·4（ρ 为 float 密度，未按族数均分）；
    /// shift = (coord_t)(float(1/√2)·(scale_(z) + z_shift·P·2)) mod P，z_shift 前两族 0、后两族 0.5；再取 min(shift, P − shift)、min(·, P/2 − w/2)、max(·, w/2)（整除）；
    /// dx = float(unscale_(shift))，族平移 = (coord_t)scale_(±dx)（向零截断）。</summary>
    private static (double Base, long ShiftNm)[] QuarterCubicSweeps(in InfillParameters p)
    {
        const double ScalingFactor = 0.000001;
        double sMm = p.SparseFlowSpacingMm > 0 ? p.SparseFlowSpacingMm : InfillParameters.LixSpacingMm(p.SparseWidthNm, p.LayerHeightNm);
        float density = (float)(0.01 * p.DensityPercent); // 原版 params.density = float(0.01 · density)
        long lineWidth = (long)(sMm / ScalingFactor) * p.Multiline;
        long period = (long)(sMm / ScalingFactor * p.Multiline / density) * 4;
        double zScaled = (p.LayerTopNm / 1e6) / ScalingFactor; // 原版 scale_(z)，z 为层顶（mm）
        long s1 = (long)(QuarterCubicShift(zScaled, 0.0, period, lineWidth) / ScalingFactor);
        long s2 = (long)(QuarterCubicShift(zScaled, 0.5, period, lineWidth) / ScalingFactor);
        return [(0, s1), (0, -s1), (90, s2), (90, -s2)];
    }

    private static double QuarterCubicShift(double zScaled, double patternZShift, long period, long lineWidth)
    {
        const float OneDivRootTwo = 0.707106781186547524400844362104849039f; // boost::math::float_constants::one_div_root_two
        long shift = (long)(OneDivRootTwo * (zScaled + (patternZShift * period * 2))) % period;
        shift = Math.Min(shift, period - shift); // 两向同用，按对称取小
        shift = Math.Min(shift, (period / 2) - (lineWidth / 2)); // 线不要靠太近
        shift = Math.Max(shift, lineWidth / 2);
        float dx = (float)(shift * 0.000001);
        return dx;
    }

    private static (double Base, long ShiftNm)[] CubicSweeps(long zNm)
    {
        long dx = (long)Math.Floor((Math.Sqrt(0.5) * zNm) + 0.5);
        return [(0, dx), (60, -dx), (120, dx)];
    }

    /// <summary>多族稀疏的多线一支（目前只有 quartercubic）〔照 Lix FillRectilinear.cpp〕：逐族在 A ⊕ (n·s_f/2)（miter）内取线，
    /// 线距 S = N·n·s_f/ρ，只取法向坐标落在 A 投影范围两侧各内收 s_f + 100 nm 之内的线，平移照原版 refpt.x −= shift mod S；全部族的线按 <see cref="MultilineFill"/>
    /// 偏移复制后裁剪到 C = A ⊖ (s_f/2)（miter；为空时用 A），再按原版 connect_infill 沿 C 连接（弧长 &lt; n·s_f 的连接跳过）。</summary>
    private static void MultiFamilyMultilineComponent(
        InfillGeometry geo, PolygonSet comp, in InfillParameters p, Point2 anchor, long sf, (double Base, long ShiftNm)[] sweeps, int island, int rank, List<Unit> units,
        long spacingNm = 0, long overlapLineWidthNm = 0, bool reverse = false)
    {
        int n = p.Multiline;
        long spacing = spacingNm > 0 ? spacingNm : InfillSpacing.LixSparseSpacingNm(SparseSpacingMm(p), p.DensityPercent, sweeps.Length, n);
        List<Point2[]> rings = SimplifiedRings(geo.OffsetMiter(comp, -(long)Numerics.Rounding.HalfUp(sf, 2)), p.ResolutionNm, geo.Cancellation);
        if (rings.Count == 0)
        {
            rings = InfillGeometry.Rings(comp);
        }

        if (rings.Count == 0)
        {
            return;
        }

        List<Point2[]> source = InfillGeometry.Rings(geo.OffsetMiter(comp, (long)Numerics.Rounding.HalfUp((Int128)n * sf, 2)));
        if (source.Count == 0)
        {
            return;
        }

        List<Point2[]> bounds = InfillGeometry.Rings(comp);
        var centre = new List<Point2[]>();
        for (int f = 0; f < sweeps.Length; f++)
        {
            FillDirection dir = FillDirection.Of(p.SparseAngleDeg + sweeps[f].Base);
            (Int128 aMin, Int128 aMax) = LambdaRange(bounds, dir); // 原版 x_margin 按源区域（未偏置）的包围范围
            Int128 margin = checked((sf + 100) * dir.Scale);
            var levels = new List<LineLevel>();
            foreach (LineLevel lv in SparseLevels(source, dir, anchor, spacing, sweeps[f].ShiftNm))
            {
                if (lv.Value.CompareTo(aMin + margin) >= 0 && lv.Value.CompareTo(aMax - margin) <= 0)
                {
                    levels.Add(lv);
                }
            }

            foreach (ClippedSegment seg in LineClipper.Clip(source, dir, f, levels, 0, geo.Cancellation))
            {
                if (seg.A != seg.B)
                {
                    centre.Add([seg.A, seg.B]);
                }
            }
        }

        List<Point2[]> all = MultilineFill.Apply(centre, n, sf, geo.Cancellation);
        if (all.Count == 0)
        {
            return;
        }

        PolylineSet clipped = RegionOps.ClipPolylines(PolylineInput.FromLines(all), RingInput.FromRings(rings), FillRule.NonZero, ClipKeep.Inside, new RegionOptions { CancellationToken = geo.Cancellation });
        var lines = new List<Point2[]>(clipped.Count);
        for (int i = 0; i < clipped.Count; i++)
        {
            Point2[] l = clipped[i].ToArray();
            if (l.Length >= 2)
            {
                lines.Add(l);
            }
        }

        if (lines.Count == 0)
        {
            return;
        }

        if (overlapLineWidthNm > 0)
        {
            lines = RemoveOverlapped(lines, overlapLineWidthNm); // lateral-lattice / lateral-honeycomb 多线
            if (lines.Count == 0)
            {
                return;
            }
        }

        List<Point2[]> paths = DontConnect(p)
            ? (lines.Count > 1 ? Paths.ShortestPath.ChainPolylines(lines) : lines) // 原版 dont_connect 只串接
            : BoundaryConnect.Connect(lines, rings, sf, p.SparseAnchorNm, p.AnchorMaxNm, n);
        if (reverse)
        {
            foreach (Point2[] path in paths)
            {
                Array.Reverse(path);
            }
        }

        AddSparse(units, paths, island, rank, p.SparseWidthNm, p.Sparse);
    }

    /// <summary>去掉过近的线〔照 Lix FillRectilinear.cpp remove_overlapped〕：容差 = (coord_t)(0.75·w)（w = coord_t(scale_(spacing))，未乘多线数）；按输入次序逐条取首末点中点
    /// （整数各分量 (a + b) / 2 向零截断），与已保留的任一条中点距离 &lt; 容差即丢弃。</summary>
    private static List<Point2[]> RemoveOverlapped(List<Point2[]> polylines, long lineWidthNm)
    {
        long tolerance = (long)(0.75 * lineWidthNm);
        var cleaned = new List<Point2[]>(polylines.Count);
        var mids = new List<(long X, long Y)>(polylines.Count);
        foreach (Point2[] line in polylines)
        {
            (long x1, long y1) = ((line[0].X + line[^1].X) / 2, (line[0].Y + line[^1].Y) / 2);
            bool overlapped = false;
            foreach ((long x2, long y2) in mids)
            {
                if (Math.Abs(y1 - y2) > tolerance && Math.Abs(x1 - x2) > tolerance)
                {
                    continue;
                }

                double dx = x1 - x2;
                double dy = y1 - y2;
                if (Math.Sqrt((dx * dx) + (dy * dy)) < tolerance)
                {
                    overlapped = true;
                    break;
                }
            }

            if (!overlapped)
            {
                cleaned.Add(line);
                mids.Add((x1, y1));
            }
        }

        return cleaned;
    }

    /// <summary>lateral-lattice / lateral-honeycomb 的竖线族、同族线距与 remove_overlapped 线宽，照原版类型逐句：
    /// <list type="bullet">
    /// <item>w = (coord_t)scale_(s)（s 为原版 double 线距 mm）；线距 S = (coord_t)(scale_(s)·n ÷ ρ_f)，ρ_f 为 float 密度按族数均分后的值。</item>
    /// <item>lateral-lattice：两族竖线（族角 90°），平移 dx_i = float(tan(π·a_i/180)·z)（a_i 为 float 存的角，z 为层顶 mm，double 运算），ρ_f = float(ρ) ÷ 2。</item>
    /// <item>lateral-honeycomb：h = 0.5f·(2/3f + 2/3f)·float(s)·n ÷ ρ，V = 3h ÷ tanf(degree·α)，t = 3·float(z) ÷ V（float），k = (int)t；
    /// (k + 1) mod 3 ≠ 0 为单线：一族竖线平移 o，ρ_f = float(ρ·0.75)；否则两族平移 o ∓ (1 − (t − k))·h，ρ_f = float(ρ·1.5) ÷ 2；o = ((k + 1) / 3) 为奇数时 h，否则 0。</item>
    /// </list>
    /// 族平移 = (coord_t)scale_(float 平移)（向零截断）。</summary>
    private static (double Base, long ShiftNm)[] LateralSweeps(in InfillParameters p, out long spacingNm, out long lineWidthNm)
    {
        const double ScalingFactor = 0.000001;
        double sMm = p.SparseFlowSpacingMm > 0 ? p.SparseFlowSpacingMm : InfillParameters.LixSpacingMm(p.SparseWidthNm, p.LayerHeightNm);
        int n = p.Multiline;
        float density = (float)(0.01 * p.DensityPercent); // 原版 params.density = float(0.01 · density)
        double zMm = p.LayerTopNm / 1e6;
        lineWidthNm = (long)(sMm / ScalingFactor);
        static long Shift(float mm) => (long)(mm / ScalingFactor);
        long Spacing(float familyDensity) => (long)(sMm / ScalingFactor * n / familyDensity);

        if (p.Sparse == InfillPattern.LateralLattice)
        {
            double dx1 = Math.Tan(Math.PI * (double)p.Lateral.Angle1Deg / 180.0) * zMm; // tan(deg2rad(angle_1)) · z
            double dx2 = Math.Tan(Math.PI * (double)p.Lateral.Angle2Deg / 180.0) * zMm;
            spacingNm = Spacing((float)(density / 2.0)); // params.density /= double(sweep_params.size())
            return [(90, Shift((float)dx1)), (90, Shift((float)dx2))];
        }

        const float Degree = 0.0174532925199432957692369076848861271f; // boost::math::float_constants::degree
        double thirds = (1 * (2 / 3.0)) + (2 * (1 / 3.0));
        float halfPeriod = 0.5f * ((1 * (2 / 3f)) + (2 * (1 / 3f))) * (float)sMm * n / density;
        float verticalPeriod = 3 * halfPeriod / MathF.Tan(Degree * p.Lateral.OverhangAngleDeg);
        float thirdsFloat = 3 * (float)zMm / verticalPeriod;
        int thirdsInt = (int)thirdsFloat;
        bool singleLine = (thirdsInt + 1) % 3 != 0;
        bool oddLayer = (thirdsInt + 1) / 3 % 2 != 0;
        float horizontalOffset = oddLayer ? halfPeriod : 0;
        if (singleLine)
        {
            spacingNm = Spacing((float)(density * (1 / thirds)));
            return [(90, Shift(horizontalOffset))];
        }

        float doubled = (float)(density * (2 / thirds));
        spacingNm = Spacing((float)(doubled / 2.0));
        float horizontalPosition = (1 - (thirdsFloat - thirdsInt)) * halfPeriod;
        return [(90, Shift(-horizontalPosition + horizontalOffset)), (90, Shift(horizontalPosition + horizontalOffset))];
    }

    /// <summary>稀疏 rectilinear 且 <c>fill_multiline</c> = n &gt; 1，照原版多线族生成〔照 Lix FillRectilinear.cpp
    /// fill_surface_by_multilines、make_fill_lines〕（n = 1 仍走 traverse_graph，见上）：
    /// 单方向（与单线 rectilinear 同向，逐层 90°），线距 n·s_f/d；线在 A ⊕ (n·s_f/2)（miter）内取出，只取法向坐标在 A 的投影范围两侧各内收 s_f + 100 nm 之内的线；
    /// 按 <see cref="MultilineFill"/> 偏移复制后裁剪到 C = A ⊖ (s_f/2)（C 为空时用 A），再按原版 connect_infill 沿 C 连接（弧长 &lt; n·s_f 的连接跳过）。不做短段删除（原版此路径不删）。</summary>
    private static void GenerateRectilinearMultiline(InfillGeometry geo, PolygonSet area, in InfillParameters p, Point2 anchor, long sf, int island, int rank, List<Unit> units)
    {
        // 原版逐 ExPolygon 处理（取线范围的收窄按每个连通块各自的包围范围）。
        for (int c = 0; c < area.Count; c++)
        {
            RectilinearMultilineComponent(geo, PolygonSet.Create([area[c]]), p, anchor, sf, island, rank, units);
        }
    }

    /// <summary>稀疏的原版 float 线距（mm）：按物体层高与常规稀疏线宽（<see cref="InfillParameters.SparseFlowSpacingMm"/>），未读时按本层。</summary>
    private static double SparseSpacingMm(in InfillParameters p) =>
        p.SparseFlowSpacingMm > 0 ? p.SparseFlowSpacingMm : InfillParameters.LixSpacingMm(p.SparseWidthNm, p.LayerHeightNm);

    private static void RectilinearMultilineComponent(InfillGeometry geo, PolygonSet area, in InfillParameters p, Point2 anchor, long sf, int island, int rank, List<Unit> units)
    {
        int n = p.Multiline;
        long spacing = InfillSpacing.LixSparseSpacingNm(SparseSpacingMm(p), p.DensityPercent, 1, n);
        List<Point2[]> rings = SimplifiedRings(geo.OffsetMiter(area, -(long)Numerics.Rounding.HalfUp(sf, 2)), p.ResolutionNm, geo.Cancellation); // 原版 offset_ex 为 miter
        if (rings.Count == 0)
        {
            rings = InfillGeometry.Rings(area); // 原版 contracted 为空用原区（不简化，免得越出原区）
        }

        if (rings.Count == 0)
        {
            return;
        }

        List<Point2[]> source = InfillGeometry.Rings(geo.OffsetMiter(area, (long)Numerics.Rounding.HalfUp((Int128)n * sf, 2)));
        if (source.Count == 0)
        {
            return;
        }

        FillDirection dir = FillDirection.Of(LayerDegrees(p.SparseAngleDeg, p.Sparse, p.SparseAngleLayer)); // 模板非空不交替

        // 原版 x_margin = 线宽 + SCALED_EPSILON，按源区域（未偏置）的包围范围（旋转系中）收窄取线范围。
        (Int128 aMin, Int128 aMax) = LambdaRange(InfillGeometry.Rings(area), dir);
        Int128 margin = checked((sf + 100) * dir.Scale);
        var levels = new List<LineLevel>();
        foreach (LineLevel lv in SparseLevels(source, dir, anchor, spacing))
        {
            if (lv.Value.CompareTo(aMin + margin) >= 0 && lv.Value.CompareTo(aMax - margin) <= 0)
            {
                levels.Add(lv);
            }
        }

        var centre = new List<Point2[]>();
        foreach (ClippedSegment seg in LineClipper.Clip(source, dir, 0, levels, p.SparseWidthNm, geo.Cancellation))
        {
            if (seg.A != seg.B)
            {
                centre.Add([seg.A, seg.B]);
            }
        }

        List<Point2[]> all = MultilineFill.Apply(centre, n, sf, geo.Cancellation);
        if (all.Count == 0)
        {
            return;
        }

        PolylineSet clipped = RegionOps.ClipPolylines(PolylineInput.FromLines(all), RingInput.FromRings(rings), FillRule.NonZero, ClipKeep.Inside, new RegionOptions { CancellationToken = geo.Cancellation });
        var lines = new List<Point2[]>(clipped.Count);
        for (int i = 0; i < clipped.Count; i++)
        {
            Point2[] l = clipped[i].ToArray();
            if (l.Length >= 2)
            {
                lines.Add(l);
            }
        }

        if (lines.Count == 0)
        {
            return;
        }

        AddSparse(units, BoundaryConnect.Connect(lines, rings, sf, p.SparseAnchorNm, p.AnchorMaxNm, n), island, rank, p.SparseWidthNm, p.Sparse);
    }

    /// <summary>每条路径的每条边都须在本岛稀疏区 Q ⊕ 1 µm 内，按多段线与多边形的差集判；失败为内部错误 70。</summary>
    private static void AssertInsideSparse(InfillGeometry geo, PolygonSet area, List<Point2[]> paths, string message)
    {
        if (paths.Count == 0)
        {
            return;
        }

        PolygonSet q1 = geo.Offset(area, 1_000);
        PolylineSet outside = RegionOps.ClipPolylines(PolylineInput.FromLines(paths), RingInput.FromSet(q1), FillRule.NonZero, ClipKeep.Outside, new RegionOptions());
        for (int i = 0; i < outside.Count; i++)
        {
            ReadOnlySpan<Point2> seg = outside[i];
            for (int k = 1; k < seg.Length; k++)
            {
                if (seg[k] != seg[k - 1])
                {
                    throw new InvalidOperationException(message);
                }
            }
        }
    }

    private static void AddSparse(List<Unit> units, List<Point2[]> paths, int island, int rank, long width, InfillPattern pattern)
    {
        foreach (Point2[] path in paths)
        {
            units.Add(new Unit
            {
                Island = island,
                RoleRank = rank,
                Paths = [path],
                Role = ExtrusionRole.SparseInfill,
                Width = width,
                Pattern = pattern,
                Section = CrossSection.RoundedRectangle,
            });
        }
    }

    /// <summary>之字族〔照 Lix Fill.cpp、FillRectilinear.cpp〕：symmetric_infill_y_axis 时先把区域按物体包围盒中心的竖直线（P_I 的 x）镜像、生成后把路径镜像回来（原版
    /// expoly.symmetric_y 与 polyline.symmetric_y）。
    /// crosszag：逐块 zigzag，线位按 horiz_move 平移（<see cref="ZagX0"/>）。lockedzag：骨架 Z = A ⊖ skin_infill_depth，皮层 = A − Z，
    /// 骨架区 = (Z ⊕ infill_lock_depth) ∩ A（斜接 3，原版 offset_ex 缺省），骨架打转 90°、horiz_move = 0 的 zigzag（骨架密度、骨架线宽），
    /// 皮层打 crosszag（皮层密度、皮层线宽）；线距都按稀疏流量线距 s_f ÷ 密度（原版 this->spacing 为稀疏线距），先骨架后皮层。</summary>
    private static void GenerateZag(InfillGeometry geo, PolygonSet area, in InfillParameters p, Point2 anchor, long sf, long extendedHalfNm, int island, int rank, List<Unit> units)
    {
        ZagSettings z = p.Zag;
        PolygonSet work = z.SymmetricYAxis ? MirrorX(geo, area, anchor.X) : area;
        double baseDeg = LayerDegrees(p.SparseAngleDeg, p.Sparse, p.SparseAngleLayer); // 模板非空不交替
        float horiz = ZagHorizMove(z.ShiftStepMm, p.ShiftLayer);
        var skeleton = new List<Point2[]>();
        var skin = new List<Point2[]>();
        if (p.Sparse == InfillPattern.LockedZag)
        {
            PolygonSet zig = geo.OffsetMiter(work, -z.SkinDepthNm);
            PolygonSet cross = geo.Diff(work, zig);
            PolygonSet skel = geo.Inter(geo.OffsetMiter(zig, z.LockDepthNm), work);
            for (int q = 0; q < skel.Count; q++)
            {
                // 骨架：locked_zag 时转角再加 90°，horiz_move = 0
                skeleton.AddRange(ZagComponent(geo, PolygonSet.Create([skel[q]]), p, baseDeg + 90.0, anchor, sf, z.SkeletonDensityPercent, 0f, true, extendedHalfNm));
            }

            for (int q = 0; q < cross.Count; q++)
            {
                skin.AddRange(ZagComponent(geo, PolygonSet.Create([cross[q]]), p, baseDeg, anchor, sf, z.SkinDensityPercent, horiz, true, extendedHalfNm));
            }
        }
        else
        {
            bool crossZag = p.Sparse == InfillPattern.CrossZag;
            for (int q = 0; q < work.Count; q++)
            {
                skin.AddRange(ZagComponent(geo, PolygonSet.Create([work[q]]), p, baseDeg, anchor, sf, p.DensityPercent, crossZag ? horiz : 0f, crossZag, extendedHalfNm));
            }
        }

        if (z.SymmetricYAxis)
        {
            MirrorPathsX(skeleton, anchor.X);
            MirrorPathsX(skin, anchor.X);
        }

        AssertInsideSparse(geo, area, skeleton, "internal error: a lockedzag skeleton infill path leaves the sparse area of its island (S-FIL-001 4.0 item 3)");
        AssertInsideSparse(geo, area, skin, "internal error: a zig-zag family infill path leaves the sparse area of its island (S-FIL-001 4.0 item 3)");
        bool locked = p.Sparse == InfillPattern.LockedZag;
        AddSparse(units, skeleton, island, rank, z.SkeletonWidthNm, p.Sparse);
        AddSparse(units, skin, island, rank, locked ? z.SkinWidthNm : p.SparseWidthNm, p.Sparse);
    }

    /// <summary>一块的层间一致直线（原版 fill_surface_by_lines，has_consistent_pattern 为真）〔照 Lix FillRectilinear.cpp〕：两圈同 rectilinear；
    /// 线距 S = s_f ÷ d；对齐包围盒为物体扩展包围盒（半边长 R），非满密度时 x₀ = ⌊−R/S⌋·S（对齐到 P_I 的格栅），满密度（float d &gt; 0.9999）时
    /// S 按本块转后包围盒宽调整（_adjust_solid_spacing）、x₀ = −R + ⌊(S + ε)/2⌋（不对齐格栅）；<paramref name="shift"/> 时 x₀ 再按 horiz_move 平移（<see cref="ZagX0"/>）。
    /// 线位 x₀ + i·S，游走方向按 i 的奇偶交替（基准 x₀）。d ≤ 0.0001 不出线（原版断言密度为正）。</summary>
    private static List<Point2[]> ZagComponent(
        InfillGeometry geo, PolygonSet part, in InfillParameters p, double degrees, Point2 anchor, long sf, double densityPercent, float horizMove, bool shift, long extendedHalfNm)
    {
        float density = (float)(0.01 * densityPercent);
        if (!(density > 0.0001f))
        {
            return [];
        }

        FillDirection dir = FillDirection.Of(degrees);
        (List<Point2[]> outer, List<Point2[]> inner) = TwoRings(geo, part, (long)Numerics.Rounding.HalfUp(sf, 2));
        if (inner.Count == 0)
        {
            return [];
        }

        long spacing = (long)(SparseSpacingMm(p) / 0.000001 / density); // coord_t(scale_(spacing) / density)
        long x0;
        long count; // 原版 n_vlines = ⌈(包围盒右端 − 左端) ÷ S⌉，线只取 x₀ + i·S，0 ≤ i < n_vlines
        if (density > 0.9999f)
        {
            // 满密度：按源多边形转后包围盒宽调整线距，x₀ 取扩展包围盒左端加半线距
            (Int128 min, Int128 max) = LambdaRange(InfillGeometry.Rings(part), dir);
            long width = (long)Exact.FloorDiv((max - min) + (dir.Scale / 2), dir.Scale);
            spacing = LinePattern.AdjustSolidSpacing(width, spacing);
            count = ((2 * extendedHalfNm) + spacing - 1) / spacing;
            x0 = -extendedHalfNm + ((spacing + 100) / 2); // SCALED_EPSILON = 100
        }
        else
        {
            x0 = checked((long)Exact.FloorDiv(-extendedHalfNm, spacing) * spacing); // align_to_grid（参考点 P_I）
            count = (extendedHalfNm - x0 + spacing - 1) / spacing;
        }

        if (shift)
        {
            // 平移后 g 为奇数时原版多取一条线；平移量大时扩展包围盒两端的线因此可能落在 [x₀, x₀ + n·S) 之外而不出（照原版）
            int gap = (int)(horizMove / (float)spacing);
            count += gap % 2 == 0 ? 0 : 1;
            x0 = ZagX0(x0, horizMove, spacing);
        }

        List<LineLevel> levels = SparseLevels(inner, dir, anchor, spacing, -x0);
        levels.RemoveAll(l => l.Index < 0 || l.Index >= count);
        return TraverseConnect.Connect(outer, inner, dir, levels, 0, DontConnect(p), geo.Cancellation, 0);
    }

    /// <summary>原版 horiz_move（float）：偶数层 −scale_(step)·⌊k/2⌋，奇数层 +scale_(step)·⌊k/2⌋（scale_ = ÷ 10⁻⁶，双精度乘后存 float）。</summary>
    internal static float ZagHorizMove(double stepMm, int layerIndex)
    {
        float h = 0f;
        double d = stepMm / 0.000001 * (double)(layerIndex / 2);
        h = layerIndex % 2 == 0 ? (float)(h - d) : (float)(h + d);
        return h;
    }

    /// <summary>原版按 horiz_move 平移线位：g = (int)(h ÷ S)（float 除），g 为偶数时 x₀ += h − g·S，奇数时 x₀ += h − (g − 1)·S
    /// （平移后线下标的奇偶不变）；照原版的类型，右侧在 float 中求值、x₀ 转 float 相加后截断回整数。<paramref name="x0"/> 为相对 P_I 的值（原版物体坐标系原点即包围盒中心）。</summary>
    internal static long ZagX0(long x0, float horizMove, long spacing)
    {
        int gap = (int)(horizMove / (float)spacing);
        float add = gap % 2 == 0 ? horizMove - (float)((long)gap * spacing) : horizMove - (float)((long)(gap - 1) * spacing);
        float sum = (float)x0 + add;
        return (long)sum;
    }

    /// <summary>按竖直线 x = <paramref name="axis"/> 镜像（原版 ExPolygon::symmetric_y），环反向以保持走向，再规范化。</summary>
    private static PolygonSet MirrorX(InfillGeometry geo, PolygonSet a, long axis)
    {
        List<Point2[]> rings = InfillGeometry.Rings(a);
        var mirrored = new List<Point2[]>(rings.Count);
        foreach (Point2[] r in rings)
        {
            var m = new Point2[r.Length];
            for (int i = 0; i < r.Length; i++)
            {
                m[r.Length - 1 - i] = new Point2((2 * axis) - r[i].X, r[i].Y);
            }

            mirrored.Add(m);
        }

        return geo.UnionRings(mirrored);
    }

    /// <summary>路径镜像回原位（原版 Polyline::symmetric_y），再以字典序较小的端点为起点。</summary>
    private static void MirrorPathsX(List<Point2[]> paths, long axis)
    {
        for (int k = 0; k < paths.Count; k++)
        {
            Point2[] path = paths[k];
            for (int i = 0; i < path.Length; i++)
            {
                path[i] = new Point2((2 * axis) - path[i].X, path[i].Y);
            }

            if (path[^1].CompareTo(path[0]) < 0)
            {
                Array.Reverse(path);
            }
        }
    }

    /// <summary>原版 dont_connect：`infill_anchor_max` &lt; 0.05 mm 时不连接。</summary>
    private static bool DontConnect(in InfillParameters p) => p.AnchorMaxNm < 50_000;

    /// <summary>两圈边界〔照 Lix FillRectilinear.cpp ExPolygonWithOffset〕：O = A ⊖ (c − d)，C = O ⊖ d，d = r(0.9·c)，
    /// c 为内圈内缩量（= s/2，故 O = A ⊖ 0.05·s、C = A ⊖ 0.5·s）；miter，斜接限 3；删去二倍面积 &lt; 0.02·c² 的环（原版 0.01·(0.5·s)²）；不简化。</summary>
    private static (List<Point2[]> Outer, List<Point2[]> Inner) TwoRings(InfillGeometry geo, PolygonSet area, long insetNm)
    {
        long d = (long)Numerics.Rounding.HalfUp(9 * insetNm, 10);
        PolygonSet o = geo.OffsetMiter(area, -(insetNm - d));
        PolygonSet c = geo.OffsetMiter(o, -d);

        // 两圈不简化（原版 ExPolygonWithOffset 只做 remove_small、remove_sticks、去重复点）：
        // 库后端的逐环 Douglas–Peucker 不保拓扑，会把比容差还窄的细条内圈（宽约 4 µm）两侧的边删成交叉，
        // 单调串链沿交叉的细条来回走三趟，窄顶面条的内圈被删成两点而不出线、不出间隙；简化切掉的角也使连接线偏离原版、面内间隙变多。原生几何下不简化不增指令数。
        return (DropSmall(InfillGeometry.Rings(o), insetNm), DropSmall(InfillGeometry.Rings(c), insetNm));
    }

    private static List<Point2[]> DropSmall(List<Point2[]> rings, long insetNm)
    {
        Int128 limit = (Int128)insetNm * insetNm;
        rings.RemoveAll(r => 50 * Int128.Abs(Exact.Area2(r)) < limit);
        return rings;
    }

    internal static List<LineLevel> SparseLevels(IReadOnlyList<Point2[]> rings, in FillDirection dir, Point2 anchor, long spacingNm, long shiftNm = 0)
    {
        (Int128 min, Int128 max) = LambdaRange(rings, dir);
        Int128 lp = dir.Lambda(anchor) - (shiftNm * dir.Scale); // 平移：线位 = λ_p − shift + k·S
        Int128 step = checked(spacingNm * dir.Scale); // S < 2^55（密度下限），K ≤ 2^64
        Int128 i0 = Exact.CeilDiv(min - lp, step);
        Int128 i1 = Exact.FloorDiv(max - lp, step);
        var levels = new List<LineLevel>();
        for (Int128 i = i0; i <= i1; i++)
        {
            levels.Add(new LineLevel(Rational.Integer(lp + (i * step)), checked((int)i)));
        }

        return levels;
    }

    private static (Int128 Min, Int128 Max) LambdaRange(IReadOnlyList<Point2[]> rings, in FillDirection dir)
    {
        Int128 min = Int128.Zero;
        Int128 max = Int128.Zero;
        bool first = true;
        foreach (Point2[] r in rings)
        {
            foreach (Point2 v in r)
            {
                if (!Exact.InDomain(v))
                {
                    throw new ArgumentOutOfRangeException(nameof(rings), "coordinate outside the P6 exact-arithmetic domain (|x|, |y| < 2^31)");
                }

                Int128 l = dir.Lambda(v);
                if (first || l < min)
                {
                    min = l;
                }

                if (first || l > max)
                {
                    max = l;
                }

                first = false;
            }
        }

        return (min, max);
    }

    internal readonly record struct SolidLayout(int Count, Int128 LambdaMin, Int128 Span, long WidthNm, long ClipInsetNm);

    /// <summary>n、w′ 与裁剪偏置；不出线（窄条或 w′ &lt; h）时返回 null。位宽：Λ̂ &lt; 2^96，s·K &lt; 2^95，n ≤ 2^24；
    /// w′ = r(Λ̂/(nK) + P·h/2^55) 通分到 n·2^m（m = max(−E, 55) ≤ 64）：分子 &lt; 2^118、分母 &lt; 2^89。</summary>
    internal static SolidLayout? Layout(IReadOnlyList<Point2[]> areaRings, in FillDirection dir, long spacingNm, long heightNm, long? fixedWidthNm)
    {
        (Int128 min, Int128 max) = LambdaRange(areaRings, dir);
        Int128 span = max - min;
        Int128 k = dir.Scale;
        Int128 sK = spacingNm * k;
        if (span == 0)
        {
            return null;
        }

        // 线距调整照原版 _adjust_solid_spacing〔照 Lix FillBase.cpp〕：n = ⌊W/s⌋，s′ = W/n 等分；
        // s′/s > 1.2 时 s′ 取 r(1.2·s)、线数 ⌈W/s′⌉，线位从 W 的下端起 s′/2、逐条加 s′（不再等分，末条可能落在区域外）；n = 0（W < s）时线距不调，一条线在下端起 s/2。
        // 线位 = λmin + (j + ½)·Λ̂′/n，Λ̂′ 为等分时的 Λ̂、否则 n·s′·K（同一公式表示两种情形）。
        Int128 n = span / sK;
        if (n == 0)
        {
            if (2 * span < sK)
            {
                return null;
            }

            n = 1;
            span = sK;
        }
        else if (5 * span > 6 * n * sK)
        {
            long capped = (long)Math.Floor((spacingNm * 1.2) + 0.5);
            Int128 cK = capped * k;
            n = Exact.CeilDiv(span, cK);
            span = n * cK;
        }

        if (n > Exact.MaxSolidLines)
        {
            throw new ArgumentOutOfRangeException(nameof(spacingNm), "too many solid lines for the exact 128-bit path");
        }

        int kExp = -dir.Exponent;
        int m = Math.Max(kExp, InfillSpacing.GammaShift);
        long width = fixedWidthNm ?? checked((long)Numerics.Rounding.HalfUp(
            (span << (m - kExp)) + ((n * InfillSpacing.GammaMantissa * heightNm) << (m - InfillSpacing.GammaShift)),
            n << m));
        if (width < heightNm)
        {
            return null; // Q303-6：暂按窄条处理
        }

        // 两圈的内缩按名义线距 s（原版 poly_with_offset 在 _adjust_solid_spacing 之前用 this->spacing 构造）。
        long inset = (long)Numerics.Rounding.HalfUp(spacingNm, 2);
        return new SolidLayout((int)n, min, span, width, inset);
    }

    /// <summary>原版整数系的实心线族：线数、第一条线的 x（旋转系）、整数线距、线宽。</summary>
    internal readonly record struct LixSolidLayout(int Count, long X0, long Spacing, long WidthNm);

    private const long LixScaledEpsilonNm = 100;

    /// <summary>原版整数式线位〔照 Lix FillRectilinear.cpp、FillBase.cpp _adjust_solid_spacing〕：
    /// W = 旋转后源面包围盒宽；非 dont_adjust 时 n = ⌊(W − ε)/d⌋、d′ = ⌊(W − ε)/n⌋（n = 0 时 d′ = d），d′/d &gt; 1.2 时 d′ = ⌊1.2·d + 0.5⌋；
    /// 线数 ⌈W/d′⌉，x0 = min + (d′ + SCALED_EPSILON)/2（整数除），第 i 条线 x0 + i·d′。
    /// 线宽照原版 Flow::with_spacing（float）：非桥 w′ = w + (s′ − s)，桥（固定宽）不变。桥 w &lt; h 时返回 null；非桥 w′ &lt; h 照返回，出线后由 <see
    /// cref="CheckSolidFlow"/> 判。</summary>
    internal static LixSolidLayout? LixLayout(long width, long minX, long spacingNm, long lineWidthNm, long heightNm, bool dontAdjust, bool fixedWidth)
    {
        if (width <= 0 || spacingNm <= 0)
        {
            return null;
        }

        const double Epsilon = 1e-4;
        long d = spacingNm;
        if (!dontAdjust)
        {
            long intervals = (long)((width - Epsilon) / d);
            long adjusted = intervals == 0 ? d : (long)((width - Epsilon) / intervals);
            if (adjusted / (double)d > 1.2)
            {
                adjusted = (long)Math.Floor((d * 1.2) + 0.5);
            }

            d = adjusted;
        }

        long count = (width + d - 1) / d;
        if (count <= 0 || count > Exact.MaxSolidLines)
        {
            return count <= 0 ? null : throw new ArgumentOutOfRangeException(nameof(spacingNm), "too many solid lines");
        }

        long x0 = minX + ((d + LixScaledEpsilonNm) / 2);
        long w = lineWidthNm;
        if (!fixedWidth)
        {
            // 原版满密度调整后 this->spacing = unscale(line_spacing)，出线后一律 with_spacing；
            // Flow::with_spacing：m_width += new_spacing − m_spacing（float，mm；m_spacing 为 float 线距本身，不是截断后的整数）。
            float wf = (float)(lineWidthNm / 1e6) + ((float)(d * 1e-6) - Walls.WallSpacing.LixSpacingF(lineWidthNm, heightNm));
            w = (long)Math.Floor((wf * 1e6) + 0.5);
        }

        if (fixedWidth && w < heightNm)
        {
            return null; // 桥（固定宽）照旧不出线；非桥 w′ < h 照原版出线后由 CheckSolidFlow 判
        }

        return new LixSolidLayout((int)count, x0, d, w);
    }

    /// <summary>实心线族的原版 float 角〔照 Lix FillBase.cpp _infill_direction〕：固定方向（顶 / 底面方向键、内部桥角）为
    /// float(角) + float(π/2)；否则 float(基准角) [+ float(π/2) 奇数层，aligned 不加] + float(π/2)。</summary>
    private static float SolidLixAngle(in InfillParameters p, ExtrusionRole role, double solidDeg, bool bridge)
    {
        bool fixedTop = role == ExtrusionRole.TopSurface && p.TopLayerDirectionDeg >= 0;
        bool fixedBottom = role == ExtrusionRole.BottomSurface && p.BottomLayerDirectionDeg >= 0;
        if (fixedTop || fixedBottom || bridge)
        {
            return LixFillFrame.Angle(solidDeg, alternate: false, 0);
        }

        InfillPattern pattern = role switch
        {
            ExtrusionRole.TopSurface => p.Top,
            ExtrusionRole.BottomSurface => p.Bottom,
            ExtrusionRole.InternalSolidInfill => p.Solid,
            _ => InfillPattern.Rectilinear,
        };
        // 实心模板非空时不逐层交替（原版 fixed_angle）。
        return LixFillFrame.Angle(p.SolidAngleDeg, alternate: !(pattern == InfillPattern.AlignedRectilinear || PlanePathPattern.Is(pattern) || p.SolidFixedAngle), role is ExtrusionRole.TopSurface or ExtrusionRole.BottomSurface ? p.ExternalAngleLayer : p.AngleLayer);
    }

    /// <summary>顶面填充线重排的适用判定〔照 Snapmaker Orca v2.4.2-alpha FillBase.cpp〕：开关开时，外部顶面（top_surface_pattern ≠ lightning）
    /// 或"上一层同区域有顶面"的内部实心（本面写法 ≠ lightning）的折线按原版重排；fill_angle 取原版 <c>Fill::angle</c>（float 基准角，未加逐层角与 π/2，
    /// 同 <see cref="SolidLixAngle"/> 的基准），scale_width = float 角色线宽（mm）÷ 0.45f。只作用于原版 polylines 一支（Arachne 变宽线不进）。</summary>
    private static List<Point2[]> TopReorder(List<Point2[]> paths, in InfillParameters p, ExtrusionRole role, Point2 anchor)
    {
        if (!p.TopInfillReorder || paths.Count == 0)
        {
            return paths;
        }

        bool top = role == ExtrusionRole.TopSurface && p.Top != InfillPattern.Lightning;
        bool underTop = role == ExtrusionRole.InternalSolidInfill && p.SolidUnderTop && p.Solid != InfillPattern.Lightning;
        if (!top && !underTop)
        {
            return paths;
        }

        double baseDeg = role == ExtrusionRole.TopSurface && p.TopLayerDirectionDeg >= 0 ? p.TopDirectionDeg : p.SolidAngleDeg; // 含按模型对齐
        float scaleWidth = (float)(RoleWidth(p, role) / 1e6) / 0.45f;
        return TopInfillReorder.Reorder(paths, (float)(baseDeg * Math.PI / 180.0), scaleWidth, anchor);
    }

    /// <summary>面整体旋转（原版 ExPolygon::rotate 逐点四舍五入远离零，原点 <paramref name="origin"/>），取整后按非零规则重新规范化。</summary>
    private static PolygonSet RotatedArea(InfillGeometry geo, PolygonSet area, double angle, Point2 origin)
    {
        var rings = new List<Point2[]>();
        for (int i = 0; i < area.Count; i++)
        {
            rings.AddRange(LixFillFrame.RotatedRings(area[i], angle, origin));
        }

        return geo.UnionRings(rings);
    }

    private static List<Point2[]> RotateBackAll(List<Point2[]> paths, float angle, Point2 origin)
    {
        var result = new List<Point2[]>(paths.Count);
        foreach (Point2[] pl in paths)
        {
            result.Add(LixFillFrame.RotateBack(pl, angle, origin));
        }

        return result;
    }

    /// <summary>外部桥接的角色序：内部桥（2·2）与底面（2·3）之间（各角色序按 2 倍存放）。</summary>
    private const int BridgeRank = 5;

    /// <summary>外部桥接出线〔照 Lix FillRectilinear.cpp bridge_edge_anchor_grid、Fill.cpp（写法随顶面、桥接流量）〕：线宽 w_br，名义线距 s_br = r(w_br − γh)，裁剪区 C = A ⊖ s_br/2；
    /// 线位按 C 在法向上的范围 [c_min, c_max]：u = (c_max − c_min) − 2·0.02 mm，u &lt; s_br 时一条线居中，否则 n = ⌊u/s_br⌋、s″ = ⌊u/n⌋，
    /// s″ &gt; w_br 时 n = ⌈u/w_br⌉、s″ = ⌊u/n⌋，第 j 条线在 c_min + 0.02 mm + j·s″（j = 0…n）。</summary>
    private static bool GenerateBridge(InfillGeometry geo, PolygonSet area, in InfillParameters p, double angleDeg, Point2 anchor, int island, int rank, List<Unit> units)
    {
        if (!(p.BottomLayerDirectionDeg >= 0))
        {
            p.RequireSolidAngle(); // 外部桥（stBottomBridge）原版走底面分支：未设底面方向时求实心模板
        }

        long w = p.ExternalBridgeWidthNm > 0 ? p.ExternalBridgeWidthNm : p.BridgeWidthNm;
        // 厚桥：圆截面、名义线距 d_b + 0.05 mm；否则普通流量线距 r(w − γh)。
        long sFlow = p.ThickBridges ? w + InfillSpacing.BridgeSpacingExtraNm : InfillSpacing.LineSpacingNm(w, p.LayerHeightNm);
        CrossSection section = p.ThickBridges ? CrossSection.Circle : CrossSection.RoundedRectangle;
        double density = p.BridgeDensityPercent / 100.0;
        if (sFlow <= 0 || !(density > 0))
        {
            return false;
        }

        // bridge_density〔照 Lix Fill.cpp、FillRectilinear.cpp〕：线距 s = 流量线距 ÷ 密度；两圈与裁剪仍用流量线距。
        // ≥ 99.9% 走两端锚固格栅（下段）；更低时不锚固，线对齐到实例格栅（不偏半格）。
        long s = (long)Math.Floor((sFlow / density) + 0.5);
        double deg = SnapAxis(angleDeg);
        FillDirection dir = FillDirection.Of(deg);
        PolygonSet c = geo.OffsetMiter(area, -(sFlow / 2)); // 内圈照原版 ExPolygonWithOffset 用 miter
        List<Point2[]> rings = SimplifiedRings(c, p.ResolutionNm, geo.Cancellation);
        if (rings.Count == 0)
        {
            return false;
        }

        (Int128 min, Int128 max) = LambdaRange(rings, dir);
        Int128 k = dir.Scale;
        const long EdgeNm = 20_000;
        Int128 u = ((max - min) / k) - (2 * EdgeNm);
        var levels = new List<LineLevel>();
        if (density < 0.999)
        {
            levels = GridLevels(rings, dir, anchor, s, half: false);
        }
        else if (u < s)
        {
            levels.Add(new LineLevel(Rational.Integer(Exact.FloorDiv(min + max, 2)), 0));
        }
        else
        {
            Int128 n = u / s;
            Int128 s2 = u / n;
            // 上限取实际流量的线宽〔照 Lix FillRectilinear.cpp flow_width = 桥接流量换算后的线宽〕：非厚桥在出线时才换截面（ExternalBridgeFlatRatio ≠ 1，
            // 如缩成圆截面的一支线宽为 √(A′/π)），这里按换算后的线宽封顶。
            long cap = !p.ThickBridges && p.ExternalBridgeFlatRatio != 1 ? Paths.BridgeFlow.FlatNm(w, p.LayerHeightNm, p.ExternalBridgeFlatRatio).WidthNm : w;
            if (s2 > cap)
            {
                n = Exact.CeilDiv(u, cap);
                s2 = u / n;
            }

            for (Int128 j = 0; j <= n; j++)
            {
                levels.Add(new LineLevel(Rational.Integer(min + ((EdgeNm + (j * s2)) * k)), checked((int)j)));
            }
        }

        InfillPattern pattern = p.Top is InfillPattern.Monotonic or InfillPattern.MonotonicLine ? InfillPattern.Monotonic : InfillPattern.Rectilinear;
        (List<Point2[]> outer, List<Point2[]> inner) = TwoRings(geo, area, sFlow / 2); // 两圈用流量线距
        if (pattern == InfillPattern.Monotonic)
        {
            // monotonic 照原版单调区域串链，两圈同 rectilinear；桥接 link_max_length = 0，不限长。
            AddMonotonicChain(units, TraverseConnect.ConnectMonotonic(outer, inner, dir, levels, 0, DontConnect(p), geo.Cancellation),
                island, rank, ExtrusionRole.Bridge, w, pattern, section);
            return true;
        }

        // rectilinear 写法照原版 traverse_graph：两圈 O / C，桥接 link_max_length = 0，不加锚固短段。
        // 线段全部短于 w/2 时不出线（沿用原口径；monotonic 不设此过滤）。
        if (LineClipper.Clip(rings, dir, 0, levels, w, geo.Cancellation).Count == 0)
        {
            return true;
        }

        foreach (Point2[] path in TraverseConnect.Connect(outer, inner, dir, levels, 0, DontConnect(p), geo.Cancellation))
        {
            units.Add(new Unit
            {
                Island = island,
                RoleRank = rank,
                Paths = [path],
                Role = ExtrusionRole.Bridge,
                Width = w,
                Pattern = pattern,
                Section = section,
            });
        }

        return true;
    }

    /// <summary>内部桥出线〔照 Lix Fill.cpp、FillRectilinear.cpp〕：线宽、截面同外部桥；
    /// 线距 = 流量线距 ÷ <c>internal_bridge_density</c>，不调；线对齐到实例格栅（参考点 P_I），密度 100% 时偏半个线距；link_max_length = 0。
    /// 写法见 <see cref="InternalBridgePattern"/>：monotonic 走单调链，rectilinear 走两圈 traverse。</summary>
    private static bool GenerateInternalBridge(InfillGeometry geo, PolygonSet area, in InfillParameters p, double angleDeg, Point2 anchor, int island, int rank, List<Unit> units)
    {
        p.RequireSolidAngle(); // 内部桥原版求实心模板角
        long w = p.BridgeWidthNm;
        long flowSpacing = p.ThickInternalBridges ? w + InfillSpacing.BridgeSpacingExtraNm : InfillSpacing.LineSpacingNm(w, p.LayerHeightNm);
        double density = p.InternalBridgeDensityPercent / 100.0;
        if (flowSpacing <= 0 || !(density > 0))
        {
            return false;
        }

        long s = (long)Math.Floor((flowSpacing / density) + 0.5);
        (List<Point2[]> outer, List<Point2[]> inner) = TwoRings(geo, area, (long)Numerics.Rounding.HalfUp(flowSpacing, 2));
        if (inner.Count == 0)
        {
            return false;
        }

        FillDirection dir = FillDirection.Of(SnapAxis(angleDeg));
        List<LineLevel> levels = GridLevels(inner, dir, anchor, s, density > 0.9999);
        CrossSection section = p.ThickInternalBridges ? CrossSection.Circle : CrossSection.RoundedRectangle;
        if (InternalBridgePattern(p) == InfillPattern.Monotonic)
        {
            // monotonic 照原版单调区域串链，不限连接长度；自由端延到外圈 O
            // 〔照 Lix FillRectilinear.cpp polylines_from_paths 对全部 monotonic 角色延伸，桥不例外〕。
            AddMonotonicChain(units, TraverseConnect.ConnectMonotonic(outer, inner, dir, levels, 0, DontConnect(p), geo.Cancellation),
                island, rank, ExtrusionRole.InternalBridge, w, InfillPattern.Monotonic, section);
            return true;
        }

        foreach (Point2[] path in TraverseConnect.Connect(outer, inner, dir, levels, 0, DontConnect(p), geo.Cancellation))
        {
            units.Add(new Unit
            {
                Island = island,
                RoleRank = rank,
                Paths = [path],
                Role = ExtrusionRole.InternalBridge,
                Width = w,
                Pattern = InfillPattern.Rectilinear,
                Section = section,
            });
        }

        return true;
    }

    /// <summary>区域的连通块（供熨烫逐块出线，<see cref="Ironing"/>）。</summary>
    internal static IEnumerable<PolygonSet> ComponentsOf(PolygonSet area) => Components(area);

    /// <summary>熨烫出线〔照 Lix Fill.cpp：rectilinear、density 1、monotonic、overlap 0、dont_adjust（缺省真）、link_max_length = 3·线距〕：
    /// 两圈按线距之半，线对齐到实例格栅（参考点 P_I）并偏半个线距，不调线距；不固定时逐层加 90°（_layer_angle）。
    /// 一块的全部线为一条单调链、一个不排序的集合（原版 no_sort）。</summary>
    internal static List<InfillPath> GenerateIroning(InfillGeometry geo, PolygonSet area, long spacingNm, long widthNm, long heightNm, double angleDeg, bool fixedAngle, int layerIndex, Point2 anchor, long resolutionNm, int island)
    {
        var units = new List<Unit>();
        (List<Point2[]> outer, List<Point2[]> inner) = TwoRings(geo, area, (long)Numerics.Rounding.HalfUp(spacingNm, 2));
        if (inner.Count == 0)
        {
            return [];
        }

        FillDirection dir = FillDirection.Of(SnapAxis(fixedAngle ? angleDeg : LayerDegrees(angleDeg, InfillPattern.Rectilinear, layerIndex)));
        List<LineLevel> levels = GridLevels(inner, dir, anchor, spacingNm, half: true);
        AddMonotonicChain(units, TraverseConnect.ConnectMonotonic(outer, inner, dir, levels, 3 * spacingNm, false, geo.Cancellation),
            island, 0, ExtrusionRole.Ironing, widthNm, InfillPattern.Monotonic, CrossSection.RoundedRectangle);
        int collection = 0;
        Tag(units, 0, ref collection);
        foreach (Unit u in units)
        {
            u.Height = heightNm;
        }

        return Assemble(units);
    }

    /// <summary>同心熨烫的一块〔照 Lix Fill.cpp：fill_surface 出折线，extrusion_entities_append_paths 记为 erIroning，集合 no_sort〕：
    /// 折线由 <see cref="NarrowSolid.IroningConcentric"/> 求出，这里按熨烫线宽、厚度成一个不排序的集合（集合号 0、集合内次序 = 生成次序，接到区域时续号，
    /// 见 InfillUnit.AppendIroning），按生成次序原样输出。不经 Assemble 的按首点排序，返回次序即生成次序。</summary>
    internal static List<InfillPath> IroningConcentricPaths(List<Point2[]> polylines, long widthNm, long heightNm, int island)
    {
        var result = new List<InfillPath>(polylines.Count);
        for (int i = 0; i < polylines.Count; i++)
        {
            result.Add(new InfillPath(polylines[i], false, widthNm, ExtrusionRole.Ironing, island, true, -1, -1, false, InfillPattern.Concentric, CrossSection.RoundedRectangle)
            {
                HeightNm = heightNm,
                Collection = 0,
                CollectionIndex = i,
                CollectionNoSort = true,
            });
        }

        return result;
    }

    /// <summary>内部桥的写法〔照 Lix Fill.cpp：内部桥既非外表面、也非 stInternalSolid，
    /// <c>top_surface_pattern</c> 为 monotonic 或 monotonicline 时取 ipMonotonic，否则取 ipRectilinear；与 <c>internal_solid_infill_pattern</c> 无关〕。</summary>
    private static InfillPattern InternalBridgePattern(in InfillParameters p) =>
        p.Top is InfillPattern.Monotonic or InfillPattern.MonotonicLine ? InfillPattern.Monotonic : InfillPattern.Rectilinear;

    /// <summary>格栅线 λ = λ(P_I) + (i + ½·[half])·S（内部桥"按实例锚点对格栅"）。</summary>
    internal static List<LineLevel> GridLevels(IReadOnlyList<Point2[]> rings, in FillDirection dir, Point2 anchor, long spacingNm, bool half)
    {
        if (!half)
        {
            return SparseLevels(rings, dir, anchor, spacingNm);
        }

        (Int128 min, Int128 max) = LambdaRange(rings, dir);
        Int128 lp2 = 2 * dir.Lambda(anchor);
        Int128 step = checked(spacingNm * dir.Scale);
        // 2λ = 2λ_p + (2i + 1)·S
        Int128 i0 = Exact.CeilDiv((2 * min) - lp2 - step, 2 * step);
        Int128 i1 = Exact.FloorDiv((2 * max) - lp2 - step, 2 * step);
        var levels = new List<LineLevel>();
        for (Int128 i = i0; i <= i1; i++)
        {
            levels.Add(new LineLevel(new Rational(lp2 + (((2 * i) + 1) * step), 2), checked((int)i)));
        }

        return levels;
    }

    /// <summary>实心角色的线方向〔照 Lix Fill.cpp、FillBase.cpp〕：顶面 <c>top_layer_direction</c> ≥ 0、
    /// 底面 <c>bottom_layer_direction</c> ≥ 0 时取该角、不逐层交替（近轴而不在轴上的角已在读键时判不支持）；否则 <c>solid_infill_direction</c> + 90°·(k mod 2)。</summary>
    private static double SolidDegrees(in InfillParameters p, ExtrusionRole role)
    {
        if (role == ExtrusionRole.TopSurface && p.TopLayerDirectionDeg >= 0)
        {
            return p.TopDirectionDeg; // 原版对齐偏置加在全部分支之后
        }

        if (role == ExtrusionRole.BottomSurface && p.BottomLayerDirectionDeg >= 0)
        {
            return p.BottomDirectionDeg;
        }

        InfillPattern pattern = role switch
        {
            ExtrusionRole.TopSurface => p.Top,
            ExtrusionRole.BottomSurface => p.Bottom,
            ExtrusionRole.InternalSolidInfill => p.Solid,
            _ => InfillPattern.Rectilinear,
        };
        return LayerDegrees(p.SolidAngleDeg, pattern, p.SolidFixedAngle ? 0 : role is ExtrusionRole.TopSurface or ExtrusionRole.BottomSurface ? p.ExternalAngleLayer : p.AngleLayer); // 模板非空不交替
    }

    /// <summary>逐层方向：基准角 + 90°·(k mod 2)（原版 Fill::_layer_angle），alignedrectilinear 不加（FillAlignedRectilinear::_layer_angle 恒 0）。</summary>
    /// <summary>用途对应的写法：顶面、底面、内部实心取各自图案，稀疏取稀疏图案，其余（桥）取直线。</summary>
    private static InfillPattern SurfacePatternOf(in InfillParameters p, ExtrusionRole role) => role switch
    {
        ExtrusionRole.TopSurface => p.Top,
        ExtrusionRole.BottomSurface => p.Bottom,
        ExtrusionRole.InternalSolidInfill => p.Solid,
        ExtrusionRole.SparseInfill => p.Sparse,
        _ => InfillPattern.Rectilinear,
    };

    internal static double LayerDegrees(double baseDeg, InfillPattern pattern, int layerIndex) =>
        pattern == InfillPattern.AlignedRectilinear || PlanePathPattern.Is(pattern) ? baseDeg : baseDeg + (90.0 * (layerIndex % 2)); // 平面路径 _layer_angle 恒 0

    /// <summary>非满密度的顶 / 底面〔照 Lix FillRectilinear.cpp：线距 = 流量线距 ÷ 密度，不做满填充的线距调整，
    /// 线对齐到实例格栅（参考点 P_I，不偏半格）；两圈与裁剪按流量线距；Fill.cpp：link_max_length 实际为 0 即不限长〕。
    /// 写法与满密度相同（monotonic / monotonicline / rectilinear），线宽取名义线宽、不调。</summary>
    private static bool GeneratePartialSurface(InfillGeometry geo, PolygonSet area, in InfillParameters p, ExtrusionRole role, double density, Point2 anchor, int island, int rank, List<Unit> units)
    {
        InfillPattern pattern = role switch { ExtrusionRole.TopSurface => p.Top, ExtrusionRole.InternalSolidInfill => p.Solid, _ => p.Bottom }; // 内部实心：象脚层
        long w = RoleWidth(p, role);
        long s = InfillSpacing.LineSpacingNm(w, p.LayerHeightNm);
        if (s <= 0)
        {
            return false;
        }

        // 线距 coord_t(scale_(spacing) / density)：float 线距除以密度后一次向零截断〔照 Lix FillRectilinear.cpp〕。
        long line = (long)(Walls.WallSpacing.LixSpacingF(w, p.LayerHeightNm) / 1e-6 / (float)density);
        long inset = (long)Numerics.Rounding.HalfUp(s, 2);
        FillDirection dir = FillDirection.Of(SolidDegrees(p, role));
        CrossSection section = CrossSection.RoundedRectangle;
        (List<Point2[]> outer, List<Point2[]> inner) = TwoRings(geo, area, inset);
        if (inner.Count == 0)
        {
            return false;
        }

        List<LineLevel> levels = GridLevels(inner, dir, anchor, line, half: false);
        if (pattern is InfillPattern.Monotonic or InfillPattern.MonotonicLine)
        {
            // 单调区域串链；monotonicline 不连接（原版 anchor_length_max = 0 即 dont_connect）。
            AddMonotonicChain(units, TopReorder(TraverseConnect.ConnectMonotonic(outer, inner, dir, levels, 0, pattern == InfillPattern.MonotonicLine || DontConnect(p), geo.Cancellation), p, role, anchor),
                island, rank, role, w, pattern, section);
            return true;
        }

        foreach (Point2[] path in TopReorder(TraverseConnect.Connect(outer, inner, dir, levels, 0, DontConnect(p), geo.Cancellation), p, role, anchor))
        {
            units.Add(new Unit
            {
                Island = island,
                RoleRank = rank,
                Paths = [path],
                Role = role,
                Width = w,
                Pattern = pattern,
                Section = section,
            });
        }

        return true;
    }

    /// <summary>与坐标轴相差不到 0.06° 的角度取到轴上（精确线族的位宽前提，<see cref="FillDirection"/>）。</summary>
    private static double SnapAxis(double deg)
    {
        double q = Math.Floor((deg / 90.0) + 0.5) * 90.0;
        return Math.Abs(deg - q) < 0.06 ? q : deg;
    }

    /// <summary>满密度 monotonicline（不连接，路径次序即串链次序），供擦拭塔锥形墙首层填充〔照 Lix WipeTower2.cpp：ipMonotonicLine、
    /// density = 1、FillParams 缺省 dont_adjust、无层间转角（layer_id 未设）〕：两圈按线距之半，
    /// 线对齐到参考点 <paramref name="anchor"/>（原版为填充包围盒中心）的格栅并偏半个线距，不调线距；区域不简化。不出线时为空。</summary>
    /// <summary>支撑的直线写法〔照 Lix FillRectilinear.cpp fill_surface_by_lines，支撑侧 dont_adjust、link_max_length = 0〕：
    /// 两圈 O = A′ ⊖ (c − d)、C = O ⊖ d（c = s/2）；线距 L = 截断取整(s / float 密度)，对齐 <paramref name="anchor"/>，实心（&gt; 0.9999）时半格；沿 O 按遍历图连接，链接不限长。
    /// 照原版直接从 <paramref name="area"/> 起算（不做"块 ⊖ 半个线宽"裁剪）。</summary>
    /// <remarks><paramref name="linkMaxNm"/> &gt; 0 时为链接上限（支撑熨烫 3 × 线距〔照 Lix SupportCommon.cpp〕）；其余支撑填充为 0（不限）。</remarks>
    internal static List<Point2[]> SupportRectilinear(InfillGeometry geo, PolygonSet area, double degrees, long spacingNm, double density, Point2 anchor, long linkMaxNm = 0)
    {
        float d = (float)density;
        if (spacingNm <= 0 || !(d > 0.0001f) || area.Count == 0)
        {
            return [];
        }

        long c = (long)Numerics.Rounding.HalfUp(spacingNm, 2);
        (List<Point2[]> outer, List<Point2[]> inner) = TwoRings(geo, area, c);
        long line = (long)(spacingNm / (double)d);
        if (inner.Count == 0 || line <= 0)
        {
            return [];
        }

        FillDirection dir = FillDirection.Of(SnapAxis(degrees));
        List<LineLevel> levels = GridLevels(inner, dir, anchor, line, half: d > 0.9999f);
        return TraverseConnect.Connect(outer, inner, dir, levels, linkMaxNm, false, geo.Cancellation);
    }

    /// <summary>一个连通块的满密度对齐直线（不连接）各段，供互锁梁的顶底面撒点〔照 Lix VoxelUtils.cpp spreadDotsArea：
    /// ipAlignedRectilinear、angle = float 90°、density 1、anchor_length_max 0、无层号；FillRectilinear.cpp〕：
    /// 线距 L = coord_t(scale_(unscaled(<paramref name="spacingNm"/>)))，旋转角 float(90°) + float(π/2)，原点为物体坐标原点（调用方已平移），两圈按 L/2，
    /// 不调线距（dont_adjust 默认真）走 align_to_grid 分支：参考点 = 源面（未转）外包围盒中心（整数截断）按 −角逐点取整旋转，
    /// 旋转外包围盒左缘向下对齐到参考点起的 L 格，x0 = 对齐后左缘 + (L + SCALED_EPSILON)/2；转回后去重点。</summary>
    internal static List<Point2[]> AlignedSolidSegments(InfillGeometry geo, PolygonSet block, long spacingNm)
    {
        long line = (long)(spacingNm * 1e-6 / 1e-6);
        if (line <= 0 || block.Count == 0)
        {
            return [];
        }

        float a = (float)(MathF.PI * 90f / 180f) + (float)(Math.PI / 2.0);
        PolygonSet rotated = RotatedArea(geo, block, -(double)a, default);
        if (rotated.Count == 0)
        {
            return [];
        }

        long minX = long.MaxValue, maxX = long.MinValue;
        long bx0 = long.MaxValue, by0 = long.MaxValue, bx1 = long.MinValue, by1 = long.MinValue;
        for (int q = 0; q < block.Count; q++)
        {
            (long x0q, _, long x1q, _) = LixFillFrame.Box(LixFillFrame.Rotate(block[q].Outer, -(double)a, default));
            minX = Math.Min(minX, x0q);
            maxX = Math.Max(maxX, x1q);
            (long ux0, long uy0, long ux1, long uy1) = LixFillFrame.Box(block[q].Outer.ToArray());
            bx0 = Math.Min(bx0, ux0);
            by0 = Math.Min(by0, uy0);
            bx1 = Math.Max(bx1, ux1);
            by1 = Math.Max(by1, uy1);
        }

        // 原版 bounding_box.merge(align_to_grid(bounding_box.min, (L, L), refpt))，refpt = 包围盒中心.rotated(−角)（pattern_shift 为 0）。
        Point2 refpt = LixFillFrame.Rotate([new Point2((bx0 + bx1) / 2, (by0 + by1) / 2)], -(double)a, default)[0];
        minX = Math.Min(minX, LixFillFrame.AlignToGrid(minX, line, refpt.X));
        if (LixLayout(maxX - minX, minX, line, line, 0, dontAdjust: true, fixedWidth: true) is not { } lay)
        {
            return [];
        }

        (List<Point2[]> outer, List<Point2[]> inner) = TwoRings(geo, rotated, (long)Numerics.Rounding.HalfUp(line, 2));
        FillDirection dir = FillDirection.Of(270);
        var levels = new List<LineLevel>(lay.Count);
        for (int j = 0; j < lay.Count; j++)
        {
            levels.Add(new LineLevel(Rational.Integer(lay.X0 + (j * lay.Spacing)), j));
        }

        var result = new List<Point2[]>();
        foreach (Point2[] path in RotateBackAll(TraverseConnect.Connect(outer, inner, dir, levels, 0, true, geo.Cancellation), a, default))
        {
            var pts = new List<Point2>(path.Length);
            foreach (Point2 p in path)
            {
                if (pts.Count == 0 || pts[^1] != p)
                {
                    pts.Add(p);
                }
            }

            result.Add([.. pts]);
        }

        return result;
    }

    internal static List<Point2[]> SolidMonotonicLines(InfillGeometry geo, PolygonSet area, double degrees, long spacingNm, Point2 anchor)
    {
        if (spacingNm <= 0)
        {
            return [];
        }

        (List<Point2[]> outer, List<Point2[]> inner) = TwoRings(geo, area, (long)Numerics.Rounding.HalfUp(spacingNm, 2));
        if (inner.Count == 0)
        {
            return [];
        }

        FillDirection dir = FillDirection.Of(SnapAxis(degrees));
        List<LineLevel> levels = GridLevels(inner, dir, anchor, spacingNm, half: true);
        return TraverseConnect.ConnectMonotonic(outer, inner, dir, levels, 0, true, geo.Cancellation);
    }

    private static bool GenerateSolid(InfillGeometry geo, PolygonSet area, in InfillParameters p, ExtrusionRole role, Point2 anchor, Point2 objectHalfNm, int island, int rank, List<Unit> units)
    {
        // 顶 / 底面密度〔照 Lix Fill.cpp：外部非桥顶面取 top_surface_density（≤ 0 不出线）、底面取 bottom_surface_density〕。
        double surfaceDensity = role switch
        {
            ExtrusionRole.TopSurface => p.TopDensityPercent,
            ExtrusionRole.BottomSurface => p.BottomDensityPercent,
            _ => 100,
        };
        if (!(surfaceDensity > 0))
        {
            return true; // 顶面密度 0：只出墙（原版 continue，不算窄条）
        }

        // 实心模板只在未设顶 / 底固定方向时参与（原版 Fill.cpp 的分支次序），用到才拒切。
        if (!(role == ExtrusionRole.TopSurface && p.TopLayerDirectionDeg >= 0) && !(role == ExtrusionRole.BottomSurface && p.BottomLayerDirectionDeg >= 0))
        {
            p.RequireSolidAngle();
        }

        // 内部实心取 internal_solid_infill_pattern，与顶 / 底面同一套填充类〔照 Lix Fill.cpp〕；内部桥另取（InternalBridgePattern）。
        InfillPattern surfacePattern = role switch
        {
            ExtrusionRole.TopSurface => p.Top,
            ExtrusionRole.BottomSurface => p.Bottom,
            ExtrusionRole.InternalSolidInfill => p.Solid,
            _ => InfillPattern.Rectilinear,
        };
        if (PlanePathPattern.Is(surfacePattern))
        {
            // 平面路径族照原版 FillPlanePath：包围盒定原点（阿基米德弦 / 八角星取中心、希尔伯特取左下角），
            // 裁剪后密度 > 50% 时 chain_polylines、否则沿边界连接（锚长 1000 mm）；线距不调整，线宽即角色线宽。
            // 包围盒：内部实心恒取块紧包围盒；顶 / 底面按 center_of_surface_pattern〔照 Lix Fill.cpp、FillPlanePath.cpp〕。
            long ws = RoleWidth(p, role);
            PlanePathOptions options = PlanePathOptions.Surface;
            if ((role is ExtrusionRole.TopSurface or ExtrusionRole.BottomSurface) && p.SurfaceCenter != CenterOfSurfacePattern.EachSurface)
            {
                // each_model 且阿基米德弦 / 八角星螺线：物体包围盒平移到本块（未内缩的 ExPolygon）所在连通体的中心（原版 per_model；物体只有一块时不挂连通体，中心为 P_I）。
                Point2 centre = default;
                if (p.SurfaceCenter == CenterOfSurfacePattern.EachModel && (surfacePattern is InfillPattern.ArchimedeanChords or InfillPattern.OctagramSpiral) && p.Separated is { } bodies)
                {
                    Point2 c = bodies.For(geo, area, anchor);
                    centre = new Point2(c.X - anchor.X, c.Y - anchor.Y);
                }

                options = PlanePathOptions.TopBottom(p.SurfaceCenter, objectHalfNm, centre);
            }

            // 填充顺序：特殊顺序只在 default 时成立〔照 OrcaSlicer 2.5.2 FillPlanePath.cpp〕。
            options = options with { FlowCalib = role == ExtrusionRole.TopSurface && p.CalibTopSpecialOrder, FillOrder = p.FillOrderOf(role, surfacePattern) };
            List<Point2[]> planePaths = PlanePathPattern.Generate(geo, area, surfacePattern, SolidDegrees(p, role), InfillSpacing.LineSpacingNm(ws, p.LayerHeightNm), surfaceDensity, p.ResolutionNm, anchor, options);
            foreach (Point2[] path in TopReorder(planePaths, p, role, anchor)) // FillPlanePath 走基类 fill_surface_extrusion 的 polylines
            {
                units.Add(new Unit
                {
                    Island = island,
                    RoleRank = rank,
                    Paths = [path],
                    Role = role,
                    Width = ws,
                    Pattern = surfacePattern,
                    Section = CrossSection.RoundedRectangle,
                });
            }

            return true;
        }

        if (surfacePattern == InfillPattern.SpiralInset)
        {
            // 螺旋内收顶 / 底面〔照 Lix FillSpiralInset.cpp；Fill.cpp use_arachne〕：满密度走 Arachne 一支，非满密度走经典偏置环；
            // 填充顺序：非 inward（含 default）由内向外，inward 由外向内〔照 OrcaSlicer 2.5.2 FillSpiralInset.cpp〕。
            long wsi = RoleWidth(p, role);
            bool inward = p.FillOrderOf(role, InfillPattern.SpiralInset) == SurfaceFillOrder.Inward;
            foreach (GapFillLine line in SpiralInsetPattern.Surface(geo, area, InfillSpacing.LineSpacingNm(wsi, p.LayerHeightNm), surfaceDensity, p.LayerHeightNm, p.ArachneLayerHeightNm, p.MinNozzleNm > 0 ? p.MinNozzleNm : wsi, inward))
            {
                units.Add(new Unit
                {
                    Island = island,
                    RoleRank = rank,
                    Paths = [line.Points],
                    Closed = line.Closed,
                    Role = role,
                    Width = line.WidthNm,
                    Pattern = InfillPattern.SpiralInset,
                    Section = CrossSection.RoundedRectangle,
                });
            }

            return true;
        }

        if (surfacePattern == InfillPattern.Concentric)
        {
            // 同心顶 / 底面〔照 Lix FillConcentric.cpp；Fill.cpp use_arachne〕：满密度走 Arachne 一支，非满密度走经典偏置环。
            long wc = RoleWidth(p, role);
            // loop_clipping = 本角色头的 seam_gap〔照 Lix Fill.cpp〕。
            long clip = role switch
            {
                ExtrusionRole.TopSurface => p.TopLoopClippingNm,
                ExtrusionRole.BottomSurface => p.BottomLoopClippingNm,
                _ => p.LoopClippingNm,
            };
            SurfaceFillOrder order = p.FillOrderOf(role, InfillPattern.Concentric);
            List<GapFillLine> lines = surfaceDensity / 100.0 <= 0.9999
                ? NarrowSolid.SurfacePartialConcentric(geo, area, InfillSpacing.LineSpacingNm(wc, p.LayerHeightNm), surfaceDensity, p.LayerHeightNm, clip, anchor, order)
                : NarrowSolid.SurfaceConcentric(geo, area, InfillSpacing.LineSpacingNm(wc, p.LayerHeightNm), p.LayerHeightNm, p.ArachneLayerHeightNm, p.MinNozzleNm > 0 ? p.MinNozzleNm : wc, clip, anchor, order);
            foreach (GapFillLine line in lines)
            {
                units.Add(new Unit
                {
                    Island = island,
                    RoleRank = rank,
                    Paths = [line.Points],
                    Closed = line.Closed,
                    Role = role,
                    Width = line.WidthNm,
                    Pattern = InfillPattern.Concentric,
                    Section = CrossSection.RoundedRectangle,
                });
            }

            return true;
        }

        if (surfaceDensity / 100.0 <= 0.9999)
        {
            return GeneratePartialSurface(geo, area, p, role, surfaceDensity / 100.0, anchor, island, rank, units);
        }

        // 象脚层内部实心密度〔照 Lix Fill.cpp：接在桥、内部桥密度覆盖之后，只对 stInternalSolid〕：
        // 密度 < 1 时 fill_surface_by_lines 线距 = 流量线距 ÷ 密度、不调线距（full_infill 为 density > 0.9999f），与非满密度顶 / 底面同一写法。
        if (role == ExtrusionRole.InternalSolidInfill && !(p.SolidDensity > 0.9999f))
        {
            return GeneratePartialSurface(geo, area, p, role, p.SolidDensity, anchor, island, rank, units);
        }

        bool bridge = role == ExtrusionRole.InternalBridge;
        InfillPattern pattern = role switch
        {
            ExtrusionRole.InternalBridge => InternalBridgePattern(p),
            ExtrusionRole.TopSurface => p.Top,
            ExtrusionRole.BottomSurface => p.Bottom,
            _ => p.Solid,
        };
        long w = RoleWidth(p, role);
        // 内部桥：厚桥（U1 默认）线距 w + 0.05 mm、圆截面；thick_internal_bridges = 0 时普通流量线距、圆角矩形。线宽固定不调（仍按桥）。
        bool thick = bridge && p.ThickInternalBridges;
        // 非厚桥线距照原版 coord_t(scale_(spacing))：float 线距向零截断〔照 Lix FillRectilinear.cpp〕。
        long s = thick ? w + InfillSpacing.BridgeSpacingExtraNm : Walls.WallSpacing.LixSpacingNm(w, p.LayerHeightNm);
        double solidDeg = SolidDegrees(p, role);
        if (bridge && p.InternalBridgeAngleDeg > 0)
        {
            // internal_bridge_angle〔照 Lix PrintObject.cpp〕：相对时加到自动方向上，否则取代并加按模型对齐的实例旋转〔照 OrcaSlicer 2.5.2 PrintObject.cpp〕。
            // 与外部桥同样把近轴角取到轴上（FillDirection 的位宽前提）。
            solidDeg = SnapAxis(p.RelativeBridgeAngle ? solidDeg + p.InternalBridgeAngleDeg : p.InternalBridgeAngleDeg + p.AlignOffsetDegExact);
        }

        // 照原版在旋转系中出线〔照 Lix FillRectilinear.cpp fill_surface_by_lines〕。面按原版 float 角转 −a（逐点四舍五入远离零，原点取 P_I），
        // 两圈在旋转系中求，线为竖直线族（方向 270°：λ = x、μ = −y，见下），整数线距与 x0，出线后转回。
        float a = SolidLixAngle(p, role, solidDeg, bridge);
        PolygonSet rotated = RotatedArea(geo, area, -(double)a, anchor);
        if (rotated.Count == 0)
        {
            return false;
        }

        // 包围盒照原版取旋转后源面外环（bounding_box_src，转后不并），取整后即使分成几块也覆盖全部。
        long minX = long.MaxValue, maxX = long.MinValue;
        for (int q = 0; q < area.Count; q++)
        {
            (long x0q, _, long x1q, _) = LixFillFrame.Box(LixFillFrame.Rotate(area[q].Outer, -(double)a, anchor));
            minX = Math.Min(minX, x0q);
            maxX = Math.Max(maxX, x1q);
        }

        LixSolidLayout? layout = LixLayout(maxX - minX, minX, s, w, p.LayerHeightNm, dontAdjust: bridge, fixedWidth: bridge);
        if (layout is not { } lay)
        {
            return false;
        }

        // 方向：一律取 270°（λ = x、μ = −y），λ 升序即 x 升序。TraverseConnect 建线时把交点按 −μ = y 重排（LOW / HIGH 随之翻转），所以这一约定对应原版
        // traverse_graph 的 x′ 升序扫描、y′ 升序沿线；取 90° 时扫描为 x′ 降序，常规区被窄区切出与线平行的边时自由端与连接端落在相反一侧。
        FillDirection dir = FillDirection.Of(270);
        var levels = new List<LineLevel>(lay.Count);
        for (int j = 0; j < lay.Count; j++)
        {
            long x = lay.X0 + (j * lay.Spacing);
            levels.Add(new LineLevel(Rational.Integer(x), j));
        }

        CrossSection section = thick ? CrossSection.Circle : CrossSection.RoundedRectangle;
        // 两圈 O / C 照原版 ExPolygonWithOffset，在旋转系中求；内缩按名义线距 s（原版在 _adjust_solid_spacing 之前构造）。不加锚固短段。
        // link_max_length 一律为 0 即不限长：照原版实际行为——Fill.cpp 的 3·f->spacing 中 spacing 尚为初值 0（FillBase.hpp），不是原版代码的本意。
        (List<Point2[]> outer, List<Point2[]> inner) = TwoRings(geo, rotated, (long)Numerics.Rounding.HalfUp(s, 2));
        if (pattern is InfillPattern.Monotonic or InfillPattern.MonotonicLine)
        {
            // 单调区域串链：相连端与连接段在内圈 C，自由端在外圈 O；monotonicline 不连接（原版 anchor_length_max = 0 即 dont_connect）。
            // 已在原版旋转系、整数点上出线，两向长度照原版取整数点。
            List<Point2[]> chain = TraverseConnect.ConnectMonotonic(outer, inner, dir, levels, 0, pattern == InfillPattern.MonotonicLine || DontConnect(p), geo.Cancellation, integerLengths: true);
            AddMonotonicChain(units, TopReorder(RotateBackAll(chain, a, anchor), p, role, anchor), island, rank, role, lay.WidthNm, pattern, section);
            return true;
        }

        // rectilinear 写法（内部实心、内部桥，及选 rectilinear 的顶 / 底面）照原版 traverse_graph。
        // 顶面填充线重排在存储方向重定之前：原版重排看的是 fill_surface 出来的折线方向。
        foreach (Point2[] path in TopReorder(RotateBackAll(TraverseConnect.Connect(outer, inner, dir, levels, 0, DontConnect(p), geo.Cancellation), a, anchor), p, role, anchor))
        {
            // 存储方向：TraverseConnect 在旋转系里按字典序定了起点，转回之后两端的先后可能变了，按原坐标重定。
            if (path[^1].CompareTo(path[0]) < 0)
            {
                Array.Reverse(path);
            }

            units.Add(new Unit
            {
                Island = island,
                RoleRank = rank,
                Paths = [path],
                Role = role,
                Width = lay.WidthNm,
                Pattern = pattern,
                Section = section,
            });
        }

        return true;
    }

    /// <summary>实心出线的流量线宽〔照 Lix FillBase.cpp、FillConcentricInternal.cpp：非内部流量的块出线后取
    /// <c>with_spacing</c>，非桥 w′ &lt; h 抛 InvalidArgument，整件不出〕：本块（<paramref name="firstUnit"/> 起）出了线而流量线宽 &lt; 层厚时抛 <see cref="SolidFlowWidthException"/>，
    /// 由 P5 判 <c>INFILL_WIDTH</c>。Arachne 同心类变宽线按角色线宽，其余按单元线宽（直线族为调宽后的 w′）。内部桥不判。</summary>
    private static void CheckSolidFlow(List<Unit> units, int firstUnit, ExtrusionRole role, in InfillParameters p)
    {
        if (role == ExtrusionRole.InternalBridge)
        {
            return;
        }

        for (int i = firstUnit; i < units.Count; i++)
        {
            long w = units[i].Pattern is InfillPattern.Concentric or InfillPattern.ConcentricInternal ? RoleWidth(p, role) : units[i].Width;
            if (w < p.LayerHeightNm)
            {
                throw new SolidFlowWidthException(role, w, p.LayerHeightNm);
            }
        }
    }

    /// <summary>monotonic / monotonicline 一个岛、一个角色的路径作一条预排序链：次序即串链次序，成员均可反向（整链反序后仍单调）。</summary>
    private static void AddMonotonicChain(List<Unit> units, List<Point2[]> paths, int island, int rank, ExtrusionRole role, long width, InfillPattern pattern, CrossSection section)
    {
        if (paths.Count == 0)
        {
            return;
        }

        units.Add(new Unit
        {
            Island = island,
            RoleRank = rank,
            Paths = paths,
            IsChain = true,
            ChainReversible = true,
            Role = role,
            Width = width,
            Pattern = pattern,
            Section = section,
        });
    }

    /// <summary>全部环一次简化；resolution = 0 时不调用。</summary>
    internal static List<Point2[]> SimplifiedRings(PolygonSet c, long resolutionNm, CancellationToken ct) => Simplified(InfillGeometry.Rings(c), resolutionNm, ct);

    private static List<Point2[]> Simplified(List<Point2[]> rings, long resolutionNm, CancellationToken ct)
    {
        if (resolutionNm <= 0 || rings.Count == 0)
        {
            return rings;
        }

        var elements = new List<SimplifyElement>(rings.Count);
        foreach (Point2[] r in rings)
        {
            elements.Add(SimplifyElement.Ring(r));
        }

        SimplifyResult res = PolylineSimplifier.Simplify(elements, resolutionNm, null, ct);
        return [.. res.Elements];
    }

    /// <summary>列表次序与链号。非厚桥（外部桥、内部桥的圆角矩形截面）在原版保持线距的两支（截面变大、缩成圆截面）中，
    /// 线宽与截面高按 <paramref name="bridgeFlow"/> 换算，线位已按未换算的线宽求好〔照 Lix Flow.cpp〕；线距随线宽重求的一支已由
    /// InfillConfig 直接给出新线宽，这里不再换。</summary>
    private static List<InfillPath> Assemble(List<Unit> units, double internalFlat = 1, double externalFlat = 1, long layerHeightNm = 0)
    {
        Unit[] arr = [.. units];
        StableSort.Sort(arr, Comparer<Unit>.Create(static (a, b) =>
        {
            int c = a.Island.CompareTo(b.Island);
            if (c != 0)
            {
                return c;
            }

            c = a.RoleRank.CompareTo(b.RoleRank);
            if (c != 0)
            {
                return c;
            }

            c = a.Height.CompareTo(b.Height); // 合并面（厚度大）排在同角色本层面之后；缺省全为 0，次序不变
            if (c != 0)
            {
                return c;
            }

            c = a.Paths[0][0].CompareTo(b.Paths[0][0]);
            return c != 0 ? c : CompareSequences(a.Paths, b.Paths);
        }));

        // 排序之后再换算，次序比较仍按原截面高。只换配置阶段未换算的一支（InfillParameters.InternalBridgeFlatRatio / ExternalBridgeFlatRatio）。
        if (internalFlat != 1 || externalFlat != 1)
        {
            foreach (Unit u in arr)
            {
                double r = u.Role switch
                {
                    ExtrusionRole.InternalBridge => internalFlat,
                    ExtrusionRole.Bridge => externalFlat,
                    _ => 1,
                };
                if (r != 1 && u.Section == CrossSection.RoundedRectangle)
                {
                    long h = u.Height > 0 ? u.Height : layerHeightNm;
                    (long w, long nh, bool respaced) = Paths.BridgeFlow.FlatNm(u.Width, h, r);
                    if (!respaced)
                    {
                        u.Width = w;
                        u.Height = nh == h ? u.Height : nh;
                    }
                }
            }
        }

        var result = new List<InfillPath>();
        int chain = 0;
        foreach (Unit u in arr)
        {
            if (u.IsChain)
            {
                for (int i = 0; i < u.Paths.Count; i++)
                {
                    result.Add(new InfillPath(u.Paths[i], false, u.Width, u.Role, u.Island, false, chain, i, u.ChainReversible, u.Pattern, u.Section)
                    {
                        HeightNm = u.Height,
                        Collection = u.Collection,
                        CollectionIndex = u.Collection < 0 ? -1 : u.CollectionIndex + i,
                        CollectionNoSort = u.NoSort,
                        BridgeAngleDeg = u.BridgeAngleDeg,
                    });
                }

                chain++;
            }
            else
            {
                result.Add(new InfillPath(u.Paths[0], u.Closed, u.Width, u.Role, u.Island, !u.Closed, -1, -1, false, u.Pattern, u.Section)
                {
                    HeightNm = u.Height,
                    Collection = u.Collection,
                    CollectionIndex = u.CollectionIndex,
                    CollectionNoSort = u.NoSort,
                    BridgeAngleDeg = u.BridgeAngleDeg,
                });
            }
        }

        return result;
    }

    private static int CompareSequences(List<Point2[]> a, List<Point2[]> b)
    {
        int ia = 0, ja = 0, ib = 0, jb = 0;
        while (true)
        {
            bool ea = ia >= a.Count;
            bool eb = ib >= b.Count;
            if (ea || eb)
            {
                return ea == eb ? 0 : (ea ? -1 : 1);
            }

            int c = a[ia][ja].CompareTo(b[ib][jb]);
            if (c != 0)
            {
                return c;
            }

            if (++ja == a[ia].Length)
            {
                ia++;
                ja = 0;
            }

            if (++jb == b[ib].Length)
            {
                ib++;
                jb = 0;
            }
        }
    }
}

/// <summary>实心块出线的流量线宽小于层厚（原版 <c>Flow::with_spacing</c> 报错）；P5 按区域转为 <c>INFILL_WIDTH</c>。</summary>
internal sealed class SolidFlowWidthException(ExtrusionRole role, long widthNm, long heightNm)
    : Exception("solid infill flow width " + widthNm + " nm below layer thickness " + heightNm + " nm (" + role + ")")
{
    public long WidthNm { get; } = widthNm;

    public long HeightNm { get; } = heightNm;
}
