using System;

namespace SlicerNet.Core.Walls.Seams;

/// <summary>
/// 接缝串的加权三次 B 样条最小二乘拟合（S-WAL-000）〔Lix 3bd21e04 `Geometry/Curves.hpp`；`Bicubic.hpp` 均匀三次 B 样条核〕：
/// 以 z 为自变量对 x、y 分别拟合；参数个数 = 段数 + 1，段长 s = (z_max − z_min) / 段数；第 j 个观测点影响从 ⌊(z_j − z_min)/s⌋ − 1 起的 4 个参数，
/// 核的自变量为 (段起点 − z_j)/s，越界下标钳到两端；权重开方后同乘矩阵行与数据。按 binary64 法方程 + Cholesky 求解（原版 float32 QR，列为已知差异）。
/// </summary>
internal sealed class BSplineFit
{
    private readonly double _start;
    private readonly double _segment;
    private readonly double[] _cx;
    private readonly double[] _cy;

    private BSplineFit(double start, double segment, double[] cx, double[] cy)
    {
        _start = start;
        _segment = segment;
        _cx = cx;
        _cy = cy;
    }

    /// <param name="z">观测点（升序）。</param>
    internal static BSplineFit Fit(double[] z, double[] x, double[] y, double[] weights, int segments)
    {
        int n = z.Length;
        segments = Math.Clamp(segments, 1, Math.Max(1, n));
        double start = z[0];
        double segment = (z[n - 1] - start) / segments;
        int m = segments + 1;
        if (!(segment > 0))
        {
            // 退化（全部同一 z）：常数，取加权平均。
            double sw = 0, sx = 0, sy = 0;
            for (int i = 0; i < n; i++)
            {
                sw += weights[i];
                sx += weights[i] * x[i];
                sy += weights[i] * y[i];
            }

            return new BSplineFit(start, 1, [sx / sw], [sy / sw]);
        }

        var ata = new double[m, m];
        var atx = new double[m];
        var aty = new double[m];
        var row = new double[m];
        for (int i = 0; i < n; i++)
        {
            Array.Clear(row);
            double sq = Math.Sqrt(weights[i]);
            Row(z[i], start, segment, m, row, sq);
            for (int a = 0; a < m; a++)
            {
                if (row[a] == 0)
                {
                    continue;
                }

                atx[a] += row[a] * x[i] * sq;
                aty[a] += row[a] * y[i] * sq;
                for (int b = 0; b < m; b++)
                {
                    ata[a, b] += row[a] * row[b];
                }
            }
        }

        // 极小的对角正则只防奇异（无观测落入的参数），对良态问题不改结果到可见量级。
        double maxDiag = 0;
        for (int a = 0; a < m; a++)
        {
            maxDiag = Math.Max(maxDiag, ata[a, a]);
        }

        for (int a = 0; a < m; a++)
        {
            ata[a, a] += 1e-12 * maxDiag;
        }

        double[,] l = Cholesky(ata, m);
        return new BSplineFit(start, segment, Solve(l, atx, m), Solve(l, aty, m));
    }

    internal (double X, double Y) At(double z)
    {
        int m = _cx.Length;
        if (m == 1)
        {
            return (_cx[0], _cy[0]);
        }

        var row = new double[m];
        Row(z, _start, _segment, m, row, 1.0);
        double x = 0, y = 0;
        for (int a = 0; a < m; a++)
        {
            x += row[a] * _cx[a];
            y += row[a] * _cy[a];
        }

        return (x, y);
    }

    private static void Row(double z, double start, double segment, int m, double[] row, double scale)
    {
        int first = (int)Math.Floor((z - start) / segment) - 1;
        for (int k = first; k < first + 4; k++)
        {
            double u = ((start + (k * segment)) - z) / segment;
            int p = Math.Clamp(k, 0, m - 1);
            row[p] += Kernel(u) * scale;
        }
    }

    /// <summary>均匀三次 B 样条核：|u| ≤ 1 时 2/3 − u² + |u|³/2，1 &lt; |u| &lt; 2 时 (2 − |u|)³/6，其余 0。</summary>
    private static double Kernel(double u)
    {
        u = Math.Abs(u);
        if (u >= 2)
        {
            return 0;
        }

        if (u <= 1)
        {
            return (4.0 / 6.0) - (u * u) + (0.5 * u * u * u);
        }

        double t = 2 - u;
        return t * t * t / 6.0;
    }

    private static double[,] Cholesky(double[,] a, int m)
    {
        var l = new double[m, m];
        for (int i = 0; i < m; i++)
        {
            for (int j = 0; j <= i; j++)
            {
                double s = a[i, j];
                for (int k = 0; k < j; k++)
                {
                    s -= l[i, k] * l[j, k];
                }

                if (i == j)
                {
                    l[i, i] = Math.Sqrt(Math.Max(s, 1e-300));
                }
                else
                {
                    l[i, j] = s / l[j, j];
                }
            }
        }

        return l;
    }

    private static double[] Solve(double[,] l, double[] b, int m)
    {
        var y = new double[m];
        for (int i = 0; i < m; i++)
        {
            double s = b[i];
            for (int k = 0; k < i; k++)
            {
                s -= l[i, k] * y[k];
            }

            y[i] = s / l[i, i];
        }

        var x = new double[m];
        for (int i = m - 1; i >= 0; i--)
        {
            double s = y[i];
            for (int k = i + 1; k < m; k++)
            {
                s -= l[k, i] * x[k];
            }

            x[i] = s / l[i, i];
        }

        return x;
    }
}
