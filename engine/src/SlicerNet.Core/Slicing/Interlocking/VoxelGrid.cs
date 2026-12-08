using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Infill;

namespace SlicerNet.Core.Slicing.Interlocking;

/// <summary>体素格坐标（XY 为格号，Z 为层号除以格高的格号）。</summary>
internal readonly record struct VoxelCell(long X, long Y, long Z);

/// <summary>膨胀核〔照 Lix VoxelUtils.cpp，PRISM 型〕：各维偏移取 [−⌊k/2⌋, k − ⌊k/2⌋)；按各象限的边界（为 0 时取 1）整数归一化，XY 归一化之和超过 kx·ky·kz 的偏移去掉，Z 不裁。</summary>
internal sealed class DilationKernel
{
    private DilationKernel(int kx, int ky, int kz, VoxelCell[] cells)
    {
        Size = (kx, ky, kz);
        Cells = cells;
    }

    public (int X, int Y, int Z) Size { get; }

    public VoxelCell[] Cells { get; }

    public static DilationKernel Prism(int kx, int ky, int kz)
    {
        long mult = (long)kx * ky * kz;
        int hx = kx / 2, hy = ky / 2, hz = kz / 2;
        var cells = new List<VoxelCell>();
        for (long x = -hx; x < kx - hx; x++)
        {
            for (long y = -hy; y < ky - hy; y++)
            {
                for (long z = -hz; z < kz - hz; z++)
                {
                    long lx = Limit(x, -hx, kx - hx - 1), ly = Limit(y, -hy, ky - hy - 1);
                    long rx = mult * x / lx, ry = mult * y / ly;
                    if (rx + ry > mult)
                    {
                        continue;
                    }

                    cells.Add(new VoxelCell(x, y, z));
                }
            }
        }

        return new DilationKernel(kx, ky, kz, [.. cells]);
    }

    private static long Limit(long v, long start, long endMinusOne)
    {
        long l = v < 0 ? start : endMinusOne;
        return l == 0 ? 1 : l;
    }
}

/// <summary>
/// 体素格的遍历〔照 Lix VoxelUtils.cpp〕：沿边按 3D 体素步进登记、面内按格距撒点登记，登记格按核膨胀。
/// 格号 = 坐标 / 格长 −（坐标 &lt; 0），截断除法（与原版 toGridCoord 相同，负的整倍数也减 1）。
/// </summary>
internal sealed class VoxelGrid(long sizeX, long sizeY, long sizeZ)
{
    public long LowerX(long gx) => gx * sizeX;

    public long LowerY(long gy) => gy * sizeY;

    public long LowerZ(long gz) => gz * sizeZ;

    /// <summary>格在 XY 上的方块（左下角起、逆时针）。</summary>
    public Point2[] Square(VoxelCell c)
    {
        long x = LowerX(c.X), y = LowerY(c.Y);
        return [new(x, y), new(x + sizeX, y), new(x + sizeX, y + sizeY), new(x, y + sizeY)];
    }

    private static long ToGrid(long coord, long size) => (coord / size) - (coord < 0 ? 1 : 0);

    private VoxelCell ToCell(long x, long y, long z) => new(ToGrid(x, sizeX), ToGrid(y, sizeY), ToGrid(z, sizeZ));

    /// <summary>沿各环逐边登记（核为偶数的维先平移半格：XY 两维都非零才平移，Z 另加）〔照 walkDilatedPolygons、walkPolygons〕。</summary>
    public void WalkDilatedRings(IReadOnlyList<Point2[]> rings, long z, DilationKernel kernel, Func<VoxelCell, bool> visit)
    {
        long tx = (1 - (kernel.Size.X % 2)) * sizeX / 2;
        long ty = (1 - (kernel.Size.Y % 2)) * sizeY / 2;
        long tz = (1 - (kernel.Size.Z % 2)) * sizeZ / 2;
        bool shift = tx != 0 && ty != 0;
        Func<VoxelCell, bool> dilated = Dilate(kernel, visit);
        foreach (Point2[] ring in rings)
        {
            if (ring.Length == 0)
            {
                continue;
            }

            Point2 last = ring[^1];
            foreach (Point2 p in ring)
            {
                Point2 s = shift ? new Point2(last.X + tx, last.Y + ty) : last;
                Point2 e = shift ? new Point2(p.X + tx, p.Y + ty) : p;
                if (!WalkLine(s.X, s.Y, e.X, e.Y, z + tz, dilated))
                {
                    return;
                }

                last = p;
            }
        }
    }

    /// <summary>
    /// 面内撒点登记（一个连通块）〔照 walkDilatedAreas、_walkAreas、spreadDotsArea〕：平移 = 偶数核半格 − 半格（XY 两维都非零才平移），
    /// 以格距对齐直线各段的下端起按 y 为格长整数倍取点，点 + 半格落格。
    /// </summary>
    public void WalkDilatedArea(InfillGeometry geo, PolygonSet block, long z, DilationKernel kernel, Func<VoxelCell, bool> visit)
    {
        long tx = ((1 - (kernel.Size.X % 2)) * sizeX / 2) - (sizeX / 2);
        long ty = ((1 - (kernel.Size.Y % 2)) * sizeY / 2) - (sizeY / 2);
        long tz = ((1 - (kernel.Size.Z % 2)) * sizeZ / 2) - (sizeZ / 2);
        PolygonSet area = tx != 0 && ty != 0 ? Translate(geo, block, tx, ty) : block;
        Func<VoxelCell, bool> dilated = Dilate(kernel, visit);
        foreach (Point2[] line in InfillGenerator.AlignedSolidSegments(geo, area, sizeX))
        {
            if (line.Length < 2)
            {
                continue;
            }

            Point2 a = line[0], b = line[1];
            if (a.Y > b.Y)
            {
                (a, b) = (b, a);
            }

            for (long y = a.Y - (a.Y % sizeY) - sizeY; y < b.Y; y += sizeY)
            {
                if (y < a.Y)
                {
                    continue;
                }

                if (!dilated(ToCell(a.X + (sizeX / 2), y + (sizeY / 2), z + tz)))
                {
                    return;
                }
            }
        }
    }

    /// <summary>3D 体素步进：每次跨出当前格最近的一面（并列取靠前的维），越过终点即停〔照 walkLine〕。</summary>
    private bool WalkLine(long sx, long sy, long ex, long ey, long z, Func<VoxelCell, bool> visit)
    {
        VoxelCell start = ToCell(sx, sy, z);
        VoxelCell end = ToCell(ex, ey, z);
        if (start == end)
        {
            return visit(start);
        }

        long dx = ex - sx, dy = ey - sy;
        long cx = start.X, cy = start.Y;
        while (true)
        {
            if (!visit(new VoxelCell(cx, cy, start.Z)))
            {
                return false;
            }

            int dim = -1;
            double best = double.MaxValue;
            if (dx != 0)
            {
                long boundary = LowerX(cx) + (dx > 0 ? sizeX : 0);
                double t = (boundary - sx) / (double)dx;
                if (t < best)
                {
                    best = t;
                    dim = 0;
                }
            }

            if (dy != 0)
            {
                long boundary = LowerY(cy) + (dy > 0 ? sizeY : 0);
                double t = (boundary - sy) / (double)dy;
                if (t < best)
                {
                    best = t;
                    dim = 1;
                }
            }

            if (dim < 0 || best > 1.0)
            {
                return true;
            }

            if (dim == 0)
            {
                cx += dx > 0 ? 1 : -1;
            }
            else
            {
                cy += dy > 0 ? 1 : -1;
            }
        }
    }

    private static Func<VoxelCell, bool> Dilate(DilationKernel kernel, Func<VoxelCell, bool> visit) => loc =>
    {
        foreach (VoxelCell rel in kernel.Cells)
        {
            if (!visit(new VoxelCell(loc.X + rel.X, loc.Y + rel.Y, loc.Z + rel.Z)))
            {
                return false;
            }
        }

        return true;
    };

    private static PolygonSet Translate(InfillGeometry geo, PolygonSet s, long dx, long dy)
    {
        var rings = new List<Point2[]>();
        foreach (Point2[] ring in InfillGeometry.Rings(s))
        {
            var moved = new Point2[ring.Length];
            for (int i = 0; i < ring.Length; i++)
            {
                moved[i] = new Point2(ring[i].X + dx, ring[i].Y + dy);
            }

            rings.Add(moved);
        }

        return rings.Count == 0 ? PolygonSet.Empty : geo.UnionRings(rings);
    }
}
