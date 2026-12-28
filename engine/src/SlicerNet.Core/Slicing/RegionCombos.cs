using System;
using System.Collections.Generic;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.Slicing;

/// <summary>
/// 一个配置组合（零件 + 按 π 排序的修饰体子集）的解析结果：区域配置表项、区域耗材、墙兼容签名与稀疏密度。
/// 签名相同且耗材相同的区域为同一墙组；密度只用于墙组内选生墙配置〔照 Lix Layer.cpp〕。
/// </summary>
public readonly record struct ComboResult(RegionConfigRef Config, FilamentId Filament, int WallSignature, double SparseDensityPercent)
{
    /// <summary>六个用途的耗材；未给出时六个用途都是 <see cref="Filament"/>。</summary>
    public RoleFilaments Roles
    {
        get => _roles ?? RoleFilaments.Uniform(Filament);
        init => _roles = value;
    }

    private readonly RoleFilaments? _roles;

    /// <summary>
    /// 原版 <c>Layer::merged</c> 不并入的"减料体"区域：<c>bottom_shell_layers</c>、<c>top_shell_layers</c>、<c>sparse_infill_density</c>、<c>wall_loops</c> 都不 &gt; 0
    /// 〔Lix Layer.cpp："empty volumes to act as subtracters"〕。XY 补偿 / 象脚与悬垂可打印化的合并截面不含这类区域。
    /// </summary>
    public bool EmptyVolume { get; init; }
}

/// <summary>
/// P1 静态枚举的配置组合表：P3 由它求实例的区域组耗材集合，P4 按组合键查表。
/// 结果只取决于输入，与调度无关；表项号在 P1 按首次出现的次序定好。
/// </summary>
public interface IRegionCombos
{
    /// <summary>物体需要按组合剖分（有修饰体、有高度范围段，或某零件的组合不是表项 0）时为 true；否则 P4 走原写法（表项 0）。</summary>
    public bool HasCombos(ObjectIndex obj);

    /// <summary>
    /// 组合键（零件，切片高度所在的高度范围段，按 π 升序的修饰体子集）的解析结果；<paramref name="sliceZNm"/> 为该层的切片高度（物体坐标，
    /// 相对 z_b）。P1 没有枚举到该组合（包围盒判定漏了）时为 null，调用方按内部错误处理。
    /// </summary>
    public ComboResult? Resolve(ObjectIndex obj, long sliceZNm, PartIndex part, ReadOnlySpan<PartIndex> modifiers);

    public IReadOnlyList<FilamentId> FilamentsOf(ObjectIndex obj, PartIndex part);

    /// <summary>
    /// 物体的全部组合都落在同一个非 0 表项上，且没有修饰体、高度范围段、修饰体子组合与跨耗材共墙时为该表项（例如只有物体级 `layer_height`
    /// 或物体类键不同的物体）；否则为 null。这样的物体没有真正的剖分，区域与原写法相同，只是读该表项的配置。
    /// </summary>
    public RegionConfigRef? UniformEntry(ObjectIndex obj) => null;

    /// <summary>
    /// 两个内容相同的物体的区域表项是否也逐项相同（D-PERF-011 2.2）：逐零件另编号的表项（逐零件渐变）各物体不同，不能共用切片结果。
    /// 缺省只认同一物体。
    /// </summary>
    internal bool SameEntries(ObjectIndex a, ObjectIndex b) => a == b;

    /// <summary>
    /// 表项 <paramref name="entry"/> 是否为原版 <c>Layer::merged</c> 不并入的"减料体"配置（同 <see cref="ComboResult.EmptyVolume"/>）〔Lix Layer.cpp〕；
    /// 供不走组合剖分的物体（各区域读同一表项）用。
    /// </summary>
    public bool EmptyVolumeEntry(RegionConfigRef entry) => false;

    /// <summary>
    /// 涂色物体中组合键所在区域涂成耗材 <paramref name="painted"/> 时的涂色区域（P1 预算）：表项与密度同父区域，区域耗材为涂到的耗材，六键按 <c>painted_region_config</c> 改写，墙签名另行编号〔Lix
    /// PrintApply.cpp〕。
    /// 涂色配置与父区域相同（别名）、根零件未涂色或组合未枚举时为 null。
    /// </summary>
    public ComboResult? Painted(ObjectIndex obj, long sliceZNm, PartIndex part, ReadOnlySpan<PartIndex> modifiers, FilamentId painted) => null;

    /// <summary>
    /// 涂色物体里自己写明了耗材的修饰体（零件号 → 耗材、是不是文字工具做的文字），至少有一个是文字时才给出，否则为 null。文字修饰体的范围内不涂色（D-TXT-002 第 8 节）。
    /// </summary>
    internal IReadOnlyDictionary<int, (FilamentId Filament, bool Text)>? FilamentModifiers(ObjectIndex obj) => null;

    /// <summary>
    /// 没有组合键来源的区域（锥体改写新增）按其解析结果 <paramref name="parent"/> 求涂色区域：取本高度范围段内解析结果与之相同（表项、区域耗材、用途耗材）、
    /// 零件满足 <paramref name="paintedPart"/> 的组合键中（零件，修饰体子集）最小者的 <see cref="Painted"/>，与调度无关。没有这样的组合键时为 null。
    /// </summary>
    public ComboResult? PaintedOf(ObjectIndex obj, long sliceZNm, ComboResult parent, Func<PartIndex, bool> paintedPart, FilamentId painted) => null;

    /// <summary>
    /// 涂色物体的全部打印区域，按原版区域编号次序（先各体积区域，再按高度范围段、涂到的耗材、父区域列涂色区域），供顶底层的区域统计（<c>layer_color_stat</c>）；
    /// <c>Painted</c> 为涂到的耗材（逻辑下标），体积区域为 −1。不是涂色物体时为空。
    /// </summary>
    public IReadOnlyList<(ComboResult Combo, int Painted)> PaintRegions(ObjectIndex obj) => [];

    /// <summary>
    /// 解析结果 <paramref name="result"/> 所在打印区域在物体 <paramref name="obj"/> 中的原版区域号（建立次序，各高度范围段共用一张表）
    /// 〔Lix PrintApply.cpp〕；表中没有时为 -1（调用方按规范序）。
    /// </summary>
    public int RegionOrder(ObjectIndex obj, ComboResult result) => -1;

    /// <summary>
    /// 物体在切片高度 <paramref name="sliceZNm"/>（物体坐标，相对 z_b）所在高度范围段的体积区域项，次序同原版 <c>PrintObjectRegions::LayerRangeRegions::volume_regions</c>
    /// 〔Lix PrintApply.cpp：按体积次序，可打印零件一项、负体积一项、修饰体对每个改变配置的父项各一项（父项倒序），一个都没改变时挂在第一个相交的零件项上〕；
    /// 供同层归属照原版 slices_to_regions 逐项处理。没有组合表的物体为 null。
    /// </summary>
    public IReadOnlyList<VolumeRegionEntry>? VolumeRegions(ObjectIndex obj, long sliceZNm) => null;

    /// <summary>
    /// 物体各配置组合解析后的六个用途耗材（逻辑下标，按"可能用到"计）：按区域合层的适用判定计入用途耗材所在头的倍数。
    /// </summary>
    public IReadOnlyCollection<int> RoleFilamentsOf(ObjectIndex obj) => [];
}

/// <summary>
/// 原版 <c>PrintObjectRegions::VolumeRegion</c> 的一项〔Lix PrintObjectSlice.cpp slices_to_regions〕：<paramref name="Role"/> 体积类别，<paramref
/// name="Volume"/> 该项体积，
/// <paramref name="Part"/> 根零件（修饰体项为沿父链到达的零件），<paramref name="Parent"/> 修饰体项的父项下标（其余 −1），<paramref name="Region"/> 原版打印区域号（负体积 −1）。
/// </summary>
public readonly record struct VolumeRegionEntry(PartRole Role, PartIndex Volume, PartIndex Part, int Parent, int Region);
