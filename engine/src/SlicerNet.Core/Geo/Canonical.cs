using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace SlicerNet.Core.Geo;

public static class Canonical
{
    /// <summary>
    /// 就地规范化一个环：删除连续重复顶点（含首尾），删除共线冗余点（折返点保留），保持输入顺序与起点。
    /// 返回新长度；顶点数 &lt; 3 返回 0（丢弃）。<paramref name="knownSimple"/> 为 true 时，零面积环也返回 0。
    /// 保留的顶点集合恰为去重后的"拐点 ∪ 折返点"，与起点和删除顺序无关。
    /// </summary>
    public static int NormalizeRing(Span<Point2> ring, bool knownSimple = false) => NormalizeRing(ring, knownSimple, []);

    /// <summary>
    /// 同上，但 <paramref name="protectedSorted"/> 中的坐标（按 <see cref="Point2"/> 全序升序排列）即使是共线冗余点也保留：
    /// 它们是与同一集合中另一环接触的顶点。
    /// </summary>
    public static int NormalizeRing(Span<Point2> ring, bool knownSimple, ReadOnlySpan<Point2> protectedSorted)
    {
        int n = DedupeCyclic(ring);
        if (n < 3)
        {
            return 0;
        }

        // 每个顶点按去重后的原始邻点分类；原地压缩时保存被覆盖前需要的邻点。
        Point2 first = ring[0];
        Point2 previous = ring[n - 1];
        int write = 0;
        for (int i = 0; i < n; i++)
        {
            Point2 current = ring[i];
            Point2 next = i + 1 == n ? first : ring[i + 1];
            if (!IsRedundant(previous, current, next) || IsProtected(current, protectedSorted))
            {
                ring[write++] = current;
            }

            previous = current;
        }

        if (write < 3)
        {
            return 0;
        }

        if (knownSimple && Predicates.SignedArea2(ring[..write]) == Int128.Zero)
        {
            return 0;
        }

        return write;
    }

    /// <summary>
    /// 把简单环转为规范形式：按角色设方向（外 CCW、孔 CW），旋转使字典序最小顶点为起点。
    /// 前置条件：已规范化、简单、面积非零（调试断言）。
    /// </summary>
    public static void Canonicalize(Span<Point2> ring, RingRole role)
    {
        int orientation = Predicates.Orientation(ring);
        Debug.Assert(orientation != 0, "ring must have non-zero area");
        int wanted = role == RingRole.Outer ? 1 : -1;
        if (orientation != wanted)
        {
            ring.Reverse();
        }

        int start = 0;
        for (int i = 1; i < ring.Length; i++)
        {
            if (ring[i] < ring[start])
            {
                start = i;
            }
        }

        if (start != 0)
        {
            ring[..start].Reverse();
            ring[start..].Reverse();
            ring.Reverse();
        }
    }

    /// <summary>环的全序：顶点序列字典序，长度短者在前。</summary>
    public static int CompareRings(ReadOnlySpan<Point2> a, ReadOnlySpan<Point2> b)
    {
        int n = Math.Min(a.Length, b.Length);
        for (int i = 0; i < n; i++)
        {
            int c = a[i].CompareTo(b[i]);
            if (c != 0)
            {
                return c;
            }
        }

        return a.Length.CompareTo(b.Length);
    }

    /// <summary>校验环是否为规范形式（不检查全局简单性）。</summary>
    public static bool IsCanonicalRing(ReadOnlySpan<Point2> ring, RingRole role) => IsCanonicalRing(ring, role, []);

    /// <summary>同上；<paramref name="protectedSorted"/> 中的共线顶点视为接触点，允许保留。</summary>
    public static bool IsCanonicalRing(ReadOnlySpan<Point2> ring, RingRole role, ReadOnlySpan<Point2> protectedSorted)
    {
        int n = ring.Length;
        if (n < 3)
        {
            return false;
        }

        for (int i = 0; i < n; i++)
        {
            Point2 prev = ring[i == 0 ? n - 1 : i - 1];
            Point2 next = ring[i + 1 == n ? 0 : i + 1];
            if (ring[i] == next || (IsRedundant(prev, ring[i], next) && !IsProtected(ring[i], protectedSorted)) || (i > 0 && ring[i] < ring[0]))
            {
                return false;
            }
        }

        return Predicates.Orientation(ring) == (role == RingRole.Outer ? 1 : -1);
    }

    /// <summary>一组环中的接触坐标：出现在两个及以上不同环中的顶点坐标，升序、无重复。供集合级规范化与校验使用。</summary>
    public static Point2[] ContactPoints(IReadOnlyList<Point2[]> rings)
    {
        ArgumentNullException.ThrowIfNull(rings);
        if (rings.Count < 2)
        {
            return []; // 单环没有"不同环"，接触集为空
        }

        var all = new List<(Point2 P, int Ring)>();
        for (int r = 0; r < rings.Count; r++)
        {
            foreach (Point2 v in rings[r])
            {
                all.Add((v, r));
            }
        }

        Collections.StableSort.SortBy(CollectionsMarshalSpan(all), static e => e);
        var result = new List<Point2>();
        int i = 0;
        while (i < all.Count)
        {
            int j = i;
            bool multiple = false;
            while (j < all.Count && all[j].P == all[i].P)
            {
                multiple |= all[j].Ring != all[i].Ring;
                j++;
            }

            if (multiple)
            {
                result.Add(all[i].P);
            }

            i = j;
        }

        return [.. result];
    }

    public static List<Point2[]> SplitAtForeignVertices(IReadOnlyList<Point2[]> rings)
    {
        ArgumentNullException.ThrowIfNull(rings);
        if (rings.Count < 2)
        {
            // 单环没有他环顶点：结果是输入的副本。
            var copy = new List<Point2[]>(rings.Count);
            foreach (Point2[] ring in rings)
            {
                copy.Add([.. ring]);
            }

            return copy;
        }

        var verts = new List<(Point2 P, int Ring)>();
        for (int r = 0; r < rings.Count; r++)
        {
            foreach (Point2 v in rings[r])
            {
                verts.Add((v, r));
            }
        }

        Collections.StableSort.SortBy(CollectionsMarshalSpan(verts), static e => e);
        var result = new List<Point2[]>(rings.Count);
        var inserts = new List<Point2>();
        var cand = new List<(Point2 P, int Ring)>();
        for (int r = 0; r < rings.Count; r++)
        {
            Point2[] ring = rings[r];

            // 候选：落在本环包围盒内的他环顶点（verts 的子序列，次序不变）。边的包围盒含于环的包围盒，逐边筛选结果与在全体顶点上筛选相同。
            cand.Clear();
            if (ring.Length > 0)
            {
                BoundingBox2 box = BoundingBox2.Of(ring);
                for (int k = LowerBoundX(verts, box.Min.X); k < verts.Count && verts[k].P.X <= box.Max.X; k++)
                {
                    (Point2 v, int owner) = verts[k];
                    if (owner != r && v.Y >= box.Min.Y && v.Y <= box.Max.Y)
                    {
                        cand.Add(verts[k]);
                    }
                }
            }

            if (cand.Count == 0)
            {
                result.Add([.. ring]);
                continue;
            }

            var outRing = new List<Point2>(ring.Length);
            for (int i = 0; i < ring.Length; i++)
            {
                Point2 a = ring[i];
                Point2 b = ring[i + 1 == ring.Length ? 0 : i + 1];
                outRing.Add(a);
                if (a == b)
                {
                    continue;
                }

                inserts.Clear();
                long xLo = Math.Min(a.X, b.X), xHi = Math.Max(a.X, b.X);
                long yLo = Math.Min(a.Y, b.Y), yHi = Math.Max(a.Y, b.Y);
                int k = LowerBoundX(cand, xLo);
                for (; k < cand.Count && cand[k].P.X <= xHi; k++)
                {
                    (Point2 v, int owner) = cand[k];
                    if (owner == r || v.Y < yLo || v.Y > yHi || v == a || v == b)
                    {
                        continue;
                    }

                    if (Predicates.Orient(a, b, v) == 0 && (inserts.Count == 0 || inserts[^1] != v))
                    {
                        inserts.Add(v);
                    }
                }

                if (inserts.Count > 0)
                {
                    Point2 aa = a, bb = b;
                    Collections.StableSort.Sort(CollectionsMarshal(inserts), Comparer<Point2>.Create((p, q) => Predicates.CompareAlongLine(aa, bb, p, q)));
                    for (int j = 0; j < inserts.Count; j++)
                    {
                        if (j == 0 || inserts[j] != inserts[j - 1])
                        {
                            outRing.Add(inserts[j]);
                        }
                    }
                }
            }

            result.Add([.. outRing]);
        }

        return result;
    }

    /// <summary>是否存在某环的顶点严格落在另一环某条边的内部（未拆分的接触）。</summary>
    public static bool HasUnsplitContact(IReadOnlyList<Point2[]> rings)
    {
        List<Point2[]> split = SplitAtForeignVertices(rings);
        for (int r = 0; r < rings.Count; r++)
        {
            if (split[r].Length != rings[r].Length)
            {
                return true;
            }
        }

        return false;
    }

    private static int LowerBoundX(List<(Point2 P, int Ring)> verts, long x)
    {
        int lo = 0, hi = verts.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (verts[mid].P.X < x)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }

    private static Span<Point2> CollectionsMarshal(List<Point2> list) =>
        System.Runtime.InteropServices.CollectionsMarshal.AsSpan(list);

    private static Span<(Point2 P, int Ring)> CollectionsMarshalSpan(List<(Point2 P, int Ring)> list) =>
        System.Runtime.InteropServices.CollectionsMarshal.AsSpan(list);

    private static bool IsProtected(Point2 p, ReadOnlySpan<Point2> protectedSorted) =>
        !protectedSorted.IsEmpty && protectedSorted.BinarySearch(p) >= 0;

    private static int DedupeCyclic(Span<Point2> ring)
    {
        int n = ring.Length;
        if (n == 0)
        {
            return 0;
        }

        int write = 1;
        for (int i = 1; i < n; i++)
        {
            if (ring[i] != ring[write - 1])
            {
                ring[write++] = ring[i];
            }
        }

        while (write > 1 && ring[write - 1] == ring[0])
        {
            write--;
        }

        return write;
    }

    // v 共线且严格位于 u、w 之间（共线冗余点）。前置条件：u ≠ v ≠ w。
    private static bool IsRedundant(Point2 u, Point2 v, Point2 w)
    {
        if (Predicates.Orient(u, v, w) != 0)
        {
            return false;
        }

        if (u == w)
        {
            return false; // 折返到同一点：v 在外，保留
        }

        return Predicates.CompareAlongLine(u, w, u, v) < 0 && Predicates.CompareAlongLine(u, w, v, w) < 0;
    }
}
