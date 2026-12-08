using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace SlicerNet.Core.Machine;

/// <summary>
/// 出厂表 <c>tco.calibration/1</c> 的收表判定与固件标签（CLI <c>--machine-calibration</c> 与 Worker 共用）。
/// 照原版 Core Calibration.cpp / TimeModel.cpp / TowerS4.cpp：收表时试解析时间模型与材料，间隙五键只往安全方向收紧配置（<see cref="Tightened"/>），
/// 塔避让、S4、分道、顺序打印与校验器都读收紧后的值；时间模型逐字段读表，缺省或 null 取内置 v0；TCO 头 <c>firmware</c> 为表的标签。
/// </summary>
public static class MachineCalibration
{
    /// <summary>间隙五字段与配置键；<c>Max</c> 为真时原版取 max（表值大于配置即收紧），否则取 min（表值小于配置即收紧）。</summary>
    private static readonly (string Field, string Key, bool Max)[] Clearance =
    [
        ("radius_mm", "extruder_clearance_radius", true),
        ("height_to_rod_mm", "extruder_clearance_height_to_rod", false),
        ("dist_to_rod_mm", "extruder_clearance_dist_to_rod", true),
        ("height_to_lid_mm", "extruder_clearance_height_to_lid", false),
        ("nozzle_height_mm", "nozzle_height", false),
    ];

    /// <summary>
    /// 收表判定：返回第一个不合的字段（JSON 点路径，数组项写作 <c>[i]</c>）与说明；可收时 null。
    /// <paramref name="config"/> 按键取配置的值文本（读不到为 null）；<paramref name="timeModel"/> 为 <c>u1tco_time_model</c> 是否打开。
    /// 条件：字段都是 schema 认识的、类型与取值合格；表给了间隙字段时对应配置值读得出。照 Core：时间模型除数速率只要是数就收
    /// （速率 ≤ 0 时估算见 <see cref="Estimate.HeaterModel"/>）；不检查间隙是否收紧配置，也不要求 <c>kinematics.max_accel</c> 不低于内置 U1 档案。
    /// </summary>
    public static (string Field, string Message)? Check(JsonElement table, Func<string, string?> config)
    {
        ArgumentNullException.ThrowIfNull(config);
        string? field = CalibrationFields.FirstInvalid(table);
        if (field is not null)
        {
            return (field, "machine calibration field " + field + " is unknown or invalid");
        }

        // bias 为自由对象，原版只读三项，取值不是数也不是 null 时收表即失败。
        if (Block(table, "bias") is JsonElement bias)
        {
            foreach (string name in (ReadOnlySpan<string>)["motion", "toolchange", "heat_wait"])
            {
                if (bias.TryGetProperty(name, out JsonElement v) && v.ValueKind is not (JsonValueKind.Number or JsonValueKind.Null))
                {
                    return ("bias." + name, "machine calibration field bias." + name + " is not a number");
                }
            }
        }

        if (table.TryGetProperty("geometry", out JsonElement geometry) && geometry.TryGetProperty("clearance", out JsonElement clearance))
        {
            foreach ((string name, string key, bool _) in Clearance)
            {
                if (!clearance.TryGetProperty(name, out JsonElement cv))
                {
                    continue;
                }

                if (Configured(config, key) is null)
                {
                    return ("geometry.clearance." + name, "configuration value " + key + " is not readable");
                }

                // 收紧值按表的原文写回配置（不经 6 位有效数字取整，免得往不安全方向舍入）：原文须是不带指数的十进制数且 |v| < 2^53，否则不收。
                if (cv.ValueKind == JsonValueKind.Number
                    && (!(Math.Abs(cv.GetDouble()) < 9007199254740992.0) || cv.GetRawText().AsSpan().IndexOfAny('e', 'E') >= 0))
                {
                    return ("geometry.clearance." + name, "machine calibration field geometry.clearance." + name + " is out of range");
                }
            }
        }

        return null;
    }

    /// <summary>
    /// 收下的表对配置的间隙收紧（照原版 <c>apply_machine_calibration</c>）：表给出的字段与配置值比，<c>radius_mm</c>、<c>dist_to_rod_mm</c> 取大，其余取小；
    /// 返回值与配置不同的键、收紧后的值与写回文本（表的原文，按键表次序）。只在 <see cref="Check"/> 收下之后调用；表没有 <c>geometry.clearance</c> 时为空。
    /// </summary>
    public static IReadOnlyList<(string Key, double Value, string Text)> Tightened(JsonElement table, Func<string, string?> config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var result = new List<(string Key, double Value, string Text)>();
        if (table.ValueKind != JsonValueKind.Object || !table.TryGetProperty("geometry", out JsonElement geometry) || geometry.ValueKind != JsonValueKind.Object
            || !geometry.TryGetProperty("clearance", out JsonElement clearance) || clearance.ValueKind != JsonValueKind.Object)
        {
            return result;
        }

        foreach ((string name, string key, bool max) in Clearance)
        {
            if (!clearance.TryGetProperty(name, out JsonElement v) || v.ValueKind != JsonValueKind.Number || Configured(config, key) is not double configured)
            {
                continue;
            }

            double t = v.GetDouble();
            double tightened = max ? Math.Max(configured, t) : Math.Min(configured, t);
            if (tightened != configured)
            {
                result.Add((key, tightened, v.GetRawText())); // 收紧值即表值，写回用表的原文（精确，不舍入）
            }
        }

        return result;
    }

    private static double? Configured(Func<string, string?> config, string key) =>
        config(key) is string text && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && double.IsFinite(d) ? d : null;

    /// <summary>
    /// TCO 头 <c>firmware</c>：无表为 <c>built-in v0</c>；有表时取 <c>firmware</c> 对象中 <c>family</c>、<c>version</c>、<c>speed_tier</c> 的字符串值，
    /// 以空格连接；都没有时为 <c>calibration</c>。
    /// </summary>
    public static string Label(byte[]? table)
    {
        if (table is null)
        {
            return Label((JsonElement?)null);
        }

        try
        {
            using var doc = JsonDocument.Parse(table);
            return Label(doc.RootElement);
        }
        catch (JsonException)
        {
            return "calibration";
        }
    }

    /// <inheritdoc cref="Label(byte[])"/>
    public static string Label(JsonElement? table)
    {
        if (table is not JsonElement doc)
        {
            return "built-in v0";
        }

        string label = string.Empty;
        if (doc.ValueKind == JsonValueKind.Object && doc.TryGetProperty("firmware", out JsonElement fw) && fw.ValueKind == JsonValueKind.Object)
        {
            foreach (string key in (ReadOnlySpan<string>)["family", "version", "speed_tier"])
            {
                if (fw.TryGetProperty(key, out JsonElement v) && v.ValueKind == JsonValueKind.String)
                {
                    label += (label.Length == 0 ? "" : " ") + v.GetString();
                }
            }
        }

        return label.Length == 0 ? "calibration" : label;
    }

    private static JsonElement? Block(JsonElement t, string name) => t.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Object ? v : null;
}
