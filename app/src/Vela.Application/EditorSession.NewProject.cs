using Vela.Contracts;
namespace Vela.Application;

// "New project": the scene empties, undo history and the saved location reset, the title returns to Untitled; an opened complete project
// is closed and the model-mode scene is cleared; configuration and selected presets stay. Asking about unsaved changes is the caller's part.
public sealed partial class EditorSession
{
    public async Task<KernelResult> NewProjectAsync(CancellationToken ct=default)
    {
        var admitted=RegisterSnapshotOperation(ct,out var operation);if(!admitted.IsSuccess)return admitted;
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(ct,lifetime.Token);
        var entered=false;
        try
        {
            await sceneGate.WaitAsync(linked.Token);entered=true;
            if(IsSlicing)return new(ErrorCode.Busy);
            lock(disposeGate){if(projectSaveCompletion is not null||fullSaveCompletion is not null)return new(ErrorCode.Busy,"A save is pending.");}
            var scene=Document.Snapshot();
            // Native first: an empty native scene with a stale Document is re-imported on the next operation,
            // an empty Document with a stale native scene would slice objects the user no longer sees.
            Volatile.Write(ref nativeModelDiverged,true);
            var cleared=await worker.RequestAsync(ProjectSaveProtocol.ClearModel,new{},linked.Token);
            if(cleared.ErrorCode!=ErrorCode.Success)return new(cleared.ErrorCode,cleared.Message);
            Document.NewProject();
            convertedTower.Clear();
            nativeKernelInputPath=null;nativeObjectFilaments=null;nativePaint=null;nativePaintCurrent=true;
            Volatile.Write(ref nativeModelDiverged,false);
            if(scene.ProjectAuthority is{} authority)await CloseAuthoritySafely(authority.AuthorityId,authority.NativeRevision);
            return new(ErrorCode.Success);
        }
        catch(OperationCanceledException){return new(ErrorCode.Cancelled);}
        catch(ObjectDisposedException ex){return new(ErrorCode.WorkerExited,ex.Message);}
        finally
        {
            if(entered)sceneGate.Release();
            CompleteSnapshotOperation(operation!);
        }
    }
}
