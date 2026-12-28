using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SlicerNet.Core.Mixed;

/// <summary>
/// 混色耗材列表的持有与序列化，由 Lix 原样翻译〔Lix MixedFilament.cpp / .hpp <c>MixedFilamentManager</c>〕。
/// 只译编辑侧用到的部分：载入/序列化（逐字节同原版）、显示色、虚拟号映射、图案与渐变编码工具、删除重映射；
/// 切片期解析、渐变设置与自动配对行见 MixedFilamentManager.Slicing.cs。
/// 显示色总按原版缺省显示上下文计算（Local-Z 预览与偏置表观色关闭、壁圈数 1）。虚拟耗材号从 物理数 + 1 起，只给启用且未删除的行编号。
/// </summary>
internal sealed partial class MixedFilamentManager
{
    /// <summary>渐变分量编码支持的最大物理耗材数〔Lix MixedFilament.hpp〕。</summary>
    public const int MaxPhysicalFilaments = 64;

    private const string FallbackDisplayColor = "#26A69A";

    private ulong _nextStableId = 1;

    /// <summary>混色行（可直接增删改，同原版 <c>mixed_filaments()</c>）。</summary>
    public List<MixedFilament> MixedFilaments { get; } = [];

    /// <summary>设置与各行逐字段相同。</summary>
    internal bool SameAs(MixedFilamentManager other) =>
        _nextStableId == other._nextStableId && GradientMode == other.GradientMode && HeightLowerBound.Equals(other.HeightLowerBound)
        && HeightUpperBound.Equals(other.HeightUpperBound) && AdvancedDithering == other.AdvancedDithering
        && Pipeline.SliceBase.Each(MixedFilaments, other.MixedFilaments, static (a, b) => a.SameAs(b));

    // ---- 内部工具 ----

    private static ulong CanonicalPairKey(uint a, uint b)
    {
        uint lo = Math.Min(a, b);
        uint hi = Math.Max(a, b);
        return ((ulong)lo << 32) | hi;
    }

    private static int ClampInt(int v, int lo, int hi) => Math.Max(lo, Math.Min(hi, v));

    /// <summary>std::clamp（float）。</summary>
    private static float ClampF(float v, float lo, float hi) => v < lo ? lo : (hi < v ? hi : v);

    private static float ClampSurfaceOffset(float v) => ClampF(v, -2f, 2f);

    /// <summary>〔Lix <c>parse_hex_color</c>〕按 UTF-8 字节取两位子串，std::stoi 16 进制；任一失败整体为黑。</summary>
    private static (int R, int G, int B) ParseHexColor(string hex)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(hex);
        if (bytes.Length >= 7 && bytes[0] == (byte)'#')
        {
            if (TryByteHex(bytes, 1, out int r) && TryByteHex(bytes, 3, out int g) && TryByteHex(bytes, 5, out int b))
            {
                return (r, g, b);
            }
        }

        return (0, 0, 0);
    }

    private static bool TryByteHex(byte[] bytes, int at, out int value)
    {
        // std::string 字节子串；非 ASCII 字节既非空白也非十六进制位，按 Latin-1 映射即可。
        string sub = Encoding.Latin1.GetString(bytes, at, 2);
        int nul = sub.IndexOf('\0', StringComparison.Ordinal);
        if (nul >= 0)
        {
            sub = sub[..nul];
        }

        return CText.TryStoiHex(sub, out value);
    }

    private static string RgbToHex(int r, int g, int b) => CText.HexRgb(r, g, b);

    /// <summary>〔Lix <c>format_surface_offset_token</c>〕4 位小数后去尾零、去尾点，"-0" 记为 "0"。</summary>
    public static string FormatSurfaceOffsetToken(float value)
    {
        string output = CText.FormatFixed4(ClampSurfaceOffset(value));
        while (output.Length != 0 && output[^1] == '0')
        {
            output = output[..^1];
        }

        if (output.Length != 0 && output[^1] == '.')
        {
            output = output[..^1];
        }

        if (output == "-0")
        {
            output = "0";
        }

        return output.Length == 0 ? "0" : output;
    }

    /// <summary>逐行解析结果（<see cref="ParseRowDefinition"/> 的输出参数组）。</summary>
    private sealed class RowFields
    {
        public uint A;
        public uint B;
        public ulong StableId;
        public bool Enabled;
        public bool Custom;
        public bool OriginAuto;
        public int MixBPercent;
        public bool PointillismAllFilaments;
        public string GradientComponentIds = string.Empty;
        public string GradientComponentWeights = string.Empty;
        public string ManualPattern = string.Empty;
        public int DistributionMode;
        public int LocalZMaxSublayers;
        public float ComponentASurfaceOffset;
        public float ComponentBSurfaceOffset;
        public bool Deleted;
        public bool GradientEnabled;
        public float GradientStart;
        public float GradientEnd;
        public int CmMode;
    }

    private static bool ParseRowDefinition(string row, RowFields f)
    {
        var tokens = new List<string>();
        foreach (string token in CText.GetlineSplit(row, ','))
        {
            tokens.Add(CText.Trim(token));
        }

        if (tokens.Count < 4)
        {
            return false;
        }

        int[] values = [0, 0, 1, 1, 50];
        if (tokens.Count == 4)
        {
            // 旧格式：a,b,enabled,mix
            if (!CText.TryParseIntToken(tokens[0], out values[0])
                || !CText.TryParseIntToken(tokens[1], out values[1])
                || !CText.TryParseIntToken(tokens[2], out values[2])
                || !CText.TryParseIntToken(tokens[3], out values[4]))
            {
                return false;
            }
        }
        else
        {
            // 现格式：a,b,enabled,custom,mix[,pointillism_all[,pattern]]
            for (int i = 0; i < 5; ++i)
            {
                if (!CText.TryParseIntToken(tokens[i], out values[i]))
                {
                    return false;
                }
            }
        }

        if (values[0] <= 0 || values[1] <= 0)
        {
            return false;
        }

        f.A = (uint)values[0];
        f.B = (uint)values[1];
        f.StableId = 0;
        f.Enabled = values[2] != 0;
        f.Custom = tokens.Count == 4 || values[3] != 0;
        f.OriginAuto = !f.Custom;
        f.MixBPercent = ClampInt(values[4], 0, 100);
        f.PointillismAllFilaments = false;
        f.GradientComponentIds = string.Empty;
        f.GradientComponentWeights = string.Empty;
        f.ManualPattern = string.Empty;
        f.DistributionMode = (int)MixedDistributionMode.Simple;
        f.LocalZMaxSublayers = 0;
        f.ComponentASurfaceOffset = 0f;
        f.ComponentBSurfaceOffset = 0f;
        f.Deleted = false;
        f.GradientEnabled = false;
        f.GradientStart = MixedFilament.DefaultGradientDominant;
        f.GradientEnd = MixedFilament.DefaultGradientMinority;
        f.CmMode = -1;

        int tokenIdx = 5;
        if (tokens.Count >= 6)
        {
            // 兼容：token[5] 旧为点彩标志 "0"/"1" 或图案；新为元数据记号（g… / m… / r…）。
            string legacy = tokens[5];
            if (legacy == "0" || legacy == "1")
            {
                f.PointillismAllFilaments = legacy == "1";
                tokenIdx = 6;
            }
            else if (legacy.Length == 0 || legacy[0] is 'g' or 'G' or 'm' or 'M' or 'r' or 'R')
            {
                tokenIdx = 5;
            }
            else
            {
                f.ManualPattern = legacy;
                tokenIdx = 6;
            }
        }

        var patternTokens = new List<string>();
        if (f.ManualPattern.Length != 0)
        {
            patternTokens.Add(f.ManualPattern);
        }

        for (int i = tokenIdx; i < tokens.Count; ++i)
        {
            string tok = tokens[i];
            if (tok.Length == 0)
            {
                continue;
            }

            char c0 = tok[0];
            if (c0 is 'g' or 'G')
            {
                f.GradientComponentIds = tok[1..];
                continue;
            }

            if (c0 is 'w' or 'W')
            {
                f.GradientComponentWeights = tok[1..];
                continue;
            }

            if (c0 is 'm' or 'M')
            {
                if (CText.TryParseIntToken(tok[1..], out int parsedMode))
                {
                    f.DistributionMode = ClampInt(parsedMode, (int)MixedDistributionMode.LayerCycle, (int)MixedDistributionMode.Simple);
                }

                continue;
            }

            if (c0 is 'z' or 'Z')
            {
                if (CText.TryParseIntToken(tok[1..], out int parsedMaxSublayers))
                {
                    f.LocalZMaxSublayers = Math.Max(0, parsedMaxSublayers);
                }

                continue;
            }

            if (c0 is 'x' or 'X' && Utf8Length(tok) >= 3)
            {
                char component = tok[1] is >= 'A' and <= 'Z' ? (char)(tok[1] + 32) : tok[1];
                if (component is 'a' or 'b')
                {
                    if (CText.TryParseFloatToken(tok[2..], out float parsedOffset))
                    {
                        if (component == 'a')
                        {
                            f.ComponentASurfaceOffset = ClampSurfaceOffset(parsedOffset);
                        }
                        else
                        {
                            f.ComponentBSurfaceOffset = ClampSurfaceOffset(parsedOffset);
                        }
                    }

                    continue;
                }
            }

            if (c0 is 'd' or 'D')
            {
                if (CText.TryParseIntToken(tok[1..], out int parsedDeleted))
                {
                    f.Deleted = parsedDeleted != 0;
                }

                continue;
            }

            if (c0 is 'o' or 'O')
            {
                if (CText.TryParseIntToken(tok[1..], out int parsedOriginAuto))
                {
                    f.OriginAuto = parsedOriginAuto != 0;
                }

                continue;
            }

            if (c0 is 'u' or 'U')
            {
                if (CText.TryParseUInt64Token(tok[1..], out ulong parsedStableId))
                {
                    f.StableId = parsedStableId;
                }

                continue;
            }

            if (c0 is 'c' or 'C' && Utf8Length(tok) >= 3 && tok.Length >= 2 && tok[1] is 'm' or 'M')
            {
                if (CText.TryParseIntToken(tok[2..], out int v))
                {
                    f.CmMode = Math.Clamp(v, -1, 3);
                }

                continue;
            }

            if (c0 is 'r' or 'R')
            {
                string body = tok[1..];
                int s1 = body.IndexOf('/', StringComparison.Ordinal);
                int s2 = s1 < 0 ? -1 : body.IndexOf('/', s1 + 1);
                if (s1 >= 0 && s2 >= 0)
                {
                    if (CText.TryParseIntToken(body[..s1], out int parsedFlag)
                        && CText.TryParseFloatToken(body[(s1 + 1)..s2], out float parsedStart)
                        && CText.TryParseFloatToken(body[(s2 + 1)..], out float parsedEnd))
                    {
                        f.GradientEnabled = parsedFlag != 0;
                        if (parsedStart > 0f && parsedStart < 1f)
                        {
                            f.GradientStart = parsedStart;
                        }

                        if (parsedEnd > 0f && parsedEnd < 1f)
                        {
                            f.GradientEnd = parsedEnd;
                        }
                    }
                }

                continue;
            }

            patternTokens.Add(tok);
        }

        if (patternTokens.Count != 0)
        {
            f.ManualPattern = string.Join(',', patternTokens);
        }

        f.PointillismAllFilaments = false;
        f.DistributionMode = NormalizeDistributionModeWithoutPointillism(f.DistributionMode, f.GradientComponentIds);

        // 渐变开启时起止夹到 [0.01, 0.99]，差值过小则关闭渐变。
        if (f.GradientEnabled)
        {
            f.GradientStart = ClampF(f.GradientStart, 0.01f, 0.99f);
            f.GradientEnd = ClampF(f.GradientEnd, 0.01f, 0.99f);
            if (MathF.Abs(f.GradientStart - f.GradientEnd) < MixedFilament.MinGradientDifference)
            {
                f.GradientEnabled = false;
            }
        }

        return true;
    }

    /// <summary>原版按 std::string 字节数判断记号长度。</summary>
    private static int Utf8Length(string s) => Encoding.UTF8.GetByteCount(s);

    /// <summary>与 <see cref="SplitPatternGroups"/> 相同。</summary>
    private static List<string> SplitManualPatternGroups(string pattern) => SplitPatternGroups(pattern);

    /// <summary>
    /// 〔Lix <c>tokenize_pattern_group</c>〕单组切记号：'1'–'9' 各为一个，[数字+] 为一个，其余字符忽略。
    /// </summary>
    private static List<string> TokenizePatternGroup(string group)
    {
        var tokens = new List<string>();
        for (int i = 0; i < group.Length; ++i)
        {
            char c = group[i];
            if (c is >= '1' and <= '9')
            {
                tokens.Add(c.ToString());
            }
            else if (c == '[')
            {
                int j = i + 1;
                while (j < group.Length && group[j] is >= '0' and <= '9')
                {
                    ++j;
                }

                if (j > i + 1 && j < group.Length && group[j] == ']')
                {
                    tokens.Add(group[(i + 1)..j]);
                    i = j;
                }
            }
        }

        return tokens;
    }

    private static bool ReferencesExceedPhysical(string gradientComponentIds, string manualPattern, int n)
    {
        if (gradientComponentIds.Length != 0)
        {
            foreach (uint id in DecodeGradientComponentIds(gradientComponentIds, 0))
            {
                if (id > n)
                {
                    return true;
                }
            }
        }

        if (manualPattern.Length != 0)
        {
            string norm = NormalizeManualPattern(manualPattern);
            if (norm.Length != 0)
            {
                foreach (string group in SplitPatternGroups(norm))
                {
                    foreach (string token in TokenizePatternGroup(group))
                    {
                        if (token == "1" || token == "2")
                        {
                            continue;
                        }

                        ulong val = CText.StrToUl(token, out int end, out _);
                        if (end == token.Length && val > (ulong)n)
                        {
                            return true;
                        }
                    }
                }
            }
        }

        return false;
    }

    public static List<string> SplitPatternGroupToTokens(string group, int numPhysical)
    {
        ArgumentNullException.ThrowIfNull(group);
        _ = numPhysical;
        return TokenizePatternGroup(group);
    }

    /// <summary>
    /// 记号映射到物理耗材号〔Lix <c>physical_filament_from_token</c>〕：
    /// "1" → A、"2" → B（越界为 0），其余按 strtoul 完整读出且在 [1, numPhysical] 内，否则 0。
    /// </summary>
    public static uint PhysicalFilamentFromToken(string token, MixedFilament mf, int numPhysical)
    {
        ArgumentNullException.ThrowIfNull(token);
        ArgumentNullException.ThrowIfNull(mf);
        if (token == "1")
        {
            return mf.ComponentA >= 1 && mf.ComponentA <= numPhysical ? mf.ComponentA : 0;
        }

        if (token == "2")
        {
            return mf.ComponentB >= 1 && mf.ComponentB <= numPhysical ? mf.ComponentB : 0;
        }

        return DecodeDirectToken(token, numPhysical);
    }

    /// <summary>strtoul 完整读出（C 字符串到 NUL 为止）、未溢出且在 [1, numPhysical] 内的物理号，否则 0。</summary>
    private static uint DecodeDirectToken(string token, int numPhysical)
    {
        int nul = token.IndexOf('\0', StringComparison.Ordinal);
        string cstr = nul >= 0 ? token[..nul] : token;
        ulong id = CText.StrToUl(cstr, out int end, out bool overflow);
        bool atEnd = end == cstr.Length || (end == 0 && cstr.Length == 0);
        if (!overflow && atEnd && id >= 1 && id <= (ulong)numPhysical)
        {
            return (uint)id;
        }

        return 0;
    }

    /// <summary>〔Lix <c>split_pattern_groups</c>〕按逗号切组，空组丢弃。</summary>
    public static List<string> SplitPatternGroups(string pattern)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        var groups = new List<string>();
        var current = new StringBuilder();
        foreach (char c in pattern)
        {
            if (c == ',')
            {
                if (current.Length != 0)
                {
                    groups.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(c);
            }
        }

        if (current.Length != 0)
        {
            groups.Add(current.ToString());
        }

        return groups;
    }

    /// <summary>〔Lix <c>mix_percent_from_normalized_pattern</c>〕各组 "2" 的占比取平均。</summary>
    private static int MixPercentFromNormalizedPattern(string pattern)
    {
        List<string> groups = SplitManualPatternGroups(pattern);
        if (groups.Count == 0)
        {
            return 50;
        }

        double blendB = 0.0;
        foreach (string group in groups)
        {
            if (group.Length == 0)
            {
                continue;
            }

            List<string> tokens = TokenizePatternGroup(group);
            if (tokens.Count == 0)
            {
                continue;
            }

            int countB = 0;
            foreach (string t in tokens)
            {
                if (t == "2")
                {
                    ++countB;
                }
            }

            blendB += (double)countB / (double)tokens.Count;
        }

        return ClampInt((int)CText.RoundHalfAway(100.0 * blendB / (double)groups.Count), 0, 100);
    }

    public static string NormalizeGradientComponentIds(string components) =>
        EncodeGradientComponentIds(DecodeGradientComponentIds(components, MaxPhysicalFilaments));

    /// <summary>
    /// 〔Lix <c>encode_gradient_component_ids</c>〕全部 ≤ 9 用单字符串接；否则 '/' 分隔十进制，单个扩展号前置 '/'。
    /// </summary>
    public static string EncodeGradientComponentIds(IReadOnlyList<uint> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        bool extended = false;
        foreach (uint id in ids)
        {
            if (id > 9)
            {
                extended = true;
                break;
            }
        }

        if (extended && ids.Count == 1)
        {
            return "/" + ids[0].ToString(CultureInfo.InvariantCulture);
        }

        var output = new StringBuilder();
        for (int i = 0; i < ids.Count; ++i)
        {
            if (i > 0 && extended)
            {
                output.Append('/');
            }

            if (extended)
            {
                output.Append(ids[i].ToString(CultureInfo.InvariantCulture));
            }
            else
            {
                output.Append(unchecked((char)('0' + ids[i])));
            }
        }

        return output.ToString();
    }

    /// <summary>
    /// 〔Lix <c>decode_gradient_component_ids</c>〕含 '/' 为扩展格式（各段 strtoul，截为 32 位），否则逐个 '1'–'9'；
    /// 去重保序；numPhysical &gt; 0 时只保留 ≤ numPhysical 的号。
    /// </summary>
    public static List<uint> DecodeGradientComponentIds(string components, int numPhysical = 0)
    {
        ArgumentNullException.ThrowIfNull(components);
        var ids = new List<uint>();
        if (components.Length == 0)
        {
            return ids;
        }

        bool validate = numPhysical > 0;
        var seen = new HashSet<uint>();
        if (components.Contains('/', StringComparison.Ordinal))
        {
            var token = new StringBuilder();
            void Flush()
            {
                string t = token.ToString();
                int nul = t.IndexOf('\0', StringComparison.Ordinal);
                if (nul >= 0)
                {
                    t = t[..nul];
                }

                uint id = unchecked((uint)CText.StrToUl(t, out _, out _));
                if (id >= 1 && (!validate || id <= numPhysical) && seen.Add(id))
                {
                    ids.Add(id);
                }

                token.Clear();
            }

            foreach (char c in components)
            {
                if (c == '/')
                {
                    if (token.Length != 0)
                    {
                        Flush();
                    }
                }
                else
                {
                    token.Append(c);
                }
            }

            if (token.Length != 0)
            {
                Flush();
            }
        }
        else
        {
            var seenLegacy = new bool[10];
            foreach (char c in components)
            {
                if (c is < '1' or > '9')
                {
                    continue;
                }

                uint id = (uint)(c - '0');
                if (id == 0 || (validate && id > numPhysical) || seenLegacy[id])
                {
                    continue;
                }

                seenLegacy[id] = true;
                ids.Add(id);
            }
        }

        return ids;
    }

    /// <summary>〔Lix <c>normalize_distribution_mode_without_pointillism</c>〕点彩模式改为：3 个以上渐变分量 → LayerCycle，否则 Simple。</summary>
    private static int NormalizeDistributionModeWithoutPointillism(int distributionMode, string gradientComponentIds)
    {
        int clamped = ClampInt(distributionMode, (int)MixedDistributionMode.LayerCycle, (int)MixedDistributionMode.Simple);
        if (clamped != (int)MixedDistributionMode.SameLayerPointillisme)
        {
            return clamped;
        }

        int count = DecodeGradientComponentIds(gradientComponentIds, 0).Count;
        return count >= 3 ? (int)MixedDistributionMode.LayerCycle : (int)MixedDistributionMode.Simple;
    }

    private static void DisablePointillismMode(MixedFilament mf)
    {
        mf.PointillismAllFilaments = false;
        mf.DistributionMode = NormalizeDistributionModeWithoutPointillism(mf.DistributionMode, mf.GradientComponentIds);
    }

    /// <summary>〔Lix <c>parse_gradient_weight_tokens</c>〕连续数字串为一个权重（atoi，负值归 0）。</summary>
    internal static List<int> ParseGradientWeightTokens(string weights)
    {
        var output = new List<int>();
        var token = new StringBuilder();
        foreach (char c in weights)
        {
            if (c is >= '0' and <= '9')
            {
                token.Append(c);
                continue;
            }

            if (token.Length != 0)
            {
                output.Add(Math.Max(0, Atoi(token.ToString())));
                token.Clear();
            }
        }

        if (token.Length != 0)
        {
            output.Add(Math.Max(0, Atoi(token.ToString())));
        }

        return output;
    }

    /// <summary>纯数字串的 atoi：照 Windows 构建（UCRT），超出 int 时取 INT_MAX。</summary>
    private static int Atoi(string digits)
    {
        ulong v = CText.StrToUl(digits, out _, out bool overflow);
        return overflow || v > int.MaxValue ? int.MaxValue : (int)v;
    }

    /// <summary>〔Lix <c>normalize_weight_vector_to_percent</c>〕最大余数法凑满 100。</summary>
    private static int[] NormalizeWeightVectorToPercent(List<int> weights)
    {
        var output = new int[weights.Count];
        if (weights.Count == 0)
        {
            return output;
        }

        int sum = 0;
        foreach (int w in weights)
        {
            sum += Math.Max(0, w);
        }

        if (sum <= 0)
        {
            return output;
        }

        var remainders = new double[weights.Count];
        int assigned = 0;
        for (int i = 0; i < weights.Count; ++i)
        {
            double exact = 100.0 * (double)Math.Max(0, weights[i]) / (double)sum;
            output[i] = (int)Math.Floor(exact);
            remainders[i] = exact - (double)output[i];
            assigned += output[i];
        }

        int missing = Math.Max(0, 100 - assigned);
        while (missing > 0)
        {
            int bestIdx = 0;
            double bestRem = -1.0;
            for (int i = 0; i < remainders.Length; ++i)
            {
                if (weights[i] <= 0)
                {
                    continue;
                }

                if (remainders[i] > bestRem)
                {
                    bestRem = remainders[i];
                    bestIdx = i;
                }
            }

            ++output[bestIdx];
            remainders[bestIdx] = 0.0;
            --missing;
        }

        return output;
    }

    private static string NormalizeGradientComponentWeights(string weights, int expectedComponents)
    {
        if (expectedComponents == 0)
        {
            return string.Empty;
        }

        List<int> parsed = ParseGradientWeightTokens(weights);
        if (parsed.Count != expectedComponents)
        {
            return string.Empty;
        }

        int[] normalized = NormalizeWeightVectorToPercent(parsed);
        int sum = 0;
        foreach (int v in normalized)
        {
            sum += v;
        }

        if (sum <= 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        for (int i = 0; i < normalized.Length; ++i)
        {
            if (i > 0)
            {
                sb.Append('/');
            }

            sb.Append(normalized[i].ToString(CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }

    private static int[] DecodeGradientComponentWeights(string weights, int expectedComponents)
    {
        if (expectedComponents == 0)
        {
            return [];
        }

        List<int> parsed = ParseGradientWeightTokens(weights);
        if (parsed.Count != expectedComponents)
        {
            return [];
        }

        int[] normalized = NormalizeWeightVectorToPercent(parsed);
        int sum = 0;
        foreach (int v in normalized)
        {
            sum += v;
        }

        return sum > 0 ? normalized : [];
    }

    private static int Gcd(int a, int b)
    {
        a = Math.Abs(a);
        b = Math.Abs(b);
        while (b != 0)
        {
            (a, b) = (b, a % b);
        }

        return a;
    }

    /// <summary>〔Lix <c>build_weighted_gradient_sequence</c>〕按权重均匀交错的分量序列（周期上限 48）。</summary>
    private static List<uint> BuildWeightedGradientSequence(List<uint> ids, int[] weights)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        var filteredIds = new List<uint>(ids.Count);
        var counts = new List<int>(ids.Count);
        for (int i = 0; i < ids.Count; ++i)
        {
            int w = i < weights.Length ? Math.Max(0, weights[i]) : 0;
            if (w <= 0)
            {
                continue;
            }

            filteredIds.Add(ids[i]);
            counts.Add(w);
        }

        if (filteredIds.Count == 0)
        {
            filteredIds = [.. ids];
            counts.Clear();
            for (int i = 0; i < ids.Count; ++i)
            {
                counts.Add(1);
            }
        }

        int g = 0;
        foreach (int c in counts)
        {
            g = Gcd(g, Math.Max(1, c));
        }

        if (g > 1)
        {
            for (int i = 0; i < counts.Count; ++i)
            {
                counts[i] = Math.Max(1, counts[i] / g);
            }
        }

        int cycle = Sum(counts);
        const int MaxCycle = 48;
        if (cycle > MaxCycle)
        {
            double scale = (double)MaxCycle / (double)cycle;
            for (int i = 0; i < counts.Count; ++i)
            {
                counts[i] = Math.Max(1, (int)CText.RoundHalfAway((double)counts[i] * scale));
            }

            cycle = Sum(counts);
            while (cycle > MaxCycle)
            {
                // std::max_element：第一个最大值。
                int it = 0;
                for (int i = 1; i < counts.Count; ++i)
                {
                    if (counts[it] < counts[i])
                    {
                        it = i;
                    }
                }

                if (counts.Count == 0 || counts[it] <= 1)
                {
                    break;
                }

                --counts[it];
                --cycle;
            }
        }

        if (cycle <= 0)
        {
            return [];
        }

        var sequence = new List<uint>(cycle);
        var emitted = new int[counts.Count];
        for (int pos = 0; pos < cycle; ++pos)
        {
            int bestIdx = 0;
            double bestScore = -1e9;
            for (int i = 0; i < counts.Count; ++i)
            {
                double target = (double)((pos + 1) * counts[i]) / (double)cycle;
                double score = target - (double)emitted[i];
                if (score > bestScore)
                {
                    bestScore = score;
                    bestIdx = i;
                }
            }

            ++emitted[bestIdx];
            sequence.Add(filteredIds[bestIdx]);
        }

        return sequence;
    }

    private static int Sum(List<int> values)
    {
        int s = 0;
        foreach (int v in values)
        {
            s += v;
        }

        return s;
    }

    private static uint DecodeManualPatternPreviewToken(string token, uint componentA, uint componentB, int numPhysical)
    {
        if (token == "1")
        {
            return componentA >= 1 && componentA <= numPhysical ? componentA : 0;
        }

        if (token == "2")
        {
            return componentB >= 1 && componentB <= numPhysical ? componentB : 0;
        }

        return DecodeDirectToken(token, numPhysical);
    }

    private static long Lcm(long a, long b)
    {
        if (a == 0 || b == 0)
        {
            return 0;
        }

        long g = a;
        long h = b;
        while (h != 0)
        {
            (g, h) = (h, g % h);
        }

        return a / g * b;
    }

    private static List<uint> BuildGroupedManualPatternPreviewSequence(string pattern, uint componentA, uint componentB, int numPhysical, int wallLoops)
    {
        var sequence = new List<uint>();
        if (numPhysical == 0)
        {
            return sequence;
        }

        string normalized = NormalizeManualPattern(pattern);
        if (normalized.Length == 0)
        {
            return sequence;
        }

        List<string> groups = SplitManualPatternGroups(normalized);
        if (groups.Count == 0)
        {
            return sequence;
        }

        if (groups.Count == 1)
        {
            foreach (string token in SplitPatternGroupToTokens(groups[0], numPhysical))
            {
                uint extruderId = DecodeManualPatternPreviewToken(token, componentA, componentB, numPhysical);
                if (extruderId != 0)
                {
                    sequence.Add(extruderId);
                }
            }

            return sequence;
        }

        var groupTokens = new List<List<string>>(groups.Count);
        foreach (string group in groups)
        {
            groupTokens.Add(SplitPatternGroupToTokens(group, numPhysical));
        }

        const long MaxPreviewCycle = 48;
        long cycle = 1;
        foreach (List<string> tokens in groupTokens)
        {
            if (tokens.Count == 0)
            {
                continue;
            }

            cycle = Lcm(cycle, tokens.Count);
            if (cycle >= MaxPreviewCycle)
            {
                cycle = MaxPreviewCycle;
                break;
            }
        }

        int previewWallLoops = Math.Max(1, wallLoops == 0 ? groups.Count : wallLoops);
        for (int layerIdx = 0; layerIdx < cycle; ++layerIdx)
        {
            for (int wallIdx = 0; wallIdx < previewWallLoops; ++wallIdx)
            {
                List<string> tokens = groupTokens[Math.Min(wallIdx, groupTokens.Count - 1)];
                if (tokens.Count == 0)
                {
                    continue;
                }

                string token = tokens[layerIdx % tokens.Count];
                uint extruderId = DecodeManualPatternPreviewToken(token, componentA, componentB, numPhysical);
                if (extruderId != 0)
                {
                    sequence.Add(extruderId);
                }
            }
        }

        return sequence;
    }

    private static (int A, int B) EffectivePairPreviewRatios(int percentB)
    {
        int mixB = Math.Clamp(percentB, 0, 100);
        int ratioA = 1;
        int ratioB = 0;
        if (mixB >= 100)
        {
            ratioA = 0;
            ratioB = 1;
        }
        else if (mixB > 0)
        {
            int pctB = mixB;
            int pctA = 100 - pctB;
            bool bIsMajor = pctB >= pctA;
            int majorPct = bIsMajor ? pctB : pctA;
            int minorPct = bIsMajor ? pctA : pctB;
            int majorLayers = Math.Max(1, (int)CText.RoundHalfAway((double)majorPct / (double)Math.Max(1, minorPct)));
            ratioA = bIsMajor ? 1 : majorLayers;
            ratioB = bIsMajor ? majorLayers : 1;
        }

        if (ratioA > 0 && ratioB > 0)
        {
            int g = Gcd(ratioA, ratioB);
            if (g > 1)
            {
                ratioA /= g;
                ratioB /= g;
            }
        }

        return (Math.Max(0, ratioA), Math.Max(0, ratioB));
    }

    private static List<uint> BuildEffectivePairPreviewSequence(uint componentA, uint componentB, int percentB, bool limitCycle)
    {
        var sequence = new List<uint>();
        if (componentA == 0 || componentB == 0 || componentA == componentB)
        {
            return sequence;
        }

        (int ratioA, int ratioB) = EffectivePairPreviewRatios(percentB);
        const int MaxCycle = 24;
        if (limitCycle && ratioA > 0 && ratioB > 0 && ratioA + ratioB > MaxCycle)
        {
            double scale = (double)MaxCycle / (double)(ratioA + ratioB);
            ratioA = Math.Max(1, (int)CText.RoundHalfAway((double)ratioA * scale));
            ratioB = Math.Max(1, (int)CText.RoundHalfAway((double)ratioB * scale));
        }

        if (ratioA == 0 && ratioB == 0)
        {
            ratioA = 1;
        }

        int cycle = Math.Max(1, ratioA + ratioB);
        for (int pos = 0; pos < cycle; ++pos)
        {
            int bBefore = pos * ratioB / cycle;
            int bAfter = (pos + 1) * ratioB / cycle;
            sequence.Add(bAfter > bBefore ? componentB : componentA);
        }

        return sequence;
    }

    /// <summary>〔Lix <c>blend_display_color_from_sequence</c>〕按序列中各物理号出现次数加权混色。</summary>
    private static string BlendDisplayColorFromSequence(IReadOnlyList<string> colors, int numPhysical, List<uint> sequence, string fallback)
    {
        if (colors.Count == 0 || sequence.Count == 0 || numPhysical == 0)
        {
            return fallback;
        }

        var counts = new int[numPhysical + 1];
        int total = 0;
        foreach (uint id in sequence)
        {
            if (id == 0 || id > numPhysical)
            {
                continue;
            }

            ++counts[id];
            ++total;
        }

        if (total == 0)
        {
            return fallback;
        }

        var colorPercents = new List<(string Hex, int Pct)>(numPhysical);
        for (int id = 1; id <= numPhysical; ++id)
        {
            if (counts[id] == 0 || id > colors.Count)
            {
                continue;
            }

            colorPercents.Add((colors[id - 1], counts[id]));
        }

        if (colorPercents.Count == 0)
        {
            return fallback;
        }

        if (colorPercents.Count == 1)
        {
            return colorPercents[0].Hex;
        }

        return BlendColorMulti(colorPercents);
    }

    /// <summary>
    /// 〔Lix <c>compute_mixed_filament_display_color</c>〕缺省显示上下文：
    /// 偏置表观色分支（需 component_bias_enabled）不进入；Local-Z 预览关闭时有效混合比即 clamp(mix_b_percent)。
    /// </summary>
    private static string ComputeDisplayColor(MixedFilament entry, IReadOnlyList<string> physicalColors)
    {
        int numPhysical = physicalColors.Count;
        const int WallLoops = 1;
        if (numPhysical == 0)
        {
            return FallbackDisplayColor;
        }

        string normalizedPattern = NormalizeManualPattern(entry.ManualPattern);
        if (normalizedPattern.Length != 0)
        {
            List<uint> sequence = BuildGroupedManualPatternPreviewSequence(normalizedPattern, entry.ComponentA, entry.ComponentB, numPhysical, WallLoops);
            if (sequence.Count != 0)
            {
                return BlendDisplayColorFromSequence(physicalColors, numPhysical, sequence, FallbackDisplayColor);
            }
        }

        if (entry.DistributionMode != (int)MixedDistributionMode.Simple)
        {
            List<uint> gradientIds = DecodeGradientComponentIds(entry.GradientComponentIds, numPhysical);
            if (gradientIds.Count >= 3)
            {
                int[] gradientWeights = DecodeGradientComponentWeights(entry.GradientComponentWeights, gradientIds.Count);
                if (gradientWeights.Length == 0)
                {
                    gradientWeights = new int[gradientIds.Count];
                    Array.Fill(gradientWeights, 1);
                }

                List<uint> sequence = BuildWeightedGradientSequence(gradientIds, gradientWeights);
                if (sequence.Count != 0)
                {
                    return BlendDisplayColorFromSequence(physicalColors, numPhysical, sequence, FallbackDisplayColor);
                }
            }
        }

        // mixed_filament_effective_local_z_preview_mix_b_percent（local_z_mode 关闭）。
        int effectiveMixB = Math.Clamp(entry.MixBPercent, 0, 100);
        bool sameLayerMode = entry.DistributionMode == (int)MixedDistributionMode.SameLayerPointillisme;
        List<uint> pairSequence = BuildEffectivePairPreviewSequence(entry.ComponentA, entry.ComponentB, effectiveMixB, sameLayerMode);
        if (pairSequence.Count != 0)
        {
            return BlendDisplayColorFromSequence(physicalColors, numPhysical, pairSequence, FallbackDisplayColor);
        }

        if (entry.ComponentA == 0 || entry.ComponentB == 0
            || entry.ComponentA > numPhysical || entry.ComponentB > numPhysical)
        {
            return FallbackDisplayColor;
        }

        int mixB = Math.Clamp(entry.MixBPercent, 0, 100);
        return BlendColor(physicalColors[(int)entry.ComponentA - 1], physicalColors[(int)entry.ComponentB - 1], 100 - mixB, mixB);
    }

    // ---- 稳定标识 ----

    /// <summary>从不返回 0。</summary>
    private ulong AllocateStableId()
    {
        ulong stableId = Math.Max(1UL, _nextStableId);
        _nextStableId = unchecked(stableId + 1);
        return stableId;
    }

    private ulong NormalizeStableId(ulong stableId)
    {
        if (stableId == 0)
        {
            return AllocateStableId();
        }

        if (stableId >= _nextStableId)
        {
            _nextStableId = unchecked(stableId + 1);
        }

        return stableId;
    }

    // ---- 公开接口 ----

    /// <summary>
    /// 删除若干混色行后的涂色号重映射〔Lix <c>build_mixed_deletion_painting_remap</c>〕：
    /// 返回长度 t2Total + 1（下标 0 不用）；被删行 → 0，物理号不变，其余减去比它小的被删号个数。
    /// </summary>
    public static uint[] BuildMixedDeletionPaintingRemap(int numPhysical, int t2TotalFilaments, IReadOnlyList<uint> deletedT2Vids)
    {
        ArgumentNullException.ThrowIfNull(deletedT2Vids);
        var remap = new uint[t2TotalFilaments + 1];
        if (deletedT2Vids.Count == 0)
        {
            for (int i = 1; i <= t2TotalFilaments; ++i)
            {
                remap[i] = (uint)i;
            }

            return remap;
        }

        var sortedDeleted = new SortedSet<uint>(deletedT2Vids);
        var sorted = new List<uint>(sortedDeleted);
        for (int oldVid = 1; oldVid <= t2TotalFilaments; ++oldVid)
        {
            if (oldVid <= numPhysical)
            {
                remap[oldVid] = (uint)oldVid;
                continue;
            }

            // lower_bound：严格小于 oldVid 的被删号个数。
            int deletedBelow = sorted.BinarySearch((uint)oldVid);
            bool isDeleted = deletedBelow >= 0;
            if (!isDeleted)
            {
                deletedBelow = ~deletedBelow;
            }

            if (isDeleted)
            {
                remap[oldVid] = 0u;
            }
            else if (deletedBelow >= oldVid)
            {
                remap[oldVid] = 0u;
            }
            else
            {
                remap[oldVid] = (uint)(oldVid - deletedBelow);
            }
        }

        return remap;
    }

    /// <summary>
    /// 手工图案规范化〔Lix <c>normalize_manual_pattern</c>〕：只允许 '1'–'9'、逗号、[N]（N 为 1–2 位且无前导 0），
    /// [1]–[9] 压成单字符；空组或任何非法字符返回空串。
    /// </summary>
    public static string NormalizeManualPattern(string pattern)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        if (pattern.Length == 0)
        {
            return string.Empty;
        }

        var normalized = new StringBuilder(pattern.Length);
        bool groupHasContent = false;
        for (int i = 0; i < pattern.Length; ++i)
        {
            char c = pattern[i];
            if (c is >= '1' and <= '9')
            {
                normalized.Append(c);
                groupHasContent = true;
            }
            else if (c == ',')
            {
                if (!groupHasContent)
                {
                    return string.Empty;
                }

                normalized.Append(',');
                groupHasContent = false;
            }
            else if (c == '[')
            {
                int j = i + 1;
                while (j < pattern.Length && pattern[j] is >= '0' and <= '9')
                {
                    ++j;
                }

                if (j == i + 1 || j >= pattern.Length || pattern[j] != ']')
                {
                    return string.Empty;
                }

                string numStr = pattern[(i + 1)..j];
                if (numStr.Length > 2)
                {
                    return string.Empty;
                }

                if (numStr.Length > 1 && numStr[0] == '0')
                {
                    return string.Empty;
                }

                if (numStr == "0")
                {
                    return string.Empty;
                }

                if (numStr.Length == 1)
                {
                    normalized.Append(numStr[0]);
                }
                else
                {
                    normalized.Append('[').Append(numStr).Append(']');
                }

                groupHasContent = true;
                i = j;
            }
            else
            {
                return string.Empty;
            }
        }

        if (!groupHasContent)
        {
            return string.Empty;
        }

        return normalized.ToString();
    }

    public static int MixPercentFromManualPattern(string pattern) => MixPercentFromNormalizedPattern(NormalizeManualPattern(pattern));

    /// <summary>
    /// 序列化为工程设置字符串〔Lix <c>serialize_custom_entries</c>〕，逐字节同原版。
    /// 同原版，会就地归一各行（退役点彩、补发稳定标识）。
    /// </summary>
    public string SerializeCustomEntries()
    {
        var ss = new StringBuilder();
        bool first = true;
        foreach (MixedFilament mf in MixedFilaments)
        {
            if (!first)
            {
                ss.Append(';');
            }

            first = false;
            DisablePointillismMode(mf);
            mf.StableId = NormalizeStableId(mf.StableId);
            string normalizedIds = NormalizeGradientComponentIds(mf.GradientComponentIds);
            string normalizedWeights = NormalizeGradientComponentWeights(mf.GradientComponentWeights, DecodeGradientComponentIds(normalizedIds, 0).Count);
            CultureInfo inv = CultureInfo.InvariantCulture;
            ss.Append(mf.ComponentA.ToString(inv)).Append(',')
              .Append(mf.ComponentB.ToString(inv)).Append(',')
              .Append(mf.Enabled ? '1' : '0').Append(',')
              .Append(mf.Custom ? '1' : '0').Append(',')
              .Append(ClampInt(mf.MixBPercent, 0, 100).ToString(inv)).Append(',')
              .Append(mf.PointillismAllFilaments ? '1' : '0').Append(',')
              .Append('g').Append(normalizedIds).Append(',')
              .Append('w').Append(normalizedWeights).Append(',')
              .Append('m').Append(ClampInt(mf.DistributionMode, (int)MixedDistributionMode.LayerCycle, (int)MixedDistributionMode.Simple).ToString(inv)).Append(',')
              .Append('z').Append(Math.Max(0, mf.LocalZMaxSublayers).ToString(inv)).Append(',')
              .Append("xa").Append(FormatSurfaceOffsetToken(mf.ComponentASurfaceOffset)).Append(',')
              .Append("xb").Append(FormatSurfaceOffsetToken(mf.ComponentBSurfaceOffset)).Append(',')
              .Append('d').Append(mf.Deleted ? '1' : '0').Append(',')
              .Append('o').Append(mf.OriginAuto ? '1' : '0').Append(',')
              .Append('u').Append(mf.StableId.ToString(inv));
            if (mf.UiMode >= 0)
            {
                ss.Append(",cm").Append(mf.UiMode.ToString(inv));
            }

            if (mf.GradientEnabled)
            {
                ss.Append(",r1/").Append(CText.FormatFixed4(mf.GradientStart)).Append('/').Append(CText.FormatFixed4(mf.GradientEnd));
            }

            string normalizedPattern = NormalizeManualPattern(mf.ManualPattern);
            if (normalizedPattern.Length != 0)
            {
                ss.Append(',').Append(normalizedPattern);
            }
        }

        return ss.ToString();
    }

    /// <summary>
    /// 从工程设置字符串载入〔Lix <c>load_custom_entries</c>〕。
    /// 现有的非自建行作为自动行模板：序列化中的自动行按配对键覆盖模板，未出现的模板追加在末尾；
    /// 无效行、越界分量、引用超出物理数的图案/渐变、重复或无模板的自动行均跳过。字符串为空或物理色少于 2 个时什么都不做。
    /// </summary>
    public void LoadCustomEntries(string serialized, IReadOnlyList<string> filamentColours)
    {
        ArgumentNullException.ThrowIfNull(serialized);
        ArgumentNullException.ThrowIfNull(filamentColours);
        int n = filamentColours.Count;
        if (serialized.Length == 0 || n < 2)
        {
            return;
        }

        var autoRowsInOrder = new List<MixedFilament>();
        var autoRowsByPair = new Dictionary<ulong, MixedFilament>();
        foreach (MixedFilament mf in MixedFilaments)
        {
            if (!mf.Custom)
            {
                autoRowsInOrder.Add(mf);
                autoRowsByPair.TryAdd(CanonicalPairKey(mf.ComponentA, mf.ComponentB), mf);
            }
        }

        var rebuilt = new List<MixedFilament>(MixedFilaments.Count + 8);
        var consumedAutoPairs = new HashSet<ulong>();
        var usedStableIds = new HashSet<ulong>();
        ulong DedupeStableId(ulong stableId)
        {
            stableId = NormalizeStableId(stableId);
            if (usedStableIds.Add(stableId))
            {
                return stableId;
            }

            ulong replacement = AllocateStableId();
            usedStableIds.Add(replacement);
            return replacement;
        }

        var f = new RowFields();
        foreach (string row in CText.GetlineSplit(serialized, ';'))
        {
            if (row.Length == 0)
            {
                continue;
            }

            if (!ParseRowDefinition(row, f))
            {
                continue;
            }

            uint a = f.A;
            uint b = f.B;
            if (a == 0 || b == 0 || a > n || b > n || a == b)
            {
                continue;
            }

            if (ReferencesExceedPhysical(f.GradientComponentIds, f.ManualPattern, n))
            {
                continue;
            }

            if (!f.Custom)
            {
                ulong key = CanonicalPairKey(a, b);
                if (consumedAutoPairs.Contains(key))
                {
                    continue;
                }

                if (!autoRowsByPair.TryGetValue(key, out MixedFilament? template))
                {
                    continue;
                }

                MixedFilament am = template.Clone();
                am.ComponentA = Math.Min(a, b);
                am.ComponentB = Math.Max(a, b);
                am.StableId = DedupeStableId(f.StableId != 0 ? f.StableId : am.StableId);
                am.UiMode = f.CmMode;
                am.Enabled = f.Enabled;
                am.PointillismAllFilaments = f.PointillismAllFilaments;
                am.GradientComponentIds = NormalizeGradientComponentIds(f.GradientComponentIds);
                am.GradientComponentWeights = NormalizeGradientComponentWeights(f.GradientComponentWeights, DecodeGradientComponentIds(am.GradientComponentIds, 0).Count);
                am.ManualPattern = NormalizeManualPattern(f.ManualPattern);
                am.DistributionMode = ClampInt(f.DistributionMode, (int)MixedDistributionMode.LayerCycle, (int)MixedDistributionMode.Simple);
                am.LocalZMaxSublayers = Math.Max(0, f.LocalZMaxSublayers);
                am.ComponentASurfaceOffset = ClampSurfaceOffset(f.ComponentASurfaceOffset);
                am.ComponentBSurfaceOffset = ClampSurfaceOffset(f.ComponentBSurfaceOffset);
                am.MixBPercent = am.ManualPattern.Length == 0 ? f.MixBPercent : MixPercentFromNormalizedPattern(am.ManualPattern);
                am.Deleted = f.Deleted;
                if (am.Deleted)
                {
                    am.Enabled = false;
                }

                am.Custom = false;
                am.OriginAuto = true;
                am.GradientEnabled = f.GradientEnabled;
                am.GradientStart = f.GradientStart;
                am.GradientEnd = f.GradientEnd;
                DisablePointillismMode(am);
                rebuilt.Add(am);
                consumedAutoPairs.Add(key);
                continue;
            }

            var cm = new MixedFilament
            {
                ComponentA = a,
                ComponentB = b,
                StableId = DedupeStableId(f.StableId),
                UiMode = f.CmMode,
                MixBPercent = f.MixBPercent,
                RatioA = 1,
                RatioB = 1,
                PointillismAllFilaments = f.PointillismAllFilaments,
                GradientComponentIds = NormalizeGradientComponentIds(f.GradientComponentIds),
            };
            cm.GradientComponentWeights = NormalizeGradientComponentWeights(f.GradientComponentWeights, DecodeGradientComponentIds(cm.GradientComponentIds, 0).Count);
            cm.ManualPattern = NormalizeManualPattern(f.ManualPattern);
            cm.DistributionMode = ClampInt(f.DistributionMode, (int)MixedDistributionMode.LayerCycle, (int)MixedDistributionMode.Simple);
            cm.LocalZMaxSublayers = Math.Max(0, f.LocalZMaxSublayers);
            cm.ComponentASurfaceOffset = ClampSurfaceOffset(f.ComponentASurfaceOffset);
            cm.ComponentBSurfaceOffset = ClampSurfaceOffset(f.ComponentBSurfaceOffset);
            if (cm.ManualPattern.Length != 0)
            {
                cm.MixBPercent = MixPercentFromNormalizedPattern(cm.ManualPattern);
            }

            cm.Enabled = f.Enabled;
            cm.Deleted = f.Deleted;
            if (cm.Deleted)
            {
                cm.Enabled = false;
            }

            cm.Custom = f.Custom;
            cm.OriginAuto = f.OriginAuto;
            cm.GradientEnabled = f.GradientEnabled;
            cm.GradientStart = f.GradientStart;
            cm.GradientEnd = f.GradientEnd;
            DisablePointillismMode(cm);
            rebuilt.Add(cm);
        }

        // 序列化中未出现的模板自动行追加到末尾，保持已有虚拟号不变。
        foreach (MixedFilament autoMf in autoRowsInOrder)
        {
            ulong key = CanonicalPairKey(autoMf.ComponentA, autoMf.ComponentB);
            if (consumedAutoPairs.Contains(key))
            {
                continue;
            }

            MixedFilament mf = autoMf.Clone();
            uint lo = Math.Min(mf.ComponentA, mf.ComponentB);
            uint hi = Math.Max(mf.ComponentA, mf.ComponentB);
            mf.ComponentA = lo;
            mf.ComponentB = hi;
            mf.StableId = DedupeStableId(mf.StableId);
            mf.Custom = false;
            mf.OriginAuto = true;
            rebuilt.Add(mf);
        }

        MixedFilaments.Clear();
        MixedFilaments.AddRange(rebuilt);
        RefreshDisplayColors(filamentColours);
    }

    /// <summary>虚拟号 → 行下标，无对应返回 -1。</summary>
    public int MixedIndexFromFilamentId(uint filamentId, int numPhysical)
    {
        if (filamentId <= numPhysical)
        {
            return -1;
        }

        long enabledVirtualIdx = (long)filamentId - numPhysical - 1;
        long enabledSeen = 0;
        for (int i = 0; i < MixedFilaments.Count; ++i)
        {
            if (!MixedFilaments[i].Enabled || MixedFilaments[i].Deleted)
            {
                continue;
            }

            if (enabledSeen == enabledVirtualIdx)
            {
                return i;
            }

            ++enabledSeen;
        }

        return -1;
    }

    /// <summary>虚拟号对应的行，无对应返回 null。</summary>
    public MixedFilament? MixedFilamentFromId(uint filamentId, int numPhysical)
    {
        int idx = MixedIndexFromFilamentId(filamentId, numPhysical);
        return idx >= 0 ? MixedFilaments[idx] : null;
    }

    /// <summary>
    /// N 色按百分比逐对累加混合〔Lix <c>MixedFilamentManager::blend_color_multi</c>〕；
    /// 不查实测表，混合用独立的 <c>filament_mixer_lerp</c>（<see cref="MixerDotRounding.Standalone"/>）。
    /// </summary>
    public static string BlendColorMulti(IReadOnlyList<(string Hex, int Pct)> colorPercents)
    {
        ArgumentNullException.ThrowIfNull(colorPercents);
        if (colorPercents.Count == 0)
        {
            return "#000000";
        }

        if (colorPercents.Count == 1)
        {
            return colorPercents[0].Hex;
        }

        var colors = new List<((int R, int G, int B) Color, int Pct)>(colorPercents.Count);
        int totalPct = 0;
        foreach ((string hex, int pct) in colorPercents)
        {
            if (pct <= 0)
            {
                continue;
            }

            colors.Add((ParseHexColor(hex), pct));
            totalPct += pct;
        }

        if (colors.Count == 0 || totalPct <= 0)
        {
            return "#000000";
        }

        byte r = unchecked((byte)colors[0].Color.R);
        byte g = unchecked((byte)colors[0].Color.G);
        byte b = unchecked((byte)colors[0].Color.B);
        int accumulatedPct = colors[0].Pct;
        for (int i = 1; i < colors.Count; ++i)
        {
            ((int R, int G, int B) next, int nextPct) = colors[i];
            int newTotal = accumulatedPct + nextPct;
            if (newTotal <= 0)
            {
                continue;
            }

            float t = (float)nextPct / (float)newTotal;
            (r, g, b) = FilamentMixer.Lerp(r, g, b, unchecked((byte)next.R), unchecked((byte)next.G), unchecked((byte)next.B), t, MixerDotRounding.Standalone);
            accumulatedPct = newTotal;
        }

        return RgbToHex(r, g, b);
    }

    /// <summary>两色按比例混合〔Lix <c>MixedFilamentManager::blend_color</c>〕。</summary>
    public static string BlendColor(string colorA, string colorB, int ratioA, int ratioB)
    {
        ArgumentNullException.ThrowIfNull(colorA);
        ArgumentNullException.ThrowIfNull(colorB);
        int safeA = Math.Max(0, ratioA);
        int safeB = Math.Max(0, ratioB);
        int total = safeA + safeB;
        float t = total > 0 ? (float)safeB / (float)total : 0.5f;

        (int R, int G, int B) rgbA = ParseHexColor(colorA);
        (int R, int G, int B) rgbB = ParseHexColor(colorB);
        (byte outR, byte outG, byte outB) = FilamentMixer.Lerp(
            unchecked((byte)rgbA.R), unchecked((byte)rgbA.G), unchecked((byte)rgbA.B),
            unchecked((byte)rgbB.R), unchecked((byte)rgbB.G), unchecked((byte)rgbB.B),
            t, MixerDotRounding.Standalone);
        return RgbToHex(outR, outG, outB);
    }

    public static float MaxComponentSurfaceOffsetMm(float referenceWidthMm = 0.4f)
    {
        float safeReference = MathF.Max(0.05f, MathF.Abs(referenceWidthMm));
        return ClampF(safeReference, 0.01f, 0.35f);
    }

    public void RefreshDisplayColors(IReadOnlyList<string> filamentColours)
    {
        ArgumentNullException.ThrowIfNull(filamentColours);
        foreach (MixedFilament mf in MixedFilaments)
        {
            mf.DisplayColor = ComputeDisplayColor(mf, filamentColours);
        }
    }

    public int EnabledCount()
    {
        int count = 0;
        foreach (MixedFilament mf in MixedFilaments)
        {
            if (mf.Enabled && !mf.Deleted)
            {
                ++count;
            }
        }

        return count;
    }

    public int TotalFilaments(int numPhysical) => numPhysical + EnabledCount();
}
