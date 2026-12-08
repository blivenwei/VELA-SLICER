using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Infill;

/// <summary>
/// 支撑基体的线端连接，照原版行为〔Lix 3bd21e04 `Fill/FillBase.cpp`：`mark_boundary_segments_overlapping_infill`、`base_support_extend_infill_lines`、
/// `emit_loops_in_band`、`evaluate_support_arch_cost` / `evaluate_support_arches`、`connect_base_support`〕。输入为旋转系中的竖直线（每条两点、低端在前，按 x 再按 y 排）与其边界环 C；
/// 建图复用 <see cref="BuildGraph"/>。与原版的差异只在确定性（代价并列按弧序号定先后；原版 std::sort 不稳定）、环起点（本引擎规范环起点为字典序最小顶点）与数值类型（binary64）。坐标 nm。
/// </summary>
internal static partial class BoundaryConnect
{
    /// <summary>
    /// 连接支撑基体线。<paramref name="spacing"/> 为流线距 s（nm，原版 scale_(spacing)，double），<paramref name="density"/> 为原版 FillParams::density（float）。
    /// 输出次序照原版：先是无线端的整环、贴线弧在线带内的部分、长弧与端帽，最后是连接后的各线链。
    /// </summary>
    internal static List<Point2[]> ConnectBaseSupport(IReadOnlyList<Point2[]> infill, IReadOnlyList<Point2[]> boundary, double spacing, float density)
    {
        ArgumentNullException.ThrowIfNull(infill);
        ArgumentNullException.ThrowIfNull(boundary);
        var lines = new List<List<Point2>>(infill.Count);
        foreach (Point2[] l in infill)
        {
            lines.Add([l[0], l[^1]]);
        }

        var output = new List<List<Point2>>();
        if (boundary.Count == 0)
        {
            return [];
        }

        (List<List<Point2>> contours, List<double[]> parameters, Cp[] cps, List<Cp>[] onContour) = BuildGraph(lines, boundary, spacing);
        double halfWidth = 0.5 * spacing;
        double lineSpacing = spacing / (double)density;
        double minArch = 1.3 * lineSpacing;
        double trimLength = halfWidth * 0.3;

        MarkOverlapping(contours, parameters, cps, lines, spacing);

        // 没有线端的边界环：整环作为周边挤出，末端让出 trim_length。
        for (int r = 0; r < contours.Count; r++)
        {
            if (onContour[r].Count == 0 && parameters[r][^1] > trimLength + (0.5 * lineSpacing))
            {
                var pl = new List<Point2>(contours[r]) { contours[r][0] };
                PolylineClipEnd(pl, trimLength);
                if (pl.Count > 1)
                {
                    output.Add(pl);
                }
            }
        }

        // 两侧都被线修剪过的弧：只出它离开两条线之后、落在两线之间线带内的部分。
        foreach (Cp cp in cps)
        {
            if (cp.Contour < 0 || cp.Next is null || !cp.NextTrimmed || !cp.Next.PrevTrimmed)
            {
                continue;
            }

            List<Point2> contour = contours[cp.Contour];
            double[] cparams = parameters[cp.Contour];
            long x = contour[cp.PointIdx].X;
            long left, right;
            if ((cp.Index & 1) == 0)
            {
                left = (long)(x + halfWidth);
                right = (long)(x + (lineSpacing - halfWidth));
            }
            else
            {
                left = (long)(x - (lineSpacing - halfWidth));
                right = (long)(x - halfWidth);
            }

            double len = cparams[^1];
            double start = cp.Param + cp.NotTakenNext;
            double end = cp.Next.Param - cp.Next.NotTakenPrev;
            if (start >= len)
            {
                start -= len;
            }

            if (end < 0)
            {
                end += len;
            }

            EmitLoopsInBand(left, right, contour, cparams, start, end, 0.5 * lineSpacing, output);
        }

        ExtendLines(lines, contours, parameters, cps, lineSpacing);

        var merged = new int[lines.Count];
        for (int i = 0; i < merged.Length; i++)
        {
            merged[i] = i;
        }

        int Merged(Cp cp)
        {
            int idx = cp.Index / 2;
            for (int last = idx; ;)
            {
                int lower = merged[last];
                if (lower == last)
                {
                    merged[idx] = last;
                    return last;
                }

                last = lower;
            }
        }

        void TakeNext(Cp cp, bool takeFirst)
        {
            Cp cp1 = cp, cp2 = cp.Next!;
            if (takeFirst ? cp1.Consumed : cp2.Consumed)
            {
                return;
            }

            int idx1 = Merged(cp1), idx2 = Merged(cp2);
            List<Point2> polyline1 = lines[idx1], polyline2 = lines[idx2];
            List<Point2> contour = contours[cp1.Contour];
            double[] cparams = parameters[cp1.Contour];
            bool trimmed = takeFirst ? cp1.NextTrimmed : cp2.PrevTrimmed;
            if (!trimmed)
            {
                // 闭环、T 形接头或同一条线两端自连：末端让出 trim_length。
                trimmed = cp1 == cp2 || idx1 == idx2 || (takeFirst ? cp2.Consumed : cp1.Consumed) || cp2 == cps[cp1.Index ^ 1];
                if (trimmed)
                {
                    double len = cp1 == cp2 ? cparams[^1] : Ccw(cp1.Param, cp2.Param, cparams[^1]);
                    if (takeFirst)
                    {
                        cp1.TrimNext(Math.Max(0, len - trimLength - Eps));
                        cp2.TrimPrev(0);
                    }
                    else
                    {
                        cp1.TrimNext(0);
                        cp2.TrimPrev(Math.Max(0, len - trimLength - Eps));
                    }
                }
            }

            if (trimmed)
            {
                if (takeFirst)
                {
                    TakeLimited(polyline1, contour, cparams, cp1, cp2, clockwise: false, 1e10, halfWidth, lixLerp: true);
                }
                else
                {
                    TakeLimited(polyline2, contour, cparams, cp2, cp1, clockwise: true, 1e10, halfWidth, lixLerp: true);
                }
            }
            else if (!cp1.Consumed && !cp2.Consumed)
            {
                if (contour[cp1.PointIdx] == polyline1[0])
                {
                    polyline1.Reverse();
                }

                if (contour[cp2.PointIdx] == polyline2[^1])
                {
                    polyline2.Reverse();
                }

                Take(polyline1, polyline2, contour, cp1, cp2, clockwise: false);
                if (idx2 < idx1)
                {
                    lines[idx2] = polyline1;
                    lines[idx1] = [];
                    merged[idx1] = merged[idx2];
                }
                else
                {
                    lines[idx2] = [];
                    merged[idx2] = merged[idx1];
                }
            }
        }

        Point2 Pt(Cp cp) => contours[cp.Contour][cp.PointIdx];

        foreach (Cp cp in cps)
        {
            if (cp.Contour < 0 || cp.Consumed)
            {
                continue;
            }

            Cp other = cps[cp.Index ^ 1];
            bool canPrev = cp.CouldTakePrev && Pt(cp).X == Pt(cp.Prev!).X && !cp.Prev!.Consumed && cp.Prev != other;
            bool canNext = cp.CouldTakeNext && Pt(cp).X == Pt(cp.Next!).X && !cp.Next!.Consumed && cp.Next != other;
            bool verticalPrev = cp.PrevTrimmed == cp.NextTrimmed ? cp.NotTakenPrev > cp.NotTakenNext : !cp.PrevTrimmed && cp.NextTrimmed;
            if (canPrev && (!canNext || verticalPrev))
            {
                if (!cp.PrevTrimmed || cp.NotTakenPrev > minArch)
                {
                    TakeNext(cp.Prev!, takeFirst: false);
                }
            }
            else if (canNext)
            {
                if (!cp.NextTrimmed || cp.NotTakenNext > minArch)
                {
                    TakeNext(cp, takeFirst: true);
                }
            }
        }

        // 各线端前后两段弧的代价（弧序号 2·线端 + 0 为前、+ 1 为后）。
        var cost = new double[cps.Length * 2];
        var selfLoop = new bool[cps.Length * 2];
        var arc = new List<Point2>();
        foreach (Cp cp in cps)
        {
            if (cp.Contour < 0)
            {
                continue;
            }

            Cp other = cps[cp.Index ^ 1];
            selfLoop[cp.Index * 2] = cp.Prev == other;
            selfLoop[(cp.Index * 2) + 1] = cp.Next == other;
            List<Point2> contour = contours[cp.Contour];
            double[] cparams = parameters[cp.Contour];
            if (cp.NotTakenNext > Eps)
            {
                arc.Clear();
                arc.Add(Pt(cp));
                if (cp.NextTrimmed)
                {
                    TakeCcwLimited(arc, contour, cparams, cp.PointIdx, cp.Next!.PointIdx, cp.NotTakenNext, lixLerp: true);
                }
                else
                {
                    TakeCcwFull(arc, contour, cp.PointIdx, cp.Next!.PointIdx);
                }

                cost[(cp.Index * 2) + 1] = ArchCost(arc);
            }

            if (cp.NotTakenPrev > Eps)
            {
                arc.Clear();
                arc.Add(Pt(cp));
                if (cp.PrevTrimmed)
                {
                    TakeCwLimited(arc, contour, cparams, cp.PointIdx, cp.Prev!.PointIdx, cp.NotTakenPrev, lixLerp: true);
                }
                else
                {
                    TakeCwFull(arc, contour, cp.PointIdx, cp.Prev!.PointIdx);
                }

                cost[cp.Index * 2] = ArchCost(arc);
            }
        }

        double costLow = lineSpacing * 1.3, costHigh = lineSpacing * 2.0, costVeryHigh = lineSpacing * 3.0;
        Comparison<int> byCostDesc = (a, b) =>
        {
            int c = cost[b].CompareTo(cost[a]);
            return c != 0 ? c : a.CompareTo(b);
        };

        {
            var selected = new List<int>();
            foreach (Cp cp in cps)
            {
                if (cp.Contour < 0 || cp.Consumed)
                {
                    continue;
                }

                double cPrev = cost[cp.Index * 2], cNext = cost[(cp.Index * 2) + 1];
                double cMin = Math.Min(cPrev, cNext), cMax = Math.Max(cPrev, cNext);
                if (cMax < costLow || cMin > costHigh || (cMax - cMin) / cMax < 0.25)
                {
                    continue; // 留给之字形连接
                }

                if (cPrev > costLow)
                {
                    selected.Add(cp.Index * 2);
                }

                if (cNext > costLow)
                {
                    selected.Add((cp.Index * 2) + 1);
                }
            }

            StableSort.Sort(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(selected), Comparer<int>.Create(byCostDesc));
            foreach (int a in selected)
            {
                Cp cp = cps[a / 2];
                if (!cp.Consumed)
                {
                    if ((a & 1) == 0)
                    {
                        TakeNext(cp.Prev!, takeFirst: false);
                    }
                    else
                    {
                        TakeNext(cp, takeFirst: true);
                    }
                }
            }
        }

        // 之字形：低端连后邻、高端连前邻，两线尚未连成一链时才连。
        foreach (Cp cp in cps)
        {
            if (cp.Contour < 0 || cp.Consumed)
            {
                continue;
            }

            if ((cp.Index & 1) == 0)
            {
                if (Merged(cp) != Merged(cp.Next!))
                {
                    TakeNext(cp, takeFirst: true);
                }
            }
            else if (Merged(cp) != Merged(cp.Prev!))
            {
                TakeNext(cp.Prev!, takeFirst: false);
            }
        }

        // 端帽：同一条线两端之间的弧。
        foreach (Cp cp in cps)
        {
            if (cp.Contour < 0)
            {
                continue;
            }

            Cp other = cps[cp.Index ^ 1];
            if (other.Next == cp && cp.CouldTakePrev)
            {
                TakeNext(cp.Prev!, takeFirst: false);
            }

            if (cp.Next == other && cp.CouldTakeNext)
            {
                TakeNext(cp, takeFirst: true);
            }
        }

        // T 形接头：按代价从大到小，连两条不同的链，或代价 > 2·L 时照连。
        {
            var candidates = new List<int>();
            foreach (Cp cp in cps)
            {
                if (cp.Contour < 0)
                {
                    continue;
                }

                if (cp.CouldTakePrev)
                {
                    candidates.Add(cp.Index * 2);
                }

                if (cp.CouldTakeNext)
                {
                    candidates.Add((cp.Index * 2) + 1);
                }
            }

            StableSort.Sort(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(candidates), Comparer<int>.Create(byCostDesc));
            foreach (int a in candidates)
            {
                Cp cp = cps[a / 2];
                if ((a & 1) == 0)
                {
                    if (cp.CouldTakePrev && (Merged(cp) != Merged(cp.Prev!) || cost[a] > costHigh))
                    {
                        TakeNext(cp.Prev!, takeFirst: false);
                    }
                }
                else if (cp.CouldTakeNext && (Merged(cp) != Merged(cp.Next!) || cost[a] > costHigh))
                {
                    TakeNext(cp, takeFirst: true);
                }
            }
        }

        double capCost = 0.5 * lineSpacing;
        foreach (Cp cp in cps)
        {
            if (cp.Contour < 0)
            {
                continue;
            }

            List<Point2> contour = contours[cp.Contour];
            double[] cparams = parameters[cp.Contour];
            int ap = cp.Index * 2, an = ap + 1;
            if (cp.NotTakenPrev > Eps && (selfLoop[ap] ? cost[ap] > capCost : cost[ap] > costVeryHigh))
            {
                if (!cp.PrevTrimmed)
                {
                    cp.TrimPrev(cp.NotTakenPrev - halfWidth);
                    cp.Prev!.TrimNext(0);
                }

                if (cp.NotTakenPrev > Eps)
                {
                    var pl = new List<Point2> { Pt(cp) };
                    TakeCwLimited(pl, contour, cparams, cp.PointIdx, cp.Prev!.PointIdx, cp.NotTakenPrev, lixLerp: true);
                    cp.TrimPrev(0);
                    PolylineClipStart(pl, halfWidth);
                    output.Add(pl);
                }
            }

            if (cp.NotTakenNext > Eps && (selfLoop[an] ? cost[an] > capCost : cost[an] > costVeryHigh))
            {
                if (!cp.NextTrimmed)
                {
                    cp.TrimNext(cp.NotTakenNext - halfWidth);
                    cp.Next!.TrimPrev(0);
                }

                if (cp.NotTakenNext > Eps)
                {
                    var pl = new List<Point2> { Pt(cp) };
                    TakeCcwLimited(pl, contour, cparams, cp.PointIdx, cp.Next!.PointIdx, cp.NotTakenNext, lixLerp: true);
                    cp.TrimNext(0);
                    PolylineClipStart(pl, halfWidth);
                    output.Add(pl);
                }
            }
        }

        foreach (List<Point2> l in lines)
        {
            if (l.Count > 0)
            {
                output.Add(l);
            }
        }

        var result = new List<Point2[]>(output.Count);
        foreach (List<Point2> l in output)
        {
            var pts = new List<Point2>(l.Count);
            foreach (Point2 p in l)
            {
                if (pts.Count == 0 || pts[^1] != p)
                {
                    pts.Add(p);
                }
            }

            if (pts.Count >= 2)
            {
                result.Add([.. pts]);
            }
        }

        return result;
    }

    /// <summary>〔mark_boundary_segments_overlapping_infill〕贴边标记之后，仍有短的边界段整段落在线的线带内：自线端沿弧走，整段都在线带内即把这段弧标为已占用。</summary>
    private static void MarkOverlapping(List<List<Point2>> contours, List<double[]> parameters, Cp[] cps, List<List<Point2>> lines, double spacing)
    {
        double radius = 0.5 * (spacing + Eps);
        double r2 = radius * radius;
        foreach (Cp cp in cps)
        {
            if (cp.Contour < 0)
            {
                continue;
            }

            List<Point2> contour = contours[cp.Contour];
            double[] cparams = parameters[cp.Contour];
            double len = cparams[^1];
            List<Point2> line = lines[cp.Index / 2];
            Point2 la = line[0], lb = line[^1];
            int n = contour.Count;
            if (cp.CouldTakeNext)
            {
                bool inside = true;
                for (int i = cp.PointIdx; i != cp.Next!.PointIdx;)
                {
                    int j = i + 1 == n ? 0 : i + 1;
                    Point2 p2 = contour[j];
                    if (!(SegDist2(p2.X, p2.Y, la.X, la.Y, lb.X, lb.Y) < r2))
                    {
                        ThickCollision(contour[i].X, contour[i].Y, p2.X, p2.Y, la.X, la.Y, lb.X, lb.Y, radius, out _, out double i1);
                        if (Ccw(cparams[cp.PointIdx], cparams[i], len) + i1 < cp.NotTakenNext)
                        {
                            inside = false; // 在可取长度之内离开线带：这段弧有一部分要挤出
                            break;
                        }
                    }

                    if (Ccw(cparams[cp.PointIdx], cparams[j], len) >= cp.NotTakenNext)
                    {
                        break;
                    }

                    i = j;
                }

                if (inside)
                {
                    if (!cp.NextTrimmed)
                    {
                        cp.Next.TrimPrev(0);
                    }

                    cp.TrimNext(0);
                }
            }
            else
            {
                cp.TrimNext(0);
            }

            if (cp.CouldTakePrev)
            {
                bool inside = true;
                for (int i = cp.PointIdx; i != cp.Prev!.PointIdx;)
                {
                    int j = i == 0 ? n - 1 : i - 1;
                    Point2 p2 = contour[j];
                    if (!(SegDist2(p2.X, p2.Y, la.X, la.Y, lb.X, lb.Y) < r2))
                    {
                        ThickCollision(contour[i].X, contour[i].Y, p2.X, p2.Y, la.X, la.Y, lb.X, lb.Y, radius, out _, out double i1);
                        if (Cw(cparams[cp.PointIdx], cparams[i], len) + i1 < cp.NotTakenPrev)
                        {
                            inside = false;
                            break;
                        }
                    }

                    if (Cw(cparams[cp.PointIdx], cparams[j], len) >= cp.NotTakenPrev)
                    {
                        break;
                    }

                    i = j;
                }

                if (inside)
                {
                    if (!cp.PrevTrimmed)
                    {
                        cp.Prev.TrimNext(0);
                    }

                    cp.TrimPrev(0);
                }
            }
            else
            {
                cp.TrimPrev(0);
            }
        }
    }

    /// <summary>〔base_support_extend_infill_lines〕线端沿边界继续走，边界点离线的 x 偏差 ≤ 0.33·L 且 y 走出超过 0.5·L（在可取长度之内）即把线延长到那一点；两侧都可延长时取 y 走得远的一侧（并列取前侧）。</summary>
    private static void ExtendLines(List<List<Point2>> lines, List<List<Point2>> contours, List<double[]> parameters, Cp[] cps, double lineSpacing)
    {
        long distMaxX = (long)(lineSpacing * 0.33);
        long distMinY = (long)(lineSpacing * 0.5);
        foreach (Cp cp in cps)
        {
            if (cp.Contour < 0)
            {
                continue;
            }

            List<Point2> contour = contours[cp.Contour];
            double[] cparams = parameters[cp.Contour];
            double len = cparams[^1];
            int n = contour.Count;
            Point2 pt = contour[cp.PointIdx];
            bool first = (cp.Index & 1) == 0;
            int extendNext = -1, extendPrev = -1;
            long distYPrev = 0, distYNext = 0;
            double arcPrev = 0, arcNext = 0;
            if (pt.X != contour[cp.Next!.PointIdx].X)
            {
                int i = cp.PointIdx;
                int j = i + 1 == n ? 0 : i + 1;
                while (j != cp.Next.PointIdx && Math.Abs(contour[j].X - pt.X) <= distMaxX)
                {
                    i = j;
                    j = j + 1 == n ? 0 : j + 1;
                }

                if (i != cp.PointIdx)
                {
                    long dy = contour[i].Y - pt.Y;
                    if (first)
                    {
                        dy = -dy;
                    }

                    if (dy > distMinY)
                    {
                        arcNext = Ccw(cparams[cp.PointIdx], cparams[i], len);
                        if (arcNext < cp.NotTakenNext)
                        {
                            extendNext = i;
                            distYNext = dy;
                        }
                    }
                }
            }

            if (pt.X != contour[cp.Prev!.PointIdx].X)
            {
                int i = cp.PointIdx;
                int j = i == 0 ? n - 1 : i - 1;
                while (j != cp.Prev.PointIdx && Math.Abs(contour[j].X - pt.X) <= distMaxX)
                {
                    i = j;
                    j = j == 0 ? n - 1 : j - 1;
                }

                if (i != cp.PointIdx)
                {
                    long dy = contour[i].Y - pt.Y;
                    if (first)
                    {
                        dy = -dy;
                    }

                    if (dy > distMinY)
                    {
                        arcPrev = Ccw(cparams[i], cparams[cp.PointIdx], len);
                        if (arcPrev < cp.NotTakenPrev)
                        {
                            extendPrev = i;
                            distYPrev = dy;
                        }
                    }
                }
            }

            if (extendPrev >= 0 && extendNext >= 0)
            {
                if (distYPrev < distYNext)
                {
                    extendPrev = -1;
                }
                else
                {
                    extendNext = -1;
                }
            }

            List<Point2> line = lines[cp.Index / 2];
            if (extendPrev >= 0)
            {
                if (first)
                {
                    line.Reverse();
                }

                TakeCwFull(line, contour, cp.PointIdx, extendPrev);
                if (first)
                {
                    line.Reverse();
                }

                cp.PointIdx = extendPrev;
                if (cp.PrevTrimmed)
                {
                    cp.NotTakenPrev -= arcPrev;
                }
                else
                {
                    cp.NotTakenPrev = cp.Prev.NotTakenNext = Ccw(cparams[cp.Prev.PointIdx], cparams[cp.PointIdx], len);
                }

                cp.TrimNext(0);
                cp.Next.PrevTrimmed = true;
            }
            else if (extendNext >= 0)
            {
                if (first)
                {
                    line.Reverse();
                }

                TakeCcwFull(line, contour, cp.PointIdx, extendNext);
                if (first)
                {
                    line.Reverse();
                }

                cp.PointIdx = extendNext;
                cp.TrimPrev(0);
                cp.Prev.NextTrimmed = true;
                if (cp.NextTrimmed)
                {
                    cp.NotTakenNext -= arcNext;
                }
                else
                {
                    cp.NotTakenNext = cp.Next.NotTakenPrev = Ccw(cparams[cp.PointIdx], cparams[cp.Next.PointIdx], len);
                }
            }
        }
    }

    /// <summary>
    /// 〔emit_loops_in_band〕沿边界从参数 <paramref name="tbegin"/> 走到 <paramref name="tend"/>，只留落在竖直线带内的部分；
    /// 出带后又从同侧回带时连同带外部分保留，从另一侧回带时断开。长于 <paramref name="minLength"/> 的段输出。
    /// </summary>
    private static void EmitLoopsInBand(long left, long right, List<Point2> contour, double[] cparams, double tbegin, double tend, double minLength, List<List<Point2>> output)
    {
        int n = contour.Count;
        int ibegin = LowerBound(cparams, tbegin), iend = LowerBound(cparams, tend);
        if (cparams[ibegin] != tbegin)
        {
            ibegin--;
        }

        if (ibegin == n)
        {
            ibegin = 0;
        }

        if (iend == n)
        {
            iend = 0;
        }

        double t1 = cparams[ibegin], t2 = cparams[ibegin + 1];
        Point2 pbegin = LixLerp(contour[ibegin], contour[ibegin + 1 == n ? 0 : ibegin + 1], (tbegin - t1) / (t2 - t1));
        t1 = cparams[iend];
        t2 = cparams[iend == 0 ? n : iend - 1];
        Point2 pend = LixLerp(contour[iend], contour[iend == 0 ? n - 1 : iend - 1], (tend - t1) / (t2 - t1));

        var poly = new List<Point2>();
        int polyEnd = 0;
        int Side(Point2 p) => p.X < left ? -1 : p.X > right ? 1 : 0;

        void Finalize()
        {
            poly.RemoveRange(polyEnd, poly.Count - polyEnd);
            if (poly.Count > 0)
            {
                if (output.Count > 0 && Sq(output[^1][^1].X - (double)poly[0].X, output[^1][^1].Y - (double)poly[0].Y) < Eps)
                {
                    output[^1].AddRange(poly.GetRange(1, poly.Count - 1));
                }
                else if (Length(poly) > minLength)
                {
                    output.Add(poly);
                    poly = [];
                }

                poly.Clear();
            }
        }

        int side1 = Side(pbegin);
        void AddInterpolated(Point2 a, Point2 b, int side, bool leaving)
        {
            long x = side < 0 ? left : right;
            long y = a.Y + (long)((x - a.X) * (double)(b.Y - a.Y) / (b.X - a.X));
            if (leaving)
            {
                polyEnd = poly.Count;
                poly.Add(new Point2(x, y));
            }
            else if (polyEnd > 0)
            {
                if ((side1 < 0) == (y - poly[polyEnd].Y < 0))
                {
                    poly.RemoveAt(polyEnd); // 同侧回带：保留带外部分，去掉出带时的分点
                }
                else
                {
                    Finalize();
                    poly.Add(new Point2(x, y));
                }

                polyEnd = 0;
            }
            else
            {
                poly.Add(new Point2(x, y));
            }
        }

        Point2 p1 = pbegin;
        if (side1 == 0)
        {
            poly.Add(p1);
        }

        for (int i = ibegin; i != iend;)
        {
            int inext = i + 1 == n ? 0 : i + 1;
            Point2 p2 = inext == iend ? pend : contour[inext];
            int side2 = Side(p2);
            if (side1 == 0)
            {
                if (side2 == 0)
                {
                    poly.Add(p2);
                }
                else
                {
                    AddInterpolated(p1, p2, side2, leaving: true);
                    if (polyEnd > 0)
                    {
                        poly.Add(p2);
                    }
                }
            }
            else if (side2 == 0)
            {
                AddInterpolated(p1, p2, side1, leaving: false);
                poly.Add(p2);
            }
            else if (side1 != side2)
            {
                AddInterpolated(p1, p2, side1, leaving: false);
                AddInterpolated(p1, p2, side2, leaving: true);
            }
            else if (polyEnd > 0)
            {
                poly.Add(p2);
            }

            side1 = side2;
            p1 = p2;
            i = inext;
        }

        Finalize();
    }

    private static int LowerBound(double[] values, double value)
    {
        int lo = 0, hi = values.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (values[mid] < value)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }

    /// <summary>〔evaluate_support_arch_cost〕弧上各点离首末两点连线（线段）的最大距离，与超出首末两点 y 区间的最大量，取大者。</summary>
    private static double ArchCost(List<Point2> pl)
    {
        Point2 front = pl[0], back = pl[^1];
        long ymin = Math.Min(front.Y, back.Y), ymax = Math.Max(front.Y, back.Y);
        double dmax = 0;
        foreach (Point2 pt in pl)
        {
            double d = Math.Sqrt(SegDist2(pt.X, pt.Y, front.X, front.Y, back.X, back.Y));
            dmax = Math.Max(Math.Max(dmax, d), Math.Max(pt.Y - ymax, ymin - pt.Y));
        }

        return dmax;
    }

    private static double Length(List<Point2> pl)
    {
        double l = 0;
        for (int i = 1; i < pl.Count; i++)
        {
            l += Dist(pl[i - 1], pl[i]);
        }

        return l;
    }

    private static void PolylineClipEnd(List<Point2> pl, double distance)
    {
        while (distance > 0)
        {
            Point2 last = pl[^1];
            pl.RemoveAt(pl.Count - 1);
            if (pl.Count == 0)
            {
                return;
            }

            double vx = pl[^1].X - (double)last.X, vy = pl[^1].Y - (double)last.Y;
            double lsqr = (vx * vx) + (vy * vy);
            if (lsqr > distance * distance)
            {
                double t = distance / Math.Sqrt(lsqr);
                pl.Add(new Point2((long)(last.X + (vx * t)), (long)(last.Y + (vy * t))));
                return;
            }

            distance -= Math.Sqrt(lsqr);
        }
    }

    private static void PolylineClipStart(List<Point2> pl, double distance)
    {
        pl.Reverse();
        PolylineClipEnd(pl, distance);
        if (pl.Count >= 2)
        {
            pl.Reverse();
        }
    }
}
