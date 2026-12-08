using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Infill;

namespace SlicerNet.Core.Paths;

internal enum InfillUnitKind : byte
{
    Open = 0,
    Closed = 1,
    Chain = 2,
}

/// <summary>填充的排序单元。<see cref="Seq"/> 为规范序号（首成员的列表下标）；<see cref="Members"/> 为成员路径的列表下标（链按链序，其余只有一个）。</summary>
internal readonly record struct InfillUnit(InfillUnitKind Kind, int Seq, int[] Members, bool Reversible)
{
    /// <summary>
    /// 一个岛的填充单元，按规范序号升序。<paramref name="islandPaths"/> 为该岛路径的列表下标（升序）。
    /// 链在区域内的岛一致性由调用方先行检查（<see cref="CheckChains"/>）。
    /// </summary>
    public static List<InfillUnit> Build(RegionOrderInput input, List<int> islandPaths)
    {
        ReadOnlySpan<InfillPath> paths = input.Infill.Paths;
        var units = new List<InfillUnit>(islandPaths.Count);
        var chainMembers = new List<List<int>?>(islandPaths.Count); // 与 units 平行；非链单元为 null
        var chainUnit = new Dictionary<int, int>();
        foreach (int p in islandPaths)
        {
            InfillPath path = paths[p];
            if (path.Closed && path.Points.Length < 3)
            {
                throw LayerPathPlanner.StructFailure("closed infill path " + Fmt(p) + " has fewer than 3 points");
            }

            if (path.Chain < 0)
            {
                units.Add(path.Closed
                    ? new InfillUnit(InfillUnitKind.Closed, p, [p], false)
                    : new InfillUnit(InfillUnitKind.Open, p, [p], path.Reversible));
                chainMembers.Add(null);
                continue;
            }

            if (path.Closed)
            {
                throw LayerPathPlanner.StructFailure("closed infill path " + Fmt(p) + " cannot be a member of a pre-ordered chain");
            }

            if (chainUnit.TryGetValue(path.Chain, out int u))
            {
                chainMembers[u]!.Add(p);
            }
            else
            {
                chainUnit.Add(path.Chain, units.Count);
                units.Add(new InfillUnit(InfillUnitKind.Chain, p, [p], path.ChainReversible));
                chainMembers.Add([p]);
            }
        }

        for (int u = 0; u < units.Count; u++)
        {
            if (chainMembers[u] is not List<int> m)
            {
                continue;
            }

            // 链序 = ChainIndex（从 0 连续）；规范序号 = 链首成员（ChainIndex 0）的列表下标（Q304-4 暂行）。
            var keyed = new (int ChainIndex, int Path)[m.Count];
            for (int t = 0; t < keyed.Length; t++)
            {
                keyed[t] = (paths[m[t]].ChainIndex, m[t]);
            }

            StableSort.Sort(keyed);
            int[] ordered = new int[keyed.Length];
            for (int t = 0; t < keyed.Length; t++)
            {
                ordered[t] = keyed[t].Path;
                if (keyed[t].ChainIndex != t)
                {
                    throw LayerPathPlanner.StructFailure("pre-ordered chain " + Fmt(paths[m[0]].Chain) + " has non-contiguous chain indices");
                }
            }

            // 只有一条成员的链按普通开放路径的方向约束处理：
            // 链成员自身恒不可反向，因此单成员链可反向当且仅当整链可反序。
            InfillPath head = paths[ordered[0]];
            units[u] = ordered.Length == 1
                ? new InfillUnit(InfillUnitKind.Open, ordered[0], [ordered[0]], head.Reversible || head.ChainReversible)
                : new InfillUnit(InfillUnitKind.Chain, ordered[0], ordered, head.ChainReversible);
        }

        return units;
    }

    /// <summary>同一链的成员必须在同一岛（链号在区域内唯一）。</summary>
    public static void CheckChains(RegionOrderInput input)
    {
        ReadOnlySpan<InfillPath> paths = input.Infill.Paths;
        var islandOfChain = new Dictionary<int, int>();
        for (int p = 0; p < paths.Length; p++)
        {
            int chain = paths[p].Chain;
            if (chain < 0)
            {
                continue;
            }

            if (islandOfChain.TryGetValue(chain, out int island))
            {
                if (island != paths[p].Island)
                {
                    throw LayerPathPlanner.StructFailure("pre-ordered chain " + Fmt(chain) + " spans more than one island");
                }
            }
            else
            {
                islandOfChain.Add(chain, paths[p].Island);
            }
        }
    }

    /// <summary>把本单元的入口候选加入贪心（候选序号：开放 / 链正向 0、反向 1；闭合为顶点下标）。</summary>
    public void AddCandidates(GreedyPick picker, int unit, ReadOnlySpan<InfillPath> paths)
    {
        switch (Kind)
        {
            case InfillUnitKind.Closed:
                ReadOnlySpan<Point2> ring = paths[Members[0]].Points;
                for (int v = 0; v < ring.Length; v++)
                {
                    picker.Add(ring[v], unit, Seq, v);
                }

                break;
            default:
                picker.Add(paths[Members[0]].Points[0], unit, Seq, 0);
                if (Reversible)
                {
                    picker.Add(paths[Members[^1]].Points[^1], unit, Seq, 1);
                }

                break;
        }
    }

    public Point2 Emit(int candidate, ReadOnlySpan<InfillPath> paths, Action<int, Point2[]> sink)
    {
        switch (Kind)
        {
            case InfillUnitKind.Closed:
            {
                ReadOnlySpan<Point2> ring = paths[Members[0]].Points;
                var pts = new Point2[ring.Length];
                for (int t = 0; t < pts.Length; t++)
                {
                    pts[t] = ring[(candidate + t) % ring.Length];
                }

                sink(Members[0], pts);
                return ring[candidate];
            }

            default:
            {
                bool reversed = candidate == 1;
                for (int t = 0; t < Members.Length; t++)
                {
                    int p = Members[reversed ? Members.Length - 1 - t : t];
                    Point2[] pts = paths[p].Points.ToArray();
                    if (reversed)
                    {
                        Array.Reverse(pts);
                    }

                    sink(p, pts);
                }

                return reversed ? paths[Members[0]].Points[0] : paths[Members[^1]].Points[^1];
            }
        }
    }

    private static string Fmt(int v) => v.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
