using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace SlicerNet.Core.Machine;

/// <summary>
/// <c>tco.calibration/1</c> 的字段核对：字段名、JSON 类型与取值范围。依据 SDK 的 <c>tco.calibration.schema.json</c>
/// （U1-TCO Core 84406f5be6，schema SHA-256 8ecb712d…，应用 <c>TcoCalibrationSchema.cs</c> 所附；这里按其字段表自写；materials 块由 <see cref="CalibrationMaterials"/> 核对，
/// Worker 照原版拒收带 materials 的 calibrationBase、另行合成）。原版对 <c>geometry.clearance</c> 以外的未知字段不报错，但应用在交原生前一律拒收，
/// 字段类型错时原生的时间模型解析抛错、切片失败；这里任何一项不合都交原版，由原版给出它的结局。
/// </summary>
internal static class CalibrationFields
{
    private enum Kind
    {
        Object,
        FreeObject,
        Array,
        Number,
        NumberOrNull,
        Integer,
        Text,
        Boolean,
    }

    private sealed record Rule(Kind Kind, string[]? Values = null, double? Min = null, double? AboveMin = null, double? Max = null, string[]? Required = null, int? Items = null);

    private static readonly string[] Sources = ["config", "firmware_source", "derived", "estimate", "measured"];
    private static readonly string[] Families = ["official", "paxx"];

    private static readonly Rule Num = new(Kind.Number);
    private static readonly Rule NonNeg = new(Kind.Number, Min: 0);
    private static readonly Rule Positive = new(Kind.Number, AboveMin: 0);
    private static readonly Rule Txt = new(Kind.Text);
    private static readonly Rule Source = new(Kind.Text, Sources);
    private static readonly Rule Head = new(Kind.Integer, Min: 0, Max: 3);

    /// <summary>点路径（数组项写作 <c>[]</c>）→ 规则。路径不在表中即未知字段；<c>bias</c> 为自由对象，其下不查。</summary>
    private static readonly Dictionary<string, Rule> Rules = new(StringComparer.Ordinal)
    {
        [""] = new(Kind.Object, Required: ["schema"]),
        ["schema"] = new(Kind.Text, ["tco.calibration/1"]),
        ["firmware"] = new(Kind.Object),
        ["firmware.family"] = new(Kind.Text, Families),
        ["firmware.version"] = Txt,
        ["firmware.speed_tier"] = new(Kind.Text, ["stock", "balanced", "aggressive"]),
        ["firmware.source_ref"] = Txt,
        ["firmware.source"] = Source,
        ["kinematics"] = new(Kind.Object, Required: ["firmware_family"]),
        ["kinematics.firmware_family"] = new(Kind.Text, Families),
        ["kinematics.max_velocity"] = Positive,
        ["kinematics.max_accel"] = Positive,
        ["kinematics.max_z_velocity"] = Positive,
        ["kinematics.max_z_accel"] = Positive,
        ["kinematics.square_corner_velocity"] = NonNeg,
        ["kinematics.minimum_cruise_ratio"] = new(Kind.Number, Min: 0, Max: 1),
        ["kinematics.lookahead_flush_time_s"] = NonNeg,
        ["kinematics.buffer_time_start_s"] = NonNeg,
        ["kinematics.instant_corner_velocity"] = NonNeg,
        ["kinematics.max_extrude_only_velocity"] = Positive,
        ["kinematics.max_extrude_only_accel"] = Positive,
        ["kinematics.arc_resolution_mm"] = Positive,
        ["kinematics.source"] = Source,
        ["toolchange"] = new(Kind.Object),
        ["toolchange.y_idle_mm"] = Num,
        ["toolchange.fast_speed_mm_s"] = Num,
        ["toolchange.slow_speed_mm_s"] = Num,
        ["toolchange.grab_speed_mm_s"] = Num,
        ["toolchange.accel_mm_s2"] = Num,
        ["toolchange.queue_restart_s"] = NonNeg,
        ["toolchange.beyond_idle_s"] = NonNeg,
        ["toolchange.grab_end_offset_mm"] = NonNeg,
        ["toolchange.queue_restarts"] = new(Kind.Integer, Min: 0),
        ["toolchange.docks"] = new(Kind.Array),
        ["toolchange.docks[]"] = new(Kind.Object, Required: ["head", "park_x_mm", "park_y_mm"]),
        ["toolchange.docks[].head"] = Head,
        ["toolchange.docks[].park_x_mm"] = Num,
        ["toolchange.docks[].park_y_mm"] = Num,
        ["toolchange.docks[].grab_dir"] = new(Kind.Boolean),
        ["toolchange.pairs"] = new(Kind.Array),
        ["toolchange.pairs[]"] = new(Kind.Object, Required: ["from", "to", "base_s", "per_mm_s"]),
        ["toolchange.pairs[].from"] = Head,
        ["toolchange.pairs[].to"] = Head,
        ["toolchange.pairs[].base_s"] = NonNeg,
        ["toolchange.pairs[].per_mm_s"] = NonNeg,
        ["toolchange.pairs[].fit_samples"] = new(Kind.Integer, Min: 0),
        ["toolchange.pairs[].fit_residual_sd_s"] = NonNeg,
        ["toolchange.pairs[].fit_max_error_s"] = NonNeg,
        ["toolchange.notes"] = Txt,
        ["toolchange.source"] = Source,
        ["heaters"] = new(Kind.Object),
        ["heaters.max_concurrent_heating"] = new(Kind.Integer, Min: 1),
        ["heaters.inactive_temp_delta_c"] = Num,
        ["heaters.tail_band_c"] = NonNeg,
        ["heaters.tail_tau_s"] = Positive,
        ["heaters.wait_poll_s"] = NonNeg,
        ["heaters.settle_delta_c"] = Num,
        ["heaters.settle_slope_c_per_s"] = Num,
        ["heaters.min_extrude_temp_c"] = Num,
        ["heaters.heads"] = new(Kind.Array),
        ["heaters.heads[]"] = new(Kind.Object, Required: ["head"]),
        ["heaters.heads[].head"] = Head,
        ["heaters.heads[].heat_rate_c_per_s"] = new(Kind.NumberOrNull),
        ["heaters.heads[].lag_s"] = new(Kind.NumberOrNull),
        ["heaters.heads[].cool_rate_c_per_s"] = new(Kind.NumberOrNull),
        ["heaters.notes"] = Txt,
        ["heaters.source"] = Source,
        ["start_sequence"] = new(Kind.Object),
        ["start_sequence.total_s"] = NonNeg,
        ["start_sequence.to_first_heat_s"] = NonNeg,
        ["start_sequence.mesh_probe_point_s"] = NonNeg,
        ["start_sequence.official_probe_count"] = new(Kind.Array, Items: 2),
        ["start_sequence.official_probe_count[]"] = new(Kind.Integer),
        ["start_sequence.notes"] = Txt,
        ["start_sequence.source"] = Source,
        ["end_sequence"] = new(Kind.Object),
        ["end_sequence.source"] = Txt,
        ["end_sequence.notes"] = Txt,
        ["end_sequence.park_s"] = NonNeg,
        ["macros"] = new(Kind.Object),
        ["macros.preextrude"] = new(Kind.Object),
        ["macros.preextrude.fixed_s"] = new(Kind.Array, Items: 4),
        ["macros.preextrude.fixed_s[]"] = Num,
        ["macros.preextrude.speed_mm_s"] = Num,
        ["macros.preextrude.first_length_mm"] = Num,
        ["macros.preextrude.soft_length_mm"] = Num,
        ["macros.preextrude.soft_speed_mm_s"] = Num,
        ["macros.preextrude.first_use_runs"] = new(Kind.Boolean),
        ["macros.notes"] = Txt,
        ["macros.source"] = Source,
        ["bias"] = new(Kind.FreeObject),
        // materials 块由 CalibrationMaterials 照原版 parse_materials 整块核对（不合即 E-TCO-MATERIALS），这里不逐字段查。
        ["materials"] = new(Kind.FreeObject),
        ["geometry"] = new(Kind.Object),
        ["geometry.clearance"] = new(Kind.Object),
        ["geometry.clearance.radius_mm"] = NonNeg,
        ["geometry.clearance.height_to_rod_mm"] = NonNeg,
        ["geometry.clearance.dist_to_rod_mm"] = NonNeg,
        ["geometry.clearance.height_to_lid_mm"] = NonNeg,
        ["geometry.clearance.nozzle_height_mm"] = NonNeg,
        ["geometry.clearance.source"] = Source,
    };

    /// <summary>第一个未知或不合格的字段（点路径，数组项写作 <c>[i]</c>；整份不合时为 <c>calibrationBase</c>）；全部合格时 null。</summary>
    public static string? FirstInvalid(JsonElement calibration)
    {
        try
        {
            return Walk(calibration, string.Empty, string.Empty);
        }
        catch (InvalidOperationException)
        {
            // 读不出的字段名（转义的孤立代理项）。
            return "calibrationBase";
        }
    }

    private static string? Walk(JsonElement value, string key, string shown)
    {
        string at = shown.Length == 0 ? "calibrationBase" : shown;
        if (!Rules.TryGetValue(key, out Rule? rule) || !Accepts(rule, value))
        {
            return at;
        }

        if (rule.Kind == Kind.Object)
        {
            foreach (string required in rule.Required ?? [])
            {
                if (!value.TryGetProperty(required, out _))
                {
                    return shown.Length == 0 ? required : shown + "." + required;
                }
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonProperty p in value.EnumerateObject())
            {
                string child = shown.Length == 0 ? p.Name : shown + "." + p.Name;

                // 名字里的 . [ ] 会与表中的路径写法混同（"kinematics.max_accel" 冒充嵌套字段），schema 中没有这样的字段名。
                if (!seen.Add(p.Name) || p.Name.AsSpan().IndexOfAny(".[]") >= 0)
                {
                    return child;
                }

                string? bad = Walk(p.Value, key.Length == 0 ? p.Name : key + "." + p.Name, child);
                if (bad is not null)
                {
                    return bad;
                }
            }
        }
        else if (rule.Kind == Kind.Array)
        {
            int i = 0;
            foreach (JsonElement item in value.EnumerateArray())
            {
                string? bad = Walk(item, key + "[]", shown + "[" + i.ToString(CultureInfo.InvariantCulture) + "]");
                if (bad is not null)
                {
                    return bad;
                }

                i++;
            }
        }

        return null;
    }

    private static bool Accepts(Rule rule, JsonElement value)
    {
        switch (rule.Kind)
        {
            case Kind.Object:
            case Kind.FreeObject:
                return value.ValueKind == JsonValueKind.Object;
            case Kind.Array:
                return value.ValueKind == JsonValueKind.Array && (rule.Items is not int n || value.GetArrayLength() == n);
            case Kind.Boolean:
                return value.ValueKind is JsonValueKind.True or JsonValueKind.False;
            case Kind.Text:
                return value.ValueKind == JsonValueKind.String && TryText(value) is string text && (rule.Values is null || Array.IndexOf(rule.Values, text) >= 0);
            case Kind.NumberOrNull when value.ValueKind == JsonValueKind.Null:
                return true;
            case Kind.Integer when value.ValueKind == JsonValueKind.Number && !IsInteger(value):
                return false;
            default:
                return value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double d) && double.IsFinite(d)
                    && (rule.Min is not double min || d >= min) && (rule.AboveMin is not double above || d > above) && (rule.Max is not double max || d <= max);
        }
    }

    /// <summary>
    /// JSON Schema 的 integer：数值为整数（<c>2.0</c> 也算）。按十进制判，不先舍入到双精度（<c>1.0000000000000001</c> 不是整数）；
    /// 超出 decimal 范围的数按不合。
    /// </summary>
    private static string? TryText(JsonElement value)
    {
        try
        {
            return value.GetString();
        }
        catch (InvalidOperationException)
        {
            return null; // 转义的孤立代理项：读不出的字符串按不合（头的固件标签要读它）
        }
    }

    private static bool IsInteger(JsonElement value) => value.TryGetDecimal(out decimal d) && decimal.Truncate(d) == d;
}
