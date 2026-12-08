namespace Vela.Application.Tco.Switches;

public enum TcoFirmwareFamily { Unknown, Official, Paxx }

/// <summary>The four Moonraker configfile values that identify a factory table: extruder fast_move_speed, grab_speed, switch_accel and
/// printer max_velocity.</summary>
public sealed record TcoToolchangeSpeeds(double FastSpeedMmS, double GrabSpeedMmS, double AccelMmS2, double MaxVelocityMmS)
{
    /// <summary>The four values from <c>GET /printer/objects/query?configfile=settings</c>; null when any is missing or not a positive number.
    /// Klipper's parsed settings hold numbers; strings are accepted too.</summary>
    public static TcoToolchangeSpeeds? FromConfigfile(System.Text.Json.JsonElement result)
    {
        if (Settings(result) is not { } settings) return null;
        double? Read(string section, string key)
            => settings.TryGetProperty(section, out var s) && s.ValueKind == System.Text.Json.JsonValueKind.Object && Number(s, key) is > 0 and var value ? value : null;
        return Read("extruder", "fast_move_speed") is { } fast && Read("extruder", "grab_speed") is { } grab
            && Read("extruder", "switch_accel") is { } accel && Read("printer", "max_velocity") is { } velocity
            ? new(fast, grab, accel, velocity) : null;
    }

    internal static System.Text.Json.JsonElement? Settings(System.Text.Json.JsonElement result)
        => result.ValueKind == System.Text.Json.JsonValueKind.Object && result.TryGetProperty("status", out var status)
            && status.ValueKind == System.Text.Json.JsonValueKind.Object && status.TryGetProperty("configfile", out var file)
            && file.ValueKind == System.Text.Json.JsonValueKind.Object && file.TryGetProperty("settings", out var settings)
            && settings.ValueKind == System.Text.Json.JsonValueKind.Object ? settings : null;

    internal static double? Number(System.Text.Json.JsonElement section, string key)
    {
        if (!section.TryGetProperty(key, out var v)) return null;
        double value;
        if (v.ValueKind == System.Text.Json.JsonValueKind.Number) value = v.GetDouble();
        else if (v.ValueKind != System.Text.Json.JsonValueKind.String
            || !double.TryParse(v.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out value)) return null;
        return double.IsFinite(value) ? value : null;
    }
}

/// <summary>The motion limits of Klipper's <c>[printer]</c> section that the U1 time model uses; read from <c>configfile.settings.printer</c>,
/// they replace the factory table's <c>kinematics</c> values of the slice.</summary>
public sealed record TcoMotionLimits(double MaxVelocityMmS, double MaxAccelMmS2, double MinimumCruiseRatio, double SquareCornerVelocityMmS)
{
    /// <summary>Klipper's values when <c>[printer]</c> omits them (toolhead.py).</summary>
    public const double DefaultMinimumCruiseRatio = 0.5, DefaultSquareCornerVelocity = 5.0;

    /// <summary>The <c>[printer]</c> limits from the configfile query; null when max_velocity or max_accel is missing or not positive. The cruise
    /// ratio follows toolhead.py: minimum_cruise_ratio when given, else 1 − min(1, max_accel_to_decel ÷ max_accel) when that deprecated option is
    /// given, else 0.5; square_corner_velocity defaults to 5. A ratio outside [0, 1) or a negative corner velocity (Klipper refuses
    /// both) gives null.</summary>
    public static TcoMotionLimits? FromConfigfile(System.Text.Json.JsonElement result)
    {
        if (TcoToolchangeSpeeds.Settings(result) is not { } settings || !settings.TryGetProperty("printer", out var printer)
            || printer.ValueKind != System.Text.Json.JsonValueKind.Object) return null;
        double velocity = TcoToolchangeSpeeds.Number(printer, "max_velocity") ?? 0, accel = TcoToolchangeSpeeds.Number(printer, "max_accel") ?? 0;
        if (velocity <= 0 || accel <= 0) return null;
        double ratio = TcoToolchangeSpeeds.Number(printer, "minimum_cruise_ratio") is { } given ? given
            : TcoToolchangeSpeeds.Number(printer, "max_accel_to_decel") is > 0 and { } toDecel ? 1 - Math.Min(1, toDecel / accel)
            : DefaultMinimumCruiseRatio;
        double corner = TcoToolchangeSpeeds.Number(printer, "square_corner_velocity") ?? DefaultSquareCornerVelocity;
        return ratio is < 0 or >= 1 || corner < 0 ? null : new(velocity, accel, ratio, corner);
    }
}

/// <summary>What the machine can do, as far as known (decide by capability, never by model name). Null members are unknown.
/// <see cref="IndependentHotendPerHead"/> has one entry per tool head. <see cref="IsU1"/>: whether the selected printer preset is a
/// Snapmaker U1; null when not told (the U1 time model and progress markers then treat it as a U1).</summary>
public sealed record TcoMachineCapabilities(
    TcoFirmwareFamily FirmwareFamily = TcoFirmwareFamily.Unknown,
    string? FirmwareVersion = null,
    IReadOnlyList<bool>? IndependentHotendPerHead = null,
    TcoToolchangeSpeeds? ToolchangeSpeeds = null,
    bool? IsU1 = null)
{
    public static TcoMachineCapabilities Unknown { get; } = new();

    public bool FirmwareKnown => FirmwareFamily != TcoFirmwareFamily.Unknown;

    public bool? AllHeadsHaveIndependentHotends
        => IndependentHotendPerHead is not { Count: > 0 } heads ? null : heads.All(h => h);
}
