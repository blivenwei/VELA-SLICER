using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace SlicerNet.Core.Geo.Arcs;

/// <summary>圆弧拟合〔Lix 3bd21e04：ArcFitter.cpp〕：判定点列中哪些部分可拟合为圆弧、哪些为直线；带简化版本再对每段做 Douglas–Peucker（<c>MultiPoint::_douglas_peucker</c>，本类内逐行照译）。</summary>
internal static class ArcFitter
{
    /// <summary>〔<c>do_arc_fitting</c>〕逐点入栈：栈内 ≥ 3 点时试拟合；失败时若栈内 &gt; 3 点则把去掉栈顶后的上一次成功弧存下，否则首段记为（或并入）直线，再从栈顶前一点重开。不足 3
    /// 点整体为一条直线。<paramref name="result"/> 先清空。</summary>
    public static void DoArcFitting(ReadOnlySpan<Point2> points, List<PathFittingData> result, double tolerance)
    {
        ArgumentNullException.ThrowIfNull(result);
        result.Clear();
        result.Capacity = Math.Max(result.Capacity, points.Length / 2);
        if (points.Length < 3)
        {
            result.Add(PathFittingData.Linear(0, points.Length - 1));
            return;
        }

        int frontIndex = 0;
        int backIndex = 0;
        var lastArc = default(ArcSegment);
        var currentSegment = new List<Point2>(points.Length);
        var targetArc = default(ArcSegment);
        for (int i = 0; i < points.Length; i++)
        {
            // 栈内点不足时先补点。
            backIndex = i;
            currentSegment.Add(points[i]);
            if (backIndex - frontIndex < 2)
            {
                continue;
            }

            ReadOnlySpan<Point2> seg = CollectionsMarshal.AsSpan(currentSegment);
            bool canFit = ArcSegment.TryCreateArc(seg, ref targetArc, Length(seg),
                ArcConstants.DefaultScaledMaxRadius,
                tolerance,
                ArcConstants.DefaultArcLengthPercentTolerance);
            if (canFit)
            {
                // 可拟合：先暂存。
                lastArc = targetArc;
                if (backIndex == points.Length - 1)
                {
                    result.Add(new PathFittingData(frontIndex, backIndex, ArcType(lastArc), lastArc));
                    frontIndex = backIndex;
                }
            }
            else
            {
                if (backIndex - frontIndex > 2)
                {
                    // 当前栈不能拟合，但去掉栈顶的上一次一定能：存上一次的弧。
                    result.Add(new PathFittingData(frontIndex, backIndex - 1, ArcType(lastArc), lastArc));
                }
                else
                {
                    // 三点不成弧：首段记为直线（或并入前一条直线）。
                    if (result.Count == 0 || result[^1].PathType != EMovePathType.LinearMove)
                    {
                        result.Add(PathFittingData.Linear(frontIndex, frontIndex + 1));
                    }
                    else if (result[^1].PathType == EMovePathType.LinearMove)
                    {
                        PathFittingData last = result[^1];
                        last.EndPointIndex = frontIndex + 1;
                        result[^1] = last;
                    }
                }

                frontIndex = backIndex - 1;
                currentSegment.Clear();
                currentSegment.Add(points[frontIndex]);
                currentSegment.Add(points[frontIndex + 1]);
            }
        }

        // 余下部分。
        if (frontIndex != backIndex)
        {
            if (result.Count == 0 || result[^1].PathType != EMovePathType.LinearMove)
            {
                result.Add(PathFittingData.Linear(frontIndex, backIndex));
            }
            else if (result[^1].PathType == EMovePathType.LinearMove)
            {
                PathFittingData last = result[^1];
                last.EndPointIndex = backIndex;
                result[^1] = last;
            }
        }

        result.TrimExcess();
    }

    /// <summary>〔<c>do_arc_fitting_and_simplify</c>〕先拟合（|容差| ≤ SCALED_EPSILON 时整条记为直线，且照原版不清空 <paramref name="result"/>），再对每段各自做
    /// Douglas–Peucker（圆弧段也简化，原版为擦嘴保留部分原始点），就地替换 <paramref name="points"/> 并改写各段下标。全为一条直线时直接整体简化。</summary>
    public static void DoArcFittingAndSimplify(List<Point2> points, List<PathFittingData> result, double tolerance)
    {
        ArgumentNullException.ThrowIfNull(points);
        ArgumentNullException.ThrowIfNull(result);
        if (Math.Abs(tolerance) > ArcConstants.ScaledEpsilon)
        {
            DoArcFitting(CollectionsMarshal.AsSpan(points), result, tolerance);
        }
        else
        {
            result.Add(PathFittingData.Linear(0, points.Count - 1));
        }

        if (result.Count == 1 && result[0].PathType == EMovePathType.LinearMove)
        {
            // 全是直线：整体 DP。
            List<Point2> simplified = DouglasPeuckerLix(CollectionsMarshal.AsSpan(points), tolerance);
            points.Clear();
            points.AddRange(simplified);
            PathFittingData r0 = result[0];
            r0.EndPointIndex = points.Count - 1;
            result[0] = r0;
            return;
        }
        else
        {
            // 圆弧与直线混合：逐段拆出各自 DP。
            var simplifiedPoints = new List<Point2>(points.Count) { points[0] };
            var reduceCount = new int[result.Count];
            for (int i = 0; i < result.Count; i++)
            {
                int startIndex = result[i].StartPointIndex;
                int endIndex = result[i].EndPointIndex;
                List<Point2> straightOrArcPart = DouglasPeuckerLix(CollectionsMarshal.AsSpan(points).Slice(startIndex, endIndex - startIndex + 1), tolerance);
                reduceCount[i] = endIndex - startIndex + 1 - straightOrArcPart.Count;
                for (int j = 1; j < straightOrArcPart.Count; j++)
                {
                    simplifiedPoints.Add(straightOrArcPart[j]);
                }
            }

            points.Clear();
            points.AddRange(simplifiedPoints);

            // 下标随简化后的点列改写。
            for (int j = 1; j < reduceCount.Length; j++)
            {
                reduceCount[j] += reduceCount[j - 1];
            }

            for (int j = 0; j < result.Count; j++)
            {
                PathFittingData rj = result[j];
                rj.EndPointIndex -= reduceCount[j];
                result[j] = rj;
                if (j != result.Count - 1)
                {
                    PathFittingData next = result[j + 1];
                    next.StartPointIndex = rj.EndPointIndex;
                    result[j + 1] = next;
                }
            }
        }
    }

    /// <summary>〔Lix 3bd21e04：MultiPoint.cpp <c>MultiPoint::_douglas_peucker</c>〕逐行照译：栈式迭代，首点为锚、末点为浮点，取首个最远点；距离为
    /// <c>Line::distance_to_squared</c>（先整数相减再转双精度）。不复用 GyroidOptimized.DouglasPeucker：其距离先转双精度再相减，极端坐标下可能差一位。</summary>
    internal static List<Point2> DouglasPeuckerLix(ReadOnlySpan<Point2> pts, double tolerance)
    {
        var resultPts = new List<Point2>(pts.Length);
        double toleranceSq = tolerance * tolerance;
        if (!pts.IsEmpty)
        {
            int anchorIdx = 0;
            int floaterIdx = pts.Length - 1;
            resultPts.Add(pts[anchorIdx]);
            if (anchorIdx != floaterIdx)
            {
                var dpStack = new List<int>(pts.Length) { floaterIdx };
                for (;;)
                {
                    double maxDistSq = 0.0;
                    int furthestIdx = anchorIdx;
                    for (int i = anchorIdx + 1; i < floaterIdx; ++i)
                    {
                        double distSq = DistanceToSquared(pts[i], pts[anchorIdx], pts[floaterIdx]);
                        if (distSq > maxDistSq)
                        {
                            maxDistSq = distSq;
                            furthestIdx = i;
                        }
                    }

                    if (maxDistSq <= toleranceSq)
                    {
                        resultPts.Add(pts[floaterIdx]);
                        anchorIdx = floaterIdx;
                        dpStack.RemoveAt(dpStack.Count - 1);
                        if (dpStack.Count == 0)
                        {
                            break;
                        }

                        floaterIdx = dpStack[^1];
                    }
                    else
                    {
                        floaterIdx = furthestIdx;
                        dpStack.Add(floaterIdx);
                    }
                }
            }
        }

        return resultPts;
    }

    private static double DistanceToSquared(Point2 p, Point2 a, Point2 b)
    {
        double vx = b.X - a.X;
        double vy = b.Y - a.Y;
        double vax = p.X - a.X;
        double vay = p.Y - a.Y;
        double l2 = (vx * vx) + (vy * vy);
        if (l2 == 0.0)
        {
            return (vax * vax) + (vay * vay);
        }

        double t = ((vax * vx) + (vay * vy)) / l2;
        if (t <= 0.0)
        {
            return (vax * vax) + (vay * vay);
        }
        else if (t >= 1.0)
        {
            double bx = p.X - b.X;
            double by = p.Y - b.Y;
            return (bx * bx) + (by * by);
        }

        double dx = (t * vx) - vax;
        double dy = (t * vy) - vay;
        return (dx * dx) + (dy * dy);
    }

    /// <summary>折线长度〔<c>MultiPoint::length</c>〕：逐段整数相减后求模再累加。</summary>
    internal static double Length(ReadOnlySpan<Point2> points)
    {
        double len = 0;
        for (int i = 1; i < points.Length; i++)
        {
            double dx = points[i].X - points[i - 1].X;
            double dy = points[i].Y - points[i - 1].Y;
            len += Math.Sqrt((dx * dx) + (dy * dy));
        }

        return len;
    }

    private static EMovePathType ArcType(in ArcSegment arc) =>
        arc.Direction == ArcDirection.Ccw ? EMovePathType.ArcMoveCcw : EMovePathType.ArcMoveCw;
}
