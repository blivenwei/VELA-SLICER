using Vela.Contracts;
namespace Vela.Application;

/// <summary>Owns one Windows UI-host lease, accepted-input dispatcher and all project sessions. Does not show or activate a UI.</summary>
public sealed class UiHostRuntime : IAsyncDisposable
{
    private readonly UiHostInstanceLease lease;
    private readonly ProjectSessionManager manager;
    private readonly UiHostInputDispatcher dispatcher;
    private readonly UiHostPipeServer server;
    private readonly object gate=new();
    private Task? disposal;
    public string EndpointName=>lease.EndpointName;
    public Guid HostGeneration=>dispatcher.HostGeneration;
    public IReadOnlyList<ProjectSession> Sessions=>manager.Sessions;
    internal ProjectSessionManager PresentationManager=>manager;
    private UiHostRuntime(UiHostInstanceLease lease,ProjectSessionManager manager,UiHostInputDispatcher dispatcher,UiHostPipeServer server)
    {this.lease=lease;this.manager=manager;this.dispatcher=dispatcher;this.server=server;}
    public static Task<KernelResult<UiHostRuntime>> StartAsync(string stateDirectory,string productNamespace,WorkerLaunchOptions options,CancellationToken ct=default)
        =>options is null?Task.FromResult(new KernelResult<UiHostRuntime>(ct.IsCancellationRequested?ErrorCode.Cancelled:ErrorCode.InvalidArgument,null))
            :StartAsync(stateDirectory,productNamespace,()=>new KernelResult<WorkerLaunchOptions>(ErrorCode.Success,options),ct);
    /// <summary>Only the elected primary resolves options. Busy secondary instances never invoke this factory.</summary>
    public static async Task<KernelResult<UiHostRuntime>> StartAsync(string stateDirectory,string productNamespace,
        Func<KernelResult<WorkerLaunchOptions>> optionsFactory,CancellationToken ct=default)
    {
        if(ct.IsCancellationRequested)return new(ErrorCode.Cancelled,null);
        if(optionsFactory is null)return new(ErrorCode.InvalidArgument,null);
        var acquired=UiHostInstanceLease.TryAcquire(stateDirectory,productNamespace);
        if(!acquired.IsSuccess)return new(acquired.ErrorCode,null,acquired.Message);
        var lease=acquired.Value!;ProjectSessionManager? manager=null;UiHostInputDispatcher? dispatcher=null;UiHostPipeServer? server=null;
        var published=false;
        try
        {
            ct.ThrowIfCancellationRequested();
            var selected=optionsFactory();
            if(selected is null||!Enum.IsDefined(selected.ErrorCode)||selected.IsSuccess&&selected.Value is null)
                return new(ErrorCode.ProtocolMismatch,null,"Options factory returned an invalid result.");
            if(!selected.IsSuccess)return new(selected.ErrorCode,null,selected.Message);
            ct.ThrowIfCancellationRequested();manager=new(selected.Value!);dispatcher=new(manager);server=new(lease.EndpointName,dispatcher);
            await server.Listening.WaitAsync(ct).ConfigureAwait(false);ct.ThrowIfCancellationRequested();
            var runtime=new UiHostRuntime(lease,manager,dispatcher,server);published=true;return new(ErrorCode.Success,runtime);
        }
        catch(OperationCanceledException){return new(ErrorCode.Cancelled,null);}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){return new(ErrorCode.IoError,null,ex.Message);}
        catch(Exception ex){return new(ErrorCode.InternalError,null,ex.Message);}
        finally
        {
            if(!published)
            {
                // Startup result keeps the original public error; cleanup still attempts every owner.
                try{if(server is not null)await server.DisposeAsync().ConfigureAwait(false);}
                catch(Exception ex){System.Diagnostics.Trace.WriteLine(ErrorCode.InternalError+": startup pipe cleanup: "+ex);}
                try{if(dispatcher is not null)await dispatcher.DisposeAsync().ConfigureAwait(false);}
                catch(Exception ex){System.Diagnostics.Trace.WriteLine(ErrorCode.InternalError+": startup dispatcher cleanup: "+ex);}
                try{if(manager is not null)await manager.DisposeAsync().ConfigureAwait(false);}
                catch(Exception ex){System.Diagnostics.Trace.WriteLine(ErrorCode.InternalError+": startup manager cleanup: "+ex);}
                finally{lease.Dispose();}
            }
        }
    }
    internal KernelResult BindPresentationHandler(Func<ProjectSession,CancellationToken,Task<KernelResult>> presenter)=>dispatcher.BindPresentationHandler(presenter);
    internal KernelResult BindLinkHandler(Func<string,CancellationToken,Task<KernelResult>> handler)=>dispatcher.BindLinkHandler(handler);
    public KernelResult SetReady()=>dispatcher.SetReady();
    public Task<KernelResult<Guid>> RouteAsync(UiHostOpenRequest request,CancellationToken ct=default)=>dispatcher.DispatchAsync(request,ct);
    public Task<KernelResult<ProjectSession>> CreateEmptySessionAsync(CancellationToken ct=default)=>manager.CreateEmptySessionAsync(ct);
    public Task<KernelResult> CloseSessionAsync(Guid sessionId)=>manager.CloseAsync(sessionId);
    public ValueTask DisposeAsync()
    {lock(gate){disposal??=DisposeCoreAsync();return new(disposal);}}
    private async Task DisposeCoreAsync()
    {
        List<Exception>? failures=null;
        try{await server.DisposeAsync().ConfigureAwait(false);}catch(Exception ex){(failures??=[]).Add(ex);}
        try{await dispatcher.DisposeAsync().ConfigureAwait(false);}catch(Exception ex){(failures??=[]).Add(ex);}
        try{await manager.DisposeAsync().ConfigureAwait(false);}catch(Exception ex){(failures??=[]).Add(ex);}
        finally{lease.Dispose();}
        if(failures is {Count:1})System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if(failures is {Count:>1})throw new AggregateException(failures);
    }
}
