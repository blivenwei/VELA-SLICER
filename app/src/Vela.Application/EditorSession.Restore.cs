using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;
public sealed partial class EditorSession
{
    public Task<KernelResult> RestoreProjectSnapshotAsync(ProjectHistorySnapshot? snapshot,CancellationToken ct=default)
        =>RestoreProjectSnapshotAsync(snapshot,null,ct);
    internal async Task<KernelResult> RestoreProjectSnapshotAsync(ProjectHistorySnapshot? snapshot,long? expectedSceneRevision,CancellationToken ct)
    {
        if(snapshot is null||!ReferenceEquals(snapshot.Owner,this)||snapshot.SessionId!=SessionId||snapshot.IsReleased)
            return new(ErrorCode.InvalidArgument,"Snapshot is missing, released or belongs to another session.");
        var admitted=RegisterSnapshotOperation(ct,out var operation);if(!admitted.IsSuccess)return admitted;
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(ct,lifetime.Token);
        var entered=false;var submitted=false;var committed=false;var id=Guid.NewGuid();ProjectSnapshotStageRequest? binding=null;
        try
        {
            await sceneGate.WaitAsync(linked.Token);entered=true;linked.Token.ThrowIfCancellationRequested();
            if(IsSlicing)return new(ErrorCode.Busy);
            if(snapshot.IsReleased||!projectHistorySnapshots.TryGetValue(snapshot.Binding.SnapshotId,out var known)||!ReferenceEquals(known,snapshot))
                return new(ErrorCode.InvalidArgument,"Snapshot is no longer owned by this session.");
            var previous=Document.Snapshot();
            if(expectedSceneRevision is { } expected&&previous.Revision!=expected)return new(ErrorCode.Cancelled,"Scene changed before native snapshot restore.");
            var original=snapshot.Scene;
            JsonElement engine;
            if(SliceCoreProjectAuthority)
            {
                // A SliceCore project authority stages candidates under SliceCore's own identity; no native candidate components to check.
                if(previous.ProjectAuthority is null||original.ProjectAuthority is null)
                    return new(ErrorCode.Unsupported,"Restoring native history requires a complete current project authority.");
                engine=SliceCoreElement!.Value;
            }
            else
            {
                if(previous.ProjectAuthority is null||original.ProjectAuthority is null||EngineIdentity is not { } native)
                    return new(ErrorCode.Unsupported,"Restoring native history requires a complete current project authority.");
                engine=native;
                var compatible=ProjectWorkerProtocol.ValidateSnapshotCandidateEngine(engine);if(!compatible.IsSuccess)return compatible;
            }
            var target=previous.ProjectAuthority!;var source=original.ProjectAuthority!;
            if(WorkerGeneration==Guid.Empty||snapshot.Binding.WorkerGeneration!=WorkerGeneration||previous.Revision==long.MaxValue)
                return new(ErrorCode.ProtocolMismatch,"Snapshot generation or scene revision is incompatible.");
            binding=new(WorkerGeneration,SessionId,target.AuthorityId,target.NativeRevision,previous.Revision,
                snapshot.Binding.AuthorityId,snapshot.Binding.SnapshotId,snapshot.Binding.CaptureRequestId);
            submitted=true;WorkerResponse response;
            using(var registration=linked.Token.Register(()=>_=CancelJobSafely(id)))
                response=await worker.RequestAsync("project-snapshot-stage",binding,requestId:id);
            if(response.ErrorCode!=ErrorCode.Success)return new(response.ErrorCode,response.Message);
            var staged=response.Data?.Deserialize<ProjectWorkerSnapshotStaged>(WorkerProtocol.JsonOptions);
            if(staged is null||staged.WorkerGeneration!=WorkerGeneration||staged.StageRequestId!=id||staged.TargetAuthorityId!=binding.TargetAuthorityId
                ||staged.ExpectedTargetNativeRevision!=binding.ExpectedTargetNativeRevision||staged.ExpectedSceneRevision!=binding.ExpectedSceneRevision
                ||staged.SnapshotAuthorityId!=binding.SnapshotAuthorityId||staged.SnapshotId!=binding.SnapshotId||staged.CaptureRequestId!=binding.CaptureRequestId)
                return new(ErrorCode.ProtocolMismatch,"Restore response does not match its original stage request.");
            var candidate=staged.Candidate;
            if(candidate is null||candidate.AuthorityId==Guid.Empty||candidate.AuthorityId==target.AuthorityId||candidate.NativeRevision==0
                ||candidate.PublishedSceneRevision!=checked(previous.Revision+1)
                ||candidate.Identity!=snapshot.Binding.Identity with {RequestId=id,SceneRevision=previous.Revision})
                return new(ErrorCode.ProtocolMismatch,"Restore candidate identity or scene revision is invalid.");
            var summary=candidate.Summary;
            if(summary.GetProperty("schemaVersion").GetInt32()!=1||summary.GetProperty("revision").GetUInt64()!=candidate.NativeRevision
                ||summary.GetProperty("activePlateId").GetUInt64()!=snapshot.Binding.ActivePlateId
                ||!string.Equals(summary.GetProperty("sourceArchiveSha256").GetString(),snapshot.Binding.Identity.SourceSha256,StringComparison.OrdinalIgnoreCase))
                return new(ErrorCode.ProtocolMismatch,"Restore summary does not match the captured project.");
            ProjectCandidateObserver?.Invoke(candidate,original.KernelInputPath!);linked.Token.ThrowIfCancellationRequested();
            var prepared=await PrepareReadAuthorityAsync(candidate,source.ArchiveEntries,engine,linked.Token);
            if(CheckpointObserver is { } observer)await observer(SessionCheckpoint.ProjectSnapshotStaged);
            if(!Document.TryPublish(previous.Revision,()=>
            {
                linked.Token.ThrowIfCancellationRequested();
                if(snapshot.IsReleased)throw new OperationCanceledException();
                Document.LoadReadAuthority(original.ProjectPath!,original.KernelInputPath!,prepared.Authority,prepared.Geometry,prepared.Paint,original.ColourSource,prepared.EffectivePaint,
                    restoredContentKey:original.ContentKey);committed=true;
            }))return new(ErrorCode.Cancelled,"Scene changed before the restored candidate could be committed.");
            await CloseAuthoritySafely(target.AuthorityId,target.NativeRevision);return new(ErrorCode.Success);
        }
        catch(OperationCanceledException){return new(ErrorCode.Cancelled);}
        catch(ObjectDisposedException){return new(ErrorCode.Cancelled);}
        catch(ProjectInputException ex){return new(ex.ErrorCode,ex.Message);}
        catch(Exception ex) when(ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {return new(ErrorCode.ProtocolMismatch,ex.Message);}
        catch(IOException ex){return new(ErrorCode.IoError,ex.Message);}
        finally
        {
            try{if(submitted&&!committed&&binding is not null)await DiscardWorkerCandidate(id,binding);}
            finally{if(entered)sceneGate.Release();CompleteSnapshotOperation(operation!);}
        }
    }
    private async Task DiscardWorkerCandidate(Guid id,ProjectSnapshotStageRequest binding)
    {
        try
        {
            var result=await worker.RequestAsync("project-snapshot-discard",new ProjectSnapshotDiscardRequest(id,binding));
            if(result.ErrorCode is not ErrorCode.Success and not ErrorCode.InvalidArgument and not ErrorCode.WorkerExited)
                System.Diagnostics.Trace.WriteLine("Snapshot candidate cleanup: "+result.ErrorCode);
        }
        catch(Exception ex) when(ex is IOException or ObjectDisposedException or OperationCanceledException)
        {System.Diagnostics.Trace.WriteLine("Snapshot candidate cleanup: "+ex.Message);}
    }
}
