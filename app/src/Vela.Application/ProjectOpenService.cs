using Vela.Contracts;
namespace Vela.Application;

internal sealed class ProjectInputException(ErrorCode code,string message) : Exception(message)
{ public ErrorCode ErrorCode { get; }=code; }
internal enum ProjectInputCheckpoint { SourceOwned, ArchiveValidated }

public sealed class PreparedProjectInput : IDisposable
{
    private readonly SnapshotStore owner;
    private readonly CancellationToken sessionLifetime,requestCancellation;
    private int state;
    public string OriginalSourcePath { get; }
    public string OwnedPath { get; }
    public ProjectPipelineIdentity Identity { get; }
    public ProjectInputMetadata Metadata { get; }
    public IReadOnlyList<ArchiveEntryManifest> Entries { get; }
    internal PreparedProjectInput(SnapshotStore owner,string source,OwnedInputSnapshot snapshot,
        ProjectPipelineIdentity identity,ProjectInputMetadata metadata,IReadOnlyList<ArchiveEntryManifest> entries,
        CancellationToken sessionLifetime,CancellationToken requestCancellation)
    {
        this.owner=owner; OriginalSourcePath=source; OwnedPath=snapshot.Path; Identity=identity;
        Metadata=metadata; Entries=Array.AsReadOnly(entries.ToArray());
        this.sessionLifetime=sessionLifetime; this.requestCancellation=requestCancellation;
    }
    public ErrorCode ValidateBinding(ProjectPipelineIdentity identity) =>
        Volatile.Read(ref state)==1 || owner.IsDisposed || sessionLifetime.IsCancellationRequested || requestCancellation.IsCancellationRequested
            ? ErrorCode.Cancelled : Identity==identity ? ErrorCode.Success : ErrorCode.ProtocolMismatch;
    internal void MarkCommitted()
    {
        var previous=Interlocked.CompareExchange(ref state,2,0);
        ObjectDisposedException.ThrowIf(previous==1,this);
    }
    public void Dispose()
    { if(Interlocked.Exchange(ref state,1)==0) owner.ReleaseLease(OwnedPath); }
}

public sealed class ProjectOpenService : IAsyncDisposable
{
    public const int MaximumPendingPreparations=8;
    private readonly SnapshotStore assets;
    private readonly bool ownsStore;
    private readonly ProjectInputLimits limits;
    private readonly Func<long>? currentRevision;
    private readonly SemaphoreSlim prepareGate=new(1,1);
    private readonly CancellationTokenSource lifetime=new();
    private readonly object operationGate=new();
    private readonly HashSet<TaskCompletionSource> operations=[];
    private Task? disposal;
    private bool closing;
    public Guid SessionId { get; }
    internal Func<ProjectInputCheckpoint,Task>? CheckpointObserver { get; set; }

    public ProjectOpenService(ProjectInputLimits? limits=null)
        :this(new SnapshotStore(),Guid.NewGuid(),null,limits,true) { }
    internal ProjectOpenService(SnapshotStore assets,Guid sessionId,Func<long>? revision,ProjectInputLimits? limits=null)
        :this(assets,sessionId,revision,limits,false) { }
    private ProjectOpenService(SnapshotStore assets,Guid sessionId,Func<long>? revision,ProjectInputLimits? limits,bool ownsStore)
    { this.assets=assets; SessionId=sessionId; currentRevision=revision; this.limits=limits??new(); this.ownsStore=ownsStore; }

    public async Task<KernelResult<PreparedProjectInput>> PrepareAsync(ProjectOpenRequest request,CancellationToken cancellationToken=default)
    {
        TaskCompletionSource completion;
        lock(operationGate)
        {
            if(closing || cancellationToken.IsCancellationRequested) return new(ErrorCode.Cancelled,null);
            if(operations.Count>=MaximumPendingPreparations) return new(ErrorCode.Busy,null,"Input preparation queue is full.");
            completion=new(TaskCreationOptions.RunContinuationsAsynchronously);
            operations.Add(completion);
        }
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken,lifetime.Token);
        var ct=linked.Token;
        bool entered=false,published=false;
        string? owned=null;
        try
        {
            ct.ThrowIfCancellationRequested();
            if(request is null || request.SessionId!=SessionId || request.RequestId==Guid.Empty || request.ExpectedRevision<0 ||
                string.IsNullOrWhiteSpace(request.SourcePath) || !Enum.IsDefined(request.Intent) || !Enum.IsDefined(request.Origin))
                return new(ErrorCode.InvalidArgument,null,"Invalid project-open request identity or path.");
            ValidateLimits(limits);
            var source=Path.GetFullPath(request.SourcePath);
            await prepareGate.WaitAsync(ct); entered=true;
            if(currentRevision is not null && currentRevision()!=request.ExpectedRevision)
                return new(ErrorCode.Cancelled,null,"Scene changed before preparing the input.");
            // Hashing and ZIP checks never run on the caller UI thread.
            return await Task.Run(async ()=>
            {
                var snapshot=await assets.CopyInputAsync(source,limits.MaximumFileBytes,ct);
                owned=snapshot.Path;
                if(CheckpointObserver is { } observer) await observer(ProjectInputCheckpoint.SourceOwned);
                ct.ThrowIfCancellationRequested();
                var metadata=new ProjectInputMetadata(ProjectInputKind.NativeFile);
                IReadOnlyList<ArchiveEntryManifest> entries=Array.Empty<ArchiveEntryManifest>();
                var extension=Path.GetExtension(source);
                // Binary STL has an arbitrary 80-byte header; PK bytes do not make it an archive.
                // The native STL reader never extracts ZIP content. Every 3MF still takes this gate.
                if(extension.Equals(".3mf",StringComparison.OrdinalIgnoreCase) ||
                    (!extension.Equals(".stl",StringComparison.OrdinalIgnoreCase) && SafeProjectArchive.HasZipSignature(snapshot.Path)))
                {
                    var inspection=await SafeProjectArchive.InspectAsync(snapshot.Path,limits,ct);
                    entries=inspection.Entries;
                    metadata=inspection.Metadata;
                    if(Path.GetExtension(source).Equals(".3mf",StringComparison.OrdinalIgnoreCase) &&
                        !entries.Any(x=>x.Path=="3D/3dmodel.model"))
                        throw new ProjectInputException(ErrorCode.ImportFailed,"3MF has no primary model part.");
                }
                if(CheckpointObserver is { } validated) await validated(ProjectInputCheckpoint.ArchiveValidated);
                ct.ThrowIfCancellationRequested();
                if(currentRevision is not null && currentRevision()!=request.ExpectedRevision)
                    return new KernelResult<PreparedProjectInput>(ErrorCode.Cancelled,null,"Scene changed while preparing the input.");
                var identity=new ProjectPipelineIdentity(SessionId,request.RequestId,request.ExpectedRevision,snapshot.Sha256);
                var result=new PreparedProjectInput(assets,source,snapshot,identity,metadata,entries,lifetime.Token,cancellationToken);
                published=true;
                return new KernelResult<PreparedProjectInput>(ErrorCode.Success,result);
            },ct);
        }
        catch(OperationCanceledException) { return new(ErrorCode.Cancelled,null); }
        catch(ProjectInputException ex) { return new(ex.ErrorCode,null,ex.Message); }
        catch(Exception ex) when(ProjectInputFailure.From(ex) is { } plain) { return new(plain.ErrorCode,null,plain.Message); }
        catch(InvalidDataException ex) { return new(ErrorCode.ImportFailed,null,ex.Message); }
        catch(Exception ex) when(ex is System.Text.Json.JsonException or System.Text.DecoderFallbackException)
        { return new(ErrorCode.ImportFailed,null,ex.Message); }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError,null,ex.Message); }
        catch(Exception ex) when(ex is ArgumentException or NotSupportedException) { return new(ErrorCode.InvalidArgument,null,ex.Message); }
        catch(OverflowException ex) { return new(ErrorCode.Unsupported,null,ex.Message); }
        finally
        {
            try { if(owned is not null && !published) assets.Release(owned); }
            finally
            {
                if(entered) prepareGate.Release();
                lock(operationGate) operations.Remove(completion);
                completion.TrySetResult();
            }
        }
    }

    private static void ValidateLimits(ProjectInputLimits value)
    {
        if(value.MaximumFileBytes<1 || value.MaximumEntries<1 ||
            value.MaximumCentralDirectoryBytes<1 || value.RatioCheckMinimumBytes<1 || value.MaximumSettingsBytes<1 ||
            !double.IsFinite(value.MaximumCompressionRatio) || value.MaximumCompressionRatio<1)
            throw new ArgumentException("Input budgets must be positive and finite.");
    }
    public ValueTask DisposeAsync()
    { lock(operationGate) return new(disposal??=DisposeCoreAsync()); }
    private async Task DisposeCoreAsync()
    {
        Task[] pending;
        lock(operationGate) { closing=true; pending=operations.Select(x=>x.Task).ToArray(); }
        lifetime.Cancel();
        await Task.WhenAll(pending);
        if(ownsStore) assets.Dispose();
        lifetime.Dispose();
    }
}
