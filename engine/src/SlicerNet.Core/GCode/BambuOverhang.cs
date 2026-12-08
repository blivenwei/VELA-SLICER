using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Region;

namespace SlicerNet.Core.GCode;

/// <summary>
/// Bambu 版悬垂降速的设置：完全悬空且不是直线的墙段速度（原版选项 <c>overhang_totally_speed</c>，缺省 10 mm/s）与变速过渡系数
/// （原版 <c>smooth_coefficient</c> × <c>filament_velocity_adaptation_factor</c>，取 Bambu X1C 工艺预设 150 × 1.0）。
/// </summary>
internal sealed record BambuOverhangSettings(double TotallySpeed, double SmoothCoefficient)
{
    /// <summary>缺键时的设置：完全悬空 10 mm/s、过渡系数 150。</summary>
    internal static readonly BambuOverhangSettings Default = new(BambuOverhangKeys.TotallySpeedDefault, BambuOverhangKeys.SmoothCoefficient);
}

/// <summary>Bambu 版悬垂降速的键；完全悬空速度为原版选项 <c>overhang_totally_speed</c>（<see cref="Config.HostOptions"/>）。</summary>
internal static class BambuOverhangKeys
{
    /// <summary>完全悬空、非直线墙段的速度（mm/s，每头一列；Bambu 原版选项）。</summary>
    internal const string TotallySpeed = "overhang_totally_speed";

    /// <summary>退役的宿主键：同一份配置里没有 <see cref="TotallySpeed"/> 时值搬到它，否则不起作用。</summary>
    internal const string LegacyTotallySpeed = "u1tco_bambu_overhang_totally_speed";

    /// <summary>Bambu 缺省 10 mm/s（X1C 0.4 预设同值）。</summary>
    internal const double TotallySpeedDefault = 10;

    /// <summary>
    /// 旧宿主键搬到新键：<paramref name="has"/> 报告配置里是否有某键，<paramref name="get"/> 取其值文本；
    /// 有旧键、没有新键时返回要写入新键的值文本，否则 null。旧键本身由调用方照未知键处理。
    /// </summary>
    internal static string? CarriedLegacy(Func<string, bool> has, Func<string, string?> get) =>
        has(LegacyTotallySpeed) && !has(TotallySpeed) ? get(LegacyTotallySpeed) : null;

    /// <summary>过渡系数：X1C 工艺预设 <c>smooth_coefficient</c> 150 × 耗材 <c>filament_velocity_adaptation_factor</c> 缺省 1.0。</summary>
    internal const double SmoothCoefficient = 150;
}

/// <summary>
/// Bambu Studio 经典墙的悬垂程度与速度，逐行移植（Bambu OverhangDetector.cpp、PerimeterGenerator.cpp、GCode.cpp 的同名函数）。
/// 坐标 nm（与原版 scale_ 同一单位）。纯函数，线程安全（缓存只存不可变的偏置结果）。
/// </summary>
internal static class BambuOverhang
{
    internal const int SamplingNumber = 6;

    internal const int MaxDegree = SamplingNumber - 1;

    internal const double MinDegreeGap = 0.1;

    internal const double CutLength = 0.6e6;

    internal const double SmoothSpeedStep = 10;

    internal const double MinStepLength = 0.4e6;

    private static readonly double[] NonUniformDegreeMap = [0, 10, 25, 50, 75, 100];

    /// <summary>
    /// 下层轮廓的两档偏置：内档偏置量 degree_0 = −w/2 + 0.5 · (n/2 + w/2) / 5（nm，负为内缩），程度映射的上界 = n/2 − degree_0（下界 0）。
    /// 外档 n/2 即我方 Overhang wall 界线（WallStage.OverhangLimitOf）。
    /// </summary>
    internal static (double FrontOffsetNm, double UpperNm) Bounds(long widthNm, long nozzleNm)
    {
        float startOffset = -0.5f * (float)(widthNm / 1e6);
        float endOffset = 0.5f * (float)(nozzleNm / 1e6);
        double degree0 = (startOffset + (0.5 * (endOffset - startOffset) / (SamplingNumber - 1))) * 1e6;
        return (degree0, (endOffset * 1e6) - degree0);
    }

    private static readonly ConditionalWeakTable<PolygonSet, ConcurrentDictionary<long, PolygonSet>> FrontCache = new();

    /// <summary>下层轮廓按内档偏置（miter，限 3，原版 offset 缺省）；同一轮廓同一偏置量只算一次。</summary>
    internal static PolygonSet Front(PolygonSet lower, long offsetNm)
    {
        ArgumentNullException.ThrowIfNull(lower);
        ConcurrentDictionary<long, PolygonSet> byOffset = FrontCache.GetValue(lower, _ => new ConcurrentDictionary<long, PolygonSet>());
        return byOffset.GetOrAdd(offsetNm, d =>
        {
            if (lower.Count == 0)
            {
                return PolygonSet.Empty;
            }

            var oo = new OffsetOptions { Join = JoinKind.Miter, MiterLimit = 3.0, Region = new RegionOptions { AssumeCanonical = true } };
            return RegionOps.Offset(RingInput.FromSet(lower), d, oo);
        });
    }

    /// <summary>原版 <c>get_mapped_degree</c>：距离（nm）→ 0..5 的连续程度（10/25/50/75/100 % 非均匀档）。</summary>
    internal static double MappedDegree(double overhangDist, double lowerBound, double upperBound)
    {
        double thisDegree = (overhangDist - lowerBound) / (upperBound - lowerBound) * 100;
        if (thisDegree >= 100)
        {
            return MaxDegree;
        }

        if (thisDegree > 1e-4 * 100)
        {
            int upperIdx = UpperBound(NonUniformDegreeMap, thisDegree);
            int lowerIdx = upperIdx - 1;
            double t = (thisDegree - NonUniformDegreeMap[lowerIdx]) / (NonUniformDegreeMap[upperIdx] - NonUniformDegreeMap[lowerIdx]);
            return ((1.0 - t) * lowerIdx) + (t * upperIdx);
        }

        return 0;
    }

    private static int UpperBound(double[] a, double v)
    {
        int i = 0;
        while (i < a.Length && a[i] <= v)
        {
            i++;
        }

        return i;
    }

    /// <summary>原版 <c>get_base_degree</c>：按 0.1 向下取档，封顶 5。</summary>
    internal static double BaseDegree(double d)
    {
        double b = (int)(d / MinDegreeGap) * MinDegreeGap;
        return b >= MaxDegree ? MaxDegree : b;
    }

    private sealed class SplitPoly(Point2 a, Point2 b, double degree = 0)
    {
        public Point2 A { get; } = a;

        public Point2 B { get; } = b;

        public double Degree { get; set; } = degree;

        public double Length => Len(A, B);
    }

    private sealed class SplitLines
    {
        public List<SplitPoly> Start { get; } = [];

        public List<SplitPoly> Middle { get; set; } = [];

        public List<SplitPoly> End { get; } = [];

        /// <summary>原版 <c>SplitLines</c> 构造：线长 ≥ 1.2 mm 时两端各切一小段（cut_count / 2 = 1，最长 0.6 mm）。</summary>
        public SplitLines(Point2 front, Point2 back, bool upsampling)
        {
            double length = Len(front, back);
            if (length < 2 * CutLength)
            {
                Middle.Add(new SplitPoly(front, back));
                return;
            }

            int samplingNumber = upsampling ? 3 : 2;
            int cutCount = Math.Min((int)(length / CutLength), samplingNumber);
            double finalCutLength = Math.Min(length / cutCount, CutLength);
            long dx = back.X - front.X, dy = back.Y - front.Y;
            cutCount /= 2;
            double trimLength = finalCutLength * cutCount;
            Point2 startPt = Add(front, dx, dy, trimLength / length);
            Point2 endPt = Add(front, dx, dy, (length - trimLength) / length);
            Middle.Add(new SplitPoly(startPt, endPt));

            // cut_polyline：cut_count = 1 时循环不走，各一段。
            Start.Add(new SplitPoly(front, startPt));
            End.Add(new SplitPoly(endPt, back));
        }
    }

    /// <summary>一条"中间区"折线（下层内档之外、外档之内）的分段与程度：各段中点到内档边界的距离（<paramref name="distanceToFront"/>，nm，原版 float）映射为程度，首尾小段之间按程度差细分平滑，再按 0.1
    /// 取档、同档相邻合并。</summary>
    internal static List<(List<Point2> Points, double Degree)> MiddleDegrees(IReadOnlyList<Point2> polyline, Func<Point2, double> distanceToFront, double lowerBound, double upperBound)
    {
        ArgumentNullException.ThrowIfNull(polyline);
        ArgumentNullException.ThrowIfNull(distanceToFront);
        var splitted = new List<SplitLines>();
        if (polyline.Count == 2)
        {
            splitted.Add(new SplitLines(polyline[0], polyline[1], true));
        }
        else
        {
            for (int i = 0; i + 1 < polyline.Count; i++)
            {
                splitted.Add(new SplitLines(polyline[i], polyline[i + 1], false));
            }
        }

        var outList = new List<SplitPoly>();
        void Check(List<SplitPoly> lines)
        {
            foreach (SplitPoly l in lines)
            {
                var mid = new Point2((l.A.X + l.B.X) / 2, (l.A.Y + l.B.Y) / 2);
                double d = (float)distanceToFront(mid);
                l.Degree = MappedDegree(d, lowerBound, upperBound);
            }
        }

        foreach (SplitLines s in splitted)
        {
            if (s.Start.Count == 0)
            {
                Check(s.Middle);
            }
            else
            {
                Check(s.Start);
                Check(s.End);
            }

            SmoothingDegrees(s);
            outList.AddRange(s.Start);
            outList.AddRange(s.Middle);
            outList.AddRange(s.End);
        }

        // merged_with_degree
        var merged = new List<(List<Point2> Points, double Degree)>();
        List<Point2>? cur = null;
        double degreeBase = -1;
        foreach (SplitPoly sp in outList)
        {
            double degree = BaseDegree(sp.Degree);
            if (cur is not null && degreeBase != degree)
            {
                merged.Add((cur, degreeBase));
                cur = null;
            }

            degreeBase = degree;
            cur ??= [];
            if (cur.Count == 0 || cur[^1] != sp.A)
            {
                cur.Add(sp.A);
            }

            cur.Add(sp.B);
        }

        if (cur is not null)
        {
            merged.Add((cur, degreeBase));
        }

        return merged;
    }

    private static void SmoothingDegrees(SplitLines lines)
    {
        if (lines.Start.Count == 0 || lines.Middle.Count == 0)
        {
            return;
        }

        double d1 = lines.Start[^1].Degree;
        double d2 = lines.End[0].Degree;
        SplitPoly mid = lines.Middle[0];
        if (mid.Length < 2 * CutLength || Math.Abs(d2 - d1) < MinDegreeGap)
        {
            mid.Degree = (d2 + d1) / 2;
            return;
        }

        double length = mid.Length;
        int lengthCut = (int)(length / CutLength);
        int degreeCut = (int)(Math.Abs(d2 - d1) / MinDegreeGap / 0.6);
        int count = Math.Min(lengthCut, degreeCut);
        double cutGap = length / count;
        double degreeGap = (d2 - d1) / count;
        long dx = mid.B.X - mid.A.X, dy = mid.B.Y - mid.A.Y;
        var outList = new List<SplitPoly>();
        Point2 start = mid.A;
        for (int idx = 0; idx < count - 1; idx++)
        {
            double t = (idx + 1) * cutGap / length;
            Point2 end = Add(mid.A, dx, dy, t);
            outList.Add(new SplitPoly(start, end, d1 + ((idx + 1) * degreeGap)));
            start = end;
        }

        outList.Add(new SplitPoly(start, mid.B, d1 + (count * degreeGap)));
        lines.Middle = outList;
    }

    /// <summary>
    /// 原版 <c>get_overhang_degree_corr_speed</c>：程度 d 为整数或 ≥ 4 时取该档键值（1..4 为四档悬垂速度，5 为
    /// <c>overhang_totally_speed</c>；键值 0 由调用方当作原速度），否则在相邻两档之间线性插值（档 0 与值 0 取原速度）。
    /// </summary>
    internal static double CorrSpeed(double normalSpeed, double pathDegree, SpeedTable table, double totallySpeed)
    {
        if (pathDegree <= 0)
        {
            return normalSpeed;
        }

        double Key(int idx) => idx switch
        {
            1 => table.Quarter1,
            2 => table.Quarter2,
            3 => table.Quarter3,
            4 => table.Quarter4,
            5 => totallySpeed,
            _ => table.BridgeSpeed,
        };

        int lower = (int)pathDegree;
        if (pathDegree >= 4 || pathDegree == lower)
        {
            return Key(lower);
        }

        int upper = lower + 1;
        double lowerSpeed = lower == 0 ? normalSpeed : Key(lower);
        double upperSpeed = Key(upper);
        lowerSpeed = lowerSpeed == 0 ? normalSpeed : lowerSpeed;
        upperSpeed = upperSpeed == 0 ? normalSpeed : upperSpeed;
        return lowerSpeed + ((upperSpeed - lowerSpeed) * (pathDegree - lower));
    }

    /// <summary>原版 <c>detect_bridge_wall</c>：完全悬空的折线首末连线短于折线长（不是直线）时程度 5，否则 6（桥速）。</summary>
    internal static int BridgeWallDegree(IReadOnlyList<Point2> polyline)
    {
        ArgumentNullException.ThrowIfNull(polyline);
        double length = 0;
        for (int i = 1; i < polyline.Count; i++)
        {
            length += Len(polyline[i - 1], polyline[i]);
        }

        return Len(polyline[0], polyline[^1]) < length ? SamplingNumber - 1 : SamplingNumber;
    }

    internal sealed class SPath(List<Point2> points, bool overhang, int owner, double smooth)
    {
        public List<Point2> Points { get; set; } = points;

        public bool Overhang { get; } = overhang;

        public int Owner { get; } = owner;

        public double Smooth { get; set; } = smooth;

        public double Length
        {
            get
            {
                double l = 0;
                for (int i = 1; i < Points.Count; i++)
                {
                    l += Len(Points[i - 1], Points[i]);
                }

                return l;
            }
        }

        public SPath With(List<Point2> pts, double smooth) => new(pts, Overhang, Owner, smooth);
    }

    /// <summary>环上的速度过渡（原版 <c>smooth_speed_discontinuity_area</c>）：同速相邻路径合组（Overhang wall 各自一组、不参与过渡），比相邻组快 10 mm/s 以上的组从慢的一侧按 v =
    /// k·x²（x 为过渡起点起的距离，mm）逐 0.4 mm 升速。<paramref name="k"/> 为 0 或不足两段时原样返回。</summary>
    internal static List<SPath> SmoothSpeedDiscontinuity(List<SPath> paths, double k)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count <= 1 || k == 0)
        {
            return paths;
        }

        var groups = new List<List<SPath>>();
        List<SPath>? collection = null;
        foreach (SPath path in paths)
        {
            if (path.Overhang)
            {
                if (collection is not null)
                {
                    groups.Add(collection);
                    collection = null;
                }

                groups.Add([path]);
                continue;
            }

            if (collection is null)
            {
                collection = [path];
                continue;
            }

            SPath last = collection[^1];
            if (!last.Overhang && last.Owner == path.Owner && last.Smooth == path.Smooth)
            {
                collection.Add(path);
            }
            else
            {
                groups.Add(collection);
                collection = [path];
            }
        }

        if (collection is not null)
        {
            groups.Add(collection);
        }

        return SetSpeedTransition(groups, k);
    }

    private static bool NeedSmooth(SPath other, SPath self) => self.Smooth - other.Smooth > SmoothSpeedStep;

    private static double GroupLength(List<SPath> g)
    {
        double s = 0;
        foreach (SPath p in g)
        {
            s += p.Length;
        }

        return s;
    }

    private static List<SPath> SetSpeedTransition(List<List<SPath>> paths, double k)
    {
        var interpolated = new List<SPath>();
        for (int pathIdx = 0; pathIdx < paths.Count; pathIdx++)
        {
            List<SPath> path = paths[pathIdx];
            if (path.Count == 0)
            {
                continue;
            }

            if (path[0].Overhang)
            {
                interpolated.AddRange(path);
                continue;
            }

            bool smoothLeft = pathIdx > 0 && interpolated.Count > 0 && NeedSmooth(interpolated[^1], path[0]);
            bool smoothRight = pathIdx < paths.Count - 1 && NeedSmooth(paths[pathIdx + 1][0], path[0]);
            if (!smoothLeft && !smoothRight)
            {
                interpolated.AddRange(path);
                continue;
            }

            double maxSmooth = GroupLength(path);
            if (smoothRight && smoothLeft)
            {
                maxSmooth /= 2;
            }

            if (smoothLeft)
            {
                SplitAndMappingSpeed(interpolated[^1].Smooth, path[0].Smooth, path, maxSmooth, interpolated, true, k);
                if (path.Count == 0)
                {
                    continue;
                }
            }

            if (!smoothRight)
            {
                interpolated.AddRange(path);
                continue;
            }

            var window = new List<List<SPath>> { path };
            int rightEnd = pathIdx + 1;
            for (; rightEnd < paths.Count - 1; rightEnd++)
            {
                if (paths[rightEnd][0].Overhang)
                {
                    break;
                }

                window.Add(paths[rightEnd]);
                if (!NeedSmooth(paths[rightEnd + 1][0], paths[rightEnd][0]))
                {
                    break;
                }
            }

            pathIdx += window.Count - 1;
            double prevSpeed = paths[pathIdx + 1][0].Smooth;
            window.Reverse();
            foreach (List<SPath> g in window)
            {
                g.Reverse();
            }

            var transitionRight = new List<SPath>();
            for (int w = 0; w < window.Count; w++)
            {
                if (w != 0)
                {
                    prevSpeed = transitionRight[^1].Smooth;
                }

                if (window[w].Count > 0)
                {
                    SplitAndMappingSpeed(prevSpeed, window[w][0].Smooth, window[w], GroupLength(window[w]), transitionRight, false, k);
                }

                transitionRight.AddRange(window[w]);
            }

            transitionRight.Reverse();
            interpolated.AddRange(transitionRight);
        }

        return interpolated;
    }

    private static bool LengthEnough(double length) => !(length < MinStepLength || length - MinStepLength < MinStepLength / 2);

    /// <summary>原版 <c>split_and_mapping_speed</c>：<paramref name="thisPath"/> 原地改为剩下的部分，切出的升速小段追加到 <paramref name="output"/>。</summary>
    private static void SplitAndMappingSpeed(double otherV, double finalV, List<SPath> thisPath, double maxSmoothLength, List<SPath> output, bool fromLeft, double k)
    {
        if (thisPath.Count == 0 || maxSmoothLength == 0)
        {
            return;
        }

        double Mapping(double distMm) => distMm <= 0 ? 0 : k * distMm * distMm;
        var splitted = new List<SPath>();
        double thisX = Math.Sqrt(finalV / k) * 1e6;
        double xBase = Math.Sqrt(otherV / k) * 1e6;
        double smoothLength = thisX - xBase;
        double count = 0;
        double splitLineSpeed = 0;
        if (smoothLength > maxSmoothLength)
        {
            smoothLength = maxSmoothLength;
            finalV = Mapping((xBase + maxSmoothLength) / 1e6);
        }

        double InsertSpeed(double lineLength, double target)
        {
            xBase += lineLength;
            double v = Mapping(xBase / 1e6);
            count += lineLength;
            return v > target ? target : v;
        }

        var left = new List<SPath>();
        List<SPath> result = thisPath;
        bool replaced = false;
        for (int idx = 0; idx < thisPath.Count; idx++)
        {
            SPath extrusion = thisPath[idx];
            if (extrusion.Points.Count < 2)
            {
                continue;
            }

            if (count >= smoothLength)
            {
                left.AddRange(thisPath.GetRange(idx, thisPath.Count - idx));
                result = left;
                replaced = true;
                break;
            }

            if (!LengthEnough(extrusion.Length))
            {
                splitLineSpeed = InsertSpeed(extrusion.Length, finalV);
                splitted.Add(extrusion.With(new List<Point2>(extrusion.Points), splitLineSpeed));
                if (idx < thisPath.Count - 1)
                {
                    continue;
                }

                result = [];
                replaced = true;
                break;
            }

            var input = new List<Point2>(extrusion.Points);
            if (!fromLeft)
            {
                input.Reverse();
            }

            Point2 lineStart = input[0];
            Point2 lineEnd = input[1];
            bool getNext = false;
            int endIdx = 1;
            Point2 lastPoint = lineStart;
            while (splitLineSpeed < finalV && endIdx < input.Count)
            {
                if (getNext)
                {
                    lineStart = input[endIdx - 1];
                    lineEnd = input[endIdx];
                }

                var cut = new List<Point2> { lineStart };
                double lineLength = Len(lineStart, lineEnd);
                if (!LengthEnough(lineLength))
                {
                    splitLineSpeed = InsertSpeed(lineLength, finalV);
                    endIdx++;
                    getNext = true;
                    cut.Add(lineEnd);
                }
                else
                {
                    double rate = MinStepLength / lineLength;
                    Point2 insert = Add(lineStart, lineEnd.X - lineStart.X, lineEnd.Y - lineStart.Y, rate);
                    splitLineSpeed = InsertSpeed(MinStepLength, finalV);
                    lineStart = insert;
                    getNext = false;
                    cut.Add(insert);
                }

                lastPoint = cut[^1];
                if (!fromLeft)
                {
                    cut.Reverse();
                }

                splitted.Add(extrusion.With(cut, splitLineSpeed));
            }

            if (lastPoint == input[^1])
            {
                if (idx == thisPath.Count - 1)
                {
                    result = [];
                    replaced = true;
                }

                continue;
            }

            (List<Point2> p1, List<Point2> p2) = SplitAt(extrusion.Points, ref lastPoint);
            if (splitted.Count == 0)
            {
                left.Add(extrusion.With(fromLeft ? p2 : p1, extrusion.Smooth)); // 原版此时取 back() 为未定义行为；不改已切段
            }
            else if (fromLeft)
            {
                splitted[^1].Points[^1] = lastPoint;
                left.Add(extrusion.With(p2, extrusion.Smooth));
            }
            else
            {
                splitted[^1].Points[0] = lastPoint;
                left.Add(extrusion.With(p1, extrusion.Smooth));
            }

            left.AddRange(thisPath.GetRange(idx + 1, thisPath.Count - idx - 1));
            result = left;
            replaced = true;
            break;
        }

        if (replaced)
        {
            var copy = new List<SPath>(result);
            thisPath.Clear();
            thisPath.AddRange(copy);
        }

        if (thisPath.Count > 0 && finalV != thisPath[0].Smooth)
        {
            foreach (SPath l in thisPath)
            {
                l.Smooth = finalV;
            }
        }

        output.AddRange(splitted);
    }

    /// <summary>原版 <c>Polyline::split_at</c>：点在折线顶点上时在该顶点切；否则投影到最近的边，在该边切并补上该点。</summary>
    internal static (List<Point2> P1, List<Point2> P2) SplitAt(List<Point2> pts, ref Point2 point)
    {
        int index = pts.IndexOf(point);
        if (index != -1)
        {
            (List<Point2> a, List<Point2> b) = SplitAtIndex(pts, index);
            point = a.Count >= 2 ? a[^1] : b[0];
            return (a, b);
        }

        int lineIdx = 0;
        Point2 p = pts[0];
        double min = Len(p, point);
        for (int i = 0; i + 1 < pts.Count; i++)
        {
            Point2 proj = Projection(point, pts[i], pts[i + 1]);
            if (Len(proj, point) < min)
            {
                p = proj;
                min = Len(p, point);
                lineIdx = i;
            }
        }

        index = pts.IndexOf(p);
        if (index != -1)
        {
            (List<Point2> a, List<Point2> b) = SplitAtIndex(pts, index);
            a.Add(point);
            b.Insert(0, point);
            return (a, b);
        }

        (List<Point2> p1, _) = SplitAtIndex(pts, lineIdx);
        p1.Add(point);
        (_, List<Point2> p2) = SplitAtIndex(pts, lineIdx + 1);
        p2.Insert(0, point);
        return (p1, p2);
    }

    private static (List<Point2> P1, List<Point2> P2) SplitAtIndex(List<Point2> pts, int index)
    {
        if (index == 0)
        {
            return ([pts[0]], [.. pts]);
        }

        if (index == pts.Count - 1)
        {
            return ([.. pts], [pts[^1]]);
        }

        return (pts.GetRange(0, index + 1), pts.GetRange(index, pts.Count - index));
    }

    private static Point2 Projection(Point2 p, Point2 a, Point2 b)
    {
        if (a == b)
        {
            return a;
        }

        double lx = b.X - (double)a.X, ly = b.Y - (double)a.Y;
        double t = (((p.X - (double)a.X) * lx) + ((p.Y - (double)a.Y) * ly)) / ((lx * lx) + (ly * ly));
        if (t >= 0 && t <= 1)
        {
            return new Point2((long)Math.Floor(a.X + (t * lx) + 0.5), (long)Math.Floor(a.Y + (t * ly) + 0.5));
        }

        return Len(p, a) <= Len(p, b) ? a : b;
    }

    /// <summary>原版 <c>Point + Point * double</c>：乘积逐坐标向零截断。</summary>
    private static Point2 Add(Point2 a, long dx, long dy, double t) => new(a.X + (long)(dx * t), a.Y + (long)(dy * t));

    internal static double Len(Point2 a, Point2 b)
    {
        double dx = b.X - (double)a.X, dy = b.Y - (double)a.Y;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }
}
