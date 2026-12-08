using System.Collections.Immutable;
using Vela.Contracts;
using Vela.Contracts.Tco;

namespace Vela.Application.Tco;

public static class TimeTable
{
    public const double EndTimeToleranceSeconds = 0.001;

    /// <summary>Rows are in file order: time and byte offset never go back, all values finite and non-negative. When
    /// <paramref name="totalSeconds"/> / <paramref name="fileLength"/> are given, the last row must be the end row (time within 1 ms,
    /// offset = file size).</summary>
    public static KernelResult Validate(ImmutableArray<TcoTimeRow> rows, double? totalSeconds = null, long? fileLength = null)
    {
        if (rows.IsDefaultOrEmpty) return new(ErrorCode.ProtocolMismatch, "Time table is empty.");
        for (int i = 0; i < rows.Length; i++)
        {
            var r = rows[i];
            if (!double.IsFinite(r.ModelTimeSeconds) || r.ModelTimeSeconds < 0 || r.ByteOffset < 0 || r.Layer < 0 || r.ToolchangeIndex < 0)
                return new(ErrorCode.ProtocolMismatch, $"Time row {i} has a negative or non-finite value.");
            if (i > 0 && (r.ModelTimeSeconds < rows[i - 1].ModelTimeSeconds || r.ByteOffset < rows[i - 1].ByteOffset))
                return new(ErrorCode.ProtocolMismatch, $"Time row {i} goes back in time or file position.");
        }
        var end = rows[^1];
        if (totalSeconds is { } total && Math.Abs(end.ModelTimeSeconds - total) > EndTimeToleranceSeconds)
            return new(ErrorCode.ProtocolMismatch, "Last time row is not the end row (time differs from total_s).");
        if (fileLength is { } length && end.ByteOffset != length)
            return new(ErrorCode.ProtocolMismatch, "Last time row is not the end row (offset differs from the file size).");
        return new(ErrorCode.Success);
    }
}

public enum PrintProgressPhase { StartSequence, Printing, Finished }

/// <summary>Remaining-time reading at one file position. In the start sequence the model has no rows, so <see cref="RemainingSeconds"/>
/// is null and the device macro state is shown instead.</summary>
public sealed record RemainingTimeEstimate(PrintProgressPhase Phase, double? RemainingSeconds, string? MacroState,
    double AfterStartSeconds, int RowIndex);

/// <summary>Remaining time by time-table semantics: a step function on the last row at or before the file position; never interpolates
/// by bytes. Pure model values, no correction.</summary>
public sealed class RemainingTimeModel
{
    private readonly ImmutableArray<TcoTimeRow> rows;
    public double TotalSeconds { get; }
    public long FileLength { get; }
    /// <summary>Index of the first row with layer >= 1 (first ;LAYER_CHANGE); its time is the end of the start sequence. Equals the
    /// end row when the file has no layer.</summary>
    public int StartBoundaryIndex { get; }
    public double StartSequenceEndSeconds => rows[StartBoundaryIndex].ModelTimeSeconds;
    public long StartSequenceEndOffset => rows[StartBoundaryIndex].ByteOffset;
    public ImmutableArray<TcoTimeRow> Rows => rows;

    private RemainingTimeModel(ImmutableArray<TcoTimeRow> rows, double total, long length, int boundary)
    { this.rows = rows; TotalSeconds = total; FileLength = length; StartBoundaryIndex = boundary; }

    public static KernelResult<RemainingTimeModel> Create(ImmutableArray<TcoTimeRow> rows, double totalSeconds, long fileLength)
    {
        if (!double.IsFinite(totalSeconds) || totalSeconds < 0 || fileLength <= 0)
            return new(ErrorCode.InvalidArgument, null, "A finite total_s and a positive file size are required.");
        var valid = TimeTable.Validate(rows, totalSeconds, fileLength);
        if (!valid.IsSuccess) return new(valid.ErrorCode, null, valid.Message);
        int boundary = rows.Length - 1;
        for (int i = 0; i < rows.Length; i++) if (rows[i].Layer >= 1) { boundary = i; break; }
        return new(ErrorCode.Success, new(rows, totalSeconds, fileLength, boundary));
    }

    /// <summary>For live progress: offsets are only meaningful on the same bytes (the upload guarantees it).</summary>
    public static KernelResult<RemainingTimeModel> CreateForUpload(ImmutableArray<TcoTimeRow> rows, double totalSeconds, long fileLength,
        string sliceGcodeSha256, string uploadedGcodeSha256)
        => !string.Equals(sliceGcodeSha256, uploadedGcodeSha256, StringComparison.Ordinal) || string.IsNullOrEmpty(sliceGcodeSha256)
            ? new(ErrorCode.ProtocolMismatch, null, "Uploaded bytes differ from the slice; remaining time is not shown.")
            : Create(rows, totalSeconds, fileLength);

    /// <param name="filePosition">Byte position from the device (Moonraker virtual_sdcard.file_position).</param>
    /// <param name="macroState">Device macro state (e.g. "heating", "probing"), shown during the start sequence.</param>
    public KernelResult<RemainingTimeEstimate> Estimate(long filePosition, string? macroState = null)
    {
        if (filePosition < 0 || filePosition > FileLength)
            return new(ErrorCode.InvalidArgument, null, "File position is outside the sliced file; no extrapolation.");
        double afterStart = Math.Max(0, TotalSeconds - StartSequenceEndSeconds);
        if (filePosition < StartSequenceEndOffset)
            return new(ErrorCode.Success, new(PrintProgressPhase.StartSequence, null, macroState, afterStart, -1));
        int k = LastRowAtOrBefore(filePosition);
        double remaining = Math.Max(0, TotalSeconds - rows[k].ModelTimeSeconds);
        var phase = filePosition == FileLength ? PrintProgressPhase.Finished : PrintProgressPhase.Printing;
        return new(ErrorCode.Success, new(phase, remaining, null, afterStart, k));
    }

    /// <summary>Start-sequence step at a file position: the model time of the last row at or before it and the next larger model time among
    /// the start-sequence rows. The exporter books the time of several start-macro steps on one row, so a step is the run of rows
    /// sharing one model time.</summary>
    public (double Start, double End) StartStep(long filePosition)
    {
        int k = LastRowAtOrBefore(filePosition);
        double start = k >= 0 ? Math.Min(rows[k].ModelTimeSeconds, StartSequenceEndSeconds) : 0;
        double end = StartSequenceEndSeconds;
        for (int i = k + 1; i <= StartBoundaryIndex; i++)
            if (rows[i].ModelTimeSeconds > start) { end = Math.Min(rows[i].ModelTimeSeconds, StartSequenceEndSeconds); break; }
        return (start, Math.Max(start, end));
    }

    public double? ModelTimeAtLayerStart(long layer)
    {
        foreach (var row in rows) if (row.Layer == layer) return row.ModelTimeSeconds;
        return null;
    }

    private int LastRowAtOrBefore(long position)
    {
        int lo = 0, hi = rows.Length - 1, found = -1;
        while (lo <= hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (rows[mid].ByteOffset <= position) { found = mid; lo = mid + 1; } else hi = mid - 1;
        }
        return found;
    }
}
