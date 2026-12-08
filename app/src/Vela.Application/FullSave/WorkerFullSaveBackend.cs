using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application.FullSave;

/// <summary>Uses the existing Worker transport and opaque resource leases; never supplies a synthetic native proof.</summary>
internal sealed class WorkerFullSaveBackend(WorkerClient worker,JsonElement identity) : IFullSaveBackend
{
    public KernelResult ValidateCapability(FullSaveBinding binding)=>FullSaveWorkerProtocol.ValidateCapability(identity);
    internal static FullSaveWorkerBinding Wire(FullSaveBinding b)=>new(b.SessionId,b.WorkerGeneration,b.RequestId,b.AuthorityId,
        b.NativeRevision,b.SceneRevision,b.ContentKey,b.LocationGeneration,b.SourceSha256,b.BridgeSha256,b.ResourcesSha256,
        b.SaveSchemaVersion,b.ComparisonSchemaVersion,b.UnknownEntryPolicyVersion);

    public async Task<KernelResult<FullSaveNativePrepared>> PrepareWriterTerminalAsync(FullSaveBinding binding,string stagingPath,CancellationToken ct)
    {
        var response=await worker.RequestNativeAsync("project-full-save-prepare",new FullSaveWorkerPrepareInput(Wire(binding),stagingPath),binding.RequestId,ct);
        if(!response.IsResult(binding.RequestId))return new(ErrorCode.ProtocolMismatch,null,"Writer response frame is incompatible.");
        if(response.Data is not{} data)return new(response.ErrorCode==ErrorCode.Success?ErrorCode.ProtocolMismatch:response.ErrorCode,null,response.Message);
        WorkerDraftLease? lease=null;
        try
        {
            // Adopt a returned resource before validating the rest of the receipt so malformed replies cannot drop an owner.
            if(data.TryGetProperty("draftId",out var id)&&id.TryGetGuid(out var draft)&&draft!=Guid.Empty)
                lease=new(this,worker,binding,draft);
            var decoded=FullSaveReceiptWireDecoder.Prepared(data,binding);
            if(!decoded.IsSuccess)return Failure(decoded.ErrorCode,decoded.Message??"Invalid writer receipt.");
            var receipt=decoded.Value!;
            if(lease is null)return Failure(ErrorCode.ProtocolMismatch,"Writer returned no owned resource.");
            lease.StageSha256=receipt.StageSha256;
            var prepared=new FullSaveNativePrepared(binding,receipt.DraftId,true,lease);
            return new(response.ErrorCode,prepared,response.Message);
        }
        catch(Exception ex)when(ex is JsonException or InvalidOperationException or FormatException or KeyNotFoundException)
        {return Failure(ErrorCode.ProtocolMismatch,ex.Message);}

        KernelResult<FullSaveNativePrepared> Failure(ErrorCode code,string message)=>new(code,
            lease is null?null:new(binding,lease.DraftId,false,lease),message);
    }

    public async Task<KernelResult<FullSaveComparisonReceipt>> ReopenCompareAsync(FullSaveNativePrepared prepared,string stageSha256,
        IReadOnlyList<ArchiveEntryManifest> entries,CancellationToken ct)
    {
        if(prepared.Lease is not WorkerDraftLease lease||!ReferenceEquals(lease.Owner,this)||lease.Binding!=prepared.Binding
            ||lease.DraftId!=prepared.DraftId||!string.Equals(lease.StageSha256,stageSha256,StringComparison.OrdinalIgnoreCase))
            return new(ErrorCode.ProtocolMismatch,null,"Comparison requires this backend's exact owned writer lease and digest.");
        var operation=Guid.NewGuid();
        var response=await worker.RequestNativeAsync("project-full-save-compare",new FullSaveWorkerCompareInput(operation,Wire(prepared.Binding),prepared.DraftId,stageSha256),operation,ct);
        if(!response.IsResult(operation))return new(ErrorCode.ProtocolMismatch,null,"Comparison response frame is incompatible.");
        if(!response.ErrorCode.Equals(ErrorCode.Success))return new(response.ErrorCode,null,response.Message);
        if(response.Data is not{} data)return new(ErrorCode.ProtocolMismatch,null,"Missing native comparison proof.");
        return FullSaveReceiptWireDecoder.Compared(data,prepared,stageSha256);
    }

    private sealed class WorkerDraftLease(WorkerFullSaveBackend owner,WorkerClient worker,FullSaveBinding binding,Guid draft) : IAsyncDisposable
    {
        internal WorkerFullSaveBackend Owner {get;}=owner;
        internal FullSaveBinding Binding {get;}=binding;
        internal Guid DraftId {get;}=draft;
        internal string? StageSha256 {get;set;}
        private readonly object gate=new();private Task? release;
        public ValueTask DisposeAsync(){lock(gate)return new(release??=ReleaseAsync());}
        private async Task ReleaseAsync()
        {
            var operation=Guid.NewGuid();
            var response=await worker.RequestNativeAsync("project-full-save-release",new FullSaveWorkerReleaseInput(operation,Wire(Binding),DraftId),operation,CancellationToken.None);
            if(!response.IsResult(operation)||response.ErrorCode!=ErrorCode.Success)
                throw new IOException((response.IsResult(operation)?response.ErrorCode:ErrorCode.ProtocolMismatch)+": "+response.Message);
        }
    }
}

internal static class FullSaveResponseChecks
{
    internal static bool IsResult(this WorkerResponse response,Guid id)=>response.ProtocolVersion==WorkerProtocol.Version
        &&response.RequestId==id&&response.Kind=="result"&&Enum.IsDefined(response.ErrorCode);
}
