using System;
using System.Collections.Generic;
using SlicerNet.Core.Model;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Mixed;

/// <summary>
/// 切片期的虚拟号解析：P1 守卫放行后建一次，经 <see cref="SliceSettings"/> 交 P3 / P4。
/// 逻辑耗材号 0 起：物理 0 … N − 1，虚拟 N … 总数 − 1（原版 1 起的 N + 1 …）。只覆盖在每层只解析成一个物理耗材的行
/// （按比例 / 层循环、无逗号手动图案、三色以上权重序列、有序抖动），涂色收缩与零件 / 用途解析都走 <see cref="MixedFilamentManager.Resolve"/>。
/// </summary>
internal sealed class MixedSlicing
{
    private const double Epsilon = 1e-4; // 原版 EPSILON

    private readonly FilamentId[][] _components;

    // 各虚拟号的偏置上限（mm）〔照 Lix PrintObjectSlice.cpp mixed_filament_reference_nozzle_mm、max_component_surface_offset_mm〕
    private readonly float[] _offsetLimit;

    /// <param name="setup">混色设置与行表。</param>
    /// <param name="nozzleDiameters"><c>nozzle_diameter</c> 各元素（原版按分量耗材号 − 1 取，见 <see cref="ReferenceNozzle"/>）；缺键为空表。</param>
    /// <param name="biasEnabled"><c>mixed_filament_component_bias_enabled</c>（守卫已排除 Local-Z）。</param>
    /// <param name="localZ">Local-Z 设置（<see cref="MixedFilamentSetup.ReadLocalZ"/>）；为 null 时不建 Local-Z 计划。守卫暂不传（Local-Z 与 Z 渐变仍判不支持）。</param>
    public MixedSlicing(MixedFilamentSetup setup, IReadOnlyList<double>? nozzleDiameters = null, bool biasEnabled = false, MixedLocalZSettings? localZ = null)
    {
        ArgumentNullException.ThrowIfNull(setup);
        Setup = setup;
        LocalZ = localZ;
        Physical = setup.NumPhysical;
        Total = setup.TotalFilaments;
        if (Total > FilamentId.MaxCount)
        {
            throw new ArgumentException("mixed filament total exceeds the logical filament cap (guard must reject)", nameof(setup));
        }

        _components = new FilamentId[Total - Physical][];
        _offsetLimit = new float[Total - Physical];
        for (int v = Physical; v < Total; v++)
        {
            _components[v - Physical] = [.. ComponentsOf(setup.Manager, (uint)v + 1, Physical)];
            MixedFilament row = setup.Manager.MixedFilamentFromId((uint)v + 1, Physical)!;
            _offsetLimit[v - Physical] = MixedFilamentManager.MaxComponentSurfaceOffsetMm(ReferenceNozzle(row, nozzleDiameters ?? []));
        }

        // 偏置生效：开关为真且有启用行带非零的分量偏置〔照 Lix PrintObjectSlice.cpp has_component_offsets；Local-Z 由守卫排除〕。
        bool hasOffsets = false;
        foreach (MixedFilament mf in setup.Manager.MixedFilaments)
        {
            if (mf.Enabled && !mf.Deleted && (MathF.Abs(mf.ComponentASurfaceOffset) > Epsilon || MathF.Abs(mf.ComponentBSurfaceOffset) > Epsilon))
            {
                hasOffsets = true;
                break;
            }
        }

        BiasOn = biasEnabled && hasOffsets;
    }

    /// <summary>分量表面偏置生效：<c>mixed_filament_component_bias_enabled</c> 为真且有启用行带非零偏置。为假时三处偏置（涂色分割、涂色转移的父区域夹取、区域级）都不做。</summary>
    public bool BiasOn { get; }

    /// <summary><c>mixed_filament_surface_indentation</c>（mm，已夹到 ±2）。</summary>
    public float SurfaceIndentation => Setup.SurfaceIndentation;

    /// <summary>1 起的耗材号是否为启用的混色行（原版 <c>is_mixed</c>）。</summary>
    public bool IsMixed1(uint filamentId1) => Setup.Manager.MixedIndexFromFilamentId(filamentId1, Physical) >= 0;

    /// <summary>
    /// 虚拟号本层的分量表面偏置（mm，原版 float，≥ 0；未夹上限）〔照 Lix MixedFilament.cpp component_surface_offset〕；物理号为 0。
    /// <paramref name="layerIndex"/> 由调用方按原版各处的取法给出（分割与区域级为物体层号，涂色收缩为竖直区段的局部层号）。
    /// </summary>
    public float ComponentSurfaceOffset(FilamentId f, int layerIndex, long topNm, long bottomNm) =>
        IsVirtual(f) ? Setup.Manager.ComponentSurfaceOffset((uint)f.Value + 1, Physical, layerIndex, (float)(topNm / 1e6), (float)((topNm - bottomNm) / 1e6)) : 0f;

    /// <summary>
    /// 夹到上限的分量表面偏置（mm）〔照 Lix PrintObjectSlice.cpp clamped_mixed_component_surface_offset〕：绝对值 ≤ EPSILON 时为 0；
    /// 上限按两分量喷嘴均值（<see cref="ReferenceNozzle"/>）取 <c>max_component_surface_offset_mm</c>。物理号为 0。
    /// </summary>
    public double ClampedComponentSurfaceOffset(FilamentId f, int layerIndex, long topNm, long bottomNm)
    {
        if (!IsVirtual(f))
        {
            return 0;
        }

        double offset = ComponentSurfaceOffset(f, layerIndex, topNm, bottomNm);
        if (Math.Abs(offset) <= Epsilon)
        {
            return 0;
        }

        double limit = _offsetLimit[f.Value - Physical];
        return Math.Clamp(offset, -limit, limit);
    }

    public MixedFilamentSetup Setup { get; }

    /// <summary>Local-Z 设置；非 null 且 Local-Z 开或有 Z 渐变行时，涂色分割在收缩之前建 <see cref="LocalZPlan"/>。守卫暂不传，恒为 null。</summary>
    public MixedLocalZSettings? LocalZ { get; }

    /// <summary>物理耗材数 N。</summary>
    public int Physical { get; }

    /// <summary>总耗材数 = N + 启用行数。</summary>
    public int Total { get; }

    public bool IsVirtual(FilamentId f) => f.Value >= Physical;

    /// <summary>
    /// 涂色虚拟通道不收缩、保留为虚拟号的涂色区域〔照 Lix PrintObjectSlice.cpp collapse_this_channel〕：Local-Z 开且该行参与 Local-Z，
    /// 或该行为 Z 渐变（<c>gradient_enabled</c> 且 A ≠ B）；<c>mixed_filament_region_collapse</c> 关时全部虚拟通道都不收缩。物理号与找不到行的号返回 false。
    /// </summary>
    public bool KeepsPaintedChannel(FilamentId f)
    {
        if (!IsVirtual(f) || Setup.Manager.MixedFilamentFromId((uint)f.Value + 1, Physical) is not { } row)
        {
            return false;
        }

        if (!Setup.RegionCollapse)
        {
            return true;
        }

        return (LocalZ is { Mode: true } && LocalZPlanner.EligibleRow(row)) || (row.GradientEnabled && row.ComponentA != row.ComponentB);
    }

    /// <summary>
    /// 虚拟号可能解析到的物理耗材（0 起，按原版加入次序去重：A、B、渐变分量、手动图案各记号）〔照 Lix PrintApply.cpp append_mixed_component_extruders〕；物理号返回自身。
    /// </summary>
    public IReadOnlyList<FilamentId> Components(FilamentId f) => IsVirtual(f) ? _components[f.Value - Physical] : [f];

    /// <summary>
    /// 规划期代表耗材：虚拟号取第一个分量（A）。只用于 P4 区域描述之前按头读参数（涂色统计、象脚 w_min、互锁梁线宽）；原版此时按虚拟号的区域配置取，
    /// 本库按 A 的头取（已知差异）。物理号返回自身。
    /// </summary>
    public FilamentId Representative(FilamentId f) => IsVirtual(f) ? _components[f.Value - Physical][0] : f;

    /// <summary>
    /// 虚拟号在某层解析成的物理耗材〔照 Lix ToolOrdering.cpp resolve_mixed_with_layer_heights；<c>layer_index</c> 为物体自己的层号，从 0 起、不计筏〕；
    /// 物理号原样返回。print_z 与层高照原版按 float（mm）传入。
    /// </summary>
    public FilamentId Resolve(FilamentId f, int objectLayer, long topNm, long bottomNm)
    {
        if (!IsVirtual(f))
        {
            return f;
        }

        uint r = Setup.Manager.Resolve((uint)f.Value + 1, Physical, objectLayer, (float)(topNm / 1e6), (float)((topNm - bottomNm) / 1e6));
        return Physical1(r);
    }

    /// <summary>
    /// 涂色虚拟通道一块收缩到的物理耗材〔照 Lix PrintObjectSlice.cpp effective_painted_region_filament_id〕；
    /// <paramref name="localLayer"/> 为该块所在竖直区段的局部层号（区段起点为 0）。无逗号分组的行结果同 <see cref="Resolve"/>。
    /// </summary>
    public FilamentId ResolvePainted(FilamentId f, int localLayer, long topNm, long bottomNm)
    {
        if (!IsVirtual(f))
        {
            return f;
        }

        uint r = Setup.Manager.EffectivePaintedRegionFilamentId((uint)f.Value + 1, Physical, localLayer, (float)(topNm / 1e6), (float)((topNm - bottomNm) / 1e6), 0f, 0f, 0f);
        return Physical1(r);
    }

    /// <summary>六个用途逐个按 <see cref="Resolve"/> 解析（原版 <c>LayerTools::wall_extruder_id</c> 等）。</summary>
    public RoleFilaments Resolve(RoleFilaments roles, int objectLayer, long topNm, long bottomNm) => new(
        Resolve(roles.OuterWall, objectLayer, topNm, bottomNm), Resolve(roles.InnerWall, objectLayer, topNm, bottomNm), Resolve(roles.Sparse, objectLayer, topNm, bottomNm),
        Resolve(roles.Solid, objectLayer, topNm, bottomNm), Resolve(roles.Top, objectLayer, topNm, bottomNm), Resolve(roles.Bottom, objectLayer, topNm, bottomNm));

    /// <summary>
    /// 本层墙圈分组〔照 Lix MixedFilament.cpp resolve_perimeter / ordered_perimeter_extruders〕：
    /// 虚拟号的手动图案（规范化后）含逗号时按墙圈分组，第 k 圈（外墙 0）取第 min(k, 组数 − 1) 组、按物体层号解析；不是分组图案（含物理号）时为 null。
    /// <see cref="GroupedRings.ByRing"/> 为各组解析出的物理耗材（下标即组号），<see cref="GroupedRings.Ordered"/> 为由外到内去重保序。
    /// </summary>
    public GroupedRings? Rings(FilamentId f, int objectLayer, long topNm, long bottomNm)
    {
        if (!IsGrouped(f))
        {
            return null;
        }

        uint id1 = (uint)f.Value + 1;
        MixedFilament row = Setup.Manager.MixedFilamentFromId(id1, Physical)!;
        int groups = Math.Max(1, MixedFilamentManager.SplitPatternGroups(row.ManualPattern).Count);
        float z = (float)(topNm / 1e6);
        float h = (float)((topNm - bottomNm) / 1e6);
        var byRing = new FilamentId[groups];
        for (int k = 0; k < groups; k++)
        {
            byRing[k] = Physical1(Setup.Manager.ResolvePerimeter(id1, Physical, objectLayer, k, z, h));
        }

        List<uint> ordered = Setup.Manager.OrderedPerimeterExtruders(id1, Physical, objectLayer, z, h);
        var orderedIds = new FilamentId[ordered.Count];
        for (int k = 0; k < orderedIds.Length; k++)
        {
            orderedIds[k] = Physical1(ordered[k]);
        }

        return new GroupedRings(byRing, orderedIds);
    }

    /// <summary>虚拟号为按墙圈分组的手动图案（规范化后含逗号）。</summary>
    public bool IsGrouped(FilamentId f) =>
        IsVirtual(f) && Setup.Manager.MixedFilamentFromId((uint)f.Value + 1, Physical) is { } row
        && MixedFilamentManager.NormalizeManualPattern(row.ManualPattern).Contains(',', StringComparison.Ordinal);

    /// <summary>
    /// 分组图案虚拟号的填充耗材〔照 Lix ToolOrdering.cpp grouped_manual_pattern_infill_filament_1based〕：
    /// 最内墙圈 max(0, <c>wall_loops</c> − 1) 的组按物体层号解析。不是分组图案时同 <see cref="Resolve(FilamentId, int, long, long)"/>。
    /// </summary>
    public FilamentId ResolveInfill(FilamentId f, int wallLoops, int objectLayer, long topNm, long bottomNm)
    {
        if (!IsGrouped(f))
        {
            return Resolve(f, objectLayer, topNm, bottomNm);
        }

        uint r = Setup.Manager.ResolvePerimeter((uint)f.Value + 1, Physical, objectLayer, Math.Max(0, wallLoops - 1), (float)(topNm / 1e6), (float)((topNm - bottomNm) / 1e6));
        return Physical1(r);
    }

    /// <summary>六个用途有分组图案的虚拟号。</summary>
    public bool AnyGrouped(RoleFilaments roles) =>
        IsGrouped(roles.OuterWall) || IsGrouped(roles.InnerWall) || IsGrouped(roles.Sparse) || IsGrouped(roles.Solid) || IsGrouped(roles.Top) || IsGrouped(roles.Bottom);

    /// <summary>区域表项的 <c>wall_loops</c>（分组图案的填充取最内墙圈用）；P1 建好区域配置表后给出，读不出为 1。</summary>
    internal Func<RegionConfigRef, int>? WallLoopsOf { get; set; }

    /// <summary>表面浮雕混色夺取的物体：物体下标 → 全部 use_surface 可打印零件（零件下标，投影深度 mm）；没有时为 null。由 <c>MixGuard.SurfaceEmbossObjects</c> 求出。</summary>
    internal IReadOnlyDictionary<int, (int Part, double DepthMm)[]>? SurfaceEmboss { get; set; }

    /// <summary>两份混色设置在切片期给出相同的结果（D-PERF-012）：逐字段比；<see cref="WallLoopsOf"/> 直接读区域表项的键，按前 <paramref name="entries"/> 个表项逐个求值比较。</summary>
    internal bool SameAs(MixedSlicing other, int entries)
    {
        if (Physical != other.Physical || Total != other.Total || BiasOn != other.BiasOn || LocalZ != other.LocalZ || !_offsetLimit.AsSpan().SequenceEqual(other._offsetLimit)
            || !Pipeline.SliceBase.Lists(_components, other._components) || !Setup.SameAs(other.Setup) || (WallLoopsOf is null) != (other.WallLoopsOf is null)
            || !Pipeline.SliceBase.SameOrNull(SurfaceEmboss, other.SurfaceEmboss, static (a, b) => Pipeline.SliceBase.Pairs(a, b, Pipeline.SliceBase.Items)))
        {
            return false;
        }

        for (int e = 0; e < entries && WallLoopsOf is { } loops; e++)
        {
            if (loops(new RegionConfigRef(e)) != other.WallLoopsOf!(new RegionConfigRef(e)))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>六个用途有虚拟号。</summary>
    public bool AnyVirtual(RoleFilaments roles) =>
        IsVirtual(roles.OuterWall) || IsVirtual(roles.InnerWall) || IsVirtual(roles.Sparse) || IsVirtual(roles.Solid) || IsVirtual(roles.Top) || IsVirtual(roles.Bottom);

    /// <summary>六个用途按 <see cref="Representative"/> 换成物理号（规划期按头读参数用）。</summary>
    public RoleFilaments Representative(RoleFilaments roles) => new(
        Representative(roles.OuterWall), Representative(roles.InnerWall), Representative(roles.Sparse), Representative(roles.Solid), Representative(roles.Top), Representative(roles.Bottom));

    /// <summary>逻辑耗材号集合（0 起）中的虚拟号换成全部分量（升序去重）；没有虚拟号时原样返回同一数组。</summary>
    public int[] Expand(int[] ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        bool any = false;
        foreach (int id in ids)
        {
            any |= id >= Physical;
        }

        if (!any)
        {
            return ids;
        }

        var set = new SortedSet<int>();
        foreach (int id in ids)
        {
            if (id >= Physical && id < Total)
            {
                foreach (FilamentId c in _components[id - Physical])
                {
                    set.Add(c.Value);
                }
            }
            else if (id < Physical)
            {
                set.Add(id);
            }
        }

        return [.. set];
    }

    /// <summary>
    /// 〔照 Lix PrintObjectSlice.cpp mixed_filament_reference_nozzle_mm〕分量 A、B 中耗材号在 1 … 元素数之内的，取 max(0.05, nozzle_diameter[号 − 1])
    /// 的 float 均值；都不在时为 0.4。原版按耗材号直接下标喷嘴数组，照译。
    /// </summary>
    private static float ReferenceNozzle(MixedFilament row, IReadOnlyList<double> nozzleDiameters)
    {
        float sum = 0f;
        int count = 0;
        foreach (uint id in (ReadOnlySpan<uint>)[row.ComponentA, row.ComponentB])
        {
            if (id >= 1 && id <= nozzleDiameters.Count)
            {
                sum += MathF.Max(0.05f, (float)nozzleDiameters[(int)id - 1]);
                count++;
            }
        }

        return count == 0 ? 0.4f : sum / count;
    }

    private FilamentId Physical1(uint r)
    {
        if (r < 1 || r > Physical)
        {
            throw new InvalidOperationException("internal error: mixed filament resolved outside the physical range (D-MIX-002)");
        }

        return new FilamentId((int)r - 1);
    }

    /// <summary>〔照 Lix PrintApply.cpp〕A、B、渐变分量、手动图案（规范化后逐组逐记号）可能指到的物理号，按加入次序去重。</summary>
    private static List<FilamentId> ComponentsOf(MixedFilamentManager manager, uint id1, int numPhysical)
    {
        var output = new List<FilamentId>();
        void Add(uint e)
        {
            // 照 Lix append_unique_painted_extruder：0 与越界不计
            if (e >= 1 && e <= numPhysical && !output.Contains(new FilamentId((int)e - 1)))
            {
                output.Add(new FilamentId((int)e - 1));
            }
        }

        MixedFilament row = manager.MixedFilamentFromId(id1, numPhysical)
            ?? throw new InvalidOperationException("internal error: virtual filament without an enabled row (D-MIX-002)");
        Add(row.ComponentA);
        Add(row.ComponentB);
        foreach (uint g in MixedFilamentManager.DecodeGradientComponentIds(row.GradientComponentIds, numPhysical))
        {
            Add(g);
        }

        string flattened = MixedFilamentManager.NormalizeManualPattern(row.ManualPattern);
        if (flattened.Length > 0)
        {
            foreach (string group in MixedFilamentManager.SplitPatternGroups(flattened))
            {
                foreach (string token in MixedFilamentManager.SplitPatternGroupToTokens(group, numPhysical))
                {
                    Add(MixedFilamentManager.PhysicalFilamentFromToken(token, row, numPhysical));
                }
            }
        }

        if (output.Count == 0)
        {
            throw new InvalidOperationException("internal error: mixed row without a physical component (D-MIX-002)");
        }

        return output;
    }
}

internal sealed record GroupedRings(FilamentId[] ByRing, FilamentId[] Ordered)
{
    /// <summary>第 <paramref name="ring"/> 圈（外墙 0）的耗材：取第 min(ring, 组数 − 1) 组。</summary>
    public FilamentId Of(int ring) => ByRing[Math.Min(Math.Max(0, ring), ByRing.Length - 1)];
}
