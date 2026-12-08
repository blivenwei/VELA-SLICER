using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using SlicerNet.Core.Collections;

namespace SlicerNet.Core.Geo.Scan;

/// <summary>GEO 共享前置扫描器的唯一实现：按事件序逐个处理同坐标组，每组依次做组内检查、扇区分析、重连回调、定位与状态更新（相邻检测、嵌套、卷绕）、事件后回调。违例点精确，按全序比较；停止后收集含 q* 的全部元素，两两分类取最小。不映射错误码。</summary>
internal static class SimpleRegionScanner
{
    internal const int CancelCheckInterval = 4096;

    /// <summary>状态结构为节点池 AVL 树。ringOrientation 输出各环有向面积的符号，长度须等于环数。</summary>
    public static ScanResult Scan<TPolicy, TSink, TPayload>(in ScanInput input, ref ScanWorkspace<TPayload> ws, ref TSink sink, Span<sbyte> ringOrientation, CancellationToken cancel)
        where TPolicy : struct, IScanPolicy
        where TSink : struct, IScanSink<TPayload>
        where TPayload : unmanaged
        => Scan<AvlStatus, TPolicy, TSink, TPayload>(input, ref ws, ref sink, ringOrientation, cancel);

    /// <summary>同上，状态结构由泛型参数决定（小多边形快速路径用线性数组；契约不变）。</summary>
    internal static ScanResult Scan<TStatus, TPolicy, TSink, TPayload>(in ScanInput input, ref ScanWorkspace<TPayload> ws, ref TSink sink, Span<sbyte> ringOrientation, CancellationToken cancel)
        where TStatus : struct, IStatusSequence
        where TPolicy : struct, IScanPolicy
        where TSink : struct, IScanSink<TPayload>
        where TPayload : unmanaged
    {
        ReadOnlySpan<int> lens = input.RingLengths;
        int rings = lens.Length;
        if (ringOrientation.Length != rings)
        {
            throw new ArgumentException("ringOrientation length must equal the ring count", nameof(ringOrientation));
        }

        int n = input.Vertices.Length;
        ws.Ensure(n, rings);
        input.Vertices.CopyTo(ws.Pts);
        int c = 0;
        for (int r = 0; r < rings; r++)
        {
            int l = lens[r];
            Debug.Assert(l >= 3, "ring length must be at least 3 (D-GEO-006 2)");
            ws.RingStart[r] = c;
            ws.RingLen[r] = l;
            ws.Roles[r] = input.Roles.IsEmpty ? ScanRingRole.Unspecified : input.Roles[r];
            ws.Components[r] = input.Components.IsEmpty ? 0 : input.Components[r];
            ws.RingSeen[r] = false;
            ws.RingAreaSign[r] = Predicates.Orientation(input.Vertices.Slice(c, l));
            ringOrientation[r] = (sbyte)ws.RingAreaSign[r];
            for (int k = 0; k < l; k++)
            {
                ws.RingOf[c + k] = r;
                ws.Next[c + k] = c + ((k + 1) % l);
                ws.Prev[c + k] = c + ((k - 1 + l) % l);
                Debug.Assert(ws.Pts[c + k] != input.Vertices[c + ((k + 1) % l)], "zero-length edge (D-GEO-006 2)");
            }

            c += l;
        }

        ws.RingStart[rings] = c;
        ws.Payload.AsSpan(0, n).Clear();
        var s = new State<TStatus, TPolicy, TPayload>(ws, n, rings);
        s.CheckOrientation();
        if (s.Best.IsNone)
        {
            s.Sort();
            s.Sweep(ref sink, ref ws, cancel);
        }

        ws.Groups = s.GroupCount;
        if (s.Internal != ScanCheckpoint.None)
        {
            return new ScanResult(ScanStatus.Internal, default, s.Internal);
        }

        if (!s.Best.IsNone)
        {
            // FirstDetected：违例点为检测事件点，不做收集。
            // MinInEventOrder：几何违例点，只对确定类 q* 做收集；条件类按检出时的点与元素报告。
            ScanViolation v = default(TPolicy).Stop == StopRule.FirstDetected
                ? s.Best with { Point = s.Best.EventPoint }
                : s.Best.IsConditional ? s.Best : s.Collect(s.Best);
            return new ScanResult(ScanStatus.Violation, v, ScanCheckpoint.None);
        }

        ScanViolation cond = s.FirstConditional();
        if (!cond.IsNone)
        {
            return new ScanResult(ScanStatus.Violation, cond with { Point = cond.EventPoint }, ScanCheckpoint.None);
        }

        return ScanResult.Pass;
    }

    /// <summary>同坐标组 g 的方向表（按角序排好，2m 项）。</summary>
    public static Span<DirEntry> Directions(ScanBuffers ws, int g) =>
        ws.Dirs.AsSpan(2 * ws.GroupStart[g], 2 * (ws.GroupStart[g + 1] - ws.GroupStart[g]));

    /// <summary>TRI 的严格判据细分：方向表中规范号最小的失败副本 j（其 d_in 的后继不是 d_out(j)），后继项的副本 j2，以及失败是交错还是楔形包含。全部成立时返回 −1。</summary>
    public static int StrictFail(ReadOnlySpan<DirEntry> entries, out int other, out StrictFailKind kind)
    {
        int m2 = entries.Length;
        int best = -1;
        other = -1;
        kind = StrictFailKind.None;
        for (int k = 0; k < m2; k++)
        {
            if (entries[k].IsOut)
            {
                continue;
            }

            int j = entries[k].Vertex;
            DirEntry succ = entries[(k + 1) % m2];
            if (succ.IsOut && succ.Vertex == j)
            {
                continue;
            }

            if (best >= 0 && j > best)
            {
                continue;
            }

            int pout = -1;
            int po = -1;
            for (int t = 0; t < m2; t++)
            {
                if (entries[t].Vertex == j && entries[t].IsOut)
                {
                    pout = t;
                }

                if (entries[t].Vertex == succ.Vertex && entries[t].IsOut != succ.IsOut)
                {
                    po = t;
                }
            }

            best = j;
            other = succ.Vertex;
            kind = InOpenArc(po, k, pout, m2) ? StrictFailKind.Containment : StrictFailKind.Interleave;
        }

        return best;
    }

    /// <summary>全局顶点号 → 输入编号（环，顶点）。</summary>
    public static ScanElement VertexElement(ScanBuffers ws, int v) => new(ScanElementKind.Vertex, ws.RingOf[v], v - ws.RingStart[ws.RingOf[v]]);

    /// <summary>全局边号 → 输入编号（环，边）。</summary>
    public static ScanElement EdgeElement(ScanBuffers ws, int e) => new(ScanElementKind.Edge, ws.RingOf[e], e - ws.RingStart[ws.RingOf[e]]);

    internal static bool PointKeyLess(Point2 a, Point2 b) => a.Y < b.Y || (a.Y == b.Y && a.X < b.X);

    private static bool InOpenArc(int x, int from, int to, int size)
    {
        int dx = (x - from + size) % size;
        int dt = (to - from + size) % size;
        return dx > 0 && dx < dt;
    }

    private static bool IsPoint(ScanPoint q, Point2 p) => q.X == (Int128)p.X * q.D && q.Y == (Int128)p.Y * q.D;

    private static bool OnClosedSegment(Point2 a, Point2 b, ScanPoint q)
    {
        Int128 lx = (Int128)Math.Min(a.X, b.X) * q.D;
        Int128 hx = (Int128)Math.Max(a.X, b.X) * q.D;
        Int128 ly = (Int128)Math.Min(a.Y, b.Y) * q.D;
        Int128 hy = (Int128)Math.Max(a.Y, b.Y) * q.D;
        if (q.X < lx || q.X > hx || q.Y < ly || q.Y > hy)
        {
            return false;
        }

        return Numerics.WideProduct.CompareProducts(b.X - a.X, q.Y - ((Int128)a.Y * q.D), b.Y - a.Y, q.X - ((Int128)a.X * q.D)) == 0;
    }

    private struct State<TStatus, TPolicy, TPayload> : ICanonicalPairHost
        where TStatus : struct, IStatusSequence
        where TPolicy : struct, IScanPolicy
        where TPayload : unmanaged
    {
        private readonly ScanWorkspace<TPayload> _ws;
        private readonly int _n;
        private readonly int _rings;
        private readonly Point2[] _pts;
        private readonly int[] _next;
        private readonly int[] _prev;
        private readonly int[] _ring;
        private readonly TStatus _status;

        public int GroupCount;
        public ScanViolation Best;
        private ScanViolation _orientation;
        private ScanViolation _winding;
        private ScanViolation _alternation;
        private ScanViolation _nesting;
        public ScanCheckpoint Internal;
        private ScanViolation _eventBest;
        private ScanPoint _current;

        public State(ScanWorkspace<TPayload> ws, int n, int rings)
        {
            _ws = ws;
            _n = n;
            _rings = rings;
            _pts = ws.Pts;
            _next = ws.Next;
            _prev = ws.Prev;
            _ring = ws.RingOf;
            _status = default;
            _status.Init(ws);
            GroupCount = 0;
            Best = default;
            _orientation = default;
            _winding = default;
            _alternation = default;
            _nesting = default;
            Internal = ScanCheckpoint.None;
            _eventBest = default;
            _current = default;
        }

        private static TPolicy Policy => default;

        private readonly ScanPoint GroupPoint(int g) => ScanPoint.Of(_pts[_ws.Ev[_ws.GroupStart[g]]]);

        /// <summary>记录一处检出（检测事件点为当前事件）。DeferConditional 下条件类每个种类各记一个最小者；其余在本事件内取最小：FirstDetected 按（种类，元素），MinInEventOrder 按几何违例点的全序。</summary>
        private void Offer(ScanViolation v)
        {
            v = v with { EventPoint = _current };
            if (v.IsConditional && Policy.DeferConditional)
            {
                switch (v.Kind)
                {
                    case ScanViolationKind.Orientation:
                        KeepMin(ref _orientation, v);
                        break;
                    case ScanViolationKind.Winding:
                        KeepMin(ref _winding, v);
                        break;
                    case ScanViolationKind.Alternation:
                        KeepMin(ref _alternation, v);
                        break;
                    default:
                        KeepMin(ref _nesting, v);
                        break;
                }

                return;
            }

            bool better = _eventBest.IsNone
                || (Policy.Stop == StopRule.FirstDetected ? ScanViolation.CompareAtEvent(v, _eventBest) : ScanViolation.Compare(v, _eventBest)) < 0;
            if (better)
            {
                _eventBest = v;
            }
        }

        private static void KeepMin(ref ScanViolation slot, in ScanViolation v)
        {
            if (slot.IsNone || ScanViolation.CompareWithinKind(v, slot) < 0)
            {
                slot = v;
            }
        }

        private readonly bool AnyConditional => !_orientation.IsNone || !_winding.IsNone || !_alternation.IsNone || !_nesting.IsNone;

        /// <summary>按种类次序（方向 → 卷绕 → 交替 → 嵌套）取第一个非空者。</summary>
        public readonly ScanViolation FirstConditional() =>
            !_orientation.IsNone ? _orientation : !_winding.IsNone ? _winding : !_alternation.IsNone ? _alternation : _nesting;

        /// <summary>方向检查（角色已给出时）：外环须逆时针、孔须顺时针；面积为 0 的环不判定；条件类，无违例点。</summary>
        public void CheckOrientation()
        {
            if (!Policy.CheckOrientation)
            {
                return;
            }

            for (int r = 0; r < _rings; r++)
            {
                ScanRingRole role = _ws.Roles[r];
                int sign = _ws.RingAreaSign[r];
                // 面积为 0 的环不做方向判定（它必然有确定类的自相交族违例，先报那一处）。
                if ((role == ScanRingRole.Outer && sign < 0) || (role == ScanRingRole.Hole && sign > 0))
                {
                    Offer(new ScanViolation(ScanViolationKind.Orientation, default, new ScanElement(ScanElementKind.Ring, r, 0), ScanElement.None));
                }
            }

            Best = _eventBest;
            _eventBest = default;
        }

        public void Sort()
        {
            ScanBuffers ws = _ws;
            Span<int> ev = ws.Ev.AsSpan(0, _n);
            for (int i = 0; i < _n; i++)
            {
                ev[i] = i;
            }

            if (!SortPacked(ws, ev))
            {
                var ec = new EventComparer(_pts);
                StableSort.Sort(ev, ws.SortScratch.AsSpan(0, _n), ref ec);
            }
            int g = 0;
            for (int i = 0; i < _n; i++)
            {
                if (i == 0 || _pts[ev[i]] != _pts[ev[i - 1]])
                {
                    ws.GroupStart[g++] = i;
                }

                ws.Grp[ev[i]] = g - 1;
            }

            ws.GroupStart[g] = _n;
            GroupCount = g;
        }

        // 事件序 (y, x, 序号) 是唯一的全序。坐标都在 [-2^31, 2^31) 时把 (y, x) 打包成 64 位无符号键（各加 2^31 偏移，保序），
        // 对恒等排列 ev 做稳定的 LSD 基数排序（8 位一轮，全部同字节的轮次跳过）：同键（同一点）保持序号升序，结果与 EventComparer 的稳定排序相同。
        // 点数少或有坐标越界时返回 false，由调用方走原排序。
        private readonly bool SortPacked(ScanBuffers ws, Span<int> ev)
        {
            const long Lo = -(1L << 31), Hi = 1L << 31;
            const int MinRadix = 64;
            if (_n < MinRadix)
            {
                return false;
            }

            if (ws.SortKeys.Length < 2 * _n)
            {
                ws.SortKeys = new ulong[Math.Max(2 * _n, 2 * ws.SortKeys.Length)];
            }

            Span<ulong> keys = ws.SortKeys.AsSpan(0, _n);
            Span<ulong> keys2 = ws.SortKeys.AsSpan(_n, _n);
            Span<int> ev2 = ws.SortScratch.AsSpan(0, _n);
            Span<int> hist = stackalloc int[8 * 256];
            hist.Clear();
            for (int i = 0; i < _n; i++)
            {
                Point2 p = _pts[i];
                if (p.X < Lo || p.X >= Hi || p.Y < Lo || p.Y >= Hi)
                {
                    return false;
                }

                ulong k = ((ulong)(p.Y - Lo) << 32) | (ulong)(p.X - Lo);
                keys[i] = k;
                for (int d = 0; d < 8; d++)
                {
                    hist[(d << 8) + (int)((k >> (8 * d)) & 0xFF)]++;
                }
            }

            bool inSecond = false;
            for (int d = 0; d < 8; d++)
            {
                Span<int> h = hist.Slice(d << 8, 256);
                int shift = 8 * d;
                if (h[(int)((keys[0] >> shift) & 0xFF)] == _n)
                {
                    continue; // 本轮全部同字节，次序不变
                }

                int sum = 0;
                for (int v = 0; v < 256; v++)
                {
                    int c = h[v];
                    h[v] = sum;
                    sum += c;
                }

                for (int i = 0; i < _n; i++)
                {
                    ulong k = keys[i];
                    int dst = h[(int)((k >> shift) & 0xFF)]++;
                    keys2[dst] = k;
                    ev2[dst] = ev[i];
                }

                Span<ulong> tk = keys;
                keys = keys2;
                keys2 = tk;
                Span<int> te = ev;
                ev = ev2;
                ev2 = te;
                inSecond = !inSecond;
            }

            if (inSecond)
            {
                ev.CopyTo(ev2); // ev2 此时是调用方的 ev
            }

            return true;
        }

        public void Sweep<TSink>(ref TSink sink, ref ScanWorkspace<TPayload> wsRef, CancellationToken ct)
            where TSink : struct, IScanSink<TPayload>
        {
            _status.Reset(_n);
            for (int gi = 0; gi < GroupCount; gi++)
            {
                if ((gi & (CancelCheckInterval - 1)) == CancelCheckInterval - 1)
                {
                    ct.ThrowIfCancellationRequested();
                }

                _current = GroupPoint(gi);
                if (!Best.IsNone && ScanPoint.CompareEventOrder(_current, Best.Point) > 0)
                {
                    return;
                }

                _eventBest = default;
                ProcessGroup(gi, ref sink, ref wsRef);
                if (Internal != ScanCheckpoint.None)
                {
                    return;
                }

                if (!_eventBest.IsNone)
                {
                    if (Policy.Stop == StopRule.FirstDetected)
                    {
                        Best = _eventBest;
                        return;
                    }

                    if (Best.IsNone || ScanViolation.Compare(_eventBest, Best) < 0)
                    {
                        Best = _eventBest;
                    }
                }
            }
        }

        private void ProcessGroup<TSink>(int gi, ref TSink sink, ref ScanWorkspace<TPayload> wsRef)
            where TSink : struct, IScanSink<TPayload>
        {
            ScanWorkspace<TPayload> ws = _ws;
            int st = ws.GroupStart[gi];
            int m = ws.GroupStart[gi + 1] - st;
            int m2 = 2 * m;
            Point2 p = _pts[ws.Ev[st]];
            ReadOnlySpan<int> copies = ws.Ev.AsSpan(st, m);

            for (int i = 1; i < m; i++)
            {
                int a = copies[i - 1];
                int b = copies[i];
                if (_ring[a] == _ring[b])
                {
                    Offer(new ScanViolation(ScanViolationKind.DuplicateVertex, _current, VertexElement(ws, a), VertexElement(ws, b)) { IdA = a, IdB = b, SameRing = true, Group = gi });
                }
            }

            Span<DirEntry> entries = ws.Dirs.AsSpan(2 * st, m2);
            for (int k = 0; k < m; k++)
            {
                int c = copies[k];
                Point2 o = _pts[c];
                Point2 pv = _pts[_prev[c]];
                Point2 nx = _pts[_next[c]];
                entries[2 * k] = new DirEntry(c, false, _prev[c], _ring[c], new Point2(pv.X - o.X, pv.Y - o.Y));
                entries[(2 * k) + 1] = new DirEntry(c, true, c, _ring[c], new Point2(nx.X - o.X, nx.Y - o.Y));
            }

            var dc = default(DirComparer);
            SectorFlags sc;
            if (m == 1)
            {
                // 单副本：两项的插入排序就是一次比较交换（与 StableSort 结果相同）；DirPos 只在 m ≥ 2 时使用。
                if (dc.Compare(entries[1], entries[0]) < 0)
                {
                    (entries[0], entries[1]) = (entries[1], entries[0]);
                }

                bool same = dc.Compare(entries[0], entries[1]) == 0;
                if (same)
                {
                    OfferOverlap(entries[0].Edge, entries[1].Edge, gi);
                }

                sc = new SectorFlags(!same, true, true, true);
            }
            else
            {
                StableSort.Sort(entries, ws.DirScratch.AsSpan(0, m2), ref dc);
                for (int k = 0; k < m2; k++)
                {
                    ws.DirPos[(2 * entries[k].Vertex) + (entries[k].IsOut ? 1 : 0)] = k;
                }

                sc = AnalyzeSectors(gi, offer: true);
            }

            var view = new GroupView(gi, p, copies, entries);

            if (m >= 2)
            {
                sink.Sector(view, entries, sc);
            }

            if (sc.AllPass)
            {
                sink.Rewire(view, ref wsRef);
            }

            var sign = new EdgeSign(_pts, _next, p);
            _status.Locate(ref sign, out int eL, out int eR);
            int countD = 0;
            int passing = 0;
            for (int x = eL < 0 ? _status.First() : _status.Next(eL); x != eR && x >= 0; x = _status.Next(x))
            {
                if (Up(x) != p)
                {
                    // 经过 p 的边：p 在其开内部，T 形接触在 p 处检出（顶点按 K-3 规则取副本）。
                    int v = PickCopy(copies, x);
                    Offer(new ScanViolation(ScanViolationKind.TContact, _current, EdgeElement(ws, x), VertexElement(ws, v)) { IdA = x, IdB = v, SameRing = _ring[v] == _ring[x], Group = gi });
                    ws.EdgeBuf[passing++] = x;
                }
                else
                {
                    countD++;
                }
            }

            // 每条经过 p 的边与该组每条在 p 处开始或结束的边组成的边对也在本事件检测，使同一点上的自相交（典型为新起边与经过边共线重叠）先于 T 形报出。二者都含 p，关系只能是 T 形（已报）或共线重叠。
            for (int i = 0; i < passing; i++)
            {
                int x = ws.EdgeBuf[i];
                for (int k = 0; k < m2; k++)
                {
                    int e = entries[k].Edge;
                    if (Predicates.ClassifySegments(_pts[x], _pts[_next[x]], _pts[e], _pts[_next[e]]) == SegmentRelation.CollinearOverlap)
                    {
                        OfferOverlap(x, e, gi);
                    }
                }
            }

            int u = 0;
            while (u < m2 && DirectionOrder.Half(entries[u].Direction) == 0)
            {
                u++;
            }

            if (countD != m2 - u)
            {
                // 在事件序 ≤ q* 的事件上不报内部错误；q* 所在事件上的不一致按违例处理。
                if (_eventBest.IsNone && Best.IsNone)
                {
                    Internal = ScanCheckpoint.DownBlockMismatch;
                }

                return;
            }

            Span<int> down = ws.DownBuf.AsSpan(0, m2 - u);
            for (int k = u; k < m2; k++)
            {
                down[k - u] = entries[k].Edge;
                _status.Remove(entries[k].Edge);
            }

            Span<int> up = ws.UpBuf.AsSpan(0, u);
            for (int k = u - 1; k >= 0; k--)
            {
                up[u - 1 - k] = entries[k].Edge;
            }

            // 同向边在上行块内按状态序（环，边）升序。方向序相同的项在 entries 中保持原序，倒序取出后要重排。
            for (int k = 1; k < u; k++)
            {
                int e = up[k];
                int t = k - 1;
                while (t >= 0 && up[t] > e && SlopeCompare(up[t], e) == 0)
                {
                    up[t + 1] = up[t];
                    t--;
                }

                up[t + 1] = e;
            }

            int after = eL;
            for (int k = 0; k < u; k++)
            {
                _status.InsertAfter(after, up[k]);
                after = up[k];
            }

            // 新相邻边对：（西邻，第一条上行）、上行块内相邻各对、（最后一条上行，东邻）。有经过 p 的边时，西邻 / 东邻取规范状态中紧邻的边，可以是经过 p 的边（见 CanonicalPairs）。
            if (passing > 0)
            {
                CanonicalPairs.Emit(ref this, ws.EdgeBuf.AsSpan(0, passing), up, eL, eR);
            }
            else if (u > 0)
            {
                if (eL >= 0)
                {
                    CheckPair(eL, up[0]);
                }

                for (int k = 1; k < u; k++)
                {
                    CheckPair(up[k - 1], up[k]);
                }

                if (eR >= 0)
                {
                    CheckPair(up[u - 1], eR);
                }
            }
            else if (eL >= 0 && eR >= 0)
            {
                CheckPair(eL, eR);
            }

            // 嵌套检查：孔的第一个事件处、上行块插入之后，取该孔最西的上行边，其西邻边须存在且同分量。
            if (Policy.CheckNesting)
            {
                for (int i = 0; i < m; i++)
                {
                    int r = _ring[copies[i]];
                    if (ws.RingSeen[r])
                    {
                        continue;
                    }

                    ws.RingSeen[r] = true;
                    if (ws.Roles[r] != ScanRingRole.Hole)
                    {
                        continue;
                    }

                    int westmost = -1;
                    for (int k = 0; k < u && westmost < 0; k++)
                    {
                        if (_ring[up[k]] == r)
                        {
                            westmost = up[k];
                        }
                    }

                    int nb = westmost < 0 ? eL : _status.Prev(westmost);
                    if (nb < 0 || ws.Components[_ring[nb]] != ws.Components[r])
                    {
                        Offer(new ScanViolation(ScanViolationKind.Nesting, _current, new ScanElement(ScanElementKind.Ring, r, 0), nb < 0 ? ScanElement.None : new ScanElement(ScanElementKind.Ring, _ring[nb], 0)) { IdA = copies[i], IdB = nb, Group = gi });
                    }
                }
            }

            // 卷绕标号（数据；越界为条件类）。
            int w = eL < 0 ? 0 : ws.WindingRight[eL];
            int west = eL;
            for (int k = 0; k < u; k++)
            {
                int e = up[k];
                w += PointKeyLess(_pts[e], _pts[_next[e]]) ? -1 : 1;
                ws.WindingRight[e] = (sbyte)Math.Clamp(w, -100, 100);
                if (Policy.CheckWinding && (w < 0 || w > 1))
                {
                    // 同一事件的每条越界边都记录，按（环，边）取最小。元素为越界边（环，边）与此刻它的西邻边（环，边；无则空）。
                    Offer(new ScanViolation(ScanViolationKind.Winding, _current, EdgeElement(ws, e), west < 0 ? ScanElement.None : EdgeElement(ws, west))
                    {
                        IdA = e,
                        IdB = west,
                        Group = gi,
                        WindingValue = w,
                    });
                }

                west = e;
            }

            if (_eventBest.IsNone && Best.IsNone && !AnyConditional)
            {
                sink.AfterEvent(new EventView(gi, p, eL, up, down, copies, entries), ws.Payload.AsSpan(0, _n));
            }
        }

        /// <summary>四项扇区结论；offer 为真时把违例记入本事件（收集时也用它重算该组的结论）。</summary>
        private SectorFlags AnalyzeSectors(int gi, bool offer)
        {
            ScanBuffers ws = _ws;
            int st = ws.GroupStart[gi];
            int m = ws.GroupStart[gi + 1] - st;
            int m2 = 2 * m;
            Span<DirEntry> entries = ws.Dirs.AsSpan(2 * st, m2);
            var dc = default(DirComparer);
            bool noSame = true;
            for (int k = 1; k < m2; k++)
            {
                if (dc.Compare(entries[k - 1], entries[k]) == 0)
                {
                    noSame = false;
                    if (offer)
                    {
                        // 同向的一段里两两都是共线重叠（多于两条同向边时不只是相邻的一对）。
                        for (int t = k - 1; t >= 0 && dc.Compare(entries[t], entries[k]) == 0; t--)
                        {
                            OfferOverlap(entries[t].Edge, entries[k].Edge, gi);
                        }
                    }
                }
            }

            if (m < 2)
            {
                return new SectorFlags(noSame, true, true, true);
            }

            bool alternation = true;
            for (int k = 0; k < m2 && alternation; k++)
            {
                if (entries[k].IsOut == entries[(k + 1) % m2].IsOut)
                {
                    alternation = false;
                }
            }

            bool laminar = IsLaminar(st, m);
            bool strict = Policy.SectorCriterion(entries);
            if (offer)
            {
                if (!laminar)
                {
                    MinInterleavePair(st, m, out int ea, out int eb);
                    Offer(EdgePair(ScanViolationKind.Interleave, _current, ea, eb, gi));
                }

                if (!strict)
                {
                    TwoSmallestEdges(entries, out int ea, out int eb);
                    Offer(EdgePair(ScanViolationKind.PolicySector, _current, ea, eb, gi));
                }

                if (!alternation)
                {
                    Offer(AlternationViolation(entries, gi));
                }
            }

            return new SectorFlags(noSame, alternation, laminar, strict);
        }

        /// <summary>交替失败：取方向表中第一处出入不交替的相邻对的两个副本，各报两条边共 4 条；第一副本为（环号，边号）较小者，副本内两条边按（环号，边号）升序。</summary>
        private readonly ScanViolation AlternationViolation(Span<DirEntry> entries, int gi)
        {
            int m2 = entries.Length;
            int k = 0;
            while (k < m2 && entries[k].IsOut != entries[(k + 1) % m2].IsOut)
            {
                k++;
            }

            int ca = entries[k].Vertex;
            int cb = entries[(k + 1) % m2].Vertex;
            int a1 = Math.Min(_prev[ca], ca);
            int a2 = Math.Max(_prev[ca], ca);
            int b1 = Math.Min(_prev[cb], cb);
            int b2 = Math.Max(_prev[cb], cb);
            if (b1 < a1)
            {
                (a1, a2, b1, b2) = (b1, b2, a1, a2);
            }

            return new ScanViolation(ScanViolationKind.Alternation, _current, EdgeElement(_ws, a1), EdgeElement(_ws, a2))
            {
                C = EdgeElement(_ws, b1),
                D = EdgeElement(_ws, b2),
                IdA = a1,
                IdB = b1,
                Group = gi,
            };
        }

        /// <summary>Laminar：各环副本的方向对在循环角序中两两不交错（栈检查，O(m)）。</summary>
        private readonly bool IsLaminar(int st, int m)
        {
            ScanBuffers ws = _ws;
            int m2 = 2 * m;
            Span<DirEntry> entries = ws.Dirs.AsSpan(2 * st, m2);
            int[] stack = ws.Stack;
            int top = 0;
            for (int k = 0; k < m2; k++)
            {
                int c = entries[k].Vertex;
                int other = ws.DirPos[(2 * c) + (entries[k].IsOut ? 0 : 1)];
                if (other > k)
                {
                    stack[top++] = c;
                }
                else if (top > 0 && stack[top - 1] == c)
                {
                    top--;
                }
                else
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>交错的副本对中，各取一条边、按全序最小的一对（出错路径，O(m²)）。</summary>
        private readonly void MinInterleavePair(int st, int m, out int ea, out int eb)
        {
            ScanBuffers ws = _ws;
            int m2 = 2 * m;
            ea = -1;
            eb = -1;
            for (int i = 0; i < m; i++)
            {
                int a = ws.Ev[st + i];
                int a0 = ws.DirPos[2 * a];
                int a1 = ws.DirPos[(2 * a) + 1];
                for (int j = i + 1; j < m; j++)
                {
                    int b = ws.Ev[st + j];
                    bool b0 = InOpenArc(ws.DirPos[2 * b], a0, a1, m2);
                    bool b1 = InOpenArc(ws.DirPos[(2 * b) + 1], a0, a1, m2);
                    if (b0 == b1)
                    {
                        continue;
                    }

                    // 全局边号与（环，边）同序（各环依次拼接），所以直接比较全局号。
                    int x = Math.Min(_prev[a], a);
                    int y = Math.Min(_prev[b], b);
                    int lo = Math.Min(x, y);
                    int hi = Math.Max(x, y);
                    if (ea < 0 || lo < ea || (lo == ea && hi < eb))
                    {
                        ea = lo;
                        eb = hi;
                    }
                }
            }
        }

        private static void TwoSmallestEdges(ReadOnlySpan<DirEntry> entries, out int ea, out int eb)
        {
            ea = int.MaxValue;
            eb = int.MaxValue;
            foreach (DirEntry d in entries)
            {
                int e = d.Edge;
                if (e < ea)
                {
                    eb = ea;
                    ea = e;
                }
                else if (e != ea && e < eb)
                {
                    eb = e;
                }
            }
        }

        private readonly ScanViolation EdgePair(ScanViolationKind kind, ScanPoint at, int e, int f, int gi)
        {
            int lo = Math.Min(e, f);
            int hi = Math.Max(e, f);
            return new ScanViolation(kind, at, EdgeElement(_ws, lo), EdgeElement(_ws, hi)) { IdA = lo, IdB = hi, SameRing = _ring[lo] == _ring[hi], Group = gi };
        }

        private readonly int PickCopy(ReadOnlySpan<int> copies, int f)
        {
            foreach (int c in copies)
            {
                if (_ring[c] != _ring[f])
                {
                    return c;
                }
            }

            return copies[0];
        }

        /// <summary>两条边向上方向的斜率 dx/dy 比较。水平边以西端为下端点，斜率为 +∞，同一 x 上排在上行块最东端。</summary>
        private readonly int SlopeCompare(int a, int b)
        {
            Point2 la = Low(a);
            Point2 ha = Up(a);
            Point2 lb = Low(b);
            Point2 hb = Up(b);
            long dya = ha.Y - la.Y;
            long dyb = hb.Y - lb.Y;
            if (dya == 0 || dyb == 0)
            {
                return (dya == 0).CompareTo(dyb == 0);
            }

            return Numerics.WideProduct.CompareProducts((Int128)ha.X - la.X, dyb, (Int128)hb.X - lb.X, dya);
        }

        /// <summary>在 x 相同（都含 p）的边之间的规范状态序：斜率，再（环，边）（边号即全局序号）。</summary>
        private readonly int KeyCompare(int a, int b)
        {
            int c = SlopeCompare(a, b);
            return c != 0 ? c : a.CompareTo(b);
        }

        public readonly int CompareAbove(int a, int b) => KeyCompare(a, b);

        public void Pair(int a, int b) => CheckPair(a, b);

        private readonly Point2 Up(int e)
        {
            Point2 a = _pts[e];
            Point2 b = _pts[_next[e]];
            return PointKeyLess(a, b) ? b : a;
        }

        private readonly Point2 Low(int e)
        {
            Point2 a = _pts[e];
            Point2 b = _pts[_next[e]];
            return PointKeyLess(a, b) ? a : b;
        }

        private void OfferOverlap(int e1, int e2, int gi)
        {
            ScanViolation v = OverlapViolation(e1, e2);
            Offer(v with { Group = gi });
        }

        /// <summary>两条共线重叠边的违例：起点为两条边下端点中较高者；两边都在起点开始时为 AtGroup。</summary>
        private readonly ScanViolation OverlapViolation(int e1, int e2)
        {
            Point2 la = Low(e1);
            Point2 lb = Low(e2);
            Point2 start = PointKeyLess(la, lb) ? lb : la;
            bool atGroup = la == lb;
            ScanViolation v = EdgePair(ScanViolationKind.Overlap, ScanPoint.Of(start), e1, e2, -1);
            return v with { Subtype = atGroup ? ScanOverlapSubtype.AtGroup : ScanOverlapSubtype.Interior };
        }

        private void CheckPair(int e1, int e2)
        {
            Point2 a0 = _pts[e1];
            Point2 a1 = _pts[_next[e1]];
            Point2 b0 = _pts[e2];
            Point2 b1 = _pts[_next[e2]];
            switch (Predicates.ClassifySegments(a0, a1, b0, b1))
            {
                case SegmentRelation.Disjoint:
                    return;
                case SegmentRelation.Touch:
                    if (a0 == b0 || a0 == b1 || a1 == b0 || a1 == b1)
                    {
                        return;
                    }

                    if (OnSegment(b0, b1, a0))
                    {
                        OfferTContact(e2, e1, a0);
                    }
                    else if (OnSegment(b0, b1, a1))
                    {
                        OfferTContact(e2, _next[e1], a1);
                    }
                    else if (OnSegment(a0, a1, b0))
                    {
                        OfferTContact(e1, e2, b0);
                    }
                    else
                    {
                        OfferTContact(e1, _next[e2], b1);
                    }

                    return;
                case SegmentRelation.ProperCross:
                    Offer(EdgePair(ScanViolationKind.Crossing, ScanPoint.Crossing(a0, a1, b0, b1), e1, e2, -1));
                    return;
                default:
                    Offer(OverlapViolation(e1, e2));
                    return;
            }
        }

        private void OfferTContact(int edge, int vertex, Point2 at)
        {
            int v = BestCopyAt(at, edge, vertex);
            Offer(new ScanViolation(ScanViolationKind.TContact, ScanPoint.Of(at), EdgeElement(_ws, edge), VertexElement(_ws, v)) { IdA = edge, IdB = v, SameRing = _ring[edge] == _ring[v] });
        }

        /// <summary>T 形接触的顶点：点 at 处的全部副本中，与该边不同环者优先，再取（环，顶点）最小者。fallback 为已知在 at 处的一个副本。</summary>
        private readonly int BestCopyAt(Point2 at, int edge, int fallback)
        {
            int g = FindGroup(ScanPoint.Of(at));
            if (g < 0)
            {
                return fallback;
            }

            int st = _ws.GroupStart[g];
            return PickCopy(_ws.Ev.AsSpan(st, _ws.GroupStart[g + 1] - st), edge);
        }

        /// <summary>停止后的收集：全部闭线段含 q* 的边两两精确分类；q* 是顶点时加上该组的组内与扇区结论；按全序取最小。出错路径，O(n + m²)。found 为扫描检出的那一处（条件类时原样参与比较）。</summary>
        public ScanViolation Collect(ScanViolation found)
        {
            ScanBuffers ws = _ws;
            ScanPoint q = found.Point;
            ScanViolation best = found;
            static void Add(ref ScanViolation b, in ScanViolation v)
            {
                if (ScanViolation.Compare(v, b) < 0)
                {
                    b = v;
                }
            }

            int group = FindGroup(q);
            if (group >= 0)
            {
                int st = ws.GroupStart[group];
                int m = ws.GroupStart[group + 1] - st;
                for (int i = st + 1; i < st + m; i++)
                {
                    int a = ws.Ev[i - 1];
                    int b = ws.Ev[i];
                    if (_ring[a] == _ring[b])
                    {
                        Add(ref best, new ScanViolation(ScanViolationKind.DuplicateVertex, q, VertexElement(ws, a), VertexElement(ws, b)) { IdA = a, IdB = b, SameRing = true, Group = group });
                    }
                }

                // 该组的扇区结论（方向表在处理该组时已写入）。
                if (m >= 2 && ScanPoint.CompareEventOrder(GroupPoint(group), _current) <= 0)
                {
                    Span<DirEntry> entries = ws.Dirs.AsSpan(2 * st, 2 * m);
                    ScanPoint saved = _current;
                    ScanViolation savedEvent = _eventBest;
                    _current = q;
                    _eventBest = default;
                    AnalyzeSectors(group, offer: true);
                    if (!_eventBest.IsNone)
                    {
                        Add(ref best, _eventBest);
                    }

                    _eventBest = savedEvent;
                    _current = saved;
                    _ = entries;
                }
            }

            int cnt = 0;
            for (int e = 0; e < _n; e++)
            {
                if (OnClosedSegment(_pts[e], _pts[_next[e]], q))
                {
                    ws.EdgeBuf[cnt++] = e;
                }
            }

            for (int i = 0; i < cnt; i++)
            {
                int e = ws.EdgeBuf[i];
                bool eEnd = IsPoint(q, _pts[e]) || IsPoint(q, _pts[_next[e]]);
                for (int j = i + 1; j < cnt; j++)
                {
                    int f = ws.EdgeBuf[j];
                    bool fEnd = IsPoint(q, _pts[f]) || IsPoint(q, _pts[_next[f]]);
                    SegmentRelation rel = Predicates.ClassifySegments(_pts[e], _pts[_next[e]], _pts[f], _pts[_next[f]]);
                    if (rel == SegmentRelation.CollinearOverlap)
                    {
                        ScanViolation v = OverlapViolation(e, f);
                        if (ScanPoint.CompareEventOrder(v.Point, q) == 0)
                        {
                            Add(ref best, v with { Group = group, EventPoint = found.EventPoint });
                        }
                    }
                    else if (rel == SegmentRelation.ProperCross)
                    {
                        Add(ref best, EdgePair(ScanViolationKind.Crossing, q, e, f, -1));
                    }
                    else if (eEnd != fEnd)
                    {
                        int edge = eEnd ? f : e;
                        int owner = eEnd ? e : f;
                        int v0 = IsPoint(q, _pts[owner]) ? owner : _next[owner];
                        int v = BestCopyAt(_pts[v0], edge, v0);
                        Add(ref best, new ScanViolation(ScanViolationKind.TContact, q, EdgeElement(ws, edge), VertexElement(ws, v)) { IdA = edge, IdB = v, SameRing = _ring[edge] == _ring[v], Group = group });
                    }
                }
            }

            return best;
        }

        private readonly int FindGroup(ScanPoint q)
        {
            if (!q.IsVertex)
            {
                return -1;
            }

            var p = new Point2((long)q.X, (long)q.Y);
            int lo = 0;
            int hi = GroupCount - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                Point2 g = _pts[_ws.Ev[_ws.GroupStart[mid]]];
                if (g == p)
                {
                    return mid;
                }

                if (PointKeyLess(g, p))
                {
                    lo = mid + 1;
                }
                else
                {
                    hi = mid - 1;
                }
            }

            return -1;
        }

        private static bool OnSegment(Point2 a, Point2 b, Point2 p) =>
            Predicates.Orient(a, b, p) == 0
            && p.X >= Math.Min(a.X, b.X) && p.X <= Math.Max(a.X, b.X)
            && p.Y >= Math.Min(a.Y, b.Y) && p.Y <= Math.Max(a.Y, b.Y);
    }

    private readonly struct EventComparer(Point2[] pts) : IComparer<int>
    {
        private readonly Point2[] _pts = pts;

        public int Compare(int x, int y)
        {
            Point2 a = _pts[x];
            Point2 b = _pts[y];
            if (a.Y != b.Y)
            {
                return a.Y < b.Y ? -1 : 1;
            }

            if (a.X != b.X)
            {
                return a.X < b.X ? -1 : 1;
            }

            return x.CompareTo(y);
        }
    }

    private readonly struct DirComparer : IComparer<DirEntry>
    {
        public int Compare(DirEntry x, DirEntry y) => DirectionOrder.Compare(x.Direction, y.Direction);
    }

    private readonly struct EdgeSign(Point2[] pts, int[] next, Point2 p) : IEdgeSign
    {
        private readonly Point2[] _pts = pts;
        private readonly int[] _next = next;
        private readonly Point2 _p = p;

        public int Sign(int edge)
        {
            Point2 a = _pts[edge];
            Point2 b = _pts[_next[edge]];
            return PointKeyLess(a, b) ? Predicates.Orient(a, b, _p) : Predicates.Orient(b, a, _p);
        }
    }
}
