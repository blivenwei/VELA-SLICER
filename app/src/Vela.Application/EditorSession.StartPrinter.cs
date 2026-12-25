using System.IO.Compression;
using Vela.Contracts;
namespace Vela.Application;

public sealed partial class EditorSession
{
    /// <summary>The printer a scene without presets gets.</summary>
    public const string RecommendedPrinter = "Snapmaker U1 (0.4 nozzle)";

    /// <summary>Before <paramref name="path"/> is opened in a new session: a file without settings gets <see cref="RecommendedPrinter"/>
    /// first, as the original always has a printer when it reads a model. Selected only afterwards, it left the model in the middle of the
    /// engine's default 200 x 200 mm bed, 35 mm off, and took its paint and every filament number above the one filament there was.
    /// On a failure the file opens all the same and the tab selects the printer afterwards.</summary>
    internal async Task SelectPrinterForModelAsync(string path, CancellationToken ct)
    {
        if (HasProjectSettings(path)) return;
        var catalog = await GetPresetCatalogAsync(U1Vendor, ct);
        KernelResult selected = new(catalog.ErrorCode, catalog.Message);
        if (catalog.Value is { } printers)
        {
            var before = Document.Snapshot();
            var clean = !Document.SaveState.IsDirty;
            try
            {
                var changed = await ChangeFilamentSlotsAsync(FilamentSlots.ForPrinter(printers, RecommendedPrinter, null, before.ConfigurationJson), carryEdits: false, ct);
                selected = new(changed.ErrorCode, changed.Message);
            }
            catch (ArgumentException ex) { selected = new(ErrorCode.ConfigurationInvalid, ex.Message); }
            if (selected.IsSuccess) Document.AdoptLastStepAsInitial(before.Revision + 1, clean);   // the initial state, not an edit
        }
        if (!selected.IsSuccess && selected.ErrorCode != ErrorCode.Cancelled)
            Diagnostics.AppLog.Warning("project-open", "no printer before the model is read: " + selected.ErrorCode + ": " + selected.Message);
    }

    // As SafeProjectArchive tells a project from a 3MF with geometry only. An unreadable one counts as a project: opening it says why.
    private static bool HasProjectSettings(string path)
    {
        if (!Path.GetExtension(path).Equals(".3mf", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            using var zip = ZipFile.OpenRead(path);
            return zip.GetEntry("Metadata/project_settings.config") is not null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { return true; }
    }
}
