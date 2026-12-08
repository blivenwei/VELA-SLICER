using System.Collections.ObjectModel;
using System.Text.Json.Serialization;

namespace Vela.Contracts.TcoHeaderCandidate;

public enum TcoHeaderAssessment
{
    Missing, Invalid, UnsupportedVersion, Pending, FinalIncomplete,
    FinalInconsistent, FinalClaimedPass, FinalClaimedFail
}

public sealed record TcoHeaderTower(double X, double Y, double Width, double Depth, double BrimWidth);
public sealed record TcoHeaderValidation(bool Pass, long FailureCount, long WarningCount, IReadOnlyList<string> FailedRules)
{
    public long ValidatorVersion { get; init; }
    public string RulesVersion { get; init; } = string.Empty;
}

// The public object neither borrows caller JSON nor exposes mutable wire collections.
public sealed class TcoOwnedHeader
{
    private readonly byte[] json;
    public string Schema { get; }
    public string State { get; }
    public string? Software { get; }
    public long? AbiVersion { get; }
    public string? Firmware { get; }
    public IReadOnlyDictionary<string, string>? Switches { get; }
    public bool TowerPresent { get; }
    public TcoHeaderTower? Tower { get; }
    public long? Markers { get; }
    public TcoHeaderValidation? Validation { get; }
    public TcoHeaderAssessment Assessment { get; }
    public byte[] CopyJsonUtf8() => (byte[])json.Clone();
    internal TcoOwnedHeader(TcoHeaderWire w, bool towerPresent, byte[] ownedJson)
    {
        json = ownedJson; Schema = w.Schema; State = w.State; Software = w.Software;
        AbiVersion = w.AbiVersion; Firmware = w.Firmware; TowerPresent = towerPresent;
        Switches = w.Switches is null ? null : new ReadOnlyDictionary<string,string>(new Dictionary<string,string>(w.Switches, StringComparer.Ordinal));
        Tower = w.Tower is null ? null : new(w.Tower.X, w.Tower.Y, w.Tower.Width, w.Tower.Depth, w.Tower.BrimWidth);
        Markers = w.Markers;
        Validation = w.Validation is null ? null : new(w.Validation.Pass, w.Validation.FailureCount, w.Validation.WarningCount, Array.AsReadOnly(w.Validation.FailedRules.ToArray()))
        { ValidatorVersion = w.Validation.ValidatorVersion, RulesVersion = w.Validation.RulesVersion };
        Assessment = State == "pending" ? TcoHeaderAssessment.Pending
          : AbiVersion is not null and not 1 ? TcoHeaderAssessment.UnsupportedVersion
          : Software is null || AbiVersion is null || Firmware is null || Switches is null || !TowerPresent || Markers is null || Validation is null ? TcoHeaderAssessment.FinalIncomplete
          : Validation.Pass && (Validation.FailureCount != 0 || Validation.FailedRules.Count != 0) ? TcoHeaderAssessment.FinalInconsistent
          : Validation.Pass ? TcoHeaderAssessment.FinalClaimedPass : TcoHeaderAssessment.FinalClaimedFail;
    }
}

public sealed record TcoHeaderFileObservation(string ObservedPath, string FinalBytesSha256, long FinalByteLength,
    TcoHeaderAssessment Assessment, TcoOwnedHeader? Header, long? HeaderByteOffset, int? HeaderLineNumber,
    string? Diagnostic);

internal sealed record TcoHeaderWire
{
    [JsonPropertyName("schema")] public required string Schema { get; init; }
    [JsonPropertyName("state")] public required string State { get; init; }
    [JsonPropertyName("software")] public string? Software { get; init; }
    [JsonPropertyName("abi_version")] public long? AbiVersion { get; init; }
    [JsonPropertyName("firmware")] public string? Firmware { get; init; }
    [JsonPropertyName("switches")] public Dictionary<string,string>? Switches { get; init; }
    [JsonPropertyName("tower")] public TcoHeaderTowerWire? Tower { get; init; }
    [JsonPropertyName("markers")] public long? Markers { get; init; }
    [JsonPropertyName("validation")] public TcoHeaderValidationWire? Validation { get; init; }
}
internal sealed record TcoHeaderTowerWire
{
    [JsonPropertyName("x")] public double X { get; init; }
    [JsonPropertyName("y")] public double Y { get; init; }
    [JsonPropertyName("width")] public double Width { get; init; }
    [JsonPropertyName("depth")] public double Depth { get; init; }
    [JsonPropertyName("brim_width")] public double BrimWidth { get; init; }
}
internal sealed record TcoHeaderValidationWire
{
    [JsonPropertyName("validator_version")] public required long ValidatorVersion { get; init; }
    [JsonPropertyName("rules_version")] public required string RulesVersion { get; init; }
    [JsonPropertyName("pass")] public bool Pass { get; init; }
    [JsonPropertyName("failure_count")] public long FailureCount { get; init; }
    [JsonPropertyName("warning_count")] public long WarningCount { get; init; }
    [JsonPropertyName("failed_rules")] public required string[] FailedRules { get; init; }
}
