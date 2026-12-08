using System;

namespace SlicerNet.Core.Geo.SegmentVoronoi;

/// <summary>
/// 按位置插入的有序序列（树堆 + 双向链表）。扫描线的海滩线与相交检查的状态结构共用。
/// 插入只按位置（某节点之前 / 末尾），不做比较；查找由调用方沿 <see cref="Root"/> / <see cref="Left"/> / <see cref="Right"/> 下行。
/// 优先级来自固定种子的 xorshift，结果确定。
/// </summary>
internal sealed class VoronoiOrderedTree<T>
    where T : struct
{
    private int[] left;
    private int[] right;
    private int[] parent;
    private int[] prev;
    private int[] next;
    private uint[] prio;
    private T[] values;
    private int used;
    private int freeHead = -1;
    private uint rng = 0x9E3779B9u;

    public VoronoiOrderedTree(int capacity)
    {
        capacity = Math.Max(capacity, 4);
        left = new int[capacity];
        right = new int[capacity];
        parent = new int[capacity];
        prev = new int[capacity];
        next = new int[capacity];
        prio = new uint[capacity];
        values = new T[capacity];
    }

    public int Root { get; private set; } = -1;

    public int First { get; private set; } = -1;

    public int Last { get; private set; } = -1;

    public int Count { get; private set; }

    public int Left(int h) => left[h];

    public int Right(int h) => right[h];

    public int Next(int h) => next[h];

    public int Prev(int h) => prev[h];

    public ref T Value(int h) => ref values[h];

    /// <summary>在 <paramref name="at"/> 之前插入（<paramref name="at"/> = −1 表示末尾），返回新节点。</summary>
    public int InsertBefore(int at, in T value)
    {
        int n = Allocate();
        values[n] = value;
        left[n] = -1;
        right[n] = -1;
        rng ^= rng << 13;
        rng ^= rng >> 17;
        rng ^= rng << 5;
        prio[n] = rng;
        Count++;

        if (at < 0)
        {
            int t = Last;
            prev[n] = t;
            next[n] = -1;
            if (t >= 0)
            {
                next[t] = n;
                right[t] = n;
                parent[n] = t;
            }
            else
            {
                First = n;
                Root = n;
                parent[n] = -1;
            }

            Last = n;
        }
        else
        {
            int p = prev[at];
            prev[n] = p;
            next[n] = at;
            prev[at] = n;
            if (p >= 0)
            {
                next[p] = n;
            }
            else
            {
                First = n;
            }

            if (left[at] < 0)
            {
                left[at] = n;
                parent[n] = at;
            }
            else
            {
                // 前驱 p 是 at 左子树的最右节点，其右孩子为空。
                right[p] = n;
                parent[n] = p;
            }
        }

        while (parent[n] >= 0 && prio[n] < prio[parent[n]])
        {
            RotateUp(n);
        }

        return n;
    }

    public void Remove(int h)
    {
        while (left[h] >= 0 || right[h] >= 0)
        {
            int c;
            if (left[h] < 0)
            {
                c = right[h];
            }
            else if (right[h] < 0)
            {
                c = left[h];
            }
            else
            {
                c = prio[left[h]] < prio[right[h]] ? left[h] : right[h];
            }

            RotateUp(c);
        }

        int p = parent[h];
        if (p < 0)
        {
            Root = -1;
        }
        else if (left[p] == h)
        {
            left[p] = -1;
        }
        else
        {
            right[p] = -1;
        }

        int a = prev[h];
        int b = next[h];
        if (a >= 0)
        {
            next[a] = b;
        }
        else
        {
            First = b;
        }

        if (b >= 0)
        {
            prev[b] = a;
        }
        else
        {
            Last = a;
        }

        Count--;
        next[h] = freeHead;
        prev[h] = -2;
        freeHead = h;
    }

    private int Allocate()
    {
        if (freeHead >= 0)
        {
            int h = freeHead;
            freeHead = next[h];
            return h;
        }

        if (used == left.Length)
        {
            int cap = left.Length * 2;
            Array.Resize(ref left, cap);
            Array.Resize(ref right, cap);
            Array.Resize(ref parent, cap);
            Array.Resize(ref prev, cap);
            Array.Resize(ref next, cap);
            Array.Resize(ref prio, cap);
            Array.Resize(ref values, cap);
        }

        return used++;
    }

    private void RotateUp(int x)
    {
        int p = parent[x];
        int g = parent[p];
        if (left[p] == x)
        {
            int b = right[x];
            left[p] = b;
            if (b >= 0)
            {
                parent[b] = p;
            }

            right[x] = p;
        }
        else
        {
            int b = left[x];
            right[p] = b;
            if (b >= 0)
            {
                parent[b] = p;
            }

            left[x] = p;
        }

        parent[p] = x;
        parent[x] = g;
        if (g < 0)
        {
            Root = x;
        }
        else if (left[g] == p)
        {
            left[g] = x;
        }
        else
        {
            right[g] = x;
        }
    }
}
