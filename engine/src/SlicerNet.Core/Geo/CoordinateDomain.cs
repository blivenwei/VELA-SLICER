namespace SlicerNet.Core.Geo;

/// <summary>允许域：|x|, |y|, |z| &lt; 2^31 nm。全部几何算法只保证在域内正确。</summary>
public static class CoordinateDomain
{
    /// <summary>开区间上界 2^31。</summary>
    public const long Limit = 1L << 31;

    public static bool Contains(long value) => value > -Limit && value < Limit;

    public static bool Contains(Point2 p) => Contains(p.X) && Contains(p.Y);

    public static bool Contains(Point3 p) => Contains(p.X) && Contains(p.Y) && Contains(p.Z);
}
