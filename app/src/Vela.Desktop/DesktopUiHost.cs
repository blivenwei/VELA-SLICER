using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Threading;
using Vela.Application;
using Vela.Contracts;
using Vela.Rendering;
namespace Vela.Desktop;

/// <summary>Owns the primary runtime and managed windows. The UI loop stays alive until owned exit cleanup completes.</summary>
internal sealed class DesktopUiHost : IAsyncDisposable
{
    internal const string NoActivateVariable=CliProtocol.NoActivateVariable;
    private static int noActivateLogged;
    private sealed class Entry(MainWindow window, Control root, Control tools){public MainWindow Window {get;}=window;public Control Root {get;}=root;public Control Tools {get;}=tools;}
    private readonly UiHostRuntime runtime;
    private readonly Func<ProjectSessionManager,ProjectSession,MainWindow> createWindow;
    private readonly MainWindow.HomePageShare homeShare=new();
    private readonly PreviewActivationCoordinator previews=new();
    private readonly Dictionary<Guid,Entry> windows=[];
    private readonly HashSet<Guid> scheduledActivations=[];
    private readonly HashSet<Task> background=[];
    private readonly SemaphoreSlim presentationGate=new(1,1);
    private readonly CancellationTokenSource lifetime=new();
    private Task? disposal;
    private bool started,stopping;
    private ProjectTabWindow? hostWindow;
    private bool closingTabs;
    private readonly HashSet<Guid> cancellingOpens=[];
    internal Window? HostWindow => hostWindow;
    internal MainWindow? ActiveWorkspace => lastPresented is { } id && windows.TryGetValue(id,out var entry) ? entry.Window : null;
    private Guid? lastPresented;
    internal IReadOnlyList<MainWindow> Windows=>Array.AsReadOnly(windows.Values.Select(x=>x.Window).ToArray());
    /// <summary>The controls a workspace shows (its page and its tab tools live in the tab window, not in the MainWindow).</summary>
    internal IReadOnlyList<Control> CliRoots(MainWindow window)=>windows.Values.FirstOrDefault(x=>x.Window==window) is { } entry?[entry.Root,entry.Tools]:[];
    internal Guid? ActiveSessionId=>previews.ActiveViewportId;
    internal Task ShutdownCompletion=>disposal??Task.CompletedTask;
    internal event Action? LastWindowClosed;
    internal DesktopUiHost(UiHostRuntime runtime,Func<ProjectSessionManager,ProjectSession,MainWindow>? createWindow=null)
    {
        ArgumentNullException.ThrowIfNull(runtime);this.runtime=runtime;
        this.createWindow=createWindow??((manager,session)=>new MainWindow(manager,session));
    }

    internal async Task<KernelResult> StartAsync(UiHostLaunchInput input,CancellationToken ct=default)
    {
        if(!Dispatcher.UIThread.CheckAccess())return new(ErrorCode.InvalidArgument,"Startup requires the UI dispatcher.");
        if(ct.IsCancellationRequested||stopping)return new(ErrorCode.Cancelled);
        if(input is null)return new(ErrorCode.InvalidArgument);
        if(input.Paths.Count>1)return new(ErrorCode.Unsupported,"Startup batches require complete model append support; no input was partially opened.");
        if(started)return new(ErrorCode.Busy);started=true;
        var bound=runtime.BindPresentationHandler(PresentAsync);if(!bound.IsSuccess)return bound;
        bound=runtime.BindLinkHandler(OpenLinkAsync);if(!bound.IsSuccess)return bound;
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(ct,lifetime.Token);
        // A start with a file goes straight to Prepare, as in the original, also when the file cannot be opened.
        if(input.Paths.Count!=0)MainWindow.HomeShownAtStart=true;
        try
        {
            var opened=input.Paths.Count==0?await runtime.CreateEmptySessionAsync(linked.Token)
                :await Task.Run(()=>runtime.PresentationManager.OpenProjectAsync(input.Paths[0],linked.Token,input.Origin));
            // A startup file that cannot be opened (e.g. the Worker exits while reading it) does not cost the start:
            // the window opens empty with its own Worker and shows the failure; the user can open another file.
            KernelResult? inputFailure=null;
            if((!opened.IsSuccess||opened.Value is null)&&input.Paths.Count==1&&opened.ErrorCode!=ErrorCode.Cancelled&&!linked.IsCancellationRequested)
            {
                inputFailure=new(opened.ErrorCode,opened.Message);
                System.Diagnostics.Trace.TraceWarning("startup input failed, opening an empty window: "+opened.ErrorCode+" "+opened.Message);
                opened=await runtime.CreateEmptySessionAsync(linked.Token);
            }
            if(!opened.IsSuccess||opened.Value is null)return new(opened.ErrorCode,opened.Message);
            linked.Token.ThrowIfCancellationRequested();
            var shown=await PresentOnUiAsync(opened.Value,linked.Token);
            if(!shown.IsSuccess)return shown;
            if(inputFailure is not null&&windows.TryGetValue(opened.Value.SessionId,out var entry))entry.Window.ReportStartupInputFailure(input.Paths[0],inputFailure);
            linked.Token.ThrowIfCancellationRequested();
            var ready=runtime.SetReady();
            // A cold start from a link: the empty window is up; the link goes the same way as a forwarded one.
            if(ready.IsSuccess&&input.Link is { } link)Track(async()=>{var opened=await OpenLinkAsync(link,lifetime.Token);if(!opened.IsSuccess&&opened.ErrorCode!=ErrorCode.Cancelled)Trace.TraceWarning("startup link: "+opened.ErrorCode+" "+opened.Message);});
            return ready;
        }
        catch(OperationCanceledException){return new(ErrorCode.Cancelled);}
        catch(Exception ex){return new(ErrorCode.InternalError,ex.Message);}
    }
    /// <summary>Hands a slicer link to the workspace in front, on the UI thread.</summary>
    private Task<KernelResult> OpenLinkAsync(string link,CancellationToken ct)
    {
        async Task<KernelResult> OnUi()
        {
            if(stopping||ct.IsCancellationRequested)return new(ErrorCode.Cancelled);
            if(ActiveWorkspace is not { } workspace)return new(ErrorCode.Busy,"No workspace is shown.");
            return await workspace.OpenSlicerLinkAsync(link,ct);
        }
        if(Dispatcher.UIThread.CheckAccess())return OnUi();
        var completion=new TaskCompletionSource<KernelResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(async()=>
        {
            try{completion.TrySetResult(await OnUi());}
            catch(Exception ex){completion.TrySetResult(new(ErrorCode.InternalError,ex.Message));}
        });
        return completion.Task;
    }
    private Task<KernelResult> PresentAsync(ProjectSession session,CancellationToken ct)
    {
        if(Dispatcher.UIThread.CheckAccess())return PresentOnUiAsync(session,ct);
        var completion=new TaskCompletionSource<KernelResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(async()=>
        {
            try{completion.TrySetResult(await PresentOnUiAsync(session,ct));}
            catch(Exception ex){completion.TrySetResult(new(ErrorCode.InternalError,ex.Message));}
        });
        return completion.Task;
    }
    private async Task<KernelResult> PresentOnUiAsync(ProjectSession session,CancellationToken ct,bool requestForeground=true,bool onlyIfNoActive=false)
    {
        var result=await PresentOrRestoreOnUiAsync(session,ct,requestForeground,onlyIfNoActive);
        // A session that was never given a tab and could not be shown now (for example a window of the program window was open:
        // the AI assistant's chat) has no way back to the user: nothing can show, save or close it, and the app close would wait
        // for its tab for ever (owner 12-14). It is closed here; a session that got its tab keeps it, as before.
        if(!result.IsSuccess&&!stopping&&Dispatcher.UIThread.CheckAccess()&&!windows.ContainsKey(session.SessionId)
            &&runtime.Sessions.Any(x=>x.SessionId==session.SessionId))
        {
            var dropped=await runtime.PresentationManager.CloseAsync(session.SessionId);
            Vela.Application.Diagnostics.AppLog.Info("workspace-close","project not shown ("+result.ErrorCode+" "+result.Message+"), its session closed: "
                +session.SessionId+(dropped.IsSuccess?"":" ("+dropped.ErrorCode+" "+dropped.Message+")"));
        }
        return result;
    }
    private async Task<KernelResult> PresentOrRestoreOnUiAsync(ProjectSession session,CancellationToken ct,bool requestForeground,bool onlyIfNoActive)
    {
        if(!Dispatcher.UIThread.CheckAccess())return new(ErrorCode.InvalidArgument);
        if(stopping||ct.IsCancellationRequested)return new(ErrorCode.Cancelled);
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(ct,lifetime.Token);
        var entered=false;
        try
        {
            var switchClock=Stopwatch.StartNew();
            await presentationGate.WaitAsync(linked.Token);entered=true;
            var previous=lastPresented;
            KernelResult result;
            try{result=await PresentCoreOnUiAsync(session,linked.Token,requestForeground,onlyIfNoActive);}
            catch(OperationCanceledException){result=new(ErrorCode.Cancelled);}
            catch(Exception ex){result=new(ErrorCode.InternalError,ex.Message);}
            if(!result.IsSuccess&&!stopping)
            {
                var restored=await RestoreFailedPresentationAsync(session.SessionId,previous);
                if(!restored.IsSuccess)return new(result.ErrorCode,(result.Message??"Presentation failed.")+" Previous presentation recovery: "+restored.ErrorCode+" "+restored.Message);
            }
            // How long a tab switch kept the user waiting (from the request until the tab can be used).
            if(result.IsSuccess&&previous is not null&&previous!=session.SessionId&&switchClock.Elapsed>=TabSwitchLogThreshold)
                Vela.Application.Diagnostics.AppLog.Info("tab-switch",switchClock.ElapsedMilliseconds+" ms to "+(ActiveWorkspace?.WorkspaceTabTitle??"?"));
            return result;
        }
        catch(OperationCanceledException){return new(ErrorCode.Cancelled);}
        catch(Exception ex){return new(ErrorCode.InternalError,ex.Message);}
        finally{if(entered)presentationGate.Release();}
    }
    private static readonly TimeSpan TabSwitchLogThreshold=TimeSpan.FromMilliseconds(50);
    /// <summary>What the UI shows, for a stall record (UI thread).</summary>
    internal string DescribeForDiagnostics()
    {
        if(ActiveWorkspace is not { } tab)return "no tab";
        var task=tab.WorkspaceTaskStatus;
        return "tab "+tab.WorkspaceTabTitle+" ("+windows.Count+" open)"+(string.IsNullOrWhiteSpace(task)?"":", task "+task);
    }
    private ProjectTabWindow EnsureHost()
    {
        if(hostWindow is not null)return hostWindow;
        var host=new ProjectTabWindow();hostWindow=host;
        host.SelectRequested+=id=>Track(async()=>{if(runtime.Sessions.FirstOrDefault(x=>x.SessionId==id) is { } session)Report(await PresentOnUiAsync(session,lifetime.Token,false));});
        host.CreateRequested+=()=>Track(async()=>Report(await CreateProjectTabAsync()));
        host.CloseRequested+=id=>Track(async()=>Report(await CloseTabAsync(id),Windows.Where(w=>w.WorkspaceSessionId==id)),includeInExit:false);
        host.CloseAllRequested+=()=>Track(async()=>Report(await RequestCloseAsync(),Windows),includeInExit:false);
        host.SettingsRequested+=()=>Track(async()=>{if(ActiveWorkspace is { } active)await active.ShowWorkspacePreferencesAsync();});
        host.PluginsRequested+=()=>Track(async()=>{if(ActiveWorkspace is { } active)await active.ShowWorkspacePluginsAsync();});
        host.HelpRequested+=()=>Track(async()=>{if(ActiveWorkspace is { } active)await active.ShowWorkspaceHelpAsync();});
        return host;
    }
    /// <summary>The macOS app menu's About and Settings items (MacAppMenu): the same as the title bar's Help and Settings.</summary>
    internal void ShowAboutFromAppMenu()=>Track(async()=>{if(ActiveWorkspace is { } active)await active.ShowWorkspaceHelpAsync();});
    internal void ShowSettingsFromAppMenu()=>Track(async()=>{if(ActiveWorkspace is { } active)await active.ShowWorkspacePreferencesAsync();});
    private void RefreshTabs()
    {
        if(!Dispatcher.UIThread.CheckAccess()){Dispatcher.UIThread.Post(RefreshTabs);return;}
        if(!stopping)
        {
            hostWindow?.RefreshTabs(Windows,lastPresented);
            if(hostWindow is not null&&ActiveWorkspace is { } active)hostWindow.Title=ProductBrand.DisplayName+" · "+active.WorkspaceTabTitle;
        }
    }
    /// <summary>"Restart now" of the plugin manager was refused by the close: the message bar says so with the reason.</summary>
    internal void ReportRestartRefused(KernelResult result)
    {
        if(stopping||result.IsSuccess||result.ErrorCode==ErrorCode.Cancelled)return;
        hostWindow?.Report(RestartRefusedText(result));
    }
    internal static string RestartRefusedText(KernelResult result)=>
        string.Format(System.Globalization.CultureInfo.CurrentCulture,LocalText.Get("The app was not restarted (code {0})."),(int)result.ErrorCode)
        +" "+(result.Message is { Length: >0 } why?LocalText.Get(why):LocalText.Get("Close the other windows and let running tasks finish, then try again."));
    private void Report(KernelResult result,IEnumerable<MainWindow>? closeProjects=null)
    {
        if(result.IsSuccess||result.ErrorCode==ErrorCode.Cancelled||stopping)return;
        var text=result.Message??result.ErrorCode.ToString();
        if(result.ErrorCode==ErrorCode.Busy&&closeProjects is not null)hostWindow?.ReportCloseBlocked(text,closeProjects);
        else hostWindow?.Report(text);
    }
    /// <summary>Opens a project in a tab of its own session, off the UI thread. A cancel before the tab is shown drops the new
    /// session: every tab stays as it was. An untouched empty tab that asked for the open is replaced by the new tab (closed once its
    /// open command has ended). A file a tab already holds opens again as a copy tab.</summary>
    private async Task<KernelResult<string?>> OpenProjectTabAsync(string path,CancellationToken ct,IProgress<ProjectOpenProgress>? progress)
    {
        if(stopping||closingTabs)return new(ErrorCode.Busy,null);
        if(ActiveWorkspace is { } current)
        { var edits=await current.PrepareWorkspaceLeaveAsync();if(!edits.IsSuccess)return new(edits.ErrorCode,null,edits.Message); }
        // Decided from the open's result below (a new session, ordinary or copy), not from the path given here.
        var replaced=ActiveWorkspace is {WorkspaceCanReuseEmptyTab:true} empty?empty:null;
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(ct,lifetime.Token);
        var opened=await Task.Run(()=>runtime.PresentationManager.OpenProjectAsync(path,linked.Token,ProjectOpenOrigin.Menu,progress,copyWhenHeld:true));
        if(!opened.IsSuccess||opened.Value is not { } session)return new(opened.ErrorCode,null,opened.Message);
        var source=session.SourcePath;
        var isNew=!windows.ContainsKey(session.SessionId);
        if(ct.IsCancellationRequested)
        {
            if(isNew)await runtime.PresentationManager.CloseAsync(session.SessionId);
            return new(ErrorCode.Cancelled,null);
        }
        var shown=await PresentOnUiAsync(session,lifetime.Token);
        if(shown.IsSuccess&&isNew&&replaced is not null)
            Track(async()=>
            {
                await replaced.WhenOpensEndedAsync();
                for(var i=0;i<250&&replaced.WorkspaceHasRunningTask;i++)await Task.Delay(20);
                var id=replaced.WorkspaceSessionId;
                if(!stopping&&windows.ContainsKey(id)&&lastPresented!=id&&replaced.WorkspaceCanReuseEmptyTab&&!replaced.WorkspaceHasRunningTask)
                    await CloseTabAsync(id);
            },includeInExit:false);
        return new(shown.ErrorCode,shown.IsSuccess?source:null,shown.Message);
    }
    /// <summary>A new empty session for a calibration piece, not shown yet: the wizard sets it up from the tab that asked, then shows
    /// it (true) or closes it again (false).</summary>
    private async Task<KernelResult<(EditorSession Editor, Func<bool, Task<KernelResult>> Finish)>> CreateCalibrationSessionAsync()
    {
        if(stopping||closingTabs)return new(ErrorCode.Busy,default);
        var created=await runtime.CreateEmptySessionAsync(lifetime.Token);
        if(!created.IsSuccess||created.Value is not { } session)return new(created.ErrorCode,default,created.Message);
        async Task<KernelResult> Finish(bool show)
        {
            if(show)return await PresentOnUiAsync(session,lifetime.Token);
            return await runtime.PresentationManager.CloseAsync(session.SessionId);
        }
        return new(ErrorCode.Success,(session.Editor,Finish));
    }
    private async Task<KernelResult> CreateProjectTabAsync()
    {
        if(stopping||closingTabs)return new(ErrorCode.Busy);
        if(ActiveWorkspace is { } current)
        { var edits=await current.PrepareWorkspaceLeaveAsync();if(!edits.IsSuccess)return edits; }
        var created=await runtime.CreateEmptySessionAsync(lifetime.Token);
        return created.IsSuccess&&created.Value is { } session?await PresentOnUiAsync(session,lifetime.Token):new(created.ErrorCode,created.Message);
    }
    private async Task<KernelResult> PresentCoreOnUiAsync(ProjectSession session,CancellationToken ct,bool requestForeground,bool onlyIfNoActive)
    {
        if(stopping||closingTabs)return new(ErrorCode.Busy);
        ct.ThrowIfCancellationRequested();
        var host=EnsureHost();
        if(host.IsVisible&&!host.CanNavigate)return new(ErrorCode.Busy,"Close the current dialog before switching projects.");
        if(onlyIfNoActive&&previews.ActiveViewportId is not null)return new(ErrorCode.Success);
        if(lastPresented!=session.SessionId&&ActiveWorkspace is { } previous)
        { var edits=await previous.PrepareWorkspaceLeaveAsync();if(!edits.IsSuccess)return edits; }
        if(!runtime.PresentationManager.BorrowPresentationEditor(session).IsSuccess)return new(ErrorCode.Cancelled,"Session was closed before presentation.");
        if(!windows.TryGetValue(session.SessionId,out var entry))
        {
            var window=createWindow(runtime.PresentationManager,session);
            var suspended=await window.SuspendPresentationAsync(ct);
            if(!suspended.IsSuccess)return suspended;
            entry=new(window,window.AttachWorkspaceHost(host),window.TakeWorkspaceTools());
            var registeredEntry=entry;
            var registered=previews.Register(session.SessionId,window.SuspendPresentationAsync,()=>
            {
                host.Present(registeredEntry.Root,registeredEntry.Tools);
                return window.ResumePresentation();
            });
            if(!registered.IsSuccess)return registered;
            windows.Add(session.SessionId,entry);
            window.SetWorkspaceTabActions(OpenProjectTabAsync,CreateProjectTabAsync);
            window.ShareHomePage(homeShare);   // one Home page for all tabs: the online pages keep their state (owner 12-09)
            window.ActiveWorkspaceWindow=()=>ActiveWorkspace;   // a drop opened in a new tab adds its other files there
            window.SetCalibrationSessionActions(CreateCalibrationSessionAsync,()=>runtime.Sessions.Select(x=>x.Editor).ToArray());
            window.WorkspaceStateChanged+=RefreshTabs;
        }
        if(entry.Window.IsSessionClosing)return new(ErrorCode.Busy,"Project is closing.");
        // A large model's per-vertex work runs off the UI thread while the current tab is still shown.
        await entry.Window.PrepareWorkspacePresentationAsync();
        if(stopping||entry.Window.IsSessionClosing)return new(ErrorCode.Cancelled);
        using var handoff=CancellationTokenSource.CreateLinkedTokenSource(ct);handoff.CancelAfter(TimeSpan.FromSeconds(5));
        var activated=await previews.ActivateAsync(session.SessionId,handoff.Token);
        if(!activated.IsSuccess)return activated.ErrorCode==ErrorCode.Cancelled&&!ct.IsCancellationRequested
            ?new(ErrorCode.Busy,"Preview release is still pending."):activated;
        if(stopping||entry.Window.IsSessionClosing||!previews.CanPresent(session.SessionId))return new(ErrorCode.Cancelled);
        lastPresented=session.SessionId;host.Title=ProductBrand.DisplayName+" · "+entry.Window.WorkspaceTabTitle;
        RefreshTabs();host.Report(null);
        var selected=await runtime.PresentationManager.SelectAsync(session.SessionId);
        if(!selected.IsSuccess)return selected;
        // Keep first startup behind the existing splash until the authoritative printer config, sidebar
        // and bed are ready. Showing the shell first exposes a blank prepare workspace during preset I/O.
        var preparationClock=Stopwatch.StartNew();
        await entry.Window.ActivateWorkspaceAsync();
        if(stopping||entry.Window.IsSessionClosing||ct.IsCancellationRequested)return new(ErrorCode.Cancelled);
        Vela.Application.Diagnostics.AppLog.Info("startup","workspace presentation prepared in "+preparationClock.ElapsedMilliseconds+" ms; initial show "+!host.IsVisible);
        if(!host.IsVisible)
        {
            var quiet=Environment.GetEnvironmentVariable(NoActivateVariable)=="1";
            host.ShowActivated=!quiet;host.Show();
            if(quiet&&Interlocked.Exchange(ref noActivateLogged,1)==0)
                Vela.Application.Diagnostics.AppLog.Warning("test-hook","test hook active: "+NoActivateVariable+"=1 shows host without activation");
        }
        if(requestForeground&&Environment.GetEnvironmentVariable(NoActivateVariable)!="1")
        {if(host.WindowState==WindowState.Minimized)host.WindowState=WindowState.Normal;host.Activate();}
        return new(ErrorCode.Success);
    }
    private async Task<KernelResult> RestoreFailedPresentationAsync(Guid target,Guid? previous)
    {
        if(previous is not { } old||!windows.TryGetValue(old,out var entry))return new(ErrorCode.Success);
        if(previews.ActiveViewportId==old&&entry.Window.IsPresentationActive)return new(ErrorCode.Success);
        using var recovery=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);recovery.CancelAfter(TimeSpan.FromSeconds(5));
        var restored=await previews.ActivateAsync(old,recovery.Token);
        if(restored.IsSuccess)
        {
            lastPresented=old;RefreshTabs();await entry.Window.ActivateWorkspaceAsync();
            return await runtime.PresentationManager.SelectAsync(old);
        }
        return restored;
    }
    /// <summary>The window of the program window that keeps a click on a project tab from doing anything now, or null.</summary>
    internal Window? CliNavigationBlocker=>hostWindow?.NavigationBlocker;
    /// <summary>A click on a project tab, for slicer-cli: the same presentation with the same refusals (the picture viewer covers
    /// the tabs, so it refuses too); the result is handed back instead of shown in the message bar. Like the click it never asks
    /// for the foreground.</summary>
    internal async Task<KernelResult> CliSelectTabAsync(Guid id)
    {
        var host=hostWindow;
        if(stopping||closingTabs||host is null||host.IsTransitionBusy)return new(ErrorCode.Busy,"A project tab is closing.");
        if(!host.CanNavigate||ImageViewerOverlay.On(host) is not null)return new(ErrorCode.Busy,"Close the current dialog before switching projects.");
        if(!windows.ContainsKey(id)||runtime.Sessions.FirstOrDefault(x=>x.SessionId==id) is not { } session)return new(ErrorCode.Cancelled,"Session is not open.");
        return await PresentOnUiAsync(session,lifetime.Token,false);
    }
    internal Task<KernelResult> CliCloseTabAsync(Guid id)=>CloseTabAsync(id);
    private async Task<KernelResult> CloseTabAsync(Guid id)
    {
        var host=hostWindow;
        if(stopping||closingTabs||host is null||!host.CanNavigate)return new(ErrorCode.Busy);
        // Closing a tab while it opens a file cancels the open. Done before the presentation gate: the open may be about to show its new tab.
        if(windows.TryGetValue(id,out var opening)&&opening.Window.HasRunningOpen)
        {
            if(cancellingOpens.Contains(id))return new(ErrorCode.Cancelled);
            cancellingOpens.Add(id);
            try{await opening.Window.CancelRunningOpensAsync();}
            finally{cancellingOpens.Remove(id);}
            if(stopping||closingTabs||!host.CanNavigate)return new(ErrorCode.Busy);
        }
        var closeClock=Stopwatch.StartNew();
        Vela.Application.Diagnostics.AppLog.Info("workspace-close","tab close requested: "+id);
        closingTabs=true;
        var orderedIds=windows.Keys.ToList();var closingIndex=orderedIds.IndexOf(id);
        var neighbor=orderedIds.Skip(closingIndex+1).Concat(orderedIds.Take(Math.Max(0,closingIndex)).Reverse()).FirstOrDefault();
        await presentationGate.WaitAsync(lifetime.Token);
        hostWindow?.SetTransitionBusy(true);
        try
        {
            if(!windows.TryGetValue(id,out var entry))return new(ErrorCode.InvalidArgument);
            var prepared=await entry.Window.PrepareWorkspaceCloseAsync();
            if(!prepared.IsSuccess){entry.Window.CancelWorkspaceCloseApproval();return prepared;}
            var fenced=runtime.PresentationManager.TryBeginCloseBatch(new Dictionary<Guid,long> { [id]=entry.Window.WorkspaceApprovedRevision });
            if(!fenced.IsSuccess){entry.Window.CancelWorkspaceCloseApproval();return new(fenced.ErrorCode,fenced.Message);}
            using var closeAdmission=fenced.Value;
            var released=await previews.CloseAsync(id,lifetime.Token);
            if(!released.IsSuccess){entry.Window.CancelWorkspaceCloseApproval();return released;}
            if(lastPresented==id){host.DetachWorkspace();lastPresented=null;}
            // Preview release must finish while the viewport is still attached and visible.
            // Once the final tab is approved and released, worker cleanup need not keep the host on screen.
            var hideHost=windows.Count==1;
            if(hideHost)host.Hide();
            Vela.Application.Diagnostics.AppLog.Info("workspace-close","tab presentation released after "+closeClock.ElapsedMilliseconds+" ms; final tab: "+hideHost);
            var closed=await entry.Window.CloseWorkspaceAsync();
            if(!closed.IsSuccess)
            {
                entry.Window.CancelWorkspaceCloseApproval();
                var restored=previews.Register(id,entry.Window.SuspendPresentationAsync,()=>
                {host.Present(entry.Root,entry.Tools);return entry.Window.ResumePresentation();});
                if(restored.IsSuccess)
                {
                    if(hideHost&&!host.IsVisible)host.Show();
                    restored=await previews.ActivateAsync(id,lifetime.Token);
                    if(restored.IsSuccess){lastPresented=id;await entry.Window.ActivateWorkspaceAsync();RefreshTabs();}
                }
                if(hideHost&&!host.IsVisible)host.Show();
                return closed;
            }
            entry.Window.WorkspaceStateChanged-=RefreshTabs;windows.Remove(id);RefreshTabs();
            Vela.Application.Diagnostics.AppLog.Info("workspace-close","tab cleanup finished after "+closeClock.ElapsedMilliseconds+" ms");
        }
        finally{hostWindow?.SetTransitionBusy(false);presentationGate.Release();closingTabs=false;}
        if(windows.Count==0)return await RequestCloseAsync();
        if(lastPresented is null&&runtime.Sessions.FirstOrDefault(x=>x.SessionId==neighbor&&windows.ContainsKey(x.SessionId)) is { } next)
            return await PresentOnUiAsync(next,lifetime.Token,false);
        return new(ErrorCode.Success);
    }
    internal async Task<KernelResult> RequestCloseAsync()
    {
        var result=await RequestCloseCoreAsync();
        // A refused close says why in the log: the message bar's notice can end at once (it is tied to a running task).
        if(!result.IsSuccess&&result.ErrorCode!=ErrorCode.Cancelled)
            Vela.Application.Diagnostics.AppLog.Warning("workspace-close","application close refused: "+result.ErrorCode+" "+result.Message);
        return result;
    }
    private async Task<KernelResult> RequestCloseCoreAsync()
    {
        if(stopping)return new(ErrorCode.Success);
        if(closingTabs||hostWindow is { CanNavigate:false })return new(ErrorCode.Busy);
        // Opens still running are cancelled first (as closing their tab does).
        foreach(var opening in windows.Values.Where(e=>e.Window.HasRunningOpen).ToArray())await opening.Window.CancelRunningOpensAsync();
        if(stopping)return new(ErrorCode.Success);
        if(closingTabs||hostWindow is { CanNavigate:false })return new(ErrorCode.Busy);
        var closeClock=Stopwatch.StartNew();
        Vela.Application.Diagnostics.AppLog.Info("workspace-close","application close requested");
        closingTabs=true;
        await presentationGate.WaitAsync(lifetime.Token);
        hostWindow?.SetTransitionBusy(true);
        var approved=new List<MainWindow>();
        var releasedIds=new List<Guid>();
        try
        {
            foreach(var entry in windows.Values)
            {
                var prepared=await entry.Window.PrepareWorkspaceCloseAsync();
                if(!prepared.IsSuccess)
                {
                    entry.Window.CancelWorkspaceCloseApproval();
                    foreach(var previous in approved)previous.CancelWorkspaceCloseApproval();
                    return prepared;
                }
                approved.Add(entry.Window);
            }
            if(approved.Any(w=>w.WorkspaceHasRunningTask)||runtime.Sessions.Any(session=>!windows.ContainsKey(session.SessionId)))
            {
                foreach(var previous in approved)previous.CancelWorkspaceCloseApproval();
                return new(ErrorCode.Busy,"A project task or open operation started while closing. No project was closed.");
            }
            var fenced=runtime.PresentationManager.TryBeginCloseBatch(approved.ToDictionary(w=>w.WorkspaceSessionId,w=>w.WorkspaceApprovedRevision));
            if(!fenced.IsSuccess)
            {
                foreach(var previous in approved)previous.CancelWorkspaceCloseApproval();
                return new(fenced.ErrorCode,fenced.Message);
            }
            using var closeAdmission=fenced.Value;
            foreach(var window in approved.OrderBy(w=>w.WorkspaceSessionId==lastPresented ? 1 : 0))
            {
                var released=await previews.CloseAsync(window.WorkspaceSessionId,lifetime.Token);
                if(!released.IsSuccess)
                {
                    foreach(var previous in approved)previous.CancelWorkspaceCloseApproval();
                    await RestoreReleasedWorkspacesAsync(releasedIds);
                    return released;
                }
                releasedIds.Add(window.WorkspaceSessionId);
            }
            if(approved.Any(w=>w.WorkspaceHasRunningTask)||runtime.Sessions.Any(session=>!windows.ContainsKey(session.SessionId)))
            {
                foreach(var previous in approved)previous.CancelWorkspaceCloseApproval();
                await RestoreReleasedWorkspacesAsync(releasedIds);
                return new(ErrorCode.Busy,"A project task or open operation started while closing. No project was closed.");
            }
            hostWindow?.DetachWorkspace();
            // All save decisions and revision/task fences passed, and all GPU previews were released.
            // Hide only now: hiding earlier can prevent the render callback needed for GPU release.
            hostWindow?.Hide();
            Vela.Application.Diagnostics.AppLog.Info("workspace-close","application presentation released and hidden after "+closeClock.ElapsedMilliseconds+" ms");
            foreach(var window in approved)
            {
                var closed=await window.CloseWorkspaceAsync();
                if(!closed.IsSuccess)
                {
                    foreach(var remaining in windows.Values)
                    {
                        remaining.Window.CancelWorkspaceCloseApproval();
                        var retained=remaining;
                        previews.Register(retained.Window.WorkspaceSessionId,retained.Window.SuspendPresentationAsync,()=>
                        {hostWindow!.Present(retained.Root,retained.Tools);return retained.Window.ResumePresentation();});
                    }
                    // A restored preview can await rendering; make its host visible before resuming it.
                    if(hostWindow is { IsVisible:false } retainedHost)retainedHost.Show();
                    var restore=lastPresented is { } current&&windows.ContainsKey(current)?current:windows.Keys.FirstOrDefault();
                    if(restore!=Guid.Empty&&windows.TryGetValue(restore,out var restored))
                    {
                        var resumed=await previews.ActivateAsync(restore,lifetime.Token);
                        if(resumed.IsSuccess){lastPresented=restore;await restored.Window.ActivateWorkspaceAsync();}
                    }
                    RefreshTabs();return closed;
                }
                window.WorkspaceStateChanged-=RefreshTabs;
                windows.Remove(window.WorkspaceSessionId);
            }
            windows.Clear();lastPresented=null;
        }
        finally{hostWindow?.SetTransitionBusy(false);presentationGate.Release();closingTabs=false;}
        // Closing was approved and every workspace has closed. Cleanup failures remain observable through
        // ShutdownCompletion; they must not prevent the lifetime owner from receiving its terminal notification.
        try{await DisposeAsync();}
        catch(Exception ex){Trace.WriteLine(ErrorCode.InternalError+": host cleanup: "+ex);}
        Vela.Application.Diagnostics.AppLog.Info("workspace-close","application cleanup finished after "+closeClock.ElapsedMilliseconds+" ms");
        LastWindowClosed?.Invoke();
        return new(ErrorCode.Success);
    }
    private async Task RestoreReleasedWorkspacesAsync(IEnumerable<Guid> ids)
    {
        var host=hostWindow;
        if(host is null)return;
        foreach(var id in ids)
            if(windows.TryGetValue(id,out var entry))
            {
                var retained=entry;
                previews.Register(id,retained.Window.SuspendPresentationAsync,()=>
                {host.Present(retained.Root,retained.Tools);return retained.Window.ResumePresentation();});
            }
        var restore=lastPresented is { } current&&windows.ContainsKey(current)?current:windows.Keys.FirstOrDefault();
        if(restore!=Guid.Empty&&windows.TryGetValue(restore,out var active))
        {
            var resumed=await previews.ActivateAsync(restore,lifetime.Token);
            if(resumed.IsSuccess){lastPresented=restore;await active.Window.ActivateWorkspaceAsync();}
        }
        RefreshTabs();
    }
    private void Track(Func<Task> action,bool includeInExit=true)
    {
        var marker=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if(includeInExit)background.Add(marker.Task);
        _=Run();
        async Task Run()
        {
            try{await action();}
            catch(Exception ex){Trace.WriteLine(ErrorCode.InternalError+": presentation callback: "+ex);}
            finally{background.Remove(marker.Task);marker.TrySetResult();}
        }
    }
    public ValueTask DisposeAsync()
    {
        if(!Dispatcher.UIThread.CheckAccess())throw new InvalidOperationException("Desktop host cleanup requires the live UI dispatcher.");
        if(disposal is null)
        {
            var completion=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            disposal=completion.Task;stopping=true;lifetime.Cancel();
            _=DisposeCoreAsync(completion);
        }
        return new(disposal);
    }
    private async Task DisposeCoreAsync(TaskCompletionSource completion)
    {
        List<Exception> failures=[];
        // Forced cleanup is reserved for startup/framework failure or an already approved host close.
        var gpuCleanup=previews.BeginShutdown();
        var owned=Windows;
        foreach(var window in owned)
            try{await window.StopPresentationLoadsAsync();}catch(Exception ex){failures.Add(ex);}
        hostWindow?.DetachWorkspace();
        hostWindow?.CloseAfterCleanup();
        foreach(var window in owned)
        {
            window.WorkspaceStateChanged-=RefreshTabs;
            try{await window.ForceCloseWorkspaceAsync();}catch(Exception ex){failures.Add(ex);}
        }
        try{await runtime.DisposeAsync();}catch(Exception ex){failures.Add(ex);}
        try
        {
            var released=await gpuCleanup;
            if(!released.IsSuccess)failures.Add(new PreviewRenderException(released.ErrorCode,released.Message??"Preview release failed."));
            else await previews.DisposeAsync();
        }
        catch(Exception ex){failures.Add(ex);}
        try{await Task.WhenAll(background.ToArray());}catch(Exception ex){failures.Add(ex);}
        windows.Clear();lifetime.Dispose();
        if(failures.Count==0)completion.TrySetResult();else completion.TrySetException(new AggregateException(failures));
    }
}
