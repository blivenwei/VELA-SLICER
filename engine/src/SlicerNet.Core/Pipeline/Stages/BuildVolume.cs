using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Numerics;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Pipeline.Stages;

internal enum BuildVolumeType
{
    Invalid,
    Rectangle,
    Circle,
    Convex,
    Custom,
}

/// <summary>零件 / 实例与床的关系〔Lix：BuildVolume::ObjectState、ModelInstanceEPrintVolumeState〕。</summary>
internal enum VolumeState
{
    Inside,
    Colliding,
    Outside,
    Below,
}

internal enum InstanceVolumeState
{
    Inside,
    PartlyOutside,
    FullyOutside,
}

/// <summary>
/// 床型与越床判定照原版〔Lix BuildVolume.cpp、Model.cpp〕。坐标为 nm。原版的浮点比较按 mm 双精度照做：网格顶点取放置量化后的 nm（原版取 float 变换），边界上相差不足 1 µm 的情形可能不同。
/// </summary>
internal sealed class BuildVolume
{
    /// <summary>原版 SceneEpsilon 1e-4 mm〔BuildVolume.hpp〕。</summary>
    private const double SceneEpsilonMm = 1e-4;

    /// <summary>原版 SCALED_EPSILON² = 100²（nm²）〔libslic3r.h SCALED_EPSILON = scale_(1e-4)〕。</summary>
    private const double ScaledEpsilonSq = 100.0 * 100.0;

    private readonly Point2[] _hull;
    private readonly long _minX, _minY, _maxX, _maxY;
    private readonly double _heightMm;
    private readonly double _cx, _cy, _r;

    private BuildVolume(BuildVolumeType type, Point2[] hull, long minX, long minY, long maxX, long maxY, double heightMm, double cx, double cy, double r)
    {
        Type = type;
        _hull = hull;
        (_minX, _minY, _maxX, _maxY) = (minX, minY, maxX, maxY);
        _heightMm = heightMm;
        (_cx, _cy, _r) = (cx, cy, r);
    }

    public BuildVolumeType Type { get; }

    /// <summary>圆床的圆心与半径（mm；其他床型为 0）。</summary>
    internal (double X, double Y, double R) Circle => (_cx, _cy, _r);

    /// <summary>
    /// 由 <c>printable_area</c>（nm，原文次序）与 <c>printable_height</c>（nm）建床。原版会崩溃的退化床（转逆时针后不是 Rectangle / Circle、凸包面积为 0）
    /// 与少于 3 点的床返回 null：本引擎判 <c>BED_SHAPE</c>（原版前者崩溃 139、后者 −50，均不出件）。
    /// </summary>
    public static BuildVolume? Create(ReadOnlySpan<Point2> area, long heightNm)
    {
        if (area.Length < 3)
        {
            return null;
        }

        // 转逆时针〔Lix ClipperUtils.cpp make_counter_clockwise；Snapmaker_Orca.cpp〕。
        var pts = area.ToArray();
        if (SignedArea2(pts) < 0)
        {
            Array.Reverse(pts);
        }

        var list = new List<Point2>(pts);
        Point2[] hull = SlicePreparation.ConvexHull(list);
        long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
        foreach (Point2 p in hull)
        {
            (minX, maxX) = (Math.Min(minX, p.X), Math.Max(maxX, p.X));
            (minY, maxY) = (Math.Min(minY, p.Y), Math.Max(maxY, p.Y));
        }

        double heightMm = heightNm / 1e6;
        double area2 = (double)SignedArea2(pts) / 2.0;
        if (pts.Length >= 4 && Math.Abs(area2 - ((double)(maxX - minX) * (maxY - minY))) < ScaledEpsilonSq)
        {
            return new BuildVolume(BuildVolumeType.Rectangle, hull, minX, minY, maxX, maxY, heightMm, 0, 0, 0);
        }

        if (pts.Length > 3 && CircleRansac(pts) is { } c && IsCircle(pts, c))
        {
            return new BuildVolume(BuildVolumeType.Circle, hull, minX, minY, maxX, maxY, heightMm, c.X, c.Y, c.R);
        }

        double hullArea = hull.Length >= 3 ? (double)SignedArea2(hull) / 2.0 : 0;
        if (hullArea <= 0)
        {
            return null;
        }

        return new BuildVolume(hullArea - area2 < ScaledEpsilonSq ? BuildVolumeType.Convex : BuildVolumeType.Custom, hull, minX, minY, maxX, maxY, heightMm, 0, 0, 0);
    }

    /// <summary>
    /// 一个模型零件放置后（床坐标，nm）与床的关系〔Lix Model.cpp〕：XY 包围盒不与外扩 1e-4 mm 的床包围盒相交为 Outside；
    /// Rectangle 按 3D 包围盒（<c>volume_state_bbox</c>，不判床面以下，原版 Below 缺陷照留）；其余按网格顶点（<c>object_state</c>，裁去 z &lt; −1e-4 mm）。
    /// 包围盒任一维为 0 的零件返回 null（原版跳过）。
    /// </summary>
    public VolumeState? PartState(ReadOnlySpan<Point3> v, ReadOnlySpan<int> triangles)
    {
        if (v.IsEmpty)
        {
            return null;
        }

        long bx0 = long.MaxValue, by0 = long.MaxValue, bz0 = long.MaxValue, bx1 = long.MinValue, by1 = long.MinValue, bz1 = long.MinValue;
        foreach (Point3 p in v)
        {
            (bx0, bx1) = (Math.Min(bx0, p.X), Math.Max(bx1, p.X));
            (by0, by1) = (Math.Min(by0, p.Y), Math.Max(by1, p.Y));
            (bz0, bz1) = (Math.Min(bz0, p.Z), Math.Max(bz1, p.Z));
        }

        if (bx0 == bx1 || by0 == by1 || bz0 == bz1)
        {
            return null;
        }

        double e = SceneEpsilonMm;
        double x0 = Mm(_minX) - e, y0 = Mm(_minY) - e, x1 = Mm(_maxX) + e, y1 = Mm(_maxY) + e;
        if (!(Mm(bx0) <= x1 && Mm(bx1) >= x0 && Mm(by0) <= y1 && Mm(by1) >= y0))
        {
            return VolumeState.Outside;
        }

        if (Type == BuildVolumeType.Rectangle)
        {
            double zTop = _heightMm == 0 ? double.MaxValue : _heightMm + e;
            bool contains = x0 <= Mm(bx0) && Mm(bx1) <= x1 && y0 <= Mm(by0) && Mm(by1) <= y1 && Mm(bz1) <= zTop;
            if (contains)
            {
                return VolumeState.Inside;
            }

            bool intersects = x0 < Mm(bx1) && x1 > Mm(bx0) && y0 < Mm(by1) && y1 > Mm(by0) && double.MinValue < Mm(bz1) && zTop > Mm(bz0);
            return intersects ? VolumeState.Colliding : VolumeState.Outside;
        }

        return ObjectState(v, triangles);
    }

    public static InstanceVolumeState Combine(IEnumerable<VolumeState?> parts)
    {
        bool inside = false, outside = false;
        foreach (VolumeState? s in parts)
        {
            switch (s)
            {
                case VolumeState.Inside:
                    inside = true;
                    break;
                case VolumeState.Outside:
                    outside = true;
                    break;
                case VolumeState.Colliding:
                    inside = outside = true;
                    break;
            }
        }

        return inside && outside ? InstanceVolumeState.PartlyOutside : inside ? InstanceVolumeState.Inside : InstanceVolumeState.FullyOutside;
    }

    /// <summary>〔Lix BuildVolume.cpp object_state_templ，may_be_below_bed = true〕：顶点按 z 与 −1e-4 mm 比较分上下，下方的不判，跨平面的边取交点。</summary>
    private VolumeState ObjectState(ReadOnlySpan<Point3> v, ReadOnlySpan<int> triangles)
    {
        const double worldMinZ = -SceneEpsilonMm;
        var sides = new sbyte[v.Length];
        int numAbove = 0, numInside = 0;
        for (int i = 0; i < v.Length; i++)
        {
            double z = Mm(v[i].Z);
            sbyte s = (sbyte)(z > worldMinZ ? 1 : z < worldMinZ ? -1 : 0);
            sides[i] = s;
            if (s >= 0)
            {
                numAbove++;
                if (IsInside(Mm(v[i].X), Mm(v[i].Y), z))
                {
                    numInside++;
                }
            }
        }

        if (numAbove == 0)
        {
            return VolumeState.Below;
        }

        bool inside = numInside > 0;
        bool outside = numInside < numAbove;
        if (numAbove < v.Length && !(inside && outside))
        {
            for (int t = 0; t + 2 < triangles.Length; t += 3)
            {
                int a = triangles[t], b = triangles[t + 1], c = triangles[t + 2];
                int lo = Math.Min(sides[a], Math.Min(sides[b], sides[c]));
                int hi = Math.Max(sides[a], Math.Max(sides[b], sides[c]));
                if (lo >= 0 || hi <= 0)
                {
                    continue;
                }

                ReadOnlySpan<int> idx = [a, b, c];
                int prev = 2;
                for (int k = 0; k < 3; k++)
                {
                    if (sides[idx[prev]] * sides[idx[k]] == -1)
                    {
                        Point3 p1 = v[idx[prev]], p2 = v[idx[k]];
                        double z1 = Mm(p1.Z), z2 = Mm(p2.Z);
                        double f = (worldMinZ - z1) / (z2 - z1);
                        double x = Mm(p1.X) + ((Mm(p2.X) - Mm(p1.X)) * f), y = Mm(p1.Y) + ((Mm(p2.Y) - Mm(p1.Y)) * f);
                        if (IsInside(x, y, worldMinZ))
                        {
                            inside = true;
                        }
                        else
                        {
                            outside = true;
                        }
                    }

                    prev = k;
                }

                if (inside && outside)
                {
                    break;
                }
            }
        }

        return inside ? (outside ? VolumeState.Colliding : VolumeState.Inside) : VolumeState.Outside;
    }

    /// <summary>
    /// 床型谓词〔Lix BuildVolume.cpp〕：Circle 为 |xy − c|² &lt; (r + 1e-4)²（严格）；Convex / Custom 为点在闭凸包内（原版外扩的 eps 未缩放，等于不外扩）；
    /// <c>printable_height</c> 非 0 时另要 z &lt; h + 1e-4。
    /// </summary>
    private bool IsInside(double x, double y, double z)
    {
        if (_heightMm != 0 && !(z < _heightMm + SceneEpsilonMm))
        {
            return false;
        }

        if (Type == BuildVolumeType.Circle)
        {
            // 原版把 SceneEpsilon 加在缩放后的半径上再换回 mm（BuildVolume.cpp unscaled(radius + SceneEpsilon)），实际只多 1e-10 mm。
            double dx = x - _cx, dy = y - _cy, r = _r + (SceneEpsilonMm * 1e-6);
            return (dx * dx) + (dy * dy) < r * r;
        }

        ConversionResult px = LengthConversion.FromMm(x), py = LengthConversion.FromMm(y);
        return px.IsOk && py.IsOk && BedGeometry.InsideOrOn(_hull, new Point2(px.Value, py.Value));
    }

    private static bool IsCircle(Point2[] pts, (double X, double Y, double R) c)
    {
        // 〔Lix BuildVolume.cpp〕：各顶点离圆 ≤ 0.005 mm，各边中点内凹 ≤ 3 mm。
        Point2 prev = pts[^1];
        foreach (Point2 p in pts)
        {
            double px = Mm(p.X), py = Mm(p.Y);
            double mx = (0.5 * (Mm(prev.X) + px)) - c.X, my = (0.5 * (Mm(prev.Y) + py)) - c.Y;
            if (Math.Abs(Math.Sqrt(((px - c.X) * (px - c.X)) + ((py - c.Y) * (py - c.Y))) - c.R) > 0.005 || c.R - Math.Sqrt((mx * mx) + (my * my)) > 3.0)
            {
                return false;
            }

            prev = p;
        }

        return true;
    }

    /// <summary>
    /// 〔Lix Geometry/Circle.cpp circle_ransac，iterations = 20；官方 2.4.1 同〕：缺省种子的 mt19937，每轮按 MSVC STL <c>std::sample</c>
    /// （选择抽样，<c>_Rng_from_urng</c> 取模、顶段重抽，选够 3 点后仍逐个取数，<see cref="MsvcStl.SampleSelection"/>）取 3 点求外心，
    /// 半径取各点距离的平均，取最大偏差最小者。
    /// </summary>
    private static (double X, double Y, double R)? CircleRansac(Point2[] pts)
    {
        var rng = new Mt19937();
        (double X, double Y, double R)? best = null;
        double errMin = double.MaxValue;
        Span<int> sample = stackalloc int[3];
        for (int iter = 0; iter < 20; iter++)
        {
            MsvcStl.SampleSelection(pts.Length, 3, sample, rng.Next, 32);

            (double cx, double cy) = CircleCenter(pts[sample[0]], pts[sample[1]], pts[sample[2]]);
            double sum = 0;
            foreach (Point2 p in pts)
            {
                sum += Math.Sqrt(((Mm(p.X) - cx) * (Mm(p.X) - cx)) + ((Mm(p.Y) - cy) * (Mm(p.Y) - cy)));
            }

            double r = sum / pts.Length;
            double err = 0;
            foreach (Point2 p in pts)
            {
                err = Math.Max(err, Math.Abs(Math.Sqrt(((Mm(p.X) - cx) * (Mm(p.X) - cx)) + ((Mm(p.Y) - cy) * (Mm(p.Y) - cy))) - r));
            }

            if (err < errMin)
            {
                errMin = err;
                best = (cx, cy, r);
            }
        }

        return best;
    }

    /// <summary>〔Lix Geometry/Circle.hpp circle_center，epsilon = EPSILON 1e-4〕：共线时取相距最远两点的中点。</summary>
    private static (double X, double Y) CircleCenter(Point2 pa, Point2 pb, Point2 pc)
    {
        double ax = Mm(pa.X), ay = Mm(pa.Y);
        double bx = Mm(pb.X) - ax, by = Mm(pb.Y) - ay, cx = Mm(pc.X) - ax, cy = Mm(pc.Y) - ay;
        double lb = (bx * bx) + (by * by), lc = (cx * cx) + (cy * cy);
        double d = (bx * cy) - (by * cx);
        if (Math.Abs(d) < 1e-4)
        {
            double dx = Mm(pc.X) - Mm(pb.X), dy = Mm(pc.Y) - Mm(pb.Y);
            double lbc = (dx * dx) + (dy * dy);
            return lb > lc && lb > lbc ? (0.5 * (ax + Mm(pb.X)), 0.5 * (ay + Mm(pb.Y)))
                : lc > lb && lc > lbc ? (0.5 * (ax + Mm(pc.X)), 0.5 * (ay + Mm(pc.Y)))
                : (0.5 * (Mm(pb.X) + Mm(pc.X)), 0.5 * (Mm(pb.Y) + Mm(pc.Y)));
        }

        double vx = (lc * bx) - (lb * cx), vy = (lc * by) - (lb * cy);
        return (ax + (-vy / (2 * d)), ay + (vx / (2 * d)));
    }

    private static double Mm(long nm) => nm / 1e6;

    private static Int128 SignedArea2(ReadOnlySpan<Point2> p)
    {
        Int128 a = 0;
        for (int i = 0; i < p.Length; i++)
        {
            Point2 u = p[i], w = p[(i + 1) % p.Length];
            a += ((Int128)u.X * w.Y) - ((Int128)w.X * u.Y);
        }

        return a;
    }

    /// <summary>std::mt19937（缺省种子 5489）。</summary>
    private sealed class Mt19937
    {
        private readonly uint[] _mt = new uint[624];
        private int _i;

        public Mt19937()
        {
            _mt[0] = 5489u;
            for (int k = 1; k < 624; k++)
            {
                _mt[k] = (uint)((1812433253u * (_mt[k - 1] ^ (_mt[k - 1] >> 30))) + (uint)k);
            }

            _i = 624;
        }

        public ulong Next()
        {
            if (_i >= 624)
            {
                for (int k = 0; k < 624; k++)
                {
                    uint y = (_mt[k] & 0x80000000u) | (_mt[(k + 1) % 624] & 0x7fffffffu);
                    _mt[k] = _mt[(k + 397) % 624] ^ (y >> 1) ^ ((y & 1u) != 0 ? 0x9908b0dfu : 0u);
                }

                _i = 0;
            }

            uint x = _mt[_i++];
            x ^= x >> 11;
            x ^= (x << 7) & 0x9d2c5680u;
            x ^= (x << 15) & 0xefc60000u;
            x ^= x >> 18;
            return x;
        }

    }
}
