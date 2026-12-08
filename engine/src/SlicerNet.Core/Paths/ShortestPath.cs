using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Paths;

/// <summary>
/// 线段串接（旅行商近似）照参照实现自行实现〔Lix 3bd21e04 `ShortestPath.cpp`：chain_segments_greedy、chain_segments_greedy2、两两交换改进、chain_polylines、chain_points〕。
/// KD 树、可改优先队列与不稳定排序的平局次序都照原版（<see cref="KdTree2"/>、<see cref="MutableHeap{T}"/>；
/// std::sort 照比对基准官方 2.4.1 的 Windows 构建，<see cref="MsvcStl"/>），浮点按 double。结果为（线段下标，是否反向）的序列。
/// </summary>
internal static partial class ShortestPath
{
    private const double ScaledEpsilon = 100; // 原版 SCALED_EPSILON（1e-4 mm，单位 nm）

    // ---- chain_segments_greedy（第一版）----

    private sealed class Ep1(double x, double y)
    {
        public readonly double X = x, Y = y;
        public long ChainId;
        public Ep1? EdgeOut;
        public double DistanceOut = double.MaxValue;
        public long HeapIdx = MutableHeap<Ep1>.Invalid;
    }

    /// <summary>多片段贪心（原版 chain_segments_greedy_constrained_reversals_）。<paramref name="couldReverse"/> 为 null 时任意线段可反向。</summary>
    internal static List<(int Index, bool Reverse)> GreedyConstrained(
        Func<int, bool, (double X, double Y)> endPoint, Func<int, bool>? couldReverse, int numSegments, (double X, double Y)? startNear)
    {
        bool reverseCouldFail = couldReverse is not null;
        Func<int, bool> canRev = couldReverse ?? (static _ => true);
        var output = new List<(int, bool)>();
        if (numSegments == 0)
        {
            return output;
        }

        if (numSegments == 1)
        {
            bool rev = false;
            if (canRev(0) && startNear is (double sx, double sy))
            {
                (double fx, double fy) = endPoint(0, false);
                (double ax, double ay) = endPoint(0, true);
                rev = Sq(fx - sx, fy - sy) < Sq(ax - sx, ay - sy);
            }

            output.Add((0, rev));
            return output;
        }

        if (numSegments <= 4)
        {
            // 2–4 段精确串接（OrcaSlicer 2.5.2）：首段不一定是离起点最近的那段。
            double[] ex = new double[2 * numSegments], ey = new double[2 * numSegments];
            bool[] rev = new bool[numSegments];
            for (int i = 0; i < numSegments; i++)
            {
                (ex[2 * i], ey[2 * i]) = endPoint(i, true);
                (ex[(2 * i) + 1], ey[(2 * i) + 1]) = endPoint(i, false);
                rev[i] = canRev(i);
            }

            return ChainSegmentsExact(ex, ey, rev, startNear);
        }

        var eps = new Ep1[numSegments * 2];
        var xs = new double[eps.Length];
        var ys = new double[eps.Length];
        for (int i = 0; i < numSegments; i++)
        {
            (double ax, double ay) = endPoint(i, true);
            (double bx, double by) = endPoint(i, false);
            eps[2 * i] = new Ep1(ax, ay);
            eps[(2 * i) + 1] = new Ep1(bx, by);
            xs[2 * i] = ax;
            ys[2 * i] = ay;
            xs[(2 * i) + 1] = bx;
            ys[(2 * i) + 1] = by;
        }

        var kd = new KdTree2(xs, ys);
        var equiv = new List<long>(numSegments + 1) { 0 };
        long lastChain = 0;
        long NextChain()
        {
            equiv.Add(++lastChain);
            return lastChain;
        }

        long Equivalent(long id)
        {
            if (id != 0)
            {
                for (long last = id; ;)
                {
                    long lower = equiv[(int)last];
                    if (lower == last)
                    {
                        equiv[(int)id] = lower;
                        id = lower;
                        break;
                    }

                    last = lower;
                }
            }

            return id;
        }

        long Merge(long a, long b)
        {
            long id = Math.Min(Equivalent(a), Equivalent(b));
            equiv[(int)a] = id;
            equiv[(int)b] = id;
            return id;
        }

        Ep1? first = null;
        long firstIdx = long.MaxValue;
        if (startNear is (double snx, double sny))
        {
            long idx = kd.FindClosest(snx, sny, i => (i & 1) == 0 || canRev((int)(i >> 1)));
            first = eps[idx];
            first.DistanceOut = 0;
            first.ChainId = NextChain();
            firstIdx = idx;
        }

        Ep1? initial = first;
        Ep1? lastPoint = null;
        for (int t = 0; t < eps.Length; t++)
        {
            Ep1 ep = eps[t];
            if (ep != first)
            {
                long thisIdx = t;
                long next = kd.FindClosest(ep.X, ep.Y, i => i != firstIdx && (i ^ thisIdx) > 1);
                ep.EdgeOut = eps[next];
                ep.DistanceOut = Sq(eps[next].X - ep.X, eps[next].Y - ep.Y);
            }
        }

        var queue = new MutableHeap<Ep1>(static (e, i) => e.HeapIdx = i, static (l, r) => l.DistanceOut < r.DistanceOut);
        foreach (Ep1 ep in eps)
        {
            if (ep != first)
            {
                queue.Push(ep);
            }
        }

        var indexOf = new Dictionary<Ep1, int>(ReferenceEqualityComparer.Instance);
        for (int t = 0; t < eps.Length; t++)
        {
            indexOf[eps[t]] = t;
        }

        for (int iter = numSegments - 2; ; --iter)
        {
            Ep1 ep1 = queue.Top;
            Ep1 ep2 = ep1.EdgeOut!;
            bool valid = true;
            long c1 = 0, c2 = 0;
            int i1 = indexOf[ep1], i2 = indexOf[ep2];
            if (ep2.ChainId > 0)
            {
                valid = false;
            }
            else
            {
                c1 = Equivalent(eps[i1 ^ 1].ChainId);
                c2 = Equivalent(eps[i2 ^ 1].ChainId);
                if (c1 == c2 && c1 != 0)
                {
                    valid = false;
                }
            }

            if (valid)
            {
                queue.Pop();
                queue.Remove(ep2.HeapIdx);
                ep2.EdgeOut = ep1;
                ep2.DistanceOut = ep1.DistanceOut;
                long chainId = c1 == 0
                    ? (c2 == 0 ? NextChain() : c2)
                    : (c2 == 0 ? c1 : (c1 == c2 ? c1 : Merge(c1, c2)));
                ep1.ChainId = chainId;
                ep2.ChainId = chainId;
                if (iter == 0)
                {
                    if (first is null)
                    {
                        first = queue.Top;
                        queue.Pop();
                        first.EdgeOut = null;
                    }

                    lastPoint = queue.Top;
                    lastPoint.EdgeOut = null;
                    queue.Pop();
                    break;
                }
            }
            else
            {
                ++iter;
                ep1.EdgeOut = null;
                long thisIdx = i1;
                long next = kd.FindClosest(ep1.X, ep1.Y, i =>
                {
                    if ((i ^ thisIdx) <= 1 || eps[i].ChainId != 0)
                    {
                        return false;
                    }

                    long ch1 = Equivalent(eps[thisIdx ^ 1].ChainId);
                    long ch2 = Equivalent(eps[i ^ 1].ChainId);
                    return ch1 != ch2 || ch1 == 0;
                });
                ep1.EdgeOut = eps[next];
                ep1.DistanceOut = Sq(eps[next].X - ep1.X, eps[next].Y - ep1.Y);
                queue.Update(ep1.HeapIdx);
            }
        }

        bool failed = Walk(first!, out output);
        if (reverseCouldFail && failed)
        {
            if (startNear is null)
            {
                failed = Walk(lastPoint!, out output);
            }

            if (failed)
            {
                output = ClosestPoint(eps, indexOf, kd, canRev, initial ?? eps[0], numSegments);
            }
        }

        return output;

        bool Walk(Ep1 start, out List<(int, bool)> outList)
        {
            outList = new List<(int, bool)>(numSegments);
            Ep1? fp = start;
            do
            {
                int fid = indexOf[fp];
                int seg = fid >> 1;
                bool rev = (fid & 1) != 0;
                Ep1 second = eps[fid ^ 1];
                if (reverseCouldFail && rev && !canRev(seg))
                {
                    return true;
                }

                outList.Add((seg, rev));
                fp = second.EdgeOut;
            }
            while (fp is not null);
            return false;
        }
    }

    /// <summary>原版 chain_segments_closest_point：逐个取最近的未用端点（不受反向约束失败影响的兜底）。</summary>
    private static List<(int, bool)> ClosestPoint(Ep1[] eps, Dictionary<Ep1, int> indexOf, KdTree2 kd, Func<int, bool> canRev, Ep1 firstPoint, int numSegments)
    {
        foreach (Ep1 ep in eps)
        {
            ep.ChainId = 0;
        }

        var output = new List<(int, bool)>(numSegments);
        int firstIdx = indexOf[firstPoint];
        output.Add((firstIdx / 2, (firstIdx & 1) != 0));
        firstPoint.ChainId = 1;
        long thisIdx = firstIdx ^ 1;
        for (int iter = numSegments - 2; iter >= 0; --iter)
        {
            Ep1 thisPoint = eps[thisIdx];
            thisPoint.ChainId = 1;
            long cur = thisIdx;
            long next = kd.FindClosest(thisPoint.X, thisPoint.Y, i => (i ^ cur) > 1 && eps[i].ChainId == 0 && ((i & 1) == 0 || canRev((int)(i >> 1))));
            eps[next].ChainId = 1;
            output.Add(((int)(next / 2), (next & 1) != 0));
            thisIdx = next ^ 1;
        }

        return output;
    }

    // ---- chain_segments_greedy2 ----

    private sealed class Ep2(double x, double y, int index)
    {
        public readonly double X = x, Y = y;
        public readonly int Index = index;
        public Ep2? EdgeCandidate;
        public double DistanceOut = double.MaxValue;
        public long HeapIdx = MutableHeap<Ep2>.Invalid;
        public long ChainId;
        public Ep2? EdgeOut;

        public bool HeapIdxInvalid => HeapIdx == MutableHeap<Ep2>.Invalid;
    }

    private sealed class Chain
    {
        public long NumSegments;
        public double Cost;
        public double CostFlipped;
        public Ep2? Begin;
        public Ep2? End;
        public long EquivalentWith;

        public double FlipPenalty => CostFlipped - Cost;

        public void Flip(Ep2[] eps)
        {
            Ep2? ept = Begin;
            Ep2? prev = null;
            do
            {
                Ep2 eptEnd = eps[ept!.Index ^ 1];
                Ep2? eptNext = eptEnd.EdgeOut;
                eptEnd.EdgeOut = prev;
                if (prev is not null)
                {
                    prev.EdgeOut = eptEnd;
                }

                prev = ept;
                ept = eptNext;
            }
            while (ept is not null);
            prev!.EdgeOut = null;
            (Cost, CostFlipped) = (CostFlipped, Cost);
            Ep2 newBegin = eps[Begin!.Index ^ 1];
            Ep2 newEnd = eps[End!.Index ^ 1];
            (Begin.ChainId, newBegin.ChainId) = (newBegin.ChainId, Begin.ChainId);
            (End.ChainId, newEnd.ChainId) = (newEnd.ChainId, End.ChainId);
            Begin = newBegin;
            End = newEnd;
        }
    }

    private sealed class Chains
    {
        private readonly List<Chain> _chains = [new Chain()];
        private long _last;

        public long NextId()
        {
            _chains.Add(new Chain { EquivalentWith = ++_last });
            return _last;
        }

        public long Equivalent(long id)
        {
            if (id != 0)
            {
                for (long last = id; ;)
                {
                    long lower = _chains[(int)last].EquivalentWith;
                    if (lower == last)
                    {
                        _chains[(int)id].EquivalentWith = lower;
                        id = lower;
                        break;
                    }

                    last = lower;
                }
            }

            return id;
        }

        public long Merge(long a, long b)
        {
            if (a == 0)
            {
                return b == 0 ? NextId() : b;
            }

            if (b == 0)
            {
                return a;
            }

            long id = Math.Min(a, b);
            _chains[(int)a].EquivalentWith = id;
            _chains[(int)b].EquivalentWith = id;
            return id;
        }

        public Chain Get(long id) => _chains[(int)id];

        public void Set(long id, Chain c) => _chains[(int)id] = c;

        public double FlipPenalty(long id) => _chains[(int)Equivalent(id)].FlipPenalty;
    }

    /// <summary>链可整体翻转的多片段贪心（原版 chain_segments_greedy2，任意线段可反向）。</summary>
    internal static List<(int Index, bool Reverse)> Greedy2(Func<int, bool, (double X, double Y)> endPoint, int numSegments, (double X, double Y)? startNear)
    {
        var output = new List<(int, bool)>();
        if (numSegments == 0)
        {
            return output;
        }

        if (numSegments == 1)
        {
            bool rev = false;
            if (startNear is (double sx, double sy))
            {
                (double ax, double ay) = endPoint(0, true);
                (double bx, double by) = endPoint(0, false);
                rev = Sq(ax - sx, ay - sy) < Sq(bx - sx, by - sy); // 原版此处条件写反（first_point 更近时反向），照抄
            }

            output.Add((0, rev));
            return output;
        }

        var eps = new Ep2[numSegments * 2];
        var xs = new double[eps.Length];
        var ys = new double[eps.Length];
        for (int i = 0; i < numSegments; i++)
        {
            (double ax, double ay) = endPoint(i, true);
            (double bx, double by) = endPoint(i, false);
            eps[2 * i] = new Ep2(ax, ay, 2 * i);
            eps[(2 * i) + 1] = new Ep2(bx, by, (2 * i) + 1);
            xs[2 * i] = ax;
            ys[2 * i] = ay;
            xs[(2 * i) + 1] = bx;
            ys[(2 * i) + 1] = by;
        }

        var kd = new KdTree2(xs, ys);
        var chains = new Chains();
        Ep2? first = null;
        long firstIdx = long.MaxValue;
        if (startNear is (double snx, double sny))
        {
            long idx = kd.FindClosest(snx, sny);
            first = eps[idx];
            first.DistanceOut = 0;
            first.ChainId = chains.NextId();
            Chain ch = chains.Get(first.ChainId);
            ch.Begin = first;
            ch.End = eps[idx ^ 1];
            firstIdx = idx;
        }

        Ep2? lastPoint = null;
        foreach (Ep2 ep in eps)
        {
            if (ep != first)
            {
                long thisIdx = ep.Index;
                long next = kd.FindClosest(ep.X, ep.Y, i => i != firstIdx && (i ^ thisIdx) > 1);
                ep.EdgeCandidate = eps[next];
                ep.DistanceOut = Dist(eps[next], ep);
            }
        }

        var queue = new MutableHeap<Ep2>(static (e, i) => e.HeapIdx = i, static (l, r) => l.DistanceOut < r.DistanceOut);
        foreach (Ep2 ep in eps)
        {
            if (ep != first)
            {
                queue.Push(ep);
            }
        }

        long numIter = (long)numSegments * 16;
        for (long toEnd = numSegments - 1; numIter > 0; --numIter)
        {
            Ep2 ep1 = queue.Top;
            Ep2 ep1o = eps[ep1.Index ^ 1];
            bool flip1 = ep1.ChainId > 0;
            Ep2 ep2 = ep1.EdgeCandidate!;
            Ep2 ep2o = eps[ep2.Index ^ 1];
            bool flip2 = ep2.ChainId > 0;
            bool valid = true;
            long ch1 = 0, ch2 = 0;
            if (ep2.ChainId > 0 && ep2o.ChainId > 0)
            {
                valid = false;
            }
            else
            {
                ch1 = chains.Equivalent((flip1 ? ep1 : ep1o).ChainId);
                ch2 = chains.Equivalent((flip2 ? ep2 : ep2o).ChainId);
                if (ch1 == ch2 && ch1 != 0)
                {
                    valid = false;
                }
                else
                {
                    double dist = Dist(ep2, ep1);
                    if (flip1)
                    {
                        dist += chains.FlipPenalty(ch1);
                    }

                    if (flip2)
                    {
                        dist += chains.FlipPenalty(ch2);
                    }

                    if (Math.Abs(dist - ep1.DistanceOut) > ScaledEpsilon)
                    {
                        valid = false;
                    }
                }

                if (valid && first is not null)
                {
                    if (flip1)
                    {
                        Chain c = chains.Get(ch1);
                        if (c.Begin == first || c.End == first)
                        {
                            valid = false;
                        }
                    }

                    if (valid && flip2)
                    {
                        Chain c = chains.Get(ch2);
                        if (c.Begin == first || c.End == first)
                        {
                            valid = false;
                        }
                    }
                }
            }

            if (valid)
            {
                queue.Pop();
                queue.Remove(ep2.HeapIdx);
                ep1.EdgeCandidate = null;
                Chain? chain1 = ch1 == 0 ? null : chains.Get(ch1);
                Chain? chain2 = ch2 == 0 ? null : chains.Get(ch2);
                if (flip1)
                {
                    chain1!.Flip(eps);
                }

                if (flip2)
                {
                    chain2!.Flip(eps);
                }

                long chainId = chains.Merge(ch1, ch2);
                var dst = new Chain
                {
                    Begin = chain1 is null ? ep1o : (chain1.Begin == ep1 ? chain1.End : chain1.Begin),
                    End = chain2 is null ? ep2o : (chain2.Begin == ep2 ? chain2.End : chain2.Begin),
                    Cost = (chain1?.Cost ?? 0) + (chain2?.Cost ?? 0) + Dist(ep2, ep1),
                    CostFlipped = (chain1?.CostFlipped ?? 0) + (chain2?.CostFlipped ?? 0) + Dist(ep2o, ep1o),
                    NumSegments = (chain1?.NumSegments ?? 1) + (chain2?.NumSegments ?? 1),
                    EquivalentWith = chainId,
                };
                Chain chain = chains.Get(chainId);
                chain.Begin = dst.Begin;
                chain.End = dst.End;
                chain.Cost = dst.Cost;
                chain.CostFlipped = dst.CostFlipped;
                chain.NumSegments = dst.NumSegments;
                chain.EquivalentWith = dst.EquivalentWith;
                if (chain.Begin != ep1o && !ep1o.HeapIdxInvalid)
                {
                    queue.Remove(ep1o.HeapIdx);
                }

                if (chain.End != ep2o && !ep2o.HeapIdxInvalid)
                {
                    queue.Remove(ep2o.HeapIdx);
                }

                ep1.EdgeOut = ep2;
                ep2.EdgeOut = ep1;
                ep1.ChainId = chainId;
                ep2.ChainId = chainId;
                ep1o.ChainId = chainId;
                ep2o.ChainId = chainId;
                if (chain.Begin != first)
                {
                    chain.Begin!.ChainId = 0;
                }

                if (chain.End != first)
                {
                    chain.End!.ChainId = 0;
                }

                if (--toEnd == 0)
                {
                    if (first is null)
                    {
                        do
                        {
                            first = queue.Top;
                            queue.Pop();
                        }
                        while (first.EdgeOut is not null);
                    }

                    do
                    {
                        lastPoint = queue.Top;
                        queue.Pop();
                    }
                    while (lastPoint.EdgeOut is not null);
                    break;
                }

                UpdateInQueue(queue, kd, chains, eps, eps[chain.Begin!.Index ^ 1], firstIdx, first);
                UpdateInQueue(queue, kd, chains, eps, eps[chain.End!.Index ^ 1], firstIdx, first);
                if (flip1)
                {
                    UpdateInQueue(queue, kd, chains, eps, chain.Begin!, firstIdx, first);
                }

                if (flip2)
                {
                    UpdateInQueue(queue, kd, chains, eps, chain.End!, firstIdx, first);
                }
            }
            else
            {
                UpdateInQueue(queue, kd, chains, eps, ep1, firstIdx, first);
            }
        }

        Ep2? fp = first;
        do
        {
            int fid = fp!.Index;
            output.Add((fid >> 1, (fid & 1) != 0));
            fp = eps[fid ^ 1].EdgeOut;
        }
        while (fp is not null);
        _ = lastPoint;
        return output;
    }

    private static void UpdateInQueue(MutableHeap<Ep2> queue, KdTree2 kd, Chains chains, Ep2[] eps, Ep2 ep, long firstIdx, Ep2? first)
    {
        long thisIdx = ep.Index;
        ep.EdgeCandidate = null;
        if (firstIdx == thisIdx || (ep.ChainId > 0 && firstIdx == (thisIdx ^ 1)))
        {
            if (!ep.HeapIdxInvalid)
            {
                queue.Remove(ep.HeapIdx);
            }

            return;
        }

        long chain1a = ep.ChainId;
        long chain1b = eps[thisIdx ^ 1].ChainId;
        long thisChain = chains.Equivalent(Math.Max(chain1a, chain1b));
        long next = kd.FindClosest(ep.X, ep.Y, idx =>
        {
            if ((idx ^ thisIdx) <= 1 || idx == firstIdx)
            {
                return false;
            }

            long c2a = eps[idx].ChainId;
            long c2b = eps[idx ^ 1].ChainId;
            if (c2a > 0 && c2b > 0)
            {
                return false;
            }

            long chain2 = chains.Equivalent(Math.Max(c2a, c2b));
            if (thisChain == chain2)
            {
                return thisChain == 0;
            }

            if (c2a > 0)
            {
                Chain c = chains.Get(chain2);
                if (c.Begin == first || c.End == first)
                {
                    return false;
                }
            }

            return true;
        });
        ep.EdgeCandidate = eps[next];
        ep.DistanceOut = Dist(eps[next], ep);
        if (ep.ChainId > 0)
        {
            ep.DistanceOut += chains.FlipPenalty(thisChain);
        }

        if (eps[next].ChainId > 0)
        {
            ep.DistanceOut += chains.FlipPenalty(eps[next].ChainId);
        }

        if (ep.HeapIdxInvalid)
        {
            queue.Push(ep);
        }
        else
        {
            queue.Update(ep.HeapIdx);
        }
    }

    // ---- 两两交换改进 ----

    private struct FlipEdge(double x1, double y1, double x2, double y2, int source)
    {
        public double X1 = x1, Y1 = y1, X2 = x2, Y2 = y2;
        public readonly int Source = source;

        public void Flip()
        {
            (X1, X2) = (X2, X1);
            (Y1, Y2) = (Y2, Y1);
        }
    }

    private readonly record struct Cost2(double Cost, double CostFlipped)
    {
        public static Cost2 operator -(Cost2 a, Cost2 b) => new(a.Cost - b.Cost, a.CostFlipped - b.CostFlipped);
    }

    private static (double Cost, int Flip) MinimumCrossoverCost(FlipEdge[] edges, (int A, int B) s1, Cost2 c1, (int A, int B) s2, Cost2 c2, (int A, int B) s3, Cost2 c3, double current)
    {
        double ConnectionCost((int A, int B) sa, Cost2 ca, bool ra, bool fa, (int A, int B) sb, Cost2 cb, bool rb, bool fb, (int A, int B) sc, Cost2 cc, bool rc, bool fc)
        {
            if (Ignore(sa, ra) || Ignore(sb, rb) || Ignore(sc, rc))
            {
                return double.MaxValue;
            }

            (double X, double Y) pb = Point(sb, !rb, fb), pa = Point(sa, ra, fa), pc = Point(sc, !rc, fc), pb2 = Point(sb, rb, fb);
            return C(ca, fa) + C(cb, fb) + C(cc, fc) + Math.Sqrt(Sq(pb.X - pa.X, pb.Y - pa.Y)) + Math.Sqrt(Sq(pc.X - pb2.X, pc.Y - pb2.Y));
        }

        static bool Ignore((int A, int B) s, bool reversed) => s.A + 1 == s.B && reversed;
        static double C(Cost2 c, bool flipped) => flipped ? c.CostFlipped : c.Cost;
        (double X, double Y) First((int A, int B) s, bool flipped) => flipped ? (edges[s.A].X2, edges[s.A].Y2) : (edges[s.A].X1, edges[s.A].Y1);
        (double X, double Y) Last((int A, int B) s, bool flipped) => flipped ? (edges[s.B - 1].X1, edges[s.B - 1].Y1) : (edges[s.B - 1].X2, edges[s.B - 1].Y2);
        (double X, double Y) Point((int A, int B) s, bool start, bool flipped) => start ? First(s, flipped) : Last(s, flipped);

        double costMin = current;
        int flipMin = 0;
        for (int i = 0; i < (1 << 6); ++i)
        {
            bool b0 = (i & 1) != 0, b1 = (i & 2) != 0, b2 = (i & 4) != 0, b3 = (i & 8) != 0, b4 = (i & 16) != 0, b5 = (i & 32) != 0;
            double k1 = i == 0 ? current : ConnectionCost(s1, c1, b0, b1, s2, c2, b2, b3, s3, c3, b4, b5);
            double k2 = ConnectionCost(s1, c1, b0, b1, s3, c3, b2, b3, s2, c2, b4, b5);
            double k3 = ConnectionCost(s2, c2, b0, b1, s1, c1, b2, b3, s3, c3, b4, b5);
            if (k1 < costMin)
            {
                costMin = k1;
                flipMin = i;
            }

            if (k2 < costMin)
            {
                costMin = k2;
                flipMin = i + (1 << 6);
            }

            if (k3 < costMin)
            {
                costMin = k3;
                flipMin = i + (2 << 6);
            }
        }

        return (costMin, flipMin);
    }

    private static void DoCrossover(FlipEdge[] input, FlipEdge[] output, (int A, int B) s1, (int A, int B) s2, (int A, int B) s3, int i)
    {
        int at = 0;
        void Copy((int A, int B) s, bool reversed, bool flipped)
        {
            int start = at;
            if (reversed)
            {
                for (int k = s.B - 1; k >= s.A; k--)
                {
                    output[at++] = input[k];
                }
            }
            else
            {
                for (int k = s.A; k < s.B; k++)
                {
                    output[at++] = input[k];
                }
            }

            if (reversed != flipped)
            {
                for (int k = start; k < at; k++)
                {
                    output[k].Flip();
                }
            }
        }

        bool b0 = (i & 1) != 0, b1 = (i & 2) != 0, b2 = (i & 4) != 0, b3 = (i & 8) != 0, b4 = (i & 16) != 0, b5 = (i & 32) != 0;
        switch (i >> 6)
        {
            case 0:
                Copy(s1, b0, b1);
                Copy(s2, b2, b3);
                Copy(s3, b4, b5);
                break;
            case 1:
                Copy(s1, b0, b1);
                Copy(s3, b2, b3);
                Copy(s2, b4, b5);
                break;
            default:
                Copy(s2, b0, b1);
                Copy(s1, b2, b3);
                Copy(s3, b4, b5);
                break;
        }
    }

    private static FlipEdge[] ReorderByTwoExchanges(FlipEdge[] edges)
    {
        int n = edges.Length;
        if (n < 2)
        {
            return edges;
        }

        var connections = new Cost2[n];
        var tmp = (FlipEdge[])edges.Clone();
        var lengths = new (double L, int I)[n - 1];
        var tried = new bool[n];
        int maxIter = Math.Min(n, 100);
        for (int iter = 0; iter < maxIter; ++iter)
        {
            for (int i = 1; i < n; ++i)
            {
                FlipEdge e1 = edges[i - 1], e2 = edges[i];
                double l = Math.Sqrt(Sq(e2.X1 - e1.X2, e2.Y1 - e1.Y2));
                connections[i] = new Cost2(connections[i - 1].Cost + l, connections[i - 1].CostFlipped + Math.Sqrt(Sq(e2.X2 - e1.X1, e2.Y2 - e1.Y1)));
                lengths[i - 1] = (l, i);
            }

            MsvcStl.Sort(lengths.AsSpan(), static (l, r) => l.L > r.L);
            Array.Fill(tried, false);
            int pos1 = int.MaxValue, pos2 = int.MaxValue, flipFinal = 0;
            foreach ((double _, int longest) in lengths)
            {
                tried[longest] = true;
                int posMin = int.MaxValue;
                double costMin = connections[^1].Cost;
                int flipMin = 0;
                for (int j = 1; j < n; ++j)
                {
                    if (!tried[j])
                    {
                        int a = j, b = longest;
                        if (a > b)
                        {
                            (a, b) = (b, a);
                        }

                        (double cost, int flip) = MinimumCrossoverCost(edges, (0, a), connections[a - 1], (a, b), connections[b - 1] - connections[a], (b, n), connections[^1] - connections[b], connections[^1].Cost);
                        if (flip > 0 && cost < costMin)
                        {
                            posMin = j;
                            costMin = cost;
                            flipMin = flip;
                        }
                    }
                }

                if (costMin < connections[^1].Cost)
                {
                    pos1 = longest;
                    pos2 = posMin;
                    flipFinal = flipMin;
                    break;
                }
            }

            if (flipFinal > 0)
            {
                if (pos1 > pos2)
                {
                    (pos1, pos2) = (pos2, pos1);
                }

                DoCrossover(edges, tmp, (0, pos1), (pos1, pos2), (pos2, n), flipFinal);
                (edges, tmp) = (tmp, edges);
            }
            else
            {
                break;
            }
        }

        return edges;
    }

    // ---- 对外接口 ----

    internal static List<Point2[]> ChainPolylines(IReadOnlyList<Point2[]> polylines, Point2? startNear = null)
    {
        List<(int Index, bool Reverse)> order = ChainPolylineOrder((i, firstPt) => End(polylines[i], firstPt), polylines.Count, startNear is Point2 s ? (s.X, s.Y) : null);
        var output = new List<Point2[]>(order.Count);
        foreach ((int idx, bool rev) in order)
        {
            output.Add(rev ? Reversed(polylines[idx]) : polylines[idx]);
        }

        return output;
    }

    /// <summary>chain_polylines 的次序：（原下标，是否反向）。</summary>
    internal static List<(int Index, bool Reverse)> ChainPolylineOrder(Func<int, bool, (double X, double Y)> endPoint, int count, (double X, double Y)? startNear)
    {
        List<(int Index, bool Reverse)> ordered = Greedy2(endPoint, count, startNear);
        if (ordered.Count <= 1 || startNear is not null)
        {
            return ordered;
        }

        var edges = new FlipEdge[ordered.Count];
        for (int i = 0; i < ordered.Count; i++)
        {
            (int idx, bool rev) = ordered[i];
            (double ax, double ay) = endPoint(idx, !rev);
            (double bx, double by) = endPoint(idx, rev);
            edges[i] = new FlipEdge(ax, ay, bx, by, i);
        }

        edges = ReorderByTwoExchanges(edges);
        var result = new List<(int Index, bool Reverse)>(edges.Length);
        foreach (FlipEdge e in edges)
        {
            (int idx, bool rev) = ordered[e.Source];
            (double fx, double fy) = endPoint(idx, !rev); // 该折线（greedy2 之后）的首点
            bool flipped = e.X2 == fx && e.Y2 == fy;
            result.Add((idx, rev != flipped));
        }

        return result;
    }

    /// <summary>原版 chain_points：点按 chain_segments_greedy 串接后的下标次序。</summary>
    internal static List<int> ChainPoints(IReadOnlyList<Point2> points, Point2? startNear = null)
    {
        (double X, double Y)? sn = startNear is Point2 s ? (s.X, s.Y) : null;
        List<(int Index, bool Reverse)> ordered = GreedyConstrained((i, _) => (points[i].X, points[i].Y), null, points.Count, sn);
        var output = new List<int>(ordered.Count);
        foreach ((int idx, bool _) in ordered)
        {
            output.Add(idx);
        }

        return output;
    }

    private static (double X, double Y) End(Point2[] pl, bool first) => first ? (pl[0].X, pl[0].Y) : (pl[^1].X, pl[^1].Y);

    private static Point2[] Reversed(Point2[] pl)
    {
        var r = (Point2[])pl.Clone();
        Array.Reverse(r);
        return r;
    }

    private static double Sq(double dx, double dy) => (dx * dx) + (dy * dy);

    private static double Dist(Ep2 a, Ep2 b) => Math.Sqrt(Sq(a.X - b.X, a.Y - b.Y));
}
