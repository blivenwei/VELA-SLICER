using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Collections;

namespace SlicerNet.Core.Geo.Region;

/// <summary>内部不变式失败（由管线转为 E-GEO-INTERNAL，带阶段与缺陷）。</summary>
internal sealed class InvariantViolationException : Exception
{
    public InvariantViolationException()
    {
        Stage = "?";
    }

    public InvariantViolationException(string message)
        : base(message)
    {
        Stage = "?";
    }

    public InvariantViolationException(string message, Exception inner)
        : base(message, inner)
    {
        Stage = "?";
    }

    public InvariantViolationException(string stage, Defect defect)
        : base(stage + " " + defect.Code)
    {
        Stage = stage;
        Defect = defect;
    }

    /// <summary>带种类说明（消息中代替缺陷代码，例如共用扫描器的内部检查点）。</summary>
    public InvariantViolationException(string stage, Defect defect, string kind)
        : base(stage + " " + kind)
    {
        Stage = stage;
        Defect = defect;
        Kind = kind;
    }

    public string Stage { get; }

    public Defect Defect { get; }

    /// <summary>消息中的种类；为 null 时用 <see cref="Defect"/> 的代码。</summary>
    public string? Kind { get; }
}

/// <summary>
/// P4c NonZero 精确重建。输入为 P4b 的有向片段（只在端点相接）。
/// 1. 合并重合片段：无向键 (min, max) 加带符号重数；净重数为 0 的删除。
/// 2. 扫描线求每个片段下侧、上侧的卷绕数（上 = 下 + 重数）；保留"一侧非零、另一侧为零"的片段，定向为填充侧在左。
/// 3. 每个顶点上，入边与"从其反向方向顺时针转到的第一条出边"配对（界定同一填充扇区，区域在该点分开）。
/// 4. 两次以上经过同一坐标的环在该坐标处拆成子环（按坐标字典序，重复到没有重复坐标）。
/// 不调用库、不迭代。输出环的方向：外轮廓 CCW、孔 CW。
/// </summary>
internal sealed class ArrangementRebuilder
{
    private Seg[] _segs = new Seg[64];
    private Seg[] _segScratch = new Seg[64];
    private int _segCount;
    private Ev[] _events = new Ev[128];
    private Ev[] _evScratch = new Ev[128];
    private int[] _status = new int[64];
    private int _count;
    private readonly List<int> _starts = new();
    private readonly List<Point2> _from = new();
    private readonly List<Point2> _to = new();

    public void Run(List<Point2> from, List<Point2> to, RingBuffer output, CancellationToken ct)
    {
        Merge(from, to);
        ct.ThrowIfCancellationRequested();
        Windings(ct);
        ct.ThrowIfCancellationRequested();
        Boundary();
        Pair(output);
    }

    // 1. 合并重合片段。
    private void Merge(List<Point2> from, List<Point2> to)
    {
        int n = from.Count;
        if (_segs.Length < n)
        {
            _segs = new Seg[n];
            _segScratch = new Seg[n];
        }

        int k = 0;
        for (int i = 0; i < n; i++)
        {
            Point2 a = from[i], b = to[i];
            if (a == b)
            {
                continue;
            }

            _segs[k++] = a < b ? new Seg(a, b, 1) : new Seg(b, a, -1);
        }

        StableSort.Sort(_segs.AsSpan(0, k), default(SegKeyComparer), _segScratch.AsSpan(0, k));
        int w = 0;
        int i2 = 0;
        while (i2 < k)
        {
            int j = i2;
            int m = 0;
            while (j < k && _segs[j].L == _segs[i2].L && _segs[j].R == _segs[i2].R)
            {
                m += _segs[j].M;
                j++;
            }

            if (m != 0)
            {
                _segs[w++] = new Seg(_segs[i2].L, _segs[i2].R, m);
            }

            i2 = j;
        }

        _segCount = w;
    }

    // 2. 扫描线卷绕数。片段只在端点相接，状态结构的次序处处有效。
    private void Windings(CancellationToken ct)
    {
        int n = _segCount;
        if (_events.Length < 2 * n)
        {
            _events = new Ev[2 * n];
            _evScratch = new Ev[2 * n];
        }

        if (_status.Length < n)
        {
            _status = new int[n];
        }

        for (int i = 0; i < n; i++)
        {
            _events[2 * i] = new Ev(_segs[i].L, i, true);
            _events[(2 * i) + 1] = new Ev(_segs[i].R, i, false);
        }

        StableSort.Sort(_events.AsSpan(0, 2 * n), default(EvComparer), _evScratch.AsSpan(0, 2 * n));
        _count = 0;
        int e = 0;
        int iter = 0;
        while (e < 2 * n)
        {
            if ((++iter & 4095) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            Point2 p = _events[e].P;
            _starts.Clear();
            int ends = 0;
            int j = e;
            while (j < 2 * n && _events[j].P == p)
            {
                if (_events[j].Left)
                {
                    _starts.Add(_events[j].Seg);
                }
                else
                {
                    ends++;
                }

                j++;
            }

            // 移除结束于 p 的片段（连续区段，o == 0）；o == 0 而不结束于 p 即 T 形，违反 P4b 的保证。
            int lo = FirstNotBelow(p);
            int hi = lo;
            while (hi < _count && Predicates.Orient(_segs[_status[hi]].L, _segs[_status[hi]].R, p) == 0)
            {
                if (_segs[_status[hi]].R != p)
                {
                    throw new InvariantViolationException("P4c", new Defect(DefectKind.TJunction, RationalPoint.Of(p), -1, -1, -1, -1));
                }

                hi++;
            }

            if (hi - lo != ends)
            {
                throw new InvariantViolationException("P4c", new Defect(DefectKind.Overlap, RationalPoint.Of(p), -1, -1, -1, -1));
            }

            Array.Copy(_status, hi, _status, lo, _count - hi);
            _count -= hi - lo;

            if (_starts.Count > 0)
            {
                // 从 p 出发的片段按角度自下而上插入；下侧卷绕数取紧邻下方片段的上侧。
                for (int a = 1; a < _starts.Count; a++)
                {
                    int key = _starts[a];
                    int b = a - 1;
                    while (b >= 0 && Predicates.Orient(p, _segs[key].R, _segs[_starts[b]].R) > 0)
                    {
                        _starts[b + 1] = _starts[b];
                        b--;
                    }

                    _starts[b + 1] = key;
                }

                int pos = lo;
                int below = pos > 0 ? _segs[_status[pos - 1]].WAbove : 0;
                Array.Copy(_status, pos, _status, pos + _starts.Count, _count - pos);
                for (int a = 0; a < _starts.Count; a++)
                {
                    int s = _starts[a];
                    Seg g = _segs[s];
                    _segs[s] = g with { WBelow = below, WAbove = below + g.M };
                    below += g.M;
                    _status[pos + a] = s;
                }

                _count += _starts.Count;
            }

            e = j;
        }
    }

    private int FirstNotBelow(Point2 p)
    {
        int lo = 0, hi = _count;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            Seg s = _segs[_status[mid]];
            if (Predicates.Orient(s.L, s.R, p) > 0)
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

    // 保留两侧填充状态不同的片段，定向为填充侧在左（键方向 L→R 时左侧为上侧）。
    private void Boundary()
    {
        _from.Clear();
        _to.Clear();
        for (int i = 0; i < _segCount; i++)
        {
            Seg s = _segs[i];
            bool above = s.WAbove != 0;
            bool below = s.WBelow != 0;
            if (above == below)
            {
                continue;
            }

            if (above)
            {
                _from.Add(s.L);
                _to.Add(s.R);
            }
            else
            {
                _from.Add(s.R);
                _to.Add(s.L);
            }
        }
    }

    // 3–4. 配对、追踪环、拆分重复坐标。
    private void Pair(RingBuffer output)
    {
        int n = _from.Count;
        var edges = new DirEdge[n];
        for (int i = 0; i < n; i++)
        {
            edges[i] = new DirEdge(_from[i], _to[i]);
        }

        // 出边按（起点，角度）排序。
        StableSort.Sort(edges.AsSpan(), default(DirEdgeComparer), new DirEdge[n]);
        var next = new int[n];
        var used = new bool[n];
        for (int i = 0; i < n; i++)
        {
            Point2 v = edges[i].To;
            int lo = LowerBound(edges, v);
            int hi = lo;
            while (hi < n && edges[hi].From == v)
            {
                hi++;
            }

            if (hi == lo)
            {
                throw new InvariantViolationException("P4c", new Defect(DefectKind.Pinch, RationalPoint.Of(v), -1, -1, -1, -1));
            }

            // 反向方向 rev = from − to；取角度严格小于 rev 的最后一条出边（顺时针第一条），没有则回绕到最后一条。
            long rx = edges[i].From.X - v.X, ry = edges[i].From.Y - v.Y;
            int pick = -1;
            for (int k = lo; k < hi; k++)
            {
                long ox = edges[k].To.X - v.X, oy = edges[k].To.Y - v.Y;
                if (AngularOrder.Compare(ox, oy, rx, ry) < 0)
                {
                    pick = k;
                }
            }

            if (pick < 0)
            {
                pick = hi - 1;
            }

            if (used[pick])
            {
                throw new InvariantViolationException("P4c", new Defect(DefectKind.VertexCross, RationalPoint.Of(v), -1, -1, -1, -1));
            }

            used[pick] = true;
            next[i] = pick;
        }

        output.Clear();
        var visited = new bool[n];
        var cycle = new List<Point2>();
        for (int i = 0; i < n; i++)
        {
            if (visited[i])
            {
                continue;
            }

            cycle.Clear();
            int c = i;
            while (!visited[c])
            {
                visited[c] = true;
                cycle.Add(edges[c].From);
                c = next[c];
            }

            if (c != i)
            {
                throw new InvariantViolationException("P4c", new Defect(DefectKind.Pinch, RationalPoint.Of(edges[i].From), -1, -1, -1, -1));
            }

            EmitSplit(cycle, output);
        }
    }

    // 两次以上经过同一坐标的环：取字典序最小的重复坐标 c 的前两次出现 i &lt; j，拆出 cycle[i..j)，重复直到没有重复坐标。
    private static void EmitSplit(List<Point2> cycle, RingBuffer output)
    {
        var work = new List<List<Point2>> { new(cycle) };
        while (work.Count > 0)
        {
            List<Point2> ring = work[^1];
            work.RemoveAt(work.Count - 1);
            int bi = -1, bj = -1;
            var idx = new int[ring.Count];
            for (int k = 0; k < idx.Length; k++)
            {
                idx[k] = k;
            }

            StableSort.Sort(idx, Comparer<int>.Create((x, y) => ring[x].CompareTo(ring[y])));
            for (int k = 1; k < idx.Length; k++)
            {
                if (ring[idx[k]] == ring[idx[k - 1]])
                {
                    bi = idx[k - 1];
                    bj = idx[k];
                    break;
                }
            }

            if (bi < 0)
            {
                output.AddRing(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(ring), 3);
                continue;
            }

            var inner = ring.GetRange(bi, bj - bi);
            var outer = new List<Point2>(ring.Count - inner.Count);
            outer.AddRange(ring.GetRange(0, bi));
            outer.AddRange(ring.GetRange(bj, ring.Count - bj));
            work.Add(outer);
            work.Add(inner);
        }
    }

    private static int LowerBound(DirEdge[] edges, Point2 v)
    {
        int lo = 0, hi = edges.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (edges[mid].From < v)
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

    private readonly record struct Seg(Point2 L, Point2 R, int M, int WBelow = 0, int WAbove = 0);

    private readonly record struct Ev(Point2 P, int Seg, bool Left);

    private readonly record struct DirEdge(Point2 From, Point2 To);

    private readonly struct SegKeyComparer : IComparer<Seg>
    {
        public int Compare(Seg x, Seg y)
        {
            int c = x.L.CompareTo(y.L);
            return c != 0 ? c : x.R.CompareTo(y.R);
        }
    }

    private readonly struct EvComparer : IComparer<Ev>
    {
        public int Compare(Ev x, Ev y) => x.P.CompareTo(y.P);
    }

    private readonly struct DirEdgeComparer : IComparer<DirEdge>
    {
        public int Compare(DirEdge x, DirEdge y)
        {
            int c = x.From.CompareTo(y.From);
            if (c != 0)
            {
                return c;
            }

            return AngularOrder.Compare(x.To.X - x.From.X, x.To.Y - x.From.Y, y.To.X - y.From.X, y.To.Y - y.From.Y);
        }
    }
}
