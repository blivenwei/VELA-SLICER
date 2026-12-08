using Vela.Contracts;
namespace Vela.Application;
public sealed partial class ProjectSessionManager
{
    public Task<KernelResult<ProjectHistorySnapshot>> CaptureProjectSnapshotAsync(Guid sessionId,long expectedSceneRevision,CancellationToken ct=default)
    {
        var admission=BeginHistoryMutation(sessionId,expectedSceneRevision,null,false,false,ct);
        if(!admission.IsSuccess)return Task.FromResult(new KernelResult<ProjectHistorySnapshot>(admission.ErrorCode,null,admission.Message));
        var completion=new TaskCompletionSource<KernelResult<ProjectHistorySnapshot>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _=CaptureHistoryCore(admission.Value!,expectedSceneRevision,ct,completion);return completion.Task;
    }
    public Task<KernelResult> RestoreProjectSnapshotAsync(Guid sessionId,ProjectHistorySnapshot? snapshot,long expectedSceneRevision,CancellationToken ct=default)
    {
        var admission=BeginHistoryMutation(sessionId,expectedSceneRevision,snapshot,true,false,ct);
        if(!admission.IsSuccess)return Task.FromResult(new KernelResult(admission.ErrorCode,admission.Message));
        _=RunHistoryCore(admission.Value!,token=>admission.Value!.Session.Editor.RestoreProjectSnapshotAsync(snapshot,expectedSceneRevision,token),ct,true);
        return admission.Value!.Completion.Task;
    }
    public Task<KernelResult> ReleaseProjectSnapshotAsync(Guid sessionId,ProjectHistorySnapshot? snapshot,CancellationToken ct=default)
    {
        var admission=BeginHistoryMutation(sessionId,null,snapshot,false,true,ct);
        if(!admission.IsSuccess)return Task.FromResult(new KernelResult(admission.ErrorCode,admission.Message));
        _=RunHistoryCore(admission.Value!,token=>admission.Value!.Session.Editor.ReleaseProjectSnapshotAsync(snapshot,token),ct,false);
        return admission.Value!.Completion.Task;
    }
    private KernelResult<InputMutation> BeginHistoryMutation(Guid id,long? expected,ProjectHistorySnapshot? snapshot,bool restore,bool release,CancellationToken ct)
    {
        if(ct.IsCancellationRequested)return new(ErrorCode.Cancelled,null);
        if(id==Guid.Empty||expected is <0||(restore||release)&&snapshot is null)return new(ErrorCode.InvalidArgument,null);
        lock(gate)
        {
            if(disposal is not null)return new(ErrorCode.Cancelled,null);
            if(closeAdmissionHeld && !release)return new(ErrorCode.Busy,null,"Project close is in progress.");
            if(!sessions.TryGetValue(id,out var session))return new(ErrorCode.InvalidArgument,null);
            if(mutations.ContainsKey(id))return new(ErrorCode.Busy,null,"Session mutation is already pending.");
            if(expected is { } revision&&!session.Editor.Document.IsCurrent(revision))return new(ErrorCode.Cancelled,null,"Scene changed before history admission.");
            if(snapshot is not null&&(!ReferenceEquals(snapshot.Owner,session.Editor)||snapshot.SessionId!=id||restore&&snapshot.IsReleased))
                return new(ErrorCode.InvalidArgument,null,"Snapshot does not belong to this live session.");
            string? target=null;
            if(restore)
            {
                try
                {
                    target=snapshot!.Scene.ProjectPath;
                    if(!ProjectWorkerProtocol.ValidPath(target))return new(ErrorCode.InvalidArgument,null,"Captured source path is unavailable.");
                    target=Path.GetFullPath(target!);
                }
                catch(Exception ex) when(ex is ObjectDisposedException or ArgumentException or NotSupportedException or IOException)
                {return new(ErrorCode.InvalidArgument,null,ex.Message);}
            }
            var reserved=new[]{session.SourcePath,target}.Where(x=>x is not null).Select(x=>x!).Distinct(PathComparer).ToArray();
            if(reserved.Any(path=>pending.ContainsKey(path)||reservations.ContainsKey(path)||sessions.Values.Any(x=>x.SessionId!=id&&PathComparer.Equals(x.SourcePath,path))))
                return new(ErrorCode.Busy,null,"History source is already owned or reserved.");
            var mutation=new InputMutation(session,reserved,new(TaskCreationOptions.RunContinuationsAsynchronously));
            mutations.Add(id,mutation);foreach(var path in reserved)reservations.Add(path,mutation);
            return new(ErrorCode.Success,mutation);
        }
    }
    private async Task CaptureHistoryCore(InputMutation mutation,long expected,CancellationToken caller,TaskCompletionSource<KernelResult<ProjectHistorySnapshot>> completion)
    {
        KernelResult<ProjectHistorySnapshot> result=new(ErrorCode.InternalError,null);
        try
        {
            using var linked=CancellationTokenSource.CreateLinkedTokenSource(caller,lifetime.Token,mutation.Session.InputLifetime.Token);
            result=await mutation.Session.Editor.CaptureProjectSnapshotAsync(expected,linked.Token);
        }
        catch(OperationCanceledException){result=new(ErrorCode.Cancelled,null);}
        catch(Exception ex){result=new(ErrorCode.InternalError,null,ex.Message);}
        finally
        {
            CompleteHistoryMutation(mutation,new(result.ErrorCode,result.Message),false,()=>completion.TrySetResult(result));
        }
    }
    private async Task RunHistoryCore(InputMutation mutation,Func<CancellationToken,Task<KernelResult>> action,CancellationToken caller,bool selectOnSuccess)
    {
        KernelResult result=new(ErrorCode.InternalError);
        try
        {
            using var linked=CancellationTokenSource.CreateLinkedTokenSource(caller,lifetime.Token,mutation.Session.InputLifetime.Token);
            result=await action(linked.Token);
        }
        catch(OperationCanceledException){result=new(ErrorCode.Cancelled);}
        catch(Exception ex){result=new(ErrorCode.InternalError,ex.Message);}
        finally{CompleteHistoryMutation(mutation,result,selectOnSuccess);}
    }
    private void CompleteHistoryMutation(InputMutation mutation,KernelResult result,bool selectOnSuccess,Action? publishResult=null)
    {
        lock(gate)
        {
            mutations.Remove(mutation.Session.SessionId);
            foreach(var path in mutation.ReservedPaths)
                if(reservations.TryGetValue(path,out var owner)&&ReferenceEquals(owner,mutation))reservations.Remove(path);
            if(result.IsSuccess&&selectOnSuccess&&sessions.ContainsKey(mutation.Session.SessionId))active=mutation.Session.SessionId;
            // Both completions publish under this gate; close/dispose cannot finish before the capture result settles.
            publishResult?.Invoke();
            mutation.Completion.TrySetResult(result);
        }
    }
}
