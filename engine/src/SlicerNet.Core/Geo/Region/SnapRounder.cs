using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Collections;

namespace SlicerNet.Core.Geo.Region;

/// <summary>
/// 半开像素与线段的精确相交判定。格点 k 的像素为 [k − ½, k + ½)²，与"中点向 +∞"一致。坐标乘 2 后像素为 [2k − 1, 2k + 1)²，端点为偶数、像素边界为奇数，
/// 所以线段端点永远不在像素边界上：交集为空、为一个角点（线段只擦过角点）或含像素内点。只擦过角点时，只有左下角属于半开像素。维持半开像素，不改为闭像素。
/// </summary>
internal static class PixelPredicates
{
    public static bool SegmentHitsPixel(Point2 a, Point2 b, Point2 k)
    {
        var a2 = new Point2(2 * a.X, 2 * a.Y);
        var b2 = new Point2(2 * b.X, 2 * b.Y);
        long l = (2 * k.X) - 1, r = (2 * k.X) + 1, d = (2 * k.Y) - 1, u = (2 * k.Y) + 1;

        // 分离轴：x、y 与线段法向（凸集相交的精确判定）。
        if (Math.Max(a2.X, b2.X) < l || Math.Min(a2.X, b2.X) > r || Math.Max(a2.Y, b2.Y) < d || Math.Min(a2.Y, b2.Y) > u)
        {
            return false;
        }

        int o0 = Predicates.Orient(a2, b2, new Point2(l, d));
        int o1 = Predicates.Orient(a2, b2, new Point2(r, d));
        int o2 = Predicates.Orient(a2, b2, new Point2(r, u));
        int o3 = Predicates.Orient(a2, b2, new Point2(l, u));
        int pos = (o0 > 0 ? 1 : 0) + (o1 > 0 ? 1 : 0) + (o2 > 0 ? 1 : 0) + (o3 > 0 ? 1 : 0);
        int neg = (o0 < 0 ? 1 : 0) + (o1 < 0 ? 1 : 0) + (o2 < 0 ? 1 : 0) + (o3 < 0 ? 1 : 0);
        if (pos == 4 || neg == 4)
        {
            return false;
        }

        if (pos + neg == 3 && (pos == 3 || neg == 3))
        {
            // 直线只经过一个角点、其余三个角点在同侧：交集就是这个角点；只有左下角 (l, d) 属于半开像素。
            return o0 == 0;
        }

        return true;
    }
}

/// <summary>
/// P4b 一次热像素吸附（Hobby 1999，Goodrich 等 1997）。热像素 = 全部顶点 + 全部真交叉点的 HalfUp 格点；每条边改道为依次连接其经过的热像素中心的折线；
/// 再在严格落在片段开内部的热像素中心处拆分（保险拆分，只在已有格点上拆分，不移动任何点）。相对库输出的位移每坐标分量 ≤ ½ nm。输出为有向片段（方向同原边），交给 P4c。
/// </summary>
internal sealed class SnapRounder
{
    private Point2[] _hot = new Point2[64];
    private Point2[] _hotScratch = new Point2[64];
    private int _hotCount;
    private readonly List<Point2> _crossings = new();
    private readonly List<int> _order = new();
    private readonly List<int> _active = new();
    private readonly List<Point2> _hits = new();
    private readonly List<Point2> _path = new();

    /// <summary>输出片段的起点、终点（方向同原边）。</summary>
    public List<Point2> From { get; } = new();

    public List<Point2> To { get; } = new();

    public void Run(RingBuffer rings, CancellationToken ct)
    {
        From.Clear();
        To.Clear();
        EnumerateCrossings(rings, ct);
        BuildHotPixels(rings);
        ct.ThrowIfCancellationRequested();

        ReadOnlySpan<Point2> v = rings.V;
        int iter = 0;
        for (int r = 0; r < rings.RingCount; r++)
        {
            int s = rings.Start(r);
            int n = rings.Length(r);
            for (int i = 0; i < n; i++)
            {
                if ((++iter & 4095) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                }

                Reroute(v[s + i], v[s + (i + 1 == n ? 0 : i + 1)]);
            }
        }
    }

    // 1. 全部真交叉对：按 x 排序的区间扫描找包围盒相交的边对，再精确分类（P4 很少触发，不需要 Bentley–Ottmann）。
    private void EnumerateCrossings(RingBuffer rings, CancellationToken ct)
    {
        _crossings.Clear();
        ReadOnlySpan<Point2> v = rings.V;
        int e = rings.VertexCount;
        var next = new int[e];
        for (int r = 0; r < rings.RingCount; r++)
        {
            int s = rings.Start(r);
            int n = rings.Length(r);
            for (int i = 0; i < n; i++)
            {
                next[s + i] = s + (i + 1 == n ? 0 : i + 1);
            }
        }

        _order.Clear();
        for (int i = 0; i < e; i++)
        {
            _order.Add(i);
        }

        Point2[] vv = v.ToArray();
        StableSort.Sort(_order, Comparer<int>.Create((x, y) =>
            Math.Min(vv[x].X, vv[next[x]].X).CompareTo(Math.Min(vv[y].X, vv[next[y]].X))));

        _active.Clear();
        int iter = 0;
        foreach (int f in _order)
        {
            Point2 a = vv[f], b = vv[next[f]];
            long minX = Math.Min(a.X, b.X);
            long minY = Math.Min(a.Y, b.Y), maxY = Math.Max(a.Y, b.Y);
            int w = 0;
            for (int k = 0; k < _active.Count; k++)
            {
                int g = _active[k];
                Point2 c = vv[g], d = vv[next[g]];
                if (Math.Max(c.X, d.X) < minX)
                {
                    continue; // 已离开扫描区间
                }

                _active[w++] = g;
                if ((++iter & 4095) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                }

                if (Math.Max(c.Y, d.Y) < minY || Math.Min(c.Y, d.Y) > maxY)
                {
                    continue;
                }

                if (Predicates.ClassifySegments(a, b, c, d) == SegmentRelation.ProperCross)
                {
                    _crossings.Add(Construct.Intersection(a, b, c, d));
                }
            }

            _active.RemoveRange(w, _active.Count - w);
            _active.Add(f);
        }
    }

    // 2. 热像素：全部顶点 + 交叉格点，排序去重。
    private void BuildHotPixels(RingBuffer rings)
    {
        int n = rings.VertexCount + _crossings.Count;
        if (_hot.Length < n)
        {
            _hot = new Point2[n];
            _hotScratch = new Point2[n];
        }

        rings.V.CopyTo(_hot);
        for (int i = 0; i < _crossings.Count; i++)
        {
            _hot[rings.VertexCount + i] = _crossings[i];
        }

        StableSort.Sort(_hot.AsSpan(0, n), default(PointComparer), _hotScratch.AsSpan(0, n));
        int w = 0;
        for (int i = 0; i < n; i++)
        {
            if (w == 0 || _hot[i] != _hot[w - 1])
            {
                _hot[w++] = _hot[i];
            }
        }

        _hotCount = w;
    }

    // 3–5. 改道与保险拆分。
    private void Reroute(Point2 a, Point2 b)
    {
        _hits.Clear();
        long minX = Math.Min(a.X, b.X), maxX = Math.Max(a.X, b.X);
        long minY = Math.Min(a.Y, b.Y), maxY = Math.Max(a.Y, b.Y);

        // 端点为格点时，与线段相交的像素中心必在线段包围盒内（见类注释），只查这个范围。
        for (int i = LowerBoundX(minX); i < _hotCount && _hot[i].X <= maxX; i++)
        {
            Point2 k = _hot[i];
            if (k.Y >= minY && k.Y <= maxY && PixelPredicates.SegmentHitsPixel(a, b, k))
            {
                _hits.Add(k);
            }
        }

        // 沿边方向排序：先比主轴坐标，主轴平局再比副轴坐标，方向与边一致。
        long dx = b.X - a.X, dy = b.Y - a.Y;
        bool xMajor = Math.Abs(dx) >= Math.Abs(dy);
        int sMain = xMajor ? Math.Sign(dx) : Math.Sign(dy);
        int sMinor = xMajor ? Math.Sign(dy) : Math.Sign(dx);
        StableSort.Sort(_hits, Comparer<Point2>.Create((p, q) =>
        {
            long pm = xMajor ? p.X : p.Y, qm = xMajor ? q.X : q.Y;
            int c = pm.CompareTo(qm) * sMain;
            if (c != 0)
            {
                return c;
            }

            long pn = xMajor ? p.Y : p.X, qn = xMajor ? q.Y : q.X;
            return pn.CompareTo(qn) * sMinor;
        }));

        _path.Clear();
        foreach (Point2 h in _hits)
        {
            if (_path.Count == 0 || _path[^1] != h)
            {
                _path.Add(h);
            }
        }

        for (int i = 0; i + 1 < _path.Count; i++)
        {
            SplitAndEmit(_path[i], _path[i + 1]);
        }
    }

    private readonly List<Point2> _inner = new();

    private void SplitAndEmit(Point2 c, Point2 d)
    {
        _inner.Clear();
        long minX = Math.Min(c.X, d.X), maxX = Math.Max(c.X, d.X);
        long minY = Math.Min(c.Y, d.Y), maxY = Math.Max(c.Y, d.Y);
        for (int i = LowerBoundX(minX); i < _hotCount && _hot[i].X <= maxX; i++)
        {
            Point2 k = _hot[i];
            if (k.Y >= minY && k.Y <= maxY && k != c && k != d && Predicates.Orient(c, d, k) == 0)
            {
                _inner.Add(k);
            }
        }

        if (_inner.Count == 0)
        {
            From.Add(c);
            To.Add(d);
            return;
        }

        StableSort.Sort(_inner, Comparer<Point2>.Create((p, q) => Predicates.CompareAlongLine(c, d, p, q)));
        Point2 prev = c;
        foreach (Point2 k in _inner)
        {
            From.Add(prev);
            To.Add(k);
            prev = k;
        }

        From.Add(prev);
        To.Add(d);
    }

    private int LowerBoundX(long x)
    {
        int lo = 0, hi = _hotCount;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (_hot[mid].X < x)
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
}
