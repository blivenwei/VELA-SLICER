using System;
using System.Collections.Generic;
using SlicerNet.Core.Mdl;

namespace SlicerNet.Core.Slicing;

public readonly record struct HeightRangeInterval(long LoNm, long HiNm, int? Source);

/// <summary>
/// 高度范围的规范化与层归属。
/// 〔照 Lix：PrintApply.cpp <c>LayerRanges::assign</c>；bbs_3mf.cpp 范围按 (min, max) 存入有序映射，同键后者覆盖；
/// PrintObjectSlice.cpp 层按切片高度落入 [lo, hi)〕
/// </summary>
public static class HeightRangeIntervals
{
    public const long EpsilonNm = 100;

    /// <summary>
    /// 把范围列表变成从 0 起、首尾相接、互不重叠的段，最后一段延伸到 <see cref="long.MaxValue"/>：按 (min, max) 升序，完全相同的只留文件中最后一个；
    /// 依次处理每个 max &gt; last 的范围，min 前有空隙（&gt; ε）先补空隙段，再取 [last, max) 归该范围；末段为空隙时延伸到无穷，否则另补 [last, ∞) 空隙。
    /// min ≥ max 的范围不出段，但可能推进下界，与原版相同。
    /// </summary>
    public static HeightRangeInterval[] Normalize(IReadOnlyList<HeightRange> ranges)
    {
        ArgumentNullException.ThrowIfNull(ranges);
        var sorted = new SortedDictionary<(long Min, long Max), int>();
        for (int k = 0; k < ranges.Count; k++)
        {
            sorted[(ranges[k].MinNm, ranges[k].MaxNm)] = k;
        }

        var result = new List<HeightRangeInterval>();
        long last = 0;
        foreach (((long min, long max), int k) in sorted)
        {
            if (max <= last)
            {
                continue;
            }

            long lo = Math.Max(min, 0);
            if (lo > last + EpsilonNm)
            {
                result.Add(new HeightRangeInterval(last, lo, null));
                last = lo;
            }

            if (max > last + EpsilonNm)
            {
                result.Add(new HeightRangeInterval(last, max, k));
                last = max;
            }
        }

        if (result.Count == 0)
        {
            result.Add(new HeightRangeInterval(0, long.MaxValue, null));
        }
        else if (result[^1].Source is null)
        {
            result[^1] = result[^1] with { HiNm = long.MaxValue };
        }
        else
        {
            result.Add(new HeightRangeInterval(result[^1].HiNm, long.MaxValue, null));
        }

        return [.. result];
    }

    /// <summary>切片高度 <paramref name="sliceZNm"/>（物体坐标）所在段的下标：lo ≤ z &lt; hi；z &lt; 0 时为第 0 段。</summary>
    public static int IndexOf(ReadOnlySpan<HeightRangeInterval> intervals, long sliceZNm)
    {
        int lo = 0, hi = intervals.Length - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >> 1;
            if (intervals[mid].LoNm <= sliceZNm)
            {
                lo = mid;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return lo;
    }
}
