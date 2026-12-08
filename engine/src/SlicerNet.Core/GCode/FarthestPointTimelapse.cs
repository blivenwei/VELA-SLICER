using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.GCode;

/// <summary>
/// 一层的最远点：<see cref="Bed"/> 为热床坐标（内部单位，不减头偏移；原版全局打印坐标），<see cref="Head"/> 为打它的头，
/// <see cref="PhotoHead"/> 为原版 <c>farthest_is_photo_head</c>（单喷嘴或该头为拍照头）。本层没有候选点时 <see cref="Bed"/> 为 (0, 0)、<see cref="PhotoHead"/> 为假（原版复位值）。
/// </summary>
internal readonly record struct FarthestPoint(Point2 Bed, int Head, bool PhotoHead);

/// <summary>最远点延时摄影（照 Lix GCode.cpp <c>compute_farthest_point</c>、<c>check_and_insert_timelapse</c>）。写出器与层时间模型共用同一组判定。</summary>
internal static class FarthestPointTimelapse
{
    /// <summary>行内拍照的触发距离（mm）：距最远点小于此值时插入（原版 <c>&gt;= 0.5</c> 不触发）。</summary>
    public const double ToleranceMm = 0.5;

    internal static bool ExternalRole(ExtrusionRole role) => role == ExtrusionRole.OuterWall;

    /// <summary>后备一组：稀疏、内部实心、顶面（<c>erInternalInfill</c> / <c>erSolidInfill</c> / <c>erTopSolidInfill</c>）与支撑（<c>erSupportMaterial</c>
    /// / <c>Interface</c> / <c>Transition</c>）。</summary>
    internal static bool FallbackRole(ExtrusionRole role) => role is ExtrusionRole.SparseInfill or ExtrusionRole.InternalSolidInfill or ExtrusionRole.TopSurface
        or ExtrusionRole.Support or ExtrusionRole.SupportInterface or ExtrusionRole.SupportTransition;

    /// <summary>
    /// 扫描一层（逐件时为本对象本层的视图）。<paramref name="arcsOn"/> 为写出器的圆弧拟合开关；<paramref name="filamentHead"/> 为各耗材所在头；
    /// <paramref name="photoHead"/> 为拍照头；<paramref name="singleNozzle"/> 为 <c>nozzle_diameter</c> 只有一个元素。
    /// 距离按热床坐标到 (0, 0) 的 int64 平方比较，严格大于才替换（并列取先遇者；遍历次序为本库打印次序）。头号取路径所在块的耗材所在头。
    /// </summary>
    public static FarthestPoint Scan(LayerToolpaths tp, TaskTranslation t, bool arcsOn, IReadOnlyList<int> filamentHead, int photoHead, bool singleNozzle)
    {
        ArgumentNullException.ThrowIfNull(tp);
        ArgumentNullException.ThrowIfNull(filamentHead);
        long maxExt = -1;
        long maxFallback = -1;
        Point2 ext = default;
        Point2 fallback = default;
        int extHead = 0;
        int fallbackHead = 0;
        foreach (ToolBlock block in tp.Blocks)
        {
            int f = block.Filament.Value;
            int head = f >= 0 && f < filamentHead.Count ? filamentHead[f] : 0;
            foreach (PathSegment seg in block.Segments)
            {
                foreach (ExtrusionPath p in seg.Paths)
                {
                    if (ExternalRole(p.Role))
                    {
                        Collect(p, t, arcsOn, head, ref maxExt, ref ext, ref extHead);
                    }
                    else if (FallbackRole(p.Role))
                    {
                        Collect(p, t, arcsOn, head, ref maxFallback, ref fallback, ref fallbackHead);
                    }
                }
            }
        }

        // 外墙组有点时取外墙组，否则取后备组；距离 ≤ 0 时保持复位值。
        (long max, Point2 point, int h) = maxExt > 0 ? (maxExt, ext, extHead) : (maxFallback, fallback, fallbackHead);
        if (max <= 0)
        {
            return new FarthestPoint(default, 0, false);
        }

        return new FarthestPoint(point, h, singleNozzle || h == photoHead);
    }

    /// <summary>一条路径的候选点：有圆弧时取首点、直线段各点与圆弧终点（与写出器 <c>WritePath</c> 同一组圆弧匹配），否则取全部点。</summary>
    private static void Collect(ExtrusionPath p, TaskTranslation t, bool arcsOn, int head, ref long max, ref Point2 point, ref int outHead)
    {
        ReadOnlySpan<Point2> pts = p.Points;
        if (pts.IsEmpty)
        {
            return;
        }

        Update(t.ToBed(pts[0]), head, ref max, ref point, ref outHead);
        PathArcs? arcs = arcsOn && p.Slope is null ? p.Arcs : null;
        int n = pts.Length + (p.Closed ? 1 : 0);
        for (int i = 1; i < n; i++)
        {
            if (arcs is not null && arcs.TryMatch(pts, p.Closed, i - 1, out Geo.Arcs.ArcSegment arc, out int end))
            {
                Update(t.ToBed(arc.EndPoint), head, ref max, ref point, ref outHead);
                i = end;
                continue;
            }

            Update(t.ToBed(pts[i % pts.Length]), head, ref max, ref point, ref outHead);
        }
    }

    private static void Update(Point2 bed, int head, ref long max, ref Point2 point, ref int outHead)
    {
        long dsq = (bed.X * bed.X) + (bed.Y * bed.Y);
        if (dsq > max)
        {
            max = dsq;
            point = bed;
            outHead = head;
        }
    }

    /// <summary>行内拍照的距离判定：<c>(unscale(endpoint) + m_origin − farthest_gcode_pos).norm() &lt; 0.5</c>，两端都在全局打印坐标（不减头偏移），双精度 mm。</summary>
    public static bool Near(Point2 bed, Point2 farthest)
    {
        double dx = (bed.X / 1e6) - (farthest.X / 1e6);
        double dy = (bed.Y / 1e6) - (farthest.Y / 1e6);
        return Math.Sqrt((dx * dx) + (dy * dy)) < ToleranceMm;
    }

    /// <summary>
    /// 层时间模型用：路径的写出点（与 <see cref="Collect"/> 同一组：首点不算，原版只在挤出之后判）中是否有一点触发行内拍照。
    /// </summary>
    public static bool PathHits(ExtrusionPath p, TaskTranslation t, bool arcsOn, Point2 farthest)
    {
        ArgumentNullException.ThrowIfNull(p);
        ReadOnlySpan<Point2> pts = p.Points;
        if (pts.Length < 2 || p.NoExtrusion)
        {
            return false;
        }

        PathArcs? arcs = arcsOn && p.Slope is null ? p.Arcs : null;
        int n = pts.Length + (p.Closed ? 1 : 0);
        for (int i = 1; i < n; i++)
        {
            Point2 end;
            if (arcs is not null && arcs.TryMatch(pts, p.Closed, i - 1, out Geo.Arcs.ArcSegment arc, out int e))
            {
                end = arc.EndPoint;
                i = e;
            }
            else
            {
                end = pts[i % pts.Length];
            }

            if (Near(t.ToBed(end), farthest))
            {
                return true;
            }
        }

        return false;
    }
}
