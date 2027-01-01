using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Vela.Application.Device;
using Vela.Contracts;

namespace Vela.Application.Upload;

/// <summary>One project filament of the sliced file as the print dialog shows it.</summary>
public sealed record PrintJobFilament(int Index, string Type, string Color, double UsedGrams, double UsedMm)
{
    /// <summary>A filament is in the file when its grams or mm are above 0; only those are mapped.</summary>
    public bool Used => UsedGrams > 0 || UsedMm > 0;
}

/// <summary>What the print dialog knows about the current slice, read from the exact G-code file that is sent: the footer
/// statistics, the config block (<c>; filament_type</c>, <c>; filament_colour</c>) and the header's <c>; filament: a,b</c>
/// (filaments in print order, 1-based; the first is the initial tool). The time is the slice's normal-mode estimate.</summary>
public sealed record PrintJobSummary(ImmutableArray<PrintJobFilament> Filaments, double TotalGrams, double EstimatedSeconds, int InitialTool)
{
    public IEnumerable<PrintJobFilament> UsedFilaments => Filaments.Where(f => f.Used);

    public GcodeStartMesh StartMesh { get; init; } = GcodeStartMesh.None;

    public const int TailBytes = 2 * 1024 * 1024;
    public const int HeadBytes = 64 * 1024;

    public static KernelResult<PrintJobSummary> ReadGcode(string path, double normalSeconds)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var head = ReadText(stream, 0, (int)Math.Min(HeadBytes, stream.Length));
            long tailStart = Math.Max(0, stream.Length - TailBytes);
            var tail = ReadText(stream, tailStart, (int)(stream.Length - tailStart));
            stream.Position = 0;
            using var reader = new StreamReader(stream, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, bufferSize: 64 * 1024, leaveOpen: true);
            return new(ErrorCode.Success, Parse(head, tail, normalSeconds) with { StartMesh = GcodeStartMesh.Read(reader) });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, null, ex.Message); }
    }

    private static string ReadText(FileStream stream, long offset, int count)
    {
        var buffer = new byte[count];
        stream.Position = offset;
        int read = 0;
        while (read < count) { int n = stream.Read(buffer, read, count - read); if (n == 0) break; read += n; }
        return Encoding.UTF8.GetString(buffer, 0, read);
    }

    public static PrintJobSummary Parse(string head, string tail, double normalSeconds)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in tail.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (!line.StartsWith("; ", StringComparison.Ordinal)) continue;
            int eq = line.IndexOf(" = ", StringComparison.Ordinal);
            if (eq < 0) continue;
            values[line[2..eq]] = line[(eq + 3)..];
        }
        string[] List(string key, char separator) => values.TryGetValue(key, out var v) ? v.Split(separator).Select(x => x.Trim()).ToArray() : [];
        double Number(string text) => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d) && d > 0 ? d : 0;
        var types = List("filament_type", ';');
        var colours = List("filament_colour", ';').Select(x => FilamentSlots.Rgb(x) ?? x).ToArray();
        var grams = List("filament used [g]", ',');
        var mm = List("filament used [mm]", ',');
        int count = new[] { types.Length, colours.Length, grams.Length, mm.Length }.Max();
        var filaments = Enumerable.Range(0, count).Select(i => new PrintJobFilament(i, i < types.Length ? types[i] : "",
            i < colours.Length ? colours[i] : "", i < grams.Length ? Number(grams[i]) : 0, i < mm.Length ? Number(mm[i]) : 0)).ToImmutableArray();
        double total = values.TryGetValue("total filament used [g]", out var t) ? Number(t) : filaments.Sum(f => f.UsedGrams);
        int initial = -1;
        foreach (var raw in head.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (!line.StartsWith("; filament: ", StringComparison.Ordinal)) continue;
            var first = line["; filament: ".Length..].Split(',')[0].Trim();
            if (int.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out var oneBased) && oneBased >= 1 && oneBased <= count) initial = oneBased - 1;
            break;
        }
        if (initial < 0) initial = filaments.FirstOrDefault(f => f.Used)?.Index ?? 0;
        return new(filaments, total, double.IsFinite(normalSeconds) && normalSeconds > 0 ? normalSeconds : 0, initial);
    }
}

/// <summary>The uploaded file's name. As the original, it evaluates the process setting <c>filename_format</c> (U1 default
/// <c>{input_filename_base}_{filament_type[initial_tool]}_{print_time}.gcode</c>), then replaces a leftover {print_time} with a
/// short time, e.g. Object_1_PLA_1d0h32m. SliceCore evaluates the template and reports it ("outputName"); without it the name
/// is built from the project name.</summary>
public static class PrintFileName
{
    /// <summary>The base name without extension; the upload service appends "_&lt;job id&gt;.gcode" so a retried upload overwrites its
    /// own copy and the read-only reconciliation can find it. <paramref name="engineName"/> is the name SliceCore evaluated from
    /// filename_format (with its extension), or null.</summary>
    public static string Base(string projectBase, PrintJobSummary summary, string? engineName)
        => EngineBase(engineName, summary.EstimatedSeconds) ?? Base(projectBase, summary);

    /// <summary>The engine's name without its folder and .gcode extension, Moonraker-safe; a leftover statistics placeholder gets
    /// the estimate as in the original's dialog. Null when the engine gave none.</summary>
    public static string? EngineBase(string? engineName, double estimatedSeconds)
    {
        if (string.IsNullOrWhiteSpace(engineName)) return null;
        var name = engineName.Replace('\\', '/');
        name = name[(name.LastIndexOf('/') + 1)..];
        // Only ".gcode" is cut: the U1 prints .gcode files and the upload appends "_<job id>.gcode" anyway. A name the template
        // gives another extension, or a dot of its own (e.g. "-0.2mm", which the original counts as the extension), stays in the base.
        if (name.EndsWith(".gcode", StringComparison.OrdinalIgnoreCase)) name = name[..^".gcode".Length];
        if (estimatedSeconds > 0)
        {
            var time = ShortTime(estimatedSeconds);
            name = name.Replace("{print_time}", time, StringComparison.Ordinal).Replace("{normal_print_time}", time, StringComparison.Ordinal);
        }
        return Sanitize(name);
    }

    public static string Base(string projectBase, PrintJobSummary summary)
    {
        var type = summary.InitialTool >= 0 && summary.InitialTool < summary.Filaments.Length ? summary.Filaments[summary.InitialTool].Type : "";
        var parts = new List<string> { projectBase };
        if (type.Length > 0) parts.Add(type);
        if (summary.EstimatedSeconds > 0) parts.Add(ShortTime(summary.EstimatedSeconds));
        return Sanitize(string.Join("_", parts));
    }

    /// <summary>"1d0h32m", "2h5m", "20m55s", "9s" (minutes rounded when hours/days show).</summary>
    public static string ShortTime(double seconds)
    {
        float time = (float)seconds;
        int days = (int)(time / 86400f); time -= days * 86400f;
        int hours = (int)(time / 3600f); time -= hours * 3600f;
        int minutes = (int)(time / 60f); time -= minutes * 60f;
        int secs = (int)time;
        if (days + hours > 0 && secs >= 30 && ++minutes == 60) { minutes = 0; if (++hours == 24) { hours = 0; ++days; } }
        var c = CultureInfo.InvariantCulture;
        if (days > 0) return string.Format(c, "{0}d{1}h{2}m", days, hours, minutes);
        if (hours > 0) return string.Format(c, "{0}h{1}m", hours, minutes);
        if (minutes > 0) return string.Format(c, "{0}m{1}s", minutes, secs);
        if (secs >= 1) return string.Format(c, "{0}s", secs);
        return seconds > 0 ? "<1s" : "0s";
    }

    /// <summary>Not usable in a file name on the printer: what file systems refuse, and # and ;, where the firmware cuts the start
    /// command that carries the name.</summary>
    internal static bool IsUnsafe(char c) => char.IsControl(c) || c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' or '#' or ';';

    public static string Sanitize(string name)
    {
        var cleaned = new string(name.Select(c => IsUnsafe(c) ? '_' : c).ToArray()).Trim().TrimEnd('.').Trim();
        if (cleaned.Length > 100) cleaned = cleaned[..100].Trim();
        return cleaned.Length == 0 || cleaned is "." or ".." ? "plate" : cleaned;
    }
}

public sealed class NamedUploadSource(IControlledUploadSource inner, string projectName) : IControlledUploadSource
{
    public Guid SliceJobId => inner.SliceJobId;
    public string ProjectName { get; } = PrintFileName.Sanitize(projectName);
    public long Length => inner.Length;
    public KernelResult CheckCurrent() => inner.CheckCurrent();
    public Task<SafeOutputOutcome> SendThroughGateAsync(IControlledOutputTransport transport, CancellationToken cancellationToken)
        => inner.SendThroughGateAsync(transport, cancellationToken);
    public string RemoteFileName => MoonrakerControlledOutputTransport.RemoteFileName(ProjectName, SliceJobId);
}

/// <summary>Why a filament's head is not usable.</summary>
public enum HeadMappingIssue { None, Unmapped, EmptyHead, TypeMismatch }

/// <summary>Default head for a file filament. Merge point: the colour-match head picker (incl. mixed colours) implements this
/// interface and replaces <see cref="LixPrintHeadMapper"/>.</summary>
public interface IPrintHeadMapper
{
    int? DefaultHead(PrintJobFilament filament, IReadOnlyList<HeadFilament> heads);
}

/// <summary>Keeps the heads whose material matches (if none match, all heads), then the nearest colour by CIEDE2000, ties to the
/// lower head. The nozzle diameter / flow type filters pass when the printer does not report them, which the U1 status here does not.</summary>
public sealed class LixPrintHeadMapper : IPrintHeadMapper
{
    public static LixPrintHeadMapper Instance { get; } = new();

    public int? DefaultHead(PrintJobFilament filament, IReadOnlyList<HeadFilament> heads)
    {
        if (heads.Count == 0) return null;
        var candidates = heads.Where(h => PrintHeadMatch.TypeMatches(filament.Type, h)).ToList();
        if (candidates.Count == 0) candidates = heads.ToList();
        HeadFilament? best = null; double bestDistance = double.PositiveInfinity;
        foreach (var head in candidates)
        {
            double d = PrintHeadMatch.ColorDistance(filament.Color, head.ColorRgba);
            if (best is null || d < bestDistance || d == bestDistance && head.Head < best.Head) { best = head; bestDistance = d; }
        }
        return best?.Head;
    }
}

public static class PrintHeadMatch
{
    public static string Normalize(string? text) => text is null ? "" : new string(text.ToLowerInvariant().Where(c => c is not ('-' or '_' or ' ')).ToArray());

    public static bool TypeMatches(string fileType, HeadFilament head)
    {
        var file = Normalize(fileType);
        if (file.Length == 0) return false;
        var type = Normalize(head.Type);
        if (type.Length == 0) return false;
        if (file == type) return true;
        var sub = Normalize(head.SubType);
        if (sub.Length == 0 || sub == type) return false;
        return file == type + sub;
    }

    public static HeadMappingIssue Check(PrintJobFilament filament, HeadFilament? head)
    {
        if (head is null) return HeadMappingIssue.Unmapped;
        if (head.Present == false) return HeadMappingIssue.EmptyHead;
        return TypeMatches(filament.Type, head) ? HeadMappingIssue.None : HeadMappingIssue.TypeMismatch;
    }

    public static double ColorDistance(string? a, string? b)
    {
        var left = Colors(a); var right = Colors(b);
        if (left.Count == 0 || right.Count == 0) return double.PositiveInfinity;
        double best = double.PositiveInfinity;
        foreach (var x in left) foreach (var y in right) best = Math.Min(best, Ciede2000(Lab(x), Lab(y)));
        return best;
    }

    private static List<(int R, int G, int B)> Colors(string? text)
    {
        var list = new List<(int, int, int)>();
        if (string.IsNullOrWhiteSpace(text)) return list;
        foreach (var part in text.Split(';'))
        {
            var hex = part.Trim().TrimStart('#');
            if (hex.Length == 8) hex = hex[..6];
            if (hex.Length != 6 || !int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v)) continue;
            list.Add(((v >> 16) & 255, (v >> 8) & 255, v & 255));
        }
        return list;
    }

    public static (double L, double A, double B) Lab((int R, int G, int B) c)
    {
        static double Linear(int v) { double s = v / 255.0; return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4); }
        double r = Linear(c.R), g = Linear(c.G), b = Linear(c.B);
        double x = (r * 0.4124 + g * 0.3576 + b * 0.1805) / 0.95047, y = r * 0.2126 + g * 0.7152 + b * 0.0722, z = (r * 0.0193 + g * 0.1192 + b * 0.9505) / 1.08883;
        static double F(double t) => t > 0.008856 ? Math.Cbrt(t) : 7.787 * t + 16.0 / 116;
        double fx = F(x), fy = F(y), fz = F(z);
        return (116 * fy - 16, 500 * (fx - fy), 200 * (fy - fz));
    }

    public static double Ciede2000((double L, double A, double B) p, (double L, double A, double B) q)
    {
        double c1 = Math.Sqrt(p.A * p.A + p.B * p.B), c2 = Math.Sqrt(q.A * q.A + q.B * q.B), cMean = (c1 + c2) / 2;
        double g = 0.5 * (1 - Math.Sqrt(Math.Pow(cMean, 7) / (Math.Pow(cMean, 7) + Math.Pow(25, 7))));
        double a1 = (1 + g) * p.A, a2 = (1 + g) * q.A;
        double cp1 = Math.Sqrt(a1 * a1 + p.B * p.B), cp2 = Math.Sqrt(a2 * a2 + q.B * q.B);
        double h1 = a1 == 0 && p.B == 0 ? 0 : Math.Atan2(p.B, a1); if (h1 < 0) h1 += 2 * Math.PI;
        double h2 = a2 == 0 && q.B == 0 ? 0 : Math.Atan2(q.B, a2); if (h2 < 0) h2 += 2 * Math.PI;
        double dL = q.L - p.L, dC = cp2 - cp1, dh = 0;
        if (cp1 * cp2 != 0) { dh = h2 - h1; if (dh > Math.PI) dh -= 2 * Math.PI; else if (dh < -Math.PI) dh += 2 * Math.PI; }
        double dH = 2 * Math.Sqrt(cp1 * cp2) * Math.Sin(dh / 2);
        double lMean = (p.L + q.L) / 2, cpMean = (cp1 + cp2) / 2, hMean = h1 + h2;
        if (cp1 * cp2 != 0) { hMean = Math.Abs(h1 - h2) <= Math.PI ? (h1 + h2) / 2 : (h1 + h2 + 2 * Math.PI) / 2; if (hMean > 2 * Math.PI) hMean -= 2 * Math.PI; }
        double t = 1 - 0.17 * Math.Cos(hMean - Math.PI / 6) + 0.24 * Math.Cos(2 * hMean) + 0.32 * Math.Cos(3 * hMean + Math.PI / 30) - 0.20 * Math.Cos(4 * hMean - 63 * Math.PI / 180);
        double sl = 1 + 0.015 * Math.Pow(lMean - 50, 2) / Math.Sqrt(20 + Math.Pow(lMean - 50, 2));
        double sc = 1 + 0.045 * cpMean, sh = 1 + 0.015 * cpMean * t;
        double rt = -2 * Math.Sqrt(Math.Pow(cpMean, 7) / (Math.Pow(cpMean, 7) + Math.Pow(25, 7))) * Math.Sin(Math.PI / 3 * Math.Exp(-Math.Pow((hMean * 180 / Math.PI - 275) / 25, 2)));
        return Math.Sqrt(Math.Pow(dL / sl, 2) + Math.Pow(dC / sc, 2) + Math.Pow(dH / sh, 2) + rt * (dC / sc) * (dH / sh));
    }
}

/// <summary>The three preference switches of the print dialog (bed_level, flow_calibrate, time_lapse_camera); all start off.</summary>
public sealed record PrintPreferences(bool BedLevel, bool FlowCalibrate, bool TimeLapse)
{
    public static PrintPreferences Default { get; } = new(false, false, false);

    /// <summary>Heads the user left out of the flow calibration of this print, bit h = head h. 0: every head the print uses, so a
    /// head the mapping starts to use later is calibrated too.</summary>
    public int SkippedCalibrationHeads { get; init; }

    /// <summary>Which head goes on when one runs out; the default leaves it to the printer and changes none of its settings.</summary>
    public Device.Control.RefillChoices Refill { get; init; }

    /// <summary>The heads to calibrate, of those the print uses (0-based).</summary>
    public int[] CalibratedHeads(IEnumerable<int> usedHeads) =>
        FlowCalibrate ? [.. usedHeads.Distinct().Where(h => (SkippedCalibrationHeads >> h & 1) == 0).Order()] : [];
}

/// <summary>The start G-code's bed mesh as the U1 time model counts it (the first <c>BED_MESH_CALIBRATE … PROBE_COUNT=x,y</c>
/// before the first <c>;LAYER_CHANGE</c>; 0 points when no line names a count) and whether the file's estimate is that model
/// (<c>; u1tco_switches = …u1tco_time_model=1…</c> in the header).</summary>
public sealed record GcodeStartMesh(bool HasMeshCommand, int ProbePoints, bool U1TimeModel)
{
    public static GcodeStartMesh None { get; } = new(false, 0, false);
    public const int MaximumLines = 200_000;

    public static GcodeStartMesh Read(TextReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        bool mesh = false, timeModel = false; int points = 0;
        for (int n = 0; n < MaximumLines && reader.ReadLine() is { } raw; n++)
        {
            var line = raw.TrimStart();
            if (line.StartsWith(";LAYER_CHANGE", StringComparison.Ordinal)) break;
            if (line.StartsWith("; u1tco_switches = ", StringComparison.Ordinal))
                timeModel = line.Split(';', StringSplitOptions.TrimEntries).Any(p => p == "u1tco_time_model=1" || p.EndsWith(" u1tco_time_model=1", StringComparison.Ordinal));
            else if (line.StartsWith("BED_MESH_CALIBRATE", StringComparison.Ordinal))
            {
                mesh = true;
                int at = line.IndexOf("PROBE_COUNT=", StringComparison.Ordinal);
                if (points == 0 && at >= 0)
                {
                    var xy = line[(at + "PROBE_COUNT=".Length)..].Split(' ', ';')[0].Split(',');
                    if (xy.Length == 2 && int.TryParse(xy[0], NumberStyles.None, CultureInfo.InvariantCulture, out var nx)
                        && int.TryParse(xy[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ny)) points = nx * ny;
                }
            }
        }
        return new(mesh, points, timeModel);
    }
}

/// <summary>The bed mesh part of the start sequence. The U1 time model counts the start as the send dialog's default (auto
/// leveling off): start = the table's base, whatever mesh the file names. The U1 firmware runs <c>BED_MESH_CALIBRATE</c> during
/// a print only when the start request turned auto leveling on (otherwise it answers "print_task_config configuration does not
/// do auto-leveling"). So: leveling off adds nothing beyond the base, leveling on adds every probe point.</summary>
public sealed record StartMeshTime(double SecondsPerProbePoint, int OfficialProbePoints)
{
    /// <summary>calibration_v1.json start_sequence defaults (1.06 s per point, 11 x 11 official points).</summary>
    public static StartMeshTime Default { get; } = new(1.06, 121);

    public static StartMeshTime FromCalibration(byte[]? calibrationUtf8)
    {
        if (calibrationUtf8 is null) return Default;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(calibrationUtf8);
            if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object
                || !document.RootElement.TryGetProperty("start_sequence", out var start) || start.ValueKind != System.Text.Json.JsonValueKind.Object) return Default;
            double perPoint = start.TryGetProperty("mesh_probe_point_s", out var p) && p.ValueKind == System.Text.Json.JsonValueKind.Number
                && p.GetDouble() is >= 0 and var v && double.IsFinite(v) ? v : Default.SecondsPerProbePoint;
            int official = Default.OfficialProbePoints;
            if (start.TryGetProperty("official_probe_count", out var count) && count.ValueKind == System.Text.Json.JsonValueKind.Array && count.GetArrayLength() == 2
                && count[0].TryGetInt32(out var x) && count[1].TryGetInt32(out var y) && x > 0 && y > 0) official = x * y;
            return new(perPoint, official);
        }
        catch (System.Text.Json.JsonException) { return Default; }
    }

    /// <summary>What auto leveling changes against the file's estimate: no estimate holds mesh time, so leveling on adds the file's
    /// points × per point and leveling off adds nothing. No <c>BED_MESH_CALIBRATE</c>: nothing to run. A file sliced by an older
    /// time model with "only the printed area" still holds (points − official) × per point; it cannot be told apart and keeps that
    /// shortfall.</summary>
    public double Adjustment(GcodeStartMesh mesh, bool bedLevel)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        return bedLevel ? Points(mesh) * SecondsPerProbePoint : 0;
    }

    public int Points(GcodeStartMesh mesh) => mesh.HasMeshCommand ? mesh.ProbePoints > 0 ? mesh.ProbePoints : OfficialProbePoints : 0;
}

public readonly record struct FilamentHead(int Filament, int Head);

/// <summary>The print dialog's time: the slice estimate plus the firmware's flow calibration when the switch is on, one per chosen
/// head the mapping uses (only heads in extruders_used), and the bed mesh as auto leveling decides (<see cref="StartMeshTime"/>). The
/// per-head time is the printer's learned value (<see cref="StartSequenceModel"/>). Changing the switches recomputes it without
/// slicing again.</summary>
public static class PrintDialogTime
{
    public sealed record Result(double TotalSeconds, double CalibrationSeconds, int Heads, double LevelingSeconds, int ProbePoints);

    /// <returns>Total (0 when the slice has no estimate), the calibration and leveling parts, heads calibrated and points probed.</returns>
    public static Result Estimate(PrintJobSummary summary, IReadOnlyDictionary<int, int?> map, PrintPreferences preferences,
        StartSequenceModel? model, StartMeshTime? mesh)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        var (_, calibration, heads) = Estimate(summary, map, preferences.FlowCalibrate, model, preferences.SkippedCalibrationHeads);
        var time = mesh ?? StartMeshTime.Default;
        double leveling = time.Adjustment(summary.StartMesh, preferences.BedLevel);
        int points = preferences.BedLevel ? time.Points(summary.StartMesh) : 0;
        return new(summary.EstimatedSeconds > 0 ? Math.Max(0, summary.EstimatedSeconds + calibration + leveling) : 0, calibration, heads, leveling, points);
    }

    /// <returns>Total (0 when the slice has no estimate), the calibration part and the number of heads it covers.</returns>
    public static (double TotalSeconds, double CalibrationSeconds, int Heads) Estimate(PrintJobSummary summary, IReadOnlyDictionary<int, int?> map,
        bool flowCalibrate, StartSequenceModel? model, int skippedHeads = 0)
    {
        ArgumentNullException.ThrowIfNull(summary); ArgumentNullException.ThrowIfNull(map);
        int heads = summary.UsedFilaments.Select(f => map.TryGetValue(f.Index, out var h) ? h : null).OfType<int>().Distinct().Count(h => (skippedHeads >> h & 1) == 0);
        double calibration = (model ?? StartSequenceModel.Default).CalibrationSeconds(flowCalibrate, heads);
        return (summary.EstimatedSeconds > 0 ? summary.EstimatedSeconds + calibration : 0, calibration, heads);
    }
}

/// <summary>The exact printer requests of the print dialog (firmware ≥ 1.3.0 branch).</summary>
public static class PrintStartCommands
{
    /// <summary>Sent with printer.gcode.script before the upload: one <c>SET_PRINT_EXTRUDER_MAP CONFIG_EXTRUDER=f MAP_EXTRUDER=h</c>
    /// per mapped filament, <c>SET_PRINT_USED_EXTRUDERS EXTRUDERS=</c> the distinct heads, then <c>SET_PRINT_PREFERENCE KEY=k VALUE=0|1</c>
    /// per switch, and only when the user chose the head that goes on after one ran out,
    /// <c>SET_PRINT_PREFERENCES AUTO_REPLENISH_FILAMENT=0</c>: the app does that refill then. The U1 2.0 Klipper has no SET_PRINT_PREFERENCE and only answers "Unknown command"; the switches take effect
    /// through the start request.</summary>
    public static string PrePrintScript(IReadOnlyList<FilamentHead> map, PrintPreferences preferences)
    {
        var c = CultureInfo.InvariantCulture;
        var text = new StringBuilder();
        foreach (var m in map) text.Append("SET_PRINT_EXTRUDER_MAP CONFIG_EXTRUDER=").Append(m.Filament.ToString(c)).Append(" MAP_EXTRUDER=").Append(m.Head.ToString(c)).Append('\n');
        if (map.Count > 0) text.Append("SET_PRINT_USED_EXTRUDERS EXTRUDERS=").Append(string.Join(",", map.Select(m => m.Head).Distinct().Select(h => h.ToString(c)))).Append('\n');
        text.Append(string.Join("\n", Switches(preferences).Select(s => "SET_PRINT_PREFERENCE KEY=" + s.Key + " VALUE=" + s.Value.ToString(c))));
        if (preferences.Refill.AnyFor(map.Select(m => m.Head))) text.Append("\nSET_PRINT_PREFERENCES AUTO_REPLENISH_FILAMENT=0");
        return text.ToString();
    }

    /// <summary>Order: bed_level, flow_calibrate, time_lapse_camera.</summary>
    public static IReadOnlyList<KeyValuePair<string, int>> Switches(PrintPreferences p) =>
        [new("bed_level", p.BedLevel ? 1 : 0), new("flow_calibrate", p.FlowCalibrate ? 1 : 0), new("time_lapse_camera", p.TimeLapse ? 1 : 0)];

    /// <summary>Params of <c>server.files.start_local_print</c>. The U1 Moonraker turns them into <c>SDCARD_PRINT_FILE_WITH_PARAMETERS
    /// FILENAME="path" BED_LEVEL="0" FLOW_CALIBRATE="0" TIME_LAPSE_CAMERA="0" MAP_TABLE="[[0, 1]]"</c> plus the file metadata. With flow
    /// calibration on, <c>FLOW_CALIBRATE_EXTRUDERS="[0, 2]"</c> names the heads to calibrate (0-based; the firmware takes every used head
    /// without it).</summary>
    public static JsonObject StartLocalPrintParams(string path, PrintPreferences preferences, IReadOnlyList<FilamentHead> map)
    {
        var options = new JsonObject();
        foreach (var s in Switches(preferences)) options[s.Key] = s.Value;
        var table = new JsonArray();
        foreach (var m in map) table.Add(new JsonArray(m.Filament, m.Head));
        options["map_table"] = table;
        if (preferences.FlowCalibrate) options["flow_calibrate_extruders"] = new JsonArray([.. preferences.CalibratedHeads(map.Select(m => m.Head)).Select(h => (JsonNode)h)]);
        var extension = Path.GetExtension(path).TrimStart('.');
        return new JsonObject
        {
            ["type"] = extension.Length == 0 ? "gcode" : extension,
            ["path"] = path,
            ["print_plate"] = 1,
            ["options"] = options,
            ["extra_info"] = new JsonObject { ["print_task_id"] = "" },
        };
    }
}

public enum PrintSendBlock
{
    None, Sending, NoSlice, SliceChanged, VerdictBlocked, NoFilamentUsed, NoPrinter, Disconnected, Stale, NotReady, PrintActive,
    StateUnknown, Busy, HeadsUnknown, Unmapped, EmptyHead, TypeMismatch,
}

public sealed record PrintSendCheck(PrintSendBlock Block, string Detail)
{
    public bool CanSend => Block == PrintSendBlock.None;
    public static PrintSendCheck Ok { get; } = new(PrintSendBlock.None, "ok");
}

/// <summary>The single decision whether the print dialog may send and start (safety). Pure: same inputs, same answer. Every used
/// filament mapped, no mismatch, printer online with its filament config; also the printer must be idle, the status fresh, the
/// slice current and the safe-output verdict of this slice not blocked.</summary>
public static class PrintSendGate
{
    public static readonly TimeSpan MaximumStatusAge = TimeSpan.FromSeconds(10);

    public static PrintSendCheck Evaluate(PrintJobSummary? summary, IReadOnlyDictionary<int, int?> map, DeviceSnapshot? snapshot,
        PrinterAddress? address, DateTimeOffset now, bool sliceCurrent, bool verdictBlocked, bool sending = false)
    {
        ArgumentNullException.ThrowIfNull(map);
        if (sending) return new(PrintSendBlock.Sending, "sending");
        if (summary is null) return new(PrintSendBlock.NoSlice, "no slice");
        if (!sliceCurrent) return new(PrintSendBlock.SliceChanged, "the slice is no longer current");
        if (verdictBlocked) return new(PrintSendBlock.VerdictBlocked, "the safety check blocked this slice");
        var used = summary.UsedFilaments.ToList();
        if (used.Count == 0) return new(PrintSendBlock.NoFilamentUsed, "the slice uses no filament");
        if (address is null) return new(PrintSendBlock.NoPrinter, "no printer address");
        if (snapshot is null || snapshot.Address != address || snapshot.Connection != DeviceConnectionState.Connected || snapshot.Status is not { } status)
            return new(PrintSendBlock.Disconnected, "printer not connected");
        if (snapshot.LastUpdate is not { } at || now - at > MaximumStatusAge || at - now > MaximumStatusAge)
            return new(PrintSendBlock.Stale, "printer status is out of date");
        if (status.KlippyState != "ready") return new(PrintSendBlock.NotReady, "Klipper is not ready (" + (status.KlippyState ?? "unknown") + ")");
        if (status.IsJobActive) return new(PrintSendBlock.PrintActive, "a print is running or paused");
        if (status.State == PrintJobState.Unknown) return new(PrintSendBlock.StateUnknown, "print state unknown");
        if (status.IdleState == "Printing" || status.MachineMainState is { } main && main != 0 || status.MachineAction is { } action && action != 0)
            return new(PrintSendBlock.Busy, "the printer is busy");
        if (status.Filaments.IsDefaultOrEmpty) return new(PrintSendBlock.HeadsUnknown, "the printer reported no head filaments");
        foreach (var f in used)
            if (!map.TryGetValue(f.Index, out var h) || h is null) return new(PrintSendBlock.Unmapped, "filament " + (f.Index + 1).ToString(CultureInfo.InvariantCulture) + " has no head");
        foreach (var f in used)
        {
            var issue = PrintHeadMatch.Check(f, status.Filament(map[f.Index]!.Value));
            if (issue == HeadMappingIssue.Unmapped) return new(PrintSendBlock.Unmapped, "filament " + (f.Index + 1).ToString(CultureInfo.InvariantCulture) + " has no head");
            if (issue == HeadMappingIssue.EmptyHead) return new(PrintSendBlock.EmptyHead, "head " + (map[f.Index]!.Value + 1).ToString(CultureInfo.InvariantCulture) + " is empty");
            if (issue == HeadMappingIssue.TypeMismatch) return new(PrintSendBlock.TypeMismatch, "filament " + (f.Index + 1).ToString(CultureInfo.InvariantCulture) + " type differs from its head");
        }
        return PrintSendCheck.Ok;
    }

    public static IReadOnlyList<FilamentHead> SentMap(PrintJobSummary summary, IReadOnlyDictionary<int, int?> map) =>
        summary.UsedFilaments.Where(f => map.TryGetValue(f.Index, out var h) && h is not null).Select(f => new FilamentHead(f.Index, map[f.Index]!.Value)).ToArray();
}
