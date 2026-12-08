using System;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Geo.Region;

/// <summary>
/// 闭合区域偏置的原始偏置曲线（Chen &amp; McMains 2005）。输入为规范环（每条有向边的填充侧在左：外 CCW、孔 CW）。每条边沿外法向（右侧）平移 d；在每个顶点处：
/// - 相对偏置方向的凸角（转向 × sign(d) &gt; 0）：按连接方式补角——miter（超限退回到距原顶点 |d| 的方切）、
///   square（垂直于角平分线、距原顶点 |d|）、round（圆心为原顶点、半径 |d| 的圆弧，离散见下）；
/// - 凹角：经原顶点连接（p + d·n_in → p → p + d·n_out），由随后的并集按卷绕数消解；
/// - 共线：两条平移边相接，只输出一个点。
/// 随后由 Clipper2 以 Positive 规则做单组并集（卷绕数 &gt; 0 的区域即偏置结果），再进入 P4–P6。
///
/// **圆弧离散**：整圆段数 n = clamp(⌈π / arccos(1 − t/r)⌉, 8, 4096)，t 为夹取后的圆弧容差，
/// 角度 θ 的圆弧取 k = max(1, ⌈θ·n / 2π⌉) 段、k + 1 个点（含两端，都在圆上）。**平坦连接**：若该角的 miter 顶点到理想圆弧的距离
/// e = r·(sec(θ/2) − 1) ≤ 1 nm（允许离散顶点到圆弧 ≤ 1 nm + 矢高，这里只用其中与矢高无关的 1 nm），圆弧以 miter 顶点一个点表示。
/// square 连接同理：截断线（到原顶点 |d|）与 miter 顶点之间的距离也是 e，e ≤ 1 nm 时以 miter 顶点表示（在单次偏置 2.5 nm 的预算内）。
/// 这一条消除了连续 round 偏置中每一步把每个顶点变成两个点、圆弧被逐步二分的指数增长。
///
/// 浮点位置：单位法向、miter / 方切 / 圆弧点用 double 计算，立即按 <see cref="Rounding.HalfUp"/> 精确取整到格点
/// （先把 double 精确分解为尾数 · 2^指数）；拓扑仍由并集之后的精确步骤决定。
/// </summary>
internal static class RawOffsetCurve
{
    /// <summary>平坦连接的阈值：miter 顶点到理想圆弧的距离（nm）。</summary>
    internal const double FlatJoinLimitNm = 1.0;

    /// <summary>生成原始偏置曲线到 <paramref name="output"/>（坐标可以超出允许域：越域只在并集之后检查）。</summary>
    public static void Build(RingBuffer rings, long delta, JoinKind join, double miterLimit, double arcTolerance, RingBuffer output)
    {
        output.Clear();
        double d = delta;
        double r = Math.Abs(d);
        int fullCircle = SegmentsPerCircle(r, arcTolerance);
        for (int ri = 0; ri < rings.RingCount; ri++)
        {
            ReadOnlySpan<Point2> ring = rings.Ring(ri);
            int n = ring.Length;
            output.BeginRing();
            for (int i = 0; i < n; i++)
            {
                Point2 prev = ring[i == 0 ? n - 1 : i - 1];
                Point2 v = ring[i];
                Point2 next = ring[i + 1 == n ? 0 : i + 1];
                (double ax, double ay) = Unit(prev, v);
                (double bx, double by) = Unit(v, next);

                // 外法向 = 前进方向的右侧（填充在左）。
                double n1x = ay, n1y = -ax, n2x = by, n2y = -bx;
                int turn = Predicates.Orient(prev, v, next); // 精确：&gt; 0 左转（区域的凸顶点）
                double p1x = v.X + (d * n1x), p1y = v.Y + (d * n1y);
                double p2x = v.X + (d * n2x), p2y = v.Y + (d * n2y);
                if (turn == 0)
                {
                    // 共线（规范环中只有接触点会共线）：两条平移边在 p 处相接。
                    output.Add(Round(p1x, p1y));
                    continue;
                }

                bool convexForOffset = (turn > 0) == (delta > 0);
                if (!convexForOffset)
                {
                    output.Add(Round(p1x, p1y));
                    output.Add(v);
                    output.Add(Round(p2x, p2y));
                    continue;
                }

                double cosTheta = Math.Clamp((ax * bx) + (ay * by), -1.0, 1.0); // 转角 θ 的余弦
                double halfCos = Math.Sqrt((1 + cosTheta) / 2); // cos(θ/2)
                double denom = 1 + ((n1x * n2x) + (n1y * n2y)); // = 1 + cos θ = 2 cos²(θ/2)
                double mx = v.X + (d * (n1x + n2x) / denom), my = v.Y + (d * (n1y + n2y) / denom);

                double e = r * ((1 / halfCos) - 1);
                if (e <= FlatJoinLimitNm || (join == JoinKind.Miter && 1 / halfCos <= miterLimit))
                {
                    output.Add(Round(mx, my));
                    continue;
                }

                if (join == JoinKind.Round)
                {
                    Arc(v, d, n1x, n1y, n2x, n2y, cosTheta, fullCircle, output);
                }
                else
                {
                    // square，或 miter 超过限制后退回的方切（截断线到原顶点 |d|）。
                    SquareCut(v, d, ax, ay, bx, by, n1x, n1y, n2x, n2y, p1x, p1y, p2x, p2y, output);
                }
            }

            output.EndRing(3);
        }
    }

    // 方切：垂直于（偏置方向一侧的）角平分线 u、到原顶点距离恰为 |d| 的直线与两条平移边的交点。
    private static void SquareCut(Point2 v, double d, double ax, double ay, double bx, double by,
        double n1x, double n1y, double n2x, double n2y, double p1x, double p1y, double p2x, double p2y, RingBuffer output)
    {
        double s = Math.Sign(d);
        double ux = s * (n1x + n2x), uy = s * (n1y + n2y);
        double ul = Math.Sqrt((ux * ux) + (uy * uy));
        ux /= ul;
        uy /= ul;
        double r = Math.Abs(d);
        double tIn = (r - (d * ((n1x * ux) + (n1y * uy)))) / ((ax * ux) + (ay * uy));
        double tOut = (r - (d * ((n2x * ux) + (n2y * uy)))) / ((bx * ux) + (by * uy));
        output.Add(Round(p1x + (tIn * ax), p1y + (tIn * ay)));
        output.Add(Round(p2x + (tOut * bx), p2y + (tOut * by)));
    }

    // 圆弧：圆心 v、半径 |d|，从 sign(d)·n1 转到 sign(d)·n2（短弧），k 段、k + 1 个点。
    private static void Arc(Point2 v, double d, double n1x, double n1y, double n2x, double n2y, double cosTheta, int fullCircle, RingBuffer output)
    {
        double s = Math.Sign(d);
        double r = Math.Abs(d);
        double w1x = s * n1x, w1y = s * n1y, w2x = s * n2x, w2y = s * n2y;
        double theta = Math.Acos(cosTheta);
        double dir = ((w1x * w2y) - (w1y * w2x)) >= 0 ? 1 : -1;
        int k = Math.Max(1, (int)Math.Ceiling(theta * fullCircle / (2 * Math.PI)));
        double step = dir * theta / k;
        for (int j = 0; j <= k; j++)
        {
            double c = Math.Cos(step * j), sn = Math.Sin(step * j);
            double x = (w1x * c) - (w1y * sn), y = (w1x * sn) + (w1y * c);
            if (j == k)
            {
                (x, y) = (w2x, w2y); // 终点取精确的平移边端点
            }

            output.Add(Round(v.X + (r * x), v.Y + (r * y)));
        }
    }

    /// <summary>整圆段数：使弦矢高 ≤ t 的最小段数，夹到 [8, 4096]。</summary>
    internal static int SegmentsPerCircle(double r, double t)
    {
        if (r <= 0)
        {
            return 8;
        }

        double c = 1 - (t / r);
        double n = c <= -1 ? 8 : Math.Ceiling(Math.PI / Math.Acos(Math.Clamp(c, -1, 1)));
        return (int)Math.Clamp(n, 8, 4096);
    }

    private static (double X, double Y) Unit(Point2 a, Point2 b)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y;
        double len = Math.Sqrt((dx * dx) + (dy * dy));
        return (dx / len, dy / len);
    }

    private static Point2 Round(double x, double y) => new(RoundHalfUp(x), RoundHalfUp(y));

    internal static long RoundHalfUp(double value)
    {
        LengthConversion.Decompose(value, out bool negative, out long mantissa, out int exponent);
        Int128 m = negative ? -(Int128)mantissa : mantissa;
        if (exponent >= 0)
        {
            return (long)(m << exponent);
        }

        if (exponent < -120)
        {
            return 0; // |value| &lt; 2^53 · 2^−120，远小于 ½
        }

        return (long)Rounding.HalfUp(m, (Int128)1 << -exponent);
    }
}
