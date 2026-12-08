using Vela.Contracts;
namespace Vela.Application;

public sealed class StartupHandshakeBudget : IDisposable
{
    public static TimeSpan NativeDefault => TimeSpan.FromMinutes(5);
    public static TimeSpan ManagedDefault => TimeSpan.FromSeconds(30);
    public static TimeSpan Minimum => TimeSpan.FromSeconds(5);
    public static TimeSpan Maximum => TimeSpan.FromMinutes(10);
    private readonly CancellationTokenSource deadline;
    private readonly CancellationTokenSource linked;
    private readonly CancellationToken caller;
    public TimeSpan Duration { get; }
    public CancellationToken Token => linked.Token;
    public bool DeadlineExpired => deadline.IsCancellationRequested;
    public bool CallerCancellationRequested => caller.IsCancellationRequested;
    private StartupHandshakeBudget(TimeSpan duration, CancellationToken caller, TimeProvider clock)
    {
        Duration=duration;this.caller=caller;
        deadline=new CancellationTokenSource(duration,clock);
        linked=CancellationTokenSource.CreateLinkedTokenSource(caller,deadline.Token);
    }
    public static KernelResult<StartupHandshakeBudget> Create(bool hasNativeLibrary, CancellationToken caller=default,
        TimeSpan? requestedDuration=null, TimeProvider? clock=null)
    {
        var duration=requestedDuration??(hasNativeLibrary?NativeDefault:ManagedDefault);
        if(duration<Minimum||duration>Maximum)
            return new(ErrorCode.InvalidArgument,null,"Startup hello budget must be finite and within 5 to 600 seconds.");
        return new(ErrorCode.Success,new(duration,caller,clock??TimeProvider.System));
    }
    public void Dispose(){linked.Dispose();deadline.Dispose();}
}
