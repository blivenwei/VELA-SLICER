using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Vela.Contracts;

namespace Vela.Application.Device;

// Flow calibration records: the firmware keeps one K per head and overwrites it on every calibration and filament change, so the
// application records each K it sees measured. Read only: nothing here sends anything to the printer.

public sealed record FlowNozzle(double Diameter, string VolumeType);

/// <summary>What the printer reported as loaded on the head when the K was recorded, to tell later whether the filament changed
/// since (the firmware then resets K).</summary>
public sealed record FlowPrinterFilament(string? Type, string? Vendor, string? SubType, string? Colour)
{
    public static FlowPrinterFilament? Of(HeadFilament? f) => f is null ? null : new(f.Type, f.Vendor, f.SubType, f.ColorRgba);
}

/// <summary>One recorded calibration. <see cref="Colour"/>: the slot colours (several when slots with the same preset share the
/// head), recorded only; <see cref="PresetK"/>: the preset's pressure advance K.</summary>
public sealed record FlowCalibrationRecord(string RecordedAt, string Printer, int Head, double K, string FilamentPreset, string Colour,
    double? PresetK, FlowNozzle Nozzle, string Job)
{
    /// <summary>The preset does not enable pressure advance (its K is still compared).</summary>
    public bool? PresetEnabled { get; init; }
    public string? ConsoleTime { get; init; }
    public FlowPrinterFilament? PrinterFilament { get; init; }

    public double? Difference => PresetK is { } p && p != 0 ? (K - p) / p : null;
}

public enum FlowCalibrationKind { None, Calibrating, Calibrated, Outdated }

/// <summary>Whether a head's K was measured by the printer: <see cref="FlowCalibrationKind.Calibrated"/> while the last recorded
/// calibration still holds, <see cref="FlowCalibrationKind.Outdated"/> when the filament or the K changed after it.</summary>
public sealed record FlowCalibrationState(FlowCalibrationKind Kind, FlowCalibrationRecord? Last = null)
{
    /// <param name="head">0-based, as the printer status counts them.</param>
    public static FlowCalibrationState Of(FlowCalibrationFile file, string printer, PrinterStatusSnapshot? status, int head)
    {
        var last = file.Records.Where(r => r.Head == head + 1 && string.Equals(r.Printer, printer, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(r => r.RecordedAt, StringComparer.Ordinal).FirstOrDefault();
        if (FlowCalibrationConsole.HeadOf(status?.MachineAction) == head + 1) return new(FlowCalibrationKind.Calibrating, last);
        if (last is null) return new(FlowCalibrationKind.None);
        // The firmware goes back to the filament's default K whenever the head's filament is changed or edited, also to the same
        // one: the K the head uses now tells that, the reported filament only where the printer does not report its K.
        var holds = status?.Heater(PrinterStatusSnapshot.HeaterObjectOf(head))?.PressureAdvance is { } now ? SameK(now, last.K)
            : last.PrinterFilament is not { } then || status?.Filament(head) is not { } filament || FlowPrinterFilament.Of(filament) == then;
        return new(holds ? FlowCalibrationKind.Calibrated : FlowCalibrationKind.Outdated, last);
    }

    /// <summary>The firmware rounds a measured K to six decimals.</summary>
    internal static bool SameK(double a, double b) => Math.Abs(a - b) < 1e-6;
}

public sealed record FlowCalibrationFile(int SchemaVersion, FlowCalibrationRecord[] Records)
{
    public static FlowCalibrationFile Empty { get; } = new(1, []);
}

/// <summary><c>flow-calibration.json</c> in the user data folder, written like the dimension calibration data (size limit, lock
/// file, temporary file and replace; an unreadable file is never overwritten). At most <see cref="MaximumPerHead"/> records per head.</summary>
public sealed class FlowCalibrationStore
{
    public const string FileName = "flow-calibration.json";
    public const int MaximumFileBytes = 4 * 1024 * 1024;
    public const int MaximumPerHead = 200;
    internal static TimeSpan LockTimeout { get; set; } = TimeSpan.FromSeconds(5);
    private readonly SemaphoreSlim writer = new(1, 1);
    public string Path { get; }
    public string LockPath => Path + ".lock";

    public FlowCalibrationStore(string path) => Path = System.IO.Path.GetFullPath(path);
    public static FlowCalibrationStore InDirectory(string directory) => new(System.IO.Path.Combine(directory, FileName));
    public static FlowCalibrationStore Default() => InDirectory(DataRoot.Root);

    public KernelResult<FlowCalibrationFile> Load()
    {
        byte[] bytes;
        try
        {
            using var stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > MaximumFileBytes) return new(ErrorCode.ConfigurationInvalid, null, "The flow calibration file exceeds 4 MiB.");
            bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return new(ErrorCode.Success, FlowCalibrationFile.Empty); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, null, ex.Message); }
        return Parse(bytes);
    }

    internal static KernelResult<FlowCalibrationFile> Parse(byte[] bytes)
    {
        try
        {
            using var document = JsonDocument.Parse(bytes);
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("schemaVersion", out var version)
                || !version.TryGetInt32(out var number) || number != 1)
                return new(ErrorCode.ConfigurationInvalid, null, "Unknown flow calibration file version.");
            var file = document.RootElement.Deserialize<FlowCalibrationFile>(WorkerProtocol.JsonOptions);
            if (file is not { SchemaVersion: 1, Records: not null } || !file.Records.All(Valid))
                return new(ErrorCode.ConfigurationInvalid, null, "Invalid flow calibration file.");
            return new(ErrorCode.Success, file);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException or InvalidOperationException or FormatException)
        { return new(ErrorCode.ConfigurationInvalid, null, ex.Message); }
    }

    private static bool Valid(FlowCalibrationRecord? r) => r is { RecordedAt: not null, Printer: not null, Head: >= 1 and <= 4, FilamentPreset: not null, Colour: not null,
        Nozzle: { VolumeType: not null }, Job: not null } && double.IsFinite(r.K) && r.K >= 0 && (r.PresetK is null || double.IsFinite(r.PresetK.Value))
        && double.IsFinite(r.Nozzle.Diameter);

    /// <summary>Adds a record (the same calibration recorded twice — same printer, head, K and console time — is kept once) and
    /// drops the oldest of its head beyond the limit.</summary>
    public async Task<KernelResult<FlowCalibrationFile>> AddAsync(FlowCalibrationRecord record, CancellationToken ct = default)
    {
        if (!Valid(record)) return new(ErrorCode.InvalidArgument, null, "Invalid flow calibration record.");
        return await UpdateAsync(file =>
        {
            if (record.ConsoleTime is not null && file.Records.Any(r => r.Printer == record.Printer && r.Head == record.Head && r.K == record.K && r.ConsoleTime == record.ConsoleTime))
                return file;
            var records = file.Records.Append(record).ToList();
            var keep = records.GroupBy(r => r.Head).SelectMany(g => g.OrderByDescending(r => r.RecordedAt, StringComparer.Ordinal).Take(MaximumPerHead)).ToHashSet();
            return file with { Records = records.Where(keep.Contains).ToArray() };
        }, ct).ConfigureAwait(false);
    }

    /// <summary>"Rebuild": renames a damaged file to <c>flow-calibration.json.&lt;UTC&gt;.bad</c>; the records then start empty.</summary>
    public async Task<KernelResult> SetAsideDamagedAsync(CancellationToken ct = default)
    {
        try { await writer.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled); }
        try
        {
            using var held = await AcquireLockAsync(ct).ConfigureAwait(false);
            if (held is null) return new(ErrorCode.Busy, "The flow calibration file is locked by another program.");
            if (!File.Exists(Path)) return new(ErrorCode.Success);
            File.Move(Path, Path + "." + DateTime.UtcNow.ToString("yyyyMMddTHHmmssfffZ", CultureInfo.InvariantCulture) + ".bad");
            return new(ErrorCode.Success);
        }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, ex.Message); }
        finally { writer.Release(); }
    }

    private async Task<KernelResult<FlowCalibrationFile>> UpdateAsync(Func<FlowCalibrationFile, FlowCalibrationFile> change, CancellationToken ct)
    {
        try { await writer.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, null); }
        string? temporary = null;
        try
        {
            return await Task.Run(async () =>
            {
                using var held = await AcquireLockAsync(ct).ConfigureAwait(false);
                if (held is null) return new KernelResult<FlowCalibrationFile>(ErrorCode.Busy, null, "The flow calibration file is locked by another program.");
                var current = Load();
                if (!current.IsSuccess) return current;
                var changed = change(current.Value!);
                if (ReferenceEquals(changed, current.Value)) return current;
                var bytes = JsonSerializer.SerializeToUtf8Bytes(changed, WorkerProtocol.JsonOptions);
                if (bytes.Length > MaximumFileBytes) return new(ErrorCode.InvalidArgument, null, "The flow calibration file would exceed 4 MiB.");
                if (!Parse(bytes).IsSuccess) return new(ErrorCode.InternalError, null, "The flow calibration file was not written: it would not read back.");
                ct.ThrowIfCancellationRequested();
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
                temporary = Path + "." + Guid.NewGuid().ToString("N") + ".partial";
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                { output.Write(bytes); output.Flush(flushToDisk: true); }
                File.Move(temporary, Path, overwrite: true); temporary = null;
                return new KernelResult<FlowCalibrationFile>(ErrorCode.Success, changed);
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, null); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, null, ex.Message); }
        finally
        {
            if (temporary is not null)
                try { File.Delete(temporary); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { System.Diagnostics.Trace.WriteLine(ex.Message); }
            writer.Release();
        }
    }

    private async Task<FileStream?> AcquireLockAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        var deadline = DateTime.UtcNow + LockTimeout;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { return new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None); }
            catch (IOException) when (DateTime.UtcNow < deadline) { await Task.Delay(100, ct).ConfigureAwait(false); }
            catch (IOException) { return null; }
        }
    }
}

/// <summary>The per-slot filament settings of a sliced file, read from its G-code configuration block, and per head the nozzle
/// diameter and flow type.</summary>
public sealed record GcodeFilamentSettings(ImmutableArray<string> Presets, ImmutableArray<string> Colours, ImmutableArray<double?> PressureAdvance,
    ImmutableArray<bool?> PressureAdvanceEnabled, ImmutableArray<double?> NozzleDiameters, ImmutableArray<string> VolumeTypes)
{
    public static GcodeFilamentSettings Parse(string tail)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in tail.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (!line.StartsWith("; ", StringComparison.Ordinal)) continue;
            var eq = line.IndexOf(" = ", StringComparison.Ordinal);
            if (eq < 0) continue;
            values[line[2..eq]] = line[(eq + 3)..];
        }
        string[] Strings(string key) => values.TryGetValue(key, out var v) ? PresetEdits.Items(v, true).Select(Unquote).ToArray() : [];
        string[] Plain(string key) => values.TryGetValue(key, out var v) ? v.Split(',').Select(x => x.Trim()).ToArray() : [];
        static double? Number(string s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d) ? d : null;
        return new([.. Strings("filament_settings_id")], [.. Strings("filament_colour")], [.. Plain("pressure_advance").Select(Number)],
            [.. Plain("enable_pressure_advance").Select(s => s switch { "1" or "true" => true, "0" or "false" => (bool?)false, _ => null })],
            [.. Plain("nozzle_diameter").Select(Number)], [.. Plain("nozzle_volume_type")]);
    }

    public static KernelResult<GcodeFilamentSettings> ReadGcode(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var start = Math.Max(0, stream.Length - Upload.PrintJobSummary.TailBytes);
            var buffer = new byte[stream.Length - start];
            stream.Position = start;
            stream.ReadExactly(buffer);
            return new(ErrorCode.Success, Parse(Encoding.UTF8.GetString(buffer)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, null, ex.Message); }
    }

    private static string Unquote(string item)
    {
        var t = item.Trim();
        return t.Length >= 2 && t[0] == '"' && t[^1] == '"' ? t[1..^1].Replace("\\\"", "\"", StringComparison.Ordinal).Replace("\\\\", "\\", StringComparison.Ordinal) : t;
    }
}

public sealed record FlowStartSlot(int Slot, string Preset, string Colour, double? PressureAdvance, bool? Enabled);
public sealed record FlowStartHead(int Head, double? NozzleDiameter, string VolumeType, FlowStartSlot[] Slots);

/// <summary>This application's "start filament record" of one sent print: per head the slots mapped to it with preset, colour
/// and pressure advance.</summary>
public sealed record FlowStartRecord(string JobKey, string RemoteFileName, string SentAt, FlowStartHead[] Heads)
{
    /// <summary>The printer the file was sent to (its address host): the same slice sent to another printer replaces the
    /// record, and a calibration on a printer the record does not name is not recorded.</summary>
    public string? PrinterHost { get; init; }

    public static FlowStartRecord Create(string jobKey, string remoteFileName, DateTimeOffset sentAt, IEnumerable<(int Filament, int Head)> map, GcodeFilamentSettings settings,
        string? printerHost = null)
    {
        static T? At<T>(ImmutableArray<T> a, int i) => i >= 0 && i < a.Length ? a[i] : default;
        var heads = map.GroupBy(m => m.Head).OrderBy(g => g.Key).Select(g => new FlowStartHead(g.Key + 1, At(settings.NozzleDiameters, g.Key),
            At(settings.VolumeTypes, g.Key) is { Length: > 0 } v ? v : "Standard",
            g.Select(m => m.Filament).Distinct().Order().Select(f => new FlowStartSlot(f + 1, At(settings.Presets, f) ?? "", At(settings.Colours, f) ?? "",
                At(settings.PressureAdvance, f), At(settings.PressureAdvanceEnabled, f))).ToArray())).ToArray();
        return new(jobKey, remoteFileName, sentAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture), heads) { PrinterHost = printerHost };
    }
}

/// <summary>Start records in <c>&lt;user data&gt;/flow-calibration-starts/&lt;job8&gt;.json</c>, at most 200 files (oldest go).</summary>
public sealed class FlowStartStore(string directory)
{
    public const string DirectoryName = "flow-calibration-starts";
    public const int MaximumRecords = 200;
    public string DirectoryPath { get; } = Path.GetFullPath(directory);
    public static FlowStartStore Default() => new(Path.Combine(DataRoot.Root, DirectoryName));

    public KernelResult Save(FlowStartRecord record)
    {
        if (!Regex.IsMatch(record.JobKey, "^[0-9a-f]{8}$"))
            return new(ErrorCode.InvalidArgument, "Invalid job key.");
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            var path = PathOf(record.JobKey, record.PrinterHost);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(record, WorkerProtocol.JsonOptions));
            File.Move(temporary, path, overwrite: true);
            foreach (var old in new DirectoryInfo(DirectoryPath).GetFiles("*.json").OrderByDescending(f => f.LastWriteTimeUtc).Skip(MaximumRecords))
                try { old.Delete(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            return new(ErrorCode.Success);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, ex.Message); }
    }

    private string PathOf(string key, string? printerHost) => Path.Combine(DirectoryPath, printerHost is null ? key + ".json"
        : key + "-" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(printerHost.ToLowerInvariant())))[..16] + ".json");

    public void Remove(string jobKey, string? printerHost)
    {
        try { File.Delete(PathOf(jobKey, printerHost)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Diagnostics.AppLog.Warning("flowcal", "start record not removed: " + ex.Message); }
    }

    public FlowStartRecord? Find(string? fileName, string? printerHost = null)
    {
        if (PrintTimeTableStore.JobKeyOf(fileName) is not { } key) return null;
        var record = FindByKey(key, printerHost);
        var name = fileName!.Replace('\\', '/');
        return record is not null && string.Equals(record.RemoteFileName, name[(name.LastIndexOf('/') + 1)..], StringComparison.OrdinalIgnoreCase) ? record : null;
    }

    private FlowStartRecord? FindByKey(string key, string? printerHost)
    {
        // A printer named: only its own record (a record that does not name the printer proves nothing).
        if (printerHost is not null) return Read(PathOf(key, printerHost), key, printerHost) is { PrinterHost: not null } own ? own : null;
        if (Read(PathOf(key, null), key, null) is { } plain) return plain;
        try
        {
            return Directory.Exists(DirectoryPath) ? new DirectoryInfo(DirectoryPath).GetFiles(key + "-*.json").OrderByDescending(f => f.LastWriteTimeUtc)
                .Select(f => Read(f.FullName, key, null)).FirstOrDefault(r => r is not null) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static FlowStartRecord? Read(string path, string key, string? printerHost)
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 1024 * 1024) return null;
            var record = JsonSerializer.Deserialize<FlowStartRecord>(File.ReadAllBytes(path), WorkerProtocol.JsonOptions);
            // The record must be of this very file (a later send of another plate reuses no key: keys are job ids).
            if (record is not { Heads: not null } || record.JobKey != key
                || record.Heads.Any(h => h is not { Slots: not null, VolumeType: not null } || h.Slots.Any(s => s is not { Preset: not null, Colour: not null })))
                return null;
            return record.PrinterHost is null || printerHost is null || string.Equals(record.PrinterHost, printerHost, StringComparison.OrdinalIgnoreCase) ? record : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException) { return null; }
    }
}

/// <summary>Reads a measured K back from the printer console.</summary>
public static partial class FlowCalibrationConsole
{
    /// <summary>The machine action codes of "flow calibrating" (firmware machine_state_manager.py): 320 + head − 1.</summary>
    public const int FirstAction = 320, LastAction = 323;

    public static int? HeadOf(int? action) => action is >= FirstAction and <= LastAction ? action.Value - FirstAction + 1 : null;

    [GeneratedRegex(@"start flow calibration for (extruder\d*)\s*$", RegexOptions.CultureInvariant)] private static partial Regex StartLine();
    [GeneratedRegex(@"Got pressure advance:\s*([-+0-9.eE]+)", RegexOptions.CultureInvariant)] private static partial Regex ResultLine();
    [GeneratedRegex(@"File opened:(.+) Size:\d+\s*$", RegexOptions.CultureInvariant)] private static partial Regex OpenedLine();

    /// <summary>The K of head <paramref name="head"/>'s last calibration in <paramref name="messages"/> (chronological): the first
    /// "Got pressure advance: K" after that head's last "start flow calibration for extruder[N]", which must be later than
    /// <paramref name="t0"/> (the last console line when the calibrating state was seen to begin). Null when there is none, when
    /// another calibration starts first, or when the firmware fell back to the default ("flow k is out of range").</summary>
    public static (double K, DateTimeOffset Time)? FindK(IReadOnlyList<ConsoleMessage> messages, int head, DateTimeOffset t0) =>
        FindLast(messages, head) is { } found && found.Time > t0 ? (found.K, found.Time) : null;

    /// <summary>The same without a lower time limit, with the file that was printing: the last one opened before the calibration
    /// started, null when that job had already ended (a calibration from the printer's own menu).</summary>
    public static (double K, DateTimeOffset Time, string? File)? FindLast(IReadOnlyList<ConsoleMessage> messages, int head)
    {
        var name = head == 1 ? "extruder" : "extruder" + (head - 1).ToString(CultureInfo.InvariantCulture);
        var lines = messages.SelectMany(m => m.Message.Split('\n').Select(l => (m.Time, Text: l.Trim()))).ToArray();
        var start = -1;
        string? opened = null, file = null;
        for (var i = 0; i < lines.Length; i++)
        {
            if (OpenedLine().Match(lines[i].Text) is { Success: true } o) opened = o.Groups[1].Value;
            else if (lines[i].Text.Contains("Exited to idle state", StringComparison.Ordinal)) opened = null;
            else if (StartLine().Match(lines[i].Text) is { Success: true } m && m.Groups[1].Value == name) { start = i; file = opened; }
        }
        if (start < 0) return null;
        for (var j = start + 1; j < lines.Length; j++)
        {
            var text = lines[j].Text;
            if (StartLine().IsMatch(text) || text.Contains("flow k is out of range", StringComparison.Ordinal)) return null;
            if (ResultLine().Match(text) is not { Success: true } result) continue;
            if (lines[j].Time is not { } time) return null;
            return double.TryParse(result.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var k) && double.IsFinite(k) ? (k, time, file) : null;
        }
        return null;
    }
}

/// <summary>Watches the polled machine state for flow calibration: when a head enters "flow calibrating" the console's last line
/// time is kept as T0; when it ends, the head's K, if this calibration produced one, is recorded with the filament of the print
/// this application sent. A calibration that was not followed (the application was closed, the connection was lost) is taken from
/// the console afterwards while the head still uses its K. A print this application did not send is not recorded.</summary>
public sealed class FlowCalibrationWatcher(FlowCalibrationStore store, FlowStartStore starts, Func<DateTimeOffset>? clock = null)
{
    private readonly Func<DateTimeOffset> clock = clock ?? (() => DateTimeOffset.UtcNow);

    public void Reset() { seen = false; head = null; t0 = null; file = null; filament = null; }
    private bool seen;
    private int? head;
    private DateTimeOffset? t0;
    private string? file;
    private HeadFilament? filament;

    public FlowCalibrationStore Store => store;
    public event Action<FlowCalibrationRecord>? Recorded;
    /// <summary>Raised after any watcher of this process wrote a record (views refresh; on the monitor's thread).</summary>
    public static event Action? AnyRecorded;

    public static FlowCalibrationWatcher Default() => new(FlowCalibrationStore.Default(), FlowStartStore.Default());

    /// <summary>One poll. Never throws for printer or file problems (they are logged); cancellation ends it.</summary>
    public async Task ObserveAsync(PrinterStatusSnapshot status, string printer, Func<CancellationToken, Task<ImmutableArray<ConsoleMessage>>> readConsole, CancellationToken ct,
        string? printerHost = null)
    {
        var now = FlowCalibrationConsole.HeadOf(status.MachineAction);
        var first = !seen;
        seen = true;
        if (first && now is null) { await CatchUpAsync(status, printer, printerHost, readConsole, ct).ConfigureAwait(false); return; }
        if (now == head) return;
        var (ended, endedT0, endedFile, endedFilament) = (head, t0, file, filament);
        head = now; t0 = null; file = null; filament = null;
        if (now is { } entered && !first)
        {
            file = status.Filename;
            filament = status.Filaments.FirstOrDefault(f => f.Head == entered - 1);
            var console = await ReadAsync(readConsole, ct).ConfigureAwait(false);
            if (console is { } lines) t0 = lines.Select(l => l.Time).OfType<DateTimeOffset>().DefaultIfEmpty(DateTimeOffset.MinValue).Max();
            else Diagnostics.AppLog.Warning("flowcal", "console not read when head " + entered + " started calibrating; this calibration is not recorded");
        }
        if (first || (ended is not null && endedT0 is null))
            await CatchUpAsync(status, printer, printerHost, readConsole, ct).ConfigureAwait(false);
        else if (ended is { } h && endedT0 is { } since)
            // Only the file seen when the head started: a job that changed meanwhile must not lend its record.
            await RecordAsync(h, since, endedFile, endedFilament, printer, printerHost, readConsole, ct).ConfigureAwait(false);
    }

    /// <summary>Records the calibrations of the console that were not followed. Only those that still hold: the head uses the
    /// measured K, so the filament the printer reports now is the one that was calibrated.</summary>
    private async Task CatchUpAsync(PrinterStatusSnapshot status, string printer, string? printerHost, Func<CancellationToken, Task<ImmutableArray<ConsoleMessage>>> readConsole,
        CancellationToken ct)
    {
        var heads = Enumerable.Range(0, PrinterStatusSnapshot.MaximumHeads).Where(h => FlowCalibrationConsole.HeadOf(status.MachineAction) != h + 1)
            .Select(h => (Head: h + 1, K: status.Heater(PrinterStatusSnapshot.HeaterObjectOf(h))?.PressureAdvance)).Where(x => x.K is not null).ToArray();
        if (heads.Length == 0 || store.Load() is not { IsSuccess: true, Value: { } file }) return;
        if (await ReadAsync(readConsole, ct).ConfigureAwait(false) is not { } console) return;
        foreach (var (h, k) in heads)
            if (FlowCalibrationConsole.FindLast(console, h) is { File: { } printing } found && FlowCalibrationState.SameK(found.K, k!.Value)
                && !file.Records.Any(r => r.Printer == printer && r.Head == h && r.K == found.K && r.ConsoleTime == Utc(found.Time)))
                await AddAsync(h, (found.K, found.Time), found.Time, printing, status.Filament(h - 1), printer, printerHost, ct).ConfigureAwait(false);
    }

    private static string Utc(DateTimeOffset time) => time.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    private async Task RecordAsync(int h, DateTimeOffset since, string? printing, HeadFilament? printerFilament, string printer, string? printerHost,
        Func<CancellationToken, Task<ImmutableArray<ConsoleMessage>>> readConsole, CancellationToken ct)
    {
        if (await ReadAsync(readConsole, ct).ConfigureAwait(false) is not { } console)
        { Diagnostics.AppLog.Warning("flowcal", "console not read after head " + h + " calibrated; not recorded"); return; }
        if (FlowCalibrationConsole.FindK(console, h, since) is not { } found)
        { Diagnostics.AppLog.Info("flowcal", "head " + h + ": no new calibration result in the console; not recorded"); return; }
        await AddAsync(h, found, clock(), printing, printerFilament, printer, printerHost, ct).ConfigureAwait(false);
    }

    private async Task AddAsync(int h, (double K, DateTimeOffset Time) found, DateTimeOffset recordedAt, string? printing, HeadFilament? printerFilament, string printer,
        string? printerHost, CancellationToken ct)
    {
        if (starts.Find(printing, printerHost) is not { } start || start.Heads.FirstOrDefault(x => x.Head == h) is not { Slots.Length: > 0 } mapped)
        { Diagnostics.AppLog.Info("flowcal", "head " + h + ": the print was not sent by this application or the head is not in its record; not recorded"); return; }
        // Several slots on the head: only when they share the preset and its K (else the calibrated one is unknown).
        if (mapped.Slots.Any(s => s.Preset.Length == 0) || mapped.Slots.Select(s => (s.Preset, s.PressureAdvance)).Distinct().Count() != 1)
        { Diagnostics.AppLog.Info("flowcal", "head " + h + ": slots with different presets; not recorded"); return; }
        var slot = mapped.Slots[0];
        var record = new FlowCalibrationRecord(Utc(recordedAt), printer, h, found.K, slot.Preset,
            string.Join(", ", mapped.Slots.Select(s => s.Colour).Distinct()), slot.PressureAdvance, new(mapped.NozzleDiameter ?? 0, mapped.VolumeType), start.RemoteFileName)
        {
            PresetEnabled = slot.Enabled, ConsoleTime = Utc(found.Time), PrinterFilament = FlowPrinterFilament.Of(printerFilament),
        };
        var added = await store.AddAsync(record, ct).ConfigureAwait(false);
        if (!added.IsSuccess) { Diagnostics.AppLog.Warning("flowcal", "record not written: " + added.ErrorCode + " " + added.Message); return; }
        try { Recorded?.Invoke(record); AnyRecorded?.Invoke(); }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { Diagnostics.AppLog.Warning("flowcal", ex.Message); }
    }

    private static async Task<ImmutableArray<ConsoleMessage>?> ReadAsync(Func<CancellationToken, Task<ImmutableArray<ConsoleMessage>>> read, CancellationToken ct)
    {
        try { return await read(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or IOException or JsonException or OperationCanceledException
            or InvalidOperationException)
        { Diagnostics.AppLog.Warning("flowcal", "console read failed: " + ex.GetType().Name + ": " + ex.Message); return null; }
    }
}
