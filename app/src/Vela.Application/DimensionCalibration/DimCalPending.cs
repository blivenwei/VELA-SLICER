using System.Globalization;
using System.Text.Json;
using Vela.Contracts;

namespace Vela.Application.DimensionCalibration;

// Calibration pieces generated and not yet measured: calibration/dimension/pending.json in the user data folder, schema 3; written
// under a lock file to a temporary file that replaces the old one; never overwritten when it cannot be read. A schema 2 file reads,
// but its slice records have no compensations, so its pieces cannot be entered; the next write makes the file schema 3.

/// <summary>One quantity to measure on a piece: kind (outer / hole / foot), feature name and nominal size (mm).</summary>
public sealed record DimCalPendingFeature(string Kind, string Feature, double Nominal);

/// <summary>One head of a pending piece: the slot that really prints on it, the preset, the slot's <c>filament_shrink</c> and the
/// head's nozzle diameter and process when the piece was generated, the quantities, and whether its measurements were saved already.</summary>
public sealed record DimCalPendingHead(int Head, int Slot, DimCalPresetRef Preset, string FilamentShrink, string NozzleDiameter, DimCalProcessInfo Process,
    DimCalPendingFeature[] Features, bool Saved = false);

/// <summary>The contour, hole and elephant foot compensation (mm) head <see cref="Head"/>'s piece was sliced with;
/// <see cref="Source"/> <c>engine</c> when the engine reported calibration applied to the piece (some value taken from its report),
/// else <c>config</c> (all from the configuration sent).</summary>
public sealed record DimCalPendingCompensation(int Head, int Slot, double Contour, double Hole, double Foot, string Source)
{
    public const string Engine = "engine", Config = "config";
    [System.Text.Json.Serialization.JsonIgnore] public DimCalCompensation Values => new(Contour, Hole, Foot);
}

/// <summary>The piece's last slice in the tab the wizard opened: the reply's <c>shrinkage.xyFactor</c> as written, k = 1 / xyFactor,
/// when, and each head's compensation in force (null: not known, the piece cannot be entered).</summary>
public sealed record DimCalPendingSlice(string XyFactor, double K, string SlicedAt, DimCalPendingCompensation[]? Compensations = null)
{
    public DimCalCompensation? CompensationOf(int head) => Compensations?.FirstOrDefault(c => c.Head == head)?.Values;
}

public sealed record DimCalPendingItem(string SessionId, string CreatedAt, string PiecePath, DimCalPendingSlice? Slice, DimCalPendingHead[] Heads)
{
    public static DimCalPendingFeature[] GeneralFeatures { get; } = DimCalFit.GeneralFeatures.Select(f => new DimCalPendingFeature(f.Kind, f.Feature, f.Nominal)).ToArray();

    public static bool Valid(DimCalPendingItem? item) => item is { SessionId.Length: > 0, CreatedAt: not null, PiecePath.Length: > 0, Heads.Length: > 0 }
        && Guid.TryParse(item.SessionId, out _)
        && (item.Slice is null || item.Slice is { XyFactor.Length: > 0, SlicedAt: not null } && double.IsFinite(item.Slice.K) && item.Slice.K > 0
            && (item.Slice.Compensations is null || ValidCompensations(item.Slice.Compensations, item.Heads)))
        && item.Heads.All(h => h is { Head: >= 1 and <= 4, Slot: >= 1, Preset.Name.Length: > 0, FilamentShrink: not null, NozzleDiameter.Length: > 0, Process: not null, Features.Length: > 0 }
            && h.Features.All(f => f is not null && f.Kind is DimCalFit.Outer or DimCalFit.Hole or DimCalFit.Foot && f.Feature is { Length: > 0 }
                && double.IsFinite(f.Nominal) && f.Nominal > 0 && f.Nominal <= 1000))
        && item.Heads.Select(h => h.Head).Distinct().Count() == item.Heads.Length;

    private static bool ValidCompensations(DimCalPendingCompensation[] compensations, DimCalPendingHead[] heads) =>
        compensations.Length == heads.Length
        && compensations.All(c => c is not null && c.Source is DimCalPendingCompensation.Engine or DimCalPendingCompensation.Config
            && double.IsFinite(c.Contour) && double.IsFinite(c.Hole) && double.IsFinite(c.Foot) && c.Foot >= 0
            && heads.Count(h => h is not null && h.Head == c.Head && h.Slot == c.Slot) == 1)
        && compensations.Select(c => c.Head).Distinct().Count() == compensations.Length;

    /// <summary>The slice record of a reply (null: the reply had no shrinkage), with the heads' compensations in force (null: not known).</summary>
    public static DimCalPendingSlice? SliceOf(string? xyFactor, DateTimeOffset now, DimCalPendingCompensation[]? compensations = null) =>
        xyFactor is not null && double.TryParse(xyFactor, NumberStyles.Float, CultureInfo.InvariantCulture, out var factor) && double.IsFinite(factor) && factor > 0
            ? new(xyFactor, 1 / factor, now.UtcDateTime.ToString("O", CultureInfo.InvariantCulture), compensations) : null;
}

public sealed record DimCalPendingFile(int SchemaVersion, DimCalPendingItem[] Pending)
{
    public const int Schema = 3;
    /// <summary>Still read: its slice records have no compensations.</summary>
    public const int PreviousSchema = 2;
    public static DimCalPendingFile Empty { get; } = new(Schema, []);
}

public sealed class DimCalPendingStore
{
    public const string FileName = "pending.json";
    public const int MaximumFileBytes = 4 * 1024 * 1024;
    internal static TimeSpan LockTimeout { get; set; } = TimeSpan.FromSeconds(5);
    private readonly SemaphoreSlim writer = new(1, 1);

    public string Path { get; }
    public string Directory => System.IO.Path.GetDirectoryName(Path)!;
    public string LockPath => Path + ".lock";

    public DimCalPendingStore(string path) => Path = System.IO.Path.GetFullPath(path);

    // The slice records still being written by a piece tab of this process, by list file and piece: the last one's task, true when it
    // was written. A save waits for it first and refuses when it could not be written (the file alone may still hold an earlier
    // slice's k).
    private static readonly Dictionary<(string Path, string SessionId), Task<bool>> sliceWrites = [];

    public void TrackSliceWrite(string sessionId, Task<bool> write)
    {
        lock (sliceWrites) sliceWrites[(Path, sessionId)] = write;
    }

    /// <summary>Waits for the latest slice record write of <paramref name="sessionId"/> in this process, also one registered while
    /// waiting; false when it failed (the list does not hold the last slice). True when there is none.</summary>
    public async Task<bool> SliceWrittenAsync(string sessionId)
    {
        while (true)
        {
            Task<bool>? write;
            lock (sliceWrites) sliceWrites.TryGetValue((Path, sessionId), out write);
            if (write is null) return true;
            var written = await write.ConfigureAwait(false);
            lock (sliceWrites)
                if (!sliceWrites.TryGetValue((Path, sessionId), out var latest) || ReferenceEquals(latest, write)) return written;
        }
    }

    public static DimCalPendingStore InDataRoot(string dataRoot) => new(System.IO.Path.Combine(dataRoot, "calibration", "dimension", FileName));

    public KernelResult<DimCalPendingFile> Load()
    {
        byte[] bytes;
        try
        {
            using var stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > MaximumFileBytes) return new(ErrorCode.ConfigurationInvalid, null, "The pending calibration list exceeds 4 MiB.");
            bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return new(ErrorCode.Success, DimCalPendingFile.Empty); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, null, ex.Message); }
        return Parse(bytes);
    }

    internal static KernelResult<DimCalPendingFile> Parse(byte[] bytes)
    {
        try
        {
            using var document = JsonDocument.Parse(bytes);
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("schemaVersion", out var version)
                || !version.TryGetInt32(out var number) || number is not (DimCalPendingFile.Schema or DimCalPendingFile.PreviousSchema))
                return new(ErrorCode.ConfigurationInvalid, null, "Unknown pending calibration list version.");
            var file = document.RootElement.Deserialize<DimCalPendingFile>(DimCalJson.Options);
            if (file is not { Pending: not null } || file.SchemaVersion != number || file.Pending.Any(p => p is null))
                return new(ErrorCode.ConfigurationInvalid, null, "Invalid pending calibration list.");
            // Schema 2 knew no compensations: whatever such a file says, its slices have none; held as schema 3.
            if (number == DimCalPendingFile.PreviousSchema)
                file = new(DimCalPendingFile.Schema, file.Pending.Select(p => p.Slice is { } slice ? p with { Slice = slice with { Compensations = null } } : p).ToArray());
            if (!file.Pending.All(DimCalPendingItem.Valid)
                || file.Pending.Select(p => p.SessionId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != file.Pending.Length)
                return new(ErrorCode.ConfigurationInvalid, null, "Invalid pending calibration list.");
            return new(ErrorCode.Success, file);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException or InvalidOperationException or FormatException)
        { return new(ErrorCode.ConfigurationInvalid, null, ex.Message); }
    }

    public Task<KernelResult<DimCalPendingFile>> AddAsync(DimCalPendingItem item, CancellationToken ct = default) =>
        DimCalPendingItem.Valid(item)
            ? UpdateAsync(file => file.Pending.Any(p => string.Equals(p.SessionId, item.SessionId, StringComparison.OrdinalIgnoreCase))
                ? new(ErrorCode.InvalidArgument, null, "The calibration piece is already listed.")
                : new(ErrorCode.Success, file with { Pending = [.. file.Pending, item] }), ct)
            : Task.FromResult(new KernelResult<DimCalPendingFile>(ErrorCode.InvalidArgument, null, "Invalid calibration piece record."));

    public Task<KernelResult<DimCalPendingFile>> RemoveAsync(string sessionId, CancellationToken ct = default) =>
        UpdateAsync(file => new(ErrorCode.Success, file with { Pending = file.Pending.Where(p => p.SessionId != sessionId).ToArray() }), ct);

    /// <summary>Records the piece's last slice (null clears it). No change when it is not listed. A slice whose compensations do not
    /// fit the record's heads is kept without them (the piece then cannot be entered).</summary>
    public Task<KernelResult<DimCalPendingFile>> SetSliceAsync(string sessionId, DimCalPendingSlice? slice, CancellationToken ct = default) =>
        UpdateAsync(file => new(ErrorCode.Success, file with { Pending = file.Pending.Select(p => p.SessionId != sessionId ? p
            : p with { Slice = slice is { Compensations: not null } && !DimCalPendingItem.Valid(p with { Slice = slice }) ? slice with { Compensations = null } : slice }).ToArray() }), ct);

    public Task<KernelResult<DimCalPendingFile>> MarkSavedAsync(string sessionId, IReadOnlyCollection<int> heads, CancellationToken ct = default) =>
        UpdateAsync(file => new(ErrorCode.Success, file with { Pending = file.Pending.Select(p => p.SessionId != sessionId ? p
            : p with { Heads = p.Heads.Select(h => heads.Contains(h.Head) ? h with { Saved = true } : h).ToArray() }).ToArray() }), ct);

    /// <summary>"Rebuild": renames a damaged file to <c>pending.json.&lt;UTC&gt;.bad</c>; the list is then empty.</summary>
    public async Task<KernelResult> SetAsideDamagedAsync(CancellationToken ct = default)
    {
        try { await writer.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled); }
        try
        {
            using var held = await AcquireLockAsync(ct).ConfigureAwait(false);
            if (held is null) return new(ErrorCode.Busy, "The pending calibration list is locked by another program.");
            if (!File.Exists(Path)) return new(ErrorCode.Success);
            File.Move(Path, Path + "." + DateTime.UtcNow.ToString("yyyyMMddTHHmmssfffZ", CultureInfo.InvariantCulture) + ".bad");
            return new(ErrorCode.Success);
        }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, ex.Message); }
        finally { writer.Release(); }
    }

    private async Task<KernelResult<DimCalPendingFile>> UpdateAsync(Func<DimCalPendingFile, KernelResult<DimCalPendingFile>> change, CancellationToken ct)
    {
        try { await writer.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, null); }
        string? temporary = null;
        try
        {
            return await Task.Run(async () =>
            {
                using var held = await AcquireLockAsync(ct).ConfigureAwait(false);
                if (held is null) return new KernelResult<DimCalPendingFile>(ErrorCode.Busy, null, "The pending calibration list is locked by another program.");
                var current = Load();   // under the lock: the latest file is the base, never an earlier copy
                if (!current.IsSuccess) return current;
                var changed = change(current.Value!);
                if (!changed.IsSuccess) return changed;
                var bytes = JsonSerializer.SerializeToUtf8Bytes(changed.Value!, DimCalJson.Options);
                if (bytes.Length > MaximumFileBytes) return new(ErrorCode.InvalidArgument, null, "The pending calibration list would exceed 4 MiB.");
                if (!Parse(bytes).IsSuccess) return new(ErrorCode.InternalError, null, "The pending calibration list was not written: it would not read back.");
                ct.ThrowIfCancellationRequested();
                System.IO.Directory.CreateDirectory(Directory);
                temporary = Path + "." + Guid.NewGuid().ToString("N") + ".partial";
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                { output.Write(bytes); output.Flush(flushToDisk: true); }
                File.Move(temporary, Path, overwrite: true); temporary = null;
                return changed;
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
        System.IO.Directory.CreateDirectory(Directory);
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
