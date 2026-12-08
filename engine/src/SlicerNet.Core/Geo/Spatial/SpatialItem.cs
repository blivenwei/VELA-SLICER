namespace SlicerNet.Core.Geo.Spatial;

public enum SpatialKind : byte
{
    /// <summary>点：A = B。</summary>
    Point = 0,

    /// <summary>闭线段 AB；两端点相同时按点处理。</summary>
    Segment = 1,

    /// <summary>轴对齐闭包围盒：A = min，B = max（宽或高可以为 0）。</summary>
    Box = 2,
}

/// <summary>索引对象：（种类，序号，几何）。序号非负、索引内唯一。</summary>
public readonly record struct SpatialItem(SpatialKind Kind, int Id, Point2 A, Point2 B)
{
    public static SpatialItem OfPoint(int id, Point2 p) => new(SpatialKind.Point, id, p, p);

    public static SpatialItem OfSegment(int id, Point2 a, Point2 b) => new(SpatialKind.Segment, id, a, b);

    public static SpatialItem OfBox(int id, Point2 min, Point2 max) => new(SpatialKind.Box, id, min, max);
}
