using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;

namespace SlicerNet.Core.Validation.Data;

/// <summary>标定表一项的处理结果。</summary>
public enum CalibrationOutcome
{
    /// <summary>比内置值严，已生效。</summary>
    Applied,

    /// <summary>与内置值相同或更松，忽略（报 <c>W-MCH-002</c>）。</summary>
    IgnoredLooser,

    /// <summary>格式正确，但现行校验规则都不用它。</summary>
    NotUsed,
}

/// <summary>标定表中一项的处理记录：文件中的键、对应的规则数据项（没有为 null）、内置值、下发值与结果。</summary>
public readonly record struct CalibrationItem(string Key, string? MachineKey, GcodeNumber? Builtin, GcodeNumber Given, CalibrationOutcome Outcome);

/// <summary>
/// <c>validate --machine-calibration</c> 的标定表覆盖层。
/// 只读 <c>tco.calibration/1</c>：它只能作内置 U1 档案的覆盖层，【安全】键只按收紧方向取 max / min，放宽的部分忽略并记录；
/// 不认识的字段原样保留、不解析；<c>geometry.clearance</c> 下除外，那里不认识的字段为格式错误（同原版）。原版校验器的间隙值同样来自所传入的 <c>tco.calibration/1</c>，
/// 应用对同一件用切片时的同一份标定表调用本命令。
/// 格式错误（不是 JSON 对象、<c>schema</c> 不是 <c>tco.calibration/1</c>、读取的键不是非负十进制数）判无效，由调用方以输入错误结束，从不静默忽略。
/// </summary>
public static class ValidatorCalibration
{
    public const string Schema1 = "tco.calibration/1";

    // 键 → 规则数据项、收紧方向（true = 取小）。规则数据项为 null：现行规则不用，只核对格式。
    // settle_delta_c 不映射：校验器的 heat_settle_c 同时用于到温确认（取大为严）与同时加热计数（取小为严），没有单一的收紧方向，保持内置值。
    private static readonly (string Block, string? Sub, string Name, string? MachineKey, bool TakeMin, bool Integer)[] Keys =
    [
        ("toolchange", null, "y_idle_mm", "tc_y_max_mm", true, false),
        ("heaters", null, "max_concurrent_heating", "max_concurrent_heating", true, true),
        ("heaters", null, "min_extrude_temp_c", "min_extrude_temp_c", false, false),
        ("geometry", "clearance", "nozzle_height_mm", "nozzle_height_default", true, false),
        ("geometry", "clearance", "radius_mm", null, false, false),
        ("geometry", "clearance", "height_to_rod_mm", null, true, false),
        ("geometry", "clearance", "dist_to_rod_mm", null, false, false),
        ("geometry", "clearance", "height_to_lid_mm", null, true, false),
    ];

    // geometry.clearance 允许的字段（原版 schema additionalProperties = false）。
    private static readonly string[] ClearanceFields = ["radius_mm", "height_to_rod_mm", "dist_to_rod_mm", "height_to_lid_mm", "nozzle_height_mm", "source"];

    /// <summary>
    /// 读标定表并叠到 <paramref name="rules"/> 上。成功时 <paramref name="effective"/> 为生效的规则数据，<paramref name="items"/> 为文件中出现的各项；
    /// 失败时 <paramref name="error"/> 说明原因。
    /// </summary>
    public static bool TryApply(ReadOnlySpan<byte> json, ValRulesData rules, out ValRulesData effective, out IReadOnlyList<CalibrationItem> items, out string? error)
    {
        effective = rules;
        items = [];
        if (json.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            json = json[3..];
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json.ToArray());
        }
        catch (JsonException e)
        {
            error = "not valid JSON: " + e.Message;
            return false;
        }

        using (doc)
        {
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "the top level must be a JSON object";
                return false;
            }

            string? schema = root.TryGetProperty("schema", out JsonElement s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
            if (!string.Equals(schema, Schema1, StringComparison.Ordinal))
            {
                error = "schema must be '" + Schema1 + "', got " + (schema is null ? "none" : "'" + schema + "'");
                return false;
            }

            // geometry.clearance 是封闭的对象：不认识的字段（多半是拼错）为格式错误，不让机器的较松值悄悄留下（照原版 Calibration.cpp）。
            if (!TryGetBlock(root, "geometry", "clearance", out JsonElement clearance, out error))
            {
                return false;
            }

            if (clearance.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty p in clearance.EnumerateObject())
                {
                    if (Array.IndexOf(ClearanceFields, p.Name) < 0)
                    {
                        error = "geometry.clearance." + p.Name + " is not a clearance field";
                        return false;
                    }
                }
            }

            var found = new List<CalibrationItem>();
            var apply = new List<KeyValuePair<string, GcodeNumber>>();
            foreach (var k in Keys)
            {
                string path = k.Block + "." + (k.Sub is null ? string.Empty : k.Sub + ".") + k.Name;
                if (!TryGetBlock(root, k.Block, k.Sub, out JsonElement block, out error))
                {
                    return false;
                }

                if (block.ValueKind != JsonValueKind.Object || !block.TryGetProperty(k.Name, out JsonElement v))
                {
                    continue;
                }

                if (!TryReadNumber(v, k.Integer, out GcodeNumber given))
                {
                    error = path + " must be " + (k.Integer ? "an integer ≥ 1" : "a non-negative decimal number");
                    return false;
                }

                if (k.MachineKey is null)
                {
                    found.Add(new CalibrationItem(path, null, null, given, CalibrationOutcome.NotUsed));
                    continue;
                }

                GcodeNumber builtin = rules.Machine(k.MachineKey);
                bool tighter = k.TakeMin ? given.Micros < builtin.Micros : given.Micros > builtin.Micros;
                found.Add(new CalibrationItem(path, k.MachineKey, builtin, given, tighter ? CalibrationOutcome.Applied : CalibrationOutcome.IgnoredLooser));
                if (tighter)
                {
                    apply.Add(new(k.MachineKey, given));
                }
            }

            effective = apply.Count == 0 ? rules : rules.WithMachine(apply);
            items = found;
            error = null;
            return true;
        }
    }

    /// <summary>取块（及子块）；不存在时返回非对象的默认值。块存在但不是对象为格式错误。</summary>
    private static bool TryGetBlock(JsonElement root, string name, string? sub, out JsonElement block, out string? error)
    {
        block = default;
        error = null;
        if (!root.TryGetProperty(name, out JsonElement b))
        {
            return true;
        }

        if (b.ValueKind != JsonValueKind.Object)
        {
            error = name + " must be an object";
            return false;
        }

        if (sub is null)
        {
            block = b;
            return true;
        }

        if (!b.TryGetProperty(sub, out JsonElement c))
        {
            return true;
        }

        if (c.ValueKind != JsonValueKind.Object)
        {
            error = name + "." + sub + " must be an object";
            return false;
        }

        block = c;
        return true;
    }

    /// <summary>
    /// 非负十进制数（不带指数）；<paramref name="integer"/> 时另须为 ≥ 1 的整数。对象形式的叶子（<c>{"value": …}</c>）在 <c>/1</c> 下不合法，按格式错误。
    /// 符号与整数性按原文判，不按舍入到 10⁻⁶ 后的值（<c>-0.0000001</c>、<c>1.0000001</c> 均为格式错误）。
    /// </summary>
    private static bool TryReadNumber(JsonElement v, bool integer, out GcodeNumber n)
    {
        n = default;
        if (v.ValueKind != JsonValueKind.Number)
        {
            return false;
        }

        string raw = v.GetRawText();
        if (raw.StartsWith('-') || (integer && !IsDigits(raw)) || !GcodeNumber.TryParse(Encoding.ASCII.GetBytes(raw), out n))
        {
            return false;
        }

        return !integer || n.Micros >= GcodeNumber.Scale;
    }

    private static bool IsDigits(string s)
    {
        foreach (char c in s)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }
        }

        return s.Length > 0;
    }
}
