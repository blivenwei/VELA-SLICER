using System.Collections.Immutable;
using System.Numerics;
using System.Text.RegularExpressions;
namespace Vela.Application.Preview;

/// <summary>One printer reading for the live view. <see cref="Excluded"/>: the cancelled objects (upper case); <see cref="Edges"/>:
/// the cancels and restores since the previous reading, in order; <see cref="Fresh"/>: the first reading of a new subscription (the
/// cancel history before it is unknown).</summary>
public sealed record LivePrintSample(bool Connected, string? KlippyState, string? PrintState, string? FileName, long? FilePosition, long? FileSize,
    string? ActiveExtruder, ImmutableDictionary<string, LiveHeater> Heaters)
{
    public static LivePrintSample Offline { get; } = new(false, null, null, null, null, null, null, ImmutableDictionary<string, LiveHeater>.Empty);
    public ImmutableArray<string> Excluded { get; init; } = [];
    public ImmutableArray<LiveExcludeEdge> Edges { get; init; } = [];
    public bool Fresh { get; init; }
    /// <summary>The file position went back since the previous reading, seen in arrival order (a later reading may be past
    /// the earlier position again); <see cref="Edges"/> are only those after it.</summary>
    public bool Rewound { get; init; }
    /// <summary>The head's actual position (<c>motion_report.live_position</c>, toolhead coordinates) and the G-code offset
    /// (<c>gcode_move.homing_origin</c>, the head offsets live there); null when not reported.</summary>
    public Vector3? LivePosition { get; init; }
    public Vector3? HomingOrigin { get; init; }
    /// <summary>Seconds between the arrival of <see cref="LivePosition"/> and this reading.</summary>
    public double PositionAge { get; init; }
    /// <summary>The printer's time since the print was started (<c>print_stats.total_duration</c>), null when not reported.</summary>
    public double? TotalDuration { get; init; }
    /// <summary>U1 <c>machine_state_manager.action_code</c> (<see cref="Vela.Application.Device.U1ActionCode"/>), null when not reported.</summary>
    public int? ActionCode { get; init; }
}

public enum LiveExcludeChange { Cancelled, Restored }

/// <summary>One object (upper case) cancelled or restored, with the file position before the change and of the status that carried it.</summary>
public readonly record struct LiveExcludeEdge(string Name, LiveExcludeChange Change, long? PositionBefore, long? PositionAt);

public readonly record struct LiveHeater(double Temperature, double Target);

public enum LiveMatch { NoSample, Matched, OtherFile, NotConfirmed, LineNumbersDiffer }

/// <summary>Preparing: the print start (homing, preheating, feeding, calibrating) before the first extrusion is dispatched, one
/// wait for the whole stretch (a stall-by-stall wait made the head blink through the start macros).</summary>
public enum LiveWait { None, Disconnected, NoStatus, Paused, Finished, ToolChange, Heating, Waiting, Preparing }

public readonly record struct LivePrintFrame(LiveMatch Match, double Seconds, bool HeadVisible, LiveWait Wait, double WaitSeconds,
    int? Head, LiveHeater? Heater, int ResumeRecord)
{
    public int? ActionCode { get; init; }
}

/// <summary>Follows a print of one uploaded slice from the printer's file position. Pure logic: the caller passes readings
/// (<see cref="Observe"/>) and frame times (<see cref="Advance"/>) in seconds of one monotonic clock, and says whether the remote
/// file is confirmed to be the uploaded one (<see cref="SetConfirmed"/>).</summary>
public sealed partial class LivePrintFollower
{
    public const double StallSeconds = 1.5, MinimumWaitSeconds = 1.0, ExtrapolationSeconds = 1.0, SnapBehindSeconds = 1.5, StaleSeconds = 2.0;
    /// <summary>The actual position is looked for among the records of the last <see cref="LiveWindowSeconds"/> dispatched (the motion
    /// queue holds 1-2 s); farther than <see cref="LiveToleranceMm"/> from every record is no match. Between readings the view runs on
    /// for at most <see cref="LiveCoastSeconds"/>; it holds instead of going back by less than <see cref="LiveHoldSeconds"/>;
    /// <see cref="LiveTimeWeight"/> (mm per second off the expected time) prefers the continuous one of two records.</summary>
    public const double LiveWindowSeconds = 10, LiveToleranceMm = 2, LiveCoastSeconds = .6, LiveHoldSeconds = .5, LiveTimeWeight = 1;
    /// <summary>Following the actual position, a stall counts as a wait once the view is this close to the dispatched end
    /// (a matched point carries a little error).</summary>
    public const double LiveWaitSlackSeconds = .25;
    private static readonly ImmutableHashSet<string> EndStates = ["complete", "cancelled", "error", "standby"];

    private readonly ToolheadPlayback playback;
    private readonly GcodeLineIndex index;
    private readonly int? lineBase;
    private readonly string remoteFileName;
    private readonly Func<int, string> readLine;
    private readonly GcodeObjectRecords objects;
    // per cancelled object, the record intervals hidden (an open one ends at int.MaxValue); objects cancelled when the history became
    // unknown are not hidden
    private readonly Dictionary<string, List<(int First, int Last)>> excluded = new(StringComparer.Ordinal);
    private readonly HashSet<string> unknownExcluded = new(StringComparer.Ordinal);
    private readonly HashSet<string> unknownNotice = new(StringComparer.Ordinal);
    private (int First, int Last)[] hidden = [];
    private int hiddenVersion;
    private long? excludePosition;

    private LivePrintSample sample = LivePrintSample.Offline;
    private bool haveSample, online, valid, broken, confirmed, realign = true;
    private double lastValid = double.NaN;
    private long? lastPosition;
    private double lastAdvance, target, runningEnd, seconds, lastFrame = double.NaN;
    private bool allDispatched, preparing;
    // the time of the record the actual position lies on and the clock time it was there (NaN: no match)
    private double liveSeconds = double.NaN, liveAt = double.NaN;
    // the bed mesh's z offset under the head, learnt from the last match on a move in XY (a z move alone cannot tell it)
    private float liveZBias;
    private double livePositionAge = double.NaN;
    private readonly int firstExtrusion;
    private LivePrintSample? lastMatched;
    /// <summary>Shown times stop this much before a boundary: the records starting exactly there belong to a line not dispatched yet
    /// (a zero-time tool change or retraction after it must not count as done).</summary>
    public const double BoundaryEpsilon = 1e-6;
    private int runningLine = -1;
    private string? runningText;
    private LiveWait shownWait;
    private double shownSince, waitStart;

    /// <param name="lineBase">The preview's G-code line base for this file; null: the line numbers do not describe the file, nothing
    /// is animated.</param>
    /// <param name="readLine">Text of a 0-based line of the local file (IO errors read as an unknown command).</param>
    public LivePrintFollower(ToolheadPlayback playback, GcodeLineIndex index, int? lineBase, string remoteFileName, Func<int, string>? readLine = null,
        GcodeObjectRecords? objects = null)
    {
        this.playback = playback; this.index = index; this.remoteFileName = remoteFileName; this.objects = objects ?? GcodeObjectRecords.Empty;
        this.lineBase = playback.LinesAscending ? lineBase : null;   // decreasing line numbers cannot be followed
        this.readLine = readLine ?? (line => index.ReadLine(line));
        firstExtrusion = playback.NextExtrusionAfter(0);
    }

    public double TargetSeconds => target;
    public double Seconds => seconds;
    /// <summary>The records of cancelled objects printed no more (ascending, disjoint, inclusive).</summary>
    public IReadOnlyList<(int First, int Last)> HiddenRecords => hidden;
    /// <summary>Changes whenever <see cref="HiddenRecords"/> does.</summary>
    public int HiddenVersion => hiddenVersion;
    /// <summary>Objects cancelled before the cancel history was known (the view was opened, reconnected or the print went back):
    /// drawn as planned.</summary>
    public bool HasUnknownExclusions => unknownNotice.Count > 0;
    /// <summary>Whether <paramref name="record"/> belongs to a hidden interval.</summary>
    public bool IsHidden(int record) => HiddenRangeOf(record) >= 0;

    /// <summary>The remote file's size and modification time agree with the stamp taken after the upload.</summary>
    public void SetConfirmed(bool value)
    {
        if (value != confirmed) realign = true;
        confirmed = value;
    }

    /// <summary>The file the printer reports is the uploaded one by name and length (the stamp is checked separately).</summary>
    public bool SameFile => haveSample && string.Equals(sample.FileName, remoteFileName, StringComparison.Ordinal) && sample.FileSize == index.Length;

    private bool Matched => online && confirmed && lineBase is not null && !broken && SameFile;

    public void Observe(LivePrintSample reading, double now)
    {
        var previousState = sample.PrintState;
        var wasSame = SameFile;
        // a cancel clears the file position and size (virtual_sdcard.py do_cancel): the print ended where the last matched reading had it,
        // so that reading's file stands in for the cleared one (the last matched reading is kept apart: a dropout between it and the
        // cancel must not lose it)
        if (lastMatched is { } kept && reading.Connected && reading.PrintState is { } ending && EndStates.Contains(ending)
            && reading.FileSize is 0 && reading.FilePosition is 0)
            reading = reading with { FileName = kept.FileName, FileSize = kept.FileSize, FilePosition = kept.FilePosition };
        sample = reading; haveSample = true;
        var nowOnline = reading.Connected && reading.KlippyState == "ready";
        if (nowOnline != online || !nowOnline) realign = true;   // the first reading after a dropout aligns again
        online = nowOnline;
        if (SameFile != wasSame) { realign = true; lastPosition = null; }
        // a new subscription, another file or a print that went back (reprint, resume after a power loss): the cancel history is unknown.
        // Every cancel or restore of this file is applied even if the reading is otherwise unusable (none may be lost).
        if (reading.Connected && (reading.Fresh || SameFile != wasSame)) ForgetExclusions(LiveExcludeBacklog.Before(reading.Excluded, reading.Edges));
        if (SameFile && reading.FilePosition is { } at)
        {
            if (reading.Rewound || excludePosition is { } seen && at < seen) ForgetExclusions(LiveExcludeBacklog.Before(reading.Excluded, reading.Edges));
            excludePosition = at;
            ApplyEdges(reading.Edges);
        }
        else if (!SameFile) excludePosition = null;
        // a reading without the fields the position needs, or with a position outside the file, is void
        valid = nowOnline && reading.PrintState is not null && reading.FileName is not null && reading.FilePosition is { } p && reading.FileSize is { } size
            && p >= 0 && p <= size;
        if (!valid) { realign = true; return; }
        lastValid = now;
        if (!Matched || reading.FilePosition is not { } position) return;
        lastMatched = reading;
        // any return to printing (a resume included: the position may have moved while paused) aligns again
        if (reading.PrintState == "printing" && previousState is not null && previousState != "printing") realign = true;
        if (lastPosition is not { } previous || position < previous) { realign = true; lastAdvance = now; }
        else if (position != previous) lastAdvance = now;
        lastPosition = position;
        // the line holding the position runs (a blocking command) or comes next; the lines before it are dispatched
        // at the end of the file everything ran, except an unterminated last line the firmware never dispatches
        var running = position >= index.Length ? (index.LastLineTerminated ? index.LineCount : index.LineCount - 1) : Math.Max(0, index.LineAt(position));
        allDispatched = running >= index.LineCount;
        var record = running <= 0 ? 0 : playback.LastRecordAtOrBeforeLine((uint)Math.Max(0, running - 1 + lineBase!.Value));
        if (record < 0) { broken = true; return; }   // no position can be derived: stop (shown as line numbers that differ)
        target = record > 0 ? playback.EndOf(record) : 0;
        if (running != runningLine) { runningLine = running; runningText = null; }
        // the running line itself is the most that can have been dispatched: its own records' end, or the target when it has none
        var own = running < index.LineCount ? playback.LastRecordAtOrBeforeLine((uint)Math.Max(0, running + lineBase!.Value)) : record;
        runningEnd = own > record && own > 0 ? playback.EndOf(own) : target;
        // the start: no line up to the running one extrudes yet
        preparing = firstExtrusion > 0 && Math.Max(record, own) < firstExtrusion && !allDispatched;
        // the actual position tells where in the dispatched part the head is
        liveSeconds = liveAt = double.NaN;
        if (!preparing && reading.LivePosition is { } live && reading.HomingOrigin is { } origin
            && MatchLive(live - origin, Math.Max(record, own), realign ? target : seconds) is { } matched)
        {
            liveSeconds = matched; liveAt = now - reading.PositionAge; livePositionAge = reading.PositionAge;
            var goal = Math.Min(LiveGoal(now), Math.Max(target, runningEnd));
            if (realign || goal > seconds || seconds - goal > LiveHoldSeconds) { seconds = goal; lastFrame = now; }
            realign = false;
            if (EndStates.Contains(reading.PrintState!)) { seconds = target; lastFrame = now; }
            return;
        }
        // a jump starts the local clock again at the reading: the time before it is not played on top. A blocking line is
        // never run past: an extrapolation beyond it goes back to the target (the only time the view moves backwards).
        // at the end (complete, cancelled, error, standby) the view stops exactly where the printer did
        if (realign || seconds < target - SnapBehindSeconds || seconds > target && !IsMove(RunningText) || EndStates.Contains(reading.PrintState!))
        { seconds = target; realign = false; lastFrame = now; }
    }

    public LivePrintFrame Advance(double now)
    {
        var dt = double.IsNaN(lastFrame) ? 0 : Math.Max(0, now - lastFrame);
        lastFrame = now;
        if (!haveSample) return new(LiveMatch.NoSample, seconds, false, LiveWait.None, 0, null, null, -1);
        var match = !online ? LiveMatch.NoSample : !SameFile ? LiveMatch.OtherFile : lineBase is null || broken ? LiveMatch.LineNumbersDiffer
            : !confirmed ? LiveMatch.NotConfirmed : LiveMatch.Matched;
        var wait = CurrentWait(now);
        if (match != LiveMatch.Matched && wait is not (LiveWait.Disconnected or LiveWait.NoStatus)) return new(match, seconds, false, LiveWait.None, 0, null, null, -1);
        if (wait == LiveWait.None && !double.IsNaN(liveSeconds))
        {
            // on from the actual position at real time, never back by a little (held instead)
            var goal = Math.Min(LiveGoal(now), Math.Max(target, runningEnd));
            if (goal > seconds) seconds = Math.Min(playback.TotalSeconds, goal);
        }
        else if (wait == LiveWait.None)
        {
            // never past a blocking line the printer has not finished, and never past the running move's own end (the lines after it are
            // not dispatched yet)
            var limit = IsMove(RunningText) ? Math.Min(target + ExtrapolationSeconds, runningEnd) : target;
            seconds = Math.Min(playback.TotalSeconds, Math.Max(seconds, Math.Min(seconds + dt, limit)));
        }
        return Frame(match, wait, now);
    }

    /// <summary>Following the actual position, the head has not moved for <see cref="StallSeconds"/> (a stall after a record
    /// standing still, whose time the position cannot tell).</summary>
    private bool HeadStill => !double.IsNaN(liveSeconds) && livePositionAge >= StallSeconds;

    private double LiveGoal(double now) => liveSeconds + Math.Clamp(now - liveAt, 0, LiveCoastSeconds);

    /// <summary>The time on the records dispatched in the last <see cref="LiveWindowSeconds"/> (up to <paramref name="last"/>) whose
    /// path passes nearest to <paramref name="point"/> (z only tells layers apart: the bed mesh moves it), preferring times near
    /// <paramref name="expected"/>; null when none is within <see cref="LiveToleranceMm"/>. Moves of cancelled objects are skipped.</summary>
    private double? MatchLive(Vector3 point, int last, double expected)
    {
        if (last < 1) return null;
        var first = Math.Max(1, playback.RecordAt(Math.Max(0, playback.EndOf(last) - LiveWindowSeconds)));
        double bestCost = double.MaxValue, bestTime = 0, bestDistance = double.MaxValue;
        float? bestBias = null;
        for (var r = first; r <= last; r++)
        {
            double begin = playback.StartOf(r), end = playback.EndOf(r);
            if (end <= begin || IsHidden(r)) continue;
            Vector3 a = playback.StartPoint(r), b = playback.EndPoint(r);
            var ab = new Vector2(b.X - a.X, b.Y - a.Y);
            var ap = new Vector2(point.X - a.X, point.Y - a.Y);
            var length2 = ab.LengthSquared();
            // standing still in XY: a z move goes by its z progress (minus the mesh offset); a record standing still altogether (a retraction,
            // an extrusion in place) goes by the expected time, the position cannot tell how far it is
            var dz = b.Z - a.Z;
            var t = length2 > 1e-12f ? Math.Clamp(Vector2.Dot(ap, ab) / length2, 0f, 1f)
                : Math.Abs(dz) > 1e-3f ? Math.Clamp((point.Z - liveZBias - a.Z) / dz, 0f, 1f)
                : (float)Math.Clamp((expected - begin) / (end - begin), 0, 1);
            var distance = (double)Vector2.Distance(ap, ab * t);
            var z = a.Z + (b.Z - a.Z) * t;
            distance += Math.Max(0, Math.Abs(point.Z - z) - .5) * 4;   // another layer costs; the mesh and a z hop barely
            if (distance > LiveToleranceMm) continue;
            var time = begin + (end - begin) * t;
            var cost = distance + LiveTimeWeight * Math.Abs(time - expected);
            if (cost < bestCost) { bestCost = cost; bestTime = time; bestDistance = distance; bestBias = length2 > 1e-12f ? point.Z - z : null; }
        }
        if (bestDistance > LiveToleranceMm) return null;   // MaxValue: nothing within reach
        if (bestBias is { } bias && Math.Abs(bias) < 1) liveZBias = bias;   // a z hop under way is no mesh offset
        return bestTime;
    }

    private double Shown
    {
        get
        {
            if (allDispatched) return seconds;
            // following the actual position: up to the running move's end, not the old extrapolation limit
            var edge = !double.IsNaN(liveSeconds) ? Math.Max(target, runningEnd)
                : IsMove(RunningText) ? Math.Min(target + ExtrapolationSeconds, runningEnd) : target;
            return edge > BoundaryEpsilon ? Math.Min(seconds, edge - BoundaryEpsilon) : Math.Min(seconds, 0);
        }
    }

    private LivePrintFrame Frame(LiveMatch match, LiveWait wait, double now)
    {
        if (wait == LiveWait.None) return new(match, Shown, true, LiveWait.None, 0, null, null, -1);
        int? head = null; LiveHeater? heater = null;
        var resume = -1;
        if (wait is LiveWait.Paused or LiveWait.ToolChange or LiveWait.Heating or LiveWait.Waiting or LiveWait.Preparing && runningLine >= 0 && lineBase is { } b)
        {
            // after the running line's own records: the resume is a later line
            var through = playback.LastRecordAtOrBeforeLine((uint)Math.Max(0, runningLine + b));
            resume = through >= 0 ? NextShownExtrusionAfter(through) : -1;
        }
        if (wait == LiveWait.ToolChange && resume >= 0 && playback.PhysicalToolOf(resume) is { } tool) head = tool + 1;
        if (wait == LiveWait.Heating) heater = HeaterOf(RunningText);
        // the preparation counts on the printer's own clock (time since the print was started), like the device page (the two timers
        // must agree); between readings it runs on from the last valid one
        var waited = wait == LiveWait.Preparing && sample.TotalDuration is { } total && !double.IsNaN(lastValid)
            ? total + Math.Max(0, now - lastValid) : Math.Max(0, now - waitStart);
        return new(match, Shown, false, wait, waited, head, heater, resume) { ActionCode = wait == LiveWait.Preparing ? sample.ActionCode : null };
    }

    private int NextShownExtrusionAfter(int record)
    {
        var r = playback.NextExtrusionAfter(record);
        while (r >= 0 && HiddenRangeOf(r) is var range and >= 0) r = playback.NextExtrusionAfter(hidden[range].Last);
        return r;
    }

    private int HiddenRangeOf(int record)
    {
        int low = 0, high = hidden.Length - 1;
        while (low <= high)
        {
            var mid = (low + high) >>> 1;
            if (record < hidden[mid].First) high = mid - 1;
            else if (record > hidden[mid].Last) low = mid + 1;
            else return mid;
        }
        return -1;
    }

    private int? RecordAt(long? position)
    {
        if (position is not { } p || lineBase is not { } b || p < 0 || p > index.Length) return null;
        var running = p >= index.Length ? (index.LastLineTerminated ? index.LineCount : index.LineCount - 1) : Math.Max(0, index.LineAt(p));
        var record = running <= 0 ? 0 : playback.LastRecordAtOrBeforeLine((uint)Math.Max(0, running - 1 + b));
        return record < 0 ? null : record;
    }

    /// <summary>Drops every hidden interval; the objects cancelled now are drawn as planned (their cancel point is unknown).</summary>
    private void ForgetExclusions(ImmutableArray<string> current)
    {
        excluded.Clear(); unknownExcluded.Clear(); unknownNotice.Clear();
        if (!current.IsDefault) foreach (var name in current) { unknownExcluded.Add(name.ToUpperInvariant()); unknownNotice.Add(name.ToUpperInvariant()); }
        Rebuild();
    }

    /// <summary>A cancel hides the object's records after the last position seen with it not cancelled; a restore ends the open
    /// interval at the position it was first seen restored (both ends hide more).</summary>
    private void ApplyEdges(ImmutableArray<LiveExcludeEdge> edges)
    {
        if (edges.IsDefaultOrEmpty) return;
        var changed = false;
        foreach (var edge in edges)
        {
            var name = edge.Name.ToUpperInvariant();
            var list = excluded.TryGetValue(name, out var known) ? known : null;
            var open = list is { Count: > 0 } && list[^1].Last == int.MaxValue;
            if (edge.Change == LiveExcludeChange.Cancelled)
            {
                if (open || unknownExcluded.Contains(name)) continue;
                if (RecordAt(edge.PositionBefore) is not { } cut) { unknownExcluded.Add(name); unknownNotice.Add(name); continue; }
                if (list is null) excluded[name] = list = [];
                list.Add((cut + 1, int.MaxValue));
                changed = true;
            }
            else if (open)
            {
                var end = RecordAt(edge.PositionAt) ?? playback.RecordCount - 1;
                list![^1] = (list[^1].First, Math.Max(list[^1].First - 1, end));
                changed = true;
            }
            // a restore of an object cancelled before the history was known: its later moves print again and a later cancel is
            // known again; the notice stays for the part drawn as planned
            else unknownExcluded.Remove(name);
        }
        if (changed) Rebuild();
    }

    private void Rebuild()
    {
        var ranges = new List<(int First, int Last)>();
        if (lineBase is not null)
            foreach (var (name, intervals) in excluded)
                foreach (var (first, last) in objects.Of(name))
                    foreach (var (from, to) in intervals)
                    {
                        int lo = Math.Max(first, from), hi = Math.Min(last, to);
                        if (lo <= hi) ranges.Add((lo, hi));
                    }
        ranges.Sort();
        var merged = new List<(int First, int Last)>();
        foreach (var range in ranges)
            if (merged.Count > 0 && range.First <= merged[^1].Last + 1) merged[^1] = (merged[^1].First, Math.Max(merged[^1].Last, range.Last));
            else merged.Add(range);
        if (merged.SequenceEqual(hidden)) return;
        hidden = [.. merged];
        hiddenVersion++;
    }

    // an empty answer (not read yet, or unreadable) is not kept: the caller's reader may have it on a later frame
    private string RunningText
    {
        get
        {
            if (runningText is { } known) return known;
            var text = runningLine >= 0 && runningLine < index.LineCount ? SafeRead(runningLine) : "";
            if (text.Length > 0) runningText = text;
            return text;
        }
    }

    private string SafeRead(int line)
    {
        try { return readLine(line); }
        catch (IOException) { return ""; }
        catch (UnauthorizedAccessException) { return ""; }
    }

    private LiveWait CurrentWait(double now)
    {
        LiveWait raw;
        if (!online) raw = LiveWait.Disconnected;
        else if (!valid || double.IsNaN(lastValid) || now - lastValid > StaleSeconds) raw = LiveWait.NoStatus;
        else if (sample.PrintState == "paused") raw = LiveWait.Paused;
        else if (sample.PrintState is { } state && EndStates.Contains(state)) raw = LiveWait.Finished;
        else if (Matched && lastPosition is not null && preparing) raw = LiveWait.Preparing;
        else if (Matched && lastPosition is not null && now - lastAdvance >= StallSeconds && (seconds >= target - (double.IsNaN(liveSeconds) ? 1e-6 : LiveWaitSlackSeconds) || HeadStill)) raw = Classify(RunningText);
        // (a move line standing still means a full motion queue: the head moves, the view stays at the extrapolation limit)
        else raw = LiveWait.None;
        // a stall bar stays at least MinimumWaitSeconds; a pause, a disconnection or the end replace it at once
        if (raw == LiveWait.None && shownWait is LiveWait.ToolChange or LiveWait.Heating or LiveWait.Waiting && now - shownSince < MinimumWaitSeconds)
            return shownWait;
        if (raw != shownWait)
        {
            shownSince = now;
            waitStart = raw is LiveWait.ToolChange or LiveWait.Heating or LiveWait.Waiting ? lastAdvance : now;
            shownWait = raw;
        }
        return raw;
    }

    /// <summary>A G0-G3 move: the only lines the view may extrapolate past (any other command, M400 included, returns before the
    /// lines after it are dispatched only once it is done).</summary>
    public static bool IsMove(string line)
    {
        var text = line.AsSpan().Trim();
        var comment = text.IndexOf(';');
        if (comment >= 0) text = text[..comment].TrimEnd();
        return MoveCommand().IsMatch(text);
    }

    /// <summary>The wait the line the position stands on stands for: none for moves (G0-G3) and M400, whose stall is the motion queue
    /// being full while the head moves.</summary>
    public static LiveWait Classify(string line)
    {
        var text = line.AsSpan().Trim();
        var comment = text.IndexOf(';');
        if (comment >= 0) text = text[..comment].TrimEnd();
        if (MotionCommand().IsMatch(text)) return LiveWait.None;
        if (ToolCommand().IsMatch(text)) return LiveWait.ToolChange;
        if (HeatCommand().IsMatch(text)) return LiveWait.Heating;
        return LiveWait.Waiting;
    }

    /// <summary>The heater an M109 / M190 waits for, from the last reading: the bed for M190, the active physical extruder for an M109
    /// without T; none for M109 T&lt;n&gt; (the U1 maps the logical T through extruder_map_table).</summary>
    private LiveHeater? HeaterOf(string line)
    {
        var text = line.Trim();
        var comment = text.IndexOf(';');
        if (comment >= 0) text = text[..comment].TrimEnd();
        string? name = text.StartsWith("M190", StringComparison.OrdinalIgnoreCase) ? "heater_bed"
            : ToolParameter().IsMatch(text) ? null : sample.ActiveExtruder;
        return name is not null && sample.Heaters.TryGetValue(name, out var heater) ? heater : null;
    }

    [GeneratedRegex(@"^([Gg]0*[0-3]|[Mm]400)(\s|$)", RegexOptions.CultureInvariant)] private static partial Regex MotionCommand();
    [GeneratedRegex(@"^[Gg]0*[0-3](\s|$)", RegexOptions.CultureInvariant)] private static partial Regex MoveCommand();
    [GeneratedRegex(@"^[Tt][0-9]{1,2}$", RegexOptions.CultureInvariant)] private static partial Regex ToolCommand();
    [GeneratedRegex(@"^[Mm](109|190)(\s|$)", RegexOptions.CultureInvariant)] private static partial Regex HeatCommand();
    [GeneratedRegex(@"\s[Tt][0-9]{1,2}(\s|$)", RegexOptions.CultureInvariant)] private static partial Regex ToolParameter();
}

/// <summary>The cancels and restores that arrive before the follower exists (preview and line index still loading), so none is
/// lost. The follower's first reading carries them all, marked <see cref="LivePrintSample.Fresh"/>.</summary>
public sealed class LiveExcludeBacklog
{
    private readonly List<LiveExcludeEdge> edges = [];
    private long? position;

    public void Reset() { edges.Clear(); position = null; }

    /// <summary>Keeps a connected reading that no follower saw. A new subscription or a print that went back (reprint, resume after a
    /// power loss) starts the history again, as in the follower.</summary>
    public void Add(LivePrintSample reading)
    {
        if (!reading.Connected) return;
        if (reading.Fresh || reading.Rewound || reading.FilePosition is { } at && position is { } seen && at < seen) edges.Clear();
        if (reading.FilePosition is { } now) position = now;
        if (!reading.Edges.IsDefaultOrEmpty) edges.AddRange(reading.Edges);
    }

    /// <summary>The first reading for a new follower: a connected <paramref name="reading"/> with every change kept before it,
    /// marked as the start of the history (the follower takes the objects cancelled before those changes as unknown).</summary>
    public LivePrintSample First(LivePrintSample reading)
    {
        if (!reading.Connected) throw new ArgumentException("Only a connected reading starts the history.", nameof(reading));
        Add(reading);
        var first = reading with { Fresh = true, Edges = [.. edges] };
        edges.Clear();
        return first;
    }

    /// <summary>The cancelled objects before <paramref name="edges"/> happened, from those after them (upper case).</summary>
    public static ImmutableArray<string> Before(ImmutableArray<string> after, ImmutableArray<LiveExcludeEdge> edges) => Revert(after, edges);

    private static ImmutableArray<string> Revert(ImmutableArray<string> after, ImmutableArray<LiveExcludeEdge> edges)
    {
        var set = new HashSet<string>(after.IsDefault ? [] : after.Select(n => n.ToUpperInvariant()), StringComparer.Ordinal);
        if (!edges.IsDefaultOrEmpty)
            for (var i = edges.Length - 1; i >= 0; i--)
                if (edges[i].Change == LiveExcludeChange.Cancelled) set.Remove(edges[i].Name.ToUpperInvariant()); else set.Add(edges[i].Name.ToUpperInvariant());
        return [.. set.Order(StringComparer.Ordinal)];
    }
}
