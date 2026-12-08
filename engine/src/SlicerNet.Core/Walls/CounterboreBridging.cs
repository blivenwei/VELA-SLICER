using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Infill;

namespace SlicerNet.Core.Walls;

public enum CounterboreMode
{
    /// <summary><c>none</c>：不处理（原版缺省）。</summary>
    None = 0,

    /// <summary><c>partiallybridge</c>（原版 chbBridges）：只把能架桥的部分从墙面挖出、交填充。</summary>
    PartialBridge = 1,

    /// <summary><c>sacrificiallayer</c>（原版 chbFilled）：整块悬空台阶连同其上的孔一起铺一层牺牲桥。</summary>
    SacrificialLayer = 2,
}

/// <summary>
/// 沉孔桥：在出墙之前改写本区域的墙面，挖出的部分交 P6 作填充面〔Lix 3bd21e04 PerimeterGenerator.cpp process_no_bridge；BridgeDetector.cpp〕。
/// 只读行为，代码按我方结构自写。支撑未实现（<c>enable_support</c> 必为 0），只取原版"不开支撑"的分支。
/// </summary>
internal static class CounterboreBridging
{
    internal const long MarginNm = 1_000_000;

    internal const long SafetyNm = 10;

    /// <summary>一次改写的结果：墙面（各块仍在原岛内）与按原岛给出的填充增量（可越出原岛，盖住被填掉的孔）。</summary>
    internal readonly record struct Result(PolygonSet Surface, PolygonSet[] Fill, bool Changed);

    /// <summary>
    /// 对区域 <paramref name="r"/>（各多边形为一个面）按原版逐面处理。<paramref name="lower"/> 为下一层全部区域之并（R^xy）。
    /// 没有任何面被改写时返回原区域（逐字节不变）。
    /// </summary>
    internal static Result Apply(PolygonSet r, PolygonSet lower, in WallParameters p, GeoWorkspace? ws, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(r);
        ArgumentNullException.ThrowIfNull(lower);
        var fill = new List<PolygonSet>[r.Count];
        for (int i = 0; i < fill.Length; i++)
        {
            fill[i] = [];
        }

        if (p.Counterbore == CounterboreMode.None || lower.Count == 0 || r.Count == 0)
        {
            return new Result(r, Collect(null, fill), false);
        }

        var geo = new InfillGeometry(ws, ct);
        long spacing = InfillSpacing.LineSpacingNm(p.InnerWidthNm, p.LayerHeightNm); // 原版 perimeter_flow.scaled_spacing()
        long extWidth = p.OuterWidthNm;                                              // 原版 ext_perimeter_flow.scaled_width()
        long anchor = Math.Min(MarginNm, Math.Min(spacing, extWidth));
        bool changed = false;

        // 面表：原版 all_surfaces。处理中追加的面同样会被后面的轮次处理（原版循环条件每轮重读表长）。
        var surfaces = new List<(Polygon Area, int Origin)>(r.Count);
        for (int i = 0; i < r.Count; i++)
        {
            surfaces.Add((r[i], i));
        }

        for (int s = 0; s < surfaces.Count; s++)
        {
            ct.ThrowIfCancellationRequested();
            (Polygon area, int origin) = surfaces[s];
            PolygonSet self = PolygonSet.Create([area]);
            PolygonSet last = self;
            bool touched = false;
            PolygonSet unsupported = DiffSafe(geo, self, lower);
            if (unsupported.Count > 0)
            {
                PolygonSet uf = Opening(geo, unsupported, spacing); // 去掉窄悬垂
                if (uf.Count > 0)
                {
                    PolygonSet support = DiffSafe(geo, self, unsupported);
                    var bridgeable = new List<Polygon>();
                    for (int u = 0; u < uf.Count; u++)
                    {
                        var detector = new CounterboreDetector(geo, PolygonSet.Create([uf[u]]), support, spacing / 4);
                        if (detector.DetectAngle(p.CounterboreAngleRad))
                        {
                            PolygonSet cov = detector.Coverage();
                            for (int c = 0; c < cov.Count; c++)
                            {
                                bridgeable.Add(cov[c]);
                            }
                        }
                    }

                    if (bridgeable.Count > 0 && area.HoleCount > 0)
                    {
                        PolygonSet bridgeSet = geo.Union(Singles(bridgeable));
                        if (p.Counterbore == CounterboreMode.SacrificialLayer)
                        {
                            uf = Filled(geo, uf, bridgeSet, last, lower, spacing, extWidth, anchor, surfaces, ref s, ref changed);
                        }
                        else
                        {
                            (uf, PolygonSet remaining) = Partial(geo, uf, bridgeable, last, spacing, extWidth, anchor);
                            if (uf.Count > 0)
                            {
                                last = remaining;
                            }
                        }
                    }
                    else
                    {
                        uf = PolygonSet.Empty;
                    }

                    if (uf.Count > 0)
                    {
                        // 不开支撑：挖出部分整块交填充，从墙面扣除；扣除后不再落在本面受托部分上的碎块（"悬空"）也交填充。
                        touched = true;
                        fill[origin].Add(uf);
                        last = DiffSafe(geo, last, uf);
                        var kept = new List<Polygon>();
                        for (int i = 0; i < last.Count; i++)
                        {
                            PolygonSet piece = PolygonSet.Create([last[i]]);
                            if (geo.Inter(support, piece).Count == 0)
                            {
                                fill[origin].Add(piece);
                            }
                            else
                            {
                                kept.Add(last[i]);
                            }
                        }

                        last = kept.Count == 0 ? PolygonSet.Empty : PolygonSet.Create(kept);
                    }
                }
            }

            if (!touched)
            {
                continue;
            }

            changed = true;
            if (last.Count == 0)
            {
                surfaces.RemoveAt(s);
                s--;
            }
            else
            {
                surfaces[s] = (last[0], origin);
                for (int i = 1; i < last.Count; i++)
                {
                    surfaces.Add((last[i], origin));
                }
            }
        }

        if (!changed)
        {
            return new Result(r, Collect(null, fill), false);
        }

        var pieces = new List<PolygonSet>(surfaces.Count);
        foreach ((Polygon a, int _) in surfaces)
        {
            pieces.Add(PolygonSet.Create([a]));
        }

        return new Result(geo.Union(pieces), Collect(geo, fill), true);
    }

    /// <summary>
    /// 牺牲层（原版 chbFilled）：悬空块先内缩一个线距，只留"简化后外轮廓为凸、与可架桥区相交、外扩 1 mm 后仍落在墙面 ∪ (可架桥区 ⊕ (1 mm + 线距/2)) 内"的块，
    /// 再外扩（线距 + 锚固量）并裁回墙面；块内墙一圈不落在下一层上的孔整个填掉，被填掉的孔里另有的面缩小后作为新孔留出。
    /// </summary>
    private static PolygonSet Filled(
        InfillGeometry geo, PolygonSet uf, PolygonSet bridgeable, PolygonSet last, PolygonSet lower, long spacing, long extWidth, long anchor,
        List<(Polygon Area, int Origin)> surfaces, ref int s, ref bool changed)
    {
        PolygonSet shrunk = geo.OffsetMiter(uf, -spacing);
        PolygonSet bridgeZone = geo.Union([last, geo.OffsetMiter(bridgeable, MarginNm + (spacing / 2))]);
        var keep = new List<Polygon>();
        for (int i = 0; i < shrunk.Count; i++)
        {
            Polygon poly = shrunk[i];
            PolygonSet contourOnly = OuterOnly(poly);
            PolygonSet simplified = SimplifyRings(geo, [poly.Outer.ToArray()], spacing);
            PolygonSet bigContour = geo.OffsetMiter(contourOnly, MarginNm);
            if (RingCount(simplified) != 1 || RingCount(bigContour) != 1 || HasConcave(simplified[0].Outer))
            {
                continue;
            }

            PolygonSet single = PolygonSet.Create([poly]);
            if (geo.Inter(bridgeable, single).Count == 0)
            {
                continue;
            }

            var holes = new List<Point2[]>(poly.HoleCount);
            for (int h = 0; h < poly.HoleCount; h++)
            {
                holes.Add(poly.Hole(h).ToArray());
            }

            // 外轮廓换成外扩后的，孔照旧（原版 poly_unsupp_bigger）；孔与外扩轮廓若不再嵌套，按差集求，不另造无效多边形。
            PolygonSet bigger = geo.Diff(bigContour, HolesAsAreas(holes));
            if (DiffSafe(geo, bigger, bridgeZone).Count == 0)
            {
                keep.Add(poly);
            }
        }

        if (keep.Count == 0)
        {
            return PolygonSet.Empty;
        }

        PolygonSet grown = geo.Inter(last, geo.OffsetMiter(PolygonSet.Create(keep), spacing + anchor)); // 恢复原大小并加锚固，裁回本面
        var result = new List<PolygonSet>();
        long holeWall = extWidth / 2;
        for (int e = 0; e < grown.Count; e++)
        {
            Polygon expol = grown[e];
            PolygonSet expolSet = PolygonSet.Create([expol]);

            // 孔墙一圈（孔外 w_ext/2 宽）与本块相交、且不落在下一层上：孔整个填掉；否则留孔。
            var keptHoles = new List<Point2[]>();
            for (int h = 0; h < expol.HoleCount; h++)
            {
                Point2[] hole = expol.Hole(h).ToArray();
                PolygonSet holeArea = HolesAsAreas([hole]);
                PolygonSet wall = DiffSafe(geo, geo.OffsetMiter(holeArea, holeWall), holeArea);
                wall = InterSafe(geo, wall, expolSet);
                if (wall.Count > 0 && InterSafe(geo, wall, lower).Count == 0)
                {
                    continue;
                }

                keptHoles.Add(hole);
            }

            Point2[] outer = expol.Outer.ToArray();
            PolygonSet cur = keptHoles.Count == expol.HoleCount ? expolSet : PolygonSet.Create([Polygon.Create(outer, keptHoles)]);

            // 被填掉的孔里另有的面（原版"inside volume"）：缩小 (1 mm + 线距) 再外扩线距，作为新孔从本块挖出。
            for (int o = 0; o < surfaces.Count; o++)
            {
                if (o == s)
                {
                    continue;
                }

                PolygonSet other = PolygonSet.Create([surfaces[o].Area]);
                if (geo.Inter(cur, other).Count == 0)
                {
                    continue;
                }

                int otherOrigin = surfaces[o].Origin;
                changed = true; // 别的面被改写：即使本面最终未挖出，墙面也已不同
                PolygonSet newPoly = geo.OffsetMiter(geo.OffsetMiter(other, -(MarginNm + spacing)), spacing);
                if (newPoly.Count == 1)
                {
                    surfaces[o] = (newPoly[0], otherOrigin);
                    cur = geo.Diff(cur, OuterOnly(newPoly[0]));
                }
                else
                {
                    for (int k = 0; k < newPoly.Count; k++)
                    {
                        surfaces.Add((newPoly[k], otherOrigin));
                        cur = geo.Diff(cur, OuterOnly(newPoly[k]));
                    }

                    surfaces.RemoveAt(o);
                    if (o < s)
                    {
                        s--;
                    }

                    o--;
                }
            }

            result.Add(cur);
        }

        return geo.Union(result);
    }

    /// <summary>
    /// 部分架桥（原版 chbBridges）：可架桥区（检测器覆盖）逐块简化、开运算，经"并上外扩的余面、内缩、减余面、开运算、外扩、不深入余面超过锚固量"整形，
    /// 再并上余面中的锚固带并按锚固量开运算（孔边窄条留在墙面）。返回挖出部分与余面（墙面 − 悬空块）。
    /// </summary>
    private static (PolygonSet Cut, PolygonSet Remaining) Partial(InfillGeometry geo, PolygonSet uf, List<Polygon> bridgeable, PolygonSet last, long spacing, long extWidth, long anchor)
    {
        PolygonSet remaining = DiffSafe(geo, last, uf);
        var simplified = new List<PolygonSet>(bridgeable.Count);
        foreach (Polygon poly in bridgeable)
        {
            simplified.Add(SimplifyRings(geo, poly.Rings(), spacing));
        }

        PolygonSet bf = Opening(geo, UnionRaw(geo, simplified), extWidth);
        bf = geo.Union([geo.OffsetMiter(remaining, spacing), bf]);
        bf = geo.OffsetMiter(bf, -spacing);
        bf = DiffSafe(geo, bf, remaining);
        bf = Opening(geo, bf, extWidth / 2);
        bf = geo.OffsetMiter(bf, spacing);
        bf = geo.Diff(bf, geo.OffsetMiter(remaining, -anchor));
        PolygonSet anchorBand = geo.Inter(remaining, geo.OffsetMiter(uf, anchor));
        PolygonSet cut = Opening(geo, geo.Union([bf, anchorBand]), anchor);
        return (cut, remaining);
    }

    private static PolygonSet[] Collect(InfillGeometry? geo, List<PolygonSet>[] fill)
    {
        var result = new PolygonSet[fill.Length];
        for (int i = 0; i < fill.Length; i++)
        {
            result[i] = fill[i].Count == 0 || geo is null ? PolygonSet.Empty : geo.Union(fill[i]);
        }

        return result;
    }

    private static List<PolygonSet> Singles(List<Polygon> polys)
    {
        var list = new List<PolygonSet>(polys.Count);
        foreach (Polygon p in polys)
        {
            list.Add(PolygonSet.Create([p]));
        }

        return list;
    }

    /// <summary>a − (b ⊕ 10)（原版 diff_ex(…, ApplySafetyOffset::Yes)）。</summary>
    internal static PolygonSet DiffSafe(InfillGeometry geo, PolygonSet a, PolygonSet b) => geo.Diff(a, geo.OffsetMiter(b, SafetyNm));

    /// <summary>a ∩ (b ⊕ 10)（原版 intersection_ex(…, ApplySafetyOffset::Yes)）。</summary>
    internal static PolygonSet InterSafe(InfillGeometry geo, PolygonSet a, PolygonSet b) => geo.Inter(a, geo.OffsetMiter(b, SafetyNm));

    /// <summary>开运算（miter，限 3；原版 opening_ex 缺省连接方式）。</summary>
    internal static PolygonSet Opening(InfillGeometry geo, PolygonSet a, long d) => geo.OffsetMiter(geo.OffsetMiter(a, -d), d);

    private static PolygonSet OuterOnly(Polygon p) => PolygonSet.Create([(p.Outer.ToArray(), Array.Empty<Point2[]>())]);

    /// <summary>孔环当作实心区（孔环改为逆时针后的区域；原版 make_counter_clockwise 后的 ExPolygon）。</summary>
    private static PolygonSet HolesAsAreas(List<Point2[]> holes)
    {
        if (holes.Count == 0)
        {
            return PolygonSet.Empty;
        }

        var raw = new List<(Point2[], Point2[][])>(holes.Count);
        foreach (Point2[] h in holes)
        {
            raw.Add((h, Array.Empty<Point2[]>()));
        }

        return PolygonSet.Create(raw);
    }

    private static int RingCount(PolygonSet s)
    {
        int n = 0;
        for (int i = 0; i < s.Count; i++)
        {
            n += 1 + s[i].HoleCount;
        }

        return n;
    }

    /// <summary>逆时针外轮廓上是否有凹点（右转顶点；原版 concave_points() 阈值 0）。叉积按精确整数求。</summary>
    private static bool HasConcave(ReadOnlySpan<Point2> ring)
    {
        int n = ring.Length;
        for (int i = 0; i < n; i++)
        {
            Point2 a = ring[(i + n - 1) % n], b = ring[i], c = ring[(i + 1) % n];
            Int128 cross = ((Int128)(b.X - a.X) * (c.Y - b.Y)) - ((Int128)(b.Y - a.Y) * (c.X - b.X));
            if (cross < 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>各环（首点补到末尾）做 Douglas–Peucker 后按非零规则求并（原版 Polygon::simplify / ExPolygon::simplify 的 simplify_polygons）。</summary>
    private static PolygonSet SimplifyRings(InfillGeometry geo, List<Point2[]> rings, long tolerance)
    {
        var outRings = new List<Point2[]>(rings.Count);
        foreach (Point2[] ring in rings)
        {
            var closed = new Point2[ring.Length + 1];
            Array.Copy(ring, closed, ring.Length);
            closed[^1] = ring[0];
            Point2[] dp = GyroidOptimized.DouglasPeucker(closed, tolerance);
            if (dp.Length >= 4)
            {
                outRings.Add(dp[..^1]);
            }
        }

        return UnionRings(geo, outRings);
    }

    private static PolygonSet UnionRaw(InfillGeometry geo, List<PolygonSet> sets)
    {
        var rings = new List<Point2[]>();
        foreach (PolygonSet s in sets)
        {
            rings.AddRange(InfillGeometry.Rings(s));
        }

        return UnionRings(geo, rings);
    }

    /// <summary>任意闭合环按非零规则求并（不假定规范输入）。</summary>
    internal static PolygonSet UnionRings(InfillGeometry geo, List<Point2[]> rings)
    {
        if (rings.Count == 0)
        {
            return PolygonSet.Empty;
        }

        return RegionOps.Union(RingInput.FromRings(rings), FillRule.NonZero, geo.RawOptions);
    }
}

/// <summary>
/// 沉孔桥用的桥向检测与覆盖（我方实现；行为照〔Lix 3bd21e04 BridgeDetector.cpp〕）：锚 = (桥区 ⊕ 线距) ∩ (受托区 ⊕ 10)；候选方向 = 每 5° 一个、桥区各边方向、各支撑边首末连线方向，去重（1°）；
/// 每个方向按线距铺测线，裁到桥区 ⊕ 线距/2，两端都在锚内的测线长度和为覆盖、最长者为最大长度；覆盖最多者优先，覆盖差不足线距时取最大长度更短者。
/// 覆盖：把桥区旋到竖直方向，外扩线距/2 后按线距切竖条（两侧各让线距/4），竖条与锚相交成 ≥ 2 块的保留，并按锚块中心夹紧、左右各补回线距/4，求并后旋回。
/// </summary>
internal sealed class CounterboreDetector
{
    private const double Resolution = Math.PI / 36.0;
    private const double MinResolution = Math.PI / 180.0;
    private const double Epsilon = 1e-4; // 原版 EPSILON

    private readonly InfillGeometry geo;
    private readonly PolygonSet area;
    private readonly long spacing;
    private readonly PolygonSet anchors;
    private readonly List<(Point2 First, Point2 Last)> edges = [];

    internal CounterboreDetector(InfillGeometry geo, PolygonSet area, PolygonSet support, long spacing)
    {
        this.geo = geo;
        this.area = area;
        this.spacing = spacing;
        PolygonSet grown = geo.OffsetMiter(area, spacing);
        var contours = new List<Point2[]>(support.Count);
        for (int i = 0; i < support.Count; i++)
        {
            contours.Add(support[i].Outer.ToArray());
        }

        if (contours.Count > 0 && grown.Count > 0)
        {
            var lines = new List<Point2[]>();
            foreach (Point2[] ring in InfillGeometry.Rings(grown))
            {
                var closed = new Point2[ring.Length + 1];
                Array.Copy(ring, closed, ring.Length);
                closed[^1] = ring[0];
                lines.Add(closed);
            }

            PolylineSet inside = RegionOps.ClipPolylines(PolylineInput.FromLines(lines), RingInput.FromRings(contours), FillRule.NonZero, ClipKeep.Inside, geo.RawOptions);
            for (int i = 0; i < inside.Count; i++)
            {
                ReadOnlySpan<Point2> pl = inside[i];
                if (pl.Length >= 2)
                {
                    edges.Add((pl[0], pl[^1]));
                }
            }
        }

        anchors = geo.Inter(grown, geo.OffsetMiter(support, CounterboreBridging.SafetyNm));
    }

    /// <summary>检测出的桥向（弧度，[0, π)）；未检测为 −1。</summary>
    internal double Angle { get; private set; } = -1;

    /// <summary>原版 detect_angle：<paramref name="overrideRad"/> 为 0 时自动，否则只试该方向。没有锚或没有任何覆盖时返回 false。</summary>
    internal bool DetectAngle(double overrideRad)
    {
        if (edges.Count == 0 || anchors.Count == 0)
        {
            return false;
        }

        List<double> angles = overrideRad == 0 ? Candidates() : [overrideRad];
        PolygonSet clip = geo.OffsetMiter(area, HalfUp(spacing));
        var cands = new (double Angle, double Coverage, double MaxLength)[angles.Count];
        bool any = false;
        for (int i = 0; i < angles.Count; i++)
        {
            geo.Cancellation.ThrowIfCancellationRequested();
            double angle = angles[i];
            cands[i] = (angle, 0, 0);
            (long minX, long minY, long maxX, long maxY) = RotatedBox(anchors, -angle);
            double sn = Math.Sin(angle), cs = Math.Cos(angle);
            var lines = new List<Point2[]>();
            for (long y = minY; y <= maxY; y += spacing)
            {
                lines.Add([
                    new Point2(Round((cs * minX) - (sn * y)), Round((cs * y) + (sn * minX))),
                    new Point2(Round((cs * maxX) - (sn * y)), Round((cs * y) + (sn * maxX))),
                ]);
            }

            if (lines.Count == 0 || clip.Count == 0)
            {
                continue;
            }

            PolylineSet clipped = RegionOps.ClipPolylines(PolylineInput.FromLines(lines), RingInput.FromSet(clip), FillRule.NonZero, ClipKeep.Inside, geo.RawOptions);
            double total = 0, max = 0;
            for (int k = 0; k < clipped.Count; k++)
            {
                ReadOnlySpan<Point2> seg = clipped[k];
                if (seg.Length < 2)
                {
                    continue;
                }

                Point2 a = seg[0], b = seg[^1];
                if (Contains(anchors, a) && Contains(anchors, b))
                {
                    double dx = b.X - (double)a.X, dy = b.Y - (double)a.Y;
                    double len = Math.Sqrt((dx * dx) + (dy * dy));
                    total += len;
                    max = Math.Max(max, len);
                }
            }

            if (total == 0)
            {
                continue;
            }

            any = true;
            cands[i] = (angle, total, max);
        }

        if (!any)
        {
            return false;
        }

        StableSort.Sort(cands, Comparer<(double Angle, double Coverage, double MaxLength)>.Create(static (x, y) => y.Coverage.CompareTo(x.Coverage)));
        int best = 0;
        for (int i = 1; i < cands.Length && cands[best].Coverage - cands[i].Coverage < spacing; i++)
        {
            if (cands[i].MaxLength < cands[best].MaxLength)
            {
                best = i;
            }
        }

        double result = cands[best].Angle;
        if (result >= Math.PI)
        {
            result -= Math.PI;
        }

        Angle = result;
        return true;
    }

    /// <summary>原版 coverage(−1, precise = true)：已检测方向下可架桥的部分（规范集合）。</summary>
    internal PolygonSet Coverage()
    {
        if (Angle == -1)
        {
            return PolygonSet.Empty;
        }

        double rot = (Math.PI / 2.0) - Angle;
        double c = Math.Cos(rot), s = Math.Sin(rot);
        var anchorRings = new List<Point2[]>();
        foreach (Point2[] ring in InfillGeometry.Rings(anchors))
        {
            anchorRings.Add(Rotate(ring, c, s));
        }

        var areaRings = new List<Point2[]>();
        foreach (Point2[] ring in InfillGeometry.Rings(area))
        {
            areaRings.Add(Rotate(ring, c, s));
        }

        PolygonSet rotated = CounterboreBridging.UnionRings(geo, areaRings);
        PolygonSet expanded = geo.OffsetMiter(rotated, HalfUp(spacing));
        long quarter = spacing / 4;
        var covered = new List<Point2[]>();
        for (int e = 0; e < expanded.Count; e++)
        {
            foreach (Point2[] trap in Strips(expanded[e]))
            {
                geo.Cancellation.ThrowIfCancellationRequested();
                PolygonSet hits = anchorRings.Count == 0 ? PolygonSet.Empty
                    : RegionOps.Intersection(RingInput.FromRings([trap]), FillRule.NonZero, RingInput.FromRings(anchorRings), FillRule.NonZero, geo.RawOptions);
                List<Point2[]> hitRings = InfillGeometry.Rings(hits);
                if (hitRings.Count < 2)
                {
                    continue;
                }

                long minY = long.MaxValue, maxY = long.MinValue;
                foreach (Point2[] h in hitRings)
                {
                    BoundingBox2 b = BoundingBox2.Of(h);
                    long cy = (b.Min.Y + b.Max.Y) / 2;
                    minY = Math.Min(minY, cy);
                    maxY = Math.Max(maxY, cy);
                }

                long minX = trap[0].X, maxX = trap[0].X;
                foreach (Point2 q in trap)
                {
                    minX = Math.Min(minX, q.X);
                    maxX = Math.Max(maxX, q.X);
                }

                minX -= quarter + 1;
                maxX += quarter + 1;
                long midX = (minX + maxX) / 2;
                var snapped = new List<Point2>(trap.Length);
                foreach (Point2 q in trap)
                {
                    long y = Math.Clamp(q.Y, minY, maxY);
                    long x = q.X > minX && q.X < midX ? minX : (q.X < maxX && q.X > midX ? maxX : q.X);
                    var pt = new Point2(x, y);
                    if (snapped.Count == 0 || snapped[^1] != pt)
                    {
                        snapped.Add(pt);
                    }
                }

                if (snapped.Count > 1 && snapped[^1] == snapped[0])
                {
                    snapped.RemoveAt(snapped.Count - 1);
                }

                if (snapped.Count >= 3)
                {
                    covered.Add([.. snapped]);
                }
            }
        }

        if (covered.Count == 0)
        {
            return PolygonSet.Empty;
        }

        // 先在旋转坐标下求并（原版：旋回会在相邻竖条间产生细缝），再旋回、规范化。
        PolygonSet united = CounterboreBridging.UnionRings(geo, covered);
        double bc = Math.Cos(-rot), bs = Math.Sin(-rot);
        var back = new List<Point2[]>();
        foreach (Point2[] ring in InfillGeometry.Rings(united))
        {
            back.Add(Rotate(ring, bc, bs));
        }

        return CounterboreBridging.UnionRings(geo, back);
    }

    /// <summary>原版 get_trapezoids3_half：按线距切竖条（左右各让线距/4），与区域求交，结果各环都作为一条"梯形"。</summary>
    private List<Point2[]> Strips(Polygon expoly)
    {
        var result = new List<Point2[]>();
        List<Point2[]> rings = expoly.Rings();
        long minX = long.MaxValue, maxX = long.MinValue, minY = long.MaxValue, maxY = long.MinValue;
        foreach (Point2[] ring in rings)
        {
            foreach (Point2 q in ring)
            {
                minX = Math.Min(minX, q.X);
                maxX = Math.Max(maxX, q.X);
                minY = Math.Min(minY, q.Y);
                maxY = Math.Max(maxY, q.Y);
            }
        }

        if (minX > maxX || spacing <= 0)
        {
            return result;
        }

        var xs = new List<long>();
        for (long x = minX; x < maxX - (spacing / 2); x += spacing)
        {
            xs.Add(x);
        }

        xs.Add(maxX);
        long quarter = spacing / 4;
        for (int i = 0; i + 1 < xs.Count; i++)
        {
            long x0 = xs[i] + quarter, x1 = xs[i + 1] - quarter;
            if (xs[i] == xs[i + 1] || x0 == x1 || minY == maxY)
            {
                continue;
            }

            Point2[] rect = [new(x0, minY), new(x1, minY), new(x1, maxY), new(x0, maxY)];
            PolygonSet piece = RegionOps.Intersection(RingInput.FromRings([rect]), FillRule.NonZero, RingInput.FromRings(rings), FillRule.NonZero, geo.RawOptions);
            result.AddRange(InfillGeometry.Rings(piece));
        }

        return result;
    }

    /// <summary>原版 bridge_direction_candidates。</summary>
    private List<double> Candidates()
    {
        var angles = new List<double>();
        for (int i = 0; i <= Math.PI / Resolution; i++)
        {
            angles.Add(i * Resolution);
        }

        foreach (Point2[] ring in InfillGeometry.Rings(area))
        {
            for (int i = 0; i < ring.Length; i++)
            {
                angles.Add(Direction(ring[i], ring[(i + 1) % ring.Length]));
            }
        }

        foreach ((Point2 first, Point2 last) in edges)
        {
            if (first != last)
            {
                angles.Add(Direction(first, last));
            }
        }

        StableSort.Sort(angles);
        for (int i = 1; i < angles.Count; i++)
        {
            if (Parallel(angles[i], angles[i - 1]))
            {
                angles.RemoveAt(i);
                i--;
            }
        }

        if (angles.Count > 1 && Parallel(angles[0], angles[^1]))
        {
            angles.RemoveAt(angles.Count - 1);
        }

        return angles;
    }

    private static bool Parallel(double a, double b)
    {
        double diff = Math.Abs(a - b);
        double max = MinResolution + Epsilon;
        return diff < max || Math.Abs(diff - Math.PI) < max;
    }

    /// <summary>原版 Line::direction()：atan2 折到 [0, π)。</summary>
    private static double Direction(Point2 a, Point2 b)
    {
        double t = Math.Atan2(b.Y - (double)a.Y, b.X - (double)a.X);
        return t == Math.PI ? 0 : (t < 0 ? t + Math.PI : t);
    }

    /// <summary>外轮廓各点旋转后的包围盒（原版 get_extents_rotated(ExPolygons)：只取外轮廓）。</summary>
    private static (long MinX, long MinY, long MaxX, long MaxY) RotatedBox(PolygonSet set, double angle)
    {
        double sn = Math.Sin(angle), cs = Math.Cos(angle);
        long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
        for (int i = 0; i < set.Count; i++)
        {
            foreach (Point2 q in set[i].Outer)
            {
                long x = Round((cs * q.X) - (sn * q.Y));
                long y = Round((cs * q.Y) + (sn * q.X));
                minX = Math.Min(minX, x);
                minY = Math.Min(minY, y);
                maxX = Math.Max(maxX, x);
                maxY = Math.Max(maxY, y);
            }
        }

        return (minX, minY, maxX, maxY);
    }

    /// <summary>点在集合内（含边界；原版 expolygons_contain(…, border_result = true)）。</summary>
    private static bool Contains(PolygonSet set, Point2 p)
    {
        for (int i = 0; i < set.Count; i++)
        {
            Polygon poly = set[i];
            if (Predicates.PointInRing(p, poly.Outer, FillRule.NonZero) == Containment.Outside)
            {
                continue;
            }

            bool inHole = false;
            for (int h = 0; h < poly.HoleCount && !inHole; h++)
            {
                inHole = Predicates.PointInRing(p, poly.Hole(h), FillRule.NonZero) == Containment.Inside;
            }

            if (!inHole)
            {
                return true;
            }
        }

        return false;
    }

    private static Point2[] Rotate(Point2[] ring, double c, double s)
    {
        var r = new Point2[ring.Length];
        for (int i = 0; i < ring.Length; i++)
        {
            double x = ring[i].X, y = ring[i].Y;
            r[i] = new Point2(Round((c * x) - (s * y)), Round((c * y) + (s * x)));
        }

        return r;
    }

    /// <summary>C 的 round（半数远离零）。</summary>
    private static long Round(double v) => v >= 0 ? (long)Math.Floor(v + 0.5) : -(long)Math.Floor(-v + 0.5);

    /// <summary>原版 0.5f·spacing 的偏置量（浮点偏置），按半数进位取整成 nm。</summary>
    private static long HalfUp(long v) => (v + 1) / 2;
}
