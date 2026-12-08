using System;
using System.Collections.Generic;
using SlicerNet.Core.Config;
using SlicerNet.Core.Pipeline.Stages;

namespace SlicerNet.Core.ToolChange.Type1;

/// <summary>
/// type1 塔的冲刷量〔Lix 3bd21e04〕。数值照原版：矩阵元素 double 转 float，倍率是 double，乘积存回 float；<c>ConfigOptionFloats::get_at</c> 越界取首元素。
/// </summary>
internal sealed class Type1Flush : IType1Flush
{
    private readonly float[][][] _matrix;      // [喷嘴][from][to]，未乘倍率
    private readonly double[] _multiplier;     // 按头（Fast 档为 flush_multiplier_fast）
    private readonly double[] _grabLength;     // 按头
    private readonly int[] _filamentMap;       // 按耗材，1 起的头号（原版 get_filament_maps）
    private readonly double[] _primeEc;
    private readonly double[] _primeNc;
    private readonly double _primeVolume;
    private readonly bool _saving;

    private Type1Flush(
        float[][][] matrix, double[] multiplier, double[] grabLength, int[] filamentMap, double[] primeEc, double[] primeNc, double primeVolume, bool saving)
    {
        _matrix = matrix;
        _multiplier = multiplier;
        _grabLength = grabLength;
        _filamentMap = filamentMap;
        _primeEc = primeEc;
        _primeNc = primeNc;
        _primeVolume = primeVolume;
        _saving = saving;
    }

    /// <summary>耗材数（<c>filament_colour</c> 的元素数）。</summary>
    public int Filaments => _matrix.Length == 0 ? 0 : _matrix[0].Length;

    /// <summary>
    /// 从配置原文构造。<paramref name="text"/> 返回键的序列化文本（缺键为 null）；<paramref name="filaments"/> = 耗材数，<paramref name="nozzles"/> = <c>nozzle_diameter</c> 元素数。
    /// 矩阵元素数不是耗材数² × 喷嘴数（单喷嘴时为耗材数²）时返回 null，由调用方判不支持。
    /// </summary>
    public static Type1Flush? Parse(Func<string, string?> text, int filaments, int nozzles)
    {
        ArgumentNullException.ThrowIfNull(text);
        double[]? Doubles(string key)
        {
            string? t = text(key);
            if (t is null)
            {
                return null;
            }

            string[] els = SupportRuleEval.Elements(t.Trim());
            var r = new double[els.Length];
            for (int i = 0; i < els.Length; i++)
            {
                if (!ConfigNumber.TryParseDouble(els[i].Trim(), out r[i]))
                {
                    return null;
                }
            }

            return r;
        }

        double[]? flat = Doubles("flush_volumes_matrix");
        if (flat is null || filaments <= 0 || nozzles <= 0 || flat.Length != filaments * filaments * (nozzles == 1 ? 1 : nozzles))
        {
            return null;
        }

        var matrix = new float[nozzles][][];
        int block = nozzles == 1 ? flat.Length : flat.Length / nozzles;
        for (int z = 0; z < nozzles; z++)
        {
            int off = nozzles == 1 ? 0 : block * z;
            matrix[z] = new float[filaments][];
            for (int i = 0; i < filaments; i++)
            {
                matrix[z][i] = new float[filaments];
                for (int k = 0; k < filaments; k++)
                {
                    matrix[z][i][k] = (float)flat[off + (i * filaments) + k];
                }
            }
        }

        string mode = (text("prime_volume_mode") ?? string.Empty).Trim().Trim('"');
        double[] mult = (mode == "Fast" ? Doubles("flush_multiplier_fast") : Doubles("flush_multiplier")) ?? [];
        double[] grab = Doubles("grab_length") ?? [];
        double[] mapD = Doubles("filament_map") ?? [];
        var map = new int[filaments];
        for (int f = 0; f < filaments; f++)
        {
            map[f] = f < mapD.Length ? (int)mapD[f] : 1;
        }

        double prime = Doubles("prime_volume") is [double pv, ..] ? pv : 45;
        return new Type1Flush(matrix, mult, grab, map, Doubles("filament_prime_volume") ?? [], Doubles("filament_prime_volume_nc") ?? [], prime, mode == "Saving");
    }

    private static double At(double[] v, int i, double fallback) => v.Length == 0 ? fallback : i < v.Length ? v[i] : v[0];

    /// <summary>
    /// 排序矩阵：第 0 个喷嘴的一块逐项乘该喷嘴倍率（倍率表补到喷嘴数，缺项 1），存回 float。
    /// 非 BBL 机型不分组，<c>reorder_filaments_for_minimum_flush_volume</c> 只用第 0 组即第 0 块。
    /// </summary>
    public float[][] SortMatrix()
    {
        double m = _multiplier.Length > 0 ? _multiplier[0] : 1;
        var r = new float[_matrix[0].Length][];
        for (int i = 0; i < r.Length; i++)
        {
            r[i] = new float[_matrix[0][i].Length];
            for (int k = 0; k < r[i].Length; k++)
            {
                r[i][k] = (float)(_matrix[0][i][k] * m);
            }
        }

        return r;
    }

    /// <inheritdoc/>
    public float Volume(int extruder, int fromFilament, int toFilament)
    {
        // 原版先把倍率存进 float 局部变量再 float × float（排序矩阵另是 float × double，见 SortMatrix）。
        float v = _matrix[extruder][fromFilament][toFilament];
        float multiplier = (float)At(_multiplier, extruder, 1);
        return v * multiplier;
    }

    /// <inheritdoc/>
    public float GrabPurgeVolume(int filament)
    {
        int head = _filamentMap[filament] - 1;
        return (float)(At(_grabLength, head, 0) * 2.4);
    }

    /// <inheritdoc/>
    public (float Ec, float Nc) WipeVolume(int filament)
    {
        if (_saving)
        {
            return (15f, 15f);
        }

        float ec = (float)(filament < _primeEc.Length ? _primeEc[filament] : _primeVolume);
        float nc = (float)(filament < _primeNc.Length ? _primeNc[filament] : _primeVolume);
        return (ec, nc);
    }

    /// <summary>
    /// 一次换入的塔内冲刷量：喷嘴非空且原有耗材不同时取矩阵 × 倍率，经 <paramref name="intoObjects"/>（原版 <c>mark_wiping_extrusions</c>，
    /// 返回扣去冲进物体后的余量）；再扣 grab，不小于 0。
    /// </summary>
    public float PurgeVolume(int extruder, int? inNozzle, int filament, Func<float, float> intoObjects)
    {
        ArgumentNullException.ThrowIfNull(intoObjects);
        float v = 0;
        if (inNozzle is int prev && prev != filament)
        {
            v = intoObjects(Volume(extruder, prev, filament));
        }

        return Math.Max(0f, v - GrabPurgeVolume(filament));
    }

    internal sealed class NozzleRecorder
    {
        private readonly Dictionary<int, int> _in = [];

        public int? Get(int nozzle) => _in.TryGetValue(nozzle, out int f) ? f : null;

        public void Set(int nozzle, int filament) => _in[nozzle] = filament;
    }
}
