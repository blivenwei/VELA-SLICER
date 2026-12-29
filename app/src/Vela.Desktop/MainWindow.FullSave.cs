using System.Diagnostics;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Vela.Contracts;

namespace Vela.Desktop;

public sealed partial class MainWindow
{
    private readonly CancellationTokenSource fullSaveLifetime=new();
    private Button? fullSaveButton;
    private MenuItem? fullSaveMenu,fullSaveAsMenu;
    internal Func<bool,Task<string?>>? LocalSavePicker {get;set;}
    internal Func<string,Task<KernelResult>>? ProjectSaver {get;set;}
    internal Task<KernelResult>? FullSaveOperation {get;private set;}

    private void InitializeFullSave()=>RefreshFullSaveAvailability();

    private Button CreateFullSaveButton()
    {
        fullSaveButton=Tool("topbar_save","Save");fullSaveButton.Name="SaveProjectButton";
        fullSaveButton.Click+=(_,_)=>_=SaveFullProjectFromUiAsync(false);
        return fullSaveButton;
    }

    private MenuItem[] CreateFullSaveMenuItems()
    {
        fullSaveMenu=localized.Bind(new MenuItem{Name="SaveProjectMenu",InputGesture=new KeyGesture(Key.S,KeyModifiers.Control),IsEnabled=false},"Save Project",LocalizedTarget.Header);
        fullSaveAsMenu=localized.Bind(new MenuItem{Name="SaveProjectAsMenu",InputGesture=new KeyGesture(Key.S,KeyModifiers.Control|KeyModifiers.Shift),IsEnabled=false},"Save Project as",LocalizedTarget.Header);
        // Legacy MainFrame appends its common ellipsis to this same msgid.
        fullSaveAsMenu.Header=LocalText.Get("Save Project as")+"...";
        fullSaveMenu.Click+=(_,_)=>_=SaveFullProjectFromUiAsync(false);
        fullSaveAsMenu.Click+=(_,_)=>_=SaveFullProjectFromUiAsync(true);
        return [fullSaveMenu,fullSaveAsMenu];
    }

    private KernelResult FullSaveAdmission(bool ownOperation=false)
    {
        if(closing||fullSaveLifetime.IsCancellationRequested)return new(ErrorCode.Cancelled);
        if(busy||editor.IsSlicing||(!ownOperation&&FullSaveOperation is {IsCompleted:false}))return new(ErrorCode.Busy);
        return editor.GetProjectSaveAvailability();
    }

    private void RefreshFullSaveAvailability()
    {
        var enabled=FullSaveAdmission().IsSuccess;
        if(fullSaveButton is not null)fullSaveButton.IsEnabled=enabled;
        if(fullSaveMenu is not null)fullSaveMenu.IsEnabled=enabled;
        if(fullSaveAsMenu is not null){fullSaveAsMenu.IsEnabled=enabled;fullSaveAsMenu.Header=LocalText.Get("Save Project as")+"...";}
    }

    private bool TryHandleFullSaveKey(KeyEventArgs e)
    {
        if(e.Key!=Key.S||(e.KeyModifiers!=KeyModifiers.Control&&e.KeyModifiers!=(KeyModifiers.Control|KeyModifiers.Shift)))return false;
        e.Handled=true;_=SaveFullProjectFromUiAsync(e.KeyModifiers.HasFlag(KeyModifiers.Shift));return true;
    }

    internal Task<KernelResult> SaveFullProjectFromUiAsync(bool saveAs)
    {
        // Reserve one UI operation before awaiting drafts, without setting busy: draft submission owns busy itself.
        if(FullSaveOperation is {IsCompleted:false} pending)return pending;
        if(closing||fullSaveLifetime.IsCancellationRequested)return Task.FromResult(new KernelResult(ErrorCode.Cancelled));
        var completion=new TaskCompletionSource<KernelResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        FullSaveOperation=completion.Task;
        _=RunFullSaveUiAsync(saveAs,completion);return completion.Task;
    }

    private async Task RunFullSaveUiAsync(bool saveAs,TaskCompletionSource<KernelResult> completion)
    {
        KernelResult result=new(ErrorCode.InternalError);
        var ownsBusy=false;
        try
        {
            // The moves shown but not synchronised yet are saved too.
            var strokes=Painting;
            await DrainTransformsAsync().WaitAsync(fullSaveLifetime.Token);
            // The assembly view takes the paint of the last strokes over: busy meanwhile.
            if(strokes&&AssemblyViewOperation is{IsCompleted:false} view)await view.WaitAsync(fullSaveLifetime.Token);
            // Validate and commit raw field drafts first. Failure leaves their text and errors in the workspace. The text tool closes and
            // generates first; kept changes are asked about.
            result=await PrepareWorkspaceLeaveAsync().WaitAsync(fullSaveLifetime.Token);
            if(result.IsSuccess&&!await ResolveRetainedDecalEditsAsync().WaitAsync(fullSaveLifetime.Token))result=new(ErrorCode.Cancelled);
            if(!result.IsSuccess)
            {
                if(!closing&&result.ErrorCode!=ErrorCode.Cancelled)await ShowError(result.ErrorCode,result.Message,fullSaveLifetime.Token);
                return;
            }
            result=FullSaveAdmission(ownOperation:true);
            if(!result.IsSuccess)return;
            busy=true;ownsBusy=true;UpdateAvailability();
            // Moves made while the drafts were checked: synchronised too, now that gestures are off.
            if((TransformsPending||Painting)&&!(result=await FlushTransformsAsync().WaitAsync(fullSaveLifetime.Token)).IsSuccess)return;
            string? path=null;
            var chooseTarget=true;var pickAs=saveAs;
            while(!closing)
            {
                try
                {
                    if(chooseTarget)
                    {
                        path=null;
                        var selected=await PickFullSaveTargetAsync(pickAs).WaitAsync(fullSaveLifetime.Token);
                        if(selected is null){result=new(ErrorCode.Cancelled);return;}
                        path=selected;chooseTarget=false;
                    }
                    fullSaveLifetime.Token.ThrowIfCancellationRequested();
                    if(path is null||!ProjectWorkerProtocol.ValidPath(path)||!Path.IsPathFullyQualified(path)
                        ||!Path.GetExtension(path).Equals(".3mf",StringComparison.OrdinalIgnoreCase))
                        result=new(ErrorCode.InvalidArgument,"An absolute local .3mf save target is required.");
                    else if(Vela.Application.ProjectCopies.IsCopy(path))
                        result=new(ErrorCode.InvalidArgument,Vela.Application.ProjectCopies.SaveTargetRefused);
                    else
                    {
                        // Saving from the assembly view writes its colours back first.
                        if((await LeaveAssemblyModelBeforeSaveAsync(fullSaveLifetime.Token)) is{IsSuccess:false} left){result=left;return;}
                        status.Text=LocalText.Get(pickAs?"Save Project as":"Save Project");
                        await editor.TowersPlaced;   // the managed save reads the revision at once
                        result=ProjectSaver is{} saver?await saver(path):managedManager is null
                            ?await editor.SaveProjectAsync(path,fullSaveLifetime.Token)
                            :await managedManager.SaveProjectAsync(editor.SessionId,path,fullSaveLifetime.Token);
                    }
                }
                catch(OperationCanceledException){result=new(ErrorCode.Cancelled);return;}
                catch(Exception ex)
                {
                    result=new(ex is IOException or UnauthorizedAccessException?ErrorCode.IoError:
                        ex is ArgumentException?ErrorCode.InvalidArgument:ErrorCode.InternalError,ex.Message);
                }
                if(closing)return;
                if(result.IsSuccess)
                {
                    // The save transaction alone publishes dirty/location/authority. Recent files follow that commit.
                    try
                    {
                        RefreshScene();
                        if(editor.Document.SaveState.CurrentLocation is{} saved)
                        {
                            status.Text=string.IsNullOrWhiteSpace(result.Message)?Path.GetFileName(saved):LocalText.Get(result.Message);
                            var remembered=recentProjects.Remember(saved);
                            if(!remembered.IsSuccess)status.Text=remembered.ErrorCode+": "+remembered.Message;
                            ReloadRecentProjectsMenu();
                        }
                    }
                    catch(Exception ex)
                    {
                        // A UI/recent-list problem after publication must not turn a committed save into a failed save.
                        status.Text=LocalText.Get("The project was saved, but its display could not be updated.");
                        Vela.Application.Diagnostics.AppLog.Warning("save",ErrorCode.InternalError+": "+ex.Message);
                    }
                    return;
                }
                if(result.ErrorCode==ErrorCode.Cancelled)return;
                var choice=await AskFullSaveRecoveryAsync(result,path);
                if(choice==ErrorRecoveryResult.Close)return;
                if(choice==ErrorRecoveryResult.ChooseFile){chooseTarget=true;pickAs=true;}
                else if(path is null)chooseTarget=true;
                // Retry keeps this operation and busy scope. It never re-enters the Save command.
            }
            result=new(ErrorCode.Cancelled);
        }
        catch(OperationCanceledException){result=new(ErrorCode.Cancelled);}
        catch(Exception ex)
        {
            result=new(ex is IOException or UnauthorizedAccessException?ErrorCode.IoError:
                ex is ArgumentException?ErrorCode.InvalidArgument:ErrorCode.InternalError,ex.Message);
            if(!closing)await ShowError(result.ErrorCode,result.Message,fullSaveLifetime.Token);
        }
        finally
        {
            if(ownsBusy)busy=false;
            completion.TrySetResult(result);
            if(!closing)UpdateAvailability();
        }
    }

    private async Task<ErrorRecoveryResult> AskFullSaveRecoveryAsync(KernelResult failure,string? path)
    {
        var project=WorkspaceTabTitle;
        var reason=path is null
            ?string.Format(CultureInfo.CurrentCulture,LocalText.Get("A save location could not be selected for project “{0}”. Your changes are still available in this project."),project)
            :string.Format(CultureInfo.CurrentCulture,LocalText.Get("Project “{0}” could not be saved to:\n{1}\nYour changes are still available in this project."),project,path);
        var dialog=new ErrorRecoveryDialog(failure.ErrorCode,failure.Message,
            title:LocalText.Get("Unable to save the project"),reason:reason,
            suggestion:LocalText.Get("Check the location and available space. Retry saving, or choose another location. Closing this message keeps the project open."),
            actions:[ErrorRecoveryResult.Retry,ErrorRecoveryResult.ChooseFile],chooseFileLabel:"Choose another location");
        using var registration=fullSaveLifetime.Token.Register(()=>Avalonia.Threading.Dispatcher.UIThread.Post(()=>dialog.Close()));
        return await ShowWorkspaceDialogAsync<ErrorRecoveryResult>(dialog).WaitAsync(fullSaveLifetime.Token);
    }

    private async Task<string?> PickFullSaveTargetAsync(bool saveAs)
    {
        var state=editor.Document.SaveState;var current=state.CurrentLocation;
        // While the file is open in two or more tabs (its original and copies), every save of them asks, suggesting that file; picking it
        // hands the file over to this tab.
        var shared=managedManager?.SharedSaveSource(editor.SessionId);
        // Save writes back only to a project location: one saved to, or an opened complete project. An imported model file, even a .3mf,
        // is a source, never silently overwritten. A copy tab's file is never written back: it always saves as.
        if(!saveAs&&shared is null&&current is not null&&state.SavedInputSha256 is not null&&Path.IsPathFullyQualified(current)
            &&Path.GetExtension(current).Equals(".3mf",StringComparison.OrdinalIgnoreCase)&&!Vela.Application.ProjectCopies.IsCopy(current))return current;
        if(LocalSavePicker is{} picker)return await picker(saveAs);
        // A command gives the file (project.save --as); it never opens the picker.
        if(Cli.CliCall.Current is { } call)
        {
            if(call.SavePath is { } given)return given;
            call.Ask("save_target","The project has no project file yet; give one with project.save --as <file.3mf>.");
        }
        // As the original's get_export_file: the project's folder and name (ProjectSaveSuggestion). A copy suggests its original, a.3mf
        // in a.3mf's folder (its file is <copies>/<n>-<random>/a.3mf).
        var (folder,name)=SuggestedProjectFile();
        IStorageFolder? start=null;
        if(folder is not null)
            try{start=await PresentationStorageProvider.TryGetFolderFromPathAsync(folder);}
            catch(Exception ex)when(ex is IOException or UnauthorizedAccessException or ArgumentException){}
        var target=await PresentationStorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title=LocalText.Get("Save Project as"),DefaultExtension="3mf",SuggestedFileName=name,SuggestedStartLocation=start,
            FileTypeChoices=[new FilePickerFileType("3MF"){Patterns=["*.3mf"]}]
        });
        if(target is null)return null;
        return target.TryGetLocalPath()??throw new ArgumentException("A local file is required.");
    }

    /// <summary>The save dialog's start folder (null: wherever the system opens it) and file name.</summary>
    internal (string? Folder,string FileName) SuggestedProjectFile()
    {
        // The folders the program ships models in, as the original's shapes folders; not the whole program folder, which holds user-data.
        var builtIn=new List<string>{PlatformFileNames.DataFolder(AppContext.BaseDirectory,ContextMenus.HandyModels.Folder),
            Vela.Application.Calibration.CalibrationSuite.ModelDirectory};
        try{builtIn.Add(AppTemp.Root);}catch(IOException){}   // a refused temporary folder only drops this check
        return Vela.Application.ProjectSaveSuggestion.Suggest(editor.Document.SaveState.CurrentLocation,managedManager?.SharedSaveSource(editor.SessionId),
            editor.UnsavedProjectTitle,LocalText.Get("Untitled"),builtIn);
    }

    private async Task StopFullSaveAsync()
    {
        Exception? failure=null;
        try{fullSaveLifetime.Cancel();}catch(Exception ex){failure=ex;}
        try{if(FullSaveOperation is{} operation)await operation;}
        catch(Exception ex){failure??=ex;}
        if(failure is not null)Trace.WriteLine(ErrorCode.InternalError+": save presentation cleanup: "+failure);
    }
}
