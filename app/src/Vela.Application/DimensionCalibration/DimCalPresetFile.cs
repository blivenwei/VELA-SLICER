using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Vela.Application.DimensionCalibration;

/// <summary>What a user filament preset file says about dimension calibration: its name, the apply tick, the record (null: none, or
/// unreadable with <see cref="Problem"/>), its own <c>filament_shrink</c> text (null when the file does not set it) and the SHA-256
/// of the bytes read (the patch's <c>expectSha256</c>).</summary>
public sealed record DimCalPresetState(string Name, string File, string Sha256, bool Apply, DimCalPresetRecord? Record, string? Problem, string? FileShrink)
{
    public bool HasData => Record is not null || Problem is not null;

    public (double S, DimCalNozzleResult Nozzle)? Valid(string diameter) =>
        Record?.Result is { } result && result.Nozzle(diameter) is { Valid: true } n ? (result.S, n) : null;
}

/// <summary>Reads and writes the two members of a user filament preset. Only <c>"from": "User"</c> files are read; a member of the
/// wrong shape makes the preset "not calibrated" with the problem named, the file is not changed.</summary>
public static class DimCalPresetFile
{
    public static DimCalPresetState? Read(string file, byte[] bytes)
    {
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        JsonDocument document;
        try { document = JsonDocument.Parse(bytes.AsMemory(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0)); }
        catch (JsonException) { return null; }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("from", out var from) || from.ValueKind != JsonValueKind.String || from.GetString() != "User")
                return null;
            var name = root.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String && n.GetString() is { Length: > 0 } text
                ? text : Path.GetFileNameWithoutExtension(file);
            string? shrink = null;
            if (root.TryGetProperty("filament_shrink", out var fs))
                shrink = fs.ValueKind == JsonValueKind.Array && fs.GetArrayLength() > 0 && fs[0].ValueKind == JsonValueKind.String ? fs[0].GetString()
                    : fs.ValueKind == JsonValueKind.String ? fs.GetString() : null;
            var hasApply = root.TryGetProperty(DimCalPresetRecord.ApplyMember, out var apply);
            var hasData = root.TryGetProperty(DimCalPresetRecord.DataMember, out var data);
            if (!hasApply && !hasData) return new(name, file, sha, true, null, null, shrink);
            if (hasApply && (apply.ValueKind != JsonValueKind.String || apply.GetString() is not ("0" or "1")))
                return new(name, file, sha, false, null, "The apply member is not \"0\" or \"1\".", shrink);
            var applies = !hasApply || apply.GetString() == "1";
            if (!hasData) return new(name, file, sha, applies, null, null, shrink);
            if (data.ValueKind != JsonValueKind.String) return new(name, file, sha, false, null, "The calibration member is not a string.", shrink);
            var parsed = Parse(data.GetString()!);
            return parsed.Record is { } record ? new(name, file, sha, applies, record, null, shrink) : new(name, file, sha, false, null, parsed.Problem, shrink);
        }
    }

    /// <summary>Parses the member text: schema, bounds of every value, unique sequence numbers below <c>nextSeq</c> (at most 2^53),
    /// every point's session recorded; the result is recomputed (it is derived).</summary>
    public static (DimCalPresetRecord? Record, string? Problem) Parse(string text)
    {
        if (Encoding.UTF8.GetByteCount(text) > DimCalPresetRecord.MaximumBytes) return (null, "The calibration data exceeds 256 KiB.");
        DimCalPresetRecord? record;
        try
        {
            using (var document = JsonDocument.Parse(text))
                if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("schema", out var schema)
                    || schema.ValueKind != JsonValueKind.String || schema.GetString() is not (DimCalPresetRecord.SchemaName or DimCalPresetRecord.PreviousSchemaName))
                    return (null, "Unknown calibration data schema.");
            record = JsonSerializer.Deserialize<DimCalPresetRecord>(text, DimCalJson.Options);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException or InvalidOperationException or FormatException or OverflowException)
        { return (null, ex.Message); }
        if (Problem(record) is { } problem) return (null, problem);
        var fit = DimCalFit.Fit(record!.Nozzles);
        return (record with { Result = fit }, null);
    }

    private static string? Problem(DimCalPresetRecord? r)
    {
        if (r is not { Schema: DimCalPresetRecord.SchemaName or DimCalPresetRecord.PreviousSchemaName, Shrink: not null, Sessions: not null, Nozzles: not null }
            || r.NextSeq is < 1 or > DimCalMerge.MaximumSeq)
            return "Invalid calibration data.";
        if (r.Sessions.Any(s => s is null || s.SessionId is null || s.RecordedAt is null || s.K is { } k && (!double.IsFinite(k) || k <= 0))
            || r.Sessions.Select(s => s.SessionId).Distinct(StringComparer.Ordinal).Count() != r.Sessions.Length)
            return "Invalid session in the calibration data.";
        var seqs = new HashSet<long>();
        var diameters = new HashSet<string>(StringComparer.Ordinal);
        foreach (var n in r.Nozzles)
        {
            if (n is null || n.Diameter is null || DimCalNumbers.Normalize(n.Diameter) != n.Diameter || !diameters.Add(n.Diameter) || n.Points is null)
                return "Invalid nozzle in the calibration data.";
            if (n.Process is { } process && (process.Name is null || process.LayerHeight is null || process.OuterWallLineWidth is null || process.WallLoops is null || process.FilamentFlowRatio is null))
                return "Invalid process in the calibration data.";
            foreach (var p in n.Points)
                if (p is null || p.Kind is not (DimCalFit.Outer or DimCalFit.Hole or DimCalFit.Foot) || !seqs.Add(p.Seq) || p.Seq < 1 || p.Seq >= r.NextSeq
                    || p.Head is < 1 or > 4 || p.SessionId is null || p.Feature is null || p.RecordedAt is null
                    || !DimCalMerge.Value(p.Nominal) || !DimCalMerge.Value(p.Measured)
                    || (p.Kind == DimCalFit.Foot ? p.Side is not { } side || !DimCalMerge.Value(side) : p.Side is not null)
                    // Only elephant foot points of version 2 carry a compensation, finite and at least 0.
                    || (p.Compensation is { } comp && (p.Kind != DimCalFit.Foot || r.Schema != DimCalPresetRecord.SchemaName || !double.IsFinite(comp) || comp < 0 || comp > 1000))
                    || !r.Sessions.Any(s => s.SessionId == p.SessionId))
                    return "Invalid point in the calibration data.";
            foreach (var kind in new[] { DimCalFit.Outer, DimCalFit.Hole, DimCalFit.Foot })
                if (n.Points.Count(p => p.Kind == kind) > DimCalMerge.MaximumPointsPerKind) return "Too many points in the calibration data.";
        }
        return null;
    }

    /// <summary>The member text of <paramref name="record"/> (the result included); null when it would exceed 256 KiB or not read back.</summary>
    public static string? Serialize(DimCalPresetRecord record)
    {
        var text = JsonSerializer.Serialize(record, DimCalJson.Options);
        return Encoding.UTF8.GetByteCount(text) <= DimCalPresetRecord.MaximumBytes && Parse(text).Record is not null ? text : null;
    }

    public static string ShrinkValue(string percent) => percent.Trim().TrimEnd('%') + "%";

    public static bool SameShrink(string? text, string? other) =>
        DimCalNumbers.Percent(text) is { } a && DimCalNumbers.Percent(other) is { } b && Math.Abs(a - b) <= DimCalNumbers.Tolerance;

    public static bool SameName(IReadOnlyDictionary<string, string> config, int slot, string preset) => DimCalConfig.PresetName(config, slot) == preset;

    internal static string Invariant(double value) => value.ToString("R", CultureInfo.InvariantCulture);
}
