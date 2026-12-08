using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Vela.Application.Tco;
using Vela.Contracts;
using Vela.Contracts.Tco;

namespace Vela.Application.Device;

/// <summary>Time table of one uploaded slice, kept after the Worker job is gone so the device tab can map Moonraker's file
/// position to remaining time.</summary>
public sealed record PrintTimeTableRecord(string JobKey, Guid SliceJobId, Guid? TcoJobId, string RemoteFileName,
    string GcodeSha256, long GcodeLength, double TotalSeconds, ImmutableArray<TcoTimeRow> Rows, DateTimeOffset SavedAt)
{
    public KernelResult<RemainingTimeModel> CreateModel() => RemainingTimeModel.Create(Rows, TotalSeconds, GcodeLength);
}

public enum PrintTimeTableMiss { None, NoJobKeyInName, NotRecorded, SizeMismatch, Invalid }

/// <summary>Start options of one send from the print dialog: flow calibration, auto leveling and the heads the job uses (the
/// firmware calibrates each of them once). Kept beside the job's time table.</summary>
public sealed record PrintStartRecord(string JobKey, bool FlowCalibrate, bool BedLevel, ImmutableArray<int> Heads, DateTimeOffset SentAt)
{
    public PrintStartFlags Flags => new(FlowCalibrate, Heads.IsDefault ? 0 : Heads.Length, BedLevel, PrintStartFlagsSource.Sent);
}

/// <summary>One file per upload in <c>&lt;user data&gt;/print-time-tables/&lt;job8&gt;.json</c>. Lookup is by the 8-hex job key in
/// the remote file name plus the file size Moonraker reports. The G-code header cannot be read through the read-only whitelist,
/// so a renamed file is not matched.</summary>
public sealed partial class PrintTimeTableStore(string directory)
{
    public const string Schema = "orca.print_time_table/1";
    public const string DirectoryName = "print-time-tables";
    public const int MaximumRecords = 200;
    public string DirectoryPath { get; } = Path.GetFullPath(directory);

    public static PrintTimeTableStore Default() => new(Path.Combine(DataRoot.Root, DirectoryName));

    [GeneratedRegex("_([0-9a-fA-F]{8})\\.gcode$", RegexOptions.CultureInvariant)] private static partial Regex JobKeyPattern();

    public static string? JobKeyOf(string? fileName)
    {
        if (string.IsNullOrEmpty(fileName)) return null;
        var name = fileName.Replace('\\', '/');
        name = name[(name.LastIndexOf('/') + 1)..];
        var match = JobKeyPattern().Match(name);
        return match.Success ? match.Groups[1].Value.ToLowerInvariant() : null;
    }

    public static string JobKeyOf(Guid sliceJobId) => sliceJobId.ToString("N")[..8];

    public KernelResult Save(PrintTimeTableRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var model = record.CreateModel();
        if (!model.IsSuccess) return new(model.ErrorCode, model.Message);
        if (record.JobKey != JobKeyOf(record.SliceJobId)) return new(ErrorCode.InvalidArgument, "Job key differs from the slice job id.");
        var rows = new JsonArray();
        foreach (var r in record.Rows) rows.Add(new JsonArray(r.ModelTimeSeconds, r.ByteOffset, r.Layer, r.ToolchangeIndex));
        var json = new JsonObject
        {
            ["schema"] = Schema,
            ["job_key"] = record.JobKey,
            ["slice_job_id"] = record.SliceJobId.ToString("D"),
            ["tco_job_id"] = record.TcoJobId?.ToString("D"),
            ["remote_file_name"] = record.RemoteFileName,
            ["gcode_sha256"] = record.GcodeSha256,
            ["gcode_length"] = record.GcodeLength,
            ["total_s"] = record.TotalSeconds,
            ["saved_at"] = record.SavedAt.ToString("O"),
            ["rows"] = rows,
        };
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            var path = PathOf(record.JobKey);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temporary, json.ToJsonString());
            File.Move(temporary, path, overwrite: true);
            Prune();
            return new(ErrorCode.Success);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, ex.Message); }
    }

    /// <summary>Finds the record of a printing file. <paramref name="fileSize"/> (Moonraker virtual_sdcard.file_size)
    /// must equal the recorded G-code length when known; offsets are only valid on the same bytes.</summary>
    public (PrintTimeTableRecord? Record, PrintTimeTableMiss Miss, string? Detail) Find(string? fileName, long? fileSize)
    {
        var key = JobKeyOf(fileName);
        if (key is null) return (null, PrintTimeTableMiss.NoJobKeyInName, null);
        var loaded = Load(key);
        if (!loaded.IsSuccess) return (null, loaded.ErrorCode == ErrorCode.InvalidArgument ? PrintTimeTableMiss.NotRecorded : PrintTimeTableMiss.Invalid, loaded.Message);
        var record = loaded.Value!;
        if (fileSize is { } size && size != record.GcodeLength)
            return (null, PrintTimeTableMiss.SizeMismatch, "Printer file has " + size + " bytes, the slice had " + record.GcodeLength + ".");
        return (record, PrintTimeTableMiss.None, null);
    }

    public KernelResult<PrintTimeTableRecord> Load(string jobKey)
    {
        if (jobKey is not { Length: 8 } || !jobKey.All(char.IsAsciiHexDigitLower)) return new(ErrorCode.InvalidArgument, null, "Invalid job key.");
        var path = PathOf(jobKey);
        try
        {
            if (!File.Exists(path)) return new(ErrorCode.InvalidArgument, null, "No time table recorded for " + jobKey + ".");
            using var document = JsonDocument.Parse(File.ReadAllBytes(path), new JsonDocumentOptions { MaxDepth = 8 });
            var root = document.RootElement;
            if (root.GetProperty("schema").GetString() != Schema) throw new JsonException("Unknown time table schema.");
            var rows = root.GetProperty("rows");
            if (rows.GetArrayLength() > TcoJobCommands.MaximumTimeTableRows) throw new JsonException("Time table exceeds the row budget.");
            var builder = ImmutableArray.CreateBuilder<TcoTimeRow>(rows.GetArrayLength());
            foreach (var row in rows.EnumerateArray())
            {
                if (row.GetArrayLength() != 4) throw new JsonException("Time row must have four columns.");
                builder.Add(new(row[0].GetDouble(), row[1].GetInt64(), row[2].GetInt64(), row[3].GetInt64()));
            }
            var tco = root.GetProperty("tco_job_id");
            var record = new PrintTimeTableRecord(root.GetProperty("job_key").GetString()!, root.GetProperty("slice_job_id").GetGuid(),
                tco.ValueKind == JsonValueKind.Null ? null : tco.GetGuid(), root.GetProperty("remote_file_name").GetString()!,
                root.GetProperty("gcode_sha256").GetString()!, root.GetProperty("gcode_length").GetInt64(), root.GetProperty("total_s").GetDouble(),
                builder.MoveToImmutable(), DateTimeOffset.Parse(root.GetProperty("saved_at").GetString()!, System.Globalization.CultureInfo.InvariantCulture));
            if (record.JobKey != jobKey) throw new JsonException("Record job key differs from its file name.");
            var model = record.CreateModel();
            return model.IsSuccess ? new(ErrorCode.Success, record) : new(model.ErrorCode, null, model.Message);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        { return new(ErrorCode.ProtocolMismatch, null, ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, null, ex.Message); }
    }

    public const string StartSchema = "orca.print_start/1";

    /// <summary>Writes <c>&lt;job8&gt;.start.json</c>, replacing an earlier send of the same file.</summary>
    public KernelResult SaveStart(PrintStartRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (!IsJobKey(record.JobKey)) return new(ErrorCode.InvalidArgument, "Invalid job key.");
        var heads = new JsonArray();
        foreach (var h in record.Heads.IsDefault ? ImmutableArray<int>.Empty : record.Heads) heads.Add(h);
        var json = new JsonObject
        {
            ["schema"] = StartSchema, ["job_key"] = record.JobKey, ["flow_calibrate"] = record.FlowCalibrate,
            ["bed_level"] = record.BedLevel, ["heads"] = heads, ["sent_at"] = record.SentAt.ToString("O"),
        };
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            var path = StartPathOf(record.JobKey);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temporary, json.ToJsonString());
            File.Move(temporary, path, overwrite: true);
            Prune();
            return new(ErrorCode.Success);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, ex.Message); }
    }

    public KernelResult<PrintStartRecord> LoadStart(string? jobKey)
    {
        if (!IsJobKey(jobKey)) return new(ErrorCode.InvalidArgument, null, "Invalid job key.");
        var path = StartPathOf(jobKey!);
        try
        {
            if (!File.Exists(path)) return new(ErrorCode.InvalidArgument, null, "No start record for " + jobKey + ".");
            using var document = JsonDocument.Parse(File.ReadAllBytes(path), new JsonDocumentOptions { MaxDepth = 4 });
            var root = document.RootElement;
            if (root.GetProperty("schema").GetString() != StartSchema || root.GetProperty("job_key").GetString() != jobKey) throw new JsonException("Unknown start record.");
            var heads = root.GetProperty("heads").EnumerateArray().Select(h => h.GetInt32()).Where(h => h is >= 0 and < PrinterStatusSnapshot.MaximumHeads).Distinct().ToImmutableArray();
            return new(ErrorCode.Success, new(jobKey!, root.GetProperty("flow_calibrate").GetBoolean(), root.GetProperty("bed_level").GetBoolean(), heads,
                DateTimeOffset.Parse(root.GetProperty("sent_at").GetString()!, System.Globalization.CultureInfo.InvariantCulture)));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        { return new(ErrorCode.ProtocolMismatch, null, ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, null, ex.Message); }
    }

    private static bool IsJobKey(string? jobKey) => jobKey is { Length: 8 } && jobKey.All(char.IsAsciiHexDigitLower);

    private string PathOf(string jobKey) => Path.Combine(DirectoryPath, jobKey + ".json");
    private string StartPathOf(string jobKey) => Path.Combine(DirectoryPath, jobKey + ".start.json");

    private void Prune()
    {
        var all = new DirectoryInfo(DirectoryPath).GetFiles("*.json");
        foreach (var kind in all.GroupBy(f => f.Name.EndsWith(".start.json", StringComparison.Ordinal)))
            foreach (var old in kind.OrderByDescending(f => f.LastWriteTimeUtc).Skip(MaximumRecords))
                try { old.Delete(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
