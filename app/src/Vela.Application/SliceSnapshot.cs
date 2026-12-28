using Vela.Contracts;
using Vela.Application.Tco;
namespace Vela.Application;
public sealed record ProjectResultBinding(Guid SessionId,Guid AuthorityId,ulong NativeRevision,long SceneRevision,
    ulong PlateEntityId,Guid JobId,string SourceSha256,string BridgeSha256,string ResourcesSha256,Guid SourceRequestId,long SourceSceneRevision);
// TcoJob: retained native job of this slice; null when the Worker reported none or it was malformed, in which case
// TcoJobDiagnostic says why and every upload of this slice is blocked.
public sealed record PreviewSnapshot(long SceneRevision, string Path, PreviewInfo Info, Guid JobId,ProjectResultBinding? ProjectBinding=null,
    TcoJobSnapshot? TcoJob=null,string? TcoJobDiagnostic=null,SliceConflict? Conflict=null,
    // The custom G-code the slice used, for the colour-print palette; null: not reported.
    IReadOnlyList<ColorPrintPalette.Item>? CustomGcodes=null,
    // The slice's warnings, object indices in the Document's order; empty: none or not reported.
    IReadOnlyList<SliceWarning>? Warnings=null,
    // FileJob: the file binding of a SliceCore-produced slice; see FileValidationJob. Only a SliceCore-produced slice may carry
    // both: its retained TcoJob then serves the panel, time table and release, and the FileJob alone binds the upload verdict (VerdictTcoJob).
    FileValidationJob? FileJob=null,
    // Producer: the engine that produced the slice as the Worker reply names it; null = none named, i.e. the libslic3r Worker,
    // directly or forwarded by a SliceCore front Worker.
    SliceProducer? Producer=null,
    // Collisions: SliceCore's toolhead collision report of this slice, read when the slice was published; null = not checked.
    // Only the preview player uses it; printing is blocked by the BlocksPrint warnings, not by this report.
    Vela.Application.Preview.CollisionReport? Collisions=null)
{
    private readonly bool oneValidationSource=TcoJob is null||FileJob is null||Producer is { IsSliceCore: true }
        ?true:throw new ArgumentException("Only a SliceCore-produced slice carries both a retained TCO job and a file validation job.");
    /// <summary>The retained job that binds the upload verdict: never for a SliceCore-produced slice (its FileJob, or nothing, binds
    /// it), else the native retained job.</summary>
    public TcoJobSnapshot? VerdictTcoJob=>Producer is { IsSliceCore: true }?null:TcoJob;
    /// <summary>Dimension calibration of this slice: what was sent and what the engine applied; null = nothing to do with calibration.</summary>
    public DimensionCalibration.DimCalSliceOutcome? DimensionCalibration { get; init; }
    /// <summary>The output file name SliceCore evaluated from the process setting filename_format (reply "outputName"); null = not
    /// reported, in which case the upload keeps its own default name.</summary>
    public string? OutputName { get; init; }
    /// <summary>The same name with a literal <c>{input_filename_base}</c> where the first object's name goes (reply
    /// "outputNamePattern"), for the project's name; null = not reported.</summary>
    public string? OutputNamePattern { get; init; }
}
public sealed record SliceSnapshot(long SceneRevision, string GcodePath, PreviewSnapshot Preview)
{
    public TcoJobSnapshot? TcoJob=>Preview.TcoJob;
    public FileValidationJob? FileJob=>Preview.FileJob;
}

public sealed record SliceFailureReply(string? Message, System.Text.Json.JsonElement? Data);
