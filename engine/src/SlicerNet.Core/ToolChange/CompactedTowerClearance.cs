using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.ToolChange;

/// <summary>压缩塔的净空设置〔Lix 3bd21e04：Print.cpp〕。只在跳过稀疏层时读取。</summary>
internal sealed record CompactedTowerClearanceSettings(
    long SpiralReachNm, long DistToRodNm, long HeightToRodNm, long HeightToLidNm, long BodyRadiusNm, long NozzleHeightNm, long Nozzle0Nm);

/// <summary>
/// 跳过稀疏层时的塔净空判定 E-TC-007〔Lix 3bd21e04：Print.cpp compacted_wipe_tower_clearance，及切片前 / 切片后两处检查〕：
/// 喷嘴落到压缩塔上时，已打印的物体高出塔顶的量不得超过允许值——离塔近于喷嘴锥（4 mm 档）时为 0，近于头部半径时为 min(远处上限, nozzle_height)，
/// 否则为远处上限（与塔在 Y 向重叠时为到横杆的高度，否则为到盖的高度）。
/// 本库的距离按精确凸多边形求（原版为 Clipper 圆角外扩的内接近似，偏松），边界相等算近（原版要求正面积重叠），均只会多判。
/// 0.4 起（负责人 2026-12-09，D-TCO-005 第 7 节）：近头部档按 U1 真实机头外形判（<see cref="Validation.Collision.ToolheadBox.U1"/>），不再用头部半径；
/// 命中不拒切——P2 挪塔或提示、P7t 改打整塔（<see cref="TcCodes.WTc025"/>–<see cref="TcCodes.WTc027"/>）。
/// </summary>
internal static class CompactedTowerClearance
{
    /// <summary>喷嘴锥档 MAX_OUTER_NOZZLE_DIAMETER = 4 mm。</summary>
    private const long NozzleConeNm = 4_000_000;

    /// <summary>原版两边各外扩 ½(c − 0.2) mm：两轮廓相距 c − 0.2 时相接。</summary>
    private const long ShaveNm = 200_000;

    /// <summary>原版 EPSILON（1e-4 mm）。</summary>
    internal const long EpsilonNm = 100;

    /// <summary>
    /// 判一次。<paramref name="footprint"/> 为塔占地（任务坐标，凸）；<paramref name="riseOf"/> 给出实例的高出量（nm），null 表示高度未知（按不满足判）。
    /// 每个物体至多记一条。近处机身档按 U1 真实机头外形判（<see cref="Validation.Collision.ToolheadBox.U1"/>，与 S4 的切片前决定同一判法），
    /// 不用 <c>extruder_clearance_radius</c> 的圆（负责人 2026-12-09，D-TCO-005 0.4）。
    /// </summary>
    /// <param name="nearOnly">
    /// 切片前预查：只判近处档（喷嘴锥、机身覆盖），远处（横杆 / 盖）留给切片后按实际塔高判〔OrcaSlicer 2.5.2 Print.cpp
    /// compacted_wipe_tower_clearance_valid，上游 aadcff35〕；物体高从盘面量，偏严。
    /// </param>
    internal static void Check(ReadOnlySpan<Point2> footprint, ObjectTable objects, CompactedTowerClearanceSettings c, Func<ObjectInstanceInfo, long?> riseOf, List<TcIssue> issues,
        bool nearOnly = false)
    {
        if (footprint.Length == 0)
        {
            return;
        }

        Point2[] tower = footprint.ToArray();
        foreach (ObjectInfo obj in objects.Objects)
        {
            foreach (ObjectInstanceInfo inst in obj.Instances)
            {
                if (!inst.Printable)
                {
                    continue;   // 不可打印实例原版不建 PrintInstance（同 TowerChecks.Run）
                }

                long? rise = riseOf(inst);
                if (Tiers(tower, inst, c, rise, Validation.Collision.ToolheadBox.U1) is not { } t)
                {
                    continue;
                }

                if (nearOnly && t.Allowed >= t.Far - EpsilonNm)
                {
                    continue;   // 远处档：切片后按实际塔高判
                }

                if (rise is not long r || r > t.Allowed + EpsilonNm)
                {
                    issues.Add(new TcIssue(TcCodes.ETc007, TcIssueLevel.Error, Messages.MessageTable.Text("E-TC-007"),
                        obj.Index.Value, obj.Name, TcCodes.RuleOrderETc007, "wipe_tower_no_sparse_layers"));
                    break;
                }
            }
        }
    }

    /// <summary>
    /// 一个实例的两档允许值〔Lix：Print.cpp compacted_wipe_tower_clearance〕：<c>Allowed</c> 按近处档位（喷嘴锥 0、头部半径 min(远处, nozzle_height)），
    /// <c>Far</c> 为远处上限（Y 向与塔重叠时到横杆的高度，否则到盖的高度）。实例无轮廓时 null。<paramref name="rise"/> 只用来判是否矮于喷嘴高度。
    /// </summary>
    /// <param name="head">非 null 时（“塔只在换料层打”的规划）近处机身档按真实机头外形判：喷嘴在塔占地（外扩螺旋）内任一点时机身碰撞盒覆盖该实例，
    /// 允许值 min(远处, 盒底)；矮于盒底的不算。null 时照原版按 <c>extruder_clearance_radius</c> 与 <c>nozzle_height</c>（跳过稀疏层 E-TC-007）。</param>
    internal static (long Allowed, long Far)? Tiers(Point2[] tower, ObjectInstanceInfo inst, CompactedTowerClearanceSettings c, long? rise, Validation.Collision.ToolheadBox? head = null)
    {
        Point2[] hull = inst.ConvexHull.Length > 0 ? inst.ConvexHull.ToArray() : Corners(inst.Bounds);
        if (hull.Length == 0)
        {
            return null;
        }

        BoundingBox2 tb = BoundingBox2.Of(tower);
        long rodHalf = c.DistToRodNm / 2;
        long towerMinY = tb.Min.Y - c.SpiralReachNm - rodHalf;
        long towerMaxY = tb.Max.Y + c.SpiralReachNm + rodHalf;
        BoundingBox2 ib = BoundingBox2.Of(hull);
        bool overlapsInY = Math.Min(ib.Max.Y + rodHalf, towerMaxY) - Math.Max(ib.Min.Y - rodHalf, towerMinY) > 0;
        long far = overlapsInY ? c.HeightToRodNm : c.HeightToLidNm;
        double gap = Distance(tower, hull) - c.SpiralReachNm;   // 到螺旋外扩后的塔占地的距离（凸集外扩，精确）
        bool nearNozzle = gap <= NozzleConeNm - ShaveNm;
        if (head is not null)
        {
            long bottom = Nm(head.BodyBottomMm);
            double reach = c.SpiralReachNm / 1e6;
            var zoneMm = new Machine.PauseBox((tb.Min.X / 1e6) - reach, (tb.Min.Y / 1e6) - reach, (tb.Max.X / 1e6) + reach, (tb.Max.Y / 1e6) + reach);
            Machine.PauseBox f = Validation.Collision.ToolheadSweep.Footprint(head, Validation.Collision.HeadPart.Body, zoneMm);
            Point2[] body = Corners(new BoundingBox2(new Point2(Nm(f.X0), Nm(f.Y0)), new Point2(Nm(f.X1), Nm(f.Y1))));
            bool shortBox = rise is long rb && rb <= bottom + EpsilonNm;
            bool underBody = !shortBox && Distance(body, hull) <= 0;
            return (nearNozzle ? 0 : underBody ? Math.Min(far, bottom) : far, far);
        }

        bool isShort = rise is long r0 && r0 <= c.NozzleHeightNm + EpsilonNm;
        bool nearBody = !isShort && gap <= c.BodyRadiusNm - ShaveNm;
        return (nearNozzle ? 0 : nearBody ? Math.Min(far, c.NozzleHeightNm) : far, far);
    }

    private static long Nm(double mm) => (long)Math.Floor((mm * 1e6) + 0.5);

    private static Point2[] Corners(BoundingBox2 b) =>
        b.IsEmpty ? [] : [b.Min, new Point2(b.Max.X, b.Min.Y), b.Max, new Point2(b.Min.X, b.Max.Y)];

    /// <summary>两凸多边形的距离（nm）：相交或一方含于另一方时为 0，否则为各顶点到对方各边的最小距离。</summary>
    internal static double Distance(Point2[] a, Point2[] b)
    {
        if (Inside(a[0], b) || Inside(b[0], a))
        {
            return 0;
        }

        double best = double.MaxValue;
        for (int i = 0; i < a.Length; i++)
        {
            Point2 a0 = a[i], a1 = a[(i + 1) % a.Length];
            for (int j = 0; j < b.Length; j++)
            {
                Point2 b0 = b[j], b1 = b[(j + 1) % b.Length];
                if (SegmentsCross(a0, a1, b0, b1))
                {
                    return 0;
                }

                best = Math.Min(best, Math.Min(Math.Min(PointSegment(a0, b0, b1), PointSegment(a1, b0, b1)), Math.Min(PointSegment(b0, a0, a1), PointSegment(b1, a0, a1))));
            }
        }

        return best;
    }

    /// <summary>点在凸多边形内或边上（任意绕向；退化为点或线段时按边上判）。</summary>
    private static bool Inside(Point2 p, Point2[] poly)
    {
        if (poly.Length < 3)
        {
            return poly.Length switch
            {
                1 => p == poly[0],
                2 => PointSegment(p, poly[0], poly[1]) == 0,
                _ => false,
            };
        }

        int sign = 0;
        for (int i = 0; i < poly.Length; i++)
        {
            Point2 u = poly[i], v = poly[(i + 1) % poly.Length];
            double cr = Cross(u, v, p);
            if (cr == 0)
            {
                continue;
            }

            int s = cr > 0 ? 1 : -1;
            if (sign == 0)
            {
                sign = s;
            }
            else if (s != sign)
            {
                return false;
            }
        }

        return true;
    }

    private static double Cross(Point2 o, Point2 a, Point2 b) =>
        ((double)(a.X - o.X) * (b.Y - o.Y)) - ((double)(a.Y - o.Y) * (b.X - o.X));

    private static bool SegmentsCross(Point2 p1, Point2 p2, Point2 q1, Point2 q2)
    {
        double d1 = Cross(q1, q2, p1), d2 = Cross(q1, q2, p2), d3 = Cross(p1, p2, q1), d4 = Cross(p1, p2, q2);
        return ((d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0)) && ((d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0));
    }

    private static double PointSegment(Point2 p, Point2 a, Point2 b)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y;
        double len2 = (dx * dx) + (dy * dy);
        double t = len2 == 0 ? 0 : Math.Clamp((((double)(p.X - a.X) * dx) + ((double)(p.Y - a.Y) * dy)) / len2, 0, 1);
        double ex = a.X + (t * dx) - p.X, ey = a.Y + (t * dy) - p.Y;
        return Math.Sqrt((ex * ex) + (ey * ey));
    }
}
