using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Config;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Support;

/// <summary>
/// 经典树支撑（tree_slim / tree_strong）的整盘装配〔Lix：TreeSupport.cpp <c>TreeSupport::generate</c>〕：逐物体逐复用组做悬垂检测（与有机树同一 <see cref="OverhangDetection"/>）
/// → 接触点 → 同步层高 → 向下生长 → 平滑 → 成形 → 出线（参照实例坐标），扣外部障碍（硬件安全偏离，同有机树 / 普通支撑；本物体照原版不扣）
/// 与对外部障碍的不重叠断言后，平移到组内各实例，再记下两个实例的支撑 / 筏压叠的第一处（与有机树同一 <see cref="OrganicSupport.Place"/>）。
/// </summary>
internal static class ClassicSupport
{
    private const long CollisionResolutionNm = 200_000;

    /// <summary>
    /// 一个物体的设置（<see cref="SupportConfig.BuildClassic"/>）。<see cref="SupportLineWidthValue"/> 为 <c>support_line_width</c> 的原始数值（平滑的加墙判据，原版按数读）。
    /// <see cref="BottomFullySupported"/> 为原版 bottom_is_fully_supported（首层以上的底面记 stBottom）。
    /// </summary>
    internal sealed record ObjectSettings(
        OverhangDetectionSettings Detection,
        CommonSupportParameters Common,
        ClassicTreeParameters Tree,
        ClassicDrawSettings Draw,
        ClassicPathSettings Paths,
        double SupportLineWidthValue,
        long BrimObjectGapNm,
        BrimZoneMode Brim,
        int SupportFilament,
        int InterfaceFilament)
    {
        public bool BottomFullySupported { get; init; }

        /// <summary>网格对齐层高（独立层高且开塔）的参数；null 为同步层高或自由层高。</summary>
        public ClassicGridSettings? Grid { get; init; }

        /// <summary>自由层高（独立层高且无塔）的最小 / 最大层高（mm）；null 为同步层高或网格对齐。</summary>
        public (double MinLayerHeight, double MaxLayerHeight)? Free { get; init; }

        public bool Independent => Grid is not null || Free is not null;

        /// <summary>筏规划；无筏为 null。有筏时 P2 只放同步层高、两层以上的筏。</summary>
        public Slicing.RaftPlan? Raft { get; init; }

        public long RaftGapStepNm { get; init; }

        public FilamentId? BaseFilament => SupportFilament > 0 ? FilamentId.FromConfigExtruder(SupportFilament) : null;

        public FilamentId? InterfaceFilamentId => InterfaceFilament > 0 ? FilamentId.FromConfigExtruder(InterfaceFilament) : null;

        public long AssertXyNm(bool firstLayer)
        {
            long d = Math.Min(Common.XyDistanceNm, (long)Math.Floor(Tree.TopZDistance * 1e6));
            if (firstLayer)
            {
                d = Math.Min(d, Common.FirstLayerGapNm);
            }

            return Math.Max(0, d - CollisionResolutionNm);
        }
    }

    /// <summary>一个复用组的结果：参照实例坐标的支撑层与 Clipper1 回退统计。</summary>
    internal sealed record GroupResult(SupportReuseGroup Group, List<SupportLayer> Layers, List<KernelFallback> Fallbacks);

    internal sealed record PlateResult(SupportPlan Plan, List<GroupResult> Groups);

    internal static PlateResult BuildPlate(
        SliceStageOutput p3, ReadOnlySpan<UnitSlot<SliceUnitResult>> p4, NormalSupport.Upstream up, Func<ObjectIndex, ObjectSettings?> settingsFor, ModelVolumeEnvironment env,
        Point2[] bed, ParallelOptions parallel)
    {
        ArgumentNullException.ThrowIfNull(p3);
        ArgumentNullException.ThrowIfNull(up);
        ArgumentNullException.ThrowIfNull(settingsFor);
        ArgumentNullException.ThrowIfNull(env);
        ArgumentNullException.ThrowIfNull(bed);
        ArgumentNullException.ThrowIfNull(parallel);
        var objects = new SortedSet<int>();
        LayerPlan plan = p3.Plan.Layers;
        for (int r = 0; r < plan.GroupCount; r++)
        {
            objects.Add(plan.GroupKey(new RegionGroupId(r)).ObjectIndex.Value);
        }

        var groups = new List<GroupResult>();
        var footprints = new Dictionary<(int Obj, int Inst), List<(SupportLayer Layer, PolygonSet Foot)>>();
        var instances = new List<InstanceSupport>();
        foreach (int ov in objects)
        {
            var obj = new ObjectIndex(ov);
            if (settingsFor(obj) is not ObjectSettings os)
            {
                continue;
            }

            foreach (SupportReuseGroup group in ModelVolumeAssembly.ReuseGroups(p3, obj))
            {
                if (BuildGroup(p3, p4, up, group, os, env, bed, parallel) is not GroupResult gr)
                {
                    continue;
                }

                groups.Add(gr);
                OrganicSupport.AddCopies(group, gr.Layers, OrganicSupport.PathFootprints(gr.Layers, parallel), instances, footprints);
            }
        }

        return new PlateResult(OrganicSupport.Place(instances, footprints, parallel.CancellationToken), groups);
    }

    /// <summary>一个复用组（参照实例坐标）。参照实例没有层或没有悬垂时 null。</summary>
    internal static GroupResult? BuildGroup(
        SliceStageOutput p3, ReadOnlySpan<UnitSlot<SliceUnitResult>> p4, NormalSupport.Upstream up, SupportReuseGroup group, ObjectSettings os, ModelVolumeEnvironment env,
        Point2[] bed, ParallelOptions parallel)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(os);
        CancellationToken ct = parallel.CancellationToken;
        // 原版在物体坐标（原点为物体中心）里生成与出线：有原版居中坐标系时取其整数平移与 ±m_size / 2 的物体包围盒（接触格点按此盒铺），
        // 否则取参照实例的锚点 P_I 与实例包围盒。
        // 检测、生长、成形、外部障碍与出线整段在物体坐标里做（SupportObjectFrame），出口平移回任务坐标：
        // 向零截断与 Clipper 取整不具平移不变性，接触点去重格（pt / (r + 1) 整除）与节点表的散列次序（MSVC STL）也依赖坐标原点。
        (Point2 origin, BoundingBox2 objectBox) = NormalSupport.OriginalFrame(p3.Plan.Scene, group.ObjectIndex.Value, group.Reference.Value, env.Objects[group.ObjectIndex].Instances[group.Reference.Value].Bounds);
        OverhangResult overhangs = SupportStage.DetectOverhangs(p3, p4, group.ObjectIndex, group.Reference, os.Detection, parallel, up, origin);
        if ((overhangs.Layers.Count == 0 && os.Raft is null)
            || SupportStage.InstanceSlices(p3, p4, group.ObjectIndex, group.Reference, ct) is not (LayerSet grid, PolygonSet[] slices))
        {
            return null;
        }

        // 有筏：树照常在物体层上生成（物体层已抬升），支撑层号在前接筏层与间隙层（原版 m_raft_layers，含间隙层）；
        // 筏层与间隙层在出线后按 generate_toolpaths 的筏段补上。只筏（原版 detect_overhangs 提前返回）时没有树。
        int lo = 0;
        LayerSet raftGrid = grid;
        if (os.Raft is { } raftPlan)
        {
            (raftGrid, lo) = OrganicRaft.Grid(raftPlan, grid, os.RaftGapStepNm, classic: true);
        }

        var toObj = new Point2(-origin.X, -origin.Y);
        var objSlices = new PolygonSet[slices.Length];
        for (int i = 0; i < slices.Length; i++)
        {
            objSlices[i] = Shift(slices[i], toObj);
        }

        var clipper1 = new Geo.Region.Clipper.Clipper1Channel();
        int n = grid.Count;

        // 只筏（原版 detect_overhangs 在支撑关时提前返回）：没有树，只出筏层。
        List<ClassicDrawLayer> drawn = [];
        if (overhangs.Layers.Count > 0 && (os.Raft is null || os.Detection.SupportEnabled))
        {
            var treeLayers = new ClassicTreeLayer[n];
            var heightsMm = new double[n];
            var printZMm = new double[n];
            // 物体层的 print_z 与层厚照原版在 double 里求〔Lix 3bd21e04 Slicing.cpp generate_object_layers：层顶逐层 += 层厚；
            // PrintObjectSlice.cpp：层厚 = hi − lo，print_z = hi + object_print_z_min〕：树的 dist_mm_to_top 逐层累加层厚、半径随之，
            // 取 nm 网格的精确值时与原版差末位，经避让与合并逐层放大。出线的 Z 与层厚仍取网格。可变层高时层厚取网格值（原版为曲线插值）。
            double zMin = grid[0].BottomNm / 1e6;
            double objTop = 0;
            for (int i = 0; i < n; i++)
            {
                double below = objTop;
                objTop += grid[i].ThicknessNm / 1e6;
                heightsMm[i] = objTop - below;
                printZMm[i] = objTop + zMin;
            }

            for (int i = 0; i < n; i++)
            {
                LayerSpec l = grid[i];
                var typed = new List<TypedOverhang>();
                if (i < overhangs.Layers.Count)
                {
                    typed.AddRange(overhangs.Layers[i].Typed);
                }

                PolygonSet extrudable = i < overhangs.Extrudable.Count ? overhangs.Extrudable[i] : objSlices[i];
                treeLayers[i] = new ClassicTreeLayer(objSlices[i], extrudable, typed, printZMm[i] - heightsMm[i], printZMm[i], heightsMm[i]);
            }

            ClassicTreeParameters p = os.Tree;
            var data = new ClassicTreeData(objSlices, heightsMm, p.BranchAngleDeg, p.XyDistance, clipper1, ct);
            ClassicContacts contacts = ClassicContactPoints.Generate(p, data, treeLayers, objectBox, [], clipper1, parallel);
            ClassicLayerHeight[] heights = os.Grid is { } g
                ? ClassicContactPoints.GridAlignedLayerHeights(treeLayers, contacts.Nodes, g)
                : os.Free is { } f
                    ? ClassicContactPoints.FreeLayerHeights(treeLayers, contacts.Nodes, f.MinLayerHeight, f.MaxLayerHeight)
                    : ClassicContactPoints.SyncedLayerHeights(treeLayers);
            List<ClassicNode>[] nodes = ClassicTreeGrowth.Redistribute(contacts.Nodes, heights, p.TopZDistance);
            ClassicTreeGrowth.DropNodes(p, data, nodes, heights, clipper1, parallel);
            ClassicTreeGrowth.SmoothNodes(nodes, os.SupportLineWidthValue);

            // 2. 成形。尖尾来自检测（已在物体坐标），其余物体层数据与床形由任务坐标平移（原版床形平移到物体首实例坐标，同一物理位置）。
            ClassicObjectLayer[] objectLayers = ObjectLayers(p3, p4, up, group, grid, slices, overhangs, os, ct);
            for (int i = 0; i < objectLayers.Length; i++)
            {
                ClassicObjectLayer ol = objectLayers[i];
                var regions = new List<ClassicRegionBridge>(ol.Regions.Count);
                foreach (ClassicRegionBridge rb in ol.Regions)
                {
                    regions.Add(rb with { BottomBridge = Shift(rb.BottomBridge, toObj) });
                }

                objectLayers[i] = ol with
                {
                    Lslices = objSlices[i], TopRings = Shift(ol.TopRings, toObj), BottomRings = Shift(ol.BottomRings, toObj), Regions = regions,
                };
            }

            Point2[] objBed = new Point2[bed.Length];
            for (int i = 0; i < bed.Length; i++)
            {
                objBed[i] = Shift(bed[i], toObj);
            }

            ClassicDrawSettings draw = os.Draw with { MachineBorder = PolygonSet.Create([Polygon.CreateLight(objBed, [])]) };
            drawn = ClassicTreeDraw.Draw(draw, data, nodes, heights, objectLayers, contacts.AvgNodePerLayer, contacts.NodesAngle, clipper1, parallel);
        }

        // 3. 外部障碍、断言与出线（物体坐标；出线原点为物体原点 (0, 0)）。
        SupportVolumeLayers volumes = SupportObjectFrame.ToObject(SupportStage.SliceVolumes(p3.Plan, group.ObjectIndex, group.Reference, ct), origin);
        CommonSupportParameters c = os.Common;
        long assertXy = os.AssertXyNm(false);
        var vs = new ModelVolumeSettings(0, 0, Math.Max(c.XyDistanceNm, assertXy), assertXy, c.TopGapLayers, c.BottomGapLayers, 0, 0, Math.Max(0, os.Paths.Common.ResolutionNm),
            RestsOnModel: !os.Tree.OnBuildPlateOnly, TipRadii: [0]);
        ObstacleField field = ModelVolumeAssembly.Obstacles(p3, p4, group, grid, vs, env, ModelVolumeAssembly.SupportsAvoidOtherInstances, ct).InFrame(origin);
        if (os.Raft is not null)
        {
            // 有筏的物体不计他实例的 brim 估计区：筏外形扣估计区会把筏削掉而物体悬空；实际 brim 由 BrimStage 让开支撑首层、PB 复查。
            field = field.WithoutBrimZones();
        }

        var v = new ModelVolumes(objSlices, volumes.Blockers, field, vs, ct);
        ClassicPathSettings ps = os.Paths with { Common = os.Paths.Common with { LineOrigin = default } };

        var output = new SupportLayer?[drawn.Count];
        var pool = new GeoWorkspacePool();
        Parallel.For(0, drawn.Count, parallel, k =>
        {
            // 同步层高照物体层的 Z 与层厚；网格对齐时取规划值（物体层顶上的片与物体层顶同值），安全扣除与断言取片的 Z 区间相交的各物体层。
            long z, thickness;
            if (!os.Independent)
            {
                z = grid[drawn[k].ObjLayer].TopNm;
                thickness = grid[drawn[k].ObjLayer].ThicknessNm;
            }
            else
            {
                z = TreeGeometry.RoundNm(drawn[k].PrintZ / 0.000001);
                thickness = TreeGeometry.RoundNm(drawn[k].Height / 0.000001);
            }

            int[] spanned = os.Independent ? ObjectLayersOf(grid, z, thickness) : [drawn[k].ObjLayer];
            ClassicDrawLayer dl = Clean(drawn[k], External(v, spanned), ct);
            if (dl.Groups.Count == 0)
            {
                return;
            }

            List<SupportArea> areas = Areas(dl, os);
            // 首层：同步 / 网格整层档为物体层号 0；自由层高与网格细分档时多片可落在同一物体层号上，按片顶为首层顶判，
            // 层号取规划序号 + 1（0 只表示首层，同普通支撑自由层高）。
            bool sharedObjLayers = os.Free is not null || os.Grid is { Step: > 1 };
            bool firstLayer = sharedObjLayers ? z == grid[0].TopNm : dl.ObjLayer == 0;
            int layerIndex = (!sharedObjLayers ? dl.ObjLayer : firstLayer ? 0 : k + 1) + lo;
            if (Violates(areas, firstLayer, v, spanned))
            {
                // 不变式（失败为 70）：成形已减碰撞、本步已扣外部障碍。
                throw new InvalidOperationException(FormattableString.Invariant(
                    $"classic tree support overlaps an external obstacle at layer {layerIndex + 1} (S-SUP-001 6; D-SUP-004 T3c)"));
            }

            GeoWorkspace ws = pool.Rent();
            try
            {
                // 有筏时没有落床的首层（原版 layer_id 从 m_raft_layers 起）：不出首层裙边流、首层流与落床基体。
                List<SupportPathUnit> units = ClassicTreePaths.Layer(dl, k + lo, ps, os.BaseFilament, os.InterfaceFilamentId, ws, ct);
                output[k] = units.Count == 0 ? null : new SupportLayer(layerIndex, z, thickness, areas) { Units = units };
            }
            finally
            {
                pool.Return(ws);
            }
        });

        var layers = new List<SupportLayer>(output.Length + lo);
        if (os.Raft is { } r)
        {
            // 筏外形取物体层 0 与最低树层（原版 support layer m_raft_layers 即 layer_heights[0]，取扣外部障碍之前的成形结果），再扣物体层 0 的外部障碍。
            ClassicDrawLayer? lowest = drawn.Count > 0 ? drawn[0] : null;
            layers.AddRange(ClassicTreePaths.RaftLayers(raftGrid, r, lo, objSlices[0], lowest, ps, os.Draw.FirstLayerExpansion, External(v, [0]), os.BaseFilament, os.InterfaceFilamentId, null, ct));
        }

        foreach (SupportLayer? l in output)
        {
            if (l is not null)
            {
                layers.Add(l);
            }
        }

        layers = SupportObjectFrame.ToTask(layers, origin);
        var fallbacks = new List<KernelFallback>();
        foreach ((int layer, string operation, int count) in clipper1.Summary())
        {
            fallbacks.Add(new KernelFallback(layer, operation, count));
        }

        return new GroupResult(group, layers, fallbacks);
    }

    /// <summary>
    /// 硬件安全偏离（只许多拦，同有机树 / 普通支撑）：与 <paramref name="body"/>（外部障碍——床外、停靠区、塔上界；
    /// <see cref="ModelVolumeAssembly.SupportsAvoidOtherInstances"/> 为真时另含他物体 / 他实例 ⊕ xy 与其 brim 估计）
    /// 相交的区域组减去它；原版经典树不避让这些。本物体照原版不扣（底盖、跨层片可压在本物体上）。
    /// 不相交的组原样保留。减后一组可分成数块（各块保留组的类型与标记），空块去掉。
    /// </summary>
    private static ClassicDrawLayer Clean(ClassicDrawLayer layer, PolygonSet body, CancellationToken ct)
    {
        if (body.Count == 0)
        {
            return layer;
        }

        var cleaned = new ClassicDrawLayer { PrintZ = layer.PrintZ, Height = layer.Height, ObjLayer = layer.ObjLayer, Lslices = layer.Lslices, Lightning = layer.Lightning };
        foreach (ClassicAreaGroup g in layer.Groups)
        {
            ct.ThrowIfCancellationRequested();
            PolygonSet area = g.Area.ToSet();
            if (ClassicGeo.IntersectEx(area, body).Count == 0)
            {
                cleaned.Groups.Add(g);
                continue;
            }

            PolygonSet rest = ClassicGeo.DifferenceEx(area, body);
            for (int i = 0; i < rest.Count; i++)
            {
                cleaned.Groups.Add(new ClassicAreaGroup(new ClassicArea(rest[i]), g.Type, g.DistToTop)
                {
                    InterfaceId = g.InterfaceId,
                    InterfaceAsBase = g.InterfaceAsBase,
                    NeedInfill = g.NeedInfill,
                    NeedExtraWall = g.NeedExtraWall,
                });
            }
        }

        return cleaned;
    }

    /// <summary>支撑层的区域（按用途；P7 的耗材解析、跨实例检查等用）：基体与过渡用基体耗材，其余用界面耗材；顶盖作基体用时为过渡，底盖同理。</summary>
    private static List<SupportArea> Areas(ClassicDrawLayer layer, ObjectSettings os)
    {
        var byUse = new SortedDictionary<SupportAreaUse, List<Polygon>>();
        foreach (ClassicAreaGroup g in layer.Groups)
        {
            SupportAreaUse use = g.Type switch
            {
                ClassicAreaType.Roof => g.InterfaceAsBase ? SupportAreaUse.Transition : SupportAreaUse.Interface,
                ClassicAreaType.Floor => g.InterfaceAsBase ? SupportAreaUse.Transition : SupportAreaUse.BottomContact,
                ClassicAreaType.Roof1stLayer => SupportAreaUse.Transition,
                _ => SupportAreaUse.Base,
            };
            if (!byUse.TryGetValue(use, out List<Polygon>? list))
            {
                list = [];
                byUse[use] = list;
            }

            list.Add(g.Area.ToPolygon());
        }

        var areas = new List<SupportArea>(byUse.Count);
        foreach (KeyValuePair<SupportAreaUse, List<Polygon>> kv in byUse)
        {
            FilamentId? f = kv.Key is SupportAreaUse.Base or SupportAreaUse.Transition ? os.BaseFilament : os.InterfaceFilamentId;
            areas.Add(new SupportArea(kv.Key, PolygonSet.Create(kv.Value), f));
        }

        return areas;
    }

    /// <summary>不重叠断言（经典树只对外部障碍，本物体照原版不断言）：各用途区域与外部障碍按 5 µm 容差不重叠（与普通支撑同一 <see cref="SupportCommon.LayerOverlaps"/>）。</summary>
    private static bool Violates(List<SupportArea> areas, bool first, ModelVolumes v, int[] ks)
    {
        var a = new SupportCommon.LayerAreas();
        foreach (SupportArea s in areas)
        {
            a.Set(s.Use, s.Region);
        }

        PolygonSet body = External(v, ks);
        return SupportCommon.LayerOverlaps(a, first, body, () => body, body, null, null, OrganicSupportSettings.OverlapToleranceNm);
    }

    private static Point2 Shift(Point2 p, Point2 d) => new(p.X + d.X, p.Y + d.Y);

    private static Point2[] Shift(ReadOnlySpan<Point2> pts, Point2 d)
    {
        var r = new Point2[pts.Length];
        for (int i = 0; i < r.Length; i++)
        {
            r[i] = Shift(pts[i], d);
        }

        return r;
    }

    private static List<Point2[]> Shift(List<Point2[]> rings, Point2 d)
    {
        var r = new List<Point2[]>(rings.Count);
        foreach (Point2[] ring in rings)
        {
            r.Add(Shift(ring, d));
        }

        return r;
    }

    /// <summary>平移（规范形式与次序在平移下不变）。</summary>
    private static Polygon Shift(Polygon p, Point2 d)
    {
        var holes = new Point2[p.HoleCount][];
        for (int h = 0; h < holes.Length; h++)
        {
            holes[h] = Shift(p.Hole(h), d);
        }

        return Polygon.CreateTrusted(Shift(p.Outer, d), holes);
    }

    private static PolygonSet Shift(PolygonSet s, Point2 d)
    {
        if (s.Count == 0)
        {
            return s;
        }

        var ps = new Polygon[s.Count];
        for (int i = 0; i < ps.Length; i++)
        {
            ps[i] = Shift(s[i], d);
        }

        return PolygonSet.Create(ps);
    }

    private static PolygonSet External(ModelVolumes v, int[] ks)
    {
        if (ks.Length == 1)
        {
            return v.ExternalObstacle(ks[0]);
        }

        var parts = new List<PolygonSet>(ks.Length);
        foreach (int k in ks)
        {
            parts.Add(v.ExternalObstacle(k));
        }

        return new SupportGeo(null, CancellationToken.None).Union(parts);
    }

    private static int[] ObjectLayersOf(LayerSet grid, long z, long thickness)
    {
        var ks = new List<int>();
        for (int k = 0; k < grid.Count; k++)
        {
            LayerSpec spec = grid[k];
            if (spec.TopNm > z - thickness && spec.BottomNm < z)
            {
                ks.Add(k);
            }
        }

        return [.. ks];
    }

    /// <summary>界面壳：本实例层顶 <paramref name="topNm"/> 的同区域截面（象脚之后的口径）。</summary>
    private static Dictionary<Infill.PrintingRegionId, PolygonSet> SameRegionAt(Infill.InfillGeometry geo, LayerPlan plan, RegionGroupId first, long topNm, ReadOnlySpan<UnitSlot<SliceUnitResult>> p4)
    {
        var rs = new List<LayerRegion>();
        foreach (int s in plan.SameInstanceSlotsAtZ(first, topNm))
        {
            rs.AddRange((p4[s].Value ?? throw new InvalidOperationException("P4 slot missing")).Regions);
        }

        return Infill.PrintingRegions.SlicesAt(geo, rs);
    }

    /// <summary>
    /// 成形用的物体层：lslices、尖尾、各区域切片中 stTop / stBottom 的环（区域序）、厚桥修剪的区域输入（桥接层高 = 厚桥线径、底桥填充面）。
    /// stTop / stBottom 取区域切片的类型，不看壳层数（原版 prepare_fill_surfaces 只改 fill_surfaces 的类型）；stBottom 为第 0 层整片，或原版 bottom_is_fully_supported 时首层以上的底面。
    /// </summary>
    private static ClassicObjectLayer[] ObjectLayers(
        SliceStageOutput p3, ReadOnlySpan<UnitSlot<SliceUnitResult>> p4, NormalSupport.Upstream up, SupportReuseGroup group, LayerSet grid, PolygonSet[] slices,
        OverhangResult overhangs, ObjectSettings os, CancellationToken ct)
    {
        LayerPlan plan = p3.Plan.Layers;
        RegionGroupId? first = null;
        for (int r = 0; r < plan.GroupCount && first is null; r++)
        {
            var g = new RegionGroupId(r);
            RegionGroupKey key = plan.GroupKey(g);
            if (key.ObjectIndex == group.ObjectIndex && key.Instance == group.Reference && plan.LayerSet(g).Count > 0)
            {
                first = g;
            }
        }

        bool bridges = !os.Draw.ZeroGapTop && os.Draw.ThickBridges;
        var result = new ClassicObjectLayer[grid.Count];
        var pool = new GeoWorkspacePool();
        for (int i = 0; i < grid.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var tops = new List<Point2[]>();
            var bottoms = new List<Point2[]>();
            var regions = new List<ClassicRegionBridge>();
            GeoWorkspace ws = pool.Rent();
            try
            {
                var geo = new Infill.InfillGeometry(ws, ct);
                PolygonSet upper = i + 1 < grid.Count ? slices[i + 1] : PolygonSet.Empty;
                PolygonSet lower = i > 0 ? slices[i - 1] : PolygonSet.Empty;
                Dictionary<Infill.PrintingRegionId, PolygonSet>? upperSame = null, lowerSame = null;

                foreach (int slot in plan.SameInstanceSlotsAtZ(first!.Value, grid[i].TopNm)) // 细网格（各头独立层高）上合层跳过的细层没有区域切片〔Lix 3bd21e04 PrintObjectSlice.cpp 清空〕
                {
                    SliceUnitResult unit = p4[slot].Value ?? throw new InvalidOperationException("P4 slot missing");
                    Infill.InfillUnitResult fillUnit = up.P6[slot].Value ?? throw new InvalidOperationException("P6 slot missing");
                    LayerSet set = plan.LayerSet(plan.UnitOfSlot(slot).Group);
                    for (int r = 0; r < unit.Regions.Length; r++)
                    {
                        LayerRegion lr = unit.Regions[r];
                        Infill.InfillParameters ip = Infill.InfillConfig.Read(up.Infill(lr.Descriptor.Config), lr.Descriptor, set.Count, set[0].ThicknessNm, set);
                        if (ip.ClassifyByRegion && i > 0)
                        {
                            // 界面壳〔照 OrcaSlicer 2.5.2 Support/TreeSupport.cpp：区域 stTop ∪ stBottom〕：逐打印区域（墙组成员按成员截面与参数）的顶面与托底；
                            // 悬空底面照下面的条件（原版 stBottomBridge 不计）。螺旋时表面分类按全部区域之并，走原写法。
                            upperSame ??= i + 1 < grid.Count ? SameRegionAt(geo, plan, first!.Value, grid[i + 1].TopNm, p4) : null;
                            lowerSame ??= SameRegionAt(geo, plan, first!.Value, grid[i - 1].TopNm, p4);
                            (List<PolygonSet> rt, List<PolygonSet> rs) = Infill.Ironing.SupportContactsByRegion(geo, lr, ip,
                                cfg => Infill.InfillConfig.Read(up.Infill(cfg), lr.Descriptor, set.Count, set[0].ThicknessNm, set), _ => true, upperSame, lower, lowerSame);
                            foreach (PolygonSet t in rt)
                            {
                                tops.AddRange(Infill.InfillGeometry.Rings(t));
                            }

                            foreach (PolygonSet b in rs)
                            {
                                bottoms.AddRange(Infill.InfillGeometry.Rings(b));
                            }

                            if (os.BottomFullySupported)
                            {
                                bottoms.AddRange(Infill.InfillGeometry.Rings(Infill.Ironing.BottomSlices(geo, lr.XyCompensated, ip, upper, lower, i > 0)));
                            }
                        }
                        else
                        {
                            tops.AddRange(Infill.InfillGeometry.Rings(Infill.Ironing.TopSlices(geo, lr.XyCompensated, ip, upper, lower, i > 0)));
                            if (i == 0 || os.BottomFullySupported)
                            {
                                bottoms.AddRange(Infill.InfillGeometry.Rings(Infill.Ironing.BottomSlices(geo, lr.XyCompensated, ip, upper, lower, i > 0)));
                            }
                        }

                        if (bridges)
                        {
                            var bottomBridge = new List<PolygonSet>();
                            if (r < fillUnit.Regions.Length)
                            {
                                foreach (Infill.FillArea fa in fillUnit.Regions[r].Areas)
                                {
                                    if (fa.Role == ExtrusionRole.Bridge)
                                    {
                                        bottomBridge.Add(fa.Area);
                                    }
                                }
                            }

                            regions.Add(new ClassicRegionBridge(ip.ThickBridgeWidthNm * 1e-6, ClassicGeo.UnionEx([.. bottomBridge])));
                        }
                    }
                }
            }
            finally
            {
                pool.Return(ws);
            }

            PolygonSet tails = i < overhangs.SharpTails.Count ? overhangs.SharpTails[i] : PolygonSet.Empty;
            result[i] = new ClassicObjectLayer(grid[i].TopNm * 1e-6, grid[i].ThicknessNm * 1e-6, slices[i], tails, tops, bottoms, regions);
        }

        return result;
    }
}
