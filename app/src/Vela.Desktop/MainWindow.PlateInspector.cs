// Readonly plate presentation: no object editing, slicing, or validation authority.
using Avalonia.Controls;

using Avalonia.Threading;

using Vela.Application;

using Vela.Contracts;

using Vela.Desktop.PrepareParity;

namespace Vela.Desktop;



public sealed partial class MainWindow

{

    private ContentControl? readonlyPlateScopeHost;

    private IReadOnlyList<Control> readonlyGlobalProcessBody=[];

    private Button? readonlyGlobalModeButton,readonlyObjectsModeButton;

    private PlateSettingsInspectorView? readonlyPlateScopeView;

    private ProjectReadAuthority? readonlyPlateScopeAuthority;

    private ReadonlyPlateScopeBinding? readonlyPlateScopeBinding;

    private bool readonlyPlateObjectsMode;

    private DispatcherTimer? readonlyPlateRevisionTimer;

    private ReadonlyPlateScopeRevisionGuard? readonlyPlateRevisionGuard;

    internal KernelResult LastReadonlyPlateScopeResult{get;private set;}=new(ErrorCode.Unsupported);

    internal PlateSettingsInspectorView? ReadonlyPlateScopeView=>readonlyPlateScopeView;

    private sealed record ReadonlyPlateScopeBinding(Guid SessionId,long SceneRevision,Guid AuthorityId,

        ulong NativeRevision,long PublishedSceneRevision,ProjectPipelineIdentity InputIdentity,ulong ActivePlateEntityId);



    private Button CreateReadonlyPlateScopeButton(bool objects)

    {

        var button=TextButton(objects?"Objects":"Global",async()=>

        {

            var result=await SetReadonlyPlateObjectsModeAsync(objects);

            if(!result.IsSuccess&&!closing)ReportPresentationError(result);

        });

        if(objects)readonlyObjectsModeButton=button;else readonlyGlobalModeButton=button;

        button.Name = objects ? "ProcessScopeObjects" : "ProcessScopeGlobal";
        button.Classes.Add("process-segment");
        button.MinWidth = 0; button.MinHeight = 24; button.FontSize = 12; button.Padding = new Avalonia.Thickness(6, 1);
        button.CornerRadius = new Avalonia.CornerRadius(12);
        RefreshReadonlyPlateScopeAvailability();return button;

    }

    private void AttachReadonlyPlateScopeSurface(StackPanel processRoot,int bodyFrom=1)

    {

        Dispatcher.UIThread.VerifyAccess();

        if(readonlyPlateScopeHost is not null)readonlyPlateScopeHost.Content=null;

        readonlyGlobalProcessBody=processRoot.Children.Skip(bodyFrom).ToArray();

        readonlyPlateScopeHost=new ContentControl{IsVisible=false};processRoot.Children.Add(readonlyPlateScopeHost);

        RefreshReadonlyPlateScopeAvailability();

        if(readonlyPlateObjectsMode)

        {

            var refreshed=CaptureReadonlyPlateScope();

            if(!refreshed.IsSuccess){readonlyPlateObjectsMode=false;ClearReadonlyPlateScopeSnapshot();if(!closing)ReportPresentationError(refreshed);}

        }

        ApplyReadonlyPlateScopeVisibility();

    }

    private async Task<KernelResult> SetReadonlyPlateObjectsModeAsync(bool objects)

    {

        Dispatcher.UIThread.VerifyAccess();

        if(closing)return LastReadonlyPlateScopeResult=new(ErrorCode.Cancelled);

        if(busy && ParameterOperation is not { IsCompleted: false })return LastReadonlyPlateScopeResult=new(ErrorCode.Busy);
        var drafts = await PrepareWorkspaceNavigationAsync();
        if (!drafts.IsSuccess) return LastReadonlyPlateScopeResult = drafts;

        if(!objects)

        {

            readonlyPlateObjectsMode=false;ClearReadonlyPlateScopeSnapshot();ApplyReadonlyPlateScopeVisibility();

            return LastReadonlyPlateScopeResult=new(ErrorCode.Success);

        }

        var captured=CaptureReadonlyPlateScope();

        readonlyPlateObjectsMode=captured.IsSuccess;

        if(!captured.IsSuccess)ClearReadonlyPlateScopeSnapshot();ApplyReadonlyPlateScopeVisibility();

        return LastReadonlyPlateScopeResult=captured;

    }

    private KernelResult CaptureReadonlyPlateScope()

    {

        if(closing)return LastReadonlyPlateScopeResult=new(ErrorCode.Cancelled);

        var scene=editor.Document.Snapshot();var authority=scene.ProjectAuthority;

        if(authority is null)
        {
            ClearReadonlyPlateScopeSnapshot();
            BuildProcessObjectSurface(scene);
            return LastReadonlyPlateScopeResult = new(ErrorCode.Success);
        }

        if(authority.Identity.SessionId!=editor.SessionId||authority.PublishedSceneRevision!=scene.Revision)

            return LastReadonlyPlateScopeResult=new(ErrorCode.InvalidArgument,"Readonly plate authority does not match the current session/scene.");

        var binding=new ReadonlyPlateScopeBinding(editor.SessionId,scene.Revision,authority.AuthorityId,

            authority.NativeRevision,authority.PublishedSceneRevision,authority.Identity,authority.ActivePlateId);

        if(ReferenceEquals(authority,readonlyPlateScopeAuthority)&&binding==readonlyPlateScopeBinding&&readonlyPlateScopeView is not null)

        {BuildProcessObjectSurface(scene);return LastReadonlyPlateScopeResult=new(ErrorCode.Success);}

        var nextGuard=new ReadonlyPlateScopeRevisionGuard(()=>editor.Document.Snapshot(),editor.SessionId);

        var captured=nextGuard.Capture();

        if(!captured.IsSuccess){nextGuard.Dispose();return LastReadonlyPlateScopeResult=new(captured.ErrorCode,captured.Message);}

        var current=editor.Document.Snapshot();

        if(current.Revision!=scene.Revision||!ReferenceEquals(current.ProjectAuthority,authority))

        {nextGuard.Dispose();return LastReadonlyPlateScopeResult=new(ErrorCode.Cancelled,"Scene changed while capturing readonly plate settings.");}

        PlateSettingsInspectorView next;
        try{next=new PlateSettingsInspectorView(captured.Value!,source=>LocalText.Get(source),showTree:false);}
        catch(OperationCanceledException){nextGuard.Dispose();return LastReadonlyPlateScopeResult=new(ErrorCode.Cancelled);}
        catch(Exception ex){nextGuard.Dispose();return LastReadonlyPlateScopeResult=new(ErrorCode.InternalError,ex.Message);}

        ClearReadonlyPlateScopeSnapshot();readonlyPlateRevisionGuard=nextGuard;readonlyPlateScopeAuthority=authority;readonlyPlateScopeBinding=binding;readonlyPlateScopeView=next;

        BuildProcessObjectSurface(scene);

        return LastReadonlyPlateScopeResult=new(ErrorCode.Success);

    }

    private void RefreshReadonlyPlateScopeAvailability()

    {

        if(readonlyGlobalModeButton is not null)
        {
            readonlyGlobalModeButton.IsEnabled=!closing;
            readonlyGlobalModeButton.Background = Avalonia.Media.Brushes.Transparent;
            readonlyGlobalModeButton.Foreground = readonlyPlateObjectsMode ? ShellStyles.MutedInk : Avalonia.Media.Brushes.White;
            Avalonia.Automation.AutomationProperties.SetItemStatus(readonlyGlobalModeButton, readonlyPlateObjectsMode ? "" : "selected");
        }

        if(readonlyObjectsModeButton is not null)
        {
            readonlyObjectsModeButton.IsEnabled=!closing&&!busy&&editor.Document.Snapshot().Geometry is not null;
            readonlyObjectsModeButton.Background = Avalonia.Media.Brushes.Transparent;
            readonlyObjectsModeButton.Foreground = readonlyPlateObjectsMode ? Avalonia.Media.Brushes.White : ShellStyles.MutedInk;
            Avalonia.Automation.AutomationProperties.SetItemStatus(readonlyObjectsModeButton, readonlyPlateObjectsMode ? "selected" : "");
        }

        processScopeIndicator?.Select(readonlyPlateObjectsMode ? readonlyObjectsModeButton : readonlyGlobalModeButton);
    }

    private void ApplyReadonlyPlateScopeVisibility()

    {

        foreach(var control in readonlyGlobalProcessBody)control.IsVisible=!readonlyPlateObjectsMode;

        if(readonlyPlateScopeHost is not null)readonlyPlateScopeHost.IsVisible=readonlyPlateObjectsMode&&processObjectBody is not null;
        if (readonlyPlateObjectsMode) RefreshProcessObjectDetails();

        RefreshReadonlyPlateScopeAvailability();

        if(readonlyPlateObjectsMode&&processObjectBody is not null)StartReadonlyPlateScopeObservation();else StopReadonlyPlateScopeObservation();

    }

    private void RefreshReadonlyPlateScopeLanguage()

    {Dispatcher.UIThread.VerifyAccess();if(!closing)readonlyPlateScopeView?.RefreshLanguage(source=>LocalText.Get(source));}

    private void ClearReadonlyPlateScopeSnapshot()

    {

        StopReadonlyPlateScopeObservation();readonlyPlateRevisionGuard?.Dispose();readonlyPlateRevisionGuard=null;

        if(readonlyPlateScopeHost is not null)readonlyPlateScopeHost.Content=null;

        readonlyPlateScopeView=null;readonlyPlateScopeAuthority=null;readonlyPlateScopeBinding=null;
        processObjectBody=null;processObjectDetails=null;processParameterTarget=null;objectParameterConfiguration=null;

    }

    private void StartReadonlyPlateScopeObservation()

    {

        if (!IsPresentationActive) return;

        if(readonlyPlateRevisionTimer is not null)return;

        readonlyPlateRevisionTimer=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(250)};

        readonlyPlateRevisionTimer.Tick+=OnReadonlyPlateScopeObservationTick;readonlyPlateRevisionTimer.Start();

    }

    private void OnReadonlyPlateScopeObservationTick(object? sender,EventArgs e)=>ObserveReadonlyPlateScopeRevision();

    private void ObserveReadonlyPlateScopeRevision()

    {

        Dispatcher.UIThread.VerifyAccess();

        if(!IsPresentationActive||!readonlyPlateObjectsMode){StopReadonlyPlateScopeObservation();return;}

        if (processObjectBody is not null && processObjectRevision == editor.Document.Revision && processObjectPlate == editor.ActivePlateIndex) return;
        if (busy || ParameterOperation is { IsCompleted: false }) return;
        var observed=readonlyPlateRevisionGuard?.Observe();

        if(observed?.IsSuccess==true&&observed.Value)return;

        ClearReadonlyPlateScopeSnapshot();

        var captured=CaptureReadonlyPlateScope();readonlyPlateObjectsMode=captured.IsSuccess;

        if(!captured.IsSuccess){ClearReadonlyPlateScopeSnapshot();if(!closing)ReportPresentationError(captured);}

        ApplyReadonlyPlateScopeVisibility();

    }

    private void StopReadonlyPlateScopeObservation()

    {

        if(readonlyPlateRevisionTimer is null)return;

        readonlyPlateRevisionTimer.Stop();readonlyPlateRevisionTimer.Tick-=OnReadonlyPlateScopeObservationTick;readonlyPlateRevisionTimer=null;

    }

    private void StopReadonlyPlateScopePresentation()

    {

        Dispatcher.UIThread.VerifyAccess();readonlyPlateObjectsMode=false;ClearReadonlyPlateScopeSnapshot();

        readonlyPlateScopeHost=null;readonlyGlobalProcessBody=[];readonlyGlobalModeButton=null;readonlyObjectsModeButton=null;

        // Borrowed Editor/Worker/session are owned by the existing MainWindow close route, never disposed here.

    }

}
