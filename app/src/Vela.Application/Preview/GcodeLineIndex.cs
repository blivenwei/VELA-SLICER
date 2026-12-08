using System.Buffers;
using System.Globalization;
using System.Text;
using Vela.Contracts;
namespace Vela.Application.Preview;

/// <summary>The byte offset of every line start of one local G-code file, built by one sequential pass (64 KB buffer, the file is
/// never read whole). Lines end with LF; a CR before it belongs to the line. Line indices are 0-based; the preview's
/// <see cref="PreviewMove.GcodeId"/> base is found by <see cref="DetectLineBase"/>.</summary>
public sealed class GcodeLineIndex
{
    private readonly long[] starts;   // starts[i] = offset of line i; starts[LineCount] = file length

    public string Path { get; }
    public long Length { get; }
    public int LineCount => starts.Length - 1;

    /// <summary>The last line ends with a line feed. Klipper's virtual SD card never runs an unterminated last line.</summary>
    public bool LastLineTerminated { get; }

    private GcodeLineIndex(string path, long length, long[] starts, bool terminated)
    { Path = path; Length = length; this.starts = starts; LastLineTerminated = terminated; }

    public static GcodeLineIndex Build(string path, CancellationToken cancellationToken = default)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
        var length = stream.Length;
        var list = new List<long>(capacity: (int)Math.Min(int.MaxValue / 2, Math.Max(16, length / 24))) { 0 };
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            long offset = 0;
            int read;
            while ((read = stream.Read(buffer, 0, 65536)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var span = buffer.AsSpan(0, read);
                var at = 0;
                while (at < read)
                {
                    var hit = span[at..].IndexOf((byte)'\n');
                    if (hit < 0) break;
                    at += hit + 1;
                    list.Add(offset + at);
                }
                offset += read;
            }
            if (offset != length) throw new IOException("The G-code file changed while it was indexed.");
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
        var terminated = list[^1] == length;
        if (!terminated) list.Add(length);
        return new(path, length, list.ToArray(), terminated);
    }

    public long StartOf(int lineIndex) => starts[lineIndex];

    public int LineAt(long offset)
    {
        if (LineCount == 0) return -1;
        if (offset >= Length) return LineCount - 1;
        if (offset <= 0) return 0;
        var index = Array.BinarySearch(starts, 0, LineCount, offset);
        return index >= 0 ? index : ~index - 1;
    }

    public string ReadLine(int lineIndex, int maximumBytes = 256)
    {
        if (lineIndex < 0 || lineIndex >= LineCount) return "";
        var count = (int)Math.Min(maximumBytes, starts[lineIndex + 1] - starts[lineIndex]);
        if (count <= 0) return "";
        var bytes = new byte[count];
        using (var stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1))
        {
            if (stream.Length != Length) throw new IOException("The G-code file changed after it was indexed.");
            stream.Position = starts[lineIndex];
            stream.ReadExactly(bytes);
        }
        return Encoding.UTF8.GetString(bytes).TrimEnd('\r', '\n');
    }

    /// <summary>Whether the preview's G-code line numbers are 1-based (1) or 0-based (0) for this file: up to <paramref name="samples"/>
    /// records that end their line are checked against a G0 / G1 move whose X and / or Y equal the record's end (0.01 mm). A base is
    /// taken only when it reaches <paramref name="accept"/> and the other stays below <paramref name="reject"/>; null otherwise.</summary>
    public int? DetectLineBase(ToolheadPlayback playback, int samples = 2000, double accept = .9, double reject = .5, CancellationToken cancellationToken = default)
    {
        if (!playback.LinesAscending) return null;
        var picked = new List<int>();
        var candidates = 0;
        for (var r = 1; r < playback.RecordCount; r++) if (Checkable(playback, r)) candidates++;
        if (candidates == 0) return null;
        var stride = Math.Max(1, candidates / samples);
        for (int r = 1, seen = 0; r < playback.RecordCount && picked.Count < samples; r++)
            if (Checkable(playback, r) && seen++ % stride == 0) picked.Add(r);
        var wanted = new Dictionary<long, List<int>>();
        foreach (var r in picked)
            foreach (var lineBase in new[] { 1, 0 })
            {
                var line = (long)playback.LineOf(r) - lineBase;
                if (line < 0 || line >= LineCount) continue;
                if (!wanted.TryGetValue(line, out var list)) wanted[line] = list = [];
                list.Add(r);
            }
        var valid = new HashSet<int>(); int hitsOne = 0, hitsZero = 0;
        var relative = false; var shifted = false;
        using (var reader = new StreamReader(new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan), Encoding.ASCII))
        {
            if (reader.BaseStream.Length != Length) return null;
            long index = 0;
            for (var text = reader.ReadLine(); text is not null; text = reader.ReadLine(), index++)
            {
                if ((index & 0xFFFF) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (wanted.TryGetValue(index, out var records) && !relative && !shifted)
                    foreach (var r in records)
                    {
                        valid.Add(r);
                        if (!MoveEndsAt(text, playback.EndPoint(r))) continue;
                        if ((long)playback.LineOf(r) - 1 == index) hitsOne++;
                        if ((long)playback.LineOf(r) == index) hitsZero++;
                    }
                var t = text.AsSpan().TrimStart();
                if (t.StartsWith("G91", StringComparison.OrdinalIgnoreCase) && (t.Length == 3 || !char.IsDigit(t[3]))) relative = true;
                else if (t.StartsWith("G90", StringComparison.OrdinalIgnoreCase) && (t.Length == 3 || !char.IsDigit(t[3]))) relative = false;
                else if (t.StartsWith("G92", StringComparison.OrdinalIgnoreCase) && (t.Length == 3 || !char.IsDigit(t[3])) && SetsXy(t)) shifted = true;
            }
        }
        if (valid.Count < Math.Min(50, picked.Count) || valid.Count == 0) return null;
        double one = (double)hitsOne / valid.Count, zero = (double)hitsZero / valid.Count;
        if (one >= accept && zero < reject) return 1;
        if (zero >= accept && one < reject) return 0;
        return null;
    }

    private static bool SetsXy(ReadOnlySpan<char> line)
    {
        var comment = line.IndexOf(';');
        if (comment >= 0) line = line[..comment];
        foreach (var range in line.Split(' '))
            if (line[range] is { Length: > 1 } word && word[0] is 'X' or 'x' or 'Y' or 'y') return true;
        return false;
    }

    private static bool Checkable(ToolheadPlayback playback, int r) =>
        playback.TypeOf(r) is PreviewMoveType.Travel or PreviewMoveType.Extrude && playback.RunLast(r) == r;

    internal static bool MoveEndsAt(string line, System.Numerics.Vector3 end)
    {
        var text = line.AsSpan().Trim();
        var comment = text.IndexOf(';');
        if (comment >= 0) text = text[..comment];
        if (text.Length < 2 || (text[0] != 'G' && text[0] != 'g') || text[1] is not ('0' or '1') || text.Length > 2 && !char.IsWhiteSpace(text[2])) return false;
        var any = false;
        foreach (var range in text.Split(' '))
        {
            var word = text[range];
            if (word.Length < 2 || word[0] is not ('X' or 'x' or 'Y' or 'y')) continue;
            if (!double.TryParse(word[1..], NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) return false;
            var expected = word[0] is 'X' or 'x' ? end.X : end.Y;
            if (Math.Abs(value - expected) > .01) return false;
            any = true;
        }
        return any;
    }
}

/// <summary>The line segments of each labelled object of one G-code file, as the firmware tracks the current object:
/// <c>EXCLUDE_OBJECT_START NAME=x</c> makes x (upper case) current, <c>EXCLUDE_OBJECT_END</c> clears it whatever its name. A
/// segment runs from its start line to its end line (0-based, inclusive; to the last line when the file ends inside it).</summary>
public sealed class GcodeObjectMap
{
    public static GcodeObjectMap Empty { get; } = new(new Dictionary<string, (int, int)[]>(StringComparer.Ordinal));
    private readonly Dictionary<string, (int Start, int End)[]> segments;
    private GcodeObjectMap(Dictionary<string, (int, int)[]> segments) => this.segments = segments;

    public IReadOnlyCollection<string> Names => segments.Keys;
    public IReadOnlyList<(int Start, int End)> SegmentsOf(string name) => segments.TryGetValue(name.ToUpperInvariant(), out var list) ? list : [];

    /// <summary>The line segments of each labelled object of one G-code file, as the firmware tracks the current object:
    /// <c>EXCLUDE_OBJECT_START NAME=x</c> makes x (upper case) current, <c>EXCLUDE_OBJECT_END</c> clears it whatever its name. Segments
    /// are 0-based inclusive; the last runs to the end of the file when it ends inside it.</summary>
    public GcodeObjectRecords Records(ToolheadPlayback playback, int lineBase, CancellationToken cancellationToken = default)
    {
        var records = new Dictionary<string, (int First, int Last)[]>(StringComparer.Ordinal);
        foreach (var (name, list) in segments)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ranges = new List<(int First, int Last)>(list.Length);
            foreach (var (startLine, endLine) in list)
            {
                var first = playback.LastRecordAtOrBeforeLine((uint)Math.Max(0, startLine - 1 + lineBase)) + 1;
                var last = playback.LastRecordAtOrBeforeLine((uint)Math.Max(0, endLine + lineBase));
                if (first >= 1 && last >= first) ranges.Add((first, last));
            }
            records[name] = [.. ranges];
        }
        return new(records);
    }

    /// <summary>One sequential pass over <paramref name="index"/>'s file (64 KB buffer). Throws when the file changed.</summary>
    public static GcodeObjectMap Scan(GcodeLineIndex index, CancellationToken cancellationToken = default)
    {
        var found = new Dictionary<string, List<(int, int)>>(StringComparer.Ordinal);
        string? current = null; var start = 0;
        using (var reader = new StreamReader(new FileStream(index.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan), Encoding.UTF8))
        {
            if (reader.BaseStream.Length != index.Length) throw new IOException("The G-code file changed after it was indexed.");
            var line = 0;
            for (var text = reader.ReadLine(); text is not null; text = reader.ReadLine(), line++)
            {
                if ((line & 0xFFFF) == 0) cancellationToken.ThrowIfCancellationRequested();
                var t = text.AsSpan().TrimStart();
                if (t.Length < 18 || (t[0] != 'E' && t[0] != 'e')) continue;
                if (Command(t, "EXCLUDE_OBJECT_START"))
                {
                    if (current is not null) Add(found, current, start, line);
                    current = Name(t["EXCLUDE_OBJECT_START".Length..].ToString());
                    start = line;
                    if (current is null) continue;
                }
                else if (Command(t, "EXCLUDE_OBJECT_END") && current is not null) { Add(found, current, start, line); current = null; }
                else if (Command(t, "EXCLUDE_OBJECT_END")) current = null;
            }
            if (current is not null) Add(found, current, start, Math.Max(start, index.LineCount - 1));
        }
        return new(found.ToDictionary(p => p.Key, p => p.Value.ToArray(), StringComparer.Ordinal));
    }

    private static void Add(Dictionary<string, List<(int, int)>> found, string name, int start, int end)
    {
        if (!found.TryGetValue(name, out var list)) found[name] = list = [];
        list.Add((start, end));
    }

    private static bool Command(ReadOnlySpan<char> line, string command) =>
        line.StartsWith(command, StringComparison.OrdinalIgnoreCase) && (line.Length == command.Length || char.IsWhiteSpace(line[command.Length])
            || line[command.Length] is ';' or '#' or '*');

    /// <summary>The NAME parameter as Klipper reads it (comment cut at ';', '#' or '*', arguments split like shlex, keys and the name
    /// upper case), or null.</summary>
    internal static string? Name(string arguments)
    {
        var cut = arguments.IndexOfAny([';', '#', '*']);
        if (cut >= 0) arguments = arguments[..cut];
        foreach (var word in ShellWords(arguments))
        {
            var eq = word.IndexOf('=');
            if (eq > 0 && word[..eq].Equals("NAME", StringComparison.OrdinalIgnoreCase)) return word[(eq + 1)..].ToUpperInvariant() is { Length: > 0 } name ? name : null;
        }
        return null;
    }

    /// <summary>Python's <c>shlex.split</c> (POSIX mode, as Klipper): an unterminated quote or a trailing backslash gives no words.</summary>
    internal static List<string> ShellWords(string text)
    {
        var words = new List<string>();
        var word = new StringBuilder(); var any = false; char quote = '\0';
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quote == '\'') { if (c == '\'') quote = '\0'; else word.Append(c); continue; }
            if (quote == '"')
            {
                if (c == '"') quote = '\0';
                else if (c == '\\' && i + 1 < text.Length && text[i + 1] is '"' or '\\') word.Append(text[++i]);
                else word.Append(c);
                continue;
            }
            if (c == '\\') { if (i + 1 >= text.Length) return []; word.Append(text[++i]); any = true; continue; }
            if (c is '"' or '\'') { quote = c; any = true; continue; }
            if (char.IsWhiteSpace(c)) { if (any || word.Length > 0) { words.Add(word.ToString()); word.Clear(); any = false; } continue; }
            word.Append(c);
        }
        if (quote != '\0') return [];
        if (any || word.Length > 0) words.Add(word.ToString());
        return words;
    }
}

/// <summary>The preview records of each labelled object (ascending inclusive ranges), from <see cref="GcodeObjectMap.Records"/>.</summary>
public sealed class GcodeObjectRecords
{
    public static GcodeObjectRecords Empty { get; } = new(new Dictionary<string, (int, int)[]>(StringComparer.Ordinal));
    private readonly Dictionary<string, (int First, int Last)[]> records;
    internal GcodeObjectRecords(Dictionary<string, (int, int)[]> records) => this.records = records;
    public IReadOnlyList<(int First, int Last)> Of(string name) => records.TryGetValue(name.ToUpperInvariant(), out var list) ? list : [];
}
