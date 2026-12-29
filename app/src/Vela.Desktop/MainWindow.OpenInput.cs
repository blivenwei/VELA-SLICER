using Avalonia.Threading;
using Vela.Application;
using Vela.Contracts;
namespace Vela.Desktop;

// Opening a file runs on the thread pool; the UI thread only shows the busy card and applies the result. A project opens in a
// new session that is dropped on cancel; an open into the current session can be cancelled only until the engine has imported
// the file, after which the card hides Cancel. Deliberate difference: Lix's "Loading file" dialog has no cancel.
public sealed partial class MainWindow
{
    internal const string OpenCancelledText = "Opening cancelled";
    internal const string OpenReadingText = "Reading the file";
    internal const string OpenLoadingText = "Loading the model";
    internal const string OpenMeshesText = "Reading model meshes";
    internal const string OpenSettingsText = "Applying printer settings";
    internal const string OpenShowingText = "Showing the model";

    internal Func<ProjectOpenRequest, CancellationToken, IProgress<ProjectOpenProgress>, Task<KernelResult>>? InputOpener { get; set; }

    private sealed class RunningOpen(CancellationTokenSource cancel)
    {
        public CancellationTokenSource Cancel { get; } = cancel;
        public readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Committed;
    }
    private readonly List<RunningOpen> runningOpens = [];
    internal bool HasRunningOpen => runningOpens.Count > 0;

    // intoCurrentSession: open the project into this tab even when tabs exist. The tab manager only brings an already open
    // project to the front, so reopening this tab's own saved file (the engine recovery banner) must not take that route.
    internal async Task<KernelResult> OpenLocalInputAsync(string path, ProjectOpenIntent intent, ProjectOpenOrigin origin, CancellationToken cancel = default,
        bool intoCurrentSession = false)
    {
        await DrainTransformsAsync();
        if (closing) return new(ErrorCode.WorkerExited);
        // The text tool closes and generates first; kept changes are asked about.
        if (!await SettleDecalAndConfirmAsync()) return new(ErrorCode.Cancelled);
        using var source = CancellationTokenSource.CreateLinkedTokenSource(cancel, workspaceClosed.Token);
        var run = new RunningOpen(source);
        runningOpens.Add(run);
        var card = BeginLoading(path, () => { if (!run.Committed) source.Cancel(); });
        var progress = new Progress<ProjectOpenProgress>(p => ShowOpenProgress(card, run, p));
        try { return await OpenCoreAsync(path, intent, origin, run, card, progress, intoCurrentSession); }
        finally
        {
            EndLoading();
            runningOpens.Remove(run);
            run.Done.TrySetResult();
        }
    }

    private async Task<KernelResult> OpenCoreAsync(string path, ProjectOpenIntent intent, ProjectOpenOrigin origin, RunningOpen run, BusyTask card,
        IProgress<ProjectOpenProgress> progress, bool intoCurrentSession)
    {
        var token = run.Cancel.Token;
        if (intent == ProjectOpenIntent.OpenProject && !intoCurrentSession && openWorkspaceTab is { } openTab)
        {
            // The project opens in a new tab with its own session; record it here as well. The busy card shows while it loads.
            KernelResult<string?> opened;
            try { opened = await openTab(path, token, progress); }
            catch (OperationCanceledException) { opened = new(ErrorCode.Cancelled, null); }
            if (opened.ErrorCode == ErrorCode.Cancelled && !closing) status.Text = Path.GetFileName(path) + " — " + LocalText.Get(OpenCancelledText);
            if (opened.IsSuccess && !closing && IsProjectFile(path)) RememberRecentProject(opened.Value ?? Path.GetFullPath(path));
            return new(opened.ErrorCode, opened.Message);
        }
        var request = new ProjectOpenRequest(editor.SessionId, Guid.NewGuid(), editor.Document.Revision, path, intent, origin);
        KernelResult result;
        try
        {
            // Off the UI thread: the session's continuations (replies, mesh copies, JSON) would otherwise run here.
            result = await Task.Run(() => InputOpener is { } open ? open(request, token, progress)
                : managedManager is null ? editor.OpenInputAsync(request, token, progress) : managedManager.OpenInputAsync(request, token, progress));
        }
        catch (OperationCanceledException) { result = new(ErrorCode.Cancelled); }
        // A conversion that failed or was cancelled opened nothing; the current scene stays.
        if (!result.IsSuccess && !closing)
        {
            if (result.ErrorCode == ErrorCode.Cancelled && result.Message == EditorSession.U1ConversionCancelled) status.Text = Path.GetFileName(path) + " — " + LocalText.Get(ConversionCancelledText);
            else if (result.ErrorCode == ErrorCode.Cancelled) status.Text = Path.GetFileName(path) + " — " + LocalText.Get(OpenCancelledText);
            else if (editor.LastU1ConversionFailure is { } failed) result = new(result.ErrorCode, ConversionText(failed));
        }
        if (result.IsSuccess && !closing)
        {
            UpdateBusyStage(card, LocalText.Get(OpenShowingText), null, false);
            await Task.WhenAll(viewport.PrepareSceneAsync(editor.Meshes), PreloadBedAssetsAsync());
            if (closing) return result;
            // A successful import may carry a warning (settings not restored, mesh not read); show it next to the file.
            // Lix ends every load in Prepare / 3D; the preview would show the new scene empty.
            SelectMode(false);
            // The open re-armed a stopped engine recovery: its banner is resolved.
            if (workerRecoveryBanner is { IsVisible: true } && editor.LastWorkerRecovery is null) workerRecoveryBanner.IsVisible = false;
            RefreshScene(); viewport.FitPlate(); processObjectScroll.Offset = default;
            StartPresentationTestHooks();
            status.Text = Path.GetFileName(path) + (string.IsNullOrWhiteSpace(result.Message) ? "" : " — " + LocalText.Get(result.Message));
            ShowPublishedImportReport(request.RequestId);
            if (editor.LastU1Conversion is { } conversion) { status.Text = Path.GetFileName(path) + " — " + LocalText.Get(ConvertedTitle); _ = ShowConversionReport(conversion); }
            // Orca records every 3MF it loads through load_project with the path the user opened, also one loaded as geometry or
            // converted from another printer.
            if (editor.Document.Snapshot() is { ProjectAuthority: not null, ProjectPath: { } project })
                RememberRecentProject(project);
            else if (intent == ProjectOpenIntent.OpenProject && IsProjectFile(path))
                RememberRecentProject(Path.GetFullPath(path));
        }
        return result;
    }

    private void ShowOpenProgress(BusyTask card, RunningOpen run, ProjectOpenProgress progress)
    {
        if (progress.Committed) run.Committed = true;
        var stage = progress.Stage switch
        {
            ProjectOpenStage.Reading => LocalText.Get(OpenReadingText),
            ProjectOpenStage.Loading => LocalText.Get(OpenLoadingText),
            ProjectOpenStage.Meshes => LocalText.Get(OpenMeshesText) + (progress.Total > 0 ? " " + progress.Done + "/" + progress.Total : ""),
            _ => LocalText.Get(OpenSettingsText),
        };
        UpdateBusyStage(card, stage, progress.Fraction, !run.Committed);
    }

    /// <summary>Cancels every open of this project that can still be cancelled and waits until all opens and the work that
    /// started them have ended (an open past its publication finishes first).</summary>
    internal async Task CancelRunningOpensAsync()
    {
        if (runningOpens.Count == 0) return;
        foreach (var run in runningOpens.ToArray())
            if (!run.Committed) { try { run.Cancel.Cancel(); } catch (ObjectDisposedException) { } }
        await Task.WhenAll(runningOpens.Select(r => r.Done.Task).ToArray());
        // The command that started the open (download, drop, menu) clears its busy state in a continuation.
        for (var i = 0; i < 50 && busy; i++) await Task.Delay(20);
    }

    internal Task WhenOpensEndedAsync() => Task.WhenAll(runningOpens.Select(r => r.Done.Task).ToArray());

    /// <summary>Before the tab is shown: per-vertex work of a scene changed in the background runs off the UI thread.</summary>
    internal Task PrepareWorkspacePresentationAsync() => workspaceSceneDirty
        ? Task.WhenAll(viewport.PrepareSceneAsync(editor.Meshes), PreloadBedAssetsAsync()) : Task.CompletedTask;

    /// <summary>Reads the bed model and texture of the document's printer into the asset cache off the UI thread.</summary>
    private Task PreloadBedAssetsAsync()
    {
        var configurationJson = editor.Document.Snapshot().ConfigurationJson;
        var resources = BedResourceRoot;
        return Task.Run(() =>
        {
            try
            {
                using var json = System.Text.Json.JsonDocument.Parse(configurationJson);
                string Value(string key) => json.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object && json.RootElement.TryGetProperty(key, out var value)
                    ? value.ValueKind == System.Text.Json.JsonValueKind.String ? value.GetString() ?? "" : value.ToString() : "";
                var model = Value("printer_model");
                PrinterBedAssets.Load(PrinterBedAssets.Resolve(resources, model, Value("bed_custom_model"), Value("bed_custom_texture"),
                    PrintableAreaIsPresetArea(Value("printable_area"))), model);
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException) { }
        });
    }

    // Several background loads end with a scene refresh; posted ones arriving before the first runs share it (one sidebar rebuild).
    private bool refreshScenePosted;
    private void PostRefreshScene()
    {
        if (refreshScenePosted) return;
        refreshScenePosted = true;
        Dispatcher.UIThread.Post(() => { refreshScenePosted = false; if (!closing) RefreshScene(); }, DispatcherPriority.Background);
    }
}
