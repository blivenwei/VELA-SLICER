using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application.FullSave;

internal static class FullSaveReceiptWireDecoder
{
    internal static KernelResult<FullSaveWorkerPrepared> Prepared(JsonElement data,FullSaveBinding binding)
    {
        try
        {
            Unique(data);
            Exact(data,["binding","draftId","writerTerminal","stageSha256","sourceInvariantSchemaVersion","sourceBeforeSha256","sourceAfterSha256"]);
            ExactBinding(data.GetProperty("binding"));
            _=data.GetProperty("sourceInvariantSchemaVersion").GetInt32();
            var receipt=data.Deserialize<FullSaveWorkerPrepared>(WorkerProtocol.JsonOptions)!;
            if(receipt.Binding!=WorkerFullSaveBackend.Wire(binding)||receipt.DraftId==Guid.Empty||!receipt.WriterTerminal
                ||!ProjectWorkerProtocol.ValidDigest(receipt.StageSha256)||receipt.SourceInvariantSchemaVersion!=1
                ||!ProjectWorkerProtocol.ValidDigest(receipt.SourceBeforeSha256)
                ||!string.Equals(receipt.SourceBeforeSha256,receipt.SourceAfterSha256,StringComparison.OrdinalIgnoreCase))
                return new(ErrorCode.ProtocolMismatch,null,"Writer receipt lacks an exact binding or source invariant.");
            return new(ErrorCode.Success,receipt);
        }
        catch(Exception ex)when(Malformed(ex)){return new(ErrorCode.ProtocolMismatch,null,ex.Message);}
    }

    internal static KernelResult<FullSaveComparisonReceipt> Compared(JsonElement data,FullSaveNativePrepared prepared,string stageSha256)
    {
        try
        {
            Unique(data);
            Exact(data,["binding","draftId","stageSha256","reopenedProofId","reopenedNativeRevision","fullProject","reopened","semanticsEquivalent","verifiedDomains","entries"]);
            ExactBinding(data.GetProperty("binding"));
            _=data.GetProperty("reopenedNativeRevision").GetUInt64();
            foreach(var entry in data.GetProperty("entries").EnumerateArray())
                Exact(entry,["inputPath","inputSha256","outputPath","outputSha256","disposition","proof"]);
            var receipt=data.Deserialize<FullSaveWorkerCompared>(WorkerProtocol.JsonOptions)!;
            if(receipt.Binding!=WorkerFullSaveBackend.Wire(prepared.Binding)||receipt.DraftId!=prepared.DraftId
                ||!string.Equals(receipt.StageSha256,stageSha256,StringComparison.OrdinalIgnoreCase)||receipt.VerifiedDomains is null||receipt.Entries is null)
                return new(ErrorCode.ProtocolMismatch,null,"Comparison proof belongs to another transaction.");
            var domains=receipt.VerifiedDomains.Select(Parse<FullSaveComparisonDomain>).ToArray();
            var decisions=receipt.Entries.Select(e=>new FullSaveEntryDecision(e.InputPath,e.InputSha256,e.OutputPath,e.OutputSha256,
                Parse<FullSaveEntryDisposition>(e.Disposition),Parse<FullSaveEntryProof>(e.Proof))).ToArray();
            return new(ErrorCode.Success,new(prepared.Binding,prepared.DraftId,receipt.StageSha256,receipt.ReopenedProofId,
                receipt.ReopenedNativeRevision,receipt.FullProject,receipt.Reopened,receipt.SemanticsEquivalent,domains,decisions));
        }
        catch(Exception ex)when(Malformed(ex)){return new(ErrorCode.ProtocolMismatch,null,ex.Message);}
    }

    private static bool Malformed(Exception ex)=>ex is JsonException or InvalidOperationException or FormatException
        or KeyNotFoundException or ArgumentException or InvalidDataException;
    private static void ExactBinding(JsonElement binding)
    {
        Exact(binding,["sessionId","workerGeneration","requestId","authorityId","nativeRevision","sceneRevision","contentKey",
            "locationGeneration","sourceSha256","bridgeSha256","resourcesSha256","saveSchemaVersion","comparisonSchemaVersion","unknownEntryPolicyVersion"]);
        foreach(var name in new[]{"sessionId","workerGeneration","requestId","authorityId","contentKey"})_=binding.GetProperty(name).GetGuid();
        _=binding.GetProperty("nativeRevision").GetUInt64();
        _=binding.GetProperty("sceneRevision").GetInt64();_=binding.GetProperty("locationGeneration").GetInt64();
        foreach(var name in new[]{"saveSchemaVersion","comparisonSchemaVersion","unknownEntryPolicyVersion"})_=binding.GetProperty(name).GetInt32();
    }
    private static void Unique(JsonElement value)
    {
        if(value.ValueKind==JsonValueKind.Object)
        {
            var names=new HashSet<string>(StringComparer.Ordinal);
            foreach(var property in value.EnumerateObject())
            {if(!names.Add(property.Name))throw new JsonException("Duplicate receipt field.");Unique(property.Value);}
        }
        else if(value.ValueKind==JsonValueKind.Array)foreach(var item in value.EnumerateArray())Unique(item);
    }
    private static T Parse<T>(string value)where T:struct,Enum=>Enum.TryParse<T>(value,false,out var parsed)&&Enum.IsDefined(parsed)
        &&Enum.GetName(parsed)==value?parsed:throw new InvalidDataException("Unknown native comparison domain or entry proof.");
    private static void Exact(JsonElement data,string[] names)
    {
        if(data.ValueKind!=JsonValueKind.Object)throw new JsonException("Receipt must be an object.");
        var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(var property in data.EnumerateObject())
            if(!names.Contains(property.Name,StringComparer.Ordinal)||!seen.Add(property.Name))throw new JsonException("Unexpected or duplicate receipt field.");
        if(seen.Count!=names.Length)throw new JsonException("Incomplete receipt.");
    }
}
