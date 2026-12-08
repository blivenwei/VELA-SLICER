using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Vela.Application.Tco.Switches;

/// <summary>What one printer's configfile said about time: the tool change speeds that pick the factory table and the <c>[printer]</c> motion
/// limits for the U1 time model. <see cref="PrinterKey"/> is the printer address key; <see cref="Name"/> is what the estimate shows.</summary>
public sealed record TcoPrinterParameters(string PrinterKey, string Name, DateTimeOffset ReadAt, TcoToolchangeSpeeds? Speeds, TcoMotionLimits? Motion)
{
    public bool SameValues(TcoPrinterParameters? other)
        => other is not null && other.PrinterKey == PrinterKey && other.Name == Name && other.Speeds == Speeds && other.Motion == Motion;
}

/// <summary>Where the U1 time model's machine values come from: one printer's configfile, or the factory values of the selected table.
/// Written into the slice's calibration so the result names the source it was really computed with.</summary>
public sealed record TcoEstimateSource(string? PrinterName, DateOnly? ReadOn)
{
    public static TcoEstimateSource Factory { get; } = new(null, null);
    public bool FromPrinter => PrinterName is not null;

    private const string Marker = " | motion limits from printer configfile: ";
    private static readonly Regex Pattern = new(@"\| motion limits from printer configfile: (.*), read (\d{4}-\d{2}-\d{2})$", RegexOptions.CultureInvariant);

    internal static string CleanName(string name)
    {
        var text = new string(name.Where(c => !char.IsControl(c) && c != '|').ToArray()).Trim();
        return text.Length == 0 ? "?" : text.Length > 64 ? text[..64] : text;
    }

    internal static string SourceRefSuffix(string name, DateOnly readOn)
        => Marker + CleanName(name) + ", read " + readOn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static TcoEstimateSource Of(byte[]? calibrationUtf8)
    {
        if (calibrationUtf8 is null) return Factory;
        try
        {
            using var document = JsonDocument.Parse(calibrationUtf8);
            if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("firmware", out var firmware)
                && firmware.ValueKind == JsonValueKind.Object && firmware.TryGetProperty("source_ref", out var reference) && reference.ValueKind == JsonValueKind.String
                && Pattern.Match(reference.GetString()!) is { Success: true } m
                && DateOnly.TryParseExact(m.Groups[2].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                return new(m.Groups[1].Value, date);
        }
        catch (JsonException) { }
        return Factory;
    }
}

/// <summary>Applies a printer's motion limits to a factory table: kinematics max_velocity, max_accel, minimum_cruise_ratio and
/// square_corner_velocity are replaced, kinematics.source becomes "config" and firmware.source_ref names the printer and the read date. The
/// engine reads these only into the U1 time model (the firmware limits motion by its own values).</summary>
public static class TcoCalibrationPatch
{
    public static string WithMotion(string tableJson, TcoPrinterParameters printer)
    {
        ArgumentNullException.ThrowIfNull(printer);
        if (printer.Motion is not { } motion) return tableJson;
        var root = JsonNode.Parse(tableJson) as JsonObject ?? throw new JsonException("The factory table is not a JSON object.");
        if (root["kinematics"] is not JsonObject kinematics) return tableJson;   // a table without kinematics: the engine's built-in values
        kinematics["max_velocity"] = motion.MaxVelocityMmS;
        kinematics["max_accel"] = motion.MaxAccelMmS2;
        kinematics["minimum_cruise_ratio"] = motion.MinimumCruiseRatio;
        kinematics["square_corner_velocity"] = motion.SquareCornerVelocityMmS;
        kinematics["source"] = "config";
        if (root["firmware"] is JsonObject firmware)
        {
            var reference = firmware["source_ref"] is JsonValue v && v.TryGetValue<string>(out var text) ? text : "";
            firmware["source_ref"] = reference + TcoEstimateSource.SourceRefSuffix(printer.Name, DateOnly.FromDateTime(printer.ReadAt.ToLocalTime().DateTime));
        }
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }
}

/// <summary>Per-printer cache of the last configfile values (offline the last read values are used), JSON in tco-printer-parameters.json
/// keyed by the printer address key. Unreadable file: empty cache.</summary>
public sealed class TcoPrinterParametersStore(string path)
{
    public const string FileName = "tco-printer-parameters.json";
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    // Every tab's session makes its own store for the same file: one lock per file for the whole process. One app process owns a data
    // root (single-instance lease), so no cross-process lock.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lock> FileLocks = new(StringComparer.OrdinalIgnoreCase);
    private Lock gate => FileLocks.GetOrAdd(System.IO.Path.GetFullPath(Path), _ => new Lock());

    public string Path { get; } = path;

    public TcoPrinterParameters? Load(string printerKey)
    {
        lock (gate) return ReadAll().TryGetValue(printerKey, out var found) ? found : null;
    }

    public void Save(TcoPrinterParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        lock (gate)
        {
            var all = ReadAll().SetItem(parameters.PrinterKey, parameters);
            var directory = System.IO.Path.GetDirectoryName(Path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var dto = new SortedDictionary<string, Entry>(StringComparer.Ordinal);
            foreach (var (key, p) in all) dto[key] = Entry.From(p);
            var temporary = Path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(new FileDto(1, dto), Options), new UTF8Encoding(false));
            File.Move(temporary, Path, overwrite: true);
        }
    }

    private ImmutableDictionary<string, TcoPrinterParameters> ReadAll()
    {
        try
        {
            if (!File.Exists(Path)) return ImmutableDictionary<string, TcoPrinterParameters>.Empty;
            var file = JsonSerializer.Deserialize<FileDto>(File.ReadAllText(Path, new UTF8Encoding(false, true)), Options);
            var builder = ImmutableDictionary.CreateBuilder<string, TcoPrinterParameters>(StringComparer.Ordinal);
            foreach (var (key, entry) in file?.Printers ?? new())
                if (entry?.ToParameters(key) is { } p) builder[key] = p;
            return builder.ToImmutable();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or DecoderFallbackException or NotSupportedException)
        { return ImmutableDictionary<string, TcoPrinterParameters>.Empty; }
    }

    private sealed record FileDto(int Version, SortedDictionary<string, Entry>? Printers);

    private sealed record Entry(string? Name, DateTimeOffset ReadAt, double[]? Speeds, double[]? Motion)
    {
        public static Entry From(TcoPrinterParameters p) => new(p.Name, p.ReadAt,
            p.Speeds is { } s ? [s.FastSpeedMmS, s.GrabSpeedMmS, s.AccelMmS2, s.MaxVelocityMmS] : null,
            p.Motion is { } m ? [m.MaxVelocityMmS, m.MaxAccelMmS2, m.MinimumCruiseRatio, m.SquareCornerVelocityMmS] : null);

        public TcoPrinterParameters? ToParameters(string key)
        {
            static bool Valid(double[]? v) => v is { Length: 4 } && v.All(double.IsFinite);
            var speeds = Valid(Speeds) && Speeds!.All(x => x > 0) ? new TcoToolchangeSpeeds(Speeds![0], Speeds[1], Speeds[2], Speeds[3]) : null;
            var motion = Valid(Motion) && Motion![0] > 0 && Motion[1] > 0 && Motion[2] is >= 0 and < 1 && Motion[3] >= 0
                ? new TcoMotionLimits(Motion[0], Motion[1], Motion[2], Motion[3]) : null;
            return speeds is null && motion is null ? null : new(key, Name is { Length: > 0 } n ? n : key, ReadAt, speeds, motion);
        }
    }
}
