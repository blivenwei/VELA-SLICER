using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

// After a native import succeeded the Document follows the new model even when a later restore or readback fails. Only when no scene
// can be read is the import refused; native then holds a model the Document does not describe, and the next operation re-imports.
public sealed partial class EditorSession
{
    internal const string RestoreSettingsWarning = "已导入，但未能恢复之前的设置：";
    internal const string MeshWarning = "已导入，但未能读取模型网格：";
    internal const string PlatesTruncatedWarning = "已导入，文件有 {0} 个盘，只保留前 36 个（盘数上限）。";
    private bool nativeModelDiverged;

    private static string ImportWarning(string prefix, ErrorCode code, string? message) =>
        prefix + code + (string.IsNullOrWhiteSpace(message) ? "" : ": " + message);

    /// <summary>Re-imports the Document's owned input when native diverged from it, and replays the Document filament assignments.
    /// Callers hold sceneGate.</summary>
    private async Task<KernelResult> ResyncNativeModelAsync(CancellationToken ct)
    {
        var snapshot = Document.Snapshot();
        // Undo/redo of a filament assignment, an import or an append changes only the Document: native follows by re-import (+ replay).
        var sameModel = !Volatile.Read(ref nativeModelDiverged) && SameFilaments(snapshot.ObjectFilaments, nativeObjectFilaments)
            && (nativeKernelInputPath is null || string.Equals(nativeKernelInputPath, snapshot.KernelInputPath, StringComparison.Ordinal));
        if (sameModel && PaintSynced(snapshot)) return new(ErrorCode.Success);
        // An empty scene while the engine still holds objects: the engine empties its model as for a new project, then gets the
        // Document's settings back.
        if (snapshot is { ProjectAuthority: null, KernelInputPath: null, Geometry: null }
            && (nativeKernelInputPath is not null || Volatile.Read(ref nativeModelDiverged)))
            return await ClearNativeModelAsync(snapshot, ct);
        if (snapshot.ProjectAuthority is not null || snapshot.KernelInputPath is null) return new(ErrorCode.Success);
        if (sameModel) return await ReplayPaintAsync(snapshot.Paint, lifetime.Token);
        // A project SliceCore reopened per tool head is imported with the same rules again, which restores its composition and selection;
        // the configure below brings the edits back.
        var tStage = System.Diagnostics.Stopwatch.GetTimestamp();
        var reopened = ReopenMarkOf(snapshot);
        // Undo / redo point the Document at an owned 3MF the engine wrote itself: with its SHA-256 the engine takes back the state it wrote
        // the file from instead of parsing the whole file again (2.4.1 undo restores an in-memory snapshot, meshes shared). An engine
        // that does not know the field, or no longer holds that state, imports the file as before.
        var ownedSha256 = snapshot.InputIdentity?.SourceSha256 is { Length: 64 } sha && sha.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') ? sha : null;
        var imported = reopened is { Rules: var rules }
            ? await worker.RequestNativeAsync("import", WithSourceFile(new { autoGenerateGradients = AutoGenerateGradients, path = snapshot.KernelInputPath, plateIndex = 0, allPlates = IsModelMultiPlate(snapshot),
                processFollowsNozzle = rules.ProcessFollowsNozzle, nozzleFilamentEnabled = rules.FilamentFollowsNozzle }, ImportSourceOf(snapshot.KernelInputPath)), Guid.NewGuid(), ct)
            : await worker.RequestNativeAsync("import", WithSourceFile(new { autoGenerateGradients = AutoGenerateGradients, path = snapshot.KernelInputPath, plateIndex = 0, allPlates = IsModelMultiPlate(snapshot),
                ownedSha256 }, ImportSourceOf(snapshot.KernelInputPath)), Guid.NewGuid(), ct);
        if (imported.ErrorCode != ErrorCode.Success)
            return new(imported.ErrorCode, "The engine holds a model the scene does not describe and re-import failed: " + imported.Message);
        nativePaintCurrent = false;
        nativeKernelInputPath = snapshot.KernelInputPath;
        nativeReimports++;
        tStage = EditMark(tStage, "resync: engine import" + (ownedSha256 is null ? "" : " (owned)"));
        if (snapshot.Presets is not null && reopened is null)
        {
            var selected = await worker.RequestAsync("select-presets", snapshot.Presets.Request, lifetime.Token);
            if (selected.ErrorCode != ErrorCode.Success) return new(selected.ErrorCode, selected.Message);
        }
        if (snapshot.ConfigurationJson != "{}")
        {
            using var config = JsonDocument.Parse(snapshot.ConfigurationJson);
            var configured = await worker.RequestAsync("configure", new { configuration = config.RootElement }, lifetime.Token);
            if (configured.ErrorCode != ErrorCode.Success) return new(configured.ErrorCode, configured.Message);
        }
        tStage = EditMark(tStage, "resync: presets + configuration");
        nativeObjectFilaments = null;
        var replayed = await ReplayObjectFilamentsAsync(snapshot.ObjectFilaments, lifetime.Token);
        if (!replayed.IsSuccess) return replayed;
        nativeObjectFilaments = snapshot.ObjectFilaments;
        tStage = EditMark(tStage, "resync: object filaments");
        if (snapshot.Paint is not null)
        {
            // The file just loaded usually carries this paint already (undo / redo back to an owned 3MF written with it): then the engine is
            // not sent the whole paint again. Compared by the engine's per-part digest; any difference replays as before.
            if (!PaintNeedsReference && await NativePaintEqualsAsync(snapshot.Paint, lifetime.Token)) { nativePaint = snapshot.Paint; nativePaintCurrent = true; }
            else
            {
                var painted = await ReplayPaintAsync(snapshot.Paint, lifetime.Token);
                if (!painted.IsSuccess) return painted;
            }
        }
        else { nativePaint = null; nativePaintCurrent = true; }
        EditMark(tStage, "resync: paint replay");
        Volatile.Write(ref nativeModelDiverged, false);
        return new(ErrorCode.Success);
    }

    /// <summary>Whether the engine's paint is exactly <paramref name="paint"/> ("paint-export" digest of the whole model). Any failure is false.</summary>
    private async Task<bool> NativePaintEqualsAsync(PaintMap paint, CancellationToken ct)
    {
        var path = PaintTempPath(".json");
        try
        {
            var exported = await worker.RequestAsync("paint-export", new { objectIndex = -1, volumeIndex = -1, outputPath = path, digest = true }, ct);
            if (exported.ErrorCode != ErrorCode.Success || !File.Exists(path)) return false;
            var bytes = await File.ReadAllBytesAsync(path, ct);
            return await Task.Run(() => paint.SameAsEngine(bytes), ct);
        }
        catch (IOException) { return false; }
        finally { TryDelete(path); }
    }

    /// <summary>Empties the engine's model for an empty Document and replays its presets and settings. Callers hold sceneGate.</summary>
    private async Task<KernelResult> ClearNativeModelAsync(SceneSnapshot snapshot, CancellationToken ct)
    {
        Volatile.Write(ref nativeModelDiverged, true);
        var cleared = await worker.RequestAsync(ProjectSaveProtocol.ClearModel, new { }, ct);
        if (cleared.ErrorCode != ErrorCode.Success)
            return new(cleared.ErrorCode, "The engine holds a model the scene does not describe and clearing it failed: " + cleared.Message);
        nativeKernelInputPath = null; nativeObjectFilaments = null; nativePaint = null; nativePaintCurrent = true;
        if (snapshot.Presets is not null)
        {
            var selected = await worker.RequestAsync("select-presets", snapshot.Presets.Request, lifetime.Token);
            if (selected.ErrorCode != ErrorCode.Success) return new(selected.ErrorCode, selected.Message);
        }
        if (snapshot.ConfigurationJson != "{}")
        {
            using var config = JsonDocument.Parse(snapshot.ConfigurationJson);
            var configured = await worker.RequestAsync("configure", new { configuration = config.RootElement }, lifetime.Token);
            if (configured.ErrorCode != ErrorCode.Success) return new(configured.ErrorCode, configured.Message);
        }
        Volatile.Write(ref nativeModelDiverged, false);
        return new(ErrorCode.Success);
    }
}
