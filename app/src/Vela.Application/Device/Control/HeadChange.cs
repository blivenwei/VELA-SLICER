using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Vela.Application.Upload;

namespace Vela.Application.Device.Control;

/// <summary>A filament of the running file (0-based index and material) and the head it is printed with from now on.</summary>
public sealed record HeadAssignment(int Filament, string Type, int Head);

/// <summary>Everything a head change of a paused print writes back (D-DEV-007 3.2). The printer refuses a new head mapping while a file
/// is printing or paused, and selecting the file again forgets its parts and layers: they are taken from the status the print paused
/// with, so the same plan can be sent again after a failure.</summary>
public sealed record HeadChangePlan(string File, long FileSize, long Position, ImmutableArray<HeadAssignment> Heads, int? ActiveFilament,
    ImmutableArray<int> Before, PausedHeads Paused, int? CurrentLayer, int? TotalLayers, ImmutableArray<PrintPart> Parts, string? CurrentPart)
{
    /// <summary>Longest G-code sent in one request; parts with longer outlines are described by their bounding box.</summary>
    public const int MaximumScriptLength = 24000;

    /// <summary>Null when the status lacks what a change needs (not paused on a U1, no file position).</summary>
    public static HeadChangePlan? Create(PrinterStatusSnapshot status, IEnumerable<HeadAssignment> heads, int? activeFilament)
    {
        ArgumentNullException.ThrowIfNull(status);
        return status is { State: PrintJobState.Paused, Filename: { } file, FileSize: { } size, FilePosition: { } position, PausedHeads: { } paused } && !status.ExtruderMap.IsDefaultOrEmpty
            ? new(file, size, position, [.. heads.OrderBy(h => h.Filament)], activeFilament, status.ExtruderMap, paused, status.CurrentLayer, status.TotalLayers, status.Parts, status.CurrentPart) : null;
    }

    private int HeadBefore(HeadAssignment a) => a.Filament < Before.Length ? Before[a.Filament] : a.Filament;
    public bool Changes => Heads.Any(a => HeadBefore(a) != a.Head);
    public IEnumerable<HeadAssignment> Changed => Heads.Where(a => HeadBefore(a) != a.Head);

    /// <summary>The filaments printed with the head in use when the print paused.</summary>
    private IEnumerable<HeadAssignment> OnActiveHead => Heads.Where(a => HeadBefore(a) == Paused.Head);

    /// <summary>The filament in use must be known only when the filaments sharing its head go to different ones.</summary>
    public bool NeedsActiveFilament => ActiveFilament is null && OnActiveHead.Select(a => a.Head).Distinct().Skip(1).Any();

    /// <summary>The head the print goes on with; null when the filament in use is not known.</summary>
    public int? ActiveHead => NeedsActiveFilament ? null
        : ActiveFilament is { } f && OnActiveHead.FirstOrDefault(a => a.Filament == f) is { } active ? active.Head
        : OnActiveHead.FirstOrDefault()?.Head;

    /// <summary>The temperatures to go on with: a head takes over the highest one of the heads its filaments come from (the file's own
    /// temperatures; the material is the same), a head without a filament goes off.</summary>
    public double[] Temperatures() => [.. Enumerable.Range(0, PrinterStatusSnapshot.MaximumHeads)
        .Select(h => Heads.Where(a => a.Head == h).Select(a => Paused.Temperatures[HeadBefore(a)]).DefaultIfEmpty(0).Max())];

    /// <summary>The commands, in this order: select the same file (the printer is then not printing), the mapping, the parts and the
    /// layers, what the resume macro goes on with, the file position, and start + pause: the pause is set before the first line is
    /// read, so the printer is paused again without having moved.</summary>
    public string Script()
    {
        var text = Compose(outlines: true);
        return text.Length <= MaximumScriptLength ? text : Compose(outlines: false);
    }

    private string Compose(bool outlines)
    {
        var c = CultureInfo.InvariantCulture;
        // The slash: without it the printer takes everything up to the first Latin letter for part of the command, and a name that begins
        // with a digit or a Chinese character is an unknown command. It drops the slash again.
        var lines = new List<string> { "M23 /" + File };
        lines.AddRange(Heads.Select(a => string.Create(c, $"SET_PRINT_EXTRUDER_MAP CONFIG_EXTRUDER={a.Filament} MAP_EXTRUDER={a.Head}")));
        lines.Add("SET_PRINT_USED_EXTRUDERS EXTRUDERS=" + string.Join(',', Heads.Select(a => a.Head).Distinct().Order().Select(h => h.ToString(c))));
        foreach (var part in Parts)
        {
            var outline = part.Outline.IsDefaultOrEmpty ? [] : outlines ? part.Outline : Box(part.Outline);
            lines.Add("EXCLUDE_OBJECT_DEFINE NAME=\"" + part.Name + "\""
                + (outline.IsEmpty ? "" : " POLYGON=[" + string.Join(',', outline.Select(p => string.Create(c, $"[{p.X:0.###},{p.Y:0.###}]"))) + "]"));
        }
        lines.AddRange(Parts.Where(p => p.Skipped).Select(p => "EXCLUDE_OBJECT NAME=\"" + p.Name + "\""));
        if (CurrentPart is { } current) lines.Add("EXCLUDE_OBJECT_START NAME=\"" + current + "\"");
        // The plain command: the printer's own macro of that name can pause at a layer.
        if (TotalLayers is > 0 and var total) lines.Add(string.Create(c, $"SET_PRINT_STATS_INFO_BASE TOTAL_LAYER={total} CURRENT_LAYER={CurrentLayer ?? 0}"));
        // All of them, also those that stay: an earlier plan that failed half-way may have written others.
        lines.Add(Variable("last_extruder_index", ActiveHead ?? Paused.Head));
        var temperatures = Temperatures();
        for (int h = 0; h < temperatures.Length; h++) lines.Add(Variable("extruder" + h.ToString(c) + "_temp", temperatures[h]));
        lines.Add("M26 S" + Position.ToString(c));
        lines.Add("M24");
        lines.Add("M25");
        return string.Join('\n', lines);
        string Variable(string name, double value) => string.Create(c, $"SET_GCODE_VARIABLE MACRO=INNER_RESUME VARIABLE={name} VALUE={value:0.###}");
    }

    private static ImmutableArray<(double X, double Y)> Box(ImmutableArray<(double X, double Y)> outline)
    {
        double x0 = outline.Min(p => p.X), x1 = outline.Max(p => p.X), y0 = outline.Min(p => p.Y), y1 = outline.Max(p => p.Y);
        return [(x0, y0), (x1, y0), (x1, y1), (x0, y1)];
    }

    /// <summary>The filament of the last tool change in <paramref name="gcode"/> ("T2" at the start of a line); null: none in it.</summary>
    public static int? LastTool(ReadOnlySpan<byte> gcode)
    {
        for (int end = gcode.Length; end > 0;)
        {
            int start = gcode[..end].LastIndexOf((byte)'\n') + 1;
            var line = gcode[start..end];
            // The first line of a piece may be cut off at its start: only a line after a line end counts.
            if (start > 0 && line.Length >= 2 && line[0] == (byte)'T' && char.IsAsciiDigit((char)line[1]))
            {
                int digits = 1, tool = 0;
                while (digits < line.Length && char.IsAsciiDigit((char)line[digits]) && digits < 4) tool = tool * 10 + line[digits++] - '0';
                if (digits == line.Length || line[digits] is (byte)' ' or (byte)'\r' or (byte)';') return tool;
            }
            end = start - 1;
        }
        return null;
    }

    public const int PieceBytes = 1024 * 1024, MaximumPieces = 32;

    /// <summary>The filament in use at <paramref name="position"/>: the last tool change before it, looked for backwards in pieces of the
    /// file on the printer. Null: not found in the last <see cref="MaximumPieces"/> pieces.</summary>
    public static async Task<int?> FilamentAtAsync(string file, long position, Func<string, long, int, CancellationToken, Task<byte[]?>> read, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(read);
        const int overlap = 16;   // a tool change cut in two by a piece's edge
        long end = position;
        for (int i = 0; i < MaximumPieces && end > 0; i++)
        {
            long start = Math.Max(0, end - PieceBytes);
            int count = (int)(Math.Min(position, end + (i == 0 ? 0 : overlap)) - start);
            if (await read(file, start, count, ct).ConfigureAwait(false) is not { } piece || piece.Length != count) return null;
            if (LastTool(piece) is { } tool) return tool;
            end = start;
        }
        return null;
    }
}

/// <summary>Which head goes on when one runs out: per head "automatic" (the printer decides), a head, or "pause and wait". The default
/// value is automatic everywhere. Packed: three bits per head, 0 automatic, 1-4 the head's number, 5 wait.</summary>
public readonly record struct RefillChoices(int Packed)
{
    public const int Automatic = 0, Wait = PrinterStatusSnapshot.MaximumHeads + 1;
    public int this[int head] => Packed >> (3 * head) & 7;
    public RefillChoices With(int head, int choice) => new(Packed & ~(7 << (3 * head)) | choice << (3 * head));
    /// <summary>The user decided something for one of these heads: the printer's own refill must be off then.</summary>
    public bool AnyFor(IEnumerable<int> heads) { var self = this; return heads.Any(h => self[h] != Automatic); }
}

/// <summary>The U1's own choice of the head that goes on when one runs out (print_task_config.py, INNER_AUTO_REPLENISH_FILAMENT): the
/// same vendor, material, sub type and nozzle, with filament at its feeder; the first one of exactly the same colour, else, when it may ignore the colour, the
/// nearest colour (RGB differences weighted 0.299 / 0.587 / 0.114).</summary>
public static class HeadRefill
{
    /// <param name="used">What the empty head printed with.</param>
    /// <returns>The head, or null: the printer stays paused.</returns>
    public static int? Automatic(PrinterStatusSnapshot status, HeadFilament used)
    {
        ArgumentNullException.ThrowIfNull(status); ArgumentNullException.ThrowIfNull(used);
        if (!Named(used.Type) || !Named(used.Vendor)) return null;
        int? nearest = null;
        double best = double.PositiveInfinity;
        for (int h = 0; h < PrinterStatusSnapshot.MaximumHeads; h++)
        {
            if (h == used.Head || status.Filament(h) is not { } f || f.Present != true || f.Fed == false || !Named(f.Vendor)) continue;
            if (f.Vendor != used.Vendor || f.Type != used.Type || (f.SubType ?? "") != (used.SubType ?? "") || !SameNozzle(status, h, used.Head)) continue;
            if (Rgb(f.ColorRgba) is not { } a || Rgb(used.ColorRgba) is not { } b) continue;
            if (f.ColorSet is { } set && used.ColorSet is { } usedSet ? set == usedSet : a == b) return h;
            double r = 0.299 * (a.R - b.R), g = 0.587 * (a.G - b.G), bl = 0.114 * (a.B - b.B), distance = Math.Sqrt(r * r + g * g + bl * bl);
            if (status.RefillIgnoresColour && distance < best) { best = distance; nearest = h; }
        }
        return nearest;
    }

    /// <summary>Why <paramref name="head"/> cannot go on printing <paramref name="type"/> in place of <paramref name="before"/>.</summary>
    public static GateRefusal Check(PrinterStatusSnapshot status, string type, int before, int head)
    {
        ArgumentNullException.ThrowIfNull(status);
        return PrintHeadMatch.Check(new PrintJobFilament(0, type, "", 0, 0), status.Filament(head) is { } f && Named(f.Type) ? f : null) switch
        {
            HeadMappingIssue.TypeMismatch => GateRefusal.OtherMaterial,
            not HeadMappingIssue.None => GateRefusal.FilamentNotLoaded,
            _ => SameNozzle(status, before, head) ? GateRefusal.None : GateRefusal.OtherNozzle,
        };
    }

    private static bool Named(string? text) => !string.IsNullOrEmpty(text) && text != "NONE";

    private static bool SameNozzle(PrinterStatusSnapshot status, int a, int b)
    {
        var x = status.Heater(PrinterStatusSnapshot.HeaterObjectOf(a)); var y = status.Heater(PrinterStatusSnapshot.HeaterObjectOf(b));
        return (x?.NozzleDiameter is not { } dx || y?.NozzleDiameter is not { } dy || Math.Abs(dx - dy) < 1e-3)
            && (x?.NozzleFlow is not { } fx || y?.NozzleFlow is not { } fy || fx == fy);
    }

    private static (int R, int G, int B)? Rgb(string? rgba) =>
        rgba is { Length: >= 6 } && int.TryParse(rgba.AsSpan(0, 6), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var v) ? (v >> 16 & 255, v >> 8 & 255, v & 255) : null;
}
