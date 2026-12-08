using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;

namespace SlicerNet.Core.GCode;

/// <summary>
/// 外墙环收尾的内移（<c>wipe_on_loops</c>）〔照 Lix GCode.cpp extrude_loop、WipePathHelpers.cpp〕：开关为 1、环的最后一段为外墙（不是 Overhang wall）、区域 <c>wall_loops</c> &gt; 1 时，
/// 环打完后不挤出地移到接缝处向料内转过的一点，其后的擦嘴从该点起。写出器与层时间模型共用。
/// </summary>
internal static class LoopInwardMove
{
    private const double ScaledEpsilonNm = 100;

    /// <summary>
    /// 环的最后一条路径 <paramref name="p"/>（<see cref="ExtrusionPath.LoopEnd"/> 非 null）写完后的内移终点；不内移时为 null。
    /// <paramref name="lastRole"/> 为本路径最后一段写出的角色（按段写出时取末段）。
    /// </summary>
    internal static Point2? Destination(ExtrusionPath p, ExtrusionRole lastRole, WriterSettings s, long nozzleNm)
    {
        ArgumentNullException.ThrowIfNull(p);
        ArgumentNullException.ThrowIfNull(s);
        if (p.LoopEnd is not LoopKind kind || !s.WipeOnLoops || lastRole != ExtrusionRole.OuterWall || s.WallLoops <= 1)
        {
            return null;
        }

        Point2[] seq = Printed(p);
        return Destination(seq, nozzleNm, SignedArea2(seq) > 0, kind == LoopKind.Hole);
    }

    /// <summary>
    /// 整环按打印次序的点列（原版 extrude_loop 裁接缝间隙、斜接缝改写后的 <c>paths</c>）：斜接缝环与切开的变线宽环取 <see cref="ExtrusionPath.ScarfWipe"/>
    /// （平段 + 结束段 / 整环各段）并补上本路径终点；闭合路径补回首点；其余取本路径点列。
    /// </summary>
    internal static Point2[] Printed(ExtrusionPath p)
    {
        ReadOnlySpan<Point2> pts = p.Points;
        if (p.ScarfWipe is { Length: > 0 } w)
        {
            return w[^1] == pts[^1] ? w : [.. w, pts[^1]];
        }

        return p.Closed ? [.. pts, pts[0]] : pts.ToArray();
    }

    internal static Int128 SignedArea2(ReadOnlySpan<Point2> seq)
    {
        Int128 a = 0;
        for (int i = 0; i < seq.Length; i++)
        {
            Point2 u = seq[i];
            Point2 v = seq[(i + 1) % seq.Length];
            a += ((Int128)u.X * v.Y) - ((Int128)v.X * u.Y);
        }

        return a;
    }

    internal static Point2? Destination(ReadOnlySpan<Point2> seq, long nozzleNm, bool ccw, bool hole)
    {
        if (seq.Length < 2 || nozzleNm <= 0)
        {
            return null;
        }

        // 取样距离限在全长的 1/4 内，前后两个取样点不会相遇。
        double total = 0;
        for (int i = 1; i < seq.Length; i++)
        {
            total += Length(seq[i - 1], seq[i]);
        }

        double sampleDistance = Math.Min(nozzleNm, total * 0.25);
        Point2 a = Sample(seq, true, sampleDistance);
        Point2 b = Sample(seq, false, sampleDistance);
        Point2 seamStart = seq[0];
        if (a == b || a == seamStart || b == seamStart)
        {
            return null;
        }

        bool reverseTurn = hole == ccw;
        if (reverseTurn)
        {
            (a, b) = (b, a);
        }

        double angle = CcwAngle(seamStart, a, b) / 3;
        const double angleEpsilon = 0.01;
        if (angle < angleEpsilon || angle > (2 * Math.PI / 3) - angleEpsilon)
        {
            return null;
        }

        if (reverseTurn)
        {
            angle = -angle;
        }

        Point2 pt = Sample(seq, true, Math.Min(0.2 * nozzleNm, sampleDistance));
        return Rotate(pt, angle, seamStart);
    }

    /// <summary>
    /// 外墙环接缝前的内侧点（<c>wipe_before_external_loop</c>）〔照 Lix GCode.cpp extrude_loop〕：<paramref name="current"/> 为接缝点（环首点），<paramref
    /// name="previous"/> 为环的第二点，
    /// <paramref name="next"/> 为环末点（裁接缝间隙后；与接缝点重合时取倒数第二点）。沿接缝→末点方向取 2·min(喷嘴/2, 线宽/2) 的点（坐标向 0 截断），绕接缝点转 ccw_angle/3（外轮廓逆时针、孔顺时针时反向）。
    /// <paramref name="neighbors"/> 为本区域本岛的各条墙，离该点不到一个喷嘴直径的墙不少于 2 条时返回该点，否则 null。
    /// </summary>
    internal static Point2? BeforeExternal(Point2 current, Point2 previous, Point2 next, long frontWidthNm, long nozzleNm, bool ccw, bool hole, IEnumerable<Point2[]> neighbors)
    {
        ArgumentNullException.ThrowIfNull(neighbors);
        if (next == current || nozzleNm <= 0)
        {
            return null;
        }

        Point2 a = next;
        Point2 b = previous;
        bool turn = hole ? !ccw : ccw;
        if (turn)
        {
            (a, b) = (b, a);
        }

        double angle = CcwAngle(current, a, b) / 3;
        if (turn)
        {
            angle = -angle;
        }

        // 原版 scaled(nozzle_diam)、scaled(paths.front().width)：线宽为 float 的 mm 值。
        double nozzleMm = nozzleNm / 1e6;
        double widthMm = (float)(frontWidthNm / 1e6);
        double dist = Math.Min(nozzleMm / 1e-6 * 0.5, widthMm / 1e-6 * 0.5);
        double vx = (double)next.X - current.X;
        double vy = (double)next.Y - current.Y;
        double norm = Math.Sqrt((vx * vx) + (vy * vy));
        double r = 2 * dist / norm;
        var pt = new Point2((long)(current.X + (vx * r)), (long)(current.Y + (vy * r)));
        pt = Rotate(pt, angle, current);

        // 原版 AABBTreeLines all_lines_in_radius：段到点的距离平方严格小于半径平方。
        double radius = nozzleMm / 1e-6;
        double limit = radius * radius;
        int touching = 0;
        foreach (Point2[] line in neighbors)
        {
            for (int i = 1; i < line.Length; i++)
            {
                if (DistanceSquared(pt, line[i - 1], line[i]) < limit)
                {
                    touching++;
                    break;
                }
            }

            if (touching > 1)
            {
                return pt;
            }
        }

        return null;
    }

    private static double DistanceSquared(Point2 p, Point2 a, Point2 b)
    {
        double dx = (double)b.X - a.X;
        double dy = (double)b.Y - a.Y;
        double px = (double)p.X - a.X;
        double py = (double)p.Y - a.Y;
        double l2 = (dx * dx) + (dy * dy);
        if (l2 == 0)
        {
            return (px * px) + (py * py);
        }

        double t = ((px * dx) + (py * dy)) / l2;
        if (t <= 0)
        {
            return (px * px) + (py * py);
        }

        if (t >= 1)
        {
            double qx = (double)p.X - b.X;
            double qy = (double)p.Y - b.Y;
            return (qx * qx) + (qy * qy);
        }

        double cx = px - (t * dx);
        double cy = py - (t * dy);
        return (cx * cx) + (cy * cy);
    }

    /// <summary>原版 sample_path_at_distance：从首点（或末点）沿点列走 <paramref name="target"/>，落点坐标向 0 截断；走完仍不够时取另一端。</summary>
    private static Point2 Sample(ReadOnlySpan<Point2> seq, bool forward, double target)
    {
        double remaining = target;
        Point2 result = forward ? seq[0] : seq[^1];
        for (int i = forward ? 0 : seq.Length - 1; remaining > 0 && (forward ? i + 1 < seq.Length : i > 0); i += forward ? 1 : -1)
        {
            Point2 cur = seq[i];
            Point2 next = seq[forward ? i + 1 : i - 1];
            double segmentLength = Length(cur, next);
            if (segmentLength < ScaledEpsilonNm)
            {
                continue;
            }

            if (remaining <= segmentLength)
            {
                double ratio = remaining / segmentLength;
                return new Point2((long)(cur.X + (ratio * (next.X - cur.X))), (long)(cur.Y + (ratio * (next.Y - cur.Y))));
            }

            remaining -= segmentLength;
            result = next;
        }

        return result;
    }

    private static double CcwAngle(Point2 o, Point2 p1, Point2 p2)
    {
        double angle = Math.Atan2((double)(p1.X - o.X), (double)(p1.Y - o.Y)) - Math.Atan2((double)(p2.X - o.X), (double)(p2.Y - o.Y));
        return angle <= 0 ? angle + (2 * Math.PI) : angle;
    }

    private static Point2 Rotate(Point2 p, double angle, Point2 center)
    {
        double s = Math.Sin(angle);
        double c = Math.Cos(angle);
        double dx = (double)p.X - center.X;
        double dy = (double)p.Y - center.Y;
        return new Point2(FastRoundUp(center.X + (c * dx) - (s * dy)), FastRoundUp(center.Y + (s * dx) + (c * dy)));
    }

    private static long FastRoundUp(double a) => a == 0.49999999999999994 ? 0 : (long)Math.Floor(a + 0.5);

    private static double Length(Point2 a, Point2 b)
    {
        double dx = (double)b.X - a.X;
        double dy = (double)b.Y - a.Y;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }
}
