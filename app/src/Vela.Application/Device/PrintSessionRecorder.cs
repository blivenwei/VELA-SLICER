using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vela.Application.Device;

/// <summary>Data only (no fit yet): while a job is active the device tab writes a <c>tco.session/1</c> file (header, status, gap
/// and end records; no console records because /server/gcode_store is outside the read-only whitelist) plus a
/// <c>&lt;name&gt;.samples.jsonl</c> with the row transitions of <see cref="LiveRemainingTimeTracker"/>. The session file is the
/// replay simulator's input format.</summary>
public sealed class PrintSessionRecorder(string directory, Func<DateTimeOffset>? clock = null) : IDisposable
{
    public const string SessionSchema = "tco.session/1", SamplesSchema = "orca.remaining_samples/1";
    public const string DirectoryName = "device-sessions";
    public const int MaximumSessions = 30;
    public const long MaximumSessionBytes = 64L * 1024 * 1024;
    private readonly Func<DateTimeOffset> now = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly System.Diagnostics.Stopwatch watch = new();
    private StreamWriter? session, samples;
    private string? file;
    private long written;
    private double lastStatusT = double.NegativeInfinity;
    private (string? State, string? Tool, int Row) lastKey;
    private PrintTimeTableRecord? samplesFor;

    public string DirectoryPath { get; } = Path.GetFullPath(directory);
    public TimeSpan StatusEvery { get; init; } = TimeSpan.FromSeconds(5);
    public double IntervalSeconds { get; init; } = 1;
    public string? CurrentPath { get; private set; }
    public string? LastError { get; private set; }

    public static PrintSessionRecorder Default() => new(Path.Combine(DataRoot.Root, DirectoryName));

    public void Observe(PrinterStatusSnapshot status, LiveRemainingTime remaining, PrintTimeTableRecord? record,
        JsonElement? serverInfo, JsonElement? printerInfo)
    {
        ArgumentNullException.ThrowIfNull(status); ArgumentNullException.ThrowIfNull(remaining);
        if (session is not null && (status.Filename != file || !status.IsJobActive))
            End(status.State switch
            {
                PrintJobState.Complete => "complete", PrintJobState.Cancelled => "cancelled", PrintJobState.Error => "error", _ => "interrupted"
            }, status.RawState);
        if (!status.IsJobActive || status.Filename is null) return;
        if (session is null && !Begin(status, serverInfo, printerInfo)) return;
        if (record is not null && samplesFor is null) BeginSamples(record);
        double t = watch.Elapsed.TotalSeconds;
        var key = (status.RawState, status.ActiveTool, remaining.RowIndex);
        if (key == lastKey && t - lastStatusT < StatusEvery.TotalSeconds) return;
        lastKey = key; lastStatusT = t;
        var heaters = new JsonObject();
        foreach (var h in status.Heaters) heaters[h.Name] = new JsonArray(h.Temperature, h.Target, h.Power);
        JsonArray? map = status.ExtruderMap.IsDefaultOrEmpty ? null : new JsonArray(status.ExtruderMap.Select(i => (JsonNode?)i).ToArray());
        Write(new JsonObject
        {
            ["type"] = "status", ["t"] = Math.Round(t, 3), ["wall"] = Math.Round(now().ToUnixTimeMilliseconds() / 1000.0, 3),
            ["state"] = status.RawState ?? "unknown", ["filename"] = status.Filename, ["print_duration"] = status.PrintDuration,
            ["file_position"] = status.FilePosition, ["file_size"] = status.FileSize, ["tool"] = status.ActiveTool,
            ["heaters"] = heaters, ["extruder_map_table"] = map,
        });
    }

    public void Sample(RemainingTimeSample sample)
    {
        if (samples is null) return;
        WriteLine(samples, new JsonObject
        {
            ["type"] = "sample", ["t"] = Math.Round(watch.Elapsed.TotalSeconds, 3), ["row"] = sample.RowIndex, ["model_s"] = sample.ModelSeconds,
            ["byte_offset"] = sample.ByteOffset, ["layer"] = sample.Layer, ["toolchange_index"] = sample.ToolchangeIndex,
            ["print_duration"] = sample.PrintDuration, ["wall"] = Math.Round(sample.At.ToUnixTimeMilliseconds() / 1000.0, 3),
        });
    }

    public void Gap(string error)
    {
        if (session is null) return;
        Write(new JsonObject { ["type"] = "gap", ["t"] = Math.Round(watch.Elapsed.TotalSeconds, 3), ["error"] = error });
    }

    public void End(string reason = "interrupted", string? state = null)
    {
        if (session is null) return;
        Write(new JsonObject { ["type"] = "end", ["t"] = Math.Round(watch.Elapsed.TotalSeconds, 3), ["reason"] = reason, ["state"] = state });
        Close();
    }

    public void Dispose() => End();

    private bool Begin(PrinterStatusSnapshot status, JsonElement? serverInfo, JsonElement? printerInfo)
    {
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            Prune();
            var stamp = now().UtcDateTime.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
            var name = SafeName(Path.GetFileNameWithoutExtension(status.Filename!));
            CurrentPath = Path.Combine(DirectoryPath, stamp + "_" + name + ".session.jsonl");
            session = new StreamWriter(new FileStream(CurrentPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read), new UTF8Encoding(false)) { NewLine = "\n" };
            file = status.Filename; written = 0; lastKey = default; lastStatusT = double.NegativeInfinity; LastError = null;
            watch.Restart();
            Write(new JsonObject
            {
                ["type"] = "header", ["schema"] = SessionSchema, ["started_at"] = now().ToString("yyyy-MM-ddTHH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture),
                ["interval_s"] = IntervalSeconds, ["recorder"] = "VelaSlicer device tab",
                ["server_info"] = serverInfo is { ValueKind: JsonValueKind.Object } s ? JsonNode.Parse(s.GetRawText()) : null,
                ["printer_info"] = printerInfo is { ValueKind: JsonValueKind.Object } p ? JsonNode.Parse(p.GetRawText()) : null,
                ["manifest"] = null,
            });
            return session is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Fail(ex.Message); return false; }
    }

    private void BeginSamples(PrintTimeTableRecord record)
    {
        samplesFor = record;
        if (CurrentPath is null) return;
        try
        {
            samples = new StreamWriter(new FileStream(CurrentPath[..^".session.jsonl".Length] + ".samples.jsonl", FileMode.CreateNew, FileAccess.Write, FileShare.Read),
                new UTF8Encoding(false)) { NewLine = "\n" };
            WriteLine(samples, new JsonObject
            {
                ["type"] = "header", ["schema"] = SamplesSchema, ["file"] = file, ["job_key"] = record.JobKey, ["slice_job_id"] = record.SliceJobId.ToString("D"),
                ["gcode_sha256"] = record.GcodeSha256, ["gcode_length"] = record.GcodeLength, ["total_s"] = record.TotalSeconds,
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { LastError = ex.Message; samples = null; }
    }

    private void Write(JsonObject record)
    {
        if (session is null) return;
        if (written > MaximumSessionBytes && (string?)record["type"] != "end") return;
        WriteLine(session, record);
    }

    private void WriteLine(StreamWriter writer, JsonObject record)
    {
        try
        {
            var line = record.ToJsonString();
            writer.WriteLine(line);
            writer.Flush();
            if (ReferenceEquals(writer, session)) written += line.Length + 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException) { Fail(ex.Message); }
    }

    private void Fail(string message) { LastError = message; Close(); }

    private void Close()
    {
        try { session?.Dispose(); } catch (IOException) { }
        try { samples?.Dispose(); } catch (IOException) { }
        session = null; samples = null; samplesFor = null; file = null; CurrentPath = null;
    }

    private void Prune()
    {
        var sessions = new DirectoryInfo(DirectoryPath).GetFiles("*.session.jsonl").OrderByDescending(f => f.CreationTimeUtc).Skip(MaximumSessions - 1);
        foreach (var old in sessions)
            try
            {
                old.Delete();
                var sidecar = Path.Combine(old.DirectoryName!, old.Name[..^".session.jsonl".Length] + ".samples.jsonl");
                if (File.Exists(sidecar)) File.Delete(sidecar);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static string SafeName(string name)
    {
        var cleaned = new string(name.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_').ToArray());
        return cleaned.Length == 0 ? "print" : cleaned.Length > 60 ? cleaned[..60] : cleaned;
    }
}
