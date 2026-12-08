using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.ToolChange;

namespace SlicerNet.Core.GCode;

/// <summary>
/// 进塔绕行点（照原版对外行为〔Lix：GCode.cpp travel_to_tower_gap、generate_path_to_wipe_tower〕，读码后自行实现）。
/// 墙缺口打开时，从塔外进塔先绕到缺口一侧、沿冲刷行方向水平进入。全部坐标为内部坐标（nm）。写出器与层时间模型共用。
/// </summary>
internal static class TowerApproach
{
    private const long ClearanceNm = 2_000_000;

    private const long ScaledEpsilonNm = 100;

    /// <summary>按计划给出的避让框（无则不绕）与盘面坐标的可打印区矩形求绕行点（写出器与层时间模型共用入口）。</summary>
    public static Point2[] For(Point2 from, Point2 target, (RectNm Box, Point2[] Body)? approach, BoundingBox2 bedArea, TaskTranslation t)
    {
        if (approach is not { } a)
        {
            return [];
        }

        Point2 b0 = t.ToInternal(bedArea.Min), b1 = t.ToInternal(bedArea.Max);
        var bed = new RectNm(Math.Min(b0.X, b1.X), Math.Min(b0.Y, b1.Y), Math.Max(b0.X, b1.X), Math.Max(b0.Y, b1.Y));
        return Waypoints(from, target, a.Box, a.Body, bed);
    }

    /// <summary>
    /// 从 <paramref name="from"/> 进塔到块起点 <paramref name="end"/> 之前要经过的绕行点（不含 <paramref name="end"/>）；不绕时为空。
    /// <paramref name="box"/> 为首层最外圈中心线包围盒变换后的包围盒，<paramref name="body"/> 为塔身多边形，<paramref name="bed"/> 为可打印区矩形。
    /// </summary>
    /// <param name="clampToBed">按可打印区缩进夹取避让框（type2 的 travel_to_tower_gap）；type1 的 append_tcr 直接用塔外框，传 false。</param>
    public static Point2[] Waypoints(Point2 from, Point2 end, RectNm box, ReadOnlySpan<Point2> body, RectNm bed, bool clampToBed = true)
    {
        if (body.Length >= 3 && Inside(body, from))
        {
            return [];
        }

        RectNm avoid = box;
        if (clampToBed)
        {
            RectNm clamp = new(bed.MinX + ClearanceNm + ScaledEpsilonNm, bed.MinY + ClearanceNm + ScaledEpsilonNm,
                bed.MaxX - ClearanceNm - ScaledEpsilonNm, bed.MaxY - ClearanceNm - ScaledEpsilonNm);
            avoid = new(Math.Max(box.MinX, clamp.MinX), Math.Max(box.MinY, clamp.MinY), Math.Min(box.MaxX, clamp.MaxX), Math.Min(box.MaxY, clamp.MaxY));
            if (avoid.MinX >= avoid.MaxX || avoid.MinY >= avoid.MaxY)
            {
                return [];
            }
        }

        RectNm inner = avoid.Expand(ClearanceNm);
        long width = inner.MaxX - inner.MinX;
        int vx = Math.Abs(end.X - inner.MinX) < width / 2 ? -1 : 1;
        Point2[] corners = [new(inner.MinX, inner.MinY), new(inner.MaxX, inner.MinY), new(inner.MaxX, inner.MaxY), new(inner.MinX, inner.MaxY)];
        foreach (Point2 c in corners)
        {
            if (!(c.X > bed.MinX && c.X < bed.MaxX && c.Y > bed.MinY && c.Y < bed.MaxY))
            {
                return [];   // 原版：外扩后的框有角不在床内时直线进塔
            }
        }

        // 块起点沿 v 的射线与框边的第一个交点 p（边序同原版 BoundingBox::polygon()）。
        int pIdx = -1;
        Point2 p = default;
        for (int i = 0; i < 4; i++)
        {
            if (RayHit(end, vx, corners[i], corners[(i + 1) % 4], out Point2 hit))
            {
                pIdx = i;
                p = hit;
                break;
            }
        }

        if (pIdx < 0)
        {
            return [];
        }

        // 起点到 p 的线段与其余边的第一个交点 p′；没有则经 p 进塔，有则沿框走较短的一侧到 p。
        int qIdx = -1;
        Point2 q = default;
        for (int i = 0; i < 4; i++)
        {
            if (i != pIdx && SegmentHit(from, p, corners[i], corners[(i + 1) % 4], out Point2 hit))
            {
                qIdx = i;
                q = hit;
                break;
            }
        }

        if (qIdx < 0)
        {
            return [p];
        }

        (List<Point2> a, double la) = Around(corners, qIdx, q, pIdx, p, ascending: true);
        (List<Point2> b, double lb) = Around(corners, qIdx, q, pIdx, p, ascending: false);
        return (la < lb ? a : b).ToArray();
    }

    /// <summary>
    /// 经绕行点的抬升空移：第一段按 <see cref="TravelPlanner.TravelLift"/> 抬升（不落 Z），其后在抬升高度依次到其余绕行点与
    /// <paramref name="target"/>，最后照常落层顶。没有绕行点时与 <see cref="TravelPlanner.TravelLift"/> 相同。
    /// </summary>
    public static void LiftRoute(Point2 from, Point2[] waypoints, Point2 target, long layerZ, FilamentSettings fil, double travelF, List<MotionRequest> output)
    {
        ArgumentNullException.ThrowIfNull(waypoints);
        ArgumentNullException.ThrowIfNull(output);
        // 与起点重合的前导绕行点去掉：否则第一段长度为 0，TravelLift 不产出抬升。
        int lead = 0;
        while (lead < waypoints.Length && waypoints[lead] == from)
        {
            lead++;
        }

        waypoints = waypoints[lead..];
        if (waypoints.Length == 0)
        {
            TravelPlanner.TravelLift(from, target, layerZ, fil, travelF, 0, output);
            return;
        }

        int start = output.Count;
        TravelPlanner.TravelLift(from, waypoints[0], layerZ, fil, travelF, 0, output);
        MotionRequest? descend = null;
        if (output.Count > start && output[^1].Kind == MotionKind.ZMove)
        {
            descend = output[^1];
            output.RemoveAt(output.Count - 1);
        }

        for (int i = 1; i < waypoints.Length; i++)
        {
            output.Add(new MotionRequest(MotionKind.Travel, waypoints[i].X, waypoints[i].Y, 0, true, false, 0, 0));
        }

        output.Add(new MotionRequest(MotionKind.Travel, target.X, target.Y, 0, true, false, 0, 0));
        if (descend is MotionRequest d)
        {
            output.Add(d);
        }
    }

    private static (List<Point2> Path, double Len) Around(Point2[] pts, int begIdx, Point2 beg, int endIdx, Point2 end, bool ascending)
    {
        int n = pts.Length;
        int b = ascending ? (begIdx + 1) % n : begIdx;
        int e = ascending ? endIdx : (endIdx + 1) % n;
        var path = new List<Point2> { beg };
        double len = Sq(beg, pts[b]);
        int i = b;
        while (i != e)
        {
            int ni = ascending ? (i + 1) % n : (i - 1 + n) % n;
            len += Sq(pts[i], pts[ni]);
            path.Add(pts[i]);
            i = ni;
        }

        path.Add(pts[e]);
        path.Add(end);
        len += Sq(end, pts[e]);
        return (path, len);
    }

    private static double Sq(Point2 a, Point2 b)
    {
        double dx = (double)a.X - b.X, dy = (double)a.Y - b.Y;
        return (dx * dx) + (dy * dy);
    }

    /// <summary>水平射线（方向 ±X）与线段 bc 的交点（含端点）；平行时无交点。</summary>
    private static bool RayHit(Point2 a, int vx, Point2 b, Point2 c, out Point2 hit)
    {
        hit = default;
        if (b.Y == c.Y)
        {
            return false;
        }

        double t2 = ((double)a.Y - b.Y) / ((double)c.Y - b.Y);
        if (t2 < 0 || t2 > 1)
        {
            return false;
        }

        double x = b.X + (t2 * ((double)c.X - b.X));
        double t1 = (x - a.X) * vx;
        if (t1 < 0)
        {
            return false;
        }

        hit = new Point2((long)x, a.Y);   // 原版 scaled() 截断取整
        return true;
    }

    /// <summary>两线段的交点（含端点；平行或共线时视为不相交）。</summary>
    private static bool SegmentHit(Point2 a0, Point2 a1, Point2 b0, Point2 b1, out Point2 hit)
    {
        hit = default;
        double rx = (double)a1.X - a0.X, ry = (double)a1.Y - a0.Y;
        double sx = (double)b1.X - b0.X, sy = (double)b1.Y - b0.Y;
        double denom = (rx * sy) - (ry * sx);
        if (denom == 0)
        {
            return false;
        }

        double qx = (double)b0.X - a0.X, qy = (double)b0.Y - a0.Y;
        double t = ((qx * sy) - (qy * sx)) / denom;
        double u = ((qx * ry) - (qy * rx)) / denom;
        if (t < 0 || t > 1 || u < 0 || u > 1)
        {
            return false;
        }

        hit = new Point2((long)(a0.X + (t * rx)), (long)(a0.Y + (t * ry)));   // 原版 scaled() 截断取整
        return true;
    }

    /// <summary>点在多边形内（射线法，边界不算内）。</summary>
    private static bool Inside(ReadOnlySpan<Point2> poly, Point2 p)
    {
        bool inside = false;
        for (int i = 0, j = poly.Length - 1; i < poly.Length; j = i++)
        {
            Point2 a = poly[i], b = poly[j];
            if ((a.Y > p.Y) != (b.Y > p.Y))
            {
                double x = a.X + (((double)p.Y - a.Y) * ((double)b.X - a.X) / ((double)b.Y - a.Y));
                if (p.X < x)
                {
                    inside = !inside;
                }
            }
        }

        return inside;
    }
}
