using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Mixed;

/// <summary>
/// 两种乘加舍入方式：Lix 的 macOS 参照构建（arm64 clang，-ffp-contract=on）对同一段多项式点积在两处生成了不同的指令序列。
/// 照 Windows 构建（x64 没有 FMA 指令）两者现都逐项先乘后加、分别舍入，结果相同；枚举保留以免改调用方。
/// </summary>
internal enum MixerDotRounding
{
    /// <summary>
    /// 独立函数 <c>Slic3r::filament_mixer_lerp</c>（MixedFilament.cpp 的显示色混合调用它）：循环按 4 展开，
    /// 前 328 项乘、加分别舍入，最后 2 项为融合乘加。
    /// </summary>
    Standalone,

    /// <summary><c>Slic3r::blend_color_multi</c>（FilamentMixer.cpp，配色推荐用）内联的点积：330 项全部融合乘加。</summary>
    Inlined,
}

/// <summary>
/// FilamentMixer 颜料混色与混色槽校验，由 Lix 原样翻译〔Lix FilamentMixerModel.hpp <c>compute_poly_features</c>/<c>lerp</c>；
/// FilamentMixer.cpp <c>filament_mixer_lerp</c>、<c>parse_hex</c>、<c>blend_color_multi</c>、
/// <c>parse_mixed_components</c>、<c>check_mixed_filament_type_consistency</c>〕。
/// </summary>
internal static partial class FilamentMixer
{
    private const int StandaloneUnfusedTerms = 328;

    /// <summary>
    /// 两色混合，t = 0 全为色 1、t = 1 全为色 2〔Lix FilamentMixerModel.hpp <c>lerp</c>〕。
    /// 点积逐项先乘后加（见 <see cref="MixerDotRounding"/>）；结果截断取整后夹到 [0, 255]。
    /// </summary>
    public static (byte R, byte G, byte B) Lerp(byte r1, byte g1, byte b1, byte r2, byte g2, byte b2, float t, MixerDotRounding rounding)
    {
        if (t <= 0.0f)
        {
            return (r1, g1, b1);
        }

        if (t >= 1.0f)
        {
            return (r2, g2, b2);
        }

        Span<double> x = [r1, g1, b1, r2, g2, b2, t];
        Span<double> features = stackalloc double[FilamentMixerModel.FeatureCount];
        ComputePolyFeatures(x, features);

        Span<byte> outc = stackalloc byte[3];
        double[] coef = FilamentMixerModel.Coef;
        for (int c = 0; c < 3; ++c)
        {
            double sum = FilamentMixerModel.Intercept[c];
            if (rounding == MixerDotRounding.Inlined)
            {
                for (int i = 0; i < FilamentMixerModel.FeatureCount; ++i)
                {
                    sum += features[i] * coef[(i * 3) + c];
                }
            }
            else
            {
                for (int i = 0; i < StandaloneUnfusedTerms; ++i)
                {
                    sum += features[i] * coef[(i * 3) + c];
                }

                for (int i = StandaloneUnfusedTerms; i < FilamentMixerModel.FeatureCount; ++i)
                {
                    sum += features[i] * coef[(i * 3) + c];
                }
            }

            // 截断取整（同 numpy astype(int)），再夹到 [0, 255]。
            int val = (int)sum;
            if (val < 0)
            {
                val = 0;
            }

            if (val > 255)
            {
                val = 255;
            }

            outc[c] = (byte)val;
        }

        return (outc[0], outc[1], outc[2]);
    }

    private static void ComputePolyFeatures(ReadOnlySpan<double> x, Span<double> output)
    {
        byte[] powers = FilamentMixerModel.Powers;
        for (int i = 0; i < FilamentMixerModel.FeatureCount; ++i)
        {
            double val = 1.0;
            for (int j = 0; j < FilamentMixerModel.InputCount; ++j)
            {
                int exp = powers[(i * FilamentMixerModel.InputCount) + j];
                if (exp != 0)
                {
                    double bas = x[j];
                    double p = 1.0;
                    for (int e = 0; e < exp; ++e)
                    {
                        p *= bas;
                    }

                    val *= p;
                }
            }

            output[i] = val;
        }
    }

    /// <summary>失败时保持调用方给的缺省值。</summary>
    private static void ParseHex(string hex, ref byte r, ref byte g, ref byte b)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(hex) < 7 || hex.Length == 0 || hex[0] != '#')
        {
            return;
        }

        if (!CText.ScanHexTriplet(hex, out uint rv, out uint gv, out uint bv))
        {
            return;
        }

        r = unchecked((byte)rv);
        g = unchecked((byte)gv);
        b = unchecked((byte)bv);
    }

    /// <summary>
    /// 按整数权重混合 N 色〔Lix FilamentMixer.cpp <c>blend_color_multi</c>〕：
    /// 先查标准配色实测表（<see cref="ColorDecomposeRecipe.LookupMeasuredBlendColor"/>），查不到再逐对累加混合。
    /// </summary>
    public static string BlendColorMulti(IReadOnlyList<string> hexColors, IReadOnlyList<int> weights)
    {
        ArgumentNullException.ThrowIfNull(hexColors);
        ArgumentNullException.ThrowIfNull(weights);
        if (hexColors.Count >= 2 && hexColors.Count == weights.Count)
        {
            string measured = ColorDecomposeRecipe.LookupMeasuredBlendColor(hexColors, weights);
            if (measured.Length != 0)
            {
                return measured;
            }
        }

        if (hexColors.Count == 0)
        {
            return "#000000";
        }

        if (hexColors.Count == 1)
        {
            byte cr = 128, cg = 128, cb = 128;
            ParseHex(hexColors[0], ref cr, ref cg, ref cb);
            return CText.HexRgb(cr, cg, cb);
        }

        byte r = 128, g = 128, b = 128;
        int accumulated = 0;
        for (int i = 0; i < hexColors.Count && i < weights.Count; ++i)
        {
            if (weights[i] <= 0)
            {
                continue;
            }

            byte cr = 128, cg = 128, cb = 128;
            ParseHex(hexColors[i], ref cr, ref cg, ref cb);
            if (accumulated == 0)
            {
                r = cr;
                g = cg;
                b = cb;
                accumulated = weights[i];
            }
            else
            {
                int newTotal = accumulated + weights[i];
                float t = (float)weights[i] / (float)newTotal;
                (r, g, b) = Lerp(r, g, b, cr, cg, cb, t, MixerDotRounding.Inlined);
                accumulated = newTotal;
            }
        }

        if (accumulated == 0)
        {
            return "#000000";
        }

        return CText.HexRgb(r, g, b);
    }

    /// <summary>
    /// 逗号分隔的 1 起始分量号〔Lix FilamentMixer.cpp <c>parse_mixed_components</c>〕：
    /// 每段按 std::stoi（前导空白、符号，不要求读完）；转换失败或越界的段跳过，负值跳过。
    /// </summary>
    public static List<uint> ParseMixedComponents(string str)
    {
        ArgumentNullException.ThrowIfNull(str);
        var components = new List<uint>();
        if (str.Length == 0)
        {
            return components;
        }

        foreach (string token in CText.GetlineSplit(str, ','))
        {
            if (CText.TryStoiPrefix(token, out int val) && val >= 0)
            {
                components.Add((uint)val);
            }
        }

        return components;
    }

    /// <summary>
    /// 分量材料类型不一致的混色槽（0 起始配置序号）〔Lix FilamentMixer.cpp <c>check_mixed_filament_type_consistency</c>〕。
    /// </summary>
    public static List<int> CheckMixedFilamentTypeConsistency(IReadOnlyList<bool> isMixed, IReadOnlyList<string> compStrs, IReadOnlyList<string> filamentTypes)
    {
        ArgumentNullException.ThrowIfNull(isMixed);
        ArgumentNullException.ThrowIfNull(compStrs);
        ArgumentNullException.ThrowIfNull(filamentTypes);
        var result = new List<int>();
        for (int i = 0; i < isMixed.Count; ++i)
        {
            if (!isMixed[i])
            {
                continue;
            }

            if (i >= compStrs.Count || compStrs[i].Length == 0)
            {
                continue;
            }

            List<uint> comps = ParseMixedComponents(compStrs[i]);
            if (comps.Count < 2)
            {
                continue;
            }

            string? refType = null;
            bool mismatch = false;
            foreach (uint c in comps)
            {
                if (c == 0)
                {
                    continue; // 已删分量的哨兵
                }

                long idx = (long)c - 1;
                if (idx >= filamentTypes.Count)
                {
                    continue;
                }

                // 原版以空串表示“尚未取到参照类型”：参照类型本身为空串时下一个分量重新取参照。
                if (string.IsNullOrEmpty(refType))
                {
                    refType = filamentTypes[(int)idx];
                }
                else if (!string.Equals(filamentTypes[(int)idx], refType, StringComparison.Ordinal))
                {
                    mismatch = true;
                    break;
                }
            }

            if (mismatch)
            {
                result.Add(i);
            }
        }

        return result;
    }
}
