using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Infill;

/// <summary>
/// 窄内部实心拆分（<c>detect_narrow_internal_solid_infill</c> = 1）〔照 Lix Fill.cpp：抗抖动过滤、split_solid_surface；
/// 算法源自另一开源切片器的 FillEnsuring，本实现只取行为、自写结构〕：
/// 内部实心区 A 在"填充线竖直"的坐标系中开运算（内缩 2s、外扩 3s）得核心区；间距 s 的竖直扫描线截核心区，保留长于 s 的段、滤掉抖动短段，
/// 逐列连成带状多边形，各带之并为常规区 N；窄区 W = A − N，W 中内缩 s/2 即空且外扩 0.3s 碰到 N 的碎块并回 N；有窄区时常规区取 (N ⊕ s/2) ∩ A。偏置照原版缺省 miter、斜接限 3。
/// </summary>
internal static class NarrowSolid
{
    private const long MaxShortLineNm = 4_000_000;   // 4 mm
    private const int MaxSkips = 2;
    private const int MinDepthForRemoval = 5;
    private const long SafetyOffsetNm = 10;          // 原版 ClipperSafetyOffset

    internal readonly record struct Result(PolygonSet Normal, PolygonSet Narrow);

    internal static Result Split(InfillGeometry geo, PolygonSet area, long spacingNm, double lineDeg)
    {
        if (area.Count == 0 || spacingNm <= 0)
        {
            return new Result(area, PolygonSet.Empty);
        }

        // 线竖直的坐标系：转 90° − θ（原版 aligning_angle = −(θ + 90°) + 180°）。
        double a = (90.0 - lineDeg) * Math.PI / 180.0;
        double cos = Math.Cos(a), sin = Math.Sin(a);
        PolygonSet rotated = Rotate(area, cos, sin);
        long s = spacingNm;

        // 逐块独立扫描与重建（原版按 fill.expolygons 逐个 ExPolygon）。
        var strips = new List<Point2[]>();
        for (int q = 0; q < rotated.Count; q++)
        {
            PolygonSet block = InfillGeometry.Island(rotated, q);
            PolygonSet inner = geo.Inter(block, geo.OffsetMiter(geo.OffsetMiter(block, -2 * s), 3 * s));
            inner = geo.OffsetMiter(inner, -(s / 2));
            List<(long Y0, long Y1)>[] sections = Sections(block, inner, s, out long[] xs);
            Filter(sections);
            strips.AddRange(Trace(sections, xs, s));
        }

        // union_safety_offset_ex：各带 miter 外扩 10 nm 求并。
        PolygonSet normalRot = geo.OffsetRingsMiter(strips, SafetyOffsetNm);
        PolygonSet normal = Rotate(normalRot, cos, -sin);
        PolygonSet narrow = geo.Diff(area, normal);

        // 小于一条线宽且碰到常规区的碎块并回常规区，判定集合随并回更新：原版把碎块追加到常规区列表、碰触判定用按包围盒裁过的列表，
        // 最后外扩时才合并；这里同样只记下并回的碎块，碰触判定逐个看常规区与已并回的碎块（只要空否，按包围盒预筛），不再每块对整层求并。
        var keepNarrow = new List<PolygonSet>();
        var merged = new List<PolygonSet> { normal };
        for (int q = 0; q < narrow.Count; q++)
        {
            PolygonSet piece = InfillGeometry.Island(narrow, q);
            if (geo.OffsetMiter(piece, -(s / 2)).Count == 0 && Touches(geo, merged, geo.OffsetMiter(piece, (long)Math.Floor((0.3 * s) + 0.5))))
            {
                merged.Add(piece);
            }
            else
            {
                keepNarrow.Add(piece);
            }
        }

        if (keepNarrow.Count == 0)
        {
            return new Result(area, PolygonSet.Empty);
        }

        normal = geo.Union(merged);
        PolygonSet normalOut = geo.Inter(geo.OffsetMiter(normal, s / 2), area);
        return new Result(normalOut, geo.Union(keepNarrow));
    }

    private static bool Touches(InfillGeometry geo, List<PolygonSet> sets, PolygonSet grown)
    {
        BoundingBox2 box = InfillGeometry.Box(grown);
        foreach (PolygonSet x in sets)
        {
            if (InfillGeometry.BoxesOverlap(box, InfillGeometry.Box(x)) && geo.InterArea2(grown, x) > 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 非直线族内部实心图案（同心、螺旋内收、平面路径族）的窄区拆分〔照 Lix Fill.cpp split_solid_surface 的非直线支〕：
    /// 逐块求"核心" = 块 ∩ opening(块, s, s)（miter，斜接限 3）；核心为空的整块为窄区，否则块 − 核心为窄区、块 ∩ 核心为常规区。
    /// 没有窄区时原样返回；全部为窄区时常规区为空（原版整组改为内部同心）。
    /// </summary>
    internal static Result SplitCore(InfillGeometry geo, PolygonSet area, long spacingNm)
    {
        if (area.Count == 0 || spacingNm <= 0)
        {
            return new Result(area, PolygonSet.Empty);
        }

        var normal = new List<PolygonSet>();
        var narrow = new List<PolygonSet>();
        for (int q = 0; q < area.Count; q++)
        {
            PolygonSet block = InfillGeometry.Island(area, q);
            PolygonSet inner = geo.Inter(block, geo.OffsetMiter(geo.OffsetMiter(block, -spacingNm), spacingNm));
            if (inner.Count == 0)
            {
                narrow.Add(block);
                continue;
            }

            narrow.Add(geo.Diff(block, inner));
            normal.Add(geo.Inter(block, inner));
        }

        PolygonSet narrowAll = geo.Union(narrow);
        if (narrowAll.Count == 0)
        {
            return new Result(area, PolygonSet.Empty);
        }

        PolygonSet normalAll = geo.Union(normal);
        return normalAll.Count == 0 ? new Result(PolygonSet.Empty, area) : new Result(normalAll, narrowAll);
    }

    /// <summary>
    /// 窄区的内部同心环：第一圈中心线在 W ⊖ s/2，之后每圈再内缩 s，均为闭合环，直到为空。
    /// 原版此处为 Arachne 变宽同心（ipConcentricInternal 走 use_arachne），本规格取等宽闭合环，差异另报。
    /// </summary>
    internal static List<Point2[]> Loops(InfillGeometry geo, PolygonSet narrow, long spacingNm)
    {
        var loops = new List<Point2[]>();
        PolygonSet cur = geo.OffsetMiter(narrow, -(spacingNm / 2));
        while (cur.Count > 0)
        {
            geo.Cancellation.ThrowIfCancellationRequested();
            loops.AddRange(InfillGeometry.Rings(cur));
            cur = geo.OffsetMiter(cur, -spacingNm);
        }

        return loops;
    }

    /// <summary>
    /// 窄区的 Arachne 变宽同心〔照 Lix FillConcentricInternal.cpp fill_surface_extrusion〕：
    /// 每块窄区以线距 s 为两种线宽、圈数 max(包围盒宽, 高)/s + 1 求变宽墙（min_bead_width 0.85d、min_feature_size 0.25d、过渡长 0.4 mm、
    /// 过渡角 10°、过渡偏差 0.25d、分布数 1，d 为全机最小喷嘴直径；其余取 WallToolPathsParams 缺省）；转带宽折线，闭合环从离物体原点最近的点起
    /// （原版 last_pos 恒为 (0, 0)），环尾剪去 <paramref name="loopClippingNm"/>（原版 ThickPolyline 未覆写 clip_end，只剪点、线宽表不动），按起点 chain_points 定序，再按
    /// variable_width 分段定宽。
    /// </summary>
    internal static List<GapFillLine> Concentric(InfillGeometry geo, PolygonSet outline, long spacingNm, long layerHeightNm, long arachneHeightNm, long minNozzleNm, long loopClippingNm, Point2 origin)
    {
        var thick = new List<Geo.SegmentVoronoi.ThickPolyline>();
        if (outline.Count == 0 || spacingNm <= 0)
        {
            return [];
        }

        double d = minNozzleNm / 1e6;
        var prm = new Walls.Arachne.ArachneParams(
            (float)(0.85 * d), (float)(0.25 * d), 0.5f, 0.4f, 10f, (float)(0.25 * d), 1, false, 500_000, 25_000);
        for (int q = 0; q < outline.Count; q++)
        {
            geo.Cancellation.ThrowIfCancellationRequested();
            PolygonSet piece = InfillGeometry.Island(outline, q);
            long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
            foreach (Point2 p in piece[0].Outer)
            {
                minX = Math.Min(minX, p.X);
                minY = Math.Min(minY, p.Y);
                maxX = Math.Max(maxX, p.X);
                maxY = Math.Max(maxY, p.Y);
            }

            int loops = (int)(Math.Max(maxX - minX, maxY - minY) / spacingNm) + 1;
            var wtp = new Walls.Arachne.WallToolPaths(piece, spacingNm, spacingNm, loops, 0, arachneHeightNm, prm, geo.Options);
            int first = thick.Count;
            foreach (List<Walls.Arachne.ExtrusionLine> loop in wtp.GetToolPaths())
            {
                foreach (Walls.Arachne.ExtrusionLine ex in loop)
                {
                    if (ex.Junctions.Count < 2)
                    {
                        continue;
                    }

                    Geo.SegmentVoronoi.ThickPolyline tp = ToThick(ex);
                    if (ex.IsClosed && tp.Points[0] == tp.Points[^1] && tp.Widths[0] == tp.Widths[^1])
                    {
                        tp = StartNearest(tp, origin, false);
                    }

                    thick.Add(tp);
                }
            }

            // 环尾剪短，留有效折线（≥ 2 点），按起点 chain_points 定序（原版 reorder_by_shortest_traverse）。
            var kept = new List<Geo.SegmentVoronoi.ThickPolyline>();
            for (int i = first; i < thick.Count; i++)
            {
                if (ClipEnd(thick[i], loopClippingNm) is { } c)
                {
                    kept.Add(c);
                }
            }

            // 原版每块之后对累计的全部折线重排（reorder_by_shortest_traverse 作用于 thick_polylines_out 整体）。
            thick.RemoveRange(first, thick.Count - first);
            thick.AddRange(kept);
            var starts = new List<Point2>(thick.Count);
            foreach (Geo.SegmentVoronoi.ThickPolyline k in thick)
            {
                starts.Add(k.Points[0]);
            }

            var reordered = new List<Geo.SegmentVoronoi.ThickPolyline>(thick.Count);
            foreach (int i in Paths.ShortestPath.ChainPoints(starts))
            {
                reordered.Add(thick[i]);
            }

            thick = reordered;
        }

        return GapFill.VariableWidth(thick, layerHeightNm, gapFill: false);
    }

    /// <summary>
    /// 顶 / 底面满密度同心〔照 Lix FillConcentric.cpp（Arachne 一支）、FillBase.cpp fill_surface_arachne〕：
    /// 填充块按 −s/2 内缩后逐块外扩 s/2，以线距 s 为两种线宽、圈数 max(包围盒宽, 高)/s + 1 求变宽墙
    /// （min_bead_width 0.85d、min_feature_size 0.25d、过渡长 1.0d、过渡角 10°、过渡偏差 0.25d、分布数 1）；闭合环从上一条末点（从物体原点起逐条更新，原版 last_pos）的最近点起，
    /// 环尾剪去 <paramref name="loopClippingNm"/>，按起点 chain_points 重排累计的全部折线，最后按 variable_width 分段定宽。
    /// 与窄区同心（<see cref="Concentric"/>）的差别：先内缩后外扩、过渡长 1.0d、末点逐条更新。
    /// </summary>
    internal static List<GapFillLine> SurfaceConcentric(InfillGeometry geo, PolygonSet area, long spacingNm, long layerHeightNm, long arachneHeightNm, long minNozzleNm, long loopClippingNm, Point2 origin,
        SurfaceFillOrder order = SurfaceFillOrder.Default)
    {
        var thick = new List<Geo.SegmentVoronoi.ThickPolyline>();
        if (area.Count == 0 || spacingNm <= 0)
        {
            return [];
        }

        double d = minNozzleNm / 1e6;
        var prm = new Walls.Arachne.ArachneParams(
            (float)(0.85 * d), (float)(0.25 * d), 0.5f, (float)(1.0 * d), 10f, (float)(0.25 * d), 1, false, 500_000, 25_000);
        long half = (long)Numerics.Rounding.HalfUp(spacingNm, 2);
        PolygonSet shrunk = geo.OffsetMiter(area, -half);
        for (int q = 0; q < shrunk.Count; q++)
        {
            geo.Cancellation.ThrowIfCancellationRequested();
            PolygonSet piece = InfillGeometry.Island(shrunk, q);
            long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
            foreach (Point2 p in piece[0].Outer)
            {
                minX = Math.Min(minX, p.X);
                minY = Math.Min(minY, p.Y);
                maxX = Math.Max(maxX, p.X);
                maxY = Math.Max(maxY, p.Y);
            }

            int loops = (int)(Math.Max(maxX - minX, maxY - minY) / spacingNm) + 1;
            PolygonSet grown = geo.OffsetMiter(piece, half);
            var wtp = new Walls.Arachne.WallToolPaths(grown, spacingNm, spacingNm, loops, 0, arachneHeightNm, prm, geo.Options);
            int first = thick.Count;
            Point2 last = origin;
            var all = new List<Walls.Arachne.ExtrusionLine>();
            foreach (List<Walls.Arachne.ExtrusionLine> loop in wtp.GetToolPaths())
            {
                all.AddRange(loop);
            }

            if (order != SurfaceFillOrder.Default)
            {
                // 原版 std::stable_sort 按 inset_idx：outward 降序（最内先）、inward 升序（最外先）。OrderBy 为稳定排序。
                bool outward = order == SurfaceFillOrder.Outward;
                all = [.. System.Linq.Enumerable.OrderBy(all, ex => outward ? -ex.InsetIdx : ex.InsetIdx)];
            }

            {
                foreach (Walls.Arachne.ExtrusionLine ex in all)
                {
                    if (ex.Junctions.Count == 0)
                    {
                        continue;
                    }

                    Geo.SegmentVoronoi.ThickPolyline tp = ex.Junctions.Count < 2 ? new Geo.SegmentVoronoi.ThickPolyline([ex.Junctions[0].P], [], false, false) : ToThick(ex);
                    if (ex.IsClosed && tp.Points.Length > 1 && tp.Points[0] == tp.Points[^1] && tp.Widths[0] == tp.Widths[^1])
                    {
                        tp = StartNearest(tp, last, true); // 原版 ThickPolyline::start_at_index：首末点与线宽相同时旋转
                    }

                    thick.Add(tp);
                    last = tp.Points[^1];
                }
            }

            var kept = new List<Geo.SegmentVoronoi.ThickPolyline>();
            for (int i = first; i < thick.Count; i++)
            {
                if (thick[i].Points.Length >= 2 && ClipEnd(thick[i], loopClippingNm) is { } c)
                {
                    kept.Add(c);
                }
            }

            thick.RemoveRange(first, thick.Count - first);
            thick.AddRange(kept);
            if (order != SurfaceFillOrder.Default)
            {
                continue; // 原版 forced_fill_order 时不做 reorder_by_shortest_traverse
            }

            var starts = new List<Point2>(thick.Count);
            foreach (Geo.SegmentVoronoi.ThickPolyline k in thick)
            {
                starts.Add(k.Points[0]);
            }

            var reordered = new List<Geo.SegmentVoronoi.ThickPolyline>(thick.Count);
            foreach (int i in Paths.ShortestPath.ChainPoints(starts))
            {
                reordered.Add(thick[i]);
            }

            thick = reordered;
        }

        return GapFill.VariableWidth(thick, layerHeightNm, gapFill: false);
    }

    /// <summary>
    /// 顶 / 底面非满密度同心〔照 Lix FillConcentric.cpp、ClipperUtils.cpp〕：
    /// 填充块按 −s/2 内缩后逐块：第一圈为块本身，之后 last = (last ⊖ (d + ⌊s/2⌋)) ⊕ ⌊s/2⌋（斜接 3，d = ⌊s / density⌋，float 精度）直到为空；
    /// 全部环奇偶求并成孔洞树，按外环首点 chain_points 先外后内（孔环翻成逆时针）；逐环从上一条末点的最近点切开（上一条末点从物体原点起），
    /// 环尾剪去 <paramref name="loopClippingNm"/>；线宽一律取线距，不重排。圆角平滑对顶 / 底面不起作用（smooth_factor 为 0）。
    /// </summary>
    internal static List<GapFillLine> SurfacePartialConcentric(InfillGeometry geo, PolygonSet area, long spacingNm, double densityPercent, long layerHeightNm, long loopClippingNm, Point2 origin,
        SurfaceFillOrder order = SurfaceFillOrder.Default)
    {
        if (area.Count == 0 || spacingNm <= 0)
        {
            return [];
        }

        float density = (float)(0.01 * (float)densityPercent); // 原版 params.density = float(0.01 * float(面密度))
        return GapFill.VariableWidth(ClassicConcentric(geo, area, spacingNm, density, multiline: 1, loopClippingNm, origin, outward: order == SurfaceFillOrder.Outward), layerHeightNm, gapFill: false);
    }

    /// <summary>
    /// 稀疏同心〔照 Lix FillConcentric.cpp、Fill.cpp〕：原版对 ipConcentric 一律 use_arachne，稀疏密度 ≤ 99.99%（float）时走经典偏置环
    /// （<see cref="ClassicConcentric"/>，带 <c>fill_multiline</c>），密度 &gt; 99.99% 时走 Arachne 一支（<see cref="SurfaceConcentric"/>）。
    /// 圆角平滑（<c>sparse_infill_smooth_factor</c>）照原版只在经典偏置环一支施加（<paramref name="smoothFactor"/>）。稀疏不补间隙（原版 _create_gap_fill 要求 density ≥ 1）。
    /// </summary>
    internal static List<GapFillLine> SparseConcentric(InfillGeometry geo, PolygonSet area, long spacingNm, double densityPercent, int multiline, long layerHeightNm, long arachneHeightNm, long minNozzleNm, long loopClippingNm, Point2 origin,
        double smoothFactor = 0, double smoothTolerance = 0)
    {
        if (area.Count == 0 || spacingNm <= 0)
        {
            return [];
        }

        float density = (float)(0.01 * densityPercent); // 原版 params.density = float(0.01 * surface_fill.params.density)
        if (density > 0.9999f)
        {
            return SurfaceConcentric(geo, area, spacingNm, layerHeightNm, arachneHeightNm, minNozzleNm, loopClippingNm, origin);
        }

        return GapFill.VariableWidth(ClassicConcentric(geo, area, spacingNm, density, multiline, loopClippingNm, origin, smoothFactor, smoothTolerance), layerHeightNm, gapFill: false);
    }

    /// <summary>
    /// 支撑的同心写法（界面 concentric，或 auto 配可溶界面耗材）〔照 Lix SupportParameters.hpp、SupportCommon.cpp〕：
    /// fill_surface（不走 Arachne），density 为单精度，dont_adjust，loop_clipping 未设（0）。对一块区域按 <see cref="ClassicConcentric"/> 出环，返回开放折线（首点重复在末尾）。
    /// </summary>
    internal static List<Point2[]> SupportConcentric(InfillGeometry geo, PolygonSet area, long spacingNm, double density, Point2 origin)
    {
        var result = new List<Point2[]>();
        float d = (float)density;
        if (area.Count == 0 || spacingNm <= 0 || !(d > 0))
        {
            return result;
        }

        foreach (Geo.SegmentVoronoi.ThickPolyline tp in ClassicConcentric(geo, area, spacingNm, d, multiline: 1, 0, origin))
        {
            result.Add(tp.Points);
        }

        return result;
    }

    /// <summary>
    /// 同心熨烫〔照 Lix Fill.cpp make_ironing：f = FillConcentric，fill_surface，density 1，overlap 0，loop_clipping 未设（0）；
    /// FillBase.hpp 的 dont_adjust 缺省 true，故线距不调整〕：对一块熨烫区按 <see cref="ClassicConcentric"/> 出环，返回开放折线（首点重复在末尾）。
    /// </summary>
    internal static List<Point2[]> IroningConcentric(InfillGeometry geo, PolygonSet area, long spacingNm, Point2 origin)
    {
        var result = new List<Point2[]>();
        if (area.Count == 0 || spacingNm <= 0)
        {
            return result;
        }

        foreach (Geo.SegmentVoronoi.ThickPolyline tp in ClassicConcentric(geo, area, spacingNm, 1f, multiline: 1, 0, origin))
        {
            result.Add(tp.Points);
        }

        return result;
    }

    /// <summary>
    /// 经典同心环〔照 Lix FillBase.cpp fill_surface、FillConcentric.cpp、ClipperUtils.cpp〕：
    /// 填充区按 −s/2 内缩（Clipper1 offset_ex）后逐块：min = s·n，d = ⌊min / density⌋（float）；本函数的调用方都不调整线距；
    /// 块按 −0.5·(n − 1)·s 内缩为第一圈，之后 last = (last ⊖ (d + ⌊min/2⌋)) ⊕ ⌊min/2⌋（斜接 3）直到为空；
    /// 全部环奇偶求并成孔洞树，按外环首点 chain_points 先外后内（孔环翻成逆时针）；逐环从上一条末点的最近点切开（上一条末点从物体原点起）；
    /// n &gt; 1 时按 <see cref="MultilineFill"/> 偏移复制；环尾剪去 <paramref name="loopClippingNm"/>。线宽表一律取线距 s。
    /// 圆角平滑〔照 Lix FillConcentric.cpp〕：求并之前按 <see cref="CornerSmoother.SmoothPolygons"/> 圆角，伸长上限 0.5·d，且只在替代曲线的弦上 1/4、1/2、3/4 三点都在第一圈区域内时圆角；系数 0 不动。
    /// 偏差：原版 multiline_fill 作用于整个 polylines_out，内缩后分成多块时前面各块的线会被再次偏移复制（重复挤出）；本实现逐块复制。
    /// </summary>
    private static List<Geo.SegmentVoronoi.ThickPolyline> ClassicConcentric(
        InfillGeometry geo, PolygonSet area, long spacingNm, float density, int multiline, long loopClippingNm, Point2 origin,
        double smoothFactor = 0, double smoothTolerance = 0, bool outward = false)
    {
        var thick = new List<Geo.SegmentVoronoi.ThickPolyline>();
        long minSpacing = spacingNm * multiline; // coord_t min_spacing = scale_(this->spacing) * params.multiline
        long distance = (long)(minSpacing / density);

        // 我方上游偶有自接触的零面积碎片（同一顶点出现两次的细刺），原版的面没有；Clipper1 内缩这种近乎共线的环时会在锐角处生出约 s/2 大小的方块、越出填充区。
        // 内缩 s/2 后非空的块至少含一个直径 s 的圆（面积 π·s²/4），故净面积 < s²/2 的块内缩后必为空：先把这些块去掉，正常输入的结果不变。
        area = DropTiny(area, spacingNm);

        // 偏置照原版走 Clipper1（offset_ex / offset2_ex，斜接 3），环的顶点与起点随之与原版相同。
        PolygonSet shrunk = Support.ClassicGeo.OffsetEx(area, -(float)(0.5 * spacingNm));
        for (int q = 0; q < shrunk.Count; q++)
        {
            geo.Cancellation.ThrowIfCancellationRequested();
            PolygonSet piece = InfillGeometry.Island(shrunk, q);
            PolygonSet last = Support.ClassicGeo.OffsetEx(piece, multiline > 1 ? -(float)(0.5 * (multiline - 1) * spacingNm) : 0f); // n = 1 时原版偏置 0（取块本身的规范形式）
            PolygonSet contracted = last;
            var ringPoints = new List<Point2[]>();
            while (last.Count > 0)
            {
                for (int i = 0; i < last.Count; i++)
                {
                    foreach (Point2[] r in last[i].Rings())
                    {
                        ringPoints.Add(r);
                    }
                }

                last = Support.ClassicGeo.Offset2Ex(last, -(float)(distance + (minSpacing / 2)), (float)(minSpacing / 2));
            }

            if (CornerSmoother.Sanitize(smoothFactor) != 0)
            {
                CornerSmoother.SmoothPolygons(ringPoints, smoothFactor, smoothTolerance, 0.5 * distance, (from, to) => CornerStaysInside(contracted, from, to));
            }

            var rings = new List<List<Geo.Region.Clipper.Clipper1.IntPoint>>(ringPoints.Count);
            foreach (Point2[] r in ringPoints)
            {
                rings.Add(Geo.Region.Clipper.Clipper1Ops.ToPath(r));
            }

            var loops = new List<Point2[]>();
            OutsideIn(Geo.Region.Clipper.Clipper1Ops.UnionTree(rings, Geo.Region.Clipper.Clipper1.PolyFillType.pftEvenOdd).Childs, loops);
            if (outward)
            {
                loops.Reverse(); // 填充顺序 outward：最内环先打
            }
            var polylines = new List<Point2[]>(loops.Count);
            Point2 from = origin;
            foreach (Point2[] loop in loops)
            {
                if (loop.Length == 0)
                {
                    continue;
                }

                int best = NearestPointIndex(loop, loop.Length, from);

                // split_at_index：从最近点起绕一圈，首点重复在末尾。
                var pts = new Point2[loop.Length + 1];
                for (int i = 0; i <= loop.Length; i++)
                {
                    pts[i] = loop[(best + i) % loop.Length];
                }

                polylines.Add(pts);
                from = pts[^1];
            }

            polylines = MultilineFill.Apply(polylines, multiline, spacingNm, geo.Cancellation);
            foreach (Point2[] pts in polylines)
            {
                var ws = new double[2 * Math.Max(pts.Length - 1, 0)];
                Array.Fill(ws, spacingNm);
                var tp = new Geo.SegmentVoronoi.ThickPolyline(pts, ws, false, false);
                if (pts.Length >= 2 && ClipEnd(tp, loopClippingNm) is { } c && c.Points.Length >= 2)
                {
                    thick.Add(c);
                }
            }
        }

        return thick;
    }

    /// <summary>
    /// 原版 corner_stays_inside：替代曲线两端的直弦上 t = 0.25、0.5、0.75 三点（坐标截断取整）
    /// 都落在某个第一圈区域内（ExPolygon::contains：外环含边界、孔不含边界，按 Clipper PointInPolygon）。
    /// </summary>
    private static bool CornerStaysInside(PolygonSet contracted, Vec2d from, Vec2d to)
    {
        foreach (double t in (ReadOnlySpan<double>)[0.25, 0.5, 0.75])
        {
            Vec2d sample = from + (t * (to - from));
            var point = new Geo.Region.Clipper.Clipper1.IntPoint((long)sample.X, (long)sample.Y);
            bool inside = false;
            for (int i = 0; i < contracted.Count && !inside; i++)
            {
                inside = ExPolygonContains(contracted[i], point);
            }

            if (!inside)
            {
                return false;
            }
        }

        return true;
    }

    private static bool ExPolygonContains(Polygon region, Geo.Region.Clipper.Clipper1.IntPoint point)
    {
        int c = Geo.Region.Clipper.Clipper1.Clipper.PointInPolygon(point, Geo.Region.Clipper.Clipper1Ops.ToPath(region.Outer));
        if (c == 0)
        {
            return false; // 外环外（边界上按含）
        }

        for (int h = 0; h < region.HoleCount; h++)
        {
            int ch = Geo.Region.Clipper.Clipper1.Clipper.PointInPolygon(point, Geo.Region.Clipper.Clipper1Ops.ToPath(region.Hole(h)));
            if (ch == 1)
            {
                return false; // 孔内（孔边界上按不在孔内）
            }
        }

        return true;
    }

    private static PolygonSet DropTiny(PolygonSet area, long spacingNm)
    {
        Int128 min = (Int128)spacingNm * spacingNm;
        List<Polygon>? kept = null;
        for (int i = 0; i < area.Count; i++)
        {
            Polygon poly = area[i];
            Int128 a2 = Exact.Area2(poly.Outer);
            for (int h = 0; h < poly.HoleCount; h++)
            {
                a2 += Exact.Area2(poly.Hole(h));
            }

            bool tiny = a2 < min;
            if (tiny && kept is null)
            {
                kept = new List<Polygon>(area.Count);
                for (int j = 0; j < i; j++)
                {
                    kept.Add(area[j]);
                }
            }

            if (!tiny)
            {
                kept?.Add(area[i]);
            }
        }

        return kept is null ? area : PolygonSet.Create(kept);
    }

    // 原版 traverse_pt_outside_in：同层结点按外环首点 chain_points 排序，先放本结点（孔翻成逆时针），再递归其子结点。
    internal static void OutsideIn(List<Geo.Region.Clipper.Clipper1.PolyNode> nodes, List<Point2[]> output)
    {
        var starts = new List<Point2>(nodes.Count);
        foreach (Geo.Region.Clipper.Clipper1.PolyNode n in nodes)
        {
            starts.Add(n.Contour.Count > 0 ? new Point2(n.Contour[0].X, n.Contour[0].Y) : default);
        }

        foreach (int i in Paths.ShortestPath.ChainPoints(starts))
        {
            Geo.Region.Clipper.Clipper1.PolyNode n = nodes[i];
            var ring = new Point2[n.Contour.Count];
            for (int k = 0; k < ring.Length; k++)
            {
                ring[k] = new Point2(n.Contour[k].X, n.Contour[k].Y);
            }

            if (n.IsHole)
            {
                Array.Reverse(ring);
            }

            output.Add(ring);
            OutsideIn(n.Childs, output);
        }
    }

    internal static Geo.SegmentVoronoi.ThickPolyline ToThick(Walls.Arachne.ExtrusionLine ex)
    {
        int n = ex.Junctions.Count;
        var pts = new Point2[n];
        var ws = new double[2 * (n - 1)];
        for (int i = 0; i < n; i++)
        {
            pts[i] = ex.Junctions[i].P;
            if (i > 0)
            {
                ws[(2 * (i - 1))] = ex.Junctions[i - 1].W;
                ws[(2 * (i - 1)) + 1] = ex.Junctions[i].W;
            }
        }

        return new Geo.SegmentVoronoi.ThickPolyline(pts, ws, false, false);
    }

    /// <summary>
    /// 原版 <c>Point::nearest_point_index</c>〔Lix 3bd21e04 `Point.cpp`〕：前 <paramref name="count"/> 个点中离 <paramref name="from"/> 最近者；先比 x 距离再比全距离，
    /// 相等时取后者（平局取最后一个），距离 &lt; EPSILON 即停（恰重合取第一个）。
    /// </summary>
    private static int NearestPointIndex(Point2[] points, int count, Point2 from)
    {
        int best = 0;
        double bestD = -1;
        for (int i = 0; i < count; i++)
        {
            double dx = (double)points[i].X - from.X, dy = (double)points[i].Y - from.Y;
            double dd = dx * dx;
            if (bestD != -1 && dd > bestD)
            {
                continue;
            }

            dd += dy * dy;
            if (bestD != -1 && dd > bestD)
            {
                continue;
            }

            best = i;
            bestD = dd;
            if (bestD < 1e-4)
            {
                break;
            }
        }

        return best;
    }

    /// <summary>
    /// 闭合带宽环改从离 <paramref name="origin"/> 最近的点起，线宽表按 2·idx 同步旋转（原版 <c>ThickPolyline::start_at_index</c> /
    /// <c>FillConcentricInternal</c> 的旋转，最近点照 <see cref="NearestPointIndex"/>：平局取最后一个）。
    /// <paramref name="withClosing"/>：原版 FillConcentric 连重复的末点一起找（首点为最近之一时末点按平局胜出，<c>start_at_index</c> 末点不旋转）；
    /// FillConcentricInternal 先去掉末点再找。
    /// </summary>
    private static Geo.SegmentVoronoi.ThickPolyline StartNearest(Geo.SegmentVoronoi.ThickPolyline tp, Point2 origin, bool withClosing)
    {
        int m = tp.Points.Length - 1; // 去掉重复的末点
        int best = NearestPointIndex(tp.Points, withClosing ? m + 1 : m, origin);
        if (best == m)
        {
            return tp; // start_at_index(index + 1 == size)：不动
        }

        var pts = new Point2[m + 1];
        var ws = new double[tp.Widths.Length];
        for (int i = 0; i < m; i++)
        {
            pts[i] = tp.Points[(best + i) % m];
        }

        pts[m] = pts[0];
        for (int i = 0; i < ws.Length; i++)
        {
            ws[i] = tp.Widths[(i + (2 * best)) % ws.Length];
        }

        return tp with { Points = pts, Widths = ws };
    }

    /// <summary>原版 Polyline::clip_end（只剪点，ThickPolyline 未覆写，线宽表取前 2·(点数 − 1) 项即原版按段用到的部分）；不足两点返回 null。</summary>
    private static Geo.SegmentVoronoi.ThickPolyline? ClipEnd(Geo.SegmentVoronoi.ThickPolyline tp, double distance)
    {
        var pts = new List<Point2>(tp.Points);
        while (distance > 0)
        {
            Point2 last = pts[^1];
            pts.RemoveAt(pts.Count - 1);
            if (pts.Count == 0)
            {
                return null;
            }

            double vx = (double)pts[^1].X - last.X, vy = (double)pts[^1].Y - last.Y;
            double lsqr = (vx * vx) + (vy * vy);
            if (lsqr > distance * distance)
            {
                double t = distance / Math.Sqrt(lsqr);
                pts.Add(new Point2((long)(last.X + (vx * t)), (long)(last.Y + (vy * t)))); // 原版 cast<coord_t> 截断
                break;
            }

            distance -= Math.Sqrt(lsqr);
        }

        if (pts.Count < 2)
        {
            return null;
        }

        var ws = new double[2 * (pts.Count - 1)];
        Array.Copy(tp.Widths, ws, Math.Min(ws.Length, tp.Widths.Length));
        return tp with { Points = [.. pts], Widths = ws };
    }

    private static PolygonSet Rotate(PolygonSet set, double cos, double sin)
    {
        var rings = new List<(Point2[] Outer, Point2[][] Holes)>(set.Count);
        for (int i = 0; i < set.Count; i++)
        {
            Point2[] outer = RotateRing(set[i].Outer, cos, sin);
            var holes = new Point2[set[i].HoleCount][];
            for (int h = 0; h < holes.Length; h++)
            {
                holes[h] = RotateRing(set[i].Hole(h), cos, sin);
            }

            rings.Add((outer, holes));
        }

        // 取整后可能不再规范：按环重新求并（非零）。
        var all = new List<Point2[]>();
        foreach ((Point2[] o, Point2[][] hs) in rings)
        {
            all.Add(o);
            all.AddRange(hs);
        }

        return RegionOps.Union(RingInput.FromRings(all), FillRule.NonZero, default);
    }

    private static Point2[] RotateRing(ReadOnlySpan<Point2> ring, double cos, double sin)
    {
        var r = new Point2[ring.Length];
        for (int i = 0; i < ring.Length; i++)
        {
            double x = ring[i].X, y = ring[i].Y;
            r[i] = new Point2(Round((x * cos) - (y * sin)), Round((x * sin) + (y * cos)));
        }

        return r;
    }

    private static long Round(double v) => (long)Math.Floor(v + 0.5);

    /// <summary>竖直扫描线 x = x_min + i·s（i &lt; ⌈宽/s⌉）截核心区：相邻交点之间中点在区内、长于 s 的段。</summary>
    private static List<(long Y0, long Y1)>[] Sections(PolygonSet a, PolygonSet inner, long s, out long[] xs)
    {
        long minX = long.MaxValue, maxX = long.MinValue;
        for (int i = 0; i < a.Count; i++)
        {
            foreach (Point2 p in a[i].Outer)
            {
                minX = Math.Min(minX, p.X);
                maxX = Math.Max(maxX, p.X);
            }
        }

        int n = minX > maxX ? 0 : (int)((maxX - minX + s - 1) / s);
        xs = new long[n];
        var result = new List<(long, long)>[n];
        List<Point2[]> rings = InfillGeometry.Rings(inner);
        for (int i = 0; i < n; i++)
        {
            long x = minX + (i * s);
            xs[i] = x;
            var ys = new List<double>();
            foreach (Point2[] r in rings)
            {
                for (int e = 0; e < r.Length; e++)
                {
                    Point2 p = r[e], q = r[(e + 1) % r.Length];
                    if ((p.X <= x && x < q.X) || (q.X <= x && x < p.X))
                    {
                        ys.Add(p.Y + ((double)(q.Y - p.Y) * (x - p.X) / (q.X - p.X)));
                    }
                }
            }

            Collections.StableSort.Sort(ys);
            var segs = new List<(long, long)>();
            for (int k = 0; k + 1 < ys.Count; k++)
            {
                double mid = (ys[k] + ys[k + 1]) / 2;
                if (Inside(rings, x, mid) && ys[k + 1] - ys[k] > s)
                {
                    segs.Add((Round(ys[k]), Round(ys[k + 1])));
                }
            }

            result[i] = segs;
        }

        return result;
    }

    private static bool Inside(List<Point2[]> rings, double x, double y)
    {
        foreach (Point2[] r in rings)
        {
            for (int e = 0; e < r.Length; e++)
            {
                Point2 p = r[e], q = r[(e + 1) % r.Length];
                if (Math.Min(p.X, q.X) <= x && x <= Math.Max(p.X, q.X) && Math.Min(p.Y, q.Y) <= y && y <= Math.Max(p.Y, q.Y) && Math.Abs(Cross(p, q, x, y)) <= 1e-9 * Math.Max(1.0, Math.Abs(q.X - p.X) + Math.Abs(q.Y - p.Y)))
                {
                    return false;
                }
            }
        }

        int winding = 0;
        foreach (Point2[] r in rings)
        {
            for (int e = 0; e < r.Length; e++)
            {
                Point2 p = r[e], q = r[(e + 1) % r.Length];
                if (p.Y <= y)
                {
                    if (q.Y > y && Cross(p, q, x, y) > 0)
                    {
                        winding++;
                    }
                }
                else if (q.Y <= y && Cross(p, q, x, y) < 0)
                {
                    winding--;
                }
            }
        }

        return winding != 0;
    }

    private static double Cross(Point2 p, Point2 q, double x, double y) => ((q.X - p.X) * (y - p.Y)) - ((x - p.X) * (double)(q.Y - p.Y));

    /// <summary>
    /// 抗抖动过滤：短段（&lt; 4 mm）为起点逐列向后传播"连续短段数"与"跳过长段次数"（≤ 2），
    /// 连续短段数 &gt; 5，或既不由碰到长段的起点传来、又没有下一列邻段的短段删去，并向前一列回溯删除。
    /// </summary>
    private static void Filter(List<(long Y0, long Y1)>[] sections)
    {
        int n = sections.Length;
        var nodes = new Node[n][];
        for (int i = 0; i < n; i++)
        {
            nodes[i] = new Node[sections[i].Count];
            for (int k = 0; k < nodes[i].Length; k++)
            {
                nodes[i][k] = new Node(sections[i][k].Y0, sections[i][k].Y1);
            }
        }

        for (int i = 0; i < n; i++)
        {
            foreach (Node c in nodes[i])
            {
                if (i > 0)
                {
                    foreach (Node p in nodes[i - 1])
                    {
                        if (Overlap(c, p))
                        {
                            c.Prev.Add(p);
                        }
                    }
                }

                if (i + 1 < n)
                {
                    foreach (Node q in nodes[i + 1])
                    {
                        if (Overlap(c, q))
                        {
                            c.Next.Add(q);
                        }
                    }
                }
            }
        }

        for (int start = 0; start < n; start++)
        {
            foreach (Node l in nodes[start])
            {
                if (l.Removed || l.Length >= MaxShortLineNm)
                {
                    continue;
                }

                l.Reset();
                l.TotalShort = 1;
                l.InitialTouchesLong = l.TouchesLongPrev();
                l.Initialized = true;
            }

            for (int i = start; i < n; i++)
            {
                if (i + 1 < n)
                {
                    foreach (Node q in nodes[i + 1])
                    {
                        q.Reset();
                    }
                }

                foreach (Node l in nodes[i])
                {
                    if (l.Removed || !l.Initialized)
                    {
                        continue;
                    }

                    foreach (Node nb in l.Next)
                    {
                        if (nb.Removed)
                        {
                            continue;
                        }

                        bool isShort = nb.Length < MaxShortLineNm;
                        bool skipAllowed = l.MinSkips < MaxSkips;
                        if (!isShort && !skipAllowed)
                        {
                            continue;
                        }

                        int total = l.TotalShort + (isShort ? 1 : 0);
                        int skips = l.MinSkips + (isShort ? 0 : 1);
                        if (nb.Initialized)
                        {
                            nb.MinSkips = Math.Max(nb.MinSkips, total);
                            nb.MinSkips = Math.Min(nb.MinSkips, skips);
                            if (nb.InitialTouchesLong)
                            {
                                nb.InitialTouchesLong = l.InitialTouchesLong;
                            }
                        }
                        else
                        {
                            nb.TotalShort = total;
                            nb.MinSkips = skips;
                            nb.InitialTouchesLong = l.InitialTouchesLong;
                            nb.Initialized = true;
                        }
                    }

                    if (l.CanRemove())
                    {
                        l.Removed = true;
                        PropagateRemove(l);
                    }
                }
            }
        }

        for (int i = 0; i < n; i++)
        {
            var kept = new List<(long, long)>();
            foreach (Node l in nodes[i])
            {
                if (!l.Removed)
                {
                    kept.Add((l.Y0, l.Y1));
                }
            }

            sections[i] = kept;
        }
    }

    private static bool Overlap(Node a, Node b) =>
        (b.Y0 <= a.Y0 && a.Y0 <= b.Y1) || (b.Y0 <= a.Y1 && a.Y1 <= b.Y1) || (a.Y0 <= b.Y0 && b.Y0 <= a.Y1) || (a.Y0 <= b.Y1 && b.Y1 <= a.Y1);

    private static void PropagateRemove(Node l)
    {
        var queue = new Queue<Node>();
        foreach (Node p in l.Prev)
        {
            if (!p.Removed)
            {
                queue.Enqueue(p);
            }
        }

        while (queue.Count > 0)
        {
            Node c = queue.Dequeue();
            if (c.CanRemove())
            {
                c.Removed = true;
                foreach (Node p in c.Prev)
                {
                    if (!p.Removed)
                    {
                        queue.Enqueue(p);
                    }
                }
            }
        }
    }

    private sealed class Node(long y0, long y1)
    {
        public long Y0 { get; } = y0;

        public long Y1 { get; } = y1;

        public long Length => Y1 - Y0;

        public List<Node> Prev { get; } = [];

        public List<Node> Next { get; } = [];

        public bool Removed { get; set; }

        public int MinSkips { get; set; }

        public int TotalShort { get; set; }

        public bool InitialTouchesLong { get; set; }

        public bool Initialized { get; set; }

        public void Reset()
        {
            MinSkips = 0;
            TotalShort = 0;
            InitialTouchesLong = false;
            Initialized = false;
        }

        public bool TouchesLongPrev()
        {
            foreach (Node p in Prev)
            {
                if (!p.Removed && p.Length >= MaxShortLineNm)
                {
                    return true;
                }
            }

            return false;
        }

        private bool InitialTouchingLong()
        {
            foreach (Node p in Prev)
            {
                if (p.InitialTouchesLong)
                {
                    return true;
                }
            }

            return false;
        }

        private bool HasNext()
        {
            foreach (Node q in Next)
            {
                if (!q.Removed)
                {
                    return true;
                }
            }

            return false;
        }

        public bool CanRemove() => Length < MaxShortLineNm && (TotalShort > MinDepthForRemoval || (!InitialTouchingLong() && !HasNext()));
    }

    /// <summary>
    /// 带状多边形重建：各段两端延长 s/2；逐列为每条在建的带找下一列的候选段（与带的上下端在 y 上重叠者），
    /// 下端 / 上端与候选相距 &lt; 2s 时直接相连，否则以 s/2 台阶相连；没有候选时以 s/2 收口成多边形；未被接走的段各起一条新带。
    /// （原版取候选时总用第一个候选段，照此。）
    /// </summary>
    private static List<Point2[]> Trace(List<(long Y0, long Y1)>[] sections, long[] xs, long s)
    {
        long half = s / 2;
        double lim2 = 2.0 * s * (2.0 * s);
        var result = new List<Point2[]>();
        var traced = new List<(List<Point2> Lows, List<Point2> Highs)>();
        for (int i = 0; i < sections.Length; i++)
        {
            long x = xs[i];
            var slice = new List<(Point2 A, Point2 B)>(sections[i].Count);
            foreach ((long y0, long y1) in sections[i])
            {
                slice.Add((new Point2(x, y0 - half), new Point2(x, y1 + half)));
            }

            var used = new HashSet<int>();
            foreach ((List<Point2> lows, List<Point2> highs) in traced)
            {
                Point2 low = lows[^1], high = highs[^1];
                int begin = 0;
                while (begin < slice.Count && !(slice[begin].B.Y > low.Y))
                {
                    begin++;
                }

                int end = 0;
                while (end < slice.Count && !(slice[end].A.Y > high.Y))
                {
                    end++;
                }

                bool added = false;
                for (int c = begin; c < end && !added; c++)
                {
                    if (used.Contains(c))
                    {
                        continue;
                    }

                    (Point2 ca, Point2 cb) = slice[begin];
                    if (Dist2(low, ca) < lim2)
                    {
                        lows.Add(ca);
                    }
                    else
                    {
                        lows.Add(new Point2(low.X + half, low.Y));
                        lows.Add(new Point2(ca.X - half, ca.Y));
                        lows.Add(ca);
                    }

                    if (Dist2(high, cb) < lim2)
                    {
                        highs.Add(cb);
                    }
                    else
                    {
                        highs.Add(new Point2(high.X + half, high.Y));
                        highs.Add(new Point2(cb.X - half, cb.Y));
                        highs.Add(cb);
                    }

                    added = true;
                    used.Add(begin);
                }

                if (!added)
                {
                    lows.Add(new Point2(lows[^1].X + half, lows[^1].Y));
                    highs.Add(new Point2(highs[^1].X + half, highs[^1].Y));
                    result.Add(Close(lows, highs));
                    lows.Clear();
                    highs.Clear();
                }
            }

            traced.RemoveAll(t => t.Lows.Count == 0);
            for (int k = 0; k < slice.Count; k++)
            {
                if (!used.Contains(k))
                {
                    (Point2 sa, Point2 sb) = slice[k];
                    traced.Add(([new Point2(sa.X - half, sa.Y), sa], [new Point2(sb.X - half, sb.Y), sb]));
                }
            }
        }

        foreach ((List<Point2> lows, List<Point2> highs) in traced)
        {
            result.Add(Close(lows, highs));
        }

        return result;
    }

    private static Point2[] Close(List<Point2> lows, List<Point2> highs)
    {
        var poly = new Point2[lows.Count + highs.Count];
        lows.CopyTo(poly);
        for (int i = 0; i < highs.Count; i++)
        {
            poly[lows.Count + i] = highs[highs.Count - 1 - i];
        }

        return poly;
    }

    private static double Dist2(Point2 a, Point2 b)
    {
        double dx = a.X - b.X, dy = a.Y - b.Y;
        return (dx * dx) + (dy * dy);
    }
}
