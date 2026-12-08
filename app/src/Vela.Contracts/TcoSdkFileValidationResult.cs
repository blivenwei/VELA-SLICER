using System.Security.Cryptography;

namespace Vela.Contracts;

/// <summary>Owned raw file-ABI output. NativeStatus=0 means report fetched,
/// never safety pass, upload permission, source-job authority or SDK acceptance.</summary>
public sealed class TcoSdkFileValidationResult
{
    private readonly byte[] report;
    public byte[] CopyReportUtf8() => (byte[])report.Clone();
    public string ReportSha256 { get; }
    public int ReportByteLength => report.Length;
    public int NativeStatus => 0;
    public string ActualModulePath { get; }
    public string ModuleSha256 { get; }
    public string BridgeSha256 => ModuleSha256;
    public Guid ModuleGeneration { get; }
    public string CoreManifestPath { get; }
    public string CoreManifestSha256 { get; }
    public string CoreCommit { get; }
    public int TcoAbiVersion { get; }
    public string FinalGcodeSha256 { get; }
    public long FinalGcodeByteLength { get; }
    public string? CalibrationSha256 { get; }
    // A file-only ABI cannot establish either source-job field. The service
    // must provide independent job/epoch binding, never infer it from this DTO.
    public string? SourceInputDigest => null;
    public ulong? NativeInputEpoch => null;
    public TcoSdkFileValidationResult(ReadOnlyMemory<byte> reportUtf8, string actualModulePath,
        string moduleSha256, Guid moduleGeneration, string coreManifestPath,
        string coreManifestSha256, string coreCommit, int tcoAbiVersion,
        string finalGcodeSha256, long finalGcodeByteLength, string? calibrationSha256)
    {
        report=reportUtf8.ToArray(); ReportSha256=Convert.ToHexStringLower(SHA256.HashData(report));
        ActualModulePath=actualModulePath; ModuleSha256=moduleSha256; ModuleGeneration=moduleGeneration;
        CoreManifestPath=coreManifestPath; CoreManifestSha256=coreManifestSha256; CoreCommit=coreCommit;
        TcoAbiVersion=tcoAbiVersion; FinalGcodeSha256=finalGcodeSha256;
        FinalGcodeByteLength=finalGcodeByteLength; CalibrationSha256=calibrationSha256;
    }
}
