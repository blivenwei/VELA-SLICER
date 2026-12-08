using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Config;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Infill;
using SlicerNet.Core.Model;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Pipeline.Warnings;

namespace SlicerNet.Core.Slicing.MultiHead;

/// <summary>按区域合层所需的配置视图：P4 影子单元的视图与按区域表项的墙 / 填充视图（倍数规则读墙圈数、壳层、密度与线宽）。</summary>
internal sealed class RegionRunViews
{
    public required Func<RegionGroupKey, ConfigView> P4ViewFor { get; init; }

    public IReadOnlyDictionary<int, ConfigView>? P4ObjectViews { get; init; }

    public IReadOnlyList<ConfigView>? P4EntryViews { get; init; }

    /// <summary>区域表项 → P5 视图（<c>wall_loops</c>、<c>extra_perimeters_on_overhangs</c>、线宽）。</summary>
    public required Func<int, ConfigView> WallView { get; init; }

    /// <summary>区域表项 → P6 视图（<c>top_shell_layers</c>、<c>bottom_shell_layers</c>、<c>sparse_infill_density</c>）。</summary>
    public required Func<int, ConfigView> InfillView { get; init; }
}

/// <summary>一个按区域合层的单元（区域组的一层）的预算结果：P3 截面与 P4 区域（区域组号在 P4 单元里补上）。</summary>
internal sealed class PlannedUnit(SliceRawResult raw)
{
    public SliceRawResult Raw { get; } = raw;

    public RegionDescriptor? Template { get; set; }

    public PolygonSet Compensated { get; set; } = PolygonSet.Empty;

    public PolygonSet XyCompensated { get; set; } = PolygonSet.Empty;

    public PolygonSet Uncompensated { get; set; } = PolygonSet.Empty;

    public IReadOnlyList<FillPart> FillParts { get; set; } = [];

    /// <summary>只合墙段，P4 单元的描述带上；不在段内为 null。</summary>
    public WallRun? WallRun { get; set; }

    /// <summary>分割墙粗段，P4 单元的描述带上；不在粗段内为 null。</summary>
    public WallSplit? WallSplit { get; set; }

    /// <summary>按用途合并的倍数，P4 单元的描述带上；不合并为 null。</summary>
    public SurfaceCombine? SurfaceCombine { get; set; }

    /// <summary>区域合层单元段顶细层的层厚，P4 单元的描述带上；单元只占一个细层为 null。</summary>
    public long? FineHeightNm { get; set; }

    /// <summary>本单元段顶所在的物体细网格层号（原版 <c>Layer::id()</c> 去掉筏层数）；P4 单元的描述带上。</summary>
    public int? FineLayerIndex { get; set; }

    /// <summary>本单元所跨细层上影子单元的告警（P3、P4 各一份），由本单元重发。</summary>
    public List<(WarningCode Code, WarningLocation Location, Messages.MessageText Message)>? P3Warnings { get; set; }

    public List<(WarningCode Code, WarningLocation Location, Messages.MessageText Message)>? P4Warnings { get; set; }
}

/// <summary>一个打印区域的区域组。</summary>
internal sealed class PlannedRegionGroup(RegionGroupKey key, ToolId tool, int[] members, long[] tops, PlannedUnit[] units)
{
    public RegionGroupKey Key { get; } = key;

    public ToolId Tool { get; } = tool;

    public int[] Members { get; } = members;

    /// <summary>层顶（相对 z_b）：段长 ≥ 1 的细层（段内其余行不出层）。</summary>
    public long[] Tops { get; } = tops;

    public PlannedUnit[] Units { get; } = units;

    public int Multiple { get; init; } = 1;

    /// <summary>逐细层的段长（原版 <c>combined_layer_count</c>：段顶 = 段长，段内其他行 = 0，其余 1）。P6 的顶 / 底壳窗口按细层数：
    /// 倍数 &gt; 1 的区域跳过计数为 0 的行〔Lix PrintObject.cpp〕。</summary>
    public int[] Counts { get; init; } = [];

    /// <summary>逐细层：本区域与其他区域合墙时承载墙组的区域号（墙组放在区域号最小者的单元里，见 <see cref="RegionRunPass"/>），否则 −1。P6 水平壳逐区域取邻层时按它找到本区域的成员面。</summary>
    public int[] Hosts { get; init; } = [];

    /// <summary>逐细层：交给本区域填补邻区域段下空腔的面积（原版 <c>m_void_fill</c>，记在段顶），P6 按内部实心出〔Lix PrintObject.cpp〕。合墙时承载墙组的区域记全部成员之并。</summary>
    public PolygonSet[] VoidFills { get; init; } = [];

    /// <summary>本区域的表项（墙组成员按它与 <see cref="RoleFilaments"/> 认领）。</summary>
    public RegionConfigRef Config { get; init; }

    /// <summary>本区域的六用途耗材。</summary>
    public RoleFilaments? RoleFilaments { get; init; }
}

/// <summary>一个按区域合层的实例。</summary>
internal sealed class PlannedInstance(long zBase, long zTop, FineGrid fine, int[] negative, List<PlannedRegionGroup> groups)
{
    public long ZBase { get; } = zBase;

    public long ZTop { get; } = zTop;

    public FineGrid Fine { get; } = fine;

    public int[] Negative { get; } = negative;

    public List<PlannedRegionGroup> Groups { get; } = groups;

    /// <summary>逐细层的 <c>lslices</c>：影子 P4 各区域 R^xy（象脚补偿前）之并，合层不改它〔Lix PrintObjectSlice.cpp〕。P6 判顶 / 底面与竖直壳按细层的邻层取它。</summary>
    public PolygonSet[] FineSlices { get; init; } = [];

    /// <summary>逐细层各区域 <c>m_combined_away_exposed</c> 之并（段只打公共形状、余下露出的台阶面）。
    /// P6 判顶 / 底面时并入邻层的这部分〔Lix PrintObject.cpp add_exposed_steps〕。</summary>
    public PolygonSet[] FineExposed { get; init; } = [];

    /// <summary>本实例各打印区域的 validate 告警（区域次序，各类至多一条）。</summary>
    public List<RegionRunWarning> Warnings { get; init; } = [];
}

/// <summary>P3 按区域合层的结果：适用物体与各实例的区域组。</summary>
internal sealed class RegionRunPlan(HashSet<int> objects, Dictionary<(int Obj, int Inst), PlannedInstance> instances, SlicePlan shadow)
{
    public HashSet<int> Objects { get; } = objects;

    public Dictionary<(int Obj, int Inst), PlannedInstance> Instances { get; } = instances;

    /// <summary>细层影子规划（未截到分量的报告取自它）。</summary>
    public SlicePlan Shadow { get; } = shadow;

    /// <summary>validate 告警：按（物体，实例）次序各类取第一条〔Lix Print.cpp 全作业一次〕。</summary>
    public IReadOnlyList<RegionRunWarning> Warnings { get; init; } = [];

    /// <summary>涂到按层收缩的混色虚拟通道、且按区域合层的物体：收缩把同一面积逐层归到不同物理耗材的区域，合层段按公共形状生长后可与层集合不同的区域在 z 上重叠，照原版保留；
    /// P5a 双检对这些物体的合层区域组不判（<see cref="MultiMaterial.MultiMaterialCheckInput.CollapsedPaintRun"/>）。</summary>
    public IReadOnlySet<int> CollapsedPaintObjects { get; init; } = new HashSet<int>();
}

/// <summary>影子规划的层高：适用物体按物体细网格 G_o（同 <see cref="FineGrid.Create"/>），其余物体不出层。C 类物体（<paramref name="custom"/> 下自定层高不固定）
/// 取曲线求出的层顶，同 <see cref="MultiHeadLayering.FineOf"/>。</summary>
internal sealed class FineLayerHeights(long firstLayerNm, IReadOnlyDictionary<int, long> gridOf, ObjectLayerHeights? custom = null) : ILayerHeightPolicy
{
    public LayerGrid Plan(RegionGroupKey key, ToolId tool, long zTopNm) =>
        !gridOf.TryGetValue(key.ObjectIndex.Value, out long g) ? LayerGrid.Empty
        : custom is not null && custom.IsCustom(key.ObjectIndex.Value, zTopNm, key.Instance.Value) ? custom.PlanObject(key.ObjectIndex.Value, zTopNm, key.Instance.Value)
        : LayerGrid.Uniform(firstLayerNm, g, zTopNm);

    /// <summary>有筏的适用物体：首层不固定、厚 = G_o，层从物体坐标 0 起（C 类物体按曲线，<see cref="ObjectLayerHeights.PlanRaft"/>），
    /// 同 <see cref="MultiHeadLayering.FineOf"/> 的有筏一支（未抬升）；混色改写按 <paramref name="instanceIndex"/> 所在组求。</summary>
    public LayerGrid PlanRaft(int objectIndex, long zTopNm, int instanceIndex = -1) =>
        !gridOf.TryGetValue(objectIndex, out long g) ? LayerGrid.Empty
        : custom is not null && custom.IsRaftCustom(objectIndex, zTopNm, instanceIndex) && custom.PlanRaft(objectIndex, zTopNm, instanceIndex) is { } c ? c
        : LayerGrid.Uniform(g, g, zTopNm);
}

/// <summary>按区域合层：照原版在物体细网格上切片、分区域、锥体、涂色、互锁梁与 XY 补偿〔Lix PrintObjectSlice.cpp slice_volumes〕，
/// 再逐区域成段〔apply_extruder_layer_heights〕，每个打印区域成一个区域组（层集合 = 段顶）。影子单元跑 M4 的 P3 / P4 单元体（同一层集合，不做跨组让出）。</summary>
internal static partial class RegionRunPass
{
    /// <summary>EPSILON〔libslic3r.h〕，nm。</summary>
    private const long EpsilonNm = 100;

    /// <summary>
    /// 适用物体：多头独立层高启用时，物体带涂色、组合改变区域耗材，或物体可能用到的耗材有倍数 &gt; 1 的头。其余物体沿用原路径（全部 N = 1，结果同原版）。
    /// </summary>
    /// <param name="collapsedPaint">非 null 时收集涂到按层收缩的混色虚拟通道的物体（见 <see cref="RegionRunPlan.CollapsedPaintObjects"/>）。</param>
    public static HashSet<int> Applicable(PreparedScene scene, SliceSettings settings, GridPlan grid, HashSet<int>? collapsedPaint = null)
    {
        var result = new HashSet<int>();
        var gridOf = grid.Objects.ToDictionary(o => o.Index.Value, o => o.GridNm);
        IReadOnlyList<PreparedPart> parts = scene.Parts;
        int k = 0;
        while (k < parts.Count)
        {
            ObjectIndex obj = parts[k].ObjectIndex;
            InstanceIndex inst = parts[k].InstanceIndex;
            int end = k;
            while (end < parts.Count && parts[end].ObjectIndex == obj && parts[end].InstanceIndex == inst)
            {
                end++;
            }

            if (result.Contains(obj.Value) || !parts[k].InstancePrintable || !gridOf.TryGetValue(obj.Value, out long go))
            {
                k = end;
                continue;
            }

            bool painted = SlicingStages.IsPainted(scene, settings.Filaments.Count, k, end);
            bool changes = false, coarse = painted && Enumerable.Range(0, settings.Filaments.Count).Any(f => FilamentMultiple(grid, settings.Filaments, new FilamentId(f), go) > 1);
            bool combos = settings.Combos is { } c && c.HasCombos(obj);
            for (int j = k; j < end; j++)
            {
                if (parts[j].Kind != ScenePartKind.Printable || parts[j].Mesh.TriangleCount == 0)
                {
                    continue;
                }

                FilamentId? pf = parts[j].Filament ?? settings.PartFilaments?.FilamentOf(parts[j].ObjectIndex, parts[j].PartIndex);
                if (pf is not { } f)
                {
                    continue;
                }

                coarse |= FilamentMultiple(grid, settings.Filaments, f, go) > 1;
                if (combos)
                {
                    foreach (FilamentId cf in settings.Combos!.FilamentsOf(obj, parts[j].PartIndex))
                    {
                        changes |= cf != f;
                        coarse |= FilamentMultiple(grid, settings.Filaments, cf, go) > 1;
                    }
                }
            }

            // 用途耗材的头同样决定区域倍数〔Lix PrintObject.cpp〕：只经用途耗材用到的头有倍数 > 1 时也按区域合层。
            if (!coarse && settings.Combos is { } roleCombos)
            {
                foreach (int f in roleCombos.RoleFilamentsOf(obj))
                {
                    coarse |= FilamentMultiple(grid, settings.Filaments, new FilamentId(f), go) > 1;
                }
            }

            if (collapsedPaint is not null && painted && coarse && settings.Mixed is { } mixed && SlicingStages.PaintsCollapsedMixed(scene, mixed, k, end))
            {
                // 涂色混色收缩 + 按头层高：照原版切。原版先涂色分割（含收缩），再按区域合层。
                collapsedPaint.Add(obj.Value);
            }

            if (painted || changes || coarse)
            {
                result.Add(obj.Value);
            }

            k = end;
        }

        return result;
    }

    /// <summary>layer_height_multiplier_for_filament〔Lix PrintObject.cpp〕：规划后的头层高为物体层高 G_o 的整数倍且不超过喷嘴径时取倍数，否则 1。</summary>
    internal static int FilamentMultiple(GridPlan grid, FilamentMap fils, FilamentId f, long go) =>
        f.Value < 0 || f.Value >= fils.Count ? 1 : HeadMultiple(grid, fils.ToolOf(f).Value, go);

    /// <summary>头 <paramref name="head"/> 在物体网格 <paramref name="go"/> 上的层高倍数（同 <see cref="FilamentMultiple"/>，按头给出；P2 判合层区域的超集用）。
    /// </summary>
    internal static int HeadMultiple(GridPlan grid, int head, long go)
    {
        long e = grid.AllEffective.TryGetValue(head, out long pe) ? Math.Max(0, pe) : 0;
        if (e <= 0 || go <= 0)
        {
            return 1;
        }

        long m = (long)Numerics.Rounding.HalfUp((Int128)e, go); // std::lround（正数半入）
        if (m <= 1 || Math.Abs(e - (m * go)) > EpsilonNm)
        {
            return 1;
        }

        return grid.HeadInputs.TryGetValue(head, out HeadLayerInput h) && e > h.NozzleNm + EpsilonNm ? 1 : (int)m;
    }

    /// <summary>object_has_combined_regions〔Lix Print.cpp〕：物体的区域（倍数读数与六个用途耗材）中有一个合层即为真——区域倍数 &gt; 1；区域倍数不 &gt; 1 时墙倍数 &gt; 1、墙分割，
    /// 或顶面 / 内部实心的候选倍数 &gt; 1。稀疏填充耗材不受层距约束，不计。与 P3 同式；P2 判 VARIABLE_LAYER_HEIGHT_MULTI_HEAD 与 SPIRAL_MODE_REFUSED.per_extruder 用。
    /// </summary>
    internal static bool HasCombinedRegion(GridPlan grid, FilamentMap fils, IEnumerable<(RegionConfig Config, RoleFilaments Roles)> regions, long go)
    {
        foreach ((RegionConfig c, RoleFilaments roles) in regions)
        {
            if (RegionMultiple(grid, fils, c, roles, go) > 1 || WallMultiple(grid, fils, c, roles, go) > 1 || WallSplitCoarse(grid, fils, c, roles, go, out _) > 1)
            {
                return true;
            }

            // 顶面：顶壳 > 0、面密度 ≥ 100%、非虚拟耗材；实心：稀疏密度不是 100%（100% 时实心即合并填充）、非虚拟耗材。
            bool top = c.TopShells > 0 && c.TopSurfaceDensity >= 100.0 - 1e-4 && roles.Top.Value < fils.Count && FilamentMultiple(grid, fils, roles.Top, go) > 1;
            bool solid = Math.Abs(c.SparseDensity - 100.0) >= 1e-4 && roles.Solid.Value < fils.Count && FilamentMultiple(grid, fils, roles.Solid, go) > 1;
            if (top || solid)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>extruder_preferred_layer_height：虚拟混色耗材（号 ≥ 耗材数）为 0。</summary>
    private static long Preferred(GridPlan grid, FilamentMap fils, FilamentId f)
    {
        if (f.Value < 0 || f.Value >= fils.Count)
        {
            return 0;
        }

        return grid.AllEffective.TryGetValue(fils.ToolOf(f).Value, out long e) ? Math.Max(0, e) : 0;
    }

    /// <summary>区域的配置读数（倍数规则用）。</summary>
    /// <param name="SplitAdjust"><c>split_wall_adjust</c>；
    /// <paramref name="AdjustOuter"/> 为 <c>split_wall_adjust_filament</c> = outer_wall，
    /// <paramref name="Increase"/> 为 <c>split_wall_adjust_direction</c> = increase。</param>
    /// <param name="TopSurfaceDensity"><c>top_surface_density</c>（%）；只有 P2 的合层判定（<see cref="HasCombinedRegion"/>）读，P3 按缺省 100。</param>
    internal sealed record RegionConfig(int WallLoops, int TopShells, int BottomShells, double SparseDensity, bool ExtraPerimetersOnOverhangs, bool SplitAdjust = false, bool AdjustOuter = false, bool Increase = false, double TopSurfaceDensity = 100, bool AlternateExtraWall = false);

    private static RegionConfig ConfigOf(RegionRunViews views, int entry)
    {
        ConfigView w = views.WallView(entry);
        ConfigView f = views.InfillView(entry);
        int loops = Ok(w.GetInt("wall_loops"), "wall_loops");
        ConfigRead<string> extra = w.GetText("extra_perimeters_on_overhangs");
        bool extraOn = extra.IsOk && extra.Value.Trim() is "1" or "true";
        ConfigRead<string> adjust = w.GetText("split_wall_adjust");
        ConfigRead<string> adjustFilament = w.GetText("split_wall_adjust_filament");
        ConfigRead<string> adjustDirection = w.GetText("split_wall_adjust_direction");
        ConfigRead<string> alternate = w.GetText("alternate_extra_wall"); // 交替额外墙，P5 视图读
        return new RegionConfig(loops, Ok(f.GetInt("top_shell_layers"), "top_shell_layers"), Ok(f.GetInt("bottom_shell_layers"), "bottom_shell_layers"),
            Ok(f.GetNumber("sparse_infill_density"), "sparse_infill_density").Value, extraOn,
            adjust.IsOk && adjust.Value.Trim() is "1" or "true",
            !adjustFilament.IsOk || adjustFilament.Value.Trim() != "inner_wall", // 缺省 outer_wall
            adjustDirection.IsOk && adjustDirection.Value.Trim() == "increase", // 缺省 decrease
            AlternateExtraWall: alternate.IsOk && alternate.Value.Trim() is "1" or "true");
    }

    private static T Ok<T>(ConfigRead<T> read, string key) =>
        read.IsOk ? read.Value : throw new PipelineFailureException("internal error: " + key + " not readable for per-region layer combining (ADR-040 D13.8)");

    private static bool PrintsInnerWalls(RegionConfig c) => c.WallLoops > 1 || (c.AlternateExtraWall && c.SparseDensity > 0) || c.ExtraPerimetersOnOverhangs;

    /// <summary>collect_region_pitch_filaments：返回 false 表示有虚拟混色耗材（不合层）。</summary>
    private static bool PitchFilaments(GridPlan grid, FilamentMap fils, RegionConfig c, RoleFilaments roles, List<FilamentId> filaments, out bool fromFeatures)
    {
        fromFeatures = false;
        bool mixed = false;
        int count = fils.Count;
        void Add(FilamentId f)
        {
            if (f.Value >= count)
            {
                mixed = true;
                return;
            }

            filaments.Add(f);
        }

        void AddFeatures()
        {
            if (c.TopShells > 0)
            {
                Add(roles.Top);
            }

            if (c.BottomShells > 0)
            {
                Add(roles.Bottom);
            }

            if ((c.SparseDensity > 0 || c.TopShells > 0 || c.BottomShells > 0) && Math.Abs(c.SparseDensity - 100.0) >= 1e-4)
            {
                Add(roles.Solid);
            }
        }

        if (c.WallLoops > 0)
        {
            Add(roles.OuterWall);
            if (PrintsInnerWalls(c))
            {
                Add(roles.InnerWall);
            }

            if (mixed)
            {
                return false;
            }

            if (!filaments.Any(f => Preferred(grid, fils, f) > 0))
            {
                fromFeatures = true;
                AddFeatures();
            }
            else
            {
                int lattice = filaments.Count;
                AddFeatures();
                filaments.RemoveRange(lattice, filaments.Count - lattice);
                if (mixed)
                {
                    return false;
                }
            }
        }
        else
        {
            fromFeatures = true;
            AddFeatures();
        }

        return !mixed;
    }

    private static int RegionMultiple(GridPlan grid, FilamentMap fils, RegionConfig c, RoleFilaments roles, long go)
    {
        var filaments = new List<FilamentId>();
        if (!PitchFilaments(grid, fils, c, roles, filaments, out bool fromFeatures))
        {
            return 1;
        }

        int multiplier = 0;
        foreach (FilamentId f in filaments)
        {
            if (Preferred(grid, fils, f) <= 0)
            {
                continue;
            }

            int m = FilamentMultiple(grid, fils, f, go);
            if (fromFeatures && m <= 1)
            {
                continue;
            }

            if (multiplier == 0)
            {
                multiplier = m;
            }
            else if (m != multiplier)
            {
                return 1;
            }
        }

        if (multiplier <= 1)
        {
            return 1;
        }

        // 只有喷嘴挤不出段厚时否决：区域打印用到的耗材（PrintRegion::collect_object_printing_extruders）另加内墙。
        long pitch = multiplier * go;
        var used = new List<FilamentId>();
        void Use(FilamentId f) => used.Add(f.Value >= fils.Count ? new FilamentId(0) : f);
        if (c.WallLoops > 0)
        {
            Use(roles.OuterWall);
            if (c.WallLoops > 1)
            {
                Use(roles.InnerWall);
            }
        }

        if (c.SparseDensity > 0)
        {
            Use(roles.Sparse);
        }

        if (c.SparseDensity > 0 || c.TopShells > 0 || c.BottomShells > 0)
        {
            Use(roles.Solid);
        }

        if (c.TopShells > 0)
        {
            Use(roles.Top);
        }

        if (c.BottomShells > 0)
        {
            Use(roles.Bottom);
        }

        if (PrintsInnerWalls(c) && !used.Contains(roles.InnerWall))
        {
            used.Add(roles.InnerWall);
        }

        foreach (FilamentId f in used)
        {
            bool nothing = Math.Abs(c.SparseDensity - 100.0) < 1e-4 && f == roles.Sparse && f != roles.Solid && f != roles.Top && f != roles.Bottom && f != roles.OuterWall && f != roles.InnerWall;
            if (nothing)
            {
                continue; // region_filament_prints_nothing
            }

            if (f.Value < fils.Count && grid.HeadInputs.TryGetValue(fils.ToolOf(f).Value, out HeadLayerInput h) && pitch > h.NozzleNm + EpsilonNm)
            {
                return 1;
            }
        }

        return multiplier;
    }

    /// <summary>wall_effective_multipliers：外、内墙耗材的倍数（0 = 无首选层高；不打内墙时内墙为 0）。返回 false 表示墙耗材为虚拟混色耗材（墙不合层）。
    /// 开 <c>split_wall_adjust</c> 且两者都非 0、不整除时，把选中一类的倍数按方向移到最近的、整除或被另一类整除的合法值（层高不超过喷嘴径、不低于最小层高、有最大层高时不超过它）；该方向没有合法值时不调。</summary>
    private static bool WallEffective(GridPlan grid, FilamentMap fils, RegionConfig c, RoleFilaments roles, long go, out int outer, out int inner)
    {
        outer = inner = 0;
        int count = fils.Count;
        if (c.WallLoops > 0 && (roles.OuterWall.Value >= count || (PrintsInnerWalls(c) && roles.InnerWall.Value >= count)))
        {
            return false;
        }

        int Conforming(FilamentId f) => Preferred(grid, fils, f) <= 0 ? 0 : FilamentMultiple(grid, fils, f, go);
        outer = c.WallLoops > 0 ? Conforming(roles.OuterWall) : 0;
        inner = c.WallLoops > 0 && PrintsInnerWalls(c) ? Conforming(roles.InnerWall) : 0;
        if (!c.SplitAdjust || outer == 0 || inner == 0 || Math.Max(outer, inner) % Math.Min(outer, inner) == 0)
        {
            return true;
        }

        int other = c.AdjustOuter ? inner : outer;
        FilamentId f = c.AdjustOuter ? roles.OuterWall : roles.InnerWall;
        if (!grid.HeadInputs.TryGetValue(fils.ToolOf(f).Value, out HeadLayerInput h))
        {
            return true;
        }

        long minLayer = h.MinLayerNm ?? 0;
        bool Legal(int m)
        {
            if (other % m != 0 && m % other != 0)
            {
                return false;
            }

            long height = m * go;
            return height <= h.NozzleNm + EpsilonNm && height >= minLayer - EpsilonNm && (h.MaxLayerNm <= EpsilonNm || height <= h.MaxLayerNm + EpsilonNm);
        }

        int adjusted = c.AdjustOuter ? outer : inner;
        int found = 0;
        if (c.Increase)
        {
            int limit = (int)Math.Floor(((double)h.NozzleNm / go) + 1e-4); // floor(bore / h + EPSILON)
            for (int m = adjusted + 1; m <= limit && found == 0; m++)
            {
                found = Legal(m) ? m : 0;
            }
        }
        else
        {
            for (int m = adjusted - 1; m >= 1 && found == 0; m--)
            {
                found = Legal(m) ? m : 0;
            }
        }

        if (found > 0)
        {
            if (c.AdjustOuter)
            {
                outer = found;
            }
            else
            {
                inner = found;
            }
        }

        return true;
    }

    /// <summary>wall_layer_height_multiplier（调用方已判区域倍数不 &gt; 1）：一方为 0 取另一方，都非 0 取较小者；段厚超过任一墙耗材的喷嘴径时为 1。</summary>
    private static int WallMultiple(GridPlan grid, FilamentMap fils, RegionConfig c, RoleFilaments roles, long go)
    {
        if (c.WallLoops <= 0 || !WallEffective(grid, fils, c, roles, go, out int outer, out int inner))
        {
            return 1;
        }

        int multiplier = outer == 0 || inner == 0 ? Math.Max(outer, inner) : Math.Min(outer, inner);
        if (multiplier <= 1)
        {
            return 1;
        }

        long pitch = multiplier * go;
        bool TooSmall(FilamentId f) => grid.HeadInputs.TryGetValue(fils.ToolOf(f).Value, out HeadLayerInput h) && pitch > h.NozzleNm + EpsilonNm;
        return TooSmall(roles.OuterWall) || (PrintsInnerWalls(c) && TooSmall(roles.InnerWall)) ? 1 : multiplier;
    }

    /// <summary>wall_split_pitches：外、内墙都有首选层高、倍数不同且整除时分割墙层高；返回粗类倍数（1 = 不分割），<paramref name="coarseIsOuter"/> 为粗类是外墙。</summary>
    private static int WallSplitCoarse(GridPlan grid, FilamentMap fils, RegionConfig c, RoleFilaments roles, long go, out bool coarseIsOuter)
    {
        coarseIsOuter = false;
        if (!WallEffective(grid, fils, c, roles, go, out int outer, out int inner) || outer == 0 || inner == 0 || outer == inner
            || Math.Max(outer, inner) % Math.Min(outer, inner) != 0)
        {
            return 1;
        }

        coarseIsOuter = outer > inner;
        return Math.Max(outer, inner);
    }

    /// <summary>区域倍数不 &gt; 1 时原版按用途另行合并的倍数：顶面、内部实心、稀疏（100% 时为内部实心）按其耗材首选层高。
    /// <c>top_shell_layers</c>、<c>top_surface_density</c>、稀疏密度由 P6 按区域参数再判；都不合并时为 null。</summary>
    private static SurfaceCombine? SurfaceCombineOf(GridPlan grid, SliceSettings settings, RegionConfig c, RoleFilaments roles, long go)
    {
        int MinMult(FilamentId f) =>
            grid.HeadInputs.TryGetValue(settings.Filaments.ToolOf(f).Value, out HeadLayerInput h) && h.MinLayerNm is long a
                ? (int)Math.Ceiling(((double)a / go) - 1e-4) // ⌈min_layer_height / h − EPSILON⌉
                : 0;

        int top = FilamentMultiple(grid, settings.Filaments, roles.Top, go);
        int solid = FilamentMultiple(grid, settings.Filaments, roles.Solid, go);
        FilamentId f = Math.Abs(c.SparseDensity - 100.0) < 1e-4 ? roles.Solid : roles.Sparse;
        long e = Preferred(grid, settings.Filaments, f);
        bool preferred = e > go + EpsilonNm;
        int sparse = 1;
        if (preferred && grid.HeadInputs.TryGetValue(settings.Filaments.ToolOf(f).Value, out HeadLayerInput hs))
        {
            sparse = Math.Max(1, (int)Math.Floor(((double)Math.Min(e, hs.NozzleNm) / go) + 1e-4)); // max(1, floor(min(首选, 喷嘴径) / G + EPSILON))
        }

        if (top <= 1 && solid <= 1 && !preferred)
        {
            return null;
        }

        return new SurfaceCombine(top, solid, solid > 1 ? MinMult(roles.Solid) : 0, preferred, sparse, preferred ? MinMult(f) : 0);
    }

    /// <summary>min_run〔Lix PrintObjectSlice.cpp〕：成段耗材所在头的最大 min_layer_height 超过 G_o 时，段至少 ⌈min / G_o⌉ 行（不超过 N）。</summary>
    private static int MinRun(GridPlan grid, SliceSettings settings, RegionConfig c, RoleFilaments roles, int mult, long go)
    {
        var filaments = new List<FilamentId>();
        PitchFilaments(grid, settings.Filaments, c, roles, filaments, out _);
        long minLayer = 0;
        foreach (FilamentId f in filaments)
        {
            if (grid.HeadInputs.TryGetValue(settings.Filaments.ToolOf(f).Value, out HeadLayerInput h) && h.MinLayerNm is long a)
            {
                minLayer = Math.Max(minLayer, a);
            }
        }

        return minLayer > go + EpsilonNm ? Math.Min(mult, (int)Math.Ceiling(((double)minLayer / go) - 1e-4)) : 1;
    }

    /// <summary>只合墙的 min_run〔walls_only〕：只取墙耗材（外墙，打内墙时加内墙）。</summary>
    private static int WallMinRun(GridPlan grid, SliceSettings settings, RegionConfig c, RoleFilaments roles, int mult, long go)
    {
        long minLayer = 0;
        void Take(FilamentId f)
        {
            if (grid.HeadInputs.TryGetValue(settings.Filaments.ToolOf(f).Value, out HeadLayerInput h) && h.MinLayerNm is long a)
            {
                minLayer = Math.Max(minLayer, a);
            }
        }

        Take(roles.OuterWall);
        if (PrintsInnerWalls(c))
        {
            Take(roles.InnerWall);
        }

        return minLayer > go + EpsilonNm ? Math.Min(mult, (int)Math.Ceiling(((double)minLayer / go) - 1e-4)) : 1;
    }

    /// <summary>外墙线宽（PrintRegion::flow(frExternalPerimeter)）：<c>outer_wall_line_width</c>，为 0 取 <c>line_width</c>，
    /// 再为 0 取 1.125 × 喷嘴径（单精度）。</summary>
    private static long OuterWallWidth(RegionRunViews views, int entry, int head, long nozzle)
    {
        ConfigView w = views.WallView(entry);
        ConfigRead<long> outer = w.GetLengthOrPercentNm("outer_wall_line_width", head);
        if (outer.IsOk && outer.Value > 0)
        {
            return outer.Value;
        }

        ConfigRead<long> line = w.GetLengthOrPercentNm("line_width", head);
        if (line.IsOk && line.Value > 0)
        {
            return line.Value;
        }

        return (long)((double)(1.125f * (float)(nozzle / 1e6)) / 1e-6);
    }

    /// <summary>painted_colour_layer_height_multipliers：涂色颜色 s 的区域（父区域配置，六个用途都取颜色 s）的倍数；0 号为 1。</summary>
    private static int[] ColourMultiples(GridPlan grid, SliceSettings settings, RegionRunViews views, ObjectIndex obj, long go)
    {
        int entry = settings.Combos?.UniformEntry(obj)?.Index ?? 0;
        RegionConfig c = ConfigOf(views, entry);
        var result = new int[settings.Filaments.Count + 1];
        result[0] = 1;
        for (int s = 1; s < result.Length; s++)
        {
            result[s] = RegionMultiple(grid, settings.Filaments, c, RoleFilaments.Uniform(new FilamentId(s - 1)), go);
        }

        return result;
    }

    /// <summary>影子规划、影子 P3 / P4 与逐实例成段；返回 null 表示没有适用物体。</summary>
    public static RegionRunPlan? Build(PreparedScene scene, SliceSettings settings, GridPlan grid, RegionRunViews views, IReadOnlyDictionary<int, RaftPlan>? rafts, RunOptions options)
    {
        var collapsedPaint = new HashSet<int>();
        HashSet<int> objects = Applicable(scene, settings, grid, collapsedPaint);
        if (objects.Count == 0)
        {
            return null;
        }

        CancellationToken ct = options.Cancellation;
        var gridOf = grid.Objects.Where(o => objects.Contains(o.Index.Value)).ToDictionary(o => o.Index.Value, o => o.GridNm);
        SliceSettings shadow = settings with
        {
            MultiHead = null,
            MultiHeadIdentity = null,
            MultiHeadMinNozzleNm = null,
            LayerHeightsOverride = new FineLayerHeights(settings.Slice.FirstLayerNm, gridOf, settings.MultiHeadLayering),
            PlanConeOf = null,
            PlanComboConeOf = null,
            PlanConeEntrySwitches = null,
            OnlyObjects = objects,
            RegionRuns = null,
        };
        SlicePlan sp = SlicingStages.Plan(scene, shadow, options.MaxDegreeOfParallelism, options.Progress, ct);
        UnitSlot<SliceRawResult>[] rawSlots = StageExecutor.RunParallel(SlicingStages.SliceStageId, SlicingStages.SliceStage.Name, sp.Layers.UnitCount, sp.Layers.RankOfSlot, SlicingStages.SliceBody(sp), options);
        SliceRawResult[] raw = Values(rawSlots);
        var multiples = new Dictionary<int, int[]>();
        foreach (int o in objects)
        {
            multiples[o] = ColourMultiples(grid, settings, views, new ObjectIndex(o), gridOf[o]);
        }

        Func<UnitContext, SliceUnitResult> body = RegionStageBody.Body(sp, raw, rafts, views.P4ViewFor, views.P4ObjectViews, views.P4EntryViews,
            (obj, _) => multiples.TryGetValue(obj.Value, out int[]? m) ? m : null, options.MaxDegreeOfParallelism, ct);
        UnitSlot<SliceUnitResult>[] unitSlots = StageExecutor.RunParallel(SlicingStages.RegionStageId, SlicingStages.RegionStage.Name, sp.Layers.UnitCount, sp.Layers.RankOfSlot, body, options, sp.Layers.SlotAtRank); // P4 按合并序逐项动态取
        SliceUnitResult[] units = Values(unitSlots);

        // 逐实例：影子组（同一细层集合）按（物体，实例）分组。
        var byInstance = new SortedDictionary<(int Obj, int Inst), List<GroupPlan>>();
        foreach (GroupPlan g in sp.Groups)
        {
            var id = (g.Key.ObjectIndex.Value, g.Key.Instance.Value);
            if (!byInstance.TryGetValue(id, out List<GroupPlan>? list))
            {
                list = [];
                byInstance[id] = list;
            }

            list.Add(g);
        }

        var ids = byInstance.Keys.ToArray();
        var planned = new PlannedInstance[ids.Length];
        var failures = new SlicingException?[ids.Length];
        Parallel.For(0, ids.Length, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, options.MaxDegreeOfParallelism), CancellationToken = ct }, q =>
        {
            try
            {
                planned[q] = PlanInstance(sp, raw, rawSlots, units, unitSlots, byInstance[ids[q]], grid, settings, views, gridOf[ids[q].Obj], ct);
            }
            catch (SlicingException e)
            {
                failures[q] = e;
            }
        });

        // 实例的切片错误按实例序取第一个报出，与调度无关。
        foreach (SlicingException? e in failures)
        {
            if (e is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(e);
            }
        }

        var instances = new Dictionary<(int Obj, int Inst), PlannedInstance>();
        for (int q = 0; q < ids.Length; q++)
        {
            instances[ids[q]] = planned[q];
        }

        var warned = new bool[WarnKinds];
        var warnings = new List<RegionRunWarning>();
        for (int q = 0; q < planned.Length; q++)
        {
            foreach (RegionRunWarning w in planned[q].Warnings)
            {
                if (!warned[w.Kind])
                {
                    warned[w.Kind] = true;
                    warnings.Add(w with { ObjectIndex = ids[q].Obj }); // 原版逐物体判、带物体报
                }
            }
        }

        return new RegionRunPlan(objects, instances, sp) { Warnings = warnings, CollapsedPaintObjects = collapsedPaint };
    }

    private static T[] Values<T>(UnitSlot<T>[] slots)
        where T : class
    {
        var values = new T[slots.Length];
        for (int t = 0; t < slots.Length; t++)
        {
            if (slots[t].Failure is { } f)
            {
                throw new PipelineFailureException(f.Category, f.Text, f.Location, f.Reasons.ToArray());
            }

            values[t] = slots[t].Value ?? throw new OperationCanceledException();
        }

        return values;
    }

    private readonly record struct RegionIdentity(int Config, FilamentId Filament, RoleFilaments Roles);

    /// <summary>影子单元里的一个打印区域块：墙组（FillParts 多成员）按成员拆开，成员截面取成员面 ∩ 墙组补偿后截面（余量归第一个成员）。</summary>
    private sealed record Piece(int Region, PolygonSet Shape, LayerRegion Source, int MemberCount, RegionDescriptor Template);

    private static PlannedInstance PlanInstance(SlicePlan sp, SliceRawResult[] raw, UnitSlot<SliceRawResult>[] rawSlots, SliceUnitResult[] units, UnitSlot<SliceUnitResult>[] unitSlots,
        List<GroupPlan> groups, GridPlan grid, SliceSettings settings, RegionRunViews views, long go, CancellationToken ct)
    {
        GroupPlan first = groups[0];
        ObjectIndex obj = first.Key.ObjectIndex;
        InstanceIndex inst = first.Key.Instance;
        int n = first.Layers.Count;
        FineGrid fine = MultiHeadLayering.FineOf(settings, obj, inst, go, first.ZTop - first.LiftNm); // C 类物体按曲线；有筏时 ZTop 含抬升
        if (fine.Count != n)
        {
            throw new InvalidOperationException("internal error: shadow fine layers differ from the object fine grid (ADR-040 D13.8)");
        }

        var geometry = new InfillGeometry(null, ct);

        // 区域身份：（表项，耗材，六用途耗材）= 原版一个打印区域。影子 P4 把墙兼容的几个打印区域合成一个墙组（FillParts），这里按成员拆开各自成段；墙兼容关系另记，成段之后段长相同的再合墙。
        var regionIds = new List<RegionIdentity>();
        var templates = new List<RegionDescriptor>();
        var parent = new List<int>(); // 墙兼容并查集
        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }

            return x;
        }

        int IdOf(RegionIdentity id, RegionDescriptor template)
        {
            int r = regionIds.IndexOf(id);
            if (r < 0)
            {
                r = regionIds.Count;
                regionIds.Add(id);
                templates.Add(template);
                parent.Add(r);
            }

            return r;
        }

        var perLayer = new List<Piece>[n];
        for (int i = 0; i < n; i++)
        {
            perLayer[i] = [];
            foreach (GroupPlan g in groups)
            {
                int slot = sp.Layers.Slot(new RegionGroupId(g.Id), i);
                foreach (LayerRegion lr in units[slot].Regions)
                {
                    RegionDescriptor d = lr.Descriptor;
                    if (lr.FillParts.Count == 0)
                    {
                        // 区域身份按混色解析之前的耗材（同原版打印区域），没有虚拟号时同解析后的。
                        int r = IdOf(new RegionIdentity(d.Config.Index, d.IdentityFilament, d.IdentityRoles), d);
                        perLayer[i].Add(new Piece(r, lr.Compensated, lr, 1, d));
                        continue;
                    }

                    int lead = -1;
                    var claimed = new List<PolygonSet>();
                    var pieces = new List<Piece>();
                    foreach (FillPart fp in lr.FillParts)
                    {
                        var md = new RegionDescriptor(d.ObjectIndex, d.Instance, d.Group, d.Layer, d.Filament, d.Tool, d.Parts.ToArray(), fp.Config, d.Compensation)
                        {
                            Roles = fp.Roles,
                            Configured = fp.ConfiguredRoles is { } cr ? (d.IdentityFilament, cr) : null,
                        };
                        int r = IdOf(new RegionIdentity(fp.Config.Index, d.IdentityFilament, fp.IdentityRoles(d.Filament)), md);
                        // 有按区域补偿的结果时直接取（正 XY 补偿下成员面是补偿前的，不能用它切补偿后的墙组）；否则无补偿，墙组截面 ∩ 成员面即成员。
                        PolygonSet shape = fp.MemberCompensated ?? geometry.Inter(fp.Area, lr.Compensated);
                        claimed.Add(fp.MemberCompensated ?? fp.Area);
                        pieces.Add(new Piece(r, shape, lr, lr.FillParts.Count, md));
                        if (lead < 0)
                        {
                            lead = r;
                        }
                        else
                        {
                            parent[Find(r)] = Find(lead);
                        }
                    }

                    PolygonSet rest = geometry.Diff(lr.Compensated, geometry.Union(claimed));
                    if (rest.Count > 0)
                    {
                        pieces[0] = pieces[0] with { Shape = geometry.Union([pieces[0].Shape, rest]) };
                    }

                    perLayer[i].AddRange(pieces);
                }
            }
        }

        var partFilaments = new List<FilamentId>();
        foreach (GroupPlan g in groups)
        {
            if (g.Printable.Length > 0 && !partFilaments.Contains(g.Key.Filament))
            {
                partFilaments.Add(g.Key.Filament);
            }
        }

        bool combos = settings.Combos is { } cc && cc.HasCombos(obj);
        int Rank(RegionIdentity id)
        {
            int rank = combos ? settings.Combos!.RegionOrder(obj, new ComboResult(new RegionConfigRef(id.Config), id.Filament, 0, 0) { Roles = id.Roles }) : -1;
            if (rank < 0 && !combos && id.Roles == RoleFilaments.Uniform(id.Filament) && partFilaments.Contains(id.Filament))
            {
                rank = partFilaments.IndexOf(id.Filament); // 无组合物体：体积区域按零件次序，涂色区域在后
            }

            return rank;
        }

        int nr = regionIds.Count;
        int[] order = [.. Enumerable.Range(0, nr)];
        Collections.StableSort.Sort(order, Comparer<int>.Create((a, b) =>
        {
            int ra = Rank(regionIds[a]), rb = Rank(regionIds[b]);
            if ((ra >= 0) != (rb >= 0))
            {
                return ra >= 0 ? -1 : 1;
            }

            int cmp = ra >= 0 ? ra.CompareTo(rb) : 0;
            cmp = cmp != 0 ? cmp : regionIds[a].Config.CompareTo(regionIds[b].Config);
            cmp = cmp != 0 ? cmp : regionIds[a].Filament.CompareTo(regionIds[b].Filament);
            return cmp != 0 ? cmp : a.CompareTo(b);
        }));

        int[] position = new int[nr];
        for (int p = 0; p < nr; p++)
        {
            position[order[p]] = p;
        }

        // 矩阵：[细层][区域] = 本区域各块之并；lslices = 全部区域之并（原版 make_slices，合层不改它）。
        var slices = new PolygonSet[n][];
        var lslices = new PolygonSet[n];
        var heights = new long[n];
        for (int i = 0; i < n; i++)
        {
            heights[i] = fine.Top(i) - fine.Bottom(i);
            slices[i] = new PolygonSet[nr];
            for (int p = 0; p < nr; p++)
            {
                var own = perLayer[i].Where(x => position[x.Region] == p).Select(x => x.Shape).ToList();
                slices[i][p] = own.Count == 0 ? PolygonSet.Empty : own.Count == 1 ? own[0] : geometry.Union(own);
            }

            lslices[i] = LayerSlices.Make(slices[i], nr > 1); // 原版 make_slices（共用求法，多区域 union_safety_offset_ex）
        }

        var regions = new RegionRunRegion[nr];
        var coarseOuters = new bool[nr];
        var warnings = new List<RegionRunWarning>();
        var warned = new bool[WarnKinds];
        var surfaceCombines = new SurfaceCombine?[nr];
        for (int p = 0; p < nr; p++)
        {
            RegionIdentity id = regionIds[order[p]];
            RegionConfig c = ConfigOf(views, id.Config);
            int mult = RegionMultiple(grid, settings.Filaments, c, id.Roles, go);
            int wallMult = mult <= 1 ? WallMultiple(grid, settings.Filaments, c, id.Roles, go) : 1;
            bool coarseOuter = false;
            int splitCoarse = mult <= 1 ? WallSplitCoarse(grid, settings.Filaments, c, id.Roles, go, out coarseOuter) : 1;
            surfaceCombines[p] = mult <= 1 ? SurfaceCombineOf(grid, settings, c, id.Roles, go) : null; // 按用途合并由 P6 做

            int head = settings.Filaments.ToolOf(id.Roles.OuterWall.Value < settings.Filaments.Count ? id.Roles.OuterWall : new FilamentId(0)).Value;
            long nozzle = grid.HeadInputs.TryGetValue(head, out HeadLayerInput h) ? h.NozzleNm : 400_000;
            long width = OuterWallWidth(views, id.Config, head, nozzle);
            int minRun = mult > 1 ? MinRun(grid, settings, c, id.Roles, mult, go) : wallMult > 1 ? WallMinRun(grid, settings, c, id.Roles, wallMult, go) : 1;
            regions[p] = new RegionRunRegion(mult, (long)(0.5f * (float)width), (long)(0.5f * (float)nozzle), minRun, id.Roles.OuterWall.Value, wallMult, splitCoarse);
            coarseOuters[p] = coarseOuter;
            ValidateWarnings(grid, settings, views, id.Config, id.Roles, go, warned, warnings, obj.Value);
        }

        RegionRunCell[][] cells = RegionRunPlanner.Plan(slices, heights, lslices, regions, ct);

        // P6 用的 lslices（U 空间：R^xy 之并）：影子 P4 每细层全部区域之并，合层之前的形状。
        var fineSlices = new PolygonSet[n];
        for (int i = 0; i < n; i++)
        {
            var xy = new List<PolygonSet>();
            PolygonSet? ef = null;
            foreach (GroupPlan g in groups)
            {
                SliceUnitResult unit = units[sp.Layers.Slot(new RegionGroupId(g.Id), i)];
                ef ??= unit.ElephantFootLslices;
                foreach (LayerRegion lr in unit.Regions)
                {
                    xy.Add(lr.XyCompensated);
                }
            }

            fineSlices[i] = ef ?? LayerSlices.Make(xy, nr > 1); // 象脚层多区域取象脚之前的闭运算结果；原版 make_slices（共用求法）；接缝、防跨越经 LayerSlices 取同一份
        }

        var fineExposed = new PolygonSet[n];
        for (int i = 0; i < n; i++)
        {
            var ex = new List<PolygonSet>();
            for (int p = 0; p < nr; p++)
            {
                if (cells[i][p].Exposed.Count > 0)
                {
                    ex.Add(cells[i][p].Exposed);
                }
            }

            fineExposed[i] = ex.Count == 0 ? PolygonSet.Empty : ex.Count == 1 ? ex[0] : geometry.Union(ex);
        }

        // 合墙：同一细层上墙兼容、段长相同的区域合成一个墙组，放在区域号最小者的单元里（FillParts 按成员），其余成员该层单元为空。
        bool RunBottom(int i, int p)
        {
            // i 是本区域某个出料行（段顶或单行）之下的边界行：i + 段长 处有段顶，段长 = 该格 Count。
            for (int t = i + 1; t < n; t++)
            {
                RegionRunCell c = cells[t][p];
                if (c.Count >= 1)
                {
                    return c.Shape.Count > 0 && t - c.Count == i;
                }
            }

            return false;
        }

        bool SameFilamentPresent(int i, int p)
        {
            for (int q = 0; q < nr; q++)
            {
                if (q != p && regionIds[order[q]].Filament == regionIds[order[p]].Filament && (cells[i][q].Count == 0 || cells[i][q].Shape.Count > 0 || slices[i][q].Count > 0))
                {
                    return true;
                }
            }

            return false;
        }

        bool SameFilamentTop(int i, int p)
        {
            for (int q = 0; q < nr; q++)
            {
                if (q != p && regionIds[order[q]].Filament == regionIds[order[p]].Filament && cells[i][q].Count >= 1 && cells[i][q].Shape.Count > 0)
                {
                    return true;
                }
            }

            return false;
        }

        int[] cls = new int[nr];
        for (int p = 0; p < nr; p++)
        {
            cls[p] = Find(order[p]);
        }

        // 区域组：层集合 = 段长 ≥ 1 的细层，单元区域取成段后的截面。
        var unitsOf = new List<(long Top, PlannedUnit Unit)>[nr];
        var hosts = new int[nr][];
        var voidFills = new PolygonSet[nr][];
        for (int p = 0; p < nr; p++)
        {
            voidFills[p] = new PolygonSet[n];
            for (int i = 0; i < n; i++)
            {
                voidFills[p][i] = cells[i][p].VoidFill;
            }

            unitsOf[p] = [];
            hosts[p] = new int[n];
            Array.Fill(hosts[p], -1);
        }

        for (int i = 0; i < n; i++)
        {
            var done = new bool[nr];
            for (int p = 0; p < nr; p++)
            {
                RegionRunCell cell = cells[i][p];
                if (cell.Count == 0)
                {
                    continue;
                }

                // 段（或单行）紧下方的一行总留空单元：区域组的层厚由相邻层顶求出（`LayerSet.FromTops`），少了这一行，下一段会把空缺的细行算进层厚。
                // 本区域在此细层不存在（截面为空）时是否留空单元：同耗材的其他区域在此行存在时，只在它们出料的行上留，使同耗材各区域组的层号节奏一致；同耗材没有区域存在时按细层逐行留。
                // P5 的上下层窗口按层号，节奏不一致时同耗材相邻区域在窗口里错位。
                if (cell.Shape.Count == 0 && slices[i][p].Count == 0 && i != 0 && !RunBottom(i, p) && SameFilamentPresent(i, p) && !SameFilamentTop(i, p))
                {
                    continue;
                }

                RegionIdentity id = regionIds[order[p]];
                GroupPlan shadowGroup = groups.FirstOrDefault(g => g.Key.Filament == id.Filament)
                    ?? throw new InvalidOperationException("internal error: no shadow group for region filament (ADR-040 D13.8)");
                int shadowSlot = sp.Layers.Slot(new RegionGroupId(shadowGroup.Id), i);
                var pu = new PlannedUnit(raw[shadowSlot])
                {
                    WallRun = cell.WallHeightNm > 0 ? new WallRun(cell.WallCount, cell.WallHeightNm) : null,
                    WallSplit = cell.WallSplitHeightNm > 0 ? new WallSplit(cell.WallSplitCount, cell.WallSplitHeightNm, coarseOuters[p]) : null,
                    SurfaceCombine = surfaceCombines[p],
                    FineHeightNm = cell.Count > 1 ? fine.Top(i) - fine.Bottom(i) : null,
                    FineLayerIndex = i,
                };
                int count = Math.Max(1, cell.Count);
                bool emit = p == FirstRegionOfFilament(regionIds, order, id.Filament);
                for (int q = i - count + 1; q <= i; q++)
                {
                    Collect(ref pu, sp.Layers.Slot(new RegionGroupId(shadowGroup.Id), q), rawSlots, unitSlots, sp, emit);
                }

                unitsOf[p].Add((fine.Top(i), pu));
                if (done[p] || cell.Shape.Count == 0)
                {
                    continue;
                }

                // 本层与 p 合墙的成员：同墙兼容类、同段长、同墙段长与墙段高、同粗段长与粗段高、截面非空、尚未处理，且同一耗材（同一区域组耗材）。
                var members = new List<int> { p };
                for (int q = p + 1; q < nr; q++)
                {
                    if (!done[q] && cls[q] == cls[p] && cells[i][q].Count == cell.Count && cells[i][q].WallCount == cell.WallCount && cells[i][q].WallHeightNm == cell.WallHeightNm
                        && cells[i][q].WallSplitCount == cell.WallSplitCount && cells[i][q].WallSplitHeightNm == cell.WallSplitHeightNm
                        && cells[i][q].Shape.Count > 0 && regionIds[order[q]].Filament == id.Filament)
                    {
                        members.Add(q);
                    }
                }

                foreach (int q in members)
                {
                    done[q] = true;
                    if (members.Count > 1)
                    {
                        hosts[q][i] = p;
                    }
                }

                if (members.Count > 1 && members.Any(q => cells[i][q].VoidFill.Count > 0))
                {
                    voidFills[p][i] = geometry.Union([.. members.Select(q => cells[i][q].VoidFill)]);
                }

                List<Piece> own = perLayer[i].Where(x => members.Contains(position[x.Region])).ToList();
                LayerRegion? source = own.Count > 0 && own.All(x => ReferenceEquals(x.Source, own[0].Source)) && own[0].MemberCount == members.Count ? own[0].Source : null;
                bool modified = members.Any(q => cells[i][q].Modified);
                if (members.Count == 1)
                {
                    pu.Template = own.Count > 0 ? own[0].Template : templates[order[p]];
                    if (!modified && source is not null && source.FillParts.Count == 0)
                    {
                        (pu.Compensated, pu.XyCompensated, pu.Uncompensated) = (source.Compensated, source.XyCompensated, source.Uncompensated);
                    }
                    else
                    {
                        pu.Compensated = pu.XyCompensated = pu.Uncompensated = cell.Shape;
                    }
                }
                else
                {
                    // 墙组：领头取影子里同一墙组的描述（领头表项）；成员面取各成员成段后的截面。
                    LayerRegion? leadSource = own.FirstOrDefault(x => x.MemberCount > 1)?.Source;
                    RegionDescriptor lead = leadSource?.Descriptor ?? templates[order[p]];
                    pu.Template = lead;
                    if (!modified && source is not null)
                    {
                        (pu.Compensated, pu.XyCompensated, pu.Uncompensated) = (source.Compensated, source.XyCompensated, source.Uncompensated);
                        pu.FillParts = source.FillParts;
                    }
                    else
                    {
                        PolygonSet union = geometry.Union([.. members.Select(q => cells[i][q].Shape)]);
                        pu.Compensated = pu.XyCompensated = pu.Uncompensated = union;
                        pu.FillParts = [.. members.Select(q => new FillPart(new RegionConfigRef(regionIds[order[q]].Config), cells[i][q].Shape)
                        {
                            // 本层解析后的用途耗材取本层该区域的块（混色逐层不同），没有时取模板。
                            Roles = (own.FirstOrDefault(x => position[x.Region] == q)?.Template ?? templates[order[q]]).Roles,
                            ConfiguredRoles = (own.FirstOrDefault(x => position[x.Region] == q)?.Template ?? templates[order[q]]).Configured?.Roles,
                            SurfaceCombine = surfaceCombines[q],
                        })];
                    }
                }
            }
        }

        var result = new List<PlannedRegionGroup>(nr);
        for (int p = 0; p < nr; p++)
        {
            RegionIdentity id = regionIds[order[p]];
            GroupPlan shadowGroup = groups.First(g => g.Key.Filament == id.Filament);
            var key = new RegionGroupKey(obj, inst, id.Filament, p);
            int[] counts = new int[n];
            for (int i = 0; i < n; i++)
            {
                counts[i] = cells[i][p].Count;
            }

            result.Add(new PlannedRegionGroup(key, settings.Mixed is { } mx && mx.IsVirtual(id.Filament) ? shadowGroup.Tool : settings.Filaments.ToolOf(id.Filament), shadowGroup.Printable, [.. unitsOf[p].Select(x => x.Top)], [.. unitsOf[p].Select(x => x.Unit)])
            {
                Multiple = regions[p].Multiple,
                Counts = counts,
                Hosts = hosts[p],
                VoidFills = voidFills[p],
                Config = new RegionConfigRef(id.Config),
                RoleFilaments = id.Roles,
            });
        }

        Collections.StableSort.Sort(result, Comparer<PlannedRegionGroup>.Create(static (a, b) => a.Key.CompareTo(b.Key)));
        return new PlannedInstance(first.ZBase, first.ZTop, fine, first.Negative, result) { FineSlices = fineSlices, FineExposed = fineExposed, Warnings = warnings };
    }

    private static int FirstRegionOfFilament(List<RegionIdentity> ids, int[] order, FilamentId f)
    {
        for (int p = 0; p < order.Length; p++)
        {
            if (ids[order[p]].Filament == f)
            {
                return p;
            }
        }

        return -1;
    }

    private static void Collect(ref PlannedUnit pu, int slot, UnitSlot<SliceRawResult>[] rawSlots, UnitSlot<SliceUnitResult>[] unitSlots, SlicePlan sp, bool emit)
    {
        if (!emit)
        {
            return;
        }

        foreach (WarningRecord w in rawSlots[slot].Warnings ?? [])
        {
            if (w.Message is { } m)
            {
                (pu.P3Warnings ??= []).Add((w.Code, w.Location, m));
            }
        }

        foreach (WarningRecord w in unitSlots[slot].Warnings ?? [])
        {
            if (w.Message is { } m)
            {
                (pu.P4Warnings ??= []).Add((w.Code, w.Location, m));
            }
        }

        foreach ((WarningCode code, WarningLocation location, Messages.MessageText message) in sp.UnregisteredWarnings[slot] ?? [])
        {
            (pu.P4Warnings ??= []).Add((code, location, message));
        }
    }
}
