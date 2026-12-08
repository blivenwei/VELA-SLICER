using System.Text.Json.Serialization;
namespace Vela.Contracts;

/// <summary>Catalog preset. Printers also carry filament slot data: nozzle count, slot maximum, default slots (machine defaults
/// topped up to the nozzle count), compatible filament names and default process. Filaments carry their filament_vendor
/// (FilamentVendor) and pressure_advance line (PressureAdvance, comma-separated per variant); both null from an older engine.</summary>
public sealed record PresetEntry(string Name, string[] CompatiblePrinters, string? PrinterModel = null,
    string? PrinterVariant = null, string? LayerHeight = null, string? FilamentType = null,
    int? NozzleCount = null, int? MaxFilaments = null, string[]? DefaultFilaments = null, string[]? CompatibleFilaments = null,
    string? DefaultProcess = null, string? FilamentVendor = null, string? PressureAdvance = null)
{
    public bool CompatibleWith(string printer) => CompatiblePrinters is not { Length: > 0 } list || list.Contains(printer);
}
public sealed record PresetCatalog(int SchemaVersion, string Vendor, PresetEntry[] Printers,
    PresetEntry[] Processes, PresetEntry[] Filaments);
public sealed record PresetSelection(string Vendor, string Printer, string Process, string[] Filaments,
    int[] FilamentMaps, int[] FilamentVolumeMaps, bool ProcessFollowsNozzle = true,
    bool NozzleFilamentEnabled = true, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, string>? PrinterOverrides = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, string>? ProcessOverrides = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, string>? ProjectOverrides = null,
    // Transient (one selection, never stored or replayed): per new filament slot, its previous 0-based slot or -1 (new).
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int[]? FilamentSlotOrigins = null,
    // User process presets folder (process/<name>.json): Process may then name a user preset.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UserPresetDirectory = null,
    // The U1-TCO switch values a new scene takes (this computer's defaults); a scene that already carries the switches keeps its
    // own values. Older engines ignore the field.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, string>? SwitchDefaults = null);
/// <summary>A user preset: Values are the keys that differ from Inherits. Inherits is empty for a standalone (detached) preset,
/// e.g. a created printer and its cloned process / filament presets.</summary>
public sealed record UserPresetEntry(string Name, string Inherits, string File, string[] CompatiblePrinters, Dictionary<string, string> Values);
public sealed record UserPresetRejection(string File, string Message);
public sealed record UserPresetList(int SchemaVersion, UserPresetEntry[] Processes, UserPresetRejection[] Rejected,
    UserPresetEntry[]? Printers = null, UserPresetEntry[]? Filaments = null);
/// <summary>Create Printer/Nozzle: the new printer's name, the system printer it is based on, the printer keys set on it
/// (printable_area, printable_height, printer_model, printer_variant, nozzle_diameter, ...), and the system process / filament
/// presets cloned for it.</summary>
public sealed record CreatePrinterRequest(string Vendor, string Name, string BasePrinter, IReadOnlyDictionary<string, string> PrinterKeys,
    IReadOnlyList<string> Processes, IReadOnlyList<string> Filaments, bool Overwrite);
