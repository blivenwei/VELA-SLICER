namespace Vela.Contracts;

// File-ABI binding is captured by the application. It is not a native job handle.
public sealed record SdkTcoFileValidationInput(Guid WorkerGeneration, Guid SessionId,
    Guid SourceSliceJobId, long SceneRevision, string OwnedGcodePath, string GcodeSha256,
    long FinalGcodeLength, string ExpectedBridgeSha256, string? CalibrationJson = null,
    string? CalibrationSha256 = null);
