using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;

namespace SlicerNet.Core.ToolChange.Type1;

/// <summary>
/// type1 塔的层内次序按真实冲刷矩阵求最小冲刷（照译原版 <c>get_extruders_order</c> 及其三种解法，Lix 3bd21e04 ToolOrderUtils.cpp）。
/// 前瞻条件：本层与下一层都不多于 5 个。算术照原版用 float（矩阵项、累计）；贪心的当前最小值照原版记为 int。
/// 非 BBL 机型不分组（<c>maps_without_group</c> 全 0），矩阵取第 0 个喷嘴的一块（已乘倍率，见 <see cref="Type1Flush.SortMatrix"/>）。
/// </summary>
internal static class Type1Order
{
    /// <summary>原版只在本层与下一层的耗材都不多于此数时前瞻。</summary>
    public const int MaxForecast = 5;

    /// <summary>不前瞻时多于此数改用贪心。</summary>
    public const int MaxDp = 20;

    /// <summary>
    /// 一层的次序（原版 <c>get_extruders_order</c>）。<paramref name="current"/> 与 <paramref name="next"/> 均为耗材号（0 起），<paramref name="current"/> 升序传入
    /// （原版 <c>collect_filaments_in_groups</c> 按 <c>filament_lists</c> 即号升序收集）。返回耗材号序列。
    /// </summary>
    public static int[] Order(float[][] wipe, IReadOnlyList<int> current, IReadOnlyList<int> next, int? start)
    {
        ArgumentNullException.ThrowIfNull(wipe);
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(next);
        if (current.Count == 0)
        {
            return [];
        }

        // 矩阵比层内耗材号短时原样返回（upstream 236f0d350b）。
        int n = wipe.Length;
        bool Out(IReadOnlyList<int> ids)
        {
            foreach (int id in ids)
            {
                if (id >= n)
                {
                    return true;
                }
            }

            return false;
        }

        if (Out(current) || Out(next) || (start is int s0 && s0 >= n))
        {
            return [.. current];
        }

        if (current.Count == 1)
        {
            return [current[0]];
        }

        bool forecast = current.Count <= MaxForecast && next.Count <= MaxForecast;
        if (forecast)
        {
            return WithForecast(wipe, [.. current], [.. next], start);
        }

        return current.Count <= MaxDp ? Dp(wipe, [.. current], start) : Greedy(wipe, [.. current], start);
    }

    internal static int[] Greedy(float[][] wipe, int[] layer, int? start)
    {
        var best = new List<int>(layer.Length);
        var visited = new bool[layer.Length];
        int? prev = start;
        for (int left = layer.Length; left > 0; left--)
        {
            if (prev is null)
            {
                prev = layer[Array.IndexOf(visited, false)];
            }

            int p = prev.Value;
            int target = -1;
            int targetCost = int.MaxValue;
            for (int k = 0; k < visited.Length; k++)
            {
                if (!visited[k])
                {
                    float w = wipe[p][layer[k]];
                    if (w < targetCost || (w == targetCost && p == layer[k]))
                    {
                        target = k;
                        targetCost = (int)w;
                    }
                }
            }

            best.Add(layer[target]);
            prev = layer[target];
            visited[target] = true;
        }

        return [.. best];
    }

    internal static int[] WithForecast(float[][] wipe, int[] cur, int[] nxt, int? start)
    {
        StableSort.Sort(cur);
        StableSort.Sort(nxt);
        float bestCost = float.MaxValue;
        int bestChange = int.MaxValue;
        int[] bestSeq = [];
        do
        {
            int? prev1 = start;
            float curCost = 0;
            foreach (int f in cur)
            {
                if (prev1 is int p)
                {
                    curCost += wipe[p][f];
                }

                prev1 = f;
            }

            if (curCost > bestCost)
            {
                continue;
            }

            do
            {
                int? prev2 = prev1;
                float total = curCost;
                int change = ChangeCount(cur, nxt, start);
                foreach (int f in nxt)
                {
                    if (prev2 is int p)
                    {
                        total += wipe[p][f];
                    }

                    prev2 = f;
                }

                if (total < bestCost || (total == bestCost && change < bestChange))
                {
                    bestCost = total;
                    bestSeq = (int[])cur.Clone();
                    bestChange = change;
                }
            }
            while (NextPermutation(nxt));
        }
        while (NextPermutation(cur));

        return bestSeq;
    }

    private static int ChangeCount(int[] cur, int[] nxt, int? start)
    {
        int count = 0;
        int? prev = start;
        foreach (int[] seq in (int[][])[cur, nxt])
        {
            foreach (int f in seq)
            {
                if (prev is int p && p != f)
                {
                    count++;
                }

                prev = f;
            }
        }

        return count;
    }

    internal static int[] Dp(float[][] wipe, int[] all, int? start)
    {
        var list = new List<int>(all);
        bool added = false;
        int startId;
        if (start is int s)
        {
            int at = list.IndexOf(s);
            if (at < 0)
            {
                list.Insert(0, s);
                added = true;
            }
            else
            {
                (list[0], list[at]) = (list[at], list[0]);
            }

            startId = s;
        }
        else
        {
            startId = list[0];
        }

        int m = list.Count;
        int iterations = 1 << m;
        int final = iterations - 1;
        var cache = new float[iterations][];
        var prev = new int[iterations][];
        for (int i = 0; i < iterations; i++)
        {
            cache[i] = new float[m];
            prev[i] = new int[m];
            Array.Fill(cache[i], float.MaxValue);
            Array.Fill(prev[i], -1);
        }

        cache[1][0] = 0f;
        for (int state = 0; state < iterations; state++)
        {
            if ((state & 1) == 0)
            {
                continue;
            }

            for (int target = 0; target < m; target++)
            {
                if (((state >> target) & 1) == 0)
                {
                    continue;
                }

                for (int mid = 0; mid < m; mid++)
                {
                    if (((state >> mid) & 1) != 0)
                    {
                        float tmp = cache[state - (1 << target)][mid] + wipe[list[mid]][list[target]];
                        if (cache[state][target] > tmp)
                        {
                            cache[state][target] = tmp;
                            prev[state][target] = mid;
                        }
                    }
                }
            }
        }

        float cost = float.MaxValue;
        int dst = 0;
        for (int d = 0; d < m; d++)
        {
            if (list[d] != startId && cost > cache[final][d])
            {
                cost = cache[final][d];
                dst = d;
            }
        }

        var path = new List<int>(m);
        int curState = final;
        int point = dst;
        while (point != -1)
        {
            path.Add(list[point]);
            int mid = prev[curState][point];
            curState -= 1 << point;
            point = mid;
        }

        if (added)
        {
            path.RemoveAt(path.Count - 1);
        }

        path.Reverse();
        return [.. path];
    }

    /// <summary><c>std::next_permutation</c>：升到下一个字典序排列，已是最大时变回升序并返回假。</summary>
    internal static bool NextPermutation(int[] a)
    {
        int i = a.Length - 1;
        while (i > 0 && a[i - 1] >= a[i])
        {
            i--;
        }

        if (i <= 0)
        {
            Array.Reverse(a);
            return false;
        }

        int j = a.Length - 1;
        while (a[j] <= a[i - 1])
        {
            j--;
        }

        (a[i - 1], a[j]) = (a[j], a[i - 1]);
        Array.Reverse(a, i, a.Length - i);
        return true;
    }
}
