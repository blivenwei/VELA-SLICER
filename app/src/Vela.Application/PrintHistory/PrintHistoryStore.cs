using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Application.Device;
using Vela.Contracts;

namespace Vela.Application.PrintHistory;

/// <summary>State of a recorded print (D-HOME-004 2.3.2).</summary>
public enum PrintHistoryStatus { Printing, Success, Cancelled, Failed, Unknown }

/// <summary>One filament of a recorded print: the file filament (0-based), its type, colour (#RRGGBB), grams and the printer head it
/// was mapped to (0-based; null when not mapped).</summary>
public sealed record PrintHistoryFilament(int Index, string Type, string Color, double Grams, int? Head);

/// <summary>
/// One print started from this app (D-HOME-004 2.3.1): the project as saved then (path; null for a never-saved project), what was on
/// the plate, the printer and its plate type, the filaments, the file sent to the printer, the start and (once known) the end and
/// outcome. <see cref="Thumb"/> is the file name of the stored picture; <see cref="Settled"/> is true once the printer's own job
/// history confirmed the outcome (or showed it can no longer be found).
/// </summary>
public sealed record PrintHistoryEntry(string Id, string? ProjectPath, string ProjectName, string ModelName, int PlateNumber, string PlateName,
    string PrinterKey, string PrinterName, string PrinterModel, string BedType, string RemoteFileName, double EstimatedSeconds,
    DateTimeOffset Start, DateTimeOffset? End, PrintHistoryStatus Status, ImmutableArray<PrintHistoryFilament> Filaments, string Thumb = "",
    bool Settled = false)
{
    /// <summary>What the page shows: a print still marked printing well past its estimate (estimate × 1.5 + 1 h) that could not be
    /// confirmed shows as unknown; the record itself stays open so a later check can still settle it.</summary>
    public PrintHistoryStatus Displayed(DateTimeOffset now) =>
        Status == PrintHistoryStatus.Printing && now > Start + TimeSpan.FromSeconds(Math.Max(0, EstimatedSeconds) * 1.5) + TimeSpan.FromHours(1)
            ? PrintHistoryStatus.Unknown : Status;

    /// <summary>The time the print took (end − start), or null while it has no end.</summary>
    public TimeSpan? Duration => End is { } end && end >= Start ? end - Start : null;
}

/// <summary>
/// The local print history (D-HOME-004 2.3.3): newest first in &lt;data root&gt;\print-history\history.json, each picture in
/// thumbs\&lt;id&gt;.png. At most <see cref="Limit"/> prints; the oldest go (with their pictures). Thread-safe: the printer monitors
/// report from their own threads, the page reads on the UI thread. An unreadable file is kept as history.json.bad.
/// </summary>
public sealed class PrintHistoryStore
{
    public const int Limit = 200;
    public const string FolderName = "print-history";
    private const string FileName = "history.json";
    /// <summary>A printer job matches a record when its file name is the same and it started within this window around the record.</summary>
    public static readonly TimeSpan MatchBefore = TimeSpan.FromMinutes(5), MatchAfter = TimeSpan.FromMinutes(30);
    /// <summary>Until this long after the start the printer may not show the file yet; no history check is asked for before it.</summary>
    public static readonly TimeSpan StartGrace = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan ContinuesWithin = TimeSpan.FromSeconds(10);
    private static readonly Dictionary<string, PrintHistoryStore> Stores = new(StringComparer.OrdinalIgnoreCase);
    private readonly object gate = new();
    private readonly List<PrintHistoryEntry> items = [];

    public PrintHistoryStore(string folder)
    {
        Folder = Path.GetFullPath(folder);
        Load();
    }

    /// <summary>The history of a data root (one instance per folder for the whole app).</summary>
    public static PrintHistoryStore For(string dataRoot)
    {
        var key = Path.GetFullPath(Path.Combine(dataRoot, FolderName));
        lock (Stores)
        {
            if (!Stores.TryGetValue(key, out var store)) Stores[key] = store = new PrintHistoryStore(key);
            return store;
        }
    }

    /// <summary>Tests: the next <see cref="For"/> reads the folder again, as after a restart.</summary>
    public static void Forget() { lock (Stores) Stores.Clear(); }

    public string Folder { get; }
    public string ThumbFolder => Path.Combine(Folder, "thumbs");
    private string FilePath => Path.Combine(Folder, FileName);

    /// <summary>The list changed (any thread).</summary>
    public event Action? Changed;

    public IReadOnlyList<PrintHistoryEntry> Items { get { lock (gate) return items.ToArray(); } }

    public PrintHistoryEntry? Find(string id) { lock (gate) return items.FirstOrDefault(e => e.Id == id); }

    /// <summary>The stored picture of a print, or null when it has none.</summary>
    public string? ThumbPath(PrintHistoryEntry entry) =>
        entry.Thumb.Length > 0 && File.Exists(Path.Combine(ThumbFolder, entry.Thumb)) ? Path.Combine(ThumbFolder, entry.Thumb) : null;

    /// <summary>The printers with a print not yet settled.</summary>
    public IReadOnlyList<string> UnsettledPrinters
    {
        get { lock (gate) return items.Where(e => !e.Settled && e.Status != PrintHistoryStatus.Unknown).Select(e => e.PrinterKey).Distinct(StringComparer.Ordinal).ToArray(); }
    }

    /// <summary>A new print (first in the list) with its picture (PNG bytes; may be null). Beyond <see cref="Limit"/> the oldest go.</summary>
    public KernelResult Add(PrintHistoryEntry entry, byte[]? png)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Id.Length == 0 || entry.Id.Any(c => !char.IsAsciiLetterOrDigit(c))) return new(ErrorCode.InvalidArgument, "invalid print history id");
        var thumb = "";
        if (png is { Length: > 0 })
        {
            try
            {
                Directory.CreateDirectory(ThumbFolder);
                var path = Path.Combine(ThumbFolder, entry.Id + ".png");
                var temp = path + ".tmp";
                File.WriteAllBytes(temp, png);
                File.Move(temp, path, overwrite: true);
                thumb = entry.Id + ".png";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Diagnostics.AppLog.Warning("history", "print picture not saved: " + ex.Message);
            }
        }
        List<PrintHistoryEntry> dropped;
        lock (gate)
        {
            items.RemoveAll(e => e.Id == entry.Id);
            items.Insert(0, entry with { Thumb = thumb });
            dropped = items.Count > Limit ? items.GetRange(Limit, items.Count - Limit) : [];
            if (dropped.Count > 0) items.RemoveRange(Limit, dropped.Count);
            Save();
        }
        foreach (var gone in dropped) DeleteThumb(gone);
        Changed?.Invoke();
        return new(ErrorCode.Success);
    }

    public bool Remove(string id)
    {
        PrintHistoryEntry? gone;
        lock (gate)
        {
            var index = items.FindIndex(e => e.Id == id);
            if (index < 0) return false;
            gone = items[index];
            items.RemoveAt(index);
            Save();
        }
        DeleteThumb(gone);
        Changed?.Invoke();
        return true;
    }

    /// <summary>
    /// A status of the printer <paramref name="printerKey"/> from its monitor (D-HOME-004 2.3.2 item 1): an open print of that
    /// printer whose file the printer reports as complete / cancelled / error is marked so (end = <paramref name="now"/>). True when
    /// the printer's job history should be read: a print just ended (for its exact end), or an open print is no longer the printer's
    /// current file.
    /// </summary>
    public bool Observe(string printerKey, PrinterStatusSnapshot status, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(status);
        var current = BaseName(status.Filename);
        bool changed = false, check = false;
        lock (gate)
        {
            for (var i = 0; i < items.Count; i++)
            {
                var e = items[i];
                if (e.Settled || e.PrinterKey != printerKey || e.Status == PrintHistoryStatus.Unknown) continue;
                if (e.Status != PrintHistoryStatus.Printing) { check = true; continue; }   // ended here, end time not yet exact
                if (current.Length > 0 && string.Equals(current, e.RemoteFileName, StringComparison.Ordinal))
                {
                    var outcome = status.State switch
                    {
                        PrintJobState.Complete => PrintHistoryStatus.Success,
                        PrintJobState.Cancelled => PrintHistoryStatus.Cancelled,
                        PrintJobState.Error => PrintHistoryStatus.Failed,
                        _ => PrintHistoryStatus.Printing,
                    };
                    if (outcome != PrintHistoryStatus.Printing)
                    {
                        items[i] = e with { Status = outcome, End = now };
                        changed = check = true;
                    }
                    else if (status.State == PrintJobState.Standby && now - e.Start > StartGrace) check = true;
                }
                else if (now - e.Start > StartGrace) check = true;
            }
            if (changed) Save();
        }
        if (changed) Changed?.Invoke();
        return check;
    }

    /// <summary>
    /// Settles the open prints of <paramref name="printerKey"/> from its job history (<c>server/history/list</c> result, newest first;
    /// D-HOME-004 2.3.2 items 2 and 3): same file name and started from <see cref="MatchBefore"/> before to <see cref="MatchAfter"/>
    /// after the record (the nearest wins). Not found although the history covers the record (it reaches back past the record, or
    /// it is shorter than the limit asked for, so it is the whole history) and the start grace is over: unknown. Returns how many
    /// records changed.
    /// </summary>
    public int Reconcile(string printerKey, JsonElement history, DateTimeOffset now)
    {
        var jobs = Jobs(history);
        var complete = jobs.Count < Tco.Safety.MoonrakerReadOnlyPolicy.MaximumHistoryLimit;
        var oldest = jobs.Count == 0 ? DateTimeOffset.MaxValue : jobs.Min(j => j.Start);
        var changed = 0;
        lock (gate)
        {
            for (var i = 0; i < items.Count; i++)
            {
                var e = items[i];
                if (e.Settled || e.PrinterKey != printerKey || e.Status == PrintHistoryStatus.Unknown) continue;
                var match = jobs.Where(j => j.File == e.RemoteFileName && j.Start >= e.Start - MatchBefore && j.Start <= e.Start + MatchAfter)
                    .OrderBy(j => (j.Start - e.Start).Duration()).FirstOrDefault();
                PrintHistoryEntry next;
                // A head change of the paused print (D-DEV-007) selects the file again: the printer closes this job as cancelled and opens the
                // next one in the same moment. The last one tells how the print ended.
                while (match?.End is { } ended && jobs.Where(j => j.File == match.File && j.Start > match.Start && (j.Start - ended).Duration() <= ContinuesWithin)
                    .OrderBy(j => j.Start).FirstOrDefault() is { } continued) match = continued;
                if (match is not null)
                {
                    var outcome = Outcome(match.Status);
                    // Seen finished on the printer itself: after a head change its job record can end as cancelled at the change, with no
                    // next one (U1 firmware 2.0.0, 2026-12-31).
                    if (outcome == PrintHistoryStatus.Cancelled && e.Status == PrintHistoryStatus.Success)
                    {
                        items[i] = e with { Settled = true };
                        changed++;
                        continue;
                    }
                    next = outcome == PrintHistoryStatus.Printing
                        ? e with { Status = PrintHistoryStatus.Printing, End = null }
                        : e with { Status = outcome, End = match.End ?? e.End ?? (match.Duration is { } d ? match.Start + d : null), Settled = true };
                }
                else if ((complete || oldest <= e.Start - MatchBefore) && now - e.Start > StartGrace)
                    next = e with { Status = PrintHistoryStatus.Unknown, Settled = true };
                else continue;
                if (next == e) continue;
                items[i] = next;
                changed++;
            }
            if (changed > 0) Save();
        }
        if (changed > 0) Changed?.Invoke();
        return changed;
    }

    /// <summary>Moonraker job status to the outcome: completed, cancelled, in progress; anything else (error, klippy_shutdown,
    /// klippy_disconnect, interrupted, server_exit) failed.</summary>
    public static PrintHistoryStatus Outcome(string? status) => status switch
    {
        "completed" => PrintHistoryStatus.Success,
        "cancelled" => PrintHistoryStatus.Cancelled,
        "in_progress" => PrintHistoryStatus.Printing,
        _ => PrintHistoryStatus.Failed,
    };

    private sealed record Job(string File, DateTimeOffset Start, DateTimeOffset? End, TimeSpan? Duration, string? Status);

    private static List<Job> Jobs(JsonElement history)
    {
        var list = new List<Job>();
        if (history.ValueKind != JsonValueKind.Object || !history.TryGetProperty("jobs", out var jobs) || jobs.ValueKind != JsonValueKind.Array)
            throw new JsonException("The job history has no jobs list.");
        foreach (var job in jobs.EnumerateArray())
        {
            if (job.ValueKind != JsonValueKind.Object) continue;
            var file = job.TryGetProperty("filename", out var f) && f.ValueKind == JsonValueKind.String ? BaseName(f.GetString()) : "";
            if (!(job.TryGetProperty("start_time", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetDouble(out var start)) || !double.IsFinite(start)) continue;
            DateTimeOffset? end = job.TryGetProperty("end_time", out var en) && en.ValueKind == JsonValueKind.Number && en.TryGetDouble(out var endValue) && double.IsFinite(endValue)
                ? FromUnix(endValue) : null;
            TimeSpan? duration = job.TryGetProperty("total_duration", out var td) && td.ValueKind == JsonValueKind.Number && td.TryGetDouble(out var total) && double.IsFinite(total) && total >= 0
                ? TimeSpan.FromSeconds(total) : null;
            var status = job.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.String ? st.GetString() : null;
            list.Add(new Job(file, FromUnix(start), end, duration, status));
        }
        return list;
    }

    private static DateTimeOffset FromUnix(double seconds) => DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round(seconds * 1000));

    /// <summary>The file name without its folder (Moonraker reports paths relative to the gcodes root).</summary>
    internal static string BaseName(string? path)
    {
        if (string.IsNullOrEmpty(path)) return "";
        var name = path.Replace('\\', '/');
        return name[(name.LastIndexOf('/') + 1)..];
    }

    private void DeleteThumb(PrintHistoryEntry entry)
    {
        if (entry.Thumb.Length == 0) return;
        try { File.Delete(Path.Combine(ThumbFolder, entry.Thumb)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void Load()
    {
        string text;
        try
        {
            if (!File.Exists(FilePath)) return;
            text = File.ReadAllText(FilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
        try
        {
            if (JsonNode.Parse(text) is not JsonObject root || root["items"] is not JsonArray list) throw new JsonException("no items");
            foreach (var node in list.OfType<JsonObject>())
                if (Read(node) is { } entry && items.All(e => e.Id != entry.Id) && items.Count < Limit) items.Add(entry);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            try { File.Copy(FilePath, FilePath + ".bad", overwrite: true); } catch (Exception copy) when (copy is IOException or UnauthorizedAccessException) { }
            items.Clear();
        }
    }

    private static string S(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
    private static double D(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<double>(out var d) && double.IsFinite(d) ? d : 0;
    private static int? I(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<int>(out var n) ? n : null;
    private static DateTimeOffset? T(JsonObject o, string key) =>
        DateTimeOffset.TryParse(S(o, key), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) ? t : null;

    private static PrintHistoryEntry? Read(JsonObject o)
    {
        var id = S(o, "id");
        if (id.Length == 0 || id.Any(c => !char.IsAsciiLetterOrDigit(c)) || T(o, "start") is not { } start) return null;
        var status = Enum.TryParse<PrintHistoryStatus>(S(o, "status"), ignoreCase: false, out var st) && Enum.IsDefined(st) ? st : PrintHistoryStatus.Unknown;
        var thumb = S(o, "thumb");
        if (thumb != id + ".png") thumb = "";
        var filaments = ImmutableArray.CreateBuilder<PrintHistoryFilament>();
        if (o["filaments"] is JsonArray list)
            foreach (var f in list.OfType<JsonObject>())
                filaments.Add(new PrintHistoryFilament(I(f, "index") ?? 0, S(f, "type"), S(f, "color"), D(f, "grams"), I(f, "head")));
        var project = S(o, "project_path");
        return new PrintHistoryEntry(id, project.Length == 0 ? null : project, S(o, "project"), S(o, "model"), I(o, "plate") ?? 1, S(o, "plate_name"),
            S(o, "printer_key"), S(o, "printer"), S(o, "printer_model"), S(o, "bed_type"), S(o, "remote_file"), D(o, "estimated_s"),
            start, T(o, "end"), status, filaments.ToImmutable(), thumb, o["settled"] is JsonValue sv && sv.TryGetValue<bool>(out var settled) && settled);
    }

    private void Save()
    {
        var list = new JsonArray();
        foreach (var e in items)
        {
            var filaments = new JsonArray();
            foreach (var f in e.Filaments)
                filaments.Add(new JsonObject { ["index"] = f.Index, ["type"] = f.Type, ["color"] = f.Color, ["grams"] = f.Grams, ["head"] = f.Head });
            list.Add(new JsonObject
            {
                ["id"] = e.Id, ["project_path"] = e.ProjectPath, ["project"] = e.ProjectName, ["model"] = e.ModelName, ["plate"] = e.PlateNumber,
                ["plate_name"] = e.PlateName, ["printer_key"] = e.PrinterKey, ["printer"] = e.PrinterName, ["printer_model"] = e.PrinterModel,
                ["bed_type"] = e.BedType, ["remote_file"] = e.RemoteFileName, ["estimated_s"] = e.EstimatedSeconds,
                ["start"] = e.Start.ToString("O", CultureInfo.InvariantCulture), ["end"] = e.End?.ToString("O", CultureInfo.InvariantCulture),
                ["status"] = e.Status.ToString(), ["settled"] = e.Settled, ["thumb"] = e.Thumb, ["filaments"] = filaments,
            });
        }
        var text = new JsonObject { ["version"] = 1, ["items"] = list }.ToJsonString(new JsonSerializerOptions
        { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        try
        {
            Directory.CreateDirectory(Folder);
            var temp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, text);
            File.Move(temp, FilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Diagnostics.AppLog.Warning("history", "print history could not be saved: " + ex.Message);
        }
    }
}

/// <summary>Reads a printer's job history through the read-only Moonraker client (<c>server/history/list</c>, newest
/// <see cref="Tco.Safety.MoonrakerReadOnlyPolicy.MaximumHistoryLimit"/>). Nothing but that one GET is sent.</summary>
public static class PrinterJobHistory
{
    public static async Task<JsonElement> ReadAsync(Upload.PrinterAddress address, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(address);
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        if (address.ApiKey is { } key) keys[address.BaseUri.GetLeftPart(UriPartial.Authority).ToLowerInvariant()] = key;
        using var client = new Tco.Safety.MoonrakerReadOnlyClient(address.BaseUri, TimeSpan.FromSeconds(8), new Upload.MoonrakerApiKeyHandler(keys)
        { InnerHandler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(8) } });
        return await client.GetJobHistoryAsync(Tco.Safety.MoonrakerReadOnlyPolicy.MaximumHistoryLimit, ct).ConfigureAwait(false);
    }
}
