namespace SlicerNet.Core.Geo.Arcs;

/// <summary>圆弧方向〔Lix 3bd21e04：Circle.hpp〕。</summary>
internal enum ArcDirection : byte
{
    Unknown,

    Ccw,

    Cw,
}

/// <summary>移动类型：直线（G0/G1）或圆弧（G2/G3）〔Lix 3bd21e04：ArcFitter.hpp〕。</summary>
internal enum EMovePathType : byte
{
    NoopMove,

    LinearMove,

    ArcMoveCw,

    ArcMoveCcw,
}
