using Vela.Contracts;
namespace Vela.Application;
public enum SceneHistoryCommand {Undo,Redo}
public static class SceneHistoryCommands
{
    public static KernelResult Execute(SceneDocument document,SceneHistoryCommand command,long expectedRevision,
        bool workerClosed=false,bool busy=false,CancellationToken ct=default)
    {
        if(ct.IsCancellationRequested)return new(ErrorCode.Cancelled);
        if(document is null||!Enum.IsDefined(command)||expectedRevision<0)return new(ErrorCode.InvalidArgument);
        if(workerClosed)return new(ErrorCode.WorkerExited);
        if(busy)return new(ErrorCode.Busy);
        KernelResult result=new(ErrorCode.Cancelled);
        try
        {
            if(!document.TryPublish(expectedRevision,()=>
            {
                ct.ThrowIfCancellationRequested();
                if(document.Snapshot().ProjectAuthority is not null){result=new(ErrorCode.Unsupported,"Native project history must use owned snapshot restore.");return;}
                if(expectedRevision==long.MaxValue){result=new(ErrorCode.Unsupported,"Scene revision is exhausted.");return;}
                var changed=command==SceneHistoryCommand.Undo?document.Undo():document.Redo();
                result=new(changed?ErrorCode.Success:ErrorCode.InvalidArgument,changed?null:"No document history is available.");
            }))return new(ErrorCode.Cancelled,"Scene changed before the history command.");
            return result;
        }
        catch(OperationCanceledException){return new(ErrorCode.Cancelled);}
        catch(Exception ex) when(ex is InvalidOperationException or OverflowException){return new(ErrorCode.InternalError,ex.Message);}
    }
}
public sealed record NativeInstanceTransformCandidate(Guid WorkerGeneration,Guid SessionId,Guid AuthorityId,
    ulong NativeRevision,long SceneRevision,ulong PlateEntityId,ulong ObjectEntityId,ulong InstanceEntityId,
    string SourceSha256,IReadOnlyList<double> AbsoluteRowMajor);
public static class NativeInstanceTransformCandidates
{
    public static KernelResult<NativeInstanceTransformCandidate> Freeze(NativeInstanceTransformCandidate? request)
    {
        if(request is null||request.WorkerGeneration==Guid.Empty||request.SessionId==Guid.Empty||request.AuthorityId==Guid.Empty
            ||request.NativeRevision==0||request.SceneRevision<0||request.PlateEntityId==0||request.ObjectEntityId==0||request.InstanceEntityId==0
            ||!ProjectWorkerProtocol.ValidDigest(request.SourceSha256)||request.AbsoluteRowMajor is null||request.AbsoluteRowMajor.Count!=16)
            return new(ErrorCode.InvalidArgument,null);
        var matrix=request.AbsoluteRowMajor.ToArray();
        if(matrix.Any(v=>!double.IsFinite(v))||matrix[12]!=0||matrix[13]!=0||matrix[14]!=0||matrix[15]!=1)
            return new(ErrorCode.InvalidArgument,null,"Absolute transform must be a finite affine 4x4 row-major matrix.");
        return new(ErrorCode.Success,request with{AbsoluteRowMajor=Array.AsReadOnly(matrix)});
    }
    public static KernelResult Stage(SceneSnapshot snapshot,NativeInstanceTransformCandidate request,CancellationToken ct=default)
    {
        if(ct.IsCancellationRequested)return new(ErrorCode.Cancelled);
        var frozen=Freeze(request);if(!frozen.IsSuccess)return new(frozen.ErrorCode,frozen.Message);
        if(snapshot is null)return new(ErrorCode.InvalidArgument);
        if(snapshot.Revision!=request.SceneRevision)return new(ErrorCode.Cancelled,"Scene changed before native edit preparation.");
        return new(ErrorCode.Unsupported,snapshot.ProjectAuthority is not null
            ?"Current project authority is read-only; native mutation/snapshot publication is required."
            :"No complete native project authority is available for an instance transform.");
    }
}
