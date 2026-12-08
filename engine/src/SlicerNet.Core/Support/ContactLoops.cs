using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Region;
using SlicerNet.Core.Geo.Region.Clipper;
using C1 = SlicerNet.Core.Geo.Region.Clipper.Clipper1;

namespace SlicerNet.Core.Support;

/// <summary>
/// 普通支撑顶部接触层的接触环（<c>support_interface_loop_pattern</c> = 1）：照原版 LoopInterfaceProcessor 逐行移植〔Lix 3bd21e04 SupportCommon.cpp〕，
/// 全程走 Clipper1 兼容通道（环的起点与先后决定接缝与串接）。原版环数恒为 1（<c>n_contact_loops = loop_pattern ? 1 : 0</c>），
/// 不出加环。有机树的接触层没有悬垂区（原版 <c>overhang_polygons</c> 为空），环恒为空；经典树不读此键。
/// </summary>
internal static class ContactLoops
{
    /// <summary>原版 SUPPORT_MATERIAL_MARGIN（1.5 mm）。</summary>
    private const float MarginNm = 1_500_000f;

    private const long ScaledEpsilon = 100;

    /// <summary>
    /// 一个顶部接触层的接触环：<paramref name="contact"/> 为接触层的区域，<paramref name="overhang"/> 为它的悬垂区，<paramref name="widthNm"/> 为界面流线宽。
    /// 返回环线（打印顺序）与填充扣除区（原版 <c>offset(loop_lines, 1.1 r)</c>：接触层的待出线区 = 区域 − 扣除区）；没有环时为 null。
    /// </summary>
    internal static (List<Point2[]> Lines, PolygonSet Keepout)? Generate(PolygonSet contact, PolygonSet overhang, long widthNm)
    {
        ArgumentNullException.ThrowIfNull(contact);
        ArgumentNullException.ThrowIfNull(overhang);
        if (contact.Count == 0 || widthNm <= 0)
        {
            return null;
        }

        double circleRadius = 1.5 * widthNm;
        double circleDistance = circleRadius * 3.0;
        var circle = new List<C1.IntPoint>(6);
        for (int i = 0; i < 6; i++)
        {
            double angle = i * Math.PI / 3.0;
            circle.Add(new C1.IntPoint(RoundAway(circleRadius * Math.Cos(angle)), RoundAway(circleRadius * Math.Sin(angle)))); // Point(double, double) 的 std::round
        }

        float half = 0.5f * widthNm;
        PolygonSet topContact = Clipper1Ops.OffsetEx(Clipper1Ops.UnionEx(contact), -half, JoinKind.Miter, Clipper1Ops.DefaultMiterLimit, 0);

        List<List<C1.IntPoint>> margin = [];
        if (overhang.Count > 0)
        {
            (List<List<C1.IntPoint>> raw, int collected) = Clipper1Ops.OffsetExRaw(Clipper1Ops.UnionEx(overhang), half, JoinKind.Miter, Clipper1Ops.DefaultMiterLimit, 0);
            margin = collected > 1 ? Clipper1Ops.Union(raw) : raw;
        }

        var externalLoops = new List<List<C1.IntPoint>>();
        var circles = new List<List<C1.IntPoint>>();
        for (int e = 0; e < topContact.Count; e++)
        {
            Polygon expoly = topContact[e];
            var lookup = new CenterLookup((long)(circleDistance - ScaledEpsilon));
            var centers = new List<C1.IntPoint>();
            C1.IntPoint centerLast = default;
            for (int ic = 0; ic <= expoly.HoleCount; ic++)
            {
                List<C1.IntPoint> contour = Clipper1Ops.ToPath(ic == 0 ? expoly.Outer : expoly.Hole(ic - 1));
                int segPt = -1;
                double segT = 0;
                if (ClipOpen([SplitAtFirst(contour)], margin).Count == 0)
                {
                    continue;
                }

                // 接触层轮廓至少部分在悬垂之下：沿轮廓放圆心，彼此不近于 circle_distance。
                if (centers.Count == 0)
                {
                    segPt = 0;
                    segT = 0;
                    centerLast = contour[0];
                    lookup.Insert(centerLast);
                    centers.Add(centerLast);
                }

                for (int it = 1; it < contour.Count; ++it)
                {
                    C1.IntPoint p1 = contour[it - 1], p2 = contour[it];
                    double sx = (double)p2.X - p1.X, sy = (double)p2.Y - p1.Y;
                    double cx = p1.X - centerLast.X, cy = p1.Y - centerLast.Y;
                    double a = sx * sx + sy * sy;
                    double b = 2.0 * (sx * cx + sy * cy);
                    double c = cx * cx + cy * cy - circleDistance * circleDistance;
                    double disc = b * b - 4.0 * a * c;
                    if (disc > 0.0)
                    {
                        // 射线与上一圆相交：避开线段在圆内的部分，取 <t0, 1> 中除去 <t1, t2> 的最小 t。
                        double t1 = (-b - Math.Sqrt(disc)) / (2.0 * a);
                        double t2 = (-b + Math.Sqrt(disc)) / (2.0 * a);
                        double t0 = segPt == it - 1 ? segT : 0.0;
                        double t;
                        if (t0 <= t1)
                        {
                            t = t0;
                        }
                        else if (t2 <= 1.0)
                        {
                            t = t2;
                        }
                        else
                        {
                            segPt = -1;
                            continue;
                        }

                        segPt = it - 1;
                        segT = t;
                        centerLast = new C1.IntPoint(p1.X + (long)(sx * t), p1.Y + (long)(sy * t));
                        if (lookup.Contains(centerLast))
                        {
                            --it;
                            continue;
                        }
                    }
                    else
                    {
                        segPt = it - 1;
                        segT = 0.0;
                        centerLast = p1;
                    }

                    lookup.Insert(centerLast);
                    centers.Add(centerLast);
                }

                externalLoops.Add(contour);
                foreach (C1.IntPoint center in centers)
                {
                    // 原版每处理一条轮廓就把本块已放的圆心全部再加一遍（重复的圆对 NonZero 差集不起作用），照原版保留。
                    var moved = new List<C1.IntPoint>(circle.Count);
                    foreach (C1.IntPoint q in circle)
                    {
                        moved.Add(new C1.IntPoint(q.X + center.X, q.Y + center.Y));
                    }

                    circles.Add(moved);
                }
            }
        }

        if (externalLoops.Count == 0)
        {
            return null;
        }

        List<List<C1.IntPoint>> loops0 = Clipper1Ops.Boolean(C1.ClipType.ctDifference, externalLoops, circles);

        var split = new Dictionary<(long, long), int>();
        var lines = new List<List<C1.IntPoint>>(loops0.Count);
        foreach (List<C1.IntPoint> loop in loops0)
        {
            if (loop.Count == 0)
            {
                continue;
            }

            split[(loop[0].X, loop[0].Y)] = -1;
            lines.Add(SplitAtFirst(loop));
        }

        List<List<C1.IntPoint>> expanded = overhang.Count > 0
            ? Clipper1Ops.Offset(Clipper1Ops.ToPaths(overhang), MarginNm, C1.JoinType.jtMiter, Clipper1Ops.DefaultMiterLimit)
            : [];
        lines = ClipOpen(lines, expanded);
        for (int i = 0; i < lines.Count; i++)
        {
            List<C1.IntPoint> line = lines[i];
            if (line.Count == 0)
            {
                continue;
            }

            C1.IntPoint head = line[0];
            if (split.TryGetValue((head.X, head.Y), out int first))
            {
                if (first < 0)
                {
                    split[(head.X, head.Y)] = i;
                }
                else
                {
                    List<C1.IntPoint> dst = lines[first];
                    if (dst.Count > 0 && dst[0] == head) // 已并入别条而清空的片段：原版读空折线的首点（未定义），这里直接接上
                    {
                        dst.Reverse();
                    }

                    Append(dst, line);
                    split[(head.X, head.Y)] = -2;
                }

                continue;
            }

            if (split.TryGetValue((line[^1].X, line[^1].Y), out int last))
            {
                C1.IntPoint key = line[^1];
                if (last < 0)
                {
                    split[(key.X, key.Y)] = i;
                }
                else
                {
                    List<C1.IntPoint> dst = lines[last];
                    if (dst.Count > 0 && dst[0] == key)
                    {
                        dst.Reverse();
                    }

                    line.Reverse();
                    Append(dst, line);
                    split[(key.X, key.Y)] = -2;
                }
            }
        }

        var result = new List<List<C1.IntPoint>>(lines.Count);
        foreach (List<C1.IntPoint> line in lines)
        {
            if (line.Count >= 2)
            {
                result.Add(line); // remove_degenerate
            }
        }

        if (result.Count == 0)
        {
            return null;
        }

        PolygonSet keepout = Clipper1Ops.FromPaths(Clipper1Ops.OffsetPolylines(result, (float)(circleRadius * 1.1), C1.JoinType.jtSquare, 0));
        var output = new List<Point2[]>(result.Count);
        foreach (List<C1.IntPoint> line in result)
        {
            var pts = new Point2[line.Count];
            for (int i = 0; i < pts.Length; i++)
            {
                pts[i] = new Point2(line[i].X, line[i].Y);
            }

            output.Add(pts);
        }

        return (output, keepout);
    }

    private static long RoundAway(double v) => v >= 0 ? (long)Math.Floor(v + 0.5) : -(long)Math.Floor(-v + 0.5);

    private static List<C1.IntPoint> SplitAtFirst(List<C1.IntPoint> ring)
    {
        var line = new List<C1.IntPoint>(ring.Count + 1);
        line.AddRange(ring);
        line.Add(ring[0]);
        return line;
    }

    private static void Append(List<C1.IntPoint> dst, List<C1.IntPoint> src)
    {
        if (src.Count < 2)
        {
            return;
        }

        if (dst.Count == 0)
        {
            dst.AddRange(src);
        }
        else
        {
            if (dst[^1] != src[0])
            {
                dst.Add(src[0]);
            }

            for (int i = 1; i < src.Count; i++)
            {
                dst.Add(src[i]);
            }
        }

        src.Clear();
    }

    private static List<List<C1.IntPoint>> ClipOpen(List<List<C1.IntPoint>> subject, List<List<C1.IntPoint>> clip)
    {
        if (subject.Count == 0 || clip.Count == 0)
        {
            return [];
        }

        var c = new C1.Clipper();
        c.AddPaths(subject, C1.PolyType.ptSubject, false);
        c.AddPaths(clip, C1.PolyType.ptClip, true);
        var tree = new C1.PolyTree();
        c.Execute(C1.ClipType.ctIntersection, tree, C1.PolyFillType.pftNonZero, C1.PolyFillType.pftNonZero);
        return C1.Clipper.OpenPathsFromPolyTree(tree);
    }

    /// <summary>原版 ClosestPointInRadiusLookup 的存在判定：网格边长为不小于 2 × 半径 + 4 的 2 的幂，查询点四舍到最近的格角后查周围 4 格，有距离平方 &lt; 半径² 的点即命中。</summary>
    private sealed class CenterLookup
    {
        private readonly long _radius;
        private readonly int _log2;
        private readonly long _resolution;
        private readonly Dictionary<(long, long), List<C1.IntPoint>> _map = [];

        internal CenterLookup(long radius)
        {
            _radius = radius;
            long gridres = 2 * radius + 4;
            long res = gridres;
            int log2 = 0;
            if (res > 32767)
            {
                res >>= 16;
                log2 += 16;
            }

            if (res > 127)
            {
                res >>= 8;
                log2 += 8;
            }

            if (res > 7)
            {
                res >>= 4;
                log2 += 4;
            }

            if (res > 1)
            {
                res >>= 2;
                log2 += 2;
            }

            if (res > 0)
            {
                ++log2;
            }

            _log2 = log2;
            _resolution = 1L << log2;
        }

        internal void Insert(C1.IntPoint p)
        {
            (long, long) key = (p.X >> _log2, p.Y >> _log2);
            if (!_map.TryGetValue(key, out List<C1.IntPoint>? cell))
            {
                cell = [];
                _map[key] = cell;
            }

            cell.Add(p);
        }

        internal bool Contains(C1.IntPoint p)
        {
            long gx = (p.X + (_resolution >> 1)) >> _log2, gy = (p.Y + (_resolution >> 1)) >> _log2;
            double best = double.MaxValue;
            for (long ny = -1; ny < 1; ++ny)
            {
                for (long nx = -1; nx < 1; ++nx)
                {
                    if (_map.TryGetValue((gx + nx, gy + ny), out List<C1.IntPoint>? cell))
                    {
                        foreach (C1.IntPoint q in cell)
                        {
                            double dx = p.X - q.X, dy = p.Y - q.Y;
                            best = Math.Min(best, dx * dx + dy * dy);
                        }
                    }
                }
            }

            return best < (double)_radius * _radius;
        }
    }
}
