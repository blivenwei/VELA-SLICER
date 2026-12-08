using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Slicing.Paint;

/// <summary>投到轮廓边上的一段涂色：轮廓号、边号、自边起点方向排好的投影段、颜色；<see cref="Order"/> 为产生次序（排序并列时用）。</summary>
internal readonly record struct PaintedLine(int Contour, int Line, Point2 A, Point2 B, int Color, int Order);

/// <summary>着色后的轮廓线段；轮廓上相邻两段首尾相接。</summary>
internal record struct ColoredLine(Point2 A, Point2 B, int Color)
{
    public readonly double Length => Seg.Length(A, B);
}

/// <summary>线段小工具（原版 <c>Line</c> 的几个运算，坐标 nm）。</summary>
internal static class Seg
{
    public static double Length(Point2 a, Point2 b) => Math.Sqrt(Dist2(a, b));

    public static double Dist2(Point2 a, Point2 b)
    {
        double dx = (double)a.X - b.X, dy = (double)a.Y - b.Y;
        return (dx * dx) + (dy * dy);
    }

    /// <summary>点到线段的平方距离（原版 <c>Line::distance_to_squared</c>）。</summary>
    public static double DistToSegment2(Point2 a, Point2 b, Point2 p)
    {
        double vx = (double)b.X - a.X, vy = (double)b.Y - a.Y;
        double wx = (double)p.X - a.X, wy = (double)p.Y - a.Y;
        double l2 = (vx * vx) + (vy * vy);
        if (l2 == 0)
        {
            return (wx * wx) + (wy * wy);
        }

        double t = ((wx * vx) + (wy * vy)) / l2;
        if (t <= 0)
        {
            return (wx * wx) + (wy * wy);
        }

        if (t >= 1)
        {
            return Dist2(p, b);
        }

        double qx = wx - (t * vx), qy = wy - (t * vy);
        return (qx * qx) + (qy * qy);
    }

    /// <summary>
    /// 线段相交（原版 <c>line_alg::intersection</c>）：叉积绝对值 &lt; 1e-4 视为平行不交；两参数都在 [0, 1] 内才算相交，交点按第一条线段的参数取、截断取整。
    /// </summary>
    public static bool Intersect(Point2 a1, Point2 b1, Point2 a2, Point2 b2, out Point2 p)
    {
        double v1x = (double)b1.X - a1.X, v1y = (double)b1.Y - a1.Y;
        double v2x = (double)b2.X - a2.X, v2y = (double)b2.Y - a2.Y;
        double denom = (v1x * v2y) - (v1y * v2x);
        p = default;
        if (Math.Abs(denom) < 1e-4)
        {
            return false;
        }

        double v12x = (double)a1.X - a2.X, v12y = (double)a1.Y - a2.Y;
        double t1 = ((v2x * v12y) - (v2y * v12x)) / denom;
        double t2 = ((v1x * v12y) - (v1y * v12x)) / denom;
        if (t1 >= 0 && t1 <= 1 && t2 >= 0 && t2 <= 1)
        {
            p = new Point2((long)(a1.X + (t1 * v1x)), (long)(a1.Y + (t1 * v1y)));
            return true;
        }

        return false;
    }

    /// <summary>
    /// 把线段 <paramref name="a"/>–<paramref name="b"/> 投到 <paramref name="pa"/>–<paramref name="pb"/> 上（原版 <c>project_line_on_line</c>）：两端参数夹到 [0, 1]，
    /// 偏移量截断取整。被投线段退化时返回 false。
    /// </summary>
    public static bool Project(Point2 pa, Point2 pb, Point2 a, Point2 b, out Point2 qa, out Point2 qb)
    {
        double vx = (double)pb.X - pa.X, vy = (double)pb.Y - pa.Y;
        double l2 = (vx * vx) + (vy * vy);
        qa = qb = default;
        if (l2 == 0)
        {
            return false;
        }

        double t1 = Math.Clamp(((((double)a.X - pa.X) * vx) + (((double)a.Y - pa.Y) * vy)) / l2, 0, 1);
        double t2 = Math.Clamp(((((double)b.X - pa.X) * vx) + (((double)b.Y - pa.Y) * vy)) / l2, 0, 1);
        qa = new Point2(pa.X + (long)(t1 * vx), pa.Y + (long)(t1 * vy));
        qb = new Point2(pa.X + (long)(t2 * vx), pa.Y + (long)(t2 * vy));
        return true;
    }
}

/// <summary>
/// 涂色线的整理与轮廓着色〔Lix MultiMaterialSegmentation.cpp <c>get_segments</c>、<c>filter_painted_lines</c>、<c>post_process_painted_lines</c>、
/// <c>colorize_line</c>、<c>filter_colorized_polygon</c>、<c>colorize_contour(s)</c>〕。只读行为，结构自写。长度阈值：合并 0.1 mm，短段 0.2 mm，夹段 0.5 mm。
/// </summary>
internal static class PaintLines
{
    private const double MergeEps = 100_000;  // scale_(0.1f) 取整
    private const double ShortLine = 200_000; // scale_(0.2)
    private const double PinchLine = 500_000; // scale_(0.5)

    /// <summary>
    /// 按（轮廓，边，投影起点到边起点的距离，投影长度）排序（并列时按产生次序），再逐边合并同色、贴齐边的两端；结果按轮廓分组。
    /// </summary>
    public static List<PaintedLine>[] PostProcess(Point2[][] contours, List<PaintedLine> lines)
    {
        var output = new List<PaintedLine>[contours.Length];
        for (int c = 0; c < output.Length; c++)
        {
            output[c] = [];
        }

        if (lines.Count == 0)
        {
            return output;
        }

        PaintedLine[] sorted = lines.ToArray();
        StableSort.Sort(sorted, Comparer<PaintedLine>.Create((x, y) =>
        {
            int r = x.Contour.CompareTo(y.Contour);
            if (r == 0)
            {
                r = x.Line.CompareTo(y.Line);
            }

            if (r == 0)
            {
                Point2 start = contours[x.Contour][x.Line];
                r = Seg.Dist2(x.A, start).CompareTo(Seg.Dist2(y.A, start));
                if (r == 0)
                {
                    r = Seg.Dist2(x.A, x.B).CompareTo(Seg.Dist2(y.A, y.B));
                }
            }

            return r != 0 ? r : x.Order.CompareTo(y.Order);
        }));

        int first = 0;
        for (int i = 0; i < sorted.Length; i++)
        {
            if (i + 1 < sorted.Length && sorted[i + 1].Contour == sorted[i].Contour && sorted[i + 1].Line == sorted[i].Line)
            {
                continue;
            }

            Point2[] ring = contours[sorted[first].Contour];
            int e = sorted[first].Line;
            output[sorted[i].Contour].AddRange(FilterOnEdge(ring[e], ring[(e + 1) % ring.Length], sorted, first, i));
            first = i + 1;
        }

        return output;
    }

    /// <summary>同一条边上的涂色段：相接（缺口 ≤ 0.1 mm）的同色段合并，部分重叠的段截去重叠部分；首末端离边端 ≤ 0.1 mm 时贴齐〔<c>filter_painted_lines</c>〕。</summary>
    private static List<PaintedLine> FilterOnEdge(Point2 ea, Point2 eb, PaintedLine[] lines, int start, int end)
    {
        var kept = new List<PaintedLine> { lines[start] };
        for (int i = start + 1; i <= end; i++)
        {
            if (kept[^1].B == eb)
            {
                break; // 整条边已着色
            }

            PaintedLine prev = kept[^1];
            PaintedLine curr = lines[i];
            double prevLength = Seg.Length(prev.A, prev.B);
            double gap = Seg.Length(curr.A, prev.A) - prevLength;
            if (gap >= 0)
            {
                if (prev.Color == curr.Color && gap <= MergeEps)
                {
                    kept[^1] = prev with { B = curr.B };
                }
                else
                {
                    kept.Add(curr);
                }
            }
            else if (Seg.Length(curr.B, prev.A) > prevLength)
            {
                kept[^1] = prev.Color == curr.Color ? prev with { B = curr.B } : prev;
                if (prev.Color != curr.Color)
                {
                    kept.Add(curr with { A = prev.B });
                }
            }
        }

        if (Seg.Length(kept[0].A, ea) <= MergeEps)
        {
            kept[0] = kept[0] with { A = ea };
        }

        if (Seg.Length(kept[^1].B, eb) <= MergeEps)
        {
            kept[^1] = kept[^1] with { B = eb };
        }

        return kept;
    }

    /// <summary>各轮廓着色〔<c>colorize_contours</c>〕：没有涂色的轮廓全为 0 色（不过滤）；有涂色的按边着色后再过滤。</summary>
    public static List<ColoredLine>[] Colorize(Point2[][] contours, List<PaintedLine>[] painted)
    {
        var output = new List<ColoredLine>[contours.Length];
        for (int c = 0; c < contours.Length; c++)
        {
            output[c] = ColorizeContour(contours[c], painted[c]);
        }

        return output;
    }

    private static List<ColoredLine> ColorizeContour(Point2[] ring, List<PaintedLine> painted)
    {
        int n = ring.Length;
        var lines = new List<ColoredLine>(n + painted.Count);
        if (painted.Count == 0)
        {
            for (int j = 0; j < n; j++)
            {
                lines.Add(new ColoredLine(ring[j], ring[(j + 1) % n], 0));
            }

            return lines;
        }

        int next = 0;
        int first = 0;
        for (int i = 0; i < painted.Count; i++)
        {
            if (i + 1 < painted.Count && painted[i + 1].Line == painted[i].Line)
            {
                continue;
            }

            int e = painted[first].Line;
            for (int j = next; j < e; j++)
            {
                lines.Add(new ColoredLine(ring[j], ring[(j + 1) % n], 0));
            }

            lines.AddRange(ColorizeEdge(ring[e], ring[(e + 1) % n], painted, first, i));
            next = e + 1;
            first = i + 1;
        }

        for (int j = next; j < n; j++)
        {
            lines.Add(new ColoredLine(ring[j], ring[(j + 1) % n], 0));
        }

        return FilterPolygon(lines);
    }

    /// <summary>
    /// 一条边按涂色段着色〔<c>colorize_line</c>〕：缺口 &gt; 0.1 mm 补 0 色；夹在两段同色之间、≤ 0.2 mm 的异色段改色；同色相邻合并；
    /// 首段或末段与邻段异色且 ≤ 0.2 mm 时并入邻段。
    /// </summary>
    private static List<ColoredLine> ColorizeEdge(Point2 ea, Point2 eb, List<PaintedLine> painted, int start, int end)
    {
        var lines = new List<ColoredLine>();
        PaintedLine head = painted[start];
        if (Seg.Length(head.A, ea) > MergeEps)
        {
            lines.Add(new ColoredLine(ea, head.A, 0));
        }

        lines.Add(new ColoredLine(head.A, head.B, head.Color));
        for (int i = start + 1; i <= end; i++)
        {
            ColoredLine prev = lines[^1];
            PaintedLine curr = painted[i];
            if (Seg.Length(curr.A, prev.B) <= MergeEps)
            {
                if (prev.Color == curr.Color)
                {
                    lines[^1] = prev with { B = curr.B };
                }
                else
                {
                    lines[^1] = prev with { B = curr.A };
                    lines.Add(new ColoredLine(curr.A, curr.B, curr.Color));
                }
            }
            else
            {
                lines.Add(new ColoredLine(prev.B, curr.A, 0));
                lines.Add(new ColoredLine(curr.A, curr.B, curr.Color));
            }
        }

        if (Seg.Length(lines[^1].B, eb) > MergeEps)
        {
            lines.Add(new ColoredLine(lines[^1].B, eb, 0));
        }

        for (int i = 2; i < lines.Count; i++)
        {
            if (lines[i - 2].Color == lines[i].Color && lines[i - 2].Color != lines[i - 1].Color && lines[i - 1].Length <= ShortLine)
            {
                lines[i - 1] = lines[i - 1] with { Color = lines[i - 2].Color };
            }
        }

        var merged = new List<ColoredLine>(lines.Count) { lines[0] };
        for (int i = 1; i < lines.Count; i++)
        {
            if (merged[^1].Color == lines[i].Color)
            {
                merged[^1] = merged[^1] with { B = lines[i].B };
            }
            else
            {
                merged.Add(lines[i]);
            }
        }

        if (merged.Count > 1 && merged[0].Color != merged[1].Color && merged[0].Length <= ShortLine)
        {
            merged[1] = merged[1] with { A = merged[0].A };
            merged.RemoveAt(0);
        }

        if (merged.Count > 1 && merged[^1].Color != merged[^2].Color && merged[^1].Length <= ShortLine)
        {
            merged[^2] = merged[^2] with { B = merged[^1].B };
            merged.RemoveAt(merged.Count - 1);
        }

        return merged;
    }

    /// <summary>
    /// 整条轮廓的过滤〔<c>filter_colorized_polygon</c>〕，各遍次序与条件照原版：
    /// (1) 两段同色（≥ 1）夹一段 ≤ 0.5 mm 的异色段 → 改色；(2) 两段同色（≥ 1）夹两段、两段合计 ≤ 0.5 mm → 改色；
    /// (3) 按同色连续段循环：本段 ≥ 0.1 mm、下一段异色且 ≤ 0.2 mm → 下一段改为本段色；(4) 本段色 ≥ 1、下一段异色且 ≤ 0.2 mm → 同上；
    /// (5) 本段与下下段同色（&gt; 0）、中间段异色且 ≤ 0.5 mm → 原版改的是下下段（与本段同色，实际不变），照原版。
    /// </summary>
    private static List<ColoredLine> FilterPolygon(List<ColoredLine> lines)
    {
        for (int i = 2; i < lines.Count; i++)
        {
            ColoredLine l0 = lines[i - 2], l1 = lines[i - 1], l2 = lines[i];
            if (l0.Color == l2.Color && l0.Color != l1.Color && l0.Color >= 1 && l1.Length <= PinchLine)
            {
                lines[i - 1] = l1 with { Color = l0.Color };
            }
        }

        for (int i = 3; i < lines.Count; i++)
        {
            ColoredLine l0 = lines[i - 3], l1 = lines[i - 2], l2 = lines[i - 1], l3 = lines[i];
            if (l0.Color == l3.Color && (l0.Color != l1.Color || l0.Color != l2.Color) && l0.Color >= 1 && l3.Color >= 1
                && l1.Length + l2.Length <= PinchLine)
            {
                lines[i - 2] = l1 with { Color = l0.Color };
                lines[i - 1] = l2 with { Color = l0.Color };
            }
        }

        List<(int First, int Last)> segs = Runs(lines);
        if (segs.Count >= 2)
        {
            for (int c = 0; c < segs.Count; c++)
            {
                int nx = (c + 1) % segs.Count;
                int color0 = lines[segs[c].First].Color;
                int color1 = lines[segs[nx].First].Color;
                if (color0 != color1 && RunLength(lines, segs[c]) >= 100_000 && RunLength(lines, segs[nx]) <= ShortLine)
                {
                    Recolor(lines, segs[nx], color0);
                }
            }
        }

        segs = Runs(lines);
        if (segs.Count >= 2)
        {
            for (int c = 0; c < segs.Count; c++)
            {
                int nx = (c + 1) % segs.Count;
                int color0 = lines[segs[c].First].Color;
                int color1 = lines[segs[nx].First].Color;
                if (color0 >= 1 && color0 != color1 && RunLength(lines, segs[nx]) <= ShortLine)
                {
                    Recolor(lines, segs[nx], color0);
                }
            }
        }

        segs = Runs(lines);
        if (segs.Count >= 3)
        {
            for (int c = 0; c < segs.Count; c++)
            {
                int nx = (c + 1) % segs.Count;
                int nn = (nx + 1) % segs.Count;
                int color0 = lines[segs[c].First].Color;
                int color1 = lines[segs[nx].First].Color;
                int color2 = lines[segs[nn].First].Color;
                if (color0 > 0 && color0 == color2 && color0 != color1 && RunLength(lines, segs[nx]) <= PinchLine)
                {
                    Recolor(lines, segs[nn], color0);
                }
            }
        }

        return lines;
    }

    /// <summary>
    /// 同色连续段（循环）〔<c>get_segments</c>〕：整条同色时为一段 (0, n−1)；否则从第一个变色处起绕一圈，每段为（首，末）下标。
    /// </summary>
    internal static List<(int First, int Last)> Runs(List<ColoredLine> lines)
    {
        int n = lines.Count;
        int end = 0;
        while (end + 1 < n && lines[end].Color == lines[end + 1].Color)
        {
            end++;
        }

        if (end == n - 1)
        {
            return [(0, n - 1)];
        }

        var runs = new List<(int, int)>();
        int from = (end + 1) % n;
        for (int k = 0; k < n; k++)
        {
            int s = (from + k) % n;
            int e = s;
            while (k + 1 < n && lines[s].Color == lines[(from + k + 1) % n].Color)
            {
                e = (from + k + 1) % n;
                k++;
            }

            runs.Add((s, e));
        }

        return runs;
    }

    private static double RunLength(List<ColoredLine> lines, (int First, int Last) run)
    {
        double total = 0;
        for (int i = run.First; i != run.Last; i = i + 1 < lines.Count ? i + 1 : 0)
        {
            total += lines[i].Length;
        }

        return total + lines[run.Last].Length;
    }

    private static void Recolor(List<ColoredLine> lines, (int First, int Last) run, int color)
    {
        for (int i = run.First; i != run.Last; i = i + 1 < lines.Count ? i + 1 : 0)
        {
            lines[i] = lines[i] with { Color = color };
        }

        lines[run.Last] = lines[run.Last] with { Color = color };
    }

    /// <summary>全层只有一种颜色〔<c>has_layer_only_one_color</c>〕。</summary>
    public static bool SingleColor(List<ColoredLine>[] polygons, out int color)
    {
        color = polygons[0][0].Color;
        foreach (List<ColoredLine> p in polygons)
        {
            foreach (ColoredLine l in p)
            {
                if (l.Color != color)
                {
                    return false;
                }
            }
        }

        return true;
    }
}
