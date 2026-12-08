using System.Text.Json;
namespace Vela.Contracts;
public enum ProjectLoadPhase : uint { Copy=1,InventoryValidation=2,InventoryExtraction=3,NativeLoader=4,PresetResolution=5,ProjectRecovery=6,Prepared=7 }
public sealed record ProjectLoadProgress(ProjectLoadPhase Phase,int NativeStage,long Current,long Total);
public sealed record ProjectWorkerLoadProgress(Guid WorkerGeneration,ProjectPipelineIdentity Identity,long PublishedSceneRevision,ProjectLoadProgress Progress);
public static partial class ProjectWorkerProtocol
{
    public static KernelResult ValidateProjectLoadProgressIdentity(string? rawIdentity)
    {
        if(string.IsNullOrWhiteSpace(rawIdentity))return new(ErrorCode.ProtocolMismatch,"Project engine identity is missing.");
        try
        {
            using var document=JsonDocument.Parse(rawIdentity);
            return ValidateProjectLoadProgressEngine(document.RootElement);
        }
        catch(JsonException ex){return new(ErrorCode.ProtocolMismatch,"Malformed project engine identity: "+ex.Message);}
    }
    public static KernelResult ValidateProjectLoadProgressEngine(JsonElement identity)
    {
        var compatible=ValidateEngine(identity);if(!compatible.IsSuccess)return compatible;
        try
        {
            if(!identity.GetProperty("capabilities").EnumerateArray().Any(x=>x.GetString()=="projectLoadProgress"))
                return new(ErrorCode.Unsupported,"Engine does not support project loader callbacks.");
            var progress=identity.GetProperty("components").GetProperty("project").GetProperty("loadProgress");
            if(progress.GetProperty("schemaVersion").GetInt32()!=1||progress.GetProperty("dtoSize").GetInt32()!=32
                ||progress.GetProperty("callbackCallingConvention").GetString()!="Cdecl"
                ||progress.GetProperty("callbackContinueCode").GetInt32()!=0||progress.GetProperty("callbackCancelCode").GetInt32()!=7
                ||progress.GetProperty("callbackFailureCode").GetInt32()!=10||progress.GetProperty("unknownCallbackErrorCode").GetInt32()!=1
                ||progress.GetProperty("nativeStageOutsideLoader").GetInt32()!=-1
                ||!progress.GetProperty("cooperativeOnly").GetBoolean()||progress.GetProperty("restoreEnabled").GetBoolean()
                ||progress.GetProperty("preparedIsReady").GetBoolean()||!progress.GetProperty("cleanupBeforeReturn").GetBoolean()
                ||!progress.GetProperty("nativeCancelStages").EnumerateArray().Select(x=>x.GetInt32()).SequenceEqual(new[]{1,2,3,5,6})
                ||!progress.GetProperty("adapterPhases").EnumerateArray().Select(x=>x.GetInt32()).SequenceEqual(new[]{1,2,3,4,5,6,7})
                ||!progress.GetProperty("noninterruptibleRegions").EnumerateArray().Select(x=>x.GetString()).SequenceEqual(new[]{"copyFile","singleArchiveEntry","nativeParallelSubmodelBatch","nativeXmlAndModelAssembly","singlePresetVendorResolution"}))
                return new(ErrorCode.ProtocolMismatch,"Project progress callback or cleanup contract is incompatible.");
            _=progress.GetProperty("allMalformedCleanupVerified").GetBoolean();
            return new(ErrorCode.Success);
        }
        catch(Exception ex) when(ex is InvalidOperationException or KeyNotFoundException or FormatException)
        {return new(ErrorCode.ProtocolMismatch,"Invalid project progress component identity: "+ex.Message);}
    }
}
