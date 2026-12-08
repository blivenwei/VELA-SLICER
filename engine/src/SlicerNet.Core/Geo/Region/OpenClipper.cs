using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Geo.Region;

/// <summary>
/// 开放折线裁剪（自有精确实现，不经 Clipper2）。前置条件：裁剪区域为规范集合（严格简单、外 CCW、孔 CW，即每条有向边的填充侧在左）。
///
/// 内外归属：
/// - 只在每条折线的第一段起点做点在区域内的判定（逐环 <see cref="Predicates.PointInRing"/>，跳过包围盒不含该点的环），且只在起点不在边界上时调用；
/// - 边界上的格点 q（段的起点、折线顶点、段与边界顶点或边相接的点、共线重合区间的端点、两环接触点）一律用扇区判定：
///   收集 q 处的全部边界射线（以 q 为起点的边给出"出射线"，以 q 为终点的边给出"入射线"，q 在开内部的边两者都给），按精确角序排列；
///   行进方向与某条射线同向即"在边界上"（重合区间）；否则取顺时针方向紧邻的射线：出射线 → 其逆时针一侧是填充（内），入射线 → 其逆时针一侧是空（外）。
///   两环接触点（≥ 4 条射线）由此自然处理。
/// - 真交叉点（有理点）：越过一条边，行进方向在该边左侧即进入内部。
/// 保留规则：Inside 保留"内"与"在边界上"的子段，Outside 保留"外"的子段。
/// 输出顶点只有保留区间的首尾与区间内的原始折线顶点；只用于切分的接触点不出现。交点按 HalfUp 吸附（Construct.Intersection）。
/// 输出顺序：先按输入折线序号，再按沿折线的参数；方向与输入一致。
/// </summary>
internal sealed class OpenClipper
{
    private Point2[] _c = [];
    private Point2[] _d = [];
    private readonly List<int> _cand = new();

    // 均匀格网索引：每条边界边登记在其包围盒覆盖的全部格子中（CSR：_cellStart / _cellEdges）。
    private long _gx0, _gy0, _cell;
    private int _gw, _gh;
    private int[] _cellStart = [];
    private int[] _cellEdges = [];
    private int[] _mark = [];
    private int _stamp;
    private BoundingBox2[] _ringBox = [];
    private readonly List<Ev> _events = new();
    private readonly List<(long Dx, long Dy, bool Out)> _rays = new();
    private Point2[][] _ringArrays = [];

    public PolylineSet Run(RingBuffer region, PolylineInput lines, ClipKeep keep, CancellationToken ct, out int dropped)
    {
        dropped = 0;
        Index(region);
        var output = new List<Point2[]>();
        var run = new List<Point2>();
        for (int li = 0; li < lines.Count; li++)
        {
            ct.ThrowIfCancellationRequested();
            ReadOnlySpan<Point2> line = Dedupe(lines.Line(li));
            if (line.Length < 2)
            {
                dropped++; // 少于 2 个不同顶点的折线丢弃并计数
                continue;
            }

            ClipLine(line, keep, output, run);
        }

        return new PolylineSet([.. output]);
    }

    private static Point2[] Dedupe(ReadOnlySpan<Point2> line)
    {
        var r = new List<Point2>(line.Length);
        foreach (Point2 p in line)
        {
            if (r.Count == 0 || r[^1] != p)
            {
                r.Add(p);
            }
        }

        return [.. r];
    }

    private void Index(RingBuffer region)
    {
        int e = region.VertexCount;
        _c = new Point2[e];
        _d = new Point2[e];
        _ringArrays = new Point2[region.RingCount][];
        ReadOnlySpan<Point2> v = region.V;
        for (int r = 0; r < region.RingCount; r++)
        {
            int s = region.Start(r);
            int n = region.Length(r);
            _ringArrays[r] = region.Ring(r).ToArray();
            for (int i = 0; i < n; i++)
            {
                _c[s + i] = v[s + i];
                _d[s + i] = v[s + (i + 1 == n ? 0 : i + 1)];
            }
        }

        BuildGrid(e);
        _ringBox = new BoundingBox2[region.RingCount];
        for (int r = 0; r < region.RingCount; r++)
        {
            _ringBox[r] = BoundingBox2.Of(region.Ring(r));
        }
    }

    private void BuildGrid(int e)
    {
        BoundingBox2 box = BoundingBox2.Empty;
        for (int i = 0; i < e; i++)
        {
            box = box.Include(_c[i]);
        }

        _mark = new int[e];
        _stamp = 0;
        if (e == 0)
        {
            _gw = _gh = 0;
            _cellStart = [0];
            _cellEdges = [];
            return;
        }

        long span = Math.Max(Math.Max(box.Max.X - box.Min.X, box.Max.Y - box.Min.Y), 1);
        int side = (int)Math.Clamp(Math.Sqrt(e) / 2, 1, 1024);
        _cell = Math.Max(1, (span / side) + 1);
        _gx0 = box.Min.X;
        _gy0 = box.Min.Y;
        _gw = (int)((box.Max.X - box.Min.X) / _cell) + 1;
        _gh = (int)((box.Max.Y - box.Min.Y) / _cell) + 1;
        var counts = new int[(_gw * _gh) + 1];
        for (int pass = 0; pass < 2; pass++)
        {
            for (int i = 0; i < e; i++)
            {
                (int x0, int y0) = CellOf(Math.Min(_c[i].X, _d[i].X), Math.Min(_c[i].Y, _d[i].Y));
                (int x1, int y1) = CellOf(Math.Max(_c[i].X, _d[i].X), Math.Max(_c[i].Y, _d[i].Y));
                for (int cy = y0; cy <= y1; cy++)
                {
                    for (int cx = x0; cx <= x1; cx++)
                    {
                        int k = (cy * _gw) + cx;
                        if (pass == 0)
                        {
                            counts[k + 1]++;
                        }
                        else
                        {
                            _cellEdges[_cellStart[k] + counts[k]++] = i;
                        }
                    }
                }
            }

            if (pass == 0)
            {
                for (int k = 1; k < counts.Length; k++)
                {
                    counts[k] += counts[k - 1];
                }

                _cellStart = (int[])counts.Clone();
                _cellEdges = new int[counts[^1]];
                Array.Clear(counts);
            }
        }
    }

    private (int X, int Y) CellOf(long x, long y) =>
        ((int)Math.Clamp((x - _gx0) / _cell, 0, _gw - 1), (int)Math.Clamp((y - _gy0) / _cell, 0, _gh - 1));

    // 线段经过的格子：按列推进，每列取线段在该列 x 范围内的 y 范围（整数除法向外取整，保守），再登记该列这些格子中的边。
    private void Candidates(Point2 a, Point2 b)
    {
        _cand.Clear();
        if (_gw == 0)
        {
            return;
        }

        _stamp++;
        long minX = Math.Min(a.X, b.X), maxX = Math.Max(a.X, b.X);
        (int cx0, _) = CellOf(minX, 0);
        (int cx1, _) = CellOf(maxX, 0);
        long dx = b.X - a.X, dy = b.Y - a.Y;
        for (int cx = cx0; cx <= cx1; cx++)
        {
            long xl = Math.Max(minX, _gx0 + (cx * _cell));
            long xr = Math.Min(maxX, _gx0 + ((cx + 1) * _cell));
            long ylo, yhi;
            if (dx == 0)
            {
                ylo = Math.Min(a.Y, b.Y);
                yhi = Math.Max(a.Y, b.Y);
            }
            else
            {
                // y(x) = a.Y + (x − a.X)·dy/dx，在 [xl, xr] 两端取值；向外放宽 1 nm。
                long y1 = a.Y + (long)((Int128)(xl - a.X) * dy / dx);
                long y2 = a.Y + (long)((Int128)(xr - a.X) * dy / dx);
                ylo = Math.Min(y1, y2) - 1;
                yhi = Math.Max(y1, y2) + 1;
            }

            (_, int cy0) = CellOf(0, ylo);
            (_, int cy1) = CellOf(0, yhi);
            for (int cy = cy0; cy <= cy1; cy++)
            {
                int k = (cy * _gw) + cx;
                for (int j = _cellStart[k]; j < _cellStart[k + 1]; j++)
                {
                    int edge = _cellEdges[j];
                    if (_mark[edge] != _stamp)
                    {
                        _mark[edge] = _stamp;
                        Consider(edge, a, b);
                    }
                }
            }
        }

        // 候选按边号排序，使后续处理与索引结构无关。
        StableSort.Sort(_cand);
    }

    private void Consider(int k, Point2 a, Point2 b)
    {
        Point2 c = _c[k], d = _d[k];
        if (Math.Max(c.X, d.X) < Math.Min(a.X, b.X) || Math.Min(c.X, d.X) > Math.Max(a.X, b.X)
            || Math.Max(c.Y, d.Y) < Math.Min(a.Y, b.Y) || Math.Min(c.Y, d.Y) > Math.Max(a.Y, b.Y))
        {
            return;
        }

        _cand.Add(k);
    }

    // 第一段起点的内外（不在边界上时）：卷绕数只来自包围盒含该点的环（盒外的闭合环卷绕数为 0）。
    private bool InsideRegion(Point2 p)
    {
        int w = 0;
        for (int r = 0; r < _ringArrays.Length; r++)
        {
            BoundingBox2 bb = _ringBox[r];
            if (p.X < bb.Min.X || p.X > bb.Max.X || p.Y < bb.Min.Y || p.Y > bb.Max.Y)
            {
                continue;
            }

            Containment c = Predicates.PointInRing(p, _ringArrays[r], FillRule.EvenOdd);
            if (c == Containment.Inside)
            {
                w += Predicates.Orientation(_ringArrays[r]);
            }
        }

        return w != 0;
    }

    private readonly List<Piece> _pieces = new();

    private void ClipLine(ReadOnlySpan<Point2> line, ClipKeep keep, List<Point2[]> output, List<Point2> run)
    {
        // 1. 整条折线切成子段，每个子段带状态；记录子段终点是否为原始折线顶点。
        _pieces.Clear();
        State state = State.Outside;
        for (int si = 0; si + 1 < line.Length; si++)
        {
            Point2 a = line[si], b = line[si + 1];
            long sx = b.X - a.X, sy = b.Y - a.Y;
            Candidates(a, b);
            CollectEvents(a, b);

            // 段起点的状态：在边界上 → 扇区判定；否则第一段用 PointInRings，其后沿用上一段末尾的状态。
            if (OnBoundary(a))
            {
                state = Sector(a, sx, sy);
            }
            else if (si == 0)
            {
                state = InsideRegion(a) ? State.Inside : State.Outside;
            }

            Point2 pieceStart = a;
            foreach (Ev ev in _events)
            {
                _pieces.Add(new Piece(pieceStart, ev.Snapped, state, false));
                state = ev.Crossing ? ev.After : Sector(ev.Snapped, sx, sy);
                pieceStart = ev.Snapped;
            }

            _pieces.Add(new Piece(pieceStart, b, state, true));
        }

        // 2. 拼接保留的子段：连续保留的子段之间，只有原始顶点成为输出顶点。
        run.Clear();
        bool open = false;
        Point2? pending = null;
        foreach (Piece pc in _pieces)
        {
            bool kept = keep == ClipKeep.Inside ? pc.State != State.Outside : pc.State == State.Outside;
            if (!kept)
            {
                if (open)
                {
                    if (pending is { } q)
                    {
                        run.Add(q);
                    }

                    Flush(run, output);
                    open = false;
                    pending = null;
                }

                continue;
            }

            if (!open)
            {
                run.Clear();
                run.Add(pc.Start);
                open = true;
            }

            pending = null; // 上一个子段的切分点被连续保留的子段跨过，不成为顶点
            if (pc.EndIsVertex)
            {
                run.Add(pc.End);
            }
            else
            {
                pending = pc.End;
            }
        }

        if (open)
        {
            if (pending is { } q)
            {
                run.Add(q);
            }

            Flush(run, output);
        }
    }

    private readonly record struct Piece(Point2 Start, Point2 End, State State, bool EndIsVertex);

    private static void Flush(List<Point2> run, List<Point2[]> output)
    {
        var r = new List<Point2>(run.Count);
        foreach (Point2 p in run)
        {
            if (r.Count == 0 || r[^1] != p)
            {
                r.Add(p);
            }
        }

        if (r.Count >= 2)
        {
            output.Add([.. r]);
        }

        run.Clear();
    }

    private bool OnBoundary(Point2 q)
    {
        foreach (int k in _cand)
        {
            if (OnClosed(_c[k], _d[k], q))
            {
                return true;
            }
        }

        return false;
    }

    private static bool OnClosed(Point2 a, Point2 b, Point2 p) =>
        Predicates.Orient(a, b, p) == 0
        && p.X >= Math.Min(a.X, b.X) && p.X <= Math.Max(a.X, b.X)
        && p.Y >= Math.Min(a.Y, b.Y) && p.Y <= Math.Max(a.Y, b.Y);

    // 段 ab 内部（不含两端）的事件：真交叉点（有理参数）与边界格点，按沿段参数排序、去重。
    private void CollectEvents(Point2 a, Point2 b)
    {
        _events.Clear();
        long dx = b.X - a.X, dy = b.Y - a.Y;
        bool xMajor = Math.Abs(dx) >= Math.Abs(dy);
        long span = xMajor ? dx : dy;
        foreach (int k in _cand)
        {
            Point2 c = _c[k], d = _d[k];
            switch (Predicates.ClassifySegments(a, b, c, d))
            {
                case SegmentRelation.ProperCross:
                {
                    long ex = d.X - c.X, ey = d.Y - c.Y;
                    Int128 den = Math.BigMul(dx, ey) - Math.BigMul(dy, ex);
                    Int128 num = Math.BigMul(c.X - a.X, ey) - Math.BigMul(c.Y - a.Y, ex);
                    if (den < 0)
                    {
                        den = -den;
                        num = -num;
                    }

                    // 越过有向边 cd：行进方向在其左侧（cross(e, s) &gt; 0）即进入内部。
                    State after = Math.BigMul(ex, dy) - Math.BigMul(ey, dx) > 0 ? State.Inside : State.Outside;
                    _events.Add(new Ev(num, den, Construct.Intersection(a, b, c, d), true, after));
                    break;
                }

                case SegmentRelation.Touch:
                case SegmentRelation.CollinearOverlap:
                    AddLattice(a, b, c, span, xMajor);
                    AddLattice(a, b, d, span, xMajor);
                    if (OnClosed(c, d, a))
                    {
                        AddLattice(a, b, a, span, xMajor);
                    }

                    if (OnClosed(c, d, b))
                    {
                        AddLattice(a, b, b, span, xMajor);
                    }

                    break;
            }
        }

        StableSort.Sort(_events, EvComparer.Instance);
        int w = 0;
        for (int i = 0; i < _events.Count; i++)
        {
            if (w > 0 && WideProduct.CompareProducts(_events[i].Num, _events[w - 1].Den, _events[w - 1].Num, _events[i].Den) == 0)
            {
                continue;
            }

            _events[w++] = _events[i];
        }

        _events.RemoveRange(w, _events.Count - w);
    }

    private void AddLattice(Point2 a, Point2 b, Point2 p, long span, bool xMajor)
    {
        if (p == a || p == b || !OnClosed(a, b, p))
        {
            return;
        }

        long off = xMajor ? p.X - a.X : p.Y - a.Y;
        Int128 num = span > 0 ? off : -off;
        Int128 den = Math.Abs(span);
        _events.Add(new Ev(num, den, p, false, State.Outside));
    }

    // 扇区判定：q 为边界上的格点，(sx, sy) 为离开 q 的行进方向。
    private State Sector(Point2 q, long sx, long sy)
    {
        _rays.Clear();
        foreach (int k in _cand)
        {
            Point2 c = _c[k], d = _d[k];
            if (!OnClosed(c, d, q))
            {
                continue;
            }

            if (c != q)
            {
                _rays.Add((c.X - q.X, c.Y - q.Y, false)); // 入射线：边从 c 到达 q
            }

            if (d != q)
            {
                _rays.Add((d.X - q.X, d.Y - q.Y, true)); // 出射线：边从 q 离开到 d
            }
        }

        // 取角度 ≤ 行进方向的最大射线（顺时针紧邻）；同向即在边界上；没有则回绕到角度最大的射线。
        int pick = -1;
        int maxAll = -1;
        for (int i = 0; i < _rays.Count; i++)
        {
            (long rx, long ry, bool _) = _rays[i];
            int c = AngularOrder.Compare(rx, ry, sx, sy);
            if (c == 0)
            {
                return State.Boundary;
            }

            if (c < 0 && (pick < 0 || AngularOrder.Compare(rx, ry, _rays[pick].Dx, _rays[pick].Dy) > 0))
            {
                pick = i;
            }

            if (maxAll < 0 || AngularOrder.Compare(rx, ry, _rays[maxAll].Dx, _rays[maxAll].Dy) > 0)
            {
                maxAll = i;
            }
        }

        if (pick < 0)
        {
            pick = maxAll;
        }

        return pick >= 0 && _rays[pick].Out ? State.Inside : State.Outside;
    }

    private enum State
    {
        Outside = 0,
        Inside = 1,
        Boundary = 2,
    }

    private readonly record struct Ev(Int128 Num, Int128 Den, Point2 Snapped, bool Crossing, State After);

    private sealed class EvComparer : IComparer<Ev>
    {
        public static EvComparer Instance { get; } = new();

        public int Compare(Ev x, Ev y) => WideProduct.CompareProducts(x.Num, y.Den, y.Num, x.Den);
    }
}
