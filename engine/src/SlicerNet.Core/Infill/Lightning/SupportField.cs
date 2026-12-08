using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Infill.Lightning;

/// <summary>
/// 一层待支撑点的距离场〔照 Lix DistanceField.cpp / .hpp，读码后自写〕：
/// 悬空区先做开运算（−格/2、+格/2，miter）去掉细条，按格边长 R/6 的竖线网格采样；每点记到所在连通块边界的截断距离；按"距离差超过 R 时近边界在前，
/// 否则按点哈希 mod 191"的比较器稳定排序（比较器不是严格弱序，结果依赖排序走法；照比对基准的 Windows 构建，MSVC STL <c>stable_sort</c>，
/// <see cref="MsvcStl.StableSort{T}"/>；原照 libc++ 的门限与归并走法）。
/// 每加一段分支，删去以新叶为圆心 R 内的待支撑点，其候选格取叶端圆与分支两侧各 R 的矩形。
/// </summary>
internal sealed class SupportField
{
    private const long RadiusPerCell = 6;

    private readonly long _cell;
    private readonly long _radius2;
    private readonly long _radius;
    private readonly LightningBox _bounds;
    private readonly (Point2 Loc, long Dist)[] _points;
    private readonly bool[] _erased;

    // 待支撑点格（每格至多一点）。
    private readonly long _gx0, _gy0, _gx1, _gy1, _gw;
    private readonly int[] _cellIndex = [];
    private readonly bool[] _cellErased = [];

    public SupportField(InfillGeometry geo, long radius, LightningBox outlineBounds, IReadOnlyList<Point2[]> overhang)
    {
        _cell = radius / RadiusPerCell;
        _radius = radius;
        _radius2 = radius * radius;
        _bounds = outlineBounds;
        LightningBox overhangBox = LightningBox.Of(overhang);
        PolygonSet union = geo.UnionRings(overhang);
        PolygonSet opened = geo.OffsetMiter(geo.OffsetMiter(union, -(_cell / 2)), _cell / 2);
        var points = new List<(Point2, long)>();
        for (int e = 0; e < opened.Count; e++)
        {
            var rings = new List<Point2[]> { opened[e].Outer.ToArray() };
            for (int h = 0; h < opened[e].HoleCount; h++)
            {
                rings.Add(opened[e].Hole(h).ToArray());
            }

            foreach (Point2 sp in SampleGrid(rings, _cell, overhangBox))
            {
                geo.Cancellation.ThrowIfCancellationRequested();
                double d2 = double.MaxValue;
                foreach (Point2[] ring in rings)
                {
                    if (ring.Length <= 2)
                    {
                        continue;
                    }

                    Point2 prev = ring[^1];
                    foreach (Point2 p in ring)
                    {
                        d2 = Math.Min(d2, LightningSupport.LineDistance2(sp, prev, p));
                        prev = p;
                    }
                }

                points.Add((sp, (long)Math.Sqrt(d2)));
            }
        }

        _points = [.. points];
        MsvcStl.StableSort(_points.AsSpan(), (a, b) =>
            Math.Abs(b.Dist - a.Dist) > radius ? a.Dist < b.Dist : LightningSupport.Hash(a.Loc) % 191 < LightningSupport.Hash(b.Loc) % 191);
        _erased = new bool[_points.Length];
        if (_points.Length == 0)
        {
            return;
        }

        var box = default(LightningBox);
        foreach ((Point2 loc, _) in _points)
        {
            box.Merge(loc);
        }

        (_gx0, _gy0) = ToGrid(new Point2(box.MinX, box.MinY));
        (_gx1, _gy1) = ToGrid(new Point2(box.MaxX, box.MaxY));
        _gw = _gx1 - _gx0 + 1;
        long cells = _gw * (_gy1 - _gy0 + 1);
        _cellIndex = new int[cells];
        Array.Fill(_cellIndex, -1);
        _cellErased = new bool[cells];
        Array.Fill(_cellErased, true);
        for (int i = 0; i < _points.Length; i++)
        {
            (long gx, long gy) = ToGrid(_points[i].Loc);
            long flat = ((gy - _gy0) * _gw) + (gx - _gx0);
            _cellIndex[flat] = i;
            _cellErased[flat] = false;
        }
    }

    public bool TryNext(ref int start, out Point2 location)
    {
        for (int i = start; i < _points.Length; i++)
        {
            if (!_erased[i])
            {
                start = i;
                location = _points[i].Loc;
                return true;
            }
        }

        location = default;
        return false;
    }

    /// <summary>新加分支 <paramref name="toNode"/>→<paramref name="leaf"/> 后删去被它支撑的点。</summary>
    public void Update(Point2 toNode, Point2 leaf)
    {
        double vx = leaf.X - toNode.X, vy = leaf.Y - toNode.Y;
        double l2 = (vx * vx) + (vy * vy);
        double norm = Math.Sqrt(l2);
        double ex = norm == 0 ? 0 : -vy * _radius / norm, ey = norm == 0 ? 0 : vx * _radius / norm; // 零长分支（原版除零）：只靠末尾的 R 内判定
        long iex = (long)ex, iey = (long)ey;
        var grid = default(LightningBox);
        grid.Merge(new Point2(leaf.X - _radius, leaf.Y - _radius));
        grid.Merge(new Point2(leaf.X + _radius, leaf.Y + _radius));
        grid.Merge(new Point2(toNode.X - iex, toNode.Y - iey));
        grid.Merge(new Point2(toNode.X + iex, toNode.Y + iey));
        grid.Merge(new Point2(leaf.X - iex, leaf.Y - iey));
        grid.Merge(new Point2(leaf.X + iex, leaf.Y + iey));
        long minX = Math.Max(grid.MinX, _bounds.MinX), minY = Math.Max(grid.MinY, _bounds.MinY);
        long maxX = Math.Min(grid.MaxX, _bounds.MaxX), maxY = Math.Min(grid.MaxY, _bounds.MaxY);
        (long gx0, long gy0) = ToGrid(new Point2(minX, minY));
        (long gx1, long gy1) = ToGrid(new Point2(maxX, maxY));
        for (long gy = gy0; gy <= gy1; gy++)
        {
            for (long gx = gx0; gx <= gx1; gx++)
            {
                var loc = new Point2((gx * _cell) + _bounds.MinX, (gy * _cell) + _bounds.MinY);
                long lx = loc.X - leaf.X, ly = loc.Y - leaf.Y;
                if ((lx * lx) + (ly * ly) > _radius2)
                {
                    // 不在叶端圆内：看是否在分支两侧各 R 的矩形内（沿分支方向的投影在段内时才判宽度）。
                    double wx = loc.X - toNode.X, wy = loc.Y - toNode.Y;
                    double d = (vx * wx) + (vy * wy);
                    if (d >= 0 && d <= l2)
                    {
                        d = (ex * wx) + (ey * wy);
                        if (d < -1.0 || d > 1.0)
                        {
                            continue;
                        }
                    }
                }

                int idx = Find(gx, gy);
                if (idx >= 0)
                {
                    Point2 c = _points[idx].Loc;
                    long cx = c.X - leaf.X, cy = c.Y - leaf.Y;
                    if ((cx * cx) + (cy * cy) <= _radius2)
                    {
                        _erased[idx] = true;
                        _cellErased[((gy - _gy0) * _gw) + (gx - _gx0)] = true;
                    }
                }
            }
        }
    }

    private int Find(long gx, long gy)
    {
        if (_cellIndex.Length == 0 || gx < _gx0 || gx > _gx1 || gy < _gy0 || gy > _gy1)
        {
            return -1;
        }

        long flat = ((gy - _gy0) * _gw) + (gx - _gx0);
        return _cellErased[flat] ? -1 : _cellIndex[flat];
    }

    private (long, long) ToGrid(Point2 p) => ((p.X - _bounds.MinX) / _cell, (p.Y - _bounds.MinY) / _cell);

    /// <summary>
    /// 竖线网格采样（原版 sample_grid_pattern）〔照 Lix FillRectilinear.cpp〕：竖线 x = 盒左 + i·格（i &lt; ⌈盒宽/格⌉，盒取整层悬空区），
    /// 与各环求交（交点 y 为有理数四舍五入取整；顶点恰在竖线上时只在两侧边跨线时计一次，竖直边不计），交点按 y 排序后两两成段，段内取严格落在段内的格倍数 y。
    /// </summary>
    internal static List<Point2> SampleGrid(IReadOnlyList<Point2[]> rings, long spacing, LightningBox box)
    {
        var result = new List<Point2>();
        long n = (box.MaxX - box.MinX + spacing - 1) / spacing;
        if (n <= 0)
        {
            return result;
        }

        long x0 = box.MinX;
        var lines = new List<Crossing>[n];
        for (int c = 0; c < rings.Count; c++)
        {
            Point2[] ring = rings[c];
            int m = ring.Length;
            if (m < 2)
            {
                continue;
            }

            for (int s = 0; s < m; s++)
            {
                int prevIdx = (s == 0 ? m : s) - 1;
                Point2 p1 = ring[prevIdx], p2 = ring[s];
                long l = Math.Min(p1.X, p2.X), r = Math.Max(p1.X, p2.X);
                long il = (l - x0) / spacing;
                while ((il * spacing) + x0 < l)
                {
                    il++;
                }

                il = Math.Max(0, il);
                long ir = (r - x0 + spacing) / spacing;
                while ((ir * spacing) + x0 > r)
                {
                    ir--;
                }

                ir = Math.Min(n - 1, ir);
                for (long i = il; i <= ir; i++)
                {
                    long x = x0 + (i * spacing);
                    Int128 pp;
                    long q;
                    if (p1.X == x)
                    {
                        if (p2.X == x)
                        {
                            continue; // 竖直边不计
                        }

                        Point2 p0 = ring[(prevIdx + m - 1) % m];
                        if ((Int128)(p0.X - p1.X) * (p2.X - p1.X) > 0)
                        {
                            continue; // 顶点从一侧碰线
                        }

                        pp = p1.Y;
                        q = 1;
                    }
                    else if (p2.X == x)
                    {
                        Point2 p3 = ring[(s + 1) % m];
                        if ((Int128)(p3.X - p2.X) * (p1.X - p2.X) > 0)
                        {
                            continue;
                        }

                        pp = p2.Y;
                        q = 1;
                    }
                    else
                    {
                        Int128 t;
                        if (p2.X > p1.X)
                        {
                            t = x - p1.X;
                            q = p2.X - p1.X;
                        }
                        else
                        {
                            t = p1.X - x;
                            q = p1.X - p2.X;
                        }

                        pp = (t * (p2.Y - p1.Y)) + ((Int128)p1.Y * q);
                    }

                    (lines[i] ??= []).Add(new Crossing(c, s, pp, q, p2.X - p1.X > 0));
                }
            }
        }

        for (long i = 0; i < n; i++)
        {
            List<Crossing>? list = lines[i];
            if (list is null || list.Count == 0)
            {
                continue;
            }

            // 有理数精确排序（原版 std::sort，同位置的相对次序按原版不稳定排序不定；这里按收集次序稳定）。
            Crossing[] sorted = [.. list];
            StableSort.Sort(sorted, Comparer<Crossing>.Create(static (a, b) => (a.P * b.Q).CompareTo(b.P * a.Q)));
            var kept = new List<Crossing>(sorted.Length);
            foreach (Crossing cur in sorted)
            {
                bool take = true;
                if (kept.Count > 0)
                {
                    Crossing last = kept[^1];
                    if (cur.Ring == last.Ring && cur.Q == 1 && last.Q == 1)
                    {
                        if (cur.P == last.P)
                        {
                            take = false; // 两条相邻边恰在竖线上相接：去掉后一个
                        }
                        else if (cur.Low == last.Low)
                        {
                            if (!cur.Low)
                            {
                                kept[^1] = cur; // Z 形中段与竖线重合：保留使竖段最长的一个
                            }

                            take = false;
                        }
                    }
                }

                if (take)
                {
                    kept.Add(cur);
                }
            }

            long x = x0 + (i * spacing);
            for (int k = 0; k + 1 < kept.Count; k += 2)
            {
                long a = kept[k].Pos, b = kept[k + 1].Pos;
                for (long y = a - (a % spacing) - spacing; y < b; y += spacing)
                {
                    if (y > a)
                    {
                        result.Add(new Point2(x, y));
                    }
                }
            }
        }

        return result;
    }

    private readonly record struct Crossing(int Ring, int Segment, Int128 P, long Q, bool Low)
    {
        public long Pos
        {
            get
            {
                Int128 p = P < 0 ? P - (Q >> 1) : P + (Q >> 1);
                return (long)(p / Q);
            }
        }
    }
}
