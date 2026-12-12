using Avalonia.Controls;
using Vela.Application;
using Vela.Contracts;
namespace Vela.Desktop;

public sealed partial class MainWindow
{
    private readonly RecentProjectStore recentProjects;
    private MenuItem? recentProjectsMenu;
    private MenuItem CreateRecentProjectsMenu()
    {
        recentProjectsMenu=localized.Bind(new MenuItem {Name="RecentProjectsMenu"},"Recent projects",LocalizedTarget.Header);
        ReloadRecentProjectsMenu();
        // The Home page's recent files (D-HOME-004) and the other project windows change the same list.
        RecentProjectStore.Changed+=OnRecentProjectsChanged;
        Closed+=(_,_)=>RecentProjectStore.Changed-=OnRecentProjectsChanged;
        return recentProjectsMenu;
    }
    private void OnRecentProjectsChanged(string file)
    {
        if(!string.Equals(file,recentProjects.FilePath,StringComparison.OrdinalIgnoreCase))return;
        Avalonia.Threading.Dispatcher.UIThread.Post(()=>{if(!closing)ReloadRecentProjectsMenu();});
    }
    private void ReloadRecentProjectsMenu()
    {
        if(recentProjectsMenu is null)return;
        var loaded=recentProjects.Load();
        if(!loaded.IsSuccess)
        {
            recentProjectsMenu.ItemsSource=Array.Empty<MenuItem>();
            status.Text=loaded.ErrorCode+": "+loaded.Message;
        }
        else
        {
            recentProjectsMenu.ItemsSource=loaded.Value!.Select((path,index)=>
            {
                var item=new MenuItem {Header=RecentProjectHeader(index,path)};
                item.Click+=(_,_)=>InputOperation=OpenRecentProjectAsync(path);
                return item;
            }).ToArray();
        }
        UpdateRecentAvailability();
    }
    internal static string RecentProjectHeader(int index,string path)=>$"{index+1} {EscapeAccessKey(path)}";
    internal static string EscapeAccessKey(string text)=>text.Replace("_","__",StringComparison.Ordinal);
    private static bool IsProjectFile(string path)=>Path.GetExtension(path).Equals(".3mf",StringComparison.OrdinalIgnoreCase);
    private void RememberRecentProject(string project)
    {
        if(ProjectCopies.IsCopy(project))return;
        var remembered=recentProjects.Remember(project);
        if(!remembered.IsSuccess)status.Text=remembered.ErrorCode+": "+remembered.Message;
        ReloadRecentProjectsMenu();
    }
    private void UpdateRecentAvailability()
    {
        if(recentProjectsMenu is not null)
            recentProjectsMenu.IsEnabled=!busy&&!closing&&!editor.IsSlicing&&recentProjectsMenu.Items.Count>0;
    }
    /// <summary>The startup file could not be opened (the window opened empty instead): the status bar names the file and the error, and
    /// the error dialog shows it. Open/Import stay available.</summary>
    internal Task? StartupInputFailureNotice { get; private set; }
    internal void ReportStartupInputFailure(string path,KernelResult failure)
    {
        if(closing)return;
        var message=Path.GetFileName(path)+(string.IsNullOrWhiteSpace(failure.Message)?"":" — "+failure.Message);
        status.Text=failure.ErrorCode+": "+message;
        StartupInputFailureNotice=OpenInputWithRecoveryAsync(path,ProjectOpenIntent.OpenProject,ProjectOpenOrigin.CommandLine,failure);
    }
    private async Task OpenStartupInputsAsync(string[] args)
    {
        if(busy||closing)return;
        busy=true;UpdateAvailability();
        try
        {
            var inputs=args.Length>0&&args[0]=="--"?args[1..]:args;
            KernelResult result;
            if(inputs.Length!=1)
                result=new(ErrorCode.Unsupported,"Startup batches require complete model append support.");
            else if(!ProjectWorkerProtocol.ValidPath(inputs[0]))
                result=new(ErrorCode.InvalidArgument,"Invalid startup path.");
            else if(inputs[0].StartsWith('-')&&args[0]!="--")
                result=new(ErrorCode.Unsupported,"This command-line option is not implemented.");
            else if(!ModelFileFormats.IsModelFile(inputs[0]))
                result=new(ErrorCode.Unsupported,"This startup format or protocol is not implemented.");
            else
                result=await OpenLocalInputAsync(inputs[0],ProjectOpenIntent.OpenProject,ProjectOpenOrigin.CommandLine);
            if(!result.IsSuccess&&result.ErrorCode!=ErrorCode.Cancelled&&!closing)await ShowError(result.ErrorCode,result.Message);
        }
        catch(Exception ex){if(!closing)await ShowError(ErrorCode.IoError,ex.Message);}
        finally{busy=false;if(!closing)UpdateAvailability();}
    }
    private async Task OpenRecentProjectAsync(string path)
    {
        if(busy||closing||editor.IsSlicing)return;
        if(!(await PrepareWorkspaceNavigationAsync()).IsSuccess)return;
        busy=true;UpdateAvailability();
        try
        {
            await OpenInputWithRecoveryAsync(path,ProjectOpenIntent.OpenProject,ProjectOpenOrigin.RecentFile);
        }
        catch(Exception ex){if(!closing)await ShowError(ErrorCode.IoError,ex.Message);}
        finally{busy=false;if(!closing)UpdateAvailability();}
    }
}
