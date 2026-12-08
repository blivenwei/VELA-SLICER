using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Spatial;
using SlicerNet.Core.Model;
using SlicerNet.Core.Walls;

namespace SlicerNet.Core.Paths;

/// <summary>一个岛内墙环的按边界分组（下标为 <c>RegionWalls.Loops</c> 的列表下标）。第 k（≥ 2）圈环的上级 = 同岛第 k − 1
/// 圈中到其接缝顶点距离最小的环（平方距离按精确有理数比较，相等取下标小者）；逐级上溯到的第 1 圈根环决定所在组。</summary>
internal sealed class WallGrouping
{
    private WallGrouping(int[] roots, int[][] members, int[] maxLevel, int[] parentOf, int[] orphans)
    {
        Roots = roots;
        Members = members;
        MaxLevel = maxLevel;
        ParentOf = parentOf;
        Orphans = orphans;
    }

    public int[] Orphans { get; }

    /// <summary>各组根环的列表下标，升序；组号 g 即此数组下标。</summary>
    public int[] Roots { get; }

    /// <summary>每组的成员环列表下标，升序。</summary>
    public int[][] Members { get; }

    /// <summary>每组的最大墙序号 k_max。</summary>
    public int[] MaxLevel { get; }

    /// <summary>与岛内环同序（见 <see cref="Build"/> 的 <c>islandLoops</c>）：上级环的列表下标；第 1 圈为 −1。</summary>
    public int[] ParentOf { get; }

    /// <summary>建立分组。第 k ≥ 2 圈的环在同岛找不到第 k − 1 圈环时抛 <c>E-PATH-WALL</c>；<paramref name="orphanRoots"/> 为 true 时这样的环自成一组的根，记入
    /// <see cref="Orphans"/>。</summary>
    public static WallGrouping Build(ReadOnlySpan<WallLoop> loops, int[] islandLoops, bool orphanRoots = false)
    {
        int n = islandLoops.Length;

        // 按 k 升序处理（稳定：同 k 保持列表下标升序），保证上级先于下级得到根。
        var boxes = new BoundingBox2[n];
        var levels = new int[n];
        var localOf = new Dictionary<int, int>(n);
        for (int t = 0; t < n; t++)
        {
            localOf.Add(islandLoops[t], t);
            boxes[t] = BoundingBox2.Of(loops[islandLoops[t]].Ring);
            levels[t] = loops[islandLoops[t]].WallIndex;
        }

        int[] byLevel = (int[])islandLoops.Clone();
        StableSort.SortBy(byLevel.AsSpan(), a => levels[localOf[a]]);

        var parentOf = new int[n];
        var rootOf = new int[n];
        var orphans = new List<int>();
        foreach (int a in byLevel)
        {
            int t = localOf[a];
            WallLoop loop = loops[a];
            if (loop.WallIndex == 1)
            {
                parentOf[t] = -1;
                rootOf[t] = a;
                continue;
            }

            int parent = FindParent(loops, islandLoops, boxes, loop.Ring[loop.SeamIndex], loop.WallIndex - 1);
            if (parent < 0 && orphanRoots)
            {
                parentOf[t] = -1;
                rootOf[t] = a;
                orphans.Add(a);
                continue;
            }

            if (parent < 0)
            {
                throw LayerPathPlanner.WallFailure(
                    "wall loop " + Fmt(a) + " (k = " + Fmt(loop.WallIndex) + ") has no loop of wall index k - 1 in island " + Fmt(loop.Island));
            }

            parentOf[t] = parent;
            rootOf[t] = rootOf[localOf[parent]];
        }

        // 组：根环按列表下标升序。
        var roots = new List<int>();
        for (int t = 0; t < n; t++)
        {
            if (parentOf[t] < 0)
            {
                roots.Add(islandLoops[t]);
            }
        }

        int[] rootArr = [.. roots];
        var groupOfRoot = new Dictionary<int, int>(rootArr.Length);
        for (int g = 0; g < rootArr.Length; g++)
        {
            groupOfRoot.Add(rootArr[g], g);
        }

        var memberLists = new List<int>[rootArr.Length];
        var maxLevel = new int[rootArr.Length];
        for (int g = 0; g < rootArr.Length; g++)
        {
            memberLists[g] = [];
        }

        for (int t = 0; t < n; t++)
        {
            int g = groupOfRoot[rootOf[t]];
            memberLists[g].Add(islandLoops[t]);
            maxLevel[g] = Math.Max(maxLevel[g], loops[islandLoops[t]].WallIndex);
        }

        var members = new int[rootArr.Length][];
        for (int g = 0; g < rootArr.Length; g++)
        {
            members[g] = [.. memberLists[g]];
        }

        StableSort.Sort(orphans);
        return new WallGrouping(rootArr, members, maxLevel, parentOf, [.. orphans]);
    }

    /// <summary>
    /// 同岛第 <paramref name="level"/> 圈环中到 <paramref name="s"/> 距离最小者的列表下标；没有该圈环时为 −1。
    /// 按列表下标升序遍历、严格更小才替换；包围盒下界 ≥ 当前最优的环直接跳过（后来者平局也必输，跳过不改结果）。
    /// </summary>
    internal static int FindParent(ReadOnlySpan<WallLoop> loops, int[] islandLoops, BoundingBox2[] boxes, Point2 s, int level)
    {
        int best = -1;
        StrTree.WideKey bestKey = StrTree.WideKey.Infinite;
        for (int t = 0; t < islandLoops.Length; t++)
        {
            int c = islandLoops[t];
            if (loops[c].WallIndex != level)
            {
                continue;
            }

            if (best >= 0)
            {
                BoundingBox2 box = boxes[t];
                var lower = StrTree.WideKey.Integer(SpatialMath.BoxDistanceSquared(s.X, s.Y, box.Min.X, box.Min.Y, box.Max.X, box.Max.Y));
                if (lower.CompareTo(bestKey) >= 0)
                {
                    continue;
                }
            }

            StrTree.WideKey key = RingDistanceSquared(s, loops[c].Ring);
            if (best < 0 || key.CompareTo(bestKey) < 0)
            {
                best = c;
                bestKey = key;
            }
        }

        return best;
    }

    /// <summary>点到闭合折线的距离平方（精确有理数）：各边（含末点到首点）距离平方的最小值。</summary>
    internal static StrTree.WideKey RingDistanceSquared(Point2 s, ReadOnlySpan<Point2> ring)
    {
        StrTree.WideKey best = StrTree.WideKey.Infinite;
        for (int i = 0; i < ring.Length; i++)
        {
            Point2 a = ring[i];
            Point2 b = ring[i + 1 == ring.Length ? 0 : i + 1];

            // 退化边 a = b：SegmentKey 中投影 t = 0，落入点距离分支。
            StrTree.WideKey key = StrTree.SegmentKey(s, a, b);
            if (key.CompareTo(best) < 0)
            {
                best = key;
            }
        }

        return best;
    }

    private static string Fmt(int v) => v.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public int OuterContourGroup(ReadOnlySpan<WallLoop> loops)
    {
        for (int g = 0; g < Roots.Length; g++)
        {
            if (loops[Roots[g]].Kind == LoopKind.Contour)
            {
                return g;
            }
        }

        return -1;
    }
}
