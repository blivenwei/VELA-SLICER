using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Region.Clipper;
using C1 = SlicerNet.Core.Geo.Region.Clipper.Clipper1;

namespace SlicerNet.Core.Infill;

/// <summary>
/// 按序号的并行循环：每个工作线程一个几何对象（借用区域管线的线程级缓存工作区，不影响结果）。
/// 异常先按序号记下，循环结束后重抛序号最小的一项，与串行循环遇到的第一个异常相同。<paramref name="parallel"/> 为空或项数 &lt; 2 时串行、用调用方的几何对象。
/// </summary>
internal static class OrderedParallel
{
    public static void For(int count, InfillGeometry geo, ParallelOptions? parallel, Action<int, InfillGeometry> body)
    {
        if (parallel is null || count < 2)
        {
            for (int i = 0; i < count; i++)
            {
                body(i, geo);
            }

            return;
        }

        var errors = new ExceptionDispatchInfo?[count];
        System.Threading.CancellationToken ct = geo.Cancellation;

        // 调度本身不挂取消令牌：取消在每项开头检查并按序号记下，与其他异常一起按序号重抛，避免低序号异常被调度层的取消异常盖住。
        var options = new ParallelOptions { MaxDegreeOfParallelism = parallel.MaxDegreeOfParallelism, TaskScheduler = parallel.TaskScheduler };
        Parallel.For(0, count, options, () => new InfillGeometry(null, ct), (i, _, g) =>
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                body(i, g);
            }
            catch (Exception e)
            {
                errors[i] = ExceptionDispatchInfo.Capture(e);
            }

            return g;
        }, static _ => { });
        foreach (ExceptionDispatchInfo? e in errors)
        {
            e?.Throw();
        }
    }
}

/// <summary>内部桥判定所用的一个区域：区域填充面与写回前的各角色面（均已 ∩ 填充面），以及线距与线径。</summary>
internal sealed class BridgeRegion
{
    /// <summary>P6 槽位。</summary>
    public required int Slot { get; init; }

    /// <summary>单元内区域序号。</summary>
    public required int Region { get; init; }

    /// <summary>墙组成员序号（原版的一个打印区域；-1 = 不分成员的整个区域）。同一区域的各成员共用一份写回。</summary>
    public int Part { get; init; } = -1;

    public required PolygonSet Fill { get; init; }

    public required PolygonSet Top { get; init; }

    /// <summary>底面与外部桥接面。</summary>
    public required PolygonSet Bottom { get; init; }

    public required PolygonSet Solid { get; init; }

    public required PolygonSet Sparse { get; init; }

    /// <summary>内部实心线距 s = r(w − γh)（原版 flow(frSolidInfill).scaled_spacing()）。</summary>
    public required long SolidSpacingNm { get; init; }

    /// <summary>内部实心线宽（原版 flow(frSolidInfill).scaled_width()）：内部额外桥接层的过滤距离。</summary>
    public long SolidWidthNm { get; init; }

    /// <summary>本区域所属物体的 <c>dont_filter_internal_bridges</c>（物体类键，同物体各区域同值）。</summary>
    public InternalBridgeFilter Filter { get; init; }

    /// <summary>物体原点 P_I：候选面为空时其包围盒照原版取 (0, 0)–(0, 0)，影响分簇（外扩 7 mm 的盒）与候选排序〔照 Lix PrintObject.cpp〕。</summary>
    public Point2 ObjectOrigin { get; init; }

    /// <summary>本区域开了内部额外桥接层（<c>enable_extra_bridge_layer</c> = internal_bridge_only / apply_to_all）。</summary>
    public bool ExtraLayer { get; init; }

    /// <summary>厚桥线径 d_b（原版 bridging_flow(frSolidInfill, true)：宽 = 高 = d_b）。</summary>
    public required long ThickWidthNm { get; init; }

    /// <summary><c>internal_bridge_angle</c>（度）。</summary>
    public required double AngleDeg { get; init; }

    /// <summary><c>relative_bridge_angle</c>。</summary>
    public required bool Relative { get; init; }

    /// <summary>按模型对齐的实例旋转（度，double atan2；<c>align_infill_direction_to_model</c> 为假时 0）：绝对 <c>internal_bridge_angle</c> 加它〔照
    /// OrcaSlicer PrintObject.cpp〕。</summary>
    public double AlignDeg { get; init; }

    /// <summary>写回前的稀疏出线（原版 generate_sparse_infill_polylines_for_anchoring），按需求一次。</summary>
    public required Func<List<Point2[]>> SparseLines { get; init; }

    /// <summary>本区域所在层的底面 z（nm）：候选原面在此 z 三角化后插入自适应立方八叉树。</summary>
    public long BottomNm { get; init; }

    /// <summary>本区域稀疏图案为闪电（<c>sparse_infill_pattern</c> = lightning）：桥两端加宽的门槛看下层是否有这样的区域。</summary>
    public bool Lightning { get; init; }
}

/// <summary>一个实例在一层上的全部区域（全部组）与层顶。</summary>
internal sealed class BridgeLayer
{
    public required long TopNm { get; init; }

    /// <summary>正下方的细层被多头合层整层跳过：原版该细层上各区域已清空，下层没有填充面，本层不出内部桥候选〔照 Lix PrintObjectSlice.cpp、PrintObject.cpp〕。</summary>
    public bool BelowCombinedAway { get; init; }

    public required List<BridgeRegion> Regions { get; init; }
}

/// <summary>一个区域的写回：从稀疏与内部实心扣除 <see cref="Cut"/>；<see cref="Ensuring"/> 从稀疏移入内部实心；本区域的内部桥面与方向。</summary>
internal sealed record BridgeWriteback(PolygonSet Cut, PolygonSet Ensuring, IReadOnlyList<ExternalBridge.Surface> Bridges)
{
    /// <summary>本区域候选跨入相邻区域填充面的部分，由本区域打印。</summary>
    public IReadOnlyList<ForeignBridge> Foreign { get; init; } = [];
}

/// <summary>
/// 内部桥判定〔照 Lix PrintObject.cpp bridge_over_infill〕：一个实例按层序的跨层一遍。
/// 候选（内部实心中下层不支撑的部分）→ 分簇 → 逐层求深度区、票选方向、沿桥线锚固重建 → 写回（扣除、下一层补实心带）。
/// 结果只取决于输入（层序、区域序、候选排序确定）。
/// </summary>
internal static class InternalBridgePass
{
    private const long Eps = 100;

    /// <summary>厚桥线距 = d_b + 0.05 mm（BRIDGE_EXTRA_SPACING）。</summary>
    private const long BridgeExtraNm = 50_000;

    private const double TargetHeightFactor = 0.9;

    /// <summary>闪电区桥的边界线只留桥区外扩这么远以内的部分（原版 scale_(10)）。</summary>
    private const long LightningBoundaryNm = 10_000_000;

    private sealed record Candidate(BridgeRegion Region, PolygonSet Polys, double AngleRad);

    /// <param name="parallel">非空时各层（候选、锚线、包围盒、写回）与各簇并行，簇内仍按层序；结果与串行相同（各步只依赖输入，几何对象只承载工作区）。</param>
    /// <param name="onCandidates">
    /// 候选收集完成后、出锚线前调用一次（没有候选时也调用），参数为全部候选的原内部实心面与其层底 z（按层序、区域序、面序），
    /// 自适应立方八叉树在此时建。原版候选面在锚固多边形为空时也记入，此处同样。
    /// </param>
    /// <param name="onLightning">
    /// 候选收集完成后、<paramref name="onCandidates"/> 之前调用一次，参数为各层（层序）的候选：区域与其值得出桥的面（原版 new_polys）。闪电树在此时建。
    /// </param>
    public static Dictionary<(int Slot, int Region), BridgeWriteback> Run(
        IReadOnlyList<BridgeLayer> layers, InfillGeometry geo, ParallelOptions? parallel = null, Action<IReadOnlyList<(PolygonSet Surface, long BottomNm)>>? onCandidates = null,
        Action<IReadOnlyList<(BridgeRegion Region, PolygonSet Polys)>?[]>? onLightning = null)
    {
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(geo);
        var cands = new List<Candidate>[layers.Count];
        var origins = new List<(PolygonSet, long)>[layers.Count];
        OrderedParallel.For(layers.Count - 1, geo, parallel, (i, g) =>
        {
            g.Cancellation.ThrowIfCancellationRequested();
            origins[i + 1] = [];
            cands[i + 1] = Candidates(g, layers[i], layers[i + 1], origins[i + 1]); // 正下方细层被合层跳过时下层视为没有填充面（Candidates 内处理）
        });

        if (onLightning is not null)
        {
            var byLayerCands = new IReadOnlyList<(BridgeRegion, PolygonSet)>?[layers.Count];
            for (int k = 1; k < layers.Count; k++)
            {
                byLayerCands[k] = cands[k].FindAll(static c => c.Polys.Count > 0).ConvertAll(static c => (c.Region, c.Polys)); // 空候选在原版闪电一段不起作用
            }

            onLightning(byLayerCands);
        }

        if (onCandidates is not null)
        {
            var all = new List<(PolygonSet, long)>();
            for (int k = 1; k < layers.Count; k++)
            {
                all.AddRange(origins[k]);
            }

            onCandidates(all);
        }

        var byLayer = new SortedDictionary<int, List<Candidate>>();
        for (int k = 1; k < layers.Count; k++)
        {
            if (cands[k].Count > 0)
            {
                byLayer[k] = cands[k];
            }
        }

        var result = new Dictionary<(int, int), BridgeWriteback>();
        if (byLayer.Count == 0)
        {
            return result;
        }

        int[] keys = [.. byLayer.Keys];

        // 锚线（下一层写回前的稀疏出线）。
        var lineSets = new List<Point2[]>[keys.Length];
        OrderedParallel.For(keys.Length, geo, parallel, (i, _) =>
        {
            var all = new List<Point2[]>();
            foreach (BridgeRegion r in layers[keys[i] - 1].Regions)
            {
                all.AddRange(r.SparseLines());
            }

            lineSets[i] = all;
        });

        var lines = new Dictionary<int, List<Point2[]>>();
        for (int i = 0; i < keys.Length; i++)
        {
            lines[keys[i] - 1] = lineSets[i];
        }

        // 分簇（原版：Z 相近且候选包围盒外扩 7 mm 相交的相邻候选层同簇，簇内顺序处理）。
        var coveredSets = new PolygonSet[keys.Length];
        OrderedParallel.For(keys.Length, geo, parallel, (i, g) =>
        {
            var boxes = new List<PolygonSet>();
            foreach (Candidate c in byLayer[keys[i]])
            {
                boxes.Add(Box(g, CandidateBounds(c), 7_000_000));
            }

            coveredSets[i] = g.Union(boxes);
        });

        var covered = new Dictionary<int, PolygonSet>();
        for (int i = 0; i < keys.Length; i++)
        {
            covered[keys[i]] = coveredSets[i];
        }

        var clusters = new List<List<int>>();
        foreach (int k in keys)
        {
            long db = layers[k].Regions[0].ThickWidthNm;
            if (clusters.Count == 0
                || layers[clusters[^1][^1]].TopNm < layers[k].TopNm - (db * TargetHeightFactor) - Eps
                || geo.Inter(covered[clusters[^1][^1]], covered[k]).Count == 0)
            {
                clusters.Add([k]);
            }
            else
            {
                clusters[^1].Add(k);
            }
        }

        // 簇之间互不读取（ProcessLayer 只读同簇前序层），各簇独立处理。
        var clusterDone = new Dictionary<int, List<Candidate>>[clusters.Count];
        OrderedParallel.For(clusters.Count, geo, parallel, (ci, g) =>
        {
            List<int> cluster = clusters[ci];
            var mineDone = new Dictionary<int, List<Candidate>>();
            for (int job = 0; job < cluster.Count; job++)
            {
                int k = cluster[job];
                mineDone[k] = ProcessLayer(g, layers, k, Sorted(byLayer[k]), lines[k - 1], cluster, job, mineDone);
            }

            clusterDone[ci] = mineDone;
        });

        var done = new Dictionary<int, List<Candidate>>();
        foreach (Dictionary<int, List<Candidate>> d in clusterDone)
        {
            foreach (KeyValuePair<int, List<Candidate>> kv in d)
            {
                done[kv.Key] = kv.Value;
            }
        }

        // 写回：逐层独立，按层序、区域序汇总（与串行写入次序相同）。
        var perLayer = new List<KeyValuePair<(int, int), BridgeWriteback>>?[layers.Count];
        OrderedParallel.For(layers.Count, geo, parallel, (k, g) => perLayer[k] = Writeback(g, layers, k, done));
        foreach (List<KeyValuePair<(int, int), BridgeWriteback>>? list in perLayer)
        {
            if (list is null)
            {
                continue;
            }

            foreach (KeyValuePair<(int, int), BridgeWriteback> kv in list)
            {
                result[kv.Key] = kv.Value;
            }
        }

        // 内部额外桥接层：只读上面的写回结果求各层第二层，再统一写入（不逐层传递，同原版两遍）。
        var second = new List<KeyValuePair<(int, int), BridgeWriteback>>?[layers.Count];
        OrderedParallel.For(layers.Count - 1, geo, parallel, (k, g) => second[k + 1] = SecondLayer(g, layers, k, result));
        foreach (List<KeyValuePair<(int, int), BridgeWriteback>>? list in second)
        {
            if (list is null)
            {
                continue;
            }

            foreach (KeyValuePair<(int, int), BridgeWriteback> kv in list)
            {
                result[kv.Key] = kv.Value;
            }
        }

        return result;
    }

    /// <summary>
    /// 第 k + 1 层的第二层内部桥〔照 Lix PrintObject.cpp〕：第 k 层内部桥面开运算（D = 第 k 层第一个区域的内部实心线宽），桥向取最后一块 + 90°；
    /// 第 k + 1 层开了额外层的区域，写回后的内部实心与稀疏逐块：与桥并重叠的出第二层桥，余下保留原角色，其余细条丢弃。没有改动时返回 null。
    /// </summary>
    private static List<KeyValuePair<(int, int), BridgeWriteback>>? SecondLayer(InfillGeometry geo, IReadOnlyList<BridgeLayer> layers, int k, Dictionary<(int, int), BridgeWriteback> result)
    {
        BridgeLayer lower = layers[k];
        BridgeLayer upper = layers[k + 1];
        if (lower.Regions.Count == 0 || !upper.Regions.Exists(r => r.ExtraLayer))
        {
            return null;
        }

        var polys = new List<PolygonSet>();
        double angle = 0;
        var seen = new HashSet<(int, int)>();
        foreach (BridgeRegion r in lower.Regions)
        {
            if (seen.Add((r.Slot, r.Region)) && result.TryGetValue((r.Slot, r.Region), out BridgeWriteback? wb))
            {
                foreach (ExternalBridge.Surface b in wb.Bridges)
                {
                    polys.Add(b.Area);
                    angle = b.AngleDeg;
                }
            }
        }

        if (polys.Count == 0)
        {
            return null;
        }

        long d = lower.Regions[0].SolidWidthNm;
        PolygonSet bridges = geo.Union(polys);
        bridges = geo.OffsetMiter(geo.OffsetMiter(bridges, -d), d);
        if (bridges.Count == 0)
        {
            return null;
        }

        var list = new List<KeyValuePair<(int, int), BridgeWriteback>>();
        foreach (BridgeRegion r in upper.Regions)
        {
            if (!r.ExtraLayer)
            {
                continue;
            }

            result.TryGetValue((r.Slot, r.Region), out BridgeWriteback? wb);
            PolygonSet cut = wb?.Cut ?? PolygonSet.Empty;
            PolygonSet ensuring = wb?.Ensuring ?? PolygonSet.Empty;

            // 写回后的内部实心与稀疏（与 InfillUnit.ApplyWriteback 同一口径）。墙组成员只取补带落在本成员面内的部分（补带按区域合并过）。
            PolygonSet own = r.Part < 0 || ensuring.Count == 0 ? ensuring : geo.Inter(ensuring, r.Fill);
            PolygonSet solid = geo.OffsetMiter(geo.Diff(geo.Union([r.Solid, own]), cut), 10);
            PolygonSet sparse = geo.Diff(geo.Diff(r.Sparse, cut), ensuring);
            var cuts = new List<PolygonSet>();
            var added = new List<ExternalBridge.Surface>();
            foreach (PolygonSet role in (PolygonSet[])[solid, sparse])
            {
                for (int i = 0; i < role.Count; i++)
                {
                    PolygonSet block = PolygonSet.Create([role[i]]);
                    PolygonSet overlap = geo.Inter(block, bridges);
                    overlap = overlap.Count == 0 ? overlap : geo.OffsetMiter(geo.OffsetMiter(overlap, -d), d);
                    if (overlap.Count == 0)
                    {
                        continue;
                    }

                    PolygonSet leftover = geo.Diff(block, bridges);
                    leftover = leftover.Count == 0 ? leftover : geo.OffsetMiter(geo.OffsetMiter(leftover, -d), d);
                    cuts.Add(geo.Diff(block, leftover));
                    added.Add(new ExternalBridge.Surface(overlap, angle + 90));
                }
            }

            if (added.Count == 0)
            {
                continue;
            }

            var all = new List<ExternalBridge.Surface>(wb?.Bridges ?? []);
            all.AddRange(added);
            cuts.Add(cut);
            list.Add(new((r.Slot, r.Region), new BridgeWriteback(geo.Union(cuts), ensuring, all) { Foreign = wb?.Foreign ?? [] }));
        }

        if (list.Count == 0)
        {
            return null;
        }

        // 同一区域的多个成员：各自的第二层桥接续在区域原有内部桥之后（原有部分只保留一份）。
        var byKey = new Dictionary<(int, int), List<int>>();
        for (int i = 0; i < list.Count; i++)
        {
            if (!byKey.TryGetValue(list[i].Key, out List<int>? ix))
            {
                byKey.Add(list[i].Key, ix = []);
            }

            ix.Add(i);
        }

        if (byKey.Count == list.Count)
        {
            return list;
        }

        var merged = new List<KeyValuePair<(int, int), BridgeWriteback>>(byKey.Count);
        var emitted = new HashSet<(int, int)>();
        foreach (KeyValuePair<(int, int), BridgeWriteback> kv in list)
        {
            if (!emitted.Add(kv.Key))
            {
                continue;
            }

            List<int> ix = byKey[kv.Key];
            result.TryGetValue(kv.Key, out BridgeWriteback? wb);
            int prior = wb?.Bridges.Count ?? 0;
            var cuts = new List<PolygonSet>();
            var all = new List<ExternalBridge.Surface>(wb?.Bridges ?? []);
            PolygonSet covered = PolygonSet.Empty;
            foreach (int i in ix)
            {
                cuts.Add(list[i].Value.Cut);
                IReadOnlyList<ExternalBridge.Surface> b = list[i].Value.Bridges;
                for (int q = prior; q < b.Count; q++)
                {
                    // 各成员的第二层桥同样去掉前面成员已出的部分（同 Merged）。
                    PolygonSet area = covered.Count == 0 ? b[q].Area : geo.Diff(b[q].Area, covered);
                    if (area.Count > 0)
                    {
                        all.Add(b[q] with { Area = area });
                        covered = geo.Union([covered, area]);
                    }
                }
            }

            merged.Add(new(kv.Key, new BridgeWriteback(geo.Union(cuts), kv.Value.Ensuring, all) { Foreign = kv.Value.Foreign }));
        }

        return merged;
    }

    private static List<KeyValuePair<(int, int), BridgeWriteback>>? Writeback(InfillGeometry geo, IReadOnlyList<BridgeLayer> layers, int k, Dictionary<int, List<Candidate>> done)
    {
        bool own = done.TryGetValue(k, out List<Candidate>? mine) && mine.Count > 0;
        bool above = done.TryGetValue(k + 1, out List<Candidate>? upper) && upper.Count > 0;
        if (!own && !above)
        {
            return null;
        }

        var result = new List<KeyValuePair<(int, int), BridgeWriteback>>();
        var cutSets = new List<PolygonSet>();
        if (own)
        {
            foreach (Candidate c in mine!)
            {
                cutSets.Add(c.Polys);
            }
        }

        PolygonSet cut = geo.Union(cutSets);
        var ensuringSets = new List<PolygonSet>();
        if (above)
        {
            foreach (Candidate c in upper!)
            {
                ensuringSets.Add(geo.Diff(c.Polys, geo.OffsetMiter(c.Polys, -c.Region.SolidSpacingNm)));
            }
        }

        PolygonSet ensuringAll = geo.Union(ensuringSets);
        foreach (BridgeRegion r in layers[k].Regions)
        {
            PolygonSet near = geo.OffsetMiter(geo.Union([r.Top, r.Bottom, r.Solid, r.Sparse]), Eps / 10);
            near = geo.Diff(near, geo.OffsetMiter(near, -r.SolidSpacingNm));
            PolygonSet ensuring = geo.Inter(ensuringAll, near);
            // 原版把整块内部桥记在候选所在区域、由它的工具打印，可跨入相邻区域的填充面〔照 Lix PrintObject.cpp〕：
            // 本区域面内的部分照常出线；跨入其他区域填充面的部分作为"越出"交本区域打印，其他区域不再分得。
            var bridges = new List<ExternalBridge.Surface>();
            var foreign = new List<ForeignBridge>();
            if (own)
            {
                foreach (Candidate c in mine!)
                {
                    if (!ReferenceEquals(c.Region, r))
                    {
                        continue;
                    }

                    double deg = c.AngleRad * 180.0 / Math.PI;
                    bridges.Add(new ExternalBridge.Surface(c.Polys, deg));
                    var others = new List<PolygonSet>();
                    foreach (BridgeRegion o in layers[k].Regions)
                    {
                        if (o.Slot != r.Slot || o.Region != r.Region)
                        {
                            others.Add(o.Fill);
                        }
                    }

                    PolygonSet beyond = others.Count == 0 ? PolygonSet.Empty : geo.Diff(geo.Inter(c.Polys, geo.Union(others)), RegionFill(geo, layers[k], r));
                    if (beyond.Count > 0)
                    {
                        foreign.Add(new ForeignBridge(beyond, deg, c.Polys));
                    }
                }
            }

            if (cut.Count > 0 || ensuring.Count > 0 || bridges.Count > 0)
            {
                result.Add(new((r.Slot, r.Region), new BridgeWriteback(cut, ensuring, bridges) { Foreign = foreign }));
            }
        }

        return Merged(geo, result);
    }

    private static PolygonSet RegionFill(InfillGeometry geo, BridgeLayer layer, BridgeRegion r)
    {
        if (r.Part < 0)
        {
            return r.Fill;
        }

        var fills = new List<PolygonSet>();
        foreach (BridgeRegion o in layer.Regions)
        {
            if (o.Slot == r.Slot && o.Region == r.Region)
            {
                fills.Add(o.Fill);
            }
        }

        return geo.Union(fills);
    }

    private static List<KeyValuePair<(int, int), BridgeWriteback>> Merged(InfillGeometry geo, List<KeyValuePair<(int, int), BridgeWriteback>> list)
    {
        var order = new List<(int, int)>();
        var groups = new Dictionary<(int, int), List<BridgeWriteback>>();
        foreach (KeyValuePair<(int, int), BridgeWriteback> kv in list)
        {
            if (!groups.TryGetValue(kv.Key, out List<BridgeWriteback>? g))
            {
                groups.Add(kv.Key, g = []);
                order.Add(kv.Key);
            }

            g.Add(kv.Value);
        }

        if (order.Count == list.Count)
        {
            return list;
        }

        var merged = new List<KeyValuePair<(int, int), BridgeWriteback>>(order.Count);
        foreach ((int, int) key in order)
        {
            List<BridgeWriteback> g = groups[key];
            if (g.Count == 1)
            {
                merged.Add(new(key, g[0]));
                continue;
            }

            var cuts = new List<PolygonSet>();
            var ensurings = new List<PolygonSet>();
            var bridges = new List<ExternalBridge.Surface>();
            var foreign = new List<ForeignBridge>();
            PolygonSet covered = PolygonSet.Empty;
            foreach (BridgeWriteback wb in g)
            {
                cuts.Add(wb.Cut);
                ensurings.Add(wb.Ensuring);
                PolygonSet before = covered; // 越出部分只扣前面成员的桥（本成员的桥本身含越出部分）
                foreach (ForeignBridge f in wb.Foreign)
                {
                    PolygonSet area = before.Count == 0 ? f.Area : geo.Diff(f.Area, before);
                    if (area.Count > 0)
                    {
                        foreign.Add(f with { Area = area });
                    }
                }

                foreach (ExternalBridge.Surface b in wb.Bridges)
                {
                    // 各成员的桥可互相覆盖（候选都可扩到全部填充面）：原版出线前把同参数的面取并（Fill.cpp group_fills），此处后面的成员只留未覆盖的部分。
                    PolygonSet area = covered.Count == 0 ? b.Area : geo.Diff(b.Area, covered);
                    if (area.Count > 0)
                    {
                        bridges.Add(b with { Area = area });
                        covered = geo.Union([covered, area]);
                    }
                }
            }

            merged.Add(new(key, new BridgeWriteback(geo.Union(cuts), geo.Union(ensurings), bridges) { Foreign = foreign }));
        }

        return merged;
    }

    /// <summary>
    /// 原版候选收集：本层内部实心中下层不支撑、值得出桥的部分。过滤按 <c>dont_filter_internal_bridges</c>〔照 Lix PrintObject.cpp〕：
    /// disabled 倍数 m = 3，limited / nofilter 为 1（下层实心开运算后外扩 (1 + m)·s、不支撑区内缩 m·s）；
    /// nofilter 不按面积过滤，每块内部实心都记候选，悬空部分外扩 4·s 即为候选面。
    /// </summary>
    private static List<Candidate> Candidates(InfillGeometry geo, BridgeLayer lower, BridgeLayer layer, List<(PolygonSet, long)> origins)
    {
        var list = new List<Candidate>();
        if (layer.Regions.Count == 0 || layer.Regions.TrueForAll(static r => r.Solid.Count == 0))
        {
            return list; // 没有内部实心即没有候选
        }

        InternalBridgeFilter filter = layer.Regions[0].Filter;
        long s = layer.Regions[0].SolidSpacingNm;
        PolygonSet unsupported = PolygonSet.Empty;
        if (lower.Regions.Count > 0 && !layer.BelowCombinedAway)
        {
            var fills = new List<PolygonSet>();
            var solids = new List<PolygonSet>();
            foreach (BridgeRegion r in lower.Regions)
            {
                fills.Add(r.Fill);
                solids.Add(r.Top);
                solids.Add(r.Bottom);
                solids.Add(r.Solid);
            }

            long m = filter == InternalBridgeFilter.Disabled ? 3 : 1;
            unsupported = Closing(geo, geo.Union(fills), Eps);
            PolygonSet lowerSolids = geo.OffsetMiter(geo.OffsetMiter(geo.Union(solids), -s), (1 + m) * s);
            unsupported = geo.Diff(geo.OffsetMiter(unsupported, -m * s), lowerSolids);
        }

        if (filter == InternalBridgeFilter.NoFilter)
        {
            // nofilter：每块内部实心都是候选（原版 candidate_surfaces 不论悬空是否为空都记入），候选面为悬空部分外扩 4·s。
            foreach (BridgeRegion r in layer.Regions)
            {
                for (int q = 0; q < r.Solid.Count; q++)
                {
                    PolygonSet surface = PolygonSet.Create([r.Solid[q]]);
                    origins.Add((surface, r.BottomNm));
                    PolygonSet unsup = unsupported.Count == 0 ? PolygonSet.Empty : geo.Inter(surface, unsupported);
                    PolygonSet polys = unsup.Count == 0 ? PolygonSet.Empty : geo.OffsetMiter(unsup, 4 * s);
                    list.Add(new Candidate(r, polys, 0)); // 空候选照原版也记入：参与分簇与排序，逐层处理时因待桥区为空而舍去
                }
            }

            return list;
        }

        if (unsupported.Count == 0)
        {
            return list;
        }

        Int128 nine = 9 * (Int128)s * s;
        foreach (BridgeRegion r in layer.Regions)
        {
            for (int q = 0; q < r.Solid.Count; q++)
            {
                PolygonSet surface = PolygonSet.Create([r.Solid[q]]);
                PolygonSet unsup = geo.Inter(surface, unsupported);
                if (unsup.Count == 0)
                {
                    continue;
                }

                Int128 a2 = Exact.Area2(unsup);
                bool partially = a2 < Exact.Area2(surface);
                if (partially && a2 <= 2 * nine)
                {
                    continue;
                }

                origins.Add((surface, r.BottomNm)); // 原版此处即记候选（original_surface），不论锚固后是否为空
                PolygonSet worth = geo.Inter(surface, geo.OffsetMiter(unsup, 4 * s));
                var parts = new List<PolygonSet> { worth };
                PolygonSet rest = geo.Diff(surface, geo.OffsetMiter(worth, s));
                for (int i = 0; i < rest.Count; i++)
                {
                    Int128 outer2 = Int128.Abs(Exact.Area2(rest[i].Outer));
                    if (outer2 < 2 * (Int128)s * 12_000_000 && outer2 > 2 * (Int128)s * s)
                    {
                        parts.Add(geo.UnionRings([rest[i].Outer.ToArray()]));
                    }
                }

                worth = geo.Inter(Closing(geo, geo.Union(parts), Eps), surface);
                if (worth.Count > 0)
                {
                    list.Add(new Candidate(r, worth, 0));
                }
            }
        }

        return list;
    }

    /// <summary>原版候选排序：包围盒最小点（x，再 y）；三个以上时其余按到首块包围盒最大点的距离稳定排序。</summary>
    private static List<Candidate> Sorted(List<Candidate> list)
    {
        Candidate[] arr = [.. list];
        StableSort.Sort(arr, Comparer<Candidate>.Create(static (a, b) =>
        {
            BoundingBox2 x = CandidateBounds(a), y = CandidateBounds(b);
            return x.Min.X != y.Min.X ? x.Min.X.CompareTo(y.Min.X) : x.Min.Y.CompareTo(y.Min.Y);
        }));
        if (arr.Length > 2)
        {
            Point2 origin = CandidateBounds(arr[0]).Max;
            Candidate[] tail = arr[1..];
            StableSort.Sort(tail, Comparer<Candidate>.Create((a, b) => Dist2(origin, CandidateBounds(a).Min).CompareTo(Dist2(origin, CandidateBounds(b).Min))));
            Array.Copy(tail, 0, arr, 1, tail.Length);
        }

        return [.. arr];
    }

    private static List<Candidate> ProcessLayer(
        InfillGeometry geo, IReadOnlyList<BridgeLayer> layers, int k, List<Candidate> candidates, List<Point2[]> lowerLines, List<int> cluster, int job, Dictionary<int, List<Candidate>> done)
    {
        BridgeLayer layer = layers[k];
        BridgeRegion front = candidates[0].Region;
        long spacing = front.ThickWidthNm + BridgeExtraNm;
        double target = front.ThickWidthNm * TargetHeightFactor;
        PolygonSet deep = DeepArea(geo, layers, k, target);
        var filled = new List<PolygonSet>();
        for (int j = job - 1; j >= 0; j--)
        {
            int lk = cluster[j];
            if (layers[lk].TopNm >= layer.TopNm - target - Eps)
            {
                foreach (Candidate c in done[lk])
                {
                    filled.Add(c.Polys);
                }
            }
            else
            {
                break;
            }
        }

        deep = geo.OffsetMiter(geo.Diff(deep, geo.Union(filled)), (long)Math.Floor((1.5 * spacing) + 0.5));

        var tops = new List<PolygonSet>();
        var internals = new List<PolygonSet>();
        var fills = new List<PolygonSet>();
        var lightning = new List<PolygonSet>();
        foreach (BridgeRegion r in layer.Regions)
        {
            tops.Add(r.Top);
            internals.Add(r.Sparse);
            internals.Add(r.Solid);
            fills.Add(r.Fill);
            if (r.Lightning)
            {
                lightning.Add(r.Sparse);
            }
        }

        PolygonSet lightningArea = geo.Union(lightning);

        PolygonSet totalTop = geo.Union(tops);
        PolygonSet totalFill = Closing(geo, geo.Union(fills), Eps);
        PolygonSet expansion = geo.Inter(Closing(geo, geo.Union(internals), Eps), deep);
        // 锚线照原版 intersection_pl（Clipper1 开放路径、非零规则、PolyTreeToPolylines 次序与走向）：线的次序决定最近线树的结构与等距时的取舍〔照 Lix PrintObject.cpp、ClipperUtils.cpp〕。
        List<Point2[]> anchors = IntersectionPl(lowerLines, geo.OffsetMiter(expansion, -spacing));
        PolygonSet internalUnsupported = geo.OffsetMiter(deep, -(long)Math.Floor((4.5 * spacing) + 0.5));

        var expanded = new List<Candidate>(candidates.Count);
        foreach (Candidate candidate in candidates)
        {
            geo.Cancellation.ThrowIfCancellationRequested();
            long w = candidate.Region.ThickWidthNm;
            long fs = w + BridgeExtraNm;
            PolygonSet area = geo.Inter(geo.OffsetMiter(candidate.Polys, fs), deep);
            var kept = new List<Polygon>();
            for (int i = 0; i < area.Count; i++)
            {
                if (geo.Inter(PolygonSet.Create([area[i]]), internalUnsupported).Count > 0)
                {
                    kept.Add(area[i]);
                }
            }

            if (kept.Count == 0)
            {
                continue;
            }

            area = PolygonSet.Create(kept);
            PolygonSet limiting = geo.Union([area, expansion]);
            var boundary = new List<(Point2 A, Point2 B)>();
            AddRingLines(geo.OffsetMiter(totalFill, (long)Math.Floor((1.3 * fs) + 0.5)), boundary);
            AddRingLines(limiting, boundary); // 原版外扩量 0.3·spacing 以 mm 当内部单位，约为 0
            var anchorLines = new List<(Point2 A, Point2 B)>();
            foreach (Point2[] l in anchors)
            {
                for (int i = 0; i + 1 < l.Length; i++)
                {
                    anchorLines.Add((l[i], l[i + 1]));
                }
            }

            double angle = Direction(area, anchorLines.Count > 0 ? anchorLines : boundary);
            if (candidate.Region.AngleDeg > 0)
            {
                // internal_bridge_angle：相对时加，否则取代并加按模型对齐的实例旋转。
                double custom = candidate.Region.AngleDeg * Math.PI / 180.0;
                angle = candidate.Region.Relative ? angle + custom : custom + (candidate.Region.AlignDeg * Math.PI / 180.0);
            }

            boundary.AddRange(anchorLines);
            if (lightningArea.Count > 0 && geo.Inter(area, lightningArea).Count > 0)
            {
                // 本层有闪电稀疏且与桥区相交时，边界线只留桥区外扩 10 mm 以内的部分〔照 Lix PrintObject.cpp〕。
                boundary = ClipSegments(geo, boundary, geo.OffsetMiter(area, LightningBoundaryNm));
            }

            PolygonSet bridging = Anchored(geo, area, boundary, w, fs, angle, fs);
            PolygonSet probe = geo.OffsetMiter(bridging, 3 * fs);
            foreach (Candidate prior in expanded)
            {
                if (geo.Inter(prior.Polys, probe).Count > 0)
                {
                    angle = prior.AngleRad;
                    bridging = Anchored(geo, area, boundary, w, fs, angle, fs);
                    break;
                }
            }

            long open = (long)Math.Floor((0.75 * fs) + 0.5);
            bridging = Closing(geo, geo.OffsetMiter(geo.OffsetMiter(bridging, -open), open), fs);
            bridging = geo.Diff(geo.Inter(geo.Inter(bridging, limiting), totalFill), totalTop);
            expansion = geo.Diff(expansion, bridging);
            expanded.Add(new Candidate(candidate.Region, bridging, angle));
        }

        return expanded;
    }

    private static List<Point2[]> IntersectionPl(List<Point2[]> lines, PolygonSet mask)
    {
        var result = new List<Point2[]>();
        if (lines.Count == 0 || mask.Count == 0)
        {
            return result;
        }

        var c = new C1.Clipper();
        foreach (Point2[] l in lines)
        {
            c.AddPath(Clipper1Ops.ToPath(l), C1.PolyType.ptSubject, false);
        }

        c.AddPaths(Clipper1Ops.ToPaths(mask), C1.PolyType.ptClip, true);
        var tree = new C1.PolyTree();
        c.Execute(C1.ClipType.ctIntersection, tree, C1.PolyFillType.pftNonZero, C1.PolyFillType.pftNonZero);
        foreach (List<C1.IntPoint> pl in C1.Clipper.OpenPathsFromPolyTree(tree))
        {
            var pts = new Point2[pl.Count];
            for (int k = 0; k < pts.Length; k++)
            {
                pts[k] = new Point2(pl[k].X, pl[k].Y);
            }

            result.Add(pts);
        }

        return result;
    }

    /// <summary>原版 gather_areas_w_depth：向下收集到层顶 &lt; 本层层顶 − 0.9·d_b（至少一层），稀疏之并 − 其余面之并。</summary>
    private static PolygonSet DeepArea(InfillGeometry geo, IReadOnlyList<BridgeLayer> layers, int k, double target)
    {
        double bottom = layers[k].TopNm - target - Eps;
        var sparse = new List<PolygonSet>();
        var other = new List<PolygonSet>();
        for (int i = k - 1; i >= 0; i--)
        {
            if (layers[i].TopNm < bottom && i < k - 1)
            {
                break;
            }

            foreach (BridgeRegion r in layers[i].Regions)
            {
                sparse.Add(r.Sparse);
                other.Add(r.Top);
                other.Add(r.Bottom);
                other.Add(r.Solid);
            }
        }

        return geo.Diff(Closing(geo, geo.Union(sparse), Eps), Closing(geo, geo.Union(other), Eps));
    }

    /// <summary>
    /// 票选方向（原版 determine_bridging_angle）：沿各环每超过 2 mm 取点，取最近线的方向折到 [0, π] 再加 π/2 计票；
    /// ±0.1π 窗口累计，严格多数胜，结果取窗口内加权平均；为 0 时取 0.001（弧度）。
    /// </summary>
    internal static double Direction(PolygonSet area, List<(Point2 A, Point2 B)> lines)
    {
        const double Step = 2_000_000;
        var index = new LinesAabb(lines);
        var counts = new SortedDictionary<double, int>();
        foreach (Point2[] ring in InfillGeometry.Rings(area))
        {
            double acc = 0;
            for (int i = 0; i < ring.Length - 1; i++)
            {
                double sx = ring[i].X, sy = ring[i].Y;
                double vx = ring[i + 1].X - sx, vy = ring[i + 1].Y - sy;
                double dist = Math.Sqrt((vx * vx) + (vy * vy));
                acc += dist;
                if (acc <= Step)
                {
                    continue;
                }

                acc = 0;
                vx /= dist;
                vy /= dist;
                int n = (int)Math.Ceiling(dist / Step);
                double stepSize = dist / n;
                for (int j = 0; j < n; j++)
                {
                    var a = new Point2((long)(sx + (vx * (j * stepSize))), (long)(sy + (vy * (j * stepSize))));
                    int e = index.Nearest(a);
                    if (e < 0)
                    {
                        continue;
                    }

                    (Point2 la, Point2 lb) = lines[e];
                    double angle = Math.Atan2(lb.Y - la.Y, lb.X - la.X);
                    if (angle < 0)
                    {
                        angle += 2 * Math.PI;
                    }

                    if (angle > Math.PI)
                    {
                        angle -= Math.PI;
                    }

                    angle += Math.PI * 0.5;
                    counts[angle] = counts.TryGetValue(angle, out int c) ? c + 1 : 1;
                }
            }
        }

        double bestDir = 0;
        int bestScore = 0;
        var keys = new List<double>(counts.Keys);
        foreach (double dir in keys)
        {
            int score = 0;
            double acc = 0;
            double start = dir - (Math.PI * 0.1), end = dir + (Math.PI * 0.1);
            foreach ((double a, int c) in counts)
            {
                if (a >= start && a <= end)
                {
                    acc += a * c;
                    score += c;
                }
            }

            if (start < 0.5 * Math.PI)
            {
                double from = (1.5 * Math.PI) - ((0.5 * Math.PI) - start);
                foreach ((double a, int c) in counts)
                {
                    if (a >= from)
                    {
                        acc += (a - Math.PI) * c;
                        score += c;
                    }
                }
            }

            if (score > bestScore)
            {
                bestDir = acc / score;
                bestScore = score;
            }
        }

        return bestDir == 0 ? 0.001 : bestDir;
    }

    /// <summary>
    /// 沿桥线锚固重建（原版 construct_anchored_polygon，restore_anchors 为假）：旋转到桥线竖直，沿竖线取段，两端延伸到上 / 下最近锚交点再多伸一个线宽，
    /// 同线重叠段合并，相邻竖线的段连成多边形，+10 nm 偏置并合，转回。
    /// </summary>
    internal static PolygonSet Anchored(InfillGeometry geo, PolygonSet area, List<(Point2 A, Point2 B)> anchors, long flowWidth, long flowSpacing, double bridgingAngle, long scan)
    {
        double align = -bridgingAngle + (Math.PI * 0.5);
        double c = Math.Cos(align), s = Math.Sin(align);
        List<Point2[]> rings = InfillGeometry.Rings(area);
        var rotated = new List<Point2[]>(rings.Count);
        long minX = long.MaxValue, maxX = long.MinValue;
        foreach (Point2[] ring in rings)
        {
            var r = new Point2[ring.Length];
            for (int i = 0; i < ring.Length; i++)
            {
                r[i] = Rotate(ring[i], c, s);
                minX = Math.Min(minX, r[i].X);
                maxX = Math.Max(maxX, r[i].X);
            }

            rotated.Add(r);
        }

        var lines = new List<(Point2 A, Point2 B)>(anchors.Count);
        long minY = long.MaxValue, maxY = long.MinValue;
        foreach ((Point2 a, Point2 b) in anchors)
        {
            Point2 ra = Rotate(a, c, s), rb = Rotate(b, c, s);
            lines.Add((ra, rb));
            minY = Math.Min(minY, Math.Min(ra.Y, rb.Y));
            maxY = Math.Max(maxY, Math.Max(ra.Y, rb.Y));
        }

        if (rotated.Count == 0 || lines.Count == 0 || maxX < minX)
        {
            return PolygonSet.Empty;
        }

        var areaEdges = new List<(Point2 A, Point2 B)>();
        foreach (Point2[] r in rotated)
        {
            for (int i = 0; i < r.Length; i++)
            {
                areaEdges.Add((r[i], r[(i + 1) % r.Length]));
            }
        }

        var inside = new Walls.EdgeTree(rotated);
        long yMin = minY - flowSpacing, yMax = maxY + flowSpacing;
        long n = (maxX - minX + scan - 1) / scan;
        var sections = new List<List<(Point2 A, Point2 B)>>((int)n);
        for (long i = 0; i < n; i++)
        {
            long x = (long)(minX + ((i + 0.5) * scan));
            List<Point2> hits = VerticalHits(areaEdges, x, yMin, yMax);
            var line = new List<(Point2 A, Point2 B)>();
            for (int h = 0; h + 1 < hits.Count; h++)
            {
                var mid = new Point2((hits[h].X + hits[h + 1].X) / 2, (hits[h].Y + hits[h + 1].Y) / 2);
                if (inside.Contains(mid.X, mid.Y) && !OnBoundary(inside, mid))
                {
                    line.Add((hits[h], hits[h + 1]));
                }
            }

            List<Point2> anchorHits = VerticalHits(lines, x, yMin, yMax);
            for (int j = 0; j < line.Count; j++)
            {
                (Point2 a, Point2 b) = line[j];
                for (int t = anchorHits.Count - 1; t >= 0; t--)
                {
                    if (anchorHits[t].Y < a.Y)
                    {
                        a = new Point2(anchorHits[t].X, anchorHits[t].Y - flowWidth);
                        break;
                    }
                }

                for (int t = 0; t < anchorHits.Count; t++)
                {
                    if (anchorHits[t].Y > b.Y)
                    {
                        b = new Point2(anchorHits[t].X, anchorHits[t].Y + flowWidth);
                        break;
                    }
                }

                line[j] = (a, b);
            }

            for (int j = 0; j + 1 < line.Count; j++)
            {
                (Point2 a0, Point2 b0) = line[j];
                (Point2 a1, Point2 b1) = line[j + 1];
                if (Overlap(a0.Y, b0.Y, a1.Y, b1.Y))
                {
                    line[j + 1] = (a0.Y < a1.Y ? a0 : a1, b0.Y < b1.Y ? b1 : b0);
                    line[j] = (b0, b0);
                }
            }

            line.RemoveAll(static t => t.A == t.B);
            sections.Add(line);
        }

        // 相邻竖线连成多边形（traced polys）。
        double near2 = 36.0 * flowSpacing * (double)flowSpacing;
        long half = scan / 2;
        var output = new List<Point2[]>();
        var traced = new List<(List<Point2> Lows, List<Point2> Highs)>();
        foreach (List<(Point2 A, Point2 B)> slice in sections)
        {
            var used = new bool[slice.Count];
            for (int t = 0; t < traced.Count; t++)
            {
                (List<Point2> lows, List<Point2> highs) = traced[t];
                Point2 low = lows[^1], high = highs[^1];
                bool added = false;
                for (int ci = 0; ci < slice.Count && !added; ci++)
                {
                    if (used[ci] || slice[ci].B.Y <= low.Y || slice[ci].A.Y > high.Y)
                    {
                        continue;
                    }

                    (Point2 ca, Point2 cb) = slice[ci];
                    Step(lows, ca, near2, half);
                    Step(highs, cb, near2, half);
                    added = true;
                    used[ci] = true;
                }

                if (!added)
                {
                    lows.Add(new Point2(lows[^1].X + half, lows[^1].Y));
                    highs.Add(new Point2(highs[^1].X + half, highs[^1].Y));
                    output.Add(Close(lows, highs));
                    lows.Clear();
                    highs.Clear();
                }
            }

            traced.RemoveAll(static t => t.Lows.Count == 0);
            for (int ci = 0; ci < slice.Count; ci++)
            {
                if (!used[ci])
                {
                    (Point2 a, Point2 b) = slice[ci];
                    traced.Add(([new Point2(a.X - half, a.Y), a], [new Point2(b.X - half, b.Y), b]));
                }
            }
        }

        foreach ((List<Point2> lows, List<Point2> highs) in traced)
        {
            output.Add(Close(lows, highs));
        }

        PolygonSet merged = geo.OffsetRingsMiter(output, 10); // union_safety_offset
        var back = new List<Point2[]>();
        double cb2 = Math.Cos(-align), sb2 = Math.Sin(-align);
        foreach (Point2[] ring in InfillGeometry.Rings(merged))
        {
            var r = new Point2[ring.Length];
            for (int i = 0; i < ring.Length; i++)
            {
                r[i] = Rotate(ring[i], cb2, sb2);
            }

            back.Add(r);
        }

        return geo.UnionRings(back);
    }

    /// <summary>端点相距 &lt; 6·s 时直接接上，否则加两个半步折点。</summary>
    private static void Step(List<Point2> chain, Point2 next, double near2, long half)
    {
        Point2 last = chain[^1];
        double dx = last.X - next.X, dy = last.Y - next.Y;
        if ((dx * dx) + (dy * dy) < near2)
        {
            chain.Add(next);
        }
        else
        {
            chain.Add(new Point2(last.X + half, last.Y));
            chain.Add(new Point2(next.X - half, next.Y));
            chain.Add(next);
        }
    }

    private static Point2[] Close(List<Point2> lows, List<Point2> highs)
    {
        var pts = new List<Point2>(lows.Count + highs.Count);
        pts.AddRange(lows);
        for (int i = highs.Count - 1; i >= 0; i--)
        {
            pts.Add(highs[i]);
        }

        return [.. pts];
    }

    private static bool Overlap(long alow, long ahigh, long blow, long bhigh) =>
        (alow >= blow && alow <= bhigh) || (ahigh >= blow && ahigh <= bhigh) || (blow >= alow && blow <= ahigh) || (bhigh >= alow && bhigh <= ahigh);

    /// <summary>竖线 x 与各线段的交点（平行于竖线的段不计），按 y 升序。</summary>
    private static List<Point2> VerticalHits(List<(Point2 A, Point2 B)> edges, long x, long yMin, long yMax)
    {
        var hits = new List<Point2>();
        foreach ((Point2 a, Point2 b) in edges)
        {
            if (a.X == b.X || x < Math.Min(a.X, b.X) || x > Math.Max(a.X, b.X))
            {
                continue;
            }

            double t = (x - (double)a.X) / (b.X - (double)a.X);
            long y = (long)(a.Y + (t * (b.Y - (double)a.Y)));
            if (y >= yMin && y <= yMax)
            {
                hits.Add(new Point2(x, y));
            }
        }

        StableSort.Sort(hits, Comparer<Point2>.Create(static (p, q) => p.Y.CompareTo(q.Y)));
        return hits;
    }

    private static bool OnBoundary(Walls.EdgeTree tree, Point2 p) => tree.NearestEdge(p.X, p.Y).Distance < 0.5;

    private static Point2 Rotate(Point2 p, double c, double s) =>
        new(RoundAway((c * p.X) - (s * p.Y)), RoundAway((c * p.Y) + (s * p.X)));

    private static long RoundAway(double v) => v >= 0 ? (long)Math.Floor(v + 0.5) : -(long)Math.Floor(-v + 0.5);

    private static void AddRingLines(PolygonSet set, List<(Point2 A, Point2 B)> into)
    {
        foreach (Point2[] ring in InfillGeometry.Rings(set))
        {
            for (int i = 0; i < ring.Length; i++)
            {
                into.Add((ring[i], ring[(i + 1) % ring.Length]));
            }
        }
    }

    private static List<(Point2 A, Point2 B)> ClipSegments(InfillGeometry geo, List<(Point2 A, Point2 B)> lines, PolygonSet limit)
    {
        var polylines = new List<Point2[]>(lines.Count);
        foreach ((Point2 a, Point2 b) in lines)
        {
            polylines.Add([a, b]);
        }

        var clipped = new List<(Point2 A, Point2 B)>();
        foreach (Point2[] l in geo.ClipLinesInside(polylines, limit))
        {
            for (int i = 0; i + 1 < l.Length; i++)
            {
                clipped.Add((l[i], l[i + 1]));
            }
        }

        return clipped;
    }

    private static PolygonSet Closing(InfillGeometry geo, PolygonSet a, long d) => geo.OffsetMiter(geo.OffsetMiter(a, d), -d);

    private static BoundingBox2 CandidateBounds(Candidate c) =>
        c.Polys.Count == 0 ? new BoundingBox2(c.Region.ObjectOrigin, c.Region.ObjectOrigin) : Bounds(c.Polys);

    private static PolygonSet Box(InfillGeometry geo, BoundingBox2 b, long inflate)
    {
        return geo.UnionRings([
        [
            new Point2(b.Min.X - inflate, b.Min.Y - inflate), new Point2(b.Max.X + inflate, b.Min.Y - inflate),
            new Point2(b.Max.X + inflate, b.Max.Y + inflate), new Point2(b.Min.X - inflate, b.Max.Y + inflate),
        ]]);
    }

    private static BoundingBox2 Bounds(PolygonSet a)
    {
        BoundingBox2 box = BoundingBox2.Empty;
        for (int i = 0; i < a.Count; i++)
        {
            foreach (Point2 p in a[i].Outer)
            {
                box = box.Include(p);
            }
        }

        return box;
    }

    private static double Dist2(Point2 a, Point2 b)
    {
        double dx = a.X - (double)b.X, dy = a.Y - (double)b.Y;
        return (dx * dx) + (dy * dy);
    }

    /// <summary>
    /// 最近线段查询照原版 <c>AABBTreeLines::LinesDistancer::distance_from_lines_extra</c>〔照 Lix AABBTreeLines.hpp、AABBTreeIndirect.hpp〕：
    /// 每条线一个叶，按中心（四舍五入到整数）在包围盒较长轴上快速选择二分成平衡树；查询严格更近才替换。
    /// 距离相同时取树遍历先到者，与原版同，票选方向随之相同。
    /// </summary>
    private sealed class LinesAabb
    {
        private const int Npos = -1;
        private const int Inner = -2;
        private readonly List<(Point2 A, Point2 B)> _lines;
        private readonly int[] _idx;
        private readonly long[] _minX, _minY, _maxX, _maxY;

        public LinesAabb(List<(Point2 A, Point2 B)> lines)
        {
            _lines = lines;
            int n = lines.Count;
            int size = n == 0 ? 0 : (2 * NextPow2(n)) - 1;
            _idx = new int[size];
            Array.Fill(_idx, Npos);
            _minX = new long[size];
            _minY = new long[size];
            _maxX = new long[size];
            _maxY = new long[size];
            if (n == 0)
            {
                return;
            }

            var input = new Item[n];
            for (int i = 0; i < n; i++)
            {
                (Point2 a, Point2 b) = lines[i];
                input[i] = new Item(i, Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y),
                    (long)SlicerNet.Core.Mixed.CText.RoundHalfAway((a.X + b.X) * 0.5), (long)SlicerNet.Core.Mixed.CText.RoundHalfAway((a.Y + b.Y) * 0.5));
            }

            Build(input, 0, 0, n - 1);
        }

        private readonly record struct Item(int Index, long MinX, long MinY, long MaxX, long MaxY, long Cx, long Cy)
        {
            public long C(int dim) => dim == 0 ? Cx : Cy;
        }

        private static int NextPow2(int v)
        {
            int p = 1;
            while (p < v)
            {
                p <<= 1;
            }

            return p;
        }

        private void Build(Item[] input, int node, int left, int right)
        {
            if (left == right)
            {
                Item it = input[left];
                _idx[node] = it.Index;
                (_minX[node], _minY[node], _maxX[node], _maxY[node]) = (it.MinX, it.MinY, it.MaxX, it.MaxY);
                return;
            }

            long x0 = input[left].MinX, y0 = input[left].MinY, x1 = input[left].MaxX, y1 = input[left].MaxY;
            for (int i = left + 1; i <= right; i++)
            {
                x0 = Math.Min(x0, input[i].MinX);
                y0 = Math.Min(y0, input[i].MinY);
                x1 = Math.Max(x1, input[i].MaxX);
                y1 = Math.Max(y1, input[i].MaxY);
            }

            int dim = (y1 - y0) > (x1 - x0) ? 1 : 0; // Eigen maxCoeff：相等取先者
            int center = (left + right) / 2;
            Partition(input, dim, left, right, center);
            _idx[node] = Inner;
            (_minX[node], _minY[node], _maxX[node], _maxY[node]) = (x0, y0, x1, y1);
            Build(input, (node * 2) + 1, left, center);
            Build(input, (node * 2) + 2, center + 1, right);
        }

        private static void Partition(Item[] input, int dim, int left, int right, int k)
        {
            while (left < right)
            {
                int center = (left + right) / 2;
                long pivot;
                {
                    long lv = input[left].C(dim), cv = input[center].C(dim), rv = input[right].C(dim);
                    if (lv > cv)
                    {
                        (input[left], input[center]) = (input[center], input[left]);
                        (lv, cv) = (cv, lv);
                    }

                    if (lv > rv)
                    {
                        (input[left], input[right]) = (input[right], input[left]);
                        rv = lv;
                    }

                    if (cv > rv)
                    {
                        (input[center], input[right]) = (input[right], input[center]);
                        cv = rv;
                    }

                    pivot = cv;
                }

                if (right <= left + 2)
                {
                    break;
                }

                int i = left;
                int j = right - 1;
                (input[center], input[j]) = (input[j], input[center]);
                for (;;)
                {
                    while (input[++i].C(dim) < pivot)
                    {
                    }

                    while (input[--j].C(dim) > pivot && i < j)
                    {
                    }

                    if (i >= j)
                    {
                        break;
                    }

                    (input[i], input[j]) = (input[j], input[i]);
                }

                (input[i], input[right - 1]) = (input[right - 1], input[i]);
                if (k < i)
                {
                    right = i - 1;
                }
                else if (k == i)
                {
                    break;
                }
                else
                {
                    left = i + 1;
                }
            }
        }

        public int Nearest(Point2 p)
        {
            if (_lines.Count == 0)
            {
                return -1;
            }

            int hit = -1;
            Recurse(0, p, double.PositiveInfinity, ref hit);
            return hit;
        }

        private double Recurse(int node, Point2 p, double up, ref int hit)
        {
            if (_idx[node] != Inner)
            {
                double d = Distance2(p, _lines[_idx[node]].A, _lines[_idx[node]].B);
                if (d < up)
                {
                    hit = _idx[node];
                    up = d;
                }

                return up;
            }

            int l = (node * 2) + 1, r = l + 1;
            bool lookedL = false, lookedR = false;
            void Look(int child, ref bool looked, ref double best, ref int h)
            {
                int hc = -1;
                double dc = Recurse(child, p, best, ref hc);
                if (dc < best)
                {
                    h = hc;
                    best = dc;
                }

                looked = true;
            }

            if (Contains(l, p))
            {
                Look(l, ref lookedL, ref up, ref hit);
            }

            if (Contains(r, p))
            {
                Look(r, ref lookedR, ref up, ref hit);
            }

            double dl = Exterior(l, p), dr = Exterior(r, p);
            if (dl < dr)
            {
                if (!lookedL && dl < up)
                {
                    Look(l, ref lookedL, ref up, ref hit);
                }

                if (!lookedR && dr < up)
                {
                    Look(r, ref lookedR, ref up, ref hit);
                }
            }
            else
            {
                if (!lookedR && dr < up)
                {
                    Look(r, ref lookedR, ref up, ref hit);
                }

                if (!lookedL && dl < up)
                {
                    Look(l, ref lookedL, ref up, ref hit);
                }
            }

            return up;
        }

        private bool Contains(int n, Point2 p) => _minX[n] <= p.X && p.X <= _maxX[n] && _minY[n] <= p.Y && p.Y <= _maxY[n];

        private double Exterior(int n, Point2 p)
        {
            long d2 = 0;
            if (_minX[n] > p.X)
            {
                long a = _minX[n] - p.X;
                d2 += a * a;
            }
            else if (p.X > _maxX[n])
            {
                long a = p.X - _maxX[n];
                d2 += a * a;
            }

            if (_minY[n] > p.Y)
            {
                long a = _minY[n] - p.Y;
                d2 += a * a;
            }
            else if (p.Y > _maxY[n])
            {
                long a = p.Y - _maxY[n];
                d2 += a * a;
            }

            return d2;
        }

        // 原版 line_alg::distance_to_squared（整数差转 binary64）。
        private static double Distance2(Point2 p, Point2 a, Point2 b)
        {
            double vx = b.X - (double)a.X, vy = b.Y - (double)a.Y;
            double wx = p.X - (double)a.X, wy = p.Y - (double)a.Y;
            double l2 = (vx * vx) + (vy * vy);
            if (l2 == 0.0)
            {
                return (wx * wx) + (wy * wy);
            }

            double t = ((wx * vx) + (wy * vy)) / l2;
            if (t <= 0.0)
            {
                return (wx * wx) + (wy * wy);
            }

            if (t >= 1.0)
            {
                double ex = p.X - (double)b.X, ey = p.Y - (double)b.Y;
                return (ex * ex) + (ey * ey);
            }

            double dx = (t * vx) - wx, dy = (t * vy) - wy;
            return (dx * dx) + (dy * dy);
        }
    }
}
