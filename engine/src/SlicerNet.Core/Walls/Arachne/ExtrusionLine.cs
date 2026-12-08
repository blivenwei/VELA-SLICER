using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Walls.Arachne;

/// <summary>变线宽线上的一个结点（原版 ExtrusionJunction）：位置、线宽、所属圈号（0 为外墙）。</summary>
internal readonly record struct Junction(Point2 P, long W, int Perimeter);

/// <summary>
/// 一条变线宽墙线（原版 Arachne::ExtrusionLine）。闭合线首末结点相同（或极近）。
/// </summary>
internal sealed class ExtrusionLine
{
    public ExtrusionLine(int insetIdx, bool isOdd)
    {
        InsetIdx = insetIdx;
        IsOdd = isOdd;
    }

    public int InsetIdx { get; set; }

    /// <summary>奇数线（中线，可反向）；偶数线为闭合墙的一部分，方向固定。</summary>
    public bool IsOdd { get; set; }

    public bool IsClosed { get; set; }

    public List<Junction> Junctions { get; set; } = [];

    public int Count => Junctions.Count;

    public ExtrusionLine Copy() => new(InsetIdx, IsOdd) { IsClosed = IsClosed, Junctions = [.. Junctions] };

    /// <summary>原版 getLength：逐段整数长度之和，闭合时再加末点回首点。</summary>
    public long Length()
    {
        if (Junctions.Count == 0)
        {
            return 0;
        }

        long len = 0;
        Point2 prev = Junctions[0].P;
        foreach (Junction j in Junctions)
        {
            len += ArachneMath.Dist(j.P, prev);
            prev = j.P;
        }

        if (IsClosed)
        {
            len += ArachneMath.Dist(Junctions[0].P, Junctions[^1].P);
        }

        return len;
    }

    public Point2[] Points()
    {
        var r = new Point2[Junctions.Count];
        for (int i = 0; i < r.Length; i++)
        {
            r[i] = Junctions[i].P;
        }

        return r;
    }

    public void Reverse() => Junctions.Reverse();

    /// <summary>原版 is_contour：闭合且顺时针（Arachne 的外轮廓为顺时针、孔为逆时针）。</summary>
    public bool IsContour() => IsClosed && ArachneMath.IsClockwise(Points());

    /// <summary>
    /// 原版 ExtrusionLine::simplify：首点（开放线还有末点）不动；5 µm 以下的段一律删；近乎共线且面积偏差不超限的点删；短段在误差内删，
    /// 下一段很长时改用前后两段延长线的交点替代。
    /// </summary>
    public void Simplify(long smallestSegmentSq, long allowedErrorSq, long maxAreaDeviation)
    {
        int minSize = IsClosed ? 3 : 2;
        if (Junctions.Count <= minSize)
        {
            return;
        }

        List<Junction> js = Junctions;
        var outJs = new List<Junction>(js.Count) { js[0] };
        Junction previous = js[0];
        Junction previousPrevious = IsClosed ? js[^2] : js[0];
        Junction initial = js[1];
        long accumulated = (previous.P.X * initial.P.Y) - (previous.P.Y * initial.P.X);
        int end = js.Count - (IsClosed ? 0 : 1);
        const long Tol = ArachneMath.ScaledEpsilon;
        for (int i = 1; i < end; i++)
        {
            bool isLast = i + 1 == js.Count;
            Junction current = isLast ? outJs[0] : js[i];
            if (IsClosed && outJs.Count + (js.Count - i) <= 3)
            {
                outJs.Add(current);
                continue;
            }

            bool spill = IsClosed && i + 2 >= js.Count && i + 2 - js.Count < outJs.Count;
            Junction next = spill ? outJs[i + 2 - js.Count] : js[i + 1];
            long removedNext = (current.P.X * next.P.Y) - (current.P.Y * next.P.X);
            long negativeClosing = (next.P.X * previous.P.Y) - (next.P.Y * previous.P.X);
            accumulated += removedNext;
            long length2 = ArachneMath.SquaredNorm(ArachneMath.Sub(current.P, previous.P));
            if (length2 < 5000L * 5000L)
            {
                continue;
            }

            long areaSoFar = accumulated + negativeClosing;
            long base2 = ArachneMath.SquaredNorm(ArachneMath.Sub(next.P, previous.P));
            if (base2 == 0)
            {
                continue;
            }

            long height2 = (long)((double)areaSoFar * areaSoFar / base2);
            long areaError = AreaDeviation(previous, current, next);
            if (height2 <= Tol * Tol && ArachneMath.DistanceToInfinite(current.P, previous.P, next.P) <= Tol && areaError <= maxAreaDeviation)
            {
                continue;
            }

            if (length2 < smallestSegmentSq && height2 <= allowedErrorSq)
            {
                long nextLength2 = ArachneMath.SquaredNorm(ArachneMath.Sub(current.P, next.P));
                if (nextLength2 > 4 * smallestSegmentSq)
                {
                    bool has = ArachneMath.IntersectInfinite(previousPrevious.P, previous.P, current.P, next.P, out Point2 ip);
                    if (!has
                        || ArachneMath.ProjectInfinite(previous.P, current.P, ip, out _) > allowedErrorSq
                        || DistGreater(ip, previous.P, smallestSegmentSq)
                        || DistGreater(ip, current.P, smallestSegmentSq))
                    {
                        // 找不到更好的位置，保留。
                    }
                    else
                    {
                        var added = new Junction(ip, current.W, current.Perimeter);
                        if (outJs.Count > 0)
                        {
                            outJs.RemoveAt(outJs.Count - 1);
                            previous = previousPrevious;
                        }

                        accumulated = removedNext;
                        previousPrevious = previous;
                        previous = added;
                        outJs.Add(added);
                        continue;
                    }
                }
                else
                {
                    continue;
                }
            }

            accumulated = removedNext;
            previousPrevious = previous;
            previous = current;
            outJs.Add(current);
        }

        if (IsClosed)
        {
            outJs[0] = outJs[0] with { P = outJs[^1].P };
        }
        else
        {
            outJs.Add(js[^1]);
        }

        Junctions = outJs;
    }

    private static bool DistGreater(Point2 a, Point2 b, long threshold)
    {
        ulong dx = (ulong)Math.Abs(a.X - b.X), dy = (ulong)Math.Abs(a.Y - b.Y);
        if (dx > (ulong)threshold || dy > (ulong)threshold)
        {
            return true;
        }

        return (dx * dx) + (dy * dy) > (ulong)threshold;
    }

    /// <summary>原版 calculateExtrusionAreaDeviationError：删去 B 后按加权平均线宽挤出 A→C 的截面积偏差。</summary>
    internal static long AreaDeviation(Junction a, Junction b, Junction c)
    {
        long ab = ArachneMath.Dist(b.P, a.P);
        long bc = ArachneMath.Dist(c.P, b.P);
        long widthDiff = Math.Max(Math.Abs(b.W - a.W), Math.Abs(c.W - b.W));
        if (widthDiff > 1)
        {
            long abW = (a.W + b.W) / 2;
            long bcW = (b.W + c.W) / 2;
            long avg = ((ab * abW) + (bc * bcW)) / (ab + bc);
            long ac = ArachneMath.Dist(c.P, a.P);
            return Math.Abs(((abW * ab) + (bcW * bc)) - (avg * ac));
        }

        return ab > bc ? widthDiff * bc : widthDiff * ab;
    }
}
