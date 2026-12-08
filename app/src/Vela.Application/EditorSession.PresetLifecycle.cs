using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;
public sealed record PresetSelectionExpectedScene(Guid SessionId,long Revision,Guid ContentKey,string? SourceSha256);
public sealed partial class EditorSession
{
 private int pendingPresetOperations;
 private KernelResult RegisterPresetOperation(CancellationToken ct,out TaskCompletionSource? operation)
 {
  operation=null;lock(disposeGate){if(ct.IsCancellationRequested||lifetime.IsCancellationRequested||disposal is not null)return new(ErrorCode.Cancelled);if(pendingPresetOperations>=8)return new(ErrorCode.Busy);pendingPresetOperations++;operation=new(TaskCreationOptions.RunContinuationsAsynchronously);ownedOperations.Add(operation);return new(ErrorCode.Success);}
 }
 private void CompletePresetOperation(TaskCompletionSource operation){lock(disposeGate){ownedOperations.Remove(operation);pendingPresetOperations--;}operation.TrySetResult();}
 private async Task<WorkerResponse> RequestPresetPhysicalAsync(string command,object payload,CancellationToken ct)
 {
  var id=Guid.NewGuid();
  var response=await worker.RequestNativeAsync(command,payload,id,ct);

  if(response.ProtocolVersion!=WorkerProtocol.Version||response.Kind!="result"||response.RequestId!=id||!Enum.IsDefined(response.ErrorCode))return new(WorkerProtocol.Version,id,"result",ErrorCode.ProtocolMismatch,"Preset response identity/error domain mismatch.",null);
  return response;
 }
}
