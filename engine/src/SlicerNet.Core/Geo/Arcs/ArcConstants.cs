namespace SlicerNet.Core.Geo.Arcs;

/// <summary>圆弧拟合用到的原版常量〔Lix 3bd21e04：libslic3r.h、Circle.hpp、Circle.cpp、GCode/WipeTower.cpp〕。缩放写成与原版相同的双精度除法式（<c>scale_(v) = v /
/// SCALING_FACTOR</c>），不手抄结果值。</summary>
internal static class ArcConstants
{
    public const double ScalingFactor = 0.000001;

    public const double Epsilon = 1e-4;

    public const double ScaledEpsilon = Epsilon / ScalingFactor;

    public const double ZeroTolerance = 0.000005;

    public const double ParallelAreaThreshold = 0.0001;

    public const double DefaultScaledMaxRadius = 2000 / ScalingFactor;

    public const double DefaultScaledResolution = 0.05 / ScalingFactor;

    public const double DefaultArcLengthPercentTolerance = 0.05;

    public const double ScaledResolution = 0.0125 / ScalingFactor;

    /// <summary>稀疏填充的拟合容差。</summary>
    public const double ScaledSparseInfillResolution = 0.04 / ScalingFactor;

    /// <summary>支撑的拟合容差。</summary>
    public const double ScaledSupportResolution = 0.0375 / ScalingFactor;

    /// <summary>擦料塔的拟合容差（WipeTower.cpp / WipeTower2.cpp 各自定义，值相同）。</summary>
    public const double ScaledWipeTowerResolution = 0.1 / ScalingFactor;
}
