using System.Text.Json;
using Vela.Application;
namespace Vela.Desktop;

public sealed partial class MainWindow
{
    internal ImportReportWindow? ImportReportPrompt { get; private set; }

    private void ShowPublishedImportReport(Guid requestId)
    {
        if (closing || editor.LastImportReport is not { } report || report.RequestId != requestId) return;
        if (!ImportValidationIsCurrent(report, editor.Document.Revision)) report = report with { SceneValidation = null };
        CloseImportReportPrompt();
        var presetsSelected = editor.Document.Snapshot().Presets is not null;
        var showWindow = (DebugSettings.Enabled || !Path.GetExtension(report.SourcePath).Equals(".3mf", StringComparison.OrdinalIgnoreCase))
            && ShowsImportReportWindow(report, presetsSelected);
        // The scene check's warnings / errors and the large meshes are cards over the scene. When the report window opens it already lists
        // this import's scene check: no cards for it; the re-validation after a later edit brings the cards as usual.
        PublishImportNotifications(report, validationCards: !showWindow);
        // A project from a newer slicer: the dropped / defaulted settings as one yellow card (D-CFG-015 3.2), also when the debug window opens.
        if (Vela.Desktop.Notifications.NotificationSources.NewerProjectCard(report.Report) is { } newer) Notifications.Push(newer);
        if (!showWindow) return;
        ImportReportPrompt = new ImportReportWindow(report, presetsSelected);
        _ = ShowWorkspaceModelessAsync(ImportReportPrompt);
    }

    private static bool ImportValidationIsCurrent(ImportReportPresentation report, long revision) =>
        report.ValidationRevision is null || report.ValidationRevision == revision;

    /// <summary>Whether the report window opens: changed/discarded keys, stripped calibration, scene failure and true late cancel must
    /// be visible; missing/malformed reports remain explicit. Not for scene warnings only (cards), nor when the only content is the
    /// default-preset error the sidebar's preset hint already states.</summary>
    internal static bool ShowsImportReportWindow(ImportReportPresentation report, bool presetsSelected) =>
        ImportReportWindow.RequiresPresentationNotice(report) && !OnlyValidationWarnings(report)
        && (presetsSelected || !OnlyPresetSelectionErrors(report));

    /// <summary>True when the report has no import changes, no late cancel, no warnings, and every scene error is the one the report
    /// window itself replaces with the preset hint.</summary>
    internal static bool OnlyPresetSelectionErrors(ImportReportPresentation report)
    {
        if (ImportReportWindow.RequiresNotice(report.Report) || report.CancelArrivedAfterImport) return false;
        if (report.SceneValidation is not { ValueKind: JsonValueKind.Object } validation
            || !validation.TryGetProperty("errors", out var errors) || errors.ValueKind != JsonValueKind.Array || errors.GetArrayLength() == 0
            || !validation.TryGetProperty("warnings", out var warnings) || warnings.ValueKind != JsonValueKind.Array || warnings.GetArrayLength() != 0) return false;
        foreach (var error in errors.EnumerateArray())
        {
            using var single = JsonDocument.Parse("{\"ok\":false,\"errors\":[" + error.GetRawText() + "],\"warnings\":[]}");
            if (!ImportReportWindow.RequiresPresetSelectionHint(report with { SceneValidation = single.RootElement.Clone() }, presetsSelected: false)) return false;
        }
        return true;
    }

    /// <summary>True when the report's only content is scene warnings (a valid report without changes or late cancel). Those are
    /// notification cards now.</summary>
    internal static bool OnlyValidationWarnings(ImportReportPresentation report)
    {
        if (ImportReportWindow.RequiresNotice(report.Report) || report.CancelArrivedAfterImport) return false;
        return report.SceneValidation is { ValueKind: JsonValueKind.Object } validation
            && validation.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True
            && validation.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() == 0
            && validation.TryGetProperty("warnings", out var warnings) && warnings.ValueKind == JsonValueKind.Array && warnings.GetArrayLength() > 0;
    }

    private void CloseImportReportPrompt()
    {
        ImportReportPrompt?.Close();
        ImportReportPrompt = null;
    }
}
