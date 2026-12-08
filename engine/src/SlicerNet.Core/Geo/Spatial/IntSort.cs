using System;

namespace SlicerNet.Core.Geo.Spatial;

/// <summary>
/// 不分配的 int 排序（查询结果按序号升序）。int 为全序，任何排序算法结果相同，
/// 所以这里不需要稳定性（StableSort 会分配暂存数组）。
/// </summary>
internal static class IntSort
{
    public static void Sort(Span<int> items)
    {
        int n = items.Length;
        if (n <= 24)
        {
            for (int i = 1; i < n; i++)
            {
                int key = items[i];
                int j = i - 1;
                while (j >= 0 && items[j] > key)
                {
                    items[j + 1] = items[j];
                    j--;
                }

                items[j + 1] = key;
            }

            return;
        }

        for (int i = (n / 2) - 1; i >= 0; i--)
        {
            SiftDown(items, i, n);
        }

        for (int end = n - 1; end > 0; end--)
        {
            (items[0], items[end]) = (items[end], items[0]);
            SiftDown(items, 0, end);
        }
    }

    private static void SiftDown(Span<int> a, int i, int n)
    {
        int v = a[i];
        while (true)
        {
            int c = (2 * i) + 1;
            if (c >= n)
            {
                break;
            }

            if (c + 1 < n && a[c + 1] > a[c])
            {
                c++;
            }

            if (a[c] <= v)
            {
                break;
            }

            a[i] = a[c];
            i = c;
        }

        a[i] = v;
    }
}
