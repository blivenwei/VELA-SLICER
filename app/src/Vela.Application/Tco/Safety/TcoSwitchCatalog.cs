using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Vela.Contracts;

namespace Vela.Application.Tco.Safety;

/// <summary>Risk class of a u1tco_* switch. A: does not change print motion. B/C: change the G-code and are turned off by the fallback
/// re-slice.</summary>
public enum TcoSwitchClass { A, B, C }

public sealed record TcoSwitchInfo(string Key, TcoSwitchClass Class, string OffValue);

/// <summary>Switch list in the shape of tco_get_switches. <see cref="Builtin"/> mirrors U1TCO/Switches.cpp; an SDK-reported list can
/// replace it through <see cref="Parse"/>.</summary>
public sealed class TcoSwitchCatalog
{
    public const string Prefix = "u1tco_";
    /// <summary>Calibration is not a switch; it is never turned off or reported as one.</summary>
    public const string CalibrationKey = "u1tco_machine_calibration";
    private readonly ImmutableDictionary<string, TcoSwitchInfo> byKey;
    public ImmutableArray<TcoSwitchInfo> All { get; }

    private TcoSwitchCatalog(IEnumerable<TcoSwitchInfo> items)
    {
        All = items.OrderBy(i => i.Key, StringComparer.Ordinal).ToImmutableArray();
        byKey = All.ToImmutableDictionary(i => i.Key, StringComparer.Ordinal);
    }

    public static TcoSwitchCatalog Builtin { get; } = new([
        new("u1tco_heater_planner", TcoSwitchClass.B, "0"),
        new("u1tco_prime_flow", TcoSwitchClass.B, "0"),
        new("u1tco_prime_first_speed", TcoSwitchClass.B, "40"),
        new("u1tco_unload_flow_cap", TcoSwitchClass.B, "0"),
        new("u1tco_lane_tower", TcoSwitchClass.C, "0"),
        new("u1tco_prime_by_material", TcoSwitchClass.B, "0"),
        new("u1tco_purge_exact", TcoSwitchClass.B, "0"),
        new("u1tco_tower_change_layers_only", TcoSwitchClass.C, "0"),
        new("u1tco_hidden_prime", TcoSwitchClass.C, "0"),
        new("u1tco_dock_prime", TcoSwitchClass.B, "0"),
        new("u1tco_adaptive_mesh", TcoSwitchClass.C, "0"),
        new("u1tco_progress_markers", TcoSwitchClass.A, "0"),
        new("u1tco_time_model", TcoSwitchClass.A, "0"),
        new("u1tco_skip_tower_ironing", TcoSwitchClass.C, "0"),          // trial switch
        new("u1tco_short_toolchange_retract", TcoSwitchClass.B, "0"),
        new("u1tco_tower_wide_fast_purge", TcoSwitchClass.C, "0"),       // trial switch: changes tower paths and speeds
        new("u1tco_tower_unified_wall_filament", TcoSwitchClass.C, "0"), // debug-only trial: one wall filament for the whole tower
        new("u1tco_tower_first_layer_fill", TcoSwitchClass.C, "0"),       // debug-only trial: first tower layer filled inside the wall
        new("u1tco_tower_official_241", TcoSwitchClass.C, "0"),          // official 2.4.1 tower writer (new projects on); off = Lix tower
        new("u1tco_bambu_tree_support", TcoSwitchClass.C, "0"),          // organic tree support
    ]);

    public static KernelResult<TcoSwitchCatalog> Parse(ReadOnlySpan<byte> json)
    {
        try
        {
            using var document = JsonDocument.Parse(json.ToArray());
            if (document.RootElement.ValueKind != JsonValueKind.Array) return new(ErrorCode.ProtocolMismatch, null, "Switch list must be an array.");
            var items = new List<TcoSwitchInfo>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in document.RootElement.EnumerateArray())
            {
                string key = item.GetProperty("key").GetString()!;
                if (!key.StartsWith(Prefix, StringComparison.Ordinal) || key == CalibrationKey || !seen.Add(key))
                    return new(ErrorCode.ProtocolMismatch, null, "Invalid or duplicate switch key: " + key);
                var cls = item.GetProperty("category").GetString() switch
                {
                    "A" => TcoSwitchClass.A, "B" => TcoSwitchClass.B, "C" => TcoSwitchClass.C,
                    var other => throw new JsonException("Unknown switch category " + other + " for " + key + "."),
                };
                items.Add(new(key, cls, item.GetProperty("default").GetString() ?? throw new JsonException("Missing default for " + key + ".")));
            }
            return new(ErrorCode.Success, new(items));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        { return new(ErrorCode.ProtocolMismatch, null, ex.Message); }
    }

    /// <summary>Known switch, or a conservative entry for an unknown u1tco_* key: class C, off = "0".
    /// An unknown switch is never assumed safe (A).</summary>
    public TcoSwitchInfo? Find(string key)
    {
        if (byKey.TryGetValue(key, out var info)) return info;
        return key.StartsWith(Prefix, StringComparison.Ordinal) && key != CalibrationKey ? new(key, TcoSwitchClass.C, "0") : null;
    }

    /// <summary>True when <paramref name="value"/> differs from the off value (numbers compare numerically, "0.0" == "0").</summary>
    public static bool IsOn(TcoSwitchInfo info, string? value)
    {
        if (value is null) return false;
        string v = value.Trim(), off = info.OffValue.Trim();
        if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var a)
            && double.TryParse(off, NumberStyles.Float, CultureInfo.InvariantCulture, out var b)) return a != b;
        if (off == "0" && (v.Equals("false", StringComparison.OrdinalIgnoreCase) || v.Length == 0)) return false;
        return !string.Equals(v, off, StringComparison.Ordinal);
    }
}

/// <summary>Reads the <c>; u1tco_switches = </c> line: native form <c>key=value;key=value</c>; a JSON object is also accepted.</summary>
public static class TcoSwitchLine
{
    public const string LinePrefix = "; u1tco_switches = ";

    public static KernelResult<ImmutableSortedDictionary<string, string>> Parse(string? line)
    {
        var result = ImmutableSortedDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(line)) return new(ErrorCode.Success, result.ToImmutable());
        string body = line.StartsWith(LinePrefix, StringComparison.Ordinal) ? line[LinePrefix.Length..] : line;
        body = body.Trim();
        try
        {
            if (body.StartsWith('{'))
            {
                using var document = JsonDocument.Parse(body);
                foreach (var p in document.RootElement.EnumerateObject())
                    if (!result.TryAdd(p.Name, p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString()! : p.Value.GetRawText()))
                        return new(ErrorCode.ProtocolMismatch, default, "Duplicate switch " + p.Name + ".");
            }
            else
                foreach (var item in body.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    int eq = item.IndexOf('=');
                    if (eq <= 0) return new(ErrorCode.ProtocolMismatch, default, "Malformed switch item '" + item + "'.");
                    if (!result.TryAdd(item[..eq].Trim(), item[(eq + 1)..].Trim()))
                        return new(ErrorCode.ProtocolMismatch, default, "Duplicate switch " + item[..eq] + ".");
                }
        }
        catch (JsonException ex) { return new(ErrorCode.ProtocolMismatch, default, ex.Message); }
        return new(ErrorCode.Success, result.ToImmutable());
    }
}
