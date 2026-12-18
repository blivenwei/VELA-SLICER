using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Session;

/// <summary>
/// 两组闭合环（非零填充）有没有正面积的交集，能不用布尔运算就判定时直接判定，判不了返回 null 由调用方照常求交（D-PERF-010 第 4 期，摆放核验提速）。
/// 只给证明，不近似：两边环的凸包分离（含边界相接）则交集面积必为 0；找到一点同时在两边某环内部、离两环边界都至少 <see cref="Margin"/>，则交集必有正面积。
/// 每组只收外环（各环单独围成区域、没有孔）；调用方保证这一点，否则不调用。
/// </summary>
internal static class OverlapProof
{
    /// <summary>见证点离两环边界的最小距离（nm）。交集里含半径 1 µm 的圆，整数求交不会把它丢掉。</summary>
    internal const double Margin = 1000;

    /// <summary>一个环与它的凸包（逆时针，去共线点）、包围盒。</summary>
    internal sealed class Shape
    {
        public Shape(Point2[] ring)
        {
            Ring = ring;
            Hull = HullOf(ring);
            long x0 = long.MaxValue, y0 = long.MaxValue, x1 = long.MinValue, y1 = long.MinValue;
            foreach (Point2 p in ring)
            {
                x0 = Math.Min(x0, p.X);
                y0 = Math.Min(y0, p.Y);
                x1 = Math.Max(x1, p.X);
                y1 = Math.Max(y1, p.Y);
            }

            Box = (x0, y0, x1, y1);
            double cx = 0, cy = 0;
            foreach (Point2 p in Hull)
            {
                cx += p.X;
                cy += p.Y;
            }

            Centre = Hull.Length == 0 ? default : (cx / Hull.Length, cy / Hull.Length);
            Turn = SimpleConvexTurn(ring);
            Fill = Turn != 0 ? Turn : SimpleTurn(ring);
        }

        /// <summary>环不自交（简单多边形）时的绕向：1 逆时针、−1 顺时针；自交、折返或退化为 0。</summary>
        public int Fill { get; }

        /// <summary>环是简单凸多边形（不自交、只绕一圈），其区域就是凸包。</summary>
        public bool Convex => Turn != 0;

        /// <summary>简单凸环的绕向：1 逆时针、−1 顺时针；不是简单凸环为 0。</summary>
        public int Turn { get; }

        /// <summary>凸包顶点的平均点（凸包内部），作见证点的首选候选。</summary>
        public (double X, double Y) Centre { get; }

        public Point2[] Ring { get; }

        public Point2[] Hull { get; }

        public (long MinX, long MinY, long MaxX, long MaxY) Box { get; }

        /// <summary>最近一次算出的 this ⊕ (−Other) 顶点（见 <see cref="Separated"/>）。整体替换，多线程读到旧值只会重算。</summary>
        internal SumCache? Sum { get; set; }
    }

    /// <summary>闵可夫斯基和缓存项：另一方的形状与和的顶点。</summary>
    internal sealed record SumCache(Shape Other, Point2[] Vertices);

    /// <summary>true：交集有正面积；false：交集面积为 0；null：判不了。<paramref name="a"/> 的环都按 <paramref name="shift"/> 平移后比较。</summary>
    internal static bool? Overlaps(IReadOnlyList<Shape> a, Point2 shift, IReadOnlyList<Shape> b)
    {
        // b 的各环按非零规则合在一起求交：只有各环都不自交且绕向相同时，合起来的区域才是各环区域之并（绕数同号相加、不会抵消），
        // 才能逐对判定；否则判不了（Codex 第 4 期审查：自交环、反向重叠环）。
        int fill = 0;
        foreach (Shape sb in b)
        {
            if (sb.Fill == 0 || (fill != 0 && sb.Fill != fill))
            {
                return null;
            }

            fill = sb.Fill;
        }

        bool unknown = false;
        foreach (Shape sa in a)
        {
            foreach (Shape sb in b)
            {
                if (sa.Box.MinX + shift.X > sb.Box.MaxX || sb.Box.MinX > sa.Box.MaxX + shift.X || sa.Box.MinY + shift.Y > sb.Box.MaxY || sb.Box.MinY > sa.Box.MaxY + shift.Y)
                {
                    continue;
                }

                if (sa.Hull.Length < 3 || sb.Hull.Length < 3)
                {
                    continue; // 退化：面积为 0
                }

                bool convex = sa.Convex && sb.Convex;
                if (!convex && QuickWitness(sa, shift, sb))
                {
                    return true;
                }

                if (Separated(sa, shift, sb))
                {
                    continue; // 凸包分离：这一对的交集面积为 0
                }

                // 凸包重叠（两环都凸时交集必有正面积）：仍要找到见证点才下结论。极薄的交集在整数求交里可能被舍掉，结论须与求交相同，判不了交给求交。
                if ((convex && QuickWitness(sa, shift, sb)) || Witness(sa, shift, sb))
                {
                    return true;
                }

                unknown = true;
            }
        }

        return unknown ? null : false;
    }

    /// <summary>
    /// 两凸包（逆时针）的交集面积为 0：平移量 <paramref name="shift"/> 不在 b ⊕ (−a)（凸，闵可夫斯基和）的严格内部。整数精确。
    /// 和只与两凸包有关、与平移量无关，按 (a, b) 记在 b 上（同一次找空位里 a 不变、逐格只换平移量）。
    /// </summary>
    private static bool Separated(Shape a, Point2 shift, Shape b)
    {
        SumCache? cached = b.Sum;
        Point2[] sum;
        if (cached is not null && ReferenceEquals(cached.Other, a))
        {
            sum = cached.Vertices;
        }
        else
        {
            sum = MinkowskiSum(a.Hull, b.Hull);
            b.Sum = new SumCache(a, sum);
        }

        return !StrictlyInside(sum, shift);
    }

    /// <summary>
    /// 点在严格凸多边形（逆时针，无共线顶点）的严格内部：以 v0 为扇心二分找所在的扇形，再看它在外边的左侧。整数精确，O(log n)。
    /// </summary>
    private static bool StrictlyInside(Point2[] v, Point2 q)
    {
        int n = v.Length;
        if (n < 3)
        {
            return false;
        }

        Point2 o = v[0];
        if (Cross(o, v[1], q) <= 0 || Cross(o, v[n - 1], q) >= 0)
        {
            return false; // 在 v0 的两条邻边所夹的楔形之外或边上
        }

        // 找最后一个使 q 在射线 v0→vk 左侧的 k（1 ≤ k ≤ n − 2）：q 落在扇形 v0, vk, vk+1 里（含对角线 v0→vk+1）。
        int lo = 1, hi = n - 2;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (Cross(o, v[mid], q) > 0)
            {
                lo = mid;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return Cross(v[lo], v[lo + 1], q) > 0;

        static Int128 Cross(Point2 a, Point2 b, Point2 c) => ((Int128)(b.X - a.X) * (c.Y - a.Y)) - ((Int128)(b.Y - a.Y) * (c.X - a.X));
    }

    /// <summary>b ⊕ (−a) 的顶点（逆时针）：边按极角归并，平行同向的边合成一条，O(n + m)。</summary>
    private static Point2[] MinkowskiSum(Point2[] a, Point2[] b)
    {
        // −a 仍为逆时针凸多边形；从各自最低（y 最小、再 x 最小）的顶点起按极角归并两组边。
        int n = b.Length, m = a.Length;
        int ib = Lowest(b, 1), ia = Lowest(a, -1);
        var sum = new List<Point2>(n + m);
        Point2 cur = new(b[ib].X - a[ia].X, b[ib].Y - a[ia].Y);
        int i = 0, j = 0;
        while (i < n || j < m)
        {
            Point2 eb = i < n ? Edge(b, ib + i, 1) : default, ea = j < m ? Edge(a, ia + j, -1) : default;
            Point2 e;
            if (j >= m)
            {
                e = eb;
                i++;
            }
            else if (i >= n)
            {
                e = ea;
                j++;
            }
            else
            {
                // 极角 [0, 2π) 比较：先比上下半平面，同半平面再比叉积。
                int hb = Half(eb), ha = Half(ea);
                Int128 c = ((Int128)eb.X * ea.Y) - ((Int128)eb.Y * ea.X);
                if (hb < ha || (hb == ha && c > 0))
                {
                    e = eb;
                    i++;
                }
                else if (ha < hb || c < 0)
                {
                    e = ea;
                    j++;
                }
                else
                {
                    // 平行同向：合成一条边。
                    e = new Point2(eb.X + ea.X, eb.Y + ea.Y);
                    i++;
                    j++;
                }
            }

            sum.Add(cur);
            cur = new Point2(cur.X + e.X, cur.Y + e.Y);
        }

        return [.. sum];

        static int Half(Point2 u) => u.Y > 0 || (u.Y == 0 && u.X > 0) ? 0 : 1;
    }

    /// <summary>sign = 1：多边形本身；sign = −1：取负后的多边形。返回其最低（y 最小、再 x 最小）顶点的下标。</summary>
    private static int Lowest(Point2[] p, int sign)
    {
        int best = 0;
        for (int k = 1; k < p.Length; k++)
        {
            long y = sign * p[k].Y, by = sign * p[best].Y, x = sign * p[k].X, bx = sign * p[best].X;
            if (y < by || (y == by && x < bx))
            {
                best = k;
            }
        }

        return best;
    }

    /// <summary>（取负后）多边形第 k 条边（k 取模）。</summary>
    private static Point2 Edge(Point2[] p, int k, int sign)
    {
        Point2 u = p[k % p.Length], v = p[(k + 1) % p.Length];
        return new Point2(sign * (v.X - u.X), sign * (v.Y - u.Y));
    }

    /// <summary>便宜的见证点：两凸包的中心与其中点，核验点在两环内部且离边界足够远。</summary>
    private static bool QuickWitness(Shape sa, Point2 shift, Shape sb)
    {
        (double X, double Y) ca = (sa.Centre.X + shift.X, sa.Centre.Y + shift.Y), cb = sb.Centre;
        foreach ((double x, double y) in (ReadOnlySpan<(double, double)>)[cb, ca])
        {
            if (DeepInside(sa.Ring, shift, x, y) && DeepInside(sb.Ring, default, x, y))
            {
                return true;
            }
        }

        // 两中心连线上两凸包重叠的那一段（A 从 ca 出发的出口、B 从 cb 出发的出口之间）取中点。
        double dx = cb.X - ca.X, dy = cb.Y - ca.Y;
        if (dx == 0 && dy == 0)
        {
            return false;
        }

        double exitA = Exit(sa.Hull, shift, ca, dx, dy), exitB = 1 - Exit(sb.Hull, default, cb, -dx, -dy);
        if (!(exitB < exitA))
        {
            return false;
        }

        double s = (exitA + exitB) / 2;
        double mx = ca.X + (s * dx), my = ca.Y + (s * dy);
        return DeepInside(sa.Ring, shift, mx, my) && DeepInside(sb.Ring, default, mx, my);
    }

    /// <summary>从凸包（逆时针）内的点 c 沿 d 方向射出，离开凸包时的参数（c + s·d）。</summary>
    private static double Exit(Point2[] hull, Point2 shift, (double X, double Y) c, double dx, double dy)
    {
        double best = double.PositiveInfinity;
        for (int i = 0; i < hull.Length; i++)
        {
            Point2 p = hull[i], q = hull[(i + 1) % hull.Length];
            double ex = q.X - p.X, ey = q.Y - p.Y;
            double side = (ex * (c.Y - (p.Y + shift.Y))) - (ey * (c.X - (p.X + shift.X)));
            double rate = (ex * dy) - (ey * dx);
            if (rate < 0)
            {
                best = Math.Min(best, side / -rate);
            }
        }

        return best;
    }

    /// <summary>见证点：两凸包交集（凸多边形，浮点）的形心，核验它在两环内部且离边界足够远。</summary>
    private static bool Witness(Shape sa, Point2 shift, Shape sb)
    {
        var poly = new List<(double X, double Y)>(sa.Hull.Length);
        foreach (Point2 p in sa.Hull)
        {
            poly.Add((p.X + shift.X, p.Y + shift.Y));
        }

        for (int i = 0; i < sb.Hull.Length && poly.Count > 0; i++)
        {
            Point2 p = sb.Hull[i], q = sb.Hull[(i + 1) % sb.Hull.Length];
            poly = Clip(poly, p.X, p.Y, q.X, q.Y);
        }

        if (poly.Count < 3)
        {
            return false;
        }

        double area = 0, cx = 0, cy = 0;
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
        {
            double cr = (poly[j].X * poly[i].Y) - (poly[i].X * poly[j].Y);
            area += cr;
            cx += (poly[j].X + poly[i].X) * cr;
            cy += (poly[j].Y + poly[i].Y) * cr;
        }

        if (Math.Abs(area) < 1e-6)
        {
            return false;
        }

        cx /= 3 * area;
        cy /= 3 * area;
        return DeepInside(sa.Ring, shift, cx, cy) && DeepInside(sb.Ring, default, cx, cy);
    }

    /// <summary>Sutherland–Hodgman：保留有向线 pq 左侧（含线上）部分。</summary>
    private static List<(double X, double Y)> Clip(List<(double X, double Y)> poly, double px, double py, double qx, double qy)
    {
        var result = new List<(double X, double Y)>(poly.Count + 1);
        double ex = qx - px, ey = qy - py;
        double Side((double X, double Y) r) => (ex * (r.Y - py)) - (ey * (r.X - px));
        for (int i = 0; i < poly.Count; i++)
        {
            (double X, double Y) cur = poly[i], prev = poly[(i + poly.Count - 1) % poly.Count];
            double sc = Side(cur), sp = Side(prev);
            if (sc >= 0)
            {
                if (sp < 0)
                {
                    result.Add(Cross(prev, cur, sp, sc));
                }

                result.Add(cur);
            }
            else if (sp >= 0)
            {
                result.Add(Cross(prev, cur, sp, sc));
            }
        }

        return result;

        static (double X, double Y) Cross((double X, double Y) a, (double X, double Y) b, double sa, double sb)
        {
            double t = sa / (sa - sb);
            return (a.X + ((b.X - a.X) * t), a.Y + ((b.Y - a.Y) * t));
        }
    }

    /// <summary>点在环内（非零环绕）且离环的每条边都至少 <see cref="Margin"/>。浮点误差远小于余量。</summary>
    private static bool DeepInside(Point2[] ring, Point2 shift, double x, double y)
    {
        int winding = 0;
        for (int i = 0, j = ring.Length - 1; i < ring.Length; j = i++)
        {
            double ax = ring[j].X + shift.X, ay = ring[j].Y + shift.Y, bx = ring[i].X + shift.X, by = ring[i].Y + shift.Y;
            double dx = bx - ax, dy = by - ay;
            double len2 = (dx * dx) + (dy * dy);
            double t = len2 == 0 ? 0 : Math.Clamp((((x - ax) * dx) + ((y - ay) * dy)) / len2, 0, 1);
            double nx = ax + (t * dx) - x, ny = ay + (t * dy) - y;
            if ((nx * nx) + (ny * ny) < Margin * Margin)
            {
                return false;
            }

            double side = (dx * (y - ay)) - (dy * (x - ax));
            if (ay <= y)
            {
                if (by > y && side > 0)
                {
                    winding++;
                }
            }
            else if (by <= y && side < 0)
            {
                winding--;
            }
        }

        return winding != 0;
    }

    /// <summary>
    /// 环（去掉相邻重复点后）每处都同向转（共线的直行可以，折返不行）、总转角恰为一圈：简单凸多边形，返回绕向（1 / −1）；否则 0。
    /// 转向的正负由整数叉积定；总转角是 2π 的整数倍，浮点累加只用来分辨一圈与多圈。
    /// </summary>
    private static int SimpleConvexTurn(Point2[] ring)
    {
        var p = new List<Point2>(ring.Length);
        foreach (Point2 q in ring)
        {
            if (p.Count == 0 || p[^1] != q)
            {
                p.Add(q);
            }
        }

        while (p.Count > 1 && p[^1] == p[0])
        {
            p.RemoveAt(p.Count - 1);
        }

        int n = p.Count;
        if (n < 3)
        {
            return 0;
        }

        int sign = 0;
        double total = 0;
        for (int i = 0; i < n; i++)
        {
            Point2 a = p[(i + n - 1) % n], o = p[i], c = p[(i + 1) % n];
            long e1x = o.X - a.X, e1y = o.Y - a.Y, e2x = c.X - o.X, e2y = c.Y - o.Y;
            Int128 cross = ((Int128)e1x * e2y) - ((Int128)e1y * e2x);
            Int128 dot = ((Int128)e1x * e2x) + ((Int128)e1y * e2y);
            if (cross == 0)
            {
                if (dot < 0)
                {
                    return 0; // 折返
                }

                continue; // 共线直行
            }

            int s = cross > 0 ? 1 : -1;
            if (sign != 0 && s != sign)
            {
                return 0;
            }

            sign = s;
            total += Math.Atan2((double)cross, (double)dot);
        }

        return sign != 0 && Math.Abs(Math.Abs(total) - (2 * Math.PI)) < 1 ? sign : 0;
    }

    /// <summary>环不自交时按有向面积给绕向（1 / −1），否则 0：去掉相邻重复点后，不相邻的边两两不相交（含端点相接），相邻的边不折返。O(n²) 整数精确。</summary>
    private static int SimpleTurn(Point2[] ring)
    {
        var p = new List<Point2>(ring.Length);
        foreach (Point2 q in ring)
        {
            if (p.Count == 0 || p[^1] != q)
            {
                p.Add(q);
            }
        }

        while (p.Count > 1 && p[^1] == p[0])
        {
            p.RemoveAt(p.Count - 1);
        }

        int n = p.Count;
        if (n < 3)
        {
            return 0;
        }

        for (int i = 0; i < n; i++)
        {
            Point2 a = p[i], b = p[(i + 1) % n], c = p[(i + 2) % n];
            if (Orient(a, b, c) == 0 && Dot(b, a, c) > 0)
            {
                return 0; // 相邻两边折返重叠
            }

            for (int j = i + 2; j < n; j++)
            {
                if (i == 0 && j == n - 1)
                {
                    continue; // 首尾两边相邻
                }

                if (SegmentsTouch(a, b, p[j], p[(j + 1) % n]))
                {
                    return 0;
                }
            }
        }

        Int128 area = 0;
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            area += ((Int128)p[j].X * p[i].Y) - ((Int128)p[i].X * p[j].Y);
        }

        return area > 0 ? 1 : area < 0 ? -1 : 0;

        static Int128 Orient(Point2 o, Point2 u, Point2 v) => ((Int128)(u.X - o.X) * (v.Y - o.Y)) - ((Int128)(u.Y - o.Y) * (v.X - o.X));

        // (a − b)·(c − b)：在 b 处的夹角为 0（折返）时为正。
        static Int128 Dot(Point2 b, Point2 a, Point2 c) => ((Int128)(a.X - b.X) * (c.X - b.X)) + ((Int128)(a.Y - b.Y) * (c.Y - b.Y));

        static bool OnSegment(Point2 u, Point2 v, Point2 q) =>
            Math.Min(u.X, v.X) <= q.X && q.X <= Math.Max(u.X, v.X) && Math.Min(u.Y, v.Y) <= q.Y && q.Y <= Math.Max(u.Y, v.Y);

        static bool SegmentsTouch(Point2 a, Point2 b, Point2 c, Point2 d)
        {
            Int128 d1 = Orient(c, d, a), d2 = Orient(c, d, b), d3 = Orient(a, b, c), d4 = Orient(a, b, d);
            if (((d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0)) && ((d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0)))
            {
                return true;
            }

            return (d1 == 0 && OnSegment(c, d, a)) || (d2 == 0 && OnSegment(c, d, b)) || (d3 == 0 && OnSegment(a, b, c)) || (d4 == 0 && OnSegment(a, b, d));
        }
    }

    /// <summary>Andrew 单调链凸包，逆时针、去共线点；点少于 3 个或全部共线时返回去重后的点（长度 &lt; 3 表示退化）。</summary>
    internal static Point2[] HullOf(Point2[] ring)
    {
        var pts = new List<Point2>(ring);
        SlicerNet.Core.Collections.StableSort.Sort(pts, Comparer<Point2>.Create((p, q) => p.X != q.X ? p.X.CompareTo(q.X) : p.Y.CompareTo(q.Y)));
        int n = pts.Count;
        if (n < 3)
        {
            return [.. pts];
        }

        var hull = new Point2[2 * n];
        int k = 0;
        for (int i = 0; i < n; i++)
        {
            while (k >= 2 && Turn(hull[k - 2], hull[k - 1], pts[i]) <= 0)
            {
                k--;
            }

            hull[k++] = pts[i];
        }

        for (int i = n - 2, lower = k + 1; i >= 0; i--)
        {
            while (k >= lower && Turn(hull[k - 2], hull[k - 1], pts[i]) <= 0)
            {
                k--;
            }

            hull[k++] = pts[i];
        }

        return hull[..Math.Max(k - 1, 0)];

        static Int128 Turn(Point2 o, Point2 a, Point2 b) => ((Int128)(a.X - o.X) * (b.Y - o.Y)) - ((Int128)(a.Y - o.Y) * (b.X - o.X));
    }
}
