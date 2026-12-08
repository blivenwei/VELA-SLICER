using System;
using SlicerNet.Core.Geo.SegmentVoronoi;

namespace SlicerNet.Core.Geo.Arcs;

/// <summary>
/// 圆（圆心 + 半径）与三点定圆、偏差检查〔Lix 3bd21e04：Circle.hpp、Circle.cpp；原版注明参照 ArcWelderLib〕。
/// 逐行照译：双精度运算顺序同原版；<c>Point(double, double)</c> 的 std::round 用 <see cref="MedialAxisGeometry.RoundHalfAway"/>，
/// 双精度赋给 coord_t 一律向零截断。
/// </summary>
internal struct Circle
{
    /// <summary>圆心（nm）。</summary>
    public Point2 Center;

    /// <summary>半径（nm）。</summary>
    public double Radius;

    public Circle(Point2 center, double radius)
    {
        Center = center;
        Radius = radius;
    }

    public readonly Point2 GetClosestPoint(Point2 input) => ClosestPoint(Center, Radius, input);

    public readonly double GetPolarRadians(Point2 p1) => PolarRadians(Center, p1);

    internal static Point2 ClosestPoint(Point2 center, double radius, Point2 input)
    {
        // Eigen normalized()：模平方 > 0 才除以模，否则原样返回。
        double vx = input.X - center.X;
        double vy = input.Y - center.Y;
        double z = (vx * vx) + (vy * vy);
        if (z > 0)
        {
            double n = Math.Sqrt(z);
            vx /= n;
            vy /= n;
        }

        return new Point2(center.X + (long)(vx * radius), center.Y + (long)(vy * radius));
    }

    internal static double PolarRadians(Point2 center, Point2 p1)
    {
        double polarRadians = Math.Atan2(p1.Y - center.Y, p1.X - center.X);
        if (polarRadians < 0)
        {
            polarRadians = (2.0 * Math.PI) + polarRadians;
        }

        return polarRadians;
    }

    /// <summary>三点定圆〔<c>try_create_circle</c>〕：三角形面积近零（共线）、行列式过小或半径超限都失败；成功时圆心按 std::round 取整。</summary>
    public static bool TryCreateCircle(Point2 p1, Point2 p2, Point2 p3, double maxRadius, ref Circle newCircle)
    {
        double x1 = p1.X;
        double y1 = p1.Y;
        double x2 = p2.X;
        double y2 = p2.Y;
        double x3 = p3.X;
        double y3 = p3.Y;

        // 原版：点只缩放一次，面积要缩放两次。
        if (Math.Abs(((y1 - y2) * (x1 - x3)) - ((y1 - y3) * (x1 - x2))) <= ArcConstants.ParallelAreaThreshold / ArcConstants.ScalingFactor / ArcConstants.ScalingFactor)
        {
            return false;
        }

        double a = (x1 * (y2 - y3)) - (y1 * (x2 - x3)) + (x2 * y3) - (x3 * y2);
        if (Math.Abs(a) < ArcConstants.ScaledEpsilon)
        {
            return false;
        }

        double b = (((x1 * x1) + (y1 * y1)) * (y3 - y2))
            + (((x2 * x2) + (y2 * y2)) * (y1 - y3))
            + (((x3 * x3) + (y3 * y3)) * (y2 - y1));

        double c = (((x1 * x1) + (y1 * y1)) * (x2 - x3))
            + (((x2 * x2) + (y2 * y2)) * (x3 - x1))
            + (((x3 * x3) + (y3 * y3)) * (x1 - x2));

        double centerX = -b / (2.0 * a);
        double centerY = -c / (2.0 * a);

        double deltaX = centerX - x1;
        double deltaY = centerY - y1;
        double radius = Math.Sqrt((deltaX * deltaX) + (deltaY * deltaY));
        if (radius > maxRadius)
        {
            return false;
        }

        newCircle.Center = MedialAxisGeometry.RoundPoint(centerX, centerY);
        newCircle.Radius = radius;
        return true;
    }

    /// <summary>点列定圆〔<c>try_create_circle</c>〕：先用首、中、末点（偶数个点时中点取两中间点均值，奇数个取中点两侧均值，整数除法截断），不过再逐个中间点试、取偏差平方和最小者。</summary>
    public static bool TryCreateCircle(ReadOnlySpan<Point2> points, double maxRadius, double tolerance, ref Circle newCircle)
    {
        int count = points.Length;
        int middleIndex = count / 2;
        if (count == 3)
        {
            return TryCreateCircle(points[0], points[middleIndex], points[count - 1], maxRadius, ref newCircle)
                && !newCircle.IsOverDeviation(points, tolerance);
        }
        else
        {
            Point2 middlePoint = (count % 2 == 0)
                ? new Point2((points[middleIndex].X + points[middleIndex - 1].X) / 2, (points[middleIndex].Y + points[middleIndex - 1].Y) / 2)
                : new Point2((points[middleIndex - 1].X + points[middleIndex + 1].X) / 2, (points[middleIndex - 1].Y + points[middleIndex + 1].Y) / 2);
            if (TryCreateCircle(points[0], middlePoint, points[count - 1], maxRadius, ref newCircle)
                && !newCircle.IsOverDeviation(points, tolerance))
            {
                return true;
            }
        }

        // 找偏差最小的圆。
        var testCircle = default(Circle);
        double leastDeviation = 0;
        bool foundCircle = false;
        for (int index = 1; index < count - 1; index++)
        {
            if (index == middleIndex)
            {
                // 原版：这一个已经试过且失败。
                continue;
            }

            if (TryCreateCircle(points[0], points[index], points[count - 1], maxRadius, ref testCircle)
                && testCircle.GetDeviationSumSquared(points, tolerance, out double currentDeviation))
            {
                if (!foundCircle || currentDeviation < leastDeviation)
                {
                    foundCircle = true;
                    leastDeviation = currentDeviation;
                    newCircle = testCircle;
                }
            }
        }

        return foundCircle;
    }

    /// <summary>是否超出偏差〔<c>is_over_deviation</c>〕：中间各点到圆心距离与半径之差、各段上圆心垂足到圆心距离与半径之差，任一超过 <paramref name="tolerance"/> 即超。</summary>
    public readonly bool IsOverDeviation(ReadOnlySpan<Point2> points, double tolerance)
    {
        for (int index = 0; index < points.Length - 1; index++)
        {
            if (index != 0)
            {
                long tx = points[index].X - Center.X;
                long ty = points[index].Y - Center.Y;
                double distanceFromCenter = Math.Sqrt((tx * (double)tx) + (ty * (double)ty));
                if (Math.Abs(distanceFromCenter - Radius) > tolerance)
                {
                    return true;
                }
            }

            if (GetClosestPerpendicularPoint(points[index], points[index + 1], Center, out Point2 closestPoint))
            {
                long tx = closestPoint.X - Center.X;
                long ty = closestPoint.Y - Center.Y;
                double distanceFromCenter = Math.Sqrt((tx * (double)tx) + (ty * (double)ty));
                if (Math.Abs(distanceFromCenter - Radius) > tolerance)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>圆心到线段 p1p2 的垂足〔<c>get_closest_perpendicular_point</c>〕：参数 t 在端点（含容差）或之外时失败；垂足坐标双精度赋给 coord_t，向零截断。失败时 <paramref
    /// name="output"/> 为 default（原版不写出参）。</summary>
    public static bool GetClosestPerpendicularPoint(Point2 p1, Point2 p2, Point2 c, out Point2 output)
    {
        double x1 = p1.X;
        double y1 = p1.Y;
        double x2 = p2.X;
        double y2 = p2.Y;
        double xDif = x2 - x1;
        double yDif = y2 - y1;
        double num = ((c.X - x1) * xDif) + ((c.Y - y1) * yDif);
        double denom = (xDif * xDif) + (yDif * yDif);
        double t = num / denom;

        if (LessThanOrEqual(t, 0) || GreaterThanOrEqual(t, 1))
        {
            output = default;
            return false;
        }

        output = new Point2((long)(x1 + (t * (x2 - x1))), (long)(y1 + (t * (y2 - y1))));
        return true;
    }

    /// <summary>偏差平方和〔<c>get_deviation_sum_squared</c>〕：同 <see cref="IsOverDeviation"/> 的两类偏差逐项累加平方，任一项超容差返回 false（此时累计值不完整，同原版）。</summary>
    public readonly bool GetDeviationSumSquared(ReadOnlySpan<Point2> points, double tolerance, out double totalDeviation)
    {
        totalDeviation = 0;
        for (int index = 1; index < points.Length - 1; index++)
        {
            long tx = points[index].X - Center.X;
            long ty = points[index].Y - Center.Y;
            double distanceFromCenter = Math.Sqrt((tx * (double)tx) + (ty * (double)ty));
            double deviation = Math.Abs(distanceFromCenter - Radius);
            totalDeviation += deviation * deviation;
            if (deviation > tolerance)
            {
                return false;
            }
        }

        for (int index = 0; index < points.Length - 1; index++)
        {
            if (GetClosestPerpendicularPoint(points[index], points[index + 1], Center, out Point2 closestPoint))
            {
                long tx = closestPoint.X - Center.X;
                long ty = closestPoint.Y - Center.Y;
                double distanceFromCenter = Math.Sqrt((tx * (double)tx) + (ty * (double)ty));
                double deviation = Math.Abs(distanceFromCenter - Radius);
                totalDeviation += deviation * deviation;
                if (deviation > tolerance)
                {
                    return false;
                }
            }
        }

        return true;
    }

    public static bool IsEqual(double x, double y, double tolerance = ArcConstants.ZeroTolerance)
    {
        double absDifference = Math.Abs(x - y);
        return absDifference < tolerance;
    }

    public static bool GreaterThan(double x, double y, double tolerance = ArcConstants.ZeroTolerance) => x > y && !IsEqual(x, y, tolerance);

    public static bool GreaterThanOrEqual(double x, double y, double tolerance = ArcConstants.ZeroTolerance) => x > y || IsEqual(x, y, tolerance);

    public static bool LessThan(double x, double y, double tolerance = ArcConstants.ZeroTolerance) => x < y && !IsEqual(x, y, tolerance);

    public static bool LessThanOrEqual(double x, double y, double tolerance = ArcConstants.ZeroTolerance) => x < y || IsEqual(x, y, tolerance);

    /// <summary>圆弧切向单位向量，只算 XY 平面〔<c>calc_tangential_vector</c>〕：float 运算同原版（Eigen normalize 为 float）。</summary>
    public static (float X, float Y) CalcTangentialVector(float posX, float posY, float centerX, float centerY, bool isCcw)
    {
        float dx = centerX - posX;
        float dy = centerY - posY;
        float sq = (dx * dx) + (dy * dy);
        if (sq > 0)
        {
            float n = MathF.Sqrt(sq);
            dx /= n;
            dy /= n;
        }

        return isCcw ? (dy, -dx) : (-dy, dx);
    }
}
