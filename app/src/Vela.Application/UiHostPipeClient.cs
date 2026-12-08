using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;
public sealed class UiHostPipeClient
{
    private readonly string endpoint;
    private readonly TimeSpan connectionTimeout;
    public UiHostPipeClient(string endpointName,TimeSpan? connectionTimeout=null)
    {
        if(string.IsNullOrEmpty(endpointName)||endpointName.Length>120||endpointName.Any(c=>!(char.IsAsciiLetterOrDigit(c)||c is '-' or '_')))
            throw new ArgumentException("Invalid endpoint name.",nameof(endpointName));
        endpoint=endpointName;this.connectionTimeout=connectionTimeout??TimeSpan.FromSeconds(5);
        if(this.connectionTimeout<=TimeSpan.Zero||this.connectionTimeout>TimeSpan.FromSeconds(30))throw new ArgumentOutOfRangeException(nameof(connectionTimeout));
    }
    public async Task<KernelResult<UiHostPipeHello>> HelloAsync(CancellationToken ct=default)
    {
        try
        {
            using var pipe=NewPipe();using var limit=CancellationTokenSource.CreateLinkedTokenSource(ct);limit.CancelAfter(connectionTimeout);
            await pipe.ConnectAsync(limit.Token).ConfigureAwait(false);using var frames=new UiHostPipeFrame(pipe);
            var hello=await ReadHello(frames,limit.Token).ConfigureAwait(false);
            return new(hello.AcceptingInputs?ErrorCode.Success:ErrorCode.Busy,hello);
        }
        catch(OperationCanceledException){return new(ct.IsCancellationRequested?ErrorCode.Cancelled:ErrorCode.WorkerExited,null);}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){return new(ErrorCode.WorkerExited,null,ex.Message);}
        catch(Exception ex) when(ex is JsonException or DecoderFallbackException){return new(ErrorCode.ProtocolMismatch,null,ex.Message);}
    }
    public async Task<KernelResult<Guid>> OpenAsync(UiHostOpenRequest request,Action? onAccepted=null,CancellationToken ct=default)
    {
        var frozen=UiHostInputProtocol.Freeze(request,request?.HostGeneration??Guid.Empty);
        if(!frozen.IsSuccess)return new(frozen.ErrorCode,Guid.Empty,frozen.Message);
        if(ct.IsCancellationRequested)return new(ErrorCode.Cancelled,Guid.Empty);
        try
        {
            using var pipe=NewPipe();using var connection=CancellationTokenSource.CreateLinkedTokenSource(ct);connection.CancelAfter(connectionTimeout);
            await pipe.ConnectAsync(connection.Token).ConfigureAwait(false);using var frames=new UiHostPipeFrame(pipe);
            var hello=await ReadHello(frames,connection.Token).ConfigureAwait(false);
            if(hello.HostGeneration!=frozen.Value!.HostGeneration)return new(ErrorCode.ProtocolMismatch,Guid.Empty,"UI host generation changed.");
            if(!hello.AcceptingInputs)return new(ErrorCode.Busy,Guid.Empty);
            ct.ThrowIfCancellationRequested();
            // Once transmission starts, caller cancellation cannot truncate the bounded request frame.
            using(var write=new CancellationTokenSource(connectionTimeout))await frames.WriteAsync(frozen.Value,write.Token).ConfigureAwait(false);
            using var acknowledgement=CancellationTokenSource.CreateLinkedTokenSource(ct);acknowledgement.CancelAfter(connectionTimeout);
            var accepted=false;
            while(true)
            {
                var text=await frames.ReadAsync(accepted?ct:acknowledgement.Token).ConfigureAwait(false);
                if(text is null)return new(ErrorCode.WorkerExited,Guid.Empty);
                var reply=JsonSerializer.Deserialize<UiHostPipeReply>(text,UiHostPipeProtocol.JsonOptions);
                if(reply is null||reply.ProtocolVersion!=1||reply.HostGeneration!=hello.HostGeneration||reply.RequestId!=request!.RequestId||!Enum.IsDefined(reply.ErrorCode))
                    return new(ErrorCode.ProtocolMismatch,Guid.Empty,"Invalid reply identity.");
                if(reply.Kind=="accepted"&&!accepted&&reply.ErrorCode==ErrorCode.Success&&reply.SessionId is null)
                {
                    accepted=true;acknowledgement.CancelAfter(Timeout.InfiniteTimeSpan);
                    try{onAccepted?.Invoke();}
                    catch(Exception){return new(ErrorCode.InternalError,Guid.Empty,"Accepted-input observer failed; the host still owns the operation.");}
                    continue;
                }
                if(reply.Kind!="result"||reply.ErrorCode==ErrorCode.Success&&(!accepted||reply.SessionId is null||reply.SessionId==Guid.Empty)||
                    reply.ErrorCode!=ErrorCode.Success&&reply.SessionId is not null)
                    return new(ErrorCode.ProtocolMismatch,Guid.Empty,"Invalid final reply.");
                return new(reply.ErrorCode,reply.SessionId??Guid.Empty,reply.Message);
            }
        }
        catch(OperationCanceledException){return new(ct.IsCancellationRequested?ErrorCode.Cancelled:ErrorCode.WorkerExited,Guid.Empty);}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){return new(ErrorCode.WorkerExited,Guid.Empty,ex.Message);}
        catch(Exception ex) when(ex is JsonException or DecoderFallbackException){return new(ErrorCode.ProtocolMismatch,Guid.Empty,ex.Message);}
    }
    private NamedPipeClientStream NewPipe()=>new(".",endpoint,PipeDirection.InOut,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
    private static async Task<UiHostPipeHello> ReadHello(UiHostPipeFrame frames,CancellationToken ct)
    {
        var text=await frames.ReadAsync(ct).ConfigureAwait(false);
        if(text is null)throw new EndOfStreamException("UI host disconnected.");
        var hello=JsonSerializer.Deserialize<UiHostPipeHello>(text,UiHostPipeProtocol.JsonOptions);
        if(hello is null||hello.ProtocolVersion!=1||hello.HostGeneration==Guid.Empty)throw new JsonException("Invalid host hello.");
        return hello;
    }
}
