using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Support;

/// <summary>
/// 有机树 + 筏〔Lix：Support/TreeSupportCommon.hpp、TreeSupport3D.cpp、SupportCommon.cpp〕：支撑层网格 = 筏层 + 筏接触层到物体底之间的间隙层 + 物体层；
/// 树穿过筏层落到床面，筏基照 <c>generate_raft_base</c> 的有机树分支：树在第 0 层的截面并入筏首层，筏基层 / 筏界面层减去同层的树。
/// </summary>
internal static class OrganicRaft
{
    /// <summary>原版 EPSILON（1e-4 mm）。</summary>
    private const long EpsilonNm = 100;

    /// <summary>筏接触区等的细外扩 0.5 mm（N &gt; 1）〔Lix：SupportCommon.cpp〕。</summary>
    private const long InflateNm = 500_000;

    /// <summary>合成网格：筏层顶为 <see cref="RaftPlan.Tops"/>；筏接触层顶到物体底（抬升）的距离 &gt; ε 时按 ⌈(距离 − ε) / <paramref name="stepNm"/>⌉ 等分出间隙层；
    /// 其后接物体层。物体层 0 的层底须为抬升。</summary>
    /// <param name="classic">经典树：一层筏时原版层表在层 0 之上照建一个界面层（顶 = 首层高 + 界面层厚），间隙从该层顶量起；
    /// 该层顶高过抬升时（与物体首层重叠）网格里只放一层到抬升的占位层，出线按原版层顶与层厚（<see cref="ClassicTreePaths.RaftLayers"/>）。</param>
    internal static (LayerSet Grid, int Lo) Grid(RaftPlan raft, LayerSet grid, long stepNm, bool classic = false)
    {
        ArgumentNullException.ThrowIfNull(raft);
        ArgumentNullException.ThrowIfNull(grid);
        if (grid.Count == 0 || grid[0].BottomNm != raft.LiftNm)
        {
            throw new InvalidOperationException("organic raft: object layer 0 does not start at the raft lift (D-RFT-001 section 8)");
        }

        var tops = new List<long>(raft.Layers + grid.Count + 4);
        tops.AddRange(raft.Tops);
        long from = raft.ContactTopNm;
        if (classic && raft.Layers == 1)
        {
            from = raft.ContactTopNm + raft.InterfaceHeightNm;
            if (raft.LiftNm - raft.ContactTopNm > EpsilonNm)
            {
                tops.Add(from < raft.LiftNm - EpsilonNm ? from : raft.LiftNm);
            }

            // 间隙为 0 时放不下占位层：只在只筏时到这里（开支撑时 P2 判 RAFT_CLASSIC_ONE_LAYER_ZERO_GAP），原版不生树、界面层无线，不入网格。
        }

        long dist = raft.LiftNm - from;
        if (dist > EpsilonNm)
        {
            long steps = Math.Max(1, (long)Math.Ceiling((dist - EpsilonNm) / (double)Math.Max(1, stepNm)));
            for (long i = 1; i <= steps; i++)
            {
                tops.Add(i == steps ? raft.LiftNm : from + (long)Math.Floor((dist * (double)i / steps) + 0.5));
            }
        }

        int lo = tops.Count;
        foreach (LayerSpec l in grid.Layers)
        {
            tops.Add(l.TopNm);
        }

        return (LayerSet.FromTops(grid.Group, tops.ToArray(), 0), lo);
    }

    internal static List<T> Shift<T>(IReadOnlyList<T> items, int lo, T empty)
    {
        ArgumentNullException.ThrowIfNull(items);
        var r = new List<T>(items.Count + lo);
        for (int i = 0; i < lo; i++)
        {
            r.Add(empty);
        }

        r.AddRange(items);
        return r;
    }

    /// <summary>
    /// 筏基（<c>generate_raft_base</c>，N &gt; 1 的筏分支）与筏层出线分类：界面区 = 筏接触层顶部接触与最低的筏层界面各 ⊕ 0.5 mm（方角）之并；
    /// 最低的树层层底在筏界面层顶附近时为柱子（原版经典分支），否则其截面为首层截面（有机树分支）。筏基 = 柱子 ∪ 界面区；其后的基层 / 界面层减去同层树。
    /// </summary>
    internal static List<SupportLayer> Apply(
        List<SupportLayer> layers, LayerSet grid, RaftPlan raft, long firstLayerExpansionNm, FilamentId? baseFilament, FilamentId? interfaceFilament, Func<Func<SupportGeo, PolygonSet>, PolygonSet> ops)
    {
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(grid);
        ArgumentNullException.ThrowIfNull(raft);
        ArgumentNullException.ThrowIfNull(ops);
        int contact = raft.Layers - 1;
        if (contact == 0)
        {
            // 一层筏：原版不出筏层（generate_raft_base 的 raft_layers() == 1 一支，首层法兰另做），层 0 的接触按筏接触出线。
            var one = new List<SupportLayer>(layers.Count);
            foreach (SupportLayer l in layers)
            {
                if (l.ObjectLayer != 0)
                {
                    one.Add(l);
                    continue;
                }

                var areas = new List<SupportArea>(l.Areas.Count);
                foreach (SupportArea a in l.Areas)
                {
                    areas.Add(a.Use == SupportAreaUse.Interface ? a with { Raft = SupportRaftKind.Contact } : a);
                }

                one.Add(l with { Areas = areas });
            }

            return one;
        }

        var byLayer = new SortedDictionary<int, SupportLayer>();
        foreach (SupportLayer l in layers)
        {
            byLayer[l.ObjectLayer] = l;
        }

        PolygonSet Get(int k, SupportAreaUse use)
        {
            if (!byLayer.TryGetValue(k, out SupportLayer? l))
            {
                return PolygonSet.Empty;
            }

            var parts = new List<PolygonSet>();
            foreach (SupportArea a in l.Areas)
            {
                if (a.Use == use)
                {
                    parts.Add(a.Region);
                }
            }

            return parts.Count == 0 ? PolygonSet.Empty : parts.Count == 1 ? parts[0] : ops(g => g.Union(parts));
        }

        // 界面区：筏接触层的顶部接触（筏接触区与同层树顶盖）与筏接触层以下最低一层的界面（原版不清接触层以下的界面层）。
        var ifaceParts = new List<PolygonSet>();
        PolygonSet top = Get(contact, SupportAreaUse.Interface);
        if (top.Count > 0)
        {
            ifaceParts.Add(top);
        }

        for (int k = 0; k < contact; k++)
        {
            PolygonSet low = Get(k, SupportAreaUse.Interface);
            if (low.Count > 0)
            {
                ifaceParts.Add(low);
                break;
            }
        }

        var inflated = new List<PolygonSet>(ifaceParts.Count);
        foreach (PolygonSet p in ifaceParts)
        {
            inflated.Add(ops(g => g.Offset(p, InflateNm, JoinKind.Square, 2.0)));
        }

        PolygonSet iface = inflated.Count == 0 ? PolygonSet.Empty : ops(g => g.Union(inflated));

        // 柱子 / 首层截面：最低的树层（原版 intermediate_layers.front()，层底须 ≤ 筏界面层顶 + ε）。
        PolygonSet columns = PolygonSet.Empty, first = PolygonSet.Empty;
        foreach ((int k, SupportLayer _) in byLayer)
        {
            PolygonSet tree = Get(k, SupportAreaUse.Base);
            if (tree.Count == 0)
            {
                continue;
            }

            long bottom = grid[k].BottomNm;
            if (bottom <= raft.InterfaceTopNm + EpsilonNm)
            {
                if (bottom >= raft.InterfaceTopNm - EpsilonNm)
                {
                    columns = tree;
                }
                else if (k == 0)
                {
                    first = tree;
                }
            }

            break;
        }

        PolygonSet baseArea = ops(g => g.Union([columns, iface]));
        PolygonSet columnsOnly = iface.Count == 0 ? columns : ops(g => g.Difference(columns, iface));
        long grow = Math.Max(0, firstLayerExpansionNm - InflateNm);
        PolygonSet layer0 = ops(g => g.Union([first, baseArea]));
        layer0 = grow > 0 && layer0.Count > 0 ? ops(g => g.Offset(layer0, grow, JoinKind.Miter, 3.0)) : layer0;

        var result = new List<SupportLayer>(layers.Count + contact + 1);
        for (int k = 0; k <= contact; k++)
        {
            var areas = new List<SupportArea>();
            PolygonSet tree = Get(k, SupportAreaUse.Base);
            if (k == 0)
            {
                if (layer0.Count > 0)
                {
                    areas.Add(new SupportArea(SupportAreaUse.Base, layer0, baseFilament) { Raft = SupportRaftKind.FirstLayer });
                }
            }
            else if (k < contact)
            {
                if (k < raft.BaseLayers)
                {
                    PolygonSet b = tree.Count == 0 ? baseArea : ops(g => g.Difference(baseArea, tree));
                    if (b.Count > 0)
                    {
                        areas.Add(new SupportArea(SupportAreaUse.Base, b, baseFilament) { Raft = SupportRaftKind.Base });
                    }
                }
                else
                {
                    PolygonSet i = tree.Count == 0 ? iface : ops(g => g.Difference(iface, tree));
                    if (i.Count > 0)
                    {
                        areas.Add(new SupportArea(SupportAreaUse.Interface, i, interfaceFilament) { Raft = SupportRaftKind.Interface });
                    }

                    PolygonSet c = tree.Count == 0 ? columnsOnly : ops(g => g.Difference(columnsOnly, tree));
                    if (c.Count > 0)
                    {
                        areas.Add(new SupportArea(SupportAreaUse.Base, c, baseFilament) { Raft = SupportRaftKind.Base });
                    }
                }

                if (tree.Count > 0)
                {
                    areas.Add(new SupportArea(SupportAreaUse.Base, tree, baseFilament));
                }
            }
            else
            {
                // 筏接触层：顶部接触按筏接触层出线（不合并）；其余用途照常。
                if (byLayer.TryGetValue(k, out SupportLayer? cl))
                {
                    foreach (SupportArea a in cl.Areas)
                    {
                        areas.Add(a.Use == SupportAreaUse.Interface ? a with { Raft = SupportRaftKind.Contact } : a);
                    }
                }
            }

            if (areas.Count > 0)
            {
                LayerSpec spec = grid[k];
                SupportLayer? own = byLayer.TryGetValue(k, out SupportLayer? ol) ? ol : null;
                result.Add(new SupportLayer(k, spec.TopNm, spec.ThicknessNm, areas)
                {
                    InterfaceSeed = own?.InterfaceSeed ?? false, // 界面序号的计数照带（SupportPathPass）
                    SeedOnlyLayersBefore = own?.SeedOnlyLayersBefore ?? 0,
                    IronArea = k == contact ? own?.IronArea ?? PolygonSet.Empty : PolygonSet.Empty,
                });
            }
        }

        foreach ((int k, SupportLayer l) in byLayer)
        {
            if (k > contact)
            {
                result.Add(l);
            }
        }

        return result;
    }
}
