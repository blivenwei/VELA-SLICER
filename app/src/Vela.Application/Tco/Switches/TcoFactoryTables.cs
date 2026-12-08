using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Vela.Contracts;
using Vela.Contracts.Tco;

namespace Vela.Application.Tco.Switches;

/// <summary>Manual choice of factory table; <see cref="Automatic"/> follows contracts/README.md.</summary>
public enum TcoFactoryTableChoice { Automatic, Official, PaxxStock, PaxxBalanced, PaxxAggressive }

/// <summary>One calibration_v*.json shipped with the SDK. Identity is read from the file itself (firmware family, speed tier, toolchange
/// speeds, max_velocity), not from its name.</summary>
public sealed record TcoFactoryTable(string FileName, string Family, string SpeedTier, TcoToolchangeSpeeds Speeds, string Text, string Sha256)
{
    public TcoFactoryTableChoice Kind => (Family, SpeedTier) switch
    {
        ("official", _) => TcoFactoryTableChoice.Official,
        ("paxx", "stock") => TcoFactoryTableChoice.PaxxStock,
        ("paxx", "balanced") => TcoFactoryTableChoice.PaxxBalanced,
        ("paxx", "aggressive") => TcoFactoryTableChoice.PaxxAggressive,
        _ => TcoFactoryTableChoice.Automatic,
    };

    public static KernelResult<TcoFactoryTable> Parse(string fileName, string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("schema", out var schema) || schema.GetString() != "tco.calibration/1")
                return new(ErrorCode.ConfigurationInvalid, null, fileName + " is not tco.calibration/1.");
            if (root.TryGetProperty("materials", out _))
                return new(ErrorCode.ConfigurationInvalid, null, fileName + " must not carry a materials block.");
            if (TcoCalibrationSchema.CheckKnownFields(root) is { IsSuccess: false } unknown)
                return new(unknown.ErrorCode, null, fileName + ": " + unknown.Message);
            var firmware = root.GetProperty("firmware");
            var toolchange = root.GetProperty("toolchange");
            var speeds = new TcoToolchangeSpeeds(toolchange.GetProperty("fast_speed_mm_s").GetDouble(), toolchange.GetProperty("grab_speed_mm_s").GetDouble(),
                toolchange.GetProperty("accel_mm_s2").GetDouble(), root.GetProperty("kinematics").GetProperty("max_velocity").GetDouble());
            string sha = Convert.ToHexStringLower(SHA256.HashData(new UTF8Encoding(false).GetBytes(text)));
            return new(ErrorCode.Success, new(fileName, firmware.GetProperty("family").GetString() ?? "", firmware.GetProperty("speed_tier").GetString() ?? "",
                speeds, text, sha));
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        { return new(ErrorCode.ConfigurationInvalid, null, fileName + ": " + ex.Message); }
    }
}

/// <summary>The factory tables of one SDK, one per firmware family and speed tier: when several versions describe the
/// same tier (calibration_v0.json derived from the firmware, calibration_v1.json measured on a real U1), the highest
/// version wins. <see cref="Default"/> is the official stock table.</summary>
public sealed class TcoFactoryTableSet
{
    public const string DefaultFileName = "calibration_v0.json";

    private TcoFactoryTableSet(ImmutableArray<TcoFactoryTable> tables) => Tables = tables;

    public ImmutableArray<TcoFactoryTable> Tables { get; }
    public TcoFactoryTable? Default => Tables.FirstOrDefault(t => t.Kind == TcoFactoryTableChoice.Official);
    public TcoFactoryTable? Find(TcoFactoryTableChoice kind) => Tables.FirstOrDefault(t => t.Kind == kind);

    public static TcoFactoryTableSet From(IEnumerable<TcoFactoryTable> tables) => new(Newest(tables));

    public static int VersionOf(string fileName)
        => System.Text.RegularExpressions.Regex.Match(fileName, @"^calibration_v(\d+)") is { Success: true } m && int.TryParse(m.Groups[1].Value, out int v) ? v : 0;

    private static ImmutableArray<TcoFactoryTable> Newest(IEnumerable<TcoFactoryTable> tables)
        => [.. tables.GroupBy(t => (t.Family, t.SpeedTier)).Select(g => g.OrderByDescending(t => VersionOf(t.FileName)).ThenBy(t => t.FileName, StringComparer.Ordinal).First())
            .OrderBy(t => t.FileName, StringComparer.Ordinal)];

    public static KernelResult<TcoFactoryTableSet> Load(string contractsDirectory)
    {
        try
        {
            if (!Directory.Exists(contractsDirectory)) return new(ErrorCode.IoError, null, "SDK contracts directory not found: " + contractsDirectory);
            var tables = ImmutableArray.CreateBuilder<TcoFactoryTable>();
            foreach (var path in Directory.EnumerateFiles(contractsDirectory, "calibration_v*.json").Order(StringComparer.Ordinal))
            {
                var parsed = TcoFactoryTable.Parse(Path.GetFileName(path), File.ReadAllText(path, new UTF8Encoding(false, true)));
                if (!parsed.IsSuccess) return new(parsed.ErrorCode, null, parsed.Message);
                tables.Add(parsed.Value!);
            }
            var set = new TcoFactoryTableSet(Newest(tables));
            return set.Default is null ? new(ErrorCode.ConfigurationInvalid, null, "No official factory table in " + contractsDirectory)
                : new(ErrorCode.Success, set);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
        { return new(ErrorCode.IoError, null, ex.Message); }
    }
}

/// <summary>Chosen table. <see cref="Estimated"/> means no table matches the printer exactly: the UI says "tool change times are
/// estimates" and the progress markers' toolchange bias corrects it later. <see cref="Reason"/> is English technical text; <see
/// cref="Kind"/> drives the UI sentence.</summary>
public sealed record TcoFactoryTableSelection(TcoFactoryTable Table, bool Estimated, string Reason, TcoTableReason Kind = TcoTableReason.Manual);

public enum TcoTableReason { Manual, NeverConnected, NoFamilyTable, SpeedsUnknown, ByFamily, Exact, Closest }

/// <summary>Table choice (contracts/README.md): 1. firmware family (official / Paxx); 2. the table whose fast_speed, grab_speed, accel and
/// max_velocity equal the printer's configfile values; 3. none equal: the closest fast_speed, marked estimated; 4. never connected: the
/// official stock table. A manual choice overrides all of it.</summary>
public static class TcoCalibrationSelector
{
    public static KernelResult<TcoFactoryTableSelection> Select(TcoFactoryTableSet tables, TcoMachineCapabilities? machine,
        TcoFactoryTableChoice manual = TcoFactoryTableChoice.Automatic)
    {
        ArgumentNullException.ThrowIfNull(tables);
        machine ??= TcoMachineCapabilities.Unknown;
        if (tables.Default is not { } fallback) return new(ErrorCode.ConfigurationInvalid, null, "No official factory table.");
        if (manual != TcoFactoryTableChoice.Automatic)
            return tables.Find(manual) is { } chosen ? Ok(chosen, false, "Manual choice.", TcoTableReason.Manual)
                : new(ErrorCode.Unsupported, null, "The SDK has no factory table for " + manual + ".");
        if (!machine.FirmwareKnown) return Ok(fallback, false, "Firmware unknown; using " + fallback.FileName + ".", TcoTableReason.NeverConnected);
        string family = machine.FirmwareFamily == TcoFirmwareFamily.Paxx ? "paxx" : "official";
        var candidates = tables.Tables.Where(t => t.Family == family).ToArray();
        if (candidates.Length == 0) return Ok(fallback, true, "The SDK has no " + family + " factory table; tool change times are estimates.", TcoTableReason.NoFamilyTable);
        if (machine.ToolchangeSpeeds is not { } speeds)
        {
            // Family known but the configfile was not read: the family's stock table, flagged as estimated.
            var stock = candidates.FirstOrDefault(t => t.SpeedTier == "stock") ?? candidates[0];
            return candidates.Length > 1 ? Ok(stock, true, "Printer speed settings not read; tool change times are estimates.", TcoTableReason.SpeedsUnknown)
                : Ok(stock, false, "Chosen by firmware family.", TcoTableReason.ByFamily);
        }
        if (candidates.FirstOrDefault(t => t.Speeds == speeds) is { } exact) return Ok(exact, false, "Matches the printer configuration.", TcoTableReason.Exact);
        var closest = candidates.OrderBy(t => Math.Abs(t.Speeds.FastSpeedMmS - speeds.FastSpeedMmS)).ThenBy(t => t.FileName, StringComparer.Ordinal).First();
        return Ok(closest, true, "No factory table matches the printer configuration; closest fast_speed chosen, tool change times are estimates.", TcoTableReason.Closest);
    }

    private static KernelResult<TcoFactoryTableSelection> Ok(TcoFactoryTable table, bool estimated, string reason, TcoTableReason kind)
        => new(ErrorCode.Success, new(table, estimated, reason, kind));
}
