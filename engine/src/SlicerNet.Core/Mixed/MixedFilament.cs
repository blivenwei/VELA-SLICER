using System;

namespace SlicerNet.Core.Mixed;

/// <summary>混色行的分配方式〔Lix MixedFilament.hpp <c>MixedFilament::DistributionMode</c>〕。</summary>
internal enum MixedDistributionMode : byte
{
    /// <summary>按层节奏每层一种耗材。</summary>
    LayerCycle = 0,

    /// <summary>同层点彩（已退役，载入时归一为其他模式）。</summary>
    SameLayerPointillisme = 1,

    /// <summary>简单两色。</summary>
    Simple = 2,
}

/// <summary>
/// 由物理耗材组合成的虚拟“混色”耗材，字段与缺省值同 Lix〔Lix MixedFilament.hpp <c>MixedFilament</c>〕。
/// 可变引用类型；需要值拷贝时用 <see cref="Clone"/>，按原版 operator== 比较用 <see cref="RecipeEquals"/>。
/// </summary>
internal sealed class MixedFilament
{
    /// <summary>主导分量占比缺省值。</summary>
    public const float DefaultGradientDominant = 0.8f;

    /// <summary>少数分量占比缺省值。</summary>
    public const float DefaultGradientMinority = 0.2f;

    /// <summary>渐变起止的最小差值。</summary>
    public const float MinGradientDifference = 0.05f;

    /// <summary>分量 A（1 起始物理耗材号）。</summary>
    public uint ComponentA { get; set; } = 1;

    /// <summary>分量 B（1 起始物理耗材号）。</summary>
    public uint ComponentB { get; set; } = 2;

    /// <summary>持久行标识（重建列表时保持涂色分配稳定）。</summary>
    public ulong StableId { get; set; }

    /// <summary>层交替比 A。</summary>
    public int RatioA { get; set; } = 1;

    /// <summary>层交替比 B。</summary>
    public int RatioB { get; set; } = 1;

    /// <summary>分量 B 的混合百分比 [0, 100]。</summary>
    public int MixBPercent { get; set; } = 50;

    /// <summary>手工图案（'1' = A、'2' = B、'3'–'9' 直接物理号、[N] 两位号、逗号分隔每圈组）。</summary>
    public string ManualPattern { get; set; } = string.Empty;

    /// <summary>多色渐变分量号（紧凑编码，如 "123"；含 '/' 为扩展编码）。</summary>
    public string GradientComponentIds { get; set; } = string.Empty;

    /// <summary>多色渐变权重（'/' 连接，如 "50/25/25"）。</summary>
    public string GradientComponentWeights { get; set; } = string.Empty;

    /// <summary>早期原型的兼容标志。</summary>
    public bool PointillismAllFilaments { get; set; }

    /// <summary>分配方式（<see cref="MixedDistributionMode"/> 的整数值）。</summary>
    public int DistributionMode { get; set; } = (int)MixedDistributionMode.Simple;

    /// <summary>本行 Local-Z 子层上限，0 = 不限。</summary>
    public int LocalZMaxSublayers { get; set; }

    /// <summary>是否启用渐变。</summary>
    public bool GradientEnabled { get; set; }

    /// <summary>渐变起点占比。</summary>
    public float GradientStart { get; set; } = DefaultGradientDominant;

    /// <summary>渐变终点占比。</summary>
    public float GradientEnd { get; set; } = DefaultGradientMinority;

    /// <summary>整层取分量 A 时的额外 XY 偏移（mm，正值内缩）。</summary>
    public float ComponentASurfaceOffset { get; set; }

    /// <summary>整层取分量 B 时的额外 XY 偏移（mm，正值内缩）。</summary>
    public float ComponentBSurfaceOffset { get; set; }

    /// <summary>是否可分配。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>界面已删除（隐藏）。</summary>
    public bool Deleted { get; set; }

    /// <summary>用户自建行。</summary>
    public bool Custom { get; set; }

    /// <summary>源自自动生成的配对（编辑后仍保持）。</summary>
    public bool OriginAuto { get; set; }

    /// <summary>创建本行的界面模式（-1 未知，0 比例，1 循环，2 匹配，3 渐变）。</summary>
    public int UiMode { get; set; } = -1;

    /// <summary>计算出的显示色 "#RRGGBB"。</summary>
    public string DisplayColor { get; set; } = string.Empty;

    /// <summary>逐字段值拷贝。</summary>
    public MixedFilament Clone() => (MixedFilament)MemberwiseClone();

    /// <summary>全部字段相同，不带容差。</summary>
    internal bool SameAs(MixedFilament o) =>
        ComponentA == o.ComponentA && ComponentB == o.ComponentB && StableId == o.StableId && RatioA == o.RatioA && RatioB == o.RatioB && MixBPercent == o.MixBPercent
        && ManualPattern == o.ManualPattern && GradientComponentIds == o.GradientComponentIds && GradientComponentWeights == o.GradientComponentWeights
        && PointillismAllFilaments == o.PointillismAllFilaments && DistributionMode == o.DistributionMode && LocalZMaxSublayers == o.LocalZMaxSublayers
        && GradientEnabled == o.GradientEnabled && GradientStart.Equals(o.GradientStart) && GradientEnd.Equals(o.GradientEnd)
        && ComponentASurfaceOffset.Equals(o.ComponentASurfaceOffset) && ComponentBSurfaceOffset.Equals(o.ComponentBSurfaceOffset)
        && Enabled == o.Enabled && Deleted == o.Deleted && Custom == o.Custom && OriginAuto == o.OriginAuto && UiMode == o.UiMode && DisplayColor == o.DisplayColor;

    /// <summary>
    /// 原版 operator==〔Lix MixedFilament.hpp〕：渐变起止容差 1e-4、表面偏移容差 1e-6，不比较显示色。
    /// </summary>
    public bool RecipeEquals(MixedFilament rhs)
    {
        ArgumentNullException.ThrowIfNull(rhs);
        const float SurfaceOffsetEpsilon = 1e-6f;
        const float GradientEpsilon = 1e-4f;
        return ComponentA == rhs.ComponentA
            && ComponentB == rhs.ComponentB
            && StableId == rhs.StableId
            && RatioA == rhs.RatioA
            && RatioB == rhs.RatioB
            && MixBPercent == rhs.MixBPercent
            && string.Equals(ManualPattern, rhs.ManualPattern, StringComparison.Ordinal)
            && string.Equals(GradientComponentIds, rhs.GradientComponentIds, StringComparison.Ordinal)
            && string.Equals(GradientComponentWeights, rhs.GradientComponentWeights, StringComparison.Ordinal)
            && PointillismAllFilaments == rhs.PointillismAllFilaments
            && DistributionMode == rhs.DistributionMode
            && LocalZMaxSublayers == rhs.LocalZMaxSublayers
            && GradientEnabled == rhs.GradientEnabled
            && MathF.Abs(GradientStart - rhs.GradientStart) <= GradientEpsilon
            && MathF.Abs(GradientEnd - rhs.GradientEnd) <= GradientEpsilon
            && MathF.Abs(ComponentASurfaceOffset - rhs.ComponentASurfaceOffset) <= SurfaceOffsetEpsilon
            && MathF.Abs(ComponentBSurfaceOffset - rhs.ComponentBSurfaceOffset) <= SurfaceOffsetEpsilon
            && Enabled == rhs.Enabled
            && Deleted == rhs.Deleted
            && Custom == rhs.Custom
            && OriginAuto == rhs.OriginAuto
            && UiMode == rhs.UiMode;
    }
}
