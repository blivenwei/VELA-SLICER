using System;
using System.Collections.Generic;
using System.Numerics;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Region.Clipper;
using C1 = SlicerNet.Core.Geo.Region.Clipper.Clipper1;

namespace SlicerNet.Core.Arrange.Nest;

/// <summary>
/// libnest2d 的 <c>_Box&lt;Point&gt;</c>。坐标为整数 nm，计算类型照原版 TCompute&lt;int64&gt; = int64（乘积按 int64 回绕）。
/// <see cref="Defined"/> 照原版：只有"两点构造"置真；boost 的 envelope 与缺省构造得到的盒为假。
/// </summary>
internal struct NBox
{
    internal long MinX;
    internal long MinY;
    internal long MaxX;
    internal long MaxY;
    internal bool Defined;

    internal NBox(long minX, long minY, long maxX, long maxY, bool defined)
    {
        MinX = minX;
        MinY = minY;
        MaxX = maxX;
        MaxY = maxY;
        Defined = defined;
    }

    /// <summary>两点构造（<c>_Box(p, pp)</c>，置 defined）。</summary>
    internal static NBox Of(Point2 min, Point2 max) => new(min.X, min.Y, max.X, max.Y, true);

    internal readonly Point2 Min => new(MinX, MinY);

    internal readonly Point2 Max => new(MaxX, MaxY);

    internal readonly long Width => unchecked(MaxX - MinX);

    internal readonly long Height => unchecked(MaxY - MinY);

    /// <summary>中心：各分量 min/2 + max/2（整数除法向零截断）。</summary>
    internal readonly Point2 Center => new(MinX / 2 + MaxX / 2, MinY / 2 + MaxY / 2);

    /// <summary><c>area()</c> 缺省单位 TCompute = int64（回绕乘法）。</summary>
    internal readonly long Area => unchecked(Width * Height);

    internal readonly double AreaD => (double)Width * Height;

    /// <summary>任一未定义时返回另一个。</summary>
    internal static NBox Merge(in NBox bb1, in NBox bb2)
    {
        if (!bb1.Defined)
        {
            return bb2;
        }

        if (!bb2.Defined)
        {
            return bb1;
        }

        return new NBox(Math.Min(bb1.MinX, bb2.MinX), Math.Min(bb1.MinY, bb2.MinY), Math.Max(bb1.MaxX, bb2.MaxX), Math.Max(bb1.MaxY, bb2.MaxY), true);
    }

    internal readonly NBox Intersection(in NBox other)
    {
        var inter = new NBox(Math.Max(MinX, other.MinX), Math.Max(MinY, other.MinY), Math.Min(MaxX, other.MaxX), Math.Min(MaxY, other.MaxY), true);
        if (inter.MaxY < inter.MinY || inter.MaxX < inter.MinX)
        {
            inter.MaxX = inter.MinX;
            inter.MaxY = inter.MinY;
            inter.Defined = false;
        }

        return inter;
    }

    /// <summary>缺省构造后写角点，defined 为假。</summary>
    internal static NBox Infinite(Point2 center)
    {
        long mx = (long)(unchecked(long.MinValue + 2 * center.X) / 4.01);
        long my = (long)(unchecked(long.MinValue + 2 * center.Y) / 4.01);
        return new NBox(unchecked(center.X + mx), unchecked(center.Y + my), unchecked(center.X - mx), unchecked(center.Y - my), false);
    }
}

internal readonly record struct NCircle(Point2 Center, double Radius)
{
    internal double Area => NestGeo.TwoPi * Radius * Radius;

    internal NBox BoundingBox => new((long)(Center.X - Radius), (long)(Center.Y - Radius), (long)(Center.X + Radius), (long)(Center.Y + Radius), true);
}

/// <summary>带孔多边形（原版 <c>Slic3r::ExPolygon</c>，开环，点不重复首点）。实例不可变：一切变换都产生新数组。</summary>
internal sealed class NShape
{
    internal static readonly NShape Empty = new([], []);

    internal readonly Point2[] Contour;
    internal readonly Point2[][] Holes;

    internal NShape(Point2[] contour, Point2[][] holes)
    {
        Contour = contour;
        Holes = holes;
    }

    internal NShape(Point2[] contour)
        : this(contour, [])
    {
    }
}

/// <summary>
/// 排样用的几何函数（libnest2d shapelike / pointlike、libslic3r 后端与 boost 适配中实际用到的部分）。
/// 布尔与偏置走 Clipper1 兼容通道，点在多边形内判定按 boost 的闭 / 开语义以整数精确计算。
/// </summary>
internal static class NestGeo
{
    internal const double Pi = 3.141592653589793238463;

    internal const double TwoPi = 2 * Pi;

    private const double DefaultMiterLimit = 3.0;

    private const double ShortestEdgeFactor = 0.005;

    internal static Point2 Add(Point2 a, Point2 b) => new(unchecked(a.X + b.X), unchecked(a.Y + b.Y));

    internal static Point2 Sub(Point2 a, Point2 b) => new(unchecked(a.X - b.X), unchecked(a.Y - b.Y));

    internal static long RoundAway(double v)
    {
        double t = Math.Truncate(v);
        double f = v - t;
        if (f >= 0.5)
        {
            t += 1;
        }
        else if (f <= -0.5)
        {
            t -= 1;
        }

        return (long)t;
    }

    /// <summary><c>pointlike::distance</c>：双精度欧氏距离。</summary>
    internal static double Distance(Point2 a, Point2 b)
    {
        double dx = (double)b.X - a.X;
        double dy = (double)b.Y - a.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    internal static double PathArea(ReadOnlySpan<Point2> poly)
    {
        if (poly.Length < 3)
        {
            return 0.0;
        }

        double a = 0;
        int j = poly.Length - 1;
        for (int i = 0; i < poly.Length; i++)
        {
            double xj = poly[j].X;
            double yj = poly[j].Y;
            double xi = poly[i].X;
            double yi = poly[i].Y;
            a += (xj + xi) * (yj - yi);
            j = i;
        }

        a /= 2;
        return -a;
    }

    /// <summary><c>sl::area(ExPolygon)</c>：外轮廓面积加各孔面积（孔顺时针为负）。</summary>
    internal static double ShapeArea(NShape sh)
    {
        double a = PathArea(sh.Contour);
        foreach (Point2[] h in sh.Holes)
        {
            a += PathArea(h);
        }

        return a;
    }

    /// <summary>boost envelope：结果 defined 为假；空环得到"反盒"（min 取最大值、max 取最小值），与 boost assign_inverse 相同。</summary>
    internal static NBox Envelope(ReadOnlySpan<Point2> ring)
    {
        var b = new NBox(long.MaxValue, long.MaxValue, long.MinValue, long.MinValue, false);
        foreach (Point2 p in ring)
        {
            if (p.X < b.MinX)
            {
                b.MinX = p.X;
            }

            if (p.Y < b.MinY)
            {
                b.MinY = p.Y;
            }

            if (p.X > b.MaxX)
            {
                b.MaxX = p.X;
            }

            if (p.Y > b.MaxY)
            {
                b.MaxY = p.Y;
            }
        }

        return b;
    }

    /// <summary>boost envelope of multi_polygon（各外轮廓）。</summary>
    internal static NBox Envelope(IReadOnlyList<NShape> shapes)
    {
        var b = new NBox(long.MaxValue, long.MaxValue, long.MinValue, long.MinValue, false);
        foreach (NShape s in shapes)
        {
            NBox e = Envelope(s.Contour);
            b.MinX = Math.Min(b.MinX, e.MinX);
            b.MinY = Math.Min(b.MinY, e.MinY);
            b.MaxX = Math.Max(b.MaxX, e.MaxX);
            b.MaxY = Math.Max(b.MaxY, e.MaxY);
        }

        return b;
    }

    /// <summary>libnest2d 自带的单调链凸包（逆时针输出）：点数 ≤ 3 时返回空（原版如此）；首末点相同视为闭合，输出也闭合。</summary>
    internal static Point2[] ConvexHullPath(List<Point2> input)
    {
        int edges = input.Count;
        if (edges <= 3)
        {
            return [];
        }

        bool closed = false;
        var pts = new List<Point2>(input);
        Point2 fpt = pts[0];
        Point2 lpt = pts[^1];
        if (fpt.X == lpt.X && fpt.Y == lpt.Y)
        {
            closed = true;
            pts.RemoveAt(pts.Count - 1);
        }

        Collections.StableSort.Sort(pts, Comparer<Point2>.Create(static (v1, v2) => v1.X == v2.X ? v1.Y.CompareTo(v2.Y) : v1.X.CompareTo(v2.X)));

        var u = new List<Point2>(1 + edges / 2);
        var l = new List<Point2>(1 + edges / 2);
        foreach (Point2 ik in pts)
        {
            while (u.Count > 1 && Dir(u[^2], u[^1], ik) <= 0)
            {
                u.RemoveAt(u.Count - 1);
            }

            while (l.Count > 1 && Dir(l[^2], l[^1], ik) >= 0)
            {
                l.RemoveAt(l.Count - 1);
            }

            u.Add(ik);
            l.Add(ik);
        }

        // Slic3r::Polygon 声明为逆时针：先 L 正向（去末点），再 U 反向（去首点）。
        var ret = new List<Point2>(u.Count + l.Count);
        for (int i = 0; i < l.Count - 1; i++)
        {
            ret.Add(l[i]);
        }

        for (int i = u.Count - 1; i > 0; i--)
        {
            ret.Add(u[i]);
        }

        if (closed)
        {
            ret.Add(u[0]);
        }

        return [.. ret];

        static long Dir(Point2 p, Point2 q, Point2 r) =>
            unchecked(((q.Y - p.Y) * (r.X - p.X)) - ((q.X - p.X) * (r.Y - p.Y)));
    }

    internal static NShape ConvexHull(IReadOnlyList<NShape> shapes)
    {
        int n = 0;
        foreach (NShape s in shapes)
        {
            n += s.Contour.Length;
        }

        var cntr = new List<Point2>(n);
        foreach (NShape s in shapes)
        {
            cntr.AddRange(s.Contour);
        }

        return new NShape(ConvexHullPath(cntr));
    }

    /// <summary><c>ExPolygon::rotate(angle)</c>：cos/sin 各取一次，每点 round(c·x − s·y)、round(c·y + s·x)。</summary>
    internal static NShape Rotate(NShape sh, double angle)
    {
        double c = Math.Cos(angle);
        double s = Math.Sin(angle);
        var holes = new Point2[sh.Holes.Length][];
        for (int h = 0; h < holes.Length; h++)
        {
            holes[h] = RotateRing(sh.Holes[h], c, s);
        }

        return new NShape(RotateRing(sh.Contour, c, s), holes);
    }

    private static Point2[] RotateRing(Point2[] ring, double c, double s)
    {
        var r = new Point2[ring.Length];
        for (int i = 0; i < ring.Length; i++)
        {
            double x = ring[i].X;
            double y = ring[i].Y;
            r[i] = new Point2(RoundAway(c * x - s * y), RoundAway(c * y + s * x));
        }

        return r;
    }

    /// <summary><c>ExPolygon::translate(Point)</c>。</summary>
    internal static NShape Translate(NShape sh, Point2 d)
    {
        var holes = new Point2[sh.Holes.Length][];
        for (int h = 0; h < holes.Length; h++)
        {
            holes[h] = TranslateRing(sh.Holes[h], d);
        }

        return new NShape(TranslateRing(sh.Contour, d), holes);
    }

    internal static Point2[] TranslateRing(Point2[] ring, Point2 d)
    {
        var r = new Point2[ring.Length];
        for (int i = 0; i < ring.Length; i++)
        {
            r[i] = Add(ring[i], d);
        }

        return r;
    }

    /// <summary>
    /// libslic3r 后端的 <c>shapelike::offset(ExPolygon, distance)</c>：<c>offset_ex(sh, (float)distance, jtSquare, 3)</c>，结果非空时取第一个。
    /// </summary>
    internal static NShape Offset(NShape sh, long distance)
    {
        float delta = distance;
        var output = new List<List<C1.IntPoint>>();
        List<List<C1.IntPoint>> contours = OffsetOne(Clipper1Ops.ToPath(sh.Contour), delta);
        if (contours.Count > 0)
        {
            if (sh.Holes.Length == 0)
            {
                output.AddRange(contours);
            }
            else
            {
                var holes = new List<List<C1.IntPoint>>();
                foreach (Point2[] hole in sh.Holes)
                {
                    holes.AddRange(OffsetOne(Clipper1Ops.ToPath(hole), -delta));
                }

                if (holes.Count == 0)
                {
                    output.AddRange(contours);
                }
                else if (delta < 0)
                {
                    output.AddRange(Clipper1Ops.Boolean(C1.ClipType.ctDifference, contours, holes));
                }
                else
                {
                    output.AddRange(contours);
                    foreach (List<C1.IntPoint> h in holes)
                    {
                        h.Reverse();
                        output.Add(h);
                    }
                }
            }
        }

        List<NShape> res = TreeUnion(output, C1.PolyFillType.pftEvenOdd);
        return res.Count > 0 ? res[0] : sh;
    }

    private static List<List<C1.IntPoint>> OffsetOne(List<C1.IntPoint> ring, float delta)
    {
        if (NativeClipper1.Enabled)
        {
            return NativeClipper1.Offset([ring], C1.JoinType.jtSquare, C1.EndType.etClosedPolygon, false, delta, DefaultMiterLimit, Math.Abs(delta * ShortestEdgeFactor));
        }

        var co = new C1.ClipperOffset { ShortestEdgeLength = Math.Abs(delta * ShortestEdgeFactor), MiterLimit = DefaultMiterLimit };
        co.AddPath(ring, C1.JoinType.jtSquare, C1.EndType.etClosedPolygon);
        var result = new List<List<C1.IntPoint>>();
        co.Execute(ref result, delta);
        return result;
    }

    internal static List<NShape> UnionEx(IReadOnlyList<NShape> shapes)
    {
        List<List<C1.IntPoint>> paths = Clipper1Ops.Boolean(C1.ClipType.ctUnion, ToPaths(shapes), []);
        return paths.Count == 0 ? [] : TreeUnion(paths, C1.PolyFillType.pftNonZero);
    }

    internal static List<NShape> DiffEx(IReadOnlyList<NShape> subject, IReadOnlyList<NShape> clip)
    {
        List<List<C1.IntPoint>> paths = Clipper1Ops.Boolean(C1.ClipType.ctDifference, ToPaths(subject), ToPaths(clip));
        return paths.Count == 0 ? [] : TreeUnion(paths, C1.PolyFillType.pftNonZero);
    }

    /// <summary>ExPolygonsProvider 的环次序：每个多边形先外轮廓、后各孔。</summary>
    internal static List<List<C1.IntPoint>> ToPaths(IReadOnlyList<NShape> shapes)
    {
        var paths = new List<List<C1.IntPoint>>();
        foreach (NShape s in shapes)
        {
            paths.Add(Clipper1Ops.ToPath(s.Contour));
            foreach (Point2[] h in s.Holes)
            {
                paths.Add(Clipper1Ops.ToPath(h));
            }
        }

        return paths;
    }

    private static List<NShape> TreeUnion(List<List<C1.IntPoint>> paths, C1.PolyFillType fill)
    {
        var result = new List<NShape>();
        if (paths.Count == 0)
        {
            return result;
        }

        if (NativeClipper1.Enabled)
        {
            PolygonSet set = NativeClipper1.ExecuteToPolygons(C1.ClipType.ctUnion, fill, paths);
            for (int i = 0; i < set.Count; i++)
            {
                Polygon p = set[i];
                var holes = new Point2[p.HoleCount][];
                for (int h = 0; h < holes.Length; h++)
                {
                    holes[h] = p.Hole(h).ToArray();
                }

                result.Add(new NShape(p.Outer.ToArray(), holes));
            }

            return result;
        }

        C1.PolyTree tree = Clipper1Ops.UnionTree(paths, fill);
        foreach (C1.PolyNode n in tree.Childs)
        {
            AddNode(n, result);
        }

        return result;
    }

    private static void AddNode(C1.PolyNode node, List<NShape> output)
    {
        int at = output.Count;
        output.Add(NShape.Empty);
        var holes = new Point2[node.ChildCount][];
        for (int i = 0; i < node.ChildCount; i++)
        {
            C1.PolyNode hole = node.Childs[i];
            holes[i] = ToRing(hole.Contour);
            foreach (C1.PolyNode inner in hole.Childs)
            {
                AddNode(inner, output);
            }
        }

        output[at] = new NShape(ToRing(node.Contour), holes);
    }

    private static Point2[] ToRing(List<C1.IntPoint> path)
    {
        var ring = new Point2[path.Count];
        for (int i = 0; i < ring.Length; i++)
        {
            ring[i] = new Point2(path[i].X, path[i].Y);
        }

        return ring;
    }

    internal static int PointInRing(Point2 pt, ReadOnlySpan<Point2> path)
    {
        int result = 0;
        int cnt = path.Length;
        if (cnt < 3)
        {
            return 0;
        }

        Point2 ip = path[0];
        for (int i = 1; i <= cnt; ++i)
        {
            Point2 ipNext = i == cnt ? path[0] : path[i];
            if (ipNext.Y == pt.Y && (ipNext.X == pt.X || (ip.Y == pt.Y && ((ipNext.X > pt.X) == (ip.X < pt.X)))))
            {
                return -1;
            }

            if ((ip.Y < pt.Y) != (ipNext.Y < pt.Y))
            {
                if (ip.X >= pt.X)
                {
                    if (ipNext.X > pt.X)
                    {
                        result = 1 - result;
                    }
                    else
                    {
                        Int128 d = ((Int128)(ip.X - pt.X) * (ipNext.Y - pt.Y)) - ((Int128)(ipNext.X - pt.X) * (ip.Y - pt.Y));
                        if (d == 0)
                        {
                            return -1;
                        }

                        if ((d > 0) == (ipNext.Y > ip.Y))
                        {
                            result = 1 - result;
                        }
                    }
                }
                else if (ipNext.X > pt.X)
                {
                    Int128 d = ((Int128)(ip.X - pt.X) * (ipNext.Y - pt.Y)) - ((Int128)(ipNext.X - pt.X) * (ip.Y - pt.Y));
                    if (d == 0)
                    {
                        return -1;
                    }

                    if ((d > 0) == (ipNext.Y > ip.Y))
                    {
                        result = 1 - result;
                    }
                }
            }

            ip = ipNext;
        }

        return result;
    }

    internal static bool WithinPoint(Point2 p, NShape sh)
    {
        if (PointInRing(p, sh.Contour) != 1)
        {
            return false;
        }

        foreach (Point2[] h in sh.Holes)
        {
            if (PointInRing(p, h) != 0)
            {
                return false;
            }
        }

        return true;
    }

    internal static bool TouchesPoint(Point2 p, NShape sh)
    {
        if (PointInRing(p, sh.Contour) == -1)
        {
            return true;
        }

        foreach (Point2[] h in sh.Holes)
        {
            if (PointInRing(p, h) == -1)
            {
                return true;
            }
        }

        return false;
    }

    internal static bool WithinShape(NShape a, NShape b)
    {
        if (a.Contour.Length < 3)
        {
            return false;
        }

        List<List<C1.IntPoint>> diff = Clipper1Ops.Boolean(C1.ClipType.ctDifference, ToPaths([a]), ToPaths([b]));
        foreach (List<C1.IntPoint> p in diff)
        {
            if (p.Count >= 3 && C1.Clipper.Area(p) != 0)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary><c>Slic3r::projection_onto(ExPolygons, Point)</c>：到各环（含闭合边）最近的投影点；线段上的投影按 Eigen cast&lt;coord_t&gt; 向零截断。</summary>
    internal static Point2 ProjectionOnto(IReadOnlyList<NShape> polygons, Point2 from)
    {
        Point2 projected = default;
        double minDist = double.MaxValue;
        foreach (NShape poly in polygons)
        {
            for (int i = 0; i <= poly.Holes.Length; i++)
            {
                Point2[] ring = i == 0 ? poly.Contour : poly.Holes[i - 1];
                Point2 p = ProjectionOntoRing(from, ring);
                double dx = (double)(p.X - from.X);
                double dy = (double)(p.Y - from.Y);
                double dist = dx * dx + dy * dy;
                if (dist < minDist)
                {
                    projected = p;
                    minDist = dist;
                }
            }
        }

        return projected;
    }

    private static Point2 ProjectionOntoRing(Point2 self, Point2[] ring)
    {
        Point2 running = ring[0];
        double runningMin = Norm(Sub(running, self));
        for (int i = 0; i < ring.Length; i++)
        {
            Point2 a = ring[i];
            Point2 b = ring[(i + 1) % ring.Length];
            Point2 t = ProjectionOntoLine(self, a, b);
            if (Norm(Sub(t, self)) < runningMin)
            {
                running = t;
                runningMin = Norm(Sub(running, self));
            }
        }

        return running;

        static double Norm(Point2 v)
        {
            double x = v.X;
            double y = v.Y;
            return Math.Sqrt(x * x + y * y);
        }
    }

    private static Point2 ProjectionOntoLine(Point2 self, Point2 a, Point2 b)
    {
        if (a == b)
        {
            return a;
        }

        double lx = b.X - a.X;
        double ly = b.Y - a.Y;
        double theta = (((double)(b.X - self.X) * lx) + ((double)(b.Y - self.Y) * ly)) / ((lx * lx) + (ly * ly));
        if (theta >= 0.0 && theta <= 1.0)
        {
            return new Point2((long)((theta * a.X) + ((1.0 - theta) * b.X)), (long)((theta * a.Y) + ((1.0 - theta) * b.Y)));
        }

        double da = SqNorm(Sub(a, self));
        double db = SqNorm(Sub(b, self));
        return da < db ? a : b;

        static double SqNorm(Point2 v)
        {
            double x = v.X;
            double y = v.Y;
            return x * x + y * y;
        }
    }
}

/// <summary>boost::rational&lt;int128&gt; 的替身（只需精确比较）：分母恒正；分母为 0 时抛出，对应 boost 的 bad_rational。</summary>
internal readonly struct Rational
{
    internal readonly BigInteger Num;
    internal readonly BigInteger Den;

    internal Rational(BigInteger num, BigInteger den)
    {
        if (den.IsZero)
        {
            throw new DivideByZeroException("bad rational: zero denominator");
        }

        if (den.Sign < 0)
        {
            num = -num;
            den = -den;
        }

        Num = num;
        Den = den;
    }

    internal static Rational FromInt(BigInteger v) => new(v, BigInteger.One);

    internal Rational Mul(BigInteger v) => new(Num * v, Den);

    internal int CompareTo(in Rational o) => (Num * o.Den).CompareTo(o.Num * Den);
}
