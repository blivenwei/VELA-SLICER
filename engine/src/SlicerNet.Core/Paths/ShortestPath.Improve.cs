using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Paths;

/// <summary>
/// 照原版翻译 OrcaSlicer 2.5.2 的串接改进〔OrcaSlicer ShortestPath.cpp：chain_segments_exact、2–4 段精确分支、NearestPoints、improve_chain_by_local_search、
/// chain_nearest_next、chain_travel、chain_extrusion_entities_impl 的 improve 分支〕。
/// 端点表 <c>ex/ey</c> 按（线段 i 首点 = 2i，末点 = 2i + 1）存放；结果为（线段下标，是否反向）。
/// </summary>
internal static partial class ShortestPath
{
    internal static List<(int Index, bool Reverse)> ChainSegmentsExact(double[] ex, double[] ey, bool[] couldReverse, (double X, double Y)? start)
    {
        int n = couldReverse.Length;
        if (n < 1 || n > 12 || ex.Length != 2 * n || ey.Length != 2 * n)
        {
            throw new ArgumentOutOfRangeException(nameof(couldReverse), "chain_segments_exact needs 1..12 segments");
        }

        // 状态 (mask * n + j) * 2 + o：mask 中的线段已走，最后一段为 j，o 为是否翻转。
        int numStates = (1 << n) * n * 2;
        double[] cost = new double[numStates];
        int[] from = new int[numStates];
        Array.Fill(cost, double.MaxValue);
        Array.Fill(from, -1);
        for (int j = 0; j < n; ++j)
        {
            for (int o = 0; o <= (couldReverse[j] ? 1 : 0); ++o)
            {
                cost[(((1 << j) * n) + j) * 2 + o] = start is (double sx, double sy) ? Norm(ex[(2 * j) + o] - sx, ey[(2 * j) + o] - sy) : 0.0;
            }
        }

        for (int mask = 1; mask < (1 << n); ++mask)
        {
            for (int s = mask * n * 2; s < (mask + 1) * n * 2; ++s)
            {
                if (cost[s] < double.MaxValue)
                {
                    int sj = s / 2 % n, so = s & 1;
                    int exitIdx = (2 * sj) + 1 - so;
                    for (int k = 0; k < n; ++k)
                    {
                        if (((mask >> k) & 1) == 0)
                        {
                            for (int o = 0; o <= (couldReverse[k] ? 1 : 0); ++o)
                            {
                                int next = ((((mask | (1 << k)) * n) + k) * 2) + o;
                                int entryIdx = (2 * k) + o;
                                double c = cost[s] + Norm(ex[entryIdx] - ex[exitIdx], ey[entryIdx] - ey[exitIdx]);
                                if (c < cost[next])
                                {
                                    cost[next] = c;
                                    from[next] = s;
                                }
                            }
                        }
                    }
                }
            }
        }

        int full = (1 << n) - 1;
        int best = full * n * 2;
        for (int s = best; s < numStates; ++s)
        {
            if (cost[s] < cost[best])
            {
                best = s;
            }
        }

        var output = new (int Index, bool Reverse)[n];
        for (int s = best, k = n; k-- > 0; s = from[s])
        {
            output[k] = (s / 2 % n, (s & 1) != 0);
        }

        return [.. output];
    }

    /// <summary>原版 chain_extrusion_entities_impl(…, improve = true)：先多片段贪心；多于 1 段时 ≤ 8 段精确求解，否则局部搜索，再试"总去最近端点"的链，更短则改用。</summary>
    internal static List<(int Index, bool Reverse)> GreedyConstrainedImproved(
        Func<int, bool, (double X, double Y)> endPoint, Func<int, bool> couldReverse, int numSegments, (double X, double Y)? startNear)
    {
        List<(int Index, bool Reverse)> output = GreedyConstrained(endPoint, couldReverse, numSegments, startNear);
        if (output.Count <= 1)
        {
            return output;
        }

        double[] ex = new double[2 * numSegments], ey = new double[2 * numSegments];
        bool[] reversible = new bool[numSegments];
        for (int i = 0; i < numSegments; ++i)
        {
            (ex[2 * i], ey[2 * i]) = endPoint(i, true);
            (ex[(2 * i) + 1], ey[(2 * i) + 1]) = endPoint(i, false);
            reversible[i] = couldReverse(i);
        }

        if (numSegments <= 8)
        {
            // 段少时精确求解；局部搜索可能停在最短链之前。
            return ChainSegmentsExact(ex, ey, reversible, startNear);
        }

        ImproveChainByLocalSearch(output, ex, ey, reversible, startNear);
        if (startNear is (double sx, double sy))
        {
            // 贪心链可能落入局部移动解不开的扫掠，"总去最近端点"的链也许能避开。
            List<(int Index, bool Reverse)> nearestNext = ChainNearestNext(ex, ey, reversible, sx, sy);
            if (ChainTravel(nearestNext, ex, ey, sx, sy) < ChainTravel(output, ex, ey, sx, sy) - ScaledEpsilon)
            {
                ImproveChainByLocalSearch(nearestNext, ex, ey, reversible, startNear);
                output = nearestNext;
            }
        }

        return output;
    }

    /// <summary>原版 chain_nearest_next：从起点总去最近的空闲端点（不可反向的段只能从首点进入）。</summary>
    internal static List<(int Index, bool Reverse)> ChainNearestNext(double[] ex, double[] ey, bool[] couldReverse, double sx, double sy)
    {
        var nearest = new NearestPoints(ex, ey, 1);
        bool[] taken = new bool[couldReverse.Length];
        var output = new List<(int Index, bool Reverse)>(couldReverse.Length);
        double ax = sx, ay = sy;
        int[] buf = new int[1];
        while (output.Count < couldReverse.Length)
        {
            nearest.Query(ax, ay, idx => !taken[idx >> 1] && ((idx & 1) == 0 || couldReverse[idx >> 1]), buf);
            int e = buf[0];
            taken[e >> 1] = true;
            output.Add((e >> 1, (e & 1) != 0));
            ax = ex[e ^ 1];
            ay = ey[e ^ 1];
        }

        return output;
    }

    /// <summary>原版 chain_travel：从起点出发走完链的空驶长度。</summary>
    internal static double ChainTravel(List<(int Index, bool Reverse)> chain, double[] ex, double[] ey, double sx, double sy)
    {
        double travel = 0.0;
        double ax = sx, ay = sy;
        foreach ((int idx, bool rev) in chain)
        {
            int en = (2 * idx) + (rev ? 1 : 0);
            travel += Norm(ex[en] - ax, ey[en] - ay);
            ax = ex[en ^ 1];
            ay = ey[en ^ 1];
        }

        return travel;
    }

    /// <summary>原版 improve_chain_by_local_search：2-opt 与 or-opt 缩短空驶；只在最近邻端点之间建新连接，会翻转不可反向段的移动跳过。</summary>
    internal static void ImproveChainByLocalSearch(List<(int Index, bool Reverse)> chain, double[] ex, double[] ey, bool[] couldReverse, (double X, double Y)? startNear)
    {
        int n = chain.Count;
        if (n < 2)
        {
            return;
        }

        if (ex.Length != 2 * n || couldReverse.Length != n)
        {
            throw new ArgumentException("end points / reversibility do not match the chain");
        }

        bool hasStart = startNear is not null;
        double startX = startNear?.X ?? 0, startY = startNear?.Y ?? 0;

        int[] order = new int[n], pos = new int[n], fixedBefore = new int[n + 1];
        bool[] flipped = new bool[n];
        for (int k = 0; k < n; ++k)
        {
            order[k] = chain[k].Index;
            flipped[order[k]] = chain[k].Reverse;
        }

        // 移动后刷新位置 lo..hi，并保持到 hi 为止不可反向段的计数。
        void Refresh(long lo, long hi)
        {
            for (long k = lo; k <= hi; ++k)
            {
                pos[order[k]] = (int)k;
                fixedBefore[k + 1] = fixedBefore[k] + (couldReverse[order[k]] ? 0 : 1);
            }
        }

        Refresh(0, n - 1);
        int EntryIdx(long k) => (2 * order[k]) + (flipped[order[k]] ? 1 : 0);
        int ExitIdx(long k) => (2 * order[k]) + 1 - (flipped[order[k]] ? 1 : 0);
        bool IsExit(int e) => ((e & 1) != 0) != flipped[e >> 1];
        bool Reversible(long i, long j) => fixedBefore[j + 1] == fixedBefore[i];

        // 端点用下标表示：0..2n−1 为端点表，StartPt 为起点，NoPt 为链开口处（距离记 0）。
        const int StartPt = -1, NoPt = -2;
        double Dist(int a, int b)
        {
            if (a == NoPt || b == NoPt)
            {
                return 0.0;
            }

            double axx = a == StartPt ? startX : ex[a], ayy = a == StartPt ? startY : ey[a];
            double bxx = b == StartPt ? startX : ex[b], byy = b == StartPt ? startY : ey[b];
            return Norm(axx - bxx, ayy - byy);
        }

        // 位置 k 两侧的空驶端点；链开口处为 NoPt。
        int PrevExit(long k) => k > 0 ? ExitIdx(k - 1) : (hasStart ? StartPt : NoPt);
        int NextEntry(long k) => k + 1 < n ? EntryIdx(k + 1) : NoPt;

        // 32 个最近端点为候选，短链上覆盖全部移动；8 个会漏掉大半收益。
        const int K = 32;
        const int Npos = NearestPoints.Npos;
        var nearest = new NearestPoints(ex, ey, K);
        var neighbors = new int[ex.Length][];
        for (int e = 0; e < ex.Length; ++e)
        {
            neighbors[e] = new int[K];
            int ee = e;
            nearest.Query(ex[e], ey[e], idx => (idx >> 1) != (ee >> 1), neighbors[e]);
        }

        int[] startNeighbors = new int[K];
        Array.Fill(startNeighbors, Npos);
        if (hasStart)
        {
            nearest.Query(startX, startY, static _ => true, startNeighbors);
        }

        // 待查的段（按段号），每段至多排队一次。
        var queue = new Queue<int>();
        bool[] queued = new bool[n];
        void Enqueue(long k)
        {
            if (k >= 0 && k < n && !queued[order[k]])
            {
                queued[order[k]] = true;
                queue.Enqueue(order[k]);
            }
        }

        const double MinGain = ScaledEpsilon;

        // 翻转位置 i..j，若能缩短链。
        bool Try2Opt(long i, long j)
        {
            if (!Reversible(i, j))
            {
                return false;
            }

            int a = PrevExit(i), b = NextEntry(j);
            if (Dist(a, ExitIdx(j)) + Dist(EntryIdx(i), b) > Dist(a, EntryIdx(i)) + Dist(ExitIdx(j), b) - MinGain)
            {
                return false;
            }

            Array.Reverse(order, (int)i, (int)(j - i + 1));
            for (long k = i; k <= j; ++k)
            {
                flipped[order[k]] = !flipped[order[k]];
            }

            Refresh(i, j);
            Enqueue(i - 1);
            Enqueue(i);
            Enqueue(j);
            Enqueue(j + 1);
            return true;
        }

        // 把位置 i..last 挪到位置 gap 之后（gap = −1 为最前），若能缩短链。
        bool TryOrOpt(long i, long last, long gap)
        {
            if (gap + 1 == i || (gap >= i && gap <= last))
            {
                return false;
            }

            int a = gap == -1 ? (hasStart ? StartPt : NoPt) : ExitIdx(gap);
            int b = gap + 1 < n ? EntryIdx(gap + 1) : NoPt;
            double removalGain = Dist(PrevExit(i), EntryIdx(i)) + Dist(ExitIdx(last), NextEntry(last)) - Dist(PrevExit(i), NextEntry(last));
            double baseLen = Dist(a, b);
            double costKept = Dist(a, EntryIdx(i)) + Dist(ExitIdx(last), b) - baseLen;
            double costFlipped = Reversible(i, last) ? Dist(a, ExitIdx(last)) + Dist(EntryIdx(i), b) - baseLen : double.MaxValue;
            if (Math.Min(costKept, costFlipped) > removalGain - MinGain)
            {
                return false;
            }

            long len = last - i + 1;
            // 这一段落到 first..first+len−1；lo..hi 覆盖全部改动的位置。
            bool forward = gap > last && gap != -1;
            long first = forward ? gap + 1 - len : gap + 1;
            long lo = forward ? i : first;
            long hi = forward ? gap : last;
            if (forward)
            {
                Rotate(order, (int)i, (int)(last + 1), (int)(gap + 1));
            }
            else
            {
                Rotate(order, (int)first, (int)i, (int)(last + 1));
            }

            if (costFlipped < costKept)
            {
                Array.Reverse(order, (int)first, (int)len);
                for (long k = first; k < first + len; ++k)
                {
                    flipped[order[k]] = !flipped[order[k]];
                }
            }

            Refresh(lo, hi);
            // 这一段新位置两侧的连接，以及合上旧位置的连接。
            Enqueue(first - 1);
            Enqueue(first);
            Enqueue(first + len - 1);
            Enqueue(first + len);
            Enqueue(forward ? i - 1 : last);
            Enqueue(forward ? i : last + 1);
            return true;
        }

        // 取走 i..last 之后，位置 k 之前的间隙。
        static long GapBefore(long k, long i, long last) => k == last + 1 ? i - 1 : k - 1;

        // 候选按近到远试，只试比该端点处要被替换的连接更近的。
        bool Closer(int at, int q, double limit) => q != Npos && Dist(q, at) < limit;

        // 找到第一个打断位置 p 旁连接的移动就执行。
        bool ImproveAt(long p)
        {
            // 2-opt 打断进入 p 的连接，作翻转段的首连接或末连接。
            int a = PrevExit(p);
            if (a != NoPt)
            {
                double oldLink = Dist(a, EntryIdx(p));
                foreach (int q in p > 0 ? neighbors[ExitIdx(p - 1)] : startNeighbors)
                {
                    if (!Closer(a, q, oldLink))
                    {
                        break;
                    }

                    if (IsExit(q) && pos[q >> 1] >= p && Try2Opt(p, pos[q >> 1]))
                    {
                        return true;
                    }
                }

                if (p > 0)
                {
                    int en = EntryIdx(p);
                    foreach (int q in neighbors[en])
                    {
                        if (!Closer(en, q, oldLink))
                        {
                            break;
                        }

                        if (!IsExit(q) && pos[q >> 1] < p && Try2Opt(pos[q >> 1], p - 1))
                        {
                            return true;
                        }
                    }
                }
            }

            // 2-opt 打断离开 p 的连接。
            if (p + 1 < n)
            {
                int xp = ExitIdx(p);
                double oldLink = Dist(xp, EntryIdx(p + 1));
                foreach (int q in neighbors[xp])
                {
                    if (!Closer(xp, q, oldLink))
                    {
                        break;
                    }

                    if (IsExit(q) && pos[q >> 1] > p && Try2Opt(p + 1, pos[q >> 1]))
                    {
                        return true;
                    }
                }

                int en1 = EntryIdx(p + 1);
                foreach (int q in neighbors[en1])
                {
                    if (!Closer(en1, q, oldLink))
                    {
                        break;
                    }

                    if (!IsExit(q) && pos[q >> 1] <= p && Try2Opt(pos[q >> 1], p))
                    {
                        return true;
                    }
                }
            }

            // 起点或终点挨着起点的任意长一段挪到最前。
            if (p == 0)
            {
                foreach (int q in startNeighbors)
                {
                    if (q == Npos)
                    {
                        break;
                    }

                    long m = pos[q >> 1];
                    if (m == 0)
                    {
                        continue;
                    }

                    // m..k 段从起点旁进入；k..m 段在起点旁离开，翻转后放前面。
                    bool exitNear = IsExit(q);
                    for (long k = exitNear ? 1 : m; k < (exitNear ? m + 1 : n); ++k)
                    {
                        if (TryOrOpt(exitNear ? k : m, exitNear ? m : k, -1))
                        {
                            return true;
                        }
                    }
                }
            }

            // 从 p 起的段的 or-opt：挨着某段出口就放到该段之后，挨着入口就放到它之前。
            for (long last = p; last < Math.Min(p + 3, n); ++last)
            {
                if (TryOrOpt(p, last, -1))
                {
                    return true;
                }

                double removalGain = Dist(PrevExit(p), EntryIdx(p)) + Dist(ExitIdx(last), NextEntry(last)) - Dist(PrevExit(p), NextEntry(last));
                int e0 = EntryIdx(p), e1 = ExitIdx(last);
                for (int t = 0; t < 2; ++t)
                {
                    int e = t == 0 ? e0 : e1;
                    foreach (int q in neighbors[e])
                    {
                        if (!Closer(e, q, removalGain))
                        {
                            break;
                        }

                        long m = pos[q >> 1];
                        if ((m < p || m > last) && TryOrOpt(p, last, IsExit(q) ? m : GapBefore(m, p, last)))
                        {
                            return true;
                        }
                    }
                }
            }

            return false;
        }

        // 新连接可能给别处的段腾出位置，故整遍重扫直到一遍无移动。每次移动都缩短链，搜索必然结束；上限只限时间。
        for (int k = 0; k < n; ++k)
        {
            Enqueue(k);
        }

        bool movedSinceSweep = false;
        for (long moves = 0; moves < 50L * n;)
        {
            if (queue.Count == 0)
            {
                if (!movedSinceSweep)
                {
                    break;
                }

                movedSinceSweep = false;
                for (int k = 0; k < n; ++k)
                {
                    Enqueue(k);
                }
            }

            int segment = queue.Dequeue();
            queued[segment] = false;
            if (ImproveAt(pos[segment]))
            {
                ++moves;
                movedSinceSweep = true;
                Enqueue(pos[segment]);
            }
        }

        for (int k = 0; k < n; ++k)
        {
            chain[k] = (order[k], flipped[order[k]]);
        }
    }

    /// <summary>std::rotate(first, middle, last)：[middle, last) 移到 [first, middle) 之前。</summary>
    private static void Rotate(int[] a, int first, int middle, int last)
    {
        if (first == middle || middle == last)
        {
            return;
        }

        Array.Reverse(a, first, middle - first);
        Array.Reverse(a, middle, last - middle);
        Array.Reverse(a, first, last - first);
    }

    private static double Norm(double dx, double dy) => Math.Sqrt((dx * dx) + (dy * dy));
}

/// <summary>原版 NearestPoints&lt;K&gt;：约每格两点的均匀网格，返回最近的 K 个点（近者先，平局取下标小的），不足 K 个时以 <see cref="Npos"/> 补齐。</summary>
internal sealed class NearestPoints
{
    public const int Npos = -1;

    private readonly double[] _x, _y;
    private readonly int _k;
    private readonly double _ox, _oy, _cell;
    private readonly int _cols, _rows;
    private readonly int[] _first;
    private readonly int[] _index;
    private readonly (double D, int I)[] _best;

    public NearestPoints(double[] x, double[] y, int k)
    {
        _x = x;
        _y = y;
        _k = k;
        _best = new (double, int)[k];
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        for (int i = 0; i < x.Length; i++)
        {
            minX = Math.Min(minX, x[i]);
            minY = Math.Min(minY, y[i]);
            maxX = Math.Max(maxX, x[i]);
            maxY = Math.Max(maxY, y[i]);
        }

        double sx = x.Length > 0 ? maxX - minX : 0, sy = x.Length > 0 ? maxY - minY : 0;
        double count = Math.Max(x.Length, 1);
        _cell = Math.Max(Math.Sqrt(2.0 * sx * sy / count), Math.Max(sx, sy) / count);
        if (_cell <= 0.0)
        {
            _cell = 1.0;
        }

        _ox = x.Length > 0 ? minX : 0;
        _oy = x.Length > 0 ? minY : 0;
        _cols = (int)(sx / _cell) + 1;
        _rows = (int)(sy / _cell) + 1;
        _first = new int[(_cols * _rows) + 1];
        for (int i = 0; i < x.Length; i++)
        {
            ++_first[Cell(x[i], y[i]) + 1];
        }

        for (int c = 1; c < _first.Length; ++c)
        {
            _first[c] += _first[c - 1];
        }

        _index = new int[x.Length];
        int[] next = new int[_first.Length - 1];
        Array.Copy(_first, next, next.Length);
        for (int i = 0; i < x.Length; ++i)
        {
            _index[next[Cell(x[i], y[i])]++] = i;
        }
    }

    /// <summary>离 (qx, qy) 最近且被 <paramref name="filter"/> 接受的点下标写入 <paramref name="output"/>（长 K），不足处为 <see cref="Npos"/>。</summary>
    public void Query(double qx, double qy, Func<int, bool> filter, int[] output)
    {
        int found = 0;
        int k = _k;
        int cx = (int)Math.Clamp(Math.Floor((qx - _ox) / _cell), 0.0, _cols - 1);
        int cy = (int)Math.Clamp(Math.Floor((qy - _oy) / _cell), 0.0, _rows - 1);
        void Visit(int x, int y)
        {
            if (x < 0 || y < 0 || x >= _cols || y >= _rows)
            {
                return;
            }

            int c = (y * _cols) + x;
            for (int t = _first[c]; t < _first[c + 1]; ++t)
            {
                int i = _index[t];
                if (!filter(i))
                {
                    continue;
                }

                double dx = _x[i] - qx, dy = _y[i] - qy;
                (double D, int I) cand = ((dx * dx) + (dy * dy), i);
                if (found == k && !Less(cand, _best[k - 1]))
                {
                    continue;
                }

                // upper_bound：第一个大于候选者的位置。
                int at = 0;
                while (at < found && !Less(cand, _best[at]))
                {
                    at++;
                }

                for (int m = Math.Min(found, k - 1); m > at; m--)
                {
                    _best[m] = _best[m - 1];
                }

                _best[at] = cand;
                found = Math.Min(found + 1, k);
            }
        }

        // 第 r 圈以外的点至少隔 r 格。
        int maxR = Math.Max(_cols, _rows);
        for (int r = 0; r <= maxR; ++r)
        {
            if (r == 0)
            {
                Visit(cx, cy);
            }

            for (int d = -r; d <= r && r > 0; ++d)
            {
                Visit(cx + d, cy - r);
                Visit(cx + d, cy + r);
                if (d != -r && d != r)
                {
                    Visit(cx - r, cy + d);
                    Visit(cx + r, cy + d);
                }
            }

            double rc = r * _cell;
            if (found == k && _best[k - 1].D <= rc * rc)
            {
                break;
            }
        }

        for (int t = 0; t < k; ++t)
        {
            output[t] = t < found ? _best[t].I : Npos;
        }
    }

    private static bool Less((double D, int I) a, (double D, int I) b) => a.D < b.D || (a.D == b.D && a.I < b.I);

    private int Cell(double px, double py)
    {
        int x = Math.Clamp((int)((px - _ox) / _cell), 0, _cols - 1);
        int y = Math.Clamp((int)((py - _oy) / _cell), 0, _rows - 1);
        return (y * _cols) + x;
    }
}
