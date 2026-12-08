using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace SlicerNet.Core.Numerics;

/// <summary>
/// MSVC STL（x64）里平局次序或取数方式由实现决定的几个算法，逐行照译，使结果与官方 Snapmaker Orca 2.4.1 的 Windows 构建（MSVC 14.44）相同。
/// 出处：MSVC STL 14.42 `algorithm`、`__msvc_heap_algorithms.hpp`、`random`。各函数的结果已与 cl 19.42 编出的同一程序逐个对拍（测试 <c>MsvcStlTests</c>）。
/// 比较器 <c>less(a, b)</c> 即原版的 <c>_Pred(a, b)</c>，调用次序与实参次序照原版，所以比较器不是严格弱序时结果也相同。
/// </summary>
internal static class MsvcStl
{
    private const int IsortMax = 32; // _ISORT_MAX

    // ---- std::sort ----

    /// <summary><c>std::sort(first, last, less)</c>。</summary>
    public static void Sort<T>(Span<T> a, Func<T, T, bool> less) => SortUnchecked(a, 0, a.Length, a.Length, less);

    /// <summary><c>std::sort</c> 作用于整个列表。</summary>
    public static void Sort<T>(List<T> a, Func<T, T, bool> less) => Sort(CollectionsMarshal.AsSpan(a), less);

    private static void SortUnchecked<T>(Span<T> a, int first, int last, long ideal, Func<T, T, bool> less)
    {
        for (;;)
        {
            if (last - first <= IsortMax)
            {
                InsertionSort(a, first, last, less);
                return;
            }

            if (ideal <= 0)
            {
                MakeHeap(a, first, last, less);
                SortHeap(a, first, last, less);
                return;
            }

            (int midFirst, int midSecond) = Partition(a, first, last, less);
            ideal = (ideal >> 1) + (ideal >> 2);
            if (midFirst - first < last - midSecond)
            {
                SortUnchecked(a, first, midFirst, ideal, less);
                first = midSecond;
            }
            else
            {
                SortUnchecked(a, midSecond, last, ideal, less);
                last = midFirst;
            }
        }
    }

    private static void InsertionSort<T>(Span<T> a, int first, int last, Func<T, T, bool> less)
    {
        if (first == last)
        {
            return;
        }

        for (int mid = first + 1; mid < last; mid++)
        {
            int hole = mid;
            T val = a[mid];
            if (less(val, a[first]))
            {
                a[first..mid].CopyTo(a[(first + 1)..]);
                a[first] = val;
            }
            else
            {
                int prev = hole;
                while (less(val, a[--prev]))
                {
                    a[hole] = a[prev];
                    hole = prev;
                }

                a[hole] = val;
            }
        }
    }

    private static void Swap<T>(Span<T> a, int i, int j) => (a[i], a[j]) = (a[j], a[i]);

    private static void Med3<T>(Span<T> a, int first, int mid, int last, Func<T, T, bool> less)
    {
        if (less(a[mid], a[first]))
        {
            Swap(a, mid, first);
        }

        if (less(a[last], a[mid]))
        {
            Swap(a, last, mid);
            if (less(a[mid], a[first]))
            {
                Swap(a, mid, first);
            }
        }
    }

    /// <param name="last">闭区间末元素。</param>
    private static void GuessMedian<T>(Span<T> a, int first, int mid, int last, Func<T, T, bool> less)
    {
        int count = last - first;
        if (40 < count)
        {
            int step = (count + 1) >> 3;
            int twoStep = step << 1;
            Med3(a, first, first + step, first + twoStep, less);
            Med3(a, mid - step, mid, mid + step, less);
            Med3(a, last - twoStep, last - step, last, less);
            Med3(a, first + step, mid, last - step, less);
        }
        else
        {
            Med3(a, first, mid, last, less);
        }
    }

    private static (int First, int Second) Partition<T>(Span<T> a, int first, int last, Func<T, T, bool> less)
    {
        int mid = first + ((last - first) >> 1);
        GuessMedian(a, first, mid, last - 1, less);
        int pfirst = mid;
        int plast = pfirst + 1;
        while (first < pfirst && !less(a[pfirst - 1], a[pfirst]) && !less(a[pfirst], a[pfirst - 1]))
        {
            --pfirst;
        }

        while (plast < last && !less(a[plast], a[pfirst]) && !less(a[pfirst], a[plast]))
        {
            ++plast;
        }

        int gfirst = plast;
        int glast = pfirst;
        for (;;)
        {
            for (; gfirst < last; ++gfirst)
            {
                if (less(a[pfirst], a[gfirst]))
                {
                    continue;
                }
                else if (less(a[gfirst], a[pfirst]))
                {
                    break;
                }
                else if (plast != gfirst)
                {
                    Swap(a, plast, gfirst);
                    ++plast;
                }
                else
                {
                    ++plast;
                }
            }

            for (; first < glast; --glast)
            {
                int gprev = glast - 1;
                if (less(a[gprev], a[pfirst]))
                {
                    continue;
                }
                else if (less(a[pfirst], a[gprev]))
                {
                    break;
                }
                else if (--pfirst != gprev)
                {
                    Swap(a, pfirst, gprev);
                }
            }

            if (glast == first && gfirst == last)
            {
                return (pfirst, plast);
            }

            if (glast == first)
            {
                if (plast != gfirst)
                {
                    Swap(a, pfirst, plast);
                }

                ++plast;
                Swap(a, pfirst, gfirst);
                ++pfirst;
                ++gfirst;
            }
            else if (gfirst == last)
            {
                --glast;
                --pfirst;
                if (glast != pfirst)
                {
                    Swap(a, glast, pfirst);
                }

                Swap(a, pfirst, --plast);
            }
            else
            {
                Swap(a, gfirst, --glast);
                ++gfirst;
            }
        }
    }

    // ---- 堆（std::push_heap / pop_heap / make_heap / sort_heap / partial_sort） ----

    /// <summary><c>std::push_heap(first, last, less)</c>：末元素入堆（大顶堆）。</summary>
    public static void PushHeap<T>(Span<T> a, Func<T, T, bool> less)
    {
        int count = a.Length;
        if (2 <= count)
        {
            T val = a[count - 1];
            PushHeapByIndex(a, 0, count - 1, 0, val, less);
        }
    }

    /// <summary><c>std::pop_heap(first, last, less)</c>：堆顶移到末位，其余重新成堆。</summary>
    public static void PopHeap<T>(Span<T> a, Func<T, T, bool> less) => PopHeap(a, 0, a.Length, less);

    /// <summary><c>std::partial_sort(first, first + middle, last, less)</c>。</summary>
    public static void PartialSort<T>(Span<T> a, int middle, Func<T, T, bool> less)
    {
        if (middle == 0)
        {
            return;
        }

        MakeHeap(a, 0, middle, less);
        for (int next = middle; next < a.Length; ++next)
        {
            if (less(a[next], a[0]))
            {
                T val = a[next];
                PopHeapHole(a, 0, middle, next, val, less);
            }
        }

        SortHeap(a, 0, middle, less);
    }

    private static void PushHeapByIndex<T>(Span<T> a, int first, int hole, int top, T val, Func<T, T, bool> less)
    {
        for (int idx = (hole - 1) >> 1; top < hole && less(a[first + idx], val); idx = (hole - 1) >> 1)
        {
            a[first + hole] = a[first + idx];
            hole = idx;
        }

        a[first + hole] = val;
    }

    private static void PopHeapHoleByIndex<T>(Span<T> a, int first, int hole, int bottom, T val, Func<T, T, bool> less)
    {
        int top = hole;
        int idx = hole;
        int maxNonLeaf = (bottom - 1) >> 1;
        while (idx < maxNonLeaf)
        {
            idx = (2 * idx) + 2;
            if (less(a[first + idx], a[first + idx - 1]))
            {
                --idx;
            }

            a[first + hole] = a[first + idx];
            hole = idx;
        }

        if (idx == maxNonLeaf && bottom % 2 == 0)
        {
            a[first + hole] = a[first + bottom - 1];
            hole = bottom - 1;
        }

        PushHeapByIndex(a, first, hole, top, val, less);
    }

    private static void PopHeapHole<T>(Span<T> a, int first, int last, int dest, T val, Func<T, T, bool> less)
    {
        a[dest] = a[first];
        PopHeapHoleByIndex(a, first, 0, last - first, val, less);
    }

    private static void PopHeap<T>(Span<T> a, int first, int last, Func<T, T, bool> less)
    {
        if (2 <= last - first)
        {
            --last;
            T val = a[last];
            PopHeapHole(a, first, last, last, val, less);
        }
    }

    private static void MakeHeap<T>(Span<T> a, int first, int last, Func<T, T, bool> less)
    {
        int bottom = last - first;
        for (int hole = bottom >> 1; hole > 0;)
        {
            --hole;
            T val = a[first + hole];
            PopHeapHoleByIndex(a, first, hole, bottom, val, less);
        }
    }

    private static void SortHeap<T>(Span<T> a, int first, int last, Func<T, T, bool> less)
    {
        for (; last - first >= 2; --last)
        {
            PopHeap(a, first, last, less);
        }
    }

    // ---- std::stable_sort ----

    /// <summary>
    /// <c>std::stable_sort(first, last, less)</c>：≤ 32 个插入排序；否则临时缓冲取 ⌈n/2⌉，两半各自按 32 个一块插入排序后在缓冲与原区间之间来回归并，
    /// 再去掉两端已就位的元素，按较短的一半进缓冲归并。
    /// </summary>
    public static void StableSort<T>(Span<T> a, Func<T, T, bool> less)
    {
        int count = a.Length;
        if (count <= IsortMax)
        {
            InsertionSort(a, 0, count, less);
            return;
        }

        var temp = new T[count - (count / 2)];
        StableSortUnchecked(a, 0, count, count, temp, less);
    }

    private static void StableSortUnchecked<T>(Span<T> a, int first, int last, int count, T[] temp, Func<T, T, bool> less)
    {
        if (count <= IsortMax)
        {
            InsertionSort(a, first, last, less);
            return;
        }

        int half = count >> 1;
        int halfCeil = count - half;
        int mid = first + halfCeil;
        if (halfCeil <= temp.Length)
        {
            BufferedMergeSort(a, first, mid, halfCeil, temp, less);
            BufferedMergeSort(a, mid, last, half, temp, less);
        }
        else
        {
            StableSortUnchecked(a, first, mid, halfCeil, temp, less);
            StableSortUnchecked(a, mid, last, half, temp, less);
        }

        BufferedInplaceMerge(a, first, mid, last, halfCeil, half, temp, less);
    }

    private static void BufferedMergeSort<T>(Span<T> a, int first, int last, int count, T[] temp, Func<T, T, bool> less)
    {
        int f = first;
        for (int c = count; IsortMax < c; c -= IsortMax)
        {
            InsertionSort(a, f, f + IsortMax, less);
            f += IsortMax;
        }

        InsertionSort(a, f, last, less);
        if (count <= IsortMax)
        {
            return;
        }

        Span<T> t = temp.AsSpan(0, count);
        Span<T> r = a[first..last];
        ChunkedMerge(r, t, IsortMax, count, less);
        int chunk = IsortMax;
        for (;;)
        {
            chunk <<= 1;
            ChunkedMerge(t, r, chunk, count, less);
            chunk <<= 1;
            if (count <= chunk)
            {
                return;
            }

            ChunkedMerge(r, t, chunk, count, less);
        }
    }

    private static void ChunkedMerge<T>(Span<T> src, Span<T> dst, int chunk, int count, Func<T, T, bool> less)
    {
        int first = 0;
        int d = 0;
        while (chunk < count)
        {
            count -= chunk;
            int mid1 = first + chunk;
            int chunk2 = Math.Min(chunk, count);
            count -= chunk2;
            int mid2 = mid1 + chunk2;
            d = MergeMove(src, first, mid1, mid2, dst, d, less);
            first = mid2;
        }

        src[first..].CopyTo(dst[d..]);
    }

    private static int MergeMove<T>(Span<T> src, int first, int mid, int last, Span<T> dst, int d, Func<T, T, bool> less)
    {
        int next = mid;
        for (;;)
        {
            if (less(src[next], src[first]))
            {
                dst[d++] = src[next++];
                if (next == last)
                {
                    src[first..mid].CopyTo(dst[d..]);
                    return d + (mid - first);
                }
            }
            else
            {
                dst[d++] = src[first++];
                if (first == mid)
                {
                    src[next..last].CopyTo(dst[d..]);
                    return d + (last - next);
                }
            }
        }
    }

    private static void BufferedInplaceMerge<T>(Span<T> a, int first, int mid, int last, int count1, int count2, T[] temp, Func<T, T, bool> less)
    {
        if (mid == last)
        {
            return;
        }

        for (;;)
        {
            if (first == mid)
            {
                return;
            }

            if (less(a[mid], a[first]))
            {
                break;
            }

            ++first;
            --count1;
        }

        int highest = mid - 1;
        do
        {
            --last;
            --count2;
            if (mid == last)
            {
                // _Rotate_one_right(first, mid, last + 1)
                T t = a[mid];
                a[first..mid].CopyTo(a[(first + 1)..]);
                a[first] = t;
                return;
            }
        }
        while (!less(a[last], a[highest]));

        ++last;
        ++count2;
        if (count1 == 1)
        {
            // _Rotate_one_left(first, mid, last)
            T t = a[first];
            a[mid..last].CopyTo(a[first..]);
            a[last - 1] = t;
            return;
        }

        if (count1 <= count2 && count1 <= temp.Length)
        {
            MergeBufferLeft(a, first, mid, last, temp, less);
        }
        else if (count2 <= temp.Length)
        {
            MergeBufferRight(a, first, mid, last, temp, less);
        }
        else
        {
            // 缓冲取 ⌈n/2⌉，较短的一半总放得下，原版的分治分支走不到。
            throw new InvalidOperationException("MsvcStl.StableSort: buffer too small");
        }
    }

    private static void MergeBufferLeft<T>(Span<T> a, int first, int mid, int last, T[] temp, Func<T, T, bool> less)
    {
        int n1 = mid - first;
        a[first..mid].CopyTo(temp);
        int leftFirst = 0;
        int leftLast = n1 - 1;
        a[first] = a[mid];
        ++first;
        ++mid;
        for (;;)
        {
            if (less(a[mid], temp[leftFirst]))
            {
                a[first++] = a[mid++];
                if (mid == last)
                {
                    temp.AsSpan(leftFirst, n1 - leftFirst).CopyTo(a[first..]);
                    return;
                }
            }
            else
            {
                a[first++] = temp[leftFirst++];
                if (leftFirst == leftLast)
                {
                    a[mid..last].CopyTo(a[first..]);
                    a[first + (last - mid)] = temp[leftLast];
                    return;
                }
            }
        }
    }

    private static void MergeBufferRight<T>(Span<T> a, int first, int mid, int last, T[] temp, Func<T, T, bool> less)
    {
        int n2 = last - mid;
        a[mid..last].CopyTo(temp);
        a[--last] = a[--mid];
        int rightFirst = 0;
        int rightLast = n2 - 1;
        --mid;
        for (;;)
        {
            if (less(temp[rightLast], a[mid]))
            {
                a[--last] = a[mid];
                if (first == mid)
                {
                    a[--last] = temp[rightLast];
                    temp.AsSpan(rightFirst, rightLast - rightFirst).CopyTo(a[(last - (rightLast - rightFirst))..]);
                    return;
                }

                --mid;
            }
            else
            {
                a[--last] = temp[rightLast];
                --rightLast;
                if (rightFirst == rightLast)
                {
                    a[--last] = a[mid];
                    a[first..mid].CopyTo(a[(last - (mid - first))..]);
                    a[first] = temp[rightFirst];
                    return;
                }
            }
        }
    }

    // ---- 随机数 ----

    /// <summary>
    /// <c>_Rng_from_urng&lt;ptrdiff_t, URNG&gt;</c>(index)：[0, index) 的均匀整数，供 <c>std::shuffle</c>、<c>std::sample</c> 用（不是 uniform_int_distribution）。
    /// 每次凑够覆盖 index − 1 的位数（engineBits 为引擎每次输出的位数，32 或 64），x / index &lt; mask / index 或 mask mod index = index − 1 时取 x mod
    /// index，否则重取；index = 1 时不取数。
    /// </summary>
    public static ulong RngBelow(Func<ulong> next, int engineBits, ulong index)
    {
        ulong bmask = engineBits >= 64 ? ulong.MaxValue : (1UL << engineBits) - 1;
        for (;;)
        {
            ulong ret = 0;
            ulong mask = 0;
            while (mask < index - 1)
            {
                ret <<= engineBits - 1;
                ret <<= 1;
                ret |= next() & bmask;
                mask <<= engineBits - 1;
                mask <<= 1;
                mask |= bmask;
            }

            if (ret / index < mask / index || mask % index == index - 1)
            {
                return ret % index;
            }
        }
    }

    /// <summary><c>std::shuffle(first, last, mt19937_64)</c>（<c>_Random_shuffle1</c>）：第 t 位（t = 1 … n − 1）与 [0, t] 中随机一位交换。</summary>
    public static void Shuffle<T>(List<T> a, Func<ulong> next64)
    {
        for (int target = 1; target < a.Count; target++)
        {
            int off = (int)RngBelow(next64, 64, (ulong)(target + 1));
            if (off != target)
            {
                (a[target], a[off]) = (a[off], a[target]);
            }
        }
    }

    /// <summary>
    /// <c>std::sample</c> 对前向迭代器（选择抽样，<c>_Sample_selection_unchecked</c>）：逐个元素以 剩余数 取一次数，小于尚缺数时选入；
    /// 选够后仍逐个取数直到末元素（剩 1 个时不取数）。返回选中的下标（按原次序）。
    /// </summary>
    public static int SampleSelection(int popSize, int count, Span<int> output, Func<ulong> next, int engineBits)
    {
        int got = 0;
        for (int i = 0; popSize > 0; i++, popSize--)
        {
            if ((long)RngBelow(next, engineBits, (ulong)popSize) < count)
            {
                --count;
                output[got++] = i;
            }
        }

        return got;
    }

    /// <summary>
    /// <c>uniform_real_distribution&lt;double&gt;(0, 1)</c> 配 mt19937_64：<c>generate_canonical&lt;double, 53&gt;</c>（P0952R2 写法，引擎值域为 2 的幂）取一次输出的高 53 位 × 2⁻⁵³，
    /// 值域 [0, 1)，不会得 1.0。
    /// </summary>
    public static double Canonical53(ulong x) => (x >> 11) * (1.0 / 9007199254740992.0);

    /// <summary>同上，配 32 位引擎（mt19937）：取两次输出 g₁、g₂，S = (g₁ ≫ 11) + (g₂ ≪ 21)（53 位），S × 2⁻⁵³。</summary>
    public static double Canonical53(uint g1, uint g2) => ((ulong)(g1 >> 11) + ((ulong)g2 << 21)) * (1.0 / 9007199254740992.0);

    /// <summary><c>std::vector</c> 追加一个元素时的新容量（<c>_Calculate_growth</c>）：max(旧容量 + 旧容量 / 2, 需要的大小)。</summary>
    public static int VectorGrowth(int capacity, int newSize) => Math.Max(capacity + (capacity / 2), newSize);
}
