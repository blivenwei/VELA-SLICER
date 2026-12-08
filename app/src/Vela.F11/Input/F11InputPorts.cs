using Vela.Contracts;
namespace Vela.F11.Input;

public static class F11InputPolicy
{
    public const int ConfigurationUtf8Bytes = 1_000_000;
    public const int ConfigurationKeys = 5000;
    public static TimeSpan ConfigurationDuration => TimeSpan.FromSeconds(2);
    public const long ImportBytes = 500_000_000;
    public const int ImportObjects = 2000;
    public const long ImportTriangles = 20_000_000;
    public static TimeSpan ImportDuration => TimeSpan.FromSeconds(120);
    public const string CalibrationKey = "u1tco_machine_calibration";
}
public sealed record F11InputCatalog(Guid WorkerGeneration,long InputGeneration,
    IReadOnlySet<string> CurrentConfigurationKeys,IReadOnlyDictionary<string,string> NativeSwitchTypes);
public sealed record F11HistoricalInput(string Path,long DeclaredBytes,bool ProjectOpen);
public enum F11KeyChangeKind { Replaced,Discarded }
public sealed record F11KeyChange(string Key,F11KeyChangeKind Kind,string? ReplacementKey=null);
public sealed record F11StagedInput(int ObjectCount=0,long TriangleCount=0,
    bool NativeSwitchTypesChecked=false,bool HistoricalTcoFilteringApplied=false,
    IReadOnlyList<F11KeyChange>? CompatibilityChanges=null,KernelResult? SceneValidation=null,long? ImportedFileBytes=null);
public sealed record F11InputCommit(Guid WorkerGeneration,long InputGeneration,bool PreviousSlicesAndJobsInvalidated);
/// <summary>Monotonic end-to-end budget. An IPC adapter must bind an equivalent Worker-owned deadline before staging.</summary>
public sealed record F11InputDeadline(TimeProvider Clock,long StartedTimestamp,TimeSpan Duration)
{
    public bool Expired => Clock.GetElapsedTime(StartedTimestamp) >= Duration;
    public TimeSpan Remaining => Duration-Clock.GetElapsedTime(StartedTimestamp);
}
public sealed record F11InputOutcome(ErrorCode ErrorCode,string? Message=null,bool Committed=false,long? InputGeneration=null,
    IReadOnlyList<string>? RejectedKeys=null,IReadOnlyList<F11KeyChange>? CompatibilityChanges=null,KernelResult? SceneValidation=null);
public interface IF11InputWorkerPort
{
    Task<KernelResult<F11InputCatalog>> GetCurrentCatalogAsync(CancellationToken cancellationToken);
    /// <summary>Creates an isolated candidate of this exact generation. No command may mutate the live owner before Commit.</summary>
    Task<KernelResult<IF11StagedInputTransaction>> BeginIsolatedAsync(F11InputCatalog expected,F11InputDeadline deadline,CancellationToken cancellationToken);
}
public interface IF11StagedInputTransaction : IAsyncDisposable
{
    /// <summary>Worker checks native types and invokes the actual configure setter on the candidate. Preserve its ErrorCode/text.</summary>
    Task<KernelResult<F11StagedInput>> ConfigureAsync(string nativeSerializedConfigurationJson,CancellationToken cancellationToken);
    /// <summary>Worker owns file length/count budgets, forward compatibility, key filtering and calibration removal before import,
    /// then validates the scene. Validation failure does not close the candidate.</summary>
    Task<KernelResult<F11StagedInput>> ImportAsync(F11HistoricalInput input,CancellationToken cancellationToken);
    /// <summary>Atomic Worker publication: recheck deadline + worker/input generation, invalidate prior slices/jobs, publish only
    /// with generation+1. Cancellation or an expired deadline before publication preserves live state; a successful publication
    /// returns Success even after late cancellation.</summary>
    Task<KernelResult<F11InputCommit>> CommitAsync(F11InputCatalog expected,F11InputDeadline deadline,CancellationToken cancellationToken);
    /// <summary>Revoke publication, drain the actual native terminal, destroy candidate. Must not return while ignored cancellation can still mutate anything live.</summary>
    Task AbortAndDrainAsync();
}
