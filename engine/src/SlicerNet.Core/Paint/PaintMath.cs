using System;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Paint;

/// <summary>
/// float 三维向量（原版 Vec3f / stl_vertex）。运算次序按 Eigen 定长 3 的展开：
/// 点积与平方模为树形归约 a0·b0 + (a1·b1 + a2·b2)〔照 Eigen redux_novec_unroller〕，叉积、数乘逐分量，不用 FMA。
/// </summary>
internal readonly record struct Vec3f(float X, float Y, float Z)
{
    /// <summary>零向量。</summary>
    public static Vec3f Zero => default;

    /// <summary>按下标取分量（0 = X，1 = Y，其余 = Z）。</summary>
    public float this[int i] => i == 0 ? X : (i == 1 ? Y : Z);

    /// <summary>逐分量加。</summary>
    public static Vec3f operator +(Vec3f a, Vec3f b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);

    /// <summary>逐分量减。</summary>
    public static Vec3f operator -(Vec3f a, Vec3f b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);

    /// <summary>取负。</summary>
    public static Vec3f operator -(Vec3f a) => new(-a.X, -a.Y, -a.Z);

    /// <summary>数乘。</summary>
    public static Vec3f operator *(float s, Vec3f a) => new(s * a.X, s * a.Y, s * a.Z);

    /// <summary>数乘。</summary>
    public static Vec3f operator *(Vec3f a, float s) => new(a.X * s, a.Y * s, a.Z * s);

    /// <summary>逐分量除以标量。</summary>
    public static Vec3f operator /(Vec3f a, float s) => new(a.X / s, a.Y / s, a.Z / s);

    /// <summary>点积（树形归约）。</summary>
    public float Dot(Vec3f b) => (X * b.X) + ((Y * b.Y) + (Z * b.Z));

    public Vec3f Cross(Vec3f b) => new((Y * b.Z) - (Z * b.Y), (Z * b.X) - (X * b.Z), (X * b.Y) - (Y * b.X));

    /// <summary>平方模。</summary>
    public float SquaredNorm() => Dot(this);

    /// <summary>模长。</summary>
    public float Norm() => MathF.Sqrt(SquaredNorm());

    /// <summary>单位化；平方模不为正时原样返回（照 Eigen normalized）。</summary>
    public Vec3f Normalized()
    {
        float z = SquaredNorm();
        return z > 0f ? this / MathF.Sqrt(z) : this;
    }
}

internal readonly record struct Vec3i(int X, int Y, int Z)
{
    /// <summary>三个 −1。</summary>
    public static Vec3i None => new(-1, -1, -1);

    /// <summary>按下标取分量。</summary>
    public int this[int i] => i == 0 ? X : (i == 1 ? Y : Z);
}

internal readonly struct Mat3f
{
    private readonly float _m00, _m01, _m02, _m10, _m11, _m12, _m20, _m21, _m22;

    /// <summary>按行给出 9 个元素。</summary>
    public Mat3f(float m00, float m01, float m02, float m10, float m11, float m12, float m20, float m21, float m22)
    {
        _m00 = m00;
        _m01 = m01;
        _m02 = m02;
        _m10 = m10;
        _m11 = m11;
        _m12 = m12;
        _m20 = m20;
        _m21 = m21;
        _m22 = m22;
    }

    /// <summary>M·v，每行按树形归约 m0·v0 + (m1·v1 + m2·v2)。</summary>
    public Vec3f Mul(Vec3f v) => new(
        (_m00 * v.X) + ((_m01 * v.Y) + (_m02 * v.Z)),
        (_m10 * v.X) + ((_m11 * v.Y) + (_m12 * v.Z)),
        (_m20 * v.X) + ((_m21 * v.Y) + (_m22 * v.Z)));

    /// <summary>转置。</summary>
    public Mat3f Transpose() => new(_m00, _m10, _m20, _m01, _m11, _m21, _m02, _m12, _m22);

    /// <summary>逆阵，按 Eigen 3×3 余子式公式与次序〔照 Eigen compute_inverse size 3〕。</summary>
    public Mat3f Inverse()
    {
        float[] m = [_m00, _m01, _m02, _m10, _m11, _m12, _m20, _m21, _m22];
        float c00 = Cof(m, 0, 0), c10 = Cof(m, 1, 0), c20 = Cof(m, 2, 0);
        float det = (c00 * m[0]) + ((c10 * m[3]) + (c20 * m[6]));
        float invdet = 1f / det;
        return new Mat3f(
            c00 * invdet, c10 * invdet, c20 * invdet,
            Cof(m, 0, 1) * invdet, Cof(m, 1, 1) * invdet, Cof(m, 2, 1) * invdet,
            Cof(m, 0, 2) * invdet, Cof(m, 1, 2) * invdet, Cof(m, 2, 2) * invdet);
    }

    // cofactor_3x3<i, j>：m(i1, j1)·m(i2, j2) − m(i1, j2)·m(i2, j1)。
    private static float Cof(float[] m, int i, int j)
    {
        int i1 = (i + 1) % 3, i2 = (i + 2) % 3, j1 = (j + 1) % 3, j2 = (j + 2) % 3;
        return (m[(i1 * 3) + j1] * m[(i2 * 3) + j2]) - (m[(i1 * 3) + j2] * m[(i2 * 3) + j1]);
    }
}

internal readonly struct Transform3f
{
    /// <summary>线性部分。</summary>
    public Mat3f Linear { get; }

    /// <summary>平移。</summary>
    public Vec3f Translation { get; }

    /// <summary>由 double 仿射逐元素转 float。</summary>
    public Transform3f(Affine34 t)
    {
        Linear = new Mat3f(
            (float)t.A00, (float)t.A01, (float)t.A02,
            (float)t.A10, (float)t.A11, (float)t.A12,
            (float)t.A20, (float)t.A21, (float)t.A22);
        Translation = new Vec3f((float)t.A03, (float)t.A13, (float)t.A23);
    }

    /// <summary>T·p = 平移 + 线性·p〔照 Eigen transform_right_product_impl：res = t; res += L·p〕。</summary>
    public Vec3f Apply(Vec3f p)
    {
        Vec3f l = Linear.Mul(p);
        return new Vec3f(Translation.X + l.X, Translation.Y + l.Y, Translation.Z + l.Z);
    }
}

/// <summary>涂色用的 double 线性代数小件。</summary>
internal static class PaintLinAlg
{
    /// <summary>
    /// trafo.matrix().block(0, 0, 3, 3).inverse().transpose().cast&lt;float&gt;()：double 求逆（Eigen 余子式次序）后转置再转 float
    /// 〔照 Lix TriangleSelector.cpp〕。
    /// </summary>
    public static Mat3f NormalMatrix(Affine34 t)
    {
        double[] m = [t.A00, t.A01, t.A02, t.A10, t.A11, t.A12, t.A20, t.A21, t.A22];
        double c00 = Cof(m, 0, 0), c10 = Cof(m, 1, 0), c20 = Cof(m, 2, 0);
        double det = (c00 * m[0]) + ((c10 * m[3]) + (c20 * m[6]));
        double invdet = 1.0 / det;

        // inv(i, j) = cof<j, i>·invdet；再转置得 (inv)ᵀ(i, j) = cof<i, j>·invdet。
        var r = new double[9];
        for (int i = 0; i < 3; i++)
        {
            for (int j = 0; j < 3; j++)
            {
                double c = i == 0 && j == 0 ? c00 : (i == 1 && j == 0 ? c10 : (i == 2 && j == 0 ? c20 : Cof(m, i, j)));
                r[(i * 3) + j] = c * invdet;
            }
        }

        return new Mat3f(
            (float)r[0], (float)r[1], (float)r[2],
            (float)r[3], (float)r[4], (float)r[5],
            (float)r[6], (float)r[7], (float)r[8]);
    }

    /// <summary>
    /// Geometry::Transformation(trafo).get_scaling_factor()：线性部分作 Eigen computeRotationScaling（JacobiSVD），
    /// 缩放阵 S = V·diag(σ₁, σ₂, x·σ₃)·Vᵀ（x = sign det(U·Vᵀ)），取 |S₀₀|, |S₁₁|, |S₂₂|〔照 Lix Geometry.cpp、Eigen〕。
    /// </summary>
    public static (double X, double Y, double Z) ScalingFactor(Affine34 t)
    {
        double[] a = [t.A00, t.A01, t.A02, t.A10, t.A11, t.A12, t.A20, t.A21, t.A22];
        if (!JacobiSvd3(a, out double[] u, out double[] v, out double[] sv))
        {
            return (double.NaN, double.NaN, double.NaN);
        }

        // U·Vᵀ 的行列式只取符号。
        var uvt = new double[9];
        for (int i = 0; i < 3; i++)
        {
            for (int j = 0; j < 3; j++)
            {
                uvt[(i * 3) + j] = (u[(i * 3) + 0] * v[(j * 3) + 0]) + ((u[(i * 3) + 1] * v[(j * 3) + 1]) + (u[(i * 3) + 2] * v[(j * 3) + 2]));
            }
        }

        double x = Det(uvt) < 0 ? -1.0 : 1.0;
        sv[2] *= x;

        // S(i, i) = Σₖ (V(i, k)·σₖ)·V(i, k)。Eigen 小矩阵积按列取 2 宽包：第 0、1 行逐项累加 ((t0 + t1) + t2)，
        // 第 2 行为标量路径的树形归约 t0 + (t1 + t2)（arm64 上包内累加为 FMA，这里不用 FMA）。
        double T(int i, int k) => (v[(i * 3) + k] * sv[k]) * v[(i * 3) + k];
        double s0 = (T(0, 0) + T(0, 1)) + T(0, 2);
        double s1 = (T(1, 0) + T(1, 1)) + T(1, 2);
        double s2 = T(2, 0) + (T(2, 1) + T(2, 2));
        return (Math.Abs(s0), Math.Abs(s1), Math.Abs(s2));
    }

    // determinant 3×3〔照 Eigen bruteforce_det3_helper〕。
    private static double Det(double[] m) =>
        (m[0] * ((m[4] * m[8]) - (m[5] * m[7])))
        - (m[3] * ((m[1] * m[8]) - (m[2] * m[7])))
        + (m[6] * ((m[1] * m[5]) - (m[2] * m[4])));

    private static double Cof(double[] m, int i, int j)
    {
        int i1 = (i + 1) % 3, i2 = (i + 2) % 3, j1 = (j + 1) % 3, j2 = (j + 2) % 3;
        return (m[(i1 * 3) + j1] * m[(i2 * 3) + j2]) - (m[(i1 * 3) + j2] * m[(i2 * 3) + j1]);
    }

    /// <summary>方阵 3×3 的双边 Jacobi SVD（无 QR 预处理），矩阵行主序，逐步照 Eigen。输入含非有限值时返回 false（Eigen InvalidInput）。</summary>
    internal static bool JacobiSvd3(double[] a, out double[] u, out double[] v, out double[] sv)
    {
        u = [1, 0, 0, 0, 1, 0, 0, 0, 1];
        v = [1, 0, 0, 0, 1, 0, 0, 0, 1];
        sv = new double[3];
        const double precision = 2 * 2.220446049250313e-16; // 2·NumTraits<double>::epsilon()
        const double considerAsZero = 2.2250738585072014e-308;

        double scale = 0;
        foreach (double e in a)
        {
            double ae = Math.Abs(e);
            if (double.IsNaN(ae))
            {
                return false;
            }

            if (ae > scale)
            {
                scale = ae;
            }
        }

        if (!double.IsFinite(scale))
        {
            return false;
        }

        if (scale == 0)
        {
            scale = 1;
        }

        var w = new double[9];
        for (int i = 0; i < 9; i++)
        {
            w[i] = a[i] / scale;
        }

        double maxDiag = Math.Abs(w[0]);
        maxDiag = maxDiag < Math.Abs(w[4]) ? Math.Abs(w[4]) : maxDiag;
        maxDiag = maxDiag < Math.Abs(w[8]) ? Math.Abs(w[8]) : maxDiag;

        bool finished = false;
        while (!finished)
        {
            finished = true;
            for (int p = 1; p < 3; p++)
            {
                for (int q = 0; q < p; q++)
                {
                    double pm = precision * maxDiag;
                    double threshold = considerAsZero < pm ? pm : considerAsZero;
                    if (Math.Abs(w[(p * 3) + q]) > threshold || Math.Abs(w[(q * 3) + p]) > threshold)
                    {
                        finished = false;
                        Real2x2JacobiSvd(w, p, q, out double lc, out double ls, out double rc, out double rs);

                        // work.applyOnTheLeft(p, q, j_left)；U.applyOnTheRight(p, q, j_leftᵀ)。
                        RotateRows(w, p, q, lc, ls);
                        RotateCols(u, p, q, lc, -ls, true);

                        // work.applyOnTheRight(p, q, j_right)；V.applyOnTheRight(p, q, j_right)。
                        RotateCols(w, p, q, rc, rs, true);
                        RotateCols(v, p, q, rc, rs, true);

                        double dp = Math.Abs(w[(p * 3) + p]), dq = Math.Abs(w[(q * 3) + q]);
                        double dm = dp < dq ? dq : dp;
                        maxDiag = maxDiag < dm ? dm : maxDiag;
                    }
                }
            }
        }

        for (int i = 0; i < 3; i++)
        {
            double d = w[(i * 3) + i];
            sv[i] = Math.Abs(d);
            if (d < 0)
            {
                for (int r = 0; r < 3; r++)
                {
                    u[(r * 3) + i] = -u[(r * 3) + i];
                }
            }
        }

        for (int i = 0; i < 3; i++)
        {
            sv[i] *= scale;
        }

        for (int i = 0; i < 3; i++)
        {
            int pos = i;
            for (int k = i + 1; k < 3; k++)
            {
                if (sv[k] > sv[pos])
                {
                    pos = k;
                }
            }

            if (sv[pos] == 0)
            {
                break;
            }

            if (pos != i)
            {
                (sv[i], sv[pos]) = (sv[pos], sv[i]);
                SwapCols(u, i, pos);
                SwapCols(v, i, pos);
            }
        }

        return true;
    }

    // 照 Eigen real_2x2_jacobi_svd：返回 j_left、j_right 的 (c, s)。
    private static void Real2x2JacobiSvd(double[] w, int p, int q, out double lc, out double ls, out double rc, out double rs)
    {
        const double minNormal = 2.2250738585072014e-308;
        double m00 = w[(p * 3) + p], m01 = w[(p * 3) + q], m10 = w[(q * 3) + p], m11 = w[(q * 3) + q];
        double t = m00 + m11;
        double d = m10 - m01;
        double c1, s1;
        if (Math.Abs(d) < minNormal)
        {
            s1 = 0;
            c1 = 1;
        }
        else
        {
            double uu = t / d;
            double tmp = Math.Sqrt(1 + (uu * uu));
            s1 = 1 / tmp;
            c1 = uu / tmp;
        }

        // m.applyOnTheLeft(0, 1, rot1)：x = 第 0 行，y = 第 1 行；x' = c·x + s·y，y' = −s·x + c·y。
        if (!(c1 == 1 && s1 == 0))
        {
            double x0 = m00, x1 = m01, y0 = m10, y1 = m11;
            m00 = (c1 * x0) + (s1 * y0);
            m10 = (-s1 * x0) + (c1 * y0);
            m01 = (c1 * x1) + (s1 * y1);
            m11 = (-s1 * x1) + (c1 * y1);
        }

        // j_right.makeJacobi(m, 0, 1) = makeJacobi(m00, m01, m11)。
        double deno = 2 * Math.Abs(m01);
        if (deno < minNormal)
        {
            rc = 1;
            rs = 0;
        }
        else
        {
            double tau = (m00 - m11) / deno;
            double ww = Math.Sqrt((tau * tau) + 1);
            double tt = tau > 0 ? 1 / (tau + ww) : 1 / (tau - ww);
            double signT = tt > 0 ? 1 : -1;
            double n = 1 / Math.Sqrt((tt * tt) + 1);
            rs = ((-signT * (m01 / Math.Abs(m01))) * Math.Abs(tt)) * n;
            rc = n;
        }

        // j_left = rot1 · j_rightᵀ；j_rightᵀ = (rc, −rs)；(c, s)·(oc, os) = (c·oc − s·os, c·os + s·oc)。
        double oc = rc, os = -rs;
        lc = (c1 * oc) - (s1 * os);
        ls = (c1 * os) + (s1 * oc);
    }

    // applyOnTheLeft(p, q, j)：行 p、q；x' = c·x + s·y，y' = −s·x + c·y。
    private static void RotateRows(double[] m, int p, int q, double c, double s)
    {
        if (c == 1 && s == 0)
        {
            return;
        }

        for (int k = 0; k < 3; k++)
        {
            double xi = m[(p * 3) + k], yi = m[(q * 3) + k];
            m[(p * 3) + k] = (c * xi) + (s * yi);
            m[(q * 3) + k] = (-s * xi) + (c * yi);
        }
    }

    // applyOnTheRight(p, q, j)：列 p、q 以 jᵀ = (c, −s) 作平面旋转；transpose 为 true 时由 (c, s) 现场取转置。
    private static void RotateCols(double[] m, int p, int q, double c, double s, bool transpose)
    {
        double tc = c, ts = transpose ? -s : s;
        if (tc == 1 && ts == 0)
        {
            return;
        }

        for (int k = 0; k < 3; k++)
        {
            double xi = m[(k * 3) + p], yi = m[(k * 3) + q];
            m[(k * 3) + p] = (tc * xi) + (ts * yi);
            m[(k * 3) + q] = (-ts * xi) + (tc * yi);
        }
    }

    private static void SwapCols(double[] m, int a, int b)
    {
        for (int r = 0; r < 3; r++)
        {
            (m[(r * 3) + a], m[(r * 3) + b]) = (m[(r * 3) + b], m[(r * 3) + a]);
        }
    }
}
