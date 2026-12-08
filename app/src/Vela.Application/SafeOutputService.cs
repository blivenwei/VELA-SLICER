using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Vela.Contracts;
using Vela.Contracts.TcoHeaderCandidate;
using Vela.Contracts.TcoMachineContractCandidate;
using Vela.Contracts.Tco;
using Vela.Application.Tco;
namespace Vela.Application;

/// <summary>Central file-output gate. Geometry and safety rules belong to the native validator; this service enforces that a
/// verdict exists for the exact bytes, with the slice's calibration, bound to job/content/validator versions, and that blocking
/// verdicts are never overridable.</summary>
public sealed class SafeOutputService
{
    public const int MaximumCalibrationBytes=1024*1024;
    private readonly IFileValidationProvider validator;
    private readonly IControlledOutputTransport transport;
    private readonly Func<SafeOutputBinding,bool> currentIdentityGate;
    private readonly SafeOutputSdkIdentity? sdk;
    private readonly IFileValidationProvider? sliceCoreValidator;
    private readonly string? sliceCoreExecutableSha256;
    /// <param name="validator">Backend for slices with a retained TCO job (the native Core validator).</param>
    /// <param name="sliceCoreValidator">Backend for SliceCore-produced slices (FileValidationJob), the SliceCore
    /// validator; null = SliceCore upload off (SliceCoreUpload), and such slices are blocked as having no TCO job.</param>
    /// <param name="sliceCoreExecutableSha256">Standalone SliceCore (no EngineBridge): the SHA-256 of the SliceCore executable the
    /// binding carries in place of the bridge digest; the SliceCore validator run must report the same executable.</param>
    public SafeOutputService(IFileValidationProvider validator,IControlledOutputTransport transport,Func<SafeOutputBinding,bool> currentIdentityGate,SafeOutputSdkIdentity? sdk=null,IFileValidationProvider? sliceCoreValidator=null,string? sliceCoreExecutableSha256=null)
    {this.validator=validator??throw new ArgumentNullException(nameof(validator));this.transport=transport??throw new ArgumentNullException(nameof(transport));this.currentIdentityGate=currentIdentityGate??throw new ArgumentNullException(nameof(currentIdentityGate));this.sdk=sdk;this.sliceCoreValidator=sliceCoreValidator;this.sliceCoreExecutableSha256=sliceCoreExecutableSha256;}

    public async Task<KernelResult> ValidateAndSendAsync(SafeOutputBinding expected,CancellationToken cancellationToken=default)
        =>(await ValidateAndSendWithVerdictAsync(expected,cancellationToken).ConfigureAwait(false)).Result;

    public async Task<SafeOutputOutcome> ValidateAndSendWithVerdictAsync(SafeOutputBinding expected,CancellationToken cancellationToken=default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if(expected is null||expected.Slice is not { } source||source.WorkerGeneration==Guid.Empty||source.SessionId==Guid.Empty
                ||source.SourceSliceJobId==Guid.Empty||source.SceneRevision<0||expected.FinalGcodeLength<=0
                ||!Digest(source.GcodeSha256)||!Digest(expected.ExpectedBridgeSha256)||!OrdinaryPath(source.OwnedGcodePath))
                return Fail(ErrorCode.InvalidArgument,"A complete captured owned slice/file identity is required.");
            // Rule 0a: the slice's own warnings that block printing (toolhead collisions, ...); they are the warnings of the captured slice
            // result itself, so a newer or older slice's warnings never decide here. A disk-export transport goes on and appends the
            // not-printable marker to the written copy; uploads and print starts stop here.
            var warned=TcoUploadGate.EvaluateSliceWarnings(expected.SliceWarnings,source.SourceSliceJobId,source.GcodeSha256);
            if(warned is not null&&transport is not IMarkedExportTransport)
                return Blocked(ErrorCode.ConfigurationInvalid,warned);
            // Exactly one verdict binding source: the retained TCO job, or the file binding of a SliceCore-produced slice. Both set is an
            // inconsistent state, never a choice.
            if(expected.TcoJob is not null&&expected.FileJob is not null)
                return Blocked(ErrorCode.ProtocolMismatch,TcoUploadVerdict.Block(TcoBlockReason.BindingMismatch,"The slice carries both a retained TCO job and a file validation job."));
            // Rule 0: no retained TCO job = no slice calibration and nothing to bind a verdict to.
            // A file validation job counts only while SliceCore upload is switched on.
            if(expected.TcoJob is null&&(expected.FileJob is null||sliceCoreValidator is null))
                return Blocked(ErrorCode.Unsupported,TcoUploadVerdict.Block(TcoBlockReason.NoTcoJob,expected.FileJob is null
                    ?"The slice has no retained TCO job; there is no validation verdict for this file. Re-slice."
                    :"The slice was produced by SliceCore and SliceCore upload validation is switched off."));
            Guid jobId;string jobSha;long jobLength;string? jobCalibrationSha;byte[]? calibration;
            if(expected.TcoJob is { } job)
            {
                // The calibration is the one the slice used: none (built-in v0) or the exact bytes.
                if(!job.HasSliceCalibration)
                    return Blocked(ErrorCode.ProtocolMismatch,TcoUploadVerdict.Block(TcoBlockReason.BindingMismatch,"The slice reply lacks the calibration bytes the slice used; validation would use another table."));
                (jobId,jobSha,jobLength,jobCalibrationSha,calibration)=(job.JobId,job.GcodeSha256,job.GcodeLength,job.CalibrationSha256,job.CopyCalibrationUtf8());
            }
            else
            {
                var fileJob=expected.FileJob!;
                (jobId,jobSha,jobLength,jobCalibrationSha,calibration)=(fileJob.JobId,fileJob.GcodeSha256,fileJob.GcodeLength,fileJob.CalibrationSha256,fileJob.CopyCalibrationUtf8());
            }
            // Rule 1: the file is the one this job exported (length and SHA-256).
            if(jobSha!=source.GcodeSha256||jobLength!=expected.FinalGcodeLength)
                return Blocked(ErrorCode.ProtocolMismatch,TcoUploadVerdict.Block(TcoBlockReason.BindingMismatch,"The file bytes differ from the slice reply."));
            if(calibration is {Length:>MaximumCalibrationBytes})return Fail(ErrorCode.Unsupported,"Calibration snapshot exceeds the owned byte budget.");
            string? calibrationSha=calibration is null?null:Convert.ToHexStringLower(SHA256.HashData(calibration));
            if(calibrationSha!=jobCalibrationSha)
                return Blocked(ErrorCode.ProtocolMismatch,TcoUploadVerdict.Block(TcoBlockReason.BindingMismatch,"Slice calibration bytes differ from calibrationSha256."));
            if(!currentIdentityGate(expected))return Fail(ErrorCode.Cancelled,"Source slice is no longer current.");
            RejectReparse(source.OwnedGcodePath);
            // The read lease is held until the transport finishes sending.
            await using var file=new FileStream(source.OwnedGcodePath,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.Asynchronous|FileOptions.SequentialScan);
            if(file.Length!=expected.FinalGcodeLength)return Blocked(ErrorCode.ProtocolMismatch,TcoUploadVerdict.Block(TcoBlockReason.BindingMismatch,"Final file length differs."));
            // Rule 2: the file header. The reader hashes all bytes while the read lease stays held.
            var observed=await TcoHeaderFileReader.ReadAsync(source.OwnedGcodePath,cancellationToken).ConfigureAwait(false);
            if(observed.Value is not { } observation)return Fail(observed.ErrorCode,observed.Message);
            if(observation.FinalByteLength!=expected.FinalGcodeLength||observation.FinalBytesSha256!=source.GcodeSha256)
                return Blocked(ErrorCode.ProtocolMismatch,TcoUploadVerdict.Block(TcoBlockReason.BindingMismatch,"Observed full file bytes differ."));
            bool switchLine=await TcoSwitchLineProbe.HasSwitchLineAsync(file,cancellationToken).ConfigureAwait(false);
            var headerVerdict=TcoUploadGate.EvaluateHeader(observation,observed.ErrorCode,switchLine,out var headerVersion);
            if(headerVerdict is null&&observation.Header is { } claimed)
            {
                using var headerJson=JsonDocument.Parse(claimed.CopyJsonUtf8());int headerNodes=0;
                if(Critical(headerJson.RootElement,ref headerNodes))
                    headerVerdict=TcoUploadVerdict.Block(TcoBlockReason.NonOverridableRule,"The file header names a rule that is never overridable.");
            }
            if(headerVerdict is not null)return Blocked(headerVerdict.Reason==TcoBlockReason.HeaderInvalid?ErrorCode.ProtocolMismatch:ErrorCode.ConfigurationInvalid,headerVerdict);
            if(!currentIdentityGate(expected))return Fail(ErrorCode.Cancelled,"Source changed before native validation.");
            // Rule 3: validate the held file with the slice's calibration bytes (the SliceCore validator for a SliceCore-produced slice).
            var input=new SafeOutputValidationInput(expected,file,calibration);
            var backend=expected.TcoJob is not null?validator:sliceCoreValidator!;
            // File validation has no independent cancellation export. Never abandon
            // this task/held lease with WaitAsync; await the provider's actual terminal.
            var result=await backend.ValidateAsync(input,cancellationToken).ConfigureAwait(false);
            if(!Enum.IsDefined(result.ErrorCode))return Fail(ErrorCode.ProtocolMismatch,"Unknown provider error code.");
            if(result.ErrorCode==ErrorCode.Cancelled)return Fail(ErrorCode.Cancelled,result.Message);
            if(!result.IsSuccess)
                return Blocked(result.ErrorCode,TcoUploadVerdict.Block(TcoBlockReason.ValidatorError,"Native validation did not complete: "+result.ErrorCode+" "+result.Message));
            if(result.Value is not { } actual||actual.Module is null||actual.Binding!=expected
                ||actual.NativeStatus!=0||actual.Module.AbiVersion!=1
                ||!(expected.TcoJob is not null?ModuleMatches(actual.Module,expected):Digest(actual.Module.CoreManifestSha256)
                    &&(sliceCoreExecutableSha256 is null||actual.Module.BridgeSha256==sliceCoreExecutableSha256&&expected.ExpectedBridgeSha256==sliceCoreExecutableSha256))
                ||actual.FinalGcodeSha256!=source.GcodeSha256||actual.FinalGcodeLength!=expected.FinalGcodeLength||actual.CalibrationSha256!=calibrationSha)
                return Blocked(ErrorCode.ProtocolMismatch,TcoUploadVerdict.Block(TcoBlockReason.BindingMismatch,"Actual native file/module/calibration binding differs."));
            byte[] raw=Encoding.UTF8.GetBytes(actual.RawValidation.GetRawText());
            if(raw.Length>TcoQueryDecoder.MaximumJsonBytes)return Fail(ErrorCode.Unsupported,"Native validation report exceeds the owned byte budget.");
            var decoded=TcoQueryDecoder.DecodeValidation(raw);
            int nodes=0;bool critical=CriticalReport(actual.RawValidation,ref nodes);
            if(!decoded.IsSuccess)
                return Blocked(critical?ErrorCode.ConfigurationInvalid:decoded.ErrorCode,TcoUploadVerdict.Block(critical?TcoBlockReason.NonOverridableRule:TcoBlockReason.ValidatorError,
                    "Native validation report is not a valid tco.validation/1: "+decoded.Message));
            var report=decoded.Value!;
            // Rules 3 and 4: pass, non-overridable rules, and the version binding to the header.
            var verdict=TcoUploadGate.EvaluateReport(report,headerVersion,jobId,source.GcodeSha256);
            if(verdict.Allowed&&critical)
                verdict=TcoUploadVerdict.Block(TcoBlockReason.NonOverridableRule,"The report names a rule that is never overridable.",report.Failures,verdict.Binding);
            // A SliceCore verdict counts only from an accepted SliceCore validator version.
            if(verdict.Allowed&&expected.FileJob is not null&&!SliceCoreFileValidationProvider.Accepts(report.ValidatorVersion,report.RulesVersion))
                verdict=TcoUploadVerdict.Block(TcoBlockReason.VersionMismatch,$"SliceCore validator {report.ValidatorVersion}/{report.RulesVersion} is not an accepted version.",report.Failures,verdict.Binding);
            // Disk export of a slice the validator blocks: only an IMarkedExportTransport goes on, and only when the refusal is the
            // report's own blocking findings (pass false or a never-overridable rule among the failures) from an accepted validator version;
            // the written copy carries the not-printable marker naming them. Uploads, print starts, and binding, header and version
            // refusals still stop.
            bool exportBlocked=!verdict.Allowed&&transport is IMarkedExportTransport
                &&verdict.Reason is TcoBlockReason.ValidationFailed or TcoBlockReason.NonOverridableRule&&verdict.Failures.Length>0
                &&(expected.FileJob is null||SliceCoreFileValidationProvider.Accepts(report.ValidatorVersion,report.RulesVersion));
            if(!verdict.Allowed&&!exportBlocked)return Blocked(verdict.Reason==TcoBlockReason.VersionMismatch?ErrorCode.ProtocolMismatch:ErrorCode.ConfigurationInvalid,verdict);
            cancellationToken.ThrowIfCancellationRequested();
            if(!currentIdentityGate(expected))return Fail(ErrorCode.Cancelled,"Source changed after native validation.");
            // Rule 5: hash the held bytes again right before sending and re-check the verdict binding.
            file.Position=0;string finalSha=Convert.ToHexStringLower(await SHA256.HashDataAsync(file,cancellationToken).ConfigureAwait(false));
            if(finalSha!=source.GcodeSha256||file.Length!=expected.FinalGcodeLength
                ||!TcoUploadGate.SameBinding(verdict.Binding,jobId,finalSha,report.ValidatorVersion,report.RulesVersion))
                return Blocked(ErrorCode.ProtocolMismatch,TcoUploadVerdict.Block(TcoBlockReason.BindingMismatch,"Held final bytes changed during validation."));
            cancellationToken.ThrowIfCancellationRequested();
            if(!currentIdentityGate(expected))return Fail(ErrorCode.Cancelled,"Source changed before output publication.");
            IReadOnlyList<SliceWarning>? blocking=warned is null&&!exportBlocked?null
                :[..warned?.BlockingWarnings??[],..exportBlocked?BlocksPrintMarker.FromFindings(verdict.Failures,warned?.BlockingWarnings):[]];
            string? marker=blocking is null?null:await BlocksPrintMarker.ForAsync(file,blocking,cancellationToken).ConfigureAwait(false);
            file.Position=0;
            var sent=await transport.SendAsync(new SafeOutputValidatedOutput(input,actual,marker),cancellationToken).ConfigureAwait(false);
            return new(Enum.IsDefined(sent.ErrorCode)?sent:new(ErrorCode.ProtocolMismatch,"Unknown transport error code."),verdict);
        }
        catch(OperationCanceledException){return Fail(ErrorCode.Cancelled,"Safe output cancelled.");}
        catch(CriticalScanBudgetException ex){return Fail(ErrorCode.Unsupported,ex.Message);}
        catch(Exception ex)when(ex is IOException or UnauthorizedAccessException){return Fail(ErrorCode.IoError,ex.Message);}
        catch(Exception ex)when(ex is JsonException or InvalidOperationException or EncoderFallbackException){return Fail(ErrorCode.ProtocolMismatch,ex.Message);}
        catch(Exception ex)when(ex is ArgumentException or NotSupportedException){return Fail(ErrorCode.InvalidArgument,ex.Message);}
    }
    private static SafeOutputOutcome Fail(ErrorCode code,string? message)=>new(new(code,message),null);
    private static SafeOutputOutcome Blocked(ErrorCode code,TcoUploadVerdict verdict)
    {
        string rules=verdict.Failures.Length==0?"":" ["+string.Join(", ",verdict.Failures.Select(f=>f.Rule).Distinct(StringComparer.Ordinal))+"]";
        return new(new(code==ErrorCode.Success?ErrorCode.ConfigurationInvalid:code,verdict.Reason+": "+verdict.Message+rules),verdict);
    }
    // Native Core backend only: the module is the SDK the Worker hello reported. The SliceCore backend instead checks
    // that its executable is the build that produced the slice (SliceCoreFileValidationProvider).
    private bool ModuleMatches(SafeOutputNativeModuleIdentity module,SafeOutputBinding expected)
    {
        if(module.BridgeSha256!=expected.ExpectedBridgeSha256||!Digest(module.CoreManifestSha256))return false;
        // Fail closed: no hello-bound SDK identity (Worker coreManifestSha256) means no TCO file validation.
        if(sdk is null||!Digest(sdk.CoreManifestSha256))return false;
        return module.BridgeSha256==sdk.BridgeSha256&&module.CoreManifestSha256==sdk.CoreManifestSha256;
    }
    private static bool Digest(string? value)=>value is {Length:64}&&value.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static bool OrdinaryPath(string? path)=>!string.IsNullOrWhiteSpace(path)&&!path.Contains('\0')&&Path.IsPathFullyQualified(path)
        &&(!OperatingSystem.IsWindows()||(!path.StartsWith("\\\\?\\",StringComparison.Ordinal)&&!path.StartsWith("\\\\.\\",StringComparison.Ordinal)&&path.IndexOf(':',2)<0));
    private static void RejectReparse(string path)
    {for(string? p=Path.GetFullPath(path);p is not null;p=Path.GetDirectoryName(p))if((File.GetAttributes(p)&FileAttributes.ReparsePoint)!=0)throw new ArgumentException("Owned output reparse paths are unsupported.");}
    /// <summary>The never-overridable scan of a validator report: everything except the report's top-level "warnings" array.
    /// A warning never blocks output, whatever its rule (the app's own check is not stricter than the original slicer, which
    /// reports a tower overhang or a tower-on-part cell as a warning). Blocking findings ("failures") and every other field are still
    /// scanned.</summary>
    internal static bool CriticalReport(JsonElement report,ref int nodes)
    {
        if(report.ValueKind!=JsonValueKind.Object)return Critical(report,ref nodes);
        if(++nodes>TcoMachineDecoder.MaximumNodes)throw new CriticalScanBudgetException("Critical scan exceeds owned depth/node budget.");
        foreach(var property in report.EnumerateObject())
        {
            if(property.Name=="warnings"&&property.Value.ValueKind==JsonValueKind.Array)continue;
            if(CriticalCode(property.Name)||Critical(property.Value,ref nodes,1))return true;
        }
        return false;
    }
    // Every non-overridable rule is hard-excluded.
    private static bool CriticalCode(string value)=>TcoUploadGate.IsNonOverridable(value);
    // Supplemental blocking-code scan, not another schema/geometry validator.
    // Unknown open fields cannot hide an explicitly known Critical code.
    private static bool Critical(JsonElement value,ref int nodes,int depth=0)
    {
        if(depth>TcoMachineDecoder.MaximumDepth||++nodes>TcoMachineDecoder.MaximumNodes)throw new CriticalScanBudgetException("Critical scan exceeds owned depth/node budget.");
        if(value.ValueKind==JsonValueKind.String)return CriticalCode(value.GetString()!);
        if(value.ValueKind==JsonValueKind.Array){foreach(var item in value.EnumerateArray())if(Critical(item,ref nodes,depth+1))return true;}
        else if(value.ValueKind==JsonValueKind.Object){foreach(var property in value.EnumerateObject())if(CriticalCode(property.Name)||Critical(property.Value,ref nodes,depth+1))return true;}
        return false;
    }
    private sealed class CriticalScanBudgetException(string message):Exception(message);
}

/// <summary>The not-printable block at the end of a G-code file: <c>; BLOCKS_PRINT_BEGIN</c>, one
/// <c>; BLOCKS_PRINT: &lt;message id&gt; &lt;params JSON&gt;</c> line per red warning, <c>; BLOCKS_PRINT_END</c>. Comments only; the
/// printer ignores them (a file carried to the printer another way is not stopped).</summary>
public static class BlocksPrintMarker
{
    public const string Begin="; BLOCKS_PRINT_BEGIN",Line="; BLOCKS_PRINT:",End="; BLOCKS_PRINT_END";
    private const int TailBytes=64*1024;

    public static async Task<string?> ForAsync(Stream held,IReadOnlyList<SliceWarning> blocking,CancellationToken ct)
    {
        long start=Math.Max(0,held.Length-TailBytes);
        held.Position=start;
        var tail=new byte[held.Length-start];int read=0;
        while(read<tail.Length){int n=await held.ReadAsync(tail.AsMemory(read),ct).ConfigureAwait(false);if(n==0)break;read+=n;}
        if(EndsWithBlock(Encoding.UTF8.GetString(tail,0,read)))return null;
        var sb=new StringBuilder();
        if(read>0&&tail[read-1]!=(byte)'\n')sb.Append('\n');
        sb.Append(Begin).Append('\n');
        foreach(var w in blocking)sb.Append(Line).Append(' ').Append(Id(w)).Append(' ').Append(Params(w)).Append('\n');
        if(blocking.Count==0)sb.Append(Line).Append(" app.blocking_warning {}\n");
        sb.Append(End).Append('\n');
        return sb.ToString();
    }

    /// <summary>The validator's blocking findings as marker entries: one per distinct message id (the rule code when the finding has
    /// none), with the first finding's params, so a file with thousands of findings gets a few lines.</summary>
    public static IReadOnlyList<SliceWarning> FromFindings(IReadOnlyList<Vela.Contracts.Tco.TcoValidationFinding> findings,IReadOnlyList<SliceWarning>? already=null)
    {
        // ids the slice's own red warnings already name (the Worker forwards a validator-blocked slice's findings) are not repeated
        var seen=new HashSet<string>((already??[]).Select(w=>w.EngineMessageId).OfType<string>(),StringComparer.Ordinal);
        var list=new List<SliceWarning>();
        foreach(var f in findings)
        {
            string id=string.IsNullOrWhiteSpace(f.EngineMessageId)?f.Rule:f.EngineMessageId!;
            if(seen.Add(id))list.Add(new SliceWarning(SliceWarning.EngineSource,f.Message??id,0,0,null,null,EngineMessageId:id,EngineParams:f.EngineParams,BlocksPrint:true));
        }
        return list;
    }

    /// <summary>True when the last non-empty line is <see cref="End"/>, directly preceded by at least one <see cref="Line"/> line
    /// and a <see cref="Begin"/> line (only the file end counts).</summary>
    public static bool EndsWithBlock(string text)
    {
        var lines=text.Replace("\r","",StringComparison.Ordinal).Split('\n');
        int i=lines.Length-1;
        while(i>=0&&lines[i].Trim().Length==0)i--;
        if(i<0||lines[i].Trim()!=End)return false;
        bool any=false;
        for(i--;i>=0;i--)
        {
            string l=lines[i].Trim();
            if(l==Begin)return any;
            if(!l.StartsWith(Line,StringComparison.Ordinal))return false;
            any=true;
        }
        return false;
    }

    private static string Id(SliceWarning w)
    {
        string id=string.IsNullOrWhiteSpace(w.EngineMessageId)?"app.blocking_warning":w.EngineMessageId!;
        return new string(id.Where(c=>!char.IsWhiteSpace(c)&&!char.IsControl(c)).ToArray());
    }

    private static string Params(SliceWarning w)
    {
        if(w.EngineParams is not { ValueKind:JsonValueKind.Object } p)return "{}";
        using var buffer=new MemoryStream();
        using(var writer=new Utf8JsonWriter(buffer,new JsonWriterOptions{Indented=false}))p.WriteTo(writer);
        return Encoding.UTF8.GetString(buffer.ToArray());
    }
}
