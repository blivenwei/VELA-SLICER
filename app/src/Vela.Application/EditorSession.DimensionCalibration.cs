using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Application.DimensionCalibration;
using Vela.Contracts;

namespace Vela.Application;

/// <summary>What happened to one preset when a measurement session was saved.</summary>
public enum DimCalSaveStatus { Saved, AlreadySaved, Skipped, Failed }

/// <summary>One preset of a saved session: the preset the heads measured with, the heads, what happened, the preset the data went
/// into (a new user preset for a system preset), a failure message, and the shrinkage before and after.</summary>
public sealed record DimCalSaveGroup(string Preset, bool System, IReadOnlyList<int> Heads, DimCalSaveStatus Status, string? SavedAs = null,
    ErrorCode Error = ErrorCode.Success, string? Message = null, string? OldShrink = null, string? NewShrink = null);

/// <summary>What a calibrated preset's write meant for an open project.</summary>
public enum DimCalRefreshOutcome { NotUsed, Updated, EditedKept, ProjectRefreshed, ProjectNotRefreshed, Failed }

// Dimension calibration, application side: the user filament presets carry the data; the catalog of them is read from the user
// preset folder (and the engine's list), watched, and read again before a slice builds its apply table and before an upload.
// Calibration never makes a slice fail.
public sealed partial class EditorSession
{
    private DimCalCatalog dimCalCatalog = DimCalCatalog.Empty;
    private Task dimCalLoad = Task.CompletedTask;
    private readonly SemaphoreSlim dimCalSaveGate = new(1, 1);
    private readonly object dimCalReadGate = new();
    private DimCalInputs? sliceDimCalInputs;
    private int dimCalWatching;

    /// <summary>What a slice result depends on in the calibration data: the (preset, diameter) cells its plate uses and a key made from
    /// what the presets said about those cells.</summary>
    internal sealed record DimCalInputs(IReadOnlyList<(string Preset, string Diameter)> Cells, string Key);

    /// <summary>Raised (on a pool thread) when the catalog of calibrated presets changed, or when the calibration page changed this
    /// scene's presets or shrinkage from outside its window: the window shows the scene again and reads the preset list again.</summary>
    public event Action? DimensionCalibrationChanged;

    internal void RaiseDimensionCalibrationChanged() => DimensionCalibrationChanged?.Invoke();

    public DimCalCatalog DimensionCalibrationCatalog => Volatile.Read(ref dimCalCatalog);
    internal Task DimensionCalibrationLoaded => dimCalLoad;

    /// <summary>Only an engine that declares the capability itself gets the table (a forwarded default handling does not count: an
    /// older SliceCore would drop the field silently).</summary>
    public bool DimensionCalibrationSupported => Declares(DimCalApplyTable.Capability);

    /// <summary>The engine takes <c>patch</c> and <c>save</c> extensions (saving calibration, the tick).</summary>
    public bool DimensionCalibrationPatchSupported => Declares(UserPresetPatchCapability);

    public const string UserPresetPatchCapability = "user-preset-patch";

    private bool Declares(string capability) =>
        SliceCore is { } core && core.Commands.TryGetValue(capability, out var handling) && handling is "self" or "partial";

    /// <summary>Reads the catalog on the thread pool and watches <c>filament/*.json</c> of the user preset folder (a change is read again
    /// after 200 ms; a failed watcher is replaced by polling every 5 s).</summary>
    public void UseDimensionCalibrationCatalog()
    {
        dimCalLoad = Task.Run(() => ReloadDimensionCalibrationAsync(useList: true));
        if (Interlocked.Exchange(ref dimCalWatching, 1) == 1) return;
        var folder = Path.Combine(UserPresetDirectory, "filament");
        try
        {
            Directory.CreateDirectory(folder);
            var watcher = new FileSystemWatcher(folder, "*.json")
            { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime, IncludeSubdirectories = false };
            FileSystemEventHandler changed = (_, _) => ScheduleDimensionCalibrationRefresh();
            watcher.Changed += changed; watcher.Created += changed; watcher.Deleted += changed;
            watcher.Renamed += (_, _) => ScheduleDimensionCalibrationRefresh();
            watcher.Error += (_, e) =>
            {
                Diagnostics.AppLog.Warning("dimcal", "preset watcher failed, polled instead: " + e.GetException().Message);
                watcher.EnableRaisingEvents = false;
                StartDimensionCalibrationPolling();
                ScheduleDimensionCalibrationRefresh();
            };
            watcher.EnableRaisingEvents = true;
            lifetime.Token.Register(watcher.Dispose);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or PlatformNotSupportedException)
        {
            Diagnostics.AppLog.Warning("dimcal", "presets not watched, polled instead: " + ex.Message);
            StartDimensionCalibrationPolling();
        }
    }

    private int dimCalPolling;
    private void StartDimensionCalibrationPolling()
    {
        if (Interlocked.Exchange(ref dimCalPolling, 1) == 1 || lifetime.IsCancellationRequested) return;
        var timer = new Timer(_ => ScheduleDimensionCalibrationRefresh(), null, PollInterval, PollInterval);
        lifetime.Token.Register(() => timer.Dispose());
    }

    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

    private int dimCalRefreshQueued;
    private void ScheduleDimensionCalibrationRefresh()
    {
        if (lifetime.IsCancellationRequested || Interlocked.Exchange(ref dimCalRefreshQueued, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(200, lifetime.Token).ConfigureAwait(false);   // a write raises several events
                Interlocked.Exchange(ref dimCalRefreshQueued, 0);
                await dimCalLoad.ConfigureAwait(false);
                await ReloadDimensionCalibrationAsync(useList: true).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            finally { Interlocked.Exchange(ref dimCalRefreshQueued, 0); }
        });
    }

    /// <summary>Reads the catalog again: with <paramref name="useList"/> the engine's user preset list decides the names (when it can be
    /// had: not while slicing), else the folder alone. Publishes only a catalog that reads differently.</summary>
    private async Task ReloadDimensionCalibrationAsync(bool useList)
    {
        IReadOnlyList<(string Name, string File)>? listed = null;
        var listTicket = Interlocked.Increment(ref dimCalListTicket);
        if (useList && !lifetime.IsCancellationRequested && !IsSlicing)
        {
            try
            {
                var list = await GetUserPresetsAsync(PresetVendor(Document.Snapshot()), lifetime.Token).ConfigureAwait(false);
                if (list.IsSuccess) listed = DimCalCatalog.FromList(list.Value);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { Diagnostics.AppLog.Warning("dimcal", "user preset list not read: " + ex.Message); }
        }
        bool changed;
        lock (dimCalFileGate)
        {
            // A list asked before the list used last is older: the newer one stays; no list keeps the last one.
            if (listed is not null && listTicket < dimCalListUsed) listed = null;
            if (listed is not null) dimCalListUsed = listTicket;
            changed = PublishLocked(DimCalCatalog.Load(UserPresetDirectory, listed ?? Volatile.Read(ref dimCalCatalog).ListedFiles));
        }
        if (changed) DimensionCalibrationChanged?.Invoke();
    }

    private long dimCalListTicket, dimCalListUsed;

    // Every read of the preset files and its publication is one step under this lock, so an older state never replaces a newer one. The
    // engine's list is asked outside it.
    private readonly object dimCalFileGate = new();

    private bool PublishLocked(DimCalCatalog catalog)
    {
        bool changed;
        lock (dimCalReadGate)
        {
            var current = Volatile.Read(ref dimCalCatalog);
            changed = current.Digest != catalog.Digest || (current.Listed is null) != (catalog.Listed is null);
            if (changed) Volatile.Write(ref dimCalCatalog, catalog);
        }
        return changed;
    }

    /// <summary>The known preset files read again (calling thread; small files): before a slice builds its table and before an upload.</summary>
    internal DimCalCatalog RereadDimensionCalibration()
    {
        try
        {
            DimCalCatalog fresh;
            bool changed;
            lock (dimCalFileGate)
            {
                fresh = Volatile.Read(ref dimCalCatalog).Reread();
                changed = PublishLocked(fresh);
            }
            if (changed) DimensionCalibrationChanged?.Invoke();
            return fresh;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        { Diagnostics.AppLog.Warning("dimcal", "presets not read: " + ex.GetType().Name + ": " + ex.Message); }
        return Volatile.Read(ref dimCalCatalog);
    }

    public async Task RefreshDimensionCalibrationCatalogAsync()
    {
        await dimCalLoad.ConfigureAwait(false);
        await ReloadDimensionCalibrationAsync(useList: true).ConfigureAwait(false);
    }

    public Task RefreshDimensionCalibrationAsync() => Task.Run(() => { RereadDimensionCalibration(); });

    private bool DimCalCurrent(DimCalInputs? inputs) =>
        inputs is null || inputs.Key == DimCalApply.CellsKey(inputs.Cells, Volatile.Read(ref dimCalCatalog));

    public bool HasDimensionCalibrationData
    {
        get
        {
            var config = ActivePlateConfigurationJson();
            var catalog = Volatile.Read(ref dimCalCatalog);
            if (Volatile.Read(ref hasDimCalMemo) is { } memo && ReferenceEquals(memo.Config, config) && ReferenceEquals(memo.Catalog, catalog)) return memo.Has;
            var has = DimCalApply.Cells(DimCalConfig.Configuration(config), catalog).Count > 0;
            Volatile.Write(ref hasDimCalMemo, new(config, catalog, has));
            return has;
        }
    }

    private sealed record HasDimCalMemo(string Config, DimCalCatalog Catalog, bool Has);
    private HasDimCalMemo? hasDimCalMemo;

    public string ActivePlateConfigurationJson()
    {
        var snapshot = Document.Snapshot();
        return snapshot.ProjectAuthority is { } authority
            ? authority.Plates.FirstOrDefault(p => p.EntityId == authority.ActivePlateId)?.ConfigurationJson ?? snapshot.ConfigurationJson
            : snapshot.ConfigurationJson;
    }

    public IReadOnlyList<DimCalHeadRow> DimensionCalibrationHeadRows()
    {
        try { return DimCalOverview.HeadRows(DimCalConfig.Configuration(ActivePlateConfigurationJson()), Volatile.Read(ref dimCalCatalog)); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or ArgumentException)
        { Diagnostics.AppLog.Warning("dimcal", "plate heads not read: " + ex.Message); return []; }
    }

    // ---- slicing ----

    /// <summary>The apply table of a slice, built on the pool thread after the preset files were read again. Any failure slices without
    /// the table and says why.</summary>
    private (DimCalRequest Request, DimCalInputs Inputs) DimensionCalibrationRequest(SceneSnapshot snapshot, ulong? plateEntityId, CancellationToken ct)
    {
        if (!dimCalLoad.IsCompleted) dimCalLoad.Wait(ct);
        var catalog = RereadDimensionCalibration();
        IReadOnlyList<(string, string)> cells = [];
        try
        {
            if (PlateObjects(snapshot, plateEntityId) is { } plate)
                cells = DimCalApply.UsedCells(plate.Geometry, plate.Configuration, plate.Objects, snapshot.ProjectAuthority is null && snapshot.ObjectFilaments is { } map ? map.Get : null);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or InvalidDataException
            or FormatException or OverflowException or IndexOutOfRangeException or ArgumentException)
        { Diagnostics.AppLog.Warning("dimcal", "plate cells not read: " + ex.Message); }
        return (DimensionCalibrationRequest(snapshot, catalog, plateEntityId, ct), new(cells, DimCalApply.CellsKey(cells, catalog)));
    }

    private (SceneGeometry Geometry, string Configuration, int[] Objects, long[] Ids)? PlateObjects(SceneSnapshot snapshot, ulong? plateEntityId)
    {
        if (snapshot.Geometry is not { } geometry) return null;
        var plates = ReadPlates(snapshot);
        int index = plateEntityId is { } entity && plates.FirstOrDefault(p => p.EntityId == entity) is { } chosen ? chosen.Index : ActiveIndex(snapshot);
        var objectCount = geometry.Json.GetProperty("objects").GetArrayLength();
        var objects = plates.Count <= 1 ? Enumerable.Range(0, objectCount).ToArray()
            : plates[Math.Clamp(index, 0, plates.Count - 1)].Members.Select(m => m.ObjectIndex).Where(o => o >= 0 && o < objectCount).Distinct().Order().ToArray();
        if (snapshot.ProjectAuthority is { } authority)
            return (geometry, authority.Plates.First(p => p.EntityId == (plateEntityId ?? authority.ActivePlateId)).ConfigurationJson, objects,
                objects.Select(o => (long)geometry.Json.GetProperty("objects")[o].GetProperty("id").GetUInt64()).ToArray());
        return (geometry, snapshot.ConfigurationJson, objects, objects.Select(o => (long)o).ToArray());
    }

    private DimCalRequest DimensionCalibrationRequest(SceneSnapshot snapshot, DimCalCatalog catalog, ulong? plateEntityId, CancellationToken ct)
    {
        try
        {
            if (PlateObjects(snapshot, plateEntityId) is not { } plate) return DimCalRequest.None;
            var built = DimCalApply.Build(plate.Configuration, plate.Objects, plate.Ids, catalog, ct);
            if (built.Table is null) return DimCalRequest.None;
            return DimensionCalibrationSupported ? built : DimCalRequest.None with { AppReason = DimCalAppReason.CapabilityMissing };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or InvalidDataException
            or FormatException or OverflowException or IndexOutOfRangeException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            Diagnostics.AppLog.Warning("dimcal", "apply table not built: " + ex.GetType().Name + ": " + ex.Message);
            return DimCalRequest.None with { AppReason = DimCalAppReason.BuildFailed };
        }
    }

    /// <summary>The engine's calibration result for scene object <paramref name="objectIndex"/> in the active plate's current result;
    /// null when there is none or the slice used no calibration.</summary>
    public DimCalObjectOutcome? DimensionCalibrationFor(int objectIndex) => CurrentPreview?.DimensionCalibration?.ForObject(objectIndex);

    public DimCalSliceOutcome? DimensionCalibrationPlate() => CurrentPreview?.DimensionCalibration;

    // ---- the calibration piece tab ----

    /// <summary>This session is the tab the wizard opened for a calibration piece: every slice it completes records its shrink factor and
    /// each head's compensation in force in the pending record; scene object k is the piece of <c>Heads[k]</c> and still has the name
    /// <c>Names[k]</c> it was imported with (null: not checked). Held in memory only.</summary>
    public (DimCalPendingStore Store, string SessionId, IReadOnlyList<DimCalPieceHead> Heads, IReadOnlyList<string?> Names)? DimensionCalibrationPiece { get; set; }

    private Task dimCalPieceWrite = Task.CompletedTask;
    private const int PieceRecordAttempts = 10;
    private static readonly TimeSpan PieceRecordRetry = TimeSpan.FromSeconds(2);

    /// <summary>After a successful slice: the piece record takes this slice's <c>shrinkage.xyFactor</c> (none: cleared) and each head's
    /// compensation in force (not known: none), the later slice after the earlier one.</summary>
    private void NoteDimensionCalibrationPieceSlice(JsonElement? reply, SceneSnapshot snapshot, DimCalSliceOutcome outcome)
    {
        if (DimensionCalibrationPiece is not { } piece) return;
        var compensations = PieceCompensations(snapshot, piece.Heads, piece.Names, outcome);
        if (compensations is null) Diagnostics.AppLog.Warning("dimcal", "piece slice: the compensation in force is not known");
        var slice = DimCalPendingItem.SliceOf(DimCalApply.XyFactor(reply), DateTimeOffset.UtcNow, compensations);
        lock (dimCalReadGate)
        {
            var write = dimCalPieceWrite.ContinueWith(async _ =>
            {
                // A busy or failing list is tried again; the record of an earlier slice must not stay behind a later one. A save waits for it.
                for (var attempt = 0; ; attempt++)
                {
                    var written = await piece.Store.SetSliceAsync(piece.SessionId, slice).ConfigureAwait(false);
                    if (written.IsSuccess) return true;
                    Diagnostics.AppLog.Warning("dimcal", "piece slice not recorded: " + written.ErrorCode + " " + written.Message);
                    if (attempt >= PieceRecordAttempts - 1 || lifetime.IsCancellationRequested) return false;
                    try { await Task.Delay(PieceRecordRetry, lifetime.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return false; }
                }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
            piece.Store.TrackSliceWrite(piece.SessionId, write);
            dimCalPieceWrite = write;
        }
    }

    /// <summary>The compensation each head's piece was sliced with: scene object k is the piece of <paramref name="heads"/>[k] and must
    /// still be on the sliced plate with that head's slot and the name it was imported with (<paramref name="names"/>[k]); its
    /// configuration is the one sent for this slice with the object's own settings on top (a cleared one falls back to the plate); the
    /// engine's reported values win where it applied calibration. Null when a piece is not recognised, a value does not read, or the
    /// session is a complete project.</summary>
    internal DimCalPendingCompensation[]? PieceCompensations(SceneSnapshot snapshot, IReadOnlyList<DimCalPieceHead> heads, IReadOnlyList<string?> names, DimCalSliceOutcome? outcome)
    {
        try
        {
            if (snapshot.ProjectAuthority is not null || PlateObjects(snapshot, null) is not { } plate) return null;
            var objects = plate.Geometry.Json.GetProperty("objects");
            var plain = DimCalConfig.Configuration(plate.Configuration);
            var result = new DimCalPendingCompensation[heads.Count];
            for (var k = 0; k < heads.Count; k++)
            {
                if (!plate.Objects.Contains(k) || k >= objects.GetArrayLength()) return null;
                var obj = objects[k];
                if (k < names.Count && names[k] is { } expected && ObjectName(obj) != expected) return null;
                var config = DimCalConfig.Configuration(plate.Configuration, obj.TryGetProperty("config", out var layer) ? layer : null);
                foreach (var p in snapshot.ObjectFilaments?.Parameters ?? [])
                {
                    if (p.ObjectIndex != k || p.VolumeIndex != -1) continue;
                    if (p.Value is not null) config[p.Key] = p.Value;
                    else if (plain.TryGetValue(p.Key, out var original)) config[p.Key] = original;
                    else config.Remove(p.Key);
                }
                var slot = snapshot.ObjectFilaments?.Get(k, -1) is int given && given > 0 ? given
                    : config.TryGetValue("extruder", out var e) && int.TryParse(e.Trim().Trim('"'), NumberStyles.Integer, CultureInfo.InvariantCulture, out var own) && own > 0 ? own : 1;
                if (slot != heads[k].Slot) return null;
                if (DimCalPieceBuilder.InForce(heads[k].Head, slot, config, outcome?.ForObject(k)) is not { } found) return null;
                result[k] = found;
            }
            return result;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or IndexOutOfRangeException or ArgumentException)
        {
            Diagnostics.AppLog.Warning("dimcal", "piece compensation not read: " + ex.Message);
            return null;
        }
    }

    internal static string? ObjectName(JsonElement obj) => obj.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;

    internal Task DimensionCalibrationPieceWritten { get { lock (dimCalReadGate) return dimCalPieceWrite; } }

    // ---- writing presets ----

    private const string ChangedOnDisk = "User preset changed on disk";

    private object PatchPayload(DimCalPresetState preset, string? shrink, JsonObject extensions)
    {
        var payload = new JsonObject
        {
            ["op"] = "patch", ["vendor"] = PresetVendor(Document.Snapshot()), ["directory"] = UserPresetDirectory, ["type"] = "filament",
            ["name"] = preset.Name, ["expectSha256"] = preset.Sha256, ["extensions"] = extensions,
        };
        if (shrink is not null) payload["set"] = new JsonObject { ["filament_shrink"] = DimCalPresetFile.ShrinkValue(shrink) };
        return payload;
    }

    /// <summary>Reads <paramref name="name"/>'s file, lets <paramref name="change"/> decide the write (null: nothing to write), patches it
    /// with the digest read and repeats on a file changed meanwhile (at most 3 times). Not cancellable once the request is sent.</summary>
    private async Task<KernelResult> PatchPresetAsync(string name, Func<DimCalPresetState, KernelResult<(string? Shrink, JsonObject Extensions)?>> change, CancellationToken ct)
    {
        if (!DimensionCalibrationPatchSupported) return new(ErrorCode.Unsupported, "The slicing engine cannot save dimension calibration.");
        KernelResult last = new(ErrorCode.Busy, ChangedOnDisk);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var file = Volatile.Read(ref dimCalCatalog).Find(name)?.File;
            if (file is null || await Task.Run(() => DimCalCatalog.ReadFile(file), ct).ConfigureAwait(false) is not { } preset)
                return new(ErrorCode.InvalidArgument, "User preset does not exist: " + name);
            preset = preset with { Name = name };
            var decided = change(preset);
            if (!decided.IsSuccess) return new(decided.ErrorCode, decided.Message);
            if (decided.Value is not { } write) return new(ErrorCode.Success);
            ct.ThrowIfCancellationRequested();
            last = await UserPresetCommandAsync(_ => new(ErrorCode.Success, PatchPayload(preset, write.Shrink, write.Extensions)), CancellationToken.None).ConfigureAwait(false);
            if (last.ErrorCode != ErrorCode.Busy || last.Message != ChangedOnDisk) break;
        }
        return last;
    }

    /// <summary>The tick of a calibrated preset: only <c>u1tco_dimcal_apply</c> changes, not the shrinkage.</summary>
    public async Task<KernelResult> SetDimensionCalibrationApplyAsync(string preset, bool apply, CancellationToken ct = default)
    {
        try { await dimCalSaveGate.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled); }
        try
        {
            var done = await PatchPresetAsync(preset, state => state.Problem is not null
                ? new(ErrorCode.ConfigurationInvalid, null, "The dimension calibration data of this preset cannot be read.")
                : state.Record is null ? new(ErrorCode.InvalidArgument, null, "This preset has no dimension calibration.")
                : new(ErrorCode.Success, (null, new JsonObject { [DimCalPresetRecord.ApplyMember] = apply ? "1" : "0" })), ct).ConfigureAwait(false);
            await ReloadDimensionCalibrationAsync(useList: false).ConfigureAwait(false);
            return done;
        }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled); }
        finally { dimCalSaveGate.Release(); }
    }

    /// <summary>Deletes one nozzle diameter's points: the rest are fitted again and the shrinkage follows; nothing left is the same as
    /// <see cref="ClearDimensionCalibrationAsync"/>. The value is the shrinkage before and after (percent text).</summary>
    public Task<KernelResult<(string? Old, string New)>> DeleteDimensionCalibrationNozzleAsync(string preset, string diameter, CancellationToken ct = default) =>
        RewriteAsync(preset, state =>
        {
            if (state.Record is not { } record) return new(ErrorCode.InvalidArgument, null, "This preset has no dimension calibration.");
            if (DimCalMerge.WithoutDiameter(record, diameter) is not { } left) return Cleared();
            var text = DimCalPresetFile.Serialize(left);
            return text is null ? new(ErrorCode.InternalError, null, "The calibration data would not read back.")
                : new(ErrorCode.Success, (left.Shrink, new JsonObject { [DimCalPresetRecord.DataMember] = text }));
        }, ct);

    /// <summary>"Clear all calibration of this preset": both members go and <c>filament_shrink</c> is written back to 100 %, not to what
    /// it was before calibrating.</summary>
    public Task<KernelResult<(string? Old, string New)>> ClearDimensionCalibrationAsync(string preset, CancellationToken ct = default) =>
        RewriteAsync(preset, _ => Cleared(), ct);

    /// <summary>"Clear this data" of a preset whose members do not read: both members go, the shrinkage stays.</summary>
    public Task<KernelResult<(string? Old, string New)>> ClearUnreadableDimensionCalibrationAsync(string preset, CancellationToken ct = default) =>
        RewriteAsync(preset, state => state.Problem is null ? new(ErrorCode.InvalidArgument, null, "The calibration data of this preset reads.")
            : new(ErrorCode.Success, (null, new JsonObject { [DimCalPresetRecord.DataMember] = null, [DimCalPresetRecord.ApplyMember] = null })), ct);

    private static KernelResult<(string? Shrink, JsonObject Extensions)?> Cleared() =>
        new(ErrorCode.Success, ("100", new JsonObject { [DimCalPresetRecord.DataMember] = null, [DimCalPresetRecord.ApplyMember] = null }));

    private async Task<KernelResult<(string? Old, string New)>> RewriteAsync(string preset, Func<DimCalPresetState, KernelResult<(string? Shrink, JsonObject Extensions)?>> change,
        CancellationToken ct)
    {
        try { await dimCalSaveGate.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, default); }
        try
        {
            string? old = null, written = null;
            var done = await PatchPresetAsync(preset, state =>
            {
                old = state.FileShrink;
                var decided = change(state);
                written = decided.Value?.Shrink;
                return decided;
            }, ct).ConfigureAwait(false);
            await ReloadDimensionCalibrationAsync(useList: false).ConfigureAwait(false);
            var now = Volatile.Read(ref dimCalCatalog).Find(preset)?.FileShrink ?? (written is null ? old : DimCalPresetFile.ShrinkValue(written));
            return done.IsSuccess ? new(ErrorCode.Success, (old, now ?? "")) : new(done.ErrorCode, default, done.Message);
        }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, default); }
        finally { dimCalSaveGate.Release(); }
    }

    /// <summary>Saves a measurement session: the heads grouped by preset; a preset that already holds the session is not written again;
    /// every group still to write is checked on this session's points alone (one fails: nothing is written, InvalidArgument); a system
    /// preset is first saved as a standalone user preset under the name <paramref name="saveAsName"/> gives (null: that group is
    /// skipped); each preset is written on its own (a failure does not undo the others). Cancellable until the first write is sent.</summary>
    public async Task<KernelResult<IReadOnlyList<DimCalSaveGroup>>> SaveDimensionCalibrationAsync(DimCalSessionInput input,
        Func<string, CancellationToken, Task<string?>> saveAsName, CancellationToken ct = default)
    {
        if (DimCalMerge.Validate(input) is { } invalid) return new(ErrorCode.InvalidArgument, null, invalid);
        if (!DimensionCalibrationPatchSupported) return new(ErrorCode.Unsupported, null, "The slicing engine cannot save dimension calibration.");
        try { await dimCalSaveGate.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, null); }
        try
        {
            await ReloadDimensionCalibrationAsync(useList: true).ConfigureAwait(false);
            var catalog = Volatile.Read(ref dimCalCatalog);
            var groups = input.Heads.GroupBy(h => (h.Preset.Name, h.Preset.System)).OrderBy(g => g.Min(h => h.Head)).ToArray();
            var outcome = new List<DimCalSaveGroup>();
            var toWrite = new List<IGrouping<(string Name, bool System), DimCalSessionHead>>();
            var problems = new List<string>();
            foreach (var group in groups)
            {
                var heads = group.Select(h => h.Head).Order().ToArray();
                var user = group.Key.System ? null : catalog.Find(group.Key.Name);
                if (!group.Key.System && user is null)
                { outcome.Add(new(group.Key.Name, false, heads, DimCalSaveStatus.Failed, null, ErrorCode.InvalidArgument, "User preset does not exist: " + group.Key.Name)); continue; }
                if (user is { Problem: not null })
                { outcome.Add(new(group.Key.Name, false, heads, DimCalSaveStatus.Failed, null, ErrorCode.ConfigurationInvalid, "The dimension calibration data of this preset cannot be read.")); continue; }
                if (DimCalMerge.Holds(user?.Record, input.SessionId)) { outcome.Add(new(group.Key.Name, group.Key.System, heads, DimCalSaveStatus.AlreadySaved)); continue; }
                // A system preset group saved before as a new user preset: the user preset holding this session's points of these heads.
                if (group.Key.System && catalog.Presets.Values.FirstOrDefault(p => p.Record is { } r
                        && heads.All(h => r.AllPoints.Any(x => string.Equals(x.SessionId, input.SessionId, StringComparison.OrdinalIgnoreCase) && x.Head == h))) is { } made)
                { outcome.Add(new(group.Key.Name, true, heads, DimCalSaveStatus.AlreadySaved, made.Name)); continue; }
                if (DimCalMerge.Check(input, group.ToArray()) is { } problem) problems.Add(group.Key.Name + ": " + problem);
                toWrite.Add(group);
            }
            if (problems.Count > 0) return new(ErrorCode.InvalidArgument, null, "Measurements out of range: " + string.Join("; ", problems) + ".");
            ct.ThrowIfCancellationRequested();
            foreach (var group in toWrite)
            {
                var heads = group.Select(h => h.Head).Order().ToArray();
                if (group.Key.System) outcome.Add(await SaveAsUserPresetAsync(input, group.Key.Name, group.ToArray(), heads, saveAsName, ct).ConfigureAwait(false));
                else outcome.Add(await MergeIntoUserPresetAsync(input, group.Key.Name, group.ToArray(), heads).ConfigureAwait(false));
            }
            await ReloadDimensionCalibrationAsync(useList: true).ConfigureAwait(false);
            return new(ErrorCode.Success, outcome.OrderBy(g => g.Heads.Min()).ToArray());
        }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, null); }
        finally { dimCalSaveGate.Release(); }
    }

    private async Task<DimCalSaveGroup> MergeIntoUserPresetAsync(DimCalSessionInput input, string name, DimCalSessionHead[] group, int[] heads)
    {
        string? old = null, shrink = null;
        var already = false;
        var done = await PatchPresetAsync(name, state =>
        {
            old = state.FileShrink;
            if (state.Problem is not null) return new(ErrorCode.ConfigurationInvalid, null, "The dimension calibration data of this preset cannot be read.");
            if (DimCalMerge.Holds(state.Record, input.SessionId)) { already = true; return new(ErrorCode.Success, null); }
            var merged = DimCalMerge.Merge(state.Record, input, group);
            if (!merged.IsSuccess) return new(merged.ErrorCode, null, merged.Message);
            var text = DimCalPresetFile.Serialize(merged.Value!);
            if (text is null) return new(ErrorCode.InvalidArgument, null, "The calibration data would exceed 256 KiB.");
            shrink = merged.Value!.Shrink;
            // The first calibration turns the tick on; later saves keep the user's tick.
            var extensions = new JsonObject { [DimCalPresetRecord.DataMember] = text };
            if (state.Record is null) extensions[DimCalPresetRecord.ApplyMember] = "1";
            return new(ErrorCode.Success, (shrink, extensions));
        }, CancellationToken.None).ConfigureAwait(false);
        if (already) return new(name, false, heads, DimCalSaveStatus.AlreadySaved);
        return done.IsSuccess ? new(name, false, heads, DimCalSaveStatus.Saved, name, ErrorCode.Success, null, old, shrink is null ? null : DimCalPresetFile.ShrinkValue(shrink))
            : new(name, false, heads, DimCalSaveStatus.Failed, null, done.ErrorCode, done.Message);
    }

    private async Task<DimCalSaveGroup> SaveAsUserPresetAsync(DimCalSessionInput input, string system, DimCalSessionHead[] group, int[] heads,
        Func<string, CancellationToken, Task<string?>> saveAsName, CancellationToken ct)
    {
        var name = await saveAsName(system, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(name)) return new(system, true, heads, DimCalSaveStatus.Skipped);
        var merged = DimCalMerge.Merge(null, input, group);
        if (!merged.IsSuccess) return new(system, true, heads, DimCalSaveStatus.Failed, null, merged.ErrorCode, merged.Message);
        if (DimCalPresetFile.Serialize(merged.Value!) is not { } text) return new(system, true, heads, DimCalSaveStatus.Failed, null, ErrorCode.InvalidArgument, "The calibration data would exceed 256 KiB.");
        var shrink = DimCalPresetFile.ShrinkValue(merged.Value!.Shrink);
        // A standalone user preset (detach: the system preset's full configuration, no inherits) with the calibration in one write; an
        // existing name is not overwritten.
        var saved = await UserPresetCommandAsync(snapshot => new(ErrorCode.Success, new JsonObject
        {
            ["op"] = "save", ["vendor"] = PresetVendor(snapshot), ["directory"] = UserPresetDirectory, ["type"] = "filament", ["name"] = name, ["parent"] = system,
            ["configuration"] = new JsonObject { ["filament_shrink"] = shrink }, ["overwrite"] = false, ["detach"] = true,
            ["extensions"] = new JsonObject { [DimCalPresetRecord.ApplyMember] = "1", [DimCalPresetRecord.DataMember] = text },
        }), CancellationToken.None).ConfigureAwait(false);
        return saved.IsSuccess ? new(system, true, heads, DimCalSaveStatus.Saved, name, ErrorCode.Success, null, null, shrink)
            : new(system, true, heads, DimCalSaveStatus.Failed, null, saved.ErrorCode, saved.Message);
    }

    /// <summary>The default name of a system preset saved with calibration: "name 已校准" in the user's language
    /// ("<paramref name="suffix"/>"), with a number added when that name is a user preset already.</summary>
    public string CalibratedPresetName(string system, string suffix)
    {
        var catalog = Volatile.Read(ref dimCalCatalog);
        var folder = Path.Combine(UserPresetDirectory, "filament");
        bool Taken(string n) => catalog.Find(n) is not null || File.Exists(Path.Combine(folder, n + ".json"));
        var name = system + " " + suffix;
        for (var k = 2; Taken(name); k++) name = system + " " + suffix + " " + k.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return name;
    }

    /// <summary>After preset <paramref name="preset"/> was written: a model scene whose slots select it and still hold its previous
    /// shrinkage (<paramref name="previous"/>) take the new one (only that item of <c>filament_shrink</c>); a slot the user changed is
    /// left (EditedKept). A complete project takes its current preset again with its edits kept
    /// (<see cref="RefreshProjectFilamentPresetAsync"/>), when the engine takes user filament presets.</summary>
    public async Task<DimCalRefreshOutcome> ApplyCalibratedPresetAsync(string preset, string? previous, string current, CancellationToken ct = default)
    {
        // Nothing to take: no new value, or the same as before (clearing unreadable data keeps the shrinkage).
        if (DimCalNumbers.Percent(current) is null || DimCalPresetFile.SameShrink(previous, current)) return DimCalRefreshOutcome.NotUsed;
        var snapshot = Document.Snapshot();
        if (snapshot.ProjectAuthority is { } authority)
        {
            var slot = SlotPresets(authority).ToList().IndexOf(preset);
            if (slot < 0) return DimCalRefreshOutcome.NotUsed;
            if (!ProjectUserFilamentSupported) return DimCalRefreshOutcome.ProjectNotRefreshed;
            var refreshed = await RefreshProjectFilamentPresetAsync(slot, ct).ConfigureAwait(false);
            if (!refreshed.IsSuccess) Diagnostics.AppLog.Warning("dimcal", "project preset not refreshed: " + refreshed.ErrorCode + " " + refreshed.Message);
            else RaiseDimensionCalibrationChanged();
            return refreshed.IsSuccess ? DimCalRefreshOutcome.ProjectRefreshed : DimCalRefreshOutcome.Failed;
        }
        // The edit is made from the configuration as it is when the edit holds the scene: a change made meanwhile is seen, and the other
        // slots' values are the current ones.
        var outcome = DimCalRefreshOutcome.NotUsed;
        var edited = false;
        var set = await SetParametersAsync(scene =>
        {
            var (next, result) = RefreshedShrink(scene, preset, previous, current);
            outcome = result;
            edited = next is not null;
            return next is null ? null : new Dictionary<string, string> { ["filament_shrink"] = next };
        }, ct).ConfigureAwait(false);
        if (!set.IsSuccess) { Diagnostics.AppLog.Warning("dimcal", "slot shrinkage not refreshed: " + set.ErrorCode + " " + set.Message); return DimCalRefreshOutcome.Failed; }
        if (edited) RaiseDimensionCalibrationChanged();
        return outcome;
    }

    private static (string? Next, DimCalRefreshOutcome Outcome) RefreshedShrink(SceneSnapshot snapshot, string preset, string? previous, string current)
    {
        var config = DimCalConfig.Configuration(snapshot.ConfigurationJson);
        var (slots, _) = DimCalConfig.Counts(config);
        var mine = Enumerable.Range(1, slots).Where(f => DimCalConfig.PresetName(config, f) == preset).ToArray();
        if (mine.Length == 0 || !config.TryGetValue("filament_shrink", out var vector)) return (null, DimCalRefreshOutcome.NotUsed);
        if (ParameterValues.Items(vector) is { Length: 1 } single && slots > 1) vector = string.Join(',', Enumerable.Repeat(single[0].Trim(), slots));
        var items = ParameterValues.Items(vector);
        // A preset file without its own filament_shrink inherits it: its value before the write is the slot's value as the preset selection
        // composed it (the preset baseline), not 100 %.
        var baseline = previous is null && snapshot.PresetBaselineJson is { } baselineJson ? DimCalConfig.Configuration(baselineJson) : null;
        var edited = false;
        var indices = new List<int>();
        foreach (var f in mine)
        {
            var owned = ParameterValues.FilamentItemIndices(config.GetValueOrDefault("filament_self_index"), f - 1, items.Length);
            var before = previous ?? (baseline is not null && DimCalPresetFile.SameName(baseline, f, preset) ? DimCalConfig.FilamentValue(baseline, "filament_shrink", f) : null) ?? "100%";
            if (owned.All(i => DimCalPresetFile.SameShrink(items[i], before))) indices.AddRange(owned);
            else if (!owned.All(i => DimCalPresetFile.SameShrink(items[i], current))) edited = true;
        }
        if (indices.Count == 0) return (null, edited ? DimCalRefreshOutcome.EditedKept : DimCalRefreshOutcome.NotUsed);
        return (ParameterValues.WithItems(vector, indices, DimCalPresetFile.ShrinkValue(current)), edited ? DimCalRefreshOutcome.EditedKept : DimCalRefreshOutcome.Updated);
    }
}
