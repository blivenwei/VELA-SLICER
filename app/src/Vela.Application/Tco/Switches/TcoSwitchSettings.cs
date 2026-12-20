using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vela.Application.Tco.Switches;

/// <summary>User side of the switches: overrides, manual factory-table choice and manually entered machine facts.</summary>
public sealed record TcoSwitchSettings
{
    public ImmutableDictionary<string, string> Overrides { get; init; } = ImmutableDictionary<string, string>.Empty;
    public TcoFactoryTableChoice TableChoice { get; init; } = TcoFactoryTableChoice.Automatic;
    public TcoFirmwareFamily FirmwareFamily { get; init; } = TcoFirmwareFamily.Unknown;
    public string? FirmwareVersion { get; init; }
    /// <summary>True: every head has its own hotend; false: at least one does not; null: unknown.</summary>
    public bool? IndependentHotends { get; init; }

    public static TcoSwitchSettings Empty { get; } = new();

    public TcoMachineCapabilities ToCapabilities(TcoToolchangeSpeeds? speeds = null)
        => new(FirmwareFamily, FirmwareVersion, IndependentHotends is { } all ? [all] : null, speeds);

    public TcoSwitchSettings WithOverride(string key, string? value)
        => this with { Overrides = value is null ? Overrides.Remove(key) : Overrides.SetItem(key, value) };
}

/// <summary>Persists <see cref="TcoSwitchSettings"/> as JSON (tco-switches.json). A missing or unreadable file gives the empty
/// settings: every switch at its internal default.</summary>
public sealed class TcoSwitchSettingsStore(string path)
{
    public const string FileName = "tco-switches.json";
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    public string Path { get; } = path;

    public TcoSwitchSettings Load()
    {
        try
        {
            if (!File.Exists(Path)) return TcoSwitchSettings.Empty;
            var dto = JsonSerializer.Deserialize<Dto>(File.ReadAllText(Path, new UTF8Encoding(false, true)), Options);
            if (dto is null) return TcoSwitchSettings.Empty;
            // A removed switch (TcoSwitchMatrix.RetiredSwitches) from an older file is dropped here, so the next save no longer writes it.
            var overrides = (dto.Overrides ?? new Dictionary<string, string>())
                .Where(p => p.Key.StartsWith("u1tco_", StringComparison.Ordinal) && p.Value is not null && !TcoSwitchMatrix.IsRetired(p.Key))
                .ToImmutableDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
            return new()
            {
                Overrides = overrides,
                TableChoice = Enum.IsDefined(dto.TableChoice) ? dto.TableChoice : TcoFactoryTableChoice.Automatic,
                FirmwareFamily = Enum.IsDefined(dto.FirmwareFamily) ? dto.FirmwareFamily : TcoFirmwareFamily.Unknown,
                FirmwareVersion = dto.FirmwareVersion,
                IndependentHotends = dto.IndependentHotends,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or DecoderFallbackException or NotSupportedException)
        { return TcoSwitchSettings.Empty; }
    }

    public void Save(TcoSwitchSettings settings)
    {
        var directory = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var dto = new Dto(new SortedDictionary<string, string>(settings.Overrides, StringComparer.Ordinal), settings.TableChoice,
            settings.FirmwareFamily, settings.FirmwareVersion, settings.IndependentHotends);
        var temporary = Path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(dto, Options), new UTF8Encoding(false));
        File.Move(temporary, Path, overwrite: true);
    }

    private sealed record Dto(IDictionary<string, string>? Overrides, TcoFactoryTableChoice TableChoice, TcoFirmwareFamily FirmwareFamily,
        string? FirmwareVersion, bool? IndependentHotends);
}
