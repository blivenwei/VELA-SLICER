using System.Globalization;
using Vela.Contracts;

namespace Vela.Application.DimensionCalibration;

/// <summary>Saving a measurement session into one preset's record, as pure functions: the nominals divided by k, the points merged
/// with sequence numbers, at most 20 per diameter and kind (older ones go first, this session's never), new points win in three
/// steps, the derived result recomputed.</summary>
public static class DimCalMerge
{
    public const int MaximumPointsPerKind = 20;
    /// <summary>Sequence numbers stay far below overflow (2^53: also exact as a JSON number anywhere).</summary>
    public const long MaximumSeq = 1L << 53;

    public static string? Validate(DimCalSessionInput? input)
    {
        if (input is null) return "No session.";
        if (input.Schema != DimCalSessionInput.SchemaName) return "Unknown session schema.";
        if (!Guid.TryParse(input.SessionId, out _)) return "sessionId must be a GUID.";
        if (!DateTimeOffset.TryParse(input.RecordedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _)) return "recordedAt must be a UTC time.";
        if (!double.IsFinite(input.K) || input.K <= 0) return "k must be a finite positive number.";
        if (input.Heads is not { Length: > 0 }) return "No heads.";
        if (input.Heads.Any(h => h is null || h.Head is < 1 or > 4) || input.Heads.Select(h => h.Head).Distinct().Count() != input.Heads.Length)
            return "heads must be distinct heads 1-4.";
        foreach (var head in input.Heads)
        {
            var name = "Head " + head.Head.ToString(CultureInfo.InvariantCulture) + ": ";
            if (head.Preset is not { Name.Length: > 0 } || head.Process is null || head.FilamentShrink is null) return name + "preset missing.";
            if (DimCalNumbers.Normalize(head.NozzleDiameter) is not { Length: > 0 } diameter || !double.TryParse(diameter, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) || !(d > 0))
                return name + "nozzle diameter missing.";
            if (head.Points is null || head.Points.Any(p => p is null || p.Kind is not (DimCalFit.Outer or DimCalFit.Hole or DimCalFit.Foot) || p.Feature is null))
                return name + "invalid point.";
            if (head.Points.Any(p => !Value(p.Nominal) || !Value(p.Measured) || (p.Kind == DimCalFit.Foot ? p.Side is not { } side || !Value(side) : p.Side is not null)))
                return name + "values must be finite, above 0 and at most 1000 mm.";
            if (head.Points.Length != DimCalFit.GeneralFeatures.Length) return name + "a session has exactly the seven values.";
            // The compensation its piece was sliced with is required; the normalised nominals stay in range.
            if (head.Compensation is not { } comp) return name + "the compensation the piece was sliced with is missing.";
            if (!double.IsFinite(comp.Contour) || !double.IsFinite(comp.Hole) || !double.IsFinite(comp.Foot) || comp.Foot < 0)
                return name + "the compensation must be finite numbers, the elephant foot at least 0.";
            if (head.Points.Any(p => p.Kind != DimCalFit.Foot && !Value(NormalisedNominal(p, input.K, comp))))
                return name + "the compensation leaves a nominal size out of range.";
            foreach (var (feature, kind, nominal) in DimCalFit.GeneralFeatures)
                if (head.Points.Count(p => p.Feature == feature && p.Kind == kind && Math.Abs(p.Nominal - nominal) <= DimCalNumbers.Tolerance) != 1)
                    return name + "missing value " + feature + ".";
            var square = head.Points.Single(p => p.Feature == "square20").Measured;
            if (Math.Abs(head.Points.Single(p => p.Feature == "foot20").Side!.Value - square) > DimCalNumbers.Tolerance)
                return name + "the elephant foot side must be the measured 20 mm square.";
        }
        return null;
    }

    internal static bool Value(double v) => double.IsFinite(v) && v > 0 && v <= 1000;

    /// <summary>A point's nominal normalised to k = 1 and zero compensation: outer L/k + 2·p_c, hole D/k + 2·p_h; an elephant foot point
    /// L/k (only recorded; its compensation is kept in the point).</summary>
    internal static double NormalisedNominal(DimCalMeasurement p, double k, DimCalCompensation comp) => p.Kind switch
    {
        DimCalFit.Outer => p.Nominal / k + 2 * comp.Contour,
        DimCalFit.Hole => p.Nominal / k + 2 * comp.Hole,
        _ => p.Nominal / k,
    };

    internal static List<DimCalNozzleRecord> SessionNozzles(DimCalSessionInput input, IEnumerable<DimCalSessionHead> heads, long firstSeq)
    {
        var seq = firstSeq;
        var byDiameter = new SortedDictionary<string, List<DimCalPoint>>(StringComparer.Ordinal);
        foreach (var head in heads.OrderBy(h => h.Head))
        {
            var diameter = DimCalNumbers.Normalize(head.NozzleDiameter);
            if (!byDiameter.TryGetValue(diameter, out var list)) byDiameter[diameter] = list = [];
            var comp = head.Compensation ?? throw new ArgumentException("A session head without its compensation.", nameof(heads));
            foreach (var p in head.Points)
                list.Add(new(seq++, input.SessionId, input.RecordedAt, head.Head, p.Kind, p.Feature, NormalisedNominal(p, input.K, comp), p.Measured, p.Side,
                    p.Kind == DimCalFit.Foot ? comp.Foot : null));
        }
        return byDiameter.Select(x => new DimCalNozzleRecord(x.Key, null, x.Value.ToArray())).ToList();
    }

    /// <summary>The session's own check for one preset: only its points (normalised); null when valid, else the out-of-range items.</summary>
    public static string? Check(DimCalSessionInput input, IReadOnlyCollection<DimCalSessionHead> heads)
    {
        var nozzles = SessionNozzles(input, heads, 1);
        var fit = DimCalFit.Fit(nozzles);
        return fit is { Valid: true } ? null : string.Join(", ", DimCalFit.Problems(nozzles, fit));
    }

    public static bool Holds(DimCalPresetRecord? record, string sessionId) =>
        record is not null && (record.Sessions.Any(s => string.Equals(s.SessionId, sessionId, StringComparison.OrdinalIgnoreCase))
            || record.AllPoints.Any(p => string.Equals(p.SessionId, sessionId, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Merges the session's points of <paramref name="heads"/> (one preset) into <paramref name="existing"/> (null: none yet):
    /// at most 20 per diameter and kind (older points dropped first), then new points win: drop the older points of this session's
    /// diameters and kinds; still invalid, the older points of the other kinds of those diameters; still invalid, every older point of
    /// the preset. The last step leaves this session's points only, which passed <see cref="Check"/>. InvalidArgument when that is not
    /// so (the caller checks first).</summary>
    public static KernelResult<DimCalPresetRecord> Merge(DimCalPresetRecord? existing, DimCalSessionInput input, IReadOnlyCollection<DimCalSessionHead> heads)
    {
        existing ??= new(DimCalPresetRecord.SchemaName, 1, "", [], [], null);
        var seq = Math.Max(existing.NextSeq, existing.AllPoints.Select(p => p.Seq).DefaultIfEmpty(0).Max() + 1);
        var session = SessionNozzles(input, heads, seq);
        seq += session.Sum(n => n.Points.Length);
        if (seq > MaximumSeq) return new(ErrorCode.InvalidArgument, null, "Sequence numbers exhausted.");
        var mine = session.ToDictionary(n => n.Diameter, n => n.Points.Select(p => p.Kind).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
        var points = existing.Nozzles.ToDictionary(n => n.Diameter, n => n.Points.ToList(), StringComparer.Ordinal);
        foreach (var n in session)
        {
            if (!points.TryGetValue(n.Diameter, out var list)) points[n.Diameter] = list = [];
            list.AddRange(n.Points);
            foreach (var kind in new[] { DimCalFit.Outer, DimCalFit.Hole, DimCalFit.Foot })
            {
                var excess = list.Count(p => p.Kind == kind) - MaximumPointsPerKind;
                if (excess <= 0) continue;
                var drop = list.Where(p => p.Kind == kind && p.SessionId != input.SessionId).OrderBy(p => p.Seq).Take(excess).ToHashSet();
                list.RemoveAll(drop.Contains);
            }
        }
        bool Older(DimCalPoint p) => p.SessionId != input.SessionId;
        var process = heads.OrderBy(h => h.Head).GroupBy(h => DimCalNumbers.Normalize(h.NozzleDiameter), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Process with { RecordedAt = input.RecordedAt }, StringComparer.Ordinal);
        DimCalNozzleRecord[] Nozzles() => points.Where(x => x.Value.Count > 0).OrderBy(x => x.Key, StringComparer.Ordinal)
            .Select(x => new DimCalNozzleRecord(x.Key, process.GetValueOrDefault(x.Key) ?? existing.Nozzles.FirstOrDefault(n => n.Diameter == x.Key)?.Process,
                x.Value.OrderBy(p => p.Seq).ToArray())).ToArray();
        for (var step = 0; ; step++)
        {
            var nozzles = Nozzles();
            var fit = DimCalFit.Fit(nozzles);
            if (fit is { Valid: true })
            {
                var alive = nozzles.SelectMany(n => n.Points).Select(p => p.SessionId).ToHashSet(StringComparer.Ordinal);
                var sessions = existing.Sessions.Where(s => s.SessionId != input.SessionId && alive.Contains(s.SessionId))
                    .Append(new(input.SessionId, input.RecordedAt, input.K)).ToArray();
                return new(ErrorCode.Success, new(DimCalPresetRecord.SchemaName, seq, ShrinkText(fit.S), sessions, nozzles, fit));
            }
            switch (step)
            {
                case 0:
                    foreach (var (diameter, kinds) in mine) points[diameter].RemoveAll(p => Older(p) && kinds.Contains(p.Kind));
                    break;
                case 1:
                    foreach (var diameter in mine.Keys) points[diameter].RemoveAll(Older);
                    break;
                case 2:
                    foreach (var list in points.Values) list.RemoveAll(Older);
                    break;
                default:
                    return new(ErrorCode.InvalidArgument, null, "Measurements out of range: " + string.Join(", ", DimCalFit.Problems(nozzles, fit)) + ".");
            }
        }
    }

    /// <summary>The record without diameter <paramref name="diameter"/>'s points (sessions left without points go), refitted; null when
    /// no point is left (the same as clearing everything). A refit that cannot be solved keeps the points with no result.</summary>
    public static DimCalPresetRecord? WithoutDiameter(DimCalPresetRecord record, string diameter)
    {
        var nozzles = record.Nozzles.Where(n => n.Diameter != diameter).ToArray();
        if (nozzles.Length == 0) return null;
        var alive = nozzles.SelectMany(n => n.Points).Select(p => p.SessionId).ToHashSet(StringComparer.Ordinal);
        var fit = DimCalFit.Fit(nozzles);
        return record with { Schema = DimCalPresetRecord.SchemaName, Nozzles = nozzles, Sessions = record.Sessions.Where(s => alive.Contains(s.SessionId)).ToArray(), Result = fit,
            Shrink = fit is null ? record.Shrink : ShrinkText(fit.S) };
    }

    /// <summary>The shrinkage written for s (percent, 2 decimals): "99.43".</summary>
    public static string ShrinkText(double s) => DimCalNumbers.Parameter(100 * s, 2);
}
