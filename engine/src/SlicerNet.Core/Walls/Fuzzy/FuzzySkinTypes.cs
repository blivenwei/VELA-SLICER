using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Walls.Fuzzy;

/// <summary>绒毛皮作用的墙（配置键 <c>fuzzy_skin</c>）。</summary>
internal enum FuzzySkinType
{
    /// <summary><c>none</c>。</summary>
    None,

    /// <summary><c>external</c>：只外轮廓的最外圈。</summary>
    External,

    /// <summary><c>hole</c>：只孔的最外圈。</summary>
    Hole,

    /// <summary><c>all</c>：外轮廓与孔的最外圈。</summary>
    All,

    /// <summary><c>allwalls</c>：全部墙圈。</summary>
    AllWalls,

    /// <summary><c>disabled_fuzzy</c>。</summary>
    DisabledFuzzy,
}

/// <summary>噪声类型（配置键 <c>fuzzy_skin_noise_type</c>）。</summary>
internal enum FuzzyNoiseType
{
    /// <summary><c>classic</c>：均匀随机（原版 <c>UniformNoise</c>）。</summary>
    Classic,

    /// <summary><c>perlin</c>。</summary>
    Perlin,

    /// <summary><c>billow</c>。</summary>
    Billow,

    /// <summary><c>ridgedmulti</c>。</summary>
    RidgedMulti,

    /// <summary><c>voronoi</c>。</summary>
    Voronoi,

    /// <summary><c>ripple</c>：沿弧长的正弦波（确定性，不取随机数）。</summary>
    Ripple,
}

/// <summary>绒毛皮方式（配置键 <c>fuzzy_skin_mode</c>）。</summary>
internal enum FuzzySkinMode
{
    /// <summary><c>displacement</c>：点沿法向位移。</summary>
    Displacement,

    /// <summary><c>extrusion</c>：只改线宽（仅变线宽墙）。</summary>
    Extrusion,

    /// <summary><c>combined</c>：线宽与位移各半（仅变线宽墙）。</summary>
    Combined,
}

/// <summary>
/// 一个区域的绒毛皮配置值，单位照配置（mm、百分数），由集成方从区域配置读取后交给 <see cref="FuzzySkinConfig.From"/>。
/// </summary>
/// <param name="Type"><c>fuzzy_skin</c>。</param>
/// <param name="ThicknessMm"><c>fuzzy_skin_thickness</c>（mm）。</param>
/// <param name="PointDistanceMm"><c>fuzzy_skin_point_distance</c>（mm）。</param>
/// <param name="FirstLayer"><c>fuzzy_skin_first_layer</c>。</param>
/// <param name="NoiseType"><c>fuzzy_skin_noise_type</c>。</param>
/// <param name="NoiseScale"><c>fuzzy_skin_scale</c>（mm）。</param>
/// <param name="NoiseOctaves"><c>fuzzy_skin_octaves</c>。</param>
/// <param name="NoisePersistence"><c>fuzzy_skin_persistence</c>。</param>
/// <param name="Mode"><c>fuzzy_skin_mode</c>。</param>
/// <param name="RipplesPerLayer"><c>fuzzy_skin_ripples_per_layer</c>。</param>
/// <param name="RippleOffsetPercent"><c>fuzzy_skin_ripple_offset</c>（百分数的数值，50% 即 50）。</param>
/// <param name="LayersBetweenRippleOffset"><c>fuzzy_skin_layers_between_ripple_offset</c>。</param>
internal readonly record struct FuzzySkinRegionSettings(
    FuzzySkinType Type,
    double ThicknessMm,
    double PointDistanceMm,
    bool FirstLayer,
    FuzzyNoiseType NoiseType,
    double NoiseScale,
    int NoiseOctaves,
    double NoisePersistence,
    FuzzySkinMode Mode,
    int RipplesPerLayer,
    double RippleOffsetPercent,
    int LayersBetweenRippleOffset)
{
    public static bool TryParseType(string text, out FuzzySkinType value)
    {
        value = text switch
        {
            "none" => FuzzySkinType.None,
            "external" => FuzzySkinType.External,
            "hole" => FuzzySkinType.Hole,
            "all" => FuzzySkinType.All,
            "allwalls" => FuzzySkinType.AllWalls,
            "disabled_fuzzy" => FuzzySkinType.DisabledFuzzy,
            _ => (FuzzySkinType)(-1),
        };
        return (int)value >= 0;
    }

    public static bool TryParseNoiseType(string text, out FuzzyNoiseType value)
    {
        value = text switch
        {
            "classic" => FuzzyNoiseType.Classic,
            "perlin" => FuzzyNoiseType.Perlin,
            "billow" => FuzzyNoiseType.Billow,
            "ridgedmulti" => FuzzyNoiseType.RidgedMulti,
            "voronoi" => FuzzyNoiseType.Voronoi,
            "ripple" => FuzzyNoiseType.Ripple,
            _ => (FuzzyNoiseType)(-1),
        };
        return (int)value >= 0;
    }

    public static bool TryParseMode(string text, out FuzzySkinMode value)
    {
        value = text switch
        {
            "displacement" => FuzzySkinMode.Displacement,
            "extrusion" => FuzzySkinMode.Extrusion,
            "combined" => FuzzySkinMode.Combined,
            _ => (FuzzySkinMode)(-1),
        };
        return (int)value >= 0;
    }
}

/// <summary>
/// 原版 <c>FuzzySkinConfig</c>：厚度与点距为 nm 整数，其余照配置。
/// 相等比较照原版 <c>operator==</c>：比较除 <see cref="LayerId"/> 以外的全部字段（double 用 ==）。
/// </summary>
internal readonly struct FuzzySkinConfig : IEquatable<FuzzySkinConfig>
{
    public FuzzySkinType Type { get; init; }

    /// <summary>噪声幅度（nm，原版 coord_t）。</summary>
    public long Thickness { get; init; }

    /// <summary>新点平均间距（nm，原版 coord_t）。</summary>
    public long PointDistance { get; init; }

    public bool FuzzyFirstLayer { get; init; }

    public FuzzyNoiseType NoiseType { get; init; }

    public double NoiseScale { get; init; }

    public int NoiseOctaves { get; init; }

    public double NoisePersistence { get; init; }

    public FuzzySkinMode Mode { get; init; }

    public int RipplesPerLayer { get; init; }

    /// <summary>百分数的数值（50% 即 50）。</summary>
    public double RippleOffset { get; init; }

    public int LayersBetweenRippleOffset { get; init; }

    /// <summary>所在层号（只用于波纹的相位，不参与相等比较）。</summary>
    public int LayerId { get; init; }

    /// <summary>由区域配置值构造：厚度、点距照原版 <c>scaled&lt;coord_t&gt;</c> = (coord_t)(mm / SCALING_FACTOR)，截断取整，SCALING_FACTOR = 1e-6（本引擎 nm 格）。</summary>
    public static FuzzySkinConfig From(in FuzzySkinRegionSettings s, int layerId) => new()
    {
        Type = s.Type,
        Thickness = FuzzySkin.ScaledCoord(s.ThicknessMm),
        PointDistance = FuzzySkin.ScaledCoord(s.PointDistanceMm),
        FuzzyFirstLayer = s.FirstLayer,
        NoiseType = s.NoiseType,
        NoiseScale = s.NoiseScale,
        NoiseOctaves = s.NoiseOctaves,
        NoisePersistence = s.NoisePersistence,
        Mode = s.Mode,
        RipplesPerLayer = s.RipplesPerLayer,
        RippleOffset = s.RippleOffsetPercent,
        LayersBetweenRippleOffset = s.LayersBetweenRippleOffset,
        LayerId = layerId,
    };

    public static bool operator ==(FuzzySkinConfig left, FuzzySkinConfig right) => left.Equals(right);

    public static bool operator !=(FuzzySkinConfig left, FuzzySkinConfig right) => !left.Equals(right);

    public bool Equals(FuzzySkinConfig other) =>
        Type == other.Type
        && Thickness == other.Thickness
        && PointDistance == other.PointDistance
        && FuzzyFirstLayer == other.FuzzyFirstLayer
        && NoiseType == other.NoiseType
        && NoiseScale == other.NoiseScale
        && NoiseOctaves == other.NoiseOctaves
        && NoisePersistence == other.NoisePersistence
        && Mode == other.Mode
        && RipplesPerLayer == other.RipplesPerLayer
        && RippleOffset == other.RippleOffset
        && LayersBetweenRippleOffset == other.LayersBetweenRippleOffset;

    public override bool Equals(object? obj) => obj is FuzzySkinConfig other && Equals(other);

    public override int GetHashCode() =>
        unchecked(((int)Type * 31) + (Thickness.GetHashCode() * 17) + PointDistance.GetHashCode() + ((int)NoiseType * 7) + NoiseOctaves);
}

/// <summary>
/// 切分后的一个结点。<paramref name="Clipped"/> 为真表示本点到下一点的线段在裁剪区内（或边上）；<paramref name="SrcIdx"/> ≥ 0 为原路径点号，
/// 新交点为 −(1 + 所在原边起点号)。
/// </summary>
internal readonly record struct SplitLineJunction(Point2 P, bool Clipped, long SrcIdx)
{
    public bool IsSrc => SrcIdx >= 0;

    public int GetSrcIndex() => IsSrc ? (int)SrcIdx : (int)(-SrcIdx - 1);
}

/// <summary>
/// 绒毛皮用到的区域运算（由集成方实现，按原版 <c>ClipperUtils</c> 口径；本移植不自选后端）。带孔多边形表（原版 <c>ExPolygons</c>）
/// 用 <see cref="Polygon"/> 的有序表表示，次序即原版容器次序。
/// </summary>
internal interface IFuzzyGeometry
{
    public List<Polygon> OffsetEx(IReadOnlyList<Polygon> expolygons, float delta);

    public List<Polygon> UnionEx(IReadOnlyList<Polygon> expolygons);

    public List<Polygon> DiffEx(IReadOnlyList<Polygon> subject, IReadOnlyList<Polygon> clip);

    public List<Polygon> IntersectionEx(IReadOnlyList<Polygon> subject, IReadOnlyList<Polygon> clip);

    /// <summary>
    /// 原版 <c>Algorithm::split_line(path, clip, closed)</c>：无交时返回空表。原版靠带 Z 的 Clipper1（<c>ClipperLib_Z</c>，ZFill 回调）求交，
    /// 本引擎的 Clipper1 未开 <c>use_xyz</c>，故由集成方提供。
    /// </summary>
    public List<SplitLineJunction> SplitLine(IReadOnlyList<Point2> path, IReadOnlyList<Polygon> clip, bool closed);
}

internal sealed record FuzzyRegion(FuzzySkinConfig Config, List<Polygon> Area);

/// <summary>参与归组的一个区域：配置值与该区域本层切片面（带孔多边形，按面次序）。</summary>
internal sealed record FuzzyRegionInput(FuzzySkinRegionSettings Settings, IReadOnlyList<Polygon> Surfaces);

/// <summary>
/// 原版 <c>PerimeterGenerator</c> 中绒毛皮读写的成员（最小输入输出形状，集成方从墙生成上下文填写）。
/// 输入：<see cref="LayerId"/>、<see cref="SliceZ"/>（mm）、<see cref="LayerHeight"/>（mm）、<see cref="ExtPerimeterScaledWidth"/>
/// （外墙流 <c>scaled_width()</c>，nm）、<see cref="LowerSlices"/>（下层切片，首层为 null）、<see cref="Geometry"/>、<see cref="Random"/>。
/// <see cref="FuzzySkin.GroupRegionByFuzzify"/> 写 <see cref="RegionsByFuzzify"/>、<see cref="FuzzySupportedArea"/>、<see cref="HasFuzzySkin"/>、<see cref="HasFuzzyHole"/>。
/// </summary>
internal sealed class FuzzyPerimeterContext
{
    public required int LayerId { get; init; }

    public required double SliceZ { get; init; }

    public required double LayerHeight { get; init; }

    public required long ExtPerimeterScaledWidth { get; init; }

    public IReadOnlyList<Polygon>? LowerSlices { get; init; }

    public required IFuzzyGeometry Geometry { get; init; }

    public required FuzzyRandom Random { get; init; }

    /// <summary>原版物体坐标系的原点在本引擎坐标中的位置（nm）：加绒毛时点先减去它。缺省 (0, 0)。</summary>
    public Point2 FrameOrigin { get; init; }

    public List<FuzzyRegion> RegionsByFuzzify { get; } = [];

    /// <summary>可加绒毛的、落在下层上的范围；null 表示不限制。</summary>
    public List<Polygon>? FuzzySupportedArea { get; set; }

    public bool HasFuzzySkin { get; set; }

    public bool HasFuzzyHole { get; set; }
}
