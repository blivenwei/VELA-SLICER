using System;
using System.Collections.Generic;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Geo.Region;

/// <summary>绕一点的精确角序。方向向量分量 |dx|,|dy| &lt; 2^32，叉积 &lt; 2^65，用 Int128。角度从 +x 方向（含）开始逆时针递增，[0°, 360°)：先按半平面（上半含 +x 轴、下半含 −x 轴），再按叉积。</summary>
internal static class AngularOrder
{
    /// <summary>0：角度 ∈ [0°, 180°)；1：∈ [180°, 360°)。前置条件：方向非零。</summary>
    public static int Half(long dx, long dy) => dy > 0 || (dy == 0 && dx > 0) ? 0 : 1;

    /// <summary>比较两个非零方向的角度；同向（共线且同侧）返回 0。</summary>
    public static int Compare(long ax, long ay, long bx, long by)
    {
        int ha = Half(ax, ay);
        int hb = Half(bx, by);
        if (ha != hb)
        {
            return ha < hb ? -1 : 1;
        }

        Int128 cross = Math.BigMul(ax, by) - Math.BigMul(ay, bx);
        return cross > 0 ? -1 : cross < 0 ? 1 : 0;
    }

    /// <summary>两个方向是否同向（共线且同侧）。</summary>
    public static bool SameDirection(long ax, long ay, long bx, long by) =>
        Math.BigMul(ax, by) == Math.BigMul(ay, bx) && (Math.Sign(ax) == Math.Sign(bx)) && (Math.Sign(ay) == Math.Sign(by));
}

/// <summary>有理点 (X / Den, Y / Den)，Den &gt; 0。用于扫描中的交叉点。交叉点的分子 &lt; 2^98、分母 &lt; 2^65，与格点比较在 Int128 内；两个交叉点之间的比较交叉相乘约 2^163，用 256
/// 位乘积比较 <see cref="WideProduct"/>（定宽，无分配）。</summary>
internal readonly record struct RationalPoint(Int128 X, Int128 Y, Int128 Den)
{
    public static RationalPoint Of(Point2 p) => new(p.X, p.Y, 1);

    public bool IsLattice => Den == 1;

    public Point2 AsLattice => new((long)X, (long)Y);

    /// <summary>两条 ProperCross 线段的精确交点。</summary>
    public static RationalPoint Crossing(Point2 a0, Point2 a1, Point2 b0, Point2 b1)
    {
        long dax = a1.X - a0.X;
        long day = a1.Y - a0.Y;
        long dbx = b1.X - b0.X;
        long dby = b1.Y - b0.Y;
        long wx = b0.X - a0.X;
        long wy = b0.Y - a0.Y;
        Int128 den = Math.BigMul(dax, dby) - Math.BigMul(day, dbx);
        Int128 num = Math.BigMul(wx, dby) - Math.BigMul(wy, dbx);
        if (den < 0)
        {
            den = -den;
            num = -num;
        }

        Int128 x = ((Int128)a0.X * den) + ((Int128)dax * num);
        Int128 y = ((Int128)a0.Y * den) + ((Int128)day * num);

        // 约分到最简（用于"同一点"的判定只需交叉相乘，但格点交叉以 Den = 1 表示，便于与事件点直接比较）。
        Int128 g = Gcd(Gcd(Int128.Abs(x), Int128.Abs(y)), den);
        if (g > 1)
        {
            x /= g;
            y /= g;
            den /= g;
        }

        return new RationalPoint(x, y, den);
    }

    /// <summary>约分到最简（分母规范为正）；格点得 Den = 1。</summary>
    public static RationalPoint Reduce(Int128 x, Int128 y, Int128 den)
    {
        if (den < 0)
        {
            (x, y, den) = (-x, -y, -den);
        }

        Int128 g = Gcd(Gcd(Int128.Abs(x), Int128.Abs(y)), den);
        return g > 1 ? new RationalPoint(x / g, y / g, den / g) : new RationalPoint(x, y, den);
    }

    /// <summary>按点序（先 x 后 y）比较。</summary>
    public static int Compare(in RationalPoint a, in RationalPoint b)
    {
        if (a.Den == b.Den)
        {
            int c = a.X.CompareTo(b.X);
            return c != 0 ? c : a.Y.CompareTo(b.Y);
        }

        if (a.IsLattice || b.IsLattice)
        {
            // 格点坐标 &lt; 2^31，乘以另一分母 &lt; 2^65：&lt; 2^96，Int128 内精确。
            Int128 ax = a.X * b.Den;
            Int128 bx = b.X * a.Den;
            int c = ax.CompareTo(bx);
            if (c != 0)
            {
                return c;
            }

            return (a.Y * b.Den).CompareTo(b.Y * a.Den);
        }

        int cx = WideProduct.CompareProducts(a.X, b.Den, b.X, a.Den);
        return cx != 0 ? cx : WideProduct.CompareProducts(a.Y, b.Den, b.Y, a.Den);
    }

    /// <summary>该点是否落在闭线段 ab 上（精确）。</summary>
    public bool OnClosedSegment(Point2 a, Point2 b)
    {
        if (IsLattice)
        {
            Point2 p = AsLattice;
            return Predicates.Orient(a, b, p) == 0
                && p.X >= Math.Min(a.X, b.X) && p.X <= Math.Max(a.X, b.X)
                && p.Y >= Math.Min(a.Y, b.Y) && p.Y <= Math.Max(a.Y, b.Y);
        }

        // cross((b − a), (q − a))·Den：因子 &lt; 2^33 与 &lt; 2^99，乘积约 2^132，用 256 位比较。
        Int128 ex = X - ((Int128)a.X * Den);
        Int128 ey = Y - ((Int128)a.Y * Den);
        if (WideProduct.CompareProducts(b.X - a.X, ey, b.Y - a.Y, ex) != 0)
        {
            return false;
        }

        return X >= Math.Min(a.X, b.X) * Den && X <= Math.Max(a.X, b.X) * Den
            && Y >= Math.Min(a.Y, b.Y) * Den && Y <= Math.Max(a.Y, b.Y) * Den;
    }

    private static Int128 Gcd(Int128 a, Int128 b)
    {
        while (b != 0)
        {
            (a, b) = (b, a % b);
        }

        return a;
    }
}

/// <summary>Point2 的字典序结构体比较器（热路径排序用）。</summary>
internal readonly struct PointComparer : IComparer<Point2>
{
    public int Compare(Point2 x, Point2 y) => x.CompareTo(y);
}
