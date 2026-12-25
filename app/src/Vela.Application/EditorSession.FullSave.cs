using System.Text.Json;
using Vela.Contracts;
using Vela.Application.FullSave;
namespace Vela.Application;

public sealed partial class EditorSession
{
    private TaskCompletionSource? fullSaveCompletion;
    private FullSaveOwnedInput? savedFullSaveInput;
    internal Func<FullSaveBinding,Task>? FullSaveBindingObserver {get;set;}

    public KernelResult<FullSaveOwnedInput> RetainSavedFullSaveInput()
    {
        lock(disposeGate)
        {
            if(disposal is not null)return new(ErrorCode.Cancelled,null);
            return savedFullSaveInput is{} saved?new(ErrorCode.Success,saved.Retain())
                :new(ErrorCode.Unsupported,null,"No complete saved input is available.");
        }
    }

    public KernelResult GetFullSaveAvailability()
    {
        lock(disposeGate)
        {
            if(disposal is not null)return new(ErrorCode.Cancelled);
            if(fullSaveCompletion is not null||IsSlicing)return new(ErrorCode.Busy);
            var scene=Document.Snapshot();
            if(scene.ProjectAuthority is not{} authority||scene.KernelInputPath is null)
                return new(ErrorCode.Unsupported,"Complete saving requires a native full-project authority.");
            if(authority.PublishedSceneRevision!=scene.Revision)return new(ErrorCode.Cancelled,"Native authority is not current.");
            if(WorkerGeneration==Guid.Empty||EngineIdentity is not{} identity||!ProjectWorkerProtocol.ValidDigest(EngineBridgeSha256)
                ||!ProjectWorkerProtocol.ValidDigest(EngineResourcesSha256))return new(ErrorCode.ProtocolMismatch,"Verified Worker and native identity are required.");
            return FullSaveWorkerProtocol.ValidateCapability(identity);
        }
    }

    public async Task<KernelResult> SaveFullProjectAsync(string targetPath,CancellationToken ct=default)
    {
        var synchronised=await FlushTransformsAsync(ct);
        if(!synchronised.IsSuccess)return synchronised;
        return await SaveFullProjectAsync(Guid.NewGuid(),Document.Revision,targetPath,FullSaveOverwritePolicy.OverwriteAccepted,ct);
    }

    internal async Task<KernelResult> SaveFullProjectAsync(Guid requestId,long expectedRevision,string targetPath,
        FullSaveOverwritePolicy overwritePolicy,CancellationToken ct,Func<Func<bool>,bool>? commitCoordinator=null)
    {
        if(ct.IsCancellationRequested)return new(ErrorCode.Cancelled);
        if(requestId==Guid.Empty||expectedRevision<0||!FullSaveValidation.Absolute(targetPath)
            ||!Path.GetExtension(targetPath).Equals(".3mf",StringComparison.OrdinalIgnoreCase)
            ||!Enum.IsDefined(overwritePolicy))return new(ErrorCode.InvalidArgument,"An absolute .3mf save target is required.");
        if(ProjectCopies.IsCopy(targetPath))return new(ErrorCode.InvalidArgument,ProjectCopies.SaveTargetRefused);
        TaskCompletionSource? operation;
        lock(disposeGate)
        {
            if(disposal is not null)return new(ErrorCode.Cancelled);
            if(fullSaveCompletion is not null)return new(ErrorCode.Busy,"A complete save is already pending.");
            var admitted=RegisterSnapshotOperation(ct,out operation);if(!admitted.IsSuccess)return admitted;
            fullSaveCompletion=operation;
        }
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(ct,lifetime.Token);
        var entered=false;FullSaveOwnedInput? oldSaved=null;
        try
        {
            // As SaveProjectAsync: the assembly model the user last saw goes back to the engine first.
            var putBack=await PutBackAssemblyModelBeforeSaveAsync(expectedRevision,linked.Token);
            if(!putBack.IsSuccess)return new(putBack.ErrorCode,putBack.Message);
            expectedRevision=putBack.Value;
            await sceneGate.WaitAsync(linked.Token);entered=true;
            var scene=Document.Snapshot();var savedState=Document.SaveState;
            if(scene.Revision!=expectedRevision||AssemblyPutBackNeeded)return new(ErrorCode.Cancelled,"Scene changed before complete-save admission.");
            if(IsSlicing)return new(ErrorCode.Busy);
            if(scene.ProjectAuthority is not{} authority||scene.KernelInputPath is null)
                return new(ErrorCode.Unsupported,"Complete saving requires a native full-project authority.");
            if(WorkerGeneration==Guid.Empty||EngineIdentity is not{} identity||!ProjectWorkerProtocol.ValidDigest(EngineBridgeSha256)
                ||!ProjectWorkerProtocol.ValidDigest(EngineResourcesSha256))return new(ErrorCode.ProtocolMismatch,"Verified Worker and native identity are required.");
            var capability=FullSaveWorkerProtocol.ValidateCapability(identity);if(!capability.IsSuccess)return capability;
            if(authority.PublishedSceneRevision!=scene.Revision)return new(ErrorCode.Cancelled,"Native authority is not current.");
            var binding=new FullSaveBinding(SessionId,WorkerGeneration,requestId,authority.AuthorityId,authority.NativeRevision,
                scene.Revision,scene.ContentKey,savedState.LocationGeneration,authority.Identity.SourceSha256,EngineBridgeSha256,EngineResourcesSha256);
            if(FullSaveBindingObserver is{} observer)await observer(binding);
            linked.Token.ThrowIfCancellationRequested();
            var protectedInputs=new[]{scene.KernelInputPath,savedFullSaveInput?.Path}.Where(x=>x is not null).Select(x=>x!).ToArray();
            var request=new FullSaveRequest(binding,savedState.CurrentLocation,Path.GetFullPath(targetPath),authority.ArchiveEntries,
                scene.KernelInputPath,overwritePolicy,ProtectedOwnedPaths:protectedInputs);
            await using var service=new FullSaveTransactionService(new WorkerFullSaveBackend(worker,identity.Clone()),Commit);
            var result=await service.SaveAsync(request,linked.Token);
            using var receipt=result.Value;
            return new(result.ErrorCode,result.IsSuccess&&receipt?.CleanupWarnings.Count>0
                ?string.Join(Environment.NewLine,receipt.CleanupWarnings):result.Message);

            bool Commit(FullSaveCommitCandidate candidate,Action publish)
            {
                var retained=candidate.OwnedInput.Retain();var transferred=false;
                try
                {
                    return commitCoordinator is null?CommitEditor():commitCoordinator(CommitEditor);
                    bool CommitEditor()
                    {
                    lock(disposeGate)
                    {
                        if(disposal is not null||linked.IsCancellationRequested||candidate.Binding!=binding)return false;
                        if(!Document.TryCommitSave(binding.SceneRevision,binding.ContentKey,binding.LocationGeneration,candidate.TargetPath,
                            retained.Sha256,retained.Path,publish))return false;
                        oldSaved=savedFullSaveInput;savedFullSaveInput=retained;transferred=true;
                        return true;
                    }
                    }
                }
                finally{if(!transferred)retained.Dispose();}
            }
        }
        catch(OperationCanceledException){return new(ErrorCode.Cancelled);}
        catch(Exception ex)when(ex is IOException or UnauthorizedAccessException){return new(ErrorCode.IoError,ex.Message);}
        catch(Exception ex)when(ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {return new(ErrorCode.ProtocolMismatch,ex.Message);}
        finally
        {
            try{oldSaved?.Dispose();}
            finally
            {
                if(entered)sceneGate.Release();
                lock(disposeGate){if(ReferenceEquals(fullSaveCompletion,operation))fullSaveCompletion=null;}
                CompleteSnapshotOperation(operation!);
            }
        }
    }
}
