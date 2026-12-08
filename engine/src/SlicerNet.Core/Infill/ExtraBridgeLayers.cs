using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Infill;

/// <summary>
/// <c>enable_extra_bridge_layer</c> 的取值〔Lix `PrintConfig.cpp`〕：外部桥、内部桥各自是否多出第二层。
/// </summary>
[System.Flags]
public enum ExtraBridgeLayer : byte
{
    /// <summary><c>disabled</c>（缺省）。</summary>
    None = 0,

    /// <summary><c>external_bridge_only</c>：外部桥（底面桥）上方再出一层底面桥。</summary>
    External = 1,

    /// <summary><c>internal_bridge_only</c>：内部桥上方再出一层内部桥，桥向转 90°。</summary>
    Internal = 2,

    /// <summary><c>apply_to_all</c>。</summary>
    All = External | Internal,
}

/// <summary>
/// <c>dont_filter_internal_bridges</c> 的取值〔Lix 3bd21e04 `PrintConfig.cpp`、`PrintConfig.hpp`〕。
/// </summary>
public enum InternalBridgeFilter : byte
{
    /// <summary><c>disabled</c>（缺省）：过滤倍数 3，小块部分支撑的悬空不出桥。</summary>
    Disabled = 0,

    /// <summary><c>limited</c>：过滤倍数 1，其余同 disabled。</summary>
    Limited = 1,

    /// <summary><c>nofilter</c>：过滤倍数 1，不按面积过滤，悬空部分外扩 4 倍线距直接作候选。</summary>
    NoFilter = 2,
}

/// <summary>额外桥接层的外部桥一支〔Lix `PrintObject.cpp`〕。</summary>
internal static class ExtraBridgeLayers
{
    /// <summary>本区域开了外部额外层且有底面层（底层数为 0 时原版底面改作稀疏，额外层无效）。</summary>
    public static bool ExternalOn(in InfillParameters p) => (p.ExtraBridgeLayer & ExtraBridgeLayer.External) != 0 && p.BottomShells >= 1;

    /// <summary>过滤距离 D = 外墙线宽 + (wall_loops − 1)·内墙线宽（线宽，不是线距）。</summary>
    public static long FilterNm(in InfillParameters p) => p.OuterWallWidthNm + (long)System.Math.Max(0, p.WallLoops - 1) * p.InnerWallWidthNm;

    /// <summary>
    /// 第 k 层新增的底面桥：重叠 = opening((R − 顶 − 底) ∩ B, D) − (顶 ⊕ D)，B 为第 k − 1 层的底面桥（调用方给出，已开运算）。
    /// <paramref name="area"/> 为本层截面 R，<paramref name="top"/>、<paramref name="bottom"/> 为本层已分好的顶面（含扩展）与底面。B 为空时返回空。
    /// </summary>
    public static PolygonSet External(InfillGeometry geo, PolygonSet area, PolygonSet top, PolygonSet bottom, PolygonSet bridgeBelow, in InfillParameters p)
    {
        if (bridgeBelow.Count == 0 || area.Count == 0)
        {
            return PolygonSet.Empty;
        }

        long d = FilterNm(p);
        PolygonSet inner = geo.Diff(area, geo.Union([top, bottom]));
        PolygonSet overlap = geo.Inter(inner, bridgeBelow);
        if (overlap.Count == 0)
        {
            return PolygonSet.Empty;
        }

        overlap = geo.OffsetMiter(geo.OffsetMiter(overlap, -d), d);
        return top.Count > 0 && overlap.Count > 0 ? geo.Diff(overlap, geo.OffsetMiter(top, d)) : overlap;
    }

    /// <summary>
    /// 第 k − 1 层的底面桥 opening(U_{k−1} − U_{k−2}, w_ext/10)（各区域之并）；第 k − 1 层为首层（没有 U_{k−2}）时首层底面不算桥，返回空。
    /// </summary>
    public static PolygonSet BridgeBelow(InfillGeometry geo, PolygonSet lower, PolygonSet? lower2, in InfillParameters p)
    {
        if (lower2 is null || lower.Count == 0)
        {
            return PolygonSet.Empty;
        }

        long d = (long)Numerics.Rounding.HalfUp(p.OuterWallWidthNm, 10);
        PolygonSet b = geo.Diff(lower, lower2);
        return d <= 0 || b.Count == 0 ? b : geo.OffsetMiter(geo.OffsetMiter(b, -d), d);
    }
}
