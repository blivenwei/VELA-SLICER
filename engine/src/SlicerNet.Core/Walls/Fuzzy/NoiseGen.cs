// Ported from libnoise 1.0 (Copyright (C) 2003, 2004 Jason Bevins), GNU Lesser General Public License 2.1 or later:
// src/noisegen.h, src/noisegen.cpp, src/interp.h, src/mathconsts.h (Orca-deps-libnoise-1.0, the copy OrcaSlicer builds).
// This file is a translation of that library code and remains under the LGPL-2.1 terms of the original.

using System;

namespace SlicerNet.Core.Walls.Fuzzy;

internal enum NoiseQuality
{
    /// <summary>不做 S 曲线。</summary>
    Fast = 0,

    /// <summary>三次 S 曲线（缺省）。</summary>
    Std = 1,

    /// <summary>五次 S 曲线。</summary>
    Best = 2,
}

/// <summary>
/// libnoise 的相干噪声函数（NOISE_VERSION 2）〔libnoise `noisegen.cpp`〕。
/// 整数散列用 32 位有符号回绕（<c>unchecked</c>）与算术右移，与原版在二补码机器上的行为相同；浮点运算逐式照原版次序，
/// 乘积紧接加减处见 <see cref="FuzzyFloat"/>。<c>(int)</c> 照原版截断（.NET 9 起越界饱和，与 arm64 <c>fcvtzs</c> 相同）。
/// </summary>
internal static class NoiseGen
{
    internal const double Pi = 3.1415926535897932385;

    internal const double Sqrt2 = 1.4142135623730950488;

    internal const double Sqrt3 = 1.7320508075688772935;

    private const int XNoiseGen = 1619;
    private const int YNoiseGen = 31337;
    private const int ZNoiseGen = 6971;
    private const int SeedNoiseGen = 1013;
    private const int ShiftNoiseGen = 8;

    /// <summary>
    /// 三维梯度相干噪声：包围单位立方体的 8 个角各取梯度噪声，按 S 曲线插值（三线性）。
    /// 立方体下角照原版：x &gt; 0 取 (int)x，否则 (int)x − 1（x = 0 也减 1）。
    /// </summary>
    internal static double GradientCoherentNoise3D(double x, double y, double z, int seed = 0, NoiseQuality noiseQuality = NoiseQuality.Std)
    {
        int x0 = x > 0.0 ? (int)x : unchecked((int)x - 1);
        int x1 = unchecked(x0 + 1);
        int y0 = y > 0.0 ? (int)y : unchecked((int)y - 1);
        int y1 = unchecked(y0 + 1);
        int z0 = z > 0.0 ? (int)z : unchecked((int)z - 1);
        int z1 = unchecked(z0 + 1);

        double xs = 0, ys = 0, zs = 0;
        switch (noiseQuality)
        {
            case NoiseQuality.Fast:
                xs = x - (double)x0;
                ys = y - (double)y0;
                zs = z - (double)z0;
                break;
            case NoiseQuality.Std:
                xs = SCurve3(x - (double)x0);
                ys = SCurve3(y - (double)y0);
                zs = SCurve3(z - (double)z0);
                break;
            case NoiseQuality.Best:
                xs = SCurve5(x - (double)x0);
                ys = SCurve5(y - (double)y0);
                zs = SCurve5(z - (double)z0);
                break;
            default:
                break;
        }

        double n0, n1, ix0, ix1, iy0, iy1;
        n0 = GradientNoise3D(x, y, z, x0, y0, z0, seed);
        n1 = GradientNoise3D(x, y, z, x1, y0, z0, seed);
        ix0 = LinearInterp(n0, n1, xs);
        n0 = GradientNoise3D(x, y, z, x0, y1, z0, seed);
        n1 = GradientNoise3D(x, y, z, x1, y1, z0, seed);
        ix1 = LinearInterp(n0, n1, xs);
        iy0 = LinearInterp(ix0, ix1, ys);
        n0 = GradientNoise3D(x, y, z, x0, y0, z1, seed);
        n1 = GradientNoise3D(x, y, z, x1, y0, z1, seed);
        ix0 = LinearInterp(n0, n1, xs);
        n0 = GradientNoise3D(x, y, z, x0, y1, z1, seed);
        n1 = GradientNoise3D(x, y, z, x1, y1, z1, seed);
        ix1 = LinearInterp(n0, n1, xs);
        iy1 = LinearInterp(ix0, ix1, ys);

        return LinearInterp(iy0, iy1, zs);
    }

    /// <summary>
    /// 格点梯度噪声：(1619·ix + 31337·iy + 6971·iz + 1013·seed) 32 位回绕后
    /// 异或其算术右移 8 位、取低 8 位作梯度表下标；返回 (g·d)·2.12。点积照 clang 取法为 fmuladd(gz, dz, fmuladd(gx, dx, gy·dy))。
    /// </summary>
    internal static double GradientNoise3D(double fx, double fy, double fz, int ix, int iy, int iz, int seed = 0)
    {
        int vectorIndex = unchecked((XNoiseGen * ix) + (YNoiseGen * iy) + (ZNoiseGen * iz) + (SeedNoiseGen * seed));
        vectorIndex ^= vectorIndex >> ShiftNoiseGen;
        vectorIndex &= 0xff;

        double xvGradient = NoiseVectorTable.RandomVectors[vectorIndex << 2];
        double yvGradient = NoiseVectorTable.RandomVectors[(vectorIndex << 2) + 1];
        double zvGradient = NoiseVectorTable.RandomVectors[(vectorIndex << 2) + 2];

        double xvPoint = fx - (double)ix;
        double yvPoint = fy - (double)iy;
        double zvPoint = fz - (double)iz;

        return FuzzyFloat.MulAdd(zvGradient, zvPoint, FuzzyFloat.MulAdd(xvGradient, xvPoint, yvGradient * yvPoint)) * 2.12;
    }

    /// <summary>
    /// 整数值噪声：n = (…) &amp; 0x7fffffff；n = (n &gt;&gt; 13) ^ n；返回 n·(n·n·60493 + 19990303) + 1376312589（32 位回绕）。
    /// 原版发布版（Snapmaker Orca 2.5.0 / Lix 3bd21e04）的行为是末尾不清符号位，结果可为负：
    /// 按原版 CLI 的 voronoi 绒毛外墙逐点反推，148 个位移点中 147 个与此式一致，带末尾掩码的源码式只有 21 个一致。
    /// </summary>
    internal static int IntValueNoise3D(int x, int y, int z, int seed = 0)
    {
        unchecked
        {
            int n = ((XNoiseGen * x) + (YNoiseGen * y) + (ZNoiseGen * z) + (SeedNoiseGen * seed)) & 0x7fffffff;
            n = (n >> 13) ^ n;
            return (n * ((n * n * 60493) + 19990303)) + 1376312589;
        }
    }

    /// <summary>三维值相干噪声（绒毛皮不直接用，随整个噪声函数集一并移植）。</summary>
    internal static double ValueCoherentNoise3D(double x, double y, double z, int seed = 0, NoiseQuality noiseQuality = NoiseQuality.Std)
    {
        int x0 = x > 0.0 ? (int)x : unchecked((int)x - 1);
        int x1 = unchecked(x0 + 1);
        int y0 = y > 0.0 ? (int)y : unchecked((int)y - 1);
        int y1 = unchecked(y0 + 1);
        int z0 = z > 0.0 ? (int)z : unchecked((int)z - 1);
        int z1 = unchecked(z0 + 1);

        double xs = 0, ys = 0, zs = 0;
        switch (noiseQuality)
        {
            case NoiseQuality.Fast:
                xs = x - (double)x0;
                ys = y - (double)y0;
                zs = z - (double)z0;
                break;
            case NoiseQuality.Std:
                xs = SCurve3(x - (double)x0);
                ys = SCurve3(y - (double)y0);
                zs = SCurve3(z - (double)z0);
                break;
            case NoiseQuality.Best:
                xs = SCurve5(x - (double)x0);
                ys = SCurve5(y - (double)y0);
                zs = SCurve5(z - (double)z0);
                break;
            default:
                break;
        }

        double n0, n1, ix0, ix1, iy0, iy1;
        n0 = ValueNoise3D(x0, y0, z0, seed);
        n1 = ValueNoise3D(x1, y0, z0, seed);
        ix0 = LinearInterp(n0, n1, xs);
        n0 = ValueNoise3D(x0, y1, z0, seed);
        n1 = ValueNoise3D(x1, y1, z0, seed);
        ix1 = LinearInterp(n0, n1, xs);
        iy0 = LinearInterp(ix0, ix1, ys);
        n0 = ValueNoise3D(x0, y0, z1, seed);
        n1 = ValueNoise3D(x1, y0, z1, seed);
        ix0 = LinearInterp(n0, n1, xs);
        n0 = ValueNoise3D(x0, y1, z1, seed);
        n1 = ValueNoise3D(x1, y1, z1, seed);
        ix1 = LinearInterp(n0, n1, xs);
        iy1 = LinearInterp(ix0, ix1, ys);
        return LinearInterp(iy0, iy1, zs);
    }

    /// <summary>格点值噪声 1 − IntValueNoise3D / 2³⁰。整数值噪声不清符号位（见 <see cref="IntValueNoise3D"/>），值域为 (−1, 3)，Voronoi 位移幅度随之。</summary>
    internal static double ValueNoise3D(int x, int y, int z, int seed = 0) =>
        1.0 - ((double)IntValueNoise3D(x, y, z, seed) / 1073741824.0);

    /// <summary>
    /// 把坐标折回 32 位整数范围：|n| ≥ 2³⁰ 时 2·fmod(n, 2³⁰) ∓ 2³⁰。
    /// C# 的 double <c>%</c> 即 C 的 <c>fmod</c>（精确、符号随被除数）；2·fmod 精确，乘加融合与否结果相同，仍按原版位置写。
    /// </summary>
    internal static double MakeInt32Range(double n)
    {
        if (n >= 1073741824.0)
        {
            return FuzzyFloat.MulAdd(2.0, n % 1073741824.0, -1073741824.0);
        }
        else if (n <= -1073741824.0)
        {
            return FuzzyFloat.MulAdd(2.0, n % 1073741824.0, 1073741824.0);
        }
        else
        {
            return n;
        }
    }

    /// <summary>三次插值：p·a·a·a + q·a·a + r·a + s。clang 取法：fmuladd(p·a·a, a, q·a·a)，再 fmuladd(r, a, ·)，最后 + s。</summary>
    internal static double CubicInterp(double n0, double n1, double n2, double n3, double a)
    {
        double p = (n3 - n2) - (n0 - n1);
        double q = (n0 - n1) - p;
        double r = n2 - n0;
        double s = n1;
        return FuzzyFloat.MulAdd(r, a, FuzzyFloat.MulAdd(p * a * a, a, q * a * a)) + s;
    }

    /// <summary>线性插值 (1 − a)·n0 + a·n1；clang 取法 fmuladd(1 − a, n0, a·n1)。</summary>
    internal static double LinearInterp(double n0, double n1, double a) =>
        FuzzyFloat.MulAdd(1.0 - a, n0, a * n1);

    /// <summary>三次 S 曲线 a·a·(3 − 2a)；括号内 clang 取法 fmuladd(−2, a, 3)。</summary>
    internal static double SCurve3(double a) =>
        a * a * FuzzyFloat.MulAdd(-2.0, a, 3.0);

    /// <summary>五次 S 曲线 6a⁵ − 15a⁴ + 10a³；clang 取法 fmuladd(10, a³, fmuladd(6, a⁵, −(15·a⁴)))。</summary>
    internal static double SCurve5(double a)
    {
        double a3 = a * a * a;
        double a4 = a3 * a;
        double a5 = a4 * a;
        return FuzzyFloat.MulAdd(10.0, a3, FuzzyFloat.MulAdd(6.0, a5, -(15.0 * a4)));
    }
}
