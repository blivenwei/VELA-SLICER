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
        var reopened = ReopenMarkOf(snapshot);
        var imported = reopened is { Rules: var rules }
            ? await worker.RequestNativeAsync("import", WithSourceFile(new { autoGenerateGradients = AutoGenerateGradients, path = snapshot.KernelInputPath, plateIndex = 0, allPlates = IsModelMultiPlate(snapshot),
                processFollowsNozzle = rules.ProcessFollowsNozzle, nozzleFilamentEnabled = rules.FilamentFollowsNozzle }, ImportSourceOf(snapshot.KernelInputPath)), Guid.NewGuid(), ct)
            : await worker.RequestNativeAsync("import", WithSourceFile(new { autoGenerateGradients = AutoGenerateGradients, path = snapshot.KernelInputPath, plateIndex = 0, allPlates = IsModelMultiPlate(snapshot) },
                ImportSourceOf(snapshot.KernelInputPath)), Guid.NewGuid(), ct);
        if (imported.ErrorCode != ErrorCode.Success)
            return new(imported.ErrorCode, "The engine holds a model the scene does not describe and re-import failed: " + imported.Message);
        nativePaintCurrent = false;
        nativeKernelInputPath = snapshot.KernelInputPath;
        nativeReimports++;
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
        nativeObjectFilaments = null;
        var replayed = await ReplayObjectFilamentsAsync(snapshot.ObjectFilaments, lifetime.Token);
        if (!replayed.IsSuccess) return replayed;
        nativeObjectFilaments = snapshot.ObjectFilaments;
        if (snapshot.Paint is not null)
        {
            var painted = await ReplayPaintAsync(snapshot.Paint, lifetime.Token);
            if (!painted.IsSuccess) return painted;
        }
        else { nativePaint = null; nativePaintCurrent = true; }
        Volatile.Write(ref nativeModelDiverged, false);
        return new(ErrorCode.Success);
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
