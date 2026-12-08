using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Walls;

namespace SlicerNet.Core.Paths;

/// <summary>
/// 一个岛的墙环打印次序，照参照实现自行实现〔Lix 3bd21e04 `PerimeterGenerator.cpp` traverse_loops 与按 wall_sequence 的后处理〕：
/// 孔环 / 轮廓环按圈号找上级并挂为子环；每层从原点（物体坐标原点，即实例中心）起按带反向约束的多片段贪心串接（环可反向但不记反向，端点都是首点），
/// 轮廓环先输出子环再输出自己，孔环相反；外墙先时整体倒序；内—外—内（首层以上）先倒序，环数多于 2 时再按"夹心"规则重排（<see cref="Sandwich"/>）。
/// 原版找不到上级的环不在遍历里（不打印）。调用方给出 <c>unparented</c> 时照原版不打印、记入其中；不给时作为最外层参与遍历。
/// </summary>
internal static class WallTraversal
{
    private sealed class Node(int loop)
    {
        public int Loop { get; } = loop;

        public List<Node> Children { get; } = [];
    }

    internal static int[] Order(ReadOnlySpan<WallLoop> loops, IReadOnlyList<int> members, WallSequenceMode sequence, Point2 origin) =>
        Order(loops, [], members, [], sequence, origin, null);

    /// <summary>
    /// 同上，另带本岛的细墙线〔Lix `PerimeterGenerator.cpp`：细墙只进顶层的串接，可反向；夹心重排时归入"第 2 圈及更深"一档〕。<paramref name="thinMembers"/> 中 ~j 为细墙线
    /// <paramref name="lines"/>[j]，a ≥ 0 为闭合细墙环
    /// <paramref name="loops"/>[a]（原版 ExtrusionLoop：两端都取首点，不反向）。串接时反向的细墙线下标记入 <paramref name="reversed"/>。
    /// </summary>
    internal static int[] Order(ReadOnlySpan<WallLoop> loops, IReadOnlyList<WallLine> lines, IReadOnlyList<int> members, IReadOnlyList<int> thinMembers,
        WallSequenceMode sequence, Point2 origin, ISet<int>? reversed, List<int>? unparented = null)
    {
        int maxDepth = 0;
        foreach (int a in members)
        {
            maxDepth = Math.Max(maxDepth, loops[a].WallIndex - 1);
        }

        var contours = new List<Node>[maxDepth + 1];
        var holes = new List<Node>[maxDepth + 1];
        for (int d = 0; d <= maxDepth; d++)
        {
            contours[d] = [];
            holes[d] = [];
        }

        foreach (int a in members)
        {
            (loops[a].Kind == LoopKind.Hole ? holes : contours)[loops[a].WallIndex - 1].Add(new Node(a));
        }

        var roots = new List<Node>();
        WallLoop[] all = loops.ToArray();
        bool Contains(Node parent, Node child) =>
            Predicates.PointInRing(all[child.Loop].Ring[0], all[parent.Loop].Ring, FillRule.NonZero) != Containment.Outside;

        // 1. 嵌套：孔环。
        for (int d = 0; d <= maxDepth; d++)
        {
            foreach (Node h in holes[d])
            {
                Node? parent = null;
                for (int t = d + 1; t <= maxDepth && parent is null; t++)
                {
                    parent = holes[t].Find(c => Contains(c, h));
                }

                for (int t = maxDepth; t >= 0 && parent is null; t--)
                {
                    parent = contours[t].Find(c => Contains(c, h));
                }

                (parent?.Children ?? roots).Add(h);
            }
        }

        // 轮廓环。
        for (int d = maxDepth; d >= 1; d--)
        {
            foreach (Node c in contours[d])
            {
                Node? parent = null;
                for (int t = d - 1; t >= 0 && parent is null; t--)
                {
                    parent = contours[t].Find(p => Contains(p, c));
                }

                (parent?.Children ?? roots).Add(c);
            }
        }

        var top = new List<Node>(contours[0]);
        if (unparented is null)
        {
            top.AddRange(roots); // 找不到上级的环作最外层（分割墙去外墙类）
        }
        else
        {
            foreach (Node n in roots)
            {
                Collect(n, unparented); // 照原版不打印（连同挂在它下面的环）
            }

            StableSort.Sort(unparented);
        }

        // 2. 遍历。
        var order = new List<int>(members.Count + thinMembers.Count);
        Traverse(loops, top, origin, order, lines, thinMembers, reversed);

        // 3. 后处理。
        if (sequence is WallSequenceMode.OuterInner or WallSequenceMode.InnerOuterInner)
        {
            order.Reverse();
        }

        if (sequence == WallSequenceMode.InnerOuterInner && order.Count > 2)
        {
            int[] depth = new int[order.Count];
            for (int i = 0; i < depth.Length; i++)
            {
                depth[i] = order[i] >= 0 && !loops[order[i]].ThinWall ? loops[order[i]].WallIndex - 1 : -1; // 细墙 inset_idx = −1
            }

            return Sandwich([.. order], depth);
        }

        return [.. order];
    }

    private static void Collect(Node n, List<int> into)
    {
        into.Add(n.Loop);
        foreach (Node c in n.Children)
        {
            Collect(c, into);
        }
    }

    private static void Traverse(ReadOnlySpan<WallLoop> loops, List<Node> level, Point2 origin, List<int> output,
        IReadOnlyList<WallLine>? lines = null, IReadOnlyList<int>? thin = null, ISet<int>? reversed = null)
    {
        int thinCount = thin?.Count ?? 0;
        if (level.Count == 0 && thinCount == 0)
        {
            return;
        }

        // 实体：先本层各环，后细墙（原版 coll.entities 先环后细墙）。环与闭合细墙环的两端都取首点；细墙线取首、末点。
        int count = level.Count + thinCount;
        var head = new Point2[count];
        var tail = new Point2[count];
        for (int i = 0; i < level.Count; i++)
        {
            head[i] = tail[i] = loops[level[i].Loop].Ring[0];
        }

        for (int j = 0; j < thinCount; j++)
        {
            int code = thin![j];
            ReadOnlySpan<Point2> pts = code >= 0 ? loops[code].Ring : lines![~code].Points;
            head[level.Count + j] = pts[0];
            tail[level.Count + j] = code >= 0 ? pts[0] : pts[^1];
        }

        List<(int Index, bool Reverse)> chain = ShortestPath.GreedyConstrained(
            (i, first) => first ? (head[i].X, head[i].Y) : (tail[i].X, tail[i].Y),
            static _ => true,
            count,
            (origin.X, origin.Y));
        foreach ((int i, bool rev) in chain)
        {
            if (i >= level.Count)
            {
                int code = thin![i - level.Count];
                output.Add(code);
                if (rev && code < 0)
                {
                    reversed?.Add(~code);
                }

                continue;
            }

            Node n = level[i];
            if (loops[n.Loop].Kind == LoopKind.Hole)
            {
                output.Add(n.Loop);
                Traverse(loops, n.Children, origin, output);
            }
            else
            {
                Traverse(loops, n.Children, origin, output);
                output.Add(n.Loop);
            }
        }
    }

    /// <summary>内—外—内的"夹心"重排（输入已按外到内倒序；<paramref name="depth"/> 为各项圈号 − 1）〔Lix `PerimeterGenerator.cpp`〕，按原版的对外结果：先归并（外墙与第 1
    /// 圈内墙依次进新序列，第 2 圈及更深的暂存、遇外墙前接上），再分段重排写回原序列的位置，没写到的位置保持原序列（照原版）。</summary>
    internal static int[] Sandwich(int[] items, int[] depth)
    {
        int n = items.Length;

        // 1. 归并。
        var merged = new List<int>(n); // items 的下标
        var held = new List<int>();
        bool heldOnce = false;
        for (int i = 0; i < n; i++)
        {
            if (depth[i] == 0)
            {
                if (heldOnce)
                {
                    merged.AddRange(held);
                    held.Clear();
                }

                merged.Add(i);
            }
            else if (depth[i] == 1)
            {
                merged.Add(i);
            }
            else
            {
                held.Add(i);
                heldOnce = true;
            }
        }

        merged.AddRange(held);

        // 2–3. 分段重排，写回原序列。
        int[] result = (int[])items.Clone();
        int p = 0;
        while (p < merged.Count)
        {
            int o = -1, f = -1, s = -1, m = merged.Count - 1;
            int i;
            for (i = p; i < merged.Count; i++)
            {
                int d = depth[merged[i]];
                if (d == 0 && o == -1)
                {
                    o = i;
                }
                else if (d == 1 && f == -1 && i > o && o != -1)
                {
                    f = i;
                }
                else if (d == 2 && s == -1 && i > f && o != -1)
                {
                    s = i;
                }

                if (o > -1 && f > -1 && s > -1 && d == 0)
                {
                    i--;
                    m = i;
                    break;
                }
            }

            if (o < 0 || f < 0 || s < 0)
            {
                break;
            }

            var segment = new List<int>(m - p + 1);
            for (int j = m; j >= p; j--)
            {
                if (j >= s)
                {
                    segment.Add(merged[j]);
                }
            }

            for (int j = p; j < s; j++)
            {
                segment.Add(merged[j]);
            }

            for (int j = p; j <= m; j++)
            {
                result[j] = items[segment[j - p]];
            }

            p = i + 1;
        }

        return result;
    }
}
