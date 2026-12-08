using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.GCode;

/// <summary>
/// 悬垂降速与悬垂风扇的逐点估计，照原版行为实现〔照 Lix ExtrusionProcessor.hpp：estimate_points_properties、estimate_extrusion_quality；
/// GCode.cpp：调用条件、档位、参考速度、风扇阈值〕。单位：mm、mm/s；距离为到下一层轮廓的有向距离 + 半线宽（在内为负）。
/// 与原版的差异只在数值类型（binary64，原版 float）与几何查询（我方格网，原版 AABB 树）。
/// </summary>
internal static class OverhangQuality
{
    /// <summary>一点：位置（nm）与悬垂距离（mm）。</summary>
    internal readonly record struct Sample(double X, double Y, double Distance);

    /// <summary>处理后的点：位置（nm，向零截断）、从本点到下一点那一段的速度（mm/s）与重叠率（1 − 距离 / 线宽，取两端较小者）。</summary>
    internal readonly record struct Processed(Point2 P, double Speed, double Overlap);

    private static readonly double[] Overlaps = [90, 75, 50, 25, 13, 0];

    /// <summary>
    /// 一段路径的逐点处理（<c>estimate_extrusion_quality</c>）。<paramref name="points"/> 为折线（闭合时首点重复在末尾）；
    /// <paramref name="refSpeed"/> 为参考速度（外墙为 <c>outer_wall_speed</c>、其余为 <c>inner_wall_speed</c>，已按体积流量封顶），
    /// <paramref name="originalSpeed"/> 为本路径的速度；<paramref name="percents"/> 为五个档（1/4、2/4、3/4、4/4 的百分比与末档绝对速度）。
    /// </summary>
    internal static List<Processed> Estimate(
        IReadOnlyList<Point2> points,
        Walls.EdgeTree lower,
        double widthMm,
        double refSpeed,
        double originalSpeed,
        SpeedTable table,
        double fanOverlapThreshold,
        Walls.CurledLineSet? curled = null,
        double heightMm = 0)
    {
        // 档位：距离 = 线宽 × (1 − 重叠率)，速度 = 参考速度 × 百分比（末档绝对值）〔照 Lix ExtrusionProcessor.hpp、GCode.cpp〕。
        var sections = new List<(double Distance, double Speed)>(6);
        double[] speeds = table.SectionSpeeds(refSpeed);
        for (int i = 0; i < Overlaps.Length; i++)
        {
            sections.Add((widthMm * (1.0 - (Overlaps[i] / 100.0)), speeds[i]));
        }

        StableSort.Sort(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(sections), Comparer<(double Distance, double Speed)>.Create((a, b) =>
            a.Distance == b.Distance ? b.Speed.CompareTo(a.Speed) : a.Distance.CompareTo(b.Distance)));
        (double Distance, double Speed) last = (double.PositiveInfinity, 0);
        for (int i = 0; i < sections.Count; i++)
        {
            if (sections[i].Distance == last.Distance)
            {
                sections[i] = (sections[i].Distance, last.Speed);
            }
            else
            {
                last = sections[i];
            }
        }

        double minDistance = double.PositiveInfinity;
        bool found = false;
        foreach ((double d, double v) in sections)
        {
            if (v <= originalSpeed && d < minDistance)
            {
                minDistance = d;
                found = true;
            }
        }

        if (!found)
        {
            minDistance = -1;
        }

        double Calc(double distance)
        {
            double v;
            if (distance <= sections[0].Distance)
            {
                v = originalSpeed;
            }
            else if (distance >= sections[^1].Distance)
            {
                v = sections[^1].Speed;
            }
            else
            {
                int k = 0;
                while (distance > sections[k + 1].Distance)
                {
                    k++;
                }

                double t = Math.Clamp((distance - sections[k].Distance) / (sections[k + 1].Distance - sections[k].Distance), 0, 1);
                v = ((1 - t) * sections[k].Speed) + (t * sections[k + 1].Speed);
            }

            return Math.Floor(v + 0.5); // 原版 round()：速度为正，等同 HalfUp
        }

        double Effective(double distance) => Math.Min(Calc(distance), originalSpeed);

        List<Sample> ext = EstimatePoints(points, lower, widthMm, minDistance, Effective, fanOverlapThreshold);
        double widthInv = 1.0 / widthMm;
        var result = new List<Processed>(ext.Count);
        List<int>? curledBuffer = null;
        for (int i = 0; i < ext.Count; i++)
        {
            Sample curr = ext[i];
            Sample next = ext[i + 1 < ext.Count ? i + 1 : i];
            // 卷边降速：在上一层卷边线附近人为加大悬垂距离〔照 Lix ExtrusionProcessor.hpp〕。
            double artificial = curled is { Count: > 0 } ? CurledDistance(curr, next, curled, widthMm, heightMm, ref curledBuffer) : 0;
            double speed = Math.Min(Math.Min(Calc(curr.Distance), Calc(next.Distance)), originalSpeed);
            if (curled is not null)
            {
                speed = Math.Min(Calc(artificial), speed); // 悬垂速度与卷边速度取小
            }

            double overlap = Math.Min(1 - ((curr.Distance + artificial) * widthInv), 1 - ((next.Distance + artificial) * widthInv));
            result.Add(new Processed(new Point2(Round(curr.X), Round(curr.Y)), speed, overlap));
        }

        return result;
    }

    /// <summary>
    /// 原版 <c>estimate_points_properties&lt;true, true, true, true&gt;</c>：每点距离 = 有向距离 + 半线宽；越界交点；内部探测（二分，留下改变速度或风扇的点）；
    /// 端部切分（端点距离在 (−w/2, w/2 + 2 mm) 内、线长 ≥ 2 mm、该端比有支撑处慢或要开风扇时，在端点距离 + 1.5 w 处切）。
    /// </summary>
    private static List<Sample> EstimatePoints(IReadOnlyList<Point2> input, Walls.EdgeTree lower, double w, double minDistance, Func<double, double> speedOf, double fanThreshold)
    {
        double minSpacing = w * 0.25;
        double b = 0.5 * w;
        double D(double x, double y) => (lower.SignedDistance(x, y) / 1e6) + b;
        var points = new List<Sample>(input.Count + 8) { new(input[0].X, input[0].Y, D(input[0].X, input[0].Y)) };
        for (int i = 1; i < input.Count; i++)
        {
            var next = new Sample(input[i].X, input[i].Y, D(input[i].X, input[i].Y));
            Sample prev = points[^1];
            if ((prev.Distance > b + 1e-12) != (next.Distance > b + 1e-12))
            {
                List<double> ts = lower.Crossings(new Point2((long)prev.X, (long)prev.Y), input[i]);
                StableSort.Sort(ts);
                foreach (double t in ts)
                {
                    double px = prev.X + (t * (next.X - prev.X)), py = prev.Y + (t * (next.Y - prev.Y));
                    if (Len(px - prev.X, py - prev.Y) / 1e6 > minSpacing && Len(next.X - px, next.Y - py) / 1e6 > minSpacing)
                    {
                        points.Add(new Sample(px, py, b));
                    }
                }
            }

            points.Add(next);
        }

        double widthInv = 1.0 / w;
        bool FanOn(double d) => fanThreshold >= 0 && 1 - (d * widthInv) <= fanThreshold;
        bool Same(double x, double y) => Math.Abs(speedOf(x) - speedOf(y)) <= 1 && FanOn(x) == FanOn(y);
        bool SlowerOrCooled(double x, double y) => speedOf(x) < speedOf(y) - 1 || (FanOn(x) && !FanOn(y));

        if (minDistance > 0 || fanThreshold >= 0)
        {
            double maxProbe = Math.Max(2.0, 4.0 * minSpacing);
            const int MaxDepth = 10;
            List<Sample>? sampled = null;
            var interior = new List<(double T, double D)>();
            var pending = new Stack<(double T0, double T1, int Depth)>();
            for (int k = 0; k + 1 < points.Count; k++)
            {
                Sample curr = points[k], next = points[k + 1];
                double sx = next.X - curr.X, sy = next.Y - curr.Y;
                double len = Len(sx, sy) / 1e6;
                interior.Clear();
                if (len >= maxProbe)
                {
                    pending.Push((0, 1, MaxDepth));
                }

                while (pending.Count > 0)
                {
                    (double t0, double t1, int depth) = pending.Pop();
                    if (depth <= 0 || (t1 - t0) * len < maxProbe)
                    {
                        continue;
                    }

                    double t = 0.5 * (t0 + t1);
                    interior.Add((t, D(curr.X + (t * sx), curr.Y + (t * sy))));
                    pending.Push((t0, t, depth - 1));
                    pending.Push((t, t1, depth - 1));
                }

                if (interior.Count > 0)
                {
                    StableSort.Sort(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(interior), Comparer<(double T, double D)>.Create((x, y) => x.T.CompareTo(y.T)));
                    int kept = 0;
                    for (int i = 0; i < interior.Count; i++)
                    {
                        double s = interior[i].D;
                        bool atStart = kept == 0;
                        bool atEnd = i + 1 == interior.Count;
                        double before = atStart ? curr.Distance : interior[kept - 1].D;
                        double after = atEnd ? next.Distance : interior[i + 1].D;
                        bool worthBefore = !Same(s, before) && (!atStart || SlowerOrCooled(s, before));
                        bool worthAfter = !Same(s, after) && (!atEnd || SlowerOrCooled(s, after));
                        if (worthBefore || worthAfter)
                        {
                            interior[kept++] = interior[i];
                        }
                    }

                    interior.RemoveRange(kept, interior.Count - kept);
                }

                if (interior.Count > 0 && sampled is null)
                {
                    sampled = new List<Sample>(points.Count + 8);
                    for (int j = 0; j <= k; j++)
                    {
                        sampled.Add(points[j]);
                    }
                }

                if (sampled is not null)
                {
                    foreach ((double t, double d) in interior)
                    {
                        sampled.Add(new Sample(curr.X + (t * sx), curr.Y + (t * sy), d));
                    }

                    sampled.Add(next);
                }
            }

            if (sampled is not null)
            {
                points = sampled;
            }
        }

        var cut = new List<Sample>(points.Count * 2) { points[0] };
        for (int k = 0; k + 1 < points.Count; k++)
        {
            Sample curr = points[k], next = points[k + 1];
            if ((curr.Distance > -b && curr.Distance < b + 2.0) || (next.Distance > -b && next.Distance < b + 2.0))
            {
                double len = Len(next.X - curr.X, next.Y - curr.Y) / 1e6;
                bool split = len >= 2.0 && (SlowerOrCooled(curr.Distance, 0) || SlowerOrCooled(next.Distance, 0));
                if (split)
                {
                    double a0 = Math.Clamp((curr.Distance + (3 * b)) / len, 0, 1);
                    double a1 = Math.Clamp(1.0 - ((next.Distance + (3 * b)) / len), 0, 1);
                    double t0 = Math.Min(a0, a1), t1 = Math.Max(a0, a1);
                    var cuts = new Sample[2];
                    var keep = new bool[2];
                    for (int j = 0; j < 2; j++)
                    {
                        double t = j == 0 ? t0 : t1;
                        if (j == 0 ? t >= 1.0 : t <= 0.0)
                        {
                            continue;
                        }

                        double px = curr.X + (t * (next.X - curr.X)), py = curr.Y + (t * (next.Y - curr.Y));
                        cuts[j] = new Sample(px, py, D(px, py));
                        keep[j] = Len(px - curr.X, py - curr.Y) / 1e6 > minSpacing && Len(next.X - px, next.Y - py) / 1e6 > minSpacing;
                    }

                    if (keep[0])
                    {
                        keep[0] = !Same(cuts[0].Distance, curr.Distance) || !Same(cuts[0].Distance, keep[1] ? cuts[1].Distance : next.Distance);
                    }

                    if (keep[1])
                    {
                        keep[1] = !Same(cuts[1].Distance, keep[0] ? cuts[0].Distance : curr.Distance) || !Same(cuts[1].Distance, next.Distance);
                    }

                    if (keep[0] && keep[1] && Len(cuts[1].X - cuts[0].X, cuts[1].Y - cuts[0].Y) / 1e6 <= minSpacing)
                    {
                        keep[1] = false;
                    }

                    for (int j = 0; j < 2; j++)
                    {
                        if (keep[j])
                        {
                            cut.Add(cuts[j]);
                        }
                    }
                }
            }

            cut.Add(next);
        }

        return cut;
    }

    private static double Len(double dx, double dy) => Math.Sqrt((dx * dx) + (dy * dy));

    /// <summary>取整到 nm，照原版向零截断〔照 Lix ExtrusionProcessor.hpp：Eigen `cast&lt;coord_t&gt;`〕；原路径点为整数 nm，不受影响。</summary>
    private static long Round(double v) => (long)v;

    /// <summary>
    /// 卷边带来的附加悬垂距离（mm）〔照 Lix ExtrusionProcessor.hpp artificial_distance_to_curled_lines〕：以段中点为心、10 倍线宽为半径取上一层的卷边线；
    /// 段长 &gt; 2 mm 时只在卷边线落在段两侧各 10 倍线宽的矩形内、沿段方向的投影长度之和 ≥ 段长 × 0.4 时才计；每条卷边线给出 w·(1 − d/r)²·(卷起高度 / (10·h))，取最大。
    /// </summary>
    private static double CurledDistance(Sample curr, Sample next, Walls.CurledLineSet curled, double widthMm, double heightMm, ref List<int>? buffer)
    {
        const double ScalingFactor = 0.000001;
        float pathWidth = (float)widthMm, pathHeight = (float)heightMm;
        double distLimit = 10.0 * pathWidth;
        double cx = curr.X * ScalingFactor, cy = curr.Y * ScalingFactor, nx = next.X * ScalingFactor, ny = next.Y * ScalingFactor;
        double mx = 0.5 * (cx + nx), my = 0.5 * (cy + ny);
        long qx = (long)(mx / ScalingFactor), qy = (long)(my / ScalingFactor); // Point::new_scale：截断
        List<int> lines = buffer ??= new List<int>();
        curled.InRadius(qx, qy, distLimit / ScalingFactor, lines);
        if (lines.Count == 0)
        {
            return 0;
        }

        double len = Len(nx - cx, ny - cy);
        if (len > 2)
        {
            // 段两侧各 distLimit 的矩形内，各卷边线沿段方向的投影长度之和〔原版用 Clipper 求线段在矩形内的部分，此处按矩形参数裁剪〕。
            double dirX = (nx - cx) / len, dirY = (ny - cy) / len;
            double rightX = -dirY, rightY = dirX;
            double projected = 0;
            foreach (int idx in lines)
            {
                Walls.CurledLine line = curled[idx];
                double ax = (line.A.X * ScalingFactor) - cx, ay = (line.A.Y * ScalingFactor) - cy;
                double bx = (line.B.X * ScalingFactor) - cx, by = (line.B.Y * ScalingFactor) - cy;
                double ua = (dirX * ax) + (dirY * ay), ub = (dirX * bx) + (dirY * by);
                double va = (rightX * ax) + (rightY * ay), vb = (rightX * bx) + (rightY * by);
                double t0 = 0, t1 = 1;
                if (!ClipRange(ua, ub, 0, len, ref t0, ref t1) || !ClipRange(va, vb, -distLimit, distLimit, ref t0, ref t1))
                {
                    continue;
                }

                projected += Math.Abs((ub - ua) * (t1 - t0));
            }

            if (projected < 0.4 * len)
            {
                return 0;
            }
        }

        float artificial = 0;
        foreach (int idx in lines)
        {
            Walls.CurledLine line = curled[idx];
            float distanceFromCurled = (float)(Math.Sqrt(curled.DistanceSquared(idx, qx, qy)) * ScalingFactor);
            float dist = (float)(pathWidth * (1.0 - (distanceFromCurled / distLimit)) * (1.0 - (distanceFromCurled / distLimit)) * (line.Height / (pathHeight * 10.0f)));
            artificial = Math.Max(artificial, dist);
        }

        return artificial;
    }

    private static bool ClipRange(double a, double b, double lo, double hi, ref double t0, ref double t1)
    {
        double d = b - a;
        if (d == 0)
        {
            return a >= lo && a <= hi;
        }

        double ta = (lo - a) / d, tb = (hi - a) / d;
        if (ta > tb)
        {
            (ta, tb) = (tb, ta);
        }

        t0 = Math.Max(t0, ta);
        t1 = Math.Min(t1, tb);
        return t0 <= t1;
    }

    /// <summary>
    /// 原版 <c>overhang_fan_overlap_threshold</c>〔照 Lix GCode.cpp〕：10% → 0.9、25% → 0.75、50% → 0.5、75% → 0.25、95% → 0.05、0% → −1（不按重叠开）。
    /// </summary>
    internal static double FanOverlapThreshold(int thresholdPercent) => thresholdPercent switch
    {
        10 => 0.9,
        25 => 0.75,
        50 => 0.5,
        75 => 0.25,
        95 => 0.05,
        _ => -1,
    };
}

/// <summary>
/// 悬垂档位的配置〔照 Lix GCode.cpp〕：四档悬垂速度（mm/s，读不出或 &lt; 0.5 按参考速度）、末档（`slowdown_for_curled_perimeters` = 0 取
/// `bridge_speed`，= 1 取 4/4 档）。
/// </summary>
internal sealed record SpeedTable(double Quarter1, double Quarter2, double Quarter3, double Quarter4, double BridgeSpeed, bool SlowdownForCurled)
{
    /// <summary>Bambu 版悬垂降速的设置（外墙、内墙的现行做法）。</summary>
    internal BambuOverhangSettings Bambu { get; init; } = BambuOverhangSettings.Default;

    /// <summary>六档速度（mm/s），对应重叠率 90、75、50、25、13、0 %。</summary>
    internal double[] SectionSpeeds(double refSpeed)
    {
        double Q(double v) => v < 0.5 ? refSpeed : v;
        double lastTier = SlowdownForCurled ? Q(Quarter4) : BridgeSpeed;
        return [refSpeed, Q(Quarter1), Q(Quarter2), Q(Quarter3), Q(Quarter4), lastTier];
    }
}
