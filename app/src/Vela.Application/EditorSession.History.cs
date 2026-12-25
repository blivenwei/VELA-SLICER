using Vela.Contracts;
namespace Vela.Application;
public sealed partial class EditorSession
{
    private const int MaximumPendingHistoryCommands=8;
    private int pendingHistoryCommands;
    public async Task<KernelResult> ExecuteHistoryAsync(SceneHistoryCommand command,long expectedRevision,CancellationToken ct=default)
    {
        if(ct.IsCancellationRequested)return new(ErrorCode.Cancelled);
        if(!Enum.IsDefined(command)||expectedRevision<0)return new(ErrorCode.InvalidArgument);
        TaskCompletionSource operation;
        lock(disposeGate)
        {
            if(ct.IsCancellationRequested)return new(ErrorCode.Cancelled);
            if(disposal is not null||lifetime.IsCancellationRequested)return new(ErrorCode.WorkerExited);
            if(pendingHistoryCommands>=MaximumPendingHistoryCommands)return new(ErrorCode.Busy,"History command queue is full.");
            operation=new(TaskCreationOptions.RunContinuationsAsynchronously);
            ownedOperations.Add(operation);pendingHistoryCommands++;
        }
        var entered=false;ulong? plateBefore=null;
        try
        {
            using var linked=CancellationTokenSource.CreateLinkedTokenSource(ct,lifetime.Token);
            if(worker.IsClosed)return new(ErrorCode.WorkerExited);
            await sceneGate.WaitAsync(linked.Token);entered=true;
            plateBefore=Document.Snapshot().ProjectAuthority?.ActivePlateId;
            if(ct.IsCancellationRequested)return new(ErrorCode.Cancelled);
            if(lifetime.IsCancellationRequested||worker.IsClosed)return new(ErrorCode.WorkerExited);
            if(IsSlicing)return new(ErrorCode.Busy);
            if(Document.Snapshot().ProjectAuthority is not null)return await ExecuteProjectHistoryAsync(command,expectedRevision);
            return SceneHistoryCommands.Execute(Document,command,expectedRevision,ct:linked.Token);
        }
        catch(OperationCanceledException){return new(ct.IsCancellationRequested?ErrorCode.Cancelled:ErrorCode.WorkerExited);}
        catch(ObjectDisposedException){return new(ErrorCode.WorkerExited);}
        catch(Exception ex) when(ex is InvalidOperationException or OverflowException){return new(ErrorCode.InternalError,ex.Message);}
        finally
        {
            if(entered)sceneGate.Release();
            lock(disposeGate){ownedOperations.Remove(operation);pendingHistoryCommands--;}
            operation.TrySetResult();
            // Undo/redo of a complete project selects the plate the restored state had selected, as the original (FollowEnginePlateAsync).
            if(plateBefore is { } before&&Document.Snapshot().ProjectAuthority is { } after&&after.ActivePlateId!=before)ActivePlateChanged?.Invoke();
        }
    }
}
