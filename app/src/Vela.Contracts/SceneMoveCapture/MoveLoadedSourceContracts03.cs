namespace Vela.Contracts.SceneMoveCaptureCandidate;

// Public owned data carriers, not proof constructors. Worker accepts source facts only from its private successful import
// transaction; callers cannot post these replies as authority.
public sealed record MoveLoadedSourceImportRequest03(string Path,int PlateIndex,long? SceneRevision);
public sealed record MoveLoadedSourceStamp03(Guid WorkerGeneration,Guid HostSessionId,Guid HostLoadId,ulong HostInputVersion,
    string SourceSha256,long SourceLength,string OwnedInputPath,Guid ModuleOwnerGeneration,string BridgeSha256,
    long? DocumentRevisionCorrelation);
public sealed record MoveLoadedSourceImportReply03(int SchemaVersion,MoveLoadedSourceStamp03 Source,string SourceProof,
    bool HostSceneBindingOnly,bool NativeJobAuthority,bool MoveEditAuthority);
public sealed record MoveLoadedSourceCaptureRequest03(Guid WorkerGeneration,Guid HostSessionId,Guid HostLoadId,
    ulong HostInputVersion,ulong? ExpectedBridgeHostInputEpoch);
public sealed record MoveLoadedSourceCaptureReply03(MoveLoadedSourceStamp03 Source,OwnedSceneMoveCaptureCandidate Snapshot,
    bool NativeJobAuthority,bool MoveEditAuthority);
public static class MoveLoadedSourceCommands03
{
    public const string Import="import";
    public const string Capture="scene-move-capture-source-candidate";
    public const string AttachedJobProbe="scene-move-attached-job-probe-candidate";
    public const string Commit="scene-move-commit-candidate";
    public const string OptInEnvironmentVariable="ORCA_WORKER_SCENE_MOVE_CAPTURE_DIAGNOSTIC";
}
