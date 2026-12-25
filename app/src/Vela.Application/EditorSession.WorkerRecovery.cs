using System.Text.Json;
using Vela.Contracts;
using Vela.F11.Worker;
namespace Vela.Application;

public enum WorkerRecoveryStage { Restarting, Restored, Stopped, Unresponsive, Responsive }

/// <summary>Presentation notice of the session's Worker recovery; the desktop formats the text.</summary>
public sealed record WorkerRecoveryNotice(WorkerRecoveryStage Stage, int Attempt, int Limit, bool ActiveSliceFailed,
    bool RestoreFailed, ErrorCode ErrorCode, string? Message, WorkerUnresponsiveReason Reason = WorkerUnresponsiveReason.None);

// One recovery owner per Worker owner: the session owns its Worker, so it owns the supervisor too. A switchable Worker binding:
// the Document, the owned input copies and every presentation binding stay; only Worker-bound state is replaced, under
// sceneGate while no slice runs.
public sealed partial class EditorSession
{
    private readonly WorkerRecoverySupervisor recovery;
    private WorkerLaunchOptions? launchOptions;

    public string? DeploymentDirectory => launchOptions?.NativeLibraryPath is { Length: > 0 } library
        && Path.GetDirectoryName(Path.GetFullPath(library)) is { } native
        && string.Equals(Path.GetFileName(native), "native", StringComparison.OrdinalIgnoreCase)
        && Path.GetDirectoryName(native) is { } root && File.Exists(Path.Combine(root, "worker", "Vela.Worker.dll"))
        ? root : null;
    public string? ResourcesDirectory => launchOptions?.ResourcesPath is { Length: > 0 } resources ? Path.GetFullPath(resources) : null;
    private readonly object recoveryGate = new();
    private readonly List<Task> recoveryTasks = [];
    private WorkerClient? pendingWorker;
    private JsonElement? pendingHello;
    private Guid sliceExitedProcess;
    private Guid sliceRunningProcess;
    private bool activeSliceFailed;
    private bool restoreFailed;
    private WorkerRecoveryNotice? lastWorkerRecovery;
    private Guid unresponsiveProcess;
    private WorkerUnresponsiveReason unresponsiveReason;
    private WorkerLivenessTimings livenessTimings = WorkerLivenessTimings.Default;
    internal WorkerLivenessTimings LivenessTimings
    {
        get => Volatile.Read(ref livenessTimings);
        set { Volatile.Write(ref livenessTimings, value); Volatile.Read(ref worker).ConfigureLiveness(value); }
    }
    internal static TimeSpan UnresponsiveGrace { get; set; } = TimeSpan.FromSeconds(3);

    internal Func<CancellationToken, Task<WorkerClient>>? WorkerFactory { get; set; }
    public event Action<WorkerRecoveryNotice>? WorkerRecovery;
    public WorkerRecoveryNotice? LastWorkerRecovery => Volatile.Read(ref lastWorkerRecovery);
    public bool CanRestartWorker => !lifetime.IsCancellationRequested && (recovery.IsStopped || IsWorkerUnresponsive);
    public bool IsWorkerUnresponsive { get { lock (recoveryGate) return unresponsiveProcess != Guid.Empty && unresponsiveProcess == Volatile.Read(ref worker).ProcessGeneration; } }
    public WorkerUnresponsiveReason WorkerUnresponsiveReason { get { lock (recoveryGate) return IsUnresponsiveLocked ? unresponsiveReason : WorkerUnresponsiveReason.None; } }
    private bool IsUnresponsiveLocked => unresponsiveProcess != Guid.Empty && unresponsiveProcess == Volatile.Read(ref worker).ProcessGeneration;
    internal int WorkerConsecutiveRestarts => recovery.ConsecutiveRestarts;
    internal Guid CurrentWorkerGeneration => WorkerGeneration;
    internal Guid CurrentProcessGeneration => Volatile.Read(ref worker).ProcessGeneration;
    internal int CurrentWorkerProcessId => Volatile.Read(ref worker).ProcessId;

    public async Task<KernelResult> RestartWorkerAsync(CancellationToken ct = default)
    {
        if (lifetime.IsCancellationRequested) return new(ErrorCode.WorkerExited);
        Task<WorkerRecoveryResult> pending;
        Guid stuck = Guid.Empty;
        if (recovery.IsStopped) { activeSliceFailed = false; pending = recovery.ManualRestartAsync(); }
        else if (IsWorkerUnresponsive)
        {
            var current = Volatile.Read(ref worker);
            stuck = current.ProcessGeneration;
            // A hung engine still holds its requests (an active slice included): end them now so the scene
            // becomes quiet for the switch. The process itself is stopped when the replacement retires it.
            current.Abandon(WorkerUnresponsiveReasonText());
            pending = recovery.RestartUnresponsiveAsync(stuck);
        }
        else return new(ErrorCode.Busy, "Automatic Worker recovery is still active.");
        Track(pending);
        var result = await pending.WaitAsync(ct).ConfigureAwait(false);
        // A failed start keeps the hung engine in place; show it again with the reason.
        if (stuck != Guid.Empty && result.ErrorCode != ErrorCode.Success && !result.Ignored && !recovery.IsStopped)
            Publish(new(WorkerRecoveryStage.Unresponsive, recovery.ConsecutiveRestarts, WorkerRecoverySupervisor.MaximumConsecutiveRestarts,
                activeSliceFailed, false, result.ErrorCode, result.Message, WorkerUnresponsiveReason));
        return new(result.ErrorCode, result.Message);
    }

    /// <summary>After automatic recovery stopped on a running engine, a project the user then opens into this session is the
    /// document on that engine again: recovery is re-armed with a fresh crash count. False when recovery is not stopped or the
    /// engine that stopped it has exited (only the manual restart helps then).</summary>
    internal bool ResumeWorkerRecoveryAfterProjectOpen()
    {
        if (lifetime.IsCancellationRequested || !recovery.IsStopped) return false;
        var current = Volatile.Read(ref worker);
        if (current.ProcessHasExited || !recovery.Rearm(current.ProcessGeneration)) return false;
        restoreFailed = false; activeSliceFailed = false;
        Volatile.Write(ref lastWorkerRecovery, null);
        Diagnostics.AppLog.Write(Diagnostics.AppLogLevel.Info, "worker recovery", "automatic recovery re-armed after a project was opened");
        return true;
    }

    private string WorkerUnresponsiveReasonText() { lock (recoveryGate) return unresponsiveReason.ToString(); }

    private static async Task<JsonElement?> HandshakeAsync(WorkerClient worker, bool requireNative, CancellationToken ct)
    {
        var startupBudget = StartupHandshakeBudget.Create(requireNative, ct);
        if (!startupBudget.IsSuccess) throw new ArgumentException(startupBudget.Message);
        using var budget = startupBudget.Value!;
        var hello = await worker.RequestAsync("hello", new { }, budget.Token);
        if (hello.ErrorCode != ErrorCode.Success) throw new IOException(hello.Message ?? "Worker handshake failed.");
        if (requireNative && (hello.Data is null || !hello.Data.Value.GetProperty("nativeReady").GetBoolean()))
            throw new IOException(hello.Data?.GetProperty("nativeMessage").GetString() ?? "Native engine identity handshake failed.");
        return hello.Data?.Clone();
    }

    private void ApplyWorkerIdentity(JsonElement? hello)
    {
        // A JSON null is still a JsonElement value; it must not advertise an available engine.
        EngineIdentity = hello is { } data && data.TryGetProperty("engineIdentity", out var identity)
            && identity.ValueKind == JsonValueKind.Object ? identity.Clone() : null;
        EngineBridgeSha256 = hello is { } bridge && bridge.TryGetProperty("bridgeSha256", out var b) ? b.GetString() ?? "" : "";
        EngineCoreManifestSha256 = hello is { } manifestData && manifestData.TryGetProperty("coreManifestSha256", out var manifest) && manifest.ValueKind == JsonValueKind.String ? manifest.GetString() : null;
        EngineResourcesSha256 = hello is { } resources && resources.TryGetProperty("resourcesSha256", out var r) ? r.GetString() ?? "" : "";
        WorkerGeneration = hello is { } generationData && generationData.TryGetProperty("workerGeneration", out var generation) ? generation.GetGuid() : Guid.Empty;
        SliceCore = SliceCoreIdentity.TryRead(hello);
        SliceCoreElement = SliceCore is not null && hello is { } own && own.TryGetProperty("sliceCore", out var core) ? core.Clone() : null;
    }

    // The watcher lives as long as the process; only the recovery it posts is tracked for close.
    private void ObserveWorkerExit(WorkerClient client)
    {
        _ = WatchWorkerExitAsync(client); _ = WatchConnectionAsync(client);
        client.LivenessChanged += verdict => OnWorkerLiveness(client, verdict);
        client.ConfigureLiveness(LivenessTimings);
    }

    // Monitor verdicts: the same red banner and manual restart as a lost connection, never an automatic restart, withdrawn when
    // the engine answers normally again.
    private void OnWorkerLiveness(WorkerClient client, WorkerLivenessVerdict verdict)
    {
        if (client.ShutdownRequested || client.Abandoned || lifetime.IsCancellationRequested) return;
        WorkerRecoveryNotice notice;
        lock (recoveryGate)
        {
            if (!ReferenceEquals(Volatile.Read(ref worker), client) || recovery.IsStopped) return;
            if (verdict.Hung)
            {
                // A lost connection is final; a monitor verdict never replaces it.
                if (unresponsiveProcess == client.ProcessGeneration && unresponsiveReason == WorkerUnresponsiveReason.ConnectionLost) return;
                unresponsiveProcess = client.ProcessGeneration; unresponsiveReason = verdict.Reason;
                notice = new(WorkerRecoveryStage.Unresponsive, recovery.ConsecutiveRestarts, WorkerRecoverySupervisor.MaximumConsecutiveRestarts,
                    false, false, ErrorCode.WorkerExited, null, verdict.Reason);
            }
            else
            {
                if (unresponsiveProcess != client.ProcessGeneration || unresponsiveReason == WorkerUnresponsiveReason.ConnectionLost) return;
                unresponsiveProcess = Guid.Empty; unresponsiveReason = WorkerUnresponsiveReason.None;
                notice = new(WorkerRecoveryStage.Responsive, recovery.ConsecutiveRestarts, WorkerRecoverySupervisor.MaximumConsecutiveRestarts,
                    false, false, ErrorCode.Success, null);
            }
        }
        Publish(notice);
    }

    private async Task WatchConnectionAsync(WorkerClient client)
    {
        await client.ConnectionLost.ConfigureAwait(false);
        if (client.ShutdownRequested || client.Abandoned || lifetime.IsCancellationRequested) return;
        try { await client.ProcessExit.WaitAsync(UnresponsiveGrace).ConfigureAwait(false); return; }
        catch (TimeoutException) { }
        if (client.ShutdownRequested || client.ProcessHasExited || lifetime.IsCancellationRequested || recovery.IsStopped) return;
        lock (recoveryGate)
        {
            if (!ReferenceEquals(Volatile.Read(ref worker), client) || client.Abandoned) return;
            unresponsiveProcess = client.ProcessGeneration; unresponsiveReason = WorkerUnresponsiveReason.ConnectionLost;
        }
        Publish(new(WorkerRecoveryStage.Unresponsive, recovery.ConsecutiveRestarts, WorkerRecoverySupervisor.MaximumConsecutiveRestarts,
            false, false, ErrorCode.WorkerExited, null, WorkerUnresponsiveReason.ConnectionLost));
    }

    private async Task WatchWorkerExitAsync(WorkerClient client)
    {
        var exit = await client.ProcessExit.ConfigureAwait(false);
        if (exit.Expected) recovery.MarkExpectedShutdown(exit.ProcessGeneration);
        Track(recovery.ObserveProcessExitAsync(exit.ProcessGeneration));
    }

    private void Track(Task task)
    {
        lock (recoveryGate) { recoveryTasks.RemoveAll(x => x.IsCompleted); recoveryTasks.Add(task); }
    }

    private void NotifyRecoverySliceSucceeded() => recovery.NotifySliceSucceeded(Volatile.Read(ref worker).ProcessGeneration);

    private void NoteSliceStarted(Guid processGeneration) { lock (recoveryGate) sliceRunningProcess = processGeneration; }
    private void NoteSliceResult(Guid processGeneration, ErrorCode code)
    {
        lock (recoveryGate)
        {
            if (code == ErrorCode.WorkerExited) sliceExitedProcess = processGeneration;
            if (sliceRunningProcess == processGeneration) sliceRunningProcess = Guid.Empty;
        }
    }

    private async Task CloseWorkerRecoveryAsync()
    {
        recovery.Close();
        while (true)
        {
            Task[] pending;
            lock (recoveryGate) pending = recoveryTasks.Where(x => !x.IsCompleted).ToArray();
            if (pending.Length == 0) break;
            try { await Task.WhenAll(pending).ConfigureAwait(false); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine("Worker recovery close: " + ex.Message); }
        }
        await DisposePendingWorkerAsync().ConfigureAwait(false);
    }

    private async Task DisposePendingWorkerAsync()
    {
        WorkerClient? orphan;
        lock (recoveryGate) { orphan = pendingWorker; pendingWorker = null; pendingHello = null; }
        if (orphan is not null)
            try { await orphan.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false); }
            catch (Exception ex) { System.Diagnostics.Trace.WriteLine("Replacement Worker cleanup: " + ex.Message); }
    }

    private void Publish(WorkerRecoveryNotice notice)
    {
        Volatile.Write(ref lastWorkerRecovery, notice);
        Diagnostics.AppLog.Write(notice.Stage is WorkerRecoveryStage.Restored ? Diagnostics.AppLogLevel.Info : Diagnostics.AppLogLevel.Warning,
            "worker recovery", notice.ToString());
        try { WorkerRecovery?.Invoke(notice); }
        catch (Exception ex) { System.Diagnostics.Trace.WriteLine("Worker recovery observer: " + ex.Message); }
    }

    // Holds sceneGate with no slice running: the active slice already received WorkerExited from the dead Worker.
    private async Task EnterQuietSceneAsync()
    {
        while (true)
        {
            await sceneGate.WaitAsync().ConfigureAwait(false);
            TaskCompletionSource? running;
            lock (disposeGate) running = IsSlicing ? sliceCompletion : null;
            if (running is null) return;
            sceneGate.Release();
            await running.Task.ConfigureAwait(false);
        }
    }

    private async Task<KernelResult> RestoreOnReplacementAsync(Guid processGeneration)
    {
        WorkerClient? replacement; JsonElement? hello;
        lock (recoveryGate)
        {
            replacement = pendingWorker; hello = pendingHello;
            if (replacement is null || replacement.ProcessGeneration != processGeneration)
                return new(ErrorCode.ProtocolMismatch, "Replacement Worker generation differs.");
        }
        await EnterQuietSceneAsync().ConfigureAwait(false);
        WorkerClient retired;
        KernelResult restored;
        try
        {
            if (lifetime.IsCancellationRequested) return new(ErrorCode.Cancelled);
            retired = worker;
            retired.Progress -= OnWorkerProgress;
            lock (recoveryGate) { pendingWorker = null; pendingHello = null; }
            replacement.Progress += OnWorkerProgress;
            Volatile.Write(ref worker, replacement);
            // New WorkerGeneration: every captured slice/upload/TCO identity of the old process stops matching.
            ApplyWorkerIdentity(hello);
            Volatile.Write(ref activeProjectOpen, null);
            // Native snapshot handles lived in the dead process; owned input copies stay (they are the restore source).
            InvalidateProjectSnapshots();
            restored = await RestoreDocumentOnCurrentWorkerAsync().ConfigureAwait(false);
            restoreFailed = !restored.IsSuccess;
        }
        catch (OperationCanceledException) { restoreFailed = true; return new(ErrorCode.Cancelled); }
        finally { sceneGate.Release(); }
        try { await retired.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false); }
        catch (Exception ex) { System.Diagnostics.Trace.WriteLine("Retired Worker cleanup: " + ex.Message); }
        if (restored.IsSuccess)
            Publish(new(WorkerRecoveryStage.Restored, recovery.ConsecutiveRestarts, WorkerRecoverySupervisor.MaximumConsecutiveRestarts,
                activeSliceFailed, false, ErrorCode.Success, null));
        return restored;
    }

    private async Task<KernelResult> RestoreDocumentOnCurrentWorkerAsync()
    {
        var snapshot = Document.Snapshot();
        settingsHistory = -1;   // the new process holds no presets and no settings: the next step that uses it brings them
        if (snapshot.KernelInputPath is null) return new(ErrorCode.Success);
        if (snapshot.ProjectAuthority is null)
        {
            // Import + select-presets + configure with Document.ConfigurationJson as is (replayable baseline). The Document itself is not
            // republished.
            Volatile.Write(ref nativeModelDiverged, true);
            return await ResyncNativeModelAsync(lifetime.Token).ConfigureAwait(false);
        }
        // An owned archive is an import baseline, not a journal of subsequent authority edits. Never
        // reopen it over changed geometry/paint/configuration and silently claim those edits recovered.
        // The assembly model does not follow the content key of the prepare state (SceneDocument.MarkAssemblyUnsaved): the archive
        // read at the load lacks every assembly edit made since, the saved bytes lack those made since the save.
        var recoveryPath=snapshot.KernelInputPath;
        var archived=!Document.AssemblyEditedSinceLoad&&projectArchiveRecoveryContents.TryGetValue(recoveryPath,out var archiveContent)&&archiveContent==snapshot.ContentKey;
        var saved=Document.SaveState;
        if(!archived && !saved.AssemblyUnsaved && saved.SavedContentKey==snapshot.ContentKey && savedFullSaveInput is { IsDisposed:false } retained
            && saved.SavedInputPath==retained.Path && saved.SavedInputSha256==retained.Sha256)
        { recoveryPath=retained.Path;archived=true; }
        if (!archived)
            return new(ErrorCode.Unsupported, "The complete project contains edits that are not in a verified recovery archive. "
                + "Automatic engine recovery was stopped to preserve the current document; the original archive was not reopened. "
                + "Native history handles and unsaved native-only data were lost with the engine; complete saving cannot reconstruct them. "
                + "Keep this document for inspection and explicitly reopen a saved project before continuing native editing.");
        var request = new ProjectOpenRequest(SessionId, Guid.NewGuid(), snapshot.Revision, recoveryPath, ProjectOpenIntent.ReopenOriginal);
        var preparation = await opener.PrepareAsync(request, lifetime.Token).ConfigureAwait(false);
        if (!preparation.IsSuccess || preparation.Value is null) return new(preparation.ErrorCode, preparation.Message);
        using var prepared = preparation.Value;
        try { return await OpenCompleteProjectAsync(request, prepared, snapshot, lifetime.Token, ProjectOpenRulesOf(snapshot.KernelInputPath), ProjectDisplayNameOf(snapshot.KernelInputPath), recovering: true, replayAutoGradients: ProjectOpenAutoGradientsOf(snapshot.KernelInputPath), replaySourceFile: ProjectSourceFileOf(snapshot.KernelInputPath), replaySwitchDefaults: ProjectSwitchDefaultsOf(snapshot.KernelInputPath)).ConfigureAwait(false); }
        catch (ProjectInputException ex) { return new(ex.ErrorCode, ex.Message); }
    }

    private async Task<WorkerStartResult> StartReplacementAsync()
    {
        if (lifetime.IsCancellationRequested) return new(ErrorCode.Cancelled, Guid.Empty);
        WorkerClient? client = null;
        try
        {
            client = WorkerFactory is { } factory ? await factory(lifetime.Token).ConfigureAwait(false)
                : launchOptions is { } options ? await WorkerClient.StartAsync(options, lifetime.Token).ConfigureAwait(false)
                : throw new InvalidOperationException("No Worker launch options.");
            var hello = await HandshakeAsync(client, launchOptions?.NativeLibraryPath is not null, lifetime.Token).ConfigureAwait(false);
            var bridge = hello is { } h && h.TryGetProperty("bridgeSha256", out var b) ? b.GetString() ?? "" : "";
            if (EngineBridgeSha256.Length != 0 && bridge != EngineBridgeSha256)
                throw new InvalidDataException("Replacement Worker engine identity differs from the session engine.");
            lock (recoveryGate)
            {
                if (lifetime.IsCancellationRequested) throw new OperationCanceledException();
                pendingWorker = client; pendingHello = hello;
            }
            var started = client; client = null;
            ObserveWorkerExit(started);
            return new(ErrorCode.Success, started.ProcessGeneration);
        }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, Guid.Empty); }
        catch (InvalidDataException ex) { return new(ErrorCode.ProtocolMismatch, Guid.Empty, ex.Message); }
        catch (Exception ex) { return new(ErrorCode.WorkerExited, Guid.Empty, ex.Message); }
        finally
        {
            if (client is not null)
                try { await client.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex) { System.Diagnostics.Trace.WriteLine("Failed replacement Worker cleanup: " + ex.Message); }
        }
    }

    private sealed class RecoveryBinding(EditorSession owner) : IF11WorkerLifecycle, IF11WorkerRecoveryState
    {
        public Task<WorkerStartResult> StartAsync(CancellationToken cancellationToken) => owner.StartReplacementAsync();

        public void NotifyRestarting(int attempt) =>
            owner.Publish(new(WorkerRecoveryStage.Restarting, attempt, WorkerRecoverySupervisor.MaximumConsecutiveRestarts,
                owner.activeSliceFailed, false, ErrorCode.WorkerExited, null));

        public void FailActiveSlice(ErrorCode errorCode, string message)
        {
            var exited = owner.recovery.CurrentGeneration;
            bool ended;
            lock (owner.recoveryGate) ended = owner.sliceExitedProcess == exited || owner.sliceRunningProcess == exited;
            owner.activeSliceFailed = owner.IsSlicing || ended;
        }

        public void InvalidateRetainedSliceJobs()
        {
            lock (owner.tcoReleaseGate) owner.releasableTcoJob = null;
            owner.tcoJobResults?.Invalidate();
            Volatile.Write(ref owner.latestPreview, null);
            Volatile.Write(ref owner.latestSlice, null);
            owner.ClearPlateResults();
            Volatile.Write(ref owner.lastUploadVerdict, null);
        }

        public Task<KernelResult> RestoreDesktopProjectAsync(Guid workerGeneration, CancellationToken cancellationToken) =>
            owner.RestoreOnReplacementAsync(workerGeneration);

        public void NotifyRecoveryStopped(ErrorCode errorCode, string message)
        {
            _ = owner.DisposePendingWorkerAsync();
            if (owner.lifetime.IsCancellationRequested) return;
            owner.Publish(new(WorkerRecoveryStage.Stopped, owner.recovery.ConsecutiveRestarts, WorkerRecoverySupervisor.MaximumConsecutiveRestarts,
                owner.activeSliceFailed, owner.restoreFailed, errorCode, message));
        }
    }
}
