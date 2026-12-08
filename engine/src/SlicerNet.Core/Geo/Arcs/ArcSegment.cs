using System;

namespace SlicerNet.Core.Geo.Arcs;

/// <summary>圆弧段〔Lix 3bd21e04：Circle.hpp <c>ArcSegment : Circle</c>、Circle.cpp〕。值类型，复制语义同原版的按值拷贝。角度约定：<see cref="AngleRadians"/>
/// 逆时针为正、顺时针为负；极角取 [0, 2π)。</summary>
internal struct ArcSegment
{
    public Point2 Center;

    public double Radius;

    public bool IsArc;

    /// <summary>弧长（nm）。</summary>
    public double Length;

    /// <summary>圆心角（弧度，带方向符号）。</summary>
    public double AngleRadians;

    /// <summary>起点极角。</summary>
    public double PolarStartTheta;

    /// <summary>终点极角。</summary>
    public double PolarEndTheta;

    /// <summary>起点。</summary>
    public Point2 StartPoint;

    /// <summary>终点。</summary>
    public Point2 EndPoint;

    /// <summary>方向。</summary>
    public ArcDirection Direction;

    /// <summary>半径为 0、端点与圆心重合或起终点重合时无效，否则按端点算角度与弧长。</summary>
    public ArcSegment(Point2 center, double radius, Point2 start, Point2 end, ArcDirection dir)
    {
        Center = center;
        Radius = radius;
        StartPoint = start;
        EndPoint = end;
        Direction = dir;
        if (radius == 0.0 || start == center || end == center || start == end)
        {
            IsArc = false;
            return;
        }

        UpdateAngleAndLength();
        IsArc = true;
    }

    public readonly bool IsValid => IsArc;

    public readonly Circle AsCircle => new(Center, Radius);

    /// <summary>〔<c>reverse</c>〕交换起终点、翻转方向与角度符号、交换极角。</summary>
    public bool Reverse()
    {
        if (!IsValid)
        {
            return false;
        }

        (StartPoint, EndPoint) = (EndPoint, StartPoint);
        Direction = (Direction == ArcDirection.Ccw) ? ArcDirection.Cw : ArcDirection.Ccw;
        AngleRadians *= -1.0;
        (PolarStartTheta, PolarEndTheta) = (PolarEndTheta, PolarStartTheta);
        return true;
    }

    /// <summary>〔<c>clip_start</c>〕点在弧内时把起点移到圆上最近点。</summary>
    public bool ClipStart(Point2 point)
    {
        if (!IsValid || point == Center || !IsPointInside(point))
        {
            return false;
        }

        StartPoint = Circle.ClosestPoint(Center, Radius, point);
        UpdateAngleAndLength();
        return true;
    }

    /// <summary>〔<c>clip_end</c>〕点在弧内时把终点移到圆上最近点。</summary>
    public bool ClipEnd(Point2 point)
    {
        if (!IsValid || point == Center || !IsPointInside(point))
        {
            return false;
        }

        EndPoint = Circle.ClosestPoint(Center, Radius, point);
        UpdateAngleAndLength();
        return true;
    }

    /// <summary>〔<c>split_at</c>〕在圆上离 <paramref name="point"/> 最近处切成两段。</summary>
    public readonly bool SplitAt(Point2 point, out ArcSegment p1, out ArcSegment p2)
    {
        if (!IsValid || point == Center || !IsPointInside(point))
        {
            p1 = default;
            p2 = default;
            return false;
        }

        Point2 segmentPoint = Circle.ClosestPoint(Center, Radius, point);
        p1 = new ArcSegment(Center, Radius, StartPoint, segmentPoint, Direction);
        p2 = new ArcSegment(Center, Radius, segmentPoint, EndPoint, Direction);
        return true;
    }

    /// <summary>〔<c>is_point_inside</c>〕点的极角严格落在弧的角度范围内。</summary>
    public readonly bool IsPointInside(Point2 point)
    {
        double polarTheta = Circle.PolarRadians(Center, point);
        double radianDelta = polarTheta - PolarStartTheta;
        if (radianDelta > 0 && Direction == ArcDirection.Cw)
        {
            radianDelta = radianDelta - (2 * Math.PI);
        }
        else if (radianDelta < 0 && Direction == ArcDirection.Ccw)
        {
            radianDelta = radianDelta + (2 * Math.PI);
        }

        return Direction == ArcDirection.Ccw
            ? radianDelta > 0.0 && radianDelta < AngleRadians
            : radianDelta < 0.0 && radianDelta > AngleRadians;
    }

    private void UpdateAngleAndLength()
    {
        PolarStartTheta = Circle.PolarRadians(Center, StartPoint);
        PolarEndTheta = Circle.PolarRadians(Center, EndPoint);
        AngleRadians = PolarEndTheta - PolarStartTheta;
        if (AngleRadians < 0 && Direction == ArcDirection.Ccw)
        {
            AngleRadians = AngleRadians + (2 * Math.PI);
        }
        else if (AngleRadians > 0 && Direction == ArcDirection.Cw)
        {
            AngleRadians = AngleRadians - (2 * Math.PI);
        }

        Length = Math.Abs(AngleRadians) * Radius;
        IsArc = true;
    }

    /// <summary>点列拟合圆弧〔<c>try_create_arc</c>〕：先定圆，再按首、中（下标 (n−2)/2+1）、末点定方向与角度并比对弧长，最后检查末两点落在弧的角度片内。成功才写 <paramref name="targetArc"/>。</summary>
    public static bool TryCreateArc(
        ReadOnlySpan<Point2> points,
        ref ArcSegment targetArc,
        double approximateLength,
        double maxRadius = ArcConstants.DefaultScaledMaxRadius,
        double tolerance = ArcConstants.DefaultScaledResolution,
        double pathTolerancePercent = ArcConstants.DefaultArcLengthPercentTolerance)
    {
        Circle testCircle = targetArc.AsCircle;
        if (!Circle.TryCreateCircle(points, maxRadius, tolerance, ref testCircle))
        {
            return false;
        }

        int midPointIndex = ((points.Length - 2) / 2) + 1;
        if (!TryCreateArc(testCircle, points[0], points[midPointIndex], points[points.Length - 1], out ArcSegment testArc, approximateLength, pathTolerancePercent))
        {
            return false;
        }

        if (ArePointsWithinSlice(testArc, points))
        {
            targetArc = testArc;
            return true;
        }

        return false;
    }

    /// <summary>由圆与三点定弧〔私有 <c>try_create_arc(c, start, mid, end, ...)</c>〕。弧长与近似长度相差 ≥ 容差百分比时试反向弧长；反向合格则翻转方向但不改角度（原版注释“flip the
    /// direction (but not the angle)”，照搬）。</summary>
    private static bool TryCreateArc(
        Circle c,
        Point2 startPoint,
        Point2 midPoint,
        Point2 endPoint,
        out ArcSegment targetArc,
        double approximateLength,
        double pathTolerancePercent)
    {
        targetArc = default;
        double polarStartTheta = c.GetPolarRadians(startPoint);
        double polarMidTheta = c.GetPolarRadians(midPoint);
        double polarEndTheta = c.GetPolarRadians(endPoint);

        double angleRadians = 0;
        ArcDirection direction = ArcDirection.Unknown;
        if (polarEndTheta > polarStartTheta)
        {
            if (polarStartTheta < polarMidTheta && polarMidTheta < polarEndTheta)
            {
                direction = ArcDirection.Ccw;
                angleRadians = polarEndTheta - polarStartTheta;
            }
            else if ((0.0 <= polarMidTheta && polarMidTheta < polarStartTheta)
                || (polarEndTheta < polarMidTheta && polarMidTheta < (2.0 * Math.PI)))
            {
                direction = ArcDirection.Cw;
                angleRadians = polarStartTheta + ((2.0 * Math.PI) - polarEndTheta);
            }
        }
        else if (polarStartTheta > polarEndTheta)
        {
            if ((polarStartTheta < polarMidTheta && polarMidTheta < (2.0 * Math.PI))
                || (0.0 < polarMidTheta && polarMidTheta < polarEndTheta))
            {
                direction = ArcDirection.Ccw;
                angleRadians = polarEndTheta + ((2.0 * Math.PI) - polarStartTheta);
            }
            else if (polarEndTheta < polarMidTheta && polarMidTheta < polarStartTheta)
            {
                direction = ArcDirection.Cw;
                angleRadians = polarStartTheta - polarEndTheta;
            }
        }

        if (direction == ArcDirection.Unknown || Math.Abs(angleRadians) < ArcConstants.Epsilon)
        {
            return false;
        }

        // 弧长对比原长：差异可能来自路径本身，也可能说明上面方向判反了。
        double arcLength = c.Radius * angleRadians;
        double difference = (arcLength - approximateLength) / approximateLength;
        if (Math.Abs(difference) >= pathTolerancePercent)
        {
            double testRadians = Math.Abs(angleRadians - (2 * Math.PI));
            double testArcLength = c.Radius * testRadians;
            difference = (testArcLength - approximateLength) / approximateLength;
            if (Math.Abs(difference) >= pathTolerancePercent)
            {
                return false;
            }

            arcLength = testArcLength;
            direction = direction == ArcDirection.Ccw ? ArcDirection.Cw : ArcDirection.Ccw;
        }

        if (direction == ArcDirection.Cw)
        {
            angleRadians *= -1.0;
        }

        targetArc.IsArc = true;
        targetArc.Direction = direction;
        targetArc.Center = c.Center;
        targetArc.Radius = c.Radius;
        targetArc.StartPoint = startPoint;
        targetArc.EndPoint = endPoint;
        targetArc.Length = arcLength;
        targetArc.AngleRadians = angleRadians;
        targetArc.PolarStartTheta = polarStartTheta;
        targetArc.PolarEndTheta = polarEndTheta;
        return true;
    }

    /// <summary>点是否都在弧的角度片内〔<c>are_points_within_slice</c>〕。照原版只查最后两点（下标从 n−2 起；逐点加入的拟合流程里前面的点已查过），并检查各段不与圆心到两端点的射线相交。</summary>
    public static bool ArePointsWithinSlice(in ArcSegment testArc, ReadOnlySpan<Point2> points)
    {
        double previousPolar = testArc.PolarStartTheta;
        bool willCrossZero;
        bool crossedZero = false;
        int pointCount = points.Length;

        double startNormX = ((double)testArc.StartPoint.X - (double)testArc.Center.X) / testArc.Radius;
        double startNormY = ((double)testArc.StartPoint.Y - (double)testArc.Center.Y) / testArc.Radius;
        double endNormX = ((double)testArc.EndPoint.X - (double)testArc.Center.X) / testArc.Radius;
        double endNormY = ((double)testArc.EndPoint.Y - (double)testArc.Center.Y) / testArc.Radius;

        if (testArc.Direction == ArcDirection.Ccw)
        {
            willCrossZero = testArc.PolarStartTheta > testArc.PolarEndTheta;
        }
        else
        {
            willCrossZero = testArc.PolarStartTheta < testArc.PolarEndTheta;
        }

        for (int index = pointCount - 2; index < pointCount; index++)
        {
            double polarTest;
            if (index < pointCount - 1)
            {
                polarTest = Circle.PolarRadians(testArc.Center, points[index]);
            }
            else
            {
                polarTest = testArc.PolarEndTheta;
            }

            if (testArc.Direction == ArcDirection.Ccw)
            {
                // 非终点才查是否在弧内。
                if (index < pointCount - 1)
                {
                    if (willCrossZero)
                    {
                        if (!(polarTest > testArc.PolarStartTheta || polarTest < testArc.PolarEndTheta))
                        {
                            return false;
                        }
                    }
                    else if (!(testArc.PolarStartTheta < polarTest && polarTest < testArc.PolarEndTheta))
                    {
                        return false;
                    }
                }

                // 角度须递增，只许跨零一次。
                if (previousPolar > polarTest)
                {
                    if (!willCrossZero)
                    {
                        return false;
                    }

                    if (crossedZero)
                    {
                        return false;
                    }

                    crossedZero = true;
                }
            }
            else
            {
                if (index < pointCount - 1)
                {
                    if (willCrossZero)
                    {
                        if (!(polarTest < testArc.PolarStartTheta || polarTest > testArc.PolarEndTheta))
                        {
                            return false;
                        }
                    }
                    else if (!(testArc.PolarStartTheta > polarTest && polarTest > testArc.PolarEndTheta))
                    {
                        return false;
                    }
                }

                // 角度须递减，只许跨零一次。
                if (previousPolar < polarTest)
                {
                    if (!willCrossZero)
                    {
                        return false;
                    }

                    if (crossedZero)
                    {
                        return false;
                    }

                    crossedZero = true;
                }
            }

            // 段不得与圆心到两端点的射线相交。
            Point2 segA = points[index - 1];
            Point2 segB = points[index];
            if ((index != 1 && RayIntersectsSegment(testArc.Center, startNormX, startNormY, segA, segB))
                || (index != pointCount - 1 && RayIntersectsSegment(testArc.Center, endNormX, endNormY, segA, segB)))
            {
                return false;
            }

            previousPolar = polarTest;
        }

        return willCrossZero == crossedZero;
    }

    public static bool RayIntersectsSegment(Point2 rayOrigin, double rayDirectionX, double rayDirectionY, Point2 segmentA, Point2 segmentB)
    {
        double v1x = rayOrigin.X - segmentA.X;
        double v1y = rayOrigin.Y - segmentA.Y;
        double v2x = segmentB.X - segmentA.X;
        double v2y = segmentB.Y - segmentA.Y;
        double v3x = -rayDirectionY;
        double v3y = rayDirectionX;

        double dot = (v2x * v3x) + (v2y * v3y);
        if (Math.Abs(dot) < ArcConstants.ScaledEpsilon)
        {
            return false;
        }

        double t1 = ((v2x * v1y) - (v2y * v1x)) / dot;
        double t2 = ((v1x * v3x) + (v1y * v3y)) / dot;
        return t1 >= 0.0 && t2 >= 0.0 && t2 <= 1.0;
    }

    /// <summary>XY 平面圆心角（未缩放坐标，float）〔<c>calc_arc_radian</c>〕：起终点重合视为整圆 2π。float / double 混合同原版：点积为 float，叉积为 double，atan2 结果收窄为 float。</summary>
    public static float CalcArcRadian(float startX, float startY, float endX, float endY, float centerX, float centerY, bool isCcw)
    {
        float d1x = centerX - startX;
        float d1y = centerY - startY;
        float d2x = centerX - endX;
        float d2y = centerY - endY;

        float radian;
        float ddx = d1x - d2x;
        float ddy = d1y - d2y;
        if (MathF.Sqrt((ddx * ddx) + (ddy * ddy)) < 1e-6)
        {
            radian = (float)(2 * Math.PI);
        }
        else
        {
            double dot = (d1x * d2x) + (d1y * d2y);
            double cross = ((double)d1x * (double)d2y) - ((double)d1y * (double)d2x);
            radian = (float)Math.Atan2(cross, dot);
            if (isCcw)
            {
                radian = (float)((radian < 0) ? (2 * Math.PI) + radian : radian);
            }
            else
            {
                radian = (float)((radian < 0) ? Math.Abs(radian) : (2 * Math.PI) - radian);
            }
        }

        return radian;
    }

    public static float CalcArcRadius(float startX, float startY, float centerX, float centerY)
    {
        float dx = centerX - startX;
        float dy = centerY - startY;
        return MathF.Sqrt((dx * dx) + (dy * dy));
    }

    public static float CalcArcLength(float startX, float startY, float endX, float endY, float centerX, float centerY, bool isCcw) =>
        CalcArcRadius(startX, startY, centerX, centerY) * CalcArcRadian(startX, startY, endX, endY, centerX, centerY, isCcw);
}
