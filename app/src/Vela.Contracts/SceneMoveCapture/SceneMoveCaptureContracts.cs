using System.Collections.Immutable;
namespace Vela.Contracts.SceneMoveCaptureCandidate;

public readonly record struct CapturedAbsoluteOffsetMm(double X,double Y,double Z);
public readonly record struct CapturedStableInstance(ulong StableObjectId,ulong StableInstanceId,CapturedAbsoluteOffsetMm AbsoluteOffsetMm);
// This owned snapshot is observation only. It neither grants Move nor SDK job/query authority.
public sealed record OwnedSceneMoveCaptureCandidate(string BridgeSha256,Guid ModuleOwnerGeneration,
    ulong BridgeContextId,ulong BridgeHostInputEpoch,ulong NativeCaptureGenerationLow,ulong NativeCaptureGenerationHigh,
    ImmutableArray<CapturedStableInstance> Instances);
public sealed record SceneMoveCaptureRequestCandidate(Guid WorkerGeneration,Guid SessionId,long ExpectedSceneRevision,
    ProjectPipelineIdentity InputSourceIdentity,Guid ExpectedModuleOwnerGeneration,string ExpectedBridgeSha256,
    ulong? ExpectedBridgeHostInputEpoch);
public sealed record SceneMoveCaptureReplyCandidate(Guid RequestId,SceneMoveCaptureRequestCandidate HostBinding,
    OwnedSceneMoveCaptureCandidate Snapshot);
