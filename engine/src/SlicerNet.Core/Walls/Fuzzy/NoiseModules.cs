// Ported from libnoise 1.0 (Copyright (C) 2003, 2004 Jason Bevins), GNU Lesser General Public License 2.1 or later:
// src/module/modulebase.h, perlin.h/.cpp, billow.h/.cpp, ridgedmulti.h/.cpp, voronoi.h/.cpp (Orca-deps-libnoise-1.0).
// This file is a translation of that library code and remains under the LGPL-2.1 terms of the original.

using System;

namespace SlicerNet.Core.Walls.Fuzzy;

/// <summary>噪声模块基类（原版 <c>noise::module::Module</c>），只保留无源模块所需的取值接口。</summary>
internal abstract class NoiseModule
{
    /// <summary>在 (x, y, z) 处取噪声值。</summary>
    public abstract double GetValue(double x, double y, double z);
}

/// <summary>
/// Perlin 噪声（多八度梯度相干噪声叠加）〔libnoise `module/perlin.cpp`〕。
/// 缺省：频率 1、空隙度 2、质量 Std、八度 6、持续度 0.5、种子 0；八度数须在 1–30（原版越界抛 ExceptionInvalidParam）。
/// </summary>
internal sealed class PerlinNoise : NoiseModule
{
    internal const int MaxOctave = 30;

    public double Frequency { get; set; } = 1.0;

    public double Lacunarity { get; set; } = 2.0;

    public NoiseQuality Quality { get; set; } = NoiseQuality.Std;

    public double Persistence { get; set; } = 0.5;

    public int Seed { get; set; }

    public int OctaveCount { get; private set; } = 6;

    public void SetOctaveCount(int octaveCount)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(octaveCount, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(octaveCount, MaxOctave);
        OctaveCount = octaveCount;
    }

    /// <summary>
    /// 坐标先乘频率；逐八度：MakeInt32Range 后取梯度相干噪声（种子 seed + 八度），
    /// value += signal·持续度（clang 取法 fmuladd），坐标乘空隙度，持续度连乘。
    /// </summary>
    public override double GetValue(double x, double y, double z)
    {
        double value = 0.0;
        double signal;
        double curPersistence = 1.0;
        double nx, ny, nz;
        int seed;

        x *= Frequency;
        y *= Frequency;
        z *= Frequency;

        for (int curOctave = 0; curOctave < OctaveCount; curOctave++)
        {
            nx = NoiseGen.MakeInt32Range(x);
            ny = NoiseGen.MakeInt32Range(y);
            nz = NoiseGen.MakeInt32Range(z);

            seed = unchecked(Seed + curOctave);
            signal = NoiseGen.GradientCoherentNoise3D(nx, ny, nz, seed, Quality);
            value = FuzzyFloat.MulAdd(signal, curPersistence, value);

            x *= Lacunarity;
            y *= Lacunarity;
            z *= Lacunarity;
            curPersistence *= Persistence;
        }

        return value;
    }
}

/// <summary>Billow 噪声（各八度取 2|signal| − 1 再叠加，末尾 +0.5）〔libnoise `module/billow.cpp`〕。缺省同 <see cref="PerlinNoise"/>；八度数须在 1–30。</summary>
internal sealed class BillowNoise : NoiseModule
{
    internal const int MaxOctave = 30;

    public double Frequency { get; set; } = 1.0;

    public double Lacunarity { get; set; } = 2.0;

    public NoiseQuality Quality { get; set; } = NoiseQuality.Std;

    public double Persistence { get; set; } = 0.5;

    public int Seed { get; set; }

    public int OctaveCount { get; private set; } = 6;

    public void SetOctaveCount(int octaveCount)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(octaveCount, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(octaveCount, MaxOctave);
        OctaveCount = octaveCount;
    }

    /// <summary>同 Perlin，另 signal = 2·|signal| − 1（fmuladd，2·|s| 精确故两种口径相同），末尾 value += 0.5。</summary>
    public override double GetValue(double x, double y, double z)
    {
        double value = 0.0;
        double signal;
        double curPersistence = 1.0;
        double nx, ny, nz;
        int seed;

        x *= Frequency;
        y *= Frequency;
        z *= Frequency;

        for (int curOctave = 0; curOctave < OctaveCount; curOctave++)
        {
            nx = NoiseGen.MakeInt32Range(x);
            ny = NoiseGen.MakeInt32Range(y);
            nz = NoiseGen.MakeInt32Range(z);

            seed = unchecked(Seed + curOctave);
            signal = NoiseGen.GradientCoherentNoise3D(nx, ny, nz, seed, Quality);
            signal = FuzzyFloat.MulAdd(2.0, Math.Abs(signal), -1.0);
            value = FuzzyFloat.MulAdd(signal, curPersistence, value);

            x *= Lacunarity;
            y *= Lacunarity;
            z *= Lacunarity;
            curPersistence *= Persistence;
        }

        value += 0.5;

        return value;
    }
}

/// <summary>
/// 脊状多重分形噪声〔libnoise `module/ridgedmulti.cpp`〕。
/// 缺省：频率 1、空隙度 2、质量 Std、八度 6、种子 0；八度数原版只查上限 30（小于 1 时循环不执行，返回 −1）。
/// 频谱权重在构造与改空隙度时按 pow(f, −1) 重算（30 项）。
/// </summary>
internal sealed class RidgedMultiNoise : NoiseModule
{
    internal const int MaxOctave = 30;

    private readonly double[] _spectralWeights = new double[MaxOctave];
    private double _lacunarity = 2.0;

    public RidgedMultiNoise() => CalcSpectralWeights();

    public double Frequency { get; set; } = 1.0;

    public NoiseQuality Quality { get; set; } = NoiseQuality.Std;

    public int Seed { get; set; }

    public int OctaveCount { get; private set; } = 6;

    /// <summary>空隙度；设定时重算频谱权重。</summary>
    public double Lacunarity
    {
        get => _lacunarity;
        set
        {
            _lacunarity = value;
            CalcSpectralWeights();
        }
    }

    public void SetOctaveCount(int octaveCount)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(octaveCount, MaxOctave);
        OctaveCount = octaveCount;
    }

    private void CalcSpectralWeights()
    {
        double h = 1.0;
        double frequency = 1.0;
        for (int i = 0; i < MaxOctave; i++)
        {
            _spectralWeights[i] = Math.Pow(frequency, -h);
            frequency *= _lacunarity;
        }
    }

    /// <summary>
    /// 逐八度：signal = (1 − |n|)² · weight；weight = clamp(signal·2, 0, 1)；
    /// value += signal·w[八度]（fmuladd）；种子 (seed + 八度) &amp; 0x7fffffff。返回 value·1.25 − 1（fmuladd(value, 1.25, −1)）。
    /// </summary>
    public override double GetValue(double x, double y, double z)
    {
        x *= Frequency;
        y *= Frequency;
        z *= Frequency;

        double signal;
        double value = 0.0;
        double weight = 1.0;

        double offset = 1.0;
        double gain = 2.0;

        for (int curOctave = 0; curOctave < OctaveCount; curOctave++)
        {
            double nx, ny, nz;
            nx = NoiseGen.MakeInt32Range(x);
            ny = NoiseGen.MakeInt32Range(y);
            nz = NoiseGen.MakeInt32Range(z);

            int seed = unchecked(Seed + curOctave) & 0x7fffffff;
            signal = NoiseGen.GradientCoherentNoise3D(nx, ny, nz, seed, Quality);

            signal = Math.Abs(signal);
            signal = offset - signal;
            signal *= signal;
            signal *= weight;

            weight = signal * gain;
            if (weight > 1.0)
            {
                weight = 1.0;
            }

            if (weight < 0.0)
            {
                weight = 0.0;
            }

            value = FuzzyFloat.MulAdd(signal, _spectralWeights[curOctave], value);

            x *= _lacunarity;
            y *= _lacunarity;
            z *= _lacunarity;
        }

        return FuzzyFloat.MulAdd(value, 1.25, -1.0);
    }
}

/// <summary>Voronoi 胞元噪声〔libnoise `module/voronoi.cpp`〕。缺省：位移 1、不加距离项、频率 1、种子 0。</summary>
internal sealed class VoronoiNoise : NoiseModule
{
    public double Displacement { get; set; } = 1.0;

    public bool EnableDistance { get; set; }

    public double Frequency { get; set; } = 1.0;

    public int Seed { get; set; }

    /// <summary>
    /// 在 5×5×5 个邻近单位立方体中找最近的种子点（各立方体内种子点 = 格点 + ValueNoise3D(种子, +1, +2)），
    /// 距离平方照 clang 取法 fmuladd(dz, dz, fmuladd(dx, dx, dy·dy))，严格小于才替换（遍历次序 z、y、x 由小到大）。
    /// 返回 距离项 + 位移·ValueNoise3D(⌊候选⌋)，末项 ValueNoise3D 照原版用种子 0（不是 <see cref="Seed"/>）。
    /// </summary>
    public override double GetValue(double x, double y, double z)
    {
        x *= Frequency;
        y *= Frequency;
        z *= Frequency;

        int xInt = x > 0.0 ? (int)x : unchecked((int)x - 1);
        int yInt = y > 0.0 ? (int)y : unchecked((int)y - 1);
        int zInt = z > 0.0 ? (int)z : unchecked((int)z - 1);

        double minDist = 2147483647.0;
        double xCandidate = 0;
        double yCandidate = 0;
        double zCandidate = 0;

        unchecked
        {
            for (int zCur = zInt - 2; zCur <= zInt + 2; zCur++)
            {
                for (int yCur = yInt - 2; yCur <= yInt + 2; yCur++)
                {
                    for (int xCur = xInt - 2; xCur <= xInt + 2; xCur++)
                    {
                        double xPos = xCur + NoiseGen.ValueNoise3D(xCur, yCur, zCur, Seed);
                        double yPos = yCur + NoiseGen.ValueNoise3D(xCur, yCur, zCur, Seed + 1);
                        double zPos = zCur + NoiseGen.ValueNoise3D(xCur, yCur, zCur, Seed + 2);
                        double xDist = xPos - x;
                        double yDist = yPos - y;
                        double zDist = zPos - z;
                        double dist = FuzzyFloat.MulAdd(zDist, zDist, FuzzyFloat.MulAdd(xDist, xDist, yDist * yDist));

                        if (dist < minDist)
                        {
                            minDist = dist;
                            xCandidate = xPos;
                            yCandidate = yPos;
                            zCandidate = zPos;
                        }
                    }
                }
            }
        }

        double value;
        if (EnableDistance)
        {
            double xDist = xCandidate - x;
            double yDist = yCandidate - y;
            double zDist = zCandidate - z;
            value = FuzzyFloat.MulAdd(Math.Sqrt(FuzzyFloat.MulAdd(zDist, zDist, FuzzyFloat.MulAdd(xDist, xDist, yDist * yDist))), NoiseGen.Sqrt3, -1.0);
        }
        else
        {
            value = 0.0;
        }

        return FuzzyFloat.MulAdd(
            Displacement,
            (double)NoiseGen.ValueNoise3D((int)Math.Floor(xCandidate), (int)Math.Floor(yCandidate), (int)Math.Floor(zCandidate)),
            value);
    }
}
