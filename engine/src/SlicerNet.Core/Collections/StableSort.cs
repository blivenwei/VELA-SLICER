using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace SlicerNet.Core.Collections;

/// <summary>
/// 稳定排序。引擎内凡是元素可能比较相等的排序一律使用本类型，以保证输出与输入顺序之外的任何因素无关。
/// 实现为自顶向下归并排序，小区间用插入排序；比较相等时左侧元素保持在前。
/// </summary>
public static class StableSort
{
    private const int InsertionSortThreshold = 16;

    /// <summary>就地稳定排序一个跨度。</summary>
    public static void Sort<T>(Span<T> items, IComparer<T>? comparer = null)
    {
        comparer ??= Comparer<T>.Default;
        if (items.Length < 2)
        {
            return;
        }

        if (items.Length <= InsertionSortThreshold)
        {
            InsertionSort(items, comparer);
            return;
        }

        T[] scratch = new T[items.Length];
        MergeSort(items, scratch, comparer);
    }

    /// <summary>零分配重载：缓冲由调用方提供（长度不小于 items），比较器为结构体并经泛型约束直接调用。算法与其他重载相同，结果逐元素相同。</summary>
    public static void Sort<T, TComparer>(Span<T> items, Span<T> scratch, ref TComparer comparer)
        where TComparer : struct, IComparer<T>
    {
        if (scratch.Length < items.Length)
        {
            throw new ArgumentException("scratch must be at least as long as items", nameof(scratch));
        }

        if (items.Length < 2)
        {
            return;
        }

        if (items.Length <= InsertionSortThreshold)
        {
            InsertionSort(items, ref comparer);
            return;
        }

        MergeSort(items, scratch[..items.Length], ref comparer);
    }

    /// <summary>就地稳定排序一个数组。</summary>
    public static void Sort<T>(T[] items, IComparer<T>? comparer = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        Sort(items.AsSpan(), comparer);
    }

    /// <summary>就地稳定排序一个列表。排序期间不得修改列表。</summary>
    public static void Sort<T>(List<T> items, IComparer<T>? comparer = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        Sort(CollectionsMarshal.AsSpan(items), comparer);
    }

    /// <summary>
    /// 热路径版本：比较器为结构体（不经接口调用、不分配），归并用的暂存区由调用方提供
    /// （长度 ≥ <paramref name="items"/>.Length，通常来自工作区）。结果与 <see cref="Sort{T}(Span{T}, IComparer{T}?)"/> 相同。
    /// </summary>
    public static void Sort<T, TCmp>(Span<T> items, TCmp comparer, Span<T> scratch)
        where TCmp : struct, IComparer<T>
    {
        if (items.Length < 2)
        {
            return;
        }

        if (scratch.Length < items.Length)
        {
            throw new ArgumentException("scratch is shorter than items", nameof(scratch));
        }

        MergeSortS(items, scratch[..items.Length], ref comparer);
    }

    private static void MergeSortS<T, TCmp>(Span<T> items, Span<T> scratch, ref TCmp comparer)
        where TCmp : struct, IComparer<T>
    {
        if (items.Length <= InsertionSortThreshold)
        {
            for (int i = 1; i < items.Length; i++)
            {
                T key = items[i];
                int j = i - 1;
                while (j >= 0 && comparer.Compare(key, items[j]) < 0)
                {
                    items[j + 1] = items[j];
                    j--;
                }

                items[j + 1] = key;
            }

            return;
        }

        int mid = items.Length / 2;
        MergeSortS(items[..mid], scratch[..mid], ref comparer);
        MergeSortS(items[mid..], scratch[mid..], ref comparer);
        if (comparer.Compare(items[mid - 1], items[mid]) <= 0)
        {
            return;
        }

        Span<T> left = scratch[..mid];
        items[..mid].CopyTo(left);
        int l = 0;
        int r = mid;
        int w = 0;
        while (l < left.Length && r < items.Length)
        {
            items[w++] = comparer.Compare(items[r], left[l]) < 0 ? items[r++] : left[l++];
        }

        while (l < left.Length)
        {
            items[w++] = left[l++];
        }
    }

    /// <summary>按键稳定排序。键只计算一次。</summary>
    public static void SortBy<T, TKey>(Span<T> items, Func<T, TKey> keySelector, IComparer<TKey>? keyComparer = null)
    {
        ArgumentNullException.ThrowIfNull(keySelector);
        if (items.Length < 2)
        {
            return;
        }

        keyComparer ??= Comparer<TKey>.Default;
        var keyed = new KeyValuePair<TKey, T>[items.Length];
        for (int i = 0; i < items.Length; i++)
        {
            keyed[i] = new KeyValuePair<TKey, T>(keySelector(items[i]), items[i]);
        }

        Sort(keyed.AsSpan(), new KeyOnlyComparer<TKey, T>(keyComparer));
        for (int i = 0; i < items.Length; i++)
        {
            items[i] = keyed[i].Value;
        }
    }

    private static void MergeSort<T>(Span<T> items, Span<T> scratch, IComparer<T> comparer)
    {
        if (items.Length <= InsertionSortThreshold)
        {
            InsertionSort(items, comparer);
            return;
        }

        int mid = items.Length / 2;
        MergeSort(items[..mid], scratch[..mid], comparer);
        MergeSort(items[mid..], scratch[mid..], comparer);

        // 两半已各自有序；若左半末尾不大于右半开头，整体已有序。
        if (comparer.Compare(items[mid - 1], items[mid]) <= 0)
        {
            return;
        }

        Span<T> left = scratch[..mid];
        items[..mid].CopyTo(left);

        int l = 0;
        int r = mid;
        int w = 0;
        while (l < left.Length && r < items.Length)
        {
            // 只有右侧严格小于左侧时才取右侧，保证稳定。
            if (comparer.Compare(items[r], left[l]) < 0)
            {
                items[w++] = items[r++];
            }
            else
            {
                items[w++] = left[l++];
            }
        }

        while (l < left.Length)
        {
            items[w++] = left[l++];
        }
        // 右侧剩余元素已在最终位置。
    }

    private static void InsertionSort<T>(Span<T> items, IComparer<T> comparer)
    {
        for (int i = 1; i < items.Length; i++)
        {
            T key = items[i];
            int j = i - 1;
            while (j >= 0 && comparer.Compare(key, items[j]) < 0)
            {
                items[j + 1] = items[j];
                j--;
            }

            items[j + 1] = key;
        }
    }

    private static void MergeSort<T, TComparer>(Span<T> items, Span<T> scratch, ref TComparer comparer)
        where TComparer : struct, IComparer<T>
    {
        if (items.Length <= InsertionSortThreshold)
        {
            InsertionSort(items, ref comparer);
            return;
        }

        int mid = items.Length / 2;
        MergeSort(items[..mid], scratch[..mid], ref comparer);
        MergeSort(items[mid..], scratch[mid..], ref comparer);
        if (comparer.Compare(items[mid - 1], items[mid]) <= 0)
        {
            return;
        }

        Span<T> left = scratch[..mid];
        items[..mid].CopyTo(left);
        int l = 0;
        int r = mid;
        int w = 0;
        while (l < left.Length && r < items.Length)
        {
            if (comparer.Compare(items[r], left[l]) < 0)
            {
                items[w++] = items[r++];
            }
            else
            {
                items[w++] = left[l++];
            }
        }

        while (l < left.Length)
        {
            items[w++] = left[l++];
        }
    }

    private static void InsertionSort<T, TComparer>(Span<T> items, ref TComparer comparer)
        where TComparer : struct, IComparer<T>
    {
        for (int i = 1; i < items.Length; i++)
        {
            T key = items[i];
            int j = i - 1;
            while (j >= 0 && comparer.Compare(key, items[j]) < 0)
            {
                items[j + 1] = items[j];
                j--;
            }

            items[j + 1] = key;
        }
    }

    private sealed class KeyOnlyComparer<TKey, TValue>(IComparer<TKey> keyComparer) : IComparer<KeyValuePair<TKey, TValue>>
    {
        public int Compare(KeyValuePair<TKey, TValue> x, KeyValuePair<TKey, TValue> y) => keyComparer.Compare(x.Key, y.Key);
    }
}
