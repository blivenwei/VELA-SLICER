using Vela.Application.Tco;
using Vela.Contracts;
namespace Vela.Application;

public sealed record TcoSliceIdentity(Guid WorkerGeneration,Guid SessionId,long SceneRevision,
    string OwnedGcodePath,string GcodeSha256,Guid SourceSliceJobId);

public sealed partial class EditorSession
{
    // Last retained job a slice reply announced; released once the current slice no longer owns it and before project close / shutdown.
    private TcoJobSnapshot? releasableTcoJob;
    private readonly Lock tcoReleaseGate=new();

    public async Task<KernelResult<TcoSliceIdentity>> CaptureCurrentTcoSliceAsync(CancellationToken ct=default)
    {
        var admitted=RegisterSnapshotOperation(ct,out var operation);if(!admitted.IsSuccess)return new(admitted.ErrorCode,null,admitted.Message);
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(ct,lifetime.Token);var entered=false;
        try
        {
            await sceneGate.WaitAsync(linked.Token);entered=true;
            var slice=CurrentSlice;if(slice is null)return new(ErrorCode.InvalidArgument,null,"No current owned slice is available.");
            if(WorkerGeneration==Guid.Empty||slice.Preview.JobId==Guid.Empty)return new(ErrorCode.ProtocolMismatch,null,"Slice/Worker identity is missing.");
            string sha;
            await using(var guard=new FileStream(slice.GcodePath,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.Asynchronous|FileOptions.SequentialScan))
                sha=Convert.ToHexStringLower(await System.Security.Cryptography.SHA256.HashDataAsync(guard,linked.Token));
            var identity=new TcoSliceIdentity(WorkerGeneration,SessionId,slice.SceneRevision,slice.GcodePath,sha,slice.Preview.JobId);
            return MatchesCurrentSlice(identity)?new(ErrorCode.Success,identity):new(ErrorCode.Cancelled,null,"Slice changed during identity capture.");
        }
        catch(OperationCanceledException){return new(ErrorCode.Cancelled,null);}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){return new(ErrorCode.IoError,null,ex.Message);}
        finally{if(entered)sceneGate.Release();CompleteSnapshotOperation(operation!);}
    }

    private bool MatchesCurrentSlice(TcoSliceIdentity identity)=>!lifetime.IsCancellationRequested&&identity.WorkerGeneration==WorkerGeneration
        &&identity.SessionId==SessionId&&CurrentSliceOfJob(identity.SourceSliceJobId) is { } slice&&slice.SceneRevision==identity.SceneRevision
        &&slice.Preview.JobId==identity.SourceSliceJobId&&slice.GcodePath==identity.OwnedGcodePath;

    private void RememberRetainedTcoJob(TcoJobSnapshot? job)
    {
        TcoJobSnapshot? previous;
        lock(tcoReleaseGate){previous=releasableTcoJob;releasableTcoJob=job;}
        // The Worker already released the previous job when it started the new slice; this is idempotent.
        if(previous is not null&&!ReferenceEquals(previous,job))_=ReleaseTcoJobAsync(previous);
    }

    /// <summary>Releases the retained job when no current plate result owns it any more. Switching plates keeps it. Idempotent, best
    /// effort: the Worker also releases on its own input-changing commands.</summary>
    public Task ReleaseStaleTcoJobAsync()
    {
        TcoJobSnapshot? stale;
        TcoJobSnapshot? held;
        lock(tcoReleaseGate)held=releasableTcoJob;
        if(held is null||AnyCurrentResultOwns(held))return Task.CompletedTask;
        lock(tcoReleaseGate)
        {
            stale=releasableTcoJob;
            if(stale is null||!ReferenceEquals(stale,held))return Task.CompletedTask;
            releasableTcoJob=null;
        }
        return ReleaseTcoJobAsync(stale);
    }

    private Task ReleaseAnyTcoJobAsync()
    {
        TcoJobSnapshot? job;
        lock(tcoReleaseGate){job=releasableTcoJob;releasableTcoJob=null;}
        return job is null?Task.CompletedTask:ReleaseTcoJobAsync(job);
    }

    private async Task ReleaseTcoJobAsync(TcoJobSnapshot job)
    {
        // The answers of a job a kept plate result still shows stay (pinned); the rest of this job's answers go.
        tcoJobResults?.Forget(job.KeyFor(SessionId));
        if(worker.IsClosed)return;
        try
        {
            var released=await TcoJobQueries.ReleaseAsync(SessionId,job.JobId,CancellationToken.None).ConfigureAwait(false);
            if(released.ErrorCode is not ErrorCode.Success and not ErrorCode.WorkerExited)
                System.Diagnostics.Trace.WriteLine("TCO job release: "+released.ErrorCode+" "+released.Message);
        }
        catch(Exception ex) when(ex is IOException or ObjectDisposedException or OperationCanceledException)
        {System.Diagnostics.Trace.WriteLine("TCO job release: "+ex.Message);}
    }
}
