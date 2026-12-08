using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.SegmentVoronoi;

namespace SlicerNet.Core.Infill;

/// <summary>一条间隙填充线（Gap infill 角色的定宽挤出段）：闭合时点列不含重复的首点。</summary>
public readonly record struct GapFillLine(Point2[] Points, bool Closed, long WidthNm);

/// <summary>
/// 间隙填充的公用步骤〔Lix `PerimeterGenerator.cpp`、`Fill/FillBase.cpp`、`VariableWidth.cpp`〕：
/// 间隙区整形、逐块中轴线、按长度过滤、按宽度分段定宽、覆盖面积。墙间间隙（P5）与面内间隙（P6）共用。只读原版行为，代码自写。
/// </summary>
internal static class GapFill
{
    public const double InsetOverlapTolerance = 0.4;

    public const long SafetyOffsetNm = 10;

    private const double ScaledEpsilon = 100;

    private const double WidthToleranceNm = 50_000;

    /// <summary>近重复闭合环的判据（原版 <c>are_near_duplicate_closed_gap_fill_loops</c>：0.05 mm 包围盒与点距、0.20 mm 长度差）。</summary>
    private const double DuplicateToleranceNm = 50_000;

    private const double DuplicateLengthToleranceNm = 200_000;

    /// <summary>截面常量 γ = 1 − π/4（与 S-WAL-000 同一位模式）。</summary>
    internal static readonly double Gamma = BitConverter.Int64BitsToDouble(0x3FCB7812AEEF4B9F);

    /// <summary>
    /// 间隙区：opening(gaps, min/2) − offset2(gaps, −max/2, max/2 + 安全偏置)（原版 miter，限 3）。
    /// </summary>
    public static PolygonSet Collapse(PolygonSet gaps, double minNm, double maxNm, in RegionOptions ro)
    {
        if (gaps.Count == 0)
        {
            return PolygonSet.Empty;
        }

        var oo = new OffsetOptions { Join = JoinKind.Miter, MiterLimit = 3.0, Region = ro };
        long halfMin = Round(minNm / 2);
        long halfMax = Round(maxNm / 2);
        PolygonSet opened = Offset(Offset(gaps, -halfMin, oo), halfMin, oo);
        if (opened.Count == 0)
        {
            return PolygonSet.Empty;
        }

        PolygonSet wide = Offset(Offset(gaps, -halfMax, oo), Round((maxNm / 2) + SafetyOffsetNm), oo);
        return wide.Count == 0 ? opened : RegionOps.Difference(RingInput.FromSet(opened), FillRule.NonZero, RingInput.FromSet(wide), FillRule.NonZero, ro);
    }

    /// <summary>
    /// 逐块道格拉斯–普克简化后求中轴线（原版 <c>ex.douglas_peucker(tol); ex.medial_axis(min, max)</c>）。
    /// Voronoi 输入无效（简化后自交等）时照原版 <c>MedialAxis::build</c> 的回退：该块做 2·SCALED_EPSILON 的闭运算后重算；仍无效则该块不出线。
    /// <paramref name="frameOrigin"/>：原版物体坐标系原点（见 <see cref="MedialAxis.Compute"/>）。
    /// </summary>
    public static List<ThickPolyline> Medial(PolygonSet gaps, double minNm, double maxNm, double simplifyNm, in RegionOptions ro, CancellationToken ct, Point2 frameOrigin = default)
    {
        var result = new List<ThickPolyline>();
        for (int i = 0; i < gaps.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            Polygon? poly = simplifyNm > 0 ? Simplify(gaps[i], simplifyNm) : gaps[i]; // 0：不简化（悬垂额外外墙直接求中轴线）
            if (poly is null)
            {
                continue;
            }

            if (TryMedial(poly, minNm, maxNm, result, frameOrigin, ct))
            {
                continue;
            }

            var oo = new OffsetOptions { Join = JoinKind.Miter, MiterLimit = 3.0, Region = ro };
            long eps = (long)(2 * ScaledEpsilon);
            PolygonSet closed = Offset(Offset(PolygonSet.Create([poly]), eps, oo), -eps, oo);
            for (int j = 0; j < closed.Count; j++)
            {
                TryMedial(closed[j], minNm, maxNm, result, frameOrigin, ct);
            }
        }

        return result;
    }

    public static List<ThickPolyline> FilterShort(List<ThickPolyline> lines, double filterNm)
    {
        if (filterNm <= 0)
        {
            return lines;
        }

        var kept = new List<ThickPolyline>(lines.Count);
        foreach (ThickPolyline l in lines)
        {
            if (Length(l.Points) >= filterNm)
            {
                kept.Add(l);
            }
        }

        return kept;
    }

    /// <summary>
    /// 带宽折线 → 定宽挤出段（原版 <c>variable_width</c>，Gap infill 角色）：先去掉近重复的闭合环；闭合环按长度加权平均宽出一整段；
    /// 其余按宽度容差 0.05 mm 分段（<c>thick_polyline_to_extrusion_paths_2</c>，含末段按起点宽加权的原版写法）。线宽 = 平均宽 + h·γ。
    /// </summary>
    public static List<GapFillLine> VariableWidth(List<ThickPolyline> lines, long heightNm) => VariableWidth(lines, heightNm, gapFill: true);

    /// <summary>
    /// 同上，按角色：原版只对 erGapFill 去近重复环、闭合环取平均宽〔Lix VariableWidth.cpp〕；<paramref name="gapFill"/> 为假（窄区同心等）时全部按宽度分段。
    /// </summary>
    public static List<GapFillLine> VariableWidth(List<ThickPolyline> lines, long heightNm, bool gapFill)
    {
        var source = lines;
        if (gapFill && lines.Count > 1)
        {
            source = new List<ThickPolyline>(lines.Count);
            foreach (ThickPolyline l in lines)
            {
                bool dup = false;
                foreach (ThickPolyline k in source)
                {
                    if (NearDuplicateLoops(l, k))
                    {
                        dup = true;
                        break;
                    }
                }

                if (!dup)
                {
                    source.Add(l);
                }
            }
        }

        var result = new List<GapFillLine>();
        foreach (ThickPolyline l in source)
        {
            if (gapFill && IsClosed(l) && ClosedLoop(l, heightNm) is GapFillLine loop)
            {
                result.Add(loop);
                continue;
            }

            SplitByWidth(l, heightNm, result);
        }

        // 半线距 δ ≤ d 的段不出：中轴线平均宽不到约 10 µm，挤出量近零；原版照出，我方 P7c 以全部路径 δ > d 为前提，留着会判 70。
        result.RemoveAll(line => Degenerate(line.WidthNm, heightNm));
        return result;
    }

    private static bool Degenerate(long widthNm, long heightNm) =>
        heightNm > 0 && heightNm <= Walls.WallSpacing.MaxWidthNm && widthNm <= Walls.WallSpacing.MaxWidthNm
        && Walls.WallSpacing.HalfSpacingNm(1, widthNm, widthNm, heightNm) <= Pipeline.PathConflict.PathConflictStage.DNm;

    /// <summary>被覆盖的区域：各线按 宽/2 + <paramref name="epsilonNm"/> 偏置（原版 <c>polygons_covered_by_width</c>：方角、平头）之并。</summary>
    public static PolygonSet CoveredByWidth(IReadOnlyList<GapFillLine> lines, long epsilonNm, in RegionOptions ro)
    {
        if (lines.Count == 0)
        {
            return PolygonSet.Empty;
        }

        var byDelta = new SortedDictionary<long, List<Point2[]>>();
        foreach (GapFillLine l in lines)
        {
            long delta = Round((l.WidthNm / 2.0) + epsilonNm);
            if (!byDelta.TryGetValue(delta, out List<Point2[]>? group))
            {
                group = [];
                byDelta.Add(delta, group);
            }

            if (l.Closed)
            {
                var pts = new Point2[l.Points.Length + 1];
                Array.Copy(l.Points, pts, l.Points.Length);
                pts[^1] = l.Points[0];
                group.Add(pts);
            }
            else
            {
                group.Add(l.Points);
            }
        }

        var oo = new OffsetOptions { Join = JoinKind.Square, MiterLimit = 3.0, ArcSide = ArcSide.Circumscribed, Region = ro }; // 方角平头无圆弧，弧向只为满足接口
        var rings = new List<Point2[]>();
        foreach ((long delta, List<Point2[]> group) in byDelta)
        {
            PolygonSet band = RegionOps.OffsetPolylines(PolylineInput.FromLines(group), delta, EndKind.Butt, oo);
            for (int i = 0; i < band.Count; i++)
            {
                rings.AddRange(band[i].Rings());
            }
        }

        return rings.Count == 0 ? PolygonSet.Empty : RegionOps.Union(RingInput.FromRings(rings), FillRule.NonZero, ro);
    }

    /// <summary>
    /// 被已出填充线覆盖的区域（面内间隙）：各开折线按 线距/2 + <paramref name="epsilonNm"/> 偏置（原版 <c>polygons_covered_by_spacing</c>：
    /// 方角、平头）之并。线距由调用方按该路径的截面求（圆角矩形 w − h·γ，圆截面按桥接流量 w + 0.05 mm）。
    /// </summary>
    public static PolygonSet CoveredBySpacing(IReadOnlyList<(Point2[] Points, long SpacingNm)> lines, long epsilonNm, in RegionOptions ro)
    {
        if (lines.Count == 0)
        {
            return PolygonSet.Empty;
        }

        var byDelta = new SortedDictionary<long, List<Point2[]>>();
        foreach ((Point2[] pts, long spacing) in lines)
        {
            if (pts.Length < 2 || spacing <= 0)
            {
                continue;
            }

            long delta = Round((spacing / 2.0) + epsilonNm);
            if (!byDelta.TryGetValue(delta, out List<Point2[]>? group))
            {
                group = [];
                byDelta.Add(delta, group);
            }

            group.Add(pts);
        }

        var oo = new OffsetOptions { Join = JoinKind.Square, MiterLimit = 3.0, ArcSide = ArcSide.Circumscribed, Region = ro }; // 方角平头无圆弧，弧向只为满足接口
        var rings = new List<Point2[]>();
        foreach ((long delta, List<Point2[]> group) in byDelta)
        {
            PolygonSet band = RegionOps.OffsetPolylines(PolylineInput.FromLines(group), delta, EndKind.Butt, oo);
            for (int i = 0; i < band.Count; i++)
            {
                rings.AddRange(band[i].Rings());
            }
        }

        return rings.Count == 0 ? PolygonSet.Empty : RegionOps.Union(RingInput.FromRings(rings), FillRule.NonZero, ro);
    }

    private static bool TryMedial(Polygon poly, double minNm, double maxNm, List<ThickPolyline> result, Point2 frameOrigin, CancellationToken ct)
    {
        try
        {
            result.AddRange(MedialAxis.Compute(poly, minNm, maxNm, ct, frameOrigin));
            return true;
        }
        catch (ArgumentException)
        {
            return false; // 输入线段相交、重叠等（Voronoi 输入无效）
        }
        catch (InvalidOperationException)
        {
            return false; // 各组旋转重算都未通过自检
        }
    }

    /// <summary>外环与各孔分别按闭合环简化（首点钉住）；外环不足 3 点时整块不出线，孔不足 3 点时去掉该孔。</summary>
    private static Polygon? Simplify(Polygon poly, double tol)
    {
        Point2[]? outer = SimplifyRing(poly.Outer, tol);
        if (outer is null)
        {
            return null;
        }

        var holes = new List<Point2[]>(poly.HoleCount);
        for (int h = 0; h < poly.HoleCount; h++)
        {
            if (SimplifyRing(poly.Hole(h), tol) is Point2[] hole)
            {
                holes.Add(hole);
            }
        }

        return Polygon.Create(outer, holes);
    }

    private static Point2[]? SimplifyRing(ReadOnlySpan<Point2> ring, double tol)
    {
        var closed = new Point2[ring.Length + 1];
        ring.CopyTo(closed);
        closed[^1] = ring[0];
        Point2[] s = GyroidOptimized.DouglasPeucker(closed, tol);
        if (s.Length < 4)
        {
            return null;
        }

        return s.AsSpan(0, s.Length - 1).ToArray();
    }

    private static bool IsClosed(ThickPolyline l) => l.Points.Length > 1 && l.Points[0] == l.Points[^1];

    /// <summary>原版 <c>closed_gap_fill_loop_to_extrusion_paths</c>：长度加权的 (a + b)/2 平均宽，短于 SCALED_EPSILON 的段不计。</summary>
    private static GapFillLine? ClosedLoop(ThickPolyline l, long heightNm)
    {
        double total = 0;
        double weighted = 0;
        for (int i = 0; i + 1 < l.Points.Length; i++)
        {
            double len = Dist(l.Points[i], l.Points[i + 1]);
            if (len < ScaledEpsilon)
            {
                continue;
            }

            total += len;
            weighted += len * 0.5 * (l.Widths[2 * i] + l.Widths[(2 * i) + 1]);
        }

        if (total <= ScaledEpsilon)
        {
            return null;
        }

        Point2[] ring = l.Points.AsSpan(0, l.Points.Length - 1).ToArray();
        if (ring.Length < 3)
        {
            return null;
        }

        return new GapFillLine(ring, true, Width(weighted / total, heightNm));
    }

    private static void SplitByWidth(ThickPolyline l, long heightNm, List<GapFillLine> output)
    {
        var lines = new List<(Point2 A, Point2 B, double Wa, double Wb)>(l.Points.Length);
        for (int i = 0; i + 1 < l.Points.Length; i++)
        {
            lines.Add((l.Points[i], l.Points[i + 1], l.Widths[2 * i], l.Widths[(2 * i) + 1]));
        }

        int start = 0;
        double maxW = 0;
        double minW = 0;
        for (int i = 0; i < lines.Count; i++)
        {
            (Point2 a, Point2 b, double wa, double wb) = lines[i];
            if (i == 0)
            {
                maxW = wa;
                minW = wa;
            }

            double len = Dist(a, b);
            if (len < ScaledEpsilon)
            {
                continue;
            }

            double delta = Math.Max(Math.Abs(maxW - wb), Math.Abs(minW - wb));
            if (delta > WidthToleranceNm)
            {
                if (start != i)
                {
                    var pts = new List<Point2>();
                    double length = Dist(lines[start].A, lines[start].B);
                    double sum = length * 0.5 * (lines[start].Wa + lines[start].Wb);
                    pts.Add(lines[start].A);
                    for (int j = start + 1; j < i; j++)
                    {
                        double lj = Dist(lines[j].A, lines[j].B);
                        length += lj;
                        sum += lj * 0.5 * (lines[j].Wa + lines[j].Wb);
                        pts.Add(lines[j].A);
                    }

                    pts.Add(lines[i].A);
                    if (length > ScaledEpsilon)
                    {
                        Emit(pts, sum / length, heightNm, output);
                    }
                }

                start = i;
                maxW = wa;
                minW = wa;
                delta = Math.Abs(wa - wb);
                if (delta > WidthToleranceNm)
                {
                    int segments = (int)Math.Ceiling(delta / WidthToleranceNm);
                    double segLen = len / segments;
                    double ux = (b.X - (double)a.X) / len;
                    double uy = (b.Y - (double)a.Y) / len;
                    var pp = new Point2[segments + 1];
                    var w = new double[segments * 2];
                    pp[0] = a;
                    w[0] = wa;
                    for (int j = 1; j < segments; j++)
                    {
                        pp[j] = new Point2((long)(a.X + (ux * (j * segLen))), (long)(a.Y + (uy * (j * segLen))));
                        double wj = wa + ((j * segLen) * (wb - wa) / len);
                        w[(2 * j) - 1] = wj;
                        w[2 * j] = wj;
                    }

                    pp[segments] = b;
                    w[(2 * segments) - 1] = wb;
                    lines.RemoveAt(i);
                    for (int j = 0; j < segments; j++)
                    {
                        lines.Insert(i + j, (pp[j], pp[j + 1], w[2 * j], w[(2 * j) + 1]));
                    }

                    i--;
                    continue;
                }
            }
            else
            {
                maxW = Math.Max(maxW, Math.Max(wa, wb));
                minW = Math.Min(minW, Math.Min(wa, wb));
            }
        }

        if (start < lines.Count)
        {
            var pts = new List<Point2>();
            double length = Dist(lines[start].A, lines[start].B);
            double sum = length * lines[start].Wa;
            pts.Add(lines[start].A);
            for (int j = start + 1; j < lines.Count; j++)
            {
                double lj = Dist(lines[j].A, lines[j].B);
                length += lj;
                sum += lj * lines[j].Wa;
                pts.Add(lines[j].A);
            }

            pts.Add(lines[^1].B);
            if (length > ScaledEpsilon)
            {
                Emit(pts, sum / length, heightNm, output);
            }
        }
    }

    /// <summary>一段定宽路径。首尾相接时原版包成只有这一段的环；去掉连续重复点后不足 2 点的不出。</summary>
    private static void Emit(List<Point2> pts, double widthNm, long heightNm, List<GapFillLine> output)
    {
        var clean = new List<Point2>(pts.Count);
        foreach (Point2 p in pts)
        {
            if (clean.Count == 0 || clean[^1] != p)
            {
                clean.Add(p);
            }
        }

        if (clean.Count < 2)
        {
            return;
        }

        long w = Width(widthNm, heightNm);
        if (clean.Count >= 4 && clean[0] == clean[^1])
        {
            output.Add(new GapFillLine([.. clean.GetRange(0, clean.Count - 1)], true, w));
            return;
        }

        output.Add(new GapFillLine([.. clean], false, w));
    }

    private static long Width(double medialWidthNm, long heightNm) => Math.Max(1, Round(medialWidthNm + (heightNm * Gamma)));

    /// <summary>原版近重复闭合环判据（两者都闭合、点数相同 ≥ 3、包围盒 / 长度 / 面积 / 逐点循环匹配在容差内，正反两向）。</summary>
    private static bool NearDuplicateLoops(ThickPolyline x, ThickPolyline y)
    {
        if (!IsClosed(x) || !IsClosed(y))
        {
            return false;
        }

        ReadOnlySpan<Point2> a = x.Points.AsSpan(0, x.Points.Length - 1);
        ReadOnlySpan<Point2> b = y.Points.AsSpan(0, y.Points.Length - 1);
        if (a.Length < 3 || a.Length != b.Length)
        {
            return false;
        }

        BoundingBox2 ba = BoundingBox2.Of(a);
        BoundingBox2 bb = BoundingBox2.Of(b);
        if (Math.Abs(ba.Min.X - bb.Min.X) > DuplicateToleranceNm || Math.Abs(ba.Min.Y - bb.Min.Y) > DuplicateToleranceNm
            || Math.Abs(ba.Max.X - bb.Max.X) > DuplicateToleranceNm || Math.Abs(ba.Max.Y - bb.Max.Y) > DuplicateToleranceNm)
        {
            return false;
        }

        double la = RingLength(a);
        double lb = RingLength(b);
        if (Math.Abs(la - lb) > DuplicateLengthToleranceNm)
        {
            return false;
        }

        double areaTol = DuplicateToleranceNm * Math.Max(la, lb);
        if (Math.Abs(Math.Abs(RingArea(a)) - Math.Abs(RingArea(b))) > areaTol)
        {
            return false;
        }

        return CyclicMatch(a, b, false) || CyclicMatch(a, b, true);
    }

    private static bool CyclicMatch(ReadOnlySpan<Point2> a, ReadOnlySpan<Point2> b, bool reversed)
    {
        double tol2 = DuplicateToleranceNm * DuplicateToleranceNm;
        int n = b.Length;
        for (int s = 0; s < n; s++)
        {
            if (Dist2(a[0], b[s]) > tol2)
            {
                continue;
            }

            bool ok = true;
            for (int i = 0; i < a.Length && ok; i++)
            {
                int j = reversed ? (s + n - i) % n : (s + i) % n;
                ok = Dist2(a[i], b[j]) <= tol2;
            }

            if (ok)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>原版 <c>length(Points)</c>：开折线长度（不含闭合边）。</summary>
    private static double RingLength(ReadOnlySpan<Point2> pts)
    {
        double s = 0;
        for (int i = 1; i < pts.Length; i++)
        {
            s += Dist(pts[i - 1], pts[i]);
        }

        return s;
    }

    private static double RingArea(ReadOnlySpan<Point2> pts)
    {
        double s = 0;
        for (int i = 0; i < pts.Length; i++)
        {
            Point2 p = pts[i];
            Point2 q = pts[(i + 1) % pts.Length];
            s += ((double)p.X * q.Y) - ((double)q.X * p.Y);
        }

        return s / 2;
    }

    private static double Length(Point2[] pts) => RingLength(pts);

    private static double Dist(Point2 a, Point2 b) => Math.Sqrt(Dist2(a, b));

    private static double Dist2(Point2 a, Point2 b)
    {
        double dx = b.X - (double)a.X;
        double dy = b.Y - (double)a.Y;
        return (dx * dx) + (dy * dy);
    }

    private static PolygonSet Offset(PolygonSet s, long delta, in OffsetOptions oo) =>
        s.Count == 0 ? PolygonSet.Empty : RegionOps.Offset(RingInput.FromSet(s), delta, oo);

    private static long Round(double v) => (long)Math.Floor(v + 0.5);
}
