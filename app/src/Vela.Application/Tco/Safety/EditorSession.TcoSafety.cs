using System.Collections.Immutable;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Vela.Application.Tco;
using Vela.Application.Tco.Safety;
using Vela.Contracts;
using Vela.Contracts.Tco;
namespace Vela.Application;

// Safety rails on the editor: validation-only run of the upload gate, the fallback re-slice host and the diagnostic bundle inputs.
// Nothing here sends or publishes G-code.
public sealed partial class EditorSession
{
    private TcoFallbackService? tcoFallback;
    private Func<CancellationToken,Task<KernelResult>>? tcoFallbackReslicer;

    public TcoFallbackService TcoFallback=>LazyInitializer.EnsureInitialized(ref tcoFallback,()=>new TcoFallbackService(new EditorTcoFallbackHost(this)));

    /// <summary>Slice step of the fallback. Default: <see cref="SliceForPreviewAsync"/>; the desktop sets its UI slice here.</summary>
    public Func<CancellationToken,Task<KernelResult>>? TcoFallbackReslicer
    { get=>Volatile.Read(ref tcoFallbackReslicer); set=>Volatile.Write(ref tcoFallbackReslicer,value); }

    /// <summary>Switches the fallback turned off, with their off values. Whatever composes the u1tco_* slice overrides must apply these last
    /// so later slices keep them off.</summary>
    public ImmutableSortedDictionary<string,string> TcoFallbackOverrides=>tcoFallback is not { } service
        ?ImmutableSortedDictionary<string,string>.Empty.WithComparers(StringComparer.Ordinal)
        :service.ForcedOff.ToImmutableSortedDictionary(k=>k,k=>TcoSwitchCatalog.Builtin.Find(k)?.OffValue??"0",StringComparer.Ordinal);

    public async Task<KernelResult<ImmutableSortedDictionary<string,string>>> ReadCurrentSliceTcoSwitchesAsync(CancellationToken ct=default)
    {
        if(CurrentSlice is not { } slice)return new(ErrorCode.InvalidArgument,null,"No current owned slice is available.");
        try
        {
            var head=await TcoGcodeHead.ReadAsync(slice.GcodePath,ct).ConfigureAwait(false);
            if(!ReferenceEquals(CurrentSlice,slice))return new(ErrorCode.Cancelled,null,"Slice changed while reading its switches.");
            return TcoSwitchLine.Parse(head.SwitchLine);
        }
        catch(OperationCanceledException){return new(ErrorCode.Cancelled,null);}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){return new(ErrorCode.IoError,null,ex.Message);}
    }

    /// <summary>Runs the full upload gate (same native provider as export) on the current slice and returns its verdict. Nothing is
    /// written or sent.</summary>
    public async Task<KernelResult<TcoUploadVerdict>> ValidateCurrentTcoSliceAsync(CancellationToken ct=default)
    {
        TaskCompletionSource? operation;
        lock(disposeGate)
        {
            var admission=RegisterSnapshotOperation(ct,out operation);
            if(!admission.IsSuccess)return new(admission.ErrorCode,null,admission.Message);
            safeOutputOperations.Add(operation!);
        }
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(ct,lifetime.Token);
        bool entered=false;
        try
        {
            await sceneGate.WaitAsync(linked.Token);entered=true;
            if(IsSlicing)return new(ErrorCode.Busy,null);
            var gate=await OutputValidatorAsync(linked.Token);
            if(gate.Value is not { } validatorGate)return new(gate.ErrorCode,null,gate.Message);
            if(worker.IsClosed)return new(ErrorCode.WorkerExited,null);
            var slice=CurrentSlice;if(slice is null)return new(ErrorCode.InvalidArgument,null,"No current owned slice is available.");
            if(slice.Preview.JobId==Guid.Empty)return new(ErrorCode.ProtocolMismatch,null,"Current source job identity is missing.");
            long length;string sha;
            await using(var held=new FileStream(slice.GcodePath,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.Asynchronous|FileOptions.SequentialScan))
            {length=held.Length;sha=Convert.ToHexStringLower(await SHA256.HashDataAsync(held,linked.Token));}
            var source=new TcoSliceIdentity(WorkerGeneration,SessionId,slice.SceneRevision,slice.GcodePath,sha,slice.Preview.JobId);
            var configuration=Document.Snapshot().ConfigurationJson;
            var fileJob=slice.Preview.FileJob;   // SliceCore-produced slice: the Application-held binding instead
            var tcoJob=slice.Preview.VerdictTcoJob;   // a SliceCore retained job never binds the verdict
            // the warnings of this very slice result (the one whose bytes are sent), never of another slice
            var binding=new SafeOutputBinding(source,length,validatorGate.Bridge,tcoJob,fileJob,slice.Preview.Warnings);
            bool Current(SafeOutputBinding check)
            {
                lock(disposeGate)return disposal is null&&!linked.IsCancellationRequested&&!worker.IsClosed&&!IsSlicing
                    &&MatchesCurrentSlice(check.Slice)&&ReferenceEquals(CurrentSlice,slice)
                    &&ReferenceEquals(check.TcoJob,tcoJob)&&ReferenceEquals(check.FileJob,fileJob)&&Document.Snapshot().ConfigurationJson==configuration;
            }
            var service=validatorGate.Service(this,ValidationOnlyTransport.Instance,Current);
            var outcome=await service.ValidateAndSendWithVerdictAsync(binding,linked.Token);
            if(outcome.Verdict is { } verdict)return new(ErrorCode.Success,verdict);
            var r=outcome.Result;
            return new(r.ErrorCode==ErrorCode.Success?ErrorCode.ProtocolMismatch:r.ErrorCode,null,r.Message);
        }
        catch(OperationCanceledException){return new(ErrorCode.Cancelled,null);}
        catch(Exception ex)when(ex is IOException or UnauthorizedAccessException){return new(ErrorCode.IoError,null,ex.Message);}
        finally
        {
            if(entered)sceneGate.Release();
            lock(disposeGate)safeOutputOperations.Remove(operation!);
            CompleteSnapshotOperation(operation!);
        }
    }

    /// <summary>Writes the fallback off values into the document configuration for keys it carries; absent keys are covered by
    /// <see cref="TcoFallbackOverrides"/>. A complete project (native authority) cannot be edited here.</summary>
    private KernelResult ApplyTcoFallbackToConfiguration(ImmutableSortedDictionary<string,string> overrides)
    {
        if(IsSlicing)return new(ErrorCode.Busy);
        var snapshot=Document.Snapshot();
        try
        {
            if(JsonNode.Parse(snapshot.ConfigurationJson) is not JsonObject config)return new(ErrorCode.ConfigurationInvalid,"Configuration must be an object.");
            bool changed=false;
            foreach(var (key,off) in overrides)
                if(config.TryGetPropertyValue(key,out var node)&&!(node is JsonValue v&&v.TryGetValue<string>(out var text)&&text==off))
                {config[key]=off;changed=true;}
            if(!changed)return new(ErrorCode.Success);
            if(snapshot.ProjectAuthority is not null)
                return new(ErrorCode.Unsupported,"The project configuration carries u1tco_* switches and cannot be edited outside native edit snapshots.");
            Document.SetConfiguration(config.ToJsonString());
            return new(ErrorCode.Success);
        }
        catch(JsonException ex){return new(ErrorCode.ConfigurationInvalid,ex.Message);}
        catch(InvalidOperationException ex){return new(ErrorCode.Unsupported,ex.Message);}
    }

    public TcoDiagnosticIdentity TcoDiagnosticIdentity
    {
        get
        {
            // Packaged builds carry the product version (release.json); development builds their assembly version.
            string version=ProductRelease.DisplayVersion;
            // The engine identity carries the native commit as kernel.sourceHeadAtBuild (its sdk object has no commit).
            string? commit=null;
            if(EngineIdentity is { ValueKind:JsonValueKind.Object } identity&&identity.TryGetProperty("kernel",out var kernel)&&kernel.ValueKind==JsonValueKind.Object
                &&kernel.TryGetProperty("sourceHeadAtBuild",out var head)&&head.ValueKind==JsonValueKind.String)commit=head.GetString();
            return new(version,ProjectWorkerProtocol.ValidDigest(EngineBridgeSha256)?EngineBridgeSha256:null,EngineCoreManifestSha256,commit,ReleaseComponents.Current);
        }
    }

    private static readonly JsonSerializerOptions ReportJson=new(){WriteIndented=true,DefaultIgnoreCondition=JsonIgnoreCondition.WhenWritingNull};

    /// <summary>Collects the bundle inputs of the current slice (PRINT_SUMMARY, TIME_BREAKDOWN, TOOLCHANGE_EVENTS); never reads the
    /// G-code body.</summary>
    public async Task<KernelResult<TcoDiagnosticInputs>> CollectTcoDiagnosticsAsync(CancellationToken ct=default)
    {
        if(CurrentSlice is not { } slice)return new(ErrorCode.InvalidArgument,null,"No current owned slice is available.");
        try
        {
            var head=await TcoGcodeHead.ReadAsync(slice.GcodePath,ct).ConfigureAwait(false);
            var switches=TcoSwitchLine.Parse(head.SwitchLine);
            var job=slice.TcoJob;
            byte[] validation=job?.Validation is { } report?JsonSerializer.SerializeToUtf8Bytes(report,ReportJson):[];
            var queries=new List<TcoDiagnosticQuery>();
            if(job is not null&&!worker.IsClosed)
            {
                var answers=await TcoJobQueries.QueryAsync(job.KeyFor(SessionId),TcoDiagnosticBundle.Queries,ct).ConfigureAwait(false);
                if(answers.IsSuccess)queries.AddRange(answers.Value.Select(a=>new TcoDiagnosticQuery(a.Query,a.TcoStatus,a.Json)));
                else queries.AddRange(TcoDiagnosticBundle.Queries.Select(q=>new TcoDiagnosticQuery(q,answers.ErrorCode.ToString(),default)));
            }
            string label=TcoDiagnosticBundle.CalibrationLabel(job?.CopyCalibrationUtf8()??[],job?.CalibrationSha256);
            if(job is null)label="no TCO job";
            return new(ErrorCode.Success,new(TcoDiagnosticIdentity,head.HeaderLine,
                switches.Value??ImmutableSortedDictionary<string,string>.Empty,validation,queries,label,job?.CalibrationSha256,
                LastUploadVerdict,TcoFallback.History,job?.JobId,job?.GcodeSha256,slice.GcodePath));
        }
        catch(OperationCanceledException){return new(ErrorCode.Cancelled,null);}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){return new(ErrorCode.IoError,null,ex.Message);}
    }

    private sealed class EditorTcoFallbackHost(EditorSession owner):ITcoFallbackHost
    {
        public Task<KernelResult<ImmutableSortedDictionary<string,string>>> ReadSliceSwitchesAsync(CancellationToken ct)=>owner.ReadCurrentSliceTcoSwitchesAsync(ct);
        public async Task<KernelResult> ResliceAsync(ImmutableSortedDictionary<string,string> overrides,CancellationToken ct)
        {
            var applied=owner.ApplyTcoFallbackToConfiguration(overrides);
            if(!applied.IsSuccess)return applied;
            if(owner.TcoFallbackReslicer is { } reslice)return await reslice(ct).ConfigureAwait(false);
            var sliced=await owner.SliceForPreviewAsync(ct).ConfigureAwait(false);
            return new(sliced.ErrorCode,sliced.Message);
        }
        public Task<KernelResult<TcoUploadVerdict>> ValidateCurrentSliceAsync(CancellationToken ct)=>owner.ValidateCurrentTcoSliceAsync(ct);
    }

    /// <summary>Accepts a validated output without sending it: the gate runs to its verdict, nothing is published.</summary>
    private sealed class ValidationOnlyTransport:IControlledOutputTransport
    {
        public static ValidationOnlyTransport Instance{get;}=new();
        public Task<KernelResult> SendAsync(SafeOutputValidatedOutput output,CancellationToken cancellationToken)=>Task.FromResult(new KernelResult(ErrorCode.Success));
    }
}
