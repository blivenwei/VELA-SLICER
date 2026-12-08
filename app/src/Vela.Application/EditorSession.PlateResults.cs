using Vela.Application.Tco;
namespace Vela.Application;

/// <summary>The slice state of one plate: empty, not sliced (or outdated), sliced with a current result.</summary>
public enum PlateSliceState { Empty, Unsliced, Sliced }

public sealed record PlateResultView(PlateView Plate, PlateSliceState State, SliceSnapshot? Slice);

public enum PlateResultAvailabilityState { NeverSliced, Current, Stale }

/// <summary>Evidence from the existing result identity. Model/settings stay one category: the fingerprint does not retain enough
/// provenance to name a changed parameter.</summary>
[Flags]
public enum PlateResultChange { None = 0, ModelOrSettings = 1, Tco = 2, DimensionCalibration = 4 }

public sealed record PlateResultAvailability(PlateResultAvailabilityState State, PlateResultChange Changes);

// Per-plate slice results. Each slice files its result under its plate with the plate's content fingerprint; a result is current while
// the fingerprint still matches and the TCO switches are as the slice read them. Editing one plate outdates only the plates whose content
// changed. A result taken over by a later scene revision is re-published at that revision so every downstream revision check sees it.
// The native Worker keeps only the last slice's job: the TCO answers the panel and the uploaded time table need are read right after each
// slice of a multi-plate scene and pinned (TcoJobResultsCache).
public sealed partial class EditorSession
{
    // DimCal: the dimension calibration inputs the slice read.
    private sealed record PlateResult(string Key, string Fingerprint, PreviewSnapshot Preview, SliceSnapshot? Slice, long TcoInputVersion, DimCalInputs? DimCal = null);
    private readonly Lock plateResultsGate = new();
    private readonly Dictionary<string, PlateResult> plateResults = new(StringComparer.Ordinal);
    // The fingerprints of the last snapshot looked at (the UI asks many times per scene state).
    private (long Revision, long Load, string Config, object? Geometry, object? Filaments, object? Paint, object? Authority, Dictionary<int, string> Prints)? fingerprintMemo;

    private string Fingerprint(SceneSnapshot snapshot, IReadOnlyList<PlateView> plates, int index)
    {
        var load = Document.LoadGeneration;
        lock (plateResultsGate)
        {
            if (fingerprintMemo is not { } memo || memo.Revision != snapshot.Revision || memo.Load != load || !ReferenceEquals(memo.Config, snapshot.ConfigurationJson)
                || !ReferenceEquals(memo.Geometry, snapshot.Geometry) || !ReferenceEquals(memo.Filaments, snapshot.ObjectFilaments)
                || !ReferenceEquals(memo.Paint, snapshot.Paint) || !ReferenceEquals(memo.Authority, snapshot.ProjectAuthority))
                fingerprintMemo = memo = (snapshot.Revision, load, snapshot.ConfigurationJson, snapshot.Geometry, snapshot.ObjectFilaments, snapshot.Paint, snapshot.ProjectAuthority, new());
            if (!memo.Prints.TryGetValue(index, out var print)) memo.Prints[index] = print = PlateResultFingerprint.Compute(snapshot, load, plates, index);
            // Moves not synchronised yet: no stored result describes this state.
            return snapshot.Transforms.IsEmpty ? print : print + "|pending";
        }
    }

    private (string Key, string Fingerprint) SlicedPlate(SceneSnapshot snapshot, ulong? plateEntityId = null)
    {
        var plates = ReadPlates(snapshot);
        var index = plateEntityId is { } entity && plates.FirstOrDefault(p => p.EntityId == entity) is { } chosen ? chosen.Index : ActiveIndex(snapshot);
        var plate = index < plates.Count ? plates[index] : new PlateView(0, 0, "", false, 0, 0, []);
        return (PlateResultFingerprint.Key(snapshot, plate), Fingerprint(snapshot, plates, index));
    }

    // A slice starts: the plate's previous result goes; the other plates keep theirs.
    private void ForgetPlateResult(string key) { lock (plateResultsGate) plateResults.Remove(key); }

    private void StorePlateResult(string key, string fingerprint, PreviewSnapshot preview, SliceSnapshot? slice, long tcoInputVersion, DimCalInputs? dimCal = null)
    {
        lock (plateResultsGate) plateResults[key] = new(key, fingerprint, preview, slice, tcoInputVersion, dimCal);
        PinPlateTcoJobs();
    }

    private void AttachPlateSlice(SliceSnapshot slice)
    {
        lock (plateResultsGate)
            foreach (var entry in plateResults.Values)
                if (entry.Preview.JobId == slice.Preview.JobId) { plateResults[entry.Key] = entry with { Preview = slice.Preview, Slice = slice }; return; }
    }

    /// <summary>Test seam: files <paramref name="slice"/> as plate <paramref name="index"/>'s result for the current scene.</summary>
    internal void PublishPlateResultForTests(int index, SliceSnapshot slice)
    {
        var snapshot = Document.Snapshot();
        var plates = ReadPlates(snapshot);
        StorePlateResult(PlateResultFingerprint.Key(snapshot, plates[index]), Fingerprint(snapshot, plates, index), slice.Preview, slice,
            tcoSwitches?.InputVersion ?? Interlocked.Read(ref sliceTcoInputVersion));
    }

    private void ClearPlateResults()
    {
        lock (plateResultsGate) { plateResults.Clear(); fingerprintMemo = null; }
    }

    // The TCO answers of every kept plate result stay in the cache although the Worker no longer holds their jobs.
    private void PinPlateTcoJobs()
    {
        TcoJobKey[] keys = [];
        if (IsMultiPlate) lock (plateResultsGate) keys = plateResults.Values.Select(r => r.Preview.TcoJob?.KeyFor(SessionId)).OfType<TcoJobKey>().ToArray();
        tcoJobResults?.Pin(keys);
    }

    /// <summary>The current result of plate <paramref name="index"/> (re-published at the scene's revision when an edit of another plate
    /// moved it), or null.</summary>
    private PlateResult? CurrentPlateResult(SceneSnapshot snapshot, IReadOnlyList<PlateView> plates, int index)
    {
        if (lifetime.IsCancellationRequested) return null;
        var plate = index >= 0 && index < plates.Count ? plates[index] : new PlateView(0, 0, "", false, 0, 0, []);
        var key = PlateResultFingerprint.Key(snapshot, plate);
        PlateResult? entry;
        lock (plateResultsGate) plateResults.TryGetValue(key, out entry);
        if (entry is null) return null;
        if (tcoSwitches is { } switches && switches.InputVersion != entry.TcoInputVersion) return null;
        if (!DimCalCurrent(entry.DimCal)) return null;
        if (entry.Preview.SceneRevision == snapshot.Revision && entry.Fingerprint == Fingerprint(snapshot, plates, index)) return entry;
        if (entry.Fingerprint != Fingerprint(snapshot, plates, index)) return null;
        var preview = entry.Preview with { SceneRevision = snapshot.Revision };
        var rebased = entry with { Preview = preview, Slice = entry.Slice is { } slice ? slice with { SceneRevision = snapshot.Revision, Preview = preview } : null };
        // Lock order is Document, then plate results (publication files results under the Document lock): never ask the
        // Document while holding the plate results.
        if (!Document.IsSettled(snapshot.Revision)) return null;
        lock (plateResultsGate)
        {
            if (!plateResults.TryGetValue(key, out var stored) || !ReferenceEquals(stored, entry))
                return stored is not null && stored.Preview.SceneRevision == snapshot.Revision && stored.Fingerprint == entry.Fingerprint ? stored : null;
            plateResults[key] = rebased;
        }
        return rebased;
    }

    private PlateResult? ActivePlateResult()
    {
        var snapshot = Document.Snapshot();
        var plates = ReadPlates(snapshot);
        return CurrentPlateResult(snapshot, plates, ActiveIndex(snapshot));
    }

    // Before per-plate results (and for tests that set it): the last slice, current at its own revision. Single plate only.
    private PreviewSnapshot? LegacyPreview => !lifetime.IsCancellationRequested && !IsMultiPlate && Volatile.Read(ref latestPreview) is { } preview
        && Document.IsSettled(preview.SceneRevision) && TcoInputCurrent && DimCalInputCurrent ? preview : null;
    private SliceSnapshot? LegacySlice => !lifetime.IsCancellationRequested && !IsMultiPlate && Volatile.Read(ref latestSlice) is { } slice
        && Document.IsSettled(slice.SceneRevision) && TcoInputCurrent && DimCalInputCurrent ? slice : null;
    // A legacy result without a recorded key (tests that set it) stays current as before.
    private bool DimCalInputCurrent => DimCalCurrent(Volatile.Read(ref sliceDimCalInputs));

    public PreviewSnapshot? CurrentPreview => ActivePlateResult()?.Preview ?? LegacyPreview;

    /// <summary>The active plate's current preview with the world offset it is drawn at, both read from one scene state; null when
    /// none or outdated.</summary>
    public (PreviewSnapshot Preview, System.Numerics.Vector3 Origin)? CurrentPreviewPlacement()
    {
        var snapshot = Document.Snapshot();
        var plates = ReadPlates(snapshot);
        var index = ActiveIndex(snapshot);
        return (CurrentPlateResult(snapshot, plates, index)?.Preview ?? LegacyPreview) is { } preview ? (preview, PreviewOrigin(preview, plates, index)) : null;
    }

    /// <summary>Where the preview of plate <paramref name="index"/> is drawn: a SliceCore slice is in its plate's bed coordinates (the plate is
    /// moved to the origin before slicing), so it goes to the plate's grid cell, as the original's G-code processor adds the plate origin. The
    /// libslic3r Worker's preview already carries that offset (zero).</summary>
    internal static System.Numerics.Vector3 PreviewOrigin(PreviewSnapshot preview, IReadOnlyList<PlateView> plates, int index) =>
        preview.Producer is { IsSliceCore: true } && plates.Count > 1 && index >= 0 && index < plates.Count
            ? new((float)plates[index].OriginX, (float)plates[index].OriginY, 0) : System.Numerics.Vector3.Zero;

    public SliceSnapshot? CurrentSlice => ActivePlateResult() is { } result ? result.Slice : LegacySlice;

    /// <summary>The current slice produced by job <paramref name="jobId"/>, whichever plate it belongs to (an upload of plate 2 stays sendable
    /// while plate 3 is shown), or null once outdated or replaced.</summary>
    public SliceSnapshot? CurrentSliceOfJob(Guid jobId)
    {
        if (jobId == Guid.Empty) return null;
        var snapshot = Document.Snapshot();
        var plates = ReadPlates(snapshot);
        for (var i = 0; i < Math.Max(1, plates.Count); i++)
            if (CurrentPlateResult(snapshot, plates, i) is { Slice: { } slice } && slice.Preview.JobId == jobId) return slice;
        return LegacySlice is { } legacy && legacy.Preview.JobId == jobId ? legacy : null;
    }

    public IReadOnlyList<PlateResultView> PlateResults
    {
        get
        {
            var snapshot = Document.Snapshot();
            var plates = ReadPlates(snapshot);
            var views = new List<PlateResultView>(plates.Count);
            for (var i = 0; i < plates.Count; i++)
            {
                var slice = CurrentPlateResult(snapshot, plates, i)?.Slice ?? (plates.Count == 1 ? LegacySlice : null);
                var empty = plates[i].Members.Count == 0 && (plates.Count > 1 || Meshes.Count == 0);
                views.Add(new(plates[i], slice is not null ? PlateSliceState.Sliced : empty ? PlateSliceState.Empty : PlateSliceState.Unsliced, slice));
            }
            return views;
        }
    }

    /// <summary>Explains a plate's exportable result without removing it; the CurrentSlice fingerprint/TCO checks remain the authority.
    /// NeverSliced means no retained complete slice (including a preview whose G-code publication is pending). Callers combine it with their
    /// own busy/closing/empty-plate gates.</summary>
    public PlateResultAvailability GetPlateResultAvailability(int index)
    {
        var snapshot = Document.Snapshot();
        var plates = ReadPlates(snapshot);
        if (index < 0 || index >= Math.Max(1, plates.Count) || lifetime.IsCancellationRequested)
            return new(PlateResultAvailabilityState.NeverSliced, PlateResultChange.None);
        // Preserve CurrentSlice's precedence: a current preview without published G-code cannot
        // fall back to a previous job, whereas a stale per-plate result may use the legacy path.
        if (CurrentPlateResult(snapshot, plates, index) is { } current)
            return new(current.Slice is not null ? PlateResultAvailabilityState.Current : PlateResultAvailabilityState.NeverSliced, PlateResultChange.None);
        if (plates.Count <= 1 && LegacySlice is not null)
            return new(PlateResultAvailabilityState.Current, PlateResultChange.None);
        var plate = index < plates.Count ? plates[index] : new PlateView(0, 0, "", false, 0, 0, []);
        PlateResult? retained;
        lock (plateResultsGate) plateResults.TryGetValue(PlateResultFingerprint.Key(snapshot, plate), out retained);
        if (retained is { Slice: not null })
        {
            var changes = PlateResultChange.None;
            if (retained.Fingerprint != Fingerprint(snapshot, plates, index)) changes |= PlateResultChange.ModelOrSettings;
            if (tcoSwitches is { } switches && switches.InputVersion != retained.TcoInputVersion) changes |= PlateResultChange.Tco;
            if (!DimCalCurrent(retained.DimCal)) changes |= PlateResultChange.DimensionCalibration;
            // A concurrent document publication must never advertise the old snapshot as current.
            if (!Document.IsSettled(snapshot.Revision)) changes |= PlateResultChange.ModelOrSettings;
            return new(changes == PlateResultChange.None ? PlateResultAvailabilityState.Current : PlateResultAvailabilityState.Stale, changes);
        }
        // Compatibility path before per-plate publication (single plate only), as CurrentSlice.
        if (plates.Count <= 1 && Volatile.Read(ref latestSlice) is { } legacy)
        {
            var changes = PlateResultChange.None;
            if (!Document.IsSettled(legacy.SceneRevision)) changes |= PlateResultChange.ModelOrSettings;
            if (!TcoInputCurrent) changes |= PlateResultChange.Tco;
            if (!DimCalInputCurrent) changes |= PlateResultChange.DimensionCalibration;
            return new(changes == PlateResultChange.None ? PlateResultAvailabilityState.Current : PlateResultAvailabilityState.Stale, changes);
        }
        return new(PlateResultAvailabilityState.NeverSliced, PlateResultChange.None);
    }

    // Every result file any plate keeps (export targets must not overwrite them).
    private IEnumerable<string> PlateResultPaths()
    {
        lock (plateResultsGate) return plateResults.Values.SelectMany(r => new[] { r.Preview.Path, r.Slice?.GcodePath }).OfType<string>().ToArray();
    }

    private bool AnyCurrentResultOwns(TcoJobSnapshot job)
    {
        var snapshot = Document.Snapshot();
        var plates = ReadPlates(snapshot);
        for (var i = 0; i < Math.Max(1, plates.Count); i++)
            if (ReferenceEquals(CurrentPlateResult(snapshot, plates, i)?.Preview.TcoJob, job)) return true;
        return ReferenceEquals(LegacySlice?.TcoJob, job);
    }

    // After a slice of a multi-plate scene: read the TCO answers of its job while the Worker still holds it (the next plate's
    // slice releases it). Best effort; a failed query leaves that panel section to report its error.
    private async Task PrefetchPlateTcoAnswersAsync(PreviewSnapshot preview, CancellationToken ct)
    {
        if (!IsMultiPlate || preview.TcoJob is not { } job) return;
        PinPlateTcoJobs();
        var key = job.KeyFor(SessionId);
        var cache = TcoJobResults;
        try
        {
            await cache.TimeBreakdownAsync(key, ct).ConfigureAwait(false);
            await cache.HeaterPlanAsync(key, ct).ConfigureAwait(false);
            await cache.PurgePlanAsync(key, ct).ConfigureAwait(false);
            await cache.LanePlanAsync(key, ct).ConfigureAwait(false);
            await cache.ToolchangeEventsAsync(key, ct).ConfigureAwait(false);
            await cache.TimeTableAsync(key, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException or InvalidOperationException)
        { System.Diagnostics.Trace.WriteLine("TCO prefetch: " + ex.Message); }
    }
}
