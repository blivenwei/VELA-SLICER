using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Config;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.Slicing.Paint;
using SlicerNet.Core.Support;

namespace SlicerNet.Core.Walls.Fuzzy;

/// <summary>
/// P5 的绒毛皮阶段级输入（<see cref="WallStage"/> 执行时建一次，各单元共用，线程安全）：筏层数、原版物体坐标系原点、绒毛涂色分割。
/// 涂色分割按实例在第一个用到它的单元里求（惰性），只有物体带 <c>paint_fuzzy_skin</c> 涂色、且该层区域的绒毛类型不是 <c>disabled_fuzzy</c> 时才会用到。
/// </summary>
internal sealed class FuzzyStageInput
{
    private readonly PreparedScene? scene;
    private readonly SliceStageOutput? p3;
    private readonly IReadOnlyList<UnitSlot<SliceUnitResult>> regions;
    private readonly Func<RegionConfigRef, ConfigView> viewFor;
    private readonly int maxParallel;
    private readonly CancellationToken ct;
    private readonly ConcurrentDictionary<(int Obj, int Inst), Point2> origins = new();
    private readonly ConcurrentDictionary<(int Obj, int Inst), Lazy<PolygonSet[]?>> paint = new();

    public FuzzyStageInput(PreparedScene? scene, SliceStageOutput? p3, IReadOnlyList<UnitSlot<SliceUnitResult>> regions, Func<RegionConfigRef, ConfigView> viewFor, int maxParallel, CancellationToken ct)
    {
        this.scene = scene;
        this.p3 = p3;
        this.regions = regions;
        this.viewFor = viewFor;
        this.maxParallel = maxParallel;
        this.ct = ct;
    }

    public int RaftLayers(int obj) => p3?.Rafts is { } rafts && rafts.TryGetValue(obj, out RaftPlan? r) ? r.Layers : 0;

    /// <summary>组的筏抬高量（nm）：本引擎层的切片高度含抬高，原版 <c>slice_z</c> 为物体坐标（不含筏）。</summary>
    public long LiftNm(RegionGroupId group) => p3 is not null && group.Value < p3.Plan.Groups.Count ? p3.Plan.Groups[group.Value].LiftNm : 0;

    public Point2 FrameOrigin(int obj, int inst) => origins.GetOrAdd((obj, inst), key => scene is null ? default : Slicing.SlicePlan.ObjectFrameOrigin(scene, key.Obj, key.Inst));

    /// <summary>实例在组层 <paramref name="layer"/> 的绒毛涂色区；没有涂色或该层为空时为 null。</summary>
    public PolygonSet? PaintMask(int obj, int inst, int layer)
    {
        if (scene?.OtherPaintSources is null || p3 is null)
        {
            return null;
        }

        PolygonSet[]? masks = paint.GetOrAdd((obj, inst), key => new Lazy<PolygonSet[]?>(() => Segment(key.Obj, key.Inst), LazyThreadSafetyMode.ExecutionAndPublication)).Value;
        return masks is not null && layer >= 0 && layer < masks.Length && masks[layer].Count > 0 ? masks[layer] : null;
    }

    /// <summary>
    /// 照原版 <c>fuzzy_skin_segmentation_by_painting</c> 求涂色分割：状态数 2（未涂 / 绒毛）；
    /// 裁切宽度 = 物体各区域外墙线宽的最大值（只给外墙加绒毛，故把涂色深度限在外墙宽度内）；互锁深度 0；不算顶底层。
    /// 输入为本实例各组同层全部区域补偿前的区域（原版在多色分割之后、尺寸补偿之前取各区域切片）；
    /// 侧面分割、宽度裁切与合并与多色涂色共用（<see cref="PaintSides"/>、<see cref="PaintCut"/>）。
    /// 返回按组层的绒毛涂色区；物体没有绒毛涂色三角形时为 null。同一实例各组层序不同时判不支持（同多色涂色）。
    /// </summary>
    private PolygonSet[]? Segment(int obj, int inst)
    {
        SlicePlan plan = p3!.Plan;
        var groups = new List<GroupPlan>();
        foreach (GroupPlan g in plan.Groups)
        {
            if (g.Key.ObjectIndex.Value == obj && g.Key.Instance.Value == inst)
            {
                groups.Add(g);
            }
        }

        if (groups.Count == 0)
        {
            return null;
        }

        var members = new List<int>();
        foreach (GroupPlan g in groups)
        {
            members.AddRange(g.Printable);
        }

        StableSort.Sort(members);
        var triangles = new List<PaintTriangle>();
        foreach (int j in members)
        {
            PreparedPart p = scene!.Parts[j];
            if (scene.OtherPaintSources!.TryGetValue((p.ObjectIndex.Value, p.InstanceIndex.Value, p.PartIndex.Value), out (Mdl.Part Part, Mdl.Instance Instance) src))
            {
                triangles.AddRange(PaintFrame.Triangles(src.Part, src.Instance, scene.TaskOffset, "paint_fuzzy_skin"));
            }
        }

        if (triangles.Count == 0)
        {
            return null;
        }

        GroupPlan g0 = groups[0];
        int n = g0.Layers.Count;
        for (int k = 1; k < groups.Count; k++)
        {
            if (groups[k].Layers.Count != n)
            {
                throw new PipelineFailureException("fuzzy skin painting with per-head layer heights is not supported");
            }

            for (int i = 0; i < n; i++)
            {
                if (groups[k].Layers[i].TopNm != g0.Layers[i].TopNm || groups[k].Layers[i].BottomNm != g0.Layers[i].BottomNm)
                {
                    throw new PipelineFailureException("fuzzy skin painting with per-head layer heights is not supported");
                }
            }
        }

        // 各层输入与外墙最大线宽（原版 printing_region 的 flow(frExternalPerimeter).width()，单精度取最大）。
        var sliceZ = new long[n];
        var inputs = new PolygonSet[n];
        float maxWidthMm = 0f;
        var seen = new HashSet<(int Config, int Head)>();
        for (int i = 0; i < n; i++)
        {
            ct.ThrowIfCancellationRequested();
            sliceZ[i] = g0.ZBase + g0.Layers[i].SliceZNm;
            var sets = new List<PolygonSet>();
            foreach (GroupPlan g in groups)
            {
                SliceUnitResult? unit = regions[plan.Layers.Slot(new RegionGroupId(g.Id), i)].Value;
                if (unit is null)
                {
                    continue;
                }

                foreach (LayerRegion r in unit.Regions)
                {
                    sets.Add(r.Uncompensated);
                    int head = r.Descriptor.ToolOf(FilamentRole.OuterWall).Value;
                    maxWidthMm = MaxWidth(maxWidthMm, seen, r.Descriptor.Config, head);
                    foreach (FillPart f in r.FillParts)
                    {
                        maxWidthMm = MaxWidth(maxWidthMm, seen, f.Config, head);
                    }
                }
            }

            inputs[i] = AdjacentLayerUnion.UnionOf(sets, null, ct);
        }

        PaintSideLayer[] side = PaintSides.Compute(sliceZ, inputs, triangles, 2, maxParallel, ct, out int _, FrameOrigin(obj, inst));
        float maxWidthNm = (float)((double)maxWidthMm / FuzzySkin.ScalingFactor);
        if (maxWidthNm > 0f)
        {
            PaintCut.CutToWidth(side, maxWidthNm, 0f, maxParallel, ct);
        }

        PolygonSet[]?[] merged = PaintCut.Merge(side, null, 2, maxParallel, ct);
        var masks = new PolygonSet[n];
        for (int i = 0; i < n; i++)
        {
            masks[i] = merged[i] is { } m && m.Length > 1 ? m[1] : PolygonSet.Empty;
        }

        return masks;
    }

    private float MaxWidth(float current, HashSet<(int Config, int Head)> seen, RegionConfigRef config, int head)
    {
        if (!seen.Add((config.Index, head)))
        {
            return current;
        }

        ConfigRead<long> w = viewFor(config).GetLengthOrPercentNm(WallConfig.OuterWallLineWidth, head);
        float mm = w.IsOk ? (float)(w.Value * FuzzySkin.ScalingFactor) : 0f;
        return Math.Max(current, mm);
    }
}

/// <summary>P5 一个区域的绒毛皮上下文：读各成员的绒毛设置、并入涂色区、调用 <see cref="FuzzySkin.GroupRegionByFuzzify"/>。</summary>
internal static class FuzzyWalls
{
    private const float OpeningNm = 500f;

    /// <summary>
    /// 求本区域本层的绒毛皮上下文；本层没有任何墙要加绒毛时返回 null（不做任何绒毛工作：未开绒毛皮的作业不多读几何、不多算）。
    /// <para>
    /// 参与归组的区域（原版 <c>compatible_regions</c>，同一墙组内的各 LayerRegion，按区域号）：墙组成员（<see cref="LayerRegion.FillParts"/>，各按其表项），
    /// 没有成员时为区域本身（领头表项、补偿后区域）。有绒毛涂色时照原版 <c>apply_fuzzy_skin_segmentation</c>
    /// 把每个成员切成"涂色外"（成员面 − 涂色区，再按 5ε 开运算）与"涂色内"（成员面 ∩ 涂色区，表项改为 <c>fuzzy_skin = all</c>，原为 <c>disabled_fuzzy</c> 时不改；
    /// 改后与原表项相同即"不切自己"）；涂色内的各块排在全部成员之后（原版新建的涂色区域号在后）。
    /// 与原版的差别：原版多块并入同一区域时另做 10ε 闭运算（<c>needs_merge</c>），这里同配置的块在归组时合并、按 ClipperSafetyOffset 外扩求并，不做该闭运算；
    /// 原版在尺寸补偿之前切分，这里切的是补偿后的成员面（涂色区按补偿前的切片求），只在开尺寸补偿或象脚补偿的层上有差别。
    /// </para>
    /// <para>
    /// 随机源：原版 <c>random_value()</c> 的种子取自 <c>std::random_device</c>（每次运行不同、按线程取数，原版本身不可复现）；这里按（物体、实例、层、区域序号）
    /// 定种子，每区域一个引擎、按墙环次序连续取数，输出可复现且与线程无关。波纹不取随机数。
    /// </para>
    /// </summary>
    public static FuzzyPerimeterContext? Context(
        LayerRegion region,
        int regionIndex,
        in WallParameters p,
        Func<RegionConfigRef, ConfigView> viewFor,
        FuzzyStageInput? input,
        Func<PolygonSet> lowerUnion)
    {
        RegionDescriptor d = region.Descriptor;
        var members = new List<(FuzzySkinRegionSettings Settings, PolygonSet Area)>(Math.Max(1, region.FillParts.Count));
        var cache = new Dictionary<int, FuzzySkinRegionSettings>();
        bool anyActive = false;
        bool anyEnabled = false;
        if (region.FillParts.Count == 0)
        {
            Add(d.Config, region.Compensated);
        }
        else
        {
            foreach (FillPart f in region.FillParts)
            {
                Add(f.Config, f.Area);
            }
        }

        if (!anyEnabled)
        {
            return null; // 全部 disabled_fuzzy：涂色也不起作用
        }

        if (region.FillParts.Count > 0)
        {
            CompensateMembers(members, region.Compensated, d.Compensation);
        }

        PolygonSet? mask = input?.PaintMask(d.ObjectIndex.Value, d.Instance.Value, d.Layer.Index);
        if (!anyActive && mask is null)
        {
            return null; // 全部 none 且本层没有涂色
        }

        var inputs = new List<FuzzyRegionInput>(members.Count + 1);
        if (mask is null)
        {
            foreach ((FuzzySkinRegionSettings s, PolygonSet area) in members)
            {
                inputs.Add(new FuzzyRegionInput(s, FuzzyGeometry.ToList(area)));
            }
        }
        else
        {
            BoundingBox2 maskBox = Box(mask);
            var painted = new List<FuzzyRegionInput>();
            foreach ((FuzzySkinRegionSettings s, PolygonSet area0) in members)
            {
                PolygonSet area = area0;
                // 原版涂色区改 All 不再规整，靠配置下限（点距 ≥ 0.01）挡住 0；本引擎读入时不拒，故照原版 PrintObject.cpp 的规整保持 none，免得零点距死循环。
                bool degenerate = s.PointDistanceMm < 0.01 || s.ThicknessMm < 0.001;
                FuzzySkinRegionSettings ps = s with { Type = s.Type == FuzzySkinType.DisabledFuzzy || degenerate ? s.Type : FuzzySkinType.All };
                if (area.Count > 0 && ps.Type != s.Type && Overlap(Box(area), maskBox))
                {
                    PolygonSet stolen = ClassicGeo.IntersectEx(area, mask);
                    if (stolen.Count > 0)
                    {
                        painted.Add(new FuzzyRegionInput(ps, FuzzyGeometry.ToList(stolen)));
                    }

                    area = ClassicGeo.DifferenceEx(area, mask);
                    if (area.Count > 0)
                    {
                        area = ClassicGeo.Offset2Ex(area, -OpeningNm, OpeningNm);
                    }
                }

                if (area.Count > 0)
                {
                    inputs.Add(new FuzzyRegionInput(s, FuzzyGeometry.ToList(area)));
                }
            }

            inputs.AddRange(painted);
        }

        if (inputs.Count == 0)
        {
            return null;
        }

        int obj = d.ObjectIndex.Value, inst = d.Instance.Value;
        var ctx = new FuzzyPerimeterContext
        {
            LayerId = p.LayerId, // 物体层号（多头按区域合层时取细网格层号）+ 筏层数
            SliceZ = (d.Layer.SliceZNm - (input?.LiftNm(d.Group) ?? 0)) * FuzzySkin.ScalingFactor,
            LayerHeight = p.LayerHeightNm * FuzzySkin.ScalingFactor,
            ExtPerimeterScaledWidth = p.OuterWidthNm,
            LowerSlices = d.Layer.Index > 0 ? FuzzyGeometry.ToList(lowerUnion()) : null, // 原版物体首层（筏上亦然）没有下层
            Geometry = FuzzyGeometry.Instance,
            Random = new FuzzyRandom(Seed(obj, inst, d.Layer.Index, regionIndex)),
            FrameOrigin = input?.FrameOrigin(obj, inst) ?? default,
        };
        FuzzySkin.GroupRegionByFuzzify(ctx, inputs);
        return ctx.HasFuzzySkin || ctx.HasFuzzyHole ? ctx : null;

        void Add(RegionConfigRef config, PolygonSet area)
        {
            if (!cache.TryGetValue(config.Index, out FuzzySkinRegionSettings s))
            {
                s = WallConfig.ReadFuzzy(viewFor(config), d);
                cache.Add(config.Index, s);
            }

            anyEnabled |= s.Type != FuzzySkinType.DisabledFuzzy;
            anyActive |= s.Type != FuzzySkinType.DisabledFuzzy && s.Type != FuzzySkinType.None;
            members.Add((s, area));
        }
    }

    /// <summary>
    /// 墙组成员面（补偿前）转到补偿后的空间，墙线走的是补偿后区域。照原版多区域层的尺寸补偿：
    /// 有正向补偿时各成员 <c>offset_ex(max_growth) ∩ 补偿后面</c>，按成员序减去已分给前面成员的部分（前者优先）；否则各成员 ∩ 补偿后面（收缩与象脚）。
    /// 补偿后面取本墙组的 <see cref="LayerRegion.Compensated"/>，代替原版整层增长或修剪后的合并面。没有任何补偿时不改。
    /// </summary>
    private static void CompensateMembers(List<(FuzzySkinRegionSettings Settings, PolygonSet Area)> members, PolygonSet compensated, CompensationRecord c)
    {
        long maxGrowth = Math.Max(c.XyContourNm, c.XyHoleNm);
        long minGrowth = Math.Min(c.XyContourNm, c.XyHoleNm);
        if (maxGrowth <= 0 && minGrowth >= 0 && c.ElephantFootNm <= 0)
        {
            return;
        }

        var processed = new List<PolygonSet>();
        for (int i = 0; i < members.Count; i++)
        {
            PolygonSet area = members[i].Area;
            area = maxGrowth > 0 ? ClassicGeo.IntersectEx(ClassicGeo.OffsetEx(area, maxGrowth), compensated) : ClassicGeo.IntersectEx(area, compensated);
            if (maxGrowth > 0 && processed.Count > 0)
            {
                area = ClassicGeo.DifferenceEx(area, ClassicGeo.UnionEx([.. processed]));
            }

            if (maxGrowth > 0)
            {
                processed.Add(area);
            }

            members[i] = (members[i].Settings, area);
        }
    }

    /// <summary>（物体、实例、层、区域序号）→ 32 位种子（SplitMix64 混合）。</summary>
    internal static uint Seed(int obj, int inst, int layer, int region)
    {
        ulong h = 0x9E3779B97F4A7C15UL;
        foreach (int v in (ReadOnlySpan<int>)[obj, inst, layer, region])
        {
            h = unchecked((h ^ (uint)v) * 0xBF58476D1CE4E5B9UL);
            h ^= h >> 31;
            h = unchecked(h * 0x94D049BB133111EBUL);
            h ^= h >> 29;
        }

        return (uint)(h ^ (h >> 32));
    }

    private static BoundingBox2 Box(PolygonSet s)
    {
        long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
        for (int i = 0; i < s.Count; i++)
        {
            foreach (Point2 q in s[i].Outer)
            {
                minX = Math.Min(minX, q.X);
                minY = Math.Min(minY, q.Y);
                maxX = Math.Max(maxX, q.X);
                maxY = Math.Max(maxY, q.Y);
            }
        }

        return new BoundingBox2(new Point2(minX, minY), new Point2(maxX, maxY));
    }

    private static bool Overlap(BoundingBox2 a, BoundingBox2 b) =>
        a.Min.X <= b.Max.X && b.Min.X <= a.Max.X && a.Min.Y <= b.Max.Y && b.Min.Y <= a.Max.Y;
}
