using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Support;

namespace SlicerNet.Core.Paths;

/// <summary>
/// 支撑组的层内顺序，照参照实现自行实现〔Lix 3bd21e04 `GCode.cpp` extrude_support、`ShortestPath.cpp`
/// chain_and_reorder_extrusion_entities、`SupportCommon.cpp`〕：
/// 一个实例本块耗材承担的全部支撑单元平铺为一组，输入次序照原版 support_fills：层厚降序（稳定），同层厚按原版层缓存次序，
/// 界面与底部接触内先全部周边、后全部填充线；次序只影响平局。可反向：开放线与界面周边（原版是首末同点的 ExtrusionPath、不是 loop，反向照样执行）；
/// 树身环、双圈与首层岛（no_sort 集合）不反向。从当前点起做带反向约束的多片段贪心再按 OrcaSlicer 2.5.2 改进（<see cref="ShortestPath.GreedyConstrainedImproved"/>）；
/// 反向的开放线倒序，反向的界面周边从第 0 点起反走一周。不另选入口（原版无接缝选点）。纯函数，结果只取决于单元列表与起点。
/// </summary>
internal static class SupportPathOrder
{
    internal static Point2 Order(IReadOnlyList<SupportPathUnit> units, Point2 start, List<ExtrusionPath> into)
    {
        ArgumentNullException.ThrowIfNull(units);
        ArgumentNullException.ThrowIfNull(into);

        // 支撑熨烫放在最后：原版先按用途打本耗材的其余支撑，界面耗材再单独串一遍 erIroning〔Lix 3bd21e04 GCode.cpp〕；熨烫单元只落在界面耗材的块里。
        bool hasIroning = false;
        foreach (SupportPathUnit x in units)
        {
            hasIroning |= IsIroning(x);
        }

        if (hasIroning)
        {
            var rest = new List<SupportPathUnit>(units.Count);
            var ironing = new List<SupportPathUnit>();
            foreach (SupportPathUnit x in units)
            {
                (IsIroning(x) ? ironing : rest).Add(x);
            }

            return OrderChain(ironing, OrderChain(rest, start, into), into);
        }

        return OrderChain(units, start, into);
    }

    private static bool IsIroning(SupportPathUnit u) => u.Paths.Count > 0 && u.Paths[0].Role == ExtrusionRole.Ironing;

    private static Point2 OrderChain(IReadOnlyList<SupportPathUnit> units, Point2 start, List<ExtrusionPath> into)
    {

        var keyed = new List<(long NegHeight, int Cache, int Sub, int Index)>(units.Count);
        for (int u = 0; u < units.Count; u++)
        {
            SupportPathUnit x = units[u];
            if (x.Paths.Count == 0)
            {
                continue;
            }

            bool interfaceCache = x.Use is SupportAreaUse.Interface or SupportAreaUse.BottomContact;
            int sub = interfaceCache && x.Kind != SupportUnitKind.ClosedPerimeter ? 1 : 0;
            keyed.Add((-(x.ItemHeightNm > 0 ? x.ItemHeightNm : x.Paths[0].HeightNm), CacheRank(x.Use), sub, u));
        }

        if (keyed.Count == 0)
        {
            return start;
        }

        // 经典树（单元已按原版层内次序排好）：不按用途预排序，输入次序即平局次序〔Lix GCode.cpp〕。
        if (!units[keyed[0].Index].PreChained)
        {
            Collections.StableSort.Sort(keyed);
        }

        var ents = new SupportPathUnit[keyed.Count];
        for (int i = 0; i < ents.Length; i++)
        {
            ents[i] = units[keyed[i].Index];
        }

        List<(int Index, bool Reverse)> chain = ShortestPath.GreedyConstrainedImproved(
            (i, first) =>
            {
                Point2 p = first ? Head(ents[i]) : Tail(ents[i]);
                return (p.X, p.Y);
            },
            i => CanReverse(ents[i]),
            ents.Length,
            (start.X, start.Y));

        // 3. 输出。
        Point2 exit = start;
        foreach ((int index, bool reverse) in chain)
        {
            SupportPathUnit x = ents[index];
            bool loops = x.Kind is SupportUnitKind.Loop or SupportUnitKind.Group;
            bool multi = x.Paths.Count > 1 && x.Kind is SupportUnitKind.OpenLine or SupportUnitKind.ClosedPerimeter;
            for (int i = 0; i < x.Paths.Count; i++)
            {
                if (loops && x.Paths[i].Closed)
                {
                    // 经典树的挤出环：从当前点切开、剪尾（反向对环无效，原版 chain_extrusion_entities 忽略环的反向）。
                    if (LoopOut(x.Paths[i], exit, x.LoopClipNm) is ExtrusionPath l)
                    {
                        into.Add(l);
                        exit = l.Points[^1];
                    }

                    continue;
                }

                // 反向时多段单元（按重叠层裁开的路径，原版 ExtrusionMultiPath）连段的次序一起倒过来。
                ExtrusionPath p = reverse ? Reverse(x.Paths[x.Paths.Count - 1 - i]) : x.Paths[i];
                if (multi && p.Attributes.TreeSupportWipe)
                {
                    // 多段单元是原版 ExtrusionMultiPath，擦嘴走 extrude_multi_path（反向回走），不取树形支撑单条路径的擦嘴〔Lix 3bd21e04 GCode.cpp〕。
                    p = p.WithAttributes(p.Attributes with { TreeSupportWipe = false });
                }

                into.Add(p);
                exit = p.Closed ? p.Points[0] : p.Points[^1];
            }
        }

        return exit;
    }

    private static int CacheRank(SupportAreaUse use) => use switch
    {
        SupportAreaUse.BottomContact => 0,
        SupportAreaUse.Interface => 1,
        SupportAreaUse.Transition => 2,
        _ => 3,
    };

    // 按重叠层裁开的多段单元（ItemHeightNm > 0，原版 ExtrusionMultiPath）整体可反向。
    private static bool CanReverse(SupportPathUnit u) =>
        (u.Paths.Count == 1 || (u.ItemHeightNm > 0 && u.Kind is SupportUnitKind.OpenLine or SupportUnitKind.ClosedPerimeter)) && u.Kind switch
        {
            SupportUnitKind.OpenLine => !u.Paths[0].Closed,
            SupportUnitKind.ClosedPerimeter => true,
            SupportUnitKind.Loop => true, // 原版 is_loop() 可反向，但反向不执行（首末同点）
            _ => false,
        };

    /// <summary>挤出环的写出〔Lix `GCode.cpp` extrude_loop〕：从 <paramref name="cur"/> 在环上的最近点切开（<see cref="LoopEntry.SplitAt"/>），回到切点后末端剪去
    /// <paramref name="clipNm"/>，得开放路径。剪完为空时不出。</summary>
    private static ExtrusionPath? LoopOut(ExtrusionPath p, Point2 cur, long clipNm)
    {
        Point2[] ring = LoopEntry.SplitAt(p.Points, cur);
        PathArcs? arcs = p.Arcs;
        if (arcs is not null && ring.Length == p.Points.Length + 1)
        {
            // 切点插在圆弧链的边内：改为圆上的点，链在此分开〔Lix Polyline.cpp split_at〕。
            Point2 q = ring[0];
            arcs = arcs.SplitAt(ring[^1], ring[1], ref q);
            ring[0] = q;
        }
        else if (arcs is not null)
        {
            // 切点为已有顶点：是圆弧链的内部点时链在此切开（Polyline.cpp split_at_index）。
            Point2 v = ring[0];
            arcs = arcs.SplitAtVertex(ref v);
            ring[0] = v;
        }

        var pts = new List<Point2>(ring.Length + 1);
        pts.AddRange(ring);
        pts.Add(ring[0]);
        List<Point2> open = clipNm > 0 ? SupportToolpaths.ClipEnd(pts, clipNm) : pts;
        if (open.Count < 2)
        {
            return null;
        }

        if (arcs is not null && open[^1] != pts[open.Count - 1])
        {
            // 停止点投影到圆上〔Polyline.cpp clip_end〕。
            Point2 end = open[^1];
            arcs = arcs.ClipEnd(open[^2], pts[open.Count - 1], ref end);
            open[^1] = end;
        }

        return new ExtrusionPath([.. open], false, p.WidthNm, p.HeightNm, p.Role, p.FirstLayer, p.Attributes with { LoopWithGap = true, TreeSupportWipe = false }, p.Source)
        {
            SmallSupportSpeedMmS = p.SmallSupportSpeedMmS,
            Arcs = arcs,
        };
    }

    private static Point2 Head(SupportPathUnit u) => u.Paths[0].Points[0];

    private static Point2 Tail(SupportPathUnit u)
    {
        ExtrusionPath p = u.Paths[^1];
        return p.Closed ? p.Points[0] : p.Points[^1];
    }

    /// <summary>反向：开放路径倒序；闭合路径从第 0 点起反走一周（原版首末同点的折线整条倒序）。</summary>
    private static ExtrusionPath Reverse(ExtrusionPath p)
    {
        Point2[] pts = p.Points.ToArray();
        if (p.Closed)
        {
            Array.Reverse(pts, 1, pts.Length - 1);
        }
        else
        {
            Array.Reverse(pts);
        }

        return new(pts, p.Closed, p.WidthNm, p.HeightNm, p.Role, p.FirstLayer, p.Attributes, p.Source) { SmallSupportSpeedMmS = p.SmallSupportSpeedMmS, Arcs = p.Arcs }; // 圆弧链正反都查
    }
}

internal sealed class SupportLayerPaths
{
    private readonly Dictionary<(FilamentId Filament, ObjectRef Owner), (ToolId Tool, List<SupportPathUnit> Units)> _items = [];

    public bool IsEmpty => _items.Count == 0;

    /// <summary>支撑耗材限定钉入本层、却没有支撑路径落在其上的耗材：原版排进本层换刀，P7 照只换刀的块补空块。</summary>
    public SortedDictionary<int, ToolId> Reserved { get; } = [];

    public void Add(FilamentId filament, ToolId tool, ObjectRef owner, SupportPathUnit unit)
    {
        if (!_items.TryGetValue((filament, owner), out (ToolId Tool, List<SupportPathUnit> Units) e))
        {
            e = (tool, []);
            _items[(filament, owner)] = e;
        }

        e.Units.Add(unit);
    }

    public bool TryGet(FilamentId filament, ObjectRef owner, out ToolId tool, out IReadOnlyList<SupportPathUnit> units)
    {
        if (_items.TryGetValue((filament, owner), out (ToolId Tool, List<SupportPathUnit> Units) e))
        {
            tool = e.Tool;
            units = e.Units;
            return true;
        }

        tool = default;
        units = [];
        return false;
    }

    /// <summary>全部键，按（耗材，实例）升序。</summary>
    public List<(FilamentId Filament, ObjectRef Owner, ToolId Tool)> Keys()
    {
        var keys = new List<(FilamentId, ObjectRef, ToolId)>(_items.Count);
        foreach (KeyValuePair<(FilamentId Filament, ObjectRef Owner), (ToolId Tool, List<SupportPathUnit> Units)> kv in _items)
        {
            keys.Add((kv.Key.Filament, kv.Key.Owner, kv.Value.Tool));
        }

        Collections.StableSort.Sort(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(keys), Comparer<(FilamentId, ObjectRef, ToolId)>.Create(static (a, b) =>
        {
            int c = a.Item1.CompareTo(b.Item1);
            return c != 0 ? c : a.Item2.CompareTo(b.Item2);
        }));
        return keys;
    }
}
