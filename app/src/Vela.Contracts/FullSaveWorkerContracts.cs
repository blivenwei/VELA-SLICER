using System.Text.Json;
namespace Vela.Contracts;
public sealed record FullSaveWorkerBinding(Guid SessionId,Guid WorkerGeneration,Guid RequestId,Guid AuthorityId,ulong NativeRevision,long SceneRevision,Guid ContentKey,long LocationGeneration,string SourceSha256,string BridgeSha256,string ResourcesSha256,int SaveSchemaVersion=1,int ComparisonSchemaVersion=1,int UnknownEntryPolicyVersion=1);
public sealed record FullSaveWorkerRender(ulong PlateId,ulong NativeRevision,long SceneRevision,string Role,string Path,string Sha256,uint Width,uint Height);
public sealed record FullSaveWorkerPrepareInput(FullSaveWorkerBinding Binding,string StagingPath,IReadOnlyList<FullSaveWorkerRender>? PlateRenders=null,bool FullPathSources=false);
public sealed record FullSaveWorkerCompareInput(Guid OperationRequestId,FullSaveWorkerBinding Binding,Guid DraftId,string StageSha256);
public sealed record FullSaveWorkerReleaseInput(Guid OperationRequestId,FullSaveWorkerBinding Binding,Guid DraftId);
public sealed record FullSaveWorkerPrepared(FullSaveWorkerBinding Binding,Guid DraftId,bool WriterTerminal,string StageSha256,int SourceInvariantSchemaVersion,string SourceBeforeSha256,string SourceAfterSha256);
public sealed record FullSaveWorkerEntryDecision(string InputPath,string InputSha256,string OutputPath,string OutputSha256,string Disposition,string Proof);
/// <summary>ReopenedProofId identifies a completed, released native witness; it is not a live authority token.</summary>
public sealed record FullSaveWorkerCompared(FullSaveWorkerBinding Binding,Guid DraftId,string StageSha256,Guid ReopenedProofId,ulong ReopenedNativeRevision,bool FullProject,bool Reopened,bool SemanticsEquivalent,IReadOnlyList<string> VerifiedDomains,IReadOnlyList<FullSaveWorkerEntryDecision> Entries);
public static class FullSaveWorkerProtocol
{
    public const int MaximumDrafts=8;
    public const string Scope="fixedK0CanonicalNormalSaveV1";
    public static KernelResult ValidateCapability(JsonElement identity)
    {
        try
        {
            if(System.Text.Encoding.UTF8.GetByteCount(identity.GetRawText())>256*1024)return new(ErrorCode.ProtocolMismatch,"Full-save engine identity exceeds byte budget.");
            Unique(identity);var caps=identity.GetProperty("capabilities").EnumerateArray().Select(x=>x.GetString());
            if(!caps.Contains("projectFullSave",StringComparer.Ordinal))return new(ErrorCode.Unsupported,"Native full-save capability has not been accepted.");
            var project=identity.GetProperty("components").GetProperty("project");if(!project.GetProperty("completeSave").GetBoolean())return new(ErrorCode.Unsupported,"Engine advertises no complete-save support.");
            var save=project.GetProperty("fullSave");foreach(var key in new[]{"abiVersion","schemaVersion","comparisonSchemaVersion","unknownEntryPolicyVersion"})if(save.GetProperty(key).GetInt32()!=1)return new(ErrorCode.ProtocolMismatch,"Full-save schema/ABI is incompatible.");
            return save.GetProperty("progressSize").GetInt32()==32&&save.GetProperty("scope").GetString()==Scope?new(ErrorCode.Success):new(ErrorCode.ProtocolMismatch,"Full-save progress layout or supported scope is incompatible.");
        }
        catch(Exception e) when(Malformed(e)){return new(ErrorCode.ProtocolMismatch,"Invalid full-save engine identity: "+e.Message);}
    }
    public static KernelResult<FullSaveWorkerPrepareInput> DecodePrepare(JsonElement payload,Guid frame)=>Decode<FullSaveWorkerPrepareInput>(payload,()=>
    {
        Exact(payload,["binding","stagingPath"],["plateRenders","fullPathSources"]);var b=Binding(payload.GetProperty("binding"));
        Require(frame!=Guid.Empty&&b.RequestId==frame,"Prepare frame must match binding request.");
        var stage=payload.GetProperty("stagingPath").GetString();Require(PathText(stage)&&Path.IsPathFullyQualified(stage!)&&Path.GetExtension(stage)==".3mf","Absolute .3mf stage required.");
        if(payload.TryGetProperty("fullPathSources",out var full))_=full.GetBoolean();
        if(payload.TryGetProperty("plateRenders",out var renders)&&renders.ValueKind!=JsonValueKind.Null)
        {
            var count=0;foreach(var r in renders.EnumerateArray())
            {
                Require(++count<=100000,"Render receipt budget exceeded.");Exact(r,["plateId","nativeRevision","sceneRevision","role","path","sha256","width","height"]);
                Require(r.GetProperty("plateId").GetUInt64()!=0&&r.GetProperty("nativeRevision").GetUInt64()==b.NativeRevision&&r.GetProperty("sceneRevision").GetInt64()==b.SceneRevision,"Render identity mismatch.");
                var role=r.GetProperty("role").GetString();var path=r.GetProperty("path").GetString();Require(role is "plate" or "plateSmall" or "noLight" or "top" or "pick"&&PathText(path)&&Path.IsPathFullyQualified(path!)&&Digest(r.GetProperty("sha256").GetString()),"Invalid render path/role/digest.");
                Require(r.GetProperty("width").GetUInt32() is >0 and <=8192&&r.GetProperty("height").GetUInt32() is >0 and <=8192,"Invalid render dimensions.");
            }
        }
        var result=payload.Deserialize<FullSaveWorkerPrepareInput>(WorkerProtocol.JsonOptions)!;return new(ErrorCode.Success,result);
    });
    public static KernelResult<FullSaveWorkerCompareInput> DecodeCompare(JsonElement payload,Guid frame)=>Decode<FullSaveWorkerCompareInput>(payload,()=>
    {
        Exact(payload,["operationRequestId","binding","draftId","stageSha256"]);_=Binding(payload.GetProperty("binding"));
        Require(frame!=Guid.Empty&&payload.GetProperty("operationRequestId").GetGuid()==frame&&payload.GetProperty("draftId").GetGuid()!=Guid.Empty&&Digest(payload.GetProperty("stageSha256").GetString()),"Compare frame/draft/digest mismatch.");
        return new(ErrorCode.Success,payload.Deserialize<FullSaveWorkerCompareInput>(WorkerProtocol.JsonOptions)!);
    });
    public static KernelResult<FullSaveWorkerReleaseInput> DecodeRelease(JsonElement payload,Guid frame)=>Decode<FullSaveWorkerReleaseInput>(payload,()=>
    {
        Exact(payload,["operationRequestId","binding","draftId"]);_=Binding(payload.GetProperty("binding"));
        Require(frame!=Guid.Empty&&payload.GetProperty("operationRequestId").GetGuid()==frame&&payload.GetProperty("draftId").GetGuid()!=Guid.Empty,"Release frame/draft mismatch.");
        return new(ErrorCode.Success,payload.Deserialize<FullSaveWorkerReleaseInput>(WorkerProtocol.JsonOptions)!);
    });
    private sealed class UnsupportedPolicy:Exception{}
    private static FullSaveWorkerBinding Binding(JsonElement b)
    {
        Exact(b,["sessionId","workerGeneration","requestId","authorityId","nativeRevision","sceneRevision","contentKey","locationGeneration","sourceSha256","bridgeSha256","resourcesSha256","saveSchemaVersion","comparisonSchemaVersion","unknownEntryPolicyVersion"]);
        foreach(var key in new[]{"sessionId","workerGeneration","requestId","authorityId","contentKey"})Require(b.GetProperty(key).GetGuid()!=Guid.Empty,"Nonempty GUID binding required.");
        _=b.GetProperty("nativeRevision").GetUInt64();foreach(var key in new[]{"sceneRevision","locationGeneration"})Require(b.GetProperty(key).GetInt64()>=0,"Nonnegative generation required.");
        foreach(var key in new[]{"sourceSha256","bridgeSha256","resourcesSha256"})Require(Digest(b.GetProperty(key).GetString()),"Lowercase SHA256 binding required.");
        foreach(var key in new[]{"saveSchemaVersion","comparisonSchemaVersion","unknownEntryPolicyVersion"})if(b.GetProperty(key).GetInt32()!=1)throw new UnsupportedPolicy();
        return b.Deserialize<FullSaveWorkerBinding>(WorkerProtocol.JsonOptions)!;
    }
    private static KernelResult<T> Decode<T>(JsonElement payload,Func<KernelResult<T>> action)
    {
        try{Unique(payload);return action();}catch(UnsupportedPolicy){return new(ErrorCode.Unsupported,default,"Full-save policy version unsupported.");}
        catch(Exception e) when(Malformed(e)){return new(ErrorCode.InvalidArgument,default,e.Message);}
    }
    private static bool PathText(string? s)=>ProjectWorkerProtocol.ValidPath(s);
    private static bool Digest(string? s)=>s is {Length:64}&&s.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static void Require(bool b,string message){if(!b)throw new JsonException(message);}
    private static void Exact(JsonElement p,string[] required,string[]? optional=null)
    {var left=required.ToHashSet(StringComparer.Ordinal);Require(p.ValueKind==JsonValueKind.Object&&p.EnumerateObject().All(x=>left.Remove(x.Name)||(optional?.Contains(x.Name,StringComparer.Ordinal)??false))&&left.Count==0,"Unexpected/missing full-save fields.");}
    private static void Unique(JsonElement p){if(p.ValueKind==JsonValueKind.Object){var names=new HashSet<string>(StringComparer.Ordinal);foreach(var x in p.EnumerateObject()){Require(names.Add(x.Name),"Duplicate full-save JSON field.");Unique(x.Value);}}else if(p.ValueKind==JsonValueKind.Array)foreach(var x in p.EnumerateArray())Unique(x);}
    private static bool Malformed(Exception e)=>e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException or ArgumentException;
}
