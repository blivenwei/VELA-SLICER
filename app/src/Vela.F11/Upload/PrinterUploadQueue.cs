using Vela.Contracts;
using System.Diagnostics;
namespace Vela.F11.Upload;
/// <summary>Memory-only per-printer scheduler for metadata. The mandatory gate is checked before admission and every attempt; a
/// production dispatcher must still borrow its content through the real controlled output path. This queue cannot send a stream.</summary>
public sealed class PrinterUploadQueue<TRequest> : IAsyncDisposable where TRequest : notnull
{
    private readonly object sync = new();
    private readonly IUploadAttemptDispatcher<TRequest> dispatcher;
    private readonly Func<TRequest,CancellationToken,Task<KernelResult>> gate;
    private readonly IUploadQueueClock clock;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Dictionary<string,Printer> printers = new(StringComparer.Ordinal);
    private readonly HashSet<Task> pendingAdmissions = new();
    private bool stopped;
    private TaskCompletionSource<bool>? disposal;
    private sealed class Printer
    {
        public readonly LinkedList<Job> Waiting = new();
        public readonly HashSet<Guid> Outstanding = new();
        public Job? Active;
        public bool TransportActive, Running;
        public Task? Pump;
        public CancellationTokenSource? CircuitDelay;
        public PrinterCircuitState Circuit;
        public int ExplicitFailures;
        public TimeSpan OpenedAt, OpenDuration = F11UploadPolicy.InitialOpenDuration;
    }
    private sealed class Job(Guid id,TRequest request,long bytes,CancellationTokenSource cancellation)
    {
        public readonly Guid Id = id;
        public readonly TRequest Request = request;
        public readonly long Bytes = bytes;
        public readonly CancellationTokenSource Cancellation = cancellation;
        public readonly TaskCompletionSource<UploadAttemptOutcome> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public LinkedListNode<Job>? Node;
        public CancellationTokenRegistration Registration;
        public bool PriorUnknown;
        public void Release(){Registration.Unregister();Cancellation.Dispose();}
    }
    private sealed class SystemClock : IUploadQueueClock
    {
        private readonly Stopwatch watch = Stopwatch.StartNew();
        public TimeSpan Elapsed => watch.Elapsed;
        public Task DelayAsync(TimeSpan delay,CancellationToken ct) => Task.Delay(delay,ct);
    }
    public PrinterUploadQueue(IUploadAttemptDispatcher<TRequest> dispatcher,
        Func<TRequest,CancellationToken,Task<KernelResult>> gate, IUploadQueueClock? clock = null)
    {
        this.dispatcher=dispatcher??throw new ArgumentNullException(nameof(dispatcher));
        this.gate=gate??throw new ArgumentNullException(nameof(gate));this.clock=clock??new SystemClock();
    }
    public async Task<KernelResult<UploadQueueTicket>> EnqueueAsync(string printer, Guid requestId, TRequest request,
        long bytes, CancellationToken cancellationToken = default)
    {
        if(string.IsNullOrWhiteSpace(printer)||requestId==Guid.Empty||request is null||request is Stream||bytes<0)
            return new(ErrorCode.InvalidArgument,null,"Metadata identity and nonnegative byte length are required.");
        CancellationTokenSource admission;
        TaskCompletionSource<bool> admissionDone;
        lock(sync)
        {
            if(stopped||cancellationToken.IsCancellationRequested)return new(ErrorCode.Cancelled,null);
            // Registration and token acquisition share the disposal lock, so Dispose cannot release lifetime between the stopped check and
            // creation of this operation.
            admission=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken,lifetime.Token);
            admissionDone=new(TaskCreationOptions.RunContinuationsAsynchronously);
            pendingAdmissions.Add(admissionDone.Task);
        }
        try
        {
            var checkedGate=await CheckGate(request,admission.Token).ConfigureAwait(false);
            if(!checkedGate.IsSuccess)return new(checkedGate.ErrorCode,null,checkedGate.Message);
            lock(sync)
            {
                if(stopped||admission.IsCancellationRequested)return new(ErrorCode.Cancelled,null);
                if(!printers.TryGetValue(printer,out var state)){state=new();printers.Add(printer,state);}
                RefreshCircuit(state);
                if(state.Circuit==PrinterCircuitState.Open)return new(ErrorCode.Busy,null,"This printer's upload circuit is open.");
                if(state.Outstanding.Contains(requestId))return new(ErrorCode.InvalidArgument,null,"Request is already outstanding for this printer.");
                if(state.Outstanding.Count>=F11UploadPolicy.Capacity)return new(ErrorCode.Busy,null,"This printer's eight upload slots are full.");
                var job=new Job(requestId,request,bytes,CancellationTokenSource.CreateLinkedTokenSource(cancellationToken,lifetime.Token));
                state.Outstanding.Add(requestId);job.Node=state.Waiting.AddLast(job);
                job.Registration=job.Cancellation.Token.Register(()=>CancelWaiting(state,job));
                if(!state.Outstanding.Contains(requestId))job.Registration.Unregister();
                if(!state.Running&&state.Waiting.Count>0)
                {state.Running=true;state.Pump=Task.Run(()=>RunPrinter(state));}
                return new(ErrorCode.Success,new(requestId,printer,job.Completion.Task));
            }
        }
        finally
        {
            admission.Dispose();
            lock(sync){pendingAdmissions.Remove(admissionDone.Task);admissionDone.TrySetResult(true);}
        }
    }
    private async Task<KernelResult> CheckGate(TRequest request,CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();var result=await gate(request,ct).ConfigureAwait(false);
            return result is not null&&Enum.IsDefined(result.ErrorCode)?result:new(ErrorCode.ProtocolMismatch,"Invalid gate response.");
        }
        catch(OperationCanceledException){return new(ErrorCode.Cancelled);}
        catch(Exception ex){return new(ErrorCode.InternalError,"Gate failed: "+ex.Message);}
    }
    private void CancelWaiting(Printer state,Job job)
    {
        lock(sync)
        {
            if(job.Node is null)return;state.Waiting.Remove(job.Node);job.Node=null;state.Outstanding.Remove(job.Id);
            job.Completion.TrySetResult(Cancelled(job.PriorUnknown));job.Release();
        }
    }
    private void RefreshCircuit(Printer state,TimeSpan? observedElapsed=null)
    {
        if(state.Circuit==PrinterCircuitState.Open&&(observedElapsed??clock.Elapsed)-state.OpenedAt>=state.OpenDuration)
            state.Circuit=PrinterCircuitState.HalfOpen;
    }
    private async Task RunPrinter(Printer state)
    {
        while(true)
        {
            Job? job=null;bool halfOpen=false;CancellationTokenSource? cooldown=null;TimeSpan delay=default;
            lock(sync)
            {
                if(stopped||state.Waiting.Count==0){state.Running=false;return;}
                // A single clock snapshot must govern both the open-state decision and its remaining delay.
                // A second read can cross the deadline and turn a valid cooldown into a negative Task.Delay.
                var observedElapsed=state.Circuit==PrinterCircuitState.Open?clock.Elapsed:TimeSpan.Zero;
                RefreshCircuit(state,observedElapsed);
                if(state.Circuit==PrinterCircuitState.Open)
                {
                    delay=state.OpenDuration-(observedElapsed-state.OpenedAt);
                    cooldown=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);state.CircuitDelay=cooldown;
                }
                else
                {
                    job=state.Waiting.First!.Value;state.Waiting.RemoveFirst();job.Node=null;state.Active=job;
                    halfOpen=state.Circuit==PrinterCircuitState.HalfOpen;
                }
            }
            if(cooldown is not null)
            {
                try{await clock.DelayAsync(delay,cooldown.Token).ConfigureAwait(false);}
                catch(OperationCanceledException)when(cooldown.IsCancellationRequested){ }
                finally{lock(sync)if(ReferenceEquals(state.CircuitDelay,cooldown))state.CircuitDelay=null;cooldown.Dispose();}
                continue;
            }
            var terminal=await RunJob(state,job!,halfOpen).ConfigureAwait(false);
            lock(sync)
            {
                state.Active=null;state.TransportActive=false;state.Outstanding.Remove(job!.Id);
                job.Completion.TrySetResult(terminal);job.Release();
            }
        }
    }
    private async Task<UploadAttemptOutcome> RunJob(Printer state,Job job,bool halfOpen)
    {
        for(int attempt=1;attempt<=F11UploadPolicy.MaximumRetries+1;attempt++)
        {
            if(job.Cancellation.IsCancellationRequested)return Cancelled(job.PriorUnknown);
            var checkedGate=await CheckGate(job.Request,job.Cancellation.Token).ConfigureAwait(false);
            if(!checkedGate.IsSuccess)
                return new(checkedGate.ErrorCode,checkedGate.ErrorCode==ErrorCode.Cancelled?UploadAttemptDisposition.Cancelled:UploadAttemptDisposition.PermanentFailure,
                    UnknownDeliveryObserved:job.PriorUnknown,Message:checkedGate.Message);
            if(job.Cancellation.IsCancellationRequested)return Cancelled(job.PriorUnknown);
            UploadAttemptOutcome result;
            lock(sync)state.TransportActive=true;
            try
            {
                var context=new UploadAttemptContext(attempt,F11UploadPolicy.ConnectTimeout,F11UploadPolicy.TransferTimeout(job.Bytes),job.PriorUnknown);
                // Timeouts belong to the actual dispatcher. Never abandon its borrowed lease with WaitAsync.
                result=Normalize(await dispatcher.DispatchAsync(job.Request,context,job.Cancellation.Token).ConfigureAwait(false));
            }
            catch(Exception ex)
            {
                // A throwing dispatcher supplied no send-stage evidence: retain unknown. Cancellation does not establish NotSent and cannot
                // authorize automatic resending.
                result=new(ex is OperationCanceledException?ErrorCode.Cancelled:ErrorCode.InternalError,
                    UploadAttemptDisposition.AwaitingConfirmation,UnknownDeliveryObserved:true,Message:ex.Message);
            }
            finally{lock(sync)state.TransportActive=false;}
            job.PriorUnknown|=result.UnknownDeliveryObserved;result=result with{UnknownDeliveryObserved=job.PriorUnknown};
            lock(sync)
            {
                if(result.Disposition==UploadAttemptDisposition.Delivered)
                {state.Circuit=PrinterCircuitState.Closed;state.ExplicitFailures=0;state.OpenDuration=F11UploadPolicy.InitialOpenDuration;}
                else if(F11UploadPolicy.IsExplicitFailure(result))
                {
                    state.ExplicitFailures++;
                    if(halfOpen||state.ExplicitFailures>=F11UploadPolicy.ExplicitFailuresToOpen)
                    {
                        state.OpenDuration=halfOpen?TimeSpan.FromTicks(Math.Min(F11UploadPolicy.MaximumOpenDuration.Ticks,state.OpenDuration.Ticks*2)):F11UploadPolicy.InitialOpenDuration;
                        state.OpenedAt=clock.Elapsed;state.Circuit=PrinterCircuitState.Open;
                    }
                }
            }
            if(halfOpen||!F11UploadPolicy.IsRetryable(result)||attempt>F11UploadPolicy.MaximumRetries)return result;
            lock(sync)if(state.Circuit==PrinterCircuitState.Open)return result;
            try{await clock.DelayAsync(F11UploadPolicy.RetryDelay(attempt),job.Cancellation.Token).ConfigureAwait(false);}
            catch(OperationCanceledException)when(job.Cancellation.IsCancellationRequested){return Cancelled(job.PriorUnknown);}
        }
        throw new InvalidOperationException("Upload attempt budget exceeded.");
    }
    private static UploadAttemptOutcome Cancelled(bool priorUnknown=false)
        =>new(ErrorCode.Cancelled,UploadAttemptDisposition.Cancelled,UnknownDeliveryObserved:priorUnknown);
    private static UploadAttemptOutcome Normalize(UploadAttemptOutcome? result)
    {
        bool valid=result is not null&&Enum.IsDefined(result.ErrorCode)&&Enum.IsDefined(result.Disposition)&&Enum.IsDefined(result.Failure);
        if(valid)
        {
            valid=result!.Disposition switch
            {
                UploadAttemptDisposition.Delivered=>result.ErrorCode==ErrorCode.Success&&result.Failure==UploadFailureKind.None,
                UploadAttemptDisposition.RetryableFailure=>result.ErrorCode!=ErrorCode.Success&&F11UploadPolicy.IsRetryable(result),
                UploadAttemptDisposition.PermanentFailure=>result.ErrorCode!=ErrorCode.Success&&result.Failure is UploadFailureKind.None or UploadFailureKind.Client4xx or UploadFailureKind.DamagedDelivery,
                UploadAttemptDisposition.AwaitingConfirmation=>result.ErrorCode!=ErrorCode.Success&&result.Failure==UploadFailureKind.None&&result.UnknownDeliveryObserved,
                UploadAttemptDisposition.Cancelled=>result.ErrorCode==ErrorCode.Cancelled&&result.Failure==UploadFailureKind.None,
                _=>false
            };
        }
        return valid?result!:new(ErrorCode.ProtocolMismatch,UploadAttemptDisposition.PermanentFailure,Message:"Invalid structured upload outcome.");
    }
    public KernelResult RequestManualRetry(string printer)
    {
        CancellationTokenSource? wake=null;
        lock(sync)
        {
            if(stopped)return new(ErrorCode.Cancelled);
            if(string.IsNullOrWhiteSpace(printer)||!printers.TryGetValue(printer,out var state))return new(ErrorCode.InvalidArgument);
            if(state.Circuit==PrinterCircuitState.Open){state.Circuit=PrinterCircuitState.HalfOpen;wake=state.CircuitDelay;}
        }
        try{wake?.Cancel();}catch(ObjectDisposedException){ }
        return new(ErrorCode.Success);
    }
    public PrinterUploadSnapshot Snapshot(string printer)
    {
        lock(sync)
        {
            if(!printers.TryGetValue(printer,out var state))return new(0,false,PrinterCircuitState.Closed,0,F11UploadPolicy.InitialOpenDuration);
            RefreshCircuit(state);return new(state.Outstanding.Count,state.TransportActive,state.Circuit,state.ExplicitFailures,state.OpenDuration);
        }
    }
    public ValueTask DisposeAsync()
    {
        Task[] pumps;TaskCompletionSource<bool> completion;
        lock(sync)
        {
            if(disposal is not null)return new(disposal.Task);
            stopped=true;disposal=completion=new(TaskCreationOptions.RunContinuationsAsynchronously);
            foreach(var state in printers.Values)
            {
                while(state.Waiting.First is { } node)
                {
                    var job=node.Value;state.Waiting.RemoveFirst();job.Node=null;state.Outstanding.Remove(job.Id);
                    job.Completion.TrySetResult(Cancelled(job.PriorUnknown));job.Release();
                }
            }
            pumps=printers.Values.Select(p=>p.Pump).OfType<Task>().Concat(pendingAdmissions).ToArray();
        }
        lifetime.Cancel();_=JoinPumps(pumps,completion);return new(completion.Task);
    }
    private async Task JoinPumps(Task[] pumps,TaskCompletionSource<bool> completion)
    {
        try{await Task.WhenAll(pumps).ConfigureAwait(false);completion.TrySetResult(true);}
        catch(Exception ex){completion.TrySetException(ex);}
        finally{lifetime.Dispose();}
    }
}
