using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;

namespace SlicerNet.Core.Config;

/// <summary>Error and warning codes of the configuration system.</summary>
public static class ConfigCodes
{
    public const string Parse = "E-CFG-PARSE";
    public const string PresetJson = "E-PRS-JSON";
    public const string PresetParent = "E-PRS-PARENT";
    public const string PresetCycle = "E-PRS-CYCLE";
    public const string PresetDuplicateName = "E-PRS-DUPNAME";
    public const string PresetType = "E-PRS-TYPE";
    public const string PresetDepth = "E-PRS-DEPTH";
    public const string CombineFilaments = "E-CMB-FILAMENTS";
    public const string CombineIncompatible = "E-CMB-INCOMPAT";
    public const string CombineOverride = "E-CMB-OVERRIDE";

    /// <summary>A requested preset is not found, unavailable or not instantiable.</summary>
    public const string CombinePreset = "E-CMB-PRESET";

    /// <summary>Strict mode, key name violating the key-name rule. The message text is the interop literal "Unknown option: k".</summary>
    public const string UnknownOption = "E-CFG-UNKNOWN-OPTION";

    /// <summary>Strict mode, write to u1tco_machine_calibration.</summary>
    public const string NotWritable = "E-CFG-NOT-WRITABLE";

    /// <summary>Reading a configuration from G-code: no known producer line in the file.</summary>
    public const string GcodeHeader = "E-CFG-GCODE-HEADER";

    /// <summary>Reading a configuration from G-code: the CONFIG_BLOCK start or end line is missing.</summary>
    public const string GcodeBlock = "E-CFG-GCODE-BLOCK";

    /// <summary>Reading a configuration from G-code: fewer than 80 known keys in the block.</summary>
    public const string GcodeFewKeys = "E-CFG-GCODE-FEW-KEYS";

    public const string Assumed = "W-CFG-ASSUMED";
    public const string Unparsed = "W-CFG-UNPARSED";

    /// <summary>
    /// Information only: the project settings file's `project_schema_version` and its written value (a meta field).
    /// Neither a warning nor an error, whatever the value.
    /// </summary>
    public const string ProjectSchemaVersion = "I-CFG-PROJECT-SCHEMA";

    /// <summary>
    /// Information only: an element of a cooling key that does not parse belongs to a filament this job does not use. The element is
    /// kept as written; it does not
    /// make the task unsupported. Never in warnings.json (the W-CFG-UNPARSED of the document read stays).
    /// </summary>
    public const string UnusedInvalid = "I-CFG-UNUSED-INVALID";

    /// <summary>Warning codes registered for P8 (emitting stage P1).</summary>
    public static IReadOnlyList<string> WarningCodes { get; } = [Assumed, Unparsed];

    /// <summary>Information codes (not warnings, not errors; never in warnings.json).</summary>
    public static IReadOnlyList<string> InfoCodes { get; } = [ProjectSchemaVersion, UnusedInvalid];

    public static bool IsError(string code) => code.StartsWith("E-", StringComparison.Ordinal);
}

/// <summary>
/// One diagnostic record: code, clause, key, scope (source level), slot (-1 for the whole value),
/// and a deterministic detail text built only from input-derived data.
/// </summary>
public sealed record ConfigDiagnostic(string Code, string Clause, string Key, string Scope, int Slot, string Detail)
{
    public bool IsError => ConfigCodes.IsError(Code);

    /// <summary>The value text of the record (part of the warnings.json `detail`): for W-CFG-ASSUMED the adopted value text, for
    /// W-CFG-UNPARSED the raw value text kept; null when none.</summary>
    public string? Value { get; init; }

    /// <summary>
    /// The warnings.json message of a W-CFG-ASSUMED / W-CFG-UNPARSED record (and of an E-CFG-PARSE record from the same site): a
    /// message table variant whose detail
    /// sentence is <see cref="Detail"/>. Null for records not built by <see cref="Of"/>.
    /// </summary>
    public Messages.MessageText? Message { get; init; }

    /// <summary>
    /// A record from a message table variant: the code is the part of <paramref name="messageId"/> before the dot, <see
    /// cref="Detail"/> the variant's detail
    /// sentence filled with <paramref name="detail"/>. A credential key's record takes the <c>redacted</c> variant and a redacted value.
    /// </summary>
    public static ConfigDiagnostic Of(string messageId, string clause, string key, string scope, int slot, string? value, params Messages.MessageArg[] detail)
    {
        ArgumentNullException.ThrowIfNull(messageId);
        ArgumentNullException.ThrowIfNull(key);
        string code = messageId[..messageId.IndexOf('.', StringComparison.Ordinal)];
        if (ConfigBlockExclusion.IsCredential(key))
        {
            messageId = code switch
            {
                ConfigCodes.Assumed => "W-CFG-ASSUMED.redacted",
                ConfigCodes.Unparsed => "W-CFG-UNPARSED.redacted",
                ConfigCodes.Parse => "E-CFG-PARSE.redacted",
                ConfigCodes.PresetJson => "E-PRS-JSON.redacted",
                ConfigCodes.UnusedInvalid => "I-CFG-UNUSED-INVALID.redacted",
                _ => throw new InvalidOperationException("internal error: " + code + " has no redacted message variant (S-MSG-001)"),
            };
            detail = [];
            value = ConfigBlockExclusion.RedactValue(key, value);
        }

        Messages.MessageArg[] args =
        [
            ("key", key.Length > 0 ? key : "-"),
            ("scope", scope),
            ("slot", slot >= 0 ? slot.ToString(System.Globalization.CultureInfo.InvariantCulture) : null),
            .. detail,
            ("value", value),
        ];
        return new ConfigDiagnostic(code, clause, key, scope, slot, Messages.MessageTable.DetailText(messageId, args))
        {
            Value = value,
            Message = Messages.MessageTable.Text(messageId, args),
        };
    }

    public override string ToString() =>
        Code + " [" + Clause + "] " + (Key.Length > 0 ? Key : "-") + " @" + Scope
        + (Slot >= 0 ? "#" + Slot.ToString(System.Globalization.CultureInfo.InvariantCulture) : string.Empty)
        + ": " + Detail;
}

/// <summary>Collects diagnostics; <see cref="Sorted"/> gives the deterministic order (code, scope, key, slot, detail).</summary>
public sealed class ConfigDiagnostics
{
    private readonly List<ConfigDiagnostic> items = [];

    public int Count => items.Count;

    public bool HasErrors
    {
        get
        {
            foreach (ConfigDiagnostic d in items)
            {
                if (d.IsError)
                {
                    return true;
                }
            }

            return false;
        }
    }

    public void Add(string code, string clause, string key, string scope, int slot, string detail) =>
        Add(new ConfigDiagnostic(code, clause, key, scope, slot, detail));

    public void Add(string code, string clause, string key, string scope, int slot, string detail, string? value) =>
        Add(new ConfigDiagnostic(code, clause, key, scope, slot, detail) { Value = value });

    public ConfigDiagnostic AddMessage(string messageId, string clause, string key, string scope, int slot, string? value, params Messages.MessageArg[] detail)
    {
        ConfigDiagnostic d = ConfigDiagnostic.Of(messageId, clause, key, scope, slot, value, detail);
        Add(d);
        return d;
    }

    /// <summary>Adds a record; a credential key's detail and value are redacted here, the only entry.</summary>
    public void Add(ConfigDiagnostic diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        items.Add(ConfigBlockExclusion.IsCredential(diagnostic.Key)
            ? diagnostic with { Detail = ConfigBlockExclusion.RedactedText, Value = ConfigBlockExclusion.RedactValue(diagnostic.Key, diagnostic.Value) }
            : diagnostic);
    }

    public void AddRange(IEnumerable<ConfigDiagnostic> diagnostics)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        foreach (ConfigDiagnostic d in diagnostics)
        {
            Add(d);
        }
    }

    /// <summary>Records in insertion order (processing order).</summary>
    public IReadOnlyList<ConfigDiagnostic> InOrder => items;

    public ConfigDiagnostic[] Sorted()
    {
        ConfigDiagnostic[] copy = items.ToArray();
        StableSort.Sort(copy, Comparer.Instance);
        return copy;
    }

    private sealed class Comparer : IComparer<ConfigDiagnostic>
    {
        public static readonly Comparer Instance = new();

        public int Compare(ConfigDiagnostic? x, ConfigDiagnostic? y)
        {
            ArgumentNullException.ThrowIfNull(x);
            ArgumentNullException.ThrowIfNull(y);
            int c = string.CompareOrdinal(x.Code, y.Code);
            if (c == 0)
            {
                c = string.CompareOrdinal(x.Scope, y.Scope);
            }

            if (c == 0)
            {
                c = string.CompareOrdinal(x.Key, y.Key);
            }

            if (c == 0)
            {
                c = x.Slot.CompareTo(y.Slot);
            }

            if (c == 0)
            {
                c = string.CompareOrdinal(x.Detail, y.Detail);
            }

            return c;
        }
    }
}
