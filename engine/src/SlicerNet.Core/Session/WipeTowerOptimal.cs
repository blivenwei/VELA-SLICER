using System;
using System.Collections.Generic;
using SlicerNet.Core.Arrange;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.ToolChange;

namespace SlicerNet.Core.Session;

/// <summary>贴近零件的塔位（盘内坐标的塔体角点）。<see cref="Usable"/>：不用夹就在合法范围内，并且不压不可打印区。</summary>
public sealed record WipeTowerOptimalCorner(float X, float Y, bool Usable);

/// <summary>
/// 自动摆塔的位置（D-TWC-011），照 Bambu Studio 2.9.2.62 <c>WipeTowerPlacement.cpp</c> 的 <c>try_optimal_wipe_tower_position_for_plate</c> 与
/// <c>compute_optimal_wipe_tower_min</c>：从零件外扩轮廓的凸包形心出发，朝"打印机默认塔位"方向射出，停在塔（四边加净空）刚好离开凸包的地方。
/// 差异见 D-TWC-011 第 4 节：零件轮廓带绕 Z 的转角（原版漏了），合法范围用 <see cref="TowerEstimate.Place"/>。
/// </summary>
internal static class WipeTowerOptimal
{
    /// <summary>〔WIPE_TOWER_ARRANGE_GAP〕塔与零件各自的最小间隙（mm）。</summary>
    private const double ArrangeGap = 1.0;

    /// <summary>〔WIPE_TOWER_OPTIMAL_POS_EXTRA_CLEARANCE〕另加的净空（mm）。</summary>
    private const double ExtraClearance = 10.0;

    /// <summary>官方 2.4.1 的打印机默认塔位 X（mm）：i3 结构为 0，其余 13；Y 为半盘深。只用来定方向。</summary>
    private const double DefaultCornerX = 13.0;

    /// <summary>
    /// 塔会比模型矮（跳过稀疏层，或塔只打换料层）：不贴近零件，喷头落到塔顶时会撞到旁边的零件（K-TWC-011-4）。条件同
    /// <c>ToolchangePlanStage.SparseLayersSkippedOf</c>。
    /// </summary>
    internal static bool LoweredTower(SessionConfig cfg, bool smooth, bool wrapping) => !smooth && !wrapping
        && (SessionLookup.Bool(cfg, "wipe_tower_no_sparse_layers") || SessionLookup.Bool(cfg, TowerS4.SwitchKey));

    /// <summary>未夹取的塔体角点（盘内坐标，mm）；没有可用的零件轮廓或方向为零时为 null。</summary>
    /// <param name="parts">盘上的零件（对象与它的一个实例）。</param>
    /// <param name="originX">盘原点 X（世界坐标，mm）。</param>
    /// <param name="originY">盘原点 Y（世界坐标，mm）。</param>
    /// <param name="footprint">塔的占地估算。</param>
    /// <param name="margin">塔首层比塔体多出的单边量（裙边实际宽 + 锥底超出量，<see cref="TowerEstimate.Place"/> 的返回值）。</param>
    /// <param name="spacing">零件间距（mm）：塔第一次出现为 0，排列后为排列用的间距。</param>
    internal static (double X, double Y)? Corner(SessionConfig cfg, IReadOnlyList<(DocumentObject Object, DocumentInstance Instance)> parts, double originX, double originY,
        double plateWidth, double plateDepth, TowerFootprintEstimate footprint, double margin, double spacing)
    {
        double w = footprint.Width, d = footprint.Depth;
        if (w <= Arrangement.Epsilon || d <= Arrangement.Epsilon)
        {
            return null;
        }

        var items = new List<ArrangePolygon>(parts.Count);
        double brimMax = 0;
        bool treeSupport = false;
        foreach ((DocumentObject o, DocumentInstance i) in parts)
        {
            ArrangePolygon ap = ModelArrangeEdit.InstanceArrangePoly(cfg, o, i);
            if (ap.Contour.Length < 3)
            {
                continue;
            }

            items.Add(ap);
            brimMax = Math.Max(brimMax, ap.BrimWidth);
            treeSupport |= ap.HasTreeSupport;
        }

        if (items.Count == 0)
        {
            return null;
        }

        Arrangement.UpdateSelectedItemsInflation(items, ModelArrangeEdit.BedShape(cfg), new ArrangeParams { MinObjDistance = Arrangement.Scaled(spacing) });
        var points = new List<Point2>();
        foreach (ArrangePolygon ap in items)
        {
            foreach (Point2[] ring in AppendPlacement.Inflate(ap.TransformedContour(), Math.Max(ap.Inflation, Arrangement.Scaled(ArrangeGap))))
            {
                points.AddRange(ring);
            }
        }

        double sideGap = treeSupport ? Math.Max(ArrangeGap, brimMax / 2) : ArrangeGap;
        double clearance = footprint.BrimWidth + margin + sideGap + ExtraClearance;   // 2 × 裙边宽，锥底超出量另计
        bool i3 = SessionLookup.Text(cfg, "printer_structure") is string structure && NativeOptionCodec.TrimC(structure) == "i3";
        (double X, double Y) defaultCentre = ((i3 ? 0 : DefaultCornerX) + (w / 2), (plateDepth / 2) + (d / 2));
        return RayExit(points, originX, originY, (plateWidth / 2, plateDepth / 2), defaultCentre, w, d, clearance);
    }

    /// <summary>〔compute_optimal_wipe_tower_min〕塔矩形与凸包不相交，等价于塔中心在"凸包 ⊕ 塔矩形"之外；该集合是凸的，所以只求一次射线出口。</summary>
    private static (double X, double Y)? RayExit(List<Point2> points, double originX, double originY, (double X, double Y) plateCentre, (double X, double Y) defaultCentre,
        double w, double d, double clearance)
    {
        Point2[] hull = SlicePreparation.ConvexHull(points);
        if (hull.Length < 3)
        {
            return null;
        }

        double dx = defaultCentre.X - plateCentre.X, dy = defaultCentre.Y - plateCentre.Y;
        double length = Math.Sqrt((dx * dx) + (dy * dy));
        if (length <= Arrangement.Epsilon)
        {
            return null;
        }

        dx /= length;
        dy /= length;
        (double cx, double cy) = Centroid(hull);
        double hw = (w / 2) + clearance, hh = (d / 2) + clearance;
        var corners = new List<Point2>(hull.Length * 4);
        foreach (Point2 v in hull)
        {
            double vx = v.X * Arrangement.ScalingFactor, vy = v.Y * Arrangement.ScalingFactor;
            corners.Add(new Point2(Arrangement.Scaled(vx - hw), Arrangement.Scaled(vy - hh)));
            corners.Add(new Point2(Arrangement.Scaled(vx - hw), Arrangement.Scaled(vy + hh)));
            corners.Add(new Point2(Arrangement.Scaled(vx + hw), Arrangement.Scaled(vy - hh)));
            corners.Add(new Point2(Arrangement.Scaled(vx + hw), Arrangement.Scaled(vy + hh)));
        }

        Point2[] sum = SlicePreparation.ConvexHull(corners);   // 逆时针
        double exit = double.PositiveInfinity;
        for (int i = 0; i < sum.Length; i++)
        {
            Point2 a = sum[i], b = sum[(i + 1) % sum.Length];
            double nx = (b.Y - a.Y) * Arrangement.ScalingFactor, ny = (a.X - b.X) * Arrangement.ScalingFactor;
            double n = Math.Sqrt((nx * nx) + (ny * ny));
            if (n <= Arrangement.Epsilon)
            {
                continue;
            }

            double facing = ((nx * dx) + (ny * dy)) / n;
            if (facing <= Arrangement.Epsilon)
            {
                continue;
            }

            double distance = (((a.X * Arrangement.ScalingFactor) - cx) * nx / n) + (((a.Y * Arrangement.ScalingFactor) - cy) * ny / n);
            exit = Math.Min(exit, distance / facing);
        }

        return double.IsFinite(exit) && exit >= 0 ? (cx + (exit * dx) - (w / 2) - originX, cy + (exit * dy) - (d / 2) - originY) : null;
    }

    /// <summary>凸多边形的面积形心（mm）。以首个顶点为参考点，避免大坐标相减丢精度。</summary>
    private static (double X, double Y) Centroid(Point2[] ring)
    {
        double ox = ring[0].X * Arrangement.ScalingFactor, oy = ring[0].Y * Arrangement.ScalingFactor;
        double area = 0, sx = 0, sy = 0;
        for (int i = 1; i + 1 < ring.Length; i++)
        {
            double ax = (ring[i].X * Arrangement.ScalingFactor) - ox, ay = (ring[i].Y * Arrangement.ScalingFactor) - oy;
            double bx = (ring[i + 1].X * Arrangement.ScalingFactor) - ox, by = (ring[i + 1].Y * Arrangement.ScalingFactor) - oy;
            double cross = (ax * by) - (bx * ay);
            area += cross;
            sx += (ax + bx) * cross;
            sy += (ay + by) * cross;
        }

        return (ox + (sx / (3 * area)), oy + (sy / (3 * area)));
    }

    /// <summary>塔（含两倍裙边与 1 mm 间隙）压到盘内的不可打印区（<c>bed_exclude_area</c>；开缠绕检测时另有 <c>wrapping_exclude_area</c>），按包围盒判，同原版。</summary>
    internal static bool HitsForbidden(SessionConfig cfg, double x, double y, TowerFootprintEstimate footprint, double margin, bool wrapping)
    {
        double grow = footprint.BrimWidth + margin + ArrangeGap;
        foreach (string key in (ReadOnlySpan<string>)["bed_exclude_area", "wrapping_exclude_area"])
        {
            if ((key == "wrapping_exclude_area" && !wrapping) || !cfg.TryGetPoints(key, out (double X, double Y)[] area) || area.Length < 3)
            {
                continue;
            }

            double x0 = double.PositiveInfinity, y0 = double.PositiveInfinity, x1 = double.NegativeInfinity, y1 = double.NegativeInfinity;
            foreach ((double px, double py) in area)
            {
                x0 = Math.Min(x0, px);
                y0 = Math.Min(y0, py);
                x1 = Math.Max(x1, px);
                y1 = Math.Max(y1, py);
            }

            if (x1 > x0 && y1 > y0 && x - grow < x1 && x + footprint.Width + grow > x0 && y - grow < y1 && y + footprint.Depth + grow > y0)
            {
                return true;
            }
        }

        return false;
    }
}
