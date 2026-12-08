using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using SlicerNet.Core.Collections;

namespace SlicerNet.Core.Mixed;

/// <summary>
/// 渐变曲线的一个控制点〔Lix FilamentMixer.hpp <c>GradientAnchor</c>〕：
/// (x, y) 为锚点；入 / 出切线为 NaN 时取 PCHIP 缺省切线。
/// </summary>
internal readonly record struct GradientAnchor(double X, double Y, double MIn, double MOut)
{
    public static GradientAnchor Plain(double x, double y) => new(x, y, double.NaN, double.NaN);
}

/// <summary>按 x 排好的控制点表；空表表示"没有自定义曲线"，调用方改用线性范围〔FilamentMixer.hpp <c>GradientCurve</c>〕。</summary>
internal sealed class GradientCurve
{
    public static readonly GradientCurve Empty = new([]);

    public GradientCurve(IReadOnlyList<GradientAnchor> points)
    {
        ArgumentNullException.ThrowIfNull(points);
        Points = points;
    }

    public IReadOnlyList<GradientAnchor> Points { get; }

    public bool IsEmpty => Points.Count == 0;
}

/// <summary>
/// FilamentMixer 的槽位式混色（<c>filament_is_mixed</c> / <c>filament_mixed_*</c>）部分，由 Lix 原样翻译
/// 〔Lix FilamentMixer.cpp：<c>blend_color</c>、渐变曲线与比例、槽位工具、展开、清理与参数校验〕。
/// GUI 才用的 <c>filament_mixer_lerp_float</c> / <c>filament_mixer_lerp_linear_float</c>（界面取色）不译。
/// </summary>
internal static partial class FilamentMixer
{
    public const double GradientMinRatio = 0.1;

    public const double GradientMaxRatio = 0.9;

    /// <summary>两色按比例混合，返回 "#RRGGBB"〔FilamentMixer.cpp <c>blend_color</c>〕；解析失败的颜色按 (128, 128, 128)。</summary>
    public static string BlendColor(string hexA, string hexB, float ratioB)
    {
        ArgumentNullException.ThrowIfNull(hexA);
        ArgumentNullException.ThrowIfNull(hexB);
        byte r1 = 128, g1 = 128, b1 = 128;
        byte r2 = 128, g2 = 128, b2 = 128;
        ParseHex(hexA, ref r1, ref g1, ref b1);
        ParseHex(hexB, ref r2, ref g2, ref b2);
        (byte mr, byte mg, byte mb) = Lerp(r1, g1, b1, r2, g2, b2, ratioB, MixerDotRounding.Standalone);
        return CText.HexRgb(mr, mg, mb);
    }

    /// <summary>
    /// Fritsch-Carlson PCHIP 缺省切线〔FilamentMixer.cpp <c>compute_pchip_default_tangents</c>〕：少于 2 点时全为 0；
    /// 两点时两端都取唯一的割线斜率；再按单调性保护压掉平段、缩放过陡的切线。
    /// </summary>
    public static double[] ComputePchipDefaultTangents(IReadOnlyList<GradientAnchor> pts)
    {
        ArgumentNullException.ThrowIfNull(pts);
        int n = pts.Count;
        var m = new double[n];
        if (n < 2)
        {
            return m;
        }

        var d = new double[n - 1];
        for (int i = 0; i + 1 < n; ++i)
        {
            double h = Math.Max(1e-12, pts[i + 1].X - pts[i].X);
            d[i] = (pts[i + 1].Y - pts[i].Y) / h;
        }

        m[0] = d[0];
        m[n - 1] = d[n - 2];
        for (int i = 1; i + 1 < n; ++i)
        {
            m[i] = 0.5 * (d[i - 1] + d[i]);
        }

        for (int i = 0; i + 1 < n; ++i)
        {
            if (d[i] == 0.0)
            {
                m[i] = 0.0;
                m[i + 1] = 0.0;
                continue;
            }

            double a = m[i] / d[i];
            double b = m[i + 1] / d[i];
            double s = (a * a) + (b * b);
            if (s > 9.0)
            {
                double tau = 3.0 / Math.Sqrt(s);
                m[i] = tau * a * d[i];
                m[i + 1] = tau * b * d[i];
            }
        }

        return m;
    }

    /// <summary>
    /// 解析 "x,y[,m_in,m_out]|…"〔FilamentMixer.cpp <c>parse_gradient_curve</c>〕：段以 '|' 分（空段跳过），段内以 ',' 分且保留空字段；
    /// 字段数不是 2 或 4 的段、x / y 读不出（std::stod 抛异常）的段跳过；x 夹到 [0, 1]、y 夹到 [0.1, 0.9]（std::min / std::max 语义，NaN 落到上界）；
    /// 有效点少于 2 个时返回空曲线；最后按 x 排序。
    /// 原版 std::sort 对 x 相同的点次序未定义，本库用稳定排序（保持读入次序）。
    /// </summary>
    public static GradientCurve ParseGradientCurve(string s)
    {
        ArgumentNullException.ThrowIfNull(s);
        if (s.Length == 0)
        {
            return GradientCurve.Empty;
        }

        var points = new List<GradientAnchor>();
        foreach (string segment in CText.GetlineSplit(s, '|'))
        {
            if (segment.Length == 0)
            {
                continue;
            }

            string[] fields = segment.Split(',');
            if (fields.Length != 2 && fields.Length != 4)
            {
                continue; // 原版记警告后跳过
            }

            if (!CText.TryStod(fields[0], out double x) || !CText.TryStod(fields[1], out double y))
            {
                continue; // 原版 catch 后记警告、跳过
            }

            x = CMax(0.0, CMin(1.0, x));
            y = CMax(GradientMinRatio, CMin(GradientMaxRatio, y));
            points.Add(fields.Length == 4 ? new GradientAnchor(x, y, ParseTangentToken(fields[2]), ParseTangentToken(fields[3])) : GradientAnchor.Plain(x, y));
        }

        if (points.Count < 2)
        {
            return GradientCurve.Empty;
        }

        GradientAnchor[] sorted = [.. points];
        StableSort.Sort<GradientAnchor>(sorted, Comparer<GradientAnchor>.Create((a, b) => a.X < b.X ? -1 : (b.X < a.X ? 1 : 0)));
        return new GradientCurve(sorted);
    }

    /// <summary>
    /// 曲线写回文本〔FilamentMixer.cpp <c>serialize_gradient_curve</c>〕：有任一有限切线的点写 4 段（NaN 切线写空），否则写 2 段；各数 "%.4f"；空曲线为空串。
    /// </summary>
    public static string SerializeGradientCurve(GradientCurve c)
    {
        ArgumentNullException.ThrowIfNull(c);
        if (c.IsEmpty)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        for (int i = 0; i < c.Points.Count; ++i)
        {
            if (i > 0)
            {
                sb.Append('|');
            }

            GradientAnchor a = c.Points[i];
            bool hasIn = double.IsFinite(a.MIn);
            bool hasOut = double.IsFinite(a.MOut);
            sb.Append(CText.FormatFixed4(a.X)).Append(',').Append(CText.FormatFixed4(a.Y));
            if (hasIn || hasOut)
            {
                sb.Append(',').Append(hasIn ? CText.FormatFixed4(a.MIn) : string.Empty).Append(',').Append(hasOut ? CText.FormatFixed4(a.MOut) : string.Empty);
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// 在 t 处取曲线值〔FilamentMixer.cpp <c>sample_gradient_curve</c>〕：少于 2 点为 0.5；t 在首点之前 / 末点之后取端点 y；
    /// 否则在所在区间按三次 Hermite（切线缺省为 PCHIP，可被锚点的入 / 出切线覆盖）求值，再夹到 [0.1, 0.9]。
    /// </summary>
    public static double SampleGradientCurve(GradientCurve c, double t)
    {
        ArgumentNullException.ThrowIfNull(c);
        IReadOnlyList<GradientAnchor> pts = c.Points;
        if (pts.Count < 2)
        {
            return 0.5;
        }

        if (t <= pts[0].X)
        {
            return pts[0].Y;
        }

        if (t >= pts[^1].X)
        {
            return pts[^1].Y;
        }

        double[] mDef = ComputePchipDefaultTangents(pts);
        int n = pts.Count;
        for (int i = 1; i < n; ++i)
        {
            double x0 = pts[i - 1].X;
            double x1 = pts[i].X;
            if (t > x1)
            {
                continue;
            }

            double y0 = pts[i - 1].Y;
            double y1 = pts[i].Y;
            double h = Math.Max(1e-12, x1 - x0);
            double mLeft = double.IsFinite(pts[i - 1].MOut) ? pts[i - 1].MOut : mDef[i - 1];
            double mRight = double.IsFinite(pts[i].MIn) ? pts[i].MIn : mDef[i];

            double u = (t - x0) / h;
            double u2 = u * u;
            double u3 = u2 * u;
            double h00 = (2.0 * u3) - (3.0 * u2) + 1.0;
            double h10 = u3 - (2.0 * u2) + u;
            double h01 = (-2.0 * u3) + (3.0 * u2);
            double h11 = u3 - u2;
            double y = (h00 * y0) + (h10 * h * mLeft) + (h01 * y1) + (h11 * h * mRight);
            if (y < GradientMinRatio)
            {
                y = GradientMinRatio;
            }

            if (y > GradientMaxRatio)
            {
                y = GradientMaxRatio;
            }

            return y;
        }

        return pts[^1].Y;
    }

    /// <summary>
    /// 逗号分隔的比例〔FilamentMixer.cpp <c>parse_mixed_ratios</c>〕：std::stod 读出且 &gt; 0 的才收；个数不等于分量数（或分量数为 0）时全取 1/n；
    /// 否则和不为 1（差 &gt; 1e-6）时归一。
    /// </summary>
    public static double[] ParseMixedRatios(string str, int nComponents)
    {
        ArgumentNullException.ThrowIfNull(str);
        var ratios = new List<double>();
        if (str.Length > 0)
        {
            foreach (string token in CText.GetlineSplit(str, ','))
            {
                if (CText.TryStod(token, out double val) && val > 0.0)
                {
                    ratios.Add(val);
                }
            }
        }

        if (ratios.Count != nComponents || nComponents == 0)
        {
            var equal = new double[nComponents];
            Array.Fill(equal, nComponents > 0 ? 1.0 / nComponents : 0.0);
            return equal;
        }

        double sum = 0.0;
        foreach (double r in ratios)
        {
            sum += r; // std::accumulate 自左向右
        }

        double[] output = [.. ratios];
        if (sum > 0.0 && Math.Abs(sum - 1.0) > 1e-6)
        {
            for (int i = 0; i < output.Length; i++)
            {
                output[i] /= sum;
            }
        }

        return output;
    }

    public static bool HasAnyMixedFilament(IReadOnlyList<bool> isMixed)
    {
        ArgumentNullException.ThrowIfNull(isMixed);
        foreach (bool v in isMixed)
        {
            if (v)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>分量缺失、少于 2 个或越出 1…<paramref name="numPhysical"/> 的混色槽（0 起）〔FilamentMixer.cpp <c>check_mixed_filament_integrity</c>〕。</summary>
    public static List<int> CheckMixedFilamentIntegrity(IReadOnlyList<bool> isMixed, IReadOnlyList<string> compStrs, int numPhysical)
    {
        ArgumentNullException.ThrowIfNull(isMixed);
        ArgumentNullException.ThrowIfNull(compStrs);
        var broken = new List<int>();
        for (int i = 0; i < isMixed.Count; ++i)
        {
            if (!isMixed[i])
            {
                continue;
            }

            if (i >= compStrs.Count || compStrs[i].Length == 0)
            {
                broken.Add(i);
                continue;
            }

            List<uint> comps = ParseMixedComponents(compStrs[i]);
            if (comps.Count < 2)
            {
                broken.Add(i);
                continue;
            }

            foreach (uint c in comps)
            {
                if (c < 1 || c > numPhysical)
                {
                    broken.Add(i);
                    break;
                }
            }
        }

        return broken;
    }

    /// <summary>耗材表（0 起）中的混色槽换成其分量（≥ 1 的分量号减 1），升序去重〔FilamentMixer.cpp <c>expand_mixed_filaments</c>〕。</summary>
    public static List<int> ExpandMixedFilaments(IReadOnlyList<int> extruders0, IReadOnlyList<bool> isMixed, IReadOnlyList<string> compStrs)
    {
        ArgumentNullException.ThrowIfNull(extruders0);
        ArgumentNullException.ThrowIfNull(isMixed);
        ArgumentNullException.ThrowIfNull(compStrs);
        var result = new SortedSet<int>();
        foreach (int ext in extruders0)
        {
            if (ext >= 0 && ext < isMixed.Count && isMixed[ext] && ext < compStrs.Count)
            {
                foreach (uint c in ParseMixedComponents(compStrs[ext]))
                {
                    if (c >= 1)
                    {
                        result.Add((int)(c - 1));
                    }
                }
            }
            else
            {
                result.Add(ext);
            }
        }

        return [.. result];
    }

    /// <summary>
    /// 删掉物理耗材 <paramref name="del1"/>（1 起）后改写混色槽的分量〔FilamentMixer.cpp <c>remap_mixed_components_on_delete</c>〕：
    /// 等于它的写 0（已删哨兵），大于它的减 1。
    /// </summary>
    public static void RemapMixedComponentsOnDelete(IReadOnlyList<bool> isMixed, IList<string> compStrs, uint del1)
    {
        ArgumentNullException.ThrowIfNull(isMixed);
        ArgumentNullException.ThrowIfNull(compStrs);
        for (int i = 0; i < isMixed.Count; ++i)
        {
            if (!isMixed[i] || i >= compStrs.Count || compStrs[i].Length == 0)
            {
                continue;
            }

            List<uint> comps = ParseMixedComponents(compStrs[i]);
            var sb = new StringBuilder();
            for (int j = 0; j < comps.Count; ++j)
            {
                if (j > 0)
                {
                    sb.Append(',');
                }

                uint c = comps[j] == del1 ? 0u : (comps[j] > del1 ? comps[j] - 1 : comps[j]);
                sb.Append(c.ToString(CultureInfo.InvariantCulture));
            }

            compStrs[i] = sb.ToString();
        }
    }

    public static void ExpandMixedSlotsInUnprintables(IList<SortedSet<int>> unprintables, IReadOnlyList<bool> isMixed, IReadOnlyList<string> compStrs)
    {
        ArgumentNullException.ThrowIfNull(unprintables);
        ArgumentNullException.ThrowIfNull(isMixed);
        ArgumentNullException.ThrowIfNull(compStrs);
        for (int k = 0; k < unprintables.Count; k++)
        {
            var expanded = new SortedSet<int>();
            foreach (int fid in unprintables[k])
            {
                if (fid >= 0 && fid < isMixed.Count && isMixed[fid] && fid < compStrs.Count)
                {
                    foreach (uint c in ParseMixedComponents(compStrs[fid]))
                    {
                        if (c >= 1)
                        {
                            expanded.Add((int)(c - 1));
                        }
                    }
                }
                else
                {
                    expanded.Add(fid);
                }
            }

            unprintables[k] = expanded;
        }
    }

    /// <summary>非空但解析不出 2 个点的曲线槽清为空（退回线性范围）〔FilamentMixer.cpp <c>sanitize_mixed_gradient_curve_array</c>〕。</summary>
    public static void SanitizeMixedGradientCurveArray(IList<string> vals)
    {
        ArgumentNullException.ThrowIfNull(vals);
        for (int i = 0; i < vals.Count; ++i)
        {
            if (vals[i].Length > 0 && ParseGradientCurve(vals[i]).IsEmpty)
            {
                vals[i] = string.Empty; // 原版记警告
            }
        }
    }

    /// <summary>
    /// 混色参数校验〔FilamentMixer.cpp <c>validate_mixed_filament_params</c>〕：返回按选项名排序（std::map，键为 ASCII，按序数比较）的错误文本，
    /// 同一键的多条以 "; " 连接。原版在 <c>validate(FullPrintConfig)</c> 调用，有错即不切。
    /// </summary>
    public static SortedDictionary<string, string> ValidateMixedFilamentParams(
        IReadOnlyList<bool> isMixed,
        IReadOnlyList<string> compStrs,
        IReadOnlyList<string> ratioStrs,
        IReadOnlyList<bool> gradientFlags,
        IReadOnlyList<string> gradientRangeStrs,
        IReadOnlyList<string> gradientCurveStrs)
    {
        ArgumentNullException.ThrowIfNull(isMixed);
        ArgumentNullException.ThrowIfNull(compStrs);
        ArgumentNullException.ThrowIfNull(ratioStrs);
        ArgumentNullException.ThrowIfNull(gradientFlags);
        ArgumentNullException.ThrowIfNull(gradientRangeStrs);
        ArgumentNullException.ThrowIfNull(gradientCurveStrs);
        var errors = new SortedDictionary<string, string>(StringComparer.Ordinal);

        if (HasMixedSubParamsSpecified(compStrs, ratioStrs, gradientFlags) && !HasAnyMixedFilament(isMixed))
        {
            AppendError(errors, "filament_is_mixed", "must be set when mixed filament parameters are specified");
            return errors;
        }

        if (!HasAnyMixedFilament(isMixed))
        {
            return errors;
        }

        int slotCount = isMixed.Count;

        // 规则 1：分量与比例数组须覆盖每个槽位。
        CheckMixedArraySizeRequired(errors, "filament_mixed_components", compStrs.Count, slotCount);
        CheckMixedArraySizeRequired(errors, "filament_mixed_sublayer_ratios", ratioStrs.Count, slotCount);

        // 规则 2：有槽位开渐变时，渐变与范围数组须覆盖每个槽位。
        bool gradientSpecified = HasAnyMixedFilament(gradientFlags);
        if (gradientSpecified)
        {
            CheckMixedArraySizeRequired(errors, "filament_mixed_gradient", gradientFlags.Count, slotCount);
            CheckMixedArraySizeRequired(errors, "filament_mixed_gradient_range", gradientRangeStrs.Count, slotCount);
        }

        // 规则 3：有非空曲线时，曲线数组须覆盖每个槽位。
        bool curveSpecified = false;
        foreach (string c in gradientCurveStrs)
        {
            curveSpecified |= c.Length > 0;
        }

        if (curveSpecified)
        {
            CheckMixedArraySizeRequired(errors, "filament_mixed_gradient_curve", gradientCurveStrs.Count, slotCount);
        }

        int numPhysical = 0;
        foreach (bool v in isMixed)
        {
            if (!v)
            {
                ++numPhysical;
            }
        }

        for (int i = 0; i < isMixed.Count; ++i)
        {
            if (!isMixed[i])
            {
                continue;
            }

            string slot = "slot " + Str(i + 1);
            string compStr = i < compStrs.Count ? compStrs[i] : string.Empty;
            if (!TryParseMixedComponentsStrict(compStr, out List<uint> components, out string compErr))
            {
                AppendError(errors, "filament_mixed_components", slot + ": " + compErr);
                continue;
            }

            foreach (uint c in components)
            {
                if (c > numPhysical)
                {
                    AppendError(errors, "filament_mixed_components", slot + ": component " + Str(c) + " out of range (max physical filament index is " + Str(numPhysical) + ")");
                    break;
                }

                if (c == i + 1)
                {
                    AppendError(errors, "filament_mixed_components", slot + ": cannot reference itself as a component");
                    break;
                }

                long idx0 = (long)c - 1;
                if (idx0 < isMixed.Count && isMixed[(int)idx0])
                {
                    AppendError(errors, "filament_mixed_components", slot + ": component " + Str(c) + " references a mixed filament slot");
                    break;
                }
            }

            string ratioStr = i < ratioStrs.Count ? ratioStrs[i] : string.Empty;
            if (!TryParseMixedRatiosStrict(ratioStr, components.Count, out string ratioErr))
            {
                AppendError(errors, "filament_mixed_sublayer_ratios", slot + ": " + ratioErr);
            }

            bool gradientOn = i < gradientFlags.Count && gradientFlags[i];
            if (gradientOn)
            {
                if (components.Count != 2)
                {
                    AppendError(errors, "filament_mixed_gradient", slot + ": gradient requires exactly 2 components");
                }

                if (gradientSpecified)
                {
                    string rangeStr = i < gradientRangeStrs.Count ? gradientRangeStrs[i] : string.Empty;
                    if (!ValidateGradientRangeStrict(rangeStr, out string rangeErr))
                    {
                        AppendError(errors, "filament_mixed_gradient_range", slot + ": " + rangeErr);
                    }
                }

                if (curveSpecified)
                {
                    string curveStr = i < gradientCurveStrs.Count ? gradientCurveStrs[i] : string.Empty;
                    if (curveStr.Length > 0 && ParseGradientCurve(curveStr).IsEmpty)
                    {
                        AppendError(errors, "filament_mixed_gradient_curve", slot + ": invalid curve (need at least 2 valid control points)");
                    }
                }
            }
        }

        return errors;
    }

    /// <summary>
    /// 严格读分量〔FilamentMixer.cpp <c>try_parse_mixed_components_strict</c>〕：空串、空项、std::stol 读不出或 &lt; 1、少于 2 个、重复都报错。
    /// </summary>
    private static bool TryParseMixedComponentsStrict(string str, out List<uint> components, out string err)
    {
        components = [];
        err = string.Empty;
        if (str.Length == 0)
        {
            err = "empty component list";
            return false;
        }

        foreach (string token in CText.GetlineSplit(str, ','))
        {
            if (token.Length == 0)
            {
                err = "empty component index";
                return false;
            }

            if (!CText.TryStolPrefix(token, out long val))
            {
                err = "invalid component index \"" + token + "\"";
                return false;
            }

            if (val < 1)
            {
                err = "component index must be >= 1 (got " + token + ")";
                return false;
            }

            // 原版 static_cast<unsigned> 取模回绕，之后按回绕值取下标是未定义行为；本库超出 uint 范围按参数错误报（比原版严）。
            if (val > uint.MaxValue)
            {
                err = "component index out of range (got " + token + ")";
                return false;
            }

            components.Add((uint)val);
        }

        if (components.Count < 2)
        {
            err = "at least 2 components required (got " + Str(components.Count) + ")";
            return false;
        }

        var seen = new HashSet<uint>();
        foreach (uint c in components)
        {
            if (!seen.Add(c))
            {
                err = "duplicate component index " + Str(c);
                return false;
            }
        }

        return true;
    }

    /// <summary>严格读比例〔FilamentMixer.cpp <c>try_parse_mixed_ratios_strict</c>〕：空串合法；空项、读不出、不为正、个数不符都报错。</summary>
    private static bool TryParseMixedRatiosStrict(string str, int nComponents, out string err)
    {
        err = string.Empty;
        if (str.Length == 0)
        {
            return true;
        }

        int count = 0;
        foreach (string token in CText.GetlineSplit(str, ','))
        {
            if (token.Length == 0)
            {
                err = "empty ratio value";
                return false;
            }

            if (!CText.TryStod(token, out double val))
            {
                err = "invalid ratio \"" + token + "\"";
                return false;
            }

            if (!(val > 0.0))
            {
                err = "ratio must be positive (got " + token + ")";
                return false;
            }

            count++;
        }

        if (count != nComponents)
        {
            err = "expected " + Str(nComponents) + " ratio(s), got " + Str(count);
            return false;
        }

        return true;
    }

    /// <summary>严格读渐变范围〔FilamentMixer.cpp <c>validate_gradient_range_strict</c>〕：空串合法；须 sscanf "%f,%f" 读出两个且都在 (0, 1)。</summary>
    private static bool ValidateGradientRangeStrict(string str, out string err)
    {
        err = string.Empty;
        if (str.Length == 0)
        {
            return true;
        }

        if (CText.ScanFloatPair(str, out float v0, out float v1) != 2)
        {
            err = "expected two comma-separated floats, e.g. \"0.10,0.90\"";
            return false;
        }

        if (!(v0 > 0f && v0 < 1f && v1 > 0f && v1 < 1f))
        {
            err = "start and end ratios must be in (0, 1)";
            return false;
        }

        return true;
    }

    private static void AppendError(SortedDictionary<string, string> errors, string key, string msg)
    {
        errors[key] = errors.TryGetValue(key, out string? prev) ? prev + "; " + msg : msg;
    }

    private static bool HasMixedSubParamsSpecified(IReadOnlyList<string> compStrs, IReadOnlyList<string> ratioStrs, IReadOnlyList<bool> gradientFlags)
    {
        foreach (string s in compStrs)
        {
            if (s.Length > 0)
            {
                return true;
            }
        }

        foreach (string s in ratioStrs)
        {
            if (s.Length > 0)
            {
                return true;
            }
        }

        return HasAnyMixedFilament(gradientFlags);
    }

    private static void CheckMixedArraySizeRequired(SortedDictionary<string, string> errors, string optKey, int actualSize, int expectedSize)
    {
        if (actualSize != expectedSize)
        {
            AppendError(errors, optKey, "array size " + Str(actualSize) + " does not match filament slot count " + Str(expectedSize));
        }
    }

    /// <summary>
    /// 切线记号〔FilamentMixer.cpp <c>parse_tangent_token</c>〕：空串或 "nan"（不区分大小写）为 NaN；std::stod 读不出或非有限也为 NaN。
    /// </summary>
    private static double ParseTangentToken(string tok)
    {
        if (tok.Length == 0 || string.Equals(tok, "nan", StringComparison.OrdinalIgnoreCase))
        {
            return double.NaN;
        }

        return CText.TryStod(tok, out double v) && double.IsFinite(v) ? v : double.NaN;
    }

    /// <summary>std::min(a, b)：b &lt; a 时取 b，否则取 a（NaN 不小于任何数）。</summary>
    private static double CMin(double a, double b) => b < a ? b : a;

    /// <summary>std::max(a, b)：a &lt; b 时取 b，否则取 a。</summary>
    private static double CMax(double a, double b) => a < b ? b : a;

    private static string Str(long v) => v.ToString(CultureInfo.InvariantCulture);
}
