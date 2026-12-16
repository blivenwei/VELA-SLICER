using Vela.Contracts;
using System.Security.Cryptography;
namespace Vela.Application.FullSave;

/// <summary>Owned full-project save transaction; default cannot manufacture native writer capability.</summary>
public sealed class FullSaveTransactionService : IAsyncDisposable
{
    private readonly IFullSaveBackend? backend;
    private readonly FullSaveCommit? commit;
    private readonly ProjectInputLimits limits=new();
    private readonly object gate=new();
    private readonly CancellationTokenSource lifetime=new();
    private TaskCompletionSource? active;
    private Task? disposal;
    private bool closing;
    internal Func<FullSaveCheckpoint,Task>? CheckpointObserver {get;set;}
    public FullSaveTransactionService() { }
    internal FullSaveTransactionService(IFullSaveBackend backend,FullSaveCommit commit)
    {this.backend=backend??throw new ArgumentNullException(nameof(backend));this.commit=commit??throw new ArgumentNullException(nameof(commit));}
    public Task<KernelResult<FullSaveReceipt>> SaveAsync(FullSaveRequest request,CancellationToken ct=default)
    {
        if(ct.IsCancellationRequested)return Task.FromResult(new KernelResult<FullSaveReceipt>(ErrorCode.Cancelled,null));
        TaskCompletionSource operation;
        lock(gate)
        {
            if(closing)return Task.FromResult(new KernelResult<FullSaveReceipt>(ErrorCode.Cancelled,null));
            if(active is not null)return Task.FromResult(new KernelResult<FullSaveReceipt>(ErrorCode.Busy,null));
            if(backend is null)return Task.FromResult(new KernelResult<FullSaveReceipt>(ErrorCode.Unsupported,null,"No complete native writer backend is connected."));
            operation=new(TaskCreationOptions.RunContinuationsAsynchronously);active=operation;
        }
        return RunAsync(request,ct,operation);
    }
    private async Task<KernelResult<FullSaveReceipt>> RunAsync(FullSaveRequest request,CancellationToken caller,TaskCompletionSource operation)
    {
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(caller,lifetime.Token);var ct=linked.Token;
        string? stage=null,reservationPath=null;FileStream? reservation=null;
        FullSaveNativePrepared? prepared=null;FullSaveOwnedInput? owned=null;
        var guards=new List<FileStream>();var warnings=new List<string>(8);bool committed=false,published=false;
        FullSaveReceipt? receipt=null;
        try
        {
            var admitted=FullSaveValidation.ValidateRequest(request);if(!admitted.IsSuccess)return new(admitted.ErrorCode,null,admitted.Message);
            request=request with{InputEntries=Array.AsReadOnly(request.InputEntries.ToArray()),ProtectedOwnedPaths=Array.AsReadOnly((request.ProtectedOwnedPaths??[]).ToArray())};
            if(request.OverwritePolicy==FullSaveOverwritePolicy.RequireUnchanged)
                return new(ErrorCode.Unsupported,null,"This filesystem publisher does not provide cross-process target compare-and-swap.");
            var capability=backend!.ValidateCapability(request.Binding);
            if(!capability.IsSuccess)return new(capability.ErrorCode,null,capability.Message);
            if(!Path.GetExtension(request.SourceOwnedInputPath).Equals(".3mf",StringComparison.OrdinalIgnoreCase))
                return new(ErrorCode.Unsupported,null,"This full-save transaction requires an owned 3MF source archive.");
            // Publication is one same-folder rename: Windows MoveFileEx(REPLACE_EXISTING) on a local volume (UNC shares refused);
            // macOS / Linux rename(2), atomic on APFS and the usual local file systems (File.Move with overwrite is rename(2) there).
            if(OperatingSystem.IsWindows()&&request.TargetPath.StartsWith("\\\\",StringComparison.Ordinal))
                return new(ErrorCode.Unsupported,null,"Full-save publication requires the verified local Windows path contract.");
            if(!OperatingSystem.IsWindows()&&!OperatingSystem.IsMacOS()&&!OperatingSystem.IsLinux())
                return new(ErrorCode.Unsupported,null,"Full-save publication has no verified rename contract on this system.");
            // The target's folders are the user's choice and are not checked for links (original slicer: no such check);
            // the stage beside it is checked as a file below, the owned inputs keep the full ancestry check.
            foreach(var path in new[]{request.SourceOwnedInputPath}.Concat(request.ProtectedOwnedPaths!).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                FullSaveValidation.RejectReparsePath(path);
                guards.Add(new(path,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.Asynchronous));
            }
            if(guards[0].Length>limits.MaximumFileBytes)return new(ErrorCode.Unsupported,null,"Owned source exceeds byte budget.");
            var sourceHash=Convert.ToHexStringLower(await SHA256.HashDataAsync(guards[0],ct).ConfigureAwait(false));
            if(!string.Equals(sourceHash,request.Binding.SourceSha256,StringComparison.OrdinalIgnoreCase))return new(ErrorCode.ProtocolMismatch,null,"Owned source no longer matches its native binding.");
            // Public request inventories are claims, not trust anchors: stream the actual
            // guarded source ZIP before any staging/native work and bind every entry.
            var sourceArchive=await Task.Run(()=>SafeProjectArchive.InspectAsync(request.SourceOwnedInputPath,limits,ct),ct).ConfigureAwait(false);
            var sourceInventory=FullSaveValidation.ValidateSourceInventory(request.InputEntries,sourceArchive.Entries);
            if(!sourceInventory.IsSuccess)return new(sourceInventory.ErrorCode,null,sourceInventory.Message);
            ct.ThrowIfCancellationRequested();
            var staged=Path.Combine(Path.GetDirectoryName(request.TargetPath)!,Path.GetFileName(request.TargetPath)+".fullsave-"+Guid.NewGuid().ToString("N")+".3mf");
            // Reserve ownership independently of the data file: native wbx/CreateNew
            // must see an absent stage. Never delete an existing stage to satisfy it.
            var reserved=staged+".reserve";
            reservation=new FileStream(reserved,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.Read,4096,FileOptions.Asynchronous);
            reservationPath=reserved;stage=staged;
            await reservation.WriteAsync(System.Text.Encoding.UTF8.GetBytes(request.Binding.RequestId.ToString("N")),ct).ConfigureAwait(false);
            await reservation.FlushAsync(ct).ConfigureAwait(false);
            // Never cancellation-WaitAsync this task: accepted native work owns assets until its actual terminal.
            var writer=await backend.PrepareWriterTerminalAsync(request.Binding,stage,ct).ConfigureAwait(false);
            prepared=writer.Value;
            if(!writer.IsSuccess)return new(writer.ErrorCode,null,writer.Message);
            if(prepared is null||prepared.Binding!=request.Binding||prepared.DraftId==Guid.Empty||prepared.Lease is null||!prepared.WriterTerminal)
                return new(ErrorCode.ProtocolMismatch,null,"Writer did not return an exact owned terminal draft.");
            ct.ThrowIfCancellationRequested();FullSaveValidation.RejectReparseLeaf(stage);
            var archive=await Task.Run(()=>SafeProjectArchive.InspectAsync(stage,limits,ct),ct).ConfigureAwait(false);
            if(!archive.Entries.Any(x=>x.Path=="3D/3dmodel.model")||!archive.Entries.Any(x=>x.Path=="Metadata/project_settings.config")
                ||archive.Metadata.Kind==ProjectInputKind.Geometry3Mf||archive.Metadata.HasTrailingSettingsContent)
                return new(ErrorCode.Unsupported,null,"Writer output is not a complete editable project archive.");
            var stageHash=await HashFileAsync(stage,ct).ConfigureAwait(false);
            await Checkpoint(FullSaveCheckpoint.ArchiveValidated).ConfigureAwait(false);ct.ThrowIfCancellationRequested();
            var reopened=await backend.ReopenCompareAsync(prepared,stageHash,archive.Entries,ct).ConfigureAwait(false);
            if(!reopened.IsSuccess)return new(reopened.ErrorCode,null,reopened.Message);
            var proof=FullSaveValidation.ValidateReceipt(request,prepared,stageHash,archive.Entries,reopened.Value);
            if(!proof.IsSuccess)return new(proof.ErrorCode,null,proof.Message);
            var nativeReceipt=reopened.Value! with{VerifiedDomains=Array.AsReadOnly(reopened.Value!.VerifiedDomains.ToArray()),Entries=Array.AsReadOnly(reopened.Value.Entries.ToArray())};
            await Checkpoint(FullSaveCheckpoint.ReopenedCompared).ConfigureAwait(false);ct.ThrowIfCancellationRequested();
            owned=await FullSaveOwnedInput.CreateAsync(stage,limits.MaximumFileBytes,ct).ConfigureAwait(false);
            if(!string.Equals(owned.Sha256,stageHash,StringComparison.OrdinalIgnoreCase))return new(ErrorCode.ProtocolMismatch,null,"Staging bytes changed after native comparison.");
            var candidate=new FullSaveCommitCandidate(request.Binding,request.TargetPath,owned,nativeReceipt,archive.Metadata,archive.Entries,request.OverwritePolicy,request.AcceptedTargetStamp);
            receipt=new(candidate,warnings); // Prepare receipt/ownership before any target file changes.
            await Checkpoint(FullSaveCheckpoint.ReadyToCommit).ConfigureAwait(false);ct.ThrowIfCancellationRequested();
            if(!string.Equals(await HashFileAsync(stage,ct).ConfigureAwait(false),stageHash,StringComparison.OrdinalIgnoreCase))return new(ErrorCode.ProtocolMismatch,null,"Staging bytes changed before publication.");
            var accepted=commit!(candidate,()=>
            {
                if(published)throw new InvalidOperationException("The full-save publisher can execute only once.");
                ct.ThrowIfCancellationRequested();
                File.Move(stage,request.TargetPath,overwrite:true);published=true;
            });
            if(!accepted)
            {
                if(published)throw new InvalidOperationException("Commit rejected after publishing the target.");
                return new(ErrorCode.Cancelled,null,"Scene/session/location binding changed before save commit.");
            }
            if(!published)return new(ErrorCode.ProtocolMismatch,null,"Commit callback accepted without publishing the target.");
            committed=true;
            // Cancellation after the file publication point does not undo bytes or alter Success.
            return new(ErrorCode.Success,receipt);
        }
        catch(OperationCanceledException){return new(ErrorCode.Cancelled,null);}
        catch(ProjectInputException ex){return new(ex.ErrorCode,null,ex.Message);}
        catch(InvalidDataException ex){return new(ErrorCode.ImportFailed,null,ex.Message);}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){return new(ErrorCode.IoError,null,ex.Message);}
        catch(Exception ex) when(ex is ArgumentException or NotSupportedException){return new(ErrorCode.InvalidArgument,null,ex.Message);}
        catch(Exception ex){return new(ErrorCode.InternalError,null,(published?"Trusted commit callback violated the post-publication contract. ":"")+ex.Message);}
        finally
        {
            try
            {
                if(!committed)try{owned?.Dispose();}catch(Exception ex){warnings.Add("Saved input release: "+ex.Message);}
                if(prepared?.Lease is { } lease)try{await lease.DisposeAsync().ConfigureAwait(false);}catch(Exception ex){warnings.Add("Native draft release: "+ex.Message);}
                if(reservation is not null)try{await reservation.DisposeAsync().ConfigureAwait(false);}catch(Exception ex){warnings.Add("Staging reservation release: "+ex.Message);}
                foreach(var guard in guards)try{guard.Dispose();}catch(Exception ex){warnings.Add("Source guard release: "+ex.Message);}
                if(stage is not null){Cleanup(stage+".tmp",warnings);Cleanup(stage,warnings);}
                if(reservationPath is not null)Cleanup(reservationPath,warnings);
            }
            finally{lock(gate){if(ReferenceEquals(active,operation))active=null;operation.TrySetResult();}}
        }
    }
    private Task Checkpoint(FullSaveCheckpoint point)=>CheckpointObserver?.Invoke(point)??Task.CompletedTask;
    private static async Task<string> HashFileAsync(string path,CancellationToken ct)
    {
        await using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.Asynchronous);
        if(file.Length>8L<<30)throw new ProjectInputException(ErrorCode.Unsupported,"Staging exceeds file byte budget.");
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(file,ct).ConfigureAwait(false));
    }
    private static void Cleanup(string path,List<string> warnings)
    {try{File.Delete(path);}catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){warnings.Add("Owned staging cleanup: "+ex.Message);System.Diagnostics.Trace.WriteLine(warnings[^1]);}}
    public ValueTask DisposeAsync()
    {
        TaskCompletionSource completion;Task? pending;
        lock(gate)
        {
            if(disposal is not null)return new(disposal);
            closing=true;completion=new(TaskCreationOptions.RunContinuationsAsynchronously);disposal=completion.Task;pending=active?.Task;
        }
        // Cancellation may execute arbitrary registrations synchronously. Never invoke
        // them while holding the admission lock (Monitor reentrancy does not help another thread).
        _=DisposeCore(pending,completion);return new(completion.Task);
    }
    private async Task DisposeCore(Task? pending,TaskCompletionSource completion)
    {
        Exception? cancellationFailure=null;
        try{lifetime.Cancel();}catch(Exception ex){cancellationFailure=ex;}
        try
        {
            if(pending is not null)await pending.ConfigureAwait(false);
            lifetime.Dispose();
            if(cancellationFailure is null)completion.TrySetResult();else completion.TrySetException(cancellationFailure);
        }
        catch(Exception ex){completion.TrySetException(ex);}
    }
}
internal enum FullSaveCheckpoint { ArchiveValidated,ReopenedCompared,ReadyToCommit }
