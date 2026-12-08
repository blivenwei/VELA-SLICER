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
    /// <c>nfpConvexOnly</c>（此处以 Int128 交叉相乘精确比较）：两凸多边形的 NFP 与其参考点（最上最右的顶点）。
    /// 边按方向角排序；平行边的先后（原版 std::sort 未指定）只改变共线中间点，后续 diff_ex 会去掉共线点，结果不变。
    /// </summary>
    internal static (NShape Nfp, Point2 Top) ConvexOnly(NShape sh, NShape other)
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
        Point2 top = NItem.Vsort(rsh[0], rsh[1]) ? rsh[1] : rsh[0];
        int tmp = 1;
        for (int k = 1; k < edges.Count; k++)
        {
            Point2 d = NestGeo.Sub(rsh[tmp], edges[k].First);
            Point2 p = NestGeo.Add(edges[k].Second, d);
            rsh.Add(p);
            if (NItem.Vsort(top, p))
            {
                top = p;
            }

            tmp++;
        }

        return (new NShape([.. rsh]), top);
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

    internal static NShape InnerRectBed(in NBox bed, NShape other)
    {
        NBox sbox = NestGeo.Envelope(other.Contour);
        long sheight = sbox.Height;
        long swidth = sbox.Width;
        Point2 slidingTop = RightmostUpVertex(other);
        long leftOffset = slidingTop.X - sbox.MinX;
        long rightOffset = slidingTop.X - sbox.MaxX;
        const long topOffset = 0;
        long bottomOffset = sheight;

        long boxWidth = bed.Width;
        long boxHeight = bed.Height;
        if (sheight > boxHeight || swidth > boxWidth)
        {
            return NShape.Empty;
        }

        long bedMinx = bed.MinX;
        long bedMiny = bed.MinY;
        long bedMaxx = bed.MaxX;
        long bedMaxy = bed.MaxY;
        return new NShape(
        [
            new Point2(bedMinx + leftOffset, bedMaxy + topOffset),
            new Point2(bedMaxx + rightOffset, bedMaxy + topOffset),
            new Point2(bedMaxx + rightOffset, bedMiny + bottomOffset),
            new Point2(bedMinx + leftOffset, bedMiny + bottomOffset),
            new Point2(bedMinx + leftOffset, bedMaxy + topOffset),
        ]);
    }

    /// <summary><c>correctNfpPosition</c>：把 NFP 平移到使轨道件最下最左顶点贴住静止件最上最右顶点的位置。</summary>
    internal static NShape CorrectPosition(NShape nfp, Point2 nfpTop, Point2 stationaryTop, NItem orbiter)
    {
        Point2 touchOther = orbiter.LeftmostBottomVertex();
        Point2 dtouch = NestGeo.Sub(stationaryTop, touchOther);
        Point2 topOther = NestGeo.Add(orbiter.RightmostTopVertex(), dtouch);
        Point2 dnfp = NestGeo.Sub(topOther, nfpTop);
        return NestGeo.Translate(nfp, dnfp);
    }

    internal static List<NShape> Merge(IReadOnlyList<NShape> shapes, NShape sh)
    {
        List<NShape> m = NestGeo.UnionEx(shapes);
        m.Add(sh);
        return NestGeo.UnionEx(m);
    }
}
