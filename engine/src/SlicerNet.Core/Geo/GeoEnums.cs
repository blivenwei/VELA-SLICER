namespace SlicerNet.Core.Geo;

public enum SegmentRelation
{
    /// <summary>无公共点。</summary>
    Disjoint = 0,

    /// <summary>内部在唯一一点交叉，该点不是任一线段的端点。</summary>
    ProperCross = 1,

    /// <summary>恰有一个公共点，且它是至少一条线段的端点（含 T 形、端点相接、共线端点相接）。</summary>
    Touch = 2,

    /// <summary>共线且公共部分长度大于 0。</summary>
    CollinearOverlap = 3,
}

public enum Containment
{
    Outside = 0,
    OnBoundary = 1,
    Inside = 2,
}

/// <summary>填充规则：按卷绕数 w 判定点是否在区域内。</summary>
public enum FillRule
{
    /// <summary>w ≠ 0（默认）。</summary>
    NonZero = 0,

    /// <summary>w 为奇数。</summary>
    EvenOdd = 1,

    Positive = 2,

    /// <summary>w &lt; 0。</summary>
    Negative = 3,
}

/// <summary>环在多边形中的角色：外轮廓逆时针、孔顺时针。</summary>
public enum RingRole
{
    Outer = 0,
    Hole = 1,
}
