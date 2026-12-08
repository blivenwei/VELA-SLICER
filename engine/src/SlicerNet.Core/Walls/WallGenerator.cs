using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Config;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Walls;

/// <summary>单个区域的经典墙计算。纯函数：不依赖流水线、不读其他层的 P5 结果。</summary>
public static class WallGenerator
{
    /// <summary>墙线相关偏置的固定圆弧容差（nm）。</summary>
    public const long ArcToleranceNm = 1000;

    /// <summary>悬垂判定的外扩量 τ（nm）。</summary>
    public const long OverhangTauNm = 100;

    /// <summary>偏置量上限（d_k 超过即视为该圈及更内各圈为空）。</summary>
    public const long MaxOffsetNm = 1L << 30;

    /// <summary>
    /// 第 k 圈（k ≥ 2）墙中心线的可行区 F_k〔Lix `PerimeterGenerator.cpp`：<c>offset2_ex(last, −(distance + min_spacing/2 − 1), min_spacing/2 −
    /// 1)</c>，<c>last</c> 为上一圈的 offsets〕：
    /// F_k = (L ⊖ (d_k − d_{k−1} + m_k)) ⊕ m_k，miter 限 3；L 为上一圈的 F_{k−1}，有顶面拆分时第 2 圈取 F₁ 中拆分岛换为非顶面区 A 之后的集合。
    /// m_k = min_spacing/2 − 1（半 nm 不取整，两步量按 binary64 求值后转 float）。d_k 超出偏置上限或任一步为空时返回空集。第 1 圈见 <see cref="FirstWall"/>。
    /// </summary>
    private static PolygonSet Feasible(int k, in WallParameters p, PolygonSet fPrev, in OffsetOptions oo, TopSplit? split = null)
    {
        if (k < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(k), "the first wall is built by FirstWall (S-WAL-000 3.4.1)");
        }

        long dk = WallSpacing.CenterDistanceNm(k, p.OuterWidthNm, p.InnerWidthNm, p.LayerHeightNm, p.PreciseOuterWall);
        if (dk > MaxOffsetNm)
        {
            return PolygonSet.Empty;
        }

        PolygonSet last = k == 2 && split is not null ? split.FirstForGaps : fPrev;
        return FeasibleFrom(k, dk, p, last);
    }

    private static PolygonSet FeasibleFrom(int k, long dk, in WallParameters p, PolygonSet last)
    {
        if (last.Count == 0)
        {
            return PolygonSet.Empty;
        }

        // 照原版 Clipper1 offset2_ex，两步量按 binary64 求值后转 float（半 nm 不取整）。
        long dist = dk - WallSpacing.CenterDistanceNm(k - 1, p.OuterWidthNm, p.InnerWidthNm, p.LayerHeightNm, p.PreciseOuterWall);
        double half = (WallSpacing.MinSpacingNm(k, p.OuterWidthNm, p.InnerWidthNm, p.LayerHeightNm) / 2.0) - 1.0;
        return Support.ClassicGeo.Offset2Ex(last, -(float)(dist + half), (float)half);
    }

    /// <summary>
    /// 逐岛求 F_k（k ≥ 2）〔官方 2.4.1 `PerimeterGenerator.cpp`：<c>offset2_ex(last, …)</c> 只作用于本面的 last〕：岛 i 的 last 为上一圈归属岛 i 的各块
    /// （第 2 圈有顶面拆分且本岛拆分时为本岛的非顶面区 A，<see cref="TopSplit.AOf"/>），各岛分别偏置后按岛序拼接。只在整区域简化把面并在一起时用（<see cref="SurfaceParts"/> 非 null），否则走
    /// <see cref="Feasible"/>。
    /// </summary>
    private static (PolygonSet Set, int[] Owners) FeasibleByIsland(int k, in WallParameters p, PolygonSet fPrev, int[] prevOwners, int islandCount, TopSplit? split)
    {
        if (k < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(k), "the first wall is built by FirstWall (S-WAL-000 3.4.1)");
        }

        long dk = WallSpacing.CenterDistanceNm(k, p.OuterWidthNm, p.InnerWidthNm, p.LayerHeightNm, p.PreciseOuterWall);
        if (dk > MaxOffsetNm)
        {
            return (PolygonSet.Empty, []);
        }

        var polys = new List<Polygon>();
        var own = new List<int>();
        for (int i = 0; i < islandCount; i++)
        {
            PolygonSet last;
            if (k == 2 && split is not null && split.Split[i])
            {
                last = split.AOf(i);
            }
            else
            {
                var mine = new List<Polygon>();
                for (int j = 0; j < fPrev.Count; j++)
                {
                    if (prevOwners[j] == i)
                    {
                        mine.Add(fPrev[j]);
                    }
                }

                if (mine.Count == 0)
                {
                    continue;
                }

                last = PolygonSet.Create(mine);
            }

            PolygonSet fi = FeasibleFrom(k, dk, p, last);
            for (int j = 0; j < fi.Count; j++)
            {
                polys.Add(fi[j]);
                own.Add(i);
            }
        }

        return polys.Count == 0 ? (PolygonSet.Empty, []) : (PolygonSet.CreateRaw([.. polys]), [.. own]);
    }

    /// <summary>首圈（外墙）可行区按岛分两类：<see cref="Normal"/> = 非窄岛的 E ⊖ d₁（不做开运算），按 w₁ 出线；<see cref="Narrow"/> = 窄岛的 E ⊖ r(w_s/2)，按 w_s 出线，窄岛只有这一圈。</summary>
    internal readonly record struct FirstWallParts(PolygonSet Normal, PolygonSet Narrow, long NarrowWidthNm)
    {
        /// <summary>两类之并（两类分属不同的岛，互不相交）。</summary>
        public PolygonSet All(in RegionOptions ro) => Narrow.Count == 0 ? Normal
            : Normal.Count == 0 ? Narrow
            : RegionOps.Union(RingInput.FromRings([.. RingsOf(Normal), .. RingsOf(Narrow)]), FillRule.NonZero, ro with { AssumeCanonical = false }); // 多集合求并不声明规范
    }

    /// <summary>
    /// 首圈可行区。逐岛判窄岛：(i) E ⊖ r((w₁ + m_s)/2) 为空，(ii) 2·area(E) &lt; 2·(w₁ + m_s)·10 mm，m_s = ⌊0.78·s₁⌋；两条都满足为窄岛。没有窄岛时与整区域 R ⊖ d₁ 一次偏置相同。
    /// 墙线生成、支撑可落面（<see cref="FirstWallFeasible"/>、<see cref="WallFootprint.FirstWallFootprint"/>）共用本函数，不得另算。
    /// </summary>
    private static FirstWallParts FirstWall(PolygonSet r, in WallParameters p, in OffsetOptions oo)
    {
        long d1 = WallSpacing.CenterDistanceNm(1, p.OuterWidthNm, p.InnerWidthNm, p.LayerHeightNm);
        long ws = WallSpacing.NarrowOuterWidthNm(p.OuterWidthNm, p.LayerHeightNm);
        if (r.Count == 0 || d1 > MaxOffsetNm)
        {
            return new FirstWallParts(PolygonSet.Empty, PolygonSet.Empty, ws);
        }

        long s1 = WallSpacing.OuterSpacingNm(p.OuterWidthNm, p.LayerHeightNm);
        if (p.DetectThinWall)
        {
            // 细墙检测〔Lix `PerimeterGenerator.cpp`〕：不分窄岛，F₁ = (E ⊖ (w₁/2 + m)) ⊕ m，m = ext_min_spacing/2 − 1，ext_min_spacing = ⌊0.6·s₁⌋。
            // 照原版 Clipper1 offset2_ex，两步量按 binary64 求值后转 float。
            double ems = (long)((Int128)s1 * 6 / 10);
            PolygonSet f1 = Support.ClassicGeo.Offset2Ex(r, -(float)((p.OuterWidthNm / 2.0) + (ems / 2.0) - 1), (float)((ems / 2.0) - 1));
            return new FirstWallParts(f1, PolygonSet.Empty, ws);
        }

        long ms = WallSpacing.NarrowMarginNm(s1);
        Int128 areaLimit2 = 2 * ((Int128)p.OuterWidthNm + ms) * WallSpacing.NarrowLengthNm;
        bool[]? narrow = null;
        for (int i = 0; i < r.Count; i++)
        {
            if (r[i].Area2() >= areaLimit2)
            {
                continue;
            }

            if (Support.ClassicGeo.OffsetEx(PolygonSet.Create([r[i]]), -(float)((p.OuterWidthNm / 2.0) + (ms / 2.0))).Count == 0)
            {
                narrow ??= new bool[r.Count];
                narrow[i] = true;
            }
        }

        if (narrow is null)
        {
            return new FirstWallParts(Support.ClassicGeo.OffsetEx(r, -(float)(p.OuterWidthNm / 2.0)), PolygonSet.Empty, ws);
        }

        var wide = new List<Polygon>();
        var thin = new List<Polygon>();
        for (int i = 0; i < r.Count; i++)
        {
            (narrow[i] ? thin : wide).Add(r[i]);
        }

        // 首圈照原版 Clipper1 offset_ex，偏置量 float(w/2.)（半 nm 不取整）。
        PolygonSet normal = wide.Count == 0 ? PolygonSet.Empty : Support.ClassicGeo.OffsetEx(PolygonSet.Create(wide), -(float)(p.OuterWidthNm / 2.0));
        PolygonSet small = Support.ClassicGeo.OffsetEx(PolygonSet.Create(thin), -(float)(ws / 2.0));
        return new FirstWallParts(normal, small, ws);
    }

    /// <summary>
    /// 细墙线〔Lix `PerimeterGenerator.cpp`、`VariableWidth.cpp`〕：T = opening(R′ − (F₁ ⊕ (w₁/2 + 10 nm)), ⌊min_width/2⌋)，min_width = ⌊d/3⌋（d 为本组喷嘴直径）；
    /// T 的每个多边形取中轴（最小宽 min_width、最大宽 w₁ + 外墙间距 d₂ − d₁），按外墙变宽出线（线宽分段容差 0.05 mm，不去重）。整条首尾相接的成一个闭合细墙环
    /// （原版 ExtrusionLoop；<see cref="WallLoop.ThinWall"/>），否则每段各成一条墙线。岛归属按首段中点（<see cref="IslandOwner.TryOf"/>，落不进任何岛的丢弃）。
    /// </summary>
    /// <remarks><paramref name="fixedIsland"/> ≥ 0：逐面调用时各线直接归该岛，不按点反查。</remarks>
    private static List<WallLine> ThinWallLines(PolygonSet rs, PolygonSet f1, IslandOwner islandOf, in WallParameters p, in OffsetOptions oo, in RegionOptions ro, List<WallLoop> thinLoops, CancellationToken ct, int fixedIsland = -1, UnsupportedWalls.Geometry? pre = null, Func<Point2, int>? surfaceOf = null)
    {
        var result = new List<WallLine>();
        if (rs.Count == 0)
        {
            return result;
        }

        PolygonSet covered = f1.Count == 0 ? PolygonSet.Empty : RegionOps.Offset(RingInput.FromSet(f1), HalfOf(p.OuterWidthNm) + 10, oo);
        PolygonSet rest = covered.Count == 0 ? rs : RegionOps.Difference(RingInput.FromSet(rs), FillRule.NonZero, RingInput.FromSet(covered), FillRule.NonZero, ro);
        if (rest.Count == 0)
        {
            return result;
        }

        long minWidth = p.NozzleNm / 3;
        long half = minWidth / 2;
        if (half > 0)
        {
            rest = RegionOps.Offset(RingInput.FromSet(rest), -half, oo);
            rest = rest.Count == 0 ? rest : RegionOps.Offset(RingInput.FromSet(rest), half, oo);
        }

        long d1 = WallSpacing.CenterDistanceNm(1, p.OuterWidthNm, p.InnerWidthNm, p.LayerHeightNm);
        long d2 = WallSpacing.CenterDistanceNm(2, p.OuterWidthNm, p.InnerWidthNm, p.LayerHeightNm, p.PreciseOuterWall);
        double maxWidth = p.OuterWidthNm + (d2 - d1);
        for (int q = 0; q < rest.Count; q++)
        {
            ct.ThrowIfCancellationRequested();
            foreach (Geo.SegmentVoronoi.ThickPolyline medial in Geo.SegmentVoronoi.MedialAxis.Compute(rest[q], minWidth, maxWidth, ct, p.FrameOrigin))
            {
                int thinSurface = surfaceOf is null || medial.Points.Length == 0 ? -1 : surfaceOf(medial.Points[0]); // 面归属在绒毛皮变形之前定
                Geo.SegmentVoronoi.ThickPolyline tp = FuzzThin(medial, p.Fuzzy); // 细墙线亦加绒毛〔Lix PerimeterGenerator.cpp〕
                List<Infill.GapFillLine> pieces = Infill.GapFill.VariableWidth([tp], p.LayerHeightNm, gapFill: false);
                if (pieces.Count == 0)
                {
                    continue;
                }

                // 悬空墙最后打印的锚按简化之前的几何：先复制各段点列，下面按同一分支规则对应到输出实体。
                Point2[][]? prePts = pre is null ? null : pieces.ConvertAll(static g => (Point2[])g.Points.Clone()).ToArray();
                int loopsBefore = thinLoops.Count, linesBefore = result.Count;
                void Record(object entity, Point2[] polyline)
                {
                    pre!.Add(entity, thinSurface, [polyline]);
                }

                if (!p.ArcFitting)
                {
                    SimplifyPieces(pieces, p.ResolutionNm);
                }

                if (pieces.Count == 1 && pieces[0].Closed)
                {
                    // 只有一段的闭合环（线宽未分段，Emit 已去掉重复末点）原版也是 ExtrusionLoop〔Lix VariableWidth.cpp〕：整环一个线宽，含回到首点的末段。
                    var widths = new long[pieces[0].Points.Length];
                    Array.Fill(widths, pieces[0].WidthNm);
                    AddThinLoop(thinLoops, pieces[0].Points, widths, islandOf, p, fixedIsland);
                    if (prePts is not null && thinLoops.Count > loopsBefore)
                    {
                        Record(thinLoops[^1], UnsupportedWalls.Closed(prePts[0]));
                    }

                    continue;
                }

                if (pieces[0].Points[0] == pieces[^1].Points[^1] && (pieces.Count > 1 || pieces[0].Points.Length > 2))
                {
                    var pts = new List<Point2> { pieces[0].Points[0] };
                    var widths = new List<long>();
                    foreach (Infill.GapFillLine g in pieces)
                    {
                        for (int k = 1; k < g.Points.Length; k++)
                        {
                            pts.Add(g.Points[k]);
                            widths.Add(g.WidthNm);
                        }
                    }

                    if (pts.Count >= 4)
                    {
                        AddThinLoop(thinLoops, pts.GetRange(0, pts.Count - 1).ToArray(), [.. widths], islandOf, p, fixedIsland);
                    }
                    else
                    {
                        AddThin(result, [.. pts], [.. widths], islandOf, fixedIsland);
                    }

                    if (prePts is not null)
                    {
                        // 首尾相接的各段串成一条（首点相同，末点回到首点）。
                        var chain = new List<Point2> { prePts[0][0] };
                        foreach (Point2[] seg in prePts)
                        {
                            chain.AddRange(seg.AsSpan(1).ToArray());
                        }

                        if (thinLoops.Count > loopsBefore)
                        {
                            Record(thinLoops[^1], [.. chain]);
                        }
                        else if (result.Count > linesBefore)
                        {
                            Record(result[^1], [.. chain]);
                        }
                    }

                    continue;
                }

                for (int gi = 0; gi < pieces.Count; gi++)
                {
                    Infill.GapFillLine g = pieces[gi];
                    var widths = new long[g.Points.Length - 1];
                    Array.Fill(widths, g.WidthNm);
                    int before = result.Count;
                    AddThin(result, g.Points, widths, islandOf, fixedIsland);
                    if (prePts is not null && result.Count > before)
                    {
                        Record(result[^1], prePts[gi]);
                    }
                }
            }
        }

        return result;
    }

    /// <summary>细墙路径的出线后简化〔Lix `LayerRegion.cpp`
    /// simplify_entity_collection〕：逐段（每段一个线宽）Douglas–Peucker，两端保留；只有一段的闭合环按补回首点的折线简化后再去掉末点。开圆弧拟合时原版改为拟合并简化，这里不做。</summary>
    private static void SimplifyPieces(List<Infill.GapFillLine> pieces, long toleranceNm)
    {
        for (int i = 0; i < pieces.Count; i++)
        {
            Infill.GapFillLine g = pieces[i];
            if (g.Closed)
            {
                Point2[] closed = [.. g.Points, g.Points[0]];
                Point2[] kept = Paths.PathSimplification.Open(closed, toleranceNm);
                if (kept.Length >= 4)
                {
                    pieces[i] = g with { Points = kept[..^1] };
                }
            }
            else
            {
                pieces[i] = g with { Points = Paths.PathSimplification.Open(g.Points, toleranceNm) };
            }
        }
    }

    /// <summary>悬空墙最后打印的面号：点所在的生墙面——整区域简化并面时为 <paramref name="parts"/> 的下标，否则为 <paramref name="surfaces"/>（沉孔桥改写后的
    /// R′）中含该点的多边形下标；都不含时归一个兜底面。</summary>
    private static Func<Point2, int> SurfaceIndexer(PolygonSet[]? parts, PolygonSet surfaces)
    {
        static bool In(Polygon poly, Point2 pt)
        {
            if (Predicates.PointInRing(pt, poly.Outer, FillRule.NonZero) == Containment.Outside)
            {
                return false;
            }

            for (int h = 0; h < poly.HoleCount; h++)
            {
                if (Predicates.PointInRing(pt, poly.Hole(h), FillRule.NonZero) == Containment.Inside)
                {
                    return false;
                }
            }

            return true;
        }

        if (parts is not null)
        {
            return pt =>
            {
                for (int k = 0; k < parts.Length; k++)
                {
                    for (int j = 0; j < parts[k].Count; j++)
                    {
                        if (In(parts[k][j], pt))
                        {
                            return k;
                        }
                    }
                }

                return parts.Length;
            };
        }

        return pt =>
        {
            for (int j = 0; j < surfaces.Count; j++)
            {
                if (In(surfaces[j], pt))
                {
                    return j;
                }
            }

            return surfaces.Count;
        };
    }

    private static void AddThin(List<WallLine> into, Point2[] points, long[] widths, IslandOwner islandOf, int fixedIsland = -1)
    {
        if (points.Length < 2)
        {
            return;
        }

        // 中轴端点延伸到边界上（原版 medial_axis 的端点延伸），按首段中点归岛。
        int island = fixedIsland >= 0 ? fixedIsland : islandOf.TryOf(new Point2(points[0].X + ((points[1].X - points[0].X) / 2), points[0].Y + ((points[1].Y - points[0].Y) / 2)));
        if (island >= 0)
        {
            into.Add(new WallLine(points, widths, 1, island) { ThinWall = true });
        }
    }

    /// <summary>闭合细墙环：环为中轴点列去掉重复的末点，第 i 段线宽为 <paramref name="widths"/>[i]（末段回到首点）；暂定接缝取首点（原版环首点），按接缝间隙缩短。</summary>
    private static void AddThinLoop(List<WallLoop> into, Point2[] ring, long[] widths, IslandOwner islandOf, in WallParameters p, int fixedIsland = -1)
    {
        int island = fixedIsland >= 0 ? fixedIsland : islandOf.TryOf(new Point2(ring[0].X + ((ring[1].X - ring[0].X) / 2), ring[0].Y + ((ring[1].Y - ring[0].Y) / 2)));
        if (island < 0)
        {
            return;
        }

        int printEndIndex = SeamGap.PrintEnd(ring, 0, p.SeamGapNm, out Point2 printEnd);
        into.Add(new WallLoop(ring, 0, p.OuterWidthNm, 1, LoopKind.Contour, island, printEndIndex < 0 ? 0 : p.SeamGapNm, printEndIndex, printEnd) { SegmentWidths = widths, ThinWall = true });
    }

    /// <summary>螺旋层的首圈〔Lix `PerimeterGenerator.cpp`〕：正常宽度的块多于一块时只留外轮廓面积最大的一块，窄岛块清空；没有正常宽度的块时，窄岛块只留最大的一块。</summary>
    private static FirstWallParts SpiralFirst(FirstWallParts first)
    {
        static PolygonSet Largest(PolygonSet set)
        {
            if (set.Count <= 1)
            {
                return set;
            }

            int best = 0;
            Int128 bestArea = Int128.Abs(Predicates.SignedArea2(set[0].Outer));
            for (int i = 1; i < set.Count; i++)
            {
                Int128 a = Int128.Abs(Predicates.SignedArea2(set[i].Outer));
                if (a > bestArea)
                {
                    best = i;
                    bestArea = a;
                }
            }

            return PolygonSet.Create([set[best]]);
        }

        return first.Normal.Count > 0
            ? first with { Normal = Largest(first.Normal), Narrow = PolygonSet.Empty }
            : first with { Narrow = Largest(first.Narrow) };
    }

    /// <summary>首圈两类可行区（<see cref="FirstWall"/>），供支撑可落面按各自线宽取覆盖带（<see cref="WallFootprint.FirstWallFootprint"/>）。</summary>
    internal static FirstWallParts FirstWallSplit(PolygonSet region, in WallParameters p, GeoWorkspace? workspace, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(region);
        var ro = new RegionOptions { AssumeCanonical = true, Workspace = workspace, CancellationToken = ct };
        var oo = new OffsetOptions { Join = JoinKind.Miter, MiterLimit = 3.0, Region = ro }; // 与 Compute 同一偏置选项（miter 限 3）
        // 与 Compute 同一 R′、同一 F₁（没有沉孔桥改写时）：整区域简化把面并在一起时逐面出外墙。
        PolygonSet[]? parts = SurfaceParts(region, p.SurfaceResolutionNm, ro, ct);
        return parts is null ? FirstWall(SimplifiedRegion(region, p.SurfaceResolutionNm, ro, ct), p, oo) : FirstWallOf(parts, p, oo, null);
    }

    /// <summary>
    /// 逐面简化〔官方 2.4.1 `PerimeterGenerator.cpp` process_classic：逐面 <c>union_ex(surface.expolygon.simplify_p(…))</c>，此后各圈偏置只作用于本面〕。
    /// <paramref name="surfaces"/> 的每个多边形是一个面。整区域一次简化求并（<see cref="SimplifiedRegion"/>）把两个及以上的面并成一个多边形时，返回各面单独简化的 Rᵢ′（下标同面）；
    /// 没有合并时返回 null，调用方照旧用整区域的 R′。判法：Douglas–Peucker 只删点，Rᵢ′ 在面 i 外轮廓的包围盒内，包围盒不相交不相接的面不会合并；
    /// 候选面逐面简化后再求一次并，多边形数少于各 Rᵢ′ 多边形数之和即有合并。只在一点相接、求并后仍是两个多边形的不算合并。
    /// </summary>
    internal static PolygonSet[]? SurfaceParts(PolygonSet surfaces, long resolutionNm, in RegionOptions ro, CancellationToken ct)
    {
        int n = surfaces.Count;
        if (resolutionNm <= 0 || n < 2)
        {
            return null; // 不简化时 R′ 即各面本身，互不合并
        }

        var boxes = new BoundingBox2[n];
        var byMinX = new int[n];
        for (int i = 0; i < n; i++)
        {
            boxes[i] = BoundingBox2.Of(surfaces[i].Outer);
            byMinX[i] = i;
        }

        StableSort.SortBy<int, long>(byMinX, i => boxes[i].Min.X);
        var candidate = new bool[n];
        bool any = false;
        var active = new List<int>();
        foreach (int i in byMinX)
        {
            ct.ThrowIfCancellationRequested();
            BoundingBox2 bi = boxes[i];
            active.RemoveAll(j => boxes[j].Max.X < bi.Min.X);
            foreach (int j in active)
            {
                if (boxes[j].Max.Y >= bi.Min.Y && bi.Max.Y >= boxes[j].Min.Y)
                {
                    candidate[i] = candidate[j] = any = true;
                }
            }

            active.Add(i);
        }

        if (!any)
        {
            return null;
        }

        var parts = new PolygonSet[n];
        var rings = new List<Point2[]>();
        int sum = 0;
        for (int i = 0; i < n; i++)
        {
            if (candidate[i])
            {
                parts[i] = SimplifiedRegion(PolygonSet.CreateRaw([surfaces[i]]), resolutionNm, ro, ct); // 环原样（不重新规范化），首点与 DP 结果同整区域调用
                sum += parts[i].Count;
                rings.AddRange(RingsOf(parts[i]));
            }
        }

        if (UnionRings(rings, ro).Count == sum)
        {
            return null;
        }

        for (int i = 0; i < n; i++)
        {
            parts[i] ??= SimplifiedRegion(PolygonSet.CreateRaw([surfaces[i]]), resolutionNm, ro, ct);
        }

        return parts;
    }

    private static int[] IdentityMap(int n)
    {
        var map = new int[n];
        for (int i = 0; i < n; i++)
        {
            map[i] = i;
        }

        return map;
    }

    private static int[] Map(int[] index, int[] map)
    {
        var result = new int[index.Length];
        for (int j = 0; j < index.Length; j++)
        {
            result[j] = map[index[j]];
        }

        return result;
    }

    /// <summary>沉孔桥改写后墙面各块所在的岛：按未简化的原几何求与各岛的交叠面积，取最大者；与任何岛都不交叠时为 −1（调用方改按接缝顶点归属）。只在整区域简化并岛、又有沉孔桥改写时调用。</summary>
    internal static int[] SurfaceIslands(PolygonSet rw, PolygonSet r, BoundingBox2[] islandBoxes, in RegionOptions ro)
    {
        var map = new int[rw.Count];
        RegionOptions loose = ro with { AssumeCanonical = false };
        for (int s = 0; s < rw.Count; s++)
        {
            BoundingBox2 b = BoundingBox2.Of(rw[s].Outer);
            int best = -1;
            Int128 bestArea = Int128.Zero;
            for (int i = 0; i < r.Count; i++)
            {
                BoundingBox2 c = islandBoxes[i];
                if (b.Max.X < c.Min.X || c.Max.X < b.Min.X || b.Max.Y < c.Min.Y || c.Max.Y < b.Min.Y)
                {
                    continue;
                }

                Int128 area = RegionOps.Intersection(RingInput.FromSet(PolygonSet.CreateRaw([rw[s]])), FillRule.NonZero, RingInput.FromSet(PolygonSet.CreateRaw([r[i]])), FillRule.NonZero, loose).Area2();
                if (area > bestArea)
                {
                    bestArea = area;
                    best = i;
                }
            }

            map[s] = best;
        }

        return map;
    }

    /// <summary>与 <see cref="SimplifiedRegion"/> 同一求并（库直调后端为原版 simplify_polygons + union_ex）。</summary>
    private static PolygonSet UnionRings(List<Point2[]> rings, in RegionOptions ro) =>
        rings.Count == 0 ? PolygonSet.Empty
        : GeoBackendSelection.IsLibrary
            ? Support.ClassicGeo.SimplifyPolygonsUnionEx(rings)
            : RegionOps.Union(RingInput.FromRings(rings), FillRule.NonZero, ro with { AssumeCanonical = false });

    /// <summary>逐面的首圈可行区〔官方 2.4.1 `PerimeterGenerator.cpp`：第 0 圈只作用于本面的 last〕：各面的 Rᵢ′ 各自 <see cref="FirstWall"/>，结果按面序拼接。各面的 F₁ᵢ 相距至少
    /// 2(w₁/2 − r_s)，互不相交。<paramref name="each"/> 非空时按面序收下各面的结果。</summary>
    private static FirstWallParts FirstWallOf(PolygonSet[] parts, in WallParameters p, in OffsetOptions oo, List<FirstWallParts>? each) =>
        FirstWallOf(parts, p, oo, each, out _, out _);

    /// <summary>同上，另给出 <c>Normal</c>、<c>Narrow</c> 各块来自的面。</summary>
    private static FirstWallParts FirstWallOf(PolygonSet[] parts, in WallParameters p, in OffsetOptions oo, List<FirstWallParts>? each, out int[] normalSurface, out int[] narrowSurface)
    {
        var normal = new List<Polygon>();
        var narrow = new List<Polygon>();
        var normalOf = new List<int>();
        var narrowOf = new List<int>();
        long ws = WallSpacing.NarrowOuterWidthNm(p.OuterWidthNm, p.LayerHeightNm);
        for (int i = 0; i < parts.Length; i++)
        {
            FirstWallParts f = FirstWall(parts[i], p, oo);
            each?.Add(f);
            for (int j = 0; j < f.Normal.Count; j++)
            {
                normal.Add(f.Normal[j]);
                normalOf.Add(i);
            }

            for (int j = 0; j < f.Narrow.Count; j++)
            {
                narrow.Add(f.Narrow[j]);
                narrowOf.Add(i);
            }
        }

        normalSurface = [.. normalOf];
        narrowSurface = [.. narrowOf];
        // 保持拼接次序（各块的面即其下标），不经规范化重排。
        return new FirstWallParts(normal.Count == 0 ? PolygonSet.Empty : PolygonSet.CreateRaw([.. normal]), narrow.Count == 0 ? PolygonSet.Empty : PolygonSet.CreateRaw([.. narrow]), ws);
    }

    /// <summary>
    /// R′：各环自原版 Clipper 输出的首点起、首点补到末尾后按 <paramref name="resolutionNm"/> 做 Douglas–Peucker（首点保留），不足 3 点的环丢弃，再按非零规则求并
    /// 〔Lix `ExPolygon.cpp` `simplify_p` 与 `simplify_polygons`〕。不用拓扑保持简化：两者删去的顶点不同，墙环顶点随之与原版不同。
    /// resolution 为 0 时为原区域。<c>enable_arc_fitting</c> = 1 时调用方传 0.2·resolution（<see cref="WallParameters.SurfaceResolutionNm"/>）。
    /// </summary>
    /// <remarks><paramref name="clipperOrdered"/>：输入各环已是原版 Clipper1 的输出次序，自环的首点简化；否则按 <see cref="ClipperFirst"/> 推算首点。</remarks>
    internal static PolygonSet SimplifiedRegion(PolygonSet r, long resolutionNm, in RegionOptions ro, CancellationToken ct, bool clipperOrdered = false)
    {
        if (resolutionNm <= 0 || r.Count == 0)
        {
            return r;
        }

        var rings = new List<Point2[]>();
        for (int i = 0; i < r.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            foreach (Point2[] ring in r[i].Rings())
            {
                // Douglas–Peucker 以首点为锚，首点不同保留的顶点就不同。原版 R 为 Clipper 布尔输出，自其首点起简化〔Lix ExPolygon.cpp simplify_p〕；首点见 ClipperFirst。
                int start = clipperOrdered ? 0 : ClipperFirst(ring);
                var closed = new Point2[ring.Length + 1];
                for (int v = 0; v <= ring.Length; v++)
                {
                    closed[v] = ring[(start + v) % ring.Length];
                }

                Point2[] dp = Infill.GyroidOptimized.DouglasPeucker(closed, resolutionNm);
                if (dp.Length >= 4)
                {
                    rings.Add(dp[..^1]);
                }
            }
        }

        // 库直调后端（缺省）照原版 simplify_polygons（Clipper1、StrictlySimple）再 union_ex：库直调的并不保证严格简单，细刺与重复顶点
        // 会留下自接触的环，其后的内缩偏置在环外留下碎块（岛外 126 µm 的外墙三角形，E-WAL-ISLAND）。精确后端的并输出规范形式（不自接触），照旧。
        return GeoBackendSelection.IsLibrary
            ? Support.ClassicGeo.SimplifyPolygonsUnionEx(rings)
            : RegionOps.Union(RingInput.FromRings(rings), FillRule.NonZero, ro with { AssumeCanonical = false });
    }

    /// <summary>首圈外墙中心线的可行区 F₁（窄岛与非窄岛之并），与 <see cref="Generate"/> 对同一区域给出的完全相同（同一函数 <see cref="FirstWall"/>）。悬空岛判据 (ii) 的集合 S 即此。</summary>
    public static PolygonSet FirstWallFeasible(PolygonSet region, in WallParameters p, GeoWorkspace? workspace, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(region);
        var ro = new RegionOptions { AssumeCanonical = true, Workspace = workspace, CancellationToken = ct };
        return FirstWallSplit(region, p, workspace, ct).All(ro);
    }

    /// <summary>计算一个区域的墙线。本区域含动态兜底项时抛 <see cref="PipelineFailureException"/>（<c>E-SUP-RUNTIME</c>），**不分运行模式**。流水线不走本方法：P5 阶段体用 <see
    /// cref="WallStage.RunUnit(SliceUnitResult, in AdjacentLayers, Func{LayerRegion, WallParameters}, GeoWorkspace?,
    /// CancellationToken)"/>，兜底项先判后报（<see cref="WallUnitResult.Fallbacks"/>）。</summary>
    public static RegionWalls Generate(LayerRegion region, in AdjacentLayers window, in WallParameters p, GeoWorkspace? workspace, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(region);
        RegionWalls r = Compute(region.Compensated, region.Uncompensated, window, p, workspace, ct);
        IReadOnlyList<PipelineFailureException> f = WallStage.DynamicFallbacks([(region.Descriptor, r, Int128.Zero)]);
        if (f.Count > 0)
        {
            throw f[0];
        }

        return r;
    }

    /// <summary>
    /// 悬垂反向〔Lix `PerimeterGenerator.cpp` `detect_steep_overhang`、`reorient_perimeters`〕：只在 <c>overhang_reverse</c> 为真且层号为奇数时。开
    /// <c>detect_overhang_wall</c> 时按岛判陡悬垂：
    /// 阈值 t（百分比相对该环线宽）&lt; 1e-4 mm 即陡；否则环在 U⁻ ⊕ (t − w/2)
    /// 之外有部分即陡；轮廓环与孔环各一个标志。未开检测时一律反向。反向的是该岛中对应类型的全部环；<c>overhang_reverse_internal_only</c> 时外墙环不反向。
    /// </summary>
    private static bool[] ReverseLoops(List<Point2[]> rings, List<(int K, LoopKind Kind, int Island)> meta, List<long> widths, int islandCount, in AdjacentLayers window, in WallParameters p, in RegionOptions ro)
    {
        var reverse = new bool[rings.Count];
        // 螺旋层不反向：原版写出时把螺旋层的轮廓统一成 wall_direction 走向〔Lix GCode.cpp〕，螺旋层没有孔。
        if (!p.OverhangReverse || p.LayerId % 2 != 1 || p.Spiral) // 原版 layer_id 含筏
        {
            return reverse;
        }

        var contour = new bool[islandCount];
        var hole = new bool[islandCount];
        if (!p.DetectOverhang)
        {
            Array.Fill(contour, true);
            Array.Fill(hole, true);
        }
        else
        {
            // 有绒毛皮时一律反向〔Lix `PerimeterGenerator.cpp`：overhangs_reverse 且 has_fuzzy_skin 时外轮廓按陡悬垂，再有 has_fuzzy_hole 时孔亦然〕。
            if (p.Fuzzy is { HasFuzzySkin: true } fz)
            {
                Array.Fill(contour, true);
                if (fz.HasFuzzyHole)
                {
                    Array.Fill(hole, true);
                }
            }

            var limits = new Dictionary<long, PolygonSet>();
            for (int e = 0; e < rings.Count; e++)
            {
                (int k, LoopKind kind, int island) = meta[e];
                bool[] flag = kind == LoopKind.Hole ? hole : contour;
                if (flag[island])
                {
                    continue;
                }

                long w = widths[e]; // 窄岛环取 w_s〔Lix `PerimeterGenerator.cpp` smaller_ext_perimeter_flow〕
                double threshold = p.ReverseThresholdPercent is double pct ? pct * w / 100.0 : p.ReverseThresholdNm;
                if (threshold < 100)
                {
                    flag[island] = true;
                    continue;
                }

                long off = (long)Math.Floor(threshold - (0.5 * w) + 0.5);
                if (!limits.TryGetValue(off, out PolygonSet? limit))
                {
                    limit = window.LowerUnion.Count == 0 ? PolygonSet.Empty
                        : RegionOps.Offset(RingInput.FromSet(window.LowerUnion), off, new OffsetOptions { Join = JoinKind.Miter, MiterLimit = 3.0, Region = ro });
                    limits.Add(off, limit);
                }

                Point2[] ring = rings[e];
                var closed = new Point2[ring.Length + 1];
                Array.Copy(ring, closed, ring.Length);
                closed[^1] = ring[0];
                PolylineSet outside = limit.Count == 0
                    ? new PolylineSet([closed])
                    : RegionOps.ClipPolylines(PolylineInput.FromLines([closed]), RingInput.FromSet(limit), FillRule.NonZero, ClipKeep.Outside, ro);
                for (int i = 0; i < outside.Count && !flag[island]; i++)
                {
                    ReadOnlySpan<Point2> seg = outside[i];
                    for (int j = 1; j < seg.Length; j++)
                    {
                        if (seg[j] != seg[j - 1])
                        {
                            flag[island] = true;
                            break;
                        }
                    }
                }
            }
        }

        for (int e = 0; e < rings.Count; e++)
        {
            (int k, LoopKind kind, int island) = meta[e];
            bool need = kind == LoopKind.Hole ? hole[island] : contour[island];
            reverse[e] = need && !(p.ReverseInternalOnly && k == 1 && HasSupportedSegment(rings[e], window, p));
        }

        return reverse;
    }

    /// <summary>墙方向〔Lix `PerimeterGenerator.cpp`：<c>(wall_direction == ccw) == (is_contour || reverse_thin_wall_hole)</c>
    /// 时逆时针，悬垂反向在其后再整环反向〕：<c>cw</c> 时全部环反向；岛内只有一个轮廓型环、一个孔型环（单墙孔）时孔型环与轮廓型环同向。结果与悬垂反向的标志异或。</summary>
    private static void ApplyDirection(bool[] reverse, List<(int K, LoopKind Kind, int Island)> meta, int islandCount, bool clockwise)
    {
        var contours = new int[islandCount];
        var holes = new int[islandCount];
        foreach ((_, LoopKind kind, int island) in meta)
        {
            if (kind == LoopKind.Hole)
            {
                holes[island]++;
            }
            else
            {
                contours[island]++;
            }
        }

        for (int e = 0; e < meta.Count; e++)
        {
            (_, LoopKind kind, int island) = meta[e];
            bool thinHole = kind == LoopKind.Hole && contours[island] == 1 && holes[island] == 1;
            reverse[e] ^= clockwise ^ thinHole;
        }
    }

    /// <summary>
    /// 外墙环是否还有不在 Overhang wall 段中的部分（原版"含外墙段"：整圈都是 Overhang wall 时不算外墙环，照样反向）。
    /// 未开检测时整圈都是外墙段。
    /// </summary>
    private static bool HasSupportedSegment(Point2[] ring, in AdjacentLayers window, in WallParameters p)
    {
        if (!p.DetectOverhang || window.OverhangLimit is not { } limit)
        {
            return true;
        }

        if (limit.IsEmpty)
        {
            return false;
        }

        (_, bool[]? flags, _) = OverhangWallSplit.Split(ring, limit);
        if (flags is null)
        {
            return true;
        }

        foreach (bool f in flags)
        {
            if (!f)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>O = R⁻ \ (U⁻ ⊕ τ) 的二倍面积；下一层为空时 O = R⁻。</summary>
    private static Int128 OverhangArea2(PolygonSet rUncomp, PolygonSet lowerGrown, in RegionOptions ro)
    {
        if (rUncomp.Count == 0)
        {
            return Int128.Zero;
        }

        PolygonSet o = lowerGrown.Count == 0
            ? rUncomp
            : RegionOps.Difference(RingInput.FromSet(rUncomp), FillRule.NonZero, RingInput.FromSet(lowerGrown), FillRule.NonZero, ro);
        return o.Area2();
    }

    /// <summary>同上，直接给出补偿后 / 未补偿区域（单元测试与基准用；不做 Worker 判定）。</summary>
    public static RegionWalls Generate(PolygonSet compensated, PolygonSet uncompensated, in AdjacentLayers window, in WallParameters p, GeoWorkspace? workspace, CancellationToken ct) =>
        Compute(compensated, uncompensated, window, p, workspace, ct);

    /// <summary>classic 墙的出墙岛序（<see cref="RegionWalls.IslandOrder"/>）〔Lix `ShortestPath.cpp` chain_expolygons：各面外轮廓包围盒中心 (min + max) /
    /// 2（整数截断），chain_points 无起点〕。</summary>
    private static List<int> ClassicIslandOrder(BoundingBox2[] boxes)
    {
        var centers = new Point2[boxes.Length];
        for (int i = 0; i < boxes.Length; i++)
        {
            centers[i] = new Point2((boxes[i].Min.X + boxes[i].Max.X) / 2, (boxes[i].Min.Y + boxes[i].Max.Y) / 2);
        }

        return Paths.ShortestPath.ChainPoints(centers);
    }

    /// <summary>只供测试：没有绒毛皮上下文时代替 <see cref="FuzzLoops"/> 改写墙环（与绒毛皮同一时机，悬空墙面归属之后），返回逐环是否改写。</summary>
    [ThreadStatic]
    internal static Func<List<Point2[]>, List<(int K, LoopKind Kind, int Island)>, bool[]?>? FuzzHookForTests;

    internal static RegionWalls Compute(
        PolygonSet r,
        PolygonSet rUncomp,
        in AdjacentLayers window,
        in WallParameters p,
        GeoWorkspace? ws,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(r);
        ArgumentNullException.ThrowIfNull(rUncomp);
        ArgumentNullException.ThrowIfNull(window.UpperUnion);
        ArgumentNullException.ThrowIfNull(window.LowerGrown);
        ArgumentOutOfRangeException.ThrowIfNegative(p.Loops);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(p.Loops, WallSpacing.MaxLoops);
        ArgumentOutOfRangeException.ThrowIfNegative(p.SeamGapNm);
        ArgumentOutOfRangeException.ThrowIfNegative(p.ResolutionNm);
        ct.ThrowIfCancellationRequested();
        if (p.Arachne is not null)
        {
            return Arachne.ArachneWalls.Compute(r, rUncomp, window, p, ws, ct); // wall_generator = arachne
        }

        var ro = new RegionOptions { AssumeCanonical = true, Workspace = ws, CancellationToken = ct };
        var oo = new OffsetOptions { Join = JoinKind.Miter, MiterLimit = 3.0, Region = ro }; // 全部墙线偏置 miter 限 3〔Lix ClipperUtils.hpp 缺省；PerimeterGenerator.cpp classic〕

        int islandCount = r.Count;
        var islandBoxes = new BoundingBox2[islandCount];
        for (int i = 0; i < islandCount; i++)
        {
            islandBoxes[i] = BoundingBox2.Of(r[i].Outer);
        }

        var islandOf = new IslandOwner(r, islandBoxes, p.SurfaceResolutionNm, ro, ct);

        // ---- 顶面单墙：按岛分类
        var neff = new int[islandCount];
        var topOne = new bool[islandCount];
        var topPartial = new List<TopPartialReport>();
        var splitCandidate = new bool[islandCount];
        ClassifyTop(r, islandBoxes, window.UpperUnion, window.HasUpperLayer, p, ro, neff, topOne, topPartial, splitCandidate);

        int kMax = 0;
        foreach (int n in neff)
        {
            kMax = Math.Max(kMax, n);
        }

        // ---- 沉孔桥：出墙之前改写墙面 R → R′（各块仍在原岛内），挖出部分按原岛交 P6。
        // 岛的划分、顶面单墙分类、环的岛归属仍按 R（R′ ⊂ R，F_k ⊂ R′）。
        PolygonSet rw = r;
        PolygonSet[]? counterboreFill = null;
        if (p.Counterbore != CounterboreMode.None && window.LowerXy.Count > 0 && islandCount > 0)
        {
            CounterboreBridging.Result cb = CounterboreBridging.Apply(r, window.LowerXy, p, ws, ct);
            if (cb.Changed)
            {
                rw = cb.Surface;
                counterboreFill = cb.Fill;
            }
        }

        // ---- F_k。第 1 圈：非窄岛 F₁ = E ⊖ d₁（不做开运算）进 fs[0] 并向内出各圈；窄岛 F₁ = E ⊖ r(w_s/2) 只出这一圈，按 w_s 出线，不进 fs（不出内墙、不找间隙、没有墙内边界）。
        // ---- 先简化区域：沉孔桥改写之后，区域全部岛按 resolution 一次简化得 R′，其后各圈偏置、窄岛判定、间隙与墙内边界都在 R′ 上做，墙环不再二次简化〔Lix `PerimeterGenerator.cpp`〕。
        // 岛的划分、顶面单墙分类仍按 R；环与间隙线的岛归属先按 R，落不进 R 的（简化把边界外移、resolution 大于约 d₁ 时）再按逐岛简化的 Rᵢ′（<see cref="IslandOwner"/>）。
        PolygonSet rs = SimplifiedRegion(rw, p.SurfaceResolutionNm, ro, ct);
        if (p.Loops == 0)
        {
            return NoWalls(r, rUncomp, rw, islandBoxes, counterboreFill, window, p, ro, ct);
        }

        // 整区域简化把相距不到 r_s 的面并在一起时逐面出外墙、逐岛出内墙〔官方 2.4.1 PerimeterGenerator.cpp〕；
        // 没有合并时 surfaceParts 为 null，照旧整区域（输出不变）。
        PolygonSet[]? surfaceParts = SurfaceParts(rw, p.SurfaceResolutionNm, ro, ct);

        // 悬空墙最后打印：开关为 1 时记各墙实体简化之前的几何与所属面（R′ 的块，并面时取 SurfaceParts 的面）。
        UnsupportedWalls.Geometry? deferPre = p.UnsupportedLast ? new UnsupportedWalls.Geometry() : null;
        Func<Point2, int>? deferSurface = deferPre is null ? null : SurfaceIndexer(surfaceParts, rw);
        List<FirstWallParts>? surfaceFirst = surfaceParts is null ? null : [];
        int[]? normalSurface = null;
        int[]? narrowSurface = null;
        FirstWallParts first = surfaceParts is null ? FirstWall(rs, p, oo) : FirstWallOf(surfaceParts, p, oo, surfaceFirst, out normalSurface, out narrowSurface);
        if (p.Spiral)
        {
            first = SpiralFirst(first); // 螺旋层外墙只留一块〔Lix PerimeterGenerator.cpp〕
            normalSurface = narrowSurface = null; // 只留一块后块与面不再一一对应，归属改按接缝顶点
        }

        // 逐面出墙时外墙各块的岛直接取其面所在的岛，不按接缝点反查：分辨率很大时简化可把外墙推进邻岛。改写后的块按原几何与各岛的交叠归属。
        int[]? firstOwners = null;
        int[]? narrowFixedOwners = null;
        int[]? islandOfSurface = surfaceParts is null ? null : ReferenceEquals(rw, r) ? IdentityMap(rw.Count) : SurfaceIslands(rw, r, islandBoxes, ro);
        if (normalSurface is not null && narrowSurface is not null)
        {
            firstOwners = Map(normalSurface, islandOfSurface!);
            narrowFixedOwners = Map(narrowSurface, islandOfSurface!);
        }

        // ---- 顶面单墙的部分顶面拆分：在外墙（F₁）求出之后、内墙之前做一次；F₁ 本身不变（悬空岛判据 (ii) 的 S 与下方材料不受影响）。
        TopSplit? split = TopSplit.Compute(r, islandOf, first.Normal, splitCandidate, window, p, ro, ct, firstOwners);

        // 顶面填充替代内墙〔Lix `PerimeterGenerator.cpp`〕：内墙照不拆分在整个区域上生成，收集环之后再删去越入顶面单墙区的内墙。
        bool replaceInner = split is not null && p.TopFillReplacesInnerWalls;
        TopSplit? innerSplit = replaceInner ? null : split;
        var fs = new List<PolygonSet>();
        var owners = new List<int[]>();
        var seams = new List<int[]>(); // 每个 F_k 多边形外轮廓的接缝下标
        PolygonSet? fPrev = null;
        for (int k = 1; k <= kMax; k++)
        {
            ct.ThrowIfCancellationRequested();
            int[]? fixedOwners = k == 1 ? firstOwners : null;
            PolygonSet fk;
            if (k == 1)
            {
                fk = first.Normal;
            }
            else if (surfaceParts is not null)
            {
                (fk, fixedOwners) = FeasibleByIsland(k, p, fPrev!, owners[k - 2], islandCount, innerSplit);
            }
            else
            {
                fk = Feasible(k, p, fPrev!, oo, innerSplit);
            }

            if (fk.Count == 0)
            {
                break;
            }

            var own = new int[fk.Count];
            var seam = new int[fk.Count];
            for (int j = 0; j < fk.Count; j++)
            {
                seam[j] = SeamIndex(fk[j].Outer);
                own[j] = fixedOwners is not null && fixedOwners[j] >= 0 ? fixedOwners[j] : islandOf.Of(fk[j].Outer[seam[j]]);
            }

            fs.Add(fk);
            owners.Add(own);
            seams.Add(seam);
            fPrev = fk;
        }

        // 窄岛环（第 1 圈，线宽 w_s）的接缝与岛归属。w_s < h 时截面模型失效，本区域按配置不支持回退，不出线。
        PolygonSet fNarrow = first.Narrow;
        var narrowSeams = new int[fNarrow.Count];
        var narrowOwners = new int[fNarrow.Count];
        for (int j = 0; j < fNarrow.Count; j++)
        {
            narrowSeams[j] = SeamIndex(fNarrow[j].Outer);
            narrowOwners[j] = narrowFixedOwners is not null && narrowFixedOwners[j] >= 0 ? narrowFixedOwners[j] : islandOf.Of(fNarrow[j].Outer[narrowSeams[j]]);
        }

        // ---- 丢弃 k > N_eff(岛) 的环；收集环（顺序：k，F_k 多边形序，外轮廓在前；窄岛环排在第 1 圈之后）
        var raw = new List<Point2[]>();
        var rawSeam = new List<int>();
        var meta = new List<(int K, LoopKind Kind, int Island)>();
        var rawWidth = new List<long>();
        for (int k = 1; k <= fs.Count; k++)
        {
            PolygonSet fk = fs[k - 1];
            for (int j = 0; j < fk.Count; j++)
            {
                int island = owners[k - 1][j];
                if (k > neff[island])
                {
                    continue;
                }

                AddLoops(fk[j], seams[k - 1][j], k, island, k == 1 ? p.OuterWidthNm : p.InnerWidthNm);
            }

            if (k == 1)
            {
                for (int j = 0; j < fNarrow.Count; j++)
                {
                    AddLoops(fNarrow[j], narrowSeams[j], 1, narrowOwners[j], first.NarrowWidthNm);
                }
            }
        }

        if (fs.Count == 0)
        {
            for (int j = 0; j < fNarrow.Count; j++)
            {
                AddLoops(fNarrow[j], narrowSeams[j], 1, narrowOwners[j], first.NarrowWidthNm);
            }
        }

        void AddLoops(Polygon poly, int seam, int k, int island, long width)
        {
            raw.Add(poly.Outer.ToArray());
            rawSeam.Add(seam);
            meta.Add((k, LoopKind.Contour, island));
            rawWidth.Add(width);
            for (int h = 0; h < poly.HoleCount; h++)
            {
                ReadOnlySpan<Point2> hole = poly.Hole(h);
                raw.Add(hole.ToArray());
                rawSeam.Add(SeamIndex(hole));
                meta.Add((k, LoopKind.Hole, island));
                rawWidth.Add(width);
            }
        }

        // ---- 顶面填充替代内墙：删去越入顶面单墙区的内墙，记下保留与删去的墙带。
        OverTop? overTop = replaceInner ? ReduceOverTop(raw, rawSeam, meta, rawWidth, split!.TopRegion, islandCount, p, ro, ct) : null;

        // ---- 绒毛皮〔Lix `PerimeterGenerator.cpp` traverse_loops：悬垂切分之前对每个环 apply_fuzzy_skin〕：环先转到原版首点（LoopAnchor），加绒毛后替换；
        // 改动过的环的首点即原版首点（路径简化的锚点），暂定接缝改取新环的 y 最大顶点。悬空墙最后打印的面归属在绒毛皮变形之前定（变形可能把首点推出原面）。
        int[]? rawSurface = null;
        if (deferSurface is not null)
        {
            rawSurface = new int[raw.Count];
            for (int e = 0; e < raw.Count; e++)
            {
                rawSurface[e] = deferSurface(raw[e][0]);
            }
        }

        bool[]? fuzzed = p.Fuzzy is { } fz ? FuzzLoops(raw, rawSeam, meta, fz) : FuzzHookForTests?.Invoke(raw, meta);

        // ---- 墙环不再简化（区域已先简化，环由 R′ 偏置得到）；出线后的路径简化在组装时做。
        // ---- 悬垂反向：在切 Overhang wall 与接缝间隙之前把要反向的环倒序。
        bool[] reverse = ReverseLoops(raw, meta, rawWidth, islandCount, window, p, ro);
        ApplyDirection(reverse, meta, islandCount, p.Clockwise);

        // ---- 组装
        var loops = new WallLoop[raw.Count];
        for (int e = 0; e < raw.Count; e++)
        {
            Point2[] ring = raw[e];
            if (reverse[e])
            {
                ring = (Point2[])ring.Clone();
                Array.Reverse(ring);
            }

            // Overhang wall 切分：在接缝与接缝间隙之前，只加交点、不移点（接缝顶点保留）。
            bool[]? overhang = null;
            if (p.DetectOverhang && window.OverhangLimit is { } limit)
            {
                if (limit.IsEmpty)
                {
                    overhang = new bool[ring.Length]; // 下一层没有材料：整圈都在区外
                    Array.Fill(overhang, true);
                }
                else
                {
                    (ring, overhang, _) = OverhangWallSplit.Split(ring, limit);
                }
            }

            // ---- 出线后的路径简化〔Lix LayerRegion.cpp `simplify_loop`〕：环自原版首点起按 resolution 做 Douglas–Peucker，在 Overhang wall 切分点断开。
            // 原版首点为 Clipper 输出的首点：未反向的环上 y 最大顶点的下一个顶点；反向不改首点。接缝在 P7 重放，这里的暂定接缝删去时改取 y 最大顶点。开圆弧拟合时改为拟合并简化。
            Point2 seamVertex = raw[e][rawSeam[e]];
            int anchor = fuzzed is not null && fuzzed[e] ? Math.Max(0, Array.IndexOf(ring, raw[e][0])) : FindUnique(ring, raw[e][LoopAnchor(raw[e])]);
            Point2 anchorVertex = ring[anchor];
            PathArcs? arcs = null;
            Point2[]? preRing = deferPre is null ? null : UnsupportedWalls.Closed(ring); // 简化之前
            if ((p.ArcFitting ? PathSimplification.ClosedFit(ring, overhang, anchor, p.ResolutionNm) : PathSimplification.Closed(ring, overhang, anchor, p.ResolutionNm)) is { } simplified)
            {
                ring = simplified.Ring;
                overhang = simplified.Flags;
                arcs = simplified.Arcs;
            }

            int seamIndex = Array.IndexOf(ring, seamVertex) is int found && found >= 0 ? found : SeamIndex(ring);
            int printEndIndex = SeamGap.PrintEnd(ring, seamIndex, p.SeamGapNm, out Point2 printEnd);
            if (arcs is not null && printEndIndex >= 0)
            {
                arcs = arcs.ClipEnd(ring[printEndIndex], ring[(printEndIndex + 1) % ring.Length], ref printEnd); // 停止点投影到圆上〔Polyline.cpp〕
            }

            (int k, LoopKind kind, int island) = meta[e];
            long width = rawWidth[e];
            int clipperAnchor = Array.IndexOf(ring, anchorVertex); // 简化以首点为锚、切分只加点，首点保留
            if (overhang is not null && Array.IndexOf(overhang, true) >= 0 && window.OverhangLimitSet is { } limitSet)
            {
                // 有区外段：原版按悬垂切开后以区内首段的首点起，该点为切分点，简化时保留。
                Point2[] src = raw[e];
                int a0 = fuzzed is not null && fuzzed[e] ? 0 : LoopAnchor(src);
                Point2[] from = [.. src.AsSpan(a0), .. src.AsSpan(0, a0)];
                if (OverhangWallSplit.OriginalStart(from, limitSet) is { } start && NearestVertex(ring, start, 2) is int k0 and >= 0)
                {
                    clipperAnchor = k0;
                }
            }

            loops[e] = new WallLoop(ring, seamIndex, width, k, kind, island, printEndIndex < 0 ? 0 : p.SeamGapNm, printEndIndex, printEnd)
            {
                OverhangSegments = overhang,
                Arcs = arcs,
                ClipperAnchor = clipperAnchor >= 0 ? clipperAnchor : null,
            };
            if (preRing is not null)
            {
                deferPre!.Add(loops[e], rawSurface![e], [preRing]);
            }
        }

        StableSort.Sort(loops, LoopOrder.Instance);

        // ---- 按岛的墙内边界：第 N+1 圈为空时不留墙内边界〔Lix `PerimeterGenerator.cpp` process_classic：逐圈偏置为空即 last.clear()；间隙填充开启且稀疏密度 ≠ 0
        // 时最后一圈之后再求一圈（找间隙），这一圈为空同样清空〕。
        // 只判空，不出墙；按 F_k 同一口径求、同一岛归属。
        var probes = new Dictionary<int, (PolygonSet Set, int[] Owners)>();
        WallParameters pp = p;
        OffsetOptions poo = oo;
        (PolygonSet Set, int[] Owners) Probe(int n)
        {
            if (n < fs.Count)
            {
                return (fs[n], owners[n]);
            }

            if (!probes.TryGetValue(n, out (PolygonSet Set, int[] Owners) pr))
            {
                if (surfaceParts is not null)
                {
                    pr = FeasibleByIsland(n + 1, pp, fs[n - 1], owners[n - 1], islandCount, innerSplit); // 逐岛
                }
                else
                {
                    PolygonSet next = Feasible(n + 1, pp, fs[n - 1], poo, innerSplit);
                    var own = new int[next.Count];
                    for (int j = 0; j < next.Count; j++)
                    {
                        own[j] = islandOf.Of(next[j].Outer[SeamIndex(next[j].Outer)]);
                    }

                    pr = (next, own);
                }

                probes.Add(n, pr);
            }

            return pr;
        }

        var islands = new IslandWalls[islandCount];
        for (int i = 0; i < islandCount; i++)
        {
            int n = neff[i];
            var mine = new List<Polygon>();
            if (n <= fs.Count)
            {
                PolygonSet fn = fs[n - 1];
                for (int j = 0; j < fn.Count; j++)
                {
                    if (owners[n - 1][j] == i)
                    {
                        mine.Add(fn[j]);
                    }
                }
            }

            if (mine.Count > 0 && p.GapFillEnabled && p.GapExtraPass && n < WallSpacing.MaxLoops)
            {
                (PolygonSet next, int[] nextOwners) = Probe(n);
                bool any = false;
                for (int j = 0; j < next.Count && !any; j++)
                {
                    any = nextOwners[j] == i;
                }

                if (!any)
                {
                    mine.Clear(); // 第 N+1 圈在本岛为空：原版 last.clear()，本岛不留填充区（墙与间隙照常）
                }
            }

            long wn = n == 1 ? p.OuterWidthNm : p.InnerWidthNm;
            PolygonSet boundary = mine.Count == 0 ? PolygonSet.Empty : PolygonSet.Create(mine);
            PolygonSet topFill = split?.TopFill[i] ?? PolygonSet.Empty;
            if (overTop is not null && overTop.Kept[i].Count > 0 && topFill.Count > 0)
            {
                // 顶面填充绕开因只擦到顶面而保留的内墙〔Lix PerimeterGenerator.cpp〕。
                topFill = RegionOps.Difference(RingInput.FromSet(topFill), FillRule.NonZero, RingInput.FromSet(overTop.Kept[i]), FillRule.NonZero, ro);
            }

            islands[i] = new IslandWalls(i, n, topOne[i] || topFill.Count > 0, boundary, wn) { CounterboreFill = counterboreFill?[i] ?? PolygonSet.Empty, TopFill = topFill };
        }

        // ---- 悬垂额外外墙：按扣除间隙之前的墙内边界求各岛填充区（原版 infill_exp 之后调用），占去的部分在间隙扣除之后再扣。
        List<WallOverhangPerimeter> overhangPerimeters = [];
        PolygonSet[]? overhangFilled = null;
        if (p.ExtraOverhangPerimeters && p.DetectOverhang && p.OverhangSpacingNm > 0 && window.OverhangLimit is { } lowerTree && window.OverhangLimitSet is { } lowerSet)
        {
            overhangFilled = new PolygonSet[islandCount];
            var miter = new OffsetOptions { Join = JoinKind.Miter, MiterLimit = 3.0, Region = ro };
            for (int i = 0; i < islandCount; i++)
            {
                ct.ThrowIfCancellationRequested();
                overhangFilled[i] = PolygonSet.Empty;
                IslandWalls isl = islands[i];
                PolygonSet reclaimedHere = overTop?.Reclaimed[i] ?? PolygonSet.Empty;
                if (isl.InnerBoundary.Count == 0 && isl.TopFill.Count == 0 && reclaimedHere.Count == 0)
                {
                    continue;
                }

                // 与 P6 同一填充区（F_N 按 resolution 简化，(F_N ⊖ (i₀ − o + m/2)) ⊕ m/2，miter；顶面填充区 ⊕ o_top 并入）。
                PolygonSet infillArea = PolygonSet.Empty;
                if (isl.InnerBoundary.Count > 0)
                {
                    (long fillInset, double halfOpening) = p.FillInset(isl.EffectiveLoops, isl.InnerWidthNm);
                    PolygonSet fn = Infill.InfillGenerator.SimplifiedBoundary(isl.InnerBoundary, p.ResolutionNm, ro, ct);
                    infillArea = Infill.InfillSpacing.FillArea(fn, fillInset, halfOpening);
                }

                if (isl.TopFill.Count > 0)
                {
                    // 与 P6 同口径：外扩 o_top 后与本岛求交。
                    PolygonSet top = p.FillTopOverlapNm > 0 ? RegionOps.Offset(RingInput.FromSet(isl.TopFill), p.FillTopOverlapNm, miter) : isl.TopFill;
                    top = RegionOps.Intersection(RingInput.FromSet(top), FillRule.NonZero, RingInput.FromSet(Infill.InfillGeometry.Island(r, i)), FillRule.NonZero, ro);
                    infillArea = infillArea.Count == 0 ? top
                        : RegionOps.Union(RingInput.FromRings([.. RingsOf(infillArea), .. RingsOf(top)]), FillRule.NonZero, ro with { AssumeCanonical = false });
                }

                // 顶面填充替代内墙的回收带：原版先并入 infill_exp，再调 apply_extra_perimeters〔Lix `PerimeterGenerator.cpp`〕。
                if (reclaimedHere.Count > 0)
                {
                    infillArea = infillArea.Count == 0 ? reclaimedHere
                        : RegionOps.Union(RingInput.FromRings([.. RingsOf(infillArea), .. RingsOf(reclaimedHere)]), FillRule.NonZero, ro with { AssumeCanonical = false });
                }
                ExtraOverhangPerimeters.Result extra = ExtraOverhangPerimeters.Generate(infillArea, lowerSet, lowerTree, p.WallLoopsSetting, p.OverhangSpacingNm, p.OverhangWidthNm, ro, ct, p.FrameOrigin);
                foreach (Point2[] pts in extra.Paths)
                {
                    if (p.ArcFitting)
                    {
                        Point2[] fitted = PathSimplification.OpenFit(pts, p.ResolutionNm, out PathArcs? arcs);
                        overhangPerimeters.Add(new WallOverhangPerimeter(i, fitted, p.OuterWidthNm) { Arcs = arcs });
                    }
                    else
                    {
                        overhangPerimeters.Add(new WallOverhangPerimeter(i, PathSimplification.Open(pts, p.ResolutionNm), p.OuterWidthNm)); // 原版在 perimeters 集合内同样简化
                    }
                }

                overhangFilled[i] = extra.Filled;
            }
        }

        // ---- 墙间间隙填充：收集各圈之间与最后一圈之内的间隙，出 Gap infill 线，覆盖部分从墙内边界扣除。
        if (surfaceParts is not null && p.GapFillEnabled && fs.Count > 0 && fs.Count < WallSpacing.MaxLoops)
        {
            Probe(fs.Count); // 逐岛的最后一圈之后那一次，供间隙复用（否则 GapFillLines 对整集合求）
        }

        List<WallGapFill> gapFill = p.GapFillEnabled ? GapFillLines(r, rs, islandOf, fs, neff, p, oo, ro, ct, innerSplit, overTop?.RegionAll, probes.TryGetValue(fs.Count, out (PolygonSet Set, int[] Owners) lastProbe) ? lastProbe.Set : null) : [];
        PolygonSet covered = PolygonSet.Empty;
        if (gapFill.Count > 0)
        {
            var lines = new List<Infill.GapFillLine>(gapFill.Count);
            foreach (WallGapFill g in gapFill)
            {
                lines.Add(g.Line);
            }

            covered = Infill.GapFill.CoveredByWidth(lines, Infill.GapFill.SafetyOffsetNm, ro);
            for (int i = 0; i < islandCount && covered.Count > 0; i++)
            {
                IslandWalls isl = islands[i];
                if (isl.InnerBoundary.Count > 0)
                {
                    PolygonSet rest = RegionOps.Difference(RingInput.FromSet(isl.InnerBoundary), FillRule.NonZero, RingInput.FromSet(covered), FillRule.NonZero, ro);
                    islands[i] = isl with { InnerBoundary = rest };
                }
            }
        }

        // 顶面填充替代内墙的回收带：删去的墙带 − 顶面单墙区 − 间隙填充覆盖。
        if (overTop is not null)
        {
            for (int i = 0; i < islandCount; i++)
            {
                PolygonSet back = overTop.Reclaimed[i];
                if (back.Count > 0 && covered.Count > 0)
                {
                    back = RegionOps.Difference(RingInput.FromSet(back), FillRule.NonZero, RingInput.FromSet(covered), FillRule.NonZero, ro);
                }

                // 悬垂额外外墙占去的区域从全部填充面扣除，回收带同样扣。
                if (back.Count > 0 && overhangFilled?[i] is { Count: > 0 } filledHere)
                {
                    back = RegionOps.Difference(RingInput.FromSet(back), FillRule.NonZero, RingInput.FromSet(filledHere), FillRule.NonZero, ro);
                }

                if (back.Count > 0)
                {
                    islands[i] = islands[i] with { Reclaimed = back };
                }
            }
        }

        // 悬垂额外外墙占去的区域从填充中扣除（原版 fill_surfaces 各面 − filled_area）：P6 的填充区 = (墙内边界 ⊖ (i₀ − o)) ∩ 岛，故从墙内边界扣去 filled ⊖ (i₀ − o)，P6 再内缩后约等于扣去
        // filled 本身；沉孔桥直接交填充的部分直接扣。
        if (overhangFilled is not null)
        {
            var miter = new OffsetOptions { Join = JoinKind.Miter, MiterLimit = 3.0, Region = ro };
            for (int i = 0; i < islandCount; i++)
            {
                PolygonSet filled = overhangFilled[i];
                if (filled.Count == 0)
                {
                    continue;
                }

                IslandWalls isl = islands[i];
                long fillInset = p.FillInset(isl.EffectiveLoops, isl.InnerWidthNm).Inset;
                PolygonSet cut = RegionOps.Offset(RingInput.FromSet(filled), -fillInset, miter);
                // 窄于墙宽的占用部分内缩后会消失（窄悬垂的中轴补线处），整宽扣除，宁可少填也不与额外外墙重叠。
                PolygonSet back = cut.Count == 0 ? PolygonSet.Empty : RegionOps.Offset(RingInput.FromSet(cut), fillInset, miter);
                PolygonSet narrow = back.Count == 0 ? filled
                    : RegionOps.Difference(RingInput.FromSet(filled), FillRule.NonZero, RingInput.FromSet(back), FillRule.NonZero, ro);
                if (narrow.Count > 0)
                {
                    cut = cut.Count == 0 ? narrow
                        : RegionOps.Union(RingInput.FromRings([.. RingsOf(cut), .. RingsOf(narrow)]), FillRule.NonZero, ro);
                }
                PolygonSet inner = cut.Count == 0 || isl.InnerBoundary.Count == 0 ? isl.InnerBoundary
                    : RegionOps.Difference(RingInput.FromSet(isl.InnerBoundary), FillRule.NonZero, RingInput.FromSet(cut), FillRule.NonZero, ro);
                PolygonSet cbFill = isl.CounterboreFill.Count == 0 ? isl.CounterboreFill
                    : RegionOps.Difference(RingInput.FromSet(isl.CounterboreFill), FillRule.NonZero, RingInput.FromSet(filled), FillRule.NonZero, ro);
                // 顶面填充区不在此扣：P6 外扩 o_top 后会重新盖进占区，改为交 P6 在外扩、求交之后扣。
                islands[i] = isl with { InnerBoundary = inner, CounterboreFill = cbFill, TopFillCut = isl.TopFill.Count == 0 ? PolygonSet.Empty : filled };
            }
        }

        // ---- 细小特征 (a)(b)：按实际出墙的墙面判（沉孔桥改写后为 R′ 的各块）。
        ThinFeatureReport thin;
        if (ReferenceEquals(rw, r))
        {
            thin = ThinReport(r, rs, first, fs.Count > 0 ? owners[0] : [], narrowOwners, p, oo, surfaceParts is not null);
        }
        else
        {
            var blockOf = new IslandOwner(rw, BoxesOf(rw), p.SurfaceResolutionNm, ro, ct);
            // 逐面出墙时各块的面（即改写后墙面的块）已知，不按接缝点反查。
            int[] f1Blocks = fs.Count == 0 ? [] : normalSurface ?? OwnersIn(fs[0], seams[0], blockOf);
            thin = ThinReport(rw, rs, first, f1Blocks, narrowSurface ?? OwnersIn(fNarrow, narrowSeams, blockOf), p, oo, surfaceParts is not null);
        }

        // ---- 悬垂
        Int128 overhangArea2 = Int128.Zero;
        bool overhangChecked = false;
        if (p.DetectOverhang)
        {
            overhangChecked = true;
            overhangArea2 = OverhangArea2(rUncomp, window.LowerGrown, ro);
        }

        // 细墙线与闭合细墙环：在 R′ 与 F₁（非窄岛部分；细墙检测时没有窄岛）上求，P7 与顶层墙环一起串接。
        var thinLoops = new List<WallLoop>();
        List<WallLine> thinLines = [];
        if (p.DetectThinWall && (surfaceParts is null || p.Spiral))
        {
            thinLines = ThinWallLines(rs, first.Normal, islandOf, p, oo, ro, thinLoops, ct, -1, deferPre, deferSurface);
        }
        else if (p.DetectThinWall)
        {
            // 逐面〔官方 2.4.1：diff_ex(last, offset(offsets, …)) 是本面的 last 与 offsets〕。螺旋模式只留一块外墙，照旧整区域（上一分支）。
            for (int i = 0; i < surfaceParts!.Length; i++)
            {
                thinLines.AddRange(ThinWallLines(surfaceParts[i], surfaceFirst![i].Normal, islandOf, p, oo, ro, thinLoops, ct, islandOfSurface![i], deferPre, deferSurface));
            }
        }
        if (thinLoops.Count > 0)
        {
            loops = [.. loops, .. thinLoops]; // 闭合细墙环排在常规墙环之后（墙内边界与细小特征按常规墙环已求出）
        }

        if (deferPre is not null)
        {
            // 悬空墙最后打印：本次生墙逐面标记；原版不进墙集合的无上级环不作锚（同 P7 的判定）。
            HashSet<int>? orphans = Paths.InstanceOrderer.UnparentedLoops(loops, out _);
            UnsupportedWalls.Mark(loops, thinLines, deferPre, UnsupportedWalls.TouchDistanceNm(p), p.DeferBatch, p.DetectOverhang, orphans);
        }

        return new RegionWalls(loops, islands, thin, topPartial, overhangArea2, overhangChecked) { GapFill = gapFill, OverhangPerimeters = overhangPerimeters, Seam = new SeamSettings(p.Seam, p.StaggeredInnerSeams, p.NozzleNm, p.WipeBeforeExternalLoop, p.WipeInward), Order = p.Order, Scarf = p.Scarf, Lines = thinLines, IslandOrder = ClassicIslandOrder(islandBoxes), Spiral = p.SpiralMode, SmallPerimeterLengthNm = p.SmallPerimeterLengthNm, SmallPerimeterInnerLengthNm = p.SmallPerimeterInnerLengthNm };
    }

    /// <summary>
    /// <c>wall_loops</c> = 0 照原版〔Lix `PerimeterGenerator.cpp` process_classic：loop_number = −1 时整段出墙循环跳过，不出墙、不找细墙与间隙、无顶面单墙；填充边界 last
    /// 即简化后的岛，inset = 0、重叠量 0；
    /// apply_extra_perimeters 要求 wall_loops &gt; 0，不出悬垂额外外墙〕。各岛的墙内边界取 R′ 中归属该岛的部分，N_eff = 0，P6 按 0 内缩（<see
    /// cref="Infill.InfillSpacing.FillInset(int, long, long, long, long, long, long, long, long)"/>）。
    /// </summary>
    private static RegionWalls NoWalls(PolygonSet r, PolygonSet rUncomp, PolygonSet rw, BoundingBox2[] islandBoxes, PolygonSet[]? counterboreFill,
        in AdjacentLayers window, in WallParameters p, in RegionOptions ro, CancellationToken ct)
    {
        int islandCount = r.Count;
        var islands = new IslandWalls[islandCount];
        for (int i = 0; i < islandCount; i++)
        {
            // 原版逐面简化（surface.expolygon.simplify_p）：沉孔桥改写后的各块仍在原岛内，按岛取出后各自简化。
            PolygonSet own = PolygonSet.Create([r[i]]);
            if (!ReferenceEquals(rw, r))
            {
                own = RegionOps.Intersection(RingInput.FromSet(rw), FillRule.NonZero, RingInput.FromSet(own), FillRule.NonZero, ro);
            }

            PolygonSet boundary = own.Count == 0 ? PolygonSet.Empty : SimplifiedRegion(own, p.SurfaceResolutionNm, ro, ct);
            islands[i] = new IslandWalls(i, 0, false, boundary, p.InnerWidthNm) { CounterboreFill = counterboreFill?[i] ?? PolygonSet.Empty };
        }

        Int128 overhangArea2 = p.DetectOverhang ? OverhangArea2(rUncomp, window.LowerGrown, ro) : Int128.Zero;
        return new RegionWalls([], islands, default, [], overhangArea2, p.DetectOverhang)
        {
            Seam = new SeamSettings(p.Seam, p.StaggeredInnerSeams, p.NozzleNm, p.WipeBeforeExternalLoop, p.WipeInward),
            Order = p.Order,
            Scarf = p.Scarf,
            IslandOrder = ClassicIslandOrder(islandBoxes),
            Spiral = p.SpiralMode,
            SmallPerimeterLengthNm = p.SmallPerimeterLengthNm,
            SmallPerimeterInnerLengthNm = p.SmallPerimeterInnerLengthNm,
        };
    }

    private static long HalfOf(long widthNm) => (long)Math.Floor((0.5 * widthNm) + 0.5);

    /// <summary>
    /// 经典墙环加绒毛〔Lix `PerimeterGenerator.cpp`〕：第 e 环按圈号 k − 1（原版 depth）与轮廓 / 孔调用 <see
    /// cref="Fuzzy.FuzzySkin.ApplyFuzzySkin(IReadOnlyList{Point2}, Fuzzy.FuzzyPerimeterContext, int, bool)"/>；
    /// 调用前把环转到原版首点（<see cref="LoopAnchor"/>），使取样起点、随机数次序与原版相同。结果与原环相同的不替换。替换的环去掉相邻重复点（原版保留；本引擎的切分与接缝要求相邻点不同），去重后少于 3 点则不替换。返回各环是否替换。
    /// </summary>
    private static bool[] FuzzLoops(List<Point2[]> raw, List<int> rawSeam, List<(int K, LoopKind Kind, int Island)> meta, Fuzzy.FuzzyPerimeterContext fz)
    {
        var fuzzed = new bool[raw.Count];
        for (int e = 0; e < raw.Count; e++)
        {
            Point2[] ring = raw[e];
            (int k, LoopKind kind, _) = meta[e];
            int start = ClipperLoopStart(ring, kind == LoopKind.Hole);
            var rotated = new Point2[ring.Length];
            for (int v = 0; v < ring.Length; v++)
            {
                rotated[v] = ring[(start + v) % ring.Length];
            }

            List<Point2> result = Fuzzy.FuzzySkin.ApplyFuzzySkin(rotated, fz, k - 1, kind == LoopKind.Contour);
            if (result.Count == rotated.Length && ((ReadOnlySpan<Point2>)rotated).SequenceEqual(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(result)))
            {
                continue;
            }

            Point2[] clean = DropRepeats(result);
            if (clean.Length < 3)
            {
                continue;
            }

            raw[e] = clean;
            rawSeam[e] = SeamIndex(clean);
            fuzzed[e] = true;
        }

        return fuzzed;
    }

    /// <summary>
    /// 原版墙环的首点：原版外墙环为 <c>offset_ex</c> 的输出〔Lix `PerimeterGenerator.cpp`、`ClipperUtils.cpp`〕，即 Clipper1
    /// 求并后的首点。本引擎的环已规范化，故把该环（孔则放进外包矩形里作孔）再交 Clipper1 求并一次，取输出首点在环中的序号；
    /// 求并改动了顶点（找不到该点）时退回 <see cref="LoopAnchor"/>。只在加绒毛时调用。
    /// </summary>
    private static int ClipperLoopStart(Point2[] ring, bool hole)
    {
        Polygon poly;
        if (hole)
        {
            long x0 = long.MaxValue, y0 = long.MaxValue, x1 = long.MinValue, y1 = long.MinValue;
            foreach (Point2 q in ring)
            {
                x0 = Math.Min(x0, q.X);
                y0 = Math.Min(y0, q.Y);
                x1 = Math.Max(x1, q.X);
                y1 = Math.Max(y1, q.Y);
            }

            const long m = 1_000_000;
            Point2[] box = [new(x0 - m, y0 - m), new(x1 + m, y0 - m), new(x1 + m, y1 + m), new(x0 - m, y1 + m)];
            poly = Polygon.CreateTrusted(box, [ring]);
        }
        else
        {
            poly = Polygon.CreateTrusted(ring, []);
        }

        PolygonSet u = Geo.Region.Clipper.Clipper1Ops.UnionEx(PolygonSet.CreateTrusted([poly], null));
        if (u.Count == 1)
        {
            ReadOnlySpan<Point2> r = hole ? (u[0].HoleCount == 1 ? u[0].Hole(0) : default) : u[0].Outer;
            if (r.Length == ring.Length)
            {
                int i = Array.IndexOf(ring, r[0]);
                if (i >= 0)
                {
                    return i;
                }
            }
        }

        return LoopAnchor(ring);
    }

    /// <summary>闭合环去掉相邻重复点（含末点与首点重合）。</summary>
    private static Point2[] DropRepeats(List<Point2> pts)
    {
        var o = new List<Point2>(pts.Count);
        foreach (Point2 q in pts)
        {
            if (o.Count == 0 || o[^1] != q)
            {
                o.Add(q);
            }
        }

        while (o.Count > 1 && o[^1] == o[0])
        {
            o.RemoveAt(o.Count - 1);
        }

        return [.. o];
    }

    /// <summary>
    /// 细墙线加绒毛〔Lix `PerimeterGenerator.cpp`〕：中轴带宽折线转成 <c>ExtrusionLine(0, true)</c>（第 i 结点线宽取
    /// <c>width[i]</c>、截断为整数），按外轮廓、<c>is_closed()</c> 加绒毛，再照 <c>to_thick_polyline</c> 转回。
    /// 照原版，每条细墙线都做这一来回转换，不开绒毛（<paramref name="fz"/> 为 null）时也做：转回后第 k 段取到的是第 ⌊k/2⌋ 段附近的线宽，与起点有关。
    /// </summary>
    private static Geo.SegmentVoronoi.ThickPolyline FuzzThin(Geo.SegmentVoronoi.ThickPolyline tp, Fuzzy.FuzzyPerimeterContext? fz)
    {
        if (tp.Points.Length < 2)
        {
            return tp;
        }

        var el = new Arachne.ExtrusionLine(0, true);
        el.Junctions.Capacity = tp.Points.Length;
        for (int i = 0; i < tp.Points.Length; i++)
        {
            el.Junctions.Add(new Arachne.Junction(tp.Points[i], (long)tp.Widths[i], 0));
        }

        if (fz is not null)
        {
            Fuzzy.FuzzySkin.ApplyFuzzySkin(el, fz, true, tp.Points[0] == tp.Points[^1]);
        }

        List<Arachne.Junction> js = el.Junctions;
        if (js.Count < 2)
        {
            return tp;
        }

        var pts = new Point2[js.Count];
        var widths = new double[2 * (js.Count - 1)];
        for (int i = 0; i < js.Count; i++)
        {
            pts[i] = js[i].P;
        }

        widths[0] = js[0].W;
        widths[1] = js[1].W;
        for (int i = 2, w = 2; i < js.Count; i++)
        {
            widths[w++] = js[i - 1].W;
            widths[w++] = js[i].W;
        }

        return new Geo.SegmentVoronoi.ThickPolyline(pts, widths, false, false);
    }

    /// <summary>顶面填充替代内墙的结果：按岛的保留墙带、删去墙带 − 顶面单墙区，以及各岛顶面单墙区之并。</summary>
    private sealed record OverTop(PolygonSet[] Kept, PolygonSet[] Reclaimed, PolygonSet RegionAll);

    /// <summary>
    /// 删去越入顶面单墙区 O 的内墙〔Lix `PerimeterGenerator.cpp` `reduce_over_top`〕：第 k ≥ 2 圈的环逐个按顶点分类，没有顶点严格在 O 内的保留；全部顶点在 O 内的删去；
    /// 其余量环落在 O 内的长度，短于 2·w_in（只擦到顶面）的保留并记下墙带，否则删去并记下墙带。墙带为中心线（取逆时针）± s_in/2（miter，限 3）。
    /// 删环后同岛各圈序号按留下的圈压紧，保证第 k 圈都有第 k − 1 圈（P7 墙组）。原地改写四个并列表。
    /// </summary>
    private static OverTop ReduceOverTop(List<Point2[]> raw, List<int> rawSeam, List<(int K, LoopKind Kind, int Island)> meta, List<long> rawWidth, PolygonSet[] topRegion, int islandCount, in WallParameters p, in RegionOptions ro, CancellationToken ct)
    {
        var miter = new OffsetOptions { Join = JoinKind.Miter, MiterLimit = 3.0, Region = ro };
        long si = WallSpacing.PerimeterSpacingNm(p.InnerWidthNm, p.LayerHeightNm); // perimeter_spacing
        long halfSi = si / 2;
        long grazing = 2 * p.InnerWidthNm;
        var keptRings = new List<Point2[]>[islandCount];
        var droppedRings = new List<Point2[]>[islandCount];
        var regionRings = new Point2[][]?[islandCount];
        var regionBox = new BoundingBox2[islandCount];
        var regionRingsAll = new List<Point2[]>();
        for (int i = 0; i < islandCount; i++)
        {
            keptRings[i] = [];
            droppedRings[i] = [];
            if (topRegion[i].Count > 0)
            {
                List<Point2[]> rings = RingsOf(topRegion[i]);
                regionRings[i] = [.. rings];
                regionRingsAll.AddRange(rings);
                regionBox[i] = Infill.InfillGeometry.Box(topRegion[i]);
            }
        }

        var keep = new bool[raw.Count];
        for (int e = 0; e < raw.Count; e++)
        {
            ct.ThrowIfCancellationRequested();
            keep[e] = true;
            (int k, _, int island) = meta[e];
            if (k < 2 || regionRings[island] is not { } rr)
            {
                continue;
            }

            Point2[] ring = raw[e];
            BoundingBox2 box = regionBox[island];
            int inside = 0;
            foreach (Point2 v in ring)
            {
                if (v.X >= box.Min.X && v.X <= box.Max.X && v.Y >= box.Min.Y && v.Y <= box.Max.Y
                    && Predicates.PointInRings(v, rr, FillRule.NonZero) == Containment.Inside)
                {
                    inside++;
                }
            }

            if (inside == 0)
            {
                continue;
            }

            if (inside < ring.Length)
            {
                // 部分越入：量闭合折线（自首点起绕一圈）落在 O 内的长度。
                var closed = new Point2[ring.Length + 1];
                ring.CopyTo(closed, 0);
                closed[^1] = ring[0];
                PolylineSet clipped = RegionOps.ClipPolylines(PolylineInput.FromLines([closed]), RingInput.FromSet(topRegion[island]), FillRule.NonZero, ClipKeep.Inside, ro);
                double length = 0;
                for (int c = 0; c < clipped.Count; c++)
                {
                    ReadOnlySpan<Point2> pts = clipped[c];
                    for (int t = 1; t < pts.Length; t++)
                    {
                        double dx = pts[t].X - pts[t - 1].X;
                        double dy = pts[t].Y - pts[t - 1].Y;
                        length += Math.Sqrt((dx * dx) + (dy * dy));
                    }
                }

                if (length < grazing)
                {
                    keptRings[island].Add(ring);
                    continue;
                }
            }

            droppedRings[island].Add(ring);
            keep[e] = false;
        }

        // 删环、按岛压紧圈序号。
        var levelsKept = new SortedSet<int>[islandCount];
        for (int i = 0; i < islandCount; i++)
        {
            levelsKept[i] = [];
        }

        for (int e = 0; e < raw.Count; e++)
        {
            if (keep[e])
            {
                levelsKept[meta[e].Island].Add(meta[e].K);
            }
        }

        int w = 0;
        for (int e = 0; e < raw.Count; e++)
        {
            if (!keep[e])
            {
                continue;
            }

            (int k, LoopKind kind, int island) = meta[e];
            int rank = 1;
            foreach (int level in levelsKept[island])
            {
                if (level == k)
                {
                    break;
                }

                rank++;
            }

            raw[w] = raw[e];
            rawSeam[w] = rawSeam[e];
            meta[w] = (rank, kind, island);
            rawWidth[w] = rawWidth[e];
            w++;
        }

        raw.RemoveRange(w, raw.Count - w);
        rawSeam.RemoveRange(w, rawSeam.Count - w);
        meta.RemoveRange(w, meta.Count - w);
        rawWidth.RemoveRange(w, rawWidth.Count - w);

        RegionOptions opts = ro;
        PolygonSet Bands(List<Point2[]> rings)
        {
            if (rings.Count == 0)
            {
                return PolygonSet.Empty;
            }

            var parts = new List<Point2[]>();
            foreach (Point2[] ring in rings)
            {
                Point2[] ccw = ring;
                if (Predicates.Orientation(ring) < 0)
                {
                    ccw = (Point2[])ring.Clone();
                    Array.Reverse(ccw);
                }

                PolygonSet outer = RegionOps.Offset(RingInput.FromRings([ccw]), halfSi, miter);
                PolygonSet inner = RegionOps.Offset(RingInput.FromRings([ccw]), -halfSi, miter);
                PolygonSet band = inner.Count == 0 ? outer : RegionOps.Difference(RingInput.FromSet(outer), FillRule.NonZero, RingInput.FromSet(inner), FillRule.NonZero, opts);
                parts.AddRange(RingsOf(band));
            }

            return parts.Count == 0 ? PolygonSet.Empty : RegionOps.Union(RingInput.FromRings(parts), FillRule.NonZero, opts with { AssumeCanonical = false });
        }

        var kept = new PolygonSet[islandCount];
        var reclaimed = new PolygonSet[islandCount];
        for (int i = 0; i < islandCount; i++)
        {
            kept[i] = Bands(keptRings[i]);
            PolygonSet dropped = Bands(droppedRings[i]);
            reclaimed[i] = dropped.Count == 0 ? dropped
                : RegionOps.Difference(RingInput.FromSet(dropped), FillRule.NonZero, RingInput.FromSet(topRegion[i]), FillRule.NonZero, ro);
        }

        PolygonSet all = regionRingsAll.Count == 0 ? PolygonSet.Empty : RegionOps.Union(RingInput.FromRings(regionRingsAll), FillRule.NonZero, ro with { AssumeCanonical = false });
        return new OverTop(kept, reclaimed, all);
    }

    /// <summary>墙间间隙〔Lix `PerimeterGenerator.cpp`〕：第 k ≥ 2 圈 gaps_k = (F_{k−1} ⊖ d/2) − (F_k ⊕ (d/2 + 10))，d = d_k − d_{k−1}（miter，限
    /// 3）；F_k 为空时收下 F_{k−1} ⊖ d/2 后停止；最后一圈之后再走一次（稀疏密度为 0 时不走）。岛 i 只取 k ≤ N_eff(i)（+1）的间隙。</summary>
    private static List<WallGapFill> GapFillLines(PolygonSet r, PolygonSet rw, IslandOwner islandOf, List<PolygonSet> fs, int[] neff, in WallParameters p, in OffsetOptions oo, in RegionOptions ro, CancellationToken ct, TopSplit? split = null, PolygonSet? exclude = null, PolygonSet? afterLast = null)
    {
        var result = new List<WallGapFill>();
        if (fs.Count == 0)
        {
            return result;
        }

        int extra = p.GapExtraPass ? 1 : 0;
        int kTop = 0;
        foreach (int n in neff)
        {
            kTop = Math.Max(kTop, n + extra);
        }

        var miter = new OffsetOptions { Join = JoinKind.Miter, MiterLimit = 3.0, Region = ro };
        var rings = new List<Point2[]>();
        for (int k = 2; k <= kTop && k - 1 <= fs.Count && k <= WallSpacing.MaxLoops; k++)
        {
            ct.ThrowIfCancellationRequested();
            PolygonSet prev = fs[k - 2];
            PolygonSet cur = k <= fs.Count ? fs[k - 1] : PolygonSet.Empty;
            if (k > fs.Count && fs.Count == MaxNeff(neff))
            {
                cur = afterLast ?? Feasible(k, p, prev, oo, split); // 最后一圈之后的那一次：只找间隙（照原版由上一圈 last 推出）；墙内边界判空时已求过则复用
            }

            if (k == 2 && split is not null)
            {
                prev = split.FirstForGaps; // 拆分的岛：第 2 圈的间隙从 A 找（原版 last 已换为非顶面区，顶面区不找间隙）
            }

            long dist = WallSpacing.CenterDistanceNm(k, p.OuterWidthNm, p.InnerWidthNm, p.LayerHeightNm, p.PreciseOuterWall)
                - WallSpacing.CenterDistanceNm(k - 1, p.OuterWidthNm, p.InnerWidthNm, p.LayerHeightNm, p.PreciseOuterWall);
            long half = (long)Math.Floor((0.5 * dist) + 0.5);
            PolygonSet a = RegionOps.Offset(RingInput.FromSet(prev), -half, miter);
            PolygonSet gk = a;
            if (a.Count > 0 && cur.Count > 0)
            {
                PolygonSet b = RegionOps.Offset(RingInput.FromSet(cur), (long)Math.Floor((0.5 * dist) + Infill.GapFill.SafetyOffsetNm + 0.5), miter);
                gk = RegionOps.Difference(RingInput.FromSet(a), FillRule.NonZero, RingInput.FromSet(b), FillRule.NonZero, ro);
            }

            gk = ClipToIslands(gk, islandOf, neff, k - extra, ro);
            for (int j = 0; j < gk.Count; j++)
            {
                rings.AddRange(gk[j].Rings());
            }

            if (cur.Count == 0)
            {
                break;
            }
        }

        if (rings.Count == 0)
        {
            return result;
        }

        PolygonSet gaps = RegionOps.Union(RingInput.FromRings(rings), FillRule.NonZero, ro);
        if (exclude is { Count: > 0 })
        {
            // 顶面填充替代内墙：顶面单墙区内不找间隙〔Lix `PerimeterGenerator.cpp`〕。
            gaps = RegionOps.Difference(RingInput.FromSet(gaps), FillRule.NonZero, RingInput.FromSet(exclude), FillRule.NonZero, ro);
            if (gaps.Count == 0)
            {
                return result;
            }
        }

        double spacing = p.InnerWidthNm - (p.LayerHeightNm * Infill.GapFill.Gamma);
        double min = 0.2 * Math.Min(p.InnerWidthNm, p.OuterWidthNm) * (1 - Infill.GapFill.InsetOverlapTolerance);
        double max = 2 * spacing;
        PolygonSet area = Infill.GapFill.Collapse(gaps, min, max, ro);
        List<Geo.SegmentVoronoi.ThickPolyline> medial = Infill.GapFill.FilterShort(Infill.GapFill.Medial(area, min, max, p.GapSimplifyNm, ro, ct, p.FrameOrigin), p.GapFilterNm);
        foreach (Infill.GapFillLine line in Infill.GapFill.VariableWidth(medial, p.LayerHeightNm))
        {
            int island = islandOf.TryOf(line.Points[0]);
            if (island >= 0)
            {
                result.Add(new WallGapFill(island, line));
            }
        }

        return result;
    }

    internal static List<Point2[]> RingsOf(PolygonSet s)
    {
        var rings = new List<Point2[]>();
        for (int i = 0; i < s.Count; i++)
        {
            rings.AddRange(s[i].Rings());
        }

        return rings;
    }

    private static int MaxNeff(int[] neff)
    {
        int m = 0;
        foreach (int n in neff)
        {
            m = Math.Max(m, n);
        }

        return m;
    }

    /// <summary>间隙只留在 N_eff ≥ minNeff 的岛内（全部岛都满足时原样返回）；岛取逐岛简化的 Rᵢ′（间隙由 R′ 偏置得到，按 R 裁会切掉 R′ 内、R 外的部分）。</summary>
    private static PolygonSet ClipToIslands(PolygonSet g, IslandOwner islandOf, int[] neff, int minNeff, in RegionOptions ro)
    {
        if (g.Count == 0)
        {
            return g;
        }

        var keep = new List<Point2[]>();
        int kept = 0;
        for (int i = 0; i < neff.Length; i++)
        {
            if (neff[i] >= minNeff)
            {
                keep.AddRange(Infill.InfillGeometry.Rings(islandOf.Simplified(i)));
                kept++;
            }
        }

        if (kept == neff.Length)
        {
            return g;
        }

        return kept == 0 ? PolygonSet.Empty
            : RegionOps.Intersection(RingInput.FromSet(g), FillRule.NonZero, RingInput.FromRings(keep), FillRule.NonZero, ro);
    }

    /// <summary>F₁ 各多边形在改写后墙面中所属的块（按接缝顶点；沉孔桥的细小特征报告用）。</summary>
    private static int[] OwnersIn(PolygonSet f1, int[] seams, IslandOwner blockOf)
    {
        var own = new int[f1.Count];
        for (int j = 0; j < f1.Count; j++)
        {
            own[j] = blockOf.Of(f1[j].Outer[seams[j]]);
        }

        return own;
    }

    private static BoundingBox2[] BoxesOf(PolygonSet s)
    {
        var boxes = new BoundingBox2[s.Count];
        for (int i = 0; i < s.Count; i++)
        {
            boxes[i] = BoundingBox2.Of(s[i].Outer);
        }

        return boxes;
    }

    /// <summary>岛归属，墙环与间隙线由简化后的 R′ 偏置得到：先按 R 判；落不进 R 的点（简化把边界外移，只在 resolution 大于约 d₁ 时出现）再按逐岛简化的 Rᵢ′ 判。Rᵢ′ 用到时才算；各环独立简化，∪Rᵢ′ 与 R′ 相同。</summary>
    internal sealed class IslandOwner(PolygonSet r, BoundingBox2[] boxes, long resolutionNm, RegionOptions ro, CancellationToken ct)
    {
        private readonly PolygonSet?[] _simplified = new PolygonSet?[r.Count];
        private readonly BoundingBox2[]?[] _simplifiedBoxes = new BoundingBox2[]?[r.Count];

        /// <summary>点所属的岛；不是恰好一个时抛 <c>E-WAL-ISLAND</c>。</summary>
        public int Of(Point2 s)
        {
            int found = TryOf(s);
            return found >= 0 ? found : throw IslandInconsistent();
        }

        /// <summary>点所属的岛：没有为 −1，多于一个为 −2。</summary>
        public int TryOf(Point2 s)
        {
            int found = TryIslandOf(s, r, boxes);
            if (found >= 0 || resolutionNm <= 0)
            {
                return found;
            }

            int inSimplified = -1;
            for (int i = 0; i < r.Count; i++)
            {
                if (TryIslandOf(s, Simplified(i), _simplifiedBoxes[i]!) < 0)
                {
                    continue;
                }

                if (inSimplified >= 0)
                {
                    return -2;
                }

                inSimplified = i;
            }

            return inSimplified >= 0 ? inSimplified : found;
        }

        /// <summary>岛 i 单独简化的 Rᵢ′（resolution 为 0 时为岛本身）。</summary>
        public PolygonSet Simplified(int i)
        {
            if (_simplified[i] is not { } ri)
            {
                ri = SimplifiedRegion(PolygonSet.Create([r[i]]), resolutionNm, ro, ct);
                _simplified[i] = ri;
                _simplifiedBoxes[i] = BoxesOf(ri);
            }

            return ri;
        }
    }

    private static void ClassifyTop(
        PolygonSet r,
        BoundingBox2[] boxes,
        PolygonSet upper,
        bool hasUpperLayer,
        in WallParameters p,
        in RegionOptions ro,
        int[] neff,
        bool[] topOne,
        List<TopPartialReport> partial,
        bool[] split)
    {
        int n = r.Count;
        int loops = p.Loops;
        if (p.OneWallFirstLayer)
        {
            // only_one_wall_first_layer〔Lix `PerimeterGenerator.cpp`：首层整层单墙，先于顶面单墙判定，后者因 loop_number = 0 不再施加〕。
            Array.Fill(neff, 1);
            if (p.OnlyOneWallTop && p.TopShellLayers > 0 && upper.Count == 0 && !hasUpperLayer)
            {
                Array.Fill(topOne, true);
            }

            return;
        }

        if (!p.OnlyOneWallTop || p.TopShellLayers <= 0)
        {
            Array.Fill(neff, p.Loops);
            return;
        }

        // 最高层（没有上一层）整层单墙；上一层存在而截面为空时各岛都是整岛顶面（下面 WholeTop），不按最高层。
        if (upper.Count == 0 && !hasUpperLayer)
        {
            Array.Fill(neff, 1);
            Array.Fill(topOne, true);
            return;
        }

        if (upper.Count == 0)
        {
            for (int i = 0; i < n; i++)
            {
                WholeTop(i);
            }

            return;
        }

        // 逐岛先按岛的包围盒预筛上一层（NearBox）〔原版同处按岛包围盒裁 upper_slices〕。多彩模型一层可有数千岛、上一层数千多边形，不筛时每岛都对整层求布尔（一层 3297 岛 × 8432 多边形 ≈ 164 s）。
        for (int i = 0; i < n; i++)
        {
            PolygonSet near = NearBox.Select(upper, boxes[i]);
            if (near.Count == 0)
            {
                WholeTop(i);
                continue;
            }

            PolygonSet island = PolygonSet.Create([r[i]]);
            PolygonSet dif = RegionOps.Difference(RingInput.FromSet(island), FillRule.NonZero, RingInput.FromSet(near), FillRule.NonZero, ro);
            Int128 difArea2 = dif.Area2();
            if (difArea2 == Int128.Zero)
            {
                neff[i] = p.Loops; // 完全覆盖：不是顶面
                continue;
            }

            PolygonSet inter = RegionOps.Intersection(RingInput.FromSet(island), FillRule.NonZero, RingInput.FromSet(near), FillRule.NonZero, ro);
            if (inter.Area2() == Int128.Zero)
            {
                WholeTop(i);
            }
            else
            {
                // 部分顶面：N ≥ 2 时拆分（内墙只在非顶面区 A），报告只作信息。
                neff[i] = p.Loops;
                split[i] = p.Loops >= 2;
                partial.Add(new TopPartialReport(i, difArea2));
            }
        }

        // 整岛顶面（非末层）：N ≥ 2 时同样走拆分（整岛顶面是 A 为空的特例；原版不区分整岛与部分），N = 1 时只有外墙。
        void WholeTop(int i)
        {
            if (loops >= 2)
            {
                neff[i] = loops;
                split[i] = true;
            }
            else
            {
                neff[i] = 1;
                topOne[i] = true;
            }
        }
    }

    /// <summary>细小特征报告：(a) 没有任何第 1 圈环的岛数及净面积和；(b) 窄岛数；(d) area(R′) − area(F₁ ⊕ 半线宽)（<paramref name="simplified"/> 为 R′，非窄岛按 d₁、窄岛按
    /// r(w_s/2)，带符号）。均为二倍面积，只作信息。</summary>
    private static ThinFeatureReport ThinReport(PolygonSet r, PolygonSet simplified, FirstWallParts first, int[] f1Owners, int[] narrowOwners, in WallParameters p, in OffsetOptions oo, bool perSurface = false)
    {
        PolygonSet f1 = first.Normal;
        var hasWall = new bool[r.Count];
        foreach (int o in f1Owners)
        {
            hasWall[o] = true;
        }

        var isNarrow = new bool[r.Count];
        int narrowIslands = 0;
        foreach (int o in narrowOwners)
        {
            hasWall[o] = true;
            if (!isNarrow[o])
            {
                isNarrow[o] = true;
                narrowIslands++;
            }
        }

        int missing = 0;
        Int128 missingArea2 = Int128.Zero;
        for (int i = 0; i < r.Count; i++)
        {
            if (!hasWall[i])
            {
                missing++;
                missingArea2 += r[i].Area2();
            }
        }

        Int128 covered = Int128.Zero;
        PolygonSet normalBand = PolygonSet.Empty;
        if (f1.Count > 0)
        {
            long d1 = WallSpacing.CenterDistanceNm(1, p.OuterWidthNm, p.InnerWidthNm, p.LayerHeightNm);
            normalBand = RegionOps.Offset(RingInput.FromSet(f1), d1, oo);
            covered = normalBand.Area2();
        }

        if (first.Narrow.Count > 0)
        {
            PolygonSet narrowBand = RegionOps.Offset(RingInput.FromSet(first.Narrow), HalfOf(first.NarrowWidthNm), oo);
            if (perSurface && normalBand.Count > 0)
            {
                // 逐面出墙时两类覆盖带可在缝处压叠（各面 Rᵢ′ 可互相伸入 ≤ r_s），按并求面积。
                covered = RegionOps.Union(RingInput.FromRings([.. RingsOf(normalBand), .. RingsOf(narrowBand)]), FillRule.NonZero, oo.Region with { AssumeCanonical = false }).Area2();
            }
            else
            {
                covered += narrowBand.Area2(); // 与非窄岛的覆盖带分属不同的岛，不相交
            }
        }

        return new ThinFeatureReport(missing, missingArea2, simplified.Area2() - covered) { NarrowIslands = narrowIslands };
    }

    /// <summary>环上与 <paramref name="p"/> 各分量相差都不超过 <paramref name="tol"/>（nm）的第一个顶点下标；没有时为 −1。</summary>
    private static int NearestVertex(Point2[] ring, Point2 p, long tol)
    {
        for (int i = 0; i < ring.Length; i++)
        {
            if (Math.Abs(ring[i].X - p.X) <= tol && Math.Abs(ring[i].Y - p.Y) <= tol)
            {
                return i;
            }
        }

        return -1;
    }

    private static int LoopAnchor(Point2[] ring) => ClipperFirst(ring);

    /// <summary>原版 Clipper1 输出环的首点＝ y 最小顶点（同 y 取 x 最大）在环序上的下一个顶点〔Lix TriangleMeshSlicer.cpp、PerimeterGenerator.cpp〕。与接缝用的 <see
    /// cref="SeamIndex"/>（y 最大）不同。</summary>
    internal static int ClipperFirst(ReadOnlySpan<Point2> ring)
    {
        int best = 0;
        for (int i = 1; i < ring.Length; i++)
        {
            if (ring[i].Y < ring[best].Y || (ring[i].Y == ring[best].Y && ring[i].X > ring[best].X))
            {
                best = i;
            }
        }

        return (best + 1) % ring.Length;
    }

    /// <summary>y 最大的顶点，y 相同取 x 最大。</summary>
    internal static int SeamIndex(ReadOnlySpan<Point2> ring)
    {
        int best = 0;
        for (int i = 1; i < ring.Length; i++)
        {
            Point2 a = ring[i];
            Point2 b = ring[best];
            if (a.Y > b.Y || (a.Y == b.Y && a.X > b.X))
            {
                best = i;
            }
        }

        return best;
    }

    /// <summary>切 Overhang wall（只加交点、不移点）之后按坐标找回接缝：必须恰好出现一次；否则为内部错误（严格简单环中坐标唯一）。</summary>
    internal static int FindUnique(Point2[] ring, Point2 seam)
    {
        int found = -1;
        int first = -1;
        for (int i = 0; i < ring.Length; i++)
        {
            if (ring[i] == seam)
            {
                if (found >= 0)
                {
                    found = -2;
                    break;
                }

                found = i;
                first = i;
            }
        }

        if (found == -2 && GeoBackendSelection.IsLibrary)
        {
            // 库直调后端：库的结果可有自接触顶点，同一坐标出现两次；原版直接以 Clipper 首点起算、无唯一性要求，取第一次出现处。
            return first;
        }

        if (found < 0)
        {
            throw new PipelineFailureException("wall seam vertex not found exactly once after the overhang split (S-WAL-000 3.3.3)");
        }

        return found;
    }

    /// <summary>岛归属规则：点 s 位于岛 i 的外轮廓内、且不在 i 的任何孔内。必须恰好一个，否则构造不一致（<c>E-WAL-ISLAND</c>）。</summary>
    internal static int IslandOf(Point2 s, PolygonSet r, BoundingBox2[] boxes)
    {
        int found = TryIslandOf(s, r, boxes);
        return found >= 0 ? found : throw IslandInconsistent();
    }

    private static PipelineFailureException IslandInconsistent() => new(
        GeoErrorCategory.ConstructionInconsistency,
        Messages.MessageTable.Text("E-WAL-ISLAND"));

    /// <summary>同 <see cref="IslandOf"/>，不抛出：没有为 −1，多于一个为 −2。</summary>
    private static int TryIslandOf(Point2 s, PolygonSet r, BoundingBox2[] boxes)
    {
        int found = -1;
        for (int i = 0; i < r.Count; i++)
        {
            BoundingBox2 b = boxes[i];
            if (s.X < b.Min.X || s.X > b.Max.X || s.Y < b.Min.Y || s.Y > b.Max.Y)
            {
                continue;
            }

            Polygon poly = r[i];
            if (Predicates.PointInRing(s, poly.Outer, FillRule.NonZero) != Containment.Inside)
            {
                continue;
            }

            bool inHole = false;
            for (int h = 0; h < poly.HoleCount && !inHole; h++)
            {
                inHole = Predicates.PointInRing(s, poly.Hole(h), FillRule.NonZero) != Containment.Outside;
            }

            if (inHole)
            {
                continue;
            }

            if (found >= 0)
            {
                found = -2;
                break;
            }

            found = i;
        }

        return found;
    }

    private static bool Disjoint(BoundingBox2 a, BoundingBox2 b) =>
        a.Max.X < b.Min.X || b.Max.X < a.Min.X || a.Max.Y < b.Min.Y || b.Max.Y < a.Min.Y;

    /// <summary>输出顺序：（岛，墙序号，环规范字典序）。</summary>
    private sealed class LoopOrder : IComparer<WallLoop>
    {
        public static readonly LoopOrder Instance = new();

        public int Compare(WallLoop? x, WallLoop? y)
        {
            int c = x!.Island.CompareTo(y!.Island);
            if (c != 0)
            {
                return c;
            }

            c = x.WallIndex.CompareTo(y.WallIndex);
            return c != 0 ? c : Canonical.CompareRings(x.Ring, y.Ring);
        }
    }
}
