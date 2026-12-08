using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vela.Application.Diagnostics;

/// <summary>A file (or generated content) added to the diagnostic bundle under <c>attachments/&lt;EntryName&gt;</c>.
/// A source larger than <see cref="MaxBytes"/> keeps its first line (the header of JSONL files) and the newest tail.</summary>
public sealed record DiagnosticAttachment(string EntryName, string? SourcePath, byte[]? Content, long MaxBytes)
{
    public static DiagnosticAttachment File(string entryName, string path, long maxBytes) => new(entryName, path, null, maxBytes);
    public static DiagnosticAttachment Bytes(string entryName, byte[] content) => new(entryName, null, content, long.MaxValue);

    public (byte[] Bytes, long OriginalBytes, bool Truncated) Read()
    {
        if (Content is not null) return (Content, Content.Length, false);
        using var stream = new FileStream(SourcePath!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long length = stream.Length;
        if (length <= MaxBytes)
        {
            var all = new byte[length];
            stream.ReadExactly(all);
            return (all, length, false);
        }
        var head = new List<byte>();
        int b;
        while (head.Count < 64 * 1024 && (b = stream.ReadByte()) >= 0) { head.Add((byte)b); if (b == '\n') break; }
        long tailBytes = Math.Max(0, MaxBytes - head.Count);
        stream.Position = Math.Max(head.Count, length - tailBytes);
        var tail = new byte[length - stream.Position];
        stream.ReadExactly(tail);
        int cut = Array.IndexOf(tail, (byte)'\n');
        var marker = Encoding.UTF8.GetBytes("…[" + (length - head.Count - (tail.Length - (cut + 1))) + " bytes omitted]…\n");
        return ([.. head, .. marker, .. tail.AsSpan(cut + 1)], length, true);
    }
}

/// <summary>What "Export diagnostic bundle" attaches from the user data directory: recent logs, the newest device sessions and an
/// index of the saved print time tables (no rows). Missing folders are skipped. No G-code body, no calibration contents.</summary>
public static class DiagnosticAttachments
{
    public const long LogBudgetBytes = 20L * 1024 * 1024, SessionMaxBytes = 16L * 1024 * 1024;
    public const int SessionCount = 3;
    public const string DeviceSessionsDirectory = "device-sessions", TimeTablesDirectory = "print-time-tables";

    public static IReadOnlyList<DiagnosticAttachment> Collect(string userDataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userDataDirectory);
        var list = new List<DiagnosticAttachment>();
        AppLog.Flush();
        long budget = LogBudgetBytes;
        foreach (var log in AppLog.Files(Path.Combine(userDataDirectory, AppLog.DirectoryName)))
        {
            if (budget <= 0) break;
            list.Add(DiagnosticAttachment.File("logs/" + log.Name, log.FullName, budget));
            budget -= Math.Min(log.Length, budget);
        }
        var sessions = Path.Combine(userDataDirectory, DeviceSessionsDirectory);
        if (Directory.Exists(sessions))
            foreach (var session in new DirectoryInfo(sessions).GetFiles("*.session.jsonl").OrderByDescending(f => f.Name, StringComparer.Ordinal).Take(SessionCount))
            {
                list.Add(DiagnosticAttachment.File("device-sessions/" + session.Name, session.FullName, SessionMaxBytes));
                var samples = Path.Combine(sessions, session.Name[..^".session.jsonl".Length] + ".samples.jsonl");
                if (System.IO.File.Exists(samples)) list.Add(DiagnosticAttachment.File("device-sessions/" + Path.GetFileName(samples), samples, SessionMaxBytes));
            }
        var tables = Path.Combine(userDataDirectory, TimeTablesDirectory);
        if (Directory.Exists(tables)) list.Add(DiagnosticAttachment.Bytes("print-time-tables-index.json", TimeTableIndex(tables)));
        return list;
    }

    public static byte[] TimeTableIndex(string directory)
    {
        var items = new JsonArray();
        foreach (var file in new DirectoryInfo(directory).GetFiles("*.json").OrderBy(f => f.Name, StringComparer.Ordinal))
        {
            var item = new JsonObject { ["file"] = file.Name, ["bytes"] = file.Length, ["modified_utc"] = file.LastWriteTimeUtc.ToString("O") };
            try
            {
                using var document = JsonDocument.Parse(System.IO.File.ReadAllBytes(file.FullName), new JsonDocumentOptions { MaxDepth = 8 });
                var root = document.RootElement;
                foreach (var key in new[] { "schema", "job_key", "slice_job_id", "tco_job_id", "remote_file_name", "gcode_sha256", "gcode_length", "total_s", "saved_at" })
                    if (root.TryGetProperty(key, out var value)) item[key] = JsonNode.Parse(value.GetRawText());
                if (root.TryGetProperty("rows", out var rows) && rows.ValueKind == JsonValueKind.Array) item["row_count"] = rows.GetArrayLength();
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { item["error"] = ex.Message; }
            items.Add(item);
        }
        return Encoding.UTF8.GetBytes(new JsonObject { ["schema"] = "orca.print_time_table_index/1", ["tables"] = items }
            .ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }
}
