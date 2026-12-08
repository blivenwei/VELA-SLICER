using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Collections;

namespace SlicerNet.Core.Geo.Region;

/// <summary>
/// P5-5 精确简化。容差 t（nm，1–1000）。
/// 候选：v ∉ K，到直线 uw 的距离 &lt; t，精确比较 cross(u,v,w)² &lt; t²·|uw|²（|cross| ≥ 2^43 时左边 ≥ 2^86 必不成立，提前返回；否则两边都在 Int128 内）。
/// 安全条件：删除后顶点数 ≥ 3、方向不变（二倍面积同号且非零）；闭三角形 uvw 内（含边界）除 u、v、w 之外没有任何环的任何存活顶点
/// （坐标等于 u 或 w 的接触副本除外）；u、w 都是接触点时，另一环不得已有边 u–w（否则删除后两边重合）。
/// 对不交叉的环集合，这保证新边 uw 不产生交叉、接触或包含关系的改变。不满足则保留 v，计入 I-GEO-SIMPLIFY-KEPT。
/// 顺序：每遍按环序，每个环从字典序最小的存活顶点开始走一圈；重复整遍直到一遍不删任何顶点（不动点）。K 在删除过程中不变：被删的顶点都不在 K 中。
/// </summary>
internal sealed class ExactSimplifier
{
    private const long CrossLimit = 1L << 43;

    private Point2[] _p = new Point2[64];
    private int[] _prev = new int[64];
    private int[] _next = new int[64];
    private bool[] _alive = new bool[64];
    private int[] _ringOf = new int[64];
    private int[] _sorted = new int[64];
    private int[] _sortScratch = new int[64];
    private int[] _ringCount = new int[16];
    private Int128[] _ringArea = new Int128[16];
    private int _total;

    /// <summary>就地简化（输出写回 <paramref name="output"/>）。返回删除的顶点数；<paramref name="kept"/> 为最后一遍被保留的候选数。</summary>
    public int Run(RingBuffer rings, ReadOnlySpan<Point2> k, long t, bool dryRun, RingBuffer output, CancellationToken ct, out int kept)
    {
        int rc = rings.RingCount;
        Load(rings);
        int removed = 0;
        kept = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int pass = 0;
            int passKept = 0;
            for (int r = 0; r < rc; r++)
            {
                pass += SimplifyRing(rings.Start(r), r, k, t, dryRun, ref passKept);
                if (dryRun && pass > 0)
                {
                    kept = passKept;
                    return pass;
                }
            }

            removed += pass;
            if (pass == 0)
            {
                kept = passKept;
                break;
            }
        }

        if (!dryRun)
        {
            output.Clear();
            for (int r = 0; r < rc; r++)
            {
                int s = rings.Start(r);
                int e = s + rings.Length(r);
                output.BeginRing();
                for (int i = s; i < e; i++)
                {
                    if (_alive[i])
                    {
                        output.Add(_p[i]);
                    }
                }

                output.EndRing();
            }
        }

        return removed;
    }

    private void Load(RingBuffer rings)
    {
        int n = rings.VertexCount;
        if (_p.Length < n)
        {
            int m = Math.Max(n, _p.Length * 2);
            _p = new Point2[m];
            _prev = new int[m];
            _next = new int[m];
            _alive = new bool[m];
            _ringOf = new int[m];
            _sorted = new int[m];
            _sortScratch = new int[m];
        }

        if (_ringCount.Length < rings.RingCount)
        {
            _ringCount = new int[Math.Max(rings.RingCount, _ringCount.Length * 2)];
            _ringArea = new Int128[_ringCount.Length];
        }

        rings.V.CopyTo(_p);
        for (int r = 0; r < rings.RingCount; r++)
        {
            int s = rings.Start(r);
            int len = rings.Length(r);
            _ringCount[r] = len;
            _ringArea[r] = Predicates.SignedArea2(rings.Ring(r));
            for (int i = 0; i < len; i++)
            {
                int g = s + i;
                _prev[g] = s + (i == 0 ? len - 1 : i - 1);
                _next[g] = s + (i + 1 == len ? 0 : i + 1);
                _alive[g] = true;
                _ringOf[g] = r;
                _sorted[g] = g;
            }
        }

        _total = n;
        StableSort.Sort(_sorted.AsSpan(0, n), new IndexByPoint(_p), _sortScratch.AsSpan(0, n));
    }

    private int SimplifyRing(int anyVertex, int r, ReadOnlySpan<Point2> k, long t, bool dryRun, ref int kept)
    {
        // 存活顶点中字典序最小者为本遍起点。
        int start = anyVertex;
        while (!_alive[start])
        {
            start++;
        }

        int v0 = start;
        for (int c = _next[start]; c != start; c = _next[c])
        {
            if (_p[c] < _p[v0])
            {
                v0 = c;
            }
        }

        int removed = 0;
        int v = v0;
        int steps = _ringCount[r];
        for (int s = 0; s < steps; s++)
        {
            int nextV = _next[v];
            if (_ringCount[r] > 3 && IsCandidate(v, k, t))
            {
                if (IsSafe(v, k, out Int128 newArea))
                {
                    if (dryRun)
                    {
                        return 1;
                    }

                    int u = _prev[v];
                    int w = _next[v];
                    _next[u] = w;
                    _prev[w] = u;
                    _alive[v] = false;
                    _ringCount[r]--;
                    _ringArea[r] = newArea;
                    removed++;
                    if (v == v0)
                    {
                        v0 = w;
                    }
                }
                else
                {
                    kept++;
                }
            }

            v = nextV;
            if (v == v0 && s > 0)
            {
                break;
            }
        }

        return removed;
    }

    private bool IsCandidate(int v, ReadOnlySpan<Point2> k, long t)
    {
        Point2 pv = _p[v];
        if (!k.IsEmpty && k.BinarySearch(pv) >= 0)
        {
            return false;
        }

        Point2 u = _p[_prev[v]], w = _p[_next[v]];
        Int128 cross = Math.BigMul(w.X - u.X, pv.Y - u.Y) - Math.BigMul(w.Y - u.Y, pv.X - u.X);
        Int128 ac = Int128.Abs(cross);
        if (ac >= CrossLimit)
        {
            return false;
        }

        Int128 len2 = Math.BigMul(w.X - u.X, w.X - u.X) + Math.BigMul(w.Y - u.Y, w.Y - u.Y);
        return ac * ac < (Int128)(t * t) * len2;
    }

    private bool IsSafe(int v, ReadOnlySpan<Point2> k, out Int128 newArea)
    {
        int ui = _prev[v], wi = _next[v];
        Point2 u = _p[ui], pv = _p[v], w = _p[wi];
        int r = _ringOf[v];
        Int128 tri = Math.BigMul(pv.X - u.X, w.Y - u.Y) - Math.BigMul(pv.Y - u.Y, w.X - u.X);
        newArea = _ringArea[r] - tri;
        if (newArea == 0 || (newArea > 0) != (_ringArea[r] > 0))
        {
            return false;
        }

        long minX = Math.Min(u.X, Math.Min(pv.X, w.X)), maxX = Math.Max(u.X, Math.Max(pv.X, w.X));
        long minY = Math.Min(u.Y, Math.Min(pv.Y, w.Y)), maxY = Math.Max(u.Y, Math.Max(pv.Y, w.Y));
        int sign = tri > 0 ? 1 : tri < 0 ? -1 : 0;
        for (int i = LowerBoundX(minX); i < _total && _p[_sorted[i]].X <= maxX; i++)
        {
            int g = _sorted[i];
            if (!_alive[g] || g == ui || g == v || g == wi)
            {
                continue;
            }

            Point2 q = _p[g];
            if (q.Y < minY || q.Y > maxY || q == u || q == w)
            {
                continue;
            }

            if (InClosedTriangle(u, pv, w, q, sign))
            {
                return false;
            }
        }

        // u、w 都是接触点：另一环已有边 u–w 时，删除 v 会使两边重合。
        if (!k.IsEmpty && k.BinarySearch(u) >= 0 && k.BinarySearch(w) >= 0)
        {
            for (int i = LowerBoundPoint(u); i < _total && _p[_sorted[i]] == u; i++)
            {
                int g = _sorted[i];
                if (_alive[g] && g != ui && (_p[_next[g]] == w || _p[_prev[g]] == w))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool InClosedTriangle(Point2 a, Point2 b, Point2 c, Point2 q, int sign)
    {
        if (sign == 0)
        {
            // 退化三角形：闭三角形即线段 a–c（b 在其上）。
            return Predicates.Orient(a, c, q) == 0
                && q.X >= Math.Min(a.X, c.X) && q.X <= Math.Max(a.X, c.X)
                && q.Y >= Math.Min(a.Y, c.Y) && q.Y <= Math.Max(a.Y, c.Y);
        }

        int o1 = Predicates.Orient(a, b, q) * sign;
        int o2 = Predicates.Orient(b, c, q) * sign;
        int o3 = Predicates.Orient(c, a, q) * sign;
        return o1 >= 0 && o2 >= 0 && o3 >= 0;
    }

    private int LowerBoundX(long x)
    {
        int lo = 0, hi = _total;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (_p[_sorted[mid]].X < x)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }

    private int LowerBoundPoint(Point2 p)
    {
        int lo = 0, hi = _total;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (_p[_sorted[mid]] < p)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }

    private readonly struct IndexByPoint(Point2[] p) : IComparer<int>
    {
        public int Compare(int x, int y) => p[x].CompareTo(p[y]);
    }
}
