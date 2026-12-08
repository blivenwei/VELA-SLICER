using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;

namespace SlicerNet.Core.GCode;

/// <summary>
/// 外墙环收尾的内收擦嘴（<c>wipe_inward</c>）〔Lix GCode.cpp extrude_loop；GCode/WipePathHelpers.cpp offset_wipe_path_toward_support 及其辅助函数，逐函数照搬〕：
/// 开关为 1、内收距离 &gt; 0、耗材擦嘴开且擦嘴距离 &gt; 0、本区域本岛此前已写出内墙时，把擦嘴路径从刚打印的外墙平移 / 偏移到已打印的内墙一侧；找不到受支撑的路径时返回 null，照常擦嘴。
/// 返回的路径为原版 <c>m_wipe.path</c> 的存法：首点为哨兵（接缝点），执行时从当前位置走 points[1..]。写出器与层时间模型共用。AABB 线段树照原版建树与遍历（见 <see cref="Distancer"/>）。
/// </summary>
internal static class WipeInward
{
    private const double ScaledEpsilon = 100;

    private const double Epsilon = 1e-4;

    private const double MiterLimit = 3.0;

    private const double ReversalDotThreshold = -0.99;

    /// <summary>原版 min_support_alignment：候选方向偏离内墙方向超过 60° 时不认。</summary>
    private const double MinSupportAlignment = 0.5;

    /// <summary>
    /// 外墙环收尾的内收擦嘴请求（写出器与层时间模型共用）〔Lix GCode.cpp〕：<see cref="StoredPath"/> 求出路径时，照原版 <c>m_wipe.wipe(*this, 0.)</c> 只走 XY、不带 E、不回抽地沿它擦，
    /// 清空 <paramref name="output"/> 后填入请求并返回 true；否则不动 <paramref name="output"/>、返回 false。返回 true 时这条路径的擦嘴已用掉，其后的回抽原地写出。
    /// </summary>
    /// <remarks>
    /// 擦嘴速度〔Lix GCode.cpp〕：<c>role_based_wipe_speed</c> 开时取写出器当前速度（降速前、本环最后一段的 F），由调用方给 <paramref name="rawFeed"/>（mm/min）；
    /// F 行只在与已写出的 F 不同时写。其余按 <paramref name="wipeSpeed"/>（mm/s）。
    /// </remarks>
    internal static bool TryRequests(ExtrusionPath p, Point2? wipeStart, WriterSettings s, FilamentSettings fil, double wipeSpeed, double? rawFeed, List<MotionRequest> output)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(s);
        if (StoredPath(p, wipeStart, s, fil) is not { } stored)
        {
            return false;
        }

        if (s.RoleBasedWipeSpeed && rawFeed is double rf && rf > 0)
        {
            wipeSpeed = rf / 60;
        }

        // 原版 Wipe::wipe 以当前位置替换 points[0]，再走 points[1..]（擦嘴关回抽无关；retractNm 只作门槛，只走 XY 时不产出回抽）。
        output.Clear();
        TravelPlanner.Wipe(stored, WipePathKind.LoopWithGap, true, fil.WipeDistanceNm, wipeSpeed, Math.Max(1, fil.RetractLengthNm), fil.RetractSpeed, output,
            xyOnly: true, startOverride: wipeStart ?? LoopInwardMove.Printed(p)[^1]);
        return true;
    }

    internal static Point2[]? StoredPath(ExtrusionPath p, Point2? wipeStart, WriterSettings s, FilamentSettings fil)
    {
        ArgumentNullException.ThrowIfNull(p);
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(fil);
        if (p.LoopEnd is not LoopKind kind || p.WipeSupport is not { Inner.Length: > 0 } support || !s.WipeInward || !(s.WipeInwardDistance > 0)
            || !fil.Wipe || fil.WipeDistanceNm <= ScaledEpsilon)
        {
            return null;
        }

        Point2[] path = LoopInwardMove.Printed(p);
        if (path.Length < 2)
        {
            return null;
        }

        // 原版取环首路径的实际线宽（float mm），百分比按它折算，且不超过它。
        double width = (float)(support.FrontWidthNm / 1e6);
        double requested = s.WipeInwardDistancePercent ? width * s.WipeInwardDistance / 100 : s.WipeInwardDistance;
        double offset = Math.Min(requested, width) / 1e-6;
        if (offset <= ScaledEpsilon)
        {
            return null;
        }

        bool ccw = LoopInwardMove.SignedArea2(path) > 0;
        bool hole = kind == LoopKind.Hole;
        double nozzleMm = fil.NozzleDiameterNm / 1e6;
        double supportDistance = Math.Max(nozzleMm, width) / 1e-6;
        var polyline = new List<Point2>(path);
        if (!OffsetTowardSupport(polyline, path[0], path[^1], wipeStart ?? path[^1], OffsetDirection(ccw, hole), offset, fil.WipeDistanceNm,
                support.Inner, support.Printed, Lines(path), supportDistance))
        {
            return null;
        }

        return [.. polyline];
    }

    private static int OffsetDirection(bool ccw, bool hole)
    {
        int loopInside = ccw ? 1 : -1;
        return hole ? -loopInside : loopInside;
    }

    private static WipeLine[] Lines(Point2[] pts)
    {
        var lines = new WipeLine[Math.Max(0, pts.Length - 1)];
        for (int i = 1; i < pts.Length; i++)
        {
            lines[i - 1] = new WipeLine(pts[i - 1], pts[i]);
        }

        return lines;
    }

    private static double Tolerance(double distance, double relative = 0.1) => Math.Max(4 * ScaledEpsilon, relative * distance);

    private static bool PrepareSource(List<Point2> pts)
    {
        int w = 0;
        for (int r = 0; r < pts.Count; r++)
        {
            if (w == 0 || pts[r] != pts[w - 1])
            {
                pts[w++] = pts[r];
            }
        }

        pts.RemoveRange(w, pts.Count - w);
        if (pts.Count < 2)
        {
            return false;
        }

        for (int i = 1; i + 1 < pts.Count; i++)
        {
            V prev = V.Of(pts[i]) - V.Of(pts[i - 1]);
            V next = V.Of(pts[i + 1]) - V.Of(pts[i]);
            double dot = prev.Dot(next) / (prev.Norm * next.Norm);
            if (dot < ReversalDotThreshold)
            {
                return false;
            }
        }

        return true;
    }

    private static bool BuildOffsetPolyline(List<Point2> original, int dir, double offset, List<Point2> result, out int firstJoinIndex)
    {
        firstJoinIndex = 0;
        if (original.Count < 2)
        {
            return false;
        }

        var source = new List<Point2>(original);
        if (!PrepareSource(source))
        {
            return false;
        }

        int n = source.Count;
        WipeLine OffsetSegment(Point2 a, Point2 b)
        {
            V v = V.Of(b) - V.Of(a);
            double len = v.Norm;
            V perp = default;
            if (len > ScaledEpsilon)
            {
                perp = new V(-v.Y, v.X) * (dir * offset / len);
            }

            return new WipeLine(new Point2((long)(a.X + perp.X), (long)(a.Y + perp.Y)), new Point2((long)(b.X + perp.X), (long)(b.Y + perp.Y)));
        }

        result.Clear();
        WipeLine prevLine = OffsetSegment(source[0], source[1]);
        result.Add(prevLine.A);
        for (int i = 1; i + 1 < n; i++)
        {
            WipeLine nextLine = OffsetSegment(source[i], source[i + 1]);
            V previous = (V.Of(source[i]) - V.Of(source[i - 1])).Normalized;
            V next = (V.Of(source[i + 1]) - V.Of(source[i])).Normalized;
            double denominator = 1 + previous.Dot(next);
            bool bevel = denominator <= Epsilon;
            Point2 pt = default;
            if (!bevel)
            {
                V miter = (new V(-previous.Y, previous.X) + new V(-next.Y, next.X)) * (dir * offset / denominator);
                if (miter.Norm > MiterLimit * offset)
                {
                    bevel = true;
                }
                else
                {
                    pt = new Point2((long)(source[i].X + miter.X), (long)(source[i].Y + miter.Y));
                }
            }

            if (bevel)
            {
                result.Add(prevLine.B);
                if (nextLine.A != result[^1])
                {
                    result.Add(nextLine.A);
                }
            }
            else
            {
                result.Add(pt);
            }

            if (i == 1)
            {
                firstJoinIndex = result.Count - 1;
            }

            prevLine = nextLine;
        }

        result.Add(prevLine.B);
        return true;
    }

    private static bool StartsByBacktracking(List<Point2> path, Point2 actualStart)
    {
        if (path.Count < 3)
        {
            return false;
        }

        V connector = V.Of(path[1]) - V.Of(actualStart);
        V outgoing = V.Of(path[2]) - V.Of(path[1]);
        return connector.Dot(outgoing) < -4 * ScaledEpsilon * outgoing.Norm;
    }

    private static Point2 SamplePolylineAtDistance(List<Point2> polyline, double target)
    {
        Point2 result = polyline[0];
        for (int i = 1; i < polyline.Count && target > 0; i++)
        {
            V segment = V.Of(polyline[i]) - V.Of(result);
            double length = segment.Norm;
            if (length <= ScaledEpsilon)
            {
                continue;
            }

            if (target <= length)
            {
                return (V.Of(result) + (segment * (target / length))).Truncate();
            }

            target -= length;
            result = polyline[i];
        }

        return result;
    }

    private static double Length(List<Point2> pts)
    {
        double length = 0;
        for (int i = 1; i < pts.Count; i++)
        {
            length += (V.Of(pts[i]) - V.Of(pts[i - 1])).Norm;
        }

        return length;
    }

    private static void ClipEnd(List<Point2> pts, double distance)
    {
        while (distance > 0)
        {
            V last = V.Of(pts[^1]);
            pts.RemoveAt(pts.Count - 1);
            if (pts.Count == 0)
            {
                return;
            }

            V v = V.Of(pts[^1]) - last;
            double lsqr = v.Dot(v);
            if (lsqr > distance * distance)
            {
                pts.Add((last + (v * (distance / Math.Sqrt(lsqr)))).Truncate());
                return;
            }

            distance -= Math.Sqrt(lsqr);
        }
    }

    private static bool StoreWipePath(List<Point2> destination, Point2 seamStart, List<Point2> actual, double maxWipeLength)
    {
        if (actual.Count < 2 || maxWipeLength <= ScaledEpsilon)
        {
            return false;
        }

        double actualLength = Length(actual);
        if (actualLength <= ScaledEpsilon)
        {
            return false;
        }

        if (actualLength - maxWipeLength > ScaledEpsilon)
        {
            ClipEnd(actual, actualLength - maxWipeLength);
        }

        if (actual.Count < 2)
        {
            return false;
        }

        for (int i = 1; i < actual.Count; i++)
        {
            if (actual[i - 1] == actual[i])
            {
                return false;
            }
        }

        destination.Clear();
        destination.Add(seamStart);
        for (int i = 1; i < actual.Count; i++)
        {
            destination.Add(actual[i]);
        }

        return true;
    }

    private static bool OffsetWipePath(List<Point2> polyline, Point2 seamStart, Point2 seamEnd, Point2 wipeStart, int dir, double offset, double maxWipeLength)
    {
        if (polyline.Count == 0 || polyline[0] != seamStart || maxWipeLength <= ScaledEpsilon)
        {
            return false;
        }

        var original = new List<Point2>(polyline);
        double originalLength = Length(original);
        if (originalLength <= ScaledEpsilon)
        {
            return false;
        }

        double sourceLength = Math.Min(originalLength, maxWipeLength);
        var offsetPoints = new List<Point2>();
        while (true)
        {
            var source = new List<Point2>(original);
            double clipDistance = originalLength - sourceLength;
            if (clipDistance > ScaledEpsilon)
            {
                ClipEnd(source, clipDistance);
            }

            var wrapped = new List<Point2>(source.Count + 1);
            if (seamStart == seamEnd)
            {
                // 无间隙环：补上闭合边，使接缝处的斜接取闭合边与第一条出边。
                int closing = original.Count;
                while (closing > 0 && original[closing - 1] == seamStart)
                {
                    closing--;
                }

                if (closing == 0)
                {
                    return false;
                }

                wrapped.Add(original[closing - 1]);
            }
            else
            {
                wrapped.Add(seamEnd); // 间隙边只定接缝处的来向，其偏移不走
            }

            wrapped.AddRange(source);
            if (!BuildOffsetPolyline(wrapped, dir, offset, offsetPoints, out int firstJoin) || firstJoin == 0 || firstJoin >= offsetPoints.Count)
            {
                return false;
            }

            offsetPoints.RemoveRange(0, firstJoin);
            var actual = new List<Point2>(offsetPoints.Count + 1) { wipeStart };
            actual.AddRange(offsetPoints);

            // 内移点越过了偏移后的接缝斜接点：从喷嘴在出边上的投影进入。
            if (seamStart != seamEnd && wipeStart != seamStart && wipeStart != seamEnd
                && StartsByBacktracking(actual, wipeStart) && !StartsByBacktracking(actual, seamEnd))
            {
                int entry = 1;
                while (entry + 1 < actual.Count)
                {
                    V edge = V.Of(actual[entry + 1]) - V.Of(actual[entry]);
                    double projection = (V.Of(wipeStart) - V.Of(actual[entry])).Dot(edge);
                    if (projection <= 0)
                    {
                        break;
                    }

                    double sq = edge.Dot(edge);
                    if (projection < sq)
                    {
                        actual[entry] = (V.Of(actual[entry]) + (edge * (projection / sq))).Truncate();
                        break;
                    }

                    entry++;
                }

                actual.RemoveRange(1, entry - 1);
            }

            if (seamStart != seamEnd && wipeStart == seamEnd && StartsByBacktracking(actual, wipeStart))
            {
                return false; // 宽间隙或尖角使第一个斜接点落在出边之后：换对侧或平移候选
            }

            double actualLength = Length(actual);
            bool exhausted = originalLength - sourceLength <= ScaledEpsilon;
            if (actualLength + ScaledEpsilon < maxWipeLength && !exhausted)
            {
                double deficit = maxWipeLength - actualLength;
                double nextLength = Math.Min(originalLength, sourceLength + Math.Max(deficit, 2 * ScaledEpsilon));
                if (nextLength - sourceLength <= ScaledEpsilon)
                {
                    return false;
                }

                sourceLength = nextLength;
                continue;
            }

            return StoreWipePath(polyline, seamStart, actual, maxWipeLength);
        }
    }

    private static bool TranslatedWipePath(List<Point2> polyline, Point2 seamStart, Point2 seamEnd, Point2 wipeStart, V translation, double maxWipeLength)
    {
        if (translation.Norm <= ScaledEpsilon || maxWipeLength <= ScaledEpsilon)
        {
            return false;
        }

        var original = new List<Point2>(polyline);
        var actual = new List<Point2>(original.Count + 2) { wipeStart };
        void AppendTranslated(Point2 point)
        {
            Point2 translated = (V.Of(point) + translation).Truncate();
            if (translated != actual[^1])
            {
                actual.Add(translated);
            }
        }

        AppendTranslated(seamStart);
        foreach (Point2 point in original)
        {
            AppendTranslated(point);
        }

        if (seamStart != seamEnd && wipeStart == seamEnd && StartsByBacktracking(actual, wipeStart))
        {
            actual.RemoveRange(1, actual.Count - 1);
            AppendTranslated(seamEnd);
        }

        return StoreWipePath(polyline, seamStart, actual, maxWipeLength);
    }

    private static bool SegmentIsSupported(Point2 start, Point2 end, Distancer distancer, double maxDistance)
    {
        Point2 midpoint = ((V.Of(start) + V.Of(end)) * 0.5).Truncate();
        (double distance, int lineIndex, _) = distancer.Extra(midpoint);
        if (distance > maxDistance)
        {
            return false;
        }

        WipeLine line = distancer.Lines[lineIndex];
        if (Distancer.DistanceTo(line, start) <= maxDistance && Distancer.DistanceTo(line, end) <= maxDistance)
        {
            return true;
        }

        if (distancer.Distance(start) > maxDistance || distancer.Distance(end) > maxDistance)
        {
            return false;
        }

        if ((V.Of(end) - V.Of(start)).Norm <= ScaledEpsilon)
        {
            return false;
        }

        return SegmentIsSupported(start, midpoint, distancer, maxDistance) && SegmentIsSupported(midpoint, end, distancer, maxDistance);
    }

    private static double? SupportScore(List<Point2> polyline, Point2 wipeStart, Distancer target, Distancer allSupport, double maxDistance)
    {
        if (polyline.Count < 2 || target.Lines.Length == 0 || maxDistance <= 0)
        {
            return null;
        }

        if (target.Distance(wipeStart) > (MiterLimit * maxDistance) + (4 * ScaledEpsilon))
        {
            return null;
        }

        Point2 previous = wipeStart;
        for (int i = 1; i < polyline.Count; i++)
        {
            if (!SegmentIsSupported(previous, polyline[i], allSupport, maxDistance + (4 * ScaledEpsilon)))
            {
                return null;
            }

            previous = polyline[i];
        }

        return target.Distance(polyline[1]);
    }

    private static bool InitialConnectorIsClear(List<Point2> polyline, Point2 wipeStart, Point2 seamStart, Distancer current, double contactTolerance)
    {
        if (polyline.Count < 2 || polyline[1] == wipeStart)
        {
            return false;
        }

        if (seamStart == wipeStart)
        {
            return true;
        }

        var connector = new WipeLine(wipeStart, polyline[1]);
        foreach (WipeLine line in current.Lines)
        {
            if (Distancer.Intersection(connector, line) is Point2 hit && (V.Of(hit) - V.Of(wipeStart)).Norm > contactTolerance)
            {
                return false;
            }
        }

        double d2 = Distancer.DistanceSquared(connector, seamStart, out Point2 closest);
        return !(d2 <= contactTolerance * contactTolerance && (V.Of(closest) - V.Of(wipeStart)).Norm > contactTolerance);
    }

    private static V? SupportOffsetAtStart(List<Point2> source, Point2 localOrigin, bool disambiguate, Distancer support, double maxSupportDistance)
    {
        if (source.Count < 2)
        {
            return null;
        }

        Point2 query = disambiguate ? SamplePolylineAtDistance(source, 2 * maxSupportDistance) : source[0];
        (_, int nearestIndex, Point2 nearestPoint) = support.Extra(query);
        WipeLine nearestLine = support.Lines[nearestIndex];
        V sampled = V.Of(nearestPoint) - V.Of(query);
        if (disambiguate)
        {
            V edge = V.Of(nearestLine.B) - V.Of(nearestLine.A);
            if (edge.Norm > ScaledEpsilon)
            {
                V tangent = edge.Normalized;
                sampled -= tangent * sampled.Dot(tangent);
            }
        }

        if (sampled.Norm <= ScaledEpsilon)
        {
            return null;
        }

        if (!disambiguate)
        {
            return sampled;
        }

        V sampledDirection = sampled.Normalized;
        V local = sampled;
        double best = double.PositiveInfinity;
        double radius = (2 * maxSupportDistance) + (4 * ScaledEpsilon);
        foreach (int lineIndex in support.InRadius(localOrigin, radius))
        {
            double d2 = Distancer.DistanceSquared(support.Lines[lineIndex], localOrigin, out Point2 localSupport);
            V candidate = V.Of(localSupport) - V.Of(localOrigin);
            double candidateDistance = Math.Sqrt(d2);
            if (candidateDistance <= ScaledEpsilon)
            {
                continue;
            }

            double alignment = candidate.Normalized.Dot(sampledDirection);
            if (alignment < MinSupportAlignment)
            {
                continue;
            }

            double score = candidateDistance / alignment;
            if (score < best)
            {
                best = score;
                local = candidate;
            }
        }

        return local;
    }

    private static double ExecutableLength(List<Point2> stored, Point2 wipeStart)
    {
        if (stored.Count < 2)
        {
            return 0;
        }

        double length = (V.Of(stored[1]) - V.Of(wipeStart)).Norm;
        for (int i = 2; i < stored.Count; i++)
        {
            length += (V.Of(stored[i]) - V.Of(stored[i - 1])).Norm;
        }

        return length;
    }

    private static WipeLine[] MaterialSideSupportLines(List<Point2> path, Point2 seam, int preferredDir, WipeLine[] supportLines)
    {
        if (path.Count < 4 || path[0] != path[^1])
        {
            return [];
        }

        int outgoing = -1;
        for (int i = 1; i < path.Count; i++)
        {
            if (path[i] != seam)
            {
                outgoing = i;
                break;
            }
        }

        int incoming = -1;
        for (int i = path.Count - 2; i >= 0; i--)
        {
            if (path[i] != seam)
            {
                incoming = i;
                break;
            }
        }

        if (outgoing < 0 || incoming < 0)
        {
            return [];
        }

        V o = (V.Of(path[outgoing]) - V.Of(seam)).Normalized;
        V inc = (V.Of(seam) - V.Of(path[incoming])).Normalized;
        V material = (new V(-o.Y, o.X) + new V(-inc.Y, inc.X)) * preferredDir;
        if (material.Norm <= Epsilon)
        {
            return [];
        }

        var result = new List<WipeLine>(supportLines.Length);
        foreach (WipeLine line in supportLines)
        {
            Distancer.DistanceSquared(line, seam, out Point2 closest);
            if ((V.Of(closest) - V.Of(seam)).Dot(material) > ScaledEpsilon)
            {
                result.Add(line);
            }
        }

        return [.. result];
    }

    private static bool StaysOnMaterialSide(List<Point2> path, Point2 pathStart, V supportDirection, Distancer target, Distancer current, double effectiveOffset, bool requireClearance)
    {
        if (path.Count < 2 || supportDirection.Norm <= Epsilon || target.Lines.Length == 0 || current.Lines.Length == 0 || effectiveOffset <= ScaledEpsilon)
        {
            return false;
        }

        V initial = V.Of(path[1]) - V.Of(pathStart);
        if (initial.Norm <= ScaledEpsilon || initial.Normalized.Dot(supportDirection.Normalized) < MinSupportAlignment)
        {
            return false;
        }

        double minimumClearance = effectiveOffset - Tolerance(effectiveOffset, 0.25);
        WipeLine[] lines = current.Lines;
        static V LeftNormal(WipeLine line)
        {
            V edge = V.Of(line.B) - V.Of(line.A);
            return edge.Norm <= ScaledEpsilon ? default : new V(-edge.Y, edge.X).Normalized;
        }

        bool OnMaterialSide(Point2 point, bool checkClearance)
        {
            (double distance, int index, Point2 nearestPt) = current.Extra(point);
            if (index < 0 || index >= lines.Length)
            {
                return false;
            }

            WipeLine line = lines[index];
            V nearest = V.Of(nearestPt);
            V normal = LeftNormal(line);
            WipeLine previous = lines[(index + lines.Length - 1) % lines.Length];
            WipeLine next = lines[(index + 1) % lines.Length];
            if ((nearest - V.Of(line.A)).Norm <= ScaledEpsilon && previous.B == line.A)
            {
                normal += LeftNormal(previous);
            }

            if ((nearest - V.Of(line.B)).Norm <= ScaledEpsilon && next.A == line.B)
            {
                normal += LeftNormal(next);
            }

            if (normal.Norm <= Epsilon)
            {
                return false;
            }

            normal = normal.Normalized;
            (_, _, Point2 supportPoint) = target.Extra(nearestPt);
            double supportSide = (V.Of(supportPoint) - nearest).Dot(normal);
            if (Math.Abs(supportSide) <= 4 * ScaledEpsilon)
            {
                return false;
            }

            double side = (V.Of(point) - nearest).Dot(normal) * (supportSide > 0 ? 1 : -1);
            return side >= -4 * ScaledEpsilon && (!checkClearance || distance + (4 * ScaledEpsilon) >= minimumClearance);
        }

        Point2 prev = path[1];
        if (!OnMaterialSide(prev, requireClearance))
        {
            return false;
        }

        for (int i = 2; i < path.Count; i++)
        {
            V segment = V.Of(path[i]) - V.Of(prev);
            long samples = Math.Max(1, (long)Math.Ceiling(segment.Norm / effectiveOffset));
            for (long k = 1; k <= samples; k++)
            {
                Point2 point = (V.Of(prev) + (segment * ((double)k / samples))).Truncate();
                if (!OnMaterialSide(point, requireClearance))
                {
                    return false;
                }
            }

            prev = path[i];
        }

        return true;
    }

    private sealed record Candidate(List<Point2> Path, double SupportScore, double PathLength);

    /// <summary>原版 offset_wipe_path_toward_support〔Lix GCode/WipePathHelpers.cpp〕：在偏移、平移、直接内移、沿来向墙反走几种候选中按支撑分数与长度选一条；都不受支撑时返回
    /// false，<paramref name="polyline"/> 不动。</summary>
    private static bool OffsetTowardSupport(List<Point2> polyline, Point2 seamStart, Point2 seamEnd, Point2 wipeStart, int preferredDir, double offsetDist, double maxWipeLength,
        WipeLine[] targetLines, WipeLine[] printedLines, WipeLine[] currentLines, double maxSupportDistance)
    {
        if (polyline.Count < 2 || targetLines.Length == 0 || currentLines.Length == 0 || offsetDist <= ScaledEpsilon
            || maxWipeLength <= ScaledEpsilon || maxSupportDistance <= ScaledEpsilon)
        {
            return false;
        }

        WipeLine[] candidateSupport = targetLines;
        if (seamStart == seamEnd)
        {
            candidateSupport = MaterialSideSupportLines(polyline, seamStart, preferredDir, targetLines);
            if (candidateSupport.Length == 0)
            {
                return false;
            }
        }

        var support = new Distancer(candidateSupport);
        if (SupportOffsetAtStart(polyline, seamEnd, seamStart != seamEnd, support, maxSupportDistance) is not V towardSupport)
        {
            return false;
        }

        double localSupportDistance = towardSupport.Norm;
        double effectiveOffset = Math.Min(offsetDist, localSupportDistance);
        if (effectiveOffset <= ScaledEpsilon)
        {
            return false;
        }

        V supportDirection = towardSupport * (1 / localSupportDistance);
        var allSupport = new Distancer([.. printedLines, .. currentLines]);
        var current = new Distancer(currentLines);
        double contactTolerance = Tolerance(effectiveOffset);

        Candidate? Validate(List<Point2> path, Point2 pathStart, Point2 directionStart, double pathContactTolerance, V candidateDirection, double candidateOffset, bool requireClearance = true)
        {
            bool backtracks = seamStart != seamEnd && StartsByBacktracking(path, wipeStart);
            bool materialSide = StaysOnMaterialSide(path, directionStart, candidateDirection, support, current, candidateOffset, requireClearance && seamStart == seamEnd);
            bool connectorClear = InitialConnectorIsClear(path, wipeStart, pathStart, current, pathContactTolerance);
            if (backtracks || !materialSide || !connectorClear)
            {
                return null;
            }

            if (SupportScore(path, wipeStart, support, allSupport, maxSupportDistance) is not double score)
            {
                return null;
            }

            return new Candidate(path, score, ExecutableLength(path, wipeStart));
        }

        Candidate? OffsetCandidate(int dir)
        {
            var path = new List<Point2>(polyline);
            if (!OffsetWipePath(path, seamStart, seamEnd, wipeStart, dir, effectiveOffset, maxWipeLength))
            {
                return null;
            }

            return Validate(path, seamStart, seamStart, contactTolerance, supportDirection, effectiveOffset);
        }

        Candidate? preferred = OffsetCandidate(preferredDir);
        Candidate? alternate = OffsetCandidate(-preferredDir);

        Candidate? TranslatedCandidate(List<Point2> source, Point2 sourceStart, Point2 sourceEnd, V candidateSupportOffset)
        {
            double supportDistance = candidateSupportOffset.Norm;
            double candidateOffset = Math.Min(offsetDist, supportDistance);
            if (candidateOffset <= ScaledEpsilon)
            {
                return null;
            }

            V translation = candidateSupportOffset * (candidateOffset / supportDistance);
            if (!TranslatedWipePath(source, sourceStart, sourceEnd, wipeStart, translation, maxWipeLength))
            {
                return null;
            }

            return Validate(source, sourceStart, sourceStart, Tolerance(candidateOffset), candidateSupportOffset * (1 / supportDistance), candidateOffset);
        }

        Candidate? translated = TranslatedCandidate(new List<Point2>(polyline), seamStart, seamEnd, towardSupport);

        Candidate? DirectCandidate(Point2 origin, V candidateSupportOffset)
        {
            double supportDistance = candidateSupportOffset.Norm;
            double candidateOffset = Math.Min(offsetDist, supportDistance);
            if (candidateOffset <= ScaledEpsilon)
            {
                return null;
            }

            V direction = candidateSupportOffset * (1 / supportDistance);
            Point2 destination = (V.Of(origin) + (direction * candidateOffset)).Truncate();
            if (destination == wipeStart)
            {
                return null;
            }

            var path = new List<Point2>();
            if (!StoreWipePath(path, seamStart, [wipeStart, destination], maxWipeLength))
            {
                return null;
            }

            return Validate(path, origin, wipeStart, Tolerance(candidateOffset), direction, candidateOffset, false);
        }

        Candidate? direct = DirectCandidate(seamEnd, towardSupport);

        double lengthMargin = Tolerance(maxWipeLength);
        Candidate? reversed = null;
        if (seamStart != seamEnd && polyline[^1] == seamEnd)
        {
            // 宽间隙跨在尖角上：沿已打印的来向墙反走。
            var reversedSource = new List<Point2>(polyline);
            reversedSource.Reverse();
            if (SupportOffsetAtStart(reversedSource, seamEnd, true, support, maxSupportDistance) is V reversedOffset)
            {
                reversed = TranslatedCandidate(new List<Point2>(reversedSource), seamEnd, seamEnd, reversedOffset);
                if (reversed is null || reversed.PathLength + lengthMargin < maxWipeLength)
                {
                    double reverseOffset = Math.Min(offsetDist, reversedOffset.Norm);
                    if (reverseOffset > ScaledEpsilon && OffsetWipePath(reversedSource, seamEnd, seamStart, wipeStart, -preferredDir, reverseOffset, maxWipeLength))
                    {
                        reversedSource[0] = seamStart;
                        Candidate? candidate = Validate(reversedSource, seamEnd, seamEnd, Tolerance(reverseOffset), reversedOffset.Normalized, reverseOffset);
                        if (candidate is not null && (reversed is null
                            || (candidate.PathLength > reversed.PathLength + lengthMargin && candidate.SupportScore <= reversed.SupportScore + Tolerance(reverseOffset))))
                        {
                            reversed = candidate;
                        }
                    }
                }
            }
        }

        double directionChangeMargin = Tolerance(effectiveOffset);
        Candidate? selected = preferred;
        if (translated is not null && (selected is null || translated.SupportScore + directionChangeMargin < selected.SupportScore))
        {
            selected = translated;
        }

        selected ??= direct;
        selected ??= alternate;
        if (reversed is not null && (selected is null
            || (reversed.PathLength > selected.PathLength + lengthMargin && reversed.SupportScore <= selected.SupportScore + directionChangeMargin)))
        {
            selected = reversed;
        }

        if (selected is null)
        {
            return false;
        }

        polyline.Clear();
        polyline.AddRange(selected.Path);
        return true;
    }

    private readonly record struct V(double X, double Y)
    {
        public static V Of(Point2 p) => new(p.X, p.Y);

        public double Norm => Math.Sqrt((X * X) + (Y * Y));

        public V Normalized
        {
            get
            {
                double n = Norm;
                return n > 0 ? new V(X / n, Y / n) : this;
            }
        }

        public double Dot(V o) => (X * o.X) + (Y * o.Y);

        /// <summary>原版 <c>cast&lt;coord_t&gt;()</c>：向 0 截断。</summary>
        public Point2 Truncate() => new((long)X, (long)Y);

        public static V operator +(V a, V b) => new(a.X + b.X, a.Y + b.Y);

        public static V operator -(V a, V b) => new(a.X - b.X, a.Y - b.Y);

        public static V operator *(V a, double k) => new(a.X * k, a.Y * k);
    }

    /// <summary>原版 AABBTreeLines::LinesDistancer〔Lix AABBTreeLines.hpp、AABBTreeIndirect.hpp〕：按原版建树与遍历次序查询，距离相等时取到的线段与原版相同（内收擦嘴的候选方向依赖这一取法）。</summary>
    private sealed class Distancer
    {
        private const int Npos = -1;
        private const int Inner = -2;

        private readonly int[] _idx;
        private readonly long[] _box; // 每结点 minX, minY, maxX, maxY

        public Distancer(WipeLine[] lines)
        {
            Lines = lines;
            int n = lines.Length;
            if (n == 0)
            {
                _idx = [];
                _box = [];
                return;
            }

            int size = 1;
            while (size < n)
            {
                size <<= 1;
            }

            _idx = new int[(size * 2) - 1];
            Array.Fill(_idx, Npos);
            _box = new long[_idx.Length * 4];
            var input = new Item[n];
            for (int i = 0; i < n; i++)
            {
                WipeLine l = lines[i];
                input[i] = new Item(i, Math.Min(l.A.X, l.B.X), Math.Min(l.A.Y, l.B.Y), Math.Max(l.A.X, l.B.X), Math.Max(l.A.Y, l.B.Y),
                    (long)((l.A.X + l.B.X) * 0.5), (long)((l.A.Y + l.B.Y) * 0.5)); // 原版 Point operator*(double)：向 0 截断
            }

            Build(input, 0, 0, n - 1);
        }

        public WipeLine[] Lines { get; }

        private readonly record struct Item(int Idx, long MinX, long MinY, long MaxX, long MaxY, long Cx, long Cy)
        {
            public long C(int dim) => dim == 0 ? Cx : Cy;
        }

        private void SetBox(int node, long minX, long minY, long maxX, long maxY)
        {
            _box[node * 4] = minX;
            _box[(node * 4) + 1] = minY;
            _box[(node * 4) + 2] = maxX;
            _box[(node * 4) + 3] = maxY;
        }

        private void Build(Item[] input, int node, int left, int right)
        {
            if (left == right)
            {
                _idx[node] = input[left].Idx;
                SetBox(node, input[left].MinX, input[left].MinY, input[left].MaxX, input[left].MaxY);
                return;
            }

            long minX = input[left].MinX, minY = input[left].MinY, maxX = input[left].MaxX, maxY = input[left].MaxY;
            for (int i = left + 1; i <= right; i++)
            {
                minX = Math.Min(minX, input[i].MinX);
                minY = Math.Min(minY, input[i].MinY);
                maxX = Math.Max(maxX, input[i].MaxX);
                maxY = Math.Max(maxY, input[i].MaxY);
            }

            int dimension = (maxY - minY) > (maxX - minX) ? 1 : 0; // Eigen maxCoeff：相等取第一个
            int center = (left + right) / 2;
            Partition(input, dimension, left, right, center);
            _idx[node] = Inner;
            SetBox(node, minX, minY, maxX, maxY);
            Build(input, (node * 2) + 1, left, center);
            Build(input, (node * 2) + 2, center + 1, right);
        }

        private static void Partition(Item[] input, int dim, int left, int right, int k)
        {
            while (left < right)
            {
                int center = (left + right) / 2;
                long leftValue = input[left].C(dim);
                long centerValue = input[center].C(dim);
                long rightValue = input[right].C(dim);
                if (leftValue > centerValue)
                {
                    (input[left], input[center]) = (input[center], input[left]);
                    (leftValue, centerValue) = (centerValue, leftValue);
                }

                if (leftValue > rightValue)
                {
                    (input[left], input[right]) = (input[right], input[left]);
                    rightValue = leftValue;
                }

                if (centerValue > rightValue)
                {
                    (input[center], input[right]) = (input[right], input[center]);
                    centerValue = rightValue;
                }

                long pivot = centerValue;
                if (right <= left + 2)
                {
                    break;
                }

                int i = left;
                int j = right - 1;
                (input[center], input[j]) = (input[j], input[center]);
                for (;;)
                {
                    while (input[++i].C(dim) < pivot)
                    {
                    }

                    while (input[--j].C(dim) > pivot && i < j)
                    {
                    }

                    if (i >= j)
                    {
                        break;
                    }

                    (input[i], input[j]) = (input[j], input[i]);
                }

                (input[i], input[right - 1]) = (input[right - 1], input[i]);
                if (k < i)
                {
                    right = i - 1;
                }
                else if (k == i)
                {
                    break;
                }
                else
                {
                    left = i + 1;
                }
            }
        }

        private bool BoxContains(int node, Point2 p) =>
            _box[node * 4] <= p.X && p.X <= _box[(node * 4) + 2] && _box[(node * 4) + 1] <= p.Y && p.Y <= _box[(node * 4) + 3];

        private double ExteriorDistance2(int node, Point2 p)
        {
            long d = 0;
            for (int k = 0; k < 2; k++)
            {
                long v = k == 0 ? p.X : p.Y;
                long mn = _box[(node * 4) + k], mx = _box[(node * 4) + 2 + k];
                long aux = v < mn ? mn - v : v > mx ? v - mx : 0;
                d += aux * aux;
            }

            return d;
        }

        private double Nearest(int node, Point2 origin, double up, ref int hit, ref Point2 hitPoint)
        {
            if (_idx[node] != Inner)
            {
                double d2 = DistanceSquared(Lines[_idx[node]], origin, out Point2 np);
                if (d2 < up)
                {
                    hit = _idx[node];
                    hitPoint = np;
                    up = d2;
                }

                return up;
            }

            int ln = (node * 2) + 1, rn = ln + 1;
            bool lookedLeft = false, lookedRight = false;
            void Look(int child, ref bool looked, ref int h, ref Point2 c, ref double u)
            {
                int hi = 0;
                Point2 ci = c;
                double d = Nearest(child, origin, u, ref hi, ref ci);
                if (d < u)
                {
                    h = hi;
                    c = ci;
                    u = d;
                }

                looked = true;
            }

            if (BoxContains(ln, origin))
            {
                Look(ln, ref lookedLeft, ref hit, ref hitPoint, ref up);
            }

            if (BoxContains(rn, origin))
            {
                Look(rn, ref lookedRight, ref hit, ref hitPoint, ref up);
            }

            double leftUp = ExteriorDistance2(ln, origin), rightUp = ExteriorDistance2(rn, origin);
            if (leftUp < rightUp)
            {
                if (!lookedLeft && leftUp < up)
                {
                    Look(ln, ref lookedLeft, ref hit, ref hitPoint, ref up);
                }

                if (!lookedRight && rightUp < up)
                {
                    Look(rn, ref lookedRight, ref hit, ref hitPoint, ref up);
                }
            }
            else
            {
                if (!lookedRight && rightUp < up)
                {
                    Look(rn, ref lookedRight, ref hit, ref hitPoint, ref up);
                }

                if (!lookedLeft && leftUp < up)
                {
                    Look(ln, ref lookedLeft, ref hit, ref hitPoint, ref up);
                }
            }

            return up;
        }

        public (double Distance, int Index, Point2 Nearest) Extra(Point2 p)
        {
            if (_idx.Length == 0)
            {
                return (double.PositiveInfinity, -1, default);
            }

            int hit = -1;
            Point2 np = default;
            double d2 = Nearest(0, p, double.PositiveInfinity, ref hit, ref np);
            return (Math.Sqrt(d2), hit, np);
        }

        public double Distance(Point2 p) => Extra(p).Distance;

        public List<int> InRadius(Point2 p, double radius)
        {
            var result = new List<int>();
            if (_idx.Length > 0)
            {
                Within(0, p, radius * radius, result);
            }

            return result;
        }

        private void Within(int node, Point2 p, double limit, List<int> found)
        {
            if (_idx[node] != Inner)
            {
                if (DistanceSquared(Lines[_idx[node]], p, out _) < limit)
                {
                    found.Add(_idx[node]);
                }

                return;
            }

            int ln = (node * 2) + 1, rn = ln + 1;
            if (ExteriorDistance2(ln, p) < limit)
            {
                Within(ln, p, limit, found);
            }

            if (ExteriorDistance2(rn, p) < limit)
            {
                Within(rn, p, limit, found);
            }
        }

        public static double DistanceTo(WipeLine line, Point2 p) => Math.Sqrt(DistanceSquared(line, p, out _));

        public static double DistanceSquared(WipeLine line, Point2 p, out Point2 nearest)
        {
            V v = V.Of(line.B) - V.Of(line.A);
            V va = V.Of(p) - V.Of(line.A);
            double l2 = v.Dot(v);
            if (l2 == 0)
            {
                nearest = line.A;
                return va.Dot(va);
            }

            double t = va.Dot(v) / l2;
            if (t <= 0)
            {
                nearest = line.A;
                return va.Dot(va);
            }

            if (t >= 1)
            {
                nearest = line.B;
                V vb = V.Of(p) - V.Of(line.B);
                return vb.Dot(vb);
            }

            nearest = (V.Of(line.A) + (v * t)).Truncate();
            V d = (v * t) - va;
            return d.Dot(d);
        }

        public static Point2? Intersection(WipeLine l1, WipeLine l2)
        {
            V v1 = V.Of(l1.B) - V.Of(l1.A);
            V v2 = V.Of(l2.B) - V.Of(l2.A);
            double denom = (v1.X * v2.Y) - (v1.Y * v2.X);
            if (Math.Abs(denom) < Epsilon)
            {
                return null;
            }

            V v12 = V.Of(l1.A) - V.Of(l2.A);
            double t1 = ((v2.X * v12.Y) - (v2.Y * v12.X)) / denom;
            double t2 = ((v1.X * v12.Y) - (v1.Y * v12.X)) / denom;
            if (t1 >= 0 && t1 <= 1.0f && t2 >= 0 && t2 <= 1.0f)
            {
                return (V.Of(l1.A) + (v1 * t1)).Truncate();
            }

            return null;
        }
    }
}
