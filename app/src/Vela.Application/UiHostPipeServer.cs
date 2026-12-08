using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using Vela.Contracts;
namespace Vela.Application;

/// <summary>Local current-user input transport; never cancels an accepted operation for a peer.</summary>
public sealed class UiHostPipeServer : IAsyncDisposable
{
    public const int MaximumPeers=8;
    private readonly UiHostInputDispatcher dispatcher;
    private readonly TimeSpan frameTimeout;
    private readonly CancellationTokenSource lifetime=new();
    private readonly ConcurrentDictionary<long,Task> peers=new();
    private readonly TaskCompletionSource listening=new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task listener;
    private readonly object disposeGate=new();
    private Task? disposal;
    private long sequence;
    public string EndpointName {get;}
    public Task Listening=>listening.Task;
    public UiHostPipeServer(string endpointName,UiHostInputDispatcher dispatcher,TimeSpan? frameTimeout=null)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        if(string.IsNullOrEmpty(endpointName)||endpointName.Length>120||endpointName.Any(c=>!(char.IsAsciiLetterOrDigit(c)||c is '-' or '_')))
            throw new ArgumentException("Invalid endpoint name.",nameof(endpointName));
        this.frameTimeout=frameTimeout??TimeSpan.FromSeconds(10);
        if(this.frameTimeout<TimeSpan.FromMilliseconds(50)||this.frameTimeout>TimeSpan.FromSeconds(30))throw new ArgumentOutOfRangeException(nameof(frameTimeout));
        EndpointName=endpointName;this.dispatcher=dispatcher;listener=ListenAsync();
    }
    private async Task ListenAsync()
    {
        try
        {
            while(!lifetime.IsCancellationRequested)
            {
                NamedPipeServerStream? pipe=new(EndpointName,PipeDirection.InOut,MaximumPeers+1,PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly,4096,4096);
                try
                {
                    listening.TrySetResult();await pipe.WaitForConnectionAsync(lifetime.Token).ConfigureAwait(false);
                    if(peers.Count>=MaximumPeers)
                    {
                        using var frames=new UiHostPipeFrame(pipe);
                        using var limit=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);limit.CancelAfter(frameTimeout);
                        await frames.WriteAsync(new UiHostPipeHello(1,dispatcher.HostGeneration,dispatcher.RoutingReady,false),limit.Token).ConfigureAwait(false);
                        continue;
                    }
                    var id=Interlocked.Increment(ref sequence);
                    var begin=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var task=ServeAsync(pipe,begin.Task);peers.TryAdd(id,task);pipe=null;begin.SetResult();
                    _=RemovePeerAsync(id,task);
                }
                catch(Exception ex) when(ex is IOException or OperationCanceledException or UnauthorizedAccessException)
                {if(lifetime.IsCancellationRequested)break;}
                finally{pipe?.Dispose();}
            }
        }
        catch(Exception ex){listening.TrySetException(ex);throw;}
    }
    private async Task RemovePeerAsync(long id,Task task)
    {try{await task.ConfigureAwait(false);}finally{peers.TryRemove(id,out _);}}
    private async Task ServeAsync(NamedPipeServerStream pipe,Task begin)
    {
        await begin.ConfigureAwait(false);
        using(pipe)
        using(var frames=new UiHostPipeFrame(pipe))
        using(var peer=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token))
        {
            try
            {
                peer.CancelAfter(frameTimeout);
                await frames.WriteAsync(new UiHostPipeHello(1,dispatcher.HostGeneration,dispatcher.RoutingReady,true),peer.Token).ConfigureAwait(false);
                var text=await frames.ReadAsync(peer.Token).ConfigureAwait(false);
                if(text is null)return;
                var decoded=UiHostPipeProtocol.Decode(text,dispatcher.HostGeneration);
                if(!decoded.IsSuccess)
                {await frames.WriteAsync(Reply(Guid.Empty,"result",decoded.ErrorCode,message:decoded.Message),peer.Token).ConfigureAwait(false);return;}
                var input=decoded.Value!;
                var admitted=dispatcher.Admit(input);
                if(!admitted.IsSuccess)
                {await frames.WriteAsync(Reply(input.RequestId,"result",admitted.ErrorCode,message:admitted.Message),peer.Token).ConfigureAwait(false);return;}
                await frames.WriteAsync(Reply(input.RequestId,"accepted",ErrorCode.Success),peer.Token).ConfigureAwait(false);
                peer.CancelAfter(Timeout.InfiniteTimeSpan);
                // EOF or a second input frame ends this peer's wait, never the dispatcher-owned operation.
                var disconnect=WatchDisconnectAsync(frames,peer);
                try
                {
                    var result=await admitted.Value!.WaitAsync(peer.Token).ConfigureAwait(false);
                    peer.CancelAfter(frameTimeout);
                    await frames.WriteAsync(Reply(input.RequestId,"result",result.ErrorCode,
                        result.IsSuccess?result.Value:null,result.Message),peer.Token).ConfigureAwait(false);
                }
                finally{peer.Cancel();await disconnect.ConfigureAwait(false);}
            }
            catch(Exception ex) when(ex is IOException or OperationCanceledException or DecoderFallbackException or UnauthorizedAccessException){}
        }
    }
    private static async Task WatchDisconnectAsync(UiHostPipeFrame frames,CancellationTokenSource peer)
    {
        try{await frames.ReadAsync(peer.Token).ConfigureAwait(false);peer.Cancel();}
        catch(Exception ex) when(ex is IOException or OperationCanceledException or DecoderFallbackException){peer.Cancel();}
    }
    private UiHostPipeReply Reply(Guid id,string kind,ErrorCode code,Guid? session=null,string? message=null)
        =>new(1,dispatcher.HostGeneration,id,kind,code,session,message);
    public ValueTask DisposeAsync()
    {lock(disposeGate){disposal??=DisposeCoreAsync();return new(disposal);}}
    private async Task DisposeCoreAsync()
    {
        lifetime.Cancel();Exception? failure=null;
        try{await listener.ConfigureAwait(false);}catch(Exception ex){failure=ex;}
        try{await Task.WhenAll(peers.Values.ToArray()).ConfigureAwait(false);}
        catch(Exception ex){failure=failure is null?ex:new AggregateException(failure,ex);}
        finally{lifetime.Dispose();}
        if(failure is not null)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
