using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Walls;

namespace SlicerNet.Core.Paths;

/// <summary>
/// 斜接缝的启用判定与切段，P7 输出墙环时用。照原版行为自行实现（原版 GCode.cpp 启用与斜坡参数、ExtrusionEntity.cpp 的 is_smooth / trim_seam_ends / split_at_slope_end / ExtrusionLoopSloped）：
/// <list type="number">
/// <item>原环按 Overhang wall 标记与逐段线宽分成若干段（原版环由多条路径组成，角色或线宽不同即分段；闭合细墙环为变线宽）；</item>
/// <item>首尾两端去掉与接缝相距不到 0.05 mm 的顶点；</item>
/// <item>沿环取前 L 长度为起始段（Z 比、E 比 r₀ → 1，按 L / steps 二分细分），其余为平段；起始段在结束段重走一遍（Z 比 1、E 比 1 − 起始段对应比），
/// 最后一个起始段对应的结束段先去掉末尾 g；</item>
/// <item>结束段末尾再去 g，起始段开头去 2g（内墙改为起始段总长的 40%；g = 0 时不去），裁剪不重算起止比。</item>
/// </list>
/// 输出次序：起始段、平段、结束段，每段一条开放路径。
/// </summary>
internal static class ScarfLoop
{
    /// <summary>接缝两端的去点距离 0.05 mm。</summary>
    private const double TrimNm = 50_000;

    /// <summary>斜坡终点处跳过顶点的弦距上限 0.05 mm〔照 OrcaSlicer 2.5.2 ExtrusionEntity.cpp：seam_path_tolerance = scale_(0.05)〕。</summary>
    private const double SeamPathTolerance = 50_000;

    /// <summary>内墙起始段开头的裁剪比例〔slope_inner_outer_wall_gap = 0.4〕。</summary>
    private const double InnerGapFactor = 0.4;

    /// <summary>原版 SCALED_EPSILON（1e-4 mm）。</summary>
    private const double ScaledEpsilon = 100;

    private sealed class Run(List<Point2> points, bool overhang, long widthNm)
    {
        public List<Point2> P { get; set; } = points;

        public bool Overhang { get; } = overhang;

        /// <summary>本段线宽（定宽环为环线宽；变线宽环为该段的逐段线宽）。</summary>
        public long WidthNm { get; } = widthNm;
    }

    private sealed record Piece(List<Point2> P, bool Overhang, long WidthNm, double ZBegin, double EBegin, double ZEnd, double EEnd);

    /// <summary>
    /// 本环是否启用斜坡：type = all，或 external 且不是孔；外墙，或内墙且开了 <c>seam_slope_inner_walls</c>；非首层；
    /// 条件模式下另需各顶点臂长转角都不小于阈值，且（阈值 &gt; 0 时）接缝未支撑距离小于阈值 × 墙线宽。<paramref name="ring"/> 为从接缝起的环。
    /// </summary>
    internal static bool Enabled(ScarfSettings s, WallLoop loop, bool firstLayer, ReadOnlySpan<Point2> ring)
    {
        if (firstLayer || !(s.AllLoops || loop.Kind != LoopKind.Hole) || !(loop.WallIndex == 1 || s.InnerWalls))
        {
            return false;
        }

        if (!s.Conditional)
        {
            return true;
        }

        if (!IsSmooth(ring, s.AngleThresholdDeg * Math.PI / 180.0, s.NozzleNm / 1e6))
        {
            return false;
        }

        if (s.OverhangThresholdPercent > 0)
        {
            double w = (loop.WallIndex == 1 ? s.OuterWidthNm : s.InnerWidthNm) / 1e6;
            return loop.SeamUnsupportedMm < s.OverhangThresholdPercent * 0.01 * w; // NaN（未放接缝）不启用
        }

        return true;
    }

    /// <summary>各顶点以臂长 <paramref name="arm"/>（mm）向前后各取累计弧长不小于臂长的顶点，有向夹角的绝对值都不小于 <paramref name="threshold"/>（弧度）；闭合边长按 max(边长, 0.1 mm)。</summary>
    private static bool IsSmooth(ReadOnlySpan<Point2> pts, double threshold, double arm)
    {
        int n = pts.Length;
        var len = new double[n];
        for (int i = 0; i < n - 1; i++)
        {
            len[i] = Dist(pts[i], pts[i + 1]) / 1e6;
        }

        len[n - 1] = Math.Max(Dist(pts[0], pts[n - 1]) / 1e6, 0.1);
        int prev = 0, next = 0;
        double back = 0, fwd = 0;
        while (back < arm)
        {
            prev = (prev - 1 + n) % n;
            back += len[prev];
        }

        for (int c = 0; c < n; c++)
        {
            while (back - len[prev] > arm)
            {
                back -= len[prev];
                prev = (prev + 1) % n;
            }

            while (fwd < arm)
            {
                fwd += len[next];
                next = (next + 1) % n;
            }

            double ax = pts[prev].X - (double)pts[c].X, ay = pts[prev].Y - (double)pts[c].Y;
            double bx = pts[next].X - (double)pts[c].X, by = pts[next].Y - (double)pts[c].Y;
            double a = Math.Atan2((ax * by) - (ay * bx), (ax * bx) + (ay * by));
            if (a > 0 ? a < threshold : a > -threshold)
            {
                return false;
            }

            back += len[c];
            fwd -= len[c];
        }

        return true;
    }

    /// <summary>
    /// 切段。<paramref name="pts"/> 为从接缝起的闭合环（不重复首点），<paramref name="flags"/> 为逐段 Overhang wall 标记（可为 null）；<paramref name="heightNm"/>
    /// 为层厚（绝对起始高度的基准与 Z 下降基准）。返回按打印次序的路径（至少一条）。
    /// <paramref name="segmentWidths"/> 非 null 时为逐段线宽（与 <paramref name="pts"/> 的边对齐，闭合细墙环），各段按本段线宽出斜坡（原版斜坡段沿用原路径含线宽），
    /// 输出路径标 <see cref="ExtrusionPath.VariableWidth"/>；否则全环取 <paramref name="widthNm"/>。<paramref name="attributes"/> 给每条输出路径（细墙变宽线）。
    /// </summary>
    internal static List<ExtrusionPath> Build(
        ScarfSettings s, Point2[] pts, IReadOnlyList<bool>? flags, long widthNm, long heightNm, ExtrusionRole role, bool firstLayer, PathSource source, PolygonSet? lower,
        IReadOnlyList<long>? segmentWidths = null, PathAttributes attributes = default, Walls.CurledLineSet? curled = null)
    {
        int n = pts.Length;

        // 1. 按 Overhang wall 标记与线宽分段（闭合：末段回到首点）。
        var runs = new List<Run>();
        int start = 0;
        while (start < n)
        {
            bool over = flags is not null && flags[start];
            long w = segmentWidths is null ? widthNm : segmentWidths[start];
            int end = start;
            while (end + 1 < n && (flags is not null && flags[end + 1]) == over && (segmentWidths is null || segmentWidths[end + 1] == w))
            {
                end++;
            }

            var p = new List<Point2>(end - start + 2);
            for (int i = start; i <= end + 1; i++)
            {
                p.Add(pts[i % n]);
            }

            runs.Add(new Run(p, over, w));
            start = end + 1;
        }

        double loopLength = 0;
        foreach (Run r in runs)
        {
            loopLength += Length(r.P);
        }

        // 2. 斜坡参数：r₀、L、细分长度（细分长度按去点前的 L）。
        double r0 = s.StartHeightPercent ? s.StartHeight / 100.0 : s.StartHeight / (heightNm / 1e6);
        if (r0 >= 1)
        {
            r0 = 0.99;
        }

        double slopeLength = s.EntireLoop ? loopLength : Math.Min(s.MinLengthMm * 1e6, loopLength);
        double maxSegment = slopeLength / s.Steps;

        TrimSeamEnds(runs);
        double trimmed = 0;
        foreach (Run r in runs)
        {
            trimmed += Length(r.P);
        }

        slopeLength = Math.Min(slopeLength, trimmed);
        long gap = s.SeamGapNm;

        var starts = new List<Piece>();
        var flats = new List<(List<Point2> P, bool Overhang, long WidthNm)>();
        var ends = new List<Piece>();

        void AddSlope(Run run, List<Point2> poly, double rb, double re)
        {
            if (poly.Count == 0)
            {
                return;
            }

            List<Point2> detailed = Subdivide(poly, maxSegment);
            starts.Add(new Piece(detailed, run.Overhang, run.WidthNm, rb, rb, re, re));
            if (Math.Abs(re - 1.0) < 1e-10 && gap > 0)
            {
                double segLength = Length(detailed);
                if (segLength > gap)
                {
                    SplitAtLength(detailed, segLength - gap, out List<Point2> head, out _);
                    re = rb + ((re - rb) * ((segLength - gap) / segLength));
                    detailed = head;
                }
                else
                {
                    detailed = [];
                }
            }

            if (detailed.Count > 0)
            {
                ends.Add(new Piece(detailed, run.Overhang, run.WidthNm, 1.0, 1.0 - rb, 1.0, 1.0 - re));
            }
        }

        double remaining = slopeLength;
        double startRatio = r0;
        int k = 0;
        for (; k < runs.Count && remaining > 0; k++)
        {
            Run run = runs[k];
            double runLength = Length(run.P);
            if (runLength > remaining)
            {
                SplitAtSlopeEnd(run.P, remaining, maxSegment, out List<Point2> slope, out List<Point2> flat);
                AddSlope(run, slope, startRatio, 1.0);
                startRatio = 1.0;
                if (flat.Count > 1)
                {
                    flats.Add((flat, run.Overhang, run.WidthNm));
                }

                remaining = 0;
            }
            else
            {
                remaining -= runLength;
                double endRatio = 1.0 + ((r0 - 1.0) * (remaining / slopeLength));
                AddSlope(run, run.P, startRatio, endRatio);
                startRatio = endRatio;
            }
        }

        for (; k < runs.Count; k++)
        {
            flats.Add((runs[k].P, runs[k].Overhang, runs[k].WidthNm));
        }

        // 5. 裁剪：结束段末尾 g；起始段开头 2g（内墙为起始段总长 × 0.4），g = 0 时不裁。
        ClipEnd(ends, gap);
        if (gap > 0)
        {
            double front = 2.0 * gap;
            if (role == ExtrusionRole.InnerWall)
            {
                double total = 0;
                foreach (Piece p in starts)
                {
                    total += Length(p.P);
                }

                front = total * InnerGapFactor;
            }

            ClipFront(starts, front);
        }

        // 6. 输出。
        var result = new List<ExtrusionPath>();
        var wipe = new List<Point2>();

        void Emit(List<Point2> p, bool overhang, long w, ScarfSlope? slope, bool forWipe)
        {
            if (forWipe)
            {
                foreach (Point2 q in p)
                {
                    if (wipe.Count == 0 || wipe[^1] != q)
                    {
                        wipe.Add(q);
                    }
                }
            }

            if (p.Count < 2)
            {
                return;
            }

            bool[]? f = null;
            if (overhang)
            {
                f = new bool[p.Count - 1];
                Array.Fill(f, true);
            }

            result.Add(new ExtrusionPath([.. p], false, w, heightNm, role, firstLayer, attributes, source)
            {
                OverhangSegments = f,
                LowerOutline = lower,
                CurledBelow = curled,
                Slope = slope,
                VariableWidth = segmentWidths is not null,
            });
        }

        foreach (Piece p in starts)
        {
            Emit(p.P, p.Overhang, p.WidthNm, Slope(s, heightNm, p), false);
        }

        foreach ((List<Point2> p, bool over, long w) in flats)
        {
            Emit(p, over, w, null, true);
        }

        foreach (Piece p in ends)
        {
            Emit(p.P, p.Overhang, p.WidthNm, Slope(s, heightNm, p), true);
        }

        if (result.Count > 0 && wipe.Count >= 2)
        {
            ExtrusionPath last = result[^1];
            result[^1] = new ExtrusionPath(last.Points.ToArray(), false, last.WidthNm, last.HeightNm, last.Role, last.FirstLayer, last.Attributes, last.Source)
            {
                OverhangSegments = last.OverhangSegments,
                LowerOutline = last.LowerOutline,
                CurledBelow = last.CurledBelow,
                Slope = last.Slope,
                VariableWidth = last.VariableWidth,
                ScarfWipe = [.. wipe],
            };
        }

        return result;
    }

    private static ScarfSlope Slope(ScarfSettings s, long heightNm, Piece p) =>
        new(p.ZBegin, p.EBegin, p.ZEnd, p.EEnd, heightNm, s.JointFlowRatio, s.JointSpeed, s.JointSpeedPercent);

    private static void TrimSeamEnds(List<Run> runs)
    {
        while (runs.Count > 0)
        {
            List<Point2> p = runs[0].P;
            if (p.Count < 2 || !(Dist(p[0], p[1]) < TrimNm))
            {
                break;
            }

            if (p.Count > 2)
            {
                p.RemoveAt(1);
            }
            else if (runs.Count > 1)
            {
                Point2 seam = p[0];
                runs.RemoveAt(0);
                runs[0].P[0] = seam;
            }
            else
            {
                break;
            }
        }

        while (runs.Count > 0)
        {
            List<Point2> p = runs[^1].P;
            if (p.Count < 2 || !(Dist(p[^2], p[^1]) < TrimNm))
            {
                break;
            }

            if (p.Count > 2)
            {
                p.RemoveAt(p.Count - 2);
            }
            else if (runs.Count > 1)
            {
                Point2 seam = p[^1];
                runs.RemoveAt(runs.Count - 1);
                runs[^1].P[^1] = seam;
            }
            else
            {
                break;
            }
        }
    }

    /// <summary>
    /// 在长度 <paramref name="length"/> 处切开；切点到下一顶点的余量不到 min(细分长度 / 2, 1 mm) 时：该顶点离"精确切点 → 再下一顶点"的弦不超过 0.05 mm 时平段跳过该顶点、斜坡保持精确长度（2.5.2 新增），
    /// 否则斜坡延到该顶点（照 OrcaSlicer 2.5.2 split_at_slope_end）。
    /// </summary>
    private static void SplitAtSlopeEnd(List<Point2> poly, double length, double maxSegment, out List<Point2> slope, out List<Point2> flat)
    {
        double snap = Math.Min(0.5 * maxSegment, 1e6);
        double acc = 0;
        for (int i = 0; i + 1 < poly.Count; i++)
        {
            double lineLength = Dist(poly[i], poly[i + 1]);
            double endLength = acc + lineLength;
            if (endLength >= length)
            {
                if (endLength - length < snap)
                {
                    int after = i + 2;
                    if (length >= ScaledEpsilon && after < poly.Count)
                    {
                        // 被跳过的顶点到弦的距离（原版按三维，本引擎墙环无 Z 轮廓，Z 恒为 0）。切点照原版 lerp：binary64 插值后按分量向零截断。
                        double f = (length - acc) / lineLength;
                        double ax = (long)(((1.0 - f) * poly[i].X) + (f * poly[i + 1].X));
                        double ay = (long)(((1.0 - f) * poly[i].Y) + (f * poly[i + 1].Y));
                        double bx = poly[after].X - ax, by = poly[after].Y - ay;
                        double px = poly[i + 1].X - ax, py = poly[i + 1].Y - ay;
                        double l2 = (bx * bx) + (by * by);
                        double t = l2 > 0.0 ? Math.Clamp(((px * bx) + (py * by)) / l2, 0.0, 1.0) : 0.0;
                        double dx = px - (t * bx), dy = py - (t * by);
                        if (Math.Sqrt((dx * dx) + (dy * dy)) <= SeamPathTolerance)
                        {
                            SplitAtLength(poly, length, out slope, out _);
                            SplitAtIndex(poly, after, out _, out flat);
                            if (flat.Count == 0 || flat[0] != slope[^1])
                            {
                                flat.Insert(0, slope[^1]); // 原版 append_before：与首点相同时不加
                            }

                            return;
                        }
                    }

                    SplitAtIndex(poly, i + 1, out slope, out flat);
                    return;
                }

                break;
            }

            acc = endLength;
        }

        SplitAtLength(poly, length, out slope, out flat);
    }

    private static List<Point2> Subdivide(List<Point2> poly, double maxSegment)
    {
        var result = new List<Point2>(poly.Count) { poly[0] };
        for (int i = 1; i < poly.Count; i++)
        {
            Halve(poly[i - 1], poly[i], maxSegment, result);
        }

        return result;
    }

    private static void Halve(Point2 a, Point2 b, double maxSegment, List<Point2> output)
    {
        if (!(maxSegment > 0) || Dist(a, b) <= maxSegment)
        {
            output.Add(b);
            return;
        }

        var mid = new Point2((a.X + b.X) / 2, (a.Y + b.Y) / 2);
        if (mid == a || mid == b)
        {
            output.Add(b);
            return;
        }

        Halve(a, mid, maxSegment, output);
        Halve(mid, b, maxSegment, output);
    }

    private static void SplitAtIndex(List<Point2> poly, int index, out List<Point2> p1, out List<Point2> p2)
    {
        if (index == 0)
        {
            p1 = [poly[0]];
            p2 = [.. poly];
        }
        else if (index == poly.Count - 1)
        {
            p1 = [.. poly];
            p2 = [poly[^1]];
        }
        else
        {
            p1 = poly.GetRange(0, index + 1);
            p2 = poly.GetRange(index, poly.Count - index);
        }
    }

    private static void SplitAtLength(List<Point2> poly, double length, out List<Point2> p1, out List<Point2> p2)
    {
        double total = Length(poly);
        if (length < ScaledEpsilon)
        {
            p1 = [poly[0]];
            p2 = [.. poly];
            return;
        }

        if (Math.Abs(length - total) < ScaledEpsilon || length > total)
        {
            p1 = [.. poly];
            p2 = [poly[^1]];
            return;
        }

        int line = 0;
        double acc = 0;
        Point2 at = poly[0];
        for (int i = 0; i + 1 < poly.Count; i++)
        {
            at = poly[i + 1];
            double l = Dist(poly[i], poly[i + 1]);
            if (acc + l >= length)
            {
                double t = (length - acc) / l;
                at = new Point2(poly[i].X + Round((poly[i + 1].X - poly[i].X) * t), poly[i].Y + Round((poly[i + 1].Y - poly[i].Y) * t));
                break;
            }

            acc += l;
            line++;
        }

        int found = poly.IndexOf(at);
        if (found >= 0)
        {
            SplitAtIndex(poly, found, out p1, out p2);
            return;
        }

        p1 = poly.GetRange(0, line + 1);
        p1.Add(at);
        p2 = [at, .. poly.GetRange(line + 1, poly.Count - line - 1)];
    }

    /// <summary>从末尾去掉 <paramref name="distance"/>（插入点按分量向零截断）；返回剩余的折线，去尽时为空。</summary>
    private static List<Point2> ClipPolylineEnd(List<Point2> poly, double distance)
    {
        var p = new List<Point2>(poly);
        while (distance > 0)
        {
            Point2 last = p[^1];
            p.RemoveAt(p.Count - 1);
            if (p.Count == 0)
            {
                return p;
            }

            double vx = p[^1].X - (double)last.X, vy = p[^1].Y - (double)last.Y;
            double l2 = (vx * vx) + (vy * vy);
            if (l2 > distance * distance)
            {
                double f = distance / Math.Sqrt(l2);
                p.Add(new Point2((long)(last.X + (vx * f)), (long)(last.Y + (vy * f))));
                break;
            }

            distance -= Math.Sqrt(l2);
        }

        return p;
    }

    private static void ClipEnd(List<Piece> ends, double distance)
    {
        while (distance > 0 && ends.Count > 0)
        {
            Piece last = ends[^1];
            double len = Length(last.P);
            if (len <= distance)
            {
                ends.RemoveAt(ends.Count - 1);
                distance -= len;
            }
            else
            {
                ends[^1] = last with { P = ClipPolylineEnd(last.P, distance) };
                break;
            }
        }
    }

    private static void ClipFront(List<Piece> starts, double distance)
    {
        while (starts.Count > 0)
        {
            Piece first = starts[0];
            double len = Length(first.P);
            if (len <= distance)
            {
                starts.RemoveAt(0);
                distance -= len;
            }
            else
            {
                var rev = new List<Point2>(first.P);
                rev.Reverse();
                List<Point2> clipped = ClipPolylineEnd(rev, distance);
                clipped.Reverse();
                starts[0] = first with { P = clipped };
                break;
            }
        }
    }

    private static double Length(List<Point2> p)
    {
        double s = 0;
        for (int i = 1; i < p.Count; i++)
        {
            s += Dist(p[i - 1], p[i]);
        }

        return s;
    }

    private static double Dist(Point2 a, Point2 b)
    {
        double dx = b.X - (double)a.X, dy = b.Y - (double)a.Y;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }

    private static long Round(double v) => (long)Math.Floor(v + 0.5);
}
