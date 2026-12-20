using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;

namespace Vela.Application.Tco.Switches;

public enum TcoGateStatus { Allowed, Unknown, Forbidden }

public enum TcoSwitchSource { Default, User, Gate }

/// <summary>Why a gate is not open, as a code the Desktop turns into an actionable sentence in the UI language.
/// <see cref="NotImplemented"/>: the native engine reports the switch but it does not change the print file yet.
/// <see cref="NotU1"/>: the selected printer preset is not a Snapmaker U1.
/// <see cref="Shelved"/>: the switch is put away; only debug mode shows and applies it.</summary>
public enum TcoGateIssue { FirmwareUnknown, FirmwareVersionUnknown, FirmwareTooOld, HotendShared, HotendUnknown, NotImplemented, NotReleased, NotU1, Shelved }

public enum TcoSwitchNoteKind { None, OverrideBlocked, OverrideInvalid, UnknownClass }

public sealed record TcoGateCheck(TcoGateStatus Status, string? Reason = null, ImmutableArray<TcoGateIssue> Issues = default)
{
    public static TcoGateCheck Allowed { get; } = new(TcoGateStatus.Allowed);
    public ImmutableArray<TcoGateIssue> IssueList => Issues.IsDefault ? [] : Issues;
}

public sealed record TcoGateRule(string Id, Func<TcoSwitchInfo, bool> AppliesTo, Func<TcoMachineCapabilities, TcoGateCheck> Check);

public sealed record TcoSwitchState(
    TcoSwitchInfo Info,
    string EffectiveValue,
    TcoSwitchSource Source,
    TcoGateStatus Gate,
    string? GateReason,
    string? UserOverride,
    string? Note,
    bool KnownToThisBuild,
    ImmutableArray<TcoGateIssue> GateIssues = default,
    TcoSwitchNoteKind NoteKind = TcoSwitchNoteKind.None)
{
    public string Description => TcoSwitchCatalog.DescriptionOf(Info.Key);
    public bool IsOn => Info.IsBool ? EffectiveValue == "1" : EffectiveValue != Info.Default;
}

public sealed record TcoSwitchMatrixResult(ImmutableArray<TcoSwitchState> Switches)
{
    public TcoSwitchState? Find(string key) => Switches.FirstOrDefault(s => s.Info.Key == key);

    /// <summary>Flat JSON object of strings for TcoSliceRequest.ConfigurationOverridesJson. Every switch the native
    /// list reports is written explicitly, so the slice never inherits a value from an earlier configuration.</summary>
    public string ToConfigurationOverridesJson()
    {
        var values = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var state in Switches) values[state.Info.Key] = state.EffectiveValue;
        return JsonSerializer.Serialize(values);
    }
}

/// <summary>Switch matrix. A-class bools default on only when their firmware gate allows; B, C and unknown classes default off;
/// a valid user override wins unless a gate forbids the switch (then it stays off and the reason is shown);
/// u1tco_lane_tower needs an independent hotend on every head.</summary>
public static class TcoSwitchMatrix
{
    /// <summary>Firmware version the factory tables and the known macros were derived from (calibration_v0*.json).</summary>
    public static Version MinimumFirmwareVersion { get; } = new(2, 0, 0);

    /// <summary>Switches the native list reports that do not change the G-code yet (u1tco_hidden_prime only feeds shadow
    /// statistics). Shown disabled and always sliced off; a stored override is kept.</summary>
    public static ImmutableHashSet<string> NotImplementedSwitches { get; } = ImmutableHashSet.Create(StringComparer.Ordinal, "u1tco_hidden_prime");

    public static bool IsNotImplemented(string key) => NotImplementedSwitches.Contains(key);

    /// <summary>Switches the engine implements but the product does not release (tower-less head changes leave blobs or over-extrude;
    /// smart nozzle heating, prime tower purge speed, first purge line speed and slower last lines before parking were dropped; the lane
    /// tower is paused, owner 2026-12-11: its description did not match what it did and the tower saved nothing; tower only on
    /// filament-change layers, owner 2026-12-12: "No sparse layers" gives the same tower, keep only that one).
    /// Hidden from the panel and always sliced off, also in debug mode (the native default for the numeric ones); a stored override is
    /// kept but never sent.</summary>
    public static ImmutableHashSet<string> NotReleasedSwitches { get; } = ImmutableHashSet.Create(StringComparer.Ordinal,
        "u1tco_dock_prime", "u1tco_heater_planner", "u1tco_prime_flow", "u1tco_prime_first_speed", "u1tco_unload_flow_cap", "u1tco_lane_tower",
        "u1tco_tower_change_layers_only");

    public static bool IsNotReleased(string key) => NotReleasedSwitches.Contains(key);

    /// <summary>Switches put away but kept to come back. Empty since 12-12 (tower only on filament-change layers was here from 12-11 until it
    /// moved to <see cref="NotReleasedSwitches"/>); the mechanism stays for the next one. Outside debug mode the row is hidden and the slice
    /// always sends the switch off; a stored override is kept. In debug mode the switch works as before (its other gates still apply).</summary>
    public static ImmutableHashSet<string> ShelvedSwitches { get; } = ImmutableHashSet<string>.Empty.WithComparer(StringComparer.Ordinal);

    public static bool IsShelved(string key) => ShelvedSwitches.Contains(key);

    /// <summary>Trial switches: original behaviour by default, shown in every mode on the process page with "(experimental)" in the
    /// name; unlike a shelved switch not gated: the value the project carries decides the slice.</summary>
    public static ImmutableHashSet<string> TrialSwitches { get; } = ImmutableHashSet.Create(StringComparer.Ordinal,
        "u1tco_skip_tower_ironing");

    public static bool IsTrial(string key) => TrialSwitches.Contains(key);

    /// <summary>Debug-only trial switch (tower wall with one filament for the whole tower): off by default, the row shows only in debug
    /// mode and is marked "(experimental)"; unlike a shelved switch not gated: the value the project carries decides the slice in either
    /// mode.</summary>
    public static ImmutableHashSet<string> DebugOnlySwitches { get; } = ImmutableHashSet.Create(StringComparer.Ordinal,
        "u1tco_tower_unified_wall_filament");

    public static bool IsDebugOnly(string key) => DebugOnlySwitches.Contains(key);

    /// <summary>Switches removed (owner 2026-12-18): wide tower lines with a fast purge start (now always on, D-TCO-038 section 8), and with
    /// their feature shorter retraction at head change, first tower layer filled inside the wall, top surface line reorder. The engine no longer lists them and ignores old values; old projects and an old
    /// tco-switches.json may still hold them: they are not read, not sent and not written back.</summary>
    public static ImmutableHashSet<string> RetiredSwitches { get; } = ImmutableHashSet.Create(StringComparer.Ordinal,
        "u1tco_tower_wide_fast_purge", "u1tco_short_toolchange_retract", "u1tco_tower_first_layer_fill", "u1tco_top_infill_reorder");

    public static bool IsRetired(string key) => RetiredSwitches.Contains(key);

    public static TcoGateCheck ShelvedGate { get; } = new(TcoGateStatus.Forbidden,
        "Put away (owner 2026-11-22): only debug mode shows and applies this option.", [TcoGateIssue.Shelved]);

    /// <summary>Hidden from the settings panel: not released, shelved while debug mode is off, or made for the U1 while the selected
    /// printer is known not to be one (<see cref="U1SpecificSwitches"/>). The project keeps its value.</summary>
    public static bool IsHidden(TcoSwitchState state)
        => IsNotReleased(state.Info.Key) || (!state.GateIssues.IsDefaultOrEmpty
            && (state.GateIssues.Contains(TcoGateIssue.Shelved) || state.GateIssues.Contains(TcoGateIssue.NotU1)));

    /// <summary>Same as <see cref="IsHidden(TcoSwitchState)"/>, and a debug-only switch (<see cref="DebugOnlySwitches"/>) is hidden while
    /// debug mode is off.</summary>
    public static bool IsHidden(TcoSwitchState state, bool debugMode) => IsHidden(state) || (!debugMode && IsDebugOnly(state.Info.Key));


    public static bool IsLockedOff(string key) => IsNotImplemented(key) || IsNotReleased(key);

    public static ImmutableHashSet<string> U1OnlySwitches { get; } = ImmutableHashSet.Create(StringComparer.Ordinal,
        "u1tco_time_model", "u1tco_progress_markers");

    /// <summary>Switches whose engine code relies on the U1 itself (head shape, start macro, firmware messages, time table, four
    /// independent heads, filament presets). A printer preset known not to be a U1 forbids them (<see cref="U1MachineGate"/>): the row
    /// is hidden (<see cref="IsHidden"/>) and the slice sends them off; the project keeps its value. An unknown printer leaves them as
    /// before. Generic tower geometry switches and tree support stay on every printer; the skip-scrub switch is listed because its
    /// oozing risk was only judged on the U1. Not released switches are off everywhere and are not listed.</summary>
    public static ImmutableHashSet<string> U1SpecificSwitches { get; } = ImmutableHashSet.Create(StringComparer.Ordinal,
        "u1tco_time_model", "u1tco_progress_markers", "u1tco_adaptive_mesh", "u1tco_prime_by_material", "u1tco_tower_change_layers_only",
        "u1tco_skip_tower_ironing", "u1tco_lane_tower", "u1tco_hidden_prime");

    public static bool IsU1Specific(string key) => U1SpecificSwitches.Contains(key);

    public static ImmutableArray<TcoGateRule> Gates { get; } =
    [
        new("not_implemented", s => IsNotImplemented(s.Key), _ => new(TcoGateStatus.Forbidden,
            "Not implemented yet: the slicing engine does not change the print file with this option.", [TcoGateIssue.NotImplemented])),
        new("not_released", s => IsNotReleased(s.Key), _ => new(TcoGateStatus.Forbidden,
            "Not released: tower-less head changes are not part of this product (D-TWL-003).", [TcoGateIssue.NotReleased])),
        // S7 picks the corner algorithm by firmware family, S8 needs the firmware to echo M118, S9 rewrites the start macro's
        // BED_MESH_CALIBRATE: all need a recognised firmware.
        new("firmware", s => (s.RiskClass == TcoRiskClass.A && !U1OnlySwitches.Contains(s.Key)) || s.Key == "u1tco_adaptive_mesh", FirmwareGate),
        new("u1_machine", s => IsU1Specific(s.Key), U1MachineGate),
        new("independent_hotends", s => s.Key == "u1tco_lane_tower", IndependentHotendGate),
    ];

    /// <param name="debugMode">App debug mode: shelved switches (<see cref="ShelvedSwitches"/>) are shown and applied only then.</param>
    public static TcoSwitchMatrixResult Evaluate(TcoSwitchCatalog catalog, TcoMachineCapabilities? machine,
        IReadOnlyDictionary<string, string>? userOverrides, bool debugMode = false)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        machine ??= TcoMachineCapabilities.Unknown;
        userOverrides ??= ImmutableDictionary<string, string>.Empty;
        var states = ImmutableArray.CreateBuilder<TcoSwitchState>(catalog.Switches.Length);
        foreach (var info in catalog.Switches)
        {
            var gate = !debugMode && IsShelved(info.Key) ? ShelvedGate : CheckGates(info, machine);
            string off = OffValue(info);
            string internalDefault = info.RiskClass == TcoRiskClass.A && info.IsBool && gate.Status == TcoGateStatus.Allowed ? "1" : off;
            string? rawOverride = userOverrides.TryGetValue(info.Key, out var raw) ? raw : null;
            string? normalized = rawOverride is null ? null : Normalize(info, rawOverride);
            string value; TcoSwitchSource source; string? note = null; var kind = TcoSwitchNoteKind.None;
            if (gate.Status == TcoGateStatus.Forbidden)
            {
                value = off; source = TcoSwitchSource.Gate;
                if (normalized is not null && normalized != off) { note = "User setting not applied: " + gate.Reason; kind = TcoSwitchNoteKind.OverrideBlocked; }
            }
            else if (normalized is not null) { value = normalized; source = TcoSwitchSource.User; }
            else
            {
                value = internalDefault; source = TcoSwitchSource.Default;
                if (rawOverride is not null) { note = "User setting \"" + rawOverride + "\" is not a valid " + info.Type + " value and was ignored."; kind = TcoSwitchNoteKind.OverrideInvalid; }
            }
            if (info.RiskClass == TcoRiskClass.Unknown && note is null && source == TcoSwitchSource.Default)
            { note = "Unknown category (newer SDK); off by default."; kind = TcoSwitchNoteKind.UnknownClass; }
            states.Add(new(info, value, source, gate.Status, gate.Reason, rawOverride, note,
                TcoSwitchCatalog.Descriptions.ContainsKey(info.Key), gate.IssueList, kind));
        }
        return new(states.MoveToImmutable());
    }

    public static TcoGateCheck CheckGates(TcoSwitchInfo info, TcoMachineCapabilities machine)
    {
        var status = TcoGateStatus.Allowed; var reasons = new List<string>(); var issues = ImmutableArray.CreateBuilder<TcoGateIssue>();
        foreach (var rule in Gates)
        {
            if (!rule.AppliesTo(info)) continue;
            var check = rule.Check(machine);
            if (check.Status == TcoGateStatus.Allowed) continue;
            if (check.Status > status) status = check.Status;
            if (check.Reason is not null) reasons.Add(check.Reason);
            issues.AddRange(check.IssueList);
        }
        return status == TcoGateStatus.Allowed ? TcoGateCheck.Allowed : new(status, string.Join("; ", reasons), issues.ToImmutable());
    }

    public static TcoGateCheck FirmwareGate(TcoMachineCapabilities machine)
    {
        if (!machine.FirmwareKnown) return new(TcoGateStatus.Unknown, "Firmware family unknown.", [TcoGateIssue.FirmwareUnknown]);
        if (!TryParseVersion(machine.FirmwareVersion, out var version)) return new(TcoGateStatus.Unknown, "Firmware version unknown.", [TcoGateIssue.FirmwareVersionUnknown]);
        if (version < MinimumFirmwareVersion)
            return new(TcoGateStatus.Forbidden, $"Firmware {machine.FirmwareVersion} is older than {MinimumFirmwareVersion.ToString(3)} (factory tables and macros assume 2.0.0).",
                [TcoGateIssue.FirmwareTooOld]);
        return TcoGateCheck.Allowed;
    }

    /// <summary>A printer preset known not to be a U1 keeps the switch off; a U1 or an unknown preset allows it. The project always
    /// carries an explicit value, so a non-U1 printer forbids it instead of only defaulting it off. Applies to
    /// <see cref="U1SpecificSwitches"/>.</summary>
    public static TcoGateCheck U1MachineGate(TcoMachineCapabilities machine) => machine.IsU1 == false
        ? new(TcoGateStatus.Forbidden, "The selected printer is not a Snapmaker U1.", [TcoGateIssue.NotU1])
        : TcoGateCheck.Allowed;

    /// <summary>The value a new project takes on this computer: the stored user default when valid; otherwise the engine's
    /// new-project default (purge by material and exact purge on), else on for A-class bools and the off value for the rest. Not
    /// implemented and not released switches are always the off value. Gates are applied by the slice, not here.
    /// <paramref name="openedProject"/>: the value filled into an opened project file that lacks the switch; it ignores the
    /// new-project default, so an older project slices as before on the same computer.</summary>
    public static string LocalDefault(TcoSwitchInfo info, string? storedDefault, bool openedProject = false)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (IsLockedOff(info.Key)) return OffValue(info);
        if (storedDefault is not null && Normalize(info, storedDefault) is { } value) return value;
        if (!openedProject && info.NewProjectDefault is { } projectDefault && Normalize(info, projectDefault) is { } fresh) return fresh;
        return info.RiskClass == TcoRiskClass.A && info.IsBool ? "1" : OffValue(info);
    }

    public static TcoGateCheck IndependentHotendGate(TcoMachineCapabilities machine) => machine.AllHeadsHaveIndependentHotends switch
    {
        true => TcoGateCheck.Allowed,
        false => new(TcoGateStatus.Forbidden, "The lane tower needs an independent hotend on every head; this machine has a head without one.", [TcoGateIssue.HotendShared]),
        null => new(TcoGateStatus.Forbidden, "Unknown whether every head has an independent hotend; the lane tower is unavailable.", [TcoGateIssue.HotendUnknown]),
    };

    public static string OffValue(TcoSwitchInfo info) => info.IsBool ? "0" : info.Default;

    public static string? Normalize(TcoSwitchInfo info, string value)
    {
        var text = value.Trim();
        if (info.IsBool)
            return text switch { "1" or "true" or "True" => "1", "0" or "false" or "False" => "0", _ => null };
        if (info.IsFloat)
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) && number >= 0
                ? number.ToString("R", CultureInfo.InvariantCulture) : null;
        return text.Length is > 0 and <= 64 && !text.Contains(';') && !text.Contains('=') && !text.Contains('\n') ? text : null;
    }

    private static bool TryParseVersion(string? text, out Version version)
    {
        version = new();
        if (string.IsNullOrWhiteSpace(text)) return false;
        // Firmware versions look like "2.0.0", "v2.0.0.205" or "2.0.0-paxx"; compare the leading numeric parts.
        var span = text.Trim().TrimStart('v', 'V');
        int end = 0;
        while (end < span.Length && (char.IsAsciiDigit(span[end]) || span[end] == '.')) end++;
        var parts = span[..end].Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;
        var numbers = new int[3];
        for (int i = 0; i < Math.Min(3, parts.Length); i++)
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i])) return false;
        version = new(numbers[0], numbers[1], numbers[2]);
        return true;
    }
}
