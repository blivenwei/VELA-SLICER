using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Walls;

/// <summary>
/// 悬空墙最后打印（<c>unsupported_wall_last</c>）的 P5 标记〔v2.5.2 PerimeterGenerator.cpp is_unsupported_loop、defer_unsupported_loops〕：
/// 在一次生墙里逐面（原版一个 <c>entities</c>）求悬空环、锚定闭包，给墙环标 <see cref="DeferKind"/>，给全部墙实体标 <see cref="DeferGroup"/>。
/// 锚定按简化之前的几何（<see cref="Geometry"/>，原版在生墙时判锚、之后才简化）。P7 只按标记分区。
/// </summary>
internal static class UnsupportedWalls
{
    /// <summary>一个墙实体（墙环或墙线）简化之前的几何与所属面：<paramref name="Polylines"/> 为原版路径的折线（闭合环的末点回到首点）。</summary>
    internal readonly record struct Entry(int Surface, IReadOnlyList<Point2[]> Polylines);

    /// <summary>按对象引用记各墙实体简化之前的几何（只在开关为 1 时建）。</summary>
    internal sealed class Geometry
    {
        private readonly Dictionary<object, Entry> _map = new(ReferenceEqualityComparer.Instance);

        public void Add(object entity, int surface, IReadOnlyList<Point2[]> polylines) => _map[entity] = new Entry(surface, polylines);

        public bool TryGet(object entity, out Entry entry) => _map.TryGetValue(entity, out entry);
    }

    /// <summary>闭合环按原版 <c>as_polyline</c> 取折线（末点补回首点）。</summary>
    internal static Point2[] Closed(ReadOnlySpan<Point2> ring)
    {
        var pts = new Point2[ring.Length + 1];
        ring.CopyTo(pts);
        pts[^1] = ring[0];
        return pts;
    }

    /// <summary>逐段 Overhang wall 标记全为真（<paramref name="count"/> 段）；没有标记时为假（原版 is_unsupported_loop：全部路径为 erOverhangPerimeter）。</summary>
    internal static bool AllOverhang(IReadOnlyList<bool>? flags, int count)
    {
        if (flags is null || count <= 0)
        {
            return false;
        }

        for (int t = 0; t < count; t++)
        {
            if (!flags[t])
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>锚定距离 1.5 × max(外墙线距, 内墙线距)，线距照原版 float 口径（<see cref="WallSpacing.OuterSpacingNm"/>），h 为本次生墙层高。</summary>
    internal static double TouchDistanceNm(in WallParameters p) =>
        1.5 * Math.Max(WallSpacing.OuterSpacingNm(p.OuterWidthNm, p.LayerHeightNm), WallSpacing.PerimeterSpacingNm(p.InnerWidthNm, p.LayerHeightNm));

    /// <summary>
    /// 标记一次生墙的全部墙实体：<paramref name="loops"/>、<paramref name="lines"/> 中各实体换成带 <see cref="DeferGroup"/>（批次 <paramref name="batch"/>）的副本，
    /// <paramref name="detect"/> 为真（本次做了悬垂检测）时悬空环另标 <see cref="DeferKind"/>。<paramref name="excluded"/> 为原版不进墙集合的墙环下标（classic 的无上级环），
    /// 不作锚、不标悬空。几何缺失的实体（不应出现）按面 −1、以输出点列作锚。面号随后按首次出现次序重编为 0, 1, 2…（墙环在前、墙线在后）。
    /// </summary>
    internal static void Mark(IList<WallLoop> loops, IList<WallLine> lines, Geometry geometry, double touchNm, int batch, bool detect, ISet<int>? excluded)
    {
        ArgumentNullException.ThrowIfNull(loops);
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(geometry);
        var loopSurface = new int[loops.Count];
        var lineSurface = new int[lines.Count];
        var groups = new SortedDictionary<int, (List<int> Loops, List<int> Lines)>();
        Entry EntryOf(object e, Func<IReadOnlyList<Point2[]>> fallback) => geometry.TryGet(e, out Entry en) ? en : new Entry(-1, fallback());
        var loopEntries = new Entry[loops.Count];
        for (int a = 0; a < loops.Count; a++)
        {
            WallLoop l = loops[a];
            loopEntries[a] = EntryOf(l, () => [Closed(l.Ring)]);
            loopSurface[a] = loopEntries[a].Surface;
            Group(loopSurface[a]).Loops.Add(a);
        }

        var lineEntries = new Entry[lines.Count];
        for (int j = 0; j < lines.Count; j++)
        {
            WallLine w = lines[j];
            lineEntries[j] = EntryOf(w, () => [w.Points.ToArray()]);
            lineSurface[j] = lineEntries[j].Surface;
            Group(lineSurface[j]).Lines.Add(j);
        }

        (List<int> Loops, List<int> Lines) Group(int s)
        {
            if (!groups.TryGetValue(s, out (List<int> Loops, List<int> Lines) g))
            {
                g = ([], []);
                groups.Add(s, g);
            }

            return g;
        }

        var kinds = new DeferKind[loops.Count];
        if (detect)
        {
            foreach ((List<int> gl, List<int> gw) in groups.Values)
            {
                Classify(loops, gl, gw, loopEntries, lineEntries, touchNm, excluded, kinds);
            }
        }

        // 面号按 P5 输出中首次出现的次序重编（墙环在前、墙线在后）。
        var renumber = new Dictionary<int, int>();
        int Renumber(int s)
        {
            if (!renumber.TryGetValue(s, out int n))
            {
                n = renumber.Count;
                renumber.Add(s, n);
            }

            return n;
        }

        for (int a = 0; a < loops.Count; a++)
        {
            loops[a] = loops[a].WithDefer(kinds[a], new DeferGroup(batch, Renumber(loopSurface[a])));
        }

        for (int j = 0; j < lines.Count; j++)
        {
            lines[j] = lines[j].WithDeferGroup(new DeferGroup(batch, Renumber(lineSurface[j])));
        }
    }

    private static void Classify(IList<WallLoop> loops, List<int> groupLoops, List<int> groupLines, Entry[] loopEntries, Entry[] lineEntries, double touchNm, ISet<int>? excluded, DeferKind[] kinds)
    {
        var anchored = new List<Point2[]>();
        var unattached = new List<int>();
        foreach (int a in groupLoops)
        {
            if (excluded?.Contains(a) == true)
            {
                continue;
            }

            WallLoop l = loops[a];
            if (!l.ThinWall && AllOverhang(l.OverhangSegments, l.Ring.Length))
            {
                unattached.Add(a);
            }
            else
            {
                anchored.AddRange(loopEntries[a].Polylines);
            }
        }

        if (unattached.Count == 0)
        {
            return;
        }

        foreach (int j in groupLines)
        {
            anchored.AddRange(lineEntries[j].Polylines);
        }

        // 从已锚定的墙向外传：挨着（任一点到线段的距离 < touch）的悬空环也锚定，其线段进下一轮。
        var pending = new List<int>(unattached);
        while (anchored.Count > 0 && pending.Count > 0)
        {
            var grid = new SegmentGrid(anchored, touchNm);
            var next = new List<Point2[]>();
            var still = new List<int>();
            foreach (int a in pending)
            {
                bool touches = false;
                foreach (Point2[] poly in loopEntries[a].Polylines)
                {
                    foreach (Point2 pt in poly)
                    {
                        if (grid.Within(pt))
                        {
                            touches = true;
                            break;
                        }
                    }

                    if (touches)
                    {
                        break;
                    }
                }

                if (touches)
                {
                    kinds[a] = DeferKind.Anchored;
                    next.AddRange(loopEntries[a].Polylines);
                }
                else
                {
                    still.Add(a);
                }
            }

            anchored = next;
            pending = still;
        }

        foreach (int a in pending)
        {
            kinds[a] = DeferKind.AfterInfill;
        }
    }

    /// <summary>线段的均匀网格：查询点到任一线段的欧氏距离是否 &lt; <c>touch</c>（与逐段全扫结果相同）。</summary>
    private sealed class SegmentGrid
    {
        private readonly double _touch;
        private readonly double _touch2;
        private readonly double _cell;
        private readonly Dictionary<(long, long), List<(Point2 A, Point2 B)>> _cells = [];

        public SegmentGrid(List<Point2[]> polylines, double touch)
        {
            _touch = touch;
            _touch2 = touch * touch;
            _cell = Math.Max(touch, 1000.0) * 2;
            foreach (Point2[] poly in polylines)
            {
                for (int i = 0; i + 1 < poly.Length; i++)
                {
                    Point2 a = poly[i], b = poly[i + 1];
                    long x0 = Cell(Math.Min(a.X, b.X) - _touch), x1 = Cell(Math.Max(a.X, b.X) + _touch);
                    long y0 = Cell(Math.Min(a.Y, b.Y) - _touch), y1 = Cell(Math.Max(a.Y, b.Y) + _touch);
                    if ((x1 - x0 + 1) * (y1 - y0 + 1) > 4096)
                    {
                        // 很长的线段：按线段走过的格子插入（逐格包围盒），避免整块包围盒铺满。
                        int steps = (int)Math.Min(1 << 20, Math.Ceiling(Math.Sqrt(Sq(b.X - a.X) + Sq(b.Y - a.Y)) / _cell) + 1);
                        var seen = new HashSet<(long, long)>();
                        for (int s = 0; s <= steps; s++)
                        {
                            double t = (double)s / steps;
                            double x = a.X + ((b.X - a.X) * t), y = a.Y + ((b.Y - a.Y) * t);
                            for (long cx = Cell(x - _touch - _cell); cx <= Cell(x + _touch + _cell); cx++)
                            {
                                for (long cy = Cell(y - _touch - _cell); cy <= Cell(y + _touch + _cell); cy++)
                                {
                                    if (seen.Add((cx, cy)))
                                    {
                                        Put(cx, cy, a, b);
                                    }
                                }
                            }
                        }

                        continue;
                    }

                    for (long cx = x0; cx <= x1; cx++)
                    {
                        for (long cy = y0; cy <= y1; cy++)
                        {
                            Put(cx, cy, a, b);
                        }
                    }
                }
            }
        }

        private static double Sq(double v) => v * v;

        private long Cell(double v) => (long)Math.Floor(v / _cell);

        private void Put(long cx, long cy, Point2 a, Point2 b)
        {
            if (!_cells.TryGetValue((cx, cy), out List<(Point2, Point2)>? list))
            {
                list = [];
                _cells.Add((cx, cy), list);
            }

            list.Add((a, b));
        }

        public bool Within(Point2 p)
        {
            if (!_cells.TryGetValue((Cell(p.X), Cell(p.Y)), out List<(Point2 A, Point2 B)>? list))
            {
                return false;
            }

            foreach ((Point2 a, Point2 b) in list)
            {
                if (Distance2(p, a, b) < _touch2)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>点到线段的距离平方（double）。</summary>
        private static double Distance2(Point2 p, Point2 a, Point2 b)
        {
            double dx = b.X - a.X, dy = b.Y - a.Y;
            double px = p.X - a.X, py = p.Y - a.Y;
            double len2 = (dx * dx) + (dy * dy);
            if (len2 <= 0)
            {
                return (px * px) + (py * py);
            }

            double t = ((px * dx) + (py * dy)) / len2;
            if (t <= 0)
            {
                return (px * px) + (py * py);
            }

            if (t >= 1)
            {
                double qx = p.X - b.X, qy = p.Y - b.Y;
                return (qx * qx) + (qy * qy);
            }

            double cx = px - (t * dx), cy = py - (t * dy);
            return (cx * cx) + (cy * cy);
        }
    }
}
