using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.ToolChange;

/// <summary>墙缺口：对每个缺口点作水平射线（<see cref="GapPoint.RayDir"/> = −1 向 −X，+1 向 +X），取与外形环的第一个交点，沿外形向两侧各 g 弧长不挤出〔Lix WipeTower.cpp
/// 的做法，读码后按弧长自行实现〕。纯函数；外形环逆时针，坐标 nm。</summary>
internal static class TowerWallGap
{
    /// <summary>一个缺口点与射线方向。</summary>
    internal readonly record struct GapPoint(Point2 P, int RayDir);

    /// <summary>
    /// 把闭合外形 <paramref name="ring"/> 按缺口切开，返回按环顺序排列的开折线（每段至少两点；第一段从第一个缺口的末端起）。
    /// <paramref name="gaps"/> 为空时返回 null（墙保持闭合）。射线与外形无交点、或缺口总长不小于周长时为内部错误。
    /// </summary>
    /// <paramref name="mirrored"/>：镜像层（原版本层塔转 180°），加点的锚点取在转后的底边，即本坐标的顶边。
    internal static List<Point2[]>? Cut(ReadOnlySpan<Point2> ring, IReadOnlyList<GapPoint> gaps, long halfGapNm, bool mirrored = false)
    {
        ArgumentNullException.ThrowIfNull(gaps);
        if (gaps.Count == 0)
        {
            return null;
        }

        if (ring.Length < 3 || halfGapNm <= 0)
        {
            throw new ArgumentException("tower outline must have at least three vertices and the gap must be positive");
        }

        Point2[] extended = AddExtraPoint(ring, halfGapNm, mirrored);
        ring = extended;
        int n = ring.Length;

        var cum = new double[n + 1];
        for (int i = 0; i < n; i++)
        {
            cum[i + 1] = cum[i] + Length(ring[i], ring[(i + 1) % n]);
        }

        double perimeter = cum[n];
        var intervals = new List<(double Start, double End)>();
        foreach (GapPoint g in gaps)
        {
            double s = RayHit(ring, cum, g);
            intervals.Add((s - halfGapNm, s + halfGapNm));
        }

        List<(double Start, double End)> merged = Merge(intervals, perimeter);
        double removed = 0;
        foreach ((double a, double b) in merged)
        {
            removed += b - a;
        }

        if (removed >= perimeter)
        {
            throw new InvalidOperationException("wall gaps cover the whole tower outline (S-TC-001 3.7.5 item 5)");
        }

        // 保留区间：相邻缺口之间，从一个缺口的末端到下一个缺口的起端（按周长取模）。
        var pieces = new List<Point2[]>(merged.Count);
        for (int k = 0; k < merged.Count; k++)
        {
            double from = merged[k].End;
            double to = merged[(k + 1) % merged.Count].Start;
            if (k == merged.Count - 1)
            {
                to += perimeter;
            }

            Point2[] piece = Piece(ring, cum, perimeter, from, to);
            if (piece.Length >= 2)
            {
                pieces.Add(piece);
            }
        }

        return pieces;
    }

    /// <summary>射线与环的第一个交点的弧长位置（自环起点量，∈ [0, 周长)）。</summary>
    private static double RayHit(ReadOnlySpan<Point2> ring, double[] cum, GapPoint g)
    {
        int n = ring.Length;
        long y = g.P.Y;
        double bestX = double.NaN, bestS = 0;
        for (int i = 0; i < n; i++)
        {
            Point2 a = ring[i], b = ring[(i + 1) % n];
            if (a.Y == b.Y || Math.Min(a.Y, b.Y) > y || Math.Max(a.Y, b.Y) < y)
            {
                continue;   // 水平边与不跨 y 的边不计
            }

            double t = (double)(y - a.Y) / (b.Y - a.Y);
            double x = a.X + (t * (b.X - a.X));
            bool ahead = g.RayDir < 0 ? x <= g.P.X : x >= g.P.X;
            if (!ahead)
            {
                continue;
            }

            if (double.IsNaN(bestX) || (g.RayDir < 0 ? x > bestX : x < bestX))
            {
                bestX = x;
                bestS = cum[i] + (t * (cum[i + 1] - cum[i]));
            }
        }

        if (double.IsNaN(bestX))
        {
            throw new InvalidOperationException(FormattableString.Invariant($"wall gap ray from {g.P} does not meet the tower outline (S-TC-001 3.7.5 item 5)"));
        }

        return bestS;
    }

    /// <summary>周长上的区间（可越过 0 或周长）规范到 [0, 周长) 起点后按起点排序并合并（含首尾跨 0 的合并）。</summary>
    private static List<(double Start, double End)> Merge(List<(double Start, double End)> raw, double perimeter)
    {
        var list = new List<(double Start, double End)>(raw.Count);
        foreach ((double a, double b) in raw)
        {
            double s = a % perimeter;
            if (s < 0)
            {
                s += perimeter;
            }

            list.Add((s, s + (b - a)));
        }

        Collections.StableSort.Sort(list, Comparer<(double Start, double End)>.Create((p, q) => p.Start.CompareTo(q.Start)));
        var merged = new List<(double Start, double End)>();
        foreach ((double s, double e) in list)
        {
            if (merged.Count > 0 && s <= merged[^1].End)
            {
                merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, e));
            }
            else
            {
                merged.Add((s, e));
            }
        }

        // 末区间越过周长、与首区间相交时把首区间并入末区间（起点仍有序；末区间终点可大于周长）。
        while (merged.Count > 1 && merged[^1].End - perimeter >= merged[0].Start)
        {
            (double s, double e) first = merged[0];
            merged.RemoveAt(0);
            merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, first.e + perimeter));
        }

        return merged;
    }

    /// <summary>
    /// 开缺口前先在外形上加三个点〔RC1 WipeTower.cpp add_extra_point〕：取中点离锚点（包围盒 X 中点、Y 最小）最近的边（float 平方距离，相等取先者；镜像层锚点 Y 取最大），
    /// 在该边起点之后依次插入 中点 + 朝起点 r、中点、中点 + 朝终点 r，r = min(g, 0.9 × 半边长)；float 运算，lround 回 nm。退化边（半边长 &lt; EPSILON）不插。点在边上，几何不变，只多出 G-code 顶点。
    /// </summary>
    private static Point2[] AddExtraPoint(ReadOnlySpan<Point2> ring, long rangeNm, bool mirrored)
    {
        long minX = long.MaxValue, maxX = long.MinValue, minY = long.MaxValue, maxY = long.MinValue;
        foreach (Point2 p in ring)
        {
            minX = Math.Min(minX, p.X);
            maxX = Math.Max(maxX, p.X);
            minY = Math.Min(minY, p.Y);
            maxY = Math.Max(maxY, p.Y);
        }

        // BoundingBox::center() 为整数中点（(min + max) / 2，向零截断）；镜像层原版的底边是本坐标的顶边（转 180° 不改边的次序与距离）。
        float ax = (minX + maxX) / 2, ay = mirrored ? maxY : minY;
        int edge = 0;
        float best = float.MaxValue;
        for (int i = 0; i < ring.Length; i++)
        {
            Point2 a = ring[i], b = ring[(i + 1) % ring.Length];
            float mx = ((float)a.X + b.X) * 0.5f, my = ((float)a.Y + b.Y) * 0.5f;
            float dx = ax - mx, dy = ay - my;
            float d = (dx * dx) + (dy * dy);
            if (d < best)
            {
                best = d;
                edge = i;
            }
        }

        Point2 ea = ring[edge], eb = ring[(edge + 1) % ring.Length];
        float midX = ((float)ea.X + eb.X) * 0.5f, midY = ((float)ea.Y + eb.Y) * 0.5f;
        float toAx = ea.X - midX, toAy = ea.Y - midY, toBx = eb.X - midX, toBy = eb.Y - midY;
        float lenA = MathF.Sqrt((toAx * toAx) + (toAy * toAy)), lenB = MathF.Sqrt((toBx * toBx) + (toBy * toBy));
        if (lenA < 1e-4f || lenB < 1e-4f)
        {
            return ring.ToArray();
        }

        toAx /= lenA;
        toAy /= lenA;
        toBx /= lenB;
        toBy /= lenB;
        float r = Math.Min((float)(int)rangeNm, Math.Min(lenA, lenB) * 0.9f);
        var result = new List<Point2>(ring.Length + 3);
        for (int i = 0; i < ring.Length; i++)
        {
            result.Add(ring[i]);
            if (i == edge)
            {
                result.Add(LRound(midX + (toAx * r), midY + (toAy * r)));
                result.Add(LRound(midX, midY));
                result.Add(LRound(midX + (toBx * r), midY + (toBy * r)));
            }
        }

        return [.. result];
    }

    // std::lround(float)：半数远离零。
    private static Point2 LRound(float x, float y) => new(AwayFromZero(x), AwayFromZero(y));

    private static long AwayFromZero(float v) => v < 0 ? -(long)Math.Floor(0.5 - v) : (long)Math.Floor(v + 0.5);

    /// <summary>弧长区间 [from, to]（to 可大于周长）上的折线：端点按弧长插值（HalfUp 到 nm），中间取原顶点。</summary>
    private static Point2[] Piece(ReadOnlySpan<Point2> ring, double[] cum, double perimeter, double from, double to)
    {
        int n = ring.Length;
        var pts = new List<Point2> { At(ring, cum, perimeter, from) };
        // 环上顶点 i 的弧长为 cum[i]，第二圈为 cum[i] + 周长。
        for (int lap = 0; lap < 2; lap++)
        {
            for (int i = 0; i < n; i++)
            {
                double s = cum[i] + (lap * perimeter);
                if (s > from && s < to)
                {
                    Add(pts, ring[i]);
                }
            }
        }

        Add(pts, At(ring, cum, perimeter, to));
        return [.. pts];
    }

    private static void Add(List<Point2> pts, Point2 p)
    {
        if (pts.Count == 0 || pts[^1] != p)
        {
            pts.Add(p);
        }
    }

    private static Point2 At(ReadOnlySpan<Point2> ring, double[] cum, double perimeter, double s)
    {
        int n = ring.Length;
        s %= perimeter;
        if (s < 0)
        {
            s += perimeter;
        }

        for (int i = 0; i < n; i++)
        {
            if (s <= cum[i + 1])
            {
                double len = cum[i + 1] - cum[i];
                double t = len > 0 ? (s - cum[i]) / len : 0;
                Point2 a = ring[i], b = ring[(i + 1) % n];
                return new Point2(Round(a.X + (t * (b.X - a.X))), Round(a.Y + (t * (b.Y - a.Y))));
            }
        }

        return ring[0];
    }

    private static double Length(Point2 a, Point2 b)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }

    private static long Round(double v) => (long)Math.Floor(v + 0.5);
}
