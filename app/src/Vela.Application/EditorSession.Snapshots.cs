using System.Collections.Concurrent;
using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

public sealed class ProjectHistorySnapshot
{
    internal EditorSession Owner {get;}
    internal ProjectWorkerSnapshot Binding {get;}
    private SceneSnapshot? scene;
    internal SceneSnapshot Scene=>Volatile.Read(ref scene)??throw new ObjectDisposedException(nameof(ProjectHistorySnapshot));
    private int released;
    internal bool IsReleased=>Volatile.Read(ref released)!=0;
    internal void MarkReleased(){Interlocked.Exchange(ref released,1);Volatile.Write(ref scene,null);}
    internal ProjectHistorySnapshot(EditorSession owner,ProjectWorkerSnapshot binding,SceneSnapshot scene)
    {Owner=owner;Binding=binding;this.scene=scene;}
    public Guid SessionId=>Binding.Identity.SessionId;
    public long CapturedSceneRevision=>Binding.PublishedSceneRevision;
}
public sealed partial class EditorSession
{
    private const int MaximumPendingSnapshotOperations=8,MaximumHistorySnapshots=64;
    private readonly HashSet<TaskCompletionSource> snapshotOperations=[];
    private readonly ConcurrentDictionary<Guid,ProjectHistorySnapshot> projectHistorySnapshots=new();
    private KernelResult RegisterSnapshotOperation(CancellationToken ct,out TaskCompletionSource? completion)
    {
        completion=null;
        lock(disposeGate)
        {
            if(disposal is not null||lifetime.IsCancellationRequested||ct.IsCancellationRequested)return new(ErrorCode.Cancelled);
            if(snapshotOperations.Count>=MaximumPendingSnapshotOperations)return new(ErrorCode.Busy,"Snapshot operation queue is full.");
            completion=new(TaskCreationOptions.RunContinuationsAsynchronously);snapshotOperations.Add(completion);ownedOperations.Add(completion);return new(ErrorCode.Success);
        }
    }
    private void CompleteSnapshotOperation(TaskCompletionSource completion)
    {lock(disposeGate){snapshotOperations.Remove(completion);ownedOperations.Remove(completion);}completion.TrySetResult();}
    public Task<KernelResult<ProjectHistorySnapshot>> CaptureProjectSnapshotAsync(CancellationToken ct=default)
        =>CaptureProjectSnapshotAsync(null,ct);
    internal async Task<KernelResult<ProjectHistorySnapshot>> CaptureProjectSnapshotAsync(long? expectedSceneRevision,CancellationToken ct)
    {
        var admitted=RegisterSnapshotOperation(ct,out var operation);if(!admitted.IsSuccess)return new(admitted.ErrorCode,null,admitted.Message);
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(ct,lifetime.Token);
        var entered=false;var published=false;var submitted=false;ProjectReadAuthority? authority=null;var id=Guid.NewGuid();
        try
        {
            await sceneGate.WaitAsync(linked.Token);entered=true;
            if(IsSlicing)return new(ErrorCode.Busy,null);
            var scene=Document.Snapshot();
            if(expectedSceneRevision is { } expected&&scene.Revision!=expected)return new(ErrorCode.Cancelled,null,"Scene changed before native snapshot capture.");
            authority=scene.ProjectAuthority;
            if(SliceCoreProjectAuthority)
            {
                // A SliceCore project authority binds snapshots to SliceCore's own identity; no native snapshot components to check.
                if(authority is null)return new(ErrorCode.Unsupported,null,"Native snapshots require a complete project authority.");
            }
            else
            {
                if(authority is null||EngineIdentity is not { } engine)return new(ErrorCode.Unsupported,null,"Native snapshots require a complete project authority.");
                var compatible=ProjectWorkerProtocol.ValidateSnapshotEngine(engine);if(!compatible.IsSuccess)return new(compatible.ErrorCode,null,compatible.Message);
            }
            if(WorkerGeneration==Guid.Empty)return new(ErrorCode.ProtocolMismatch,null,"Worker snapshot generation was not negotiated.");
            if(projectHistorySnapshots.Count>=MaximumHistorySnapshots)return new(ErrorCode.Unsupported,null,"Session snapshot history is full.");
            submitted=true;
            WorkerResponse response;
            using(var registration=linked.Token.Register(()=>_=CancelJobSafely(id)))
                response=await worker.RequestAsync("project-snapshot-capture",new ProjectSnapshotCaptureRequest(WorkerGeneration,SessionId,authority.AuthorityId,authority.NativeRevision,scene.Revision),requestId:id);
            if(response.ErrorCode!=ErrorCode.Success)return new(response.ErrorCode,null,response.Message);
            var data=response.Data?.Deserialize<ProjectWorkerSnapshot>(WorkerProtocol.JsonOptions);
            if(data is null||data.WorkerGeneration!=WorkerGeneration||data.SnapshotId==Guid.Empty||data.CaptureRequestId!=id||data.AuthorityId!=authority.AuthorityId
                ||data.Identity!=authority.Identity||data.PublishedSceneRevision!=scene.Revision||data.CapturedNativeRevision!=authority.NativeRevision||data.ActivePlateId!=authority.ActivePlateId)
                return new(ErrorCode.ProtocolMismatch,null,"Snapshot response does not match its source authority/request.");
            var snapshot=new ProjectHistorySnapshot(this,data,scene);
            if(CheckpointObserver is { } observer)await observer(SessionCheckpoint.ProjectSnapshotCaptured);
            if(!Document.TryPublish(scene.Revision,()=>
            {
                linked.Token.ThrowIfCancellationRequested();
                if(!projectHistorySnapshots.TryAdd(data.SnapshotId,snapshot))throw new InvalidOperationException("Snapshot token was already published.");
                published=true;
            }))return new(ErrorCode.Cancelled,null,"Scene changed while capturing a readonly snapshot.");
            return new(ErrorCode.Success,snapshot);
        }
        catch(OperationCanceledException){return new(ErrorCode.Cancelled,null);}
        catch(ObjectDisposedException){return new(ErrorCode.Cancelled,null);}
        catch(Exception ex) when(ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {return new(ErrorCode.ProtocolMismatch,null,ex.Message);}
        catch(IOException ex){return new(ErrorCode.IoError,null,ex.Message);}
        finally
        {
            try{if(submitted&&!published&&authority is not null)await ReleaseWorkerSnapshot(authority.AuthorityId,Guid.Empty,id);}
            finally{if(entered)sceneGate.Release();CompleteSnapshotOperation(operation!);}
        }
    }
    public async Task<KernelResult> ReleaseProjectSnapshotAsync(ProjectHistorySnapshot? snapshot,CancellationToken ct=default)
    {
        if(snapshot is null||!ReferenceEquals(snapshot.Owner,this)||snapshot.SessionId!=SessionId)return new(ErrorCode.InvalidArgument,"Snapshot belongs to another session or is missing.");
        if(snapshot.IsReleased)return new(ErrorCode.Success);
        var admitted=RegisterSnapshotOperation(ct,out var operation);if(!admitted.IsSuccess)return admitted;
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(ct,lifetime.Token);var entered=false;
        try
        {
            await sceneGate.WaitAsync(linked.Token);entered=true;
            if(snapshot.IsReleased)return new(ErrorCode.Success);
            if(!projectHistorySnapshots.TryGetValue(snapshot.Binding.SnapshotId,out var known)||!ReferenceEquals(known,snapshot))return new(ErrorCode.InvalidArgument,"Snapshot is no longer owned by this session.");
            var released=await ReleaseWorkerSnapshot(snapshot.Binding.AuthorityId,snapshot.Binding.SnapshotId,snapshot.Binding.CaptureRequestId);
            if(released.IsSuccess){projectHistorySnapshots.TryRemove(snapshot.Binding.SnapshotId,out _);snapshot.MarkReleased();}
            return released;
        }
        catch(OperationCanceledException){return new(ErrorCode.Cancelled);}
        finally{if(entered)sceneGate.Release();CompleteSnapshotOperation(operation!);}
    }
    private async Task<KernelResult> ReleaseWorkerSnapshot(Guid authorityId,Guid snapshotId,Guid captureRequestId)
    {
        try
        {
            var result=await worker.RequestAsync("project-snapshot-release",new ProjectSnapshotReleaseRequest(WorkerGeneration,SessionId,authorityId,snapshotId,captureRequestId));
            return new(result.ErrorCode,result.Message);
        }
        catch(ObjectDisposedException){return new(ErrorCode.Cancelled);}
        catch(OperationCanceledException){return new(ErrorCode.Cancelled);}
        catch(IOException ex){return new(ErrorCode.IoError,ex.Message);}
    }
    private void InvalidateProjectSnapshots()
    {foreach(var snapshot in projectHistorySnapshots.Values)snapshot.MarkReleased();projectHistorySnapshots.Clear();}
}
