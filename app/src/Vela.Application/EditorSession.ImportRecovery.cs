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
    // SceneDocument.HistoryMoves of the state whose presets and settings the engine holds; -1: not known, ask. An undo, a redo or a way
    // back to a restore point changes only the Document: the engine then still holds those of the state that was left.
    private long settingsHistory;
    // A slice started while the engine still held the presets of a state that was left. It takes the Document's settings over but keeps
    // the presets when their names are the same, so the engine's answers no longer show the difference.
    private bool presetsLeftBehind;

    private static string ImportWarning(string prefix, ErrorCode code, string? message) =>
        prefix + code + (string.IsNullOrWhiteSpace(message) ? "" : ": " + message);

    /// <summary>Re-imports the Document's owned input when native diverged from it, and replays the Document filament assignments.
    /// Callers hold sceneGate. <paramref name="replayPaint"/> false: the caller sends the Document's paint itself (a save), so paint
    /// alone is no reason to replay it here.</summary>
    private async Task<KernelResult> ResyncNativeModelAsync(CancellationToken ct, bool replayPaint = true)
    {
        var snapshot = Document.Snapshot();
        if (snapshot.ProjectAuthority is not null) return new(ErrorCode.Success);
        // Undo/redo of a filament assignment, an import or an append changes only the Document: native follows by re-import (+ replay).
        var sameModel = !Volatile.Read(ref nativeModelDiverged) && SameFilaments(snapshot.ObjectFilaments, nativeObjectFilaments)
            && (nativeKernelInputPath is null || string.Equals(nativeKernelInputPath, snapshot.KernelInputPath, StringComparison.Ordinal));
        // An empty scene while the engine still holds objects: the engine empties its model as for a new project, then gets the
        // Document's settings back.
        if (snapshot is { KernelInputPath: null, Geometry: null } && (nativeKernelInputPath is not null || Volatile.Read(ref nativeModelDiverged)))
            return await ClearNativeModelAsync(snapshot, ct);
        // Undo/redo of a choice of presets or of a setting on the same model: the settings alone follow, when they can.
        if (settingsHistory != snapshot.HistoryMoves && (sameModel || snapshot.KernelInputPath is null))
        {
            var followed = await FollowSettingsAsync(snapshot, ct);
            if (!followed.IsSuccess) return new(followed.ErrorCode, followed.Message);
            sameModel &= followed.Value;
        }
        if (snapshot.KernelInputPath is null) return new(ErrorCode.Success);
        if (sameModel) return !replayPaint || PaintSynced(snapshot) ? new(ErrorCode.Success) : await ReplayPaintAsync(snapshot.Paint, lifetime.Token);
        // A project SliceCore reopened per tool head is imported with the same rules again, which restores its composition and selection;
        // the configure below brings the edits back.
        var tStage = System.Diagnostics.Stopwatch.GetTimestamp();
        var reopened = ReopenMarkOf(snapshot);
        // Undo / redo point the Document at an owned 3MF the engine wrote itself: with its SHA-256 the engine takes back the state it wrote
        // the file from instead of parsing the whole file again (2.4.1 undo restores an in-memory snapshot, meshes shared). When it no
        // longer holds that state it reads the file, and the objects, parts and copies keep the ids they had (engine D-SES-001 section 10).
        var ownedSha256 = snapshot.InputIdentity?.SourceSha256 is { Length: 64 } sha && sha.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') ? sha : null;
        var imported = reopened is { Rules: var rules }
            ? await worker.RequestNativeAsync("import", WithSourceFile(new { autoGenerateGradients = ModelAutoGradients, path = snapshot.KernelInputPath, plateIndex = 0, allPlates = IsModelMultiPlate(snapshot),
                ownedSha256, processFollowsNozzle = rules.ProcessFollowsNozzle, nozzleFilamentEnabled = rules.FilamentFollowsNozzle }, ImportSourceOf(snapshot.KernelInputPath)), Guid.NewGuid(), ct)
            : await worker.RequestNativeAsync("import", WithSourceFile(new { autoGenerateGradients = ModelAutoGradients, path = snapshot.KernelInputPath, plateIndex = 0, allPlates = IsModelMultiPlate(snapshot),
                ownedSha256 }, ImportSourceOf(snapshot.KernelInputPath)), Guid.NewGuid(), ct);
        if (imported.ErrorCode != ErrorCode.Success)
            return new(imported.ErrorCode, "The engine holds a model the scene does not describe and re-import failed: " + imported.Message);
        Volatile.Write(ref nativeModelDiverged, true);   // until everything below is replayed: a step that fails is made again
        nativePaintCurrent = false;
        nativeKernelInputPath = snapshot.KernelInputPath;
        nativeReimports++;
        tStage = EditMark(tStage, "resync: engine import" + (ownedSha256 is null ? "" : " (owned)"));
        var settled = await ReplaySettingsAsync(snapshot, presets: reopened is null);
        if (!settled.IsSuccess) return new(settled.ErrorCode, settled.Message);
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
        tStage = EditMark(tStage, "resync: paint replay");
        Volatile.Write(ref nativeModelDiverged, false);
        await NoteResyncDifferencesAsync(snapshot);
        EditMark(tStage, "resync: scene compared");
        return new(ErrorCode.Success);
    }

    /// <summary>After a re-import with its replays the engine's scene is read once and compared with the scene the Document shows
    /// (engine D-PRJ-004 15.7 item 4). Report only: every difference goes to the log and to <see cref="HistoryDifferences"/>. Model
    /// mode has no restore point besides the owned file and the replayed map, so nothing can be done about one here. A read that
    /// fails is no failure of the resync. The engine brings back the numbers the objects, parts and instances had in that file; a
    /// restarted engine knows no file and numbers them anew, while the scene shown holds the numbers of the reply it was published
    /// from. So the two numberings are matched, not compared as values.</summary>
    private async Task NoteResyncDifferencesAsync(SceneSnapshot snapshot)
    {
        if (snapshot.Geometry is not { } shown) return;
        try
        {
            var read = await worker.RequestAsync("scene", new { }, lifetime.Token);
            if (read.ErrorCode == ErrorCode.Success && read.Data is { ValueKind: JsonValueKind.Object } scene)
                NoteHistoryDifferences("re-import", SceneDifferences.Between(scene, shown.Json, renumbered: true));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or IOException) { }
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
        var settled = await ReplaySettingsAsync(snapshot);
        if (settled.IsSuccess) Volatile.Write(ref nativeModelDiverged, false);
        return new(settled.ErrorCode, settled.Message);
    }

    /// <summary>The engine takes the Document's settings and presets over, on the model it holds. The settings first: the engine composes
    /// the presets over the project's own values it holds, and those are still the ones left. Then once more, for what the presets set
    /// back. <paramref name="presets"/> false: the file was read by its head rules and brought its presets along. The value says whether
    /// the presets were taken; a refusal leaves the engine with those it had.</summary>
    private async Task<KernelResult<bool>> ReplaySettingsAsync(SceneSnapshot snapshot, bool presets = true)
    {
        WorkerResponse? selected = null;
        var settled = await ConfigureDocumentAsync(snapshot);
        if (presets && snapshot.Presets is not null)
        {
            selected = await SelectDocumentPresetsAsync(snapshot);
            settled = selected.ErrorCode == ErrorCode.Success || PresetRefusal(selected)
                ? await AlignConfigurationAsync(snapshot, lifetime.Token) : new(selected.ErrorCode, selected.Message);
        }
        if (settled.IsSuccess) { settingsHistory = snapshot.HistoryMoves; presetsLeftBehind = false; }
        return new(settled.ErrorCode, selected is null || selected.ErrorCode == ErrorCode.Success, settled.Message ?? selected?.Message);
    }

    /// <summary>After a step of the history on the model the engine holds: its presets and settings become the Document's. False when only
    /// reading the model again brings them back: with another printer the engine also dropped the plates' filament maps, and a file read
    /// by its head rules brings its presets along. An empty scene has nothing to read; without presets it keeps what the engine holds,
    /// since the next choice or file brings its own.</summary>
    private async Task<KernelResult<bool>> FollowSettingsAsync(SceneSnapshot snapshot, CancellationToken ct)
    {
        var empty = snapshot.KernelInputPath is null;
        var held = await HeldSelectionAsync(ct);
        if (!held.IsSuccess) return new(held.ErrorCode, false, held.Message);
        var values = await HoldsConfigurationAsync(snapshot, ct);
        if (!values.IsSuccess) return new(values.ErrorCode, false, values.Message);
        // Other values alone also call for the presets again: the reply does not name a head's flow type or nozzle, and the values the
        // engine composed for it are what a save compares with.
        var same = values.Value && !presetsLeftBehind && held.Value?.GetRawText() == snapshot.Presets?.Resolved.GetRawText();
        if (same || empty && snapshot.Presets is null)
        {
            settingsHistory = snapshot.HistoryMoves; presetsLeftBehind = false;
            return new(ErrorCode.Success, true);
        }
        if (!empty && (ReopenMarkOf(snapshot) is not null || PrinterOf(held.Value) != PrinterOf(snapshot.Presets?.Resolved))) return new(ErrorCode.Success, false);
        var tStage = System.Diagnostics.Stopwatch.GetTimestamp();
        var followed = await ReplaySettingsAsync(snapshot);
        EditStage("resync: presets in place", tStage);
        return followed.IsSuccess || empty ? new(followed.ErrorCode, followed.IsSuccess, followed.Message) : new(ErrorCode.Success, false);
    }

    /// <summary>The engine's "selection" reply; a null value when it holds none.</summary>
    private async Task<KernelResult<JsonElement?>> HeldSelectionAsync(CancellationToken ct)
    {
        var reply = await worker.RequestAsync("selection", new { }, ct);
        return new(reply.ErrorCode, reply.Data is { ValueKind: JsonValueKind.Object } selection ? selection : null, reply.Message);
    }

    private static string? PrinterOf(JsonElement? selection) =>
        selection is { } held && held.TryGetProperty("printer", out var printer) && printer.ValueKind == JsonValueKind.String ? printer.GetString() : null;

    /// <summary>The engine selects the presets the Document names. A step back can lead to a process preset of the user's that was deleted
    /// or renamed meanwhile (the application offers that for no other kind): the preset it was made from stands in, or the printer's
    /// default one, as for a project file that names a process nobody has. The settings, which the caller sends next, hold the values and
    /// the name of the one that is gone. When nothing can stand in the reply is the refusal and the engine keeps the presets it had; the
    /// user can go on and choose others.</summary>
    private async Task<WorkerResponse> SelectDocumentPresetsAsync(SceneSnapshot snapshot)
    {
        var request = snapshot.Presets!.Request;
        Task<WorkerResponse> Select(string process) => worker.RequestAsync("select-presets", request with { Process = process }, lifetime.Token);
        var selected = await Select(request.Process);
        if (!PresetRefusal(selected)) return selected;
        using (var configuration = JsonDocument.Parse(snapshot.ConfigurationJson))
            if (ProcessParent(configuration.RootElement) is { } parent && parent != request.Process) selected = await Select(parent);
        if (PresetRefusal(selected) && (await ReadPresetCatalogAsync(request.Vendor)).Value?.Printers.FirstOrDefault(p => p.Name == request.Printer)?.DefaultProcess is { Length: > 0 } usual)
            selected = await Select(usual);
        if (PresetRefusal(selected)) Diagnostics.AppLog.Warning("presets", "the scene's presets cannot be selected again: " + selected.ErrorCode + ": " + selected.Message);
        return selected;
    }

    /// <summary>select-presets changes nothing when it answers so: a preset is missing or does not fit.</summary>
    private static bool PresetRefusal(WorkerResponse response) => response.ErrorCode is ErrorCode.ConfigurationInvalid or ErrorCode.Unsupported;

    /// <summary>The engine takes the Document's settings. Not cancellable once sent, like every configure: the reply alone says what
    /// native holds.</summary>
    private async Task<KernelResult> ConfigureDocumentAsync(SceneSnapshot snapshot)
    {
        if (snapshot.ConfigurationJson == "{}") return new(ErrorCode.Success);
        using var config = JsonDocument.Parse(snapshot.ConfigurationJson);
        var configured = await worker.RequestAsync("configure", new { configuration = config.RootElement }, lifetime.Token);
        return new(configured.ErrorCode, configured.Message);
    }
}
