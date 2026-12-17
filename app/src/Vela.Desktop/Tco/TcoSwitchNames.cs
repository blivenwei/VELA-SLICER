using System.Globalization;
using Vela.Application.Tco.Switches;

namespace Vela.Desktop.Tco;

/// <summary>Plain-language names and cautions of the u1tco_* switches (English sources, translated through supplements/tco.json).
/// The native catalog carries only key, type, default, category and stage, so the names live here; an unknown key falls back to
/// the raw key. Internal IDs only go into tooltips.</summary>
public static class TcoSwitchNames
{
    private static readonly Dictionary<string, (string Name, bool IsBool, string Id, string? Caution)> Known = new(StringComparer.Ordinal)
    {
        ["u1tco_heater_planner"] = ("Smart nozzle heating", true, "S1", "Shortens the wait for heating at filament changes."),
        ["u1tco_prime_flow"] = ("Prime tower purge speed", false, "S2", "Never faster than 70% of the filament's maximum flow."), // float; 0 is off
        ["u1tco_prime_first_speed"] = ("First purge line speed", false, "S2", null),
        ["u1tco_unload_flow_cap"] = ("Slower last lines before parking", true, "TOWER-1", "Each head change takes slightly longer."),
        ["u1tco_lane_tower"] = ("Lane tower", true, "S14", "Needs every print head to heat on its own."),
        ["u1tco_prime_by_material"] = ("Purge amount by material", true, "S3", "When on, the fixed prime volume of the process is not used."),
        ["u1tco_purge_exact"] = ("Exact purge amount", true, "", null),
        // Borrows the original's compressed tower and only works while "No sparse layers" is off. Debug mode only (shelved, owner 2026-12-11).
        ["u1tco_tower_change_layers_only"] = ("Tower only on filament-change layers", true, "S4", "Has no effect while \"No sparse layers\" is on."),
        ["u1tco_hidden_prime"] = ("Purge into infill", true, "S5", "Needs sparse infill inside the part; that infill gets mixed colours."),
        ["u1tco_dock_prime"] = ("Purge at the dock", true, "S6", null),
        ["u1tco_adaptive_mesh"] = ("Bed leveling only where you print", true, "S9", "Shortens the start of the print."),
        ["u1tco_progress_markers"] = ("Progress markers", true, "S8", "Does not change how the part is printed."),
        ["u1tco_time_model"] = ("U1 time estimate", true, "S7", "Only changes the estimate, not how the printer moves."),
        // On for new projects, shown in every mode.
        ["u1tco_bambu_tree_support"] = ("Lighter, easier-to-remove organic tree support", true, "D-SUP-005", "Thin tall trunks have a single wall. Check a tall, thin support on a first print."),
        // Trial switches (debug mode only).
        ["u1tco_skip_tower_ironing"] = ("Skip nozzle scrub after head change", true, "D-TCO-037", "May bring back strings on the part. Try a small print first."),
        ["u1tco_short_toolchange_retract"] = ("Shorter retraction at head change", true, "D-TCO-037", "A parked head may ooze more. Check the part after a first print."),
        // On for new projects, shown in every mode.
        ["u1tco_tower_official_241"] = ("Quick tower exit after head change", true, "D-TCO-033", "Turn off to go back to the previous tower moves."),
        // Trial switch (debug mode only).
        ["u1tco_tower_wide_fast_purge"] = ("Wide tower lines with a fast purge start", true, "D-TCO-038", "Tower surface is coarser and the first lines after a head change may be thin. Try a small print first."),
        // Debug-only trial switches.
        ["u1tco_tower_unified_wall_filament"] = ("One filament for the whole tower wall", true, "", null),
        ["u1tco_tower_first_layer_fill"] = ("Fill the first tower layer inside the wall", true, "", null),
    };

    public static string NameSource(string key) => Known.TryGetValue(key, out var entry) ? entry.Name : key;
    public static string Name(string key) => Known.ContainsKey(key) ? TcoText.Get(NameSource(key)) : key;

    internal const string ExperimentalSource = "%1% (experimental)";

    /// <summary>The name a parameter page row shows: a trial or debug-only switch is marked "(experimental)".</summary>
    public static string DisplayName(string key) => TcoSwitchMatrix.IsTrial(key) || TcoSwitchMatrix.IsDebugOnly(key) ? TcoText.Format(ExperimentalSource, Name(key)) : Name(key);
    public static string? Caution(string key) => Known.TryGetValue(key, out var entry) && entry.Caution is { } c ? TcoText.Get(c) : null;
    public static string Description(string key) => TcoText.Get(TcoSwitchCatalog.DescriptionOf(key));

    /// <summary>Support tooltip: the internal key and plan number, never shown as visible text.</summary>
    public static string SupportId(string key) => Known.TryGetValue(key, out var entry) && entry.Id.Length != 0 ? key + " · " + entry.Id : key;

    internal const string OnSource = "On", OffSource = "Off";
    public static string On => TcoText.Get(OnSource);
    public static string Off => TcoText.Get(OffSource);

    /// <summary>Readable badge for the native risk class: A only informs (estimates, progress), B changes temperature or
    /// extrusion, C changes the head's path or Z moves.</summary>
    public static (string Badge, string Tip) Badge(TcoRiskClass risk) => risk switch
    {
        TcoRiskClass.A => (TcoText.Get("Estimate only"), TcoText.Get("Only adds progress information and print time estimates; does not change how the printer moves. On by default once the firmware is known.")),
        TcoRiskClass.B => (TcoText.Get("Advanced"), TcoText.Get("Changes temperatures or how much filament is pushed out. Off by default; try it on a small print first.")),
        TcoRiskClass.C => (TcoText.Get("Experimental"), TcoText.Get("Changes where the print head moves or how it moves up and down. Off by default; watch the first print.")),
        _ => (TcoText.Get("New"), TcoText.Get("This version does not know this option yet. Off by default.")),
    };

    /// <summary>On/Off for a known bool switch (and Off for a zero prime flow); other numbers and unknown switches show the value as is.</summary>
    public static string State(string key, string value)
    {
        if (key == "u1tco_prime_flow" && double.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var flow) && flow == 0) return Off;
        if (!Known.TryGetValue(key, out var entry) || !entry.IsBool) return value;
        string v = value.Trim();
        if (v is "0" or "" || v.Equals("false", StringComparison.OrdinalIgnoreCase)) return Off;
        if (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase)) return On;
        return double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? (n == 0 ? Off : On) : value;
    }

    public static string Names(IEnumerable<string> keys) => string.Join(TcoText.Get(", "), keys.Select(Name));
}
