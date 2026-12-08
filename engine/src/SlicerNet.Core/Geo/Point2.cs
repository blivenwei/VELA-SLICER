using System;

namespace SlicerNet.Core.Geo;

/// <summary>二维整数点，坐标单位 1 nm。比较为 (X, Y) 字典序。</summary>
public readonly record struct Point2(long X, long Y) : IComparable<Point2>
{
    public int CompareTo(Point2 other)
    {
        int c = X.CompareTo(other.X);
        return c != 0 ? c : Y.CompareTo(other.Y);
    }

    public static bool operator <(Point2 left, Point2 right) => left.CompareTo(right) < 0;

    public static bool operator >(Point2 left, Point2 right) => left.CompareTo(right) > 0;

    public static bool operator <=(Point2 left, Point2 right) => left.CompareTo(right) <= 0;

    public static bool operator >=(Point2 left, Point2 right) => left.CompareTo(right) >= 0;
}

/// <summary>三维整数点，坐标单位 1 nm，Z 与 X/Y 同一格。比较为 (X, Y, Z) 字典序。</summary>
public readonly record struct Point3(long X, long Y, long Z) : IComparable<Point3>
{
    public int CompareTo(Point3 other)
    {
        int c = X.CompareTo(other.X);
        if (c != 0)
        {
            return c;
        }

        c = Y.CompareTo(other.Y);
        return c != 0 ? c : Z.CompareTo(other.Z);
    }

    public static bool operator <(Point3 left, Point3 right) => left.CompareTo(right) < 0;

    public static bool operator >(Point3 left, Point3 right) => left.CompareTo(right) > 0;

    public static bool operator <=(Point3 left, Point3 right) => left.CompareTo(right) <= 0;

    public static bool operator >=(Point3 left, Point3 right) => left.CompareTo(right) >= 0;
}
