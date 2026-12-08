using Vela.Contracts;
namespace Vela.Desktop;

/// <summary>Keeps the dispatcher alive until owned cleanup has reached its terminal result.</summary>
internal sealed class DesktopAppLifetime(Func<Task> cleanup, Action<int> shutdown)
{
    private Task<KernelResult>? completion;
    internal Task<KernelResult> RequestShutdownAsync(int exitCode=0)
    {
        if(completion is null)
        {
            var terminal=new TaskCompletionSource<KernelResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            completion=terminal.Task;
            _=CompleteAsync(terminal,exitCode);
        }
        return completion;
    }
    private async Task CompleteAsync(TaskCompletionSource<KernelResult> terminal,int exitCode)
    {
        KernelResult result=new(ErrorCode.Success);
        try{await cleanup();}
        catch(Exception ex){result=new(ErrorCode.InternalError,ex.Message);}
        try{shutdown(result.IsSuccess?exitCode:exitCode==0?1:exitCode);}
        catch(Exception ex){result=new(ErrorCode.InternalError,(result.Message??"")+" Shutdown: "+ex.Message);}
        terminal.TrySetResult(result);
    }
}
