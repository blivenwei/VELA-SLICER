using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Paths;

/// <summary>
/// 二维 KD 树（按下标间接存放），建树与最近点查询的次序照参照实现，使平局结果相同〔Lix 3bd21e04 `KDTreeIndirect.hpp`〕：
/// 建树取中位数下标 (l + r)/2，按三数取中的快速选择分区；查询按"本节点、左、右"递归，距离不大于当前最好者即替换（平局取后访问的），
/// 剪枝在 d² &lt; 当前最好 + 1e-4 时两侧都走。
/// </summary>
internal sealed class KdTree2
{
    private const long Npos = -1;
    private readonly double[] _x;
    private readonly double[] _y;
    private readonly long[] _nodes;

    public KdTree2(double[] x, double[] y)
    {
        _x = x;
        _y = y;
        int n = x.Length;
        if (n == 0)
        {
            _nodes = [];
            return;
        }

        _nodes = new long[NextPow2((ulong)n + 1)];
        Array.Fill(_nodes, Npos);
        var input = new long[n];
        for (int i = 0; i < n; i++)
        {
            input[i] = i;
        }

        Build(input, 0, 0, 0, n - 1);
    }

    private double Coord(long idx, int dim) => dim == 0 ? _x[idx] : _y[idx];

    private static long NextPow2(ulong v)
    {
        if (v != 0)
        {
            v--;
        }

        v |= v >> 1;
        v |= v >> 2;
        v |= v >> 4;
        v |= v >> 8;
        v |= v >> 16;
        v |= v >> 32;
        return (long)(v + 1);
    }

    private void Build(long[] input, long node, int dim, long left, long right)
    {
        if (left > right)
        {
            return;
        }

        if (left == right)
        {
            _nodes[node] = input[left];
            return;
        }

        long center = (left + right) / 2;
        Partition(input, dim, left, right, center);
        _nodes[node] = input[center];
        int next = dim + 1 == 2 ? 0 : dim + 1;
        if (center > left)
        {
            Build(input, (node * 2) + 1, next, left, center - 1);
        }

        Build(input, (node * 2) + 2, next, center + 1, right);
    }

    private void Partition(long[] input, int dim, long left, long right, long k)
    {
        while (left < right)
        {
            long center = (left + right) / 2;
            double pivot;
            {
                double lv = Coord(input[left], dim);
                double cv = Coord(input[center], dim);
                double rv = Coord(input[right], dim);
                if (lv > cv)
                {
                    (input[left], input[center]) = (input[center], input[left]);
                    (lv, cv) = (cv, lv);
                }

                if (lv > rv)
                {
                    (input[left], input[right]) = (input[right], input[left]);
                    rv = lv;
                }

                if (cv > rv)
                {
                    (input[center], input[right]) = (input[right], input[center]);
                    cv = rv;
                }

                pivot = cv;
            }

            if (right <= left + 2)
            {
                break;
            }

            long i = left;
            long j = right - 1;
            (input[center], input[j]) = (input[j], input[center]);
            for (;;)
            {
                while (Coord(input[++i], dim) < pivot)
                {
                }

                while (Coord(input[--j], dim) > pivot && i < j)
                {
                }

                if (i >= j)
                {
                    break;
                }

                (input[i], input[j]) = (input[j], input[i]);
            }

            (input[i], input[right - 1]) = (input[right - 1], input[i]);
            if (k < i)
            {
                right = i - 1;
            }
            else if (k == i)
            {
                break;
            }
            else
            {
                left = i + 1;
            }
        }
    }

    /// <summary>满足 <paramref name="filter"/> 的最近点下标；没有时为 −1〔find_closest_point〕。</summary>
    public long FindClosest(double px, double py, Func<long, bool> filter)
    {
        if (_nodes.Length == 0)
        {
            return Npos;
        }

        long best = Npos;
        double bestD = double.MaxValue;
        Visit(0, 0);
        return best;

        void Visit(long node, int dim)
        {
            if (node >= _nodes.Length || _nodes[node] == Npos)
            {
                return;
            }

            long idx = _nodes[node];
            if (filter(idx))
            {
                double dx = px - _x[idx];
                double dy = py - _y[idx];
                double d = (dx * dx) + (dy * dy);
                if (!(bestD < d))
                {
                    best = idx;
                    bestD = d;
                }
            }

            double pc = dim == 0 ? px : py;
            double dist = pc - Coord(idx, dim);
            bool both = (dist * dist) < bestD + 1e-4;
            bool goLeft = both || !(dist > 0);
            bool goRight = both || dist > 0;
            int next = dim + 1 == 2 ? 0 : dim + 1;
            if (goLeft)
            {
                Visit((node * 2) + 1, next);
            }

            if (goRight)
            {
                Visit((node * 2) + 2, next);
            }
        }
    }

    /// <summary>无过滤的最近点。</summary>
    public long FindClosest(double px, double py) => FindClosest(px, py, static _ => true);
}

/// <summary>可改优先级的二叉堆，上浮 / 下沉的比较与交换次序照参照实现（相等元素也上浮；两子相等取右子），使平局出队次序相同〔Lix 3bd21e04 `MutablePriorityQueue.hpp`〕。元素被移出时下标置为
/// <see cref="Invalid"/>。</summary>
internal sealed class MutableHeap<T>(Action<T, long> setIndex, Func<T, T, bool> less)
    where T : class
{
    public const long Invalid = long.MaxValue;
    private readonly List<T> _heap = [];

    public int Count => _heap.Count;

    public T Top => _heap[0];

    public void Push(T item)
    {
        int idx = _heap.Count;
        _heap.Add(item);
        setIndex(item, idx);
        Up(0, idx);
    }

    public void Pop()
    {
        setIndex(_heap[0], Invalid);
        if (_heap.Count > 1)
        {
            _heap[0] = _heap[^1];
            _heap.RemoveAt(_heap.Count - 1);
            setIndex(_heap[0], 0);
            Down(0, _heap.Count - 1);
        }
        else
        {
            _heap.Clear();
        }
    }

    public void Remove(long idx)
    {
        int i = (int)idx;
        setIndex(_heap[i], Invalid);
        if (i + 1 == _heap.Count)
        {
            _heap.RemoveAt(i);
            return;
        }

        _heap[i] = _heap[^1];
        setIndex(_heap[i], i);
        _heap.RemoveAt(_heap.Count - 1);
        Down(i, _heap.Count - 1);
        Up(0, i);
    }

    public void Update(long idx)
    {
        T item = _heap[(int)idx];
        Remove(idx);
        Push(item);
    }

    private void Up(int top, int bottom)
    {
        int child = bottom;
        for (;;)
        {
            int parent = (child - 1) >> 1;
            if (child == 0 || parent < top)
            {
                break;
            }

            if (!less(_heap[parent], _heap[child]))
            {
                T tmp = _heap[parent];
                setIndex(tmp, child);
                setIndex(_heap[child], parent);
                _heap[parent] = _heap[child];
                _heap[child] = tmp;
            }

            child = parent;
        }
    }

    private void Down(int top, int bottom)
    {
        int parent = top;
        for (;;)
        {
            int child = (parent << 1) + 1;
            if (child > bottom)
            {
                break;
            }

            int child2 = child + 1;
            if (child2 <= bottom && !less(_heap[child], _heap[child2]))
            {
                child = child2;
            }

            if (less(_heap[parent], _heap[child]))
            {
                return;
            }

            T tmp = _heap[parent];
            setIndex(tmp, child);
            setIndex(_heap[child], parent);
            _heap[parent] = _heap[child];
            _heap[child] = tmp;
            parent = child;
        }
    }
}

/// <summary>
/// libc++ 的 <c>std::sort</c>（自定义比较器、非算术元素时的内省排序：插入排序阈值 24、ninther 阈值 128、两侧等值分区、深度耗尽改堆排序），
/// 使不稳定排序的平局次序与 macOS 版参照实现相同；比对基准改为 Windows 构建后只剩 Type1 塔交点排序在用，其余改用 MsvcStl.Sort〔LLVM libc++ `__algorithm/sort.h`
/// 等，Apache-2.0 with LLVM exception〕。
/// </summary>
internal static class LibcxxSort
{
    public static void Sort<T>(T[] a, Func<T, T, bool> comp)
    {
        int n = a.Length;
        if (n == 0)
        {
            return;
        }

        int depth = 2 * (63 - System.Numerics.BitOperations.LeadingZeroCount((ulong)n));
        Introsort(a, 0, n, comp, depth, true);
    }

    private static void Swap<T>(T[] a, int i, int j) => (a[i], a[j]) = (a[j], a[i]);

    private static bool Sort3<T>(T[] a, int x, int y, int z, Func<T, T, bool> c)
    {
        if (!c(a[y], a[x]))
        {
            if (!c(a[z], a[y]))
            {
                return false;
            }

            Swap(a, y, z);
            if (c(a[y], a[x]))
            {
                Swap(a, x, y);
            }

            return true;
        }

        if (c(a[z], a[y]))
        {
            Swap(a, x, z);
            return true;
        }

        Swap(a, x, y);
        if (c(a[z], a[y]))
        {
            Swap(a, y, z);
        }

        return true;
    }

    private static void Sort4<T>(T[] a, int x1, int x2, int x3, int x4, Func<T, T, bool> c)
    {
        Sort3(a, x1, x2, x3, c);
        if (c(a[x4], a[x3]))
        {
            Swap(a, x3, x4);
            if (c(a[x3], a[x2]))
            {
                Swap(a, x2, x3);
                if (c(a[x2], a[x1]))
                {
                    Swap(a, x1, x2);
                }
            }
        }
    }

    private static void Sort5<T>(T[] a, int x1, int x2, int x3, int x4, int x5, Func<T, T, bool> c)
    {
        Sort4(a, x1, x2, x3, x4, c);
        if (c(a[x5], a[x4]))
        {
            Swap(a, x4, x5);
            if (c(a[x4], a[x3]))
            {
                Swap(a, x3, x4);
                if (c(a[x3], a[x2]))
                {
                    Swap(a, x2, x3);
                    if (c(a[x2], a[x1]))
                    {
                        Swap(a, x1, x2);
                    }
                }
            }
        }
    }

    private static void InsertionSort<T>(T[] a, int first, int last, Func<T, T, bool> c)
    {
        if (first == last)
        {
            return;
        }

        for (int i = first + 1; i != last; i++)
        {
            int j = i - 1;
            if (c(a[i], a[j]))
            {
                T t = a[i];
                int k = j;
                j = i;
                do
                {
                    a[j] = a[k];
                    j = k;
                }
                while (j != first && c(t, a[--k]));
                a[j] = t;
            }
        }
    }

    private static void InsertionSortUnguarded<T>(T[] a, int first, int last, Func<T, T, bool> c)
    {
        if (first == last)
        {
            return;
        }

        for (int i = first + 1; i != last; i++)
        {
            int j = i - 1;
            if (c(a[i], a[j]))
            {
                T t = a[i];
                int k = j;
                j = i;
                do
                {
                    a[j] = a[k];
                    j = k;
                }
                while (c(t, a[--k]));
                a[j] = t;
            }
        }
    }

    private static bool InsertionSortIncomplete<T>(T[] a, int first, int last, Func<T, T, bool> c)
    {
        switch (last - first)
        {
            case 0:
            case 1:
                return true;
            case 2:
                if (c(a[last - 1], a[first]))
                {
                    Swap(a, first, last - 1);
                }

                return true;
            case 3:
                Sort3(a, first, first + 1, last - 1, c);
                return true;
            case 4:
                Sort4(a, first, first + 1, first + 2, last - 1, c);
                return true;
            case 5:
                Sort5(a, first, first + 1, first + 2, first + 3, last - 1, c);
                return true;
        }

        int jj = first + 2;
        Sort3(a, first, first + 1, jj, c);
        const int Limit = 8;
        int count = 0;
        for (int i = jj + 1; i != last; i++)
        {
            if (c(a[i], a[jj]))
            {
                T t = a[i];
                int k = jj;
                jj = i;
                do
                {
                    a[jj] = a[k];
                    jj = k;
                }
                while (jj != first && c(t, a[--k]));
                a[jj] = t;
                if (++count == Limit)
                {
                    return ++i == last;
                }
            }

            jj = i;
        }

        return true;
    }

    private static (int Pivot, bool Already) PartitionEqualsOnRight<T>(T[] a, int first, int last, Func<T, T, bool> c)
    {
        int begin = first;
        T pivot = a[first];
        do
        {
            ++first;
        }
        while (c(a[first], pivot));

        if (begin == first - 1)
        {
            while (first < last && !c(a[--last], pivot))
            {
            }
        }
        else
        {
            do
            {
                --last;
            }
            while (!c(a[last], pivot));
        }

        bool already = first >= last;
        while (first < last)
        {
            Swap(a, first, last);
            do
            {
                ++first;
            }
            while (c(a[first], pivot));
            do
            {
                --last;
            }
            while (!c(a[last], pivot));
        }

        int pivotPos = first - 1;
        if (begin != pivotPos)
        {
            a[begin] = a[pivotPos];
        }

        a[pivotPos] = pivot;
        return (pivotPos, already);
    }

    private static int PartitionEqualsOnLeft<T>(T[] a, int first, int last, Func<T, T, bool> c)
    {
        int begin = first;
        T pivot = a[first];
        if (c(pivot, a[last - 1]))
        {
            do
            {
                ++first;
            }
            while (!c(pivot, a[first]));
        }
        else
        {
            while (++first < last && !c(pivot, a[first]))
            {
            }
        }

        if (first < last)
        {
            do
            {
                --last;
            }
            while (c(pivot, a[last]));
        }

        while (first < last)
        {
            Swap(a, first, last);
            do
            {
                ++first;
            }
            while (!c(pivot, a[first]));
            do
            {
                --last;
            }
            while (c(pivot, a[last]));
        }

        int pivotPos = first - 1;
        if (begin != pivotPos)
        {
            a[begin] = a[pivotPos];
        }

        a[pivotPos] = pivot;
        return first;
    }

    private static void Introsort<T>(T[] a, int first, int last, Func<T, T, bool> c, int depth, bool leftmost)
    {
        const int Limit = 24;
        const int Ninther = 128;
        while (true)
        {
            int len = last - first;
            switch (len)
            {
                case 0:
                case 1:
                    return;
                case 2:
                    if (c(a[last - 1], a[first]))
                    {
                        Swap(a, first, last - 1);
                    }

                    return;
                case 3:
                    Sort3(a, first, first + 1, last - 1, c);
                    return;
                case 4:
                    Sort4(a, first, first + 1, first + 2, last - 1, c);
                    return;
                case 5:
                    Sort5(a, first, first + 1, first + 2, first + 3, last - 1, c);
                    return;
            }

            if (len < Limit)
            {
                if (leftmost)
                {
                    InsertionSort(a, first, last, c);
                }
                else
                {
                    InsertionSortUnguarded(a, first, last, c);
                }

                return;
            }

            if (depth == 0)
            {
                HeapSort(a, first, last, c);
                return;
            }

            --depth;
            {
                int half = len / 2;
                if (len > Ninther)
                {
                    Sort3(a, first, first + half, last - 1, c);
                    Sort3(a, first + 1, first + (half - 1), last - 2, c);
                    Sort3(a, first + 2, first + (half + 1), last - 3, c);
                    Sort3(a, first + (half - 1), first + half, first + (half + 1), c);
                    Swap(a, first, first + half);
                }
                else
                {
                    Sort3(a, first + half, first, last - 1, c);
                }
            }

            if (!leftmost && !c(a[first - 1], a[first]))
            {
                first = PartitionEqualsOnLeft(a, first, last, c);
                continue;
            }

            (int i, bool already) = PartitionEqualsOnRight(a, first, last, c);
            if (already)
            {
                bool fs = InsertionSortIncomplete(a, first, i, c);
                if (InsertionSortIncomplete(a, i + 1, last, c))
                {
                    if (fs)
                    {
                        return;
                    }

                    last = i;
                    continue;
                }

                if (fs)
                {
                    first = ++i;
                    continue;
                }
            }

            Introsort(a, first, i, c, depth, leftmost);
            leftmost = false;
            first = ++i;
        }
    }

    // ---- 堆排序（__partial_sort(first, last, last)）----

    private static void HeapSort<T>(T[] a, int first, int last, Func<T, T, bool> c)
    {
        int n = last - first;
        if (n > 1)
        {
            for (int start = (n - 2) / 2; start >= 0; --start)
            {
                SiftDown(a, first, c, n, start);
            }
        }

        for (int m = n; m > 1; --m)
        {
            PopHeap(a, first, first + m, c, m);
        }
    }

    private static void SiftDown<T>(T[] a, int first, Func<T, T, bool> c, int len, int start)
    {
        int child = start;
        if (len < 2 || (len - 2) / 2 < child)
        {
            return;
        }

        child = (2 * child) + 1;
        if (child + 1 < len && c(a[first + child], a[first + child + 1]))
        {
            ++child;
        }

        if (c(a[first + child], a[first + start]))
        {
            return;
        }

        T top = a[first + start];
        do
        {
            a[first + start] = a[first + child];
            start = child;
            if ((len - 2) / 2 < child)
            {
                break;
            }

            child = (2 * child) + 1;
            if (child + 1 < len && c(a[first + child], a[first + child + 1]))
            {
                ++child;
            }
        }
        while (!c(a[first + child], top));
        a[first + start] = top;
    }

    private static int FloydSiftDown<T>(T[] a, int first, Func<T, T, bool> c, int len)
    {
        int hole = first;
        int childI = first;
        int child = 0;
        while (true)
        {
            childI += child + 1;
            child = (2 * child) + 1;
            if (child + 1 < len && c(a[childI], a[childI + 1]))
            {
                ++childI;
                ++child;
            }

            a[hole] = a[childI];
            hole = childI;
            if (child > (len - 2) / 2)
            {
                return hole;
            }
        }
    }

    private static void PopHeap<T>(T[] a, int first, int last, Func<T, T, bool> c, int len)
    {
        if (len > 1)
        {
            T top = a[first];
            int hole = FloydSiftDown(a, first, c, len);
            --last;
            if (hole == last)
            {
                a[hole] = top;
            }
            else
            {
                a[hole] = a[last];
                ++hole;
                a[last] = top;
                SiftUp(a, first, hole, c, hole - first);
            }
        }
    }

    private static void SiftUp<T>(T[] a, int first, int last, Func<T, T, bool> c, int len)
    {
        if (len > 1)
        {
            len = (len - 2) / 2;
            int ptr = first + len;
            if (c(a[ptr], a[--last]))
            {
                T t = a[last];
                do
                {
                    a[last] = a[ptr];
                    last = ptr;
                    if (len == 0)
                    {
                        break;
                    }

                    len = (len - 1) / 2;
                    ptr = first + len;
                }
                while (c(a[ptr], t));
                a[last] = t;
            }
        }
    }
}
