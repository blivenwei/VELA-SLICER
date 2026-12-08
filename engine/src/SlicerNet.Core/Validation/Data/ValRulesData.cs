using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SlicerNet.Core.Collections;

namespace SlicerNet.Core.Validation.Data;

/// <summary>数据文件格式错误。</summary>
public sealed class ValRulesFormatException : Exception
{
    public ValRulesFormatException(string message)
        : base(message)
    {
    }

    public ValRulesFormatException()
    {
    }

    public ValRulesFormatException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// 校验器数据文件 <c>val_rules.json</c>（<c>slicernet.val.rules/1</c>）。数值按原文精确换算为 10⁻⁶ 单位，不经 double。
/// 用 <see cref="JsonDocument"/> 读取（无反射，AOT 可用）。
/// </summary>
/// <summary>
/// 一条宏行为登记：<c>moves</c>；<c>temps</c> 为 <c>unchanged</c> / <c>unknown</c> / <c>special</c>
/// （special：由校验器的专门口径处理，如预热宏、起挤宏）；<c>coord_mode</c>、<c>extrude_mode</c> 为 <c>preserved</c> / <c>unknown</c>。
/// </summary>
public readonly record struct MacroBehavior(bool Moves, string Temps, string CoordMode, string ExtrudeMode)
{
    /// <summary>5.3a.3 A：不移动、温度不变、模式保持——按 nonmoving 成员对待。</summary>
    public bool Stationary => !Moves && Temps == "unchanged" && CoordMode == "preserved" && ExtrudeMode == "preserved";
}

/// <summary>
/// 顶层 <c>start_line_exemptions</c> 的一条（X-STRUCTURE.4 豁免）：起始区（第一个 <c>;LAYER_CHANGE</c> 之前）中，去掉行尾空格后与
/// <see cref="Line"/> 逐字节相同的行，在配置键 <see cref="WhenKey"/> 的值属于 <see cref="WhenValues"/> 时，按 <see cref="As"/> 解释与检查。
/// </summary>
public sealed record StartLineExemption(byte[] Line, byte[] As, string WhenKey, IReadOnlyList<string> WhenValues);

public sealed class ValRulesData
{
    public const string Schema = "slicernet.val.rules/1";

    /// <summary>嵌入资源的逻辑名。</summary>
    public const string ResourceName = "SlicerNet.Core.Validation.val_rules.json";

    private Dictionary<string, GcodeNumber> machine = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (GcodeNumber Min, GcodeNumber Max)> machineRanges = new(StringComparer.Ordinal);
    private readonly Dictionary<string, GcodeNumber> tolerances = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (GcodeNumber X, GcodeNumber Y)[]> machinePolygons = new(StringComparer.Ordinal);

    private ValRulesData()
    {
    }

    public string Validator { get; private set; } = string.Empty;

    public int ValidatorVersion { get; private set; }

    public string RulesVersion { get; private set; } = string.Empty;

    /// <summary>原文 SHA-256（小写十六进制）。</summary>
    public string Sha256 { get; private set; } = string.Empty;

    public IReadOnlyList<string> KnownCommands { get; private set; } = [];

    public IReadOnlyList<string> ForbiddenCommands { get; private set; } = [];

    public IReadOnlyList<string> NonMovingCommands { get; private set; } = [];

    /// <summary><c>commands.switches_tool</c>：会切换活动头的宏（之后当前工具未知）。</summary>
    public IReadOnlyList<string> ToolSwitchingCommands { get; private set; } = [];

    /// <summary><c>commands.recheck_after</c>：其后的同号 T 也按换刀行检查。</summary>
    public IReadOnlyList<string> RecheckAfterCommands { get; private set; } = [];

    /// <summary><c>commands.per_filament_keys</c>（X-STRUCTURE.17）。</summary>
    public IReadOnlyList<string> PerFilamentKeys { get; private set; } = [];

    /// <summary>顶层 <c>switches_without_rules</c>：本规则集不覆盖其附加安全条件的 U1-TCO 开关键（X-STRUCTURE.15）。</summary>
    public IReadOnlyList<string> SwitchesWithoutRules { get; private set; } = [];

    /// <summary>
    /// 顶层 <c>switches_with_rules</c>：本规则集已覆盖其附加安全条件的 U1-TCO 开关键。开关行列出的键
    /// 既不在本清单、也不在 <see cref="SwitchesWithoutRules"/> 中时一律拦截（X-STRUCTURE.15）。数据未投放时为空（fail-closed）。
    /// </summary>
    public IReadOnlyList<string> SwitchesWithRules { get; private set; } = [];

    /// <summary>顶层 <c>overlap_exempt_roles</c>：X-OVERLAP.1 不计零件占用的 <c>;TYPE:</c> 角色。</summary>
    public IReadOnlyList<string> OverlapExemptRoles { get; private set; } = [];

    /// <summary>
    /// 顶层 <c>macro_effects</c>：宏行为登记的基线级。宏名（大写）→ <see cref="MacroBehavior"/>。节不存在时为 null，登记不生效。
    /// 登记为不移动、温度不变、模式保持的项，加载时并入 <see cref="NonMovingCommands"/>（登记生效时按 nonmoving 成员对待）。
    /// </summary>
    public IReadOnlyDictionary<string, MacroBehavior>? MacroEffectsRegistry { get; private set; }

    /// <summary>
    /// 顶层 <c>macro_effects_moving_enabled</c>（缺省 false）：会移动的宏之后是否按登记置温度与模式未知。
    /// 等写出器"会移动的宏之后重申 G90 与 M83"合入后，与坐标模式双解释同批打开。
    /// </summary>
    public bool MacroEffectsMovingEnabled { get; private set; }

    /// <summary>
    /// 顶层 <c>x_structure_22_block_own</c>（键缺省时为 false）：X-STRUCTURE.22 对我方产品输出是否拦截。数据文件现为 true（我方出件复跑命中 0）。
    /// 原版输出始终只警告。
    /// </summary>
    public bool XStructure22BlockOwn { get; private set; }

    /// <summary><c>commands.firmware_pause</c>：按 U1 固件建模的暂停（<c>M600</c>；V-A.9 (d)）。</summary>
    public IReadOnlyList<string> FirmwarePauseCommands { get; private set; } = [];

    /// <summary><c>commands.level_moving</c>：只做水平移动的宏（V-A.9 (d)）。</summary>
    public IReadOnlyList<string> LevelMovingCommands { get; private set; } = [];

    /// <summary><c>commands.z_preserving</c>（V-A.9 (c)）。</summary>
    public IReadOnlyList<string> ZPreservingCommands { get; private set; } = [];

    /// <summary><c>commands.preheat_bounded</c>：使所指头的目标"未知、最高为 TEMP"的宏。</summary>
    public IReadOnlyList<string> PreheatBoundedCommands { get; private set; } = [];

    /// <summary><c>commands.temp_unknown</c>：使所指头的目标未知的宏。</summary>
    public IReadOnlyList<string> TempUnknownCommands { get; private set; } = [];

    /// <summary><c>commands.warn</c>：命令词 → 警告规则号（按命令词字节序）。</summary>
    public IReadOnlyList<KeyValuePair<string, string>> WarnCommands { get; private set; } = [];

    /// <summary>顶层 <c>start_line_exemptions</c>；键缺省时为空（不豁免任何行，fail-closed）。</summary>
    public IReadOnlyList<StartLineExemption> StartLineExemptions { get; private set; } = [];

    public IReadOnlyList<string> RequiredLimitKeys { get; private set; } = [];

    public IReadOnlyList<string> OptionalLimitKeys { get; private set; } = [];

    /// <summary>读取嵌入在程序集中的数据文件。</summary>
    public static ValRulesData LoadEmbedded()
    {
        using Stream? s = typeof(ValRulesData).Assembly.GetManifestResourceStream(ResourceName);
        if (s is null)
        {
            throw new ValRulesFormatException("embedded resource missing: " + ResourceName);
        }

        return Load(s);
    }

    /// <summary>从文件读取（测试与覆盖用）。</summary>
    public static ValRulesData LoadFile(string path)
    {
        using var s = File.OpenRead(path);
        return Load(s);
    }

    public static ValRulesData Load(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return Load(ms.ToArray());
    }

    public static ValRulesData Load(ReadOnlyMemory<byte> json)
    {
        var d = new ValRulesData { Sha256 = Convert.ToHexStringLower(SHA256.HashData(json.Span)) };
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new ValRulesFormatException("val_rules.json is not valid JSON: " + ex.Message, ex);
        }

        using (doc)
        {
            var root = doc.RootElement;
            string schema = GetString(root, "schema");
            if (schema != Schema)
            {
                throw new ValRulesFormatException("unsupported schema '" + schema + "', expected " + Schema);
            }

            d.Validator = GetString(root, "validator");
            d.ValidatorVersion = (int)GetInteger(root, "validator_version");
            d.RulesVersion = GetString(root, "rules_version");
            var machine = GetObject(root, "machine");
            foreach (var p in machine.EnumerateObject())
            {
                if (p.Value.ValueKind == JsonValueKind.Number)
                {
                    d.machine[p.Name] = ParseNumber(p.Value, "machine." + p.Name);
                }
                else if (p.Value.ValueKind == JsonValueKind.Array && p.Value.GetArrayLength() > 0 && p.Value[0].ValueKind == JsonValueKind.Array)
                {
                    var pts = new List<(GcodeNumber, GcodeNumber)>();
                    foreach (var pt in p.Value.EnumerateArray())
                    {
                        if (pt.ValueKind != JsonValueKind.Array || pt.GetArrayLength() != 2)
                        {
                            throw new ValRulesFormatException("machine." + p.Name + ": point must be [x, y]");
                        }

                        pts.Add((ParseNumber(pt[0], "machine." + p.Name), ParseNumber(pt[1], "machine." + p.Name)));
                    }

                    d.machinePolygons[p.Name] = pts.ToArray();
                }
                else if (p.Value.ValueKind == JsonValueKind.Array && p.Value.GetArrayLength() == 2 && p.Value[0].ValueKind == JsonValueKind.Number)
                {
                    d.machineRanges[p.Name] = (ParseNumber(p.Value[0], "machine." + p.Name), ParseNumber(p.Value[1], "machine." + p.Name));
                }
            }

            foreach (var p in GetObject(root, "tolerances").EnumerateObject())
            {
                d.tolerances[p.Name] = ParseNumber(p.Value, "tolerances." + p.Name);
            }

            d.SwitchesWithoutRules = GetStringArray(root, "switches_without_rules");
            d.SwitchesWithRules = root.TryGetProperty("switches_with_rules", out _) ? GetStringArray(root, "switches_with_rules") : [];
            d.OverlapExemptRoles = GetStringArray(root, "overlap_exempt_roles");
            if (root.TryGetProperty("macro_effects", out var me) && me.ValueKind == JsonValueKind.Object)
            {
                var reg = new Dictionary<string, MacroBehavior>(StringComparer.Ordinal);
                foreach (var p in me.EnumerateObject())
                {
                    if (p.Name.EndsWith("_note", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var v = p.Value;
                    var b = new MacroBehavior(
                        v.GetProperty("moves").GetBoolean(),
                        v.GetProperty("temps").GetString() ?? throw new ValRulesFormatException("macro_effects." + p.Name + ".temps"),
                        v.GetProperty("coord_mode").GetString() ?? throw new ValRulesFormatException("macro_effects." + p.Name + ".coord_mode"),
                        v.GetProperty("extrude_mode").GetString() ?? throw new ValRulesFormatException("macro_effects." + p.Name + ".extrude_mode"));
                    reg[p.Name.ToUpperInvariant()] = b;
                }

                d.MacroEffectsRegistry = reg;
            }

            d.MacroEffectsMovingEnabled = root.TryGetProperty("macro_effects_moving_enabled", out var mm) && mm.ValueKind == JsonValueKind.True;
            d.XStructure22BlockOwn = root.TryGetProperty("x_structure_22_block_own", out var xb) && xb.ValueKind == JsonValueKind.True;
            var commands = GetObject(root, "commands");
            d.KnownCommands = GetStringArray(commands, "known");
            d.ForbiddenCommands = GetStringArray(commands, "forbidden");
            d.NonMovingCommands = GetStringArray(commands, "nonmoving");
            if (d.MacroEffectsRegistry is { } registered)
            {
                // 登记为不移动、温度不变、模式保持的宏并入 nonmoving（commands 节解析之后合并，不被覆盖）。
                var stationary = new List<string>(d.NonMovingCommands);
                foreach (var kv in registered.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    if (kv.Value.Stationary)
                    {
                        stationary.Add(kv.Key);
                    }
                }

                d.NonMovingCommands = stationary;
            }
            d.ToolSwitchingCommands = GetStringArray(commands, "switches_tool");
            d.PreheatBoundedCommands = GetStringArray(commands, "preheat_bounded");
            d.RecheckAfterCommands = GetStringArray(commands, "recheck_after");
            d.ZPreservingCommands = GetStringArray(commands, "z_preserving");
            d.FirmwarePauseCommands = GetStringArray(commands, "firmware_pause");
            d.LevelMovingCommands = GetStringArray(commands, "level_moving");
            d.PerFilamentKeys = GetStringArray(commands, "per_filament_keys");
            d.TempUnknownCommands = GetStringArray(commands, "temp_unknown");
            var warn = new List<KeyValuePair<string, string>>();
            if (commands.TryGetProperty("warn", out var w))
            {
                if (w.ValueKind != JsonValueKind.Object)
                {
                    throw new ValRulesFormatException("commands.warn must be an object");
                }

                foreach (var p in w.EnumerateObject())
                {
                    if (p.Value.ValueKind != JsonValueKind.String)
                    {
                        throw new ValRulesFormatException("commands.warn." + p.Name + " must be a string");
                    }

                    warn.Add(new(p.Name, p.Value.GetString()!));
                }
            }

            StableSort.Sort(warn, Comparer<KeyValuePair<string, string>>.Create(static (a, b) => string.CompareOrdinal(a.Key, b.Key)));
            d.WarnCommands = warn;
            if (root.TryGetProperty("start_line_exemptions", out var ex))
            {
                d.StartLineExemptions = ParseStartLineExemptions(ex);
            }

            var limits = GetObject(root, "limit_keys");
            d.RequiredLimitKeys = GetStringArray(limits, "required");
            d.OptionalLimitKeys = limits.TryGetProperty("optional", out _) ? GetStringArray(limits, "optional") : [];
        }

        return d;
    }

    /// <summary>取 <c>machine.&lt;name&gt;</c> 数值；缺失即数据文件错误。</summary>
    public GcodeNumber Machine(string name) =>
        machine.TryGetValue(name, out var v) ? v : throw new ValRulesFormatException("val_rules.json: missing machine." + name);

    /// <summary>
    /// 换掉若干 <c>machine.&lt;name&gt;</c> 数值后的副本（标定表覆盖层，见 <see cref="ValidatorCalibration"/>）；其余数据与本对象共用。
    /// 名字必须是规则文件中已有的数值项，否则为数据错误。
    /// </summary>
    public ValRulesData WithMachine(IReadOnlyList<KeyValuePair<string, GcodeNumber>> values)
    {
        var d = (ValRulesData)MemberwiseClone();
        d.machine = new Dictionary<string, GcodeNumber>(machine, StringComparer.Ordinal);
        foreach (KeyValuePair<string, GcodeNumber> kv in values)
        {
            if (!machine.ContainsKey(kv.Key))
            {
                throw new ValRulesFormatException("val_rules.json: missing machine." + kv.Key);
            }

            d.machine[kv.Key] = kv.Value;
        }

        return d;
    }

    /// <summary>取 <c>machine.&lt;name&gt;</c> 区间 <c>[min, max]</c>（例如 <c>mesh_limit_mm</c>，V-C）；缺失即数据文件错误。</summary>
    public (GcodeNumber Min, GcodeNumber Max) MachineRange(string name) =>
        machineRanges.TryGetValue(name, out var v) ? v : throw new ValRulesFormatException("val_rules.json: missing machine." + name);

    /// <summary>取 <c>tolerances.&lt;name&gt;</c> 数值。</summary>
    public GcodeNumber Tolerance(string name) =>
        tolerances.TryGetValue(name, out var v) ? v : throw new ValRulesFormatException("val_rules.json: missing tolerances." + name);

    /// <summary>取 <c>machine.&lt;name&gt;</c> 多边形（点列，10⁻⁶ 单位）。</summary>
    public (GcodeNumber X, GcodeNumber Y)[] MachinePolygon(string name) =>
        machinePolygons.TryGetValue(name, out var v) ? v : throw new ValRulesFormatException("val_rules.json: missing machine." + name);

    private static GcodeNumber ParseNumber(JsonElement e, string where)
    {
        if (e.ValueKind != JsonValueKind.Number)
        {
            throw new ValRulesFormatException(where + ": expected number");
        }

        string raw = e.GetRawText();
        if (!GcodeNumber.TryParse(Encoding.ASCII.GetBytes(raw), out var n))
        {
            throw new ValRulesFormatException(where + ": number '" + raw + "' is not a plain decimal");
        }

        return n;
    }

    private static StartLineExemption[] ParseStartLineExemptions(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Array)
        {
            throw new ValRulesFormatException("val_rules.json: 'start_line_exemptions' must be an array");
        }

        var r = new List<StartLineExemption>();
        foreach (var item in e.EnumerateArray())
        {
            string line = GetString(item, "line");
            string asLine = GetString(item, "as");
            // 豁免只能去掉行尾的参数：as 与 line 都是单空格分隔的可见 ASCII（无 ';'），line 以 as 加一个空格开头，命令词不变。
            if (!IsPlainCommand(line) || !IsPlainCommand(asLine) || !line.StartsWith(asLine + " ", StringComparison.Ordinal))
            {
                throw new ValRulesFormatException("val_rules.json: start_line_exemptions: 'line' must start with 'as' and a space; both must be single-spaced visible ASCII without ';'");
            }

            string[] values = GetStringArray(item, "when_values");
            if (values.Length == 0)
            {
                throw new ValRulesFormatException("val_rules.json: start_line_exemptions: 'when_values' must not be empty");
            }

            r.Add(new StartLineExemption(Encoding.ASCII.GetBytes(line), Encoding.ASCII.GetBytes(asLine), GetString(item, "when_key"), values));
        }

        return r.ToArray();
    }

    private static bool IsPlainCommand(string text)
    {
        if (text.Length == 0 || text[0] == ' ' || text[^1] == ' ')
        {
            return false;
        }

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == ';' || c > '~' || (c < '!' && c != ' ') || (c == ' ' && text[i - 1] == ' '))
            {
                return false;
            }
        }

        return true;
    }

    private static long GetInteger(JsonElement o, string name)
    {
        var n = ParseNumber(GetProperty(o, name), name);
        if (!n.IsInteger)
        {
            throw new ValRulesFormatException(name + ": expected integer");
        }

        return n.Micros / GcodeNumber.Scale;
    }

    private static JsonElement GetProperty(JsonElement o, string name)
    {
        if (o.ValueKind != JsonValueKind.Object || !o.TryGetProperty(name, out var v))
        {
            throw new ValRulesFormatException("val_rules.json: missing '" + name + "'");
        }

        return v;
    }

    private static JsonElement GetObject(JsonElement o, string name)
    {
        var v = GetProperty(o, name);
        if (v.ValueKind != JsonValueKind.Object)
        {
            throw new ValRulesFormatException("val_rules.json: '" + name + "' must be an object");
        }

        return v;
    }

    private static string GetString(JsonElement o, string name)
    {
        var v = GetProperty(o, name);
        return v.ValueKind == JsonValueKind.String ? v.GetString()! : throw new ValRulesFormatException("val_rules.json: '" + name + "' must be a string");
    }

    private static string[] GetStringArray(JsonElement o, string name)
    {
        var v = GetProperty(o, name);
        if (v.ValueKind != JsonValueKind.Array)
        {
            throw new ValRulesFormatException("val_rules.json: '" + name + "' must be an array");
        }

        var r = new List<string>();
        foreach (var item in v.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                throw new ValRulesFormatException("val_rules.json: '" + name + "' must contain strings");
            }

            r.Add(item.GetString()!);
        }

        return r.ToArray();
    }
}
