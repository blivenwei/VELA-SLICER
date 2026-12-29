using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Arrange.Nest;

/// <summary>无拟合多边形（NFP）：凸对凸的 Cuninghame-Green 构造、矩形床的内拟合多边形与位置校正〔libnest2d〕。</summary>
internal static class Nfp
{
    private struct Edge
    {
        internal Point2 First;
        internal Point2 Second;
    }

    /// <summary>
    /// <c>nfpConvexOnly</c>（此处以 Int128 交叉相乘精确比较）：两凸多边形的 NFP 与其最下最左的顶点。
    /// 边按方向角排序；平行边的先后（原版 std::sort 未指定）只改变共线中间点，后续 diff_ex 会去掉共线点，结果不变。
    /// </summary>
    internal static (NShape Nfp, Point2 Bottom) ConvexOnly(NShape sh, NShape other)
    {
        Point2[] a = sh.Contour;
        Point2[] b = other.Contour;
        var edges = new List<Edge>(a.Length + b.Length);

        void AddEdge(Point2 v1, Point2 v2)
        {
            long dx = v2.X - v1.X;
            long dy = v2.Y - v1.Y;
            if (unchecked(dx * dx + dy * dy) > 0)
            {
                edges.Add(new Edge { First = v1, Second = v2 });
            }
        }

        if (a.Length > 0)
        {
            for (int i = 0; i + 1 < a.Length; i++)
            {
                if (a[i] != a[i + 1])
                {
                    AddEdge(a[i], a[i + 1]);
                }
            }

            AddEdge(a[^1], a[0]);
        }

        if (b.Length > 0)
        {
            for (int i = 0; i + 1 < b.Length; i++)
            {
                if (b[i] != b[i + 1])
                {
                    AddEdge(b[i + 1], b[i]);
                }
            }

            AddEdge(b[0], b[^1]);
        }

        Collections.StableSort.Sort(edges, Comparer<Edge>.Create(static (e1, e2) => Less(e1, e2) ? -1 : Less(e2, e1) ? 1 : 0));

        if (edges.Count == 0)
        {
            return (NShape.Empty, default);
        }

        var rsh = new List<Point2>(2 * edges.Count) { edges[0].First, edges[0].Second };
        Point2 bottom = NItem.Vsort(rsh[0], rsh[1]) ? rsh[0] : rsh[1];
        int tmp = 1;
        for (int k = 1; k < edges.Count; k++)
        {
            Point2 d = NestGeo.Sub(rsh[tmp], edges[k].First);
            Point2 p = NestGeo.Add(edges[k].Second, d);
            rsh.Add(p);
            if (NItem.Vsort(p, bottom))
            {
                bottom = p;
            }

            tmp++;
        }

        return (new NShape([.. rsh]), bottom);
    }

    private static bool Less(in Edge e1, in Edge e2)
    {
        long p1x = e1.Second.X - e1.First.X;
        long p1y = e1.Second.Y - e1.First.Y;
        long p2x = e2.Second.X - e2.First.X;
        long p2y = e2.Second.Y - e2.First.Y;

        // lcos = dot(p, (1,0)) = x；lsin = −dotperp(p, (1,0)) = y。
        int q0 = Quadrant(p1x, p1y);
        int q1 = Quadrant(p2x, p2y);
        if (q0 == q1)
        {
            Int128 lsq1 = ((Int128)p1x * p1x) + ((Int128)p1y * p1y);
            Int128 lsq2 = ((Int128)p2x * p2x) + ((Int128)p2y * p2y);
            int sign = q0 == 1 || q0 == 2 ? -1 : 1;

            // pcos_i = sign·lcos_i²/lsq_i；比较 pcos1 与 pcos2 ⇔ 比较 sign·(lcos1²·lsq2 − lcos2²·lsq1) 的符号。
            Int128 c1 = (Int128)p1x * p1x * lsq2;
            Int128 c2 = (Int128)p2x * p2x * lsq1;
            int cmp = sign > 0 ? c1.CompareTo(c2) : c2.CompareTo(c1); // cmp = sign(pcos1 − pcos2)
            return q0 < 2 ? cmp > 0 : cmp < 0;
        }

        return q0 < q1;

        static int Quadrant(long lcos, long lsin)
        {
            if (lcos == 0)
            {
                return lsin > 0 ? 1 : 3;
            }

            if (lsin == 0)
            {
                return lcos > 0 ? 0 : 2;
            }

            ReadOnlySpan<int> quadrants = [0, 3, 1, 2];
            return quadrants[((lcos < 0 ? 1 : 0) << 1) + (lsin < 0 ? 1 : 0)];
        }
    }

    internal static Point2 RightmostUpVertex(NShape sh) => NItem.MaxVsort(sh.Contour);

    /// <summary>件 <paramref name="sliding"/> 完整放在矩形床内时，其参考点（最上最右的顶点）能到的矩形；放不进为 null。大 1 nm 以内视为刚好放得进（宽或高收成 0，甚至反向 1）。</summary>
    internal static NBox? InnerRect(in NBox bed, NShape sliding)
    {
        NBox box = NestGeo.Envelope(sliding.Contour);
        Point2 top = RightmostUpVertex(sliding);
        long left = bed.MinX + (top.X - box.MinX), right = bed.MaxX + (top.X - box.MaxX);
        long upper = bed.MaxY, lower = bed.MinY + box.Height;
        if (left > right + 1 || lower > upper + 1)
        {
            return null;
        }

        return NBox.Of(new Point2(Math.Min(left, right), Math.Min(lower, upper)), new Point2(Math.Max(left, right), Math.Max(lower, upper)));
    }

    /// <summary>退化的可行域向两侧各撑开的量（nm），远小于放后核验的容差。</summary>
    private const long Band = 10;

    /// <summary>
    /// 参考点的可行域：床内拟合矩形减去各 NFP。件与床在某一向等宽时矩形收成一条线，按细长矩形求差；两向都等宽时收成一点，被任一 NFP 盖住即放不下，否则为单点形状。放不进床时为空。
    /// </summary>
    internal static List<NShape> Feasible(in NBox bed, NShape sliding, NShape[] nfps)
    {
        if (InnerRect(bed, sliding) is not { } r)
        {
            return [];
        }

        bool thinX = r.Width <= 1, thinY = r.Height <= 1;
        if (thinX && thinY)
        {
            foreach (NShape nfp in nfps)
            {
                if (NestGeo.WithinPoint(r.Min, nfp))
                {
                    return [];
                }
            }

            return [new NShape([r.Min])];
        }

        long dx = thinX ? Band : 0, dy = thinY ? Band : 0;
        var inner = new NShape(
        [
            new Point2(r.MinX - dx, r.MaxY + dy),
            new Point2(r.MaxX + dx, r.MaxY + dy),
            new Point2(r.MaxX + dx, r.MinY - dy),
            new Point2(r.MinX - dx, r.MinY - dy),
            new Point2(r.MinX - dx, r.MaxY + dy),
        ]);
        return NestGeo.DiffEx([inner], nfps);
    }

    /// <summary>静止形状 <paramref name="stationary"/> 与轨道形状 <paramref name="orbiting"/> 的 NFP，平移到位：轨道件的参考点（最上最右的顶点）落在它的内部即两件相交。
    /// NFP 最下最左的顶点就是静止形状最下最左的顶点。</summary>
    internal static NShape Around(NShape stationary, NShape orbiting)
    {
        (NShape nfp, Point2 bottom) = ConvexOnly(stationary, orbiting);
        return NestGeo.Translate(nfp, NestGeo.Sub(NItem.MinVsort(stationary.Contour), bottom));
    }

    internal static List<NShape> Merge(IReadOnlyList<NShape> shapes, NShape sh)
    {
        List<NShape> m = NestGeo.UnionEx(shapes);
        m.Add(sh);
        return NestGeo.UnionEx(m);
    }
}
