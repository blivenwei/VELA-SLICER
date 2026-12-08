using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Infill.Lightning;

/// <summary>
/// 闪电填充用到的小工具：点哈希、64 位梅森旋转、与参照引擎同一走法的稳定排序、二维小运算。
/// 原版的若干取舍依赖这些细节（排序比较器不满足严格弱序、分叉次序由按点播种的随机数决定），为出件一致按同一定义自写。
/// </summary>
internal static class LightningSupport
{
    /// <summary>原版点哈希（(89·31 + x)·31 + y，64 位回绕）。</summary>
    public static ulong Hash(Point2 p) => unchecked((ulong)((((89L * 31) + p.X) * 31) + p.Y));

    public static long RoundAway(double v) => v >= 0 ? (long)Math.Floor(v + 0.5) : -(long)Math.Floor(-v + 0.5);

    public static long Norm(long dx, long dy) => (long)Math.Sqrt(((double)dx * dx) + ((double)dy * dy));

    public static Point2 Scaled(long dx, long dy, double m)
    {
        double n = Math.Sqrt(((double)dx * dx) + ((double)dy * dy));
        if (n == 0)
        {
            return new Point2(0, 0);
        }

        return new Point2((long)(dx / n * m), (long)(dy / n * m));
    }

    public static double SegmentDistance2(Point2 p, Point2 a, Point2 b, out Point2 nearest)
    {
        double vx = b.X - a.X, vy = b.Y - a.Y;
        double ax = p.X - a.X, ay = p.Y - a.Y;
        double l2 = (vx * vx) + (vy * vy);
        if (l2 == 0)
        {
            nearest = a;
            return (ax * ax) + (ay * ay);
        }

        double t = ((ax * vx) + (ay * vy)) / l2;
        if (t <= 0)
        {
            nearest = a;
            return (ax * ax) + (ay * ay);
        }

        if (t >= 1)
        {
            nearest = b;
            double bx = p.X - b.X, by = p.Y - b.Y;
            return (bx * bx) + (by * by);
        }

        nearest = new Point2((long)(a.X + (t * vx)), (long)(a.Y + (t * vy)));
        double ex = (t * vx) - ax, ey = (t * vy) - ay;
        return (ex * ex) + (ey * ey);
    }

    public static double LineDistance2(Point2 p, Point2 a, Point2 b) => SegmentDistance2(p, a, b, out _);
}

internal sealed class MersenneTwister64
{
    private const int N = 312;
    private const int M = 156;
    private const ulong MatrixA = 0xB5026F5AA96619E9UL;
    private const ulong Upper = 0xFFFFFFFF80000000UL;
    private const ulong Lower = 0x7FFFFFFFUL;
    private readonly ulong[] _mt = new ulong[N];
    private int _index;

    public MersenneTwister64(ulong seed)
    {
        _mt[0] = seed;
        for (int i = 1; i < N; i++)
        {
            _mt[i] = unchecked((6364136223846793005UL * (_mt[i - 1] ^ (_mt[i - 1] >> 62))) + (ulong)i);
        }

        _index = N;
    }

    public ulong Next()
    {
        if (_index >= N)
        {
            for (int i = 0; i < N; i++)
            {
                ulong x = (_mt[i] & Upper) | (_mt[(i + 1) % N] & Lower);
                ulong xa = x >> 1;
                if ((x & 1) != 0)
                {
                    xa ^= MatrixA;
                }

                _mt[i] = _mt[(i + M) % N] ^ xa;
            }

            _index = 0;
        }

        ulong y = _mt[_index++];
        y ^= (y >> 29) & 0x5555555555555555UL;
        y ^= (y << 17) & 0x71D67FFFEDA60000UL;
        y ^= (y << 37) & 0xFFF7EEE000000000UL;
        y ^= y >> 43;
        return y;
    }
}
