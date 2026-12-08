using System;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.ToolChange;

/// <summary>塔旋转〔Lix Print.cpp、GCode.cpp〕：每点变换为 T(p) = o + R(θ)·(p − o)，o 为塔放置点（首层外形包围盒最小点），θ = <c>wipe_tower_rotation_angle</c>。90°
/// 的整数倍取精确值；其余 binary64，逐分量 HalfUp 到 nm。安全判定用旋转外缘的轴对齐包围盒（偏严）。</summary>
internal readonly record struct TowerRotation(Point2 Pivot, double Degrees)
{
    public bool IsIdentity => Degrees % 360.0 == 0;

    public Point2 Apply(Point2 p)
    {
        if (IsIdentity)
        {
            return p;
        }

        (double c, double s) = CosSin(Degrees);
        double dx = p.X - (double)Pivot.X, dy = p.Y - (double)Pivot.Y;
        return new Point2(Pivot.X + Round((dx * c) - (dy * s)), Pivot.Y + Round((dx * s) + (dy * c)));
    }

    public Point2[] Apply(ReadOnlySpan<Point2> pts)
    {
        var r = new Point2[pts.Length];
        for (int i = 0; i < pts.Length; i++)
        {
            r[i] = Apply(pts[i]);
        }

        return r;
    }

    /// <summary>向量 v 的旋转（不平移），用于写出器按偏移合成的塔内点。</summary>
    public (long X, long Y) ApplyVector(long vx, long vy)
    {
        if (IsIdentity)
        {
            return (vx, vy);
        }

        (double c, double s) = CosSin(Degrees);
        return (Round((vx * c) - (vy * s)), Round((vx * s) + (vy * c)));
    }

    /// <summary>矩形旋转后的四角（逆时针）。</summary>
    public Point2[] Corners(RectNm r) =>
        [Apply(new Point2(r.MinX, r.MinY)), Apply(new Point2(r.MaxX, r.MinY)), Apply(new Point2(r.MaxX, r.MaxY)), Apply(new Point2(r.MinX, r.MaxY))];

    /// <summary>矩形旋转后的轴对齐包围盒（含舍入余量 1 nm，保证是超集）。</summary>
    public RectNm Bounds(RectNm r)
    {
        if (IsIdentity)
        {
            return r;
        }

        long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
        foreach (Point2 q in Corners(r))
        {
            minX = Math.Min(minX, q.X);
            minY = Math.Min(minY, q.Y);
            maxX = Math.Max(maxX, q.X);
            maxY = Math.Max(maxY, q.Y);
        }

        return new RectNm(minX - 1, minY - 1, maxX + 1, maxY + 1);
    }

    private static (double Cos, double Sin) CosSin(double degrees)
    {
        double d = degrees % 360.0;
        if (d < 0)
        {
            d += 360.0;
        }

        return d switch
        {
            0 => (1, 0),
            90 => (0, 1),
            180 => (-1, 0),
            270 => (0, -1),
            _ => (Math.Cos(d * Math.PI / 180.0), Math.Sin(d * Math.PI / 180.0)),
        };
    }

    private static long Round(double v) => (long)Math.Floor(v + 0.5);
}
