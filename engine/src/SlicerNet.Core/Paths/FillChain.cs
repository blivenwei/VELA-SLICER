using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Infill;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.Paths;

/// <summary>
/// 一个区域在一个岛内的填充串接，照参照实现自行实现〔Lix `GCode.cpp` extrude_infill、`ShortestPath.cpp` chain_and_reorder_extrusion_entities〕：
/// <list type="number">
/// <item>实体：可排序的填充集合（<see cref="InfillPath.Collection"/>）拆开，成员逐个作为实体；不排序（no_sort）的集合与链整体作一个实体。
/// 组首点 = 首成员首点，组末点 = 末成员末点（闭合路径首末点都是第 0 个点）。</item>
/// <item>从当前点起对全部实体做带反向约束的多片段贪心，再按 OrcaSlicer 2.5.2 改进（≤ 8 个精确求解，否则 2-opt / or-opt 局部搜索；<see cref="ShortestPath.GreedyConstrainedImproved"/>）：
/// 单条开放路径按其可反向性（网格线不可反向），不排序的集合与链不可反向。所以同一区域的内部实心、稀疏等不同集合的路径按就近交替。</item>
/// <item>按串接结果逐个输出；闭合路径从当前点在环上的最近点进入（<see cref="LoopEntry.SplitAt"/>）。</item>
/// </list>
/// 未分配集合的路径（集合号 −1）：链成员按链成一个不排序组，其余各自成组，排在已分配集合之后。
/// </summary>
internal static class FillChain
{
    private readonly record struct Member(int Source, int Path, bool Reversed);

    /// <summary>输出 <paramref name="fills"/>（<paramref name="paths"/> 路径表的下标）中的路径，按打印次序交给 <paramref name="sink"/>，返回出口。</summary>
    internal static Point2 Emit(RegionInfill paths, IReadOnlyList<int> fills, Point2 cur, Action<int, Point2[]> sink) =>
        Emit([(paths, fills)], cur, (_, p, pts) => sink(p, pts));

    /// <summary>
    /// 几个来源一起串接（原版同一区域的 <c>infills</c> 含别的区域按同一组填充参数归来的集合〔照 Lix `Fill/Fill.cpp` group_fills：
    /// 填充参数相同的面归第一个区域，出线追加到该区域的 fills〕）。来源 k 的路径下标在 <c>Fills</c> 中；
    /// <paramref name="sink"/> 收（来源，路径下标，点列）。只有一个来源时与单区域串接逐字节相同。
    /// </summary>
    internal static Point2 Emit(IReadOnlyList<(RegionInfill Paths, IReadOnlyList<int> Fills)> sources, Point2 cur, Action<int, int, Point2[]> sink)
    {
        int total = 0;
        foreach ((RegionInfill _, IReadOnlyList<int> f) in sources)
        {
            total += f.Count;
        }

        if (total == 0)
        {
            return cur;
        }

        // 1. 实体。键：（未分配，来源，集合号或链号或路径下标，集合内次序，路径下标）。原版 Island::Region::append：可排序的集合拆开，
        //    成员逐个作为实体；不排序（no_sort）的集合整体作一个实体。
        var keyed = new (int Unassigned, int Source, int Group, int Order, int Path)[total];
        int t0 = 0;
        for (int k = 0; k < sources.Count; k++)
        {
            ReadOnlySpan<InfillPath> paths = sources[k].Paths.Paths;
            foreach (int p in sources[k].Fills)
            {
                InfillPath x = paths[p];
                if (x.Closed && x.Points.Length < 3)
                {
                    throw LayerPathPlanner.StructFailure("closed infill path " + Fmt(p) + " has fewer than 3 points");
                }

                keyed[t0++] = x.Collection >= 0
                    ? (0, k, x.Collection, x.CollectionIndex, p)
                    : x.Chain >= 0 ? (1, k, x.Chain, x.ChainIndex, p) : (2, k, p, 0, p);
            }
        }

        StableSort.Sort(keyed);
        var groups = new List<List<(int Source, int Path)>>();
        var noSort = new List<bool>();
        for (int t = 0; t < keyed.Length; t++)
        {
            ReadOnlySpan<InfillPath> paths = sources[keyed[t].Source].Paths.Paths;
            InfillPath x = paths[keyed[t].Path];
            bool wholeGroup = keyed[t].Unassigned switch { 0 => x.CollectionNoSort || x.Chain >= 0, 1 => true, _ => false };
            bool sameGroupAsPrev = t > 0 && keyed[t].Unassigned == keyed[t - 1].Unassigned && keyed[t].Source == keyed[t - 1].Source && keyed[t].Group == keyed[t - 1].Group;
            bool joinPrev = sameGroupAsPrev && wholeGroup && (keyed[t].Unassigned != 0 || x.CollectionNoSort || (x.Chain >= 0 && paths[keyed[t - 1].Path].Chain == x.Chain));
            if (!joinPrev)
            {
                groups.Add([]);
                noSort.Add(wholeGroup);
            }

            groups[^1].Add((keyed[t].Source, keyed[t].Path));
        }

        // 2. 实体间串接（带反向约束的多片段贪心，从当前点起）〔照 Lix `ShortestPath.cpp` chain_and_reorder_extrusion_entities〕：
        //    单条开放路径按其可反向性，闭合路径排序时可反向（首末同点，输出不记反向），不排序的集合与链不反向（整链可反序的链同旧口径不反向）。
        var heads = new Point2[groups.Count];
        var tails = new Point2[groups.Count];
        var canReverse = new bool[groups.Count];
        for (int g = 0; g < groups.Count; g++)
        {
            (int fs, int fp) = groups[g][0];
            (int ls, int lp) = groups[g][^1];
            InfillPath first = sources[fs].Paths.Paths[fp];
            heads[g] = first.Points[0];
            tails[g] = LastPoint(sources[ls].Paths.Paths[lp]);
            canReverse[g] = !noSort[g] && groups[g].Count == 1 && (first.Closed || CanReverse(first)); // 闭合路径排序时可反向（原版 is_loop() || can_reverse()），输出时不记反向
        }

        List<(int Index, bool Reverse)> order = ShortestPath.GreedyConstrainedImproved(
            (g, first) => D(first ? heads[g] : tails[g]),
            g => canReverse[g],
            groups.Count,
            D(cur));

        // 3. 逐个输出：单条路径按串接结果的方向（闭合路径从当前点的最近点进入）；不排序的集合与链按集合内次序原样输出。
        foreach ((int g, bool reverse) in order)
        {
            List<(int Source, int Path)> group = groups[g];
            if (!noSort[g])
            {
                (int s, int p) = group[0];
                cur = EmitOne(sources[s].Paths.Paths, new Member(s, p, reverse && !sources[s].Paths.Paths[p].Closed), cur, sink);
                continue;
            }

            foreach ((int s, int p) in group)
            {
                cur = EmitOne(sources[s].Paths.Paths, new Member(s, p, false), cur, sink);
            }
        }

        return cur;
    }

    /// <summary>开放路径能否反向：原版网格（Grid）线为定向路径〔照 Lix `Fill/Fill.cpp` params.can_reverse = false〕；链成员恒不可反向。</summary>
    private static bool CanReverse(InfillPath p) => p.Reversible && p.Pattern != InfillPattern.Grid;

    private static Point2 EmitOne(ReadOnlySpan<InfillPath> paths, Member m, Point2 cur, Action<int, int, Point2[]> sink)
    {
        InfillPath x = paths[m.Path];
        if (x.Closed)
        {
            Point2[] ring = LoopEntry.SplitAt(x.Points, cur);
            sink(m.Source, m.Path, ring);
            return ring[0];
        }

        Point2[] pts = x.Points.ToArray();
        if (m.Reversed)
        {
            Array.Reverse(pts);
        }

        sink(m.Source, m.Path, pts);
        return pts[^1];
    }

    private static Point2 LastPoint(InfillPath x) => x.Closed ? x.Points[0] : x.Points[^1];

    private static (double X, double Y) D(Point2 p) => (p.X, p.Y);

    private static string Fmt(int v) => v.ToString(System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>
/// 闭合挤出环从给定点进入（照参照实现自行实现〔Lix `ExtrusionEntity.cpp` ExtrusionLoop::get_closest_path_and_point / split_at、`Polyline.cpp` Polyline3::split_at〕）：
/// <list type="number">
/// <item>垂足：逐边（含闭合边）求投影，theta 公式、截断取整；距离平方严格更小才替换。</item>
/// <item>查询点离该边某端点不足 1 µm（scaled_epsilon）时垂足改为该端点（两端比较取近者，相等取终点）。</item>
/// <item>在首尾相接的折线上找与垂足相等的第一个顶点，在该处切开；否则重新逐边投影定边，插入垂足。两段按"后段 + 前段"拼接，相接处的重复点去掉。</item>
/// </list>
/// 返回从进入点起的环（不重复首点）。
/// </summary>
internal static class LoopEntry
{
    private const double ScaledEpsilon = 1000; // scaled<double>(0.001)，nm

    internal static Point2[] SplitAt(ReadOnlySpan<Point2> ring, Point2 q)
    {
        int n = ring.Length;
        var pts = new List<Point2>(n + 1);
        for (int i = 0; i < n; i++)
        {
            pts.Add(ring[i]);
        }

        pts.Add(ring[0]);

        // 1. 垂足。
        double best = double.MaxValue;
        int seg = 0;
        Point2 foot = default;
        for (int i = 0; i + 1 < pts.Count; i++)
        {
            Point2 f = Project(q, pts[i], pts[i + 1]);
            double d2 = Sq(f, q);
            if (d2 < best)
            {
                best = d2;
                foot = f;
                seg = i;
            }
        }

        // 2. 端点吸附。
        double d21 = Sq(q, pts[seg]), d22 = Sq(q, pts[seg + 1]);
        const double Thr2 = ScaledEpsilon * ScaledEpsilon;
        if (d21 < d22)
        {
            if (d21 < Thr2)
            {
                foot = pts[seg];
            }
        }
        else if (d22 < Thr2)
        {
            foot = pts[seg + 1];
        }

        // 3. 切开并拼接。
        List<Point2> p1, p2;
        int k = pts.IndexOf(foot);
        if (k >= 0)
        {
            (p1, p2) = SplitAtIndex(pts, k);
        }
        else
        {
            int lineIdx = 0;
            Point2 p = pts[0];
            double min = Norm(p, foot);
            for (int j = 0; j + 1 < pts.Count; j++)
            {
                Point2 t = Project(foot, pts[j], pts[j + 1]);
                if (Norm(t, foot) < min)
                {
                    p = t;
                    min = Norm(p, foot);
                    lineIdx = j;
                }
            }

            int kk = pts.IndexOf(p);
            if (kk >= 0)
            {
                (p1, p2) = SplitAtIndex(pts, kk);
                Append(p1, foot);
                AppendBefore(p2, foot);
            }
            else
            {
                (p1, _) = SplitAtIndex(pts, lineIdx);
                Append(p1, foot);
                (_, p2) = SplitAtIndex(pts, lineIdx + 1);
                AppendBefore(p2, foot);
            }
        }

        List<Point2> joined;
        if (p1.Count < 2)
        {
            joined = p2;
        }
        else if (p2.Count < 2)
        {
            joined = p1;
        }
        else
        {
            joined = p2;
            Append(joined, p1[0]);
            for (int i = 1; i < p1.Count; i++)
            {
                joined.Add(p1[i]);
            }
        }

        if (joined.Count > 1 && joined[^1] == joined[0])
        {
            joined.RemoveAt(joined.Count - 1);
        }

        return [.. joined];
    }

    /// <summary>
    /// 带逐点 Z 偏移的闭合环从给定点进入（Z 抗锯齿的螺旋墙环）〔照 Lix `Polyline.cpp` Polyline3::split_at：插入的垂足在前段末尾取前段末点的 Z、
    /// 在后段开头取后段首点的 Z；重复点按三维相等去掉〕。垂足与切点的求法同 <see cref="SplitAt(ReadOnlySpan{Point2}, Point2)"/>（平面）。
    /// 返回从进入点起的环与对应偏移（不重复首点；回到首点用首点的偏移）。
    /// </summary>
    internal static (Point2[] Points, long[] Z) SplitAt(ReadOnlySpan<Point2> ring, ReadOnlySpan<long> ringZ, Point2 q)
    {
        int n = ring.Length;
        var pts = new List<(Point2 P, long Z)>(n + 1);
        for (int i = 0; i < n; i++)
        {
            pts.Add((ring[i], ringZ[i]));
        }

        pts.Add((ring[0], ringZ[0]));

        double best = double.MaxValue;
        int seg = 0;
        Point2 foot = default;
        for (int i = 0; i + 1 < pts.Count; i++)
        {
            Point2 f = Project(q, pts[i].P, pts[i + 1].P);
            double d2 = Sq(f, q);
            if (d2 < best)
            {
                best = d2;
                foot = f;
                seg = i;
            }
        }

        double d21 = Sq(q, pts[seg].P), d22 = Sq(q, pts[seg + 1].P);
        const double Thr2 = ScaledEpsilon * ScaledEpsilon;
        if (d21 < d22)
        {
            if (d21 < Thr2)
            {
                foot = pts[seg].P;
            }
        }
        else if (d22 < Thr2)
        {
            foot = pts[seg + 1].P;
        }

        List<(Point2 P, long Z)> p1, p2;
        int k = pts.FindIndex(t => t.P == foot);
        if (k >= 0)
        {
            (p1, p2) = SplitAtIndex(pts, k);
        }
        else
        {
            int lineIdx = 0;
            Point2 p = pts[0].P;
            double min = Norm(p, foot);
            for (int j = 0; j + 1 < pts.Count; j++)
            {
                Point2 t = Project(foot, pts[j].P, pts[j + 1].P);
                if (Norm(t, foot) < min)
                {
                    p = t;
                    min = Norm(p, foot);
                    lineIdx = j;
                }
            }

            int kk = pts.FindIndex(t => t.P == p);
            if (kk >= 0)
            {
                (p1, p2) = SplitAtIndex(pts, kk);
            }
            else
            {
                (p1, _) = SplitAtIndex(pts, lineIdx);
                (_, p2) = SplitAtIndex(pts, lineIdx + 1);
            }

            Append(p1, (foot, p1[^1].Z));
            AppendBefore(p2, (foot, p2[0].Z));
        }

        List<(Point2 P, long Z)> joined;
        if (p1.Count < 2)
        {
            joined = p2;
        }
        else if (p2.Count < 2)
        {
            joined = p1;
        }
        else
        {
            joined = p2;
            Append(joined, p1[0]);
            for (int i = 1; i < p1.Count; i++)
            {
                joined.Add(p1[i]);
            }
        }

        if (joined.Count > 1 && joined[^1].P == joined[0].P)
        {
            joined.RemoveAt(joined.Count - 1);
        }

        var outP = new Point2[joined.Count];
        var outZ = new long[joined.Count];
        for (int i = 0; i < joined.Count; i++)
        {
            (outP[i], outZ[i]) = joined[i];
        }

        return (outP, outZ);
    }

    private static (List<T> P1, List<T> P2) SplitAtIndex<T>(List<T> pts, int index)
    {
        if (index == 0)
        {
            return ([pts[0]], [.. pts]);
        }

        if (index == pts.Count - 1)
        {
            return ([.. pts], [pts[^1]]);
        }

        return (pts.GetRange(0, index + 1), pts.GetRange(index, pts.Count - index));
    }

    private static void Append(List<(Point2 P, long Z)> pl, (Point2 P, long Z) p)
    {
        if (pl.Count == 0 || pl[^1] != p)
        {
            pl.Add(p);
        }
    }

    private static void AppendBefore(List<(Point2 P, long Z)> pl, (Point2 P, long Z) p)
    {
        if (pl.Count == 0 || pl[0] != p)
        {
            pl.Insert(0, p);
        }
    }

    private static (List<Point2> P1, List<Point2> P2) SplitAtIndex(List<Point2> pts, int index)
    {
        if (index == 0)
        {
            return ([pts[0]], [.. pts]);
        }

        if (index == pts.Count - 1)
        {
            return ([.. pts], [pts[^1]]);
        }

        return (pts.GetRange(0, index + 1), pts.GetRange(index, pts.Count - index));
    }

    private static void Append(List<Point2> pl, Point2 p)
    {
        if (pl.Count == 0 || pl[^1] != p)
        {
            pl.Add(p);
        }
    }

    private static void AppendBefore(List<Point2> pl, Point2 p)
    {
        if (pl.Count == 0 || pl[0] != p)
        {
            pl.Insert(0, p);
        }
    }

    /// <summary>原版 Point::projection_onto(Line)：theta 公式，落在 [0, 1] 内取仿射组合并截断取整，否则取近端点（相等取 b）。</summary>
    internal static Point2 Project(Point2 p, Point2 a, Point2 b)
    {
        if (a == b)
        {
            return a;
        }

        double lx = b.X - (double)a.X, ly = b.Y - (double)a.Y;
        double theta = (((b.X - (double)p.X) * lx) + ((b.Y - (double)p.Y) * ly)) / ((lx * lx) + (ly * ly));
        if (theta >= 0.0 && theta <= 1.0)
        {
            return new Point2((long)((theta * a.X) + ((1.0 - theta) * b.X)), (long)((theta * a.Y) + ((1.0 - theta) * b.Y)));
        }

        return Sq(a, p) < Sq(b, p) ? a : b;
    }

    private static double Sq(Point2 a, Point2 b)
    {
        double dx = a.X - (double)b.X, dy = a.Y - (double)b.Y;
        return (dx * dx) + (dy * dy);
    }

    private static double Norm(Point2 a, Point2 b) => Math.Sqrt(Sq(a, b));
}
