using System.Numerics;
using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application.Preview;

/// <summary>Where the simulated toolhead is at one moment: the record executed, the nozzle tip, its (display) layer and G-code line.</summary>
public readonly record struct ToolheadPosition(int Record, Vector3 Nozzle, int Layer, uint Line, double Seconds);

/// <summary>The G-code line the head is executing and has not finished: records <see cref="FirstRecord"/> .. <see cref="Record"/>, all but
/// the last drawn whole, the last up to <see cref="Fraction"/> of its length, and the libvgcode vertex ending the running record
/// (<see cref="Vertex"/>). The renderers show a line only once it is complete, so the player draws this part itself.</summary>
public readonly record struct ToolheadTail(int FirstRecord, int Record, float Fraction, int Vertex);

/// <summary>CAM-style toolhead playback over a slice's preview records: the timeline is the records in print order, each lasting its
/// normal-mode time (<see cref="PreviewMove.TimeNormal"/>), the nozzle moving linearly over it. Layers are the preview's display layers
/// (a record of a lower layer than the running maximum belongs to the maximum, as <c>PathVertices.Load</c>). The moves slider's steps are
/// the runs of equal G-code lines over the libvgcode vertex sequence of the enabled range; that sequence is rebuilt here as
/// LibVGCodeWrapper::convert does (dummy first record skipped, a phantom start vertex where type, role, mm³/mm, acceleration or jerk
/// changes). Read-only; no UI.</summary>
public sealed class ToolheadPlayback
{
    private readonly float[] start, end;
    private readonly double[] begin;           // start time per record; begin[count] = total
    private readonly uint[] line;
    private readonly int[] layer;
    private readonly int[] vertex;
    private readonly int[] run;
    private readonly int[] runLast;
    private readonly int[] layerLast;          // last record of each display layer (-1 when empty)
    private readonly float[] width, height;
    private readonly byte[] info;              // per record: move type, native role, logical extruder, colour id
    private readonly byte[] physical;          // per record: physical tool id (255 = unknown, PreviewFlags.PhysicalToolUnknown)
    private readonly bool linesAscending;
    private int[] collisionRecords = [];
    private HashSet<int> collisionSet = [];

    public int RecordCount { get; }
    public int VertexCount { get; }
    public int LayerCount => layerLast.Length;
    public double TotalSeconds => begin[RecordCount];
    public CollisionReport? Collisions { get; private set; }
    public int UnmatchedCollisions { get; private set; }

    /// <summary>Reads every record of a preview file page by page (throws as the PreviewExchange reader does on a foreign or damaged file).</summary>
    public static ToolheadPlayback Load(string path) => Load(path, CancellationToken.None);

    /// <summary>As <see cref="Load(string)"/>; checks <paramref name="cancellationToken"/> between pages.</summary>
    public static ToolheadPlayback Load(string path, CancellationToken cancellationToken)
    {
        using var reader = PreviewExchange.Open(path);
        return new ToolheadPlayback(reader, cancellationToken);
    }

    private ToolheadPlayback(PreviewExchange.PreviewReader reader, CancellationToken cancellationToken)
    {
        var count = RecordCount = checked((int)reader.Info.MoveCount);
        start = new float[3 * count]; end = new float[3 * count]; begin = new double[count + 1];
        line = new uint[count]; layer = new int[count]; vertex = new int[count]; run = new int[count];
        width = new float[count]; height = new float[count]; info = new byte[4 * count]; physical = new byte[count];
        var runs = new List<int>(); var layers = new List<int>();
        int maxLayer = 0, vertices = 0; double time = 0; var ascending = true;
        var page = new PreviewMove[Math.Min(Math.Max(count, 1), PreviewExchange.MaximumPageRecords)];
        PreviewMove p = default;
        for (var r = 0; r < count;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = reader.ReadPage((ulong)r, page);
            if (read == 0) throw new InvalidDataException("Preview file was truncated.");
            for (var k = 0; k < read; k++, r++)
            {
                ref readonly var m = ref page[k];
                start[3 * r] = m.StartX; start[3 * r + 1] = m.StartY; start[3 * r + 2] = m.StartZ;
                end[3 * r] = m.EndX; end[3 * r + 1] = m.EndY; end[3 * r + 2] = m.EndZ;
                begin[r] = time; time += Math.Max(0, m.TimeNormal);
                line[r] = m.GcodeId;
                width[r] = m.Width; height[r] = m.Height;
                info[4 * r] = (byte)m.MoveType; info[4 * r + 1] = (byte)m.ExtrusionRole; info[4 * r + 2] = m.LogicalExtruderId; info[4 * r + 3] = m.ColorId;
                physical[r] = (m.Flags & PreviewFlags.PhysicalToolUnknown) != 0 ? (byte)255 : m.PhysicalToolId;
                if (r > 0 && m.GcodeId < line[r - 1]) ascending = false;
                maxLayer = Math.Max(maxLayer, (int)m.LayerId); layer[r] = maxLayer;
                while (layers.Count <= maxLayer) layers.Add(-1);
                layers[maxLayer] = r;
                if (r == 0) { vertex[r] = -1; run[r] = -1; p = m; continue; }
                var kind = m.MoveType is PreviewMoveType.Travel or PreviewMoveType.Wipe or PreviewMoveType.Extrude or PreviewMoveType.Noop;
                if (kind && (vertices == 0 || p.MoveType != m.MoveType || p.ExtrusionRole != m.ExtrusionRole || p.Mm3PerMm != m.Mm3PerMm
                    || p.Acceleration != m.Acceleration || p.Jerk != m.Jerk)) vertices++;
                vertex[r] = vertices++;
                if (r == 1 || m.GcodeId != line[r - 1]) runs.Add(r); else runs[^1] = r;
                run[r] = runs.Count - 1;
                p = m;
            }
        }
        begin[count] = time;
        VertexCount = vertices; runLast = runs.ToArray(); layerLast = layers.ToArray(); linesAscending = ascending;
    }

    public int LayerOf(int record) => layer[record];
    public uint LineOf(int record) => line[record];
    public double StartOf(int record) => begin[record];
    public double EndOf(int record) => begin[record + 1];
    public Vector3 EndPoint(int record) => new(end[3 * record], end[3 * record + 1], end[3 * record + 2]);
    public Vector3 StartPoint(int record) => new(start[3 * record], start[3 * record + 1], start[3 * record + 2]);
    public float WidthOf(int record) => width[record];
    public float HeightOf(int record) => height[record];
    public PreviewMoveType TypeOf(int record) => (PreviewMoveType)info[4 * record];
    public PreviewRole RoleOf(int record) => (PreviewRole)info[4 * record + 1];
    public byte ExtruderOf(int record) => info[4 * record + 2];
    public byte ColorIdOf(int record) => info[4 * record + 3];
    public byte? PhysicalToolOf(int record) => physical[record] == 255 ? null : physical[record];
    /// <summary>Whether the records' G-code lines never decrease (line lookups are binary searches only then).</summary>
    public bool LinesAscending => linesAscending;

    /// <summary>The last record whose G-code line is at or before <paramref name="gcodeLine"/> (0: none; -1 when the lines are not
    /// ascending).</summary>
    public int LastRecordAtOrBeforeLine(uint gcodeLine)
    {
        if (!linesAscending || RecordCount < 2) return linesAscending ? 0 : -1;
        int low = 1, high = RecordCount;
        while (low < high) { var mid = (low + high) >>> 1; if (line[mid] <= gcodeLine) low = mid + 1; else high = mid; }
        return low - 1;
    }

    /// <summary>The nozzle dot's width at <paramref name="record"/>: an extrusion's own line width; any other move the width of the same
    /// extruder's last extrusion before it, else its first one after it; 0 when that extruder never extrudes. Built once on the first call.</summary>
    public float ExtrusionWidthAt(int record)
    {
        if (record < 0 || record >= RecordCount) return 0;
        var table = dotWidths ??= BuildDotWidths();
        return table[record];
    }
    private float[]? dotWidths;

    private float[] BuildDotWidths()
    {
        var result = new float[RecordCount];
        var last = new float[256];
        bool Laid(int r) => TypeOf(r) == PreviewMoveType.Extrude && float.IsFinite(width[r]) && width[r] > 0;
        for (var r = 0; r < RecordCount; r++)
        {
            if (Laid(r)) last[ExtruderOf(r)] = width[r];
            result[r] = Laid(r) ? width[r] : last[ExtruderOf(r)];
        }
        Array.Clear(last);
        for (var r = RecordCount - 1; r >= 0; r--)
        {
            if (Laid(r)) last[ExtruderOf(r)] = width[r];
            else if (result[r] <= 0) result[r] = last[ExtruderOf(r)];
        }
        return result;
    }

    public int NextExtrusionAfter(int record)
    {
        for (var r = Math.Max(1, record + 1); r < RecordCount; r++) if (TypeOf(r) == PreviewMoveType.Extrude) return r;
        return -1;
    }
    public int VertexOf(int record) => vertex[record];
    public int RunFirst(int record) => record < 1 ? record : run[record] == 0 ? 1 : runLast[run[record] - 1] + 1;
    public int RunLast(int record) => record < 1 ? record : runLast[run[record]];
    public double StartSeconds => 0;
    public double EndSeconds => TotalSeconds;

    /// <summary>The unfinished G-code line at <paramref name="seconds"/>, or null when the head stands at the end of a complete line.</summary>
    public ToolheadTail? TailAt(double seconds)
    {
        if (RecordCount < 2) return null;
        seconds = Math.Clamp(seconds, 0, TotalSeconds);
        var r = RecordAt(seconds);
        if (r < 1) return null;
        var duration = begin[r + 1] - begin[r];
        var f = duration > 0 ? (float)Math.Clamp((seconds - begin[r]) / duration, 0, 1) : 1f;
        if (f >= 1f && r == RunLast(r)) return null;
        return new(RunFirst(r), r, f, vertex[r]);
    }

    /// <summary>The last record of the last complete G-code line at <paramref name="seconds"/> (what the moves slider shows while the
    /// player runs); 0: none.</summary>
    public int CompleteRecordAt(double seconds)
    {
        if (RecordCount == 0) return -1;
        if (TailAt(seconds) is { } tail) return Math.Max(0, tail.FirstRecord - 1);
        return RecordAt(Math.Clamp(seconds, 0, TotalSeconds));
    }

    /// <summary>The record running at <paramref name="seconds"/> (clamped): the last record starting at or before it, so instantaneous
    /// records (retractions, tool changes) count as done once their time is reached.</summary>
    public int RecordAt(double seconds) => RecordCount == 0 ? -1 : Math.Clamp(UpperBound(seconds) - 1, 0, RecordCount - 1);

    private int UpperBound(double seconds)
    {
        int low = 0, high = RecordCount + 1;
        while (low < high) { var mid = (low + high) >>> 1; if (begin[mid] <= seconds) low = mid + 1; else high = mid; }
        return low;
    }

    public ToolheadPosition At(double seconds)
    {
        if (RecordCount == 0) return new(-1, Vector3.Zero, 0, 0, 0);
        seconds = Math.Clamp(seconds, 0, TotalSeconds);
        var r = RecordAt(seconds);
        var duration = begin[r + 1] - begin[r];
        var f = duration > 0 ? (float)Math.Clamp((seconds - begin[r]) / duration, 0, 1) : 1f;
        var s = new Vector3(start[3 * r], start[3 * r + 1], start[3 * r + 2]);
        return new(r, Vector3.Lerp(s, EndPoint(r), f), layer[r], line[r], seconds);
    }

    public double NextMoveEnd(double seconds)
    {
        var index = UpperBound(seconds);
        return index <= RecordCount ? begin[index] : TotalSeconds;
    }

    public double PreviousMoveEnd(double seconds)
    {
        int low = 0, high = RecordCount + 1;
        while (low < high) { var mid = (low + high) >>> 1; if (begin[mid] < seconds) low = mid + 1; else high = mid; }
        return low > 0 ? begin[low - 1] : 0;
    }

    public double LayerEnd(int layerIndex)
    {
        for (var l = Math.Min(layerIndex, layerLast.Length - 1); l >= 0; l--) if (layerLast[l] >= 0) return EndOf(layerLast[l]);
        return 0;
    }

    /// <summary>The record owning libvgcode vertex <paramref name="vertexIndex"/> (a phantom vertex belongs to the record after it).</summary>
    public int RecordOfVertex(long vertexIndex)
    {
        if (RecordCount < 2) return -1;
        var v = (int)Math.Clamp(vertexIndex, 0, Math.Max(0, VertexCount - 1));
        var index = Array.BinarySearch(vertex, 1, RecordCount - 1, v);
        return index >= 0 ? index : Math.Min(~index, RecordCount - 1);
    }

    public int StepCount(long first, long last)
    {
        var a = RecordOfVertex(first); var b = RecordOfVertex(last);
        return a < 1 || b < a ? 0 : run[b] - run[a] + 1;
    }

    public int StepOf(int record, long first, int stepCount)
    {
        var a = RecordOfVertex(first);
        if (a < 1 || stepCount <= 0) return 0;
        return Math.Clamp(run[Math.Max(1, record)] - run[a], 0, stepCount - 1);
    }

    public int RecordOfStep(int step, long first)
    {
        var a = RecordOfVertex(first);
        if (a < 1) return Math.Max(0, RecordCount - 1);
        return runLast[Math.Clamp(run[a] + step, 0, runLast.Length - 1)];
    }

    public int FirstRecordOfLine(uint gcodeLine)
    {
        if (linesAscending)
        {
            var index = Array.BinarySearch(line, 1, Math.Max(0, RecordCount - 1), gcodeLine);
            if (index < 0) return -1;
            while (index > 1 && line[index - 1] == gcodeLine) index--;
            return index;
        }
        for (var r = 1; r < RecordCount; r++) if (line[r] == gcodeLine) return r;
        return -1;
    }

    /// <summary>Attaches an engine collision report (null detaches); events whose G-code line has no record are counted in <see
    /// cref="UnmatchedCollisions"/>.</summary>
    public void AttachCollisions(CollisionReport? report)
    {
        Collisions = report;
        var records = new SortedSet<int>(); var unmatched = 0;
        foreach (var e in report?.Events ?? [])
        {
            if (e.Line is < 0 or > uint.MaxValue) { unmatched++; continue; }
            if (!linesAscending)
            {
                // line numbers out of order: every record of that line, wherever it is
                var any = false;
                for (var k = 1; k < RecordCount; k++) if (line[k] == e.Line) { records.Add(k); any = true; }
                if (!any) unmatched++;
                continue;
            }
            var r = FirstRecordOfLine((uint)e.Line);
            if (r < 0) { unmatched++; continue; }
            for (; r < RecordCount && line[r] == e.Line; r++) records.Add(r);
        }
        collisionRecords = records.ToArray(); collisionSet = [.. records]; UnmatchedCollisions = unmatched;
    }

    public bool IsCollision(int record) => collisionSet.Contains(record);
    public IReadOnlyList<int> CollisionRecords => collisionRecords;

    /// <summary>The first collision record running in (<paramref name="from"/>, <paramref name="to"/>] other than <paramref
    /// name="except"/>, or -1.</summary>
    public int CollisionBetween(double from, double to, int except = -1)
    {
        int low = 0, high = collisionRecords.Length;
        while (low < high) { var mid = (low + high) >>> 1; if (begin[collisionRecords[mid] + 1] <= from) low = mid + 1; else high = mid; }
        for (var i = low; i < collisionRecords.Length && begin[collisionRecords[i]] <= to; i++)
            if (collisionRecords[i] != except) return collisionRecords[i];
        return -1;
    }

    /// <summary>The time half way through the first collision move after the one running at <paramref name="seconds"/>, or null.</summary>
    public double? NextCollisionAfter(double seconds)
    {
        var current = RecordAt(seconds);
        var index = Array.BinarySearch(collisionRecords, current);
        index = index < 0 ? ~index : index + 1;
        if (index >= collisionRecords.Length) return null;
        var r = collisionRecords[index];
        return (begin[r] + begin[r + 1]) / 2;
    }
}

public sealed record CollisionEvent(long Line, Vector3 From, Vector3 To, double NozzleZ, double Depth, string Part, string Segment);

/// <summary>The engine's toolhead collision report <c>tco.collision/1</c> (<c>slicecore collide</c>).</summary>
public sealed record CollisionReport(long BodyHits, long RodHits, long Moves, IReadOnlyList<CollisionEvent> Events)
{
    public const string Schema = "tco.collision/1";
    public long Hits => BodyHits + RodHits;

    public static CollisionReport Parse(ReadOnlySpan<byte> json)
    {
        try
        {
            using var document = JsonDocument.Parse(json.ToArray());
            var root = document.RootElement;
            if (!root.TryGetProperty("schema", out var schema) || schema.GetString() != Schema)
                throw new InvalidDataException("Not a " + Schema + " report.");
            static long Count(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;
            static Vector3 Point(JsonElement e, string name)
            {
                if (!e.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Array) return Vector3.Zero;
                var xyz = v.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.Number ? x.GetSingle() : float.NaN).ToArray();
                return xyz.Length >= 3 ? new(xyz[0], xyz[1], xyz[2]) : Vector3.Zero;
            }
            static double Number(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : double.NaN;
            static string Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
            var events = new List<CollisionEvent>();
            if (root.TryGetProperty("events", out var list) && list.ValueKind == JsonValueKind.Array)
                foreach (var e in list.EnumerateArray())
                    events.Add(new(e.GetProperty("line").GetInt64(), Point(e, "from"), Point(e, "to"), Number(e, "nozzle_z"), Number(e, "depth"), Text(e, "part"), Text(e, "segment")));
            events.Sort((a, b) => a.Line.CompareTo(b.Line));
            return new(Count(root, "body_hits"), Count(root, "rod_hits"), Count(root, "moves"), events);
        }
        // every parse failure (out-of-range numbers included) is a malformed report, never an escaping exception
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException or ArgumentException)
        { throw new InvalidDataException("Malformed collision report: " + ex.Message, ex); }
    }
}
