using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;

namespace SlicerNet.Core.Geo.SegmentVoronoi;

/// <summary>扫描线产出的顶点：<see cref="Point"/> ≥ 0 时精确位于该输入点，否则为旋转坐标系下的双双精度坐标。</summary>
internal readonly record struct VoronoiSweepVertex(double XHi, double XLo, double YHi, double YLo, int Point);

/// <summary>
/// 线段 Voronoi 扫描线（自写的 Fortune 型算法，站点为点与线段的两侧）。
/// 坐标系为调用方旋转后的整数坐标：各点 x 互异、无竖直线段。海滩线以"断点"（相邻两弧的站点对）为节点，
/// 弧的消失为圆事件。站点 id：点 i 为 i；线段 k 的两侧为 np + 2k + side，side 0 为有向线 A→B 的左侧（上侧），side 1 为右侧（下侧）。
/// </summary>
internal sealed class VoronoiSweep
{
    private const double U = 1.1102230246251565e-16;

    private readonly long[] px;
    private readonly long[] py;
    private readonly int np;
    private readonly int[] segA;
    private readonly int[] segB;
    private readonly int[] startOff;
    private readonly int[] startList;
    private readonly int[] endOff;
    private readonly int[] endList;
    private readonly VoronoiOrderedTree<Node> beach;

    private Ev[] events = new Ev[64];
    private int eventCount;
    private int[] heap = new int[64];
    private int heapCount;
    private int singleArc = -1;
    private double now = double.NegativeInfinity;

    public VoronoiSweep(long[] px, long[] py, int[] segA, int[] segB, int[] startOff, int[] startList, int[] endOff, int[] endList)
    {
        this.px = px;
        this.py = py;
        np = px.Length;
        this.segA = segA;
        this.segB = segB;
        this.startOff = startOff;
        this.startList = startList;
        this.endOff = endOff;
        this.endList = endList;
        beach = new VoronoiOrderedTree<Node>((2 * np) + (4 * segA.Length) + 8);

        // 单元号按处理次序：每个点之后是从它出发的线段。
        PointCell = new int[np];
        SegCell = new int[segA.Length];
        int c = 0;
        for (int p = 0; p < np; p++)
        {
            PointCell[p] = c++;
            for (int i = startOff[p]; i < startOff[p + 1]; i++)
            {
                SegCell[startList[i]] = c++;
            }
        }

        CellCount = c;
    }

    private enum Cmp : byte
    {
        Above,
        Below,
        Tie,
        Run,
    }

    public int[] PointCell { get; }

    public int[] SegCell { get; }

    public int CellCount { get; }

    /// <summary>半边的左侧单元（半边 e 与 e ^ 1 孪生）。</summary>
    public List<int> HalfCell { get; } = [];

    /// <summary>半边起点（−1 为无穷远）。</summary>
    public List<int> HalfV0 { get; } = [];

    /// <summary>同一单元边界上的下一条半边（−1 为尚未确定：终点在无穷远）。</summary>
    public List<int> HalfNext { get; } = [];

    public List<VoronoiSweepVertex> Vertices { get; } = [];

    public void Run(CancellationToken ct)
    {
        int steps = 0;
        for (int p = 0; p < np; p++)
        {
            double sx = px[p];
            double sy = py[p];
            ProcessEvents(sx, sy, ct, ref steps);
            now = Math.Max(now, sx);
            InsertPoint(p);
            for (int i = startOff[p]; i < startOff[p + 1]; i++)
            {
                ProcessEvents(sx, sy, ct, ref steps);
                now = Math.Max(now, sx);
                InsertSegment(startList[i], p);
            }
        }

        ProcessEvents(double.PositiveInfinity, double.PositiveInfinity, ct, ref steps);
    }

    // ---- 站点与几何 ----

    private bool IsPt(int s) => s < np;

    private int SegOf(int s) => (s - np) >> 1;

    private int SideSite(int k, int side) => np + (2 * k) + side;

    private int Cell(int s) => IsPt(s) ? PointCell[s] : SegCell[SegOf(s)];

    private bool Contains(int s, int p)
    {
        if (IsPt(s))
        {
            return s == p;
        }

        int k = SegOf(s);
        return segA[k] == p || segB[k] == p;
    }

    private bool IsPseudo(int x, int y) => !IsPt(x) && !IsPt(y) && SegOf(x) == SegOf(y);

    /// <summary>侧站点的有向线：站点区域在其左侧。</summary>
    private void LineOf(int s, out long ox, out long oy, out long ux, out long uy)
    {
        int k = SegOf(s);
        int a = segA[k];
        int b = segB[k];
        if (((s - np) & 1) == 0)
        {
            ox = px[a];
            oy = py[a];
            ux = px[b] - px[a];
            uy = py[b] - py[a];
        }
        else
        {
            ox = px[b];
            oy = py[b];
            ux = px[a] - px[b];
            uy = py[a] - py[b];
        }
    }

    private int SharedEndpoint(int k1, int k2)
    {
        if (segA[k1] == segA[k2] || segA[k1] == segB[k2])
        {
            return segA[k1];
        }

        if (segB[k1] == segA[k2] || segB[k1] == segB[k2])
        {
            return segB[k1];
        }

        return -1;
    }

    // ---- 边与顶点 ----

    private int NewEdgePair(int cellA, int cellB)
    {
        int e = HalfCell.Count;
        HalfCell.Add(cellA);
        HalfCell.Add(cellB);
        HalfV0.Add(-1);
        HalfV0.Add(-1);
        HalfNext.Add(-1);
        HalfNext.Add(-1);
        return e;
    }

    private int NewVertexPoint(int p)
    {
        Vertices.Add(new VoronoiSweepVertex(px[p], 0, py[p], 0, p));
        return Vertices.Count - 1;
    }

    private void SetNext(int e, int n)
    {
        if (e < 0 || n < 0)
        {
            throw new InvalidOperationException("voronoi sweep: missing half-edge in link");
        }

        HalfNext[e] = n;
    }

    // ---- 事件队列 ----

    private void ProcessEvents(double sx, double sy, CancellationToken ct, ref int steps)
    {
        while (heapCount > 0)
        {
            int id = heap[0];
            ref Ev ev = ref events[id];
            if (!ev.Active)
            {
                HeapPop();
                continue;
            }

            if (ev.Kx < sx || (ev.Kx == sx && ev.Ky <= sy))
            {
                HeapPop();
                if ((++steps & 1023) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                }

                now = Math.Max(now, ev.Kx);
                ProcessCircle(id);
            }
            else
            {
                break;
            }
        }
    }

    private bool EvLess(int a, int b)
    {
        ref Ev ea = ref events[a];
        ref Ev eb = ref events[b];
        if (ea.Kx != eb.Kx)
        {
            return ea.Kx < eb.Kx;
        }

        if (ea.Ky != eb.Ky)
        {
            return ea.Ky < eb.Ky;
        }

        return a < b;
    }

    private void HeapPush(int id)
    {
        if (heapCount == heap.Length)
        {
            Array.Resize(ref heap, heap.Length * 2);
        }

        int i = heapCount++;
        heap[i] = id;
        while (i > 0)
        {
            int p = (i - 1) >> 1;
            if (!EvLess(heap[i], heap[p]))
            {
                break;
            }

            (heap[i], heap[p]) = (heap[p], heap[i]);
            i = p;
        }
    }

    private void HeapPop()
    {
        heapCount--;
        if (heapCount == 0)
        {
            return;
        }

        heap[0] = heap[heapCount];
        int i = 0;
        while (true)
        {
            int l = (2 * i) + 1;
            if (l >= heapCount)
            {
                break;
            }

            int m = l;
            if (l + 1 < heapCount && EvLess(heap[l + 1], heap[l]))
            {
                m = l + 1;
            }

            if (!EvLess(heap[m], heap[i]))
            {
                break;
            }

            (heap[i], heap[m]) = (heap[m], heap[i]);
            i = m;
        }
    }

    private void Deactivate(int node)
    {
        if (node < 0)
        {
            return;
        }

        ref Node nd = ref beach.Value(node);
        if (nd.Event >= 0)
        {
            events[nd.Event].Active = false;
            nd.Event = -1;
        }
    }

    /// <summary>检查以 <paramref name="right"/> 为右断点的弧（三元组 前.X、前.Y、本.Y）是否有圆事件。</summary>
    private void CheckCircle(int right)
    {
        if (right < 0)
        {
            return;
        }

        int left = beach.Prev(right);
        if (left < 0)
        {
            return;
        }

        int l = beach.Value(left).X;
        int m = beach.Value(left).Y;
        int r = beach.Value(right).Y;
        if (!TryCircle(l, m, r, out Ev ev))
        {
            return;
        }

        if (eventCount == events.Length)
        {
            Array.Resize(ref events, events.Length * 2);
        }

        ev.Node = right;
        ev.Active = true;
        int id = eventCount++;
        events[id] = ev;
        beach.Value(right).Event = id;
        HeapPush(id);
    }

    // ---- 站点插入 ----

    private int TopArc() => beach.Count > 0 ? beach.Value(beach.Last).Y : singleArc;

    private void InsertPoint(int p)
    {
        if (beach.Count == 0 && singleArc < 0)
        {
            singleArc = p;
            return;
        }

        int found = -1;
        int h = beach.Root;
        while (h >= 0)
        {
            if (ClassifyPoint(h, p) != Cmp.Above)
            {
                found = h;
                h = beach.Left(h);
            }
            else
            {
                h = beach.Right(h);
            }
        }

        bool hasIncoming = endOff[p + 1] > endOff[p];
        Cmp c = found >= 0 ? ClassifyPoint(found, p) : Cmp.Above;
        if (c == Cmp.Run)
        {
            InsertAtRun(found, p);
            return;
        }

        if (hasIncoming)
        {
            throw new InvalidOperationException("voronoi sweep: segment end point not on the beach line");
        }

        if (c == Cmp.Tie)
        {
            InsertAtBreakpoint(found, p);
            return;
        }

        int x = found >= 0 ? beach.Value(found).X : TopArc();
        Deactivate(found);
        int e = NewEdgePair(PointCell[p], Cell(x));
        int n1 = beach.InsertBefore(found, new Node(x, p, e));
        beach.InsertBefore(found, new Node(p, x, e ^ 1));
        CheckCircle(n1);
        CheckCircle(found);
    }

    private void InsertAtBreakpoint(int b, int p)
    {
        Node nb = beach.Value(b);
        if (nb.Edge < 0)
        {
            throw new InvalidOperationException("voronoi sweep: point on a segment");
        }

        int v = NewVertexAtBreakpoint(nb.X, p);
        HalfV0[nb.Edge ^ 1] = v;
        int b2 = beach.Next(b);
        Deactivate(b);
        Deactivate(b2);
        int e1 = NewEdgePair(PointCell[p], Cell(nb.X));
        int e2 = NewEdgePair(Cell(nb.Y), PointCell[p]);
        HalfV0[e1] = v;
        HalfV0[e2] = v;
        SetNext(nb.Edge, e2);
        SetNext(e1 ^ 1, nb.Edge ^ 1);
        SetNext(e2 ^ 1, e1);
        beach.Remove(b);
        int n1 = beach.InsertBefore(b2, new Node(nb.X, p, e1));
        beach.InsertBefore(b2, new Node(p, nb.Y, e2));
        CheckCircle(n1);
        CheckCircle(b2);
    }

    private void InsertAtRun(int first, int p)
    {
        var run = new List<int>();
        int h = first;
        while (h >= 0 && Contains(beach.Value(h).X, p) && Contains(beach.Value(h).Y, p))
        {
            run.Add(h);
            h = beach.Next(h);
        }

        int after = h;
        Node n0 = beach.Value(run[0]);
        Node nl = beach.Value(run[^1]);
        if (!IsPseudo(n0.X, n0.Y) || !IsPseudo(nl.X, nl.Y))
        {
            throw new InvalidOperationException("voronoi sweep: malformed segment end run");
        }

        int low = n0.X;
        int high = nl.Y;
        foreach (int r in run)
        {
            Deactivate(r);
        }

        Deactivate(after);
        int ea;
        int eb;
        if (run.Count == 1)
        {
            ea = NewEdgePair(PointCell[p], Cell(low));
            eb = ea ^ 1;
        }
        else
        {
            int v = NewVertexPoint(p);
            var wedges = new List<int>();
            foreach (int r in run)
            {
                int e = beach.Value(r).Edge;
                if (e >= 0)
                {
                    wedges.Add(e);
                    HalfV0[e ^ 1] = v;
                }
            }

            if (wedges.Count == 0)
            {
                throw new InvalidOperationException("voronoi sweep: run without wedge edges");
            }

            ea = NewEdgePair(PointCell[p], Cell(low));
            eb = NewEdgePair(Cell(high), PointCell[p]);
            HalfV0[ea] = v;
            HalfV0[eb] = v;
            SetNext(eb ^ 1, ea);
            SetNext(ea ^ 1, wedges[0] ^ 1);
            for (int i = 0; i + 1 < wedges.Count; i++)
            {
                SetNext(wedges[i], wedges[i + 1] ^ 1);
            }

            SetNext(wedges[^1], eb);
        }

        foreach (int r in run)
        {
            beach.Remove(r);
        }

        int n1 = beach.InsertBefore(after, new Node(low, p, ea));
        beach.InsertBefore(after, new Node(p, high, eb));
        CheckCircle(n1);
        CheckCircle(after);
    }

    private void InsertSegment(int k, int a)
    {
        int found = -1;
        int h = beach.Root;
        while (h >= 0)
        {
            if (ClassifySegment(h, k, a) != Cmp.Above)
            {
                found = h;
                h = beach.Left(h);
            }
            else
            {
                h = beach.Right(h);
            }
        }

        int x = found >= 0 ? beach.Value(found).X : TopArc();
        if (!Contains(x, a))
        {
            throw new InvalidOperationException("voronoi sweep: segment start not on an incident arc");
        }

        Deactivate(found);
        int lo = SideSite(k, 1);
        int hi = SideSite(k, 0);
        int e = NewEdgePair(SegCell[k], Cell(x));
        int n1 = beach.InsertBefore(found, new Node(x, lo, e));
        beach.InsertBefore(found, new Node(lo, hi, -1));
        beach.InsertBefore(found, new Node(hi, x, e ^ 1));
        CheckCircle(n1);
        CheckCircle(found);
    }

    private void ProcessCircle(int id)
    {
        Ev ev = events[id];
        int b = ev.Node;
        int a = beach.Prev(b);
        if (a < 0)
        {
            throw new InvalidOperationException("voronoi sweep: circle event without left breakpoint");
        }

        Node na = beach.Value(a);
        Node nb = beach.Value(b);
        if (na.Edge < 0 || nb.Edge < 0 || IsPseudo(na.X, nb.Y))
        {
            throw new InvalidOperationException("voronoi sweep: circle event on a pseudo breakpoint");
        }

        int v;
        if (ev.Point >= 0)
        {
            v = NewVertexPoint(ev.Point);
        }
        else
        {
            Vertices.Add(new VoronoiSweepVertex(ev.VxHi, ev.VxLo, ev.VyHi, ev.VyLo, -1));
            v = Vertices.Count - 1;
        }

        HalfV0[na.Edge ^ 1] = v;
        HalfV0[nb.Edge ^ 1] = v;
        int c = beach.Next(b);
        beach.Value(b).Event = -1;
        Deactivate(a);
        Deactivate(c);
        int e3 = NewEdgePair(Cell(nb.Y), Cell(na.X));
        HalfV0[e3] = v;
        SetNext(na.Edge, nb.Edge ^ 1);
        SetNext(nb.Edge, e3);
        SetNext(e3 ^ 1, na.Edge ^ 1);
        beach.Remove(a);
        beach.Remove(b);
        int n = beach.InsertBefore(c, new Node(na.X, nb.Y, e3));
        CheckCircle(n);
        CheckCircle(c);
    }

    private int NewVertexAtBreakpoint(int x, int p)
    {
        long qx = px[p];
        long qy = py[p];
        double r;
        if (IsPt(x))
        {
            long dx = qx - px[x];
            long dy = qy - py[x];
            double n = ((double)dx * dx) + ((double)dy * dy);
            r = n / (2.0 * dx);
        }
        else
        {
            LineOf(x, out long ox, out long oy, out long ux, out long uy);
            Int128 c = ((Int128)ux * (qy - oy)) - ((Int128)uy * (qx - ox));
            double len = Math.Sqrt(((double)ux * ux) + ((double)uy * uy));
            r = (double)c * (len + uy) / ((double)ux * ux);
        }

        VDoubleDouble vx = VDoubleDouble.FromLong(qx) - VDoubleDouble.FromDouble(r);
        Vertices.Add(new VoronoiSweepVertex(VDoubleDouble.Hi(vx), VDoubleDouble.Lo(vx), qy, 0, -1));
        return Vertices.Count - 1;
    }

    // ---- 海滩线比较（精确） ----

    private Cmp ClassifyPoint(int node, int p)
    {
        Node nd = beach.Value(node);
        bool cx = Contains(nd.X, p);
        bool cy = Contains(nd.Y, p);
        if (cx && cy)
        {
            return Cmp.Run;
        }

        // 只含 p 的一侧是线段侧时，该站点可能有远离 p 的弧段，不能按包含关系直接判，交给一般比较（该侧 r = 0）。
        return Generic(nd.X, nd.Y, px[p], py[p]);
    }

    private Cmp ClassifySegment(int node, int k, int a)
    {
        Node nd = beach.Value(node);
        bool cx = Contains(nd.X, a);
        bool cy = Contains(nd.Y, a);
        if (cx && cy)
        {
            long dx = px[segB[k]] - px[a];
            long dy = py[segB[k]] - py[a];
            return DirAbove(dx, dy, BreakDir(nd.X, nd.Y, a)) ? Cmp.Above : Cmp.Below;
        }

        // 点 a 本身的弧此刻都退化在 a 处，可直接判；线段侧可能有远处弧段，交给一般比较。
        if (nd.X == a)
        {
            return Cmp.Below;
        }

        if (nd.Y == a)
        {
            return Cmp.Above;
        }

        Cmp r = Generic(nd.X, nd.Y, px[a], py[a]);
        return r == Cmp.Tie ? Cmp.Above : r;
    }

    /// <summary>
    /// 扫描线位于 qx 时，点 q 相对断点 (X 在下, Y 在上) 的位置。g(y) = f_X − f_Y（f 为两弧在高度 y 处的横坐标），
    /// 断点是 g 由正变负的根；按 g 的形状（线性 / 凹 / 凸）与 g(q)、g′(q) 的精确符号判定。
    /// </summary>
    private Cmp Generic(int x, int y, long qx, long qy)
    {
        if (IsPseudo(x, y))
        {
            // 同一线段两侧之间的断点就是线段与扫描线的交点：q 在有向线 A→B 左侧即在其上方。
            int k = SegOf(x);
            long ax = px[segA[k]];
            long ay = py[segA[k]];
            Int128 o = ((Int128)(px[segB[k]] - ax) * (qy - ay)) - ((Int128)(py[segB[k]] - ay) * (qx - ax));
            return o > 0 ? Cmp.Above : o < 0 ? Cmp.Below : Cmp.Tie;
        }

        bool xp = IsPt(x);
        bool yp = IsPt(y);
        int g;
        int gp = 0;
        int shape;
        if (xp && yp)
        {
            long dxX = qx - px[x];
            long dyX = qy - py[x];
            long dxY = qx - px[y];
            long dyY = qy - py[y];
            Int128 nX = ((Int128)dxX * dxX) + ((Int128)dyX * dyX);
            Int128 nY = ((Int128)dxY * dxY) + ((Int128)dyY * dyY);
            g = Int128.Sign((nY * dxX) - (nX * dxY));
            gp = Int128.Sign(((Int128)dyY * dxX) - ((Int128)dyX * dxY));
            shape = px[x] > px[y] ? 1 : 2;
        }
        else if (xp)
        {
            PointSideSigns(x, y, qx, qy, out g, out gp);
            shape = 1;
        }
        else if (yp)
        {
            PointSideSigns(y, x, qx, qy, out g, out gp);
            g = -g;
            gp = -gp;
            shape = 2;
        }
        else
        {
            int c = CollinearSameSideJoint(x, y);
            if (c >= 0)
            {
                // 共线同侧的两段：波前重合，断点在共享端点 c 的法线上，即点 c 的抛物线与波前相切处；
                // 按 d/dy (f_c − f_σ) 在 q 处的符号判上下（切点以下为正）。
                PointSideSigns(c, x, qx, qy, out _, out int d);
                return d > 0 ? Cmp.Below : d < 0 ? Cmp.Above : Cmp.Tie;
            }

            g = SideSideSign(x, y, qx, qy);
            shape = 0;
        }

        switch (shape)
        {
            case 0:
                return g > 0 ? Cmp.Below : g < 0 ? Cmp.Above : Cmp.Tie;
            case 1:
                if (g > 0)
                {
                    return Cmp.Below;
                }

                if (g < 0)
                {
                    return gp > 0 ? Cmp.Below : Cmp.Above;
                }

                return gp > 0 ? Cmp.Below : Cmp.Tie;
            default:
                if (g > 0)
                {
                    return gp < 0 ? Cmp.Below : Cmp.Above;
                }

                if (g < 0)
                {
                    return Cmp.Above;
                }

                return gp > 0 ? Cmp.Above : Cmp.Tie;
        }
    }

    /// <summary>两侧站点在同一直线上、朝向相同时返回其共享端点（无共享端点时抛出：此二者不可能相邻），否则 −1。</summary>
    private int CollinearSameSideJoint(int x, int y)
    {
        LineOf(x, out long oxX, out long oyX, out long uxX, out long uyX);
        LineOf(y, out long oxY, out long oyY, out long uxY, out long uyY);
        if (((Int128)uxX * uyY) - ((Int128)uyX * uxY) != 0)
        {
            return -1;
        }

        if (((Int128)uxX * uxY) + ((Int128)uyX * uyY) <= 0)
        {
            return -1;
        }

        if (((Int128)uxX * (oyY - oyX)) - ((Int128)uyX * (oxY - oxX)) != 0)
        {
            return -1;
        }

        int c = SharedEndpoint(SegOf(x), SegOf(y));
        if (c < 0)
        {
            throw new InvalidOperationException("voronoi sweep: adjacent collinear sides without a shared endpoint");
        }

        return c;
    }

    /// <summary>X = 点 P、Y = 侧 σ 时 g = r_σ − r_P 与 g′ 的符号。</summary>
    private void PointSideSigns(int p, int s, long qx, long qy, out int g, out int gp)
    {
        long dx = qx - px[p];
        long dy = qy - py[p];
        LineOf(s, out long ox, out long oy, out long ux, out long uy);
        Int128 c = ((Int128)ux * (qy - oy)) - ((Int128)uy * (qx - ox));
        Int128 n = ((Int128)dx * dx) + ((Int128)dy * dy);
        Int128 sq = ((Int128)ux * ux) + ((Int128)uy * uy);
        double dc = (double)c;
        double root = Math.Sqrt((double)sq);
        double t1 = 2.0 * dx * dc * uy;
        double t2 = (double)n * ux * ux;
        double tb = 2.0 * dx * dc * root;
        g = VoronoiExact.Filter(t1 - t2 + tb, Math.Abs(t1) + Math.Abs(t2) + Math.Abs(tb));
        if (g == 0)
        {
            BigInteger bc = (BigInteger)c;
            BigInteger a = (2 * (BigInteger)dx * bc * uy) - ((BigInteger)n * ux * ux);
            BigInteger b = 2 * (BigInteger)dx * bc;
            g = VoronoiExact.Exact([a, b], [BigInteger.One, (BigInteger)sq]);
        }

        Int128 k = ((Int128)dx * uy) - ((Int128)dy * ux);
        double tk = (double)k;
        double td = dx * root;
        int h = VoronoiExact.Filter(tk + td, Math.Abs(tk) + Math.Abs(td));
        if (h == 0)
        {
            h = VoronoiExact.Exact([(BigInteger)k, (BigInteger)dx], [BigInteger.One, (BigInteger)sq]);
        }

        gp = Math.Sign(ux) * h;
    }

    private int SideSideSign(int x, int y, long qx, long qy)
    {
        LineOf(x, out long oxX, out long oyX, out long uxX, out long uyX);
        LineOf(y, out long oxY, out long oyY, out long uxY, out long uyY);
        Int128 cX = ((Int128)uxX * (qy - oyX)) - ((Int128)uyX * (qx - oxX));
        Int128 cY = ((Int128)uxY * (qy - oyY)) - ((Int128)uyY * (qx - oxY));
        Int128 sX = ((Int128)uxX * uxX) + ((Int128)uyX * uyX);
        Int128 sY = ((Int128)uxY * uxY) + ((Int128)uyY * uyY);
        double dcX = (double)cX;
        double dcY = (double)cY;
        double t1 = dcY * uxX * uxX * uyY;
        double t2 = dcX * uxY * uxY * uyX;
        double ta = dcY * uxX * uxX * Math.Sqrt((double)sY);
        double tb = -dcX * uxY * uxY * Math.Sqrt((double)sX);
        int f = VoronoiExact.Filter(t1 - t2 + ta + tb, Math.Abs(t1) + Math.Abs(t2) + Math.Abs(ta) + Math.Abs(tb));
        if (f != 0)
        {
            return f;
        }

        BigInteger bX = (BigInteger)cX;
        BigInteger bY = (BigInteger)cY;
        BigInteger k = (bY * uxX * uxX * uyY) - (bX * uxY * uxY * uyX);
        BigInteger a = bY * uxX * uxX;
        BigInteger b = -bX * uxY * uxY;
        return VoronoiExact.Exact([k, a, b], [BigInteger.One, (BigInteger)sY, (BigInteger)sX]);
    }

    // ---- 方向（共享点处断点的出射方向） ----

    /// <summary>方向 w = A/√SA (+ B/√SB)；单项时 SA 为 1。</summary>
    private readonly record struct Dir(long Ax, long Ay, Int128 SA, long Bx, long By, Int128 SB, bool Two);

    private static Dir Single(long x, long y) => new(x, y, 1, 0, 0, 1, false);

    private void LeftNormal(int s, out long nx, out long ny)
    {
        LineOf(s, out _, out _, out long ux, out long uy);
        nx = -uy;
        ny = ux;
    }

    /// <summary>两站点都含点 c 时，其断点自 c 出发的方向。</summary>
    private Dir BreakDir(int x, int y, int c)
    {
        if (IsPt(x))
        {
            LeftNormal(y, out long nx, out long ny);
            return Single(nx, ny);
        }

        if (IsPt(y))
        {
            LeftNormal(x, out long nx, out long ny);
            return Single(nx, ny);
        }

        int kx = SegOf(x);
        int ky = SegOf(y);
        if (kx == ky)
        {
            if (segA[kx] != c)
            {
                throw new InvalidOperationException("voronoi sweep: pseudo breakpoint at segment end");
            }

            return Single(px[segB[kx]] - px[c], py[segB[kx]] - py[c]);
        }

        LeftNormal(x, out long nxX, out long nyX);
        LeftNormal(y, out long nxY, out long nyY);
        Int128 cr = ((Int128)nxX * nyY) - ((Int128)nyX * nxY);
        if (cr == 0)
        {
            Int128 dot = ((Int128)nxX * nxY) + ((Int128)nyX * nyY);
            if (dot > 0)
            {
                return Single(nxX, nyX);
            }

            throw new InvalidOperationException("voronoi sweep: opposite collinear sides at a shared point");
        }

        long dxX = px[segB[kx]] - px[segA[kx]];
        long dyX = py[segB[kx]] - py[segA[kx]];
        long dxY = px[segB[ky]] - px[segA[ky]];
        long dyY = py[segB[ky]] - py[segA[ky]];
        int s1 = Int128.Sign(((Int128)nxY * dxX) + ((Int128)nyY * dyX));
        int s2 = Int128.Sign(((Int128)nxX * dxY) + ((Int128)nyX * dyY));
        long r1x = s1 * dxX;
        long r1y = s1 * dyX;
        long r2x = s2 * dxY;
        long r2y = s2 * dyY;
        return new Dir(r1x, r1y, ((Int128)r1x * r1x) + ((Int128)r1y * r1y), r2x, r2y, ((Int128)r2x * r2x) + ((Int128)r2y * r2y), true);
    }

    private static int SignX(in Dir w) => w.Two
        ? VoronoiExact.Sign2(w.Ax, (BigInteger)w.SB, w.Bx, (BigInteger)w.SA)
        : Math.Sign(w.Ax);

    private static int SignY(in Dir w) => w.Two
        ? VoronoiExact.Sign2(w.Ay, (BigInteger)w.SB, w.By, (BigInteger)w.SA)
        : Math.Sign(w.Ay);

    /// <summary>sign(cross(w, d))。</summary>
    private static int SignCross(in Dir w, long dx, long dy)
    {
        Int128 ca = ((Int128)w.Ax * dy) - ((Int128)w.Ay * dx);
        if (!w.Two)
        {
            return Int128.Sign(ca);
        }

        Int128 cb = ((Int128)w.Bx * dy) - ((Int128)w.By * dx);
        return VoronoiExact.Sign2((BigInteger)ca, (BigInteger)w.SB, (BigInteger)cb, (BigInteger)w.SA);
    }

    /// <summary>新线段方向 d（d.x &gt; 0）的辐角是否不小于 w 的辐角（辐角取 (−180°, 180°]）。</summary>
    private static bool DirAbove(long dx, long dy, in Dir w)
    {
        int sx = SignX(w);
        if (sx > 0)
        {
            return SignCross(w, dx, dy) >= 0;
        }

        return SignY(w) < 0;
    }

    private static int AngleClass(in Dir w)
    {
        int sy = SignY(w);
        if (sy < 0)
        {
            return 0;
        }

        if (sy > 0)
        {
            return 2;
        }

        return SignX(w) > 0 ? 1 : 3;
    }

    /// <summary>sign(辐角(w1) − 辐角(w2))。</summary>
    private static int AngleCompare(in Dir w1, in Dir w2)
    {
        int c1 = AngleClass(w1);
        int c2 = AngleClass(w2);
        if (c1 != c2)
        {
            return c1.CompareTo(c2);
        }

        if (c1 == 1 || c1 == 3)
        {
            return 0;
        }

        // cross(w1, w2) = Σ cross(r1i, r2j)/√(S1i·S2j)；乘以 √(ΠS) 后系数为整数。
        var cs = new List<BigInteger>(4);
        var rs = new List<BigInteger>(4);
        AddCrossTerms(w1, w2, cs, rs);
        int cr = VoronoiExact.SignSum([.. cs], [.. rs]);
        return -cr;
    }

    private static void AddCrossTerms(in Dir w1, in Dir w2, List<BigInteger> cs, List<BigInteger> rs)
    {
        int n1 = w1.Two ? 2 : 1;
        int n2 = w2.Two ? 2 : 1;
        for (int i = 0; i < n1; i++)
        {
            long ax = i == 0 ? w1.Ax : w1.Bx;
            long ay = i == 0 ? w1.Ay : w1.By;
            BigInteger other1 = !w1.Two ? BigInteger.One : (BigInteger)(i == 0 ? w1.SB : w1.SA);
            for (int j = 0; j < n2; j++)
            {
                long bx = j == 0 ? w2.Ax : w2.Bx;
                long by = j == 0 ? w2.Ay : w2.By;
                BigInteger other2 = !w2.Two ? BigInteger.One : (BigInteger)(j == 0 ? w2.SB : w2.SA);
                BigInteger cross = ((BigInteger)ax * by) - ((BigInteger)ay * bx);
                cs.Add(cross);
                rs.Add(other1 * other2);
            }
        }
    }

    // ---- 圆事件 ----

    private int CommonPoint(int l, int m, int r)
    {
        if (IsPt(l))
        {
            return Contains(m, l) && Contains(r, l) ? l : -1;
        }

        if (IsPt(m))
        {
            return Contains(l, m) && Contains(r, m) ? m : -1;
        }

        if (IsPt(r))
        {
            return Contains(l, r) && Contains(m, r) ? r : -1;
        }

        int k = SegOf(l);
        int a = segA[k];
        if (Contains(m, a) && Contains(r, a))
        {
            return a;
        }

        int b = segB[k];
        return Contains(m, b) && Contains(r, b) ? b : -1;
    }

    private bool TryCircle(int l, int m, int r, out Ev ev)
    {
        ev = default;
        ev.Point = -1;
        if (l == r || IsPseudo(l, m) || IsPseudo(m, r) || IsPseudo(l, r))
        {
            return false;
        }

        int c = CommonPoint(l, m, r);
        if (c >= 0)
        {
            // 三站点共一点：弧在该点以零半径消失，当且仅当两断点出射方向不再按逆时针递增。
            if (AngleCompare(BreakDir(l, m, c), BreakDir(m, r, c)) < 0)
            {
                return false;
            }

            ev.Kx = px[c];
            ev.Ky = py[c];
            ev.Point = c;
            return true;
        }

        bool ppp = IsPt(l) && IsPt(m) && IsPt(r);
        if (ppp)
        {
            Int128 o = ((Int128)(px[m] - px[l]) * (py[r] - py[l])) - ((Int128)(py[m] - py[l]) * (px[r] - px[l]));
            if (o >= 0)
            {
                return false;
            }
        }

        int res = Solve<VDouble>(l, m, r, ppp, true, ref ev);
        if (res == 2)
        {
            res = Solve<VDoubleDouble>(l, m, r, ppp, false, ref ev);
        }

        return res == 1;
    }

    private struct G<T>
        where T : unmanaged, IVoronoiReal<T>
    {
        public bool IsPoint;
        public int Pt;
        public int Seg;
        public T X;
        public T Y;
        public long Ux;
        public long Uy;
        public T Nx;
        public T Ny;
        public double Len;
        public int OriginPt;
        public int OtherPt;
    }

    private struct Eq<T>
        where T : unmanaged, IVoronoiReal<T>
    {
        public int Kind; // 0 不可满足，1 线性，2 二次，3 恒等
        public T A;
        public T B;
        public T C;
        public int P;
        public int S;
    }

    /// <summary>
    /// 数值求圆事件：三对等距方程中取两条线性方程求交，或一条线性方程与一条二次方程求交，
    /// 再按侧向、垂足、"从扫描接触点顺时针依次为 L、M、R"判定与时间判定筛选候选。
    /// 返回 0 无事件、1 有事件、2 判定落在误差带内（仅 <paramref name="allowAmbiguous"/> 时）。
    /// </summary>
    private int Solve<T>(int l, int m, int r, bool ppp, bool allowAmbiguous, ref Ev ev)
        where T : unmanaged, IVoronoiReal<T>
    {
        long ox;
        long oy;
        if (IsPt(m))
        {
            ox = px[m];
            oy = py[m];
        }
        else
        {
            LineOf(m, out ox, out oy, out _, out _);
        }

        Span<G<T>> g = stackalloc G<T>[3];
        Span<int> ids = [l, m, r];
        double scale = 1.0;
        for (int i = 0; i < 3; i++)
        {
            int s = ids[i];
            ref G<T> gi = ref g[i];
            if (IsPt(s))
            {
                gi.IsPoint = true;
                gi.Pt = s;
                gi.Seg = -1;
                gi.X = T.FromLong(px[s] - ox);
                gi.Y = T.FromLong(py[s] - oy);
            }
            else
            {
                LineOf(s, out long lx, out long ly, out long ux, out long uy);
                gi.IsPoint = false;
                gi.Pt = -1;
                gi.Seg = SegOf(s);
                gi.X = T.FromLong(lx - ox);
                gi.Y = T.FromLong(ly - oy);
                gi.Ux = ux;
                gi.Uy = uy;
                T len = T.Sqrt((T.FromLong(ux) * T.FromLong(ux)) + (T.FromLong(uy) * T.FromLong(uy)));
                gi.Len = T.Hi(len);
                gi.OriginPt = ((s - np) & 1) == 0 ? segA[gi.Seg] : segB[gi.Seg];
                gi.OtherPt = ((s - np) & 1) == 0 ? segB[gi.Seg] : segA[gi.Seg];
                gi.Nx = T.FromLong(-uy) / len;
                gi.Ny = T.FromLong(ux) / len;
            }

            scale = Math.Max(scale, Math.Max(Math.Abs(T.Hi(gi.X)), Math.Abs(T.Hi(gi.Y))));
        }

        Span<Eq<T>> eq = stackalloc Eq<T>[3];
        eq[0] = PairEq(g, 0, 1, ox, oy);
        eq[1] = PairEq(g, 1, 2, ox, oy);
        eq[2] = PairEq(g, 0, 2, ox, oy);
        int nLin = 0;
        int nQuad = -1;
        for (int i = 0; i < 3; i++)
        {
            if (eq[i].Kind == 0)
            {
                return 0;
            }

            if (eq[i].Kind == 1)
            {
                nLin++;
            }
            else if (eq[i].Kind == 2 && nQuad < 0)
            {
                nQuad = i;
            }
        }

        double u = T.UnitError;
        Span<T> cvx = stackalloc T[2];
        Span<T> cvy = stackalloc T[2];
        Span<double> cerr = stackalloc double[2];
        int nc = 0;
        if (nLin >= 2)
        {
            int bi = -1;
            int bj = -1;
            double best = -1;
            for (int i = 0; i < 3; i++)
            {
                for (int j = i + 1; j < 3; j++)
                {
                    if (eq[i].Kind != 1 || eq[j].Kind != 1)
                    {
                        continue;
                    }

                    double det = (T.Hi(eq[i].A) * T.Hi(eq[j].B)) - (T.Hi(eq[j].A) * T.Hi(eq[i].B));
                    double nrm = Math.Sqrt((T.Hi(eq[i].A) * T.Hi(eq[i].A)) + (T.Hi(eq[i].B) * T.Hi(eq[i].B)))
                        * Math.Sqrt((T.Hi(eq[j].A) * T.Hi(eq[j].A)) + (T.Hi(eq[j].B) * T.Hi(eq[j].B)));
                    double q = nrm > 0 ? Math.Abs(det) / nrm : 0;
                    if (q > best)
                    {
                        best = q;
                        bi = i;
                        bj = j;
                    }
                }
            }

            if (best <= 0)
            {
                return 0;
            }

            if (allowAmbiguous && (best < 1e-6 || (ppp && best < 1e-3)))
            {
                return 2;
            }

            T d = (eq[bi].A * eq[bj].B) - (eq[bj].A * eq[bi].B);
            if (T.Hi(d) == 0)
            {
                return 0;
            }

            cvx[0] = ((eq[bi].C * eq[bj].B) - (eq[bj].C * eq[bi].B)) / d;
            cvy[0] = ((eq[bi].A * eq[bj].C) - (eq[bj].A * eq[bi].C)) / d;
            cerr[0] = u * (64.0 + (32.0 / best));
            nc = 1;
        }
        else if (nLin == 1 && nQuad >= 0)
        {
            int li = eq[0].Kind == 1 ? 0 : eq[1].Kind == 1 ? 1 : 2;
            ref Eq<T> le = ref eq[li];
            ref G<T> gp = ref g[eq[nQuad].P];
            ref G<T> gs = ref g[eq[nQuad].S];
            T ab2 = (le.A * le.A) + (le.B * le.B);
            if (T.Hi(ab2) == 0)
            {
                return 0;
            }

            T v0x = le.A * le.C / ab2;
            T v0y = le.B * le.C / ab2;
            T wx = -le.B;
            T wy = le.A;
            T d0x = v0x - gp.X;
            T d0y = v0y - gp.Y;
            T e0 = (gs.Nx * (v0x - gs.X)) + (gs.Ny * (v0y - gs.Y));
            T ew = (gs.Nx * wx) + (gs.Ny * wy);
            T a2 = (wx * wx) + (wy * wy) - (ew * ew);
            T b2 = T.FromLong(2) * ((d0x * wx) + (d0y * wy) - (e0 * ew));
            T c2 = (d0x * d0x) + (d0y * d0y) - (e0 * e0);
            double ww = T.Hi(ab2);
            double ha = T.Hi(a2);
            double hb = T.Hi(b2);
            double hc = T.Hi(c2);
            double baseErr = u * 64.0;
            if (Math.Abs(ha) <= 1e3 * u * ww)
            {
                if (allowAmbiguous && Math.Abs(ha) > 0)
                {
                    return 2;
                }

                if (hb == 0)
                {
                    return 0;
                }

                T s = -c2 / b2;
                cvx[0] = v0x + (s * wx);
                cvy[0] = v0y + (s * wy);
                cerr[0] = baseErr * 1e3;
                nc = 1;
            }
            else
            {
                T disc = (b2 * b2) - (T.FromLong(4) * a2 * c2);
                double mag = (hb * hb) + Math.Abs(4.0 * ha * hc);
                double hd = T.Hi(disc);
                double discErr = 64.0 * u * mag;
                if (hd < -discErr)
                {
                    return 0;
                }

                if (Math.Abs(hd) <= discErr)
                {
                    if (allowAmbiguous)
                    {
                        return 2;
                    }

                    disc = T.FromLong(0);
                    hd = 0;
                }
                else if (allowAmbiguous && hd < 1e-6 * mag)
                {
                    return 2;
                }

                double amp = hd > 0 ? Math.Sqrt(mag / hd) : 1e8;
                T sq = T.Sqrt(disc);
                T qq = hb >= 0 ? -(b2 + sq) / T.FromLong(2) : -(b2 - sq) / T.FromLong(2);
                double hq = T.Hi(qq);
                if (hq != 0)
                {
                    T s1 = qq / a2;
                    cvx[nc] = v0x + (s1 * wx);
                    cvy[nc] = v0y + (s1 * wy);
                    cerr[nc] = baseErr * (1.0 + amp);
                    nc++;
                    T s2 = c2 / qq;
                    cvx[nc] = v0x + (s2 * wx);
                    cvy[nc] = v0y + (s2 * wy);
                    cerr[nc] = baseErr * (1.0 + amp);
                    nc++;
                }
                else
                {
                    T s1 = -b2 / (T.FromLong(2) * a2);
                    cvx[nc] = v0x + (s1 * wx);
                    cvy[nc] = v0y + (s1 * wy);
                    cerr[nc] = baseErr * (1.0 + amp);
                    nc++;
                }
            }
        }
        else
        {
            return 0;
        }

        double nowRel = now - ox;
        Span<T> rr = stackalloc T[3];
        bool found = false;
        double bestT = double.PositiveInfinity;
        for (int ci = 0; ci < nc; ci++)
        {
            T vx = cvx[ci];
            T vy = cvy[ci];
            double sc = Math.Max(scale, Math.Max(Math.Abs(T.Hi(vx)), Math.Abs(T.Hi(vy))));
            double rsum = 0;
            for (int i = 0; i < 3; i++)
            {
                ref G<T> gi = ref g[i];
                if (gi.IsPoint)
                {
                    T dx = vx - gi.X;
                    T dy = vy - gi.Y;
                    rr[i] = T.Sqrt((dx * dx) + (dy * dy));
                }
                else
                {
                    rr[i] = (gi.Nx * (vx - gi.X)) + (gi.Ny * (vy - gi.Y));
                }

                rsum += T.Hi(rr[i]);
            }

            double rad = rsum / 3.0;
            sc = Math.Max(sc, Math.Abs(rad));
            double errV = Math.Max(sc * cerr[ci], sc * 1e-15);
            int snapPt = -1;
            int verdict = ppp ? 1 : Validate(g, rr, vx, vy, rad, errV, allowAmbiguous, ox, oy, sc, out snapPt);
            if (ppp)
            {
                double stol = (16.0 * errV) + (1e-9 * sc);
                for (int i = 0; i < 3; i++)
                {
                    double dx = T.Hi(g[i].X - vx);
                    double dy = T.Hi(g[i].Y - vy);
                    if (dx > 0 && Math.Abs(dy) <= stol && Math.Abs(dx - rad) <= stol)
                    {
                        snapPt = g[i].Pt;
                    }
                }
            }

            if (verdict == 2)
            {
                return 2;
            }

            if (verdict == 0)
            {
                continue;
            }

            double t = T.Hi(vx) + rad;

            // 时间早于当前扫描位置的候选舍去；容差同时覆盖本次与"当前位置"（上一事件的计算值）的舍入误差，
            // 使同圆的连续事件（多条线段切于同一圆）不被误判为过去。
            if (!ppp && t < nowRel - ((64 * errV) + (1e-9 * sc)))
            {
                continue;
            }

            if (t < bestT)
            {
                bestT = t;
                found = true;
                T ax = T.FromLong(ox) + vx;
                T ay = T.FromLong(oy) + vy;
                ev.VxHi = T.Hi(ax);
                ev.VxLo = T.Lo(ax);
                ev.VyHi = T.Hi(ay);
                ev.VyLo = T.Lo(ay);
                ev.Kx = Math.Max(ox + t, now);
                ev.Ky = oy + T.Hi(vy);
                if (snapPt >= 0)
                {
                    // 圆在扫描接触点处经过某输入点（该点恰在此刻插入）：事件键精确取该点，保证先于同点的后续站点处理。
                    ev.Kx = px[snapPt];
                    ev.Ky = py[snapPt];
                }

                ev.Point = -1;
            }
        }

        return found ? 1 : 0;
    }

    private Eq<T> PairEq<T>(Span<G<T>> g, int i, int j, long ox, long oy)
        where T : unmanaged, IVoronoiReal<T>
    {
        ref G<T> a = ref g[i];
        ref G<T> b = ref g[j];
        var e = default(Eq<T>);
        if (a.IsPoint && b.IsPoint)
        {
            e.Kind = 1;
            T two = T.FromLong(2);
            e.A = two * (b.X - a.X);
            e.B = two * (b.Y - a.Y);
            e.C = ((b.X * b.X) + (b.Y * b.Y)) - ((a.X * a.X) + (a.Y * a.Y));
            return e;
        }

        if (a.IsPoint || b.IsPoint)
        {
            ref G<T> p = ref a.IsPoint ? ref a : ref b;
            ref G<T> s = ref a.IsPoint ? ref b : ref a;
            if (p.Pt == segA[s.Seg] || p.Pt == segB[s.Seg])
            {
                e.Kind = 1;
                e.A = T.FromLong(s.Ux);
                e.B = T.FromLong(s.Uy);
                e.C = (e.A * p.X) + (e.B * p.Y);
                return e;
            }

            e.Kind = 2;
            e.P = a.IsPoint ? i : j;
            e.S = a.IsPoint ? j : i;
            return e;
        }

        if (a.Seg == b.Seg)
        {
            e.Kind = 0;
            return e;
        }

        Int128 cr = ((Int128)a.Ux * b.Uy) - ((Int128)a.Uy * b.Ux);
        if (cr == 0)
        {
            Int128 dot = ((Int128)a.Ux * b.Ux) + ((Int128)a.Uy * b.Uy);
            long ax0 = px[segA[a.Seg]];
            long ay0 = py[segA[a.Seg]];
            long bx0 = px[segA[b.Seg]];
            long by0 = py[segA[b.Seg]];
            bool sameLine = ((Int128)a.Ux * (by0 - ay0)) - ((Int128)a.Uy * (bx0 - ax0)) == 0;
            if (dot > 0)
            {
                if (!sameLine)
                {
                    e.Kind = 0;
                    return e;
                }

                int c = SharedEndpoint(a.Seg, b.Seg);
                if (c < 0)
                {
                    e.Kind = 3;
                    return e;
                }

                e.Kind = 1;
                e.A = T.FromLong(a.Ux);
                e.B = T.FromLong(a.Uy);
                e.C = (e.A * T.FromLong(px[c] - ox)) + (e.B * T.FromLong(py[c] - oy));
                return e;
            }

            if (sameLine)
            {
                e.Kind = 0;
                return e;
            }
        }

        e.Kind = 1;
        e.A = a.Nx - b.Nx;
        e.B = a.Ny - b.Ny;
        e.C = ((a.Nx * a.X) + (a.Ny * a.Y)) - ((b.Nx * b.X) + (b.Ny * b.Y));
        return e;
    }

    /// <summary>候选圆心判定：0 否、1 是、2 误差带内。</summary>
    private int Validate<T>(Span<G<T>> g, Span<T> rr, T vx, T vy, double rad, double errV, bool allowAmbiguous, long ox, long oy, double sc, out int snapPt)
        where T : unmanaged, IVoronoiReal<T>
    {
        snapPt = -1;
        bool amb = false;
        double tol = 8.0 * errV;

        // 等距一致（侧站点取有符号距离：在错误一侧时与点距离不一致）。
        for (int i = 0; i < 3; i++)
        {
            double ri = T.Hi(rr[i]);
            if (!g[i].IsPoint && ri < -tol)
            {
                return 0;
            }

            if (Math.Abs(ri - rad) > 64.0 * tol)
            {
                return 0;
            }

            if (Math.Abs(ri - rad) > tol)
            {
                amb = true;
            }

            if (!g[i].IsPoint && Math.Abs(ri) <= tol)
            {
                amb = true;
            }
        }

        // 垂足在线段内。
        for (int i = 0; i < 3; i++)
        {
            ref G<T> gi = ref g[i];
            if (gi.IsPoint)
            {
                continue;
            }

            double proj = T.Hi((T.FromLong(gi.Ux) * (vx - gi.X)) + (T.FromLong(gi.Uy) * (vy - gi.Y)));
            double u2 = gi.Len * gi.Len;
            double tf = 4.0 * errV * gi.Len;
            if (proj < -tf - (1e-9 * u2) || proj > u2 + tf + (1e-9 * u2))
            {
                return 0;
            }
        }

        // 从扫描接触点（圆心正右方）顺时针依次为 L、M、R。
        Span<double> th = stackalloc double[3];
        for (int i = 0; i < 3; i++)
        {
            ref G<T> gi = ref g[i];
            double ax;
            double ay;
            if (gi.IsPoint)
            {
                ax = T.Hi(gi.X - vx);
                ay = T.Hi(gi.Y - vy);
            }
            else
            {
                ax = -T.Hi(rr[i] * gi.Nx);
                ay = -T.Hi(rr[i] * gi.Ny);
            }

            double n1 = Math.Abs(ax) + Math.Abs(ay);
            double tth = Math.Max(16.0 * errV / Math.Max(n1, 1e-300), 4e-16);
            if (n1 <= tol)
            {
                if (allowAmbiguous)
                {
                    return 2;
                }

                th[i] = 0;
                continue;
            }

            if (ax > 0 && Math.Abs(ay) <= tth * n1)
            {
                if (allowAmbiguous && ay != 0)
                {
                    amb = true;
                }

                // 切点正在扫描接触点上（该站点恰在此刻插入、与圆共圆）：作为 L 时它在顺时针次序中最先（取 4），
                // 作为 R 时最后（取 0）；作为 M 时其弧刚出现，不会消失（取 0 使判定失败）。
                th[i] = i == 0 ? 4.0 : 0.0;
                snapPt = SnapPoint(g[i], T.Hi(vx) + ax, T.Hi(vy) + ay, ox, oy, (16.0 * errV) + (1e-9 * sc));
                continue;
            }

            th[i] = PseudoAngle(ax, ay);
        }

        // 次序 (0,1)、(1,2)、(0,2)：前者辐角须大于后者；结构上共享切点的一对跳过。
        for (int pi = 0; pi < 3; pi++)
        {
            int i = pi == 2 ? 0 : pi;
            int j = pi == 0 ? 1 : 2;
            if (SkipPair(g[i], g[j]))
            {
                continue;
            }

            double diff = th[i] - th[j];
            double tthr = 64.0 * errV / Math.Max(Math.Max(T.Hi(rr[i]), T.Hi(rr[j])), 1e-300);
            tthr = Math.Max(tthr, 1e-15);
            if (diff > tthr)
            {
                continue;
            }

            if (diff < -tthr)
            {
                return 0;
            }

            if (allowAmbiguous)
            {
                amb = true;
            }
            else
            {
                return 0;
            }
        }

        if (amb && allowAmbiguous)
        {
            return 2;
        }

        return 1;
    }

    /// <summary>切点（相对坐标）与站点的某个输入点重合（容差内）时返回该点号。</summary>
    private int SnapPoint<T>(in G<T> s, double tx, double ty, long ox, long oy, double tol)
        where T : unmanaged, IVoronoiReal<T>
    {
        if (s.IsPoint)
        {
            return s.Pt;
        }

        int[] cand = [s.OriginPt, s.OtherPt];
        foreach (int c in cand)
        {
            if (Math.Abs(px[c] - ox - tx) <= tol && Math.Abs(py[c] - oy - ty) <= tol)
            {
                return c;
            }
        }

        return -1;
    }

    private bool SkipPair<T>(in G<T> a, in G<T> b)
        where T : unmanaged, IVoronoiReal<T>
    {
        if (a.IsPoint && b.IsPoint)
        {
            return false;
        }

        if (a.IsPoint)
        {
            return a.Pt == segA[b.Seg] || a.Pt == segB[b.Seg];
        }

        if (b.IsPoint)
        {
            return b.Pt == segA[a.Seg] || b.Pt == segB[a.Seg];
        }

        return SharedEndpoint(a.Seg, b.Seg) >= 0;
    }

    /// <summary>伪辐角 ∈ [0, 4)，自 +x 逆时针单调。</summary>
    private static double PseudoAngle(double dx, double dy)
    {
        double p = dy / (Math.Abs(dx) + Math.Abs(dy));
        if (dx >= 0)
        {
            return p >= 0 ? p : 4.0 + p;
        }

        return 2.0 - p;
    }

    private struct Node
    {
        public int X;
        public int Y;
        public int Edge;
        public int Event;

        public Node(int x, int y, int edge)
        {
            X = x;
            Y = y;
            Edge = edge;
            Event = -1;
        }
    }

    private struct Ev
    {
        public double Kx;
        public double Ky;
        public double VxHi;
        public double VxLo;
        public double VyHi;
        public double VyLo;
        public int Point;
        public int Node;
        public bool Active;
    }
}
