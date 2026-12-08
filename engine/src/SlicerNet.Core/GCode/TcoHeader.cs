using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Config;
using SlicerNet.Core.Geo.SegmentVoronoi;
using SlicerNet.Core.Numerics;
using SlicerNet.Core.ToolChange;
using SlicerNet.Core.Validation;
using SlicerNet.Core.Validation.Rules;

namespace SlicerNet.Core.GCode;

/// <summary>
/// U1-TCO 文件头的开关行与 TCO 头。
/// 原版怎么做〔U1-TCO 交接包 <c>libslic3r 改动记录（C# 重写移植用）.md</c> + B-01 开关打开用例；原生源码不在手，待验〕：
/// 任一开关非缺省时在生成信息行之后写 <c>; u1tco_switches = k=v;…</c> 与整行 1536 字节的 <c>; TCO_HEADER</c> 占位
/// <c>{"schema":"tco.header/1","state":"pending"}</c>；定稿后对最终文件运行校验器，再把这一行原位改写为同长的 <c>state: final</c> 文档，其余字节不动。
/// </summary>
public static class TcoHeader
{
    /// <summary>TCO 头整行字节数（不含 LF）。</summary>
    public const int LineBytes = 1536;

    private const string Prefix = "; TCO_HEADER ";
    private const string SwitchPrefix = "; u1tco_switches = ";
    private const string PendingJson = "{\"schema\":\"tco.header/1\",\"state\":\"pending\"}";

    /// <summary>占位的参数部分：pending 文档补空格，使整行为 <see cref="LineBytes"/> 字节。</summary>
    internal static string PendingValue { get; } = PendingJson.PadRight(LineBytes - Prefix.Length);

    /// <summary>开关目录次序〔源码 U1-TCO Core RC1 Switches.cpp〕：开关行与头的 <c>switches</c> 按此次序列出。</summary>
    internal static readonly string[] Catalogue =
    [
        "u1tco_heater_planner", "u1tco_prime_flow", "u1tco_prime_first_speed", "u1tco_unload_flow_cap", "u1tco_lane_tower",
        "u1tco_prime_by_material", "u1tco_purge_exact", "u1tco_tower_change_layers_only", "u1tco_hidden_prime", "u1tco_dock_prime",
        "u1tco_adaptive_mesh", "u1tco_progress_markers", "u1tco_time_model",
    ];

    /// <summary>
    /// 非缺省开关，按目录次序：值按键的类型解析后与缺省值比较，值写原版的序列化文本（布尔为 <c>0</c> / <c>1</c>）〔照 Core Switches.cpp、Header.cpp：
    /// <c>*opt == *def-&gt;default_value</c>、<c>opt-&gt;serialize()</c>〕。解析不了的值按非缺省、照原文写（这样的作业由闸门回退）。
    /// </summary>
    internal static IReadOnlyList<KeyValuePair<string, string>> SwitchesOf(IReadOnlyDictionary<string, string> texts)
    {
        var list = new List<KeyValuePair<string, string>>();
        foreach (string key in Catalogue)
        {
            if (!texts.TryGetValue(key, out string? value) || ConfigTables.U1tcoDefault(key) is not string def)
            {
                continue;
            }

            if (!KeyRegistry.TryGet(key, out KeyDefinition? definition)
                || !ConfigTypes.TryParseElement(definition, value, false, out TypedElement a, out _)
                || !ConfigTypes.TryParseElement(definition, def, false, out TypedElement b, out _))
            {
                if (!string.Equals(value, def, StringComparison.Ordinal))
                {
                    list.Add(new(key, value));
                }

                continue;
            }

            if (a != b)
            {
                list.Add(new(key, a.Kind == TypedKind.Bool ? (a.IntegerValue != 0 ? "1" : "0") : value));
            }
        }

        // 我方宿主开关（Core 没有）：接在 13 个 Core 开关之后，按 U1tcoSwitches.All 次序，生效为开时写 =1，关时不写。
        // 比较基准是引擎缺键的取值（一律为关），不是新工程默认（新工程默认开、旧工程补关的开关随工程不同）：
        // 所以行里没有这一项 ⇔ 这次切片它是关的，单看文件即可还原。
        foreach (U1tcoSwitches.Switch sw in U1tcoSwitches.All)
        {
            if (sw.Host && HostSwitchOn(sw.Key, texts.TryGetValue(sw.Key, out string? v) ? v : null))
            {
                list.Add(new(sw.Key, "1"));
            }
        }

        return list;
    }

    internal static bool HostSwitchOn(string key, string? text)
    {
        if (string.Equals(key, U1tcoSwitches.TowerOfficial241Key, StringComparison.Ordinal))
        {
            return ToolChange.TowerGeneratorSwitch.FromText(text) == ToolChange.TowerGenerator.Official241;
        }

        if (text is null)
        {
            return false;
        }

        int comma = text.IndexOf(',', StringComparison.Ordinal);
        return (comma >= 0 ? text[..comma] : text).Trim().Trim('"') is "1" or "true";
    }

    internal static string SwitchText(IReadOnlyList<KeyValuePair<string, string>> switches)
    {
        var sb = new StringBuilder();
        foreach (KeyValuePair<string, string> kv in switches)
        {
            sb.Append(sb.Length > 0 ? ";" : "").Append(kv.Key).Append('=').Append(kv.Value);
        }

        return sb.ToString();
    }

    /// <summary>
    /// TCO 头的 <c>tower</c>：恰一座塔时 <c>{brim_width,depth,width,x,y}</c>（塔身宽深、塔 brim 宽，mm），
    /// x、y 取 <c>wipe_tower_x</c> / <c>wipe_tower_y</c> 配置值；无塔时为 <c>null</c>〔样本〕。
    /// </summary>
    internal static string TowerJson(ReadOnlySpan<TowerPlan> towers, string? wipeTowerX, string? wipeTowerY)
    {
        if (towers.Length != 1 || !ConfigNumber.TryParseDouble(wipeTowerX ?? "", out double x) || !ConfigNumber.TryParseDouble(wipeTowerY ?? "", out double y)
            || !double.IsFinite(x) || !double.IsFinite(y))
        {
            return "null";
        }

        // 宽深为墙中心线外矩形（Outer），brim 宽为首层实际圈数 × 圈距〔Lix：WipeTower2 的塔宽深与 brim 实际宽度〕。
        TowerPlan t = towers[0];
        TowerLayer? l0 = t.LayerFor(0);
        long brim = l0 is null ? 0 : l0.BrimLoops * TowerFootprint.BrimPitch(l0.ClosureWidthNm, l0.ThicknessNm);
        return "{\"brim_width\":" + Mm(brim) + ",\"depth\":" + Mm(t.Outer.Depth) + ",\"width\":" + Mm(t.Outer.Width)
            + ",\"x\":" + Mm(MmToNm(x)) + ",\"y\":" + Mm(MmToNm(y)) + "}";
    }

    /// <summary>
    /// 分道塔的 <c>tower</c>〔照 Core LaneIntegration.cpp：data.width = data.depth = 边长，brim_width = 规划的 brim〕：x、y 同经典塔取配置值。
    /// </summary>
    internal static string LaneTowerJson(ToolChange.Lane.LaneTowerPlan lane, string? wipeTowerX, string? wipeTowerY)
    {
        if (!ConfigNumber.TryParseDouble(wipeTowerX ?? "", out double x) || !ConfigNumber.TryParseDouble(wipeTowerY ?? "", out double y)
            || !double.IsFinite(x) || !double.IsFinite(y))
        {
            return "null";
        }

        return "{\"brim_width\":" + Mm(MmToNm(lane.BrimMm)) + ",\"depth\":" + Mm(MmToNm(lane.SideMm)) + ",\"width\":" + Mm(MmToNm(lane.SideMm))
            + ",\"x\":" + Mm(MmToNm(x)) + ",\"y\":" + Mm(MmToNm(y)) + "}";
    }

    /// <summary>
    /// 原位改写：<paramref name="gcode"/> 中有 pending 占位时写入 final 文档（长度不变）并返回 true；没有占位时不动并返回 false。
    /// final 文档长于整行时照原版清空 failed_rules 再写；仍放不下才保留 pending（读取方视为未校验）。<paramref name="firmware"/> 为 <see
    /// cref="Machine.MachineCalibration.Label(byte[])"/>。
    /// </summary>
    public static bool Finalize(byte[] gcode, string? towerJson, ValidationReport report, string firmware)
    {
        ArgumentNullException.ThrowIfNull(gcode);
        ArgumentNullException.ThrowIfNull(firmware);
        ArgumentNullException.ThrowIfNull(report);
        int header = -1;
        string? switches = null, software = null;
        long markers = 0;
        int pos = 0;
        bool inHeader = true;
        while (pos < gcode.Length)
        {
            int end = Array.IndexOf(gcode, (byte)'\n', pos);
            if (end < 0)
            {
                end = gcode.Length;
            }

            // gcode_add_line_number = 1 的产品每行带 `N{行号} `：按去前缀的行判定，原位改写时前缀不动。
            int skip = LineNumberLength(gcode.AsSpan(pos, end - pos));
            ReadOnlySpan<byte> line = gcode.AsSpan(pos + skip, end - pos - skip);
            if (inHeader)
            {
                if (line.SequenceEqual("; HEADER_BLOCK_END"u8))
                {
                    inHeader = false;
                }
                else if (line.StartsWith("; TCO_HEADER "u8) && line.Length == LineBytes && header < 0)
                {
                    header = pos + skip;
                }
                else if (line.StartsWith("; u1tco_switches = "u8))
                {
                    switches = Encoding.UTF8.GetString(line[SwitchPrefix.Length..]);
                }
                else if (line.StartsWith("; generated by "u8))
                {
                    string g = Encoding.UTF8.GetString(line["; generated by ".Length..]);
                    int on = g.LastIndexOf(" on ", StringComparison.Ordinal);
                    software = on >= 0 ? g[..on] : g;
                }
            }
            else if (line.StartsWith("M118 TCO "u8))
            {
                markers++;
            }

            pos = end + 1;
        }

        if (header < 0 || !gcode.AsSpan(header + Prefix.Length).StartsWith(Encoding.ASCII.GetBytes(PendingJson)))
        {
            return false;
        }

        byte[] json = FinalJson(switches ?? "", software ?? "", markers, towerJson ?? "null", report, firmware, listRules: true);
        if (Prefix.Length + json.Length > LineBytes)
        {
            // 失败规则太多、整行放不下时照原版清空 failed_rules 再写一次，计数与 pass 保留〔照 RC1 Header.cpp〕。
            json = FinalJson(switches ?? "", software ?? "", markers, towerJson ?? "null", report, firmware, listRules: false);
            if (Prefix.Length + json.Length > LineBytes)
            {
                return false;
            }
        }

        Span<byte> target = gcode.AsSpan(header + Prefix.Length, LineBytes - Prefix.Length);
        target.Fill((byte)' ');
        json.CopyTo(target);
        return true;
    }

    /// <summary>行首 `N{数字} ` 的字节数；没有为 0。</summary>
    private static int LineNumberLength(ReadOnlySpan<byte> line)
    {
        if (line.Length < 3 || line[0] != (byte)'N')
        {
            return 0;
        }

        int i = 1;
        while (i < line.Length && line[i] >= (byte)'0' && line[i] <= (byte)'9')
        {
            i++;
        }

        return i > 1 && i < line.Length && line[i] == (byte)' ' ? i + 1 : 0;
    }

    /// <summary>final 文档：单行、键按字节序、无空白；<paramref name="listRules"/> 为假时 failed_rules 写空数组。</summary>
    private static byte[] FinalJson(string switches, string software, long markers, string towerJson, ValidationReport report, string firmware, bool listRules)
    {
        var blocked = new SortedSet<string>(StringComparer.Ordinal);
        int failures = 0, warnings = 0;
        foreach (Finding f in report.Failures)
        {
            if (f.Severity == Severity.Block)
            {
                failures++;
                blocked.Add(Validation.RuleFamily.Of(f.Rule)); // 大类名，照 Core 合同
            }
            else
            {
                warnings++;
            }
        }

        var pairs = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (string item in switches.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = item.IndexOf('=', StringComparison.Ordinal);
            if (eq > 0)
            {
                pairs[item[..eq]] = item[(eq + 1)..];
            }
        }

        using (JsonDocument.Parse(towerJson))
        {
            // 只验证 tower 是合法 JSON（原样写入）
        }

        // 原版 nlohmann dump(-1, ' ', ensure_ascii = false, error_handler replace)〔照 RC1 Header.cpp〕：
        // 只转义引号、反斜杠与控制字符，非 ASCII（含 BMP 之外的字符）照写 UTF-8 字节，不写 \u 代理对；无效码元换成 U+FFFD。
        var sb = new StringBuilder(LineBytes);
        sb.Append("{\"abi_version\":1,\"firmware\":");
        JsonString(sb, firmware);
        sb.Append(",\"markers\":").Append(markers.ToString(System.Globalization.CultureInfo.InvariantCulture));
        sb.Append(",\"schema\":\"tco.header/1\",\"software\":");
        JsonString(sb, software);
        sb.Append(",\"state\":\"final\",\"switches\":{");
        bool first = true;
        foreach (KeyValuePair<string, string> kv in pairs)
        {
            if (!first)
            {
                sb.Append(',');
            }

            first = false;
            JsonString(sb, kv.Key);
            sb.Append(':');
            JsonString(sb, kv.Value);
        }

        sb.Append("},\"tower\":").Append(towerJson);
        sb.Append(",\"validation\":{\"failed_rules\":[");
        if (listRules)
        {
            first = true;
            foreach (string r in blocked)
            {
                if (!first)
                {
                    sb.Append(',');
                }

                first = false;
                JsonString(sb, r);
            }
        }

        sb.Append("],\"failure_count\":").Append(failures.ToString(System.Globalization.CultureInfo.InvariantCulture));
        sb.Append(",\"pass\":").Append(report.Pass ? "true" : "false");
        sb.Append(",\"rules_version\":");
        JsonString(sb, report.RulesVersion);
        sb.Append(",\"validator_version\":").Append(report.ValidatorVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
        sb.Append(",\"warning_count\":").Append(warnings.ToString(System.Globalization.CultureInfo.InvariantCulture));
        sb.Append("}}");
        return Encoding.UTF8.GetBytes(sb.ToString());   // 孤立代理按 UTF-8 编码器缺省换成 U+FFFD（EF BF BD），同原版 replace
    }

    /// <summary>nlohmann 的字符串转义（ensure_ascii = false）：<c>\"</c>、<c>\\</c>、<c>\b \f \n \r \t</c>，其余 0x00–0x1F 写 <c>\u00xx</c>（小写十六进制），其他字符原样。</summary>
    private static void JsonString(StringBuilder sb, string s)
    {
        sb.Append('"');
        foreach (char c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20)
                    {
                        sb.Append("\\u00").Append(((int)c).ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(c);
                    }

                    break;
            }
        }

        sb.Append('"');
    }

    private static string Mm(long nm)
    {
        long a = (Math.Abs(nm) + 500) / 1000, whole = a / 1000, frac = a % 1000;   // 3 位小数，中点远离 0〔样本〕brim_width 4.91、4.799
        string f = frac.ToString("D3", System.Globalization.CultureInfo.InvariantCulture).TrimEnd('0');
        return (nm < 0 ? "-" : "") + whole.ToString(System.Globalization.CultureInfo.InvariantCulture) + "." + (f.Length == 0 ? "0" : f);
    }

    private static long MmToNm(double mm) => MedialAxisGeometry.RoundHalfAway(mm * 1e6);
}
