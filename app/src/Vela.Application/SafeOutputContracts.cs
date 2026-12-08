using System.Collections.Immutable;
using System.Text.Json;
using Vela.Contracts;
using Vela.Application.Tco;
namespace Vela.Application;

// Captured slice identity plus the retained TCO job of that slice. The job supplies the exact calibration bytes the slice
// used and the job id the verdict is bound to. FileJob replaces TcoJob for a SliceCore-produced slice; exactly one is set.
// SliceWarnings: the warnings of that same slice result; any with BlocksPrint refuses the output before validation. Null: none.
public sealed record SafeOutputBinding(TcoSliceIdentity Slice, long FinalGcodeLength,
    string ExpectedBridgeSha256, TcoJobSnapshot? TcoJob, FileValidationJob? FileJob=null, IReadOnlyList<SliceWarning>? SliceWarnings=null)
{
    public string? CalibrationInputDigest => TcoJob is not null ? TcoJob.CalibrationSha256 : FileJob?.CalibrationSha256;
    public ulong? NativeInputEpoch => TcoJob?.InputEpoch;
}
/// <summary>SDK identity the native validator module must report. CoreManifestSha256 comes from the runtime SDK manifest via
/// the Worker hello; null means unbound and the validator output is refused.</summary>
public sealed record SafeOutputSdkIdentity(string? CoreManifestSha256, string BridgeSha256);
public sealed record SafeOutputOutcome(KernelResult Result, TcoUploadVerdict? Verdict);
public sealed record SafeOutputNativeModuleIdentity(string CoreManifestSha256, string BridgeSha256, int AbiVersion);

public sealed class SafeOutputValidationInput
{
    public SafeOutputBinding Binding { get; }
    public Stream HeldContent { get; }
    public ImmutableArray<byte>? CalibrationUtf8 { get; }
    internal SafeOutputValidationInput(SafeOutputBinding binding,Stream held,byte[]? calibration)
    { Binding=binding;HeldContent=held;CalibrationUtf8=calibration is null?null:ImmutableArray.CreateRange(calibration); }
}
public sealed class SafeOutputNativeValidation
{
    public SafeOutputBinding Binding { get; }
    public SafeOutputNativeModuleIdentity Module { get; }
    public int NativeStatus { get; }
    public string FinalGcodeSha256 { get; }
    public long FinalGcodeLength { get; }
    public string? CalibrationSha256 { get; }
    public JsonElement RawValidation { get; }
    public SafeOutputNativeValidation(SafeOutputBinding binding,SafeOutputNativeModuleIdentity module,
        JsonElement rawValidation,string finalGcodeSha256,long finalGcodeLength,string? calibrationSha256,int nativeStatus=0)
    { Binding=binding;Module=module;RawValidation=rawValidation.Clone();NativeStatus=nativeStatus;
      FinalGcodeSha256=finalGcodeSha256;FinalGcodeLength=finalGcodeLength;CalibrationSha256=calibrationSha256; }
}
/// <summary>The file validation backend: validates the held bytes of input.Binding with input.CalibrationUtf8 and returns a
/// tco.validation/1 report plus the echoed binding. The gate rules do not depend on which backend runs; the module identity is
/// checked against the hello SDK identity.</summary>
public interface IFileValidationProvider
{
    Task<KernelResult<SafeOutputNativeValidation>> ValidateAsync(SafeOutputValidationInput input,CancellationToken cancellationToken);
}
public interface IControlledOutputTransport
{
    // The transport must consume this borrowed stream before returning and perform
    // its final Editor/Document current-identity publication check atomically.
    Task<KernelResult> SendAsync(SafeOutputValidatedOutput output,CancellationToken cancellationToken);
}
/// <summary>A transport that writes a G-code copy to the user's disk (export). Only such a transport receives a slice whose own
/// warnings (or whose validator report's blocking findings) block printing: it must append
/// <see cref="SafeOutputValidatedOutput.BlocksPrintMarker"/> to the written copy and fail the export when it cannot. Upload and
/// print-start transports never implement it, so those still refuse such a slice.</summary>
public interface IMarkedExportTransport : IControlledOutputTransport { }
public sealed class SafeOutputValidatedOutput
{
    public SafeOutputBinding Binding { get; }
    public Stream HeldContent { get; }
    public SafeOutputNativeModuleIdentity Module { get; }
    public JsonElement RawValidation { get; }
    /// <summary>The not-printable lines (<c>; BLOCKS_PRINT_BEGIN</c>, one <c>; BLOCKS_PRINT: id params</c> per red warning,
    /// <c>; BLOCKS_PRINT_END</c>) an <see cref="IMarkedExportTransport"/> appends after the held bytes. Null: nothing to
    /// append (no red warning, or the file already ends with such a block).</summary>
    public string? BlocksPrintMarker { get; }
    internal SafeOutputValidatedOutput(SafeOutputValidationInput input,SafeOutputNativeValidation validation,string? blocksPrintMarker=null)
    {Binding=input.Binding;HeldContent=input.HeldContent;Module=validation.Module;RawValidation=validation.RawValidation.Clone();BlocksPrintMarker=blocksPrintMarker;}
}
public sealed class UnsupportedFileValidationProvider : IFileValidationProvider
{
    public static UnsupportedFileValidationProvider Instance { get; } = new();
    private UnsupportedFileValidationProvider() { }
    public Task<KernelResult<SafeOutputNativeValidation>> ValidateAsync(SafeOutputValidationInput input,CancellationToken cancellationToken)
        => Task.FromResult(new KernelResult<SafeOutputNativeValidation>(ErrorCode.Unsupported,null,"The current SDK file validator is not connected."));
}
