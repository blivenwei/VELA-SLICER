using System.Security.Cryptography;
using System.Text.Json;
using Vela.Contracts;
using Vela.Application.FullSave;
namespace Vela.Application;

// "Save project" / "Save project as" in both modes: model mode replays the Document on a fresh native context, complete-project
// mode saves at the authority's native revision. Native writes next to the target, reopens and compares, then renames: a failure
// leaves the target as it was.
public sealed partial class EditorSession
{
    private TaskCompletionSource? projectSaveCompletion;

    public KernelResult GetProjectSaveAvailability()
    {
        lock(disposeGate)
        {
            if(disposal is not null)return new(ErrorCode.Cancelled);
            if(projectSaveCompletion is not null||fullSaveCompletion is not null||IsSlicing)return new(ErrorCode.Busy);
            return ProjectSaveAdmission(Document.Snapshot());
        }
    }

    private static KernelResult ProjectSaveAdmission(SceneSnapshot scene)
    {
        if(scene.ProjectAuthority is{} authority)
            return authority.PublishedSceneRevision==scene.Revision?new(ErrorCode.Success):new(ErrorCode.Cancelled,"Native authority is not current.");
        if(scene.KernelInputPath is null||scene.Geometry is null)return new(ErrorCode.InvalidArgument,"There is no model to save.");
        if(scene.Presets is null)return new(ErrorCode.Unsupported,"Select a printer, process and filaments before saving the project.");
        return new(ErrorCode.Success);
    }

    public async Task<KernelResult> SaveProjectAsync(string targetPath,CancellationToken ct=default)
    {
        // The file holds what is shown: pending moves first, then the revision is read.
        var synchronised=await FlushTransformsAsync(ct);
        if(!synchronised.IsSuccess)return synchronised;
        return await SaveProjectAsync(Document.Revision,targetPath,ct);
    }

    internal async Task<KernelResult> SaveProjectAsync(long expectedRevision,string targetPath,CancellationToken ct,
        Func<Func<bool>,bool>? commitCoordinator=null, Snapmaker24ExportOptions? compatibility=null,
        Action<Snapmaker24ExportReport>? exportReport=null)
    {
        if(ct.IsCancellationRequested)return new(ErrorCode.Cancelled);
        if(expectedRevision<0||!ProjectSaveProtocol.ValidTarget(targetPath))return new(ErrorCode.InvalidArgument,"An absolute .3mf save target is required.");
        var target=Path.GetFullPath(targetPath);
        if(ProjectCopies.IsCopy(target))return new(ErrorCode.InvalidArgument,ProjectCopies.SaveTargetRefused);
        TaskCompletionSource? operation;
        lock(disposeGate)
        {
            if(disposal is not null)return new(ErrorCode.Cancelled);
            if(projectSaveCompletion is not null||fullSaveCompletion is not null)return new(ErrorCode.Busy,"A save is already pending.");
            var admitted=RegisterSnapshotOperation(ct,out operation);if(!admitted.IsSuccess)return admitted;
            projectSaveCompletion=operation;
        }
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(ct,lifetime.Token);
        var entered=false;string? paintInput=null;List<PlateThumbnailFile>? thumbnails=null;
        FullSaveOwnedInput? recoveryInput=null,oldSaved=null;
        try
        {
            await sceneGate.WaitAsync(linked.Token);entered=true;
            var scene=Document.Snapshot();var savedState=Document.SaveState;
            if(compatibility is not null&&new[]{scene.ProjectPath,savedState.CurrentLocation,savedState.SavedInputPath}
                .Where(x=>x is not null).Any(x=>Path.GetFullPath(x!).Equals(target,OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal)))
                return new(ErrorCode.InvalidArgument,"A compatibility export must use a different file from the current project.");
            if(scene.Revision!=expectedRevision)return new(ErrorCode.Cancelled,"Scene changed before the save started.");
            if(IsSlicing)return new(ErrorCode.Busy);
            var admission=ProjectSaveAdmission(scene);if(!admission.IsSuccess)return admission;
            WorkerResponse saved;
            if(scene.ProjectAuthority is{} authority)
                saved=await worker.RequestAsync(ProjectSaveProtocol.ProjectSave,
                    new ProjectSaveInput(SessionId,authority.AuthorityId,authority.NativeRevision,target,Overwrite:true,Compatibility:compatibility,ColourSource:scene.ColourSource),linked.Token);
            else
            {
                // The Worker replaces its native context with the Document's model: native follows on success, and is re-imported otherwise.
                Volatile.Write(ref nativeModelDiverged,true);
                // Paint as a slice replays it: an empty map too, it clears the input file's paint.
                if(scene.Paint is not null)
                {
                    paintInput=PaintTempPath(".json");
                    await using(var file=File.Create(paintInput))scene.Paint.Write(file);
                }
                if(SliceCore?.Handling(ProjectSaveProtocol.ModelSave) is "self" or "partial")
                    thumbnails=await Task.Run(()=>WritePlateThumbnails(scene),linked.Token);
                saved=await worker.RequestAsync(ProjectSaveProtocol.ModelSave,new ModelProjectSaveInput(scene.KernelInputPath!,scene.ConfigurationJson,
                    scene.Presets!.Request,target,Overwrite:true,ObjectConfigs:scene.ObjectFilaments?.ToEdits(),PaintPath:paintInput,AllPlates:IsModelMultiPlate(scene),Compatibility:compatibility,ColourSource:scene.ColourSource,
                    PlateThumbnails:thumbnails),linked.Token);
                if(saved.ErrorCode==ErrorCode.Success)
                {
                    nativeKernelInputPath=scene.KernelInputPath;nativeObjectFilaments=scene.ObjectFilaments;
                    nativePaint=scene.Paint;nativePaintCurrent=true;
                    Volatile.Write(ref nativeModelDiverged,false);
                }
                else nativePaintCurrent=false;
            }
            if(compatibility is not null)
            {
                if(saved.Data is { } data)
                {
                    var report=data.Deserialize<Snapmaker24ExportReport>(WorkerProtocol.JsonOptions)
                        ?? throw new JsonException("Compatibility export omitted its report.");
                    if(saved.ErrorCode==ErrorCode.Success&&!report.Exported)throw new JsonException("Compatibility export was not published.");
                    exportReport?.Invoke(report);
                }
                else if(saved.ErrorCode==ErrorCode.Success)throw new JsonException("Compatibility export omitted its report.");
                // Export does not publish a document save location, content key or clean state.
                return new(saved.ErrorCode,saved.Message);
            }
            if(saved.ErrorCode!=ErrorCode.Success)return new(saved.ErrorCode,saved.Message);
            string digest;
            await using(var stream=new FileStream(target,FileMode.Open,FileAccess.Read,FileShare.Read))
                digest=Convert.ToHexStringLower(await SHA256.HashDataAsync(stream,lifetime.Token));
            // A complete project's native edits cannot be replayed from its original input: retain the verified saved bytes, not the user file.
            if(scene.ProjectAuthority is not null)
            {
                recoveryInput=await FullSaveOwnedInput.CreateAsync(target,new ProjectInputLimits().MaximumFileBytes,lifetime.Token);
                if(recoveryInput.Sha256!=digest)return new(ErrorCode.IoError,"Saved project changed while preparing its recovery archive.");
            }
            bool CommitEditor()
            {
                lock(disposeGate)
                {
                    if(disposal is not null)return false;
                    if(!Document.TryCommitSave(scene.Revision,scene.ContentKey,savedState.LocationGeneration,target,digest,recoveryInput?.Path??target,()=>{}))return false;
                    if(recoveryInput is not null){oldSaved=savedFullSaveInput;savedFullSaveInput=recoveryInput;recoveryInput=null;}
                    return true;
                }
            }
            var committed=commitCoordinator is null?CommitEditor():commitCoordinator(CommitEditor);
            return committed?new(ErrorCode.Success)
                :new(ErrorCode.Cancelled,"The project file was written, but the scene changed while saving; it is still marked as modified.");
        }
        catch(OperationCanceledException){return new(ErrorCode.Cancelled);}
        catch(ObjectDisposedException ex){return new(ErrorCode.WorkerExited,ex.Message);}
        catch(Exception ex)when(ex is IOException or UnauthorizedAccessException){return new(ErrorCode.IoError,ex.Message);}
        catch(Exception ex)when(ex is JsonException or InvalidOperationException or ArgumentException)
        {return new(ErrorCode.ProtocolMismatch,ex.Message);}
        finally
        {
            recoveryInput?.Dispose();oldSaved?.Dispose();
            if(paintInput is not null)TryDelete(paintInput);
            foreach(var picture in thumbnails??[])TryDelete(picture.Path);
            if(entered)sceneGate.Release();
            lock(disposeGate){if(ReferenceEquals(projectSaveCompletion,operation))projectSaveCompletion=null;}
            CompleteSnapshotOperation(operation!);
        }
    }

    /// <summary>One PNG per plate: a multi-plate model draws each plate's members, a single plate the whole model.</summary>
    private static List<PlateThumbnailFile> WritePlateThumbnails(SceneSnapshot scene)
    {
        var meshes=(scene.Geometry?.Meshes??[]).Where(m=>m.IsModelPart).ToArray();   // thumbnails: parts only
        var plates=ReadPlates(scene);
        var groups=plates.Count>1
            ?plates.Select(p=>(p.Index,(IReadOnlyList<RenderMesh>)meshes.Where(m=>p.Members.Contains(new PlateMember(m.ObjectIndex,m.InstanceIndex))).ToArray()))
            :[(0,meshes)];
        var written=new List<PlateThumbnailFile>();
        try
        {
            foreach(var (plate,members) in groups)
            {
                var path=Vela.Contracts.AppTemp.NewFilePath("vela-plate-", ".png");
                written.Add(new(plate,path));
                File.WriteAllBytes(path,Thumbnails.PlateThumbnail.RenderPng(members));
            }
            return written;
        }
        catch
        {
            foreach(var picture in written)TryDelete(picture.Path);
            throw;
        }
    }

    public async Task<KernelResult<Snapmaker24ExportReport>> ExportSnapmaker24ProjectAsync(string path,bool acceptAdjustments=false,CancellationToken ct=default,
        FilamentIdentityMode filamentIdentity=FilamentIdentityMode.Original)
    {
        Snapmaker24ExportReport? report=null;
        var result=await SaveProjectAsync(Document.Revision,path,ct,compatibility:new(acceptAdjustments,filamentIdentity),exportReport:r=>report=r);
        return new(result.ErrorCode,report,result.Message);
    }
}
