using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Support;

/// <summary>有机树生长（S4）用的几何小工具。区域运算一律经 <see cref="SupportGeo"/>（规范输出）；点与线段判定用精确谓词。按原版阶段级行为自写，不逐函数对照。</summary>
internal static class TreeGeometry
{
    /// <summary>原版的"极小面积"(0.001 mm)²〔Lix TreeSupportCommon.hpp〕，nm²。</summary>
    internal const double TinyAreaNm2 = 1e6;

    /// <summary>未获支撑估计用的圆盘段数（本引擎自定）。</summary>
    internal const int CircleSegments = 25;

    /// <summary>尖端基圆的弦高误差 25 nm〔Lix TreeSupportCommon.hpp SUPPORT_TREE_CIRCLE_RESOLUTION，作 <c>make_circle</c> 的误差参数〕。</summary>
    internal const double BaseCircleErrorNm = 25;

    /// <summary>安全外扩的圆角弧容差 0.01 mm、简化容差 0.015 mm〔Lix TreeSupport3D.cpp〕。</summary>
    internal const long SafeOffsetArcToleranceNm = 10_000;
    internal const long SafeOffsetSimplifyNm = 15_000;

    /// <summary>原版的 SCALED_EPSILON（1e-4 mm）。</summary>
    internal const long EpsilonNm = 100;

    /// <summary>面积（nm²，规范集合：外环逆时针为正、孔为负）。</summary>
    internal static double Area(PolygonSet s) => s.Count == 0 ? 0 : (double)Infill.Exact.Area2(s) / 2.0;

    /// <summary>全部环的周长之和（nm）。</summary>
    internal static double Perimeter(PolygonSet s)
    {
        double sum = 0;
        for (int i = 0; i < s.Count; i++)
        {
            foreach (Point2[] r in s[i].Rings())
            {
                for (int k = 0; k < r.Length; k++)
                {
                    sum += Dist(r[k], r[k + 1 == r.Length ? 0 : k + 1]);
                }
            }
        }

        return sum;
    }

    internal static double Dist(Point2 a, Point2 b)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }

    internal static BoundingBox2 Box(PolygonSet s)
    {
        BoundingBox2 b = BoundingBox2.Empty;
        for (int i = 0; i < s.Count; i++)
        {
            foreach (Point2 p in s[i].Outer)
            {
                b = b.Include(p);
            }
        }

        return b;
    }

    /// <summary>同一区域实例的各多边形外轮廓包围盒与环数组（只缓存，不改判定）：成形与生长对同一缓存体积反复查点与线段，免得每次重算。</summary>
    private sealed class Prepared
    {
        internal readonly BoundingBox2[] Boxes;
        internal readonly Point2[][][] Rings;

        private EdgeGrid? _edges;

        internal Prepared(PolygonSet s)
        {
            Boxes = new BoundingBox2[s.Count];
            Rings = new Point2[s.Count][][];
            for (int i = 0; i < s.Count; i++)
            {
                Boxes[i] = BoundingBox2.Of(s[i].Outer);
                Rings[i] = s[i].Rings().ToArray();
            }
        }

        /// <summary>全部边的均匀格网（首次线段查询时建；并发时可能多建一次，取先发布的，内容相同）。</summary>
        internal EdgeGrid Edges
        {
            get
            {
                EdgeGrid? e = Volatile.Read(ref _edges);
                if (e is null)
                {
                    e = new EdgeGrid(Rings, Boxes);
                    e = Interlocked.CompareExchange(ref _edges, e, null) ?? e;
                }

                return e;
            }
        }
    }

    /// <summary>
    /// 边的均匀格网：每条边登记在其闭包围盒覆盖的格里。与线段有公共点的边，其包围盒必与线段包围盒相交，所以查线段包围盒覆盖的格就不会漏边；
    /// 只用于缩小候选，判定仍逐边用精确谓词，与逐边全扫的结论相同。
    /// </summary>
    internal sealed class EdgeGrid
    {
        private const int MaxCells = 1 << 18;

        /// <summary>格数取边数的 16 倍（点判定逐行扫边，格越细、每行的边越少；16 倍附近收益饱和，内存不变）。</summary>
        private const int CellsPerEdge = 16;

        private readonly Point2[] _a;
        private readonly Point2[] _b;
        private readonly int[] _poly;
        private readonly BoundingBox2[] _outer;

        /// <summary>登记数过多（极端几何）时不建格网，查询退回逐多边形全扫，结论相同。</summary>
        private readonly bool _scan;
        private readonly Point2[][][] _rings;
        private readonly long _x0, _y0, _cell;
        private readonly int _nx, _ny;
        private readonly int[] _start;
        private readonly int[] _ids;

        internal EdgeGrid(Point2[][][] rings, BoundingBox2[] outer)
        {
            _rings = rings;
            _outer = outer;
            var a = new List<Point2>();
            var b = new List<Point2>();
            var owner = new List<int>();
            long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
            for (int pi = 0; pi < rings.Length; pi++)
            {
                foreach (Point2[] r in rings[pi])
                {
                    for (int k = 0; k < r.Length; k++)
                    {
                        // 零长度边也登记（点判定时它可能是"点在边上"的唯一来源）；线段判定跳过它。
                        Point2 c = r[k], d = r[k + 1 == r.Length ? 0 : k + 1];
                        a.Add(c);
                        b.Add(d);
                        owner.Add(pi);
                        minX = Math.Min(minX, Math.Min(c.X, d.X));
                        minY = Math.Min(minY, Math.Min(c.Y, d.Y));
                        maxX = Math.Max(maxX, Math.Max(c.X, d.X));
                        maxY = Math.Max(maxY, Math.Max(c.Y, d.Y));
                    }
                }
            }

            _a = [.. a];
            _b = [.. b];
            _poly = [.. owner];
            if (_a.Length == 0)
            {
                _start = [0];
                _ids = [];
                _nx = _ny = 1;
                _cell = 1;
                return;
            }

            double w = Math.Max(1.0, (double)maxX - minX), h = Math.Max(1.0, (double)maxY - minY);
            int target = (int)Math.Clamp((long)_a.Length * CellsPerEdge, 1, MaxCells);
            double cell = Math.Max(1.0, Math.Ceiling(Math.Sqrt(w * h / target)));
            _cell = (long)cell;
            _x0 = minX;
            _y0 = minY;
            _nx = (int)Math.Min(MaxCells, ((maxX - minX) / _cell) + 1);
            _ny = (int)Math.Min(MaxCells / _nx, ((maxY - minY) / _cell) + 1);
            _ny = Math.Max(1, _ny);
            long total = 0;
            for (int e = 0; e < _a.Length; e++)
            {
                Range(_a[e], _b[e], out int i0, out int j0, out int i1, out int j1);
                total += (long)(i1 - i0 + 1) * (j1 - j0 + 1);
            }

            if (total > ((long)_a.Length * 4 * CellsPerEdge) + (1L << 22) || total > (1L << 28))
            {
                _scan = true;
                _start = [0];
                _ids = [];
                return;
            }

            var count = new int[(_nx * _ny) + 1];
            for (int e = 0; e < _a.Length; e++)
            {
                Range(_a[e], _b[e], out int i0, out int j0, out int i1, out int j1);
                for (int j = j0; j <= j1; j++)
                {
                    for (int i = i0; i <= i1; i++)
                    {
                        count[(j * _nx) + i + 1]++;
                    }
                }
            }

            for (int c = 1; c < count.Length; c++)
            {
                count[c] += count[c - 1];
            }

            _start = (int[])count.Clone();
            _ids = new int[count[^1]];
            for (int e = 0; e < _a.Length; e++)
            {
                Range(_a[e], _b[e], out int i0, out int j0, out int i1, out int j1);
                for (int j = j0; j <= j1; j++)
                {
                    for (int i = i0; i <= i1; i++)
                    {
                        _ids[count[(j * _nx) + i]++] = e;
                    }
                }
            }
        }

        private static bool Outside(BoundingBox2 b, Point2 p) => p.X < b.Min.X || p.X > b.Max.X || p.Y < b.Min.Y || p.Y > b.Max.Y;

        private int Col(long x) => (int)Math.Clamp((x - _x0) / _cell, 0, _nx - 1);

        private int Row(long y) => (int)Math.Clamp((y - _y0) / _cell, 0, _ny - 1);

        private void Range(Point2 p, Point2 q, out int i0, out int j0, out int i1, out int j1)
        {
            i0 = Col(Math.Min(p.X, q.X));
            i1 = Col(Math.Max(p.X, q.X));
            j0 = Row(Math.Min(p.Y, q.Y));
            j1 = Row(Math.Max(p.Y, q.Y));
        }

        internal bool ContainsPoint(Point2 p)
        {
            if (_a.Length == 0)
            {
                return false;
            }

            if (_scan)
            {
                for (int i = 0; i < _rings.Length; i++)
                {
                    if (Outside(_outer[i], p) is false && Predicates.PointInRings(p, _rings[i], FillRule.NonZero) != Containment.Outside)
                    {
                        return true;
                    }
                }

                return false;
            }

            int row = Row(p.Y);
            int c0 = Col(p.X);
            // 逐多边形卷绕数：多数查询只跨过很少几个多边形，先放栈上的小表，超出才落到列表（不分配，避免热路径上的 GC 停顿）。
            Span<int> polyIds = stackalloc int[16];
            Span<int> polyW = stackalloc int[16];
            int used = 0;
            List<(int Poly, int W)>? acc = null;
            // 射线朝格数少的一侧：向右数"跨在点右侧"的边（向上 o > 0 记 +1、向下 o < 0 记 −1），向左数"跨在点左侧"的边（向下 o > 0 记 +1、向上 o < 0 记 −1）。
            // 每个闭环在整条水平线上向上、向下的跨越数相等（同一半开区间口径），所以两侧算得的卷绕数相同；落在边上的判定两侧一样。
            bool right = (_nx - 1 - c0) <= c0;
            int step = right ? 1 : -1;
            int end = right ? _nx : -1;
            for (int i = c0; i != end; i += step)
            {
                int c = (row * _nx) + i;
                for (int t = _start[c]; t < _start[c + 1]; t++)
                {
                    int e = _ids[t];
                    Point2 a = _a[e], b = _b[e];
                    if ((right ? Math.Max(a.X, b.X) < p.X : Math.Min(a.X, b.X) > p.X) || Math.Min(a.Y, b.Y) > p.Y || Math.Max(a.Y, b.Y) < p.Y)
                    {
                        continue;
                    }

                    if ((right ? Math.Max(Col(Math.Min(a.X, b.X)), c0) : Math.Min(Col(Math.Max(a.X, b.X)), c0)) != i)
                    {
                        continue; // 已在前面的格计过（每条边只在它与查询范围的第一个公共格计一次）
                    }

                    if (Outside(_outer[_poly[e]], p))
                    {
                        continue; // 点在该多边形外轮廓包围盒外时整个多边形不计
                    }

                    int o = Predicates.Orient(a, b, p);
                    if (o == 0 && p.X >= Math.Min(a.X, b.X) && p.X <= Math.Max(a.X, b.X))
                    {
                        return true; // 落在边上（Y 已在包围盒内）
                    }

                    int w = right
                        ? (a.Y <= p.Y ? (b.Y > p.Y && o > 0 ? 1 : 0) : (b.Y <= p.Y && o < 0 ? -1 : 0))
                        : (a.Y <= p.Y ? (b.Y > p.Y && o < 0 ? -1 : 0) : (b.Y <= p.Y && o > 0 ? 1 : 0));
                    if (w != 0)
                    {
                        int pid = _poly[e];
                        int k = -1;
                        for (int t2 = 0; t2 < used; t2++)
                        {
                            if (polyIds[t2] == pid)
                            {
                                k = t2;
                                break;
                            }
                        }

                        if (k >= 0)
                        {
                            polyW[k] += w;
                        }
                        else if (used < polyIds.Length)
                        {
                            polyIds[used] = pid;
                            polyW[used] = w;
                            used++;
                        }
                        else
                        {
                            acc ??= [];
                            int ka = -1;
                            for (int t2 = 0; t2 < acc.Count; t2++)
                            {
                                if (acc[t2].Poly == pid)
                                {
                                    ka = t2;
                                    break;
                                }
                            }

                            if (ka < 0)
                            {
                                acc.Add((pid, w));
                            }
                            else
                            {
                                acc[ka] = (pid, acc[ka].W + w);
                            }
                        }
                    }
                }
            }

            for (int t2 = 0; t2 < used; t2++)
            {
                if (polyW[t2] != 0)
                {
                    return true;
                }
            }

            if (acc is not null)
            {
                foreach ((int _, int w) in acc)
                {
                    if (w != 0)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        internal bool AnyTouch(Point2 p, Point2 q)
        {
            if (_a.Length == 0)
            {
                return false;
            }

            long minX = Math.Min(p.X, q.X), maxX = Math.Max(p.X, q.X), minY = Math.Min(p.Y, q.Y), maxY = Math.Max(p.Y, q.Y);
            if (_scan)
            {
                for (int i = 0; i < _rings.Length; i++)
                {
                    BoundingBox2 box = _outer[i];
                    if (box.Max.X < minX || box.Min.X > maxX || box.Max.Y < minY || box.Min.Y > maxY)
                    {
                        continue;
                    }

                    foreach (Point2[] r in _rings[i])
                    {
                        for (int k = 0; k < r.Length; k++)
                        {
                            Point2 c = r[k], d = r[k + 1 == r.Length ? 0 : k + 1];
                            if (c != d && Predicates.ClassifySegments(p, q, c, d) != SegmentRelation.Disjoint)
                            {
                                return true;
                            }
                        }
                    }
                }

                return false;
            }

            // 列号、行号对坐标单调（越界夹到边上的格），两包围盒相交则其格范围必相交，不会漏边。
            Range(p, q, out int i0, out int j0, out int i1, out int j1);
            for (int j = j0; j <= j1; j++)
            {
                for (int i = i0; i <= i1; i++)
                {
                    int c = (j * _nx) + i;
                    for (int t = _start[c]; t < _start[c + 1]; t++)
                    {
                        int e = _ids[t];
                        Point2 c0 = _a[e], d0 = _b[e];
                        if (c0 == d0)
                        {
                            continue;
                        }

                        if (Math.Max(c0.X, d0.X) < minX || Math.Min(c0.X, d0.X) > maxX || Math.Max(c0.Y, d0.Y) < minY || Math.Min(c0.Y, d0.Y) > maxY)
                        {
                            continue;
                        }

                        BoundingBox2 ob = _outer[_poly[e]];
                        if (ob.Max.X < minX || ob.Min.X > maxX || ob.Max.Y < minY || ob.Min.Y > maxY)
                        {
                            continue; // 外轮廓包围盒与线段包围盒不相交的多边形不查
                        }

                        if (Predicates.ClassifySegments(p, q, c0, d0) != SegmentRelation.Disjoint)
                        {
                            return true;
                        }
                    }
                }
            }

            return false;
        }
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<PolygonSet, Prepared> s_prepared = new();

    private static Prepared Prepare(PolygonSet s) => s_prepared.GetValue(s, static x => new Prepared(x));

    /// <summary>点在区域内（落在边界上也算在内：用于禁区与碰撞时偏严）。</summary>
    /// <remarks>
    /// 逐多边形按 NonZero 判（同 <see cref="Predicates.PointInRings"/> 的卷绕数口径，半开区间 [ymin, ymax)）：只有包围盒跨过点所在水平线、且右端不在点左侧的边
    /// 才可能贡献卷绕数或让点落在边上，这些边都在点所在行、点所在列及其右侧的格里；每条边只在它与查询范围的第一个公共格计一次。
    /// </remarks>
    internal static bool Contains(PolygonSet s, Point2 p)
    {
        if (s.Count == 0)
        {
            return false;
        }

        return Prepare(s).Edges.ContainsPoint(p);
    }

    /// <summary>
    /// 区域内离 <paramref name="from"/> 最近的点：在区域内（含边界）即原点，否则移到边界上，照原版 <c>move_inside_if_outside</c> / <c>move_inside</c>（distance = 0）
    /// 〔Lix TreeSupport3D.cpp〕：逐环从（末点 → 首点）一段起依次看各段；投影落在段内时取投影点，坐标向零截断；只有投影越过上一段末端、又落在本段起点之前时
    /// 才取顶点；距离按整数平方比较，取第一个严格更近者。区域为空时返回原点。
    /// </summary>
    internal static Point2 NearestInside(PolygonSet s, Point2 from)
    {
        if (s.Count == 0 || Contains(s, from))
        {
            return from;
        }

        double best = double.MaxValue;
        Point2 result = from;
        for (int i = 0; i < s.Count; i++)
        {
            foreach (Point2[] poly in s[i].Rings())
            {
                int n = poly.Length;
                if (n < 2)
                {
                    continue;
                }

                Point2 p0 = poly[n - 2]; // 只用于首段的"越过上一段"判定
                Point2 p1 = poly[n - 1];
                bool beyondPrev = Dot(p1.X - p0.X, p1.Y - p0.Y, from.X - p0.X, from.Y - p0.Y) >= Dot(p1.X - p0.X, p1.Y - p0.Y, p1.X - p0.X, p1.Y - p0.Y);
                foreach (Point2 p2 in poly)
                {
                    long abx = p2.X - p1.X, aby = p2.Y - p1.Y;
                    long ab2 = Dot(abx, aby, abx, aby);
                    if (ab2 <= 0)
                    {
                        p1 = p2; // 重合的相邻点只跳过一个
                        continue;
                    }

                    long dot = Dot(abx, aby, from.X - p1.X, from.Y - p1.Y);
                    if (dot <= 0)
                    {
                        if (beyondPrev)
                        {
                            // 形如 "> ."：取顶点 p1
                            beyondPrev = false;
                            long d2 = Dot(p1.X - from.X, p1.Y - from.Y, p1.X - from.X, p1.Y - from.Y);
                            if (d2 < best)
                            {
                                best = d2;
                                result = p1;
                            }
                        }
                        else
                        {
                            p1 = p2;
                            continue;
                        }
                    }
                    else if (dot >= ab2)
                    {
                        beyondPrev = true;
                        p1 = p2;
                        continue;
                    }
                    else
                    {
                        beyondPrev = false;
                        double t = (double)dot / ab2;
                        var x = new Point2(p1.X + (long)(abx * t), p1.Y + (long)(aby * t)); // Eigen cast<coord_t>：向零截断
                        long d2 = Dot(from.X - x.X, from.Y - x.Y, from.X - x.X, from.Y - x.Y);
                        if (d2 < best)
                        {
                            best = d2;
                            result = x;
                        }
                    }

                    p1 = p2;
                }
            }
        }

        return best < long.MaxValue ? result : from; // 原版末尾 bestDist2 < maxDist2（maxDist2 = int64 上限）
    }

    // 与原版同为 int64 乘积（坐标在床面范围内不会溢出）。
    private static long Dot(long ax, long ay, long bx, long by) => (ax * bx) + (ay * by);

    /// <summary>线段 [a, b] 与区域相交（端点在区域内或与任一边相交 / 相接；偏严）。</summary>
    internal static bool SegmentHits(PolygonSet s, Point2 a, Point2 b)
    {
        if (Contains(s, a) || Contains(s, b))
        {
            return true;
        }

        if (a == b)
        {
            return false;
        }

        return s.Count > 0 && Prepare(s).Edges.AnyTouch(a, b);
    }

    /// <summary>
    /// 原点为心、半径 <paramref name="r"/> 的内接正多边形：段数按弦高误差 <paramref name="error"/> 取 ⌈π / acos(1 − e/r)⌉，第一个顶点在 +X 轴，
    /// 顶点坐标向零截断〔Lix Polygon.cpp make_circle 的行为〕。
    /// </summary>
    internal static Point2[] LixCircle(double r, double error)
    {
        int n = (int)Math.Ceiling(2 * Math.PI / (2 * Math.Acos(1 - (error / r))));
        var ring = new Point2[n];
        double step = 2 * Math.PI / n;
        for (int i = 0; i < n; i++)
        {
            double a = step * i;
            ring[i] = new Point2((long)(Math.Cos(a) * r), (long)(Math.Sin(a) * r));
        }

        return ring;
    }

    internal static Point2[] ScaleTranslate(Point2[] ring, long factor, Point2 c)
    {
        var o = new Point2[ring.Length];
        for (int i = 0; i < ring.Length; i++)
        {
            o[i] = new Point2((ring[i].X * factor) + c.X, (ring[i].Y * factor) + c.Y);
        }

        return o;
    }

    internal static Point2[] Circle(Point2 c, long r)
    {
        var ring = new Point2[CircleSegments];
        for (int i = 0; i < ring.Length; i++)
        {
            double a = 2 * Math.PI * i / CircleSegments;
            ring[i] = new Point2(c.X + RoundNm(r * Math.Cos(a)), c.Y + RoundNm(r * Math.Sin(a)));
        }

        return ring;
    }

    /// <summary>
    /// 求并；输入非空而结果为空（极细的区域被求并吃掉）时，把两组输入的各环当开折线（首点接到末尾）平头外扩 2 µm（斜接、斜接限 1.2）再求并，
    /// 保证非空输入得到非空结果〔Lix TreeSupport3D.cpp safe_union 的行为〕。现有内核下按闭合区域外扩（旧写法）。
    /// </summary>
    internal static PolygonSet SafeUnion(SupportGeo g, PolygonSet a, PolygonSet? b = null)
    {
        // 原版只给一组时同样过库求并（union_(first, {})）；现有内核下一组时原样返回（旧写法）。
        PolygonSet u = b is null && !g.IsClipper1 ? a : g.Union(b is null ? [a] : [a, b]);
        if (u.Count > 0 || (a.Count == 0 && (b is null || b.Count == 0)))
        {
            return u;
        }

        var parts = new List<PolygonSet>();
        foreach (PolygonSet s in b is null ? new[] { a } : new[] { a, b })
        {
            if (s.Count > 0)
            {
                parts.Add(g.OffsetRingsAsLines(s, 2_000, JoinKind.Miter, 1.2));
            }
        }

        return g.Union(parts);
    }

    /// <summary>
    /// 安全外扩（行为同原版 `safe_offset_inc`〔Lix TreeSupport3D.cpp〕）：分步外扩、每步减去 <paramref name="collision"/>，使区域不会一步越过障碍。
    /// <paramref name="lastStepWithoutCheck"/> 为 0 时最后再减一次障碍；否则剩余量一步外扩、不减（由调用方随后减碰撞）。
    /// <paramref name="minSteps"/> &gt; 1 时步数不少于该值。圆角，弧容差 0.01 mm；每 10 步中第 8 步与最后按 0.015 mm 简化。
    /// </summary>
    internal static PolygonSet SafeOffsetInc(SupportGeo g, PolygonSet me, long distance, PolygonSet collision, long safeStep, long lastStepWithoutCheck, int minSteps)
    {
        bool finalDifference = lastStepWithoutCheck == 0;
        PolygonSet ret = SafeUnion(g, me);

        // 障碍按初始区域的包围盒外扩"总外扩量 + 100 nm"预裁一次，各步共用〔Lix TreeSupport3D.cpp〕：各步结果都在这一范围内。
        collision = SupportGeo.Trim(collision, ret, Math.Max(0, distance) + SupportGeo.TrimMarginNm);
        // 外扩量为 0 时照原版：要最后求差则求差，否则求并（过库规范化）。负外扩量与无效步长原版无对应处理（步长为 0 会除零），本引擎同样直接返回。
        if (distance <= 0 || safeStep <= 0 || lastStepWithoutCheck < 0)
        {
            return finalDifference ? g.Difference(ret, collision) : g.Union([ret]);
        }

        long step = safeStep;
        long steps = distance > lastStepWithoutCheck ? (distance - lastStepWithoutCheck) / step : 0;
        if (distance - (steps * step) > lastStepWithoutCheck)
        {
            if ((steps + 1) * step <= distance)
            {
                steps++;
            }
            else
            {
                finalDifference = true;
            }
        }

        int extra = distance < lastStepWithoutCheck || distance % step != 0 ? 1 : 0;
        if (minSteps > 1 && steps + extra < minSteps)
        {
            step = distance / minSteps;
            if (step >= safeStep)
            {
                step = safeStep;
                steps = minSteps;
            }
            else
            {
                steps = step > 0 ? distance / step : 0;
            }
        }

        for (long i = 0; i < steps; i++)
        {
            ret = g.Difference(g.Offset(ret, step, JoinKind.Round, 3.0, SafeOffsetArcToleranceNm), collision);
            if (i % 10 == 7)
            {
                ret = g.Simplify(ret, SafeOffsetSimplifyNm);
            }
        }

        long rest = distance - (steps * step);
        if (rest > EpsilonNm)
        {
            ret = g.Offset(ret, rest, JoinKind.Round, 3.0, SafeOffsetArcToleranceNm);
        }

        ret = g.Simplify(ret, SafeOffsetSimplifyNm);
        return g.Union([finalDifference ? g.Difference(ret, collision) : ret]); // 原版末尾总求并一次
    }

    /// <summary>
    /// 区域内的平行线（尖端采样用）：方向角 <paramref name="angleDeg"/>、线距 <paramref name="spacing"/>，线位对齐到旋转坐标系中线距的整数倍
    /// （与区域位置无关，确定；<paramref name="origin"/> 为旋转系原点，缺省为 (0, 0)），裁到区域内。原版用支撑基体 / 界面的填充器生成并连接相邻线〔Lix TreeSupport3D.cpp〕，
    /// 本引擎只取平行线段、不连接（几何差异）。
    /// </summary>
    internal static List<Point2[]> ParallelLines(SupportGeo g, PolygonSet area, double angleDeg, long spacing, RegionOptions ro, Point2 origin = default)
    {
        var result = new List<Point2[]>();
        if (area.Count == 0 || spacing <= 0)
        {
            return result;
        }

        double a = angleDeg * Math.PI / 180.0;
        double cos = Math.Cos(a), sin = Math.Sin(a);
        double minU = double.MaxValue, maxU = double.MinValue, minV = double.MaxValue, maxV = double.MinValue;
        for (int i = 0; i < area.Count; i++)
        {
            foreach (Point2 p in area[i].Outer)
            {
                // 旋转 −θ：u 沿线方向、v 垂直于线。
                double x = p.X - (double)origin.X, y = p.Y - (double)origin.Y;
                double u = (x * cos) + (y * sin);
                double v = (-x * sin) + (y * cos);
                minU = Math.Min(minU, u);
                maxU = Math.Max(maxU, u);
                minV = Math.Min(minV, v);
                maxV = Math.Max(maxV, v);
            }
        }

        var lines = new List<Point2[]>();
        long k0 = (long)Math.Ceiling(minV / spacing), k1 = (long)Math.Floor(maxV / spacing);
        for (long k = k0; k <= k1; k++)
        {
            double v = (double)k * spacing;
            double u0 = minU - 1000, u1 = maxU + 1000;
            var p0 = new Point2(RoundNm((u0 * cos) - (v * sin)) + origin.X, RoundNm((u0 * sin) + (v * cos)) + origin.Y);
            var p1 = new Point2(RoundNm((u1 * cos) - (v * sin)) + origin.X, RoundNm((u1 * sin) + (v * cos)) + origin.Y);
            if (p0 != p1)
            {
                lines.Add([p0, p1]);
            }
        }

        if (lines.Count == 0)
        {
            return result;
        }

        PolylineSet clipped = RegionOps.ClipPolylines(PolylineInput.FromLines(lines), RingInput.FromSet(area), FillRule.NonZero, ClipKeep.Inside, ro);
        for (int i = 0; i < clipped.Count; i++)
        {
            result.Add(clipped[i].ToArray());
        }

        _ = g;
        return result;
    }

    /// <summary>
    /// 沿折线按最大间距取点（行为同原版 <c>ensure_maximum_distance_polyline</c> 与 <c>polyline_sample_next_point_at_distance</c>〔Lix TreeSupport3D.cpp〕，自写）：
    /// <list type="number">
    /// <item>折线（闭合时含回到起点的一段）总长小于 2 倍间距且只要 1 点时，取从末端截去一半长度后的末点（原版 clip_end，逐段截、坐标截断取整）。</item>
    /// <item>闭合折线以相距最远的一对顶点之一为起点（逐对比较，平方距离截断为整数后比较，先到者胜），另一个为必取终点；开折线终点为末点。</item>
    /// <item>先取起点；只要 1 点时起终点相距大于间距才取终点，否则必取。之后从当前点起，沿折线找到第一个与当前点直线距离恰为步距的点（圆与线段的交点，
    /// 坐标截断取整；极短段取中点）：与已取各点都不近于间距则取，步距复原；否则以它为当前点，步距 = max(间距 − 最近距离, 0.1 mm) 继续。</item>
    /// <item>点数不足 <paramref name="minPoints"/> 时间距 × 0.9 重取，直到间距小于 0.1 mm。</item>
    /// </list>
    /// 点按取到的先后输出（起点、终点、其余），与原版同序：其后的分类、拆线、插入与近点去重都按这个次序。
    /// </summary>
    internal static List<Point2> SampleAlong(Point2[] line, bool closed, double distance, int minPoints)
    {
        var pts = new List<Point2>();
        if (line.Length == 0)
        {
            return pts;
        }

        Point2[] path = line;
        if (closed && line.Length >= 2 && line[0] != line[^1])
        {
            path = new Point2[line.Length + 1];
            line.CopyTo(path, 0);
            path[^1] = line[0];
        }

        double len = 0;
        for (int i = 1; i < path.Length; i++)
        {
            len += Dist(path[i - 1], path[i]);
        }

        if (len < 2 * distance && minPoints <= 1)
        {
            pts.Add(ClipEndPoint(path, len / 2));
            return pts;
        }

        int endIndex = path.Length - 1;
        if (path.Length >= 2 && path[0] == path[^1])
        {
            int n = path.Length - 1;
            int start = 0, end = 0;
            long best = 0;
            for (int i = 0; i < n; i++)
            {
                for (int j = 0; j < n; j++)
                {
                    double dx = path[i].X - (double)path[j].X, dy = path[i].Y - (double)path[j].Y;
                    double d2 = (dx * dx) + (dy * dy);
                    if (d2 > best)
                    {
                        start = i;
                        end = j;
                        best = (long)d2;
                    }
                }
            }

            var rotated = new Point2[path.Length];
            for (int i = 0; i < n; i++)
            {
                rotated[i] = path[(start + i) % n];
            }

            rotated[n] = rotated[0];
            path = rotated;
            endIndex = (n + end - start) % n;
        }

        double current = Math.Max(distance, 100_000);
        while (pts.Count < minPoints && current >= 100_000)
        {
            pts.Clear();
            Point2 at = path[0];
            pts.Add(path[0]);
            if (minPoints > 1 || Dist(path[0], path[endIndex]) > current)
            {
                pts.Add(path[endIndex]);
            }

            int index = 0;
            double step = current;
            while (NextAtDistance(path, at, index, step) is (Point2 q, int qi))
            {
                double nearest = double.MaxValue;
                foreach (Point2 p in pts)
                {
                    nearest = Math.Min(nearest, Dist(p, q));
                }

                if (nearest >= current)
                {
                    pts.Add(q);
                    at = q;
                    index = qi;
                    step = current;
                }
                else
                {
                    if (at == q)
                    {
                        if (step > 2 * current)
                        {
                            break;
                        }

                        step += current;
                        continue;
                    }

                    step = Math.Max(current - nearest, 100_000);
                    at = q;
                    index = qi;
                }
            }

            current *= 0.9;
        }

        return pts;
    }

    /// <summary>
    /// 从段 (<paramref name="from"/>, <paramref name="from"/> + 1) 起，沿折线找第一个与 <paramref name="center"/> 直线距离为 <paramref name="dist"/> 的点：
    /// 段终点落在圆外（整数平方距离 ≥ 截断的 dist²）时，取圆与该段直线在终点一侧的交点（坐标截断取整）；长不足 0.01 mm 的段取中点（与圆心距离差小于 0.01 mm 才取）。
    /// 返回点与其所在段的起点下标；找不到为 null。
    /// </summary>
    private static (Point2 P, int Index)? NextAtDistance(Point2[] path, Point2 center, int from, double dist)
    {
        double dist2 = dist * dist;
        long dist2i = (long)dist2;
        const double Eps = 10_000;
        const double ScaledEpsilonNm = 100;
        for (int i = from + 1; i < path.Length; i++)
        {
            Point2 p1 = path[i];
            long ex = p1.X - center.X, ey = p1.Y - center.Y;
            if ((ex * ex) + (ey * ey) < dist2i)
            {
                continue;
            }

            Point2 p0 = path[i - 1];
            double vx = p1.X - (double)p0.X, vy = p1.Y - (double)p0.Y;
            double l2v = (vx * vx) + (vy * vy);
            if (l2v < Eps * Eps)
            {
                var c = new Point2((p0.X + p1.X) / 2, (p0.Y + p1.Y) / 2);
                if (Math.Abs(Dist(center, c) - dist) < Eps)
                {
                    return (c, i - 1);
                }

                continue;
            }

            double px = center.X - (double)p0.X, py = center.Y - (double)p0.Y;
            double t = ((px * vx) + (py * vy)) / l2v;
            double fx = vx * t, fy = vy * t;
            double xx = px - fx, xy = py - fy;
            double l2Intersection = dist2 - ((xx * xx) + (xy * xy));
            if (l2Intersection > -ScaledEpsilonNm)
            {
                l2Intersection = Math.Max(l2Intersection, 0);
                double rx = vx - fx, ry = vy - fy;
                if ((rx * rx) + (ry * ry) >= l2Intersection)
                {
                    double k = Math.Sqrt(l2Intersection / l2v);
                    return (new Point2(p0.X + (long)(fx + (vx * k)), p0.Y + (long)(fy + (vy * k))), i - 1);
                }
            }
        }

        return null;
    }

    /// <summary>从末端截去 <paramref name="distance"/> 后的末点（原版 Polyline::clip_end：逐段弹出，越过时在该段内插值，坐标截断取整）。</summary>
    private static Point2 ClipEndPoint(Point2[] path, double distance)
    {
        int last = path.Length - 1;
        Point2 end = path[last];
        while (distance > 0)
        {
            if (last == 0)
            {
                return path[0];
            }

            Point2 prev = path[last - 1];
            double vx = prev.X - (double)end.X, vy = prev.Y - (double)end.Y;
            double lsqr = (vx * vx) + (vy * vy);
            if (lsqr > distance * distance)
            {
                double k = distance / Math.Sqrt(lsqr);
                return new Point2((long)(end.X + (vx * k)), (long)(end.Y + (vy * k)));
            }

            distance -= Math.Sqrt(lsqr);
            last--;
            end = path[last];
        }

        return end;
    }

    /// <summary>nm 取整（半向上）。</summary>
    internal static long RoundNm(double v) => (long)Math.Floor(v + 0.5);
}
