using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Paths;

/// <summary>点的路线后处理照参照实现自行实现（chain_points_with_postprocessing、tsp_remove_crossings 已换成 OrcaSlicer 2.5.2 版，另加
/// tsp_exact_cycle、improve_cycle_by_or_opt）。路线按闭合环处理；起点在下标 0，各操作都不移动它。</summary>
internal static class OrderingStrategies
{
    /// <summary>
    /// 原版 chain_points_with_postprocessing：≤ 10 个点精确求最短环（<see cref="TspExactCycle"/>），给了起点时从离起点最近的点出发、朝较近的邻点走；
    /// 更多点时最近邻链后交替 2-opt、or-opt（<see cref="ImproveCycleByOrOpt"/>）与去交叉至多 3 轮。未给起点时再旋转使闭合边最短。
    /// </summary>
    internal static List<int> ChainPointsWithPostprocessing(IReadOnlyList<Point2> points, Point2? startNear)
    {
        List<int> path;
        if (points.Count <= 10)
        {
            path = TspExactCycle(points);
            if (startNear is Point2 sn && path.Count > 2)
            {
                double DistTo(int a, Point2 b)
                {
                    double dx = points[a].X - b.X, dy = points[a].Y - b.Y;
                    return (dx * dx) + (dy * dy);
                }

                int minAt = 0;
                for (int k = 1; k < path.Count; k++)
                {
                    if (DistTo(path[k], sn) < DistTo(path[minAt], sn))
                    {
                        minAt = k;
                    }
                }

                Rotate(path, minAt);
                if (DistTo(path[^1], points[path[0]]) < DistTo(path[1], points[path[0]]))
                {
                    path.Reverse(1, path.Count - 1);
                }
            }
        }
        else
        {
            path = ShortestPath.ChainPoints(points, startNear);
            for (int iter = 0; iter < 3; ++iter)
            {
                bool improved = TwoOptImprove(path, points);
                improved |= ImproveCycleByOrOpt(path, points);
                improved |= RemoveCrossings(path, points);
                if (!improved)
                {
                    break;
                }
            }
        }

        if (startNear is null)
        {
            RotateMinimizeClosing(path, points);
        }

        return path;
    }

    /// <summary>原版 tsp_exact_cycle：从点 0 出发经过全部点的最短环，按子集动态规划；只用于少量点。</summary>
    internal static List<int> TspExactCycle(IReadOnlyList<Point2> centers)
    {
        int n = centers.Count;
        var path = new List<int>(n);
        for (int i = 0; i < n; i++)
        {
            path.Add(i);
        }

        if (n <= 3)
        {
            return path;
        }

        // 状态 mask * m + j：点 0 之后已走 mask 中的点 1..m，最后一个为 j + 1。
        int m = n - 1;
        if (m > 16)
        {
            throw new ArgumentOutOfRangeException(nameof(centers), "tsp_exact_cycle supports at most 17 points");
        }

        double[] cost = new double[(1 << m) * m];
        int[] from = new int[cost.Length];
        Array.Fill(cost, double.MaxValue);
        Array.Fill(from, -1);
        double Dist(int a, int b)
        {
            double dx = (double)centers[a].X - centers[b].X, dy = (double)centers[a].Y - centers[b].Y;
            return Math.Sqrt((dx * dx) + (dy * dy));
        }

        for (int j = 0; j < m; ++j)
        {
            cost[((1 << j) * m) + j] = Dist(0, j + 1);
        }

        for (int mask = 1; mask < (1 << m); ++mask)
        {
            for (int j = 0; j < m; ++j)
            {
                double c = cost[(mask * m) + j];
                if (c < double.MaxValue)
                {
                    for (int k = 0; k < m; ++k)
                    {
                        if (((mask >> k) & 1) == 0)
                        {
                            int next = ((mask | (1 << k)) * m) + k;
                            double nc = c + Dist(j + 1, k + 1);
                            if (nc < cost[next])
                            {
                                cost[next] = nc;
                                from[next] = (mask * m) + j;
                            }
                        }
                    }
                }
            }
        }

        int full = (1 << m) - 1;
        int best = full * m;
        for (int j = 1; j < m; ++j)
        {
            if (cost[(full * m) + j] + Dist(j + 1, 0) < cost[best] + Dist((best % m) + 1, 0))
            {
                best = (full * m) + j;
            }
        }

        for (int s = best, k = n; k-- > 1; s = from[s])
        {
            path[k] = (s % m) + 1;
        }

        return path;
    }

    /// <summary>原版 improve_cycle_by_or_opt：把环上至多 3 个连续点挪到离该段某端最近的 8 个点之一的旁边（翻转或不翻），直到不能再缩短环。path[0] 不动。有移动时返回真。</summary>
    internal static bool ImproveCycleByOrOpt(List<int> path, IReadOnlyList<Point2> points)
    {
        int pn = path.Count;
        if (pn < 5)
        {
            return false;
        }

        double[] cx = new double[points.Count], cy = new double[points.Count];
        for (int i = 0; i < points.Count; ++i)
        {
            cx[i] = points[i].X;
            cy[i] = points[i].Y;
        }

        const int K = 8;
        var grid = new NearestPoints(cx, cy, K);
        int[] pos = new int[points.Count];
        void Refresh()
        {
            for (int k = 0; k < pn; ++k)
            {
                pos[path[k]] = k;
            }
        }

        Refresh();
        double D(int a, int b)
        {
            int pa = path[a % pn], pb = path[b % pn];
            double dx = cx[pa] - cx[pb], dy = cy[pa] - cy[pb];
            return Math.Sqrt((dx * dx) + (dy * dy));
        }

        const double Eps = 100; // SCALED_EPSILON
        int[] q8 = new int[K];
        var run = new List<int>(3);
        bool improved = false;
        for (bool moved = true; moved;)
        {
            moved = false;
            for (int len = 1; len <= 3; ++len)
            {
                for (int i = 1; i + len <= pn; ++i)
                {
                    // 段 path[i..last] 放到 path[k] 与 path[k + 1] 之间。移动后本段其余候选原版都跳过（applied），这里直接停。
                    int last = i + len - 1;
                    double removal = D(i - 1, i) + D(last, last + 1) - D(i - 1, last + 1);
                    if (removal <= Eps)
                    {
                        continue;
                    }

                    bool applied = false;
                    int end0 = path[i], end1 = path[last];
                    for (int t = 0; t < 2 && !applied; ++t)
                    {
                        int end = t == 0 ? end0 : end1;
                        grid.Query(cx[end], cy[end], idx => idx != end, q8);
                        foreach (int q in q8)
                        {
                            if (applied)
                            {
                                break;
                            }

                            for (int u = 0; u < 2; ++u)
                            {
                                int k = q == NearestPoints.Npos ? pn : u == 0 ? (pos[q] + pn - 1) % pn : pos[q];
                                if (k == pn || (k + 1 >= i && k <= last))
                                {
                                    continue;
                                }

                                double baseLen = D(k, k + 1);
                                double kept = D(k, i) + D(last, k + 1) - baseLen;
                                double reversed = D(k, last) + D(i, k + 1) - baseLen;
                                if (Math.Min(kept, reversed) > removal - Eps)
                                {
                                    continue;
                                }

                                run.Clear();
                                run.AddRange(path.GetRange(i, len));
                                if (reversed < kept)
                                {
                                    run.Reverse();
                                }

                                path.RemoveRange(i, len);
                                path.InsertRange(k < i ? k + 1 : k + 1 - len, run);
                                Refresh();
                                applied = moved = improved = true;
                                break;
                            }
                        }
                    }
                }
            }
        }

        return improved;
    }

    /// <summary>原版 order_points_with_strategy：缺省与按物体列表都走 <see cref="ChainPointsWithPostprocessing"/>；蛇形走 <see
    /// cref="RunSnake"/>；最短路两者都算，取闭合环总长最短的，平局取最长边小的，再平局取前者（最近邻）。</summary>
    internal static List<int> OrderPointsWithStrategy(IReadOnlyList<Point2> points, IslandOrder order, Point2? startNear)
    {
        if (points.Count == 0)
        {
            return [];
        }

        if (order is not (IslandOrder.Snake or IslandOrder.BestOf))
        {
            return ChainPointsWithPostprocessing(points, startNear);
        }

        if (order == IslandOrder.Snake)
        {
            return RunSnake(points, startNear);
        }

        List<int>[] candidates = [ChainPointsWithPostprocessing(points, startNear), RunSnake(points, startNear)];
        int best = 0;
        double bestLen = double.MaxValue, bestEdge = double.MaxValue;
        for (int i = 0; i < candidates.Length; i++)
        {
            (double len, double edge) = CycleMetrics(candidates[i], points);
            if (len < bestLen || (len == bestLen && edge < bestEdge))
            {
                bestLen = len;
                bestEdge = edge;
                best = i;
            }
        }

        return candidates[best];
    }

    /// <summary>原版 run_snake：蛇形后，给了起点时旋转使离起点最近的点（平局取下标小的）居首，否则旋转使闭合边最短。</summary>
    private static List<int> RunSnake(IReadOnlyList<Point2> points, Point2? startNear)
    {
        List<int> path = SnakeCore(points);
        if (startNear is Point2 s && path.Count > 0)
        {
            int bestStart = 0;
            double bestD2 = double.MaxValue;
            for (int k = 0; k < points.Count; k++)
            {
                double dx = points[k].X - (double)s.X, dy = points[k].Y - (double)s.Y;
                double d2 = (dx * dx) + (dy * dy);
                if (d2 < bestD2)
                {
                    bestD2 = d2;
                    bestStart = k;
                }
            }

            int at = path.IndexOf(bestStart);
            if (at > 0)
            {
                Rotate(path, at);
            }
        }
        else
        {
            RotateMinimizeClosing(path, points);
        }

        return path;
    }

    /// <summary>原版 snake_core：分行蛇形，再交替 2-opt 与去交叉至多 3 轮。</summary>
    internal static List<int> SnakeCore(IReadOnlyList<Point2> c)
    {
        if (c.Count == 0)
        {
            return [];
        }

        List<int> path = RowSerpentinePath(c);
        for (int iter = 0; iter < 3; ++iter)
        {
            bool improved = TwoOptImprove(path, c);
            improved |= RemoveCrossings(path, c);
            if (!improved)
            {
                break;
            }
        }

        return path;
    }

    // 原版 row_serpentine_path（fraction_of_y_range = 0.02，min_threshold_um = 1e4）：按 Y 分行，行内按 X 排，逐行取离上一行末点近的一端接上。
    private static List<int> RowSerpentinePath(IReadOnlyList<Point2> c)
    {
        int n = c.Count;
        var sortedYs = new double[n];
        for (int i = 0; i < n; i++)
        {
            sortedYs[i] = c[i].Y;
        }

        StableSort.Sort(sortedYs);
        double threshold = RowThreshold(sortedYs, sortedYs[0], sortedYs[^1], n, 0.02, 1e4);

        // group_into_rows：floor(y / 阈值) 为行键，行内保持下标次序；行按平均 Y 升序。
        var byKey = new SortedDictionary<long, List<int>>(); // 原版 unordered_map 之后按平均 Y 排序，键序不影响结果
        for (int i = 0; i < n; i++)
        {
            long key = (long)Math.Floor(c[i].Y / threshold);
            if (!byKey.TryGetValue(key, out List<int>? row))
            {
                byKey.Add(key, row = []);
            }

            row.Add(i);
        }

        var rows = new List<(double AvgY, List<int> Indices)>(byKey.Count);
        foreach (List<int> indices in byKey.Values)
        {
            double sum = 0.0;
            foreach (int i in indices)
            {
                sum += c[i].Y;
            }

            rows.Add((sum / indices.Count, indices));
        }

        StableSort.Sort(rows, Comparer<(double AvgY, List<int> Indices)>.Create((a, b) => a.AvgY.CompareTo(b.AvgY)));

        // build_serpentine_path：行内按 X 升序（平局保持下标次序）；第 2 行起比较上一末点到行首、行尾的距离平方，不大于则正向接。
        var path = new List<int>(n);
        for (int ri = 0; ri < rows.Count; ri++)
        {
            List<int> row = rows[ri].Indices;
            int[] sorted = [.. row];
            StableSortByX(sorted, c);
            if (ri == 0)
            {
                path.AddRange(sorted);
                continue;
            }

            Point2 prev = c[path[^1]];
            double dl = Dist2(prev, c[sorted[0]]), dr = Dist2(prev, c[sorted[^1]]);
            if (dl <= dr)
            {
                path.AddRange(sorted);
            }
            else
            {
                for (int k = sorted.Length - 1; k >= 0; k--)
                {
                    path.Add(sorted[k]);
                }
            }
        }

        return path;
    }

    // 原版 compute_row_threshold：去掉 1 个坐标单位以内的相邻 Y 后取相邻差；有行结构时取差的一半（中位差小于最小差的 1.5 倍时取最小差的一半），否则取 Y 跨度的比例与下限中的大者。
    private static double RowThreshold(double[] sortedYs, double yMin, double yMax, int n, double fraction, double minThreshold)
    {
        const double MinGapFilter = 1.0;
        var unique = new List<double>(sortedYs.Length) { sortedYs[0] };
        for (int i = 1; i < sortedYs.Length; i++)
        {
            if (sortedYs[i] - sortedYs[i - 1] > MinGapFilter)
            {
                unique.Add(sortedYs[i]);
            }
        }

        double fallback = (yMax - yMin) * fraction;
        if (unique.Count <= 1)
        {
            return Math.Max(fallback, minThreshold);
        }

        var gaps = new double[unique.Count - 1];
        for (int i = 1; i < unique.Count; i++)
        {
            gaps[i - 1] = unique[i] - unique[i - 1];
        }

        StableSort.Sort(gaps);
        double median = gaps[gaps.Length / 2];
        double minGap = gaps[0];
        double threshold = median < minGap * 1.5 ? minGap * 0.5 : median * 0.5;
        bool rowStructure = unique.Count * 2 <= n || gaps[^1] < minGap * 2.0;
        return rowStructure ? threshold : Math.Max(fallback, minThreshold);
    }

    private static void StableSortByX(int[] idx, IReadOnlyList<Point2> c)
    {
        for (int i = 1; i < idx.Length; i++)
        {
            int v = idx[i];
            int j = i - 1;
            while (j >= 0 && c[idx[j]].X > c[v].X)
            {
                idx[j + 1] = idx[j];
                j--;
            }

            idx[j + 1] = v;
        }
    }

    private static double Dist2(Point2 a, Point2 b)
    {
        double dx = a.X - (double)b.X, dy = a.Y - (double)b.Y;
        return (dx * dx) + (dy * dy);
    }

    // 原版 tsp_cycle_path_length、tsp_max_edge_length（含闭合边；少于 2 点为 0）。
    private static (double Length, double MaxEdge) CycleMetrics(List<int> path, IReadOnlyList<Point2> c)
    {
        if (path.Count < 2)
        {
            return (0.0, 0.0);
        }

        double total = 0.0, mx = 0.0;
        for (int i = 0; i < path.Count; i++)
        {
            double d = Math.Sqrt(Dist2(c[path[i]], c[path[(i + 1) % path.Count]]));
            total += d;
            if (d > mx)
            {
                mx = d;
            }
        }

        return (total, mx);
    }

    private static void Rotate(List<int> path, int first)
    {
        var rotated = new List<int>(path.Count);
        rotated.AddRange(path.GetRange(first, path.Count - first));
        rotated.AddRange(path.GetRange(0, first));
        path.Clear();
        path.AddRange(rotated);
    }

    /// <summary>原版 tsp_2opt_improve（每遍取增益最大的一对边翻转，至多 <paramref name="maxPasses"/> 遍）。</summary>
    internal static bool TwoOptImprove(List<int> path, IReadOnlyList<Point2> c, int maxPasses = 10)
    {
        int pn = path.Count;
        if (pn <= 2)
        {
            return false;
        }

        double[] el = new double[pn], elsq = new double[pn];
        void Recompute()
        {
            for (int i = 0; i < pn; ++i)
            {
                int ni = (i + 1) % pn;
                double dx = c[path[i]].X - (double)c[path[ni]].X, dy = c[path[i]].Y - (double)c[path[ni]].Y;
                elsq[i] = (dx * dx) + (dy * dy);
                el[i] = Math.Sqrt(elsq[i]);
            }
        }

        Recompute();
        bool improved = false;
        for (int pass = 0; maxPasses <= 0 || pass < maxPasses; ++pass)
        {
            int bestI = pn, bestJ = pn;
            double bestGain = 0;
            for (int i = 0; i < pn; ++i)
            {
                Point2 pi = c[path[i]], pin = c[path[(i + 1) % pn]];
                double di = el[i], disq = elsq[i];
                for (int j = i + 2; j < pn; ++j)
                {
                    int jn = (j + 1) % pn;
                    if (i == 0 && jn == 0)
                    {
                        continue;
                    }

                    Point2 pj = c[path[j]], pjn = c[path[jn]];
                    double dj = el[j];
                    double ax = pj.X - (double)pi.X, ay = pj.Y - (double)pi.Y;
                    double bx = pjn.X - (double)pin.X, by = pjn.Y - (double)pin.Y;
                    double newAsq = (ax * ax) + (ay * ay);
                    double newBsq = (bx * bx) + (by * by);
                    if (newAsq >= disq && newBsq >= elsq[j])
                    {
                        continue;
                    }

                    double gain = di + dj - Math.Sqrt(newAsq) - Math.Sqrt(newBsq);
                    if (gain > bestGain)
                    {
                        bestGain = gain;
                        bestI = i;
                        bestJ = j;
                    }
                }
            }

            if (bestI == pn)
            {
                break;
            }

            improved = true;
            path.Reverse(bestI + 1, bestJ - bestI);
            Recompute();
        }

        return improved;
    }

    /// <summary>
    /// 原版 tsp_remove_crossings：找第一对相交的非相邻边（含闭合边），翻转其间的路线，重扫，至多 pn² 次。点多（≥ 500）时边按包围盒落入均匀网格，只与同格的边比较，找到的仍是同一对（i 最小，再 j 最小）。
    /// 路线一旦重复，此后周期往复，只再走到跑满上限时会停的那个状态（2.5.2 的循环检测，结果与跑满上限相同）。
    /// </summary>
    internal static bool RemoveCrossings(List<int> path, IReadOnlyList<Point2> c)
    {
        int pn = path.Count;
        if (pn <= 3)
        {
            return false;
        }

        int nEdges = pn;
        (int I, int J) Find()
        {
            for (int i = 0; i < nEdges; ++i)
            {
                Point2 ai = c[path[i]], bi = c[path[(i + 1) % pn]];
                for (int j = i + 2; j < nEdges; ++j)
                {
                    if (i == 0 && j == pn - 1)
                    {
                        continue;
                    }

                    Point2 aj = c[path[j]], bj = c[path[(j + 1) % pn]];
                    if (!BoxesOverlap(ai, bi, aj, bj))
                    {
                        continue;
                    }

                    if (SegmentsIntersect(ai, bi, aj, bj))
                    {
                        return (i, j);
                    }
                }
            }

            return (-1, -1);
        }

        // 点多时同一扫描，边按包围盒分入均匀网格（包围盒有重叠的两条边必有共同格子）。
        const int GridMinSize = 500;
        long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
        foreach (int idx in path)
        {
            minX = Math.Min(minX, c[idx].X);
            minY = Math.Min(minY, c[idx].Y);
            maxX = Math.Max(maxX, c[idx].X);
            maxY = Math.Max(maxY, c[idx].Y);
        }

        int gridN = Math.Clamp((int)Math.Sqrt((double)pn), 1, 256);
        long cellW = Math.Max(1L, ((maxX - minX) / gridN) + 1);
        long cellH = Math.Max(1L, ((maxY - minY) / gridN) + 1);
        List<int>[]? edgeCells = null;

        (int I, int J) FindGrid()
        {
            if (edgeCells is null)
            {
                edgeCells = new List<int>[gridN * gridN];
                for (int t = 0; t < edgeCells.Length; t++)
                {
                    edgeCells[t] = [];
                }
            }

            foreach (List<int> cell in edgeCells)
            {
                cell.Clear();
            }

            for (int j = 0; j < nEdges; ++j)
            {
                (int x0, int x1, int y0, int y1) = CellRange(c[path[j]], c[path[(j + 1) % pn]]);
                for (int y = y0; y <= y1; ++y)
                {
                    for (int x = x0; x <= x1; ++x)
                    {
                        edgeCells[(y * gridN) + x].Add(j);
                    }
                }
            }

            for (int i = 0; i < nEdges; ++i)
            {
                Point2 ai = c[path[i]], bi = c[path[(i + 1) % pn]];
                int firstJ = int.MaxValue;
                (int x0, int x1, int y0, int y1) = CellRange(ai, bi);
                for (int y = y0; y <= y1; ++y)
                {
                    for (int x = x0; x <= x1; ++x)
                    {
                        foreach (int j in edgeCells[(y * gridN) + x])
                        {
                            if (j < i + 2 || j >= firstJ)
                            {
                                continue;
                            }

                            // 跳过 (0, pn−1)：边 (0,1) 与 (pn−1,0) 共点 0。
                            if (i == 0 && j == pn - 1)
                            {
                                continue;
                            }

                            Point2 aj = c[path[j]], bj = c[path[(j + 1) % pn]];
                            if (!BoxesOverlap(ai, bi, aj, bj))
                            {
                                continue;
                            }

                            if (SegmentsIntersect(ai, bi, aj, bj))
                            {
                                firstJ = j;
                            }
                        }
                    }
                }

                if (firstJ != int.MaxValue)
                {
                    return (i, firstJ);
                }
            }

            return (-1, -1);
        }

        (int X0, int X1, int Y0, int Y1) CellRange(Point2 a, Point2 b) => (
            (int)((Math.Min(a.X, b.X) - minX) / cellW), (int)((Math.Max(a.X, b.X) - minX) / cellW),
            (int)((Math.Min(a.Y, b.Y) - minY) / cellH), (int)((Math.Max(a.Y, b.Y) - minY) / cellH));

        // 原版 static_cast<int>(pn * pn)。
        int maxIters = unchecked((int)((ulong)pn * (ulong)pn));
        bool improved = false;

        // 翻转两条只相切或共线重叠的边不一定能消掉相交，规则排布的岛（平铺纹理、零件阵列）上会在同几种次序间往复到上限。
        // 次序一旦重复，此后便是周期性的，只走到跑满上限时会停的那个次序。
        var seenPaths = new Dictionary<ulong, int>(); // 路线散列 -> 到达时已做的翻转数
        ulong PathHash()
        {
            ulong h = 1469598103934665603UL; // FNV-1a
            foreach (int idx in path)
            {
                h = unchecked((h ^ (ulong)idx) * 1099511628211UL);
            }

            return h;
        }

        bool ReverseFirstCrossing()
        {
            (int ci, int cj) = pn >= GridMinSize ? FindGrid() : Find();
            if (ci < 0)
            {
                return false;
            }

            path.Reverse(ci + 1, cj - ci);
            return true;
        }

        seenPaths.Add(PathHash(), 0);
        for (int iter = 1; iter <= maxIters && ReverseFirstCrossing(); ++iter)
        {
            improved = true;
            ulong h = PathHash();
            if (!seenPaths.TryAdd(h, iter))
            {
                for (int steps = (maxIters - iter) % (iter - seenPaths[h]); steps > 0; --steps)
                {
                    ReverseFirstCrossing();
                }

                break;
            }
        }

        return improved;
    }

    /// <summary>原版 tsp_rotate_minimize_closing：旋转使首尾（闭合边）最短，平局取先遇到的。</summary>
    internal static void RotateMinimizeClosing(List<int> path, IReadOnlyList<Point2> c)
    {
        int pn = path.Count;
        int best = 0;
        double bestD = double.MaxValue;
        for (int start = 0; start < pn; ++start)
        {
            int last = (start + pn - 1) % pn;
            double dx = c[path[start]].X - (double)c[path[last]].X, dy = c[path[start]].Y - (double)c[path[last]].Y;
            double d2 = (dx * dx) + (dy * dy);
            if (d2 < bestD)
            {
                bestD = d2;
                best = start;
            }
        }

        if (best > 0)
        {
            var rotated = new List<int>(pn);
            rotated.AddRange(path.GetRange(best, pn - best));
            rotated.AddRange(path.GetRange(0, best));
            path.Clear();
            path.AddRange(rotated);
        }
    }

    private static bool BoxesOverlap(Point2 a, Point2 b, Point2 c, Point2 d) =>
        !(Math.Max(a.X, b.X) < Math.Min(c.X, d.X) || Math.Max(c.X, d.X) < Math.Min(a.X, b.X)
          || Math.Max(a.Y, b.Y) < Math.Min(c.Y, d.Y) || Math.Max(c.Y, d.Y) < Math.Min(a.Y, b.Y));

    /// <summary>原版 Geometry::segments_intersect（整数叉积判符号；共线时按 i 段的长轴投影判重叠）。</summary>
    internal static bool SegmentsIntersect(Point2 ip1, Point2 ip2, Point2 jp1, Point2 jp2)
    {
        static (int, int) Signs(Point2 p1, Point2 p2, Point2 q1, Point2 q2)
        {
            long ivx = p2.X - p1.X, ivy = p2.Y - p1.Y;
            long t1 = (ivx * (q1.Y - p1.Y)) - (ivy * (q1.X - p1.X));
            long t2 = (ivx * (q2.Y - p1.Y)) - (ivy * (q2.X - p1.X));
            return (Math.Sign(t1), Math.Sign(t2));
        }

        (int s1a, int s1b) = Signs(ip1, ip2, jp1, jp2);
        (int s2a, int s2b) = Signs(jp1, jp2, ip1, ip2);
        int test1 = s1a * s1b, test2 = s2a * s2b;
        if (test1 <= 0 && test2 <= 0)
        {
            if (test1 != 0 || test2 != 0)
            {
                return true;
            }

            if (s1a == 0 && s1b == 0)
            {
                long vx = ip2.X - ip1.X, vy = ip2.Y - ip1.Y;
                bool axisX = Math.Abs(vx) > Math.Abs(vy);
                long i = axisX ? ip1.X : ip1.Y, j = axisX ? ip2.X : ip2.Y, k = axisX ? jp1.X : jp1.Y, l = axisX ? jp2.X : jp2.Y;
                if (i > j)
                {
                    (i, j) = (j, i);
                }

                if (k > l)
                {
                    (k, l) = (l, k);
                }

                return (k >= i && k <= j) || (i >= k && i <= l);
            }
        }

        return false;
    }
}

/// <summary>岛级路线的策略（原版 <c>print_order</c>）。</summary>
internal enum IslandOrder
{
    /// <summary>default：最近邻 + 2-opt + 去交叉。</summary>
    Default,

    /// <summary>as_obj_list：不走岛级路线，按物体列表次序逐实例访问。</summary>
    AsObjectList,

    /// <summary>best_of：最近邻与蛇形取短者。</summary>
    BestOf,

    /// <summary>snake：分行蛇形 + 2-opt。</summary>
    Snake,
}
