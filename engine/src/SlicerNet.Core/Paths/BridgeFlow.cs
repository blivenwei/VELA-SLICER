using System;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Paths;

/// <summary>
/// 桥流量 <c>bridge_flow</c>（比值 r）的截面换算〔照 Lix `LayerRegion.cpp` `bridging_flow`、`Flow.cpp` `with_flow_ratio` / `with_cross_section`，读码后自行实现〕：
/// 原版只在截面上施加 r，写出器不另乘（`GCode.cpp` 无此系数）。
/// 厚桥线径乘 √r；非厚桥保持线距、按截面 × r 重求线宽（截面增大到超出线距时改增截面高）。填充、悬垂墙写出与悬垂额外外墙共用。
/// </summary>
internal static class BridgeFlow
{
    /// <summary>原版 <c>Flow</c> 的截面比较容差（`Flow.cpp` EPSILON = 1e-4）。</summary>
    private const double Epsilon = 1e-4;

    /// <summary>厚桥线径 d·√r（r ≤ 0 时不乘，照原版 `LayerRegion.cpp`）；r = 1 时原值返回。</summary>
    internal static long ThickDiameterNm(long diameterNm, double ratio)
    {
        if (!(ratio > 0) || ratio == 1)
        {
            return diameterNm;
        }

        return LengthConversion.FromMm(diameterNm / 1e6 * Math.Sqrt(ratio)).Value;
    }

    /// <summary>
    /// 非厚桥：线宽 w、截面高 h（圆角矩形，线距 s = w − h·(1 − π/4)）的截面乘 r 后的线宽、截面高与线距（mm）〔照 Lix `Flow.cpp`〕。
    /// 截面变大：保持线距 s，改增截面高。截面变小：线宽减 (A − A′) ÷ h，线距按新线宽重求（原版 <c>with_width</c>）；
    /// 新线宽不大于 h 时线宽与截面高都取 √(A′/π)、线距仍为 s。差在容差内不变。
    /// </summary>
    internal static (double WidthMm, double HeightMm, double SpacingMm) WithFlowRatio(double widthMm, double heightMm, double spacingMm, double ratio)
    {
        const double gamma = 1 - (0.25 * Math.PI);
        double area = heightMm * spacingMm;
        double areaNew = area * ratio;
        if (areaNew > area + Epsilon)
        {
            double fullSpacing = areaNew / heightMm;
            if (fullSpacing > spacingMm)
            {
                double height = areaNew / spacingMm;
                return (spacingMm + (height * gamma), height, spacingMm);
            }

            double w = (area / heightMm) + (heightMm * gamma);
            return (w, heightMm, w - (heightMm * gamma));
        }

        if (areaNew < area - Epsilon)
        {
            double widthNew = widthMm - ((area - areaNew) / heightMm);
            double dmr = Math.Sqrt(areaNew / Math.PI);
            return widthNew > heightMm ? (widthNew, heightMm, widthNew - (heightMm * gamma)) : (dmr, dmr, spacingMm);
        }

        return (widthMm, heightMm, spacingMm);
    }

    /// <summary>
    /// 非厚桥路径（nm）：返回换算后的线宽、截面高，以及线距是否随线宽重求（<c>Respaced</c>：截面变小的常规一支）。r = 1 时原值、不重求。
    /// 重求时由调用方直接用新线宽排线（线距 = 新线宽 − h·(1 − π/4)）；否则按原线宽排线、出线时换截面。
    /// </summary>
    internal static (long WidthNm, long HeightNm, bool Respaced) FlatNm(long widthNm, long heightNm, double ratio)
    {
        if (ratio == 1)
        {
            return (widthNm, heightNm, false);
        }

        double w = widthNm / 1e6, h = heightNm / 1e6, s0 = w - (h * (1 - (0.25 * Math.PI)));
        (double nw, double nh, double ns) = WithFlowRatio(w, h, s0, ratio);
        return (LengthConversion.FromMm(nw).Value, LengthConversion.FromMm(nh).Value, ns != s0);
    }
}
