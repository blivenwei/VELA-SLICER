using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Vela.Contracts;
namespace Vela.Application;

/// <summary>Bounded accepted-input ownership. Completion means routing committed, not merely received.
/// Transport, host election and UI activation are separate; this adapter does not own the manager.</summary>
public sealed class UiHostInputDispatcher : IAsyncDisposable
{
    public const int MaximumPendingRequests=8;
    public const int MaximumRememberedRequests=64;
    private static readonly TimeSpan ReplayLifetime=TimeSpan.FromMinutes(5);
    private readonly ProjectSessionManager manager;
    private readonly object gate=new();
    private readonly Dictionary<Guid,Entry> entries=[];
    private readonly Queue<Guid> completed=[];
    private readonly Channel<Entry> queue=Channel.CreateBounded<Entry>(new BoundedChannelOptions(MaximumPendingRequests)
        {SingleReader=true,SingleWriter=false,AllowSynchronousContinuations=false});
    private readonly TaskCompletionSource ready=new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource lifetime=new();
    private readonly Task pump;
    private Task? disposal;
    private int pending;
    private Func<ProjectSession,CancellationToken,Task<KernelResult>>? presentationHandler;
    private Func<string,CancellationToken,Task<KernelResult>>? linkHandler;
    public Guid HostGeneration {get;}=Guid.NewGuid();
    public bool RoutingReady {get{lock(gate)return disposal is null&&ready.Task.IsCompletedSuccessfully;}}
    public UiHostInputDispatcher(ProjectSessionManager manager)
    {ArgumentNullException.ThrowIfNull(manager);this.manager=manager;pump=RunAsync();}

    public KernelResult SetReady()
    {
        lock(gate)
        {if(disposal is not null)return new(ErrorCode.Cancelled);ready.TrySetResult();return new(ErrorCode.Success);}
    }
    /// <summary>Trusted UI adapter binds once before Ready; core-only harnesses may omit presentation.</summary>
    internal KernelResult BindPresentationHandler(Func<ProjectSession,CancellationToken,Task<KernelResult>> handler)
    {
        if(handler is null)return new(ErrorCode.InvalidArgument);
        lock(gate)
        {
            if(disposal is not null)return new(ErrorCode.Cancelled);
            if(ready.Task.IsCompleted||presentationHandler is not null)return new(ErrorCode.Busy,"Presentation binding is already fixed.");
            presentationHandler=handler;return new(ErrorCode.Success);
        }
    }
    /// <summary>The desktop's slicer link handler, bound once before Ready; without it links are Unsupported.</summary>
    internal KernelResult BindLinkHandler(Func<string,CancellationToken,Task<KernelResult>> handler)
    {
        if(handler is null)return new(ErrorCode.InvalidArgument);
        lock(gate)
        {
            if(disposal is not null)return new(ErrorCode.Cancelled);
            if(ready.Task.IsCompleted||linkHandler is not null)return new(ErrorCode.Busy,"Link binding is already fixed.");
            linkHandler=handler;return new(ErrorCode.Success);
        }
    }
    public Task<KernelResult<Guid>> DispatchAsync(UiHostOpenRequest request,CancellationToken ct=default)
    {
        if(ct.IsCancellationRequested)return Result(ErrorCode.Cancelled);
        var admitted=Admit(request);
        return admitted.IsSuccess?WaitAsync(admitted.Value!,ct):Result(admitted.ErrorCode,admitted.Message);
    }
    internal KernelResult<Task<KernelResult<Guid>>> Admit(UiHostOpenRequest request)
    {
        var frozen=UiHostInputProtocol.Freeze(request,HostGeneration);
        if(!frozen.IsSuccess)return new(frozen.ErrorCode,null,frozen.Message);
        var input=frozen.Value!;
        // The receiver parses the link itself; the sender is not trusted.
        if(input.Kind==UiHostRequestKind.OpenLink&&SlicerLinks.ParseCommandLine(input.Link) is null)
            return new(ErrorCode.InvalidArgument,null,"The link is not a slicer link this program handles.");
        var fingerprint=Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(input,WorkerProtocol.JsonOptions))));
        Task<KernelResult<Guid>> task;
        lock(gate)
        {
            if(disposal is not null)return new(ErrorCode.Cancelled,null);
            PruneCompleted();
            if(entries.TryGetValue(input.RequestId,out var existing))
            {
                if(existing.Fingerprint!=fingerprint)return new(ErrorCode.InvalidArgument,null,"Request identity was reused with different input.");
                task=existing.Completion.Task;
            }
            else
            {
                if(pending>=MaximumPendingRequests)return new(ErrorCode.Busy,null,"UI input queue is full.");
                while(entries.Count>=MaximumRememberedRequests&&completed.TryDequeue(out var oldest))entries.Remove(oldest);
                if(entries.Count>=MaximumRememberedRequests)return new(ErrorCode.Busy,null,"UI input replay budget is full.");
                var entry=new Entry(input,fingerprint);entries.Add(input.RequestId,entry);pending++;
                if(!queue.Writer.TryWrite(entry))
                {entries.Remove(input.RequestId);pending--;return new(ErrorCode.Busy,null,"UI input queue is full.");}
                task=entry.Completion.Task;
            }
        }
        return new(ErrorCode.Success,task);
    }
    private static Task<KernelResult<Guid>> Result(ErrorCode code,string? message=null)=>Task.FromResult(new KernelResult<Guid>(code,Guid.Empty,message));
    private static async Task<KernelResult<Guid>> WaitAsync(Task<KernelResult<Guid>> task,CancellationToken ct)
    {try{return await task.WaitAsync(ct);}catch(OperationCanceledException){return new(ErrorCode.Cancelled,Guid.Empty);}}
    private void PruneCompleted()
    {
        while(completed.TryPeek(out var id)&&entries.TryGetValue(id,out var entry)
            &&Stopwatch.GetElapsedTime(entry.CompletedAt)>=ReplayLifetime)
        {completed.Dequeue();entries.Remove(id);}
    }
    private async Task RunAsync()
    {
        try
        {
            await ready.Task.WaitAsync(lifetime.Token);
            await foreach(var entry in queue.Reader.ReadAllAsync(lifetime.Token))
            {
                KernelResult<Guid> result;
                try
                {
                    var input=entry.Input;
                    Func<ProjectSession,CancellationToken,Task<KernelResult>>? presenter;
                    Func<string,CancellationToken,Task<KernelResult>>? links;
                    lock(gate){presenter=presentationHandler;links=linkHandler;}
                    if(input.Kind==UiHostRequestKind.OpenLink)
                    {
                        var active=manager.ActiveSessionId;
                        var session=manager.Sessions.FirstOrDefault(x=>x.SessionId==active);
                        if(presenter is null||links is null)result=new(ErrorCode.Unsupported,Guid.Empty,"Links require an actual UI link handler.");
                        else if(session is null)result=new(ErrorCode.Busy,Guid.Empty,"No live session is available for the link.");
                        else
                        {
                            result=await Present(session,presenter,lifetime.Token);
                            if(result.IsSuccess)
                            {
                                var opened=await links(input.Link!,lifetime.Token);
                                if(!opened.IsSuccess)result=new(opened.ErrorCode,Guid.Empty,opened.Message);
                            }
                        }
                    }
                    else if(input.Kind==UiHostRequestKind.ActivateExisting)
                    {
                        var active=manager.ActiveSessionId;
                        var session=manager.Sessions.FirstOrDefault(x=>x.SessionId==active);
                        if(presenter is null)result=new(ErrorCode.Unsupported,Guid.Empty,"Activation requires an actual UI presenter.");
                        else if(session is null)result=new(ErrorCode.Busy,Guid.Empty,"No live session is available for activation.");
                        else result=await Present(session,presenter,lifetime.Token);
                    }
                    else if(input.Intent!=ProjectOpenIntent.OpenProject||input.Paths.Count!=1||input.TargetSessionId.HasValue)
                        result=new(ErrorCode.Unsupported,Guid.Empty,"This route currently supports one untargeted complete project; the batch was not partially opened.");
                    else
                    {
                        // A file a tab already holds opens again as a copy tab.
                        var opened=await manager.OpenProjectAsync(input.Paths[0],lifetime.Token,input.Origin,copyWhenHeld:true);
                        if(opened.IsSuccess&&opened.Value is { } session)
                            result=presenter is null?new(ErrorCode.Success,session.SessionId):await Present(session,presenter,lifetime.Token);
                        else result=new(opened.IsSuccess?ErrorCode.InternalError:opened.ErrorCode,Guid.Empty,opened.Message);
                    }
                }
                catch(OperationCanceledException){result=new(ErrorCode.Cancelled,Guid.Empty);}
                catch(Exception ex){result=new(ErrorCode.InternalError,Guid.Empty,ex.Message);}
                lock(gate)
                {
                    entry.CompletedAt=Stopwatch.GetTimestamp();pending--;completed.Enqueue(entry.Input.RequestId);
                    entry.Completion.TrySetResult(result);
                }
            }
        }
        catch(OperationCanceledException) when(lifetime.IsCancellationRequested){}
        finally
        {
            lock(gate)
            {foreach(var entry in entries.Values)entry.Completion.TrySetResult(new(ErrorCode.Cancelled,Guid.Empty));pending=0;}
        }
    }
    private static async Task<KernelResult<Guid>> Present(ProjectSession session,Func<ProjectSession,CancellationToken,Task<KernelResult>> presenter,CancellationToken ct)
    {
        var shown=await presenter(session,ct);
        return shown.IsSuccess?new(ErrorCode.Success,session.SessionId)
            :new(shown.ErrorCode,Guid.Empty,"The session remains owned; presentation failed: "+shown.Message);
    }
    public ValueTask DisposeAsync()
    {
        lock(gate)
        {
            if(disposal is null)
            {var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);disposal=done.Task;_ = DisposeCoreAsync(done);}
            return new(disposal);
        }
    }
    private async Task DisposeCoreAsync(TaskCompletionSource done)
    {
        try{lifetime.Cancel();queue.Writer.TryComplete();await pump;lifetime.Dispose();done.TrySetResult();}
        catch(Exception ex){done.TrySetException(ex);}
    }
    private sealed class Entry(UiHostOpenRequest input,string fingerprint)
    {
        public UiHostOpenRequest Input {get;}=input;
        public string Fingerprint {get;}=fingerprint;
        public long CompletedAt {get;set;}
        public TaskCompletionSource<KernelResult<Guid>> Completion {get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
