using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;
public sealed partial class WorkerClient
{
    public async Task<KernelResult<WorkerOutputReservation>> ReserveSliceOutputAsync(Guid jobId,CancellationToken ct=default)
    {
        if(jobId==Guid.Empty)return new(ErrorCode.InvalidArgument,null);
        try
        {
            var reply=await RequestAsync("reserve-slice-output",new WorkerReserveSliceOutputInput(jobId),ct);
            if(!Enum.IsDefined(reply.ErrorCode))return new(ErrorCode.ProtocolMismatch,null);
            if(reply.ErrorCode!=ErrorCode.Success)return new(reply.ErrorCode,null,reply.Message);
            var value=reply.Data?.Deserialize<WorkerOutputReservation>(WorkerProtocol.JsonOptions);
            if(value is null||value.WorkerGeneration==Guid.Empty||value.RequestJobId!=jobId||!Path.IsPathFullyQualified(value.GcodePath)||!Path.IsPathFullyQualified(value.PreviewPath)||
               Path.GetDirectoryName(value.GcodePath)!=Path.GetDirectoryName(value.PreviewPath)||Path.GetFileName(value.GcodePath)!="slice.gcode"||Path.GetFileName(value.PreviewPath)!="slice.orcapreview")
                return new(ErrorCode.ProtocolMismatch,null,"Malformed Worker output reservation.");
            return new(ErrorCode.Success,value);
        }
        catch(OperationCanceledException){return new(ErrorCode.Cancelled,null);}
        catch(Exception e) when(e is JsonException or ArgumentException or InvalidOperationException){return new(ErrorCode.ProtocolMismatch,null,e.Message);}
    }
}
