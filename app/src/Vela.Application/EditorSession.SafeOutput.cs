using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Vela.Contracts;
using Vela.Application.FullSave;
using Vela.Application.Tco;
namespace Vela.Application;

public sealed partial class EditorSession
{
    private readonly HashSet<TaskCompletionSource> safeOutputOperations=[];
    private TcoUploadVerdict? lastUploadVerdict;
    /// <summary>Gate verdict of the latest export/upload attempt (null when none was reached). There is no override, only "fall back
    /// and re-slice" and "close".</summary>
    public TcoUploadVerdict? LastUploadVerdict=>Volatile.Read(ref lastUploadVerdict);
    // Root Dispose calls this after closing admission/cancelling lifetime and before Worker shutdown.
    private Task WaitForSafeOutputCompletionAsync()
    {lock(disposeGate)return Task.WhenAll(safeOutputOperations.Select(x=>x.Task).ToArray());}

    private async Task<KernelResult<string>> ExportSafeGcodeCoreAsync(string outputPath,CancellationToken ct,SliceSnapshot? slice=null)
    {
        string? target=null;
        var outcome=await RunSafeOutputCoreAsync(slice,()=>
        {
            if(!FullSaveValidation.Absolute(outputPath))return new(ErrorCode.InvalidArgument,"An ordinary absolute output file path is required.");
            target=Path.GetFullPath(outputPath);
            lock(disposeGate)if(IsSafeOutputProtectedTarget(target))return new(ErrorCode.InvalidArgument,"Output overlaps a protected source or session asset.");
            return null;
        },(current,linked)=>new EditorSafeFileTransport(this,target!,current,linked),recordVerdict:true,ct);
        var result=outcome.Result;
        return new(result.ErrorCode,result.IsSuccess?target:null,result.Message);
    }

    /// <summary>Shared output route. <paramref name="expectedSlice"/> pins a previously captured slice (uploads);
    /// <paramref name="precheck"/> runs under the scene gate and may refuse.</summary>
    private async Task<SafeOutputOutcome> RunSafeOutputCoreAsync(SliceSnapshot? expectedSlice,Func<KernelResult?> precheck,
        Func<Func<SafeOutputBinding,bool>,CancellationToken,IControlledOutputTransport> transportFactory,bool recordVerdict,CancellationToken ct)
    {
        static SafeOutputOutcome Fail(ErrorCode code,string? message=null)=>new(new(code,message),null);
        TaskCompletionSource? operation;
        lock(disposeGate)
        {
            var admission=RegisterSnapshotOperation(ct,out operation);
            if(!admission.IsSuccess)return Fail(admission.ErrorCode,admission.Message);
            safeOutputOperations.Add(operation!);
        }
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(ct,lifetime.Token);
        bool entered=false;
        if(recordVerdict)Volatile.Write(ref lastUploadVerdict,null); // a verdict always belongs to the latest attempt
        try
        {
            await sceneGate.WaitAsync(linked.Token);entered=true;
            if(IsSlicing)return Fail(ErrorCode.Busy);
            if(precheck() is { } refused)return Fail(refused.ErrorCode,refused.Message);
            // No native/verified engine in a headless/default session is not output approval.
            var gate=await OutputValidatorAsync(linked.Token);
            if(gate.Value is not { } validatorGate)return Fail(gate.ErrorCode,gate.Message);
            if(worker.IsClosed)return Fail(ErrorCode.WorkerExited);
            // A captured slice (uploads) is sent while it is its plate's current result, whichever plate is shown.
            SliceSnapshot? Resolve()=>expectedSlice is null?CurrentSlice:CurrentSliceOfJob(expectedSlice.Preview.JobId);
            var slice=Resolve();
            if(slice is null)return expectedSlice is null?Fail(ErrorCode.InvalidArgument,"No current owned slice is available.")
                :Fail(ErrorCode.Cancelled,"The captured slice is no longer current.");
            if(expectedSlice is not null&&(slice.GcodePath!=expectedSlice.GcodePath||!ReferenceEquals(slice.TcoJob,expectedSlice.TcoJob)
                ||!ReferenceEquals(slice.FileJob,expectedSlice.FileJob)||!ReferenceEquals(slice.Preview.Warnings,expectedSlice.Preview.Warnings)))
                return Fail(ErrorCode.Cancelled,"The captured slice is no longer current.");
            if(slice.Preview.JobId==Guid.Empty)return Fail(ErrorCode.ProtocolMismatch,"Current source job identity is missing.");
            long length;string sha;
            await using(var held=new FileStream(slice.GcodePath,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.Asynchronous|FileOptions.SequentialScan))
            {length=held.Length;sha=Convert.ToHexString(await SHA256.HashDataAsync(held,linked.Token)).ToLowerInvariant();}
            var source=new TcoSliceIdentity(WorkerGeneration,SessionId,slice.SceneRevision,slice.GcodePath,sha,slice.Preview.JobId);
            // The retained job of this slice supplies the exact calibration bytes the slice used.
            var configuration=Document.Snapshot().ConfigurationJson;
            var fileJob=slice.Preview.FileJob;
            var tcoJob=slice.Preview.VerdictTcoJob;   // a SliceCore retained job never binds the verdict
            // the warnings of this very slice result (the one whose bytes are sent), never of another slice
            var binding=new SafeOutputBinding(source,length,validatorGate.Bridge,tcoJob,fileJob,slice.Preview.Warnings);
            bool Current(SafeOutputBinding check)
            {
                lock(disposeGate)return disposal is null&&!linked.IsCancellationRequested&&!worker.IsClosed&&!IsSlicing
                    &&MatchesCurrentSlice(check.Slice)&&ReferenceEquals(Resolve(),slice)
                    &&ReferenceEquals(check.TcoJob,tcoJob)&&ReferenceEquals(check.FileJob,fileJob)&&Document.Snapshot().ConfigurationJson==configuration;
            }
            var sink=transportFactory(Current,linked.Token);
            var service=validatorGate.Service(this,sink,Current);
            var outcome=await service.ValidateAndSendWithVerdictAsync(binding,linked.Token);
            if(recordVerdict)Volatile.Write(ref lastUploadVerdict,outcome.Verdict);
            return outcome;
        }
        catch(OperationCanceledException){return Fail(ErrorCode.Cancelled);}
        catch(ProjectInputException ex){return Fail(ex.ErrorCode,ex.Message);}
        catch(Exception ex)when(ex is IOException or UnauthorizedAccessException){return Fail(ErrorCode.IoError,ex.Message);}
        catch(Exception ex)when(ex is JsonException or InvalidOperationException or ArgumentException or FormatException)
        {return Fail(ErrorCode.ProtocolMismatch,ex.Message);}
        finally
        {
            if(entered)sceneGate.Release();
            lock(disposeGate)safeOutputOperations.Remove(operation!);
            CompleteSnapshotOperation(operation!);
        }
    }

    // The file validator the gate binds: with the reference Worker the hello EngineBridge; standalone SliceCore has none, so the gate
    // binds the SliceCore validator (an accepted version from hello plus the SHA-256 of its executable, which the validator run must
    // report again). Fail closed.
    private sealed record OutputValidatorGate(string Bridge,string? SliceCoreExecutable,bool Standalone,SafeOutputSdkIdentity Sdk)
    {
        public SafeOutputService Service(EditorSession owner,IControlledOutputTransport sink,Func<SafeOutputBinding,bool> current)=>
            new(Standalone?UnsupportedFileValidationProvider.Instance:new EditorSdkFileValidationProvider(owner),sink,current,Sdk,
                SliceCoreExecutable is { } sliceCore?new SliceCoreFileValidationProvider(sliceCore):null,Standalone?Bridge:null);
    }
    private async Task<KernelResult<OutputValidatorGate>> OutputValidatorAsync(CancellationToken ct)
    {
        if(SliceCore is not { Standalone:true } sliceCore)
            return WorkerGeneration==Guid.Empty||!ProjectWorkerProtocol.ValidDigest(EngineBridgeSha256)
                ?new(ErrorCode.Unsupported,null,"A current SDK file validator is unavailable.")
                :new(ErrorCode.Success,new(EngineBridgeSha256,SliceCoreUpload.Executable,false,new(EngineCoreManifestSha256,EngineBridgeSha256)));
        if(WorkerGeneration==Guid.Empty||launchOptions?.FrontWorker?.ExecutablePath is not { Length:>0 } path||!Path.IsPathFullyQualified(path))
            return new(ErrorCode.Unsupported,null,"A current SliceCore file validator is unavailable.");
        if(sliceCore.ValidatorVersion is not { } validator||sliceCore.RulesVersion is not { } rules||!SliceCoreFileValidationProvider.Accepts(validator,rules))
            return new(ErrorCode.ProtocolMismatch,null,$"SliceCore validator {sliceCore.ValidatorVersion}/{sliceCore.RulesVersion} is not an accepted version.");
        string executableSha;
        await using(var exe=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.Asynchronous|FileOptions.SequentialScan))
            executableSha=Convert.ToHexStringLower(await SHA256.HashDataAsync(exe,ct));
        return new(ErrorCode.Success,new(executableSha,path,true,new(null,executableSha)));
    }

    // Compares the written path and the protected paths both as written and with symbolic links / junctions resolved, so a
    // link cannot make an export overwrite the open project or this session's own files.
    private bool IsSafeOutputProtectedTarget(string target)
    {
        var scene=Document.Snapshot();var save=Document.SaveState;
        var slice=Volatile.Read(ref latestSlice);var preview=Volatile.Read(ref latestPreview);
        string?[] protectedPaths=[Document.OriginalSourcePath,scene.ProjectPath,scene.KernelInputPath,
            save.CurrentLocation,save.SavedInputPath,savedFullSaveInput?.Path,slice?.GcodePath,slice?.Preview.Path,preview?.Path,..PlateResultPaths()];
        var comparison=OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal;
        string lexical=Path.GetFullPath(target);string real=FullSaveValidation.ResolveLinkAliases(lexical);
        return protectedPaths.Any(path=>
        {
            if(string.IsNullOrWhiteSpace(path))return false;
            string guarded=Path.GetFullPath(path);
            if(guarded.Equals(lexical,comparison)||guarded.Equals(real,comparison))return true;
            string guardedReal=FullSaveValidation.ResolveLinkAliases(guarded);
            return guardedReal.Equals(lexical,comparison)||guardedReal.Equals(real,comparison);
        });
    }

    private sealed class EditorSdkFileValidationProvider(EditorSession owner):IFileValidationProvider
    {
        public async Task<KernelResult<SafeOutputNativeValidation>> ValidateAsync(SafeOutputValidationInput input,CancellationToken ct)
        {
            var b=input.Binding;string? calibration=input.CalibrationUtf8 is { } bytes?new UTF8Encoding(false,true).GetString(bytes.AsSpan()):null;
            string? calibrationSha=input.CalibrationUtf8 is null?null:b.CalibrationInputDigest;
            var request=new SdkTcoFileValidationInput(b.Slice.WorkerGeneration,b.Slice.SessionId,b.Slice.SourceSliceJobId,b.Slice.SceneRevision,
                b.Slice.OwnedGcodePath,b.Slice.GcodeSha256,b.FinalGcodeLength,b.ExpectedBridgeSha256,calibration,calibrationSha);
            var id=Guid.NewGuid();var response=await owner.worker.RequestNativeAsync("sdk-tco-file-validate",request,id,ct);
            if(response.RequestId!=id||!Enum.IsDefined(response.ErrorCode))return new(ErrorCode.ProtocolMismatch,null,"SDK file validation response identity differs.");
            if(response.ErrorCode!=ErrorCode.Success)return new(response.ErrorCode,null,response.Message);
            try
            {
                if(response.Data is not { } data)return new(ErrorCode.ProtocolMismatch,null,"SDK file validation payload is missing.");
                Unique(data);Exact(data,["binding","nativeStatus","module","finalGcodeSha256","finalGcodeLength","calibrationSha256","report"]);
                var bound=data.GetProperty("binding");Exact(bound,["workerGeneration","sessionId","sourceSliceJobId","sceneRevision","ownedGcodePath","gcodeSha256","finalGcodeLength","expectedBridgeSha256","calibrationJson","calibrationSha256"]);
                if(bound.GetProperty("workerGeneration").GetGuid()!=request.WorkerGeneration||bound.GetProperty("sessionId").GetGuid()!=request.SessionId
                    ||bound.GetProperty("sourceSliceJobId").GetGuid()!=request.SourceSliceJobId||bound.GetProperty("sceneRevision").GetInt64()!=request.SceneRevision
                    ||bound.GetProperty("ownedGcodePath").GetString()!=request.OwnedGcodePath||bound.GetProperty("gcodeSha256").GetString()!=request.GcodeSha256
                    ||bound.GetProperty("finalGcodeLength").GetInt64()!=request.FinalGcodeLength||bound.GetProperty("expectedBridgeSha256").GetString()!=request.ExpectedBridgeSha256
                    ||NullableText(bound.GetProperty("calibrationJson"))!=request.CalibrationJson||NullableText(bound.GetProperty("calibrationSha256"))!=request.CalibrationSha256)
                    return new(ErrorCode.ProtocolMismatch,null,"SDK file validation captured binding differs.");
                var module=data.GetProperty("module");Exact(module,["coreManifestSha256","bridgeSha256","abiVersion","actualModulePath","moduleGeneration","coreCommit"]);
                if(!Path.IsPathFullyQualified(module.GetProperty("actualModulePath").GetString()!)||module.GetProperty("moduleGeneration").GetGuid()==Guid.Empty
                    ||module.GetProperty("coreCommit").GetString() is not {Length:40})return new(ErrorCode.ProtocolMismatch,null,"Actual loaded native module metadata is incomplete.");
                var identity=new SafeOutputNativeModuleIdentity(module.GetProperty("coreManifestSha256").GetString()!,module.GetProperty("bridgeSha256").GetString()!,module.GetProperty("abiVersion").GetInt32());
                return new(ErrorCode.Success,new(input.Binding,identity,data.GetProperty("report"),data.GetProperty("finalGcodeSha256").GetString()!,
                    data.GetProperty("finalGcodeLength").GetInt64(),NullableText(data.GetProperty("calibrationSha256")),data.GetProperty("nativeStatus").GetInt32()));
            }
            catch(Exception ex)when(ex is JsonException or InvalidOperationException or FormatException or KeyNotFoundException or ArgumentException)
            {return new(ErrorCode.ProtocolMismatch,null,ex.Message);}
        }
        private static string? NullableText(JsonElement value)=>value.ValueKind==JsonValueKind.Null?null:value.ValueKind==JsonValueKind.String?value.GetString():throw new JsonException("Expected string or explicit null.");
        private static void Exact(JsonElement value,string[] keys)
        {if(value.ValueKind!=JsonValueKind.Object)throw new JsonException("Expected object.");var seen=new HashSet<string>(StringComparer.Ordinal);foreach(var p in value.EnumerateObject())if(!keys.Contains(p.Name,StringComparer.Ordinal)||!seen.Add(p.Name))throw new JsonException("Unknown or duplicate binding field.");if(seen.Count!=keys.Length)throw new JsonException("Incomplete binding.");}
        private static void Unique(JsonElement value,int depth=0)
        {if(depth>64)throw new JsonException("SDK response depth budget.");if(value.ValueKind==JsonValueKind.Object){var names=new HashSet<string>(StringComparer.Ordinal);foreach(var p in value.EnumerateObject()){if(!names.Add(p.Name))throw new JsonException("Duplicate SDK response field.");Unique(p.Value,depth+1);}}else if(value.ValueKind==JsonValueKind.Array)foreach(var v in value.EnumerateArray())Unique(v,depth+1);}
    }

    // Disk export: a slice with red warnings is written with the not-printable block appended; a failed append fails the export
    // and removes the staged copy.
    private sealed class EditorSafeFileTransport(EditorSession owner,string target,Func<SafeOutputBinding,bool> current,CancellationToken linked):IMarkedExportTransport
    {
        public async Task<KernelResult> SendAsync(SafeOutputValidatedOutput output,CancellationToken ct)
        {
            lock(owner.disposeGate)if(owner.IsSafeOutputProtectedTarget(target))return new(ErrorCode.InvalidArgument,"Output overlaps a protected source or session asset.");
            string temporary=target+"."+Guid.NewGuid().ToString("N")+".safe-export.partial";bool owned=false;
            KernelResult result;string? cleanupDiagnostic=null;
            try
            {
                await using(var staged=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,FileOptions.Asynchronous))
                {
                    owned=true;await output.HeldContent.CopyToAsync(staged,ct);
                    if(output.BlocksPrintMarker is { Length:>0 } marker)await staged.WriteAsync(Encoding.UTF8.GetBytes(marker),ct);
                    await staged.FlushAsync(ct);
                }
                if(owner.CheckpointObserver is { } observer)await observer(SessionCheckpoint.ExportStaged);
                bool published;
                lock(owner.disposeGate)
                {
                    if(owner.IsSafeOutputProtectedTarget(target))result=new(ErrorCode.InvalidArgument,"Output overlaps a protected source or session asset.");
                    else if(owner.disposal is not null||owner.lifetime.IsCancellationRequested||linked.IsCancellationRequested||!current(output.Binding))result=new(ErrorCode.Cancelled);
                    else
                    {
                        published=owner.Document.TryPublish(output.Binding.Slice.SceneRevision,()=>
                        {ct.ThrowIfCancellationRequested();linked.ThrowIfCancellationRequested();if(owner.IsSafeOutputProtectedTarget(target))throw new SafeOutputProtectedTargetException();if(!current(output.Binding))throw new OperationCanceledException("Source changed before output commit.");File.Move(temporary,target,overwrite:true);owned=false;});
                        result=published?new(ErrorCode.Success):new(ErrorCode.Cancelled,"Scene changed before output publication.");
                    }
                }
            }
            catch(SafeOutputProtectedTargetException){result=new(ErrorCode.InvalidArgument,"Output overlaps a protected source or session asset.");}
            catch(ProjectInputException ex){result=new(ex.ErrorCode,ex.Message);}
            catch(OperationCanceledException){result=new(ErrorCode.Cancelled);}
            catch(Exception ex)when(ex is IOException or UnauthorizedAccessException){result=new(ErrorCode.IoError,ex.Message);}
            finally
            {
                if(owned)try{File.Delete(temporary);}
                catch(Exception ex)when(ex is IOException or UnauthorizedAccessException)
                {cleanupDiagnostic="[SafeOutputCleanup] Owned stage could not be removed: "+temporary+". "+ex.Message;}
            }
            return cleanupDiagnostic is null?result:new(result.ErrorCode,
                string.IsNullOrEmpty(result.Message)?cleanupDiagnostic:result.Message+Environment.NewLine+cleanupDiagnostic);
        }
    }
    private sealed class SafeOutputProtectedTargetException:Exception{}
}
