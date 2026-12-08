using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Infill.Lightning;

/// <summary>原版的整数包围盒（带"已定义"标志；未定义时并入一点即以该点为盒）〔照 Lix BoundingBox〕。</summary>
internal struct LightningBox
{
    public long MinX, MinY, MaxX, MaxY;
    public bool Defined;

    public void Merge(Point2 p)
    {
        if (Defined)
        {
            MinX = Math.Min(MinX, p.X);
            MinY = Math.Min(MinY, p.Y);
            MaxX = Math.Max(MaxX, p.X);
            MaxY = Math.Max(MaxY, p.Y);
        }
        else
        {
            MinX = MaxX = p.X;
            MinY = MaxY = p.Y;
            Defined = true;
        }
    }

    public void Merge(LightningBox b)
    {
        if (!b.Defined)
        {
            return;
        }

        if (Defined)
        {
            MinX = Math.Min(MinX, b.MinX);
            MinY = Math.Min(MinY, b.MinY);
            MaxX = Math.Max(MaxX, b.MaxX);
            MaxY = Math.Max(MaxY, b.MaxY);
        }
        else
        {
            this = b;
        }
    }

    public readonly LightningBox Inflated(long d) => new() { MinX = MinX - d, MinY = MinY - d, MaxX = MaxX + d, MaxY = MaxY + d, Defined = Defined };

    public readonly bool Contains(Point2 p) => p.X >= MinX && p.X <= MaxX && p.Y >= MinY && p.Y <= MaxY;

    public static LightningBox Of(IReadOnlyList<Point2[]> polygons)
    {
        var box = default(LightningBox);
        foreach (Point2[] ring in polygons)
        {
            if (ring.Length == 0)
            {
                continue;
            }

            long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
            foreach (Point2 p in ring)
            {
                minX = Math.Min(minX, p.X);
                minY = Math.Min(minY, p.Y);
                maxX = Math.Max(maxX, p.X);
                maxY = Math.Max(maxY, p.Y);
            }

            box.Merge(new LightningBox { MinX = minX, MinY = minY, MaxX = maxX, MaxY = maxY, Defined = minX < maxX && minY < maxY });
        }

        return box;
    }
}

/// <summary>
/// 轮廓边的格网索引（原版 EdgeGrid::Grid 的闪电所用部分）〔照 Lix EdgeGrid.hpp / .cpp，读码后自写〕：
/// 每格记下穿过它的轮廓边（按轮廓序、边序）；沿线段按整数增量走格。闪电的"线段是否撞轮廓"与"找最近交点"两处查询只看所走过的格中的边，
/// 走格次序与格内次序都影响后者的结果，故照原版：盒在每次建格时并入全部顶点再外扩 16，格边长 4 mm。
/// </summary>
internal sealed class LightningGrid
{
    public const long Cell = 4_000_000;

    private LightningBox _box;
    private long _cols;
    private long _rows;
    private int[] _start = [];
    private (int Contour, int Segment)[] _data = [];
    private List<Point2[]> _contours = [];

    public LightningGrid(LightningBox box) => _box = box;

    public LightningBox Bounds => _box;

    public void SetBounds(LightningBox box) => _box = box;

    /// <summary>以闭合轮廓建格（少于 2 点的轮廓不收）。</summary>
    public void Create(IReadOnlyList<Point2[]> polygons)
    {
        _contours = [];
        foreach (Point2[] p in polygons)
        {
            if (p.Length > 1)
            {
                _contours.Add(p);
            }
        }

        foreach (Point2[] c in _contours)
        {
            foreach (Point2 p in c)
            {
                _box.Merge(p);
            }
        }

        _box = new LightningBox { MinX = _box.MinX - 16, MinY = _box.MinY - 16, MaxX = _box.MaxX + 16, MaxY = _box.MaxY + 16, Defined = _box.Defined };
        _cols = (_box.MaxX - _box.MinX + Cell - 1) / Cell;
        _rows = (_box.MaxY - _box.MinY + Cell - 1) / Cell;
        long cells = _cols * _rows;
        var count = new int[Math.Max(0, cells) + 1];
        for (int i = 0; i < _contours.Count; i++)
        {
            Point2[] c = _contours[i];
            for (int j = 0; j < c.Length; j++)
            {
                Walk(c[j], c[(j + 1) % c.Length], (iy, ix) =>
                {
                    count[(iy * _cols) + ix + 1]++;
                    return true;
                });
            }
        }

        for (int k = 1; k < count.Length; k++)
        {
            count[k] += count[k - 1];
        }

        _start = count;
        _data = new (int, int)[count[^1]];
        var fill = (int[])count.Clone();
        for (int i = 0; i < _contours.Count; i++)
        {
            Point2[] c = _contours[i];
            for (int j = 0; j < c.Length; j++)
            {
                int ci = i, cj = j;
                Walk(c[j], c[(j + 1) % c.Length], (iy, ix) =>
                {
                    _data[fill[(iy * _cols) + ix]++] = (ci, cj);
                    return true;
                });
            }
        }
    }

    public bool Collides(Point2 a, Point2 b)
    {
        bool hit = false;
        Walk(a, b, (iy, ix) =>
        {
            foreach ((Point2 p, Point2 q) in CellSegments(iy, ix))
            {
                if (SegmentsIntersect(p, q, a, b))
                {
                    hit = true;
                    return false;
                }
            }

            return true;
        });
        return hit;
    }

    /// <summary>
    /// 原版 lineSegmentPolygonsIntersection 的行为〔照 Lix TreeNode.cpp〕：沿 a→b 走格，对格中每条边
    /// 按"点 + 向量"的形参调用直线求交（实参却是两个端点，原版如此），保留的交点按"上一个保留交点到 b 的距离"更新，最后该距离小于
    /// <paramref name="within"/> 时给出保留的交点（四舍五入）。初值点取 <paramref name="seed"/>（原版未初始化）。
    /// </summary>
    public bool QuirkIntersection(Point2 a, Point2 b, long within, (double X, double Y) seed, out Point2 result)
    {
        double ax = a.X, ay = a.Y, bx = b.X, by = b.Y;
        double px = seed.X, py = seed.Y;
        double best = double.MaxValue;
        Walk(a, b, (iy, ix) =>
        {
            foreach ((Point2 p, Point2 q) in CellSegments(iy, ix))
            {
                if (PointVectorIntersection(p.X, p.Y, q.X, q.Y, ax, ay, bx, by, out double ix2, out double iy2))
                {
                    double dx = px - bx, dy = py - by;
                    double d = (dx * dx) + (dy * dy);
                    if (d < best)
                    {
                        best = d;
                        px = ix2;
                        py = iy2;
                    }
                }
            }

            return true;
        });

        if (best < (double)within * within)
        {
            result = new Point2(LightningSupport.RoundAway(px), LightningSupport.RoundAway(py));
            return true;
        }

        result = default;
        return false;
    }

    /// <summary>改正后的求交（增强候选）：沿 a→b 走格，取轮廓边与线段 a→b 的真交点中离 b 最近的一个，距 b 小于 <paramref name="within"/> 时给出（四舍五入）。</summary>
    public bool NearestCrossing(Point2 a, Point2 b, long within, out Point2 result)
    {
        double ax = a.X, ay = a.Y, bx = b.X, by = b.Y;
        double px = 0, py = 0;
        double best = double.MaxValue;
        Walk(a, b, (iy, ix) =>
        {
            foreach ((Point2 p, Point2 q) in CellSegments(iy, ix))
            {
                if (PointVectorIntersection(p.X, p.Y, q.X - p.X, q.Y - p.Y, ax, ay, bx - ax, by - ay, out double ix2, out double iy2))
                {
                    double dx = ix2 - bx, dy = iy2 - by;
                    double d = (dx * dx) + (dy * dy);
                    if (d < best)
                    {
                        best = d;
                        px = ix2;
                        py = iy2;
                    }
                }
            }

            return true;
        });

        if (best < (double)within * within)
        {
            result = new Point2(LightningSupport.RoundAway(px), LightningSupport.RoundAway(py));
            return true;
        }

        result = default;
        return false;
    }

    private IEnumerable<(Point2, Point2)> CellSegments(long iy, long ix)
    {
        long k = (iy * _cols) + ix;
        for (int i = _start[k]; i < _start[k + 1]; i++)
        {
            (int c, int s) = _data[i];
            Point2[] ring = _contours[c];
            yield return (ring[s], ring[(s + 1) % ring.Length]);
        }
    }

    /// <summary>
    /// 沿 p1→p2 依次访问所经格（行 iy、列 ix），访问函数返回 false 时停止。端点先夹到格网范围内；格内按整数增量判先跨竖线还是横线，
    /// 恰过格角时的取舍按四个象限分别照原版（正正同时跨、负负按 dx、dy 是否为 0 分别跨，其余两象限不同时跨）。
    /// </summary>
    private void Walk(Point2 p1, Point2 p2, Func<long, long, bool> visit)
    {
        if (_cols == 0 || _rows == 0)
        {
            return;
        }

        long extX = (_cols * Cell) - 1, extY = (_rows * Cell) - 1;
        long x1 = Math.Clamp(p1.X - _box.MinX, 0, extX), y1 = Math.Clamp(p1.Y - _box.MinY, 0, extY);
        long x2 = Math.Clamp(p2.X - _box.MinX, 0, extX), y2 = Math.Clamp(p2.Y - _box.MinY, 0, extY);
        long ix = x1 / Cell, iy = y1 / Cell, ixEnd = x2 / Cell, iyEnd = y2 / Cell;
        if (!visit(iy, ix) || (ix == ixEnd && iy == iyEnd))
        {
            return;
        }

        long dx = Math.Abs(x2 - x1), dy = Math.Abs(y2 - y1);
        bool right = x1 < x2, up = y1 < y2;
        long ex = (right ? ((ix + 1) * Cell) - x1 : x1 - (ix * Cell)) * dy;
        long ey = (up ? ((iy + 1) * Cell) - y1 : y1 - (iy * Cell)) * dx;
        int sx = right ? 1 : -1, sy = up ? 1 : -1;
        do
        {
            bool stepX, stepY, reset;
            if (ex == ey && right == up)
            {
                // 恰过格角：正正两向同跨；负负按是否有该向位移分别跨。两者都重置增量。
                stepX = right || dx > 0;
                stepY = right || dy > 0;
                reset = true;
            }
            else if (right && !up ? ex <= ey : ex < ey)
            {
                stepX = true;
                stepY = false;
                reset = false;
            }
            else
            {
                stepX = false;
                stepY = true;
                reset = false;
            }

            if (reset)
            {
                if (stepX)
                {
                    ex = dy * Cell;
                    ix += sx;
                }

                if (stepY)
                {
                    ey = dx * Cell;
                    iy += sy;
                }
            }
            else if (stepX)
            {
                ey -= ex;
                ex = dy * Cell;
                ix += sx;
            }
            else
            {
                ex -= ey;
                ey = dx * Cell;
                iy += sy;
            }

            if (ix < 0 || iy < 0 || ix >= _cols || iy >= _rows || !visit(iy, ix))
            {
                return;
            }
        }
        while (ix != ixEnd || iy != iyEnd);
    }

    /// <summary>两线段相交（含接触、共线重叠）：整数叉积符号判定〔照 Lix Geometry.hpp〕。</summary>
    internal static bool SegmentsIntersect(Point2 i1, Point2 i2, Point2 j1, Point2 j2)
    {
        static (int, int) Signs(Point2 a, Point2 b, Point2 c, Point2 d)
        {
            long vx = b.X - a.X, vy = b.Y - a.Y;
            long t1 = (vx * (c.Y - a.Y)) - (vy * (c.X - a.X));
            long t2 = (vx * (d.Y - a.Y)) - (vy * (d.X - a.X));
            return (Math.Sign(t1), Math.Sign(t2));
        }

        (int a1, int a2) = Signs(i1, i2, j1, j2);
        (int b1, int b2) = Signs(j1, j2, i1, i2);
        int t1 = a1 * a2, t2 = b1 * b2;
        if (t1 > 0 || t2 > 0)
        {
            return false;
        }

        if (t1 != 0 || t2 != 0)
        {
            return true;
        }

        if (a1 != 0 || a2 != 0)
        {
            return false;
        }

        // 共线：按 i 的较长坐标轴投影判重叠。
        bool alongX = Math.Abs(i2.X - i1.X) > Math.Abs(i2.Y - i1.Y);
        long i = alongX ? i1.X : i1.Y, j = alongX ? i2.X : i2.Y, k = alongX ? j1.X : j1.Y, l = alongX ? j2.X : j2.Y;
        if (i > j)
        {
            (i, j) = (j, i);
        }

        if (k > l)
        {
            (k, l) = (l, k);
        }

        return (k >= i && k <= j) || (i >= k && i <= l);
    }

    /// <summary>
    /// 直线求交，形参为（起点 p1，向量 v1，起点 p2，向量 v2），交点在两段参数 [0, 1] 内才算〔照 Lix Geometry.hpp〕。|叉积| &lt; 1e-4 视为平行。
    /// </summary>
    private static bool PointVectorIntersection(double p1x, double p1y, double v1x, double v1y, double p2x, double p2y, double v2x, double v2y, out double rx, out double ry)
    {
        rx = ry = 0;
        double denom = (v1x * v2y) - (v2x * v1y);
        if (Math.Abs(denom) < 1e-4)
        {
            return false;
        }

        double sx = p1x - p2x, sy = p1y - p2y;
        double s = (v1x * sy) - (v1y * sx);
        bool flipped = false;
        if (denom < 0)
        {
            flipped = true;
            denom = -denom;
            s = -s;
        }

        if (s < 0)
        {
            return false;
        }

        double t = (v2x * sy) - (v2y * sx);
        if (!flipped)
        {
            t = -t;
        }

        if (t < 0 || s > denom || t > denom)
        {
            return false;
        }

        double u = t / denom;
        rx = p1x + (u * v1x);
        ry = p1y + (u * v1y);
        return true;
    }
}

/// <summary>
/// 闪电"线段穿出轮廓"判定的做法：原版求交的初值点未初始化、实参又把端点当向量传入，结果不确定。
/// 这里两种做法都确定：<see cref="Quirk"/> 照原版的错用形参、初值取给定点；<see cref="Corrected"/> 为真正的线段求交（增强候选）。
/// </summary>
internal readonly struct LightningCrossing
{
    private LightningCrossing(bool corrected, (double X, double Y) seed)
    {
        Corrected = corrected;
        Seed = seed;
    }

    public bool Corrected { get; }

    public (double X, double Y) Seed { get; }

    public static LightningCrossing Quirk((double X, double Y) seed) => new(false, seed);

    public static LightningCrossing Fixed => new(true, default);

    /// <summary>a→b 上离 b 不到两格（8 mm）的穿越点。</summary>
    public bool Find(LightningGrid grid, Point2 a, Point2 b, out Point2 result) =>
        Corrected ? grid.NearestCrossing(a, b, 2 * LightningGrid.Cell, out result) : grid.QuirkIntersection(a, b, 2 * LightningGrid.Cell, Seed, out result);

    public bool Cuts(LightningGrid grid, Point2 a, Point2 b) => Find(grid, a, b, out _);
}
