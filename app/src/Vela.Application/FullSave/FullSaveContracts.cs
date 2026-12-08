using System.Runtime.CompilerServices;
using Vela.Contracts;
[assembly: InternalsVisibleTo("Vela.FullSaveTransactionTests")]
namespace Vela.Application.FullSave;

public sealed record FullSaveBinding(Guid SessionId,Guid WorkerGeneration,Guid RequestId,Guid AuthorityId,
    ulong NativeRevision,long SceneRevision,Guid ContentKey,long LocationGeneration,string SourceSha256,
    string BridgeSha256,string ResourcesSha256,int SaveSchemaVersion=1,int ComparisonSchemaVersion=1,int UnknownEntryPolicyVersion=1);
public enum FullSaveOverwritePolicy { OverwriteAccepted,RequireUnchanged }
public sealed record FullSaveTargetStamp(bool Exists,long Length,string? Sha256);
public sealed record FullSaveRequest(FullSaveBinding Binding,string? CurrentLocation,string TargetPath,IReadOnlyList<ArchiveEntryManifest> InputEntries,
    string SourceOwnedInputPath,FullSaveOverwritePolicy OverwritePolicy=FullSaveOverwritePolicy.OverwriteAccepted,
    FullSaveTargetStamp? AcceptedTargetStamp=null,IReadOnlyList<string>? ProtectedOwnedPaths=null);
public enum FullSaveComparisonDomain
{ ModelInstances,AllPlatesConfiguration,EmbeddedPresets,PerHeadMappings,Paint,Cut,Cad,TextSvg,Thumbnails,Auxiliary,ProjectMetadata,UnknownRelationships,PublishedConfiguration }
public enum FullSaveEntryDisposition { Generated,Preserved,Rewritten }
public enum FullSaveEntryProof { KnownGeneratedStructure,OpaqueNoReferences,VerifiedReferenceRewrite }
public sealed record FullSaveEntryDecision(string InputPath,string InputSha256,string OutputPath,string OutputSha256,
    FullSaveEntryDisposition Disposition,FullSaveEntryProof Proof);
/// <summary>Native writer terminal plus owned writer-clone/asset lease. Native completion must precede release.</summary>
public sealed record FullSaveNativePrepared(FullSaveBinding Binding,Guid DraftId,bool WriterTerminal,IAsyncDisposable Lease);
/// <summary>Only a real native reopen/comparison backend may supply this proof in production.</summary>
public sealed record FullSaveComparisonReceipt(FullSaveBinding Binding,Guid DraftId,string StageSha256,
    Guid ReopenedProofId,ulong ReopenedNativeRevision,bool FullProject,bool Reopened,bool SemanticsEquivalent,
    IReadOnlyList<FullSaveComparisonDomain> VerifiedDomains,IReadOnlyList<FullSaveEntryDecision> Entries);
internal interface IFullSaveBackend
{
    KernelResult ValidateCapability(FullSaveBinding binding);
    // Cancellation requests a stop; this task settles only after the real writer terminal.
    Task<KernelResult<FullSaveNativePrepared>> PrepareWriterTerminalAsync(FullSaveBinding binding,string stagingPath,CancellationToken cancellationToken);
    Task<KernelResult<FullSaveComparisonReceipt>> ReopenCompareAsync(FullSaveNativePrepared prepared,string stageSha256,
        IReadOnlyList<ArchiveEntryManifest> entries,CancellationToken cancellationToken);
}
public sealed record FullSaveCommitCandidate(FullSaveBinding Binding,string TargetPath,FullSaveOwnedInput OwnedInput,
    FullSaveComparisonReceipt NativeReceipt,ProjectInputMetadata Metadata,IReadOnlyList<ArchiveEntryManifest> Entries,
    FullSaveOverwritePolicy OverwritePolicy,FullSaveTargetStamp? AcceptedTargetStamp);
internal delegate bool FullSaveCommit(FullSaveCommitCandidate candidate,Action publisher);
public sealed class FullSaveReceipt : IDisposable
{
    public FullSaveCommitCandidate Saved { get; }
    public IReadOnlyList<string> CleanupWarnings {get;}
    internal FullSaveReceipt(FullSaveCommitCandidate saved,List<string> warnings){Saved=saved;CleanupWarnings=warnings.AsReadOnly();}
    public void Dispose()=>Saved.OwnedInput.Dispose();
}
