using System;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Infill;

/// <summary>
/// 填充方向（S-FIL-000）。θ 为 binary64 度数；45° 整数倍查精确值表，其余取平台三角函数。t = (cos, sin) 为沿线方向，n = (−t_y, t_x) 为法向。
/// 写成 n = (A_x, A_y)·2^E（公共指数 E ≤ 0），则法向坐标 λ = 2^E·λ̂，λ̂(p) = A_x·x + A_y·y 为整数，沿线坐标 μ̂(p) = A_y·x − A_x·y；
/// 全部线位置与交点在 λ̂ / μ̂ 单位下为精确有理数。
/// </summary>
public readonly struct FillDirection
{
    public static readonly double HalfSqrt2 = BitConverter.Int64BitsToDouble(0x3FE6A09E667F3BCD);

    private FillDirection(double degrees, double tx, double ty)
    {
        Degrees = degrees;
        Tx = tx == 0 ? 0.0 : tx;
        Ty = ty == 0 ? 0.0 : ty;
        double nx = -Ty;
        double ny = Tx;
        Exact.Decompose(nx, out long mx, out int ex);
        Exact.Decompose(ny, out long my, out int ey);
        int e = int.MaxValue;
        if (mx != 0)
        {
            e = Math.Min(e, ex);
        }

        if (my != 0)
        {
            e = Math.Min(e, ey);
        }

        if (e == int.MaxValue)
        {
            throw new ArgumentException("degenerate direction vector", nameof(degrees));
        }

        // 位宽前提（Exact）：|A| < 2^63、K = 2^−E ≤ 2^64。分量 |n| ≤ 1，m 为奇数，故 E ≤ 0。
        // 按实际位长判（m 的位长 + 左移位数 ≤ 63）。
        e = Math.Min(e, 0);
        int sx = mx == 0 ? 0 : ex - e;
        int sy = my == 0 ? 0 : ey - e;
        if (-e > 64 || BitLength(mx) + sx > 63 || BitLength(my) + sy > 63)
        {
            throw new ArgumentOutOfRangeException(nameof(degrees), "fill angle too close to an axis for the exact 128-bit path");
        }

        Ax = (Int128)mx << sx;
        Ay = (Int128)my << sy;
        Exponent = e;
        Scale = Int128.One << -e;
    }

    /// <summary>角度（度，binary64）。</summary>
    public double Degrees { get; }

    /// <summary>沿线方向 t 的分量（binary64）。</summary>
    public double Tx { get; }

    public double Ty { get; }

    /// <summary>法向 n 的整数分量（n = (Ax, Ay)·2^Exponent）。</summary>
    internal Int128 Ax { get; }

    internal Int128 Ay { get; }

    internal int Exponent { get; }

    /// <summary>2^−Exponent：1 nm 在 λ̂ 单位下的长度。</summary>
    internal Int128 Scale { get; }

    private static int BitLength(long m) => m == 0 ? 0 : 64 - System.Numerics.BitOperations.LeadingZeroCount((ulong)Math.Abs(m));

    public static FillDirection Of(double degrees)
    {
        if (!double.IsFinite(degrees))
        {
            throw new ArgumentOutOfRangeException(nameof(degrees), "angle must be finite");
        }

        if (degrees % 45.0 == 0)
        {
            double r = (degrees / 45.0) % 8.0;
            if (r < 0)
            {
                r += 8.0;
            }

            double h = HalfSqrt2;
            (double tx, double ty) = (int)r switch
            {
                0 => (1.0, 0.0),
                1 => (h, h),
                2 => (0.0, 1.0),
                3 => (-h, h),
                4 => (-1.0, 0.0),
                5 => (-h, -h),
                6 => (0.0, -1.0),
                _ => (h, -h),
            };
            return new FillDirection(degrees, tx, ty);
        }

        double rad = degrees * Math.PI / 180.0;
        try
        {
            return new FillDirection(degrees, Math.Cos(rad), Math.Sin(rad));
        }
        catch (ArgumentOutOfRangeException)
        {
            // 离坐标轴太近、128 位精确路径放不下（|θ − k·90°| 极小）：收回到最近的 90° 整倍数
            // （原版任意角度照转〔Lix Fill/Fill.cpp〕，误差远小于原版旋转后的整数取整）。
            return Of(Math.Floor((degrees / 90.0) + 0.5) * 90.0);
        }
    }

    /// <summary>λ̂(p) = A_x·x + A_y·y。</summary>
    internal Int128 Lambda(Point2 p) => (Ax * p.X) + (Ay * p.Y);

    /// <summary>μ̂(p) = A_y·x − A_x·y（t = (n_y, −n_x)）。</summary>
    internal Int128 Mu(Point2 p) => (Ay * p.X) - (Ax * p.Y);
}
