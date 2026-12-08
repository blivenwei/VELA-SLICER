using Vela.Application.FullSave;
using Vela.Contracts;
namespace Vela.Application;

public sealed partial class ProjectSessionManager
{
    internal Func<ProjectSession,Task>? BeforeFullSaveObserver {get;set;}

    public Task<KernelResult> SaveFullProjectAsync(Guid sessionId,string targetPath,CancellationToken ct=default)
        =>ReserveAndSave(sessionId,targetPath,ct,(session,revision,target,token,commit)=>
            session.Editor.SaveFullProjectAsync(Guid.NewGuid(),revision,target,FullSaveOverwritePolicy.OverwriteAccepted,token,commit),handOver:true);

    public Task<KernelResult> SaveProjectAsync(Guid sessionId,string targetPath,CancellationToken ct=default)
        =>ReserveAndSave(sessionId,targetPath,ct,(session,revision,target,token,commit)=>
            session.Editor.SaveProjectAsync(revision,target,token,commit),handOver:true);

    public async Task<KernelResult<Snapmaker24ExportReport>> ExportSnapmaker24ProjectAsync(Guid sessionId,string targetPath,bool acceptAdjustments=false,CancellationToken ct=default,
        FilamentIdentityMode filamentIdentity=FilamentIdentityMode.Original)
    {
        Snapmaker24ExportReport? report=null;
        var result=await ReserveAndSave(sessionId,targetPath,ct,(session,revision,target,token,commit)=>
            session.Editor.SaveProjectAsync(revision,target,token,commit,new(acceptAdjustments,filamentIdentity),r=>report=r));
        return new(result.ErrorCode,report,result.Message);
    }

    internal delegate Task<KernelResult> SaveCall(ProjectSession session,long revision,string target,CancellationToken ct,Func<Func<bool>,bool> commit);
    /// <summary>A tab of a file's group saving to that file while another tab of the group holds it. The holder moves to
    /// <paramref name="Copy"/> (a fresh copy of the file as it was) before the write, and back if the write fails.</summary>
    private sealed record HandOver(ProjectSession Holder,InputMutation Mutation,long LocationGeneration,string Copy);
    internal Func<ProjectSession,Task>? BeforeHandOverObserver {get;set;}

    internal Task<KernelResult> ReserveAndSave(Guid sessionId,string targetPath,CancellationToken ct,SaveCall save,bool handOver=false)
    {
        if(ct.IsCancellationRequested)return Task.FromResult(new KernelResult(ErrorCode.Cancelled));
        if(sessionId==Guid.Empty||!ProjectWorkerProtocol.ValidPath(targetPath)||!Path.IsPathFullyQualified(targetPath)
            ||!Path.GetExtension(targetPath).Equals(".3mf",StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(new KernelResult(ErrorCode.InvalidArgument,"An absolute .3mf save target is required."));
        string target;
        try{target=Path.GetFullPath(targetPath);}
        catch(Exception ex)when(ex is ArgumentException or NotSupportedException)
        {return Task.FromResult(new KernelResult(ErrorCode.InvalidArgument,ex.Message));}
        if(ProjectCopies.IsCopy(target))return Task.FromResult(new KernelResult(ErrorCode.InvalidArgument,ProjectCopies.SaveTargetRefused));
        InputMutation mutation;long revision;HandOver? handing=null;
        lock(gate)
        {
            if(disposal is not null)return Task.FromResult(new KernelResult(ErrorCode.Cancelled));
            if(closeAdmissionHeld)return Task.FromResult(new KernelResult(ErrorCode.Busy,"Project close is in progress."));
            if(!sessions.TryGetValue(sessionId,out var session))return Task.FromResult(new KernelResult(ErrorCode.InvalidArgument));
            if(mutations.ContainsKey(sessionId))return Task.FromResult(new KernelResult(ErrorCode.Busy,"Session mutation is already pending."));
            ProjectSession? holder=null;
            if(handOver&&!PathComparer.Equals(session.SourcePath,target)&&PathComparer.Equals(GroupSource(session),target)
                &&sessions.Values.FirstOrDefault(x=>x.SessionId!=sessionId&&PathComparer.Equals(x.SourcePath,target)) is { } other
                &&!mutations.ContainsKey(other.SessionId))holder=other;
            var copy=holder is null?null:ProjectCopies.NewPath(ProjectCopies.NextNumber(Path.GetFileName(target),LiveCopyPaths(sessionId)),Path.GetFileName(target));
            var reserved=new[]{session.SourcePath,target,copy}.Where(x=>x is not null).Select(x=>x!).Distinct(PathComparer).ToArray();
            if(reserved.Any(path=>pending.ContainsKey(path)||reservations.ContainsKey(path)
                ||sessions.Values.Any(x=>x.SessionId!=sessionId&&x!=holder&&PathComparer.Equals(x.SourcePath,path))))
                return Task.FromResult(new KernelResult(ErrorCode.Busy,"Save location is already owned or reserved."));
            revision=session.Snapshot.Revision;
            mutation=new(session,reserved,new(TaskCreationOptions.RunContinuationsAsynchronously));
            mutations.Add(sessionId,mutation);foreach(var path in reserved)reservations.Add(path,mutation);
            if(holder is not null)
            {
                // The holder cannot save, open, restore or close-commit while its file changes hands.
                var held=new InputMutation(holder,[],new(TaskCreationOptions.RunContinuationsAsynchronously));
                mutations.Add(holder.SessionId,held);
                handing=new(holder,held,holder.Editor.Document.SaveState.LocationGeneration,copy!);
            }
        }
        _=SaveFullProjectCore(mutation,revision,target,ct,save,handing);
        return mutation.Completion.Task;
    }

    /// <summary>Whether two files have the same bytes; any read failure counts as different (keep the copy).</summary>
    private static async Task<bool> SameBytesAsync(string a,string b)
    {
        try
        {
            if(new FileInfo(a).Length!=new FileInfo(b).Length)return false;
            byte[] first,second;
            await using(var stream=new FileStream(a,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))
                first=await System.Security.Cryptography.SHA256.HashDataAsync(stream);
            await using(var stream=new FileStream(b,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))
                second=await System.Security.Cryptography.SHA256.HashDataAsync(stream);
            return first.AsSpan().SequenceEqual(second);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){return false;}
    }

    private async Task SaveFullProjectCore(InputMutation mutation,long revision,string target,CancellationToken caller,SaveCall save,HandOver? handOver=null)
    {
        KernelResult result=new(ErrorCode.InternalError);
        var relocated=false;
        try
        {
            using var linked=CancellationTokenSource.CreateLinkedTokenSource(caller,lifetime.Token,mutation.Session.InputLifetime.Token);
            if(BeforeFullSaveObserver is{} observer)await observer(mutation.Session);
            linked.Token.ThrowIfCancellationRequested();
            if(handOver is not null)
            {
                var copied=await CopyFileAsync(target,handOver.Copy,linked.Token);
                if(!copied.IsSuccess){result=copied;return;}
                lock(gate)
                {
                    relocated=handOver.Holder.Editor.Document.TryRelocate(handOver.LocationGeneration,handOver.Copy);
                    if(relocated)copyOrigins[handOver.Holder.SessionId]=target;
                }
                if(!relocated){result=new(ErrorCode.Busy,"The other tab of this file changed; try again.");return;}
                if(BeforeHandOverObserver is{} handed)await handed(mutation.Session);
                linked.Token.ThrowIfCancellationRequested();
            }
            result=await save(mutation.Session,revision,target,linked.Token,CommitWhileOwned);

            bool CommitWhileOwned(Func<bool> commit)
            {
                // Close/dispose removes the manager owner under this same gate. It cannot cross the final publish.
                lock(gate)
                {
                    if(disposal is not null||linked.IsCancellationRequested
                        ||!sessions.TryGetValue(mutation.Session.SessionId,out var owned)||!ReferenceEquals(owned,mutation.Session)
                        ||!mutations.TryGetValue(owned.SessionId,out var changing)||!ReferenceEquals(changing,mutation))return false;
                    return commit();
                }
            }
        }
        catch(OperationCanceledException){result=new(ErrorCode.Cancelled);}
        catch(Exception ex)when(ex is IOException or UnauthorizedAccessException){result=new(ErrorCode.IoError,ex.Message);}
        catch(Exception ex){result=new(ErrorCode.InternalError,ex.Message);}
        finally
        {
            if(handOver is not null)
            {
                var keepCopy=relocated;
                // A failed save gives the file back only when the file still holds exactly what the copy holds: after a failure past the
                // write (digest, restore input, commit) the new bytes stay and the holder stays on the copy (unsaved), so nothing is lost.
                var untouched=relocated&&!result.IsSuccess&&await SameBytesAsync(target,handOver.Copy);
                lock(gate)
                {
                    if(untouched&&handOver.Holder.Editor.Document.TryRelocate(checked(handOver.LocationGeneration+1),target))
                    {copyOrigins.Remove(handOver.Holder.SessionId);keepCopy=false;}
                    if(mutations.TryGetValue(handOver.Holder.SessionId,out var held)&&ReferenceEquals(held,handOver.Mutation))mutations.Remove(handOver.Holder.SessionId);
                    handOver.Mutation.Completion.TrySetResult(result);
                }
                if(!keepCopy)DeleteCopyFolder(Path.GetDirectoryName(handOver.Copy)!);
            }
            CompleteHistoryMutation(mutation,result,false);
        }
    }
}
