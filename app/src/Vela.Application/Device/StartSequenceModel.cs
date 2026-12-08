using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Vela.Application.Device;

/// <summary>Where the start options of a job were read from: the printer's own <c>print_task_config</c> while the job runs, the
/// record this app wrote when it sent the job, the <c>SDCARD_PRINT_FILE_WITH_PARAMETERS</c> line in the printer console, or
/// nothing (assumed off).</summary>
public enum PrintStartFlagsSource { Printer, Sent, Console, Assumed }

/// <summary>Start options that change the start-sequence length: flow calibration (one calibration per used head: the U1
/// firmware skips heads not in extruders_used) and auto bed leveling.</summary>
public sealed record PrintStartFlags(bool FlowCalibrate, int CalibratedHeads, bool BedLevel, PrintStartFlagsSource Source)
{
    public static PrintStartFlags AssumedOff { get; } = new(false, 0, false, PrintStartFlagsSource.Assumed);
}

/// <summary>One finished job of <c>server/history/list</c>: file, printer start time (Unix s) and its start-sequence length
/// (total_duration − print_duration; U1 print_duration starts at the first layer).</summary>
public sealed record HistoryJobStart(string? Filename, double? StartTime, double StartSeconds);

/// <summary>Start-sequence length of one printer: the plain start (no flow calibration) plus a time per calibrated head when
/// flow calibration is on. <see cref="BaseSeconds"/> is learned from plain starts in the printer history; it is the time before
/// print_duration starts (the first extrusion, which the U1 start G-code reaches part-way through the start sequence), so it is
/// only used without a time table. The per-head time is not learned: the calibration extrudes, so print_duration starts inside
/// it and total − print says nothing about its length; it stays <see cref="DefaultCalibrationSecondsPerHead"/>. Starts with
/// auto leveling or calibration on are not in the pool.</summary>
public sealed record StartSequenceModel(double BaseSeconds, double CalibrationSecondsPerHead, int BaseSamples, int CalibrationSamples)
{
    /// <summary>Plain start without history (nine U1 prints: 212–245 s, median 229).</summary>
    public const double DefaultBaseSeconds = DeviceInfo.DefaultStartSequenceSeconds;
    /// <summary>Flow calibration of one head before any calibrated print is in the history, from the U1 firmware routine: head swap
    /// 4.5 s + heating 140→255 °C 18 s + four measurements of 40 s + cooling to 170 °C and the cut / wipe moves 43 s ≈ 225 s.
    /// Confirmed on a real print (about 227 s per head). The printer history cannot learn it; revise here when new prints say
    /// otherwise.</summary>
    public const double DefaultCalibrationSecondsPerHead = 225;
    public const int MaximumSamples = 10;

    public static StartSequenceModel Default { get; } = new(DefaultBaseSeconds, DefaultCalibrationSecondsPerHead, 0, 0);

    public double CalibrationSeconds(bool flowCalibrate, int heads) => flowCalibrate ? Math.Max(0, heads) * CalibrationSecondsPerHead : 0;

    public double Seconds(PrintStartFlags? flags) => BaseSeconds + (flags is { } f ? CalibrationSeconds(f.FlowCalibrate, f.CalibratedHeads) : 0);

    /// <summary>Learns from <c>server/history/list</c> (newest first): completed jobs that printed. <paramref name="flagsOf"/>
    /// gives each job's start options; a job without (null) counts as plain (assumed off).</summary>
    public static StartSequenceModel Learn(JsonElement history, Func<HistoryJobStart, PrintStartFlags?>? flagsOf = null)
    {
        if (history.ValueKind != JsonValueKind.Object || !history.TryGetProperty("jobs", out var jobs) || jobs.ValueKind != JsonValueKind.Array) return Default;
        var plain = new List<double>();
        foreach (var job in jobs.EnumerateArray())
        {
            if (plain.Count >= MaximumSamples) break;
            if (job.ValueKind != JsonValueKind.Object || Text(job, "status") != "completed") continue;
            if (Number(job, "print_duration") is not { } print || Number(job, "total_duration") is not { } total) continue;
            if (print <= 0 || total <= print) continue;
            var sample = new HistoryJobStart(Text(job, "filename"), Number(job, "start_time"), total - print);
            var flags = flagsOf?.Invoke(sample) ?? PrintStartFlags.AssumedOff;
            if (flags.BedLevel) continue;
            if (!flags.FlowCalibrate && plain.Count < MaximumSamples) plain.Add(sample.StartSeconds);
        }
        return new(plain.Count > 0 ? Median(plain) : DefaultBaseSeconds, DefaultCalibrationSecondsPerHead, plain.Count, 0);
    }

    private static double Median(List<double> values)
    {
        values.Sort();
        int n = values.Count;
        return n % 2 == 1 ? values[n / 2] : (values[n / 2 - 1] + values[n / 2]) / 2;
    }

    private static string? Text(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } s ? s : null;

    private static double? Number(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var n) && double.IsFinite(n) ? n : null;
}

/// <summary>One <c>SDCARD_PRINT_FILE_WITH_PARAMETERS</c> start request seen in the printer console: the start request of the
/// Moonraker print API and of this app.</summary>
public sealed record ConsoleStartCommand(DateTimeOffset? Time, string Filename, PrintStartFlags Flags);

public static partial class ConsoleStartCommands
{
    public const string Command = "SDCARD_PRINT_FILE_WITH_PARAMETERS";
    public static readonly TimeSpan MaximumLead = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan MaximumLag = TimeSpan.FromMinutes(1);

    [GeneratedRegex("([A-Z_]+)=\"([^\"]*)\"", RegexOptions.CultureInvariant)] private static partial Regex Parameter();
    [GeneratedRegex("\\[\\s*(\\d+)\\s*,\\s*(\\d+)\\s*\\]", RegexOptions.CultureInvariant)] private static partial Regex MapPair();

    public static ImmutableArray<ConsoleStartCommand> Parse(IEnumerable<ConsoleMessage> messages)
    {
        var builder = ImmutableArray.CreateBuilder<ConsoleStartCommand>();
        foreach (var message in messages)
        {
            if (message.Type != "command") continue;
            foreach (var raw in message.Message.Split('\n'))
                if (ParseLine(raw.Trim()) is { } flags) builder.Add(new(message.Time, flags.Filename, flags.Flags));
        }
        return builder.ToImmutable();
    }

    /// <summary>FILENAME, FLOW_CALIBRATE, BED_LEVEL, MAP_TABLE ([[filament, head], …]) and the optional FLOW_CALIBRATE_EXTRUDERS (as
    /// the U1 firmware reads them). Calibrated heads = the distinct mapped heads, limited to FLOW_CALIBRATE_EXTRUDERS when given.</summary>
    public static (string Filename, PrintStartFlags Flags)? ParseLine(string line)
    {
        if (!line.StartsWith(Command + " ", StringComparison.Ordinal)) return null;
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match m in Parameter().Matches(line)) values.TryAdd(m.Groups[1].Value, m.Groups[2].Value);
        if (!values.TryGetValue("FILENAME", out var file) || file.Length == 0) return null;
        bool On(string key) => values.TryGetValue(key, out var v) && v.Trim() == "1";
        var heads = new SortedSet<int>();
        if (values.TryGetValue("MAP_TABLE", out var table))
            foreach (Match m in MapPair().Matches(table))
                if (int.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var head) && head is >= 0 and < PrinterStatusSnapshot.MaximumHeads) heads.Add(head);
        if (values.TryGetValue("FLOW_CALIBRATE_EXTRUDERS", out var only))
        {
            var allowed = only.Split(',', '[', ']', ' ').Select(s => int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var h) ? h : -1).ToHashSet();
            heads.IntersectWith(allowed);
        }
        return (file.TrimStart('/'), new PrintStartFlags(On("FLOW_CALIBRATE"), heads.Count, On("BED_LEVEL"), PrintStartFlagsSource.Console));
    }

    /// <summary>The newest start request of the job's file issued before the job started (within <see cref="MaximumLead"/>,
    /// allowing <see cref="MaximumLag"/>); null when the console no longer holds it.</summary>
    public static ConsoleStartCommand? Match(IReadOnlyList<ConsoleStartCommand> commands, HistoryJobStart job)
    {
        if (job.Filename is not { } file || job.StartTime is not { } start || commands.Count == 0) return null;
        var started = DateTimeOffset.FromUnixTimeMilliseconds((long)(start * 1000));
        file = file.TrimStart('/');
        return commands.Where(c => c.Time is { } t && c.Filename == file && t <= started + MaximumLag && t >= started - MaximumLead)
            .OrderByDescending(c => c.Time).FirstOrDefault();
    }
}
