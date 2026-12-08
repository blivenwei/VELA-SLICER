using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo.Scan;

namespace SlicerNet.Core.Geo.Triangulation;

internal enum CoreMode
{
    Full = 0,
    RecheckRing = 1,
}

/// <summary>
/// T0～T5 的骨架。T2～T3 第 0～4 步由共用扫描组件完成（<see cref="SimpleRegionScanner"/>）；第 5 步在扩展点中完成。
/// 状态结构由泛型参数决定：两种实现满足同一契约，其余代码只有一份。
/// </summary>
internal static class TriangulationCore
{
    internal const int CancelCheckInterval = SimpleRegionScanner.CancelCheckInterval;

    internal static TriangulationResult Run<TStatus>(
        ReadOnlySpan<Point2> vertices,
        ReadOnlySpan<int> callerOffsets,
        ReadOnlySpan<int> callerLengths,
        ReadOnlySpan<int> rings,
        TriangulationWorkspace ws,
        Span<Triangle> output,
        CoreMode mode,
        CancellationToken ct)
        where TStatus : struct, IStatusSequence
    {
        int r = rings.Length;
        int n = 0;
        for (int i = 0; i < r; i++)
        {
            n += callerLengths[rings[i]];
        }

        ws.Ensure(n, r);
        var run = new Runner(ws, n, r, vertices.Length);
        if (mode == CoreMode.Full)
        {
            if (run.T0(vertices, callerOffsets, callerLengths, rings) is { } e0)
            {
                return TriangulationResult.Fail(e0);
            }

            // T0 通过后各环 ≥ 3 个顶点，T_max = n + 2h − 2 ≤ 5n/3，不溢出。
            if (output.Length < n + (2 * (r - 1)) - 2)
            {
                throw new ArgumentException("output is shorter than MaxTriangleCount(ringLengths)", nameof(output));
            }
        }
        else
        {
            run.ComputeSigns(vertices, callerOffsets, callerLengths, rings);
        }

        run.T1(vertices, callerOffsets, callerLengths, rings);
        ws.Diagonals = 0;
        ws.DecompositionInvalid = false;

        // TRI 配置：T1 规范化后的环；外环 + 孔；分量号全 0。
        var input = new ScanInput(ws.CanonPts.AsSpan(0, n), ws.RankLen.AsSpan(0, r), ws.RankRole.AsSpan(0, r), ws.RankComponent.AsSpan(0, r));
        Span<sbyte> orientation = ws.RankOrientation.AsSpan(0, r);
        ScanWorkspace<TriEdgePayload> scan = ws.Scan;
        ScanResult outcome;
        if (mode == CoreMode.Full)
        {
            var sink = new TriSink(ws);
            outcome = SimpleRegionScanner.Scan<TStatus, TriPolicy, TriSink, TriEdgePayload>(input, ref scan, ref sink, orientation, ct);
        }
        else
        {
            // 逐环复查：NoSink、推迟条件类、卷绕关。
            var sink = default(NoSink<TriEdgePayload>);
            outcome = SimpleRegionScanner.Scan<TStatus, TriRecheckPolicy, NoSink<TriEdgePayload>, TriEdgePayload>(input, ref scan, ref sink, orientation, ct);
        }

        if (outcome.Status == ScanStatus.Internal)
        {
            return TriangulationResult.Fail(run.Internal(TriDetail.InternalT3RunMismatch));
        }

        ScanViolation defect = outcome.Violation;
        if (!defect.IsNone && !(mode == CoreMode.RecheckRing && defect.IsConditional))
        {
            // 先映射：逐环复查会复用工作区，覆盖本次的规范编号。
            TriangulationError e = run.Map(defect);
            bool betweenRings = defect.Kind is ScanViolationKind.Interleave or ScanViolationKind.PolicySector or ScanViolationKind.Alternation or ScanViolationKind.Winding
                || (defect.Kind is ScanViolationKind.TContact or ScanViolationKind.Crossing or ScanViolationKind.Overlap && !defect.SameRing);
            if (mode == CoreMode.Full && betweenRings)
            {
                bool windingTwo = defect.Kind == ScanViolationKind.Winding && defect.WindingValue > 1;

                // 出错路径：按调用方环号逐环复查环自身的简单性。
                Span<int> one = stackalloc int[1];
                for (int ring = 0; ring < callerLengths.Length; ring++)
                {
                    one[0] = ring;
                    TriangulationResult rr = Run<TStatus>(vertices, callerOffsets, callerLengths, one, ws, [], CoreMode.RecheckRing, ct);
                    if (!rr.IsOk && rr.Error.Code == GeoErrorCode.Tri05)
                    {
                        return rr;
                    }
                }

                // 各环都简单：单环输入不可能有 TRI-06～08，卷绕数 2 不可能出现。
                if (callerLengths.Length == 1)
                {
                    return TriangulationResult.Fail(run.Internal(TriDetail.InternalSingleRingCategory));
                }

                if (windingTwo)
                {
                    return TriangulationResult.Fail(run.Internal(TriDetail.InternalT3WindingInconsistent));
                }
            }

            return TriangulationResult.Fail(e);
        }

        if (mode == CoreMode.RecheckRing)
        {
            return TriangulationResult.Success(0);
        }

        if (ws.DecompositionInvalid)
        {
            return TriangulationResult.Fail(run.Internal(TriDetail.InternalT3DecompositionInconsistent));
        }

        if (run.Faces(ct) is { } f4)
        {
            return TriangulationResult.Fail(f4);
        }

        return run.T5(output);
    }

    /// <summary>TRI 的扫描策略：FirstDetected、不推迟、只开卷绕；扇区判据为严格判据（楔形包含）。</summary>
    private readonly struct TriPolicy : IScanPolicy
    {
        public StopRule Stop => StopRule.FirstDetected;

        public bool DeferConditional => false;

        public bool CheckOrientation => false;

        public bool CheckNesting => false;

        public bool CheckWinding => true;

        public bool SectorCriterion(ReadOnlySpan<DirEntry> entries) => SimpleRegionScanner.StrictFail(entries, out _, out _) < 0;
    }

    /// <summary>逐环复查的策略：推迟条件类、卷绕关。</summary>
    private readonly struct TriRecheckPolicy : IScanPolicy
    {
        public StopRule Stop => StopRule.FirstDetected;

        public bool DeferConditional => true;

        public bool CheckOrientation => false;

        public bool CheckNesting => false;

        public bool CheckWinding => false;

        public bool SectorCriterion(ReadOnlySpan<DirEntry> entries) => SimpleRegionScanner.StrictFail(entries, out _, out _) < 0;
    }

    private readonly struct TriSink(TriangulationWorkspace ws) : IScanSink<TriEdgePayload>
    {
        private readonly TriangulationWorkspace _ws = ws;

        public void Sector(in GroupView group, ReadOnlySpan<DirEntry> directions, SectorFlags flags)
        {
        }

        /// <summary>d_out(a) 之后紧接 d_in(b) 的扇区成为扇区顶点 b，出边为 a 的出边。</summary>
        public void Rewire(in GroupView group, ref ScanWorkspace<TriEdgePayload> ws)
        {
            ReadOnlySpan<DirEntry> entries = group.Directions;
            int m2 = entries.Length;
            if (m2 < 4)
            {
                return;
            }

            for (int k = 0; k < m2; k++)
            {
                if (entries[k].IsOut)
                {
                    int a = entries[k].Vertex;
                    int b = entries[(k + 1) % m2].Vertex;
                    _ws.OutTail[a] = b;
                    _ws.SectorOut[b] = a;
                }
            }
        }

        public void AfterEvent(in EventView ev, Span<TriEdgePayload> payload)
        {
            if (_ws.DecompositionInvalid)
            {
                return;
            }

            ReadOnlySpan<DirEntry> entries = ev.Directions;
            int m2 = entries.Length;
            int eL = ev.WestEdge;
            for (int k = 0; k < m2; k++)
            {
                if (!entries[k].IsOut)
                {
                    continue;
                }

                DirEntry outEntry = entries[k];
                DirEntry inEntry = entries[(k + 1) % m2];
                int v = inEntry.Vertex;
                int outEdge = outEntry.Edge;
                int inEdge = inEntry.Edge;
                int hOut = DirectionOrder.Half(outEntry.Direction);
                int hIn = DirectionOrder.Half(inEntry.Direction);
                bool wrap = k == m2 - 1;
                if (hOut == 0 && hIn == 0)
                {
                    if (!wrap)
                    {
                        payload[inEdge] = TriEdgePayload.Of(v, false); // 起点
                    }
                    else
                    {
                        // 分裂
                        if (eL < 0 || !payload[eL].HasHelper)
                        {
                            _ws.DecompositionInvalid = true;
                            return;
                        }

                        AddDiagonal(v, payload[eL].Helper);
                        payload[eL] = TriEdgePayload.Of(v, false);
                        payload[inEdge] = TriEdgePayload.Of(v, false);
                    }
                }
                else if (hOut == 1 && hIn == 1)
                {
                    MergeHelperDiagonal(payload, outEdge, v); // 终点；合并的东侧
                    if (wrap)
                    {
                        if (eL < 0)
                        {
                            _ws.DecompositionInvalid = true;
                            return;
                        }

                        MergeHelperDiagonal(payload, eL, v);
                        payload[eL] = TriEdgePayload.Of(v, true);
                    }
                }
                else if (hOut == 0)
                {
                    // 西侧普通
                    if (eL < 0)
                    {
                        _ws.DecompositionInvalid = true;
                        return;
                    }

                    MergeHelperDiagonal(payload, eL, v);
                    payload[eL] = TriEdgePayload.Of(v, false);
                }
                else
                {
                    // 东侧普通
                    MergeHelperDiagonal(payload, outEdge, v);
                    payload[inEdge] = TriEdgePayload.Of(v, false);
                }
            }
        }

        private void MergeHelperDiagonal(Span<TriEdgePayload> payload, int edge, int v)
        {
            TriEdgePayload h = payload[edge];
            if (!h.HasHelper)
            {
                _ws.DecompositionInvalid = true;
                return;
            }

            if (h.Merge)
            {
                AddDiagonal(v, h.Helper);
            }
        }

        private void AddDiagonal(int a, int b)
        {
            if (_ws.Diagonals >= _ws.DiagA.Length || _ws.Scan.Pts[a] == _ws.Scan.Pts[b])
            {
                _ws.DecompositionInvalid = true;
                return;
            }

            _ws.DiagA[_ws.Diagonals] = a;
            _ws.DiagB[_ws.Diagonals] = b;
            _ws.Diagonals++;
        }
    }

    private struct Runner
    {
        private readonly TriangulationWorkspace _ws;
        private readonly ScanWorkspace<TriEdgePayload> _scan;
        private readonly int _n;
        private readonly int _r;
        private readonly int _totalN;
        private readonly Point2[] _pts;
        private readonly int[] _next;
        private readonly int[] _prev;
        private readonly int[] _rank;
        private int _triangles;

        public Runner(TriangulationWorkspace ws, int n, int r, int totalN)
        {
            _ws = ws;
            _scan = ws.Scan;
            _n = n;
            _r = r;
            _totalN = totalN;
            _pts = _scan.Pts;
            _next = _scan.Next;
            _prev = _scan.Prev;
            _rank = _scan.RingOf;
            _triangles = 0;
        }

        // ---------------------------------------------------------------- T0
        public readonly TriangulationError? T0(ReadOnlySpan<Point2> v, ReadOnlySpan<int> off, ReadOnlySpan<int> len, ReadOnlySpan<int> rings)
        {
            for (int i = 0; i < _r; i++)
            {
                if (len[rings[i]] < 3)
                {
                    return new TriangulationError(GeoErrorCode.Tri01, TriDetail.Tri01TooFewVertices, TriLocation.OfRing(rings[i]), default);
                }
            }

            for (int i = 0; i < _r; i++)
            {
                int ring = rings[i];
                for (int k = 0; k < len[ring]; k++)
                {
                    if (!CoordinateDomain.Contains(v[off[ring] + k]))
                    {
                        return new TriangulationError(GeoErrorCode.Tri02, TriDetail.Tri02OutOfDomain, TriLocation.OfVertex(ring, k), default);
                    }
                }
            }

            for (int i = 0; i < _r; i++)
            {
                int ring = rings[i];
                int l = len[ring];
                for (int k = 0; k < l; k++)
                {
                    if (v[off[ring] + k] == v[off[ring] + ((k + 1) % l)])
                    {
                        return new TriangulationError(GeoErrorCode.Tri03, TriDetail.Tri03RepeatedVertex, TriLocation.OfVertex(ring, k), default);
                    }
                }
            }

            ComputeSigns(v, off, len, rings);
            for (int i = 0; i < _r; i++)
            {
                if (_ws.RingSign[i] == 0)
                {
                    return new TriangulationError(GeoErrorCode.Tri04, TriDetail.Tri04ZeroArea, TriLocation.OfRing(rings[i]), default);
                }
            }

            return null;
        }

        public readonly void ComputeSigns(ReadOnlySpan<Point2> v, ReadOnlySpan<int> off, ReadOnlySpan<int> len, ReadOnlySpan<int> rings)
        {
            for (int i = 0; i < _r; i++)
            {
                int ring = rings[i];
                _ws.RingSign[i] = Predicates.Orientation(v.Slice(off[ring], len[ring]));
            }
        }

        // ---------------------------------------------------------------- T1
        public readonly void T1(ReadOnlySpan<Point2> v, ReadOnlySpan<int> off, ReadOnlySpan<int> len, ReadOnlySpan<int> rings)
        {
            TriangulationWorkspace ws = _ws;
            for (int i = 0; i < _r; i++)
            {
                int ring = rings[i];
                int o = off[ring];
                int l = len[ring];
                int st = 0;
                for (int k = 1; k < l; k++)
                {
                    if (v[o + k].CompareTo(v[o + st]) < 0)
                    {
                        st = k;
                    }
                }

                bool forward = i == 0 ? ws.RingSign[i] > 0 : ws.RingSign[i] < 0;
                ws.RingStart[i] = st;
                ws.RingForward[i] = forward;
                ws.RingOff[i] = o;
                ws.RingLen[i] = l;
                ws.HoleFirst[i] = v[o + st];
                ws.HoleSecond[i] = v[o + (forward ? (st + 1) % l : (st - 1 + l) % l)];
            }

            // 孔序：（规范第 0 个顶点，规范第 1 个顶点）的字典序，仍并列时按调用方环号。
            int h = _r - 1;
            Span<int> holes = ws.HoleOrder.AsSpan(0, h);
            for (int i = 0; i < h; i++)
            {
                holes[i] = i + 1;
            }

            var hc = new HoleComparer(ws.HoleFirst, ws.HoleSecond);
            StableSort.Sort(holes, ws.HoleScratch.AsSpan(0, h), ref hc);

            int c = 0;
            for (int rank = 0; rank < _r; rank++)
            {
                int local = rank == 0 ? 0 : holes[rank - 1];
                ws.RankToRing[rank] = local;
                ws.RankOff[rank] = c;
                int o = ws.RingOff[local];
                int l = ws.RingLen[local];
                int st = ws.RingStart[local];
                bool fwd = ws.RingForward[local];
                ws.RankLen[rank] = l;
                ws.RankRole[rank] = rank == 0 ? ScanRingRole.Outer : ScanRingRole.Hole;
                ws.RankComponent[rank] = 0;
                for (int k = 0; k < l; k++)
                {
                    int idx = fwd ? (st + k) % l : (st - k + l) % l;
                    ws.CanonPts[c + k] = v[o + idx];
                    ws.CallerRing[c + k] = rings[local];
                    ws.CallerVertex[c + k] = idx;
                    ws.OutTail[c + k] = c + k;
                    ws.SectorOut[c + k] = c + k;
                }

                c += l;
            }

            ws.RankOff[_r] = c;
        }

        // ---- 缺陷 → TRI 类别 ----
        public readonly TriangulationError Map(ScanViolation d)
        {
            switch (d.Kind)
            {
                case ScanViolationKind.DuplicateVertex:
                    return DuplicateError(d.IdA, d.IdB);
                case ScanViolationKind.Overlap:
                    if (d.SameRing)
                    {
                        return Adjacent(d.IdA, d.IdB)
                            ? FoldError(_next[d.IdA] == d.IdB ? d.IdB : d.IdA)
                            : TriangulationError.Pair(GeoErrorCode.Tri05, TriDetail.Tri05Intersection, EdgeLoc(d.IdA), EdgeLoc(d.IdB));
                    }

                    return TriangulationError.Pair(GeoErrorCode.Tri07, TriDetail.Tri07Overlap, EdgeLoc(d.IdA), EdgeLoc(d.IdB));
                case ScanViolationKind.Crossing:
                    return d.SameRing
                        ? TriangulationError.Pair(GeoErrorCode.Tri05, TriDetail.Tri05Intersection, EdgeLoc(d.IdA), EdgeLoc(d.IdB))
                        : TriangulationError.Pair(GeoErrorCode.Tri07, TriDetail.Tri07Crossing, EdgeLoc(d.IdA), EdgeLoc(d.IdB));
                case ScanViolationKind.TContact:
                    {
                        // 元素次序为（边，顶点）。
                        int f = d.IdA;
                        int c = d.IdB;
                        if (d.SameRing)
                        {
                            // 顶点 c 落在同环边 f 的开内部：取 c 的一条与 f 不相邻的边。
                            int g = Adjacent(c, f) ? _prev[c] : c;
                            return TriangulationError.Pair(GeoErrorCode.Tri05, TriDetail.Tri05Intersection, EdgeLoc(g), EdgeLoc(f));
                        }

                        return new TriangulationError(GeoErrorCode.Tri06, TriDetail.Tri06VertexOnEdge, VertexLoc(c), EdgeLoc(f));
                    }

                case ScanViolationKind.Interleave:
                    return TriangulationError.Pair(GeoErrorCode.Tri07, TriDetail.Tri07Interleave, EdgeLoc(d.IdA), EdgeLoc(d.IdB));
                case ScanViolationKind.PolicySector:
                case ScanViolationKind.Alternation:
                    {
                        int j = SimpleRegionScanner.StrictFail(SimpleRegionScanner.Directions(_scan, d.Group), out int other, out StrictFailKind kind);
                        if (j < 0)
                        {
                            return Internal(TriDetail.InternalT3RunMismatch);
                        }

                        return kind == StrictFailKind.Interleave
                            ? TriangulationError.Pair(GeoErrorCode.Tri07, TriDetail.Tri07Interleave, EdgeLoc(d.IdA), EdgeLoc(d.IdB))
                            : ContainmentError(j, other);
                    }

                case ScanViolationKind.Winding:
                    return WindingError(d);
                default:
                    return Internal(TriDetail.InternalT3RunMismatch);
            }
        }

        private readonly bool Adjacent(int e, int f) => e == f || _next[e] == f || _next[f] == e;

        /// <summary>同环重复坐标：报以这两个顶点为起点的两条边（不相邻，否则为 TRI-03）。</summary>
        private readonly TriangulationError DuplicateError(int ca, int cb)
        {
            int ring = _ws.CallerRing[ca];
            return TriangulationError.Pair(GeoErrorCode.Tri05, TriDetail.Tri05DuplicateVertex, TriLocation.OfEdge(ring, _ws.CallerVertex[ca]), TriLocation.OfEdge(ring, _ws.CallerVertex[cb]));
        }

        private readonly TriangulationError ContainmentError(int j, int j2)
        {
            TriLocation rj = TriLocation.OfRing(_ws.CallerRing[j]);
            TriLocation rj2 = TriLocation.OfRing(_ws.CallerRing[j2]);
            if (_rank[j] == 0)
            {
                return new TriangulationError(GeoErrorCode.Tri08, TriDetail.Tri08SectorContainment, rj2, rj);
            }

            if (_rank[j2] == 0)
            {
                return new TriangulationError(GeoErrorCode.Tri08, TriDetail.Tri08SectorContainment, rj, rj2);
            }

            return TriangulationError.Pair(GeoErrorCode.Tri08, TriDetail.Tri08SectorContainment, rj, rj2);
        }

        /// <summary>
        /// 卷绕越界：元素为越界边所在的环与其西侧紧邻边所在的环（扫描器编号即规范环序号）。
        /// 越界边所在的环若是孔则它为"孔"，否则西邻环为"孔"；另一方为另一个环，没有时为外环。无法确定时为内部错误。
        /// </summary>
        private readonly TriangulationError WindingError(ScanViolation d)
        {
            int own = d.A.Ring;
            int west = d.B.IsNone ? -1 : d.B.Ring;
            int hole;
            int other;
            if (own > 0)
            {
                hole = own;
                other = west >= 0 && west != own ? west : 0;
            }
            else if (west > 0)
            {
                hole = west;
                other = 0;
            }
            else
            {
                return Internal(TriDetail.InternalT3WindingInconsistent);
            }

            TriLocation h = TriLocation.OfRing(_ws.CallerRing[_ws.RankOff[hole]]);
            TriLocation o = TriLocation.OfRing(_ws.CallerRing[_ws.RankOff[other]]);
            return other == 0
                ? new TriangulationError(GeoErrorCode.Tri08, TriDetail.Tri08Winding, h, o)
                : TriangulationError.Pair(GeoErrorCode.Tri08, TriDetail.Tri08Winding, h, o);
        }

        /// <summary>折返：报两条不相邻、确有公共点的边。</summary>
        private readonly TriangulationError FoldError(int c)
        {
            int pu = _prev[c];
            int pw = _next[c];
            int cmp = Predicates.CompareAlongLine(_pts[c], _pts[pu], _pts[pu], _pts[pw]);
            TriLocation a;
            TriLocation b;
            if (cmp < 0)
            {
                a = EdgeLoc(_prev[pu]);
                b = EdgeLoc(c);
            }
            else
            {
                a = EdgeLoc(pu);
                b = EdgeLoc(pw);
            }

            return TriangulationError.Pair(GeoErrorCode.Tri05, TriDetail.Tri05Fold, a, b);
        }

        // ---- 建面与 T4 ----
        public TriangulationError? Faces(CancellationToken ct)
        {
            TriangulationWorkspace ws = _ws;
            int n = _n;
#if DEBUG
            if (ws.FaultDropDiagonal >= 0 && ws.FaultDropDiagonal < ws.Diagonals)
            {
                int k = ws.FaultDropDiagonal;
                ws.DiagA[k] = ws.DiagA[ws.Diagonals - 1];
                ws.DiagB[k] = ws.DiagB[ws.Diagonals - 1];
                ws.Diagonals--;
            }

            if (ws.FaultRedirectDiagonal >= 0 && ws.FaultRedirectDiagonal < ws.Diagonals)
            {
                int k = ws.FaultRedirectDiagonal;
                ws.DiagB[k] = _next[ws.SectorOut[ws.DiagA[k]]];
            }
#endif
            int d = ws.Diagonals;
            int heCount = (2 * n) + (2 * d);
            for (int v = 0; v < n; v++)
            {
                int to = _next[ws.SectorOut[v]];
                ws.HeFrom[2 * v] = v;
                ws.HeTo[2 * v] = to;
                ws.HeFrom[(2 * v) + 1] = to;
                ws.HeTo[(2 * v) + 1] = v;
                ws.VFill[v] = 2;
            }

            for (int i = 0; i < d; i++)
            {
                int a = ws.DiagA[i];
                int b = ws.DiagB[i];
                int he = (2 * n) + (2 * i);
                ws.HeFrom[he] = a;
                ws.HeTo[he] = b;
                ws.HeFrom[he + 1] = b;
                ws.HeTo[he + 1] = a;
                ws.VFill[a]++;
                ws.VFill[b]++;
            }

            int acc = 0;
            for (int v = 0; v < n; v++)
            {
                ws.VStart[v] = acc;
                acc += ws.VFill[v];
                ws.VFill[v] = ws.VStart[v] + 1; // 槽 0 留给出边界
            }

            ws.VStart[n] = acc;
            for (int v = 0; v < n; v++)
            {
                ws.VSlots[ws.VStart[v]] = 2 * v;
                int inTail = ws.OutTail[_prev[v]];
                ws.VSlots[ws.VStart[v + 1] - 1] = (2 * inTail) + 1;
            }

            for (int i = 0; i < d; i++)
            {
                int he = (2 * n) + (2 * i);
                ws.VSlots[ws.VFill[ws.DiagA[i]]++] = he;
                ws.VSlots[ws.VFill[ws.DiagB[i]]++] = he + 1;
            }

            for (int v = 0; v < n; v++)
            {
                int s = ws.VStart[v];
                int e = ws.VStart[v + 1];
                if (e - s > 3)
                {
                    Point2 o = _pts[v];
                    Point2 rdir = _pts[ws.HeTo[2 * v]];
                    var ac = new AngleFromRefComparer(_pts, ws.HeTo, o, new Point2(rdir.X - o.X, rdir.Y - o.Y));
                    StableSort.Sort(ws.VSlots.AsSpan(s + 1, e - s - 2), ws.SlotScratch.AsSpan(0, e - s - 2), ref ac);
                }

                for (int k = s; k < e; k++)
                {
                    ws.HePos[ws.VSlots[k]] = k - s;
                }
            }

            for (int he = 0; he < heCount; he++)
            {
                ws.HeVisited[he] = he < 2 * n && (he & 1) == 1;
            }

            int faces = 0;
            for (int start = 0; start < heCount; start++)
            {
                if (ws.HeVisited[start])
                {
                    continue;
                }

                if ((++faces & (CancelCheckInterval - 1)) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                }

                int k = 0;
                int cur = start;
                do
                {
                    if (k >= n || ws.HeVisited[cur])
                    {
                        return Internal(TriDetail.InternalT4FaceTraversal);
                    }

                    ws.HeVisited[cur] = true;
                    ws.Face[k++] = ws.HeFrom[cur];
                    int v = ws.HeTo[cur];
                    int pos = ws.HePos[cur ^ 1];
                    if (pos == 0)
                    {
                        return Internal(TriDetail.InternalT4FaceTraversal);
                    }

                    cur = ws.VSlots[ws.VStart[v] + pos - 1];
                }
                while (cur != start);

                if (TriangulateMonotone(k) is { } e)
                {
                    return e;
                }
            }

            return null;
        }

        /// <summary>T4：断言面的两条链各自按 (y, x, c) 严格单调；三角形按面的环序记录并断言 orient &gt; 0。</summary>
        private TriangulationError? TriangulateMonotone(int k)
        {
            TriangulationWorkspace ws = _ws;
            int[] f = ws.Face;
            if (k < 3)
            {
                return Internal(TriDetail.InternalT4FaceTraversal);
            }

            int lo = 0;
            int hi = 0;
            for (int i = 0; i < k; i++)
            {
                ws.FacePos[f[i]] = i;
                if (KeyLess(f[i], f[lo]))
                {
                    lo = i;
                }

                if (KeyLess(f[hi], f[i]))
                {
                    hi = i;
                }
            }

            // 两条链各自严格单调：自 lo 正向到 hi、自 lo 反向到 hi，键都严格递增。
            for (int i = lo; i != hi; i = (i + 1) % k)
            {
                if (!KeyLess(f[i], f[(i + 1) % k]))
                {
                    return Internal(TriDetail.InternalT4FaceNotMonotone);
                }
            }

            for (int i = lo; i != hi; i = (i - 1 + k) % k)
            {
                if (!KeyLess(f[i], f[(i - 1 + k) % k]))
                {
                    return Internal(TriDetail.InternalT4FaceNotMonotone);
                }
            }

            int[] u = ws.Sorted;
            byte[] chain = ws.Chain;
            u[0] = f[lo];
            chain[0] = 2;
            int iR = (lo + 1) % k;
            int iL = (lo - 1 + k) % k;
            int w = 1;
            while (w < k)
            {
                if (iR != hi && (iL == hi || KeyLess(f[iR], f[iL])))
                {
                    u[w] = f[iR];
                    chain[w] = 1;
                    iR = (iR + 1) % k;
                }
                else if (iL != hi)
                {
                    u[w] = f[iL];
                    chain[w] = 0;
                    iL = (iL - 1 + k) % k;
                }
                else
                {
                    u[w] = f[hi];
                    chain[w] = 2;
                    w++;
                    break;
                }

                w++;
            }

            if (w != k)
            {
                return Internal(TriDetail.InternalT4FaceTraversal);
            }

            for (int i = 1; i < k; i++)
            {
                if (_pts[u[i]] == _pts[u[i - 1]])
                {
                    return Internal(TriDetail.InternalT4DuplicateCoordinateInFace);
                }
            }

            int[] st = ws.Stack;
            int top = 0;
            st[top++] = u[0];
            st[top++] = u[1];
            int chainTop = chain[1];
            for (int j = 2; j < k - 1; j++)
            {
                int uj = u[j];
                int cj = chain[j];
                if (cj != chainTop)
                {
                    for (int i = 0; i + 1 < top; i++)
                    {
                        if (!Emit(uj, st[i], st[i + 1]))
                        {
                            return Internal(TriDetail.InternalT4NonPositiveTriangle);
                        }
                    }

                    top = 0;
                    st[top++] = u[j - 1];
                    st[top++] = uj;
                }
                else
                {
                    int last = st[--top];
                    while (top > 0)
                    {
                        int cand = st[top - 1];
                        int o = Predicates.Orient(_pts[cand], _pts[last], _pts[uj]);
                        bool inside = cj == 1 ? o > 0 : o < 0;
                        if (!inside)
                        {
                            break;
                        }

                        if (!Emit(uj, last, cand))
                        {
                            return Internal(TriDetail.InternalT4NonPositiveTriangle);
                        }

                        last = cand;
                        top--;
                    }

                    st[top++] = last;
                    st[top++] = uj;
                }

                chainTop = cj;
            }

            int ul = u[k - 1];
            for (int i = 0; i + 1 < top; i++)
            {
                if (!Emit(ul, st[i], st[i + 1]))
                {
                    return Internal(TriDetail.InternalT4NonPositiveTriangle);
                }
            }

            return null;
        }

        /// <summary>按面的环序（FacePos 升序）记录三个角，不按几何重排；要求 orient &gt; 0。</summary>
        private bool Emit(int a, int b, int c)
        {
            int[] pos = _ws.FacePos;
            if (pos[a] > pos[b])
            {
                (a, b) = (b, a);
            }

            if (pos[b] > pos[c])
            {
                (b, c) = (c, b);
            }

            if (pos[a] > pos[b])
            {
                (a, b) = (b, a);
            }

            if (Predicates.Orient(_pts[a], _pts[b], _pts[c]) <= 0 || _triangles >= _ws.Tris.Length)
            {
                return false;
            }

            _ws.Tris[_triangles++] = new Tri3(a, b, c);
            return true;
        }

        // ---------------------------------------------------------------- T5
        public readonly TriangulationResult T5(Span<Triangle> output)
        {
            TriangulationWorkspace ws = _ws;
            int h = _r - 1;
            int k = _n - _scan.Groups;
            int expected = _n + (2 * h) - 2 - (2 * k);
            if (_triangles != expected || _triangles > output.Length)
            {
                return TriangulationResult.Fail(Internal(TriDetail.InternalT5CountMismatch));
            }

            Span<Tri3> tris = ws.Tris.AsSpan(0, _triangles);
            for (int i = 0; i < tris.Length; i++)
            {
                Tri3 t = tris[i];
                Point2 pa = _pts[t.A];
                Point2 pb = _pts[t.B];
                Point2 pc = _pts[t.C];
                if (pb.CompareTo(pa) < 0 && pb.CompareTo(pc) < 0)
                {
                    tris[i] = new Tri3(t.B, t.C, t.A);
                }
                else if (pc.CompareTo(pa) < 0 && pc.CompareTo(pb) < 0)
                {
                    tris[i] = new Tri3(t.C, t.A, t.B);
                }
            }

            var tc = new TriComparer(_pts);
            StableSort.Sort(tris, ws.TriScratch.AsSpan(0, tris.Length), ref tc);
            bool clockwise = ws.RingSign[0] < 0;
            for (int i = 0; i < tris.Length; i++)
            {
                Tri3 t = tris[i];
                TriangleCorner a = Corner(t.A);
                TriangleCorner b = Corner(t.B);
                TriangleCorner c = Corner(t.C);
                output[i] = clockwise ? new Triangle(a, c, b) : new Triangle(a, b, c);
            }

            return TriangulationResult.Success(tris.Length);
        }

        private readonly TriangleCorner Corner(int v)
        {
            int rep = _scan.Ev[_scan.GroupStart[_scan.Grp[v]]];
            return new TriangleCorner(_pts[rep], new VertexRef(_ws.CallerRing[rep], _ws.CallerVertex[rep]));
        }

        // ---------------------------------------------------------------- 辅助
        private readonly bool KeyLess(int a, int b)
        {
            Point2 pa = _pts[a];
            Point2 pb = _pts[b];
            if (pa.Y != pb.Y)
            {
                return pa.Y < pb.Y;
            }

            if (pa.X != pb.X)
            {
                return pa.X < pb.X;
            }

            return a < b;
        }

        private readonly int CallerEdge(int e)
        {
            int a = _ws.CallerVertex[e];
            int b = _ws.CallerVertex[_next[e]];
            int l = _ws.RingLen[_ws.RankToRing[_rank[e]]];
            return b == (a + 1) % l ? a : b;
        }

        private readonly TriLocation EdgeLoc(int e) => TriLocation.OfEdge(_ws.CallerRing[e], CallerEdge(e));

        private readonly TriLocation VertexLoc(int c) => TriLocation.OfVertex(_ws.CallerRing[c], _ws.CallerVertex[c]);

        public readonly TriangulationError Internal(TriDetail detail) =>
            new(GeoErrorCode.Internal, detail, default, default) { N = _totalN, H = Math.Max(0, _r - 1) };
    }

    // ---- 比较器（结构体，经泛型约束调用） ----
    private readonly struct HoleComparer(Point2[] first, Point2[] second) : IComparer<int>
    {
        private readonly Point2[] _first = first;
        private readonly Point2[] _second = second;

        public int Compare(int x, int y)
        {
            int c = _first[x].CompareTo(_first[y]);
            if (c != 0)
            {
                return c;
            }

            c = _second[x].CompareTo(_second[y]);
            return c != 0 ? c : x.CompareTo(y);
        }
    }

    private readonly struct AngleFromRefComparer(Point2[] pts, int[] heTo, Point2 origin, Point2 reference) : IComparer<int>
    {
        private readonly Point2[] _pts = pts;
        private readonly int[] _heTo = heTo;
        private readonly Point2 _o = origin;
        private readonly Point2 _r = reference;

        public int Compare(int x, int y)
        {
            Point2 a = _pts[_heTo[x]];
            Point2 b = _pts[_heTo[y]];
            return DirectionOrder.CompareFrom(_r, new Point2(a.X - _o.X, a.Y - _o.Y), new Point2(b.X - _o.X, b.Y - _o.Y));
        }
    }

    private readonly struct TriComparer(Point2[] pts) : IComparer<Tri3>
    {
        private readonly Point2[] _pts = pts;

        public int Compare(Tri3 x, Tri3 y)
        {
            int c = _pts[x.A].CompareTo(_pts[y.A]);
            if (c != 0)
            {
                return c;
            }

            c = _pts[x.B].CompareTo(_pts[y.B]);
            return c != 0 ? c : _pts[x.C].CompareTo(_pts[y.C]);
        }
    }
}
