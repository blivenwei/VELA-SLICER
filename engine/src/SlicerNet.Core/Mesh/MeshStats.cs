using System;
using System.Numerics;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Mesh;

/// <summary>
/// 每零件网格统计：三角形数、整数包围盒、精确散度体积（六倍体积整数）、无向边计数。
/// 全部整数精确，与线程数、调用次序无关。
/// </summary>
public sealed record MeshStats(
    int TriangleCount,
    BoundingBox3 Bounds,
    BigInteger SixVolumeNm3,
    long BoundaryEdges,
    long ManifoldEdges,
    long NonManifoldEdges)
{
    /// <summary>无边界边、无非流形边。</summary>
    public bool Closed => BoundaryEdges == 0 && NonManifoldEdges == 0 && TriangleCount > 0;

    /// <summary>体积 mm³，按"最近，中点向 +∞"一次舍入到 <paramref name="decimals"/> 位小数的缩放整数（单位 10^-decimals mm³）。</summary>
    public BigInteger VolumeScaled(int decimals)
    {
        // V = S / 6 nm³ = S / (6·10^18) mm³；缩放后 = S·10^d / (6·10^18)。
        BigInteger num = SixVolumeNm3 * BigInteger.Pow(10, decimals);
        BigInteger den = 6 * BigInteger.Pow(10, 18);
        BigInteger q = BigInteger.DivRem((num * 2) + den, den * 2, out BigInteger r);
        return r.Sign < 0 ? q - 1 : q;
    }

    public static MeshStats Compute(PlacedMesh mesh)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        int[] tri = mesh.Triangles;
        Point3[] v = mesh.Vertices;

        BoundingBox3 box = BoundingBox3.Empty;
        foreach (int i in tri)
        {
            box = box.Include(v[i]);
        }

        BigInteger six = box.IsEmpty ? BigInteger.Zero : SixVolume(v, tri, box.Min);
        (long boundary, long manifold, long nonManifold) = CountEdges(tri);
        return new MeshStats(tri.Length / 3, box, six, boundary, manifold, nonManifold);
    }

    /// <summary>
    /// 精确六倍体积与包围盒（以包围盒最小角为参考点，整数精确），供零件胜负表。与 <see cref="Compute"/> 同一算法。
    /// </summary>
    internal static (BigInteger SixVolume, BoundingBox3 Bounds) SixVolumeAndBounds(Point3[] v, int[] tri)
    {
        ArgumentNullException.ThrowIfNull(v);
        ArgumentNullException.ThrowIfNull(tri);
        BoundingBox3 box = BoundingBox3.Empty;
        foreach (int i in tri)
        {
            box = box.Include(v[i]);
        }

        return (box.IsEmpty ? BigInteger.Zero : SixVolume(v, tri, box.Min), box);
    }

    // Σ a·(b × c)，以包围盒最小角为参考点。跨度 < 2^32 时每项 < 6·2^96，Int128 分块累加；否则 BigInteger。
    private static BigInteger SixVolume(Point3[] v, int[] tri, Point3 o)
    {
        BigInteger total = BigInteger.Zero;
        Int128 chunk = Int128.Zero;
        int inChunk = 0;
        const int ChunkSize = 1 << 26;
        for (int t = 0; t < tri.Length; t += 3)
        {
            Point3 a = v[tri[t]], b = v[tri[t + 1]], c = v[tri[t + 2]];
            Int128 ax = (Int128)a.X - o.X, ay = (Int128)a.Y - o.Y, az = (Int128)a.Z - o.Z;
            Int128 bx = (Int128)b.X - o.X, by = (Int128)b.Y - o.Y, bz = (Int128)b.Z - o.Z;
            Int128 cx = (Int128)c.X - o.X, cy = (Int128)c.Y - o.Y, cz = (Int128)c.Z - o.Z;
            if (Fits32(ax) && Fits32(ay) && Fits32(az) && Fits32(bx) && Fits32(by) && Fits32(bz) && Fits32(cx) && Fits32(cy) && Fits32(cz))
            {
                chunk += (ax * ((by * cz) - (bz * cy))) + (ay * ((bz * cx) - (bx * cz))) + (az * ((bx * cy) - (by * cx)));
                if (++inChunk == ChunkSize)
                {
                    total += (BigInteger)chunk;
                    chunk = Int128.Zero;
                    inChunk = 0;
                }
            }
            else
            {
                BigInteger bax = (BigInteger)ax, bay = (BigInteger)ay, baz = (BigInteger)az;
                BigInteger bbx = (BigInteger)bx, bby = (BigInteger)by, bbz = (BigInteger)bz;
                BigInteger bcx = (BigInteger)cx, bcy = (BigInteger)cy, bcz = (BigInteger)cz;
                total += (bax * ((bby * bcz) - (bbz * bcy))) + (bay * ((bbz * bcx) - (bbx * bcz))) + (baz * ((bbx * bcy) - (bby * bcx)));
            }
        }

        return total + (BigInteger)chunk;
    }

    private static bool Fits32(Int128 d) => d >= 0 && d < ((Int128)1 << 32);

    // 无向边按 (较小下标, 较大下标) 排序后计数；不用哈希容器。重复下标构成的零长边不计。
    internal static (long Boundary, long Manifold, long NonManifold) CountEdges(int[] tri)
    {
        var keys = new ulong[tri.Length];
        int n = 0;
        for (int t = 0; t < tri.Length; t += 3)
        {
            for (int e = 0; e < 3; e++)
            {
                uint p = (uint)tri[t + e], q = (uint)tri[t + ((e + 1) % 3)];
                if (p == q)
                {
                    continue;
                }

                ulong lo = Math.Min(p, q), hi = Math.Max(p, q);
                keys[n++] = (lo << 32) | hi;
            }
        }

        Span<ulong> span = keys.AsSpan(0, n);
        StableSort.Sort(span);
        long boundary = 0, manifold = 0, nonManifold = 0;
        int i = 0;
        while (i < n)
        {
            int j = i;
            while (j < n && span[j] == span[i])
            {
                j++;
            }

            int count = j - i;
            if (count == 1)
            {
                boundary++;
            }
            else if (count == 2)
            {
                manifold++;
            }
            else
            {
                nonManifold++;
            }

            i = j;
        }

        return (boundary, manifold, nonManifold);
    }
}
