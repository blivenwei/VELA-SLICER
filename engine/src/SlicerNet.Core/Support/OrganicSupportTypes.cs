using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Support;

/// <summary>物体 brim 区的形状：支撑首层减去物体 brim 区；按 brim 类型取外圈 / 内孔〔Lix：SupportCommon.cpp〕。</summary>
public enum BrimZoneMode
{
    /// <summary>不出物体 brim：不扣。</summary>
    None = 0,

    /// <summary>只外圈（含自动 brim）：首层轮廓（孔填满）⊕ <c>brim_object_gap</c>。</summary>
    Outer = 1,

    /// <summary>只内孔：首层轮廓（孔填满）减去孔 ⊖ gap 之外的部分，即孔内留出 gap 一圈。</summary>
    Inner = 2,

    /// <summary>内外都出：首层截面 ⊕ gap（孔随之收小）。</summary>
    OuterAndInner = 3,
}

/// <summary>
/// 有机树第 5 步（成形、逐层组装与界面层）的设置。长度为 nm。<see cref="SupportFilament"/>、<see cref="InterfaceFilament"/> 为配置值（从 1 起；0 = 跟随当前）；
/// 基体与过渡层用基体耗材，接触、界面与底部接触用界面耗材〔Lix：base interface 层用 support_material_extruder〕。<see cref="BaseHasFill"/>：树身在一圈周边之内另有填充，足迹按整片估计。
/// </summary>
public sealed record OrganicSupportSettings(
    TreeGrowthSettings Growth,
    long BrimObjectGapNm,
    BrimZoneMode Brim,
    int SupportFilament,
    int InterfaceFilament,
    bool BaseHasFill)
{
    /// <summary>支撑熨烫（<c>support_ironing</c> 且有顶部界面层）：组装时按层留下顶部接触区待熨烫（<see cref="SupportLayer.IronArea"/>）。</summary>
    public bool Ironing { get; init; }

    internal Infill.Lightning.LightningParameters? BambuLightning { get; init; }

    public bool Bambu => Growth.Bambu;

    /// <summary>平滑与避碰的迭代上限 100〔Lix：TreeSupport3D.cpp〕。</summary>
    internal const int SmoothIterations = 100;

    /// <summary>推开时多留 0.1 mm、每次推开 ≤ 0.5 mm、每次平滑 ≤ 0.2 mm〔Lix：TreeSupport3D.cpp〕。</summary>
    internal const long CollisionExtraGapNm = 100_000;
    internal const long MaxNudgeCollisionNm = 500_000;
    internal const long MaxNudgeSmoothingNm = 200_000;

    /// <summary>拉普拉斯平滑系数 0.5〔Lix：TreeSupport3D.cpp〕。</summary>
    internal const double SmoothingFactor = 0.5;

    /// <summary>成管的圆离散弦高 0.015 mm〔Lix〕。</summary>
    internal const double TubeChordNm = 15_000;

    internal const long BaseSimplifyNm = 30_000;

    internal const long OverlapToleranceNm = 5_000;

    internal const long DoubleWallHeightNm = 100_000_000;

    public CommonSupportParameters Common => Growth.Common;

    public OrganicTreeParameters Tree => Growth.Tree;

    /// <summary>基体（树身、过渡层）的逻辑耗材；null 为跟随当前。</summary>
    public FilamentId? BaseFilament => SupportFilament > 0 ? FilamentId.FromConfigExtruder(SupportFilament) : null;

    /// <summary>接触、界面、底部接触的逻辑耗材；null 为跟随当前。</summary>
    public FilamentId? InterfaceFilamentId => InterfaceFilament > 0 ? FilamentId.FromConfigExtruder(InterfaceFilament) : null;
}

/// <summary>一个复用组的支撑报告：生长统计与未获支撑的悬垂、平滑迭代次数、根部向下补层的层数。</summary>
public sealed record OrganicSupportReport(
    ObjectIndex ObjectIndex,
    InstanceIndex Reference,
    TreeGrowthStats Growth,
    IReadOnlyList<UnsupportedOverhang> Unsupported,
    int SmoothingIterations,
    int RootExtensionLayers,
    IReadOnlyList<KernelFallback> KernelFallbacks)
{
    /// <summary>原版会长树（见 <see cref="SupportPlan.OrganicTreeGroups"/>）。</summary>
    public bool Trees { get; init; }

    /// <summary>不重叠断言在生产中削过的层（严格模式恒为空）；每层一条 <c>E-SELFCHECK.support_overlap</c>。</summary>
    public IReadOnlyList<SupportOverlapTrim> Trimmed { get; init; } = [];
}

/// <summary>Clipper1 兼容通道的一组退回：库抛异常、改走现有内核的层号（未知为 −1）、运算名与次数；每组一条 <c>W-SUP-002</c>。</summary>
public readonly record struct KernelFallback(int Layer, string Operation, int Count);

/// <summary>
/// 不重叠断言（S-SUP-001 第 6 节第 2 条）在生产中削过的一层（ADR-057 4.2 <c>E-SELFCHECK.support_overlap</c>）：支撑层号（从 0 起，与断言报错用的同一编号）、
/// 层顶 Z（nm）与削掉的面积（nm²）。
/// </summary>
public readonly record struct SupportOverlapTrim(int Layer, long PrintZNm, double AreaNm2);

/// <summary>有机树支撑的结果（P6s 内部形态）：支撑层集合（按（物体，实例）升序、任务坐标）与各复用组的报告。</summary>
public sealed record OrganicSupportResult(SupportPlan Plan, IReadOnlyList<OrganicSupportReport> Reports);

/// <summary>参照实例坐标下一个复用组的支撑层（组装之后、平移复用之前；S5 内部）。</summary>
internal sealed record GroupSupport(SupportReuseGroup Group, IReadOnlyList<SupportLayer> Layers, OrganicSupportReport Report);

/// <summary>一个复用组出线前的中间结果（物体坐标）：组装后的层、第 0 层基体在首层法兰外扩前的区域（多层筏时为空）、层网格、物体坐标原点、悬垂与生长 / 成形结果（报告用）、生效的支撑设置与 Clipper1 通道。</summary>
internal sealed record GroupBuild(
    SupportReuseGroup Group, OrganicSupport.ObjectSettings Settings, List<SupportLayer> Layers, PolygonSet Layer0Body, LayerSet Grid, Point2 Frame,
    OverhangResult Overhangs, TreeGrowthResult Trees, TreeShaping.Shaped Shaped, OrganicSupportSettings Support, Geo.Region.Clipper.Clipper1Channel Clipper1)
{
    /// <summary>不重叠断言在生产中削过的层（<see cref="SupportAssembly.Assemble"/>）。</summary>
    internal IReadOnlyList<SupportOverlapTrim> Trimmed { get; init; } = [];
}
