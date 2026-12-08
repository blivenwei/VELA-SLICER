using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Text;

/// <summary>原版 BoundingBox（Point 版）：只有面积为正时 <see cref="Defined"/> 为真；合并时跳过未定义的框〔Lix：BoundingBox.hpp、BoundingBox.cpp〕。</summary>
internal struct EmbossBoundingBox
{
    public Point2 Min;
    public Point2 Max;
    public bool Defined;

    /// <summary>min / max 取逐分量极值（非空时总是写入），面积为正才算已定义。</summary>
    public static EmbossBoundingBox Of(List<Point2> points)
    {
        var bb = default(EmbossBoundingBox);
        if (points.Count == 0)
        {
            return bb;
        }

        long minX = points[0].X, minY = points[0].Y, maxX = minX, maxY = minY;
        for (int i = 1; i < points.Count; i++)
        {
            Point2 p = points[i];
            minX = Math.Min(minX, p.X);
            minY = Math.Min(minY, p.Y);
            maxX = Math.Max(maxX, p.X);
            maxY = Math.Max(maxY, p.Y);
        }

        bb.Min = new Point2(minX, minY);
        bb.Max = new Point2(maxX, maxY);
        bb.Defined = minX < maxX && minY < maxY;
        return bb;
    }

    public void Merge(EmbossBoundingBox bb)
    {
        if (!bb.Defined)
        {
            return;
        }

        if (Defined)
        {
            Min = new Point2(Math.Min(Min.X, bb.Min.X), Math.Min(Min.Y, bb.Min.Y));
            Max = new Point2(Math.Max(Max.X, bb.Max.X), Math.Max(Max.Y, bb.Max.Y));
        }
        else
        {
            Min = bb.Min;
            Max = bb.Max;
            Defined = true;
        }
    }

    /// <summary>size() = max − min。</summary>
    public readonly Point2 Size => new(Max.X - Min.X, Max.Y - Min.Y);

    /// <summary>center() = (min + max) / 2（整数除法向零截断）。</summary>
    public readonly Point2 Center => new((Min.X + Max.X) / 2, (Min.Y + Max.Y) / 2);

    /// <summary>contains(point)：闭区间，不看 <see cref="Defined"/>。</summary>
    public readonly bool Contains(Point2 p) => p.X >= Min.X && p.X <= Max.X && p.Y >= Min.Y && p.Y <= Max.Y;
}

internal readonly record struct IntersectionLines(uint LineIndex1, uint LineIndex2, double X, double Y);

/// <summary>多边形号、环号（0 为外轮廓，N 为第 N−1 个孔）与环内点号。</summary>
internal readonly record struct ExPolygonsIndex(uint ExpolygonsIndex, uint PolygonIndex, uint PointIndex)
{
    public bool IsContour => PolygonIndex == 0;

    public uint HoleIndex => PolygonIndex - 1;
}

/// <summary>全局点号与（多边形，环，点）之间的换算。</summary>
internal sealed class ExPolygonsIndices
{
    private readonly List<uint[]> _offsets;

    public ExPolygonsIndices(List<ExPolygon> shapes)
    {
        _offsets = new List<uint[]>(shapes.Count);
        uint offset = 0;
        foreach (ExPolygon shape in shapes)
        {
            var shapeOffsets = new uint[shape.Holes.Count + 1];
            shapeOffsets[0] = offset;
            offset += (uint)shape.Contour.Count;
            for (int h = 0; h < shape.Holes.Count; h++)
            {
                shapeOffsets[h + 1] = offset;
                offset += (uint)shape.Holes[h].Count;
            }

            _offsets.Add(shapeOffsets);
        }

        Count = offset;
    }

    /// <summary>get_count()：点的总数。</summary>
    public uint Count { get; }

    /// <summary>cvt(ExPolygonsIndex) → 全局点号。</summary>
    public uint Cvt(ExPolygonsIndex id) => _offsets[(int)id.ExpolygonsIndex][id.PolygonIndex] + id.PointIndex;

    /// <summary>按原版两次 lower_bound。</summary>
    public ExPolygonsIndex Cvt(uint index)
    {
        // lower_bound(m_offsets.begin() + 1, end, index, offsets[0] < index)
        int lo = 1, hi = _offsets.Count;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) / 2);
            if (_offsets[mid][0] < index)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        int expolygonsIndex = lo;
        if (lo == _offsets.Count || _offsets[lo][0] != index)
        {
            --expolygonsIndex;
        }

        uint[] shapeOffset = _offsets[expolygonsIndex];
        int lo2 = 1, hi2 = shapeOffset.Length;
        while (lo2 < hi2)
        {
            int mid = lo2 + ((hi2 - lo2) / 2);
            if (shapeOffset[mid] < index)
            {
                lo2 = mid + 1;
            }
            else
            {
                hi2 = mid;
            }
        }

        int polygonIndex = lo2;
        if (lo2 == shapeOffset.Length || shapeOffset[lo2] != index)
        {
            --polygonIndex;
        }

        return new ExPolygonsIndex((uint)expolygonsIndex, (uint)polygonIndex, index - shapeOffset[polygonIndex]);
    }

    public bool IsLastPoint(ExPolygonsIndex id)
    {
        uint[] shapeOffset = _offsets[(int)id.ExpolygonsIndex];
        uint index = shapeOffset[id.PolygonIndex] + id.PointIndex;
        uint nextPointIndex = index + 1;
        uint nextPolyIndex = id.PolygonIndex + 1;
        uint nextExpolyIndex = id.ExpolygonsIndex + 1;
        if (nextExpolyIndex == _offsets.Count)
        {
            if (nextPolyIndex == shapeOffset.Length)
            {
                return nextPointIndex == Count;
            }
        }
        else if (nextPolyIndex == shapeOffset.Length)
        {
            return nextPointIndex == _offsets[(int)nextExpolyIndex][0];
        }

        return nextPointIndex == shapeOffset[nextPolyIndex];
    }
}

/// <summary>
/// 文字修复用到的原版点集与线段工具〔Lix：Point.cpp、Polygon.cpp、ExPolygon.cpp、ExPolygon.hpp、Line.hpp、IntersectionPoints.cpp〕。
/// </summary>
internal static class EmbossGeometry
{
    private const double Epsilon = 1e-4;

    /// <summary>count_points。</summary>
    public static int CountPoints(List<ExPolygon> expolygons)
    {
        int n = 0;
        foreach (ExPolygon e in expolygons)
        {
            n += e.Contour.Count;
            foreach (List<Point2> h in e.Holes)
            {
                n += h.Count;
            }
        }

        return n;
    }

    /// <summary>to_points(ExPolygons)：逐个多边形先外轮廓后各孔。</summary>
    public static List<Point2> ToPoints(List<ExPolygon> expolygons)
    {
        var points = new List<Point2>(CountPoints(expolygons));
        foreach (ExPolygon e in expolygons)
        {
            points.AddRange(e.Contour);
            foreach (List<Point2> h in e.Holes)
            {
                points.AddRange(h);
            }
        }

        return points;
    }

    /// <summary>to_points(Polygons)。</summary>
    public static List<Point2> ToPoints(List<List<Point2>> polygons)
    {
        var points = new List<Point2>();
        foreach (List<Point2> p in polygons)
        {
            points.AddRange(p);
        }

        return points;
    }

    /// <summary>排序后取出现不止一次的坐标（升序、各一次）。</summary>
    public static List<Point2> CollectDuplicates(List<Point2> points)
    {
        var duplicits = new List<Point2>();
        if (points.Count < 2)
        {
            return duplicits;
        }

        Point2[] pts = [.. points];
        StableSort.Sort<Point2>(pts);
        Point2 prev = pts[0];
        for (int i = 1; i < pts.Length; i++)
        {
            Point2 act = pts[i];
            if (prev == act)
            {
                if (duplicits.Count != 0 && duplicits[^1] == act)
                {
                    continue;
                }

                duplicits.Add(act);
            }

            prev = act;
        }

        return duplicits;
    }

    /// <summary>std::unique 去相邻重复，再去掉与首点相同的末点。</summary>
    public static bool RemoveSameNeighbor(List<Point2> points)
    {
        if (points.Count == 0)
        {
            return false;
        }

        int last = 1;
        for (int i = 1; i < points.Count; i++)
        {
            if (points[i] != points[last - 1])
            {
                points[last++] = points[i];
            }
        }

        if (points[last - 1] == points[0])
        {
            --last;
        }

        if (last == points.Count)
        {
            return false;
        }

        points.RemoveRange(last, points.Count - last);
        return true;
    }

    public static bool RemoveSameNeighbor(List<List<Point2>> polygons)
    {
        if (polygons.Count == 0)
        {
            return false;
        }

        bool exist = false;
        foreach (List<Point2> p in polygons)
        {
            exist |= RemoveSameNeighbor(p);
        }

        polygons.RemoveAll(p => p.Count <= 2);
        return exist;
    }

    /// <summary>外轮廓有改动时删去外轮廓不足 3 点的多边形。</summary>
    public static bool RemoveSameNeighbor(List<ExPolygon> expolygons)
    {
        if (expolygons.Count == 0)
        {
            return false;
        }

        bool fromHoles = false, fromContour = false;
        foreach (ExPolygon e in expolygons)
        {
            fromContour |= RemoveSameNeighbor(e.Contour);
            fromHoles |= RemoveSameNeighbor(e.Holes);
        }

        if (fromContour)
        {
            expolygons.RemoveAll(e => e.Contour.Count <= 2);
        }

        return fromHoles || fromContour;
    }

    public static EmbossBoundingBox GetExtents(List<ExPolygon> expolygons)
    {
        var bb = default(EmbossBoundingBox);
        foreach (ExPolygon e in expolygons)
        {
            if (e.Contour.Count != 0)
            {
                bb.Merge(EmbossBoundingBox.Of(e.Contour));
            }
        }

        return bb;
    }

    /// <summary>to_lines(ExPolygons)：每环 i → i+1，末点回首点。</summary>
    public static List<(Point2 A, Point2 B)> ToLines(List<ExPolygon> expolygons)
    {
        var lines = new List<(Point2 A, Point2 B)>(CountPoints(expolygons));
        foreach (ExPolygon e in expolygons)
        {
            AddLines(e.Contour, lines);
            foreach (List<Point2> h in e.Holes)
            {
                AddLines(h, lines);
            }
        }

        return lines;
    }

    private static void AddLines(List<Point2> pts, List<(Point2 A, Point2 B)> lines)
    {
        for (int i = 0; i + 1 < pts.Count; i++)
        {
            lines.Add((pts[i], pts[i + 1]));
        }

        lines.Add((pts[^1], pts[0]));
    }

    public static List<IntersectionLines> GetIntersections(List<ExPolygon> expolygons) => GetIntersections(ToLines(expolygons));

    /// <summary>
    /// compute_intersections〔Lix：IntersectionPoints.cpp〕。原版对每条 li（0 … n−2）用 AABB 树找与它相交的线 node，
    /// 跳过 <c>node − 1 &lt;= li</c>（size_t 回绕：node = 0 不跳过）与共端点的线对，交点取 line_alg::intersection(lines[li], lines[node]) 截成整数。
    /// 这里用按 x 排序的扫描找出包围盒相交的线对，再按同一规则生成同样的 (li, node, 交点) 集合；
    /// 结果集合与原版相同，只是先后不同（调用方只按集合使用）。
    /// </summary>
    public static List<IntersectionLines> GetIntersections(List<(Point2 A, Point2 B)> lines)
    {
        var result = new List<IntersectionLines>();
        int n = lines.Count;
        if (n < 3)
        {
            return result;
        }

        var minX = new long[n];
        var maxX = new long[n];
        var order = new int[n];
        for (int i = 0; i < n; i++)
        {
            (Point2 a, Point2 b) = lines[i];
            minX[i] = Math.Min(a.X, b.X);
            maxX[i] = Math.Max(a.X, b.X);
            order[i] = i;
        }

        var cmp = new MinXComparer(minX);
        StableSort.Sort<int>(order, cmp);
        for (int oi = 0; oi < n; oi++)
        {
            int i = order[oi];
            (Point2 ia, Point2 ib) = lines[i];
            long iMinY = Math.Min(ia.Y, ib.Y), iMaxY = Math.Max(ia.Y, ib.Y);
            for (int oj = oi + 1; oj < n && minX[order[oj]] <= maxX[i]; oj++)
            {
                int j = order[oj];
                (Point2 ja, Point2 jb) = lines[j];
                if (Math.Max(ja.Y, jb.Y) < iMinY || Math.Min(ja.Y, jb.Y) > iMaxY)
                {
                    continue;
                }

                int a = Math.Min(i, j), b = Math.Max(i, j);
                if (b >= a + 2)
                {
                    TryAdd(lines, a, b, result);
                }

                if (a == 0 && b <= n - 2)
                {
                    TryAdd(lines, b, 0, result);
                }
            }
        }

        return result;
    }

    private static void TryAdd(List<(Point2 A, Point2 B)> lines, int li, int node, List<IntersectionLines> result)
    {
        (Point2 la, Point2 lb) = lines[li];
        (Point2 na, Point2 nb) = lines[node];
        if (na == la || na == lb || nb == la || nb == lb)
        {
            return; // 重复点，不是交点
        }

        if (Intersection(la, lb, na, nb, out Point2 p))
        {
            result.Add(new IntersectionLines((uint)li, (uint)node, p.X, p.Y));
        }
    }

    /// <summary>line_alg::intersection（整数线段）：双精度求参数，两参数都在 [0, 1] 时交点 = l1.a + t1·v1 截成整数；|叉积| &lt; EPSILON 视为平行不相交。</summary>
    public static bool Intersection(Point2 l1a, Point2 l1b, Point2 l2a, Point2 l2b, out Point2 point)
    {
        double v1x = l1b.X - l1a.X, v1y = l1b.Y - l1a.Y;
        double v2x = l2b.X - l2a.X, v2y = l2b.Y - l2a.Y;
        double denom = (v1x * v2y) - (v1y * v2x);
        point = default;
        if (Math.Abs(denom) < Epsilon)
        {
            return false;
        }

        double v12x = l1a.X - l2a.X, v12y = l1a.Y - l2a.Y;
        double numeA = (v2x * v12y) - (v2y * v12x);
        double numeB = (v1x * v12y) - (v1y * v12x);
        double t1 = numeA / denom;
        double t2 = numeB / denom;
        if (t1 >= 0 && t1 <= 1.0 && t2 >= 0 && t2 <= 1.0)
        {
            point = new Point2((long)(l1a.X + (t1 * v1x)), (long)(l1a.Y + (t1 * v1y)));
            return true;
        }

        return false;
    }

    /// <summary>到线段的最近距离平方（双精度）。</summary>
    public static double DistanceToSquared(double ax, double ay, double bx, double by, double px, double py)
    {
        double vx = bx - ax, vy = by - ay;
        double vax = px - ax, vay = py - ay;
        double l2 = (vx * vx) + (vy * vy);
        if (l2 == 0.0)
        {
            return (vax * vax) + (vay * vay);
        }

        double t = ((vax * vx) + (vay * vy)) / l2;
        if (t <= 0.0)
        {
            return (vax * vax) + (vay * vay);
        }

        if (t >= 1.0)
        {
            double dx = px - bx, dy = py - by;
            return (dx * dx) + (dy * dy);
        }

        double ex = (t * vx) - vax, ey = (t * vy) - vay;
        return (ex * ex) + (ey * ey);
    }

    private sealed class MinXComparer(long[] minX) : IComparer<int>
    {
        public int Compare(int x, int y) => minX[x].CompareTo(minX[y]);
    }
}
