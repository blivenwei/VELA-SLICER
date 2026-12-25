using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

/// <summary>Native compatibility facts of one successfully published import. SceneValidation is the native validate result, null when
/// unavailable; a failed check never blocks the import. CancelArrivedAfterImport: the user cancelled after native had published, so
/// the import was kept.</summary>
public sealed record ImportReportPresentation(Guid RequestId, string SourcePath, JsonElement? Report,
    JsonElement? SceneValidation = null, bool CancelArrivedAfterImport = false)
{
    public long? ValidationRevision { get; init; }
}

public sealed partial class EditorSession
{
    private ImportReportPresentation? lastImportReport;
    public ImportReportPresentation? LastImportReport => Volatile.Read(ref lastImportReport);

    // Called only within the successful Document.TryPublish callback; cancelled/failed imports never publish a report.
    private void PublishImportReport(ProjectOpenRequest request, JsonElement? report, JsonElement? sceneValidation = null,
        bool cancelArrivedAfterImport = false)
    {
        Volatile.Write(ref lastImportReport, new ImportReportPresentation(request.RequestId,
            request.SourcePath, report is { } value ? value.Clone() : null,
            sceneValidation is { } validation ? validation.Clone() : null, cancelArrivedAfterImport)
            { ValidationRevision = Document.Revision });
        // The project's explosion plan entry could not be read (not a JSON object, or over the size cap): the engine dropped it.
        if (report is { ValueKind: JsonValueKind.Object } r && r.TryGetProperty("explosionPlanNotice", out var notice) && notice.ValueKind == JsonValueKind.String)
            Diagnostics.AppLog.Warning("assembly", notice.GetString()!);
    }

    // Conversion applies tower placement and process edits after the first publication; the final presentation must describe that revision.
    private async Task RefreshConvertedImportValidationAsync(ProjectOpenRequest request, CancellationToken ct)
    {
        var presentation = LastImportReport;
        if (presentation is null || presentation.RequestId != request.RequestId) return;
        var revision = Document.Revision;
        try
        {
            var validation = await ValidateSceneAsync(revision, ct);
            if (!validation.IsSuccess || !Document.IsCurrent(revision)) return;
            Interlocked.CompareExchange(ref lastImportReport, presentation with {
                SceneValidation = validation.Value is { } value ? value.Clone() : null,
                ValidationRevision = revision }, presentation);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            // Import is already committed: keep the old revision stamp so the desktop retries validation; never relabel an unavailable
            // check as success.
            Diagnostics.AppLog.Warning("import-validation", "Final converted scene check unavailable: " + ex.Message);
        }
    }

    private static JsonElement? ImportReplyField(WorkerResponse reply, string name) =>
        reply.Data is { ValueKind: JsonValueKind.Object } data && data.TryGetProperty(name, out var field)
            && field.ValueKind == JsonValueKind.Object ? field : null;
}
