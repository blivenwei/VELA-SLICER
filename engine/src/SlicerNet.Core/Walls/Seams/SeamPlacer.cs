using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Mesh;
using SlicerNet.Core.Model;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Walls.Seams;

/// <summary>
/// 接缝放置（S-WAL-000）：P7 排序之前按实例、跨全部层定每条墙环的接缝，与原版在写出前对整个物体放接缝同一时机〔Lix 3bd21e04 `GCode/SeamPlacer.cpp`〕。
/// 每层每条外墙环的顶点为候选点，带转角、可见度、悬垂与嵌入深度；按比较器选初始接缝，aligned / aligned_back / back 再跨层成串、
/// 三次 B 样条拟合后落点；random 在同等候选中按边长加权取点；内墙环从同层最近外墙环的接缝投影过来（可选错开）。
/// 接缝不在顶点上时向环中插入该点（原版 <c>split_at</c>），再求接缝间隙。nearest 由 P5 判不支持。
/// 全部几何在实例局部系（网格包围盒最小角为原点）的 mm（binary64）中计算，实例之间互不影响、结果与线程数无关。
/// </summary>
internal static class SeamPlacer
{
    private const int MinStringSeams = 6;
    private const double ScoreTolerance = 0.3;
    private const double AlignDistFactor = 4.0;
    private const double MmPerSegment = 4.0;
    private const double AngleImportance = 0.6;    // aligned 系
    private const double AngleImportanceNearest = 1.0; // nearest
    private const double SharpAngle = 55.0 * Math.PI / 180.0;
    private const float SharpAngleF = 55.0f * (float)Math.PI / 180.0f; // 增强段取中心点时原版按单精度比较
    private const double AngleEpsilon = 1e-4;
    private const float OversampleMm = 0.2f;
    private const double SnapNm = 1500;            // 1.5 µm 内落在顶点上
    private const int DecimationTarget = 16000;    // 可见度网格简化目标

    /// <summary>同一场景对象的可见度只求一次（结果只取决于网格，确定）；P5 开始时预先在后台求，与 P5、P6 重叠。</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<PreparedScene, VisibilityCache> Caches = new();

    /// <summary>在后台预求各实例（aligned 口径）的可见度；不改变任何结果，只把光线投射移出 P7 的关键路径。</summary>
    internal static void Prefetch(PreparedScene scene, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scene);
        VisibilityCache cache = Caches.GetValue(scene, static sc => new VisibilityCache(sc));
        var seen = new HashSet<(int, int)>();
        foreach (PreparedPart p in scene.Parts)
        {
            if (p.Kind != ScenePartKind.Printable || !seen.Add((p.ObjectIndex.Value, p.InstanceIndex.Value)))
            {
                continue;
            }

            (int obj, int inst) = (p.ObjectIndex.Value, p.InstanceIndex.Value);
            _ = Task.Run(
                () =>
                {
                    try
                    {
                        _ = cache.For(obj, inst, true, false, ct).Vis?.Value;
                    }
                    catch (OperationCanceledException)
                    {
                        // 任务取消：P7 不会再用。
                    }
                },
                CancellationToken.None);
        }
    }

    /// <summary>P5 结束时在后台启动的接缝放置，按 P5 输出数组对象登记；P7 拿到同一数组、同一 P4 输出时直接取用。</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<UnitSlot<WallUnitResult>[], EarlyRun> Early = new();

    private sealed record EarlyRun(UnitSlot<SliceUnitResult>[] Regions, PreparedScene? Scene, SlicePlan? Plan, Task<UnitSlot<WallUnitResult>[]> Task);

    /// <summary>在后台先放接缝（只是提前计算，不改变结果）。</summary>
    internal static void StartEarly(UnitSlot<SliceUnitResult>[] regions, UnitSlot<WallUnitResult>[] walls, PreparedScene? scene, SlicePlan? plan, int maxParallel, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(regions);
        ArgumentNullException.ThrowIfNull(walls);
        Task<UnitSlot<WallUnitResult>[]> task = Task.Run(() => Compute(regions, walls, scene, plan, maxParallel, ct), CancellationToken.None);
        _ = task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously); // 未被 P7 取用时不留未观察的异常
        Early.AddOrUpdate(walls, new EarlyRun(regions, scene, plan, task));
    }

    /// <summary>放掉按 <paramref name="walls"/> 登记的预算：墙留给下一次切片时（D-PERF-012）场景对象已不同，不会再取用。</summary>
    internal static void Forget(UnitSlot<WallUnitResult>[] walls) => Early.Remove(walls);

    /// <param name="plan">P3 切片计划：精确接缝辅助体在物体层上切片用；null 时不处理辅助体（测试图）。</param>
    internal static UnitSlot<WallUnitResult>[] Apply(UnitSlot<SliceUnitResult>[] regions, UnitSlot<WallUnitResult>[] walls, PreparedScene? scene, SlicePlan? plan, int maxParallel, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(regions);
        ArgumentNullException.ThrowIfNull(walls);
        if (Early.TryGetValue(walls, out EarlyRun? early) && ReferenceEquals(early.Regions, regions) && ReferenceEquals(early.Scene, scene) && ReferenceEquals(early.Plan, plan))
        {
            return early.Task.GetAwaiter().GetResult();
        }

        return Compute(regions, walls, scene, plan, maxParallel, ct);
    }

    private static UnitSlot<WallUnitResult>[] Compute(UnitSlot<SliceUnitResult>[] regions, UnitSlot<WallUnitResult>[] walls, PreparedScene? scene, SlicePlan? plan, int maxParallel, CancellationToken ct)
    {

        // 按（物体，实例）收集各层的（槽位，区域）。
        var byInstance = new SortedDictionary<(int Obj, int Inst), SortedDictionary<long, Layer>>();
        for (int s = 0; s < walls.Length && s < regions.Length; s++)
        {
            WallUnitResult? w = walls[s].Value;
            SliceUnitResult? r = regions[s].Value;
            if (w is null || r is null || r.NotOutput)
            {
                continue;
            }

            for (int j = 0; j < w.Regions.Length && j < r.Regions.Length; j++)
            {
                RegionDescriptor d = r.Regions[j].Descriptor;
                (int Obj, int Inst) key = (d.ObjectIndex.Value, d.Instance.Value);
                if (!byInstance.TryGetValue(key, out SortedDictionary<long, Layer>? layers))
                {
                    layers = [];
                    byInstance[key] = layers;
                }

                if (!layers.TryGetValue(d.Layer.TopNm, out Layer? layer))
                {
                    layer = new Layer(d.Layer.SliceZNm, d.Layer.TopNm - d.Layer.BottomNm, d.Layer.TopNm);
                    layers[d.Layer.TopNm] = layer;
                }

                // 悬垂 / 嵌入用的层轮廓取原版 lslices：象脚补偿层存的是补偿前（XY 补偿后）的轮廓。
                layer.Members.Add((s, j, r.Regions[j].XyCompensated, w.Regions[j]));
                layer.Spans.Add((d.Layer.BottomNm, d.Layer.TopNm));
            }
        }

        // 物体的每一层都进层表，没有周长的层是空层（无候选点），接缝串在空层处断开：原版逐层收集，空层插一个占位点，
        // 占位点离周长远、找不到下一层接缝。按耗材层高合层时物体层是细网格，粗层组只在部分层上有周长。
        if (plan is not null)
        {
            foreach (KeyValuePair<(int Obj, int Inst), SortedDictionary<long, Layer>> kv in byInstance)
            {
                GroupPlan? first = FirstGroup(plan, new Instance(kv.Key.Obj, kv.Key.Inst, []));
                long firstBottom = long.MaxValue;
                foreach (GroupPlan g in plan.Groups)
                {
                    if (first is null || g.Key.ObjectIndex.Value != kv.Key.Obj || g.Key.Instance.Value != kv.Key.Inst || g.ZBase != first.ZBase)
                    {
                        continue;
                    }

                    if (g.Layers.Count > 0)
                    {
                        firstBottom = Math.Min(firstBottom, g.Layers[0].BottomNm);
                    }

                    foreach (LayerSpec ls in g.Layers.Layers)
                    {
                        AddObjectLayer(kv.Value, ls.SliceZNm, ls.ThicknessNm, ls.TopNm);
                    }
                }

                // 多头独立层高：物体层是各组细网格之并（含只有粗层组跨过的细层）。
                if (firstBottom != long.MaxValue && plan.FineTopsByInstance.TryGetValue(kv.Key, out long[]? fineTops))
                {
                    long bottom = firstBottom;
                    foreach (long top in fineTops)
                    {
                        if (top > bottom)
                        {
                            AddObjectLayer(kv.Value, LayerSet.SliceHeight(bottom, top), top - bottom, top);
                            bottom = top;
                        }
                    }
                }
            }
        }

        var instances = new List<Instance>();
        foreach (KeyValuePair<(int Obj, int Inst), SortedDictionary<long, Layer>> kv in byInstance)
        {
            instances.Add(new Instance(kv.Key.Obj, kv.Key.Inst, [.. kv.Value.Values]));
        }

        // 可见度只对 aligned / aligned_back 求（原版对 nearest 也求，nearest 本步不支持）。
        VisibilityCache? vis = scene is null ? null : Caches.GetValue(scene, static sc => new VisibilityCache(sc));
        LayerSlices lslices = LayerSlices.For(regions, plan);
        var newLoops = new Dictionary<(int Slot, int Region), WallLoop[]>[instances.Count];
        var nearest = new Dictionary<(int Slot, int Region), NearestSeamer>[instances.Count];
        Parallel.For(0, instances.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, maxParallel), CancellationToken = ct }, i =>
        {
            if (plan is not null)
            {
                SlicePrecise(plan, instances[i], ct);
            }

            (newLoops[i], nearest[i]) = PlaceInstance(instances[i], vis, scene, plan is null ? 0 : FirstGroup(plan, instances[i])?.ZBase ?? 0, lslices, Math.Max(1, maxParallel), ct);
        });

        var result = (UnitSlot<WallUnitResult>[])walls.Clone();
        var changed = new Dictionary<int, Dictionary<int, WallLoop[]>>();
        foreach (Dictionary<(int Slot, int Region), WallLoop[]> d in newLoops)
        {
            foreach (KeyValuePair<(int Slot, int Region), WallLoop[]> kv in d)
            {
                if (!changed.TryGetValue(kv.Key.Slot, out Dictionary<int, WallLoop[]>? m))
                {
                    m = [];
                    changed[kv.Key.Slot] = m;
                }

                m[kv.Key.Region] = kv.Value;
            }
        }

        var seamers = new Dictionary<(int Slot, int Region), NearestSeamer>();
        foreach (Dictionary<(int Slot, int Region), NearestSeamer> d in nearest)
        {
            foreach (KeyValuePair<(int Slot, int Region), NearestSeamer> kv in d)
            {
                seamers[kv.Key] = kv.Value;
            }
        }

        foreach (KeyValuePair<int, Dictionary<int, WallLoop[]>> kv in changed)
        {
            WallUnitResult w = walls[kv.Key].Value!;
            var rs = new RegionWalls[w.Regions.Length];
            for (int j = 0; j < rs.Length; j++)
            {
                rs[j] = kv.Value.TryGetValue(j, out WallLoop[]? loops) && !w.Regions[j].Spiral // 螺旋层不改写环
                    ? w.Regions[j].WithLoops(loops, seamers.TryGetValue((kv.Key, j), out NearestSeamer? ns) ? ns : null)
                    : w.Regions[j];
            }

            result[kv.Key].Value = w.WithRegions(rs);
        }

        return result;
    }

    /// <summary>精确接缝强辅助体逐层切片：在本实例各层的切片高度上逐零件切（原版逐辅助体单独切、不合并），零件次序即原版模型次序。</summary>
    private static void SlicePrecise(SlicePlan plan, Instance inst, CancellationToken ct)
    {
        var parts = new List<PreparedPart>();
        foreach (PreparedPart p in plan.Scene.Parts)
        {
            if (p.ObjectIndex.Value == inst.Obj && p.InstanceIndex.Value == inst.Inst && p.Mesh.TriangleCount > 0
                && p.Kind.IsPreciseSeam())
            {
                parts.Add(p);
            }
        }

        // 强辅助体按模型次序；弱辅助体按模型次序倒排（后写者胜，排在前面的优先级高）。
        var strong = parts.FindAll(p => p.Kind.IsPreciseSeamStrong());
        var weak = parts.FindAll(p => !p.Kind.IsPreciseSeamStrong());
        weak.Reverse();

        GroupPlan? first = FirstGroup(plan, inst);
        if (parts.Count == 0 || first is null || inst.Layers.Length == 0)
        {
            return;
        }

        var heights = new long[inst.Layers.Length];
        for (int i = 0; i < heights.Length; i++)
        {
            heights[i] = first.ZBase + inst.Layers[i].ZNm;
            inst.Layers[i].Precise = true;
        }

        SliceSettings s = plan.Settings;
        foreach (PreparedPart p in (List<PreparedPart>)[.. strong, .. weak])
        {
            var slicer = new PlaneSlicer(p.Mesh, heights);
            sbyte rank = p.Kind switch { ScenePartKind.PreciseSeamEnforced => 1, ScenePartKind.PreciseSeamBlocked => -1, _ => 0 };
            for (int i = 0; i < heights.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                PolygonSet set = SectionBuilder.Build([.. slicer.SliceAt(heights[i], s.Engine.CloseDistanceNm, s.Engine.OpenChains, ct).Rings], SlicingMode.Regular, s.Boolean);
                if (set.Count == 0)
                {
                    continue;
                }

                if (p.Kind.IsPreciseSeamStrong())
                {
                    inst.Layers[i].Strong.Add(new PreciseSeam.Strong(p.Kind, set));
                }
                else
                {
                    inst.Layers[i].Weak.Add(new PreciseSeam.Weak(rank, set));
                }
            }
        }
    }

    /// <summary>物体层表加一层（层顶 <paramref name="topNm"/>）；已有且更厚时（粗层落在细层上）改用细层的 slice_z 与层厚。</summary>
    private static void AddObjectLayer(SortedDictionary<long, Layer> layers, long sliceZNm, long thicknessNm, long topNm)
    {
        if (!layers.TryGetValue(topNm, out Layer? have))
        {
            layers[topNm] = new Layer(sliceZNm, thicknessNm, topNm);
        }
        else if (thicknessNm < have.HeightNm)
        {
            have.ZNm = sliceZNm;
            have.HeightNm = thicknessNm;
        }
    }

    /// <summary>实例的第一个组（网格 Z = ZBase + 切片高度）；没有时为 null。</summary>
    private static GroupPlan? FirstGroup(SlicePlan plan, Instance inst)
    {
        foreach (GroupPlan g in plan.Groups)
        {
            if (g.Key.ObjectIndex.Value == inst.Obj && g.Key.Instance.Value == inst.Inst && g.Id == g.FirstGroupOfInstance)
            {
                return g;
            }
        }

        return null;
    }

    /// <param name="zBase">实例网格 Z 与层切片高度之差（第一个组的 ZBase）：接缝涂色面片换到层高基准用。</param>
    private static (Dictionary<(int Slot, int Region), WallLoop[]> Loops, Dictionary<(int Slot, int Region), NearestSeamer> Nearest) PlaceInstance(
        Instance inst, VisibilityCache? visCache, PreparedScene? scene, long zBase, LayerSlices lslices, int maxParallel, CancellationToken ct)
    {
        SeamMode mode = SeamMode.Aligned;
        foreach (Layer l in inst.Layers)
        {
            if (l.Members.Count > 0)
            {
                mode = l.Members[0].Walls.Seam.Mode;
                break;
            }
        }

        (long ox, long oy, Lazy<SeamVisibility>? lazy) = visCache is null ? (0L, 0L, null) : visCache.For(inst.Obj, inst.Inst, mode is SeamMode.Aligned or SeamMode.AlignedBack or SeamMode.Nearest, mode == SeamMode.AlignedBack, ct);
        var ctx = new Context(mode, ox, oy);

        // 接缝涂色的增强 / 阻断面片；与可见度网格同一 x、y 局部系。
        SeamPaint? paint = visCache is null ? null : SeamPaint.For(scene, inst.Obj, inst.Inst, ox, oy, zBase);

        // 可见度（光线投射）与逐层的候选点、悬垂、嵌入同时求。
        Task<SeamVisibility>? visTask = lazy is null ? null : Task.Run(() => lazy.Value, ct);
        var po = new ParallelOptions { MaxDegreeOfParallelism = maxParallel, CancellationToken = ct };
        Parallel.For(0, inst.Layers.Length, po, li => Gather(inst.Layers[li], ctx, paint));
        OverhangAndEmbedding(inst, ctx, po, lslices);
        if (visTask is not null)
        {
            SeamVisibility vis = visTask.GetAwaiter().GetResult();
            Parallel.For(0, inst.Layers.Length, po, li =>
            {
                Layer l = inst.Layers[li];
                // 可见度网格取零件网格的 z（网格 Z = ZBase + 层 Z），查询点同一坐标：原版网格与查询点都在物体坐标。
                double z = (zBase + l.ZNm) / 1e6;
                for (int c = 0; c < l.C.Length; c++)
                {
                    l.C[c].Vis = vis.At(l.C[c].X, l.C[c].Y, z);
                }
            });
        }

        // nearest：不预选接缝，P7 输出墙环时按当时的位置选；环保持 P5 的环与暂定接缝（即原版环首点）。
        if (mode == SeamMode.Nearest)
        {
            var keep = new Dictionary<(int Slot, int Region), WallLoop[]>();
            var seamers = new Dictionary<(int Slot, int Region), NearestSeamer>();
            foreach (Layer l in inst.Layers)
            {
                for (int m = 0; m < l.Members.Count; m++)
                {
                    (int slot, int region, PolygonSet _, RegionWalls rw) = l.Members[m];
                    keep[(slot, region)] = rw.Loops.ToArray();
                    seamers[(slot, region)] = new NearestSeamer(l, ctx, m, rw.Seam.Staggered);
                }
            }

            return (keep, seamers);
        }

        foreach (Layer l in inst.Layers)
        {
            foreach (Perim p in l.P)
            {
                if (mode == SeamMode.Random)
                {
                    PickRandom(l, p, ctx);
                }
                else
                {
                    int seam = p.Start;
                    for (int c = p.Start; c < p.End; c++)
                    {
                        if (ctx.Better(l, c, seam))
                        {
                            seam = c;
                        }
                    }

                    p.Seam = seam;
                }
            }
        }

        if (mode is SeamMode.Aligned or SeamMode.AlignedBack or SeamMode.Back)
        {
            Align(inst, ctx, ct);
        }

        // 对齐 / 随机取点可能挪开精确接缝点，恢复。
        foreach (Layer l in inst.Layers)
        {
            foreach (Perim p in l.P)
            {
                if (p.Precise >= 0)
                {
                    p.Seam = p.Precise;
                    p.FX = l.C[p.Precise].X;
                    p.FY = l.C[p.Precise].Y;
                }
            }
        }

        return (Finish(inst, ctx, po), []);
    }

    // ---------- 候选点 ----------

    /// <summary>每条外墙环：按逆时针次序取顶点为候选点（孔型环倒序），转角按臂长求、孔型环取负。</summary>
    /// <param name="paint">接缝涂色的增强 / 阻断面片；null 为本实例没有接缝涂色。</param>
    private static void Gather(Layer l, Context ctx, SeamPaint? paint)
    {
        var cands = new List<Cand>();
        var perims = new List<Perim>();
        for (int m = 0; m < l.Members.Count; m++)
        {
            RegionWalls rw = l.Members[m].Walls;
            ReadOnlySpan<WallLoop> loops = rw.Loops;
            double arm = rw.Seam.ArmNm > 0 ? rw.Seam.ArmNm / 1e6 : 0.5;
            for (int k = 0; k < loops.Length; k++)
            {
                WallLoop loop = loops[k];
                if (loop.WallIndex != 1)
                {
                    continue;
                }

                ReadOnlySpan<Point2> ring = loop.Ring;
                int n = ring.Length;
                bool cw = Predicates.Orientation(ring) < 0; // 原版按实际走向转逆时针；墙方向与悬垂反向会改走向
                // 原版候选取自挤出环的点列：首点为 Clipper1 输出的起点（y 最小顶点〔同 y 取 x 最大〕在环序上的下一个顶点），末尾重复首点（闭合点）；
                // 孔型环整列倒序转逆时针，仍以原首点开头。平局取先遇到者依赖这一次序。
                // 物体有精确接缝辅助体时原版先去掉闭合点（倒序后以原首点的前一点开头），再插精确接缝点。
                int s0 = loop.ClipperAnchor ?? WallGenerator.ClipperFirst(ring); // 反向环整列倒序，首点取反向前记下的下标
                int count = l.Precise ? n : n + 1;
                var pts = new List<Point2>(count + 3);
                IReadOnlyList<bool>? ov = l.Precise ? null : loop.OverhangSegments;
                IReadOnlyList<long>? sw = l.Precise ? null : loop.SegmentWidths;
                for (int i = 0; i < count; i++)
                {
                    int ri = !cw ? (s0 + i) % n : l.Precise ? (((s0 - 1 - i) % n) + n) % n : (((s0 - i) % n) + n) % n;
                    pts.Add(ring[ri]);

                    // 原版挤出环由多条路径组成（按悬垂切分；变线宽墙另按线宽分路径），collect_points 逐条收点，相邻路径的接点收两次。
                    int rp = (ri - 1 + n) % n;
                    if (i > 0 && i < n && ((ov is not null && ov[rp] != ov[ri]) || (sw is not null && sw[rp] != sw[ri])))
                    {
                        pts.Add(ring[ri]);
                    }
                }

                Point2? precise = l.Strong.Count > 0 ? PreciseSeam.InsertStrong(pts, l.Strong) : null;

                // 弱辅助体只在没有插入强接缝点时处理。
                List<PreciseSeam.WeakSegment> weak = precise is null && l.Weak.Count > 0 ? PreciseSeam.CollectWeak(pts, l.Weak) : [];
                var p = new Perim(m, k, cands.Count, loop.WidthNm / 1e6);
                var xs = new double[pts.Count];
                var ys = new double[pts.Count];
                for (int i = 0; i < pts.Count; i++)
                {
                    xs[i] = ctx.X(pts[i].X);
                    ys[i] = ctx.Y(pts[i].Y);
                }

                double[] angles = Angles(pts, arm);
                double z = l.ZNm / 1e6;
                bool someEnforced = false;
                void Add(double x, double y, double angle, bool hit)
                {
                    // 涂色类型：先增强、阻断再覆盖，半径取外墙线宽；有精确接缝点时它是本环唯一的增强中心点，其余点全部阻断。
                    sbyte rank = 0;
                    if (paint is not null)
                    {
                        rank = paint.IsEnforced(x, y, z, p.Width) ? (sbyte)1 : (sbyte)0;
                        rank = paint.IsBlocked(x, y, z, p.Width) ? (sbyte)-1 : rank;
                        someEnforced |= rank > 0;
                    }

                    cands.Add(new Cand
                    {
                        X = x, Y = y, Angle = angle, Unsupported = double.NaN, Perim = perims.Count,
                        Rank = precise is null ? rank : hit ? (sbyte)1 : (sbyte)-1, Central = hit,
                    });
                }

                for (int i = 0; i < pts.Count; i++)
                {
                    bool hit = precise is { } q && pts[i] == q;
                    if (hit && p.Precise < 0)
                    {
                        p.Precise = cands.Count;
                    }

                    Add(xs[i], ys[i], cw ? -angles[i] : angles[i], hit);

                    // 到下一原顶点的距离内有增强面片时按 0.2 mm 加密，插入点转角为 0。
                    if (paint is not null)
                    {
                        int ni = i + 1 < pts.Count ? i + 1 : 0;
                        double dx = xs[ni] - xs[i], dy = ys[ni] - ys[i];
                        double dist = Math.Sqrt((dx * dx) + (dy * dy));
                        if (paint.IsEnforced(xs[i], ys[i], z, dist))
                        {
                            double ux = dx / dist, uy = dy / dist;
                            float step = OversampleMm;
                            while (step < dist)
                            {
                                Add(xs[i] + (ux * step), ys[i] + (uy * step), 0, false);
                                step += OversampleMm; // 原版单精度累加
                            }
                        }
                    }
                }

                p.End = cands.Count;
                p.Seam = p.Start;

                // 弱辅助体只在没有精确接缝点时；有增强点（涂色或弱辅助体）时选中心强制点。精确接缝点的覆盖已在上面逐点完成。
                if (precise is null)
                {
                    if (weak.Count > 0)
                    {
                        someEnforced |= ApplyWeak(cands, p, weak, ctx);
                    }

                    if (someEnforced)
                    {
                        CentralEnforcer(cands, p);
                    }
                }

                perims.Add(p);
            }
        }

        l.C = [.. cands];
        l.P = [.. perims];
        l.Grid = new PointGrid(l.C);
    }

    /// <summary>
    /// 弱辅助体的类型：各段按先后（低优先在前）把左边界点到右边界点（含两端，可绕回）的候选点改为该段类型；
    /// 边界点按坐标在本环候选点中找（第一个坐标相同者；涂色加密点也在候选点列中）。返回是否有增强段。
    /// </summary>
    private static bool ApplyWeak(List<Cand> cands, Perim p, List<PreciseSeam.WeakSegment> weak, Context ctx)
    {
        int size = p.End - p.Start;
        int Find(Point2 q)
        {
            double x = ctx.X(q.X), y = ctx.Y(q.Y);
            for (int i = p.Start; i < p.End; i++)
            {
                if (cands[i].X == x && cands[i].Y == y)
                {
                    return i - p.Start;
                }
            }

            return -1;
        }

        bool enforced = false;
        foreach (PreciseSeam.WeakSegment g in weak)
        {
            int li = Find(g.Left), ri = Find(g.Right);
            if (li < 0 || ri < 0)
            {
                continue;
            }

            for (int idx = li; ; idx = (idx + 1) % size)
            {
                Cand c = cands[p.Start + idx];
                c.Rank = g.Rank;
                cands[p.Start + idx] = c;
                if (idx == ri)
                {
                    break;
                }
            }

            enforced |= g.Rank > 0;
        }

        return enforced;
    }

    /// <summary>中心强制点：取点数最多的连续增强段，段内有转角 &gt; 55° 的点取其中间者，否则取段的中间点（整环都是增强点时不标）。</summary>
    private static void CentralEnforcer(List<Cand> cands, Perim p)
    {
        int size = p.End - p.Start;
        int Next(int i) => p.Start + ((i - p.Start + 1) % size);
        var marks = new List<int>();
        for (int i = p.Start; i < p.End; i++)
        {
            bool cur = cands[i].Rank > 0, nxt = cands[Next(i)].Rank > 0;
            if (cur != nxt)
            {
                marks.Add(Next(i));
            }
        }

        if (marks.Count == 0)
        {
            return; // 整环都是增强点
        }

        bool startOnSecond = cands[marks[0]].Rank <= 0;
        if (startOnSecond)
        {
            marks.Add(marks[0]);
        }

        int Len((int A, int B) e) => e.B < e.A ? size - (e.A - e.B) : e.B - e.A;
        (int A, int B) longest = (0, 0);
        for (int k = startOnSecond ? 1 : 0; k + 1 < marks.Count; k += 2)
        {
            (int A, int B) cur = (marks[k], marks[k + 1]);
            if (Len(longest) < Len(cur))
            {
                longest = cur;
            }
        }

        var viable = new List<int>();
        var sharp = new List<int>();
        for (int i = longest.A; i != longest.B; i = Next(i))
        {
            viable.Add(i);
            if (Math.Abs(cands[i].Angle) > SharpAngleF)
            {
                sharp.Add(i);
            }
        }

        if (viable.Count == 0)
        {
            return;
        }

        int central = sharp.Count == 0 ? viable[viable.Count / 2] : sharp[sharp.Count / 2];
        Cand cc = cands[central];
        cc.Central = true;
        cands[central] = cc;
    }

    /// <summary>
    /// 臂长转角：顶点 c 沿环向后、向前各取累计弧长不小于臂长的最近顶点，转角为两段的有向夹角；
    /// 边长逐边累加，闭合边按 max(边长, 0.1 mm)。数值类型照原版：边长按 unscale 后的 binary64 求、存为 binary32，
    /// 臂长与累计弧长为 binary32；夹角在整数 nm 坐标差上按 binary64 求 atan2，存为 binary32。正多边形上各顶点转角只差末位，取舍看末位。
    /// </summary>
    private static double[] Angles(List<Point2> pts, double arm)
    {
        int n = pts.Count;
        var result = new double[n];
        if (n < 2)
        {
            return result;
        }

        float armF = (float)arm;
        var len = new float[n];
        for (int i = 0; i < n - 1; i++)
        {
            len[i] = (float)UnscaledDist(pts[i], pts[i + 1]);
        }

        len[n - 1] = (float)Math.Max(UnscaledDist(pts[0], pts[n - 1]), 0.1);

        // 后方：prev 与到当前点的弧长 back；前方：next 与弧长 fwd。
        int prev = 0;
        float back = 0;
        while (back < armF)
        {
            prev = (prev - 1 + n) % n;
            back += len[prev];
        }

        int next = 0;
        float fwd = 0;
        for (int c = 0; c < n; c++)
        {
            while (back - len[prev] > armF)
            {
                back -= len[prev];
                prev = (prev + 1) % n;
            }

            while (fwd < armF)
            {
                fwd += len[next];
                next = (next + 1) % n;
            }

            double ax = (double)(pts[c].X - pts[prev].X), ay = (double)(pts[c].Y - pts[prev].Y);
            double bx = (double)(pts[next].X - pts[c].X), by = (double)(pts[next].Y - pts[c].Y);
            result[c] = (float)Math.Atan2((ax * by) - (ay * bx), (ax * bx) + (ay * by));
            back += len[c];
            fwd -= len[c];
        }

        return result;
    }

    /// <summary>(unscale(a) − unscale(b)).norm()：各坐标乘 SCALING_FACTOR 后相减（binary64）。</summary>
    private static double UnscaledDist(Point2 a, Point2 b)
    {
        double dx = (a.X * 0.000001) - (b.X * 0.000001);
        double dy = (a.Y * 0.000001) - (b.Y * 0.000001);
        return Math.Sqrt((dx * dx) + (dy * dy));
    }

    private static void OverhangAndEmbedding(Instance inst, Context ctx, ParallelOptions po, LayerSlices lslices)
    {
        int n = inst.Layers.Length;
        var trees = new EdgeTree[n];
        var withWalls = new int[n];
        var owner = new ObjectRef(new ObjectIndex(inst.Obj), new InstanceIndex(inst.Inst));
        Parallel.For(0, n, po, li =>
        {
            Layer l = inst.Layers[li];
            foreach ((int _, int _, PolygonSet _, RegionWalls w) in l.Members)
            {
                if (w.Loops.Length > 0)
                {
                    withWalls[li]++;
                }
            }

            // 层轮廓取原版 lslices（共用表，多区域时 union_safety_offset_ex；按耗材层高合层的实例取细层 lslices，合层不改它）。
            trees[li] = new EdgeTree(l.Members.Count > 0 ? lslices.At(owner, l.TopNm) ?? PolygonSet.Empty : lslices.AtObjectLayer(owner, l.TopNm));
        });

        // 两遍：每棵树每遍只被一个任务查询（EdgeTree 的查询栈不可并发）。
        Parallel.For(0, n, po, li =>
        {
            Layer l = inst.Layers[li];
            if (withWalls[li] <= 1)
            {
                return;
            }

            for (int c = 0; c < l.C.Length; c++)
            {
                ref Cand cand = ref l.C[c];
                cand.Embedded = (trees[li].SignedDistance(ctx.Nx(cand.X), ctx.Ny(cand.Y)) / 1e6) + (0.65 * l.P[cand.Perim].Width);
            }
        });
        Parallel.For(1, n, po, li =>
        {
            Layer l = inst.Layers[li];
            double h = l.HeightNm / 1e6;
            for (int c = 0; c < l.C.Length; c++)
            {
                ref Cand cand = ref l.C[c];
                double d = trees[li - 1].SignedDistance(ctx.Nx(cand.X), ctx.Ny(cand.Y)) / 1e6;
                // 原版悬垂存单精度：查询点取单精度坐标，d + 0.65f·线宽 − tan(45°)f · 层高按双精度求后存 float，相近候选因此常相等、按候选次序取
                double df = trees[li - 1].SignedDistance(ctx.Nx((float)cand.X), ctx.Ny((float)cand.Y)) / 1e6;
                float over = (float)(df + (double)(0.65f * (float)l.P[cand.Perim].Width) - ((double)MathF.Tan(45.0f * MathF.PI / 180.0f) * h));
                cand.Overhang = over < 0.0f ? 0.0f : over;
                cand.Unsupported = d + (0.4 * l.P[cand.Perim].Width); // 斜接缝条件判定用
            }
        });
    }

    // ---------- 比较 ----------

    private static double Gauss(double v, double falloff) => (Math.Exp(1.0 / ((falloff * v * v) + 1.0)) - 1.0) / (Math.E - 1.0);

    internal static double AnglePenalty(double a) => Gauss(a, 3.0) + (1.0 / (2.0 + Math.Exp(-a)));

    private static float AnglePenaltyF(float a)
    {
        float denominator = (3.0f * a * a) + 1.0f;
        float exponent = 1.0f / denominator;
        float g = (MathF.Exp(exponent) - 1.0f) / (MathF.Exp(1.0f) - 1.0f);
        return g + (1.0f / (2.0f + MathF.Exp(-a)));
    }

    // ---------- random ----------

    /// <summary>
    /// 随机接缝：从环首扫描，明显更好的点清空候选集，互不明显更差的点加入；
    /// 按"到下一点的边长"加权取 u ∈ [0, 1) 处，可落在边内。u 取首个候选点 nm 坐标的 SplitMix64 散列。
    /// </summary>
    private static void PickRandom(Layer l, Perim p, Context ctx)
    {
        int example = p.Start;
        var viable = new List<int>();
        for (int c = p.Start; c < p.End; c++)
        {
            if (ctx.NotMuchWorse(l, c, example) && ctx.NotMuchWorse(l, example, c))
            {
                viable.Add(c);
            }
            else if (!ctx.NotMuchWorse(l, example, c))
            {
                example = c;
                viable.Clear();
                viable.Add(c);
            }
        }

        Cand first = l.C[p.Start];
        ulong h = Macro.MacroRandom.Mix(Macro.MacroRandom.Mix(Macro.MacroRandom.Mix((ulong)Round(ctx.Nx(first.X))) ^ (ulong)Round(ctx.Ny(first.Y))) ^ (ulong)l.ZNm);
        double u = (h >> 11) * (1.0 / 9007199254740992.0);
        double total = 0;
        foreach (int c in viable)
        {
            total += EdgeLength(l, p, c);
        }

        double picked = total * u;
        int k = 0;
        while (k < viable.Count - 1 && picked - EdgeLength(l, p, viable[k]) > 0)
        {
            picked -= EdgeLength(l, p, viable[k]);
            k++;
        }

        int at = viable[k];
        int nx = at == p.End - 1 ? p.Start : at + 1;
        double len = EdgeLength(l, p, at);
        p.Seam = at;
        p.Finalized = true;
        p.FX = len > 0 ? l.C[at].X + ((l.C[nx].X - l.C[at].X) * picked / len) : l.C[at].X;
        p.FY = len > 0 ? l.C[at].Y + ((l.C[nx].Y - l.C[at].Y) * picked / len) : l.C[at].Y;
    }

    private static double EdgeLength(Layer l, Perim p, int c)
    {
        int nx = c == p.End - 1 ? p.Start : c + 1;
        return Math.Sqrt(Sq(l.C[nx].X - l.C[c].X) + Sq(l.C[nx].Y - l.C[c].Y));
    }

    // ---------- 跨层对齐 ----------

    /// <summary>
    /// 跨层成串与样条：初始接缝按比较器稳定排序后依次作起点；向上、再向下逐层在 4·w 内找
    /// 不比该环初始接缝差太多的最近点或最佳点入串；另从串中按步长取起点重找、取最长；不少于 6 点的串按 z 做加权三次 B 样条拟合，
    /// 按转角在原点与拟合点之间插值后定稿。
    /// </summary>
    private static void Align(Instance inst, Context ctx, CancellationToken ct)
    {
        var seams = new List<(int Layer, int Cand)>();
        for (int li = 0; li < inst.Layers.Length; li++)
        {
            foreach (Perim p in inst.Layers[li].P)
            {
                seams.Add((li, p.Seam));
            }
        }

        // 稳定排序（原版 std::stable_sort）：归并排序保持等价元素的原次序。
        (int Layer, int Cand)[] sorted = [.. seams];
        MergeSort(sorted, (a, b) => ctx.BetterAcross(inst.Layers[a.Layer], a.Cand, inst.Layers[b.Layer], b.Cand));

        int gi = 0;
        while (gi < sorted.Length)
        {
            ct.ThrowIfCancellationRequested();
            (int li, int ci) = sorted[gi];
            gi++;
            Layer layer = inst.Layers[li];
            if (layer.P[layer.C[ci].Perim].Finalized)
            {
                continue;
            }

            List<(int Layer, int Cand)> str = FindString(inst, ctx, (li, ci));
            int step = 1 + (str.Count / 20);
            for (int a = 0; a < str.Count; a += step)
            {
                Layer sl = inst.Layers[str[a].Layer];
                int seam = sl.P[sl.C[str[a].Cand].Perim].Seam;
                List<(int Layer, int Cand)> alt = FindString(inst, ctx, (str[a].Layer, seam));
                if (alt.Count > str.Count)
                {
                    str = alt;
                }
            }

            if (str.Count < MinStringSeams)
            {
                continue;
            }

            Collections.StableSort.SortBy(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(str), e => e.Layer); // 层号互不相同
            gi--; // 当前起点可能因选了替代串而未定稿，再处理一次

            int n = str.Count;
            var zs = new double[n];
            var px = new double[n];
            var py = new double[n];
            var wt = new double[n];
            double total = 0;
            for (int i = 0; i < n; i++)
            {
                Layer sl = inst.Layers[str[i].Layer];
                Cand c = sl.C[str[i].Cand];
                double z = sl.ZNm / 1e6;
                double turn = 0;
                if (i > 0 && i < n - 1)
                {
                    (double X, double Y, double Z) a = Pos(inst, str[i - 1]);
                    (double X, double Y, double Z) b = Pos(inst, str[i + 1]);
                    turn = Angle3(c.X - a.X, c.Y - a.Y, z - a.Z, b.X - c.X, b.Y - c.Y, b.Z - z);
                }

                zs[i] = z;
                px[i] = c.X;
                py[i] = c.Y;
                wt[i] = 1.0 / (0.1 + AnglePenalty(c.Angle));
                double curl = turn > 2.0 * Math.Abs(c.Angle) ? -0.8 : 1.0;
                if (c.Rank > 0)
                {
                    curl = 1.0; // 增强点：不按卷曲减长，权重 +3
                    wt[i] += 3.0;
                }

                (double X, double Y, double Z) last = i == 0 ? (c.X, c.Y, z) : Pos(inst, str[i - 1]);
                total += curl * Math.Sqrt(Sq(last.X - c.X) + Sq(last.Y - c.Y) + Sq(last.Z - z));
            }

            if (ctx.Mode == SeamMode.Back)
            {
                total *= 0.3;
            }

            int segments = Math.Max(1, (int)(Math.Max(0.0, total) / MmPerSegment));
            var curve = BSplineFit.Fit(zs, px, py, wt, Math.Min(segments, n));
            for (int i = 0; i < n; i++)
            {
                Layer sl = inst.Layers[str[i].Layer];
                Cand c = sl.C[str[i].Cand];
                double t = Math.Min(1.0, Math.Pow(Math.Abs(c.Angle) / SharpAngle, 3.0));
                if (c.Rank > 0)
                {
                    t = Math.Max(0.4, t); // 增强点至少保留 0.4 的原位
                }

                (double fx, double fy) = curve.At(zs[i]);
                Perim p = sl.P[c.Perim];
                p.Seam = str[i].Cand;
                p.FX = (t * c.X) + ((1 - t) * fx);
                p.FY = (t * c.Y) + ((1 - t) * fy);
                p.Finalized = true;
            }
        }
    }

    private static (double X, double Y, double Z) Pos(Instance inst, (int Layer, int Cand) s)
    {
        Layer l = inst.Layers[s.Layer];
        return (l.C[s.Cand].X, l.C[s.Cand].Y, l.ZNm / 1e6);
    }

    private static double Angle3(double ax, double ay, double az, double bx, double by, double bz)
    {
        double na = Math.Sqrt((ax * ax) + (ay * ay) + (az * az));
        double nb = Math.Sqrt((bx * bx) + (by * by) + (bz * bz));
        double dot = ((ax * bx) + (ay * by) + (az * bz)) / (na * nb);
        return Math.Abs(Math.Acos(Math.Clamp(dot, -1.0, 1.0)));
    }

    /// <summary>
    /// 从起点向上、再向下找串〔Lix 3bd21e04 `GCode/SeamPlacer.cpp` find_seam_string〕，逐行照原版循环：
    /// 向上到顶（越过最后一层）时转向，从起点下一层接着找；向上中途找不到时转向后仍执行循环末尾的 <c>next_layer += step</c>，
    /// 故跳过起点正下方那一层（原版行为，照搬）；向下找不到即停。
    /// </summary>
    private static List<(int Layer, int Cand)> FindString(Instance inst, Context ctx, (int Layer, int Cand) start)
    {
        var str = new List<(int Layer, int Cand)> { start };
        Layer sl = inst.Layers[start.Layer];
        double maxDist = AlignDistFactor * sl.P[sl.C[start.Cand].Perim].Width;
        int layerIdx = start.Layer;
        int next = layerIdx + 1;
        int step = 1;
        (int Layer, int Cand) prev = start;
        while (next >= 0)
        {
            if (next >= inst.Layers.Length)
            {
                step = -1;
                prev = start;
                next = layerIdx - 1;
                if (next < 0)
                {
                    break;
                }
            }

            Cand pc = inst.Layers[prev.Layer].C[prev.Cand];
            int found = NextInLayer(inst.Layers[next], ctx, pc.X, pc.Y, maxDist);
            if (found >= 0)
            {
                str.Add((next, found));
                prev = (next, found);
            }
            else if (step == 1)
            {
                step = -1;
                prev = start;
                next = layerIdx - 1;
                if (next < 0)
                {
                    break;
                }
            }
            else
            {
                break;
            }

            next += step;
        }

        return str;
    }

    /// <summary>在一层中找下一个串点：半径内跳过已定稿的环，取最近点与最佳点，先试最近点、再试最佳点。</summary>
    private static int NextInLayer(Layer l, Context ctx, double x, double y, double maxDist)
    {
        List<int> near = l.Grid.Within(x, y, maxDist);
        if (near.Count == 0)
        {
            return -1;
        }

        int best = near[0];
        int nearest = near[0];
        foreach (int c in near)
        {
            if (l.P[l.C[c].Perim].Finalized)
            {
                continue;
            }

            if (ctx.Better(l, c, best) || l.P[l.C[best].Perim].Finalized)
            {
                best = c;
            }

            if (Dist2(l.C[c], x, y) < Dist2(l.C[nearest], x, y) || l.P[l.C[nearest].Perim].Finalized)
            {
                nearest = c;
            }
        }

        Perim np = l.P[l.C[nearest].Perim];
        if (np.Finalized)
        {
            return -1;
        }

        // 该环的初始接缝是增强中心点且在 3 倍半径内时直接取它。
        if (l.C[np.Seam].Central && Dist2(l.C[np.Seam], x, y) < Sq(3 * maxDist))
        {
            return np.Seam;
        }

        if (ctx.NotMuchWorse(l, nearest, np.Seam))
        {
            return nearest;
        }

        return ctx.NotMuchWorse(l, best, np.Seam) ? best : -1;
    }

    // ---------- 落点与内墙 ----------

    private static Dictionary<(int Slot, int Region), WallLoop[]> Finish(Instance inst, Context ctx, ParallelOptions po)
    {
        var perLayer = new List<((int Slot, int Region) Key, WallLoop[] Loops)>[inst.Layers.Length];
        Parallel.For(0, inst.Layers.Length, po, li =>
        {
            Layer l = inst.Layers[li];
            var perimOf = new Dictionary<(int Member, int Loop), Perim>();
            foreach (Perim p in l.P)
            {
                perimOf[(p.Member, p.Loop)] = p;
            }

            var list = new List<((int, int), WallLoop[])>();
            for (int m = 0; m < l.Members.Count; m++)
            {
                (int slot, int region, PolygonSet _, RegionWalls rw) = l.Members[m];
                ReadOnlySpan<WallLoop> loops = rw.Loops;
                var outLoops = new WallLoop[loops.Length];
                for (int k = 0; k < loops.Length; k++)
                {
                    WallLoop loop = loops[k];
                    (double sx, double sy, int sc) = loop.WallIndex == 1 && perimOf.TryGetValue((m, k), out Perim? own)
                        ? (SeamPos(l, own).X, SeamPos(l, own).Y, own.Seam)
                        : InnerSeam(l, ctx, loop, rw.Seam.Staggered);
                    outLoops[k] = Split(loop, ctx.Nx(sx), ctx.Ny(sy), sc < 0 ? double.NaN : l.C[sc].Unsupported);
                }

                list.Add(((slot, region), outLoops));
            }

            perLayer[li] = list;
        });

        var result = new Dictionary<(int Slot, int Region), WallLoop[]>();
        foreach (List<((int Slot, int Region) Key, WallLoop[] Loops)> list in perLayer)
        {
            foreach (((int Slot, int Region) key, WallLoop[] loops) in list)
            {
                result[key] = loops;
            }
        }

        return result;
    }

    private static (double X, double Y) SeamPos(Layer l, Perim p) => p.Finalized ? (p.FX, p.FY) : (l.C[p.Seam].X, l.C[p.Seam].Y);

    /// <summary>
    /// 内墙接缝：沿内墙环从首点起找同层最近的外墙候选，直到相邻两点落在同一外墙环；
    /// 取该环接缝投影到内墙环，外墙接缝在凹角时向角平分方向放大深度后再投影；错开时沿走向再前进深度（不小于线宽）。
    /// </summary>
    private static (double X, double Y, int Cand) InnerSeam(Layer l, Context ctx, WallLoop loop, bool staggered, Func<Perim, int>? pick = null)
    {
        ReadOnlySpan<Point2> ring = loop.Ring;
        if (l.C.Length == 0)
        {
            return (ctx.X(ring[loop.SeamIndex].X), ctx.Y(ring[loop.SeamIndex].Y), -1);
        }

        int closest = -1;
        int prevPerim = -1;
        for (int i = 0; i < ring.Length; i++)
        {
            closest = l.Grid.Nearest(ctx.X(ring[i].X), ctx.Y(ring[i].Y));
            if (l.C[closest].Perim == prevPerim)
            {
                break;
            }

            prevPerim = l.C[closest].Perim;
        }

        Perim p = l.P[l.C[closest].Perim];
        int seamIdx = pick is null ? p.Seam : pick(p);
        (double sx, double sy) = pick is null ? SeamPos(l, p) : (l.C[seamIdx].X, l.C[seamIdx].Y);
        Cand pt = l.C[seamIdx];
        (int edge, double fx, double fy) = Closest(ring, ctx, sx, sy);
        double depth = Math.Sqrt(Sq(sx - fx) + Sq(sy - fy));
        double beta = Math.Cos(pt.Angle / 2.0);
        if ((Sq(sx - pt.X) + Sq(sy - pt.Y)) < depth && pt.Angle < -AngleEpsilon)
        {
            int ip = seamIdx == p.Start ? p.End - 1 : seamIdx - 1;
            int inx = seamIdx == p.End - 1 ? p.Start : seamIdx + 1;
            (double ux, double uy) = Unit(pt.X - l.C[ip].X, pt.Y - l.C[ip].Y);
            (double vx, double vy) = Unit(pt.X - l.C[inx].X, pt.Y - l.C[inx].Y);
            depth = 1.4142 * depth / beta;
            (edge, fx, fy) = Closest(ring, ctx, pt.X + (depth * 0.5 * (ux + vx)), pt.Y + (depth * 0.5 * (uy + vy)));
        }
        else
        {
            depth = depth * beta / 1.4142;
        }

        if (staggered)
        {
            depth = Math.Max((loop.SegmentWidths is { } sw ? sw[edge] : loop.WidthNm) / 1e6, depth); // 原版取投影点所在路径的线宽（变线宽墙为该段线宽）
            int at = edge; // 当前点在边 at 上，下一顶点为 at + 1
            while (depth > 0)
            {
                int nv = (at + 1) % ring.Length;
                double bx = ctx.X(ring[nv].X), by = ctx.Y(ring[nv].Y);
                double dist = Math.Sqrt(Sq(bx - fx) + Sq(by - fy));
                if (dist > depth)
                {
                    fx += (bx - fx) * depth / dist;
                    fy += (by - fy) * depth / dist;
                }
                else
                {
                    fx = bx;
                    fy = by;
                    at = nv;
                }

                depth -= dist;
            }
        }

        return (fx, fy, seamIdx);
    }

    /// <summary>环上离 (x, y) 最近的点（mm）：返回所在边（从顶点 e 到 e + 1）与垂足；距离相等取先遇到的边。</summary>
    private static (int Edge, double X, double Y) Closest(ReadOnlySpan<Point2> ring, Context ctx, double x, double y)
    {
        int best = 0;
        double bd = double.PositiveInfinity, bx = 0, by = 0;
        for (int i = 0; i < ring.Length; i++)
        {
            Point2 a = ring[i], b = ring[(i + 1) % ring.Length];
            double ax = ctx.X(a.X), ay = ctx.Y(a.Y), dx = ctx.X(b.X) - ax, dy = ctx.Y(b.Y) - ay;
            double l2 = (dx * dx) + (dy * dy);
            double t = l2 > 0 ? Math.Clamp((((x - ax) * dx) + ((y - ay) * dy)) / l2, 0.0, 1.0) : 0.0;
            double qx = ax + (t * dx), qy = ay + (t * dy);
            double d = Sq(qx - x) + Sq(qy - y);
            if (d < bd)
            {
                bd = d;
                best = i;
                bx = qx;
                by = qy;
            }
        }

        return (best, bx, by);
    }

    /// <summary>在接缝点处拆环（原版 <c>split_at_vertex</c> / <c>split_at</c>）：1.5 µm 内有顶点即以该顶点为接缝，否则把环上最近点取整后插入；再求接缝间隙。悬垂段标记随插点复制到拆开的两段。</summary>
    private static WallLoop Split(WallLoop loop, double x, double y, double unsupportedMm)
    {
        ReadOnlySpan<Point2> ring = loop.Ring;
        int n = ring.Length;
        int seamIndex = -1;
        for (int i = 0; i < n; i++)
        {
            if (Sq(ring[i].X - x) + Sq(ring[i].Y - y) <= SnapNm * SnapNm)
            {
                seamIndex = i;
                break;
            }
        }

        Point2[] outRing;
        IReadOnlyList<bool>? flags = loop.OverhangSegments;
        IReadOnlyList<long>? widths = loop.SegmentWidths;
        Paths.PathArcs? arcs = loop.Arcs;
        if (seamIndex >= 0)
        {
            outRing = ring.ToArray();
        }
        else
        {
            // 原版外墙插点用 split_at(seam_point, prefer_non_overhang = true)：最近点优先取在非悬垂段上，环上没有非悬垂段才取全环最近点。
            int best = 0, bestN = -1;
            double bd = double.PositiveInfinity, bx = 0, by = 0, bdN = double.PositiveInfinity, bxN = 0, byN = 0;
            for (int i = 0; i < n; i++)
            {
                Point2 a = ring[i], b = ring[(i + 1) % n];
                double dx = b.X - a.X, dy = b.Y - a.Y;
                double l2 = (dx * dx) + (dy * dy);
                double t = l2 > 0 ? Math.Clamp((((x - a.X) * dx) + ((y - a.Y) * dy)) / l2, 0.0, 1.0) : 0.0;
                double qx = a.X + (t * dx), qy = a.Y + (t * dy);
                double d = Sq(qx - x) + Sq(qy - y);
                if (d < bd)
                {
                    bd = d;
                    best = i;
                    bx = qx;
                    by = qy;
                }

                if (flags is not null && !flags[i] && d < bdN)
                {
                    bdN = d;
                    bestN = i;
                    bxN = qx;
                    byN = qy;
                }
            }

            if (bestN >= 0)
            {
                best = bestN;
                bx = bxN;
                by = byN;
            }

            var q = new Point2(Round(bx), Round(by));
            if (q == ring[best])
            {
                seamIndex = best;
                outRing = ring.ToArray();
            }
            else if (q == ring[(best + 1) % n])
            {
                seamIndex = (best + 1) % n;
                outRing = ring.ToArray();
            }
            else
            {
                // 接缝落在圆弧链的边内时插入点改为圆上的点，链在此分成两段（照 Lix Polyline.cpp split_at）。
                arcs = arcs?.SplitAt(ring[best], ring[(best + 1) % n], ref q);
                outRing = new Point2[n + 1];
                ring[..(best + 1)].CopyTo(outRing);
                outRing[best + 1] = q;
                ring[(best + 1)..].CopyTo(outRing.AsSpan(best + 2));
                seamIndex = best + 1;
                if (flags is not null)
                {
                    var f = new bool[n + 1];
                    for (int i = 0; i <= best; i++)
                    {
                        f[i] = flags[i];
                    }

                    f[best + 1] = flags[best];
                    for (int i = best + 1; i < n; i++)
                    {
                        f[i + 1] = flags[i];
                    }

                    flags = f;
                }

                if (widths is not null)
                {
                    var w = new long[n + 1];
                    for (int i = 0; i <= best; i++)
                    {
                        w[i] = widths[i];
                    }

                    w[best + 1] = widths[best];
                    for (int i = best + 1; i < n; i++)
                    {
                        w[i + 1] = widths[i];
                    }

                    widths = w;
                }
            }
        }

        if (arcs is not null && outRing.Length == n)
        {
            // 接缝取在圆弧链的内部保留点：链在此切开，接缝点改为圆上的点（照 Lix Polyline.cpp split_at_index）。
            Point2 v = outRing[seamIndex];
            arcs = arcs.SplitAtVertex(ref v);
            outRing[seamIndex] = v;
        }

        if (seamIndex == loop.SeamIndex && outRing.Length == n && ReferenceEquals(arcs, loop.Arcs))
        {
            return double.IsNaN(unsupportedMm) ? loop : loop.WithSeamUnsupported(unsupportedMm);
        }

        int printEndIndex = SeamGap.PrintEnd(outRing, seamIndex, loop.SeamGapNm > 0 ? loop.SeamGapNm : 0, out Point2 printEnd);
        if (arcs is not null && printEndIndex >= 0)
        {
            arcs = arcs.ClipEnd(outRing[printEndIndex], outRing[(printEndIndex + 1) % outRing.Length], ref printEnd);
        }

        long gap = printEndIndex < 0 ? 0 : loop.SeamGapNm;
        return new WallLoop(outRing, seamIndex, loop.WidthNm, loop.WallIndex, loop.Kind, loop.Island, gap, printEndIndex, printEnd) { OverhangSegments = flags, SeamUnsupportedMm = unsupportedMm, SegmentWidths = widths, ThinWall = loop.ThinWall, Arcs = arcs, InsertedSeamVertex = outRing.Length == n + 1 ? seamIndex : -1, Defer = loop.Defer, DeferGroup = loop.DeferGroup }; // 悬空墙标记随环
    }

    // ---------- 工具 ----------

    private static double Sq(double v) => v * v;

    private static double Dist2(Cand c, double x, double y) => Sq(c.X - x) + Sq(c.Y - y);

    private static (double X, double Y) Unit(double x, double y)
    {
        double n = Math.Sqrt((x * x) + (y * y));
        return n > 0 ? (x / n, y / n) : (0, 0);
    }

    private static long Round(double v) => (long)Math.Floor(v + 0.5);

    private static void MergeSort<T>(T[] a, Func<T, T, bool> less)
    {
        if (a.Length < 2)
        {
            return;
        }

        var tmp = new T[a.Length];
        for (int width = 1; width < a.Length; width *= 2)
        {
            for (int lo = 0; lo < a.Length; lo += 2 * width)
            {
                int mid = Math.Min(lo + width, a.Length), hi = Math.Min(lo + (2 * width), a.Length);
                int i = lo, j = mid, k = lo;
                while (i < mid && j < hi)
                {
                    tmp[k++] = less(a[j], a[i]) ? a[j++] : a[i++];
                }

                while (i < mid)
                {
                    tmp[k++] = a[i++];
                }

                while (j < hi)
                {
                    tmp[k++] = a[j++];
                }
            }

            Array.Copy(tmp, a, a.Length);
        }
    }

    /// <summary>
    /// nearest 接缝〔Lix 3bd21e04 `GCode/SeamPlacer.cpp`〕：P7 输出一条墙环时，以当时的位置 P 在对应外墙环
    /// （外墙为自身；内墙为沿环找到的本层最近外墙环）的候选中按 nearest 比较器选点——罚分 = o + v + 1.0·P_α(α) + (1 − g(|c − P|))，
    /// g(d) = (exp(1/(0.005·d² + 1)) − 1)/(e − 1)；内墙再投影（可错开）；拆环插点后求接缝间隙。同一层只在一个线程上使用。
    /// </summary>
    internal sealed class NearestSeamer
    {
        private readonly Layer _layer;
        private readonly Context _ctx;
        private readonly int _member;
        private readonly bool _staggered;
        private readonly Dictionary<int, Perim> _own = [];

        internal NearestSeamer(Layer layer, Context ctx, int member, bool staggered)
        {
            _layer = layer;
            _ctx = ctx;
            _member = member;
            _staggered = staggered;
            foreach (Perim p in layer.P)
            {
                if (p.Member == member)
                {
                    _own[p.Loop] = p;
                }
            }
        }

        internal WallLoop Place(int loopIndex, WallLoop loop, Point2 cur)
        {
            double px = _ctx.X(cur.X), py = _ctx.Y(cur.Y);
            int Pick(Perim p)
            {
                int best = p.Start;
                for (int c = p.Start; c < p.End; c++)
                {
                    if (BetterNearest(_layer, c, best, px, py))
                    {
                        best = c;
                    }
                }

                return best;
            }

            int sc;
            double sx, sy;
            if (loop.WallIndex == 1 && _own.TryGetValue(loopIndex, out Perim? own))
            {
                sc = Pick(own);
                (sx, sy) = Pos(sc);
            }
            else
            {
                (sx, sy, sc) = InnerSeam(_layer, _ctx, loop, _staggered, Pick);
            }

            return Split(loop, _ctx.Nx(sx), _ctx.Ny(sy), sc < 0 ? double.NaN : _layer.C[sc].Unsupported);
        }

        private (double X, double Y) Pos(int c) => (_layer.C[c].X, _layer.C[c].Y);

        private static bool BetterNearest(Layer l, int a, int b, double px, double py)
        {
            ref Cand x = ref l.C[a];
            ref Cand y = ref l.C[b];
            if (x.Rank != y.Rank)
            {
                return x.Rank > y.Rank;
            }

            if (x.Overhang > 0 || y.Overhang > 0)
            {
                return x.Overhang < y.Overhang;
            }

            if (x.Embedded < -0.5 && y.Embedded > -0.5)
            {
                return true;
            }

            if (y.Embedded < -0.5 && x.Embedded > -0.5)
            {
                return false;
            }

            double pa = x.Overhang + x.Vis + (AngleImportanceNearest * AnglePenalty(x.Angle)) + (1.0 - Gauss(Math.Sqrt(Sq(x.X - px) + Sq(x.Y - py)), 0.005));
            double pb = y.Overhang + y.Vis + (AngleImportanceNearest * AnglePenalty(y.Angle)) + (1.0 - Gauss(Math.Sqrt(Sq(y.X - px) + Sq(y.Y - py)), 0.005));
            return pa < pb;
        }
    }

    // ---------- 数据 ----------

    internal struct Cand
    {
        public double X;
        public double Y;
        public double Angle;
        public double Vis;
        public double Overhang;
        public double Embedded;
        public double Unsupported;
        public int Perim;

        public sbyte Rank;

        public bool Central;
    }

    internal sealed class Perim(int member, int loop, int start, double width)
    {
        public int Member { get; } = member;

        public int Loop { get; } = loop;

        public int Start { get; } = start;

        public int End { get; set; }

        public double Width { get; } = width;

        public int Precise { get; set; } = -1;

        public int Seam { get; set; }

        public bool Finalized { get; set; }

        public double FX { get; set; }

        public double FY { get; set; }
    }

    internal sealed class Layer(long zNm, long heightNm, long topNm)
    {
        public long ZNm { get; set; } = zNm;

        public long HeightNm { get; set; } = heightNm;

        public long TopNm { get; } = topNm;

        public List<(int Slot, int Region, PolygonSet Shape, RegionWalls Walls)> Members { get; } = [];

        /// <summary>各成员工作单元的（底，顶），与 <see cref="Members"/> 同序。</summary>
        public List<(long BottomNm, long TopNm)> Spans { get; } = [];

        public Cand[] C { get; set; } = [];

        public Perim[] P { get; set; } = [];

        public PointGrid Grid { get; set; } = new([]);

        public List<PreciseSeam.Strong> Strong { get; } = [];

        public List<PreciseSeam.Weak> Weak { get; } = [];

        public bool Precise { get; set; }
    }

    private sealed record Instance(int Obj, int Inst, Layer[] Layers);

    /// <summary>比较器；增强中心点（aligned 系）与增强 / 阻断类型在最前，由接缝涂色与精确接缝辅助体置位，否则恒为中性。</summary>
    internal sealed class Context(SeamMode mode, long ox, long oy)
    {
        public SeamMode Mode { get; } = mode;

        public double X(long nm) => (nm - ox) / 1e6;

        public double Y(long nm) => (nm - oy) / 1e6;

        public double Nx(double mm) => (mm * 1e6) + ox;

        public double Ny(double mm) => (mm * 1e6) + oy;

        /// <summary>原版罚分全按单精度：悬垂、可见度、转角都是 float 字段，转角罚分按 float 的 exp 求；平局时按候选次序取。</summary>
        private static float Penalty(in Cand c) => (float)c.Overhang + (float)c.Vis + ((float)AngleImportance * AnglePenaltyF((float)c.Angle));

        public bool Better(Layer l, int a, int b) => BetterAcross(l, a, l, b);

        public bool BetterAcross(Layer la, int a, Layer lb, int b)
        {
            ref Cand x = ref la.C[a];
            ref Cand y = ref lb.C[b];
            if (Mode is SeamMode.Aligned or SeamMode.AlignedBack && x.Central != y.Central)
            {
                return x.Central;
            }

            if (x.Rank != y.Rank)
            {
                return x.Rank > y.Rank;
            }

            if (x.Overhang > 0 || y.Overhang > 0)
            {
                return x.Overhang < y.Overhang;
            }

            if (x.Embedded < -0.5 && y.Embedded > -0.5)
            {
                return true;
            }

            if (y.Embedded < -0.5 && x.Embedded > -0.5)
            {
                return false;
            }

            if (Mode == SeamMode.Back && x.Y != y.Y)
            {
                return x.Y > y.Y;
            }

            return Penalty(x) < Penalty(y);
        }

        public bool NotMuchWorse(Layer l, int a, int b)
        {
            ref Cand x = ref l.C[a];
            ref Cand y = ref l.C[b];
            if (Mode is SeamMode.Aligned or SeamMode.AlignedBack && x.Central != y.Central)
            {
                return x.Central;
            }

            if (x.Rank != 0)
            {
                return x.Rank > 0; // 增强点总不算差、阻断点总算差
            }

            if (x.Rank != y.Rank)
            {
                return x.Rank > y.Rank;
            }

            if ((x.Overhang > 0 || y.Overhang > 0) && Math.Abs(x.Overhang - y.Overhang) > 0.1 * l.P[x.Perim].Width)
            {
                return x.Overhang < y.Overhang;
            }

            if (x.Embedded < -0.5 && y.Embedded > -0.5)
            {
                return true;
            }

            if (y.Embedded < -0.5 && x.Embedded > -0.5)
            {
                return false;
            }

            if (Mode == SeamMode.Random)
            {
                return true;
            }

            if (Mode == SeamMode.Back)
            {
                return x.Y + (ScoreTolerance * 5.0) > y.Y;
            }

            float pa = Penalty(x), pb = Penalty(y);
            return pa <= pb || pa - pb < (float)ScoreTolerance;
        }
    }

    /// <summary>实例网格的可见度，按实例求；只差平移的实例共用一次（原版按物体求一次、各实例共用）。局部原点取该实例可打印零件网格包围盒的最小角（nm）。</summary>
    private sealed class VisibilityCache(PreparedScene scene)
    {
        private readonly Lock _gate = new();
        private readonly List<(MeshKey Key, Lazy<SeamVisibility> Vis)> _built = [];

        public (long Ox, long Oy, Lazy<SeamVisibility>? Vis) For(int obj, int inst, bool wanted, bool alignedBack, CancellationToken ct)
        {
            // 可打印零件在前、负体积在后（原版先并正体积、再接负体积，负体积三角形从 negative_volumes_start_index 起）。
            var parts = new List<PreparedPart>();
            var negatives = new List<PreparedPart>();
            foreach (PreparedPart p in scene.Parts)
            {
                if (p.ObjectIndex.Value == obj && p.InstanceIndex.Value == inst)
                {
                    if (p.Kind == ScenePartKind.Printable)
                    {
                        parts.Add(p);
                    }
                    else if (p.Kind == ScenePartKind.NegativeVolume)
                    {
                        negatives.Add(p);
                    }
                }
            }

            if (parts.Count == 0)
            {
                return (0, 0, null);
            }

            // 原版遮挡网格在物体居中坐标系（减去 m_center_offset，即包围盒 XY 中心），float 网格的取整随坐标系变，
            // 采样落在哪个三角形、掠射光线是否命中都跟着变，故取同一原点。
            Point2 origin = SlicePlan.ObjectFrameOrigin(scene, obj, inst);
            long ox = origin.X, oy = origin.Y;

            if (!wanted)
            {
                return (ox, oy, null);
            }

            var key = new MeshKey(parts, parts.Count, negatives, ox, oy, alignedBack, SourceChain.TryCreate(scene, parts, negatives, ox, oy));
            Lazy<SeamVisibility>? lazy = null;
            lock (_gate)
            {
                foreach ((MeshKey k, Lazy<SeamVisibility> v) in _built)
                {
                    if (k.SameShape(key))
                    {
                        lazy = v;
                        break;
                    }
                }

                if (lazy is null)
                {
                    lazy = new Lazy<SeamVisibility>(() => key.Build(ct), LazyThreadSafetyMode.ExecutionAndPublication);
                    _built.Add((key, lazy));
                }
            }

            return (ox, oy, lazy);
        }
    }

    /// <summary>
    /// 网格形状键：零件网格（含负体积）逐顶点减去局部原点（只平移 x、y；z 为绝对高度）后相同、三角形下标相同，
    /// 且源网格链的有无与内容相同（简化在源空间做，准备后网格相同不代表简化输入相同），即共用可见度。
    /// </summary>
    private sealed class MeshKey(List<PreparedPart> printable, int printableCount, List<PreparedPart> negatives, long ox, long oy, bool alignedBack, SourceChain? chain)
    {
        private readonly SourceChain? _chain = chain;
        private readonly List<PreparedPart> _parts = [.. printable, .. negatives];
        private readonly int _printable = printableCount;
        private readonly long _ox = ox, _oy = oy;
        private readonly bool _alignedBack = alignedBack;

        public bool SameShape(MeshKey o)
        {
            if (o._alignedBack != _alignedBack || o._parts.Count != _parts.Count || o._printable != _printable || !SourceChain.Same(_chain, o._chain))
            {
                return false;
            }

            for (int i = 0; i < _parts.Count; i++)
            {
                Point3[] a = _parts[i].Mesh.Vertices, b = o._parts[i].Mesh.Vertices;
                int[] ta = _parts[i].Mesh.Triangles, tb = o._parts[i].Mesh.Triangles;
                if (a.Length != b.Length || !ta.AsSpan().SequenceEqual(tb))
                {
                    return false;
                }

                for (int v = 0; v < a.Length; v++)
                {
                    if (a[v].X - _ox != b[v].X - o._ox || a[v].Y - _oy != b[v].Y - o._oy || a[v].Z != b[v].Z)
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        public SeamVisibility Build(CancellationToken ct)
        {
            // 正体积、负体积各自简化到 16000 三角形后合并，负体积三角形在后。
            // 有源网格链时照原版在体积坐标（单精度）简化、合并后再换到物体居中坐标。
            // 链数组拷贝后再用：不超过目标面数时简化原样返回，下面的变换会原地改写，而缓存比对要用链的源坐标。
            (double[] px, int[] pt) = _chain is null ? Collect(0, _printable) : ([.. _chain.Px], [.. _chain.Pt]);
            (double[] nx, int[] nt) = _chain is null ? Collect(_printable, _parts.Count) : ([.. _chain.Nx], [.. _chain.Nt]);
            (px, pt) = ShortEdgeCollapse.Collapse(px, pt, DecimationTarget, ct);
            (nx, nt) = ShortEdgeCollapse.Collapse(nx, nt, DecimationTarget, ct);
            if (_chain is not null)
            {
                SourceChain.Transform(_chain.Obj, px, pt);
                SourceChain.Transform(_chain.Obj, nx, nt);
            }

            int baseIndex = px.Length / 3;
            var tri = new int[pt.Length + nt.Length];
            pt.CopyTo(tri, 0);
            for (int i = 0; i < nt.Length; i++)
            {
                tri[pt.Length + i] = nt[i] + baseIndex;
            }

            return SeamVisibility.Build([.. px, .. nx], tri, pt.Length / 3, _alignedBack, ct);
        }

        private (double[] Xyz, int[] Triangles) Collect(int from, int to)
        {
            var xyz = new List<double>();
            var tri = new List<int>();
            for (int pi = from; pi < to; pi++)
            {
                PreparedPart p = _parts[pi];
                int baseIndex = xyz.Count / 3;
                foreach (Point3 v in p.Mesh.Vertices)
                {
                    xyz.Add((v.X - _ox) / 1e6);
                    xyz.Add((v.Y - _oy) / 1e6);
                    xyz.Add(v.Z / 1e6); // z 不平移：网格 Z = ZBase + 层 Z，查询点按此换算（PlaceInstance）
                }

                foreach (int t in p.Mesh.Triangles)
                {
                    tri.Add(baseIndex + t);
                }
            }

            return ([.. xyz], [.. tri]);
        }
    }

    /// <summary>
    /// 原版遮挡网格的单精度变换链：源顶点（float）经体积矩阵（double 运算后存 float）、
    /// 正 / 负体积各自简化，再经物体矩阵（实例矩阵去掉 XY 平移、减去 nm 量化的原始包围盒中心）存 float。镜像矩阵交换三角形前两个下标。
    /// 只用于 3MF、单层组件、整网格、mm 单位的零件，且换算后的包围盒与内部网格一致（差 ≤ 1 µm）；否则为 null，回到 nm 网格路径。
    /// </summary>
    private sealed class SourceChain
    {
        private SourceChain(double[] px, int[] pt, double[] nx, int[] nt, Affine34 obj)
        {
            Px = px;
            Pt = pt;
            Nx = nx;
            Nt = nt;
            Obj = obj;
        }

        public double[] Px { get; }

        public int[] Pt { get; }

        public double[] Nx { get; }

        public int[] Nt { get; }

        public Affine34 Obj { get; }

        /// <summary>两条链都没有，或顶点、三角形与物体矩阵逐位相同。</summary>
        public static bool Same(SourceChain? a, SourceChain? b) =>
            a is null || b is null
                ? a is null && b is null
                : a.Obj == b.Obj && a.Px.AsSpan().SequenceEqual(b.Px) && a.Pt.AsSpan().SequenceEqual(b.Pt)
                    && a.Nx.AsSpan().SequenceEqual(b.Nx) && a.Nt.AsSpan().SequenceEqual(b.Nt);

        public static SourceChain? TryCreate(PreparedScene scene, List<PreparedPart> parts, List<PreparedPart> negatives, long ox, long oy)
        {
            if (scene.PartSources is not { } sources)
            {
                return null;
            }

            Affine34? instance = null;
            var px = new List<double>();
            var pt = new List<int>();
            var nx = new List<double>();
            var nt = new List<int>();
            double bx0 = double.MaxValue, by0 = double.MaxValue, bx1 = double.MinValue, by1 = double.MinValue;
            for (int k = 0; k < parts.Count + negatives.Count; k++)
            {
                PreparedPart pp = k < parts.Count ? parts[k] : negatives[k - parts.Count];
                if (!sources.TryGetValue((pp.ObjectIndex.Value, pp.InstanceIndex.Value, pp.PartIndex.Value), out (Mdl.Part Part, Mdl.Instance Instance) src))
                {
                    return null;
                }

                Mdl.MeshSource m = src.Part.Mesh;
                AffineRaw[] chain = src.Part.ComponentChain();
                if (!m.TranslationInMm || m.NmPerUnit != 1_000_000 || !src.Part.Subset.IsAll || chain.Length != 1)
                {
                    return null;
                }

                Affine34 inst = src.Instance.Transform.ToColumnForm();
                instance ??= inst;
                if (inst != instance.Value)
                {
                    return null;
                }

                Affine34 vol = chain[0].ToColumnForm();
                Affine34 raw = NoOffset(inst).Then(vol);
                List<double> xyz = k < parts.Count ? px : nx;
                List<int> tri = k < parts.Count ? pt : nt;
                int baseIndex = xyz.Count / 3;
                double[] c = m.Coordinates;
                for (int v = 0; v < c.Length; v += 3)
                {
                    float x = (float)c[v], y = (float)c[v + 1], z = (float)c[v + 2];
                    (double wx, double wy, double wz) = vol.Apply(x, y, z);
                    xyz.Add((float)wx);
                    xyz.Add((float)wy);
                    xyz.Add((float)wz);
                    if (k < parts.Count)
                    {
                        // 原始包围盒：实例矩阵（无平移）· 体积矩阵，double 施加于 float 源顶点。
                        (double rx, double ry, _) = raw.Apply(x, y, z);
                        bx0 = Math.Min(bx0, rx);
                        by0 = Math.Min(by0, ry);
                        bx1 = Math.Max(bx1, rx);
                        by1 = Math.Max(by1, ry);
                    }
                }

                // 原版 3MF 导入时有向体积为负的网格翻转三角形（交换第 2、3 个下标），
                // 体积矩阵行列式为负时再交换第 1、2 个下标（its_transform fix_left_handed）。
                int[] t = m.Triangles;
                var src32 = new float[c.Length];
                for (int v = 0; v < c.Length; v++)
                {
                    src32[v] = (float)c[v];
                }

                bool flip = MeshSplit.Volume(src32, t) < 0;
                bool swap = Det(vol) < 0;
                for (int i = 0; i < t.Length; i += 3)
                {
                    int i0 = t[i], i1 = flip ? t[i + 2] : t[i + 1], i2 = flip ? t[i + 1] : t[i + 2];
                    tri.Add(baseIndex + (swap ? i1 : i0));
                    tri.Add(baseIndex + (swap ? i0 : i1));
                    tri.Add(baseIndex + i2);
                }
            }

            if (instance is null || pt.Count == 0)
            {
                return null;
            }

            // m_center_offset = Point::new_scale(包围盒中心)：coord_t 截断；trafo_centered 前置平移 −unscale(中心)。
            double cx = (long)(((bx0 + bx1) / 2) / 0.000001) * 0.000001;
            double cy = (long)(((by0 + by1) / 2) / 0.000001) * 0.000001;
            Affine34 obj = NoOffset(instance.Value) with { A03 = -cx, A13 = -cy };

            // 与内部网格（nm，减去局部原点）比对包围盒；对不上（收缩补偿、其他放置差异）就不用本链。
            double[] check = [.. px];
            Transform(obj, check, null);
            double mx0 = double.MaxValue, my0 = double.MaxValue, mz0 = double.MaxValue, mx1 = double.MinValue, my1 = double.MinValue, mz1 = double.MinValue;
            for (int v = 0; v < check.Length; v += 3)
            {
                mx0 = Math.Min(mx0, check[v]);
                my0 = Math.Min(my0, check[v + 1]);
                mz0 = Math.Min(mz0, check[v + 2]);
                mx1 = Math.Max(mx1, check[v]);
                my1 = Math.Max(my1, check[v + 1]);
                mz1 = Math.Max(mz1, check[v + 2]);
            }

            BoundingBox3 box = BoundingBox3.Empty;
            foreach (PreparedPart pp in parts)
            {
                BoundingBox3 b = pp.Mesh.Bounds();
                box = box.Include(b.Min).Include(b.Max);
            }

            const double tol = 0.001;
            if (Math.Abs(mx0 - ((box.Min.X - ox) / 1e6)) > tol || Math.Abs(mx1 - ((box.Max.X - ox) / 1e6)) > tol
                || Math.Abs(my0 - ((box.Min.Y - oy) / 1e6)) > tol || Math.Abs(my1 - ((box.Max.Y - oy) / 1e6)) > tol
                || Math.Abs(mz0 - (box.Min.Z / 1e6)) > tol || Math.Abs(mz1 - (box.Max.Z / 1e6)) > tol)
            {
                return null;
            }

            return new SourceChain([.. px], [.. pt], [.. nx], [.. nt], obj);
        }

        /// <summary>原地施加物体矩阵（double 运算后存 float）；镜像时交换三角形前两个下标。</summary>
        public static void Transform(Affine34 a, double[] xyz, int[]? tri)
        {
            for (int v = 0; v < xyz.Length; v += 3)
            {
                (double x, double y, double z) = a.Apply(xyz[v], xyz[v + 1], xyz[v + 2]);
                xyz[v] = (float)x;
                xyz[v + 1] = (float)y;
                xyz[v + 2] = (float)z;
            }

            if (tri is not null && Det(a) < 0)
            {
                for (int i = 0; i < tri.Length; i += 3)
                {
                    (tri[i], tri[i + 1]) = (tri[i + 1], tri[i]);
                }
            }
        }

        private static Affine34 NoOffset(Affine34 a) => a with { A03 = 0, A13 = 0 };

        private static double Det(Affine34 a) =>
            (a.A00 * ((a.A11 * a.A22) - (a.A12 * a.A21))) - (a.A01 * ((a.A10 * a.A22) - (a.A12 * a.A20))) + (a.A02 * ((a.A10 * a.A21) - (a.A11 * a.A20)));
    }

    /// <summary>候选点的平面网格索引：半径查询按候选下标升序返回（严格小于半径）；最近点距离相等取下标小者。</summary>
    internal sealed class PointGrid
    {
        private const double Cell = 2.0; // mm
        private readonly Dictionary<(long, long), List<int>> _cells = [];
        private readonly Cand[] _c;
        private readonly long _minX, _minY, _maxX, _maxY;

        public PointGrid(Cand[] c)
        {
            _c = c;
            _minX = _minY = long.MaxValue;
            _maxX = _maxY = long.MinValue;
            for (int i = 0; i < c.Length; i++)
            {
                (long gx, long gy) = CellOf(c[i].X, c[i].Y);
                if (!_cells.TryGetValue((gx, gy), out List<int>? list))
                {
                    list = [];
                    _cells[(gx, gy)] = list;
                }

                list.Add(i);
                _minX = Math.Min(_minX, gx);
                _minY = Math.Min(_minY, gy);
                _maxX = Math.Max(_maxX, gx);
                _maxY = Math.Max(_maxY, gy);
            }
        }

        private static (long, long) CellOf(double x, double y) => ((long)Math.Floor(x / Cell), (long)Math.Floor(y / Cell));

        public List<int> Within(double x, double y, double r)
        {
            var result = new List<int>();
            (long x0, long y0) = CellOf(x - r, y - r);
            (long x1, long y1) = CellOf(x + r, y + r);
            for (long gx = Math.Max(x0, _minX); gx <= Math.Min(x1, _maxX); gx++)
            {
                for (long gy = Math.Max(y0, _minY); gy <= Math.Min(y1, _maxY); gy++)
                {
                    if (_cells.TryGetValue((gx, gy), out List<int>? list))
                    {
                        foreach (int i in list)
                        {
                            if (Dist2(_c[i], x, y) < r * r)
                            {
                                result.Add(i);
                            }
                        }
                    }
                }
            }

            Collections.StableSort.Sort(result);
            return result;
        }

        public int Nearest(double x, double y)
        {
            int best = -1;
            double bd = double.PositiveInfinity;
            (long cx, long cy) = CellOf(x, y);
            long maxRing = Math.Max(Math.Max(Math.Abs(cx - _minX), Math.Abs(cx - _maxX)), Math.Max(Math.Abs(cy - _minY), Math.Abs(cy - _maxY)));
            for (long ring = 0; ring <= maxRing; ring++)
            {
                for (long gx = cx - ring; gx <= cx + ring; gx++)
                {
                    for (long gy = cy - ring; gy <= cy + ring; gy++)
                    {
                        if (Math.Max(Math.Abs(gx - cx), Math.Abs(gy - cy)) != ring || !_cells.TryGetValue((gx, gy), out List<int>? list))
                        {
                            continue;
                        }

                        foreach (int i in list)
                        {
                            double d = Dist2(_c[i], x, y);
                            if (d < bd || (d == bd && i < best))
                            {
                                bd = d;
                                best = i;
                            }
                        }
                    }
                }

                // 已找到且下一圈的最近可能距离不小于当前最优即停。
                if (best >= 0 && Sq(ring * Cell) > bd)
                {
                    break;
                }
            }

            return best;
        }
    }
}
