using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Config;
using SlicerNet.Core.Mixed;
using SlicerNet.Core.Mdl;
using SlicerNet.Core.Model;
using SlicerNet.Core.Slicing.Paint;

namespace SlicerNet.Core.Slicing;

/// <summary>
/// 混色涂色 Z 区间的层高改写〔照 Lix PrintObject.cpp <c>update_layer_height_profile</c> 及各静态函数〕：高度加权（<c>mixed_filament_gradient_mode</c> =
/// 1）按各虚拟涂色状态的 Z 区间以该行 h_a / h_b 节拍改写层高；
/// 抖动 Z 步长只限涂色区（<c>dithering_step_painted_zones_only</c> 为真、非高度加权、非 Local-Z）时，虚拟涂色状态 Z 区间之并内层高取步长。
/// 结果代替物体的高度范围（原版 <c>ranges_to_use</c>），一律由它重求层高曲线、存下的曲线不用（原版 <c>has_dithering_ranges</c>）。区间、高度在 mm（double，同原版 coordf_t）里求，原值交给 <see
/// cref="ObjectLayering.GenerateMm"/> 在 double 里求曲线与层。
/// 涂色面片按原版的 PrintObject 分组：同一物体中变换（去掉 XY 平移）不同的实例各自成组，各组用代表实例的面片。
/// </summary>
public sealed class MixedLayerHeights
{
    private const double Epsilon = 1e-4;
    private const double MinHeight = 0.01f;         // 原版 std::max<coordf_t>(0.01f, …)
    private const double ThinBand = 0.01f;

    private readonly Dictionary<(int Obj, int Inst), List<FacetZ>> _facets;
    private readonly Dictionary<(int Obj, int Inst), int> _groupOf;
    private readonly HashSet<int> _objects = [];
    private readonly MixedFilamentManager _manager;
    private readonly int _numPhysical;
    private readonly int _maxState;
    private readonly bool _heightWeighted;
    private readonly double _lower;
    private readonly double _upper;
    private readonly double _ditherStep;
    private readonly Dictionary<(int Obj, int Rep, long ZTop, long Layer, int Base), List<(double Lo, double Hi, double Height)>?> _cache = [];
    private readonly object _gate = new();

    private MixedLayerHeights(Dictionary<(int Obj, int Inst), List<FacetZ>> facets, Dictionary<(int Obj, int Inst), int> groupOf, MixedFilamentManager manager, int numPhysical, int maxState,
        bool heightWeighted, double lower, double upper, double ditherStep)
    {
        _facets = facets;
        _groupOf = groupOf;
        foreach (KeyValuePair<(int Obj, int Inst), List<FacetZ>> kv in facets)
        {
            _objects.Add(kv.Key.Obj);
        }
        _manager = manager;
        _numPhysical = numPhysical;
        _maxState = maxState;
        _heightWeighted = heightWeighted;
        _lower = lower;
        _upper = upper;
        _ditherStep = ditherStep;
    }

    /// <summary>一个虚拟涂色叶三角形的状态与 Z 范围（物体坐标，mm）。</summary>
    private readonly record struct FacetZ(int State, double ZMin, double ZMax);

    /// <summary>
    /// 建改写器；不改写（无混色、非高度加权且抖动步长不起作用、没有虚拟状态的涂色面片）时为 null。
    /// 上下界照原版按配置 double 原值读（守卫读入的 Local-Z 设置中的两值），夹到 [0.01f, …] 与 [下界, …]。
    /// </summary>
    internal static MixedLayerHeights? Create(PreparedScene scene, MixedSlicing? mixed, ConfigView view)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(view);
        if (mixed is null || scene.PaintSources is not { } sources)
        {
            return null;
        }

        MixedFilamentManager manager = mixed.Setup.Manager;
        bool heightWeighted = manager.GradientMode == 1;
        double ditherStep = heightWeighted ? 0 : DitherStep.PaintedZonesStepMm(view);
        if (!heightWeighted && ditherStep <= Epsilon)
        {
            return null;
        }

        double lower = mixed.LocalZ?.MixedLower ?? manager.HeightLowerBound;
        double upper = mixed.LocalZ?.MixedUpper ?? manager.HeightUpperBound;
        lower = Math.Max(MinHeight, lower);
        upper = Math.Max(lower, upper);

        // num_total ≤ num_physical 时没有虚拟状态；状态上限 min(总数, ExtruderMax)。
        int numPhysical = mixed.Physical;
        int maxState = Math.Min(mixed.Total, PaintTree.MaxState);
        if (maxState <= numPhysical)
        {
            return null;
        }

        // 原版按去掉 XY 平移的实例变换把物体拆成 PrintObject（print_objects_from_model_object），各自收集涂色面片、求层表；
        // 这里同一判据（<see cref="ExcludeLabels.TrafoKey"/>）给每个可打印实例找组代表（组内实例序最小者），面片取代表实例的；物体坐标：内部 Z − 代表实例底 z_b（P3 规划同一取法）。
        var keys = new Dictionary<(int Obj, int Inst), double[]>();
        var bottoms = new Dictionary<(int Obj, int Inst), long>();
        foreach (PreparedPart p in scene.Parts)
        {
            if (p.Kind != ScenePartKind.Printable || !p.InstancePrintable || p.Mesh.TriangleCount == 0)
            {
                continue;
            }

            var id = (p.ObjectIndex.Value, p.InstanceIndex.Value);
            long z = Math.Max(p.Mesh.Bounds().Min.Z, scene.TaskOffset.Z); // 沉入的 3MF 实例从床面起
            if (!bottoms.TryGetValue(id, out long zb) || z < zb)
            {
                bottoms[id] = z;
            }

            if (!keys.ContainsKey(id) && sources.TryGetValue((p.ObjectIndex.Value, p.InstanceIndex.Value, p.PartIndex.Value), out (Part Part, Instance Instance) s))
            {
                keys[id] = ExcludeLabels.TrafoKey(s.Instance.Transform);
            }
        }

        var groupOf = new Dictionary<(int Obj, int Inst), int>();
        foreach (KeyValuePair<(int Obj, int Inst), double[]> a in keys)
        {
            int rep = a.Key.Inst;
            foreach (KeyValuePair<(int Obj, int Inst), double[]> b in keys)
            {
                if (b.Key.Obj == a.Key.Obj && b.Key.Inst < rep && ExcludeLabels.Compare(a.Value, b.Value) == 0)
                {
                    rep = b.Key.Inst;
                }
            }

            groupOf[a.Key] = rep;
        }

        // 各模型零件（is_model_part）的虚拟状态叶三角形，三顶点 Z 的最小 / 最大值；只收组代表实例的。
        var facets = new Dictionary<(int Obj, int Inst), List<FacetZ>>();
        foreach (PreparedPart p in scene.Parts)
        {
            var id = (p.ObjectIndex.Value, p.InstanceIndex.Value);
            if (p.Kind != ScenePartKind.Printable || !groupOf.TryGetValue(id, out int rep) || rep != id.Item2 || !bottoms.TryGetValue(id, out long zb)
                || !sources.TryGetValue((p.ObjectIndex.Value, p.InstanceIndex.Value, p.PartIndex.Value), out (Part Part, Instance Instance) src) || src.Part.Mesh.PaintColor is null)
            {
                continue;
            }

            // 逐叶取，不建整个零件的叶三角形表；叶与次序同 PaintFrame.Triangles
            PaintFrame.VisitTriangles(src.Part, src.Instance, scene.TaskOffset, t =>
            {
                if (t.State <= numPhysical || t.State > maxState)
                {
                    return;
                }

                double zMin = Math.Min(t.A.Z, Math.Min(t.B.Z, t.C.Z));
                double zMax = Math.Max(t.A.Z, Math.Max(t.B.Z, t.C.Z));
                if (!facets.TryGetValue(id, out List<FacetZ>? list))
                {
                    list = [];
                    facets[id] = list;
                }

                list.Add(new FacetZ(t.State, (zMin - zb) / 1e6, (zMax - zb) / 1e6));
            });
        }

        return facets.Count == 0 ? null : new MixedLayerHeights(facets, groupOf, manager, numPhysical, maxState, heightWeighted, lower, upper, ditherStep);
    }

    /// <summary>物体有虚拟状态的涂色面片（任一 PrintObject 组；改写可能起作用）。</summary>
    public bool Applies(int objectIndex) => _objects.Contains(objectIndex);

    /// <summary>
    /// 实例所在 PrintObject 组的代表实例序号（原版拆 PrintObject 的判据，见 <see cref="Create"/>）；<paramref name="instanceIndex"/> 为负时取物体实例序最小的
    /// 可打印实例所在的组。物体没有可打印实例时为 −1。
    /// </summary>
    public int GroupOf(int objectIndex, int instanceIndex)
    {
        if (instanceIndex >= 0)
        {
            return _groupOf.TryGetValue((objectIndex, instanceIndex), out int rep) ? rep : -1;
        }

        int first = -1;
        foreach (KeyValuePair<(int Obj, int Inst), int> kv in _groupOf)
        {
            if (kv.Key.Obj == objectIndex && (first < 0 || kv.Key.Inst < first))
            {
                first = kv.Key.Inst;
            }
        }

        return first < 0 ? -1 : _groupOf[(objectIndex, first)];
    }

    /// <summary>
    /// 实例所在 PrintObject 组改写后的高度范围（mm，double 原值，升序、不重叠）；不改写时为 null。空表表示改写后没有与物体层高不同的段。
    /// 不四舍五入到 nm：曲线与层由 <see cref="ObjectLayering.GenerateMm"/> 照原版在 double 里求。<paramref name="instanceIndex"/> 为负时见 <see cref="GroupOf"/>。
    /// </summary>
    public IReadOnlyList<(double Lo, double Hi, double Height)>? Ranges(int objectIndex, int instanceIndex, long zTopNm, IReadOnlyList<RangeLayerHeight> baseRanges, long layerNm)
    {
        ArgumentNullException.ThrowIfNull(baseRanges);
        int rep = GroupOf(objectIndex, instanceIndex);
        if (!_facets.TryGetValue((objectIndex, rep), out List<FacetZ>? facets))
        {
            return null;
        }

        var key = (objectIndex, rep, zTopNm, layerNm, baseRanges.Count);
        lock (_gate)
        {
            if (_cache.TryGetValue(key, out List<(double Lo, double Hi, double Height)>? cached))
            {
                return cached;
            }
        }

        double objectHeight = zTopNm / 1e6;
        double defaultLayer = layerNm / 1e6;
        var baseMm = new List<(double Lo, double Hi, double Height)>(baseRanges.Count);
        foreach (RangeLayerHeight r in baseRanges)
        {
            baseMm.Add((r.LoNm / 1e6, r.HiNm / 1e6, r.HeightNm / 1e6));
        }

        List<(double Lo, double Hi, double Height)>? output = null;
        if (_heightWeighted)
        {
            // 有虚拟状态区间时改写；改写器内高度求不出（行号越界）时原样返回物体范围，但仍按改写重求曲线。
            List<(int State, List<(double Lo, double Hi)> Ranges)> states = CollectByState(facets, objectHeight);
            if (states.Count > 0)
            {
                output = HeightWeighted(baseMm, objectHeight, defaultLayer, states) ?? baseMm;
            }
        }
        else if (_ditherStep > Epsilon)
        {
            // 只限涂色区：各状态区间之并。
            List<(double Lo, double Hi)> mixedRanges = CollectUnion(facets, objectHeight);
            if (mixedRanges.Count > 0)
            {
                output = Dithering(baseMm, objectHeight, defaultLayer, mixedRanges, _ditherStep);
            }
        }

        lock (_gate)
        {
            _cache[key] = output;
        }

        return output;
    }

    private static void SortAndMerge(List<(double Lo, double Hi)> ranges)
    {
        if (ranges.Count == 0)
        {
            return;
        }

        StableSort.Sort(ranges, Comparer<(double Lo, double Hi)>.Create(static (a, b) => a.Lo != b.Lo ? a.Lo.CompareTo(b.Lo) : a.Hi.CompareTo(b.Hi)));
        var merged = new List<(double Lo, double Hi)>(ranges.Count);
        foreach ((double lo, double hi) in ranges)
        {
            if (hi <= lo + Epsilon)
            {
                continue;
            }

            if (merged.Count == 0 || lo > merged[^1].Hi + Epsilon)
            {
                merged.Add((lo, hi));
            }
            else
            {
                merged[^1] = (merged[^1].Lo, Math.Max(merged[^1].Hi, hi));
            }
        }

        ranges.Clear();
        ranges.AddRange(merged);
    }

    // 一个叶三角形的 Z 区间：夹到 [0, 物体高度]；过薄（水平面）时以 lo 为中心取 thin_band 宽。
    private static bool FacetRange(FacetZ f, double objectHeight, out double lo, out double hi)
    {
        lo = Math.Max(0.0, f.ZMin);
        hi = Math.Min(objectHeight, f.ZMax);
        if (hi <= lo + Epsilon)
        {
            double center = Math.Max(0.0, Math.Min(objectHeight, lo));
            lo = Math.Max(0.0, center - (ThinBand * 0.5f));
            hi = Math.Min(objectHeight, center + (ThinBand * 0.5f));
        }

        return lo + Epsilon < hi;
    }

    // 状态升序，各状态的区间排序合并。
    private List<(int State, List<(double Lo, double Hi)> Ranges)> CollectByState(List<FacetZ> facets, double objectHeight)
    {
        var perState = new List<(double Lo, double Hi)>?[_maxState + 1];
        if (objectHeight <= Epsilon)
        {
            return [];
        }

        foreach (FacetZ f in facets)
        {
            if (FacetRange(f, objectHeight, out double lo, out double hi))
            {
                (perState[f.State] ??= []).Add((lo, hi));
            }
        }

        var output = new List<(int State, List<(double Lo, double Hi)> Ranges)>();
        for (int s = _numPhysical + 1; s <= _maxState; s++)
        {
            if (perState[s] is not { Count: > 0 } ranges)
            {
                continue;
            }

            SortAndMerge(ranges);
            if (ranges.Count > 0)
            {
                output.Add((s, ranges));
            }
        }

        return output;
    }

    // 各状态排序合并后再整体排序合并。
    private List<(double Lo, double Hi)> CollectUnion(List<FacetZ> facets, double objectHeight)
    {
        var all = new List<(double Lo, double Hi)>();
        foreach ((int _, List<(double Lo, double Hi)> ranges) in CollectByState(facets, objectHeight))
        {
            all.AddRange(ranges);
        }

        SortAndMerge(all);
        return all;
    }

    private static List<(double Lo, double Hi, double Height)> BaseOverrides(List<(double Lo, double Hi, double Height)> ranges, double objectHeight)
    {
        var output = new List<(double Lo, double Hi, double Height)>(ranges.Count);
        double lastHi = 0.0;
        foreach ((double rLo, double rHi, double h) in ranges)
        {
            double lo = Math.Max(rLo, lastHi);
            double hi = Math.Min(rHi, objectHeight);
            if (lo + Epsilon >= hi)
            {
                continue;
            }

            output.Add((lo, hi, h));
            lastHi = hi;
        }

        return output;
    }

    private static bool ContainsZ(List<(double Lo, double Hi)> ranges, double z)
    {
        foreach ((double lo, double hi) in ranges)
        {
            if (z + Epsilon < lo)
            {
                break;
            }

            if (z + Epsilon >= lo && z < hi - Epsilon)
            {
                return true;
            }
        }

        return false;
    }

    private static bool OverrideHeight(List<(double Lo, double Hi, double Height)> ranges, double z, out double height)
    {
        foreach ((double lo, double hi, double h) in ranges)
        {
            if (z + Epsilon < lo)
            {
                break;
            }

            if (z + Epsilon >= lo && z < hi - Epsilon)
            {
                height = h;
                return true;
            }
        }

        height = 0.0;
        return false;
    }

    // 分界排序并按 ε 去重（std::sort + std::unique，相邻差 ≤ ε 视为同一个，留前者）。
    private static List<double> SortUnique(List<double> boundaries)
    {
        StableSort.Sort(boundaries);
        var output = new List<double>(boundaries.Count);
        foreach (double b in boundaries)
        {
            if (output.Count == 0 || Math.Abs(output[^1] - b) > Epsilon)
            {
                output.Add(b);
            }
        }

        return output;
    }

    // 相邻同高、首尾相接（差 ≤ ε）的段并成一段。
    private static void AppendMerged(List<(double Lo, double Hi, double Height)> merged, double lo, double hi, double height)
    {
        if (merged.Count > 0 && Math.Abs(merged[^1].Height - height) <= Epsilon && Math.Abs(merged[^1].Hi - lo) <= Epsilon)
        {
            merged[^1] = (merged[^1].Lo, hi, merged[^1].Height);
        }
        else
        {
            merged.Add((lo, hi, height));
        }
    }

    // 输出前去掉过窄的段（hi ≤ lo + ε 不写）。
    private static List<(double Lo, double Hi, double Height)> Finish(List<(double Lo, double Hi, double Height)> merged)
    {
        var output = new List<(double Lo, double Hi, double Height)>(merged.Count);
        foreach ((double lo, double hi, double h) in merged)
        {
            if (hi > lo + Epsilon)
            {
                output.Add((lo, hi, h));
            }
        }

        return output;
    }

    private static List<(double Lo, double Hi, double Height)> Dithering(List<(double Lo, double Hi, double Height)> baseMap, double objectHeight, double defaultLayer,
        List<(double Lo, double Hi)> mixedRanges, double step)
    {
        if (objectHeight <= Epsilon || mixedRanges.Count == 0 || step <= Epsilon)
        {
            return baseMap;
        }

        List<(double Lo, double Hi, double Height)> baseRanges = BaseOverrides(baseMap, objectHeight);
        var boundaries = new List<double>(2 + (baseRanges.Count * 2) + (mixedRanges.Count * 2)) { 0.0, objectHeight };
        foreach ((double lo, double hi, double _) in baseRanges)
        {
            boundaries.Add(lo);
            boundaries.Add(hi);
        }

        foreach ((double lo, double hi) in mixedRanges)
        {
            boundaries.Add(lo);
            boundaries.Add(hi);
        }

        List<double> unique = SortUnique(boundaries);
        var merged = new List<(double Lo, double Hi, double Height)>(unique.Count);
        for (int i = 1; i < unique.Count; i++)
        {
            double lo = unique[i - 1];
            double hi = unique[i];
            if (hi <= lo + Epsilon)
            {
                continue;
            }

            double zMid = 0.5 * (lo + hi);
            double target = defaultLayer;
            if (ContainsZ(mixedRanges, zMid))
            {
                target = step;
            }
            else if (OverrideHeight(baseRanges, zMid, out double baseHeight))
            {
                target = baseHeight;
            }

            if (Math.Abs(target - defaultLayer) <= Epsilon)
            {
                continue;
            }

            AppendMerged(merged, lo, hi, target);
        }

        return Finish(merged);
    }

    // 原版按 mixed_filaments() 的下标 state − N − 1 取行（不跳过停用 / 删除的行，照搬）。
    private bool StateHeights(int stateId, out double heightA, out double heightB)
    {
        heightA = 0.0;
        heightB = 0.0;
        if (stateId <= _numPhysical)
        {
            return false;
        }

        int idx = stateId - _numPhysical - 1;
        if (idx >= _manager.MixedFilaments.Count)
        {
            return false;
        }

        int mixB = Math.Clamp(_manager.MixedFilaments[idx].MixBPercent, 0, 100);
        double pctB = mixB / (double)100.0f;
        double pctA = 1.0 - pctB;
        double lo = Math.Max(MinHeight, _lower);
        double hi = Math.Max(lo, _upper);
        heightA = Math.Max(MinHeight, lo + (pctA * (hi - lo)));
        heightB = Math.Max(MinHeight, lo + (pctB * (hi - lo)));
        return true;
    }

    private static double StateHeightAtZ(double heightA, double heightB, double z)
    {
        double cycle = Math.Max(MinHeight, heightA + heightB);
        double phase = Math.Max(0.0, z) % cycle;
        if (phase < 0.0)
        {
            phase += cycle;
        }

        return phase < heightA ? heightA : heightB;
    }

    private static void AppendCadenceBoundaries(List<double> boundaries, double rangeLo, double rangeHi, double heightA, double heightB)
    {
        double cycle = heightA + heightB;
        if (cycle <= Epsilon || rangeHi <= rangeLo + Epsilon)
        {
            return;
        }

        int kStart = (int)Math.Floor(rangeLo / cycle) - 1;
        double boundary = kStart * cycle;
        int guard = 0;
        while (boundary <= rangeHi + cycle + Epsilon && guard++ < 200000)
        {
            if (boundary > rangeLo + Epsilon && boundary < rangeHi - Epsilon)
            {
                boundaries.Add(boundary);
            }

            double split = boundary + heightA;
            if (split > rangeLo + Epsilon && split < rangeHi - Epsilon)
            {
                boundaries.Add(split);
            }

            boundary += cycle;
        }
    }

    // 各行求不出高度时为 null（原版原样返回物体范围）。
    private List<(double Lo, double Hi, double Height)>? HeightWeighted(List<(double Lo, double Hi, double Height)> baseMap, double objectHeight, double defaultLayer,
        List<(int State, List<(double Lo, double Hi)> Ranges)> stateRanges)
    {
        if (objectHeight <= Epsilon || stateRanges.Count == 0)
        {
            return null;
        }

        List<(double Lo, double Hi, double Height)> baseRanges = BaseOverrides(baseMap, objectHeight);
        var states = new List<(double HeightA, double HeightB, List<(double Lo, double Hi)> Ranges)>(stateRanges.Count);
        foreach ((int state, List<(double Lo, double Hi)> ranges) in stateRanges)
        {
            if (StateHeights(state, out double heightA, out double heightB))
            {
                states.Add((heightA, heightB, ranges));
            }
        }

        if (states.Count == 0)
        {
            return null;
        }

        var boundaries = new List<double>(2 + (baseRanges.Count * 2) + (states.Count * 64)) { 0.0, objectHeight };
        foreach ((double lo, double hi, double _) in baseRanges)
        {
            boundaries.Add(lo);
            boundaries.Add(hi);
        }

        foreach ((double heightA, double heightB, List<(double Lo, double Hi)> ranges) in states)
        {
            foreach ((double lo, double hi) in ranges)
            {
                boundaries.Add(lo);
                boundaries.Add(hi);
                AppendCadenceBoundaries(boundaries, lo, hi, heightA, heightB);
            }
        }

        List<double> unique = SortUnique(boundaries);
        var merged = new List<(double Lo, double Hi, double Height)>(unique.Count);
        for (int i = 1; i < unique.Count; i++)
        {
            double lo = unique[i - 1];
            double hi = unique[i];
            if (hi <= lo + Epsilon)
            {
                continue;
            }

            double zMid = 0.5 * (lo + hi);
            double target = defaultLayer;
            if (OverrideHeight(baseRanges, zMid, out double baseHeight))
            {
                target = baseHeight;
            }

            bool hasMixed = false;
            double mixedHeight = target;
            foreach ((double heightA, double heightB, List<(double Lo, double Hi)> ranges) in states)
            {
                if (!ContainsZ(ranges, zMid))
                {
                    continue;
                }

                double stateHeight = StateHeightAtZ(heightA, heightB, zMid);
                mixedHeight = hasMixed ? Math.Min(mixedHeight, stateHeight) : stateHeight;
                hasMixed = true;
            }

            if (hasMixed)
            {
                target = mixedHeight;
            }

            if (Math.Abs(target - defaultLayer) <= Epsilon)
            {
                continue;
            }

            AppendMerged(merged, lo, hi, target);
        }

        return Finish(merged);
    }
}
