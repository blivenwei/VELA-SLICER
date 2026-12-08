using System;

namespace SlicerNet.Core.Geo;

/// <summary>整数包围盒（nm）。空盒用 <see cref="IsEmpty"/> 表示。</summary>
public readonly record struct BoundingBox3(Point3 Min, Point3 Max)
{
    public static BoundingBox3 Empty { get; } =
        new(new Point3(long.MaxValue, long.MaxValue, long.MaxValue), new Point3(long.MinValue, long.MinValue, long.MinValue));

    public bool IsEmpty => Min.X > Max.X || Min.Y > Max.Y || Min.Z > Max.Z;

    public BoundingBox3 Include(Point3 p) => new(
        new Point3(Math.Min(Min.X, p.X), Math.Min(Min.Y, p.Y), Math.Min(Min.Z, p.Z)),
        new Point3(Math.Max(Max.X, p.X), Math.Max(Max.Y, p.Y), Math.Max(Max.Z, p.Z)));

    public BoundingBox3 Union(BoundingBox3 other) =>
        other.IsEmpty ? this : IsEmpty ? other : Include(other.Min).Include(other.Max);
}

/// <summary>二维整数包围盒（nm）。</summary>
public readonly record struct BoundingBox2(Point2 Min, Point2 Max)
{
    public static BoundingBox2 Empty { get; } =
        new(new Point2(long.MaxValue, long.MaxValue), new Point2(long.MinValue, long.MinValue));

    public bool IsEmpty => Min.X > Max.X || Min.Y > Max.Y;

    public BoundingBox2 Include(Point2 p) => new(
        new Point2(Math.Min(Min.X, p.X), Math.Min(Min.Y, p.Y)),
        new Point2(Math.Max(Max.X, p.X), Math.Max(Max.Y, p.Y)));

    public static BoundingBox2 Of(ReadOnlySpan<Point2> points)
    {
        BoundingBox2 box = Empty;
        foreach (Point2 p in points)
        {
            box = box.Include(p);
        }

        return box;
    }
}
