using System;
using System.Buffers;
using System.Collections.Generic;

namespace SlicerNet.Core.Geo.Spatial;

/// <summary>
/// 含线段对象时的最近邻。点到线段的距离平方是有理数 cross²/len²，
/// 以 (分子, 分母) 精确表示：分子 &lt; 2^130、分母 &lt; 2^66，交叉相乘 &lt; 2^196，用 256 位无符号整数比较。
/// </summary>
public sealed partial class StrTree
{
    private int NearestCoreWide(Point2 q, int k, long r, ReadOnlySpan<ulong> excluded, List<int>? results)
    {
        WideKey limit = r < 0 ? WideKey.Infinite : WideKey.Integer(SpatialMath.RadiusSquared(r));
        WideEntry[] heap = ArrayPool<WideEntry>.Shared.Rent(64);
        int size = 0;
        int found = 0;
        Span<WideKey> best = stackalloc WideKey[16];
        int bestCount = 0;
        bool track = k <= best.Length;
        WideKey bound = limit;
        try
        {
            Node root = _nodes[_root];
            PushWide(ref heap, ref size, new WideEntry(WideKey.Integer(SpatialMath.BoxDistanceSquared(q.X, q.Y, root.MinX, root.MinY, root.MaxX, root.MaxY)), 0, _root));
            while (size > 0 && found < k)
            {
                WideEntry top = PopWide(heap, ref size);
                if (top.Key.CompareTo(limit) > 0)
                {
                    break;
                }

                if (top.IsItem != 0)
                {
                    results?.Add(top.Ref);
                    found++;
                    continue;
                }

                Node nd = _nodes[top.Ref];
                if (top.Ref < _leafCount)
                {
                    for (int i = nd.First; i < nd.First + nd.Count; i++)
                    {
                        ref readonly Item it = ref _items[i];
                        if (IsExcluded(excluded, it.Id))
                        {
                            continue;
                        }

                        WideKey key = it.Kind switch
                        {
                            SpatialKind.Point => WideKey.Integer(SpatialMath.DistanceSquared(q.X, q.Y, it.Ax, it.Ay)),
                            SpatialKind.Box => WideKey.Integer(SpatialMath.BoxDistanceSquared(q.X, q.Y, it.Ax, it.Ay, it.Bx, it.By)),
                            _ => SegmentKey(q, it.A, it.B),
                        };
                        if (key.CompareTo(bound) > 0)
                        {
                            continue;
                        }

                        PushWide(ref heap, ref size, new WideEntry(key, 1, it.Id));
                        if (track)
                        {
                            int j = Math.Min(bestCount, k - 1);
                            if (bestCount < k)
                            {
                                bestCount++;
                            }

                            while (j > 0 && best[j - 1].CompareTo(key) > 0)
                            {
                                best[j] = best[j - 1];
                                j--;
                            }

                            best[j] = key;
                            if (bestCount == k)
                            {
                                bound = best[k - 1];
                            }
                        }
                    }
                }
                else
                {
                    for (int c = nd.First; c < nd.First + nd.Count; c++)
                    {
                        Node child = _nodes[c];
                        var key = WideKey.Integer(SpatialMath.BoxDistanceSquared(q.X, q.Y, child.MinX, child.MinY, child.MaxX, child.MaxY));
                        if (key.CompareTo(bound) <= 0)
                        {
                            PushWide(ref heap, ref size, new WideEntry(key, 0, c));
                        }
                    }
                }
            }
        }
        finally
        {
            ArrayPool<WideEntry>.Shared.Return(heap);
        }

        return found;
    }

    /// <summary>q 到闭线段 ab（a ≠ b）的距离平方，精确有理数。</summary>
    internal static WideKey SegmentKey(Point2 q, Point2 a, Point2 b)
    {
        long dx = b.X - a.X, dy = b.Y - a.Y;
        long px = q.X - a.X, py = q.Y - a.Y;
        Int128 t = Math.BigMul(px, dx) + Math.BigMul(py, dy);
        if (t <= Int128.Zero)
        {
            return WideKey.Integer(SpatialMath.DistanceSquared(q.X, q.Y, a.X, a.Y));
        }

        Int128 len2 = Math.BigMul(dx, dx) + Math.BigMul(dy, dy);
        if (t >= len2)
        {
            return WideKey.Integer(SpatialMath.DistanceSquared(q.X, q.Y, b.X, b.Y));
        }

        Int128 cross = Math.BigMul(px, dy) - Math.BigMul(py, dx);
        var c = (UInt128)(cross < Int128.Zero ? -cross : cross);
        return new WideKey(UInt256.Multiply(c, c), (UInt128)len2);
    }

    /// <summary>非负有理数 Num / Den（Num &lt; 2^130，0 &lt; Den &lt; 2^67）；Den = 0 表示 +∞。</summary>
    internal readonly struct WideKey(UInt256 num, UInt128 den) : IComparable<WideKey>
    {
        public static readonly WideKey Infinite = new(UInt256.Zero, UInt128.Zero);

        public readonly UInt256 Num = num;
        public readonly UInt128 Den = den;

        public static WideKey Integer(UInt128 value) => new(new UInt256(UInt128.Zero, value), UInt128.One);

        public int CompareTo(WideKey other)
        {
            if (Den == UInt128.Zero || other.Den == UInt128.Zero)
            {
                return (Den == UInt128.Zero ? 1 : 0) - (other.Den == UInt128.Zero ? 1 : 0);
            }

            if (Den == other.Den)
            {
                return Num.CompareTo(other.Num);
            }

            return UInt256.MultiplySmall(Num, other.Den).CompareTo(UInt256.MultiplySmall(other.Num, Den));
        }
    }

    private readonly struct WideEntry(WideKey key, int isItem, int @ref)
    {
        public readonly WideKey Key = key;
        public readonly int IsItem = isItem;
        public readonly int Ref = @ref;

        // 同 HeapEntry：(距离, 节点先于对象, 序号)
        public bool Less(in WideEntry o)
        {
            int c = Key.CompareTo(o.Key);
            return c != 0 ? c < 0 : IsItem != o.IsItem ? IsItem < o.IsItem : Ref < o.Ref;
        }
    }

    private static void PushWide(ref WideEntry[] heap, ref int size, WideEntry e)
    {
        if (size == heap.Length)
        {
            WideEntry[] bigger = ArrayPool<WideEntry>.Shared.Rent(heap.Length * 2);
            heap.AsSpan(0, size).CopyTo(bigger);
            ArrayPool<WideEntry>.Shared.Return(heap);
            heap = bigger;
        }

        int i = size++;
        while (i > 0)
        {
            int p = (i - 1) >> 1;
            if (!e.Less(in heap[p]))
            {
                break;
            }

            heap[i] = heap[p];
            i = p;
        }

        heap[i] = e;
    }

    private static WideEntry PopWide(WideEntry[] heap, ref int size)
    {
        WideEntry top = heap[0];
        WideEntry last = heap[--size];
        int i = 0;
        while (true)
        {
            int c = (2 * i) + 1;
            if (c >= size)
            {
                break;
            }

            if (c + 1 < size && heap[c + 1].Less(in heap[c]))
            {
                c++;
            }

            if (!heap[c].Less(in last))
            {
                break;
            }

            heap[i] = heap[c];
            i = c;
        }

        if (size > 0)
        {
            heap[i] = last;
        }

        return top;
    }
}

/// <summary>256 位无符号整数（Hi·2^128 + Lo），只提供本模块需要的乘法与比较。</summary>
internal readonly struct UInt256(UInt128 hi, UInt128 lo) : IComparable<UInt256>
{
    public static readonly UInt256 Zero = new(UInt128.Zero, UInt128.Zero);

    public readonly UInt128 Hi = hi;
    public readonly UInt128 Lo = lo;

    public int CompareTo(UInt256 other)
    {
        int c = Hi.CompareTo(other.Hi);
        return c != 0 ? c : Lo.CompareTo(other.Lo);
    }

    /// <summary>a·b 的完整 256 位乘积。</summary>
    public static UInt256 Multiply(UInt128 a, UInt128 b)
    {
        ulong a0 = (ulong)a, a1 = (ulong)(a >> 64), b0 = (ulong)b, b1 = (ulong)(b >> 64);
        ulong p00Hi = Math.BigMul(a0, b0, out ulong p00Lo);
        ulong p01Hi = Math.BigMul(a0, b1, out ulong p01Lo);
        ulong p10Hi = Math.BigMul(a1, b0, out ulong p10Lo);
        ulong p11Hi = Math.BigMul(a1, b1, out ulong p11Lo);

        // 第 1 个 64 位字：p00Hi + p01Lo + p10Lo
        UInt128 mid = (UInt128)p00Hi + p01Lo + p10Lo;
        ulong w1 = (ulong)mid;
        UInt128 carry = mid >> 64;

        // 第 2、3 个字：p01Hi + p10Hi + p11Lo + carry，再加 p11Hi·2^64
        UInt128 high = (UInt128)p01Hi + p10Hi + p11Lo + carry + ((UInt128)p11Hi << 64);
        UInt128 lo = ((UInt128)w1 << 64) | p00Lo;
        return new UInt256(high, lo);
    }

    /// <summary>x·d，前置条件：结果 &lt; 2^256（调用处 x &lt; 2^130、d &lt; 2^67）。</summary>
    public static UInt256 MultiplySmall(UInt256 x, UInt128 d)
    {
        UInt256 low = Multiply(x.Lo, d);
        UInt256 high = Multiply(x.Hi, d); // x.Hi < 4，乘积 < 2^69，只占 low 半
        return new UInt256(low.Hi + high.Lo, low.Lo);
    }
}
