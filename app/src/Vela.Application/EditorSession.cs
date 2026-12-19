using System.Text.Json;
using Vela.Contracts;

namespace Vela.Application;

public sealed partial class EditorSession : IAsyncDisposable
{
    // Switched only by Worker recovery, under sceneGate with no slice running (EditorSession.WorkerRecovery.cs).
    private WorkerClient worker;
    private readonly SemaphoreSlim sceneGate = new(1, 1);
    private ForeignProjectSettings? pendingU1Conversion;
    private U1ConversionPlan? pendingU1Plan;
    private Guid sliceId;
    private readonly SnapshotStore assets = new();
    private readonly ProjectOpenService opener;
    public Guid SessionId { get; } = Guid.NewGuid();
    private readonly CancellationTokenSource lifetime = new();
    private int slicing;
    private PreviewSnapshot? latestPreview;
    private SliceFailureReply? lastSliceFailure;
    /// <summary>The last failed slice reply's English message and its data (error, hint, reasons with message_id + params), so the
    /// UI can show it in its language. Results and logs keep the English.</summary>
    public SliceFailureReply? LastSliceFailure => Volatile.Read(ref lastSliceFailure);
    private SliceSnapshot? latestSlice;
    private TaskCompletionSource? sliceCompletion;
    private ProjectResultBinding? activeProjectSlice;
    private readonly object disposeGate = new();
    private Task? disposal;
    private readonly HashSet<TaskCompletionSource> ownedOperations = [];
    private readonly HashSet<TaskCompletionSource> openOperations = [];
    public const int MaximumPendingOpens = 8;
    private EditorSession(WorkerClient worker)
    {
        this.worker = worker;
        opener = new(assets, SessionId, () => Document.Revision);
        worker.Progress += OnWorkerProgress;
        var recoveryBinding = new RecoveryBinding(this);
        recovery = new(recoveryBinding, recoveryBinding, worker.ProcessGeneration);
        ObserveWorkerExit(worker);
    }
    /// <summary>The engine of a tab not in front runs below normal priority.</summary>
    public void SetWorkerBackground(bool background) => worker.SetBackground(background);
    private void OnWorkerProgress(WorkerResponse response)
    { OnDecalProgress(response);
      if (response.RequestId == sliceId && IsSlicing &&
        (Volatile.Read(ref activeProjectSlice) is not { } binding || MatchesProjectSlice(response,binding))) Progress?.Invoke(response);
      else if(!lifetime.IsCancellationRequested&&Volatile.Read(ref activeProjectOpen) is { } open&&Document.IsCurrent(open.Identity.SceneRevision)
        &&MatchesProjectLoadProgress(response,open,WorkerGeneration))Progress?.Invoke(response); }
    public SceneDocument Document { get; } = new();
    public JsonElement? EngineIdentity { get; private set; }
    private string EngineBridgeSha256 { get; set; } = "";
    // Runtime SDK core manifest SHA when the Worker reports it; null pins only the bridge module.
    private string? EngineCoreManifestSha256 { get; set; }
    private string EngineResourcesSha256 { get; set; } = "";
    private Guid WorkerGeneration {get;set;}
    /// <summary>The SliceCore front Worker's identity and capability table from the last handshake; null when the Worker runs
    /// without SliceCore or predates the identity step.</summary>
    public SliceCoreIdentity? SliceCore { get; private set; }
    /// <summary>The raw <c>sliceCore</c> member behind <see cref="SliceCore"/>: a standalone SliceCore that serves the project
    /// authority binds its projects to it in place of the native engine identity.</summary>
    private JsonElement? SliceCoreElement { get; set; }
    /// <summary>A standalone SliceCore serving the whole project mode itself: complete projects open as projects, bound to its own
    /// identity (no native engine identity, no load progress). Until it serves every project command the app sends (full save
    /// aside: native only), projects keep opening through import, so nothing model mode offers is lost.</summary>
    private bool SliceCoreProjectAuthority => SliceCore is { Standalone: true } core && SliceCoreElement is not null
        && SliceCoreProjectCommands.All(core.Serves);
    /// <summary>SHA-256 of the raw <c>sliceCore</c> member: the engine fingerprint a SliceCore project result binds to in place of
    /// the native bridge and resources digests. Only read while <see cref="SliceCoreProjectAuthority"/> holds.</summary>
    private string SliceCoreIdentitySha256 => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes(SliceCoreElement!.Value.GetRawText())));
    private static readonly string[] SliceCoreProjectCommands =
    [
        "project-open", "project-close", "project-summary", "project-configuration", "project-select-plate", "project-scene",
        "project-mesh", "project-paint-export", "project-scene-validation", "project-slice", "project-save",
        "project-snapshot-capture", "project-snapshot-release", "project-snapshot-stage", "project-snapshot-discard",
        "project-snapshot-restore-live", "project-set-configuration", "project-plate-settings", "project-object-config",
        "project-filament-preset", "project-filament-count", "project-printer-preview", "project-printer-set",
        "project-geometry-tools", "layer-height-project", "project-mixed-filament-describe", "project-mixed-filament-preview",
        "project-mixed-filament-edit", ModelCutProtocol.ProjectCutCommand, ModelCutProtocol.ProjectTransformCommand,
        DecalProtocol.ProjectEdit, DecalProtocol.ProjectInspect, DecalProtocol.ProjectList, PaintAnnotationProtocol.Preview, PaintAnnotationProtocol.Commit,
        OrientToolsProtocol.ProjectCommand, ProjectWorkflowProtocol.AppendCommand, ProjectWorkflowProtocol.ArrangeCommand, ModelDeleteProtocol.ProjectCommand,
        VolumeEditProtocol.ProjectCommand, ModelFileProtocol.ProjectExportStlCommand, ModelFileProtocol.ProjectReloadVolumesCommand,
        LayerRangesProtocol.ProjectCommand, ModelRepairProtocol.ProjectCommand,
    ];
    /// <summary>False only when SliceCore fronts the session and declares <paramref name="command"/> unsupported.</summary>
    public bool EngineServes(string command) => SliceCore?.Serves(command) ?? true;

    // A standalone SliceCore that declares the paint commands slices, exports and remaps paint itself. One that does not declare
    // them all refuses painted slices and topology edits up front, before anything is reserved or changed.
    private bool PaintNeedsReference => SliceCore is { Standalone: true } && !(EngineServes("paint-export") && EngineServes("paint-import") && EngineServes("paint-remap"));
    internal const string PaintedSliceUnsupported = "Painted models need the reference engine to slice; this engine does not support painting yet.";
    internal const string PaintedTopologyUnsupported = "Painted models need the reference engine for topology tools; this engine does not support painting yet.";
    internal const string PaintedMixedUnsupported = "Painted models need the reference engine to renumber or remap mixed filaments; this engine does not support painting yet.";
    internal const string PaintedSlotsUnsupported = "Painted models need the reference engine to change filament slots; this engine does not support painting yet.";
    public JsonElement? SceneJson => Document.Snapshot().Geometry?.Json;
    public IReadOnlyList<RenderMesh> Meshes => Document.Snapshot().Geometry?.Meshes ?? Array.Empty<RenderMesh>();
    // CurrentPreview / CurrentSlice: the active plate's result (EditorSession.PlateResults.cs). The TCO switches live outside the
    // document: the result is current only while they are as the slice read them (a lane tower switched off after slicing must
    // re-slice).
    private long sliceTcoInputVersion;
    private bool TcoInputCurrent => tcoSwitches is not { } switches || switches.InputVersion == Interlocked.Read(ref sliceTcoInputVersion);
    public bool IsSlicing => Volatile.Read(ref slicing) != 0;
    public Guid ActiveSliceId => sliceId;
    public event Action<WorkerResponse>? Progress;
    internal Func<SessionCheckpoint, Task>? CheckpointObserver { get; set; }

    public static async Task<EditorSession> StartAsync(WorkerLaunchOptions options, CancellationToken ct = default)
    {
        var worker = await WorkerClient.StartAsync(options, ct);
        try
        {
            var hello = await HandshakeAsync(worker, options.NativeLibraryPath is not null, ct);
            var session = new EditorSession(worker) { launchOptions = options, NozzleRulesSource = options.NozzleRulesSource,
                AutoGenerateGradientsSource = options.AutoGenerateGradientsSource };
            session.ApplyWorkerIdentity(hello);
            return session;
        }
        catch
        {
            try { await worker.DisposeAsync(); }
            catch (Exception cleanupError)
            {
                try { System.Diagnostics.Trace.WriteLine(ErrorCode.InternalError + ": startup cleanup: " + cleanupError); }
                catch { }
            }
            throw;
        }
    }

    public async Task<KernelResult<PresetCatalog>> GetPresetCatalogAsync(string vendor, CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        try { await sceneGate.WaitAsync(linked.Token); }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, null); }
        try
        {
            if (IsSlicing) return new(ErrorCode.Busy, null);
            // User printers and filaments are part of the catalog, as the original always loads the user folder.
            var response = await worker.RequestAsync("presets", new { vendor, userPresetDirectory = UserPresetDirectory });
            if (response.ErrorCode != ErrorCode.Success || response.Data is null) return new(response.ErrorCode, null, response.Message);
            var catalog = response.Data.Value.Deserialize<PresetCatalog>(WorkerProtocol.JsonOptions);
            return catalog is { SchemaVersion: 1 } ? new(ErrorCode.Success, catalog)
                : new(ErrorCode.ProtocolMismatch, null, "Unsupported preset catalog.");
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException)
        { return new(ErrorCode.ConfigurationInvalid, null, ex.Message); }
        finally { sceneGate.Release(); }
    }

    public Task<KernelResult> SelectPresetsAsync(PresetSelection selection, CancellationToken ct = default)
    {
        var expected = Document.Snapshot();
        return SelectPresetsAsync(selection,new(SessionId,expected.Revision,expected.ContentKey,expected.InputIdentity?.SourceSha256),ct);
    }

    public async Task<KernelResult> SelectPresetsAsync(PresetSelection selection, PresetSelectionExpectedScene expected, CancellationToken ct = default)
    {
        // The user folder goes with every selection: the printer, a filament or the process may be a user preset (system presets win
        // on a name clash).
        selection = selection.UserPresetDirectory is null ? selection with { UserPresetDirectory = UserPresetDirectory } : selection;
        var admission=RegisterPresetOperation(ct,out var operation);if(!admission.IsSuccess)return admission;
        CancellationTokenSource? linked=null;
        Task? retirementCancellation=null;
        bool entered=false,possiblyMutated=false,retire=false;
        KernelResult result=new(ErrorCode.InternalError);
        try { linked=CancellationTokenSource.CreateLinkedTokenSource(ct,lifetime.Token); result=await Run(); }
        catch(OperationCanceledException){result=new(ErrorCode.Cancelled);}
        catch(ObjectDisposedException ex){result=new(ErrorCode.WorkerExited,ex.Message);}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or NotSupportedException)
        {result=new(ErrorCode.ConfigurationInvalid,ex.Message);}
        catch(Exception ex){result=new(ErrorCode.InternalError,ex.Message);}
        finally
        {
            if(possiblyMutated&&!result.IsSuccess)
            {
                retire=true;Volatile.Write(ref latestSlice,null);Volatile.Write(ref latestPreview,null);ClearPlateResults();
                try{retirementCancellation=lifetime.CancelAsync();}catch(Exception ex){System.Diagnostics.Trace.WriteLine(ErrorCode.InternalError+": preset retirement cancellation: "+ex.Message);}
            }
            if(entered)sceneGate.Release();
            CompletePresetOperation(operation!);
            linked?.Dispose();
        }
        if(retire)
        {
            // Own operation is settled and sceneGate released BEFORE disposal waits owned work.
            if(retirementCancellation is not null)
                try{await retirementCancellation;}catch(Exception ex){System.Diagnostics.Trace.WriteLine(ErrorCode.InternalError+": preset retirement callbacks: "+ex.Message);}
            try{await DisposeAsync();}catch(Exception ex){System.Diagnostics.Trace.WriteLine(ErrorCode.InternalError+": preset retirement cleanup: "+ex.Message);}
        }
        return result;

        async Task<KernelResult> Run()
        {
            if(selection is null||expected is null)return new(ErrorCode.InvalidArgument);
            var request=WithNozzleRules(JsonSerializer.SerializeToElement(selection,WorkerProtocol.JsonOptions).Deserialize<PresetSelection>(WorkerProtocol.JsonOptions)!);
            await sceneGate.WaitAsync(linked!.Token);entered=true;
            if(IsSlicing)return new(ErrorCode.Busy);
            var previous=Document.Snapshot();
            if(expected.SessionId!=SessionId||expected.Revision!=previous.Revision||expected.ContentKey!=previous.ContentKey||expected.SourceSha256!=previous.InputIdentity?.SourceSha256)return new(ErrorCode.Cancelled,"Expected scene changed before preset selection.");
            request=WithMixedFilamentConfiguration(request,previous.ConfigurationJson);
            if(previous.ProjectAuthority is not null)return new(ErrorCode.Unsupported,"Full-project preset editing needs complete edit snapshots.");
            // A new scene (no configuration yet) takes this computer's switch defaults; a scene with a configuration keeps its own (the
            // engine ignores the defaults then).
            if(request.SwitchDefaults is null&&previous.Presets is null)request=request with{SwitchDefaults=await TcoSwitchDefaultsAsync(linked!.Token)};
            var resynced=await ResyncNativeModelAsync(linked!.Token);if(!resynced.IsSuccess)return resynced;
            linked!.Token.ThrowIfCancellationRequested();
            // Use the current same-Worker Context. Native SelectPresets composes from its own baseline;
            // re-importing original KernelInputPath would erase future model pose mutations.
            possiblyMutated=true;
            var selected=await RequestPresetPhysicalAsync("select-presets",request,linked!.Token);
            if(selected.ErrorCode!=ErrorCode.Success)return new(selected.ErrorCode,selected.Message);
            var configuration=await RequestPresetPhysicalAsync("configuration",new{},linked!.Token);
            if(configuration.ErrorCode!=ErrorCode.Success)return new(configuration.ErrorCode,configuration.Message);
            if(configuration.Data is null||configuration.Data.Value.ValueKind!=JsonValueKind.Object)return new(ErrorCode.ProtocolMismatch,"Missing native configuration readback.");
            var resolved=await RequestPresetPhysicalAsync("selection",new{},linked!.Token);
            if(resolved.ErrorCode!=ErrorCode.Success)return new(resolved.ErrorCode,resolved.Message);
            if(resolved.Data is null||resolved.Data.Value.ValueKind!=JsonValueKind.Object)return new(ErrorCode.ProtocolMismatch,"Missing native selection readback.");
            linked!.Token.ThrowIfCancellationRequested();
            JsonElement? nativePalette = null;
            if (previous.Geometry is not null)
            {
                var scene = await RequestPresetPhysicalAsync("scene", new { }, linked!.Token);
                if (scene.ErrorCode != ErrorCode.Success || scene.Data is not { ValueKind: JsonValueKind.Object } summary)
                    return new(scene.ErrorCode == ErrorCode.Success ? ErrorCode.ProtocolMismatch : scene.ErrorCode, "Missing native scene colour readback.");
                nativePalette = summary;
            }
            var geometry=previous.Geometry is null?null:previous.Geometry with
            {Meshes=Array.AsReadOnly(previous.Geometry.Meshes.Select(x=>x with{Color=MaterialColor(configuration.Data.Value,x.MaterialSlot,nativePalette)}).ToArray())};
            if(!Document.TryPublish(expected.Revision,()=>{
                linked!.Token.ThrowIfCancellationRequested();
                var current=Document.Snapshot();if(current.ContentKey!=expected.ContentKey||current.InputIdentity?.SourceSha256!=expected.SourceSha256)throw new OperationCanceledException("Scene identity changed before publication.");
                Document.SetPresets(configuration.Data.Value.GetRawText(),new(FilamentSlots.AdoptNativeSlots(request,resolved.Data.Value),resolved.Data.Value.Clone()),geometry);
            }))return new(ErrorCode.Cancelled,"Scene changed while selecting presets.");
            return new(ErrorCode.Success);
        }
    }

    /// <summary>Asked when a 3MF with settings is imported into an empty scene: open it as the project or import only its geometry
    /// (current presets and edits stay). Null: geometry only. The argument is the source path.</summary>
    public Func<string, Task<ProjectImportChoice>>? ProjectImportChoiceProvider { get; set; }

    /// <summary>Told, before a complete project's settings are applied, the printer and filament presets in it that are not system
    /// presets. The project opens whatever it answers. Null, or a recovery reopen: no notice.</summary>
    public Func<IReadOnlyList<string>, Task>? CustomizedPresetsNotice { get; set; }

    public Task<KernelResult> ImportAsync(string path, CancellationToken ct = default) =>
        OpenInputAsync(new(SessionId, Guid.NewGuid(), Document.Revision, path, ProjectOpenIntent.ImportGeometry), ct);

    /// <summary>Opens or imports <paramref name="request"/>'s file. <paramref name="progress"/> receives the stages;
    /// <see cref="ProjectOpenProgress.Committed"/> marks the point from which the caller's cancel no longer stops the open.</summary>
    public async Task<KernelResult> OpenInputAsync(ProjectOpenRequest request, CancellationToken ct = default, IProgress<ProjectOpenProgress>? progress = null)
    {
        TaskCompletionSource operation;
        lock(disposeGate)
        {
            if(lifetime.IsCancellationRequested || ct.IsCancellationRequested) return new(ErrorCode.Cancelled);
            if(openOperations.Count>=MaximumPendingOpens) return new(ErrorCode.Busy,"Project open queue is full.");
            operation=new(TaskCreationOptions.RunContinuationsAsynchronously);
            openOperations.Add(operation);ownedOperations.Add(operation);
        }
        try
        {
            pendingU1Conversion = null; pendingU1Placement = null; pendingU1Plan = null; LastU1ConversionFailure = null;
            var opened = await OpenInputCoreAsync(request,ct,progress);
            if (opened.IsSuccess && request.Intent is ProjectOpenIntent.OpenProject or ProjectOpenIntent.ReopenOriginal)
                ResumeWorkerRecoveryAfterProjectOpen();
            // A foreign printer's project imported as geometry on the U1 presets: the tower position, layer height and process changes
            // follow outside the scene gate as parameter edits.
            if (opened.IsSuccess && pendingU1Plan is { } plan)
            {
                LastU1Conversion = await FinishU1ConversionAsync(plan, pendingU1Placement, ct);
                if (LastU1Conversion.ErrorCode == ErrorCode.Success) convertedTower.Mark(pendingU1Placement);
                else convertedTower.Clear();
                await RefreshConvertedImportValidationAsync(request, ct);
            }
            else if (opened.IsSuccess)
            {
                LastU1Conversion = null;
                if (request.Intent != ProjectOpenIntent.ImportGeometry) convertedTower.Clear();
            }
            pendingU1Conversion = null; pendingU1Placement = null; pendingU1Plan = null;
            return opened;
        }
        finally
        {
            lock(disposeGate) { openOperations.Remove(operation);ownedOperations.Remove(operation); }
            operation.TrySetResult();
        }
    }

    private async Task<KernelResult> OpenInputCoreAsync(ProjectOpenRequest request, CancellationToken ct, IProgress<ProjectOpenProgress>? progress)
    {
        if (request is null) return new(ErrorCode.InvalidArgument);
        var path = request.SourcePath;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        ct = linked.Token;
        try { await sceneGate.WaitAsync(ct); }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled); }
        string? inputPath = null;
        string? placedInput = null, movedInput = null, mergedInput = null;
        PreparedProjectInput? prepared = null;
        try
        {
            if (IsSlicing) return new(ErrorCode.Busy);
            progress?.Report(new(ProjectOpenStage.Reading));
            var previous = Document.Snapshot();
            if(request.Intent==ProjectOpenIntent.ReopenOriginal && previous.KernelInputPath is not null)
            {
                var requested=Path.GetFullPath(request.SourcePath);
                var comparison=OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal;
                if(!requested.Equals(previous.ProjectPath,comparison) && !requested.Equals(previous.KernelInputPath,comparison))
                    return new(ErrorCode.InvalidArgument,"Reopen must refer to the current original project.");
                request=request with { SourcePath=previous.KernelInputPath };
                path=previous.ProjectPath!;
            }
            else if(request.Intent==ProjectOpenIntent.ReopenOriginal)
                return new(ErrorCode.InvalidArgument,"No original project is loaded.");
            var preparation = await opener.PrepareAsync(request, ct);
            if (!preparation.IsSuccess || preparation.Value is null) return new(preparation.ErrorCode, preparation.Message);
            prepared = preparation.Value;
            inputPath = prepared.OwnedPath;
            if(CheckpointObserver is { } preparedObserver) await preparedObserver(SessionCheckpoint.InputPrepared);
            ct.ThrowIfCancellationRequested();
            var withSettings = prepared.Metadata.Kind is ProjectInputKind.DeclaredU1Project or ProjectInputKind.ForeignPrinterProject or ProjectInputKind.OtherProject;
            var preserveUncomposedU1 = false;
            // Another printer's project converts to the U1: its first plate comes in as geometry and OpenInputAsync then selects the U1
            // presets.
            if (request.EnableU1Conversion && request.Intent != ProjectOpenIntent.ReopenOriginal
                && prepared.Metadata.Kind == ProjectInputKind.ForeignPrinterProject && IsBambuPrinter(prepared.Metadata.DeclaredPrinterModel)
                && ReadForeignProjectSettings(prepared.OwnedPath) is { } foreign)
            {
                pendingU1Conversion = foreign;
                request = request with { Intent = ProjectOpenIntent.ImportGeometry };
            }
            if (pendingU1Conversion is null && request.Intent == ProjectOpenIntent.ImportGeometry && withSettings && previous.Geometry is null && ProjectImportChoiceProvider is { } ask)
            {
                var choice = await ask(path);
                ct.ThrowIfCancellationRequested();
                if (choice == ProjectImportChoice.Cancel) return new(ErrorCode.Cancelled);
                if (choice == ProjectImportChoice.OpenAsProject) request = request with { Intent = ProjectOpenIntent.OpenProject };
            }
            // Orca opens a 3MF without project settings as a model import that keeps the current presets, whatever the origin; only
            // reopening stays a project. A standalone SliceCore without the project authority opens them through import; one that serves
            // project-open opens them as projects, as the original does.
            var reopenRules = StandaloneReopen(prepared, request.Intent) ? NozzleRules ?? NozzleRules.Lix : null;
            if ((SliceCore is not { Standalone: true } || SliceCoreProjectAuthority) && request.Intent != ProjectOpenIntent.ImportGeometry && prepared.Metadata.Kind != ProjectInputKind.NativeFile
                && (withSettings || request.Intent == ProjectOpenIntent.ReopenOriginal))
            {
                try { return await OpenCompleteProjectAsync(request,prepared,previous,ct,progress:progress); }
                // A declared U1 is never automatically converted again. If its embedded preset identities
                // cannot be reconstructed, keep the native loader's complete typed settings and geometry.
                // No composed preset state is published: the existing slice gate requires explicit selection.
                catch (ProjectInputException ex) when (ex.Message == ProjectPresetsUnsupported
                    && prepared.Metadata.Kind == ProjectInputKind.DeclaredU1Project && request.Intent != ProjectOpenIntent.ReopenOriginal)
                {
                    preserveUncomposedU1 = true;
                }
            }
            // A conversion is decided before anything is imported: the U1 presets, and for a project with more filaments than heads the
            // user's merge and a copy with the filaments remapped. A failure or a cancel leaves the current document (the other printer's
            // configuration does not slice).
            U1ConversionPlan? plan = null;
            if (pendingU1Conversion is { } toConvert)
            {
                var planned = await PlanU1ConversionAsync(toConvert, path, inputPath!, ct);
                if (planned.Plan is null)
                {
                    if (planned.Failure.ErrorCode != ErrorCode.Cancelled) LastU1ConversionFailure = new(planned.Failure.ErrorCode, null, planned.Failure.Message);
                    return planned.Failure;
                }
                plan = pendingU1Plan = planned.Plan;
                pendingU1Conversion = plan.Source;
                if (plan.MergedInput is { } merged) inputPath = mergedInput = merged;
            }
            var colourSource = ProjectColourSourceArchive.Read(inputPath!);
            if(plan?.MergedInput is not null&&colourSource is not null)
                colourSource=RemapColourSource(colourSource,plan.Source);
            // The caller's cancel is forwarded to the Worker import; only its terminal decides. Cancelled means native published nothing
            // and the old Document stays. Native places a geometry-only file on the plate and writes the placed model here ("placedInput");
            // that 3MF becomes the Document source, so re-imports keep the placement.
            placedInput = assets.ReserveInput(AppendedSourceName);
            // A multi-plate 3MF comes in with every plate, another printer's project too (each plate is then moved to its U1 plate).
            var allPlates = ThreeMfPlateCount(inputPath) > 1;
            ct.ThrowIfCancellationRequested();
            progress?.Report(new(ProjectOpenStage.Loading));
            var importSource = SourceFileFor(path);
            RememberImportSource(inputPath, importSource);
            var imported = reopenRules is { } rules
                ? await worker.RequestNativeAsync("import", WithSourceFile(new { autoGenerateGradients = AutoGenerateGradients, path = inputPath, plateIndex = 0, allPlates, ownedPath = placedInput,
                    processFollowsNozzle = rules.ProcessFollowsNozzle, nozzleFilamentEnabled = rules.FilamentFollowsNozzle }, importSource), Guid.NewGuid(), ct)
                : await worker.RequestNativeAsync("import", WithSourceFile(new { autoGenerateGradients = AutoGenerateGradients, path = inputPath, plateIndex = 0, allPlates, ownedPath = placedInput },
                    importSource), Guid.NewGuid(), ct);
            if (imported.ErrorCode != ErrorCode.Success) return new(imported.ErrorCode, imported.Message);
            var documentInput = inputPath;
            var documentIdentity = mergedInput is not null ? prepared.Identity with { SourceSha256 = plan!.MergedSha! } : prepared.Identity;
            if (ImportReplyField(imported, "importReport") is { } placedReport && placedReport.TryGetProperty("placedInput", out var placedFlag)
                && placedFlag.ValueKind == JsonValueKind.True && File.Exists(placedInput))
            {
                string placedSha;
                placedSha = await OwnedSha256Async(imported, placedInput, lifetime.Token);
                assets.CompleteOutput(placedInput);
                documentInput = placedInput;
                documentIdentity = prepared.Identity with { SourceSha256 = placedSha };
            }
            nativeObjectFilaments = null; // New native model: no per-object filament settings yet.
            // Native replaced the Worker Context: a later cancel is ignored and the Document must follow
            // (never Native = new, Document = old). Only session disposal still stops publication.
            var callerToken = ct;
            ct = lifetime.Token;
            progress?.Report(new(ProjectOpenStage.Settings, Committed: true));
            // Converted plates go to their U1 plates, a plate outside the U1 bed moved as a group: the moved copy replaces the first
            // import before the session settings come back, so one scene is published.
            Dictionary<(int, int), MeshData>? convertedMeshes = null;
            if (pendingU1Conversion is { } converting && ReferenceEquals(documentInput, inputPath))
            {
                var placement = await PlaceForU1Async(converting, previous.ConfigurationJson, inputPath!, ct, progress);
                pendingU1Placement = placement.Placements; convertedMeshes = placement.Meshes;
                if (placement is { Moved: { } moved, MovedSha: { } movedSha, Reply: { } reply })
                { movedInput = moved; imported = reply; documentInput = moved; documentIdentity = prepared.Identity with { SourceSha256 = movedSha }; }
            }
            RememberImportSource(documentInput, importSource);
            // From here on the Document is published with the new geometry whatever fails later (native design rule);
            // a failed restore or readback becomes a warning on the successful result.
            PresetState? retainedPresets = null;
            string? retainedBaseline = null;
            string? warning = preserveUncomposedU1 ? U1UncomposedProjectWarning : null;
            var sceneValidation = ImportReplyField(imported, "sceneValidation");
            // Geometry import keeps the session settings: a 3MF imported as geometry or opened without project settings gets them back
            // here; a 3MF opened as a native file keeps its own. A conversion selects the U1 presets instead, before the scene is
            // published: on failure the old Document stays and native is resynced from it.
            progress?.Report(new(ProjectOpenStage.Settings));
            if (plan is not null)
            {
                var request0 = WithNozzleRules(plan.Selection);
                if (request0.SwitchDefaults is null && previous.Presets is null) request0 = request0 with { SwitchDefaults = await TcoSwitchDefaultsAsync(ct) };
                var selected = await worker.RequestAsync("select-presets", request0);
                var resolved = selected.ErrorCode == ErrorCode.Success ? await worker.RequestAsync("selection", new { }) : selected;
                if (resolved.ErrorCode != ErrorCode.Success || resolved.Data is not { ValueKind: JsonValueKind.Object } resolvedSelection)
                {
                    Volatile.Write(ref nativeModelDiverged, true);
                    var code = resolved.ErrorCode == ErrorCode.Success ? ErrorCode.ProtocolMismatch : resolved.ErrorCode;
                    var message = "Selecting the U1 presets: " + (resolved.Message ?? "missing native selection readback.");
                    LastU1ConversionFailure = new(code, null, message);
                    return new(code, message);
                }
                retainedPresets = new(FilamentSlots.AdoptNativeSlots(request0, resolvedSelection), resolvedSelection);
                var revalidated = await worker.RequestAsync("scene-validation", new { });
                sceneValidation = revalidated.ErrorCode == ErrorCode.Success && revalidated.Data is { ValueKind: JsonValueKind.Object } checkedScene ? checkedScene : null;
            }
            else if (preserveUncomposedU1 && await U1FallbackRequestAsync(prepared.OwnedPath) is { } fallback)
            {
                // Incomplete embedded presets: select the closest U1 system presets so the project slices, then put the project's own values
                // back on top as parameter edits, as the original does when it skips such a preset. On any failure the project stays loaded as
                // before.
                var own = await worker.RequestAsync("configuration", new { });
                var selected = await worker.RequestAsync("select-presets", fallback);
                var resolved = selected.ErrorCode == ErrorCode.Success ? await worker.RequestAsync("selection", new { }) : selected;
                if (resolved.ErrorCode == ErrorCode.Success && resolved.Data is { ValueKind: JsonValueKind.Object } fallbackSelection)
                {
                    retainedPresets = new(FilamentSlots.AdoptNativeSlots(fallback, fallbackSelection), fallbackSelection);
                    var baseline = await worker.RequestAsync("configuration", new { });
                    if (own.ErrorCode == ErrorCode.Success && own.Data is { ValueKind: JsonValueKind.Object } ownConfiguration)
                    {
                        var restored = await worker.RequestAsync("configure", new { configuration = ownConfiguration });
                        if (restored.ErrorCode == ErrorCode.Success && baseline.ErrorCode == ErrorCode.Success && baseline.Data is { ValueKind: JsonValueKind.Object } presetValues)
                            retainedBaseline = presetValues.GetRawText();
                    }
                    warning = U1FallbackPresetsWarning;
                    var revalidated = await worker.RequestAsync("scene-validation", new { });
                    sceneValidation = revalidated.ErrorCode == ErrorCode.Success && revalidated.Data is { ValueKind: JsonValueKind.Object } checkedScene ? checkedScene : null;
                }
            }
            else if ((request.Intent == ProjectOpenIntent.ImportGeometry || !withSettings || !Path.GetExtension(path).Equals(".3mf", StringComparison.OrdinalIgnoreCase))
                && previous.ConfigurationJson != "{}")
            {
                WorkerResponse? failed = null;
                if (previous.Presets is not null)
                {
                    var selected = await worker.RequestAsync("select-presets", previous.Presets.Request);
                    if (selected.ErrorCode != ErrorCode.Success) failed = selected;
                    else retainedPresets = previous.Presets;
                }
                if (failed is null)
                {
                    using var existing = JsonDocument.Parse(previous.ConfigurationJson);
                    var restored = await worker.RequestAsync("configure", new { configuration = existing.RootElement });
                    if (restored.ErrorCode != ErrorCode.Success) failed = restored;
                    else
                    {
                        retainedBaseline = previous.PresetBaselineJson;
                        var revalidated = await worker.RequestAsync("scene-validation", new { });
                        sceneValidation = revalidated.ErrorCode == ErrorCode.Success && revalidated.Data is { ValueKind: JsonValueKind.Object } checkedScene ? checkedScene : null;
                    }
                }
                if (failed is not null) warning = ImportWarning(RestoreSettingsWarning, failed.ErrorCode, failed.Message);
            }
            var summary = await worker.RequestAsync("scene", new { });
            if (summary.ErrorCode != ErrorCode.Success || summary.Data is not { ValueKind: JsonValueKind.Object } sceneData)
            {
                Volatile.Write(ref nativeModelDiverged, true);
                return new(summary.ErrorCode == ErrorCode.Success ? ErrorCode.ProtocolMismatch : summary.ErrorCode, summary.Message ?? "Missing native scene summary.");
            }
            // At most 36 plates are kept (as Lix MAX_PLATE_COUNT); native drops the rest.
            if (sceneData.TryGetProperty("plates", out var plateLayout) && plateLayout.ValueKind == JsonValueKind.Object
                && plateLayout.TryGetProperty("truncatedFrom", out var truncated) && truncated.TryGetInt32(out var filePlates))
                warning ??= string.Format(System.Globalization.CultureInfo.InvariantCulture, PlatesTruncatedWarning, filePlates);
            string configurationJson;
            var configuration = await worker.RequestAsync("configuration", new { });
            if (configuration.ErrorCode == ErrorCode.Success && configuration.Data is { ValueKind: JsonValueKind.Object } accepted)
            {
                configurationJson = accepted.GetRawText();
                if (reopenRules is { } adopted)
                {
                    var resolved = await worker.RequestAsync("selection", new { });
                    PresetSelection? rebuilt = null;
                    if (resolved.ErrorCode == ErrorCode.Success && resolved.Data is { ValueKind: JsonValueKind.Object } reopened)
                        try { rebuilt = ReopenedSelection(reopened, configurationJson); }
                        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or InvalidDataException) { }
                    if (rebuilt is not null)
                    {
                        retainedPresets = new(rebuilt, resolved.Data!.Value);
                        reopenMarks.AddOrUpdate(retainedPresets, new(documentInput!, adopted, ReopenedFilamentKeys(configurationJson)));
                    }
                    else warning ??= ReopenSelectionWarning;
                }
            }
            else if (plan is not null)
            {
                Volatile.Write(ref nativeModelDiverged, true);
                var code = configuration.ErrorCode == ErrorCode.Success ? ErrorCode.ProtocolMismatch : configuration.ErrorCode;
                LastU1ConversionFailure = new(code, null, "Reading the U1 configuration: " + configuration.Message);
                return new(code, configuration.Message ?? "Missing native configuration readback.");
            }
            else
            {
                configurationJson = previous.ConfigurationJson;
                retainedPresets = previous.Presets; retainedBaseline = previous.PresetBaselineJson;
                warning ??= ImportWarning(RestoreSettingsWarning, configuration.ErrorCode == ErrorCode.Success ? ErrorCode.ProtocolMismatch : configuration.ErrorCode, configuration.Message);
            }
            using var colorSource = JsonDocument.Parse(configurationJson);
            var meshes = new List<RenderMesh>();
            var objects = sceneData.GetProperty("objects");
            bool Reused(int o, int v, JsonElement volume, out MeshData geometry)
            {
                geometry = null!;
                return convertedMeshes is not null && convertedMeshes.TryGetValue((o, v), out geometry!)
                    && geometry.Vertices.Length == volume.GetProperty("vertex_count").GetInt64() * 3;
            }
            var meshWeights = new List<double>();
            for (var o = 0; o < objects.GetArrayLength(); o++)
            {
                var volumes = objects[o].GetProperty("volumes");
                for (var v = 0; v < volumes.GetArrayLength(); v++)
                    if (IsDrawnVolumeType(VolumeTypeOf(volumes[v]))) meshWeights.Add(Reused(o, v, volumes[v], out _) ? 0 : MeshWeight(volumes[v]));
            }
            var meshMeter = new OpenStageMeter(ProjectOpenStage.Meshes, meshWeights, progress);
            meshMeter.Start();
            for (var o = 0; o < objects.GetArrayLength(); o++)
            {
                var obj = objects[o];
                var volumes = obj.GetProperty("volumes");
                for (var v = 0; v < volumes.GetArrayLength(); v++)
                {
                    var volume = volumes[v];
                    var volumeType = VolumeTypeOf(volume);
                    if (!IsDrawnVolumeType(volumeType)) continue;
                    ct.ThrowIfCancellationRequested();
                    var temp = Vela.Contracts.AppTemp.NewFilePath("vela-", ".orcamesh");
                    try
                    {
                        if (!Reused(o, v, volume, out var geometry))
                        {
                            var copied = await worker.RequestAsync("mesh", new { objectIndex = o, volumeIndex = v, outputPath = temp });
                            if (copied.ErrorCode != ErrorCode.Success) { warning ??= ImportWarning(MeshWarning, copied.ErrorCode, copied.Message); meshMeter.Complete(); continue; }
                            meshMeter.Advance(OpenStageMeter.MeshCopyShare);
                            geometry = await ReadMeshCopyAsync(temp, meshMeter.Advance);
                        }
                        var local = Matrix(volume.GetProperty("transform"));
                        var slot = MaterialSlot(volume);
                        var color = MaterialColor(colorSource.RootElement, slot, sceneData);
                        var instanceIndex = 0;
                        foreach (var instance in obj.GetProperty("instances").EnumerateArray())
                            meshes.Add(new(geometry, Multiply(Matrix(instance.GetProperty("transform")), local), color, slot) { ObjectIndex = o, VolumeIndex = v, InstanceIndex = instanceIndex++, VolumeType = volumeType });
                    }
                    catch (Exception ex) when (ex is InvalidDataException or IOException) { warning ??= ImportWarning(MeshWarning, ErrorCode.IoError, ex.Message); }
                    finally { if (File.Exists(temp)) File.Delete(temp); }
                    meshMeter.Complete();
                }
            }
            var importedPaint = await ReadImportedPaintForInputAsync(inputPath, ct);
            if (importedPaint.Warning is not null) warning ??= importedPaint.Warning;
            var effectivePaint = await ReadEffectivePaintAsync(ct);
            ct.ThrowIfCancellationRequested();
            var lateCancel = false;
            if (!Document.TryPublish(previous.Revision, () =>
            {
                ct.ThrowIfCancellationRequested();
                Document.LoadProject(Path.GetFullPath(path), documentInput, configurationJson,
                    new(sceneData.Clone(), meshes.AsReadOnly()), retainedPresets, documentIdentity, retainedBaseline, importedPaint.Paint, colourSource, effectivePaint);
                nativePaint = importedPaint.Paint; nativePaintCurrent = importedPaint.Warning is null;
                Volatile.Write(ref modelActivePlate, 0);   // a new model starts on plate 1
                if (mergedInput is not null && ReferenceEquals(documentInput, mergedInput)) mergedInput = null;
                else if (ReferenceEquals(documentInput, inputPath)) prepared.MarkCommitted();
                else if (ReferenceEquals(documentInput, movedInput)) movedInput = null;
                else placedInput = null;   // the Document owns the placed input from now on
                nativeKernelInputPath = documentInput;
                Volatile.Write(ref nativeModelDiverged, false);
                lateCancel = callerToken.IsCancellationRequested;
                PublishImportReport(request, ImportReplyField(imported, "importReport"), sceneValidation, lateCancel);
            })) { Volatile.Write(ref nativeModelDiverged, true); return new(ErrorCode.Cancelled, "Scene changed while importing."); }
            if(previous.ProjectAuthority is { } oldAuthority) await CloseAuthoritySafely(oldAuthority.AuthorityId,oldAuthority.NativeRevision);
            var late = lateCancel ? "Cancellation arrived after the import completed; the file was imported." : null;
            return new(ErrorCode.Success, warning is null ? late : late is null ? warning : late + " " + warning);
        }
        catch (ProjectInputException ex) { return new(ex.ErrorCode,ex.Message); }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled); }
        catch (Exception ex) when (ProjectInputFailure.From(ex) is { } plain)
        {
            // Out of memory or disk while opening: the engine may already hold the new model (a later step of a U1 conversion failed), so
            // the next edit reloads the document's model into it.
            Volatile.Write(ref nativeModelDiverged, true);
            return plain;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return new(ErrorCode.IoError, ex.Message); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or ArgumentException or InvalidOperationException or KeyNotFoundException)
        { return new(ErrorCode.ImportFailed, ex.Message); }
        finally
        {
            if (placedInput is not null) { try { assets.Release(placedInput); } catch (IOException) { } }
            if (movedInput is not null) { try { assets.Release(movedInput); } catch (IOException) { } }
            if (mergedInput is not null) { try { assets.Release(mergedInput); } catch (IOException) { } }
            try { prepared?.Dispose(); }
            finally { sceneGate.Release(); }
        }
    }

    public async Task<KernelResult<string>> SliceAsync(string outputPath, CancellationToken ct = default)
    {
        // Refuse an unusable target before slicing: a bad path must not replace the current result with a new slice.
        if (!FullSave.FullSaveValidation.Absolute(outputPath))
            return new(ErrorCode.InvalidArgument, null, "An ordinary absolute output file path is required.");
        var result = await SliceForPreviewAsync(ct);
        return result.IsSuccess ? await ExportGcodeAsync(outputPath, ct) : result;
    }

    public async Task<KernelResult<string>> SlicePlateAsync(ulong plateEntityId,string outputPath,CancellationToken ct=default)
    {
        var result=await SliceForPreviewCoreAsync(ct,plateEntityId);
        if(!result.IsSuccess)return result;
        var sliced=PlateResults.FirstOrDefault(r=>r.Plate.EntityId==plateEntityId)?.Slice;
        return await ExportSafeGcodeCoreAsync(outputPath,ct,sliced);
    }

    private async Task<KernelResult<PreviewSnapshot>> SliceCoreAsync(string outputPath, CancellationToken ct,ulong? plateEntityId=null)
    {
        if (lifetime.IsCancellationRequested) return new(ErrorCode.WorkerExited, null);
        if (ct.IsCancellationRequested) return new(ErrorCode.Cancelled, null);
        string target;
        try { target=Path.GetFullPath(outputPath); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        { return new(ErrorCode.InvalidArgument, null, ex.Message); }
        catch (IOException ex) { return new(ErrorCode.IoError, null, ex.Message); }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        ct = linked.Token;
        SceneSnapshot snapshot;
        int? restrictPlate = null;
        ProjectResultBinding? projectBinding=null;
        Guid id;
        TaskCompletionSource completion;
        (string Key, string Fingerprint) plate = default;
        try { await sceneGate.WaitAsync(ct); }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, null); }
        try
        {
            lock (disposeGate)
            {
                if (IsSlicing) return new(ErrorCode.Busy, null);
                if (ct.IsCancellationRequested) return new(ErrorCode.Cancelled, null);
                snapshot = Document.Snapshot();
                if (snapshot.KernelInputPath is null) return new(ErrorCode.InvalidArgument, null, "No model loaded.");
                if (snapshot.ProjectAuthority is null && snapshot.Paint is not null && PaintNeedsReference) return new(ErrorCode.Unsupported, null, PaintedSliceUnsupported);
                restrictPlate = IsModelMultiPlate(snapshot) ? ActiveIndex(snapshot) : null;
                if(target.Equals(snapshot.KernelInputPath,OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal))
                    return new(ErrorCode.InvalidArgument,null,"Output is the owned project input.");
                if(snapshot.ProjectAuthority is { } authority)
                {
                    if(snapshot.Revision!=authority.PublishedSceneRevision || snapshot.InputIdentity!=authority.Identity)
                        return new(ErrorCode.Unsupported,null,"Complete project edits require native edit snapshots.");
                    var selected=plateEntityId??authority.ActivePlateId;
                    if(!authority.Plates.Any(x=>x.EntityId==selected)) return new(ErrorCode.InvalidArgument,null,"Unknown plate entity.");
                    // A SliceCore project authority has no native bridge or resources: the result binds to SliceCore's own identity (the sliceCore
                    // member the project was opened under).
                    string bridge,resources;
                    if(SliceCoreProjectAuthority) bridge=resources=SliceCoreIdentitySha256;
                    else
                    {
                        if(!ProjectWorkerProtocol.ValidDigest(EngineBridgeSha256)||!ProjectWorkerProtocol.ValidDigest(EngineResourcesSha256))
                            return new(ErrorCode.ProtocolMismatch,null,"Engine fingerprint is unavailable.");
                        bridge=EngineBridgeSha256;resources=EngineResourcesSha256;
                    }
                    projectBinding=new(SessionId,authority.AuthorityId,authority.NativeRevision,snapshot.Revision,selected,
                        Guid.NewGuid(),authority.Identity.SourceSha256,bridge,resources,authority.Identity.RequestId,authority.Identity.SceneRevision);
                }
                else if(plateEntityId is not null) return new(ErrorCode.InvalidArgument,null,"No complete project authority is loaded.");
                id = projectBinding?.JobId??Guid.NewGuid();
                plate = SlicedPlate(snapshot, projectBinding?.PlateEntityId);
                completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!Document.TryPublish(snapshot.Revision, () =>
                {
                    sliceId = id;
                    // A model-mode slice re-imports in the Worker and replays the snapshot's filament assignments.
                    if (projectBinding is null) { nativeObjectFilaments = snapshot.ObjectFilaments; nativeKernelInputPath = snapshot.KernelInputPath; nativePaint = snapshot.Paint; nativePaintCurrent = true; }
                    if (restrictPlate is not null) Volatile.Write(ref nativeModelDiverged, true);
                    Volatile.Write(ref activeProjectSlice,projectBinding);
                    Volatile.Write(ref latestPreview, null); Volatile.Write(ref latestSlice, null);
                    ForgetPlateResult(plate.Key);
                    sliceCompletion = completion;
                    Volatile.Write(ref slicing, 1);
                })) return new(ErrorCode.Cancelled, null, "Scene changed while starting slice.");
            }
        }
        finally { sceneGate.Release(); }
        string? temporary = null;
        string? paintInput = null;
        string? collisionReportPath = null;
        string? workerPreviewPath = null;
        string? previewPath = null;
        List<string>? gcodeThumbnails = null;
        bool previewPublished = false;
        PreviewSnapshot? completed = null;
        try
        {
            previewPath = assets.ReserveOutput(".orcapreview");
            var reserved = await worker.ReserveSliceOutputAsync(id, ct);
            if (!reserved.IsSuccess || reserved.Value is null) return new(reserved.ErrorCode, null, reserved.Message);
            if (reserved.Value.WorkerGeneration != WorkerGeneration || reserved.Value.RequestJobId != id)
                return new(ErrorCode.ProtocolMismatch, null, "Worker output reservation identity differs.");
            temporary = reserved.Value.GcodePath;
            workerPreviewPath = reserved.Value.PreviewPath;
            // Explicit cancellation below waits for the native job result; it does not abandon a running job.
            var tcoInput = TcoSwitches.InputVersion;   // read before the request: a change while it is built outdates the result
            var tco = await TcoRequestForSliceAsync(ct);
            if (projectBinding is null && snapshot.Paint is not null)
            {
                paintInput = PaintTempPath(".json");
                await using (var file = File.Create(paintInput)) snapshot.Paint.Write(file);
            }
            gcodeThumbnails = await Task.Run(() => SliceThumbnails(snapshot, projectBinding), ct);
            // The dimension calibration apply table, on the pool thread; its key is read with it.
            var (dimCal, dimCalInputs) = await Task.Run(() => DimensionCalibrationRequest(snapshot, projectBinding?.PlateEntityId, ct), ct);
            // A converted project's plate, first slice: move the tower once if it still overlaps the parts (D-TWC-008 0.2 section 3).
            // Taken here, after the cancellable preparation, so a cancelled preparation does not use it up.
            if (convertedTower.Take(restrictPlate ?? 0, projectBinding is null)) tco = AddAvoidOnce(tco, SessionId);
            var pending = projectBinding is { } project
                ? worker.RequestAsync("project-slice",new ProjectWorkerSliceInput(SessionId,project.AuthorityId,project.NativeRevision,
                    project.PlateEntityId,snapshot.Revision,temporary,workerPreviewPath,Tco:tco,GcodeThumbnails:gcodeThumbnails,DimensionCalibration:dimCal.Table),requestId:id)
                : worker.RequestAsync("slice",new SliceInput(snapshot.KernelInputPath!,snapshot.ConfigurationJson,temporary,snapshot.Revision,PreviewOutputPath:workerPreviewPath,Tco:tco,
                    ObjectConfigs:snapshot.ObjectFilaments is { Count: > 0 } filaments ? filaments.ToEdits() : null,PaintPath:paintInput,RestrictPlate:restrictPlate,
                    SoftwareName:SliceSoftware.Name,SoftwareVersion:SliceSoftware.Version,GcodeThumbnails:gcodeThumbnails,DimensionCalibration:dimCal.Table),requestId:id);
            using var registration = ct.Register(() => _ = CancelJobSafely(id));
            var response = await pending;
            collisionReportPath = SliceCollisionReportPath(id, response.Data, temporary);
            if (response.ErrorCode != ErrorCode.Success)
            {
                if (projectBinding is null) nativePaintCurrent = false;
                Volatile.Write(ref lastSliceFailure, new(response.Message, response.Data?.Clone()));
                return new(response.ErrorCode, null, response.Message);
            }
            if(projectBinding is { } expected && (!MatchesProjectSlice(response,expected) || response.Data?.GetProperty("outputPath").GetString()!=temporary ||
                response.Data?.GetProperty("previewPath").GetString()!=workerPreviewPath))
                return new(ErrorCode.ProtocolMismatch,null,"Slice result authority or artifact binding mismatch.");
            if (ct.IsCancellationRequested) return new(ErrorCode.Cancelled, null);
            if (!Document.IsCurrent(snapshot.Revision))
                return new(ErrorCode.Cancelled, null, "Scene changed while slicing; result is obsolete.");
            if (CheckpointObserver is { } sliceObserver) await sliceObserver(SessionCheckpoint.SliceStaged);
            PreviewInfo previewInfo;
            using (var preview = PreviewExchange.Open(workerPreviewPath)) previewInfo = preview.Info;
            // A missing or malformed tcoJob never fails the preview; it leaves the slice without a TCO verdict, which blocks every upload
            // of it.
            var tcoJob = Tco.TcoJobSnapshot.FromSliceReply(response.Data);
            // A SliceCore-produced slice is always bound by the Application itself (FileValidationJob) on the published bytes, also when
            // the reply carries a retained tcoJob (that job serves the panel, time table and release only and must agree with the file
            // binding).
            Tco.FileValidationJob? fileJob = null;
            string? tcoDiagnostic = tcoJob.IsSuccess ? null : tcoJob.Message;
            var producer = SliceProducer.FromSliceReply(response.Data);
            if (!producer.IsSuccess) Diagnostics.AppLog.Warning("slice", "job " + id + ": invalid producer in the slice reply: " + producer.Message);
            else Diagnostics.AppLog.Info("slice", "job " + id + ": produced by " + (producer.Value is { } named
                ? named.Engine + " " + named.Version + "+" + named.Commit : "the libslic3r Worker (no producer named)"));
            if (producer is { Value.IsSliceCore: true })
            {
                long gcodeLength; string gcodeSha;
                await using (var produced = new FileStream(temporary, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
                { gcodeLength = produced.Length; gcodeSha = Convert.ToHexStringLower(await System.Security.Cryptography.SHA256.HashDataAsync(produced, ct)); }
                var created = Tco.FileValidationJob.Create(response.Data, tco, id, gcodeSha, gcodeLength);
                fileJob = created.Value;
                // Without an agreeing file binding a retained SliceCore job may describe other bytes: drop it so the panel,
                // time table and diagnostics never show it (the slice stays blocked from upload either way).
                // The dropped job is released here: no result holds it, so no later cleanup would find it.
                if (!created.IsSuccess && tcoJob is { IsSuccess: true, Value: { } dropped })
                {
                    _ = ReleaseTcoJobAsync(dropped);
                    tcoJob = new(ErrorCode.ProtocolMismatch, null, "Retained SliceCore job dropped: " + created.Message);
                }
                tcoDiagnostic = !created.IsSuccess ? "SliceCore slice without a file validation binding: " + created.Message
                    : tcoJob.IsSuccess || tcoJob.ErrorCode == ErrorCode.Unsupported ? null : "retained tcoJob ignored: " + tcoJob.Message;
            }
            var conflict = SliceConflictFromReply(response.Data);
            var customGcodes = response.Data is { ValueKind: JsonValueKind.Object } reply && reply.TryGetProperty("customGcodes", out var codes)
                ? ColorPrintPalette.Parse(codes) : null;   // older Workers / bridges: none (the palette falls back)
            var sliceWarnings = response.Data is { ValueKind: JsonValueKind.Object } warningReply && warningReply.TryGetProperty("warnings", out var warningItems)
                ? SliceWarning.FromArray(warningItems) : null;
            var collisions = ReadSliceCollisionReport(id, collisionReportPath);
            var dimCalOutcome = DimensionCalibration.DimCalApply.Read(response.Data, dimCal);
            var dimCalReply = response.Data?.Clone();
            if (dimCalOutcome.Requested || dimCalOutcome.AppReason is not null)
                Diagnostics.AppLog.Info("slice", "job " + id + ": dimension calibration " + (dimCalOutcome.AppReason ?? dimCalOutcome.PlateOutcome ?? "sent")
                    + (dimCalOutcome.FallbackReason is { } why ? " (" + why + ")" : ""));
            NoteTowerRelocation(id, plate.Key, TowerRelocationFromReply(response.Data));
            var outputName = OutputNameFromReply(response.Data);
            if (!Document.TryPublish(snapshot.Revision, () =>
            {
                ct.ThrowIfCancellationRequested();
                File.Move(workerPreviewPath, previewPath);
                assets.CompleteOutput(previewPath);
                File.Move(temporary, target, overwrite: true);
                completed = new(snapshot.Revision, previewPath, previewInfo, id,projectBinding,tcoJob.Value,tcoDiagnostic,conflict,customGcodes,sliceWarnings,fileJob,producer.Value,collisions)
                    { DimensionCalibration = dimCalOutcome.Requested || dimCalOutcome.AppReason is not null ? dimCalOutcome : null, OutputName = outputName };
                Interlocked.Exchange(ref sliceTcoInputVersion, tcoInput);
                Volatile.Write(ref sliceDimCalInputs, dimCalInputs);
                Volatile.Write(ref latestPreview, completed);
                StorePlateResult(plate.Key, plate.Fingerprint, completed, null, tcoInput, dimCalInputs);
                previewPublished = true;
            })) return new(ErrorCode.Cancelled, null, "Scene changed while slicing; result is obsolete.");
            RememberRetainedTcoJob(tcoJob.Value);
            NoteDimensionCalibrationPieceSlice(dimCalReply, snapshot, dimCalOutcome);   // a calibration piece tab records k and the compensations
            NotifyRecoverySliceSucceeded();
            return new(ErrorCode.Success, completed);
        }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, null); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, null, ex.Message); }
        catch(Exception ex) when(ex is JsonException or InvalidOperationException or KeyNotFoundException)
        { return new(ErrorCode.ProtocolMismatch,null,ex.Message); }
        finally
        {
            try
            {
                if (previewPath is not null && !previewPublished) assets.Release(previewPath);
                if (temporary is not null && File.Exists(temporary))
                    try { File.Delete(temporary); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                if (paintInput is not null) TryDelete(paintInput);
                foreach (var picture in gcodeThumbnails ?? []) TryDelete(picture);
                DiscardSliceCollisionReport(collisionReportPath);   // read into the result, or the slice ended early
            }
            finally { Volatile.Write(ref activeProjectSlice,null); Volatile.Write(ref slicing, 0); completion.TrySetResult(); }
        }
    }

    /// <summary>The toolhead collision report file this slice owns (reply "collisionPath"), claimed as soon as the reply arrives;
    /// the caller deletes it in every outcome. Claimed only when its full path is exactly the engine's name for it, the reserved
    /// G-code path + ".tco_collision.json"; any other path is treated as no report: never read and never deleted.</summary>
    internal static string? SliceCollisionReportPath(Guid jobId, JsonElement? data, string gcodePath)
    {
        var path = Preview.ToolheadCollisionCheck.PathFromSliceReply(data);
        if (path is null) return null;
        try
        {
            var expected = Path.GetFullPath(gcodePath + CollisionReportSuffix);
            // exact, case-sensitive match: the engine writes exactly this name
            if (Path.IsPathFullyQualified(path) && string.Equals(Path.GetFullPath(path), expected, StringComparison.Ordinal)) return path;
            Diagnostics.AppLog.Warning("slice", "job " + jobId + ": collision report path is not " + expected + ", ignored (collisions not checked): " + path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        { Diagnostics.AppLog.Warning("slice", "job " + jobId + ": collision report path unusable: " + ex.Message); }
        return null;
    }

    /// <summary>The claimed report of this slice; null = not checked. Never fails the slice: the report only feeds the preview
    /// player (printing is blocked by the X-COLLIDE warnings).</summary>
    internal static Preview.CollisionReport? ReadSliceCollisionReport(Guid jobId, string? ownedPath)
    {
        if (ownedPath is null) { Diagnostics.AppLog.Info("slice", "job " + jobId + ": no toolhead collision report (collisions not checked)"); return null; }
        var read = Preview.ToolheadCollisionCheck.Read(ownedPath);
        if (!read.IsSuccess) { Diagnostics.AppLog.Warning("slice", "job " + jobId + ": collision report unreadable (collisions not checked): " + read.ErrorCode + " " + read.Message); return null; }
        Diagnostics.AppLog.Info("slice", "job " + jobId + ": toolhead collision report: " + read.Value!.BodyHits + " body, " + read.Value.RodHits + " rod collisions");
        return read.Value;
    }

    /// <summary>The G-code thumbnail pictures of a slice: one PNG per PNG size of the printer's "thumbnails" setting, drawn from the
    /// sliced plate's parts, for an engine that slices itself (SliceCore has no renderer). Null when the engine renders its own,
    /// the setting lists no PNG size, or drawing fails (the slice goes on without pictures). The caller deletes them.</summary>
    private List<string>? SliceThumbnails(SceneSnapshot snapshot, ProjectResultBinding? project)
    {
        if (SliceCore?.Handling(project is null ? "slice" : "project-slice") is not ("self" or "partial")) return null;
        var sizes = Thumbnails.GcodeThumbnails.PngSizes(Thumbnails.GcodeThumbnails.SettingOf(snapshot.ConfigurationJson));
        if (sizes.Count == 0) return null;
        try
        {
            var meshes = SlicedPlateMeshes(snapshot, project?.PlateEntityId);
            // The colour paint the viewport shows (decal colours included), for the parts drawn.
            var shown = snapshot.EffectivePaint ?? snapshot.Paint;
            var overlays = OverlaysOf(snapshot, shown, PaintTarget.Color)
                .Where(o => meshes.Any(m => m.ObjectIndex == o.ObjectIndex && m.VolumeIndex == o.VolumeIndex)).ToArray();
            return Thumbnails.GcodeThumbnails.Write(meshes, sizes, overlays, PaintStateColor(snapshot.ConfigurationJson, MixedFilamentPalette));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or OverflowException or JsonException)
        {
            Diagnostics.AppLog.Warning("slice", "G-code thumbnails not drawn: " + ex.Message);
            return null;
        }
    }

    /// <summary>ARGB colour of colour-paint state <c>k</c> (filament k) in the G-code pictures, as GLVolume::simple_render: filament
    /// k's colour; a mixed filament (virtual id k) its display colour; a state without a filament filament 1's colour.</summary>
    internal static Func<int, uint> PaintStateColor(string configurationJson, IReadOnlyList<MixedFilamentRecipe>? mixed)
    {
        var colours = new List<uint>();
        try
        {
            using var config = JsonDocument.Parse(configurationJson);
            if (config.RootElement.ValueKind == JsonValueKind.Object && config.RootElement.TryGetProperty("filament_colour", out var list) && list.ValueKind == JsonValueKind.String)
                foreach (var value in FilamentSlots.SplitColours(list.GetString()))
                    colours.Add(FilamentSlots.Rgb(value) is { } rgb
                        && uint.TryParse(rgb.AsSpan(1), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
                        ? 0xFF000000 | parsed : 0xFF00AE96);
        }
        catch (JsonException) { }
        var first = colours.Count > 0 ? colours[0] : 0xFF00AE96;
        return state =>
        {
            if (state >= 1 && state <= colours.Count) return colours[state - 1];
            if (mixed?.FirstOrDefault(r => r.VirtualId == state) is { } recipe && recipe.DisplayColor is { Length: 7 } text && text[0] == '#'
                && uint.TryParse(text.AsSpan(1), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var colour)) return 0xFF000000 | colour;
            return first;
        };
    }

    /// <summary>The parts of the plate a slice of <paramref name="snapshot"/> slices (see <see cref="SlicedPlate"/>). Model parts
    /// only: thumbnails skip modifier-like volumes.</summary>
    internal IReadOnlyList<RenderMesh> SlicedPlateMeshes(SceneSnapshot snapshot, ulong? plateEntityId = null)
    {
        var meshes = (snapshot.Geometry?.Meshes ?? []).Where(m => m.IsModelPart).ToArray();
        var plates = ReadPlates(snapshot);
        if (plates.Count <= 1) return meshes;
        var index = plateEntityId is { } entity && plates.FirstOrDefault(p => p.EntityId == entity) is { } chosen ? chosen.Index : ActiveIndex(snapshot);
        var members = plates[Math.Clamp(index, 0, plates.Count - 1)].Members;
        return meshes.Where(m => members.Contains(new PlateMember(m.ObjectIndex, m.InstanceIndex))).ToArray();
    }

    internal static void DiscardSliceCollisionReport(string? ownedPath) { if (ownedPath is not null) TryDelete(ownedPath); }

    /// <summary>The engine's suffix for the committed collision report.</summary>
    internal const string CollisionReportSuffix = ".tco_collision.json";

    internal static SliceConflict? SliceConflictFromReply(JsonElement? data)
    {
        if (data is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty("conflict", out var conflict) || conflict.ValueKind != JsonValueKind.Object)
            return null;
        try { return conflict.Deserialize<SliceConflict>(WorkerProtocol.JsonOptions); }
        catch (Exception ex) when (ex is JsonException or NotSupportedException) { return null; }
    }

    public async Task<KernelResult<string>> SliceForPreviewAsync(CancellationToken ct = default)
        => await SliceForPreviewCoreAsync(ct);

    private async Task<KernelResult<string>> SliceForPreviewCoreAsync(CancellationToken ct, ulong? plateEntityId = null)
    {
        // Safety: a slice always uses the engine's model after the moves shown were synchronised; when that fails, nothing is sliced.
        var synchronised = await FlushTransformsAsync(ct);
        if (!synchronised.IsSuccess) return new(synchronised.ErrorCode, null, synchronised.ErrorCode == ErrorCode.Cancelled ? synchronised.Message : MoveNotAppliedText);
        TaskCompletionSource completion;
        lock (disposeGate)
        {
            if (lifetime.IsCancellationRequested) return new(ErrorCode.WorkerExited, null);
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ownedOperations.Add(completion);
        }
        string? path = null;
        bool committed = false;
        try
        {
            path = assets.ReserveOutput(".gcode");
            var sliceProcess = Volatile.Read(ref worker).ProcessGeneration;
            NoteSliceStarted(sliceProcess);
            var result = await SliceCoreAsync(path, ct, plateEntityId);
            NoteSliceResult(sliceProcess, result.ErrorCode);
            if (!result.IsSuccess) return new(result.ErrorCode, null, result.Message);
            if (CheckpointObserver is { } wrapperObserver) await wrapperObserver(SessionCheckpoint.WrapperStaged);
            var preview = result.Value;
            if (preview is null) return new(ErrorCode.Cancelled, null, "Preview no longer matches the scene.");
            if (!Document.TryPublish(preview.SceneRevision, () =>
            {
                ct.ThrowIfCancellationRequested();
                lifetime.Token.ThrowIfCancellationRequested();
                if (Volatile.Read(ref latestPreview)?.JobId != preview.JobId)
                    throw new OperationCanceledException("A newer preview has replaced this result.");
                assets.CompleteOutput(path);
                var slice = new SliceSnapshot(preview.SceneRevision, path, preview);
                Volatile.Write(ref latestSlice, slice);
                AttachPlateSlice(slice);
                committed = true;
            })) return new(ErrorCode.Cancelled, null, "Preview no longer matches the scene.");
            await PrefetchPlateTcoAnswersAsync(preview, lifetime.Token);
            if (TakeTowerRelocation(preview.JobId) is { } moved) await AdoptTowerRelocationAsync(moved.PlateKey, moved.Relocation, preview, lifetime.Token);
            return new(ErrorCode.Success, path);
        }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, null); }
        finally
        {
            try { if (!committed && path is not null) assets.Release(path); }
            finally
            {
                lock (disposeGate) ownedOperations.Remove(completion);
                completion.TrySetResult();
            }
        }
    }

    public Task<KernelResult<string>> ExportGcodeAsync(string outputPath, CancellationToken ct = default)
        => ExportSafeGcodeCoreAsync(outputPath, ct);

    public async Task<KernelResult> CancelSliceAsync()
    {
        CancelSliceAll();   // a Slice all stops before its next plate
        if (!IsSlicing) return new(ErrorCode.Success);
        var response = await worker.RequestAsync("cancel", new { jobId = sliceId });
        return new(response.ErrorCode, response.Message);
    }

    // Native summary "extruder": the part's effective 1-based filament (older bridges wrote the raw part setting as a string).
    internal static int MaterialSlot(JsonElement volume)
    {
        if (!volume.TryGetProperty("extruder", out var extruder)) return 0;
        var number = extruder.ValueKind switch
        {
            JsonValueKind.Number when extruder.TryGetInt32(out var value) => value,
            JsonValueKind.String when int.TryParse(extruder.GetString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value) => value,
            _ => 0
        };
        return Math.Max(0, number - 1);
    }
    internal static uint MaterialColor(JsonElement config, int index, JsonElement? summary = null)
    {
        if (summary is { } nativeSummary && TryMixedFilamentColor(nativeSummary, index, out var estimated)) return estimated;
        if (!config.TryGetProperty("filament_colour", out var colors) || colors.ValueKind != JsonValueKind.String) return 0xFF00AE96;
        var values = FilamentSlots.SplitColours(colors.GetString());
        if (values.Length == 0) return 0xFF00AE96;
        if (index < 0 || index >= values.Length) return 0xFF808080;
        return FilamentSlots.Rgb(values[index]) is { } rgb
            && uint.TryParse(rgb.AsSpan(1), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? 0xFF000000 | parsed : 0xFF00AE96;
    }

    private static float[] Matrix(JsonElement element)
    {
        var result = element.EnumerateArray().Select(value => value.GetSingle()).ToArray();
        if (result.Length != 16 || result.Any(value => !float.IsFinite(value)))
            throw new InvalidDataException("Invalid native transform.");
        return result;
    }
    private static float[] Multiply(float[] a, float[] b)
    {
        var result = new float[16];
        for (var row = 0; row < 4; row++)
            for (var col = 0; col < 4; col++)
                for (var k = 0; k < 4; k++) result[row * 4 + col] += a[row * 4 + k] * b[k * 4 + col];
        return result;
    }
    private async Task CancelJobSafely(Guid id)
    {
        try { await worker.RequestAsync("cancel", new { jobId = id }); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException) { }
    }

    public ValueTask DisposeAsync()
    {
        TaskCompletionSource completion;
        lock(disposeGate)
        {
            if(disposal is not null)return new(disposal);
            completion=new(TaskCreationOptions.RunContinuationsAsynchronously);disposal=completion.Task;
        }
        // Cancellation callbacks may synchronously enter admission on another thread.
        _=CompleteDisposalAsync(completion);return new(completion.Task);
    }
    private async Task CompleteDisposalAsync(TaskCompletionSource completion)
    {
        try{await DisposeCoreAsync();completion.TrySetResult();}
        catch(Exception ex){completion.TrySetException(ex);}
    }
    private async Task DisposeCoreAsync()
    {
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure=null;
        try{lifetime.Cancel();}catch(Exception ex){failure=System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);}
        // No Worker may be started after close; a running recovery finishes (and hands over its Worker) first.
        try{await CloseWorkerRecoveryAsync();}catch(Exception ex){failure??=System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);}
        Volatile.Write(ref latestPreview, null); Volatile.Write(ref latestSlice, null); ClearPlateResults();
        // A saved draft must release through the live Worker before shutdown retires its source owner.
        try{if(Volatile.Read(ref fullSaveCompletion) is{} save)await save.Task;}
        catch(Exception ex){failure??=System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);}
        try{await WaitForSafeOutputCompletionAsync();}
        catch(Exception ex){failure??=System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);}
        // Free the retained native job before shutdown; bounded so a stuck Worker cannot hold disposal.
        try{await ReleaseAnyTcoJobAsync().WaitAsync(TimeSpan.FromSeconds(5));}
        catch(TimeoutException){System.Diagnostics.Trace.WriteLine("TCO job release timed out during shutdown.");}
        try{await worker.DisposeAsync();}
        catch(Exception ex){failure??=System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);}
        try
        {
            if (sliceCompletion is { } completion) await completion.Task;
            Task[] pendingOwned;
            lock (disposeGate) pendingOwned = ownedOperations.Select(x => x.Task).ToArray();
            await Task.WhenAll(pendingOwned);
        }
        catch(Exception ex){failure??=System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);}
        await sceneGate.WaitAsync();
        try{InvalidateProjectSnapshots();await opener.DisposeAsync();}
        catch(Exception ex){failure??=System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);}
        finally
        {
            try{assets.Dispose();ownClipboard.Dispose();savedFullSaveInput?.Dispose();savedFullSaveInput=null;}
            catch(Exception ex){failure??=System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);}
            finally{sceneGate.Release();}
        }
        failure?.Throw();
    }
}

public enum ProjectImportChoice { OpenAsProject, GeometryOnly, Cancel }
