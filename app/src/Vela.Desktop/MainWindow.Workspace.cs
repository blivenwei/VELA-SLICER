using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Vela.Application;
using Vela.Contracts;

namespace Vela.Desktop;

// The per-project presenter keeps its readonly editor and async continuations; the tab host only borrows its visual root.
public sealed partial class MainWindow
{
    private Grid workspaceRoot = null!;
    private Control? workspaceNavigation, workspaceTopbar, workspaceProjectStrip;
    private Window? presentationOwner;
    private bool presentationActive = true, workspaceAttached, workspaceSceneDirty, workspaceLanguageDirty, workspaceSelectionDirty, pendingWorkspacePreview;
    private long presentationGeneration;
    private string? workspaceTaskStatus;
    private double workspaceTaskProgress;
    private Func<string, CancellationToken, IProgress<ProjectOpenProgress>?, Task<KernelResult<string?>>>? openWorkspaceTab;
    private Func<Task<KernelResult>>? newWorkspaceTab;
    private long? workspaceCloseApproval;
    private CancellationTokenSource presentationLoads = new();
    private bool workspaceInitialized;
    private WorkerRecoveryNotice? pendingWorkspaceRecovery;
    private bool workspacePreparingClose;
    private bool workspaceTcoRefreshNeeded;
    private Action? pendingTowerPresentation;
    internal bool WorkspaceCanReuseEmptyTab => !WorkspaceDirty && !editor.IsSlicing
        && editor.Document.Snapshot() is { Geometry: null, ProjectAuthority: null };
    private bool workspaceTaskFailed;
    internal bool WorkspaceTaskFailed
    {
        get => workspaceTaskFailed;
        private set { workspaceTaskFailed = value; workspaceFailureSettled = false; }
    }
    private TaskCompletionSource workspaceForeground = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource workspaceClosed = new();
    private WorkerResponse? latestWorkspaceProgress;
    private int workspaceProgressPosted, workspaceStatePosted;
    internal event Action? WorkspaceStateChanged;
    internal Guid WorkspaceSessionId => editor.SessionId;
    internal long WorkspaceRevision => editor.Document.Revision;
    internal long WorkspaceApprovedRevision => workspaceCloseApproval ?? -1;
    /// <summary>The owner of this project's dialogs: the filament settings window while it is shown, else the tab window.</summary>
    internal Window DialogOwner => filamentSettingsWindow is { IsVisible: true } settings ? settings : presentationOwner ?? this;
    private IStorageProvider PresentationStorageProvider => DialogOwner.StorageProvider;
    internal bool IsPresentationActive => presentationActive && !closing;
    internal bool WorkspaceDirty => editor.Document.SaveState.IsDirty;
    private string UnnamedProjectTitle
    {
        get
        {
            if (editor.UnsavedProjectTitle is { Length: > 0 } calibration) return calibration; // a calibration project
            var scene = editor.Document.Snapshot();
            return LocalText.Get(scene.ProjectAuthority is null && (scene.Geometry?.Meshes.Count ?? 0) == 0 ? "Empty project" : "Untitled");
        }
    }
    /// <summary>A calibration project not saved as a project yet: its name like the original's new project.</summary>
    internal string? CalibrationProjectTitle => editor.UnsavedProjectTitle is { Length: > 0 } t && editor.Document.SaveState.SavedInputSha256 is null ? t : null;
    internal string WorkspaceTabTitle => CalibrationProjectTitle is { } calibration
        ? calibration // a calibration project: named like the original's new project until it is saved
        : WorkspaceProjectPath is { } path ? ProjectFileTitle(path) : UnnamedProjectTitle;
    /// <summary>The file name a project shows; a copy tab shows "Copy a.3mf", then "Copy(2) a.3mf", ...</summary>
    internal static string ProjectFileTitle(string path)
    {
        var name = Path.GetFileName(path);
        return ProjectCopies.Number(path) switch
        {
            null => name,
            2 => string.Format(System.Globalization.CultureInfo.CurrentCulture, LocalText.Get("Copy {0}"), name),
            var n => string.Format(System.Globalization.CultureInfo.CurrentCulture, LocalText.Get("Copy({0}) {1}"), n - 1, name),
        };
    }
    internal string? WorkspaceProjectPath => editor.Document.SaveState.CurrentLocation ?? editor.Document.Snapshot().ProjectPath;
    /// <summary>The title bar's path text: the file (a project or an imported model), "Copy (from a.3mf), unsaved" for a copy
    /// (never its temporary path), "Unsaved project" without a file.</summary>
    internal string WorkspaceHeaderPath
    {
        get
        {
            if (CalibrationProjectTitle is not null || WorkspaceProjectPath is not { } path) return LocalText.Get("Unsaved project");
            if (!ProjectCopies.IsCopy(path)) return InstalledFile(path) ? Path.GetFileName(path) : path;
            return managedManager?.CopySource(editor.SessionId) is { } source
                ? string.Format(System.Globalization.CultureInfo.CurrentCulture, LocalText.Get("Copy (from {0}), unsaved"), source)
                : LocalText.Get("Copy, unsaved");
        }
    }
    /// <summary>A file shipped with the program (a handy model): its install path says nothing to the user (on the Mac it is deep inside
    /// the app bundle, owner 12-15), so the title bar shows its name only.</summary>
    internal static bool InstalledFile(string path)
    {
        try
        {
            var root = Path.GetFullPath(AppContext.BaseDirectory);
            // macOS: the bundle (Contents/MacOS/ is the base directory)
            if (OperatingSystem.IsMacOS() && Path.GetFullPath(Path.Combine(root, "..", "..")) is { } bundle && bundle.EndsWith(".app", StringComparison.OrdinalIgnoreCase)) root = bundle;
            root = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
            return Path.GetFullPath(path).StartsWith(root, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }
    internal Task ShowWorkspacePreferencesAsync() => ShowPreferences();
    internal Task ShowWorkspaceHelpAsync() => ShowAbout();
    internal bool WorkspaceHasRunningTask => busy || editor.IsSlicing || FullSaveOperation is { IsCompleted: false }
        || InputOperation is { IsCompleted: false } || DeviceCommandTask is { IsCompleted: false }
        || ParameterOperation is { IsCompleted: false } || FilamentListOperation is { IsCompleted: false }
        || HeadOperation is { IsCompleted: false } || ArrangeOperation is { IsCompleted: false }
        || ModelEditOperation is { IsCompleted: false } || PaintOperation is { IsCompleted: false }
        || FilamentSyncOperation is { IsCompleted: false } || PreparePlateOperation is { IsCompleted: false }
        || PlateOperation is { IsCompleted: false } || HistoryOperation is { IsCompleted: false }
        || UserPresetOperation is { IsCompleted: false } || ObjectFilamentOperation is { IsCompleted: false }
        || WorkerRestartOperation is { IsCompleted: false }
        || HasProjectUploads || PrintDialog is not null || PrintSendTask is { IsCompleted: false };
    /// <summary>The thin bar on the project tab: every running task, except a slice in the shown project, whose only progress
    /// indicator is the slicing card over the scene; a project slicing in the background keeps the bar, its card is not visible.
    /// Closing and navigation still read <see cref="WorkspaceHasRunningTask"/>.</summary>
    internal bool WorkspaceShowsTaskProgress => WorkspaceHasRunningTask && !(IsPresentationActive && (sliceRunning || editor.IsSlicing));
    internal string? WorkspaceTaskStatus => workspaceTaskStatus;
    internal double WorkspaceTaskProgress => workspaceTaskProgress;
    private bool workspaceFailureSettled;
    /// <summary>Whether the tab shows the red "!": the last task failed, until the next task starts. Finished and cancelled tasks
    /// leave no mark; the only other mark is the unsaved dot, <see cref="WorkspaceDirty"/>.</summary>
    internal bool WorkspaceShowsTaskFailure
    {
        get
        {
            ObserveTaskFailure();
            return WorkspaceTaskFailed && !WorkspaceHasRunningTask && !string.IsNullOrWhiteSpace(workspaceTaskStatus);
        }
    }
    /// <summary>Tasks that write no status (a save, an upload, ...) do not reset <see cref="WorkspaceTaskFailed"/>: a failure seen
    /// while idle is cleared once a task is seen running; a failure written while its own task still runs stays.</summary>
    private void ObserveTaskFailure()
    {
        if (!WorkspaceHasRunningTask) { workspaceFailureSettled = workspaceTaskFailed; return; }
        if (workspaceFailureSettled) WorkspaceTaskFailed = false;
    }

    internal Control AttachWorkspaceHost(Window host)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (presentationOwner is not null && !ReferenceEquals(presentationOwner, host))
            throw new InvalidOperationException("A workspace already belongs to another presentation host.");
        presentationOwner = host;
        if (!workspaceAttached)
        {
            host.Opened += OnPresentationHostOpened;
            host.Closed += OnPresentationHostClosed;
            Content = null;
            if (workspaceNavigation?.Parent is Panel parent) parent.Children.Remove(workspaceNavigation);
            if (workspaceTopbar is not null) workspaceRoot.Children.Remove(workspaceTopbar);
            if (workspaceProjectStrip is not null) workspaceRoot.Children.Remove(workspaceProjectStrip);
            workspaceRoot.RowDefinitions[1].Height = new GridLength(0);
            workspaceRoot.RowDefinitions[0].Height = new GridLength(ShellStyles.NavigationRowHeight);
            if (workspaceNavigation is not null) AddAt(workspaceRoot, workspaceNavigation);
            workspaceAttached = true;
        }
        return workspaceRoot;
    }

    private void OnPresentationHostOpened(object? sender, EventArgs e) => StartPresentationTestHooks();
    private void OnPresentationHostClosed(object? sender, EventArgs e)
    {
        if (sender is not Window host) return;
        host.Opened -= OnPresentationHostOpened;
        host.Closed -= OnPresentationHostClosed;
    }

    internal Control TakeWorkspaceTools()
    {
        var tools = projectStripTools ?? new StackPanel();
        if (tools.Parent is Panel parent) parent.Children.Remove(tools);
        return tools;
    }
    internal void SetWorkspaceTabActions(Func<string, CancellationToken, IProgress<ProjectOpenProgress>?, Task<KernelResult<string?>>> open, Func<Task<KernelResult>> create)
    { openWorkspaceTab = open; newWorkspaceTab = create; }
    /// <summary>The calibration tab's way to the other sessions: a new session for a piece (shown or closed by the wizard) and
    /// every open session (refreshed after a preset write).</summary>
    internal void SetCalibrationSessionActions(Func<Task<KernelResult<(EditorSession Editor, Func<bool, Task<KernelResult>> Finish)>>> create, Func<IReadOnlyList<EditorSession>> open)
    { calibrationSessionCreator = create; calibrationOpenEditors = open; }
    private Func<Task<KernelResult<(EditorSession Editor, Func<bool, Task<KernelResult>> Finish)>>>? calibrationSessionCreator;
    private Func<IReadOnlyList<EditorSession>>? calibrationOpenEditors;

    internal async Task<KernelResult> SuspendPresentationAsync(CancellationToken ct = default)
    {
        presentationActive = false; presentationGeneration++;
        CloseFilamentSettingsWindow();
        editor.SetWorkerBackground(true);
        if (workspaceForeground.Task.IsCompleted) workspaceForeground = new(TaskCreationOptions.RunContinuationsAsynchronously);
        presentationLoads.Cancel();
        sceneValidationTimer?.Stop(); sceneValidationCancel?.Cancel(); StopReadonlyPlateScopeObservation();
        if (tcoResultsView is not null) tcoResultsView.PresentationActive = false;
        workspaceTcoRefreshNeeded |= TcoRefreshOperation is { IsCompleted: false };
        tcoPresentationLifetime?.Cancel();
        StopSidebarEdgeScroll(); SideMenu?.Close(); arrangePopup?.Close();
        CloseOtherModelTools(); SuspendHomePage();
        if (NotificationStack is not null) NotificationStack.PresentationActive = false;
        StopCamera();
        RefreshSharedDevicePresentation();
        if (webGpuLayer is not null) await webGpuLayer.SuspendPresentationAsync();
        var released = await viewport.SuspendPresentationAsync(ct);
        NotifyWorkspaceState();
        return released;
    }
    internal KernelResult ResumePresentation()
    {
        var result = viewport.ResumePresentation();
        if (!result.IsSuccess) return result;
        webGpuLayer?.ResumePresentation();
        presentationLoads.Dispose(); presentationLoads = new();
        presentationActive = true; presentationGeneration++;
        editor.SetWorkerBackground(false);
        RefreshSidebarWidthPreference();
        if (NotificationStack is not null) NotificationStack.PresentationActive = true;
        if (tcoResultsView is not null) tcoResultsView.PresentationActive = true;
        workspaceForeground.TrySetResult();
        RefreshSharedDevicePresentation(); sceneValidationTimer?.Start();
        tcoPresentationLifetime?.Dispose(); tcoPresentationLifetime = new();
        // Another tab may have taken this tab's file over while it was in the background.
        RefreshProjectTitle();
        ResumeHomePage();
        return result;
    }

    internal async Task ActivateWorkspaceAsync()
    {
        if (!IsPresentationActive) return;
        var generation = presentationGeneration;
        var firstActivation = !workspaceInitialized;
        if (!workspaceInitialized)
        {
            workspaceInitialized = true;
            // Revision zero has no printer config yet: no scratch native validation in front of the preset catalog/selection.
            sceneValidationTimer?.Stop();
            KernelResult selected;
            try { selected = await SelectRecommendedPrinterAsync(); }
            finally { if (IsPresentationActive) sceneValidationTimer?.Start(); }
            if (!selected.IsSuccess) workspaceTaskStatus = selected.ErrorCode + ": " + selected.Message;
            if (!IsPresentationActive || generation != presentationGeneration) return;
            // Borrowed workspaces never raise Opened: the first workspace of a start without a file opens on Home.
            ShowHomeAtStartOnce();
        }
        if (workspaceSceneDirty)
        {
            workspaceSceneDirty = false; workspaceTcoRefreshNeeded = false; RefreshScene();
        }
        else if (workspaceTcoRefreshNeeded) { workspaceTcoRefreshNeeded = false; QueueTcoContextRefresh(); }
        if (pendingTowerPresentation is { } tower) { pendingTowerPresentation = null; tower(); }
        UpdateTcoResultsCard();
        if (workspaceLanguageDirty) { workspaceLanguageDirty = false; OnLanguageChanged(); }
        if (workspaceSelectionDirty) { workspaceSelectionDirty = false; ApplySelection(); }
        UpdateAvailability(); RefreshSharedDevicePresentation();
        FitNotebookLabels();
        if (pendingWorkspaceRecovery is { } recovery) { pendingWorkspaceRecovery = null; ApplyWorkerRecovery(recovery); }
        ApplyReadonlyPlateScopeVisibility();
        if (latestWorkspaceProgress is { } latest) ApplyWorkspaceProgress(latest);
        if (cameraRequested && IsDevicePageShown) UpdateCamera();
        // Borrowed workspaces do not run MainWindow.OnOpened: their first frame gets the same plate framing; later camera changes stay.
        if (firstActivation && !IsPreviewMode) viewport.FitPlate();
        if ((pendingWorkspacePreview || IsPreviewMode) && editor.CurrentPreview is not null)
        {
            var result = await LoadCurrentPreviewAsync();
            if (IsPresentationActive && presentationGeneration == generation && result.IsSuccess)
            { pendingWorkspacePreview = false; SelectMode(true); }
        }
        if (workspaceTaskStatus is { } message) status.Text = LocalText.Get(message);
        NotifyWorkspaceState();
        StartPresentationTestHooks();
    }

    private void NotifyWorkspaceState()
    {
        if (Dispatcher.UIThread.CheckAccess()) ObserveTaskFailure();
        if (Interlocked.Exchange(ref workspaceStatePosted, 1) != 0) return;
        Dispatcher.UIThread.Post(() => { Interlocked.Exchange(ref workspaceStatePosted, 0); WorkspaceStateChanged?.Invoke(); });
    }

    private async Task WaitForWorkspaceForegroundAsync()
    {
        while (!IsPresentationActive)
        {
            workspaceClosed.Token.ThrowIfCancellationRequested();
            workspaceTaskStatus = "This project needs your attention."; NotifyWorkspaceState();
            await workspaceForeground.Task.WaitAsync(workspaceClosed.Token);
        }
    }
    // Inside a command-line call the dialog is answered from the command (or the flow is cancelled), never shown.
    private async Task ShowWorkspaceDialogAsync(Window dialog)
    {
        if (Cli.CliCall.Current is { } call) { call.Answer(dialog); return; }
        DialogChrome.Apply(dialog);
        if (!workspacePreparingClose) await WaitForWorkspaceForegroundAsync(); await dialog.ShowDialog(DialogOwner);
    }
    private static readonly System.Reflection.FieldInfo? DialogResultField =
        typeof(Window).GetField("_dialogResult", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
    private async Task<T> ShowWorkspaceDialogAsync<T>(Window dialog)
    {
        if (Cli.CliCall.Current is { } call) { call.Answer(dialog); return DialogResultField?.GetValue(dialog) is T answered ? answered : default!; }
        DialogChrome.Apply(dialog);
        if (!workspacePreparingClose) await WaitForWorkspaceForegroundAsync(); return await dialog.ShowDialog<T>(DialogOwner);
    }
    private async Task ShowWorkspaceModelessAsync(Window dialog)
    {
        try { await WaitForWorkspaceForegroundAsync(); DialogChrome.Apply(dialog, modeless: true); dialog.Show(DialogOwner); }
        catch (OperationCanceledException) { dialog.Close(); }
    }

    private void ReceiveWorkspaceProgress(WorkerResponse response)
    {
        if (closing || !editor.IsSlicing || response.RequestId != editor.ActiveSliceId) return;
        Volatile.Write(ref latestWorkspaceProgress, response);
        if (Interlocked.Exchange(ref workspaceProgressPosted, 1) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref workspaceProgressPosted, 0);
            if (Volatile.Read(ref latestWorkspaceProgress) is not { } latest || closing) return;
            if (!editor.IsSlicing || latest.RequestId != editor.ActiveSliceId) return;
            if (latest.Data is { } data && data.TryGetProperty("percent", out var percent) && percent.TryGetDouble(out var value))
                workspaceTaskProgress = Math.Clamp(value, 0, 100);
            workspaceTaskStatus = latest.Message;
            if (IsPresentationActive) ApplyWorkspaceProgress(latest);
            NotifyWorkspaceState();
        });
    }
    private void ApplyWorkspaceProgress(WorkerResponse response)
    {
        if (!IsPresentationActive || !editor.IsSlicing || response.RequestId != editor.ActiveSliceId) return;
        status.Text = SliceProgressText(response.Message);
        lastProgressAt = progressClock.Elapsed; lastProgressMessage = response.Message;
        firstProgressAt ??= lastProgressAt;
        double? percentValue = null;
        if (response.Data is { } data && data.TryGetProperty("percent", out var percent) && percent.TryGetDouble(out var value))
        { progress.Value = Math.Clamp(value, 0, 100); percentValue = value; NotePlateSlicePercent(Math.Clamp(value, 0, 100)); }
        NoteSlicingProgress(response.Message, percentValue);
    }
    private void NoteBackgroundSlice(KernelResult result)
    {
        WorkspaceTaskFailed = !result.IsSuccess && result.ErrorCode != ErrorCode.Cancelled;
        workspaceSceneDirty = true; pendingWorkspacePreview = result.IsSuccess;
        workspaceTaskProgress = result.IsSuccess ? 100 : 0;
        workspaceTaskStatus = result.IsSuccess ? "Slicing complete" : result.ErrorCode == ErrorCode.Cancelled ? "Cancel"
            : result.ErrorCode + ": " + result.Message;
        NotifyWorkspaceState();
    }
    internal async Task<KernelResult> PrepareWorkspaceCloseAsync()
    {
        // The host owns the close gate, so a background project cannot be activated while its save/recovery dialog is open.
        var wasPreparing = workspacePreparingClose; workspacePreparingClose = true;
        try { return await PrepareWorkspaceCloseCoreAsync(); }
        finally { workspacePreparingClose = wasPreparing; }
    }
    private async Task<KernelResult> PrepareWorkspaceCloseCoreAsync()
    {
        if (closing) return new(ErrorCode.Cancelled);
        // Closing the project (its tab, or the application) closes the text tool and waits for its generation first; a failure, or
        // kept changes the user does not drop, stop the close.
        if (!await SettleDecalAndConfirmAsync()) return new(ErrorCode.Cancelled);
        var edits = await PrepareWorkspaceNavigationAsync();
        if (!edits.IsSuccess) return edits;
        if (WorkspaceHasRunningTask)
        {
            return new(ErrorCode.Busy, LocalText.Get("A task is running. Close this project after it finishes."));
        }
        if (HasUnsavedProject() && workspaceCloseApproval != editor.Document.Revision)
        {
            var choice = await (CloseUnsavedChangesPrompt
                ?? (HostUnsavedCloseChoice is { } host ? () => host(this) : () => AskUnsavedChangesAsync(LocalText.Get("Close") + " · " + WorkspaceTabTitle)))();
            if (choice == UnsavedChangesChoice.Cancel) return new(ErrorCode.Cancelled);
            if (choice == UnsavedChangesChoice.Save && await SaveBeforeDiscardAsync() is { IsSuccess: false } failure) return failure;
        }
        if (WorkspaceHasRunningTask) return new(ErrorCode.Busy);
        workspaceCloseApproval = editor.Document.Revision;
        return new(ErrorCode.Success);
    }
    internal void CancelWorkspaceCloseApproval() => workspaceCloseApproval = null;
    internal async Task<KernelResult> CloseWorkspaceAsync()
    {
        if (!closing)
        {
            if (WorkspaceHasRunningTask || workspaceCloseApproval != editor.Document.Revision) return new(ErrorCode.Busy);
            unsavedCloseConfirmed = uploadCloseConfirmed = true;
            BeginWorkspaceCleanup();
        }
        if (CloseOperation is { } close) await close;
        return new(ErrorCode.Success);
    }
    internal async Task ForceCloseWorkspaceAsync()
    {
        if (!closing) BeginWorkspaceCleanup();
        if (CloseOperation is { } close) await close;
    }
    private void BeginWorkspaceCleanup()
    {
        closing = true; presentationActive = false; NotifyWorkspaceState();
        ClosePluginViewportBar(); homeShare?.Leave(this);
        CloseFilamentSettingsWindow();
        if (presentationOwner is { } host)
        {
            host.Opened -= OnPresentationHostOpened;
            host.Closed -= OnPresentationHostClosed;
        }
        workspaceClosed.Cancel();
        plateToolbarPictures?.Dispose();
        CloseOtherModelTools(); StopSnapmakerAccount();
        presentationLoads.Cancel();
        StopSidebarEdgeScroll(); RefreshSharedDevicePresentation(); StopCamera();
        viewport.ToolpathPresenter = null; webGpuLayer?.Dispose(); editor.ProjectImportChoiceProvider = null; editor.CustomizedPresetsNotice = null;
        StopReadonlyPlateScopePresentation(); DisposeTcoPanel(); DisposeTcoSwitchesPanel(); CloseImportReportPrompt();
        editor.Progress -= OnProgress; editor.ArrangeProgress -= OnArrangeProgress; editor.DecalProgress -= OnDecalProgress;
        DetachWorkerRecovery(); DetachLivePrint(); StopSceneValidation(); LocalText.Current.Changed -= OnLanguageChanged; ImageViewerOverlay.OpenChanged -= CoverForImageViewer;
        DebugSettings.EnabledChanged -= OnDebugModeChanged; DetachViewPreferences();
        CloseOperation = CloseOwnedSessionAsync();
    }
}
