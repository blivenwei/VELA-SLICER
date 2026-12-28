using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Slicing.MultiHead;
using C1 = SlicerNet.Core.Geo.Region.Clipper.Clipper1;
using C1Ops = SlicerNet.Core.Geo.Region.Clipper.Clipper1Ops;

namespace SlicerNet.Core.Slicing;

/// <summary>
/// 原版 <c>Layer::lslices</c>（<c>make_slices</c>）的唯一求法与共用表〔照 Lix Layer.cpp〕：单区域取其截面，多区域 <c>union_safety_offset_ex</c>
/// （各环 miter 外扩 10 nm、极限 3 后 NonZero 求并取孔洞树，弥合分色区域间的纳米级缝）。截面为区域 R^xy（象脚补偿前）。接缝、防跨越空驶、P6 细层窗口都取这一份。
/// </summary>
internal sealed class LayerSlices
{
    private static readonly ConditionalWeakTable<UnitSlot<SliceUnitResult>[], LayerSlices> Shared = new();

    /// <summary>（物体，实例）→ 层顶升序的（层顶，层底，该层的区域截面，区域次序）。</summary>
    private readonly Dictionary<(int Obj, int Inst), (long[] Tops, List<(long Bottom, PolygonSet Shape)>[] Members, long MaxSpan)> _byInstance = [];
    private readonly RegionRunPlan? _runs;

    private readonly HashSet<int> _multi = [];
    private readonly ConcurrentDictionary<(int Obj, int Inst, long Top), Lazy<PolygonSet>> _memo = new();
    private readonly ConcurrentDictionary<(int Obj, int Inst, int Layer, long LineWidthNm), Lazy<PolygonSet>> _liftMemo = new();

    /// <summary>象脚层多区域的原版 lslices（<see cref="SliceUnitResult.ElephantFootLslices"/>），按（物体，实例，层顶）。</summary>
    private readonly Dictionary<(int Obj, int Inst, long Top), PolygonSet> _elephantFoot = [];

    private LayerSlices(ReadOnlySpan<UnitSlot<SliceUnitResult>> regions, RegionRunPlan? runs)
    {
        _runs = runs;
        var collect = new SortedDictionary<(int Obj, int Inst), SortedDictionary<long, List<(long Bottom, PolygonSet Shape)>>>();
        var kinds = new Dictionary<int, (RegionConfigRef Config, FilamentId Filament)>();
        foreach (UnitSlot<SliceUnitResult> slot in regions)
        {
            if (slot.Value is not { } r || r.NotOutput)
            {
                continue;
            }

            if (r.ElephantFootLslices is { } ef && r.Regions.Length > 0)
            {
                RegionDescriptor d0 = r.Regions[0].Descriptor;
                _elephantFoot.TryAdd((d0.ObjectIndex.Value, d0.Instance.Value, d0.Layer.TopNm), ef);
            }

            foreach (LayerRegion lr in r.Regions)
            {
                RegionDescriptor d = lr.Descriptor;
                if (!kinds.TryGetValue(d.ObjectIndex.Value, out (RegionConfigRef Config, FilamentId Filament) kind))
                {
                    kinds[d.ObjectIndex.Value] = (d.Config, d.Filament);
                }
                else if (kind != (d.Config, d.Filament))
                {
                    _multi.Add(d.ObjectIndex.Value);
                }

                (int, int) key = (d.ObjectIndex.Value, d.Instance.Value);
                if (!collect.TryGetValue(key, out SortedDictionary<long, List<(long, PolygonSet)>>? layers))
                {
                    layers = [];
                    collect[key] = layers;
                }

                if (!layers.TryGetValue(d.Layer.TopNm, out List<(long, PolygonSet)>? list))
                {
                    list = [];
                    layers[d.Layer.TopNm] = list;
                }

                list.Add((d.Layer.BottomNm, lr.XyCompensated));
            }
        }

        foreach (KeyValuePair<(int Obj, int Inst), SortedDictionary<long, List<(long, PolygonSet)>>> kv in collect)
        {
            long maxSpan = 0;
            foreach (KeyValuePair<long, List<(long Bottom, PolygonSet Shape)>> l in kv.Value)
            {
                foreach ((long bottom, PolygonSet _) in l.Value)
                {
                    maxSpan = Math.Max(maxSpan, l.Key - bottom);
                }
            }

            _byInstance[kv.Key] = ([.. kv.Value.Keys], [.. kv.Value.Values], maxSpan);
        }
    }

    public static LayerSlices For(UnitSlot<SliceUnitResult>[] regions, SlicePlan? plan) =>
        Shared.GetValue(regions, r => new LayerSlices(r, plan?.Settings.RegionRuns));

    /// <summary>只拿到 P4 结果视图的调用方（支撑）用的同口径表，不入本次运行的共用缓存。</summary>
    public static LayerSlices Of(ReadOnlySpan<UnitSlot<SliceUnitResult>> regions, SlicePlan? plan) => new(regions, plan?.Settings.RegionRuns);

    /// <summary>
    /// 原版 <c>make_slices</c>：<paramref name="regionSlices"/> 为一层各区域的截面（每区域一项）。物体只有一个打印区域（<paramref name="multiRegion"/> 为 false，
    /// 原版 <c>m_regions.size() == 1</c>，层区域数按物体计、不按本层非空区域计）时取其本身，否则按 <c>union_safety_offset_ex</c>；没有截面为空。
    /// </summary>
    public static PolygonSet Make(IReadOnlyList<PolygonSet> regionSlices, bool multiRegion)
    {
        if (regionSlices.Count == 0)
        {
            return PolygonSet.Empty;
        }

        if (regionSlices.Count == 1 && !multiRegion)
        {
            return regionSlices[0];
        }

        return SafetyUnion(regionSlices);
    }

    /// <summary>原版 <c>union_safety_offset_ex(Polygons)</c> = <c>offset_ex(Polygons, ClipperSafetyOffset)</c>：各环 miter（极限 3）外扩 10 后
    /// NonZero 求并取孔洞树。</summary>
    public static PolygonSet SafetyUnion(IReadOnlyList<PolygonSet> sets)
    {
        var paths = new List<List<C1.IntPoint>>();
        foreach (PolygonSet s in sets)
        {
            paths.AddRange(C1Ops.ToPaths(s));
        }

        return paths.Count == 0 ? PolygonSet.Empty : C1Ops.FromTree(C1Ops.ExpandTree(paths, 10f, C1.JoinType.jtMiter, 3.0).Childs);
    }

    /// <summary>
    /// 实例在层顶 <paramref name="topNm"/> 的 lslices；该实例没有层顶为它的层时为 null。按区域合层的实例取细层 lslices（合层不改它）；
    /// 其余实例取该层顶的全部区域，另计入同实例跨过该层顶的层（层底 &lt; 层顶 &lt; 其层顶，各头层高独立时组间层集合不同）。
    /// </summary>
    public PolygonSet? At(ObjectRef inst, long topNm)
    {
        (int, int) key = (inst.ObjectIndex.Value, inst.Instance.Value);
        if (!_byInstance.TryGetValue(key, out (long[] Tops, List<(long Bottom, PolygonSet Shape)>[] Members, long MaxSpan) e) || Array.BinarySearch(e.Tops, topNm) < 0)
        {
            return null;
        }

        return _memo.GetOrAdd((key.Item1, key.Item2, topNm), k => new Lazy<PolygonSet>(() => Compute(k.Obj, k.Inst, k.Top, e))).Value;
    }

    /// <summary>
    /// 同 <see cref="At"/>，但层顶 <paramref name="topNm"/> 可以不是本实例任何单元的层顶（物体层表里没有周长的细层）：按区域合层的实例取该细层的 lslices，
    /// 其余取同实例跨过该层顶的层（层底 &lt; 层顶 &lt; 其层顶）；都没有时为空。
    /// </summary>
    public PolygonSet AtObjectLayer(ObjectRef inst, long topNm)
    {
        if (At(inst, topNm) is { } exact)
        {
            return exact;
        }

        (int, int) key = (inst.ObjectIndex.Value, inst.Instance.Value);
        if (_runs is not null && _runs.Instances.TryGetValue(key, out PlannedInstance? pi) && pi.FineSlices.Length == pi.Fine.Count
            && Pipeline.Stages.FineShellIndex.FineIndex(pi.Fine, topNm) is int f and >= 0)
        {
            return pi.FineSlices[f];
        }

        if (!_byInstance.TryGetValue(key, out (long[] Tops, List<(long Bottom, PolygonSet Shape)>[] Members, long MaxSpan) e))
        {
            return PolygonSet.Empty;
        }

        var sets = new List<PolygonSet>();
        for (int i = ~Array.BinarySearch(e.Tops, topNm); i < e.Tops.Length && e.Tops[i] - e.MaxSpan < topNm; i++)
        {
            foreach ((long bottom, PolygonSet shape) in e.Members[i])
            {
                if (bottom < topNm)
                {
                    sets.Add(shape);
                }
            }
        }

        return sets.Count == 0 ? PolygonSet.Empty : Make(sets, _multi.Contains(inst.ObjectIndex.Value));
    }

    /// <summary>
    /// 实例全部层的 lslices，层序升序（原版 <c>m_layers</c> 逐层的 <c>lslices</c>）：按区域合层的实例取细层；各项与 <see cref="At"/> 返回的是同一实例。没有该实例时为空。
    /// </summary>
    internal List<PolygonSet> AllLayers(ObjectRef inst)
    {
        (int, int) key = (inst.ObjectIndex.Value, inst.Instance.Value);
        var result = new List<PolygonSet>();
        if (_runs is not null && _runs.Instances.TryGetValue(key, out PlannedInstance? pi) && pi.FineSlices.Length == pi.Fine.Count)
        {
            result.AddRange(pi.FineSlices);
            return result;
        }

        if (_byInstance.TryGetValue(key, out (long[] Tops, List<(long Bottom, PolygonSet Shape)>[] Members, long MaxSpan) e))
        {
            foreach (long top in e.Tops)
            {
                if (At(inst, top) is { } ls)
                {
                    result.Add(ls);
                }
            }
        }

        return result;
    }

    /// <summary>原版 <c>get_first_layer_bellow_printz(z, EPSILON)</c> 的 lslices：同实例层顶 &lt; <paramref name="zNm"/> − 100 nm 的最高层（按区域合层的实例按细层）；没有时为 null。</summary>
    public PolygonSet? Below(ObjectRef inst, long zNm)
    {
        long limit = zNm - 100;
        (int, int) key = (inst.ObjectIndex.Value, inst.Instance.Value);
        if (_runs is not null && _runs.Instances.TryGetValue(key, out PlannedInstance? pi) && pi.FineSlices.Length == pi.Fine.Count)
        {
            int f = -1;
            for (int i = 0; i < pi.Fine.Count && pi.Fine.Top(i) < limit; i++)
            {
                f = i;
            }

            return f < 0 ? null : pi.FineSlices[f];
        }

        if (!_byInstance.TryGetValue(key, out (long[] Tops, List<(long Bottom, PolygonSet Shape)>[] Members, long MaxSpan) e))
        {
            return null;
        }

        int k = -1;
        for (int i = 0; i < e.Tops.Length && e.Tops[i] < limit; i++)
        {
            k = i;
        }

        return k < 0 ? null : At(inst, e.Tops[k]);
    }

    /// <summary>
    /// 自动抬升的悬垂区（原版 <c>detect_overhangs_for_lift</c>）〔照 Lix PrintObject.cpp、Print.cpp〕：实例层顶在 [<paramref name="fromNm"/>, <paramref
    /// name="toNm"/>] 内的各层，
    /// <c>offset2_ex(diff_ex(lslices, offset_ex(下层 lslices, 0.3·w)), −0.1·w, 0.1·w)</c>，w 为物体 <c>line_width</c>（第一列，按第一个喷嘴换算）；层号 ≤
    /// 筏层数的层没有悬垂区。按层记忆，只返回非空的。
    /// </summary>
    internal List<PolygonSet> LiftOverhangs(ObjectRef inst, long fromNm, long toNm, long lineWidthNm, int raftLayers)
    {
        var result = new List<PolygonSet>();
        (int, int) key = (inst.ObjectIndex.Value, inst.Instance.Value);
        long[] tops;
        Func<int, PolygonSet> sliceAt;
        if (_runs is not null && _runs.Instances.TryGetValue(key, out PlannedInstance? pi) && pi.FineSlices.Length == pi.Fine.Count)
        {
            tops = new long[pi.Fine.Count];
            for (int i = 0; i < tops.Length; i++)
            {
                tops[i] = pi.Fine.Top(i);
            }

            sliceAt = i => pi.FineSlices[i];
        }
        else if (_byInstance.TryGetValue(key, out (long[] Tops, List<(long Bottom, PolygonSet Shape)>[] Members, long MaxSpan) e))
        {
            tops = e.Tops;
            sliceAt = i => At(inst, e.Tops[i]) ?? PolygonSet.Empty;
        }
        else
        {
            return result;
        }

        // 照原版自物体层号 raft_layers() + 1 起：原版 m_layers 只含物体层（筏在支撑层里），detect_overhangs_for_lift 仍从 num_raft_layers + 1 起算，
        // 有筏时物体层 1..R 没有悬垂区〔照 Lix PrintObject.cpp、PrintObjectSlice.cpp〕。
        for (int i = Math.Max(raftLayers + 1, 0); i < tops.Length; i++)
        {
            if (tops[i] < fromNm)
            {
                continue;
            }

            if (tops[i] > toNm)
            {
                break;
            }

            int layer = i;
            PolygonSet o = _liftMemo.GetOrAdd((key.Item1, key.Item2, layer, lineWidthNm), _ => new Lazy<PolygonSet>(() =>
            {
                double w = lineWidthNm;
                PolygonSet overhangs = Support.ClassicGeo.DifferenceEx(sliceAt(layer), Support.ClassicGeo.OffsetEx(sliceAt(layer - 1), (float)(w * 0.3f)));
                return Support.ClassicGeo.Offset2Ex(overhangs, (float)(-0.1f * w), (float)(0.1f * w));
            })).Value;
            if (o.Count > 0)
            {
                result.Add(o);
            }
        }

        return result;
    }

    private PolygonSet Compute(int obj, int inst, long top, (long[] Tops, List<(long Bottom, PolygonSet Shape)>[] Members, long MaxSpan) e)
    {
        if (_runs is not null && _runs.Instances.TryGetValue((obj, inst), out PlannedInstance? pi) && pi.FineSlices.Length == pi.Fine.Count
            && Pipeline.Stages.FineShellIndex.FineIndex(pi.Fine, top) is int f and >= 0)
        {
            return pi.FineSlices[f];
        }

        if (_elephantFoot.TryGetValue((obj, inst, top), out PolygonSet? ef))
        {
            return ef; // 象脚层：原版 lslices 换成象脚之前的闭运算结果
        }

        var sets = new List<PolygonSet>();
        for (int i = Array.BinarySearch(e.Tops, top); i < e.Tops.Length && e.Tops[i] - e.MaxSpan < top; i++)
        {
            foreach ((long bottom, PolygonSet shape) in e.Members[i])
            {
                if (e.Tops[i] == top || bottom < top)
                {
                    sets.Add(shape);
                }
            }
        }

        return Make(sets, _multi.Contains(obj));
    }
}
