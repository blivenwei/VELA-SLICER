using Vela.Application;
using Vela.Contracts;
namespace Vela.Desktop;

// First start without a printer: Orca never opens the plater without one. The wizard cannot install presets here, so the
// startup session selects the one recommended printer like the sidebar drop-down does. A project or model opened at startup
// that already brings presets keeps them (a model file gets its printer before it is read, EditorSession.StartPrinter.cs).
public sealed partial class MainWindow
{
    internal const string RecommendedPrinter = EditorSession.RecommendedPrinter;

    /// <summary>Selects <see cref="RecommendedPrinter"/> when the session has no presets yet. Success without a change when presets
    /// exist; the catalog/native error otherwise (the sidebar hint then stays).</summary>
    internal async Task<KernelResult> SelectRecommendedPrinterAsync()
    {
        if (closing) return new(ErrorCode.Cancelled);
        var snapshot = editor.Document.Snapshot();
        if (snapshot.Presets is not null || snapshot.ProjectAuthority is not null) return new(ErrorCode.Success);
        // A read superseded while it ran ends with neither a catalog nor a failure: read again instead of reporting "unavailable"
        // (otherwise every new project tab was left without a printer).
        EnsurePresetCatalog(snapshot);
        for (var attempt = 0; ; attempt++)
        {
            if (presetCatalogLoad is { } load) await load;
            if (closing) return new(ErrorCode.Cancelled);
            if (presetCatalog is not null || presetCatalogFailure is not null || attempt == 2) break;
            EnsurePresetCatalog(editor.Document.Snapshot());
        }
        if (presetCatalog is null) return presetCatalogFailure ?? new(ErrorCode.Unsupported, "Printer presets are unavailable.");
        var latest = editor.Document.Snapshot();
        if (latest.Presets is not null || latest.ProjectAuthority is not null || busy) return new(ErrorCode.Success);
        if (!presetCatalog.Printers.Any(p => p.Name == RecommendedPrinter)) return new(ErrorCode.Unsupported, RecommendedPrinter + " is not in the printer catalog.");
        FilamentSlotEdit edit;
        try { edit = FilamentSlots.ForPrinter(presetCatalog, RecommendedPrinter, null, latest.ConfigurationJson); }
        catch (ArgumentException ex) { return new(ErrorCode.ConfigurationInvalid, ex.Message); }
        var before = latest.Revision;
        var wasClean = !editor.Document.SaveState.IsDirty;
        await (FilamentListOperation = CommitFilamentSlotsAsync(edit, false, RecommendedPrinter));
        if (editor.Document.Snapshot().Presets is null) return new(ErrorCode.ConfigurationInvalid, status.Text);
        // Initial state, not an edit: no undo step, and an untouched document keeps a clean title.
        if (editor.Document.Revision == before + 1 && editor.Document.AdoptLastStepAsInitial(before + 1, wasClean)) RefreshScene();
        return new(ErrorCode.Success);
    }
}
