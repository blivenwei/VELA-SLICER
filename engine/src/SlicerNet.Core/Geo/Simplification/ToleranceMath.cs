using System;

namespace SlicerNet.Core.Geo.Simplification;

/// <summary>点到线段距离与容差的精确比较。全域只用 Int128 / UInt128，不溢出、不依赖坐标大小。</summary>
internal static class ToleranceMath
{
    public const long MaxTolerance = 10_000_000;

    private static readonly UInt128 CrossLimit = UInt128.One << 56;

    /// <summary>dist(p, 闭线段 uw) ≤ tol。前置条件：坐标在允许域内，0 ≤ tol ≤ 10^7。</summary>
    public static bool WithinTolerance(Point2 p, Point2 u, Point2 w, long tol)
    {
        UInt128 tol2 = (UInt128)Math.BigMul(tol, tol);
        long px = p.X - u.X;
        long py = p.Y - u.Y;
        if (u == w)
        {
            return Square(px, py) <= tol2;
        }

        long dx = w.X - u.X;
        long dy = w.Y - u.Y;
        Int128 t = Math.BigMul(px, dx) + Math.BigMul(py, dy);
        if (t <= Int128.Zero)
        {
            return Square(px, py) <= tol2; // 投影落在 u 之外
        }

        Int128 len2 = Math.BigMul(dx, dx) + Math.BigMul(dy, dy);
        if (t >= len2)
        {
            return Square(p.X - w.X, p.Y - w.Y) <= tol2; // 投影落在 w 之外
        }

        Int128 cross = Math.BigMul(px, dy) - Math.BigMul(py, dx);
        UInt128 c = (UInt128)(cross < Int128.Zero ? -cross : cross);
        if (c >= CrossLimit)
        {
            return false; // c² ≥ 2^112 > tol²·|w−u|²（精确的提前判定）
        }

        return c * c <= tol2 * (UInt128)len2;
    }

    private static UInt128 Square(long x, long y) => (UInt128)Math.BigMul(x, x) + (UInt128)Math.BigMul(y, y);
}
