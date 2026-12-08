using System.Globalization;
using Vela.Application.DimensionCalibration;
using Vela.Contracts;

namespace Vela.Application;

/// <summary>A head the wizard makes a piece for and the slot really printed on it.</summary>
public sealed record DimCalPieceHead(int Head, int Slot);

/// <summary>Where the generation ended: <see cref="KeepTab"/> false when it stopped in steps 1-3 (the new tab is closed again), true
/// from step 4 on (the tab stays and says which step was not done); <see cref="Item"/> on success; <see cref="Problem"/>: a check of
/// <see cref="DimCalPieceBuilder"/> that stopped it.</summary>
public sealed record DimCalGenerateOutcome(KernelResult Result, bool KeepTab, DimCalPendingItem? Item = null, (int Head, string Problem, int? Other)? Problem = null)
{
    /// <summary>The step that failed (1 presets, 2 configuration, 3 checks and layout, 4 file, 5 import, 6 slots, 7 print sequence,
    /// 8 record); 0 on success.</summary>
    public int Step { get; init; }
}

// The calibration tab's work on a project: the selection a piece tab copies, the heads a wizard offers, and the generation of the
// piece in a new, empty session.
public sealed partial class EditorSession
{
    /// <summary>The selection a calibration piece tab takes from this project: printer, process and each slot's filament preset, the
    /// slot-to-head map and, when set, the map mode. Edits of the presets made in this project are not carried over. Null when there is
    /// no configuration.</summary>
    public PresetSelection? DimensionCalibrationSelection()
    {
        var snapshot = Document.Snapshot();
        var config = DimCalConfig.Configuration(ActivePlateConfigurationJson());
        var (slots, _) = DimCalConfig.Counts(config);
        var mode = config.TryGetValue("filament_map_mode", out var m) && m.Trim().Length > 0 ? m.Trim().Trim('"') : null;
        Dictionary<string, string>? project = mode is null ? null : new(StringComparer.Ordinal) { ["filament_map_mode"] = mode };
        if (snapshot.ProjectAuthority is null && snapshot.Presets?.Request is { } request)
            return new(request.Vendor, request.Printer, request.Process, request.Filaments, request.FilamentMaps, request.FilamentVolumeMaps,
                request.ProcessFollowsNozzle, request.NozzleFilamentEnabled, ProjectOverrides: project, UserPresetDirectory: UserPresetDirectory);
        string? Name(string key) => config.TryGetValue(key, out var v) && UserPresetsText(v) is { Length: > 0 } n ? n : null;
        if (slots == 0 || Name("printer_settings_id") is not { } printer || Name("print_settings_id") is not { } process) return null;
        var filaments = Enumerable.Range(1, slots).Select(f => DimCalConfig.PresetName(config, f) ?? "").ToArray();
        if (filaments.Any(f => f.Length == 0)) return null;
        int[] Ints(string key, int fallback) => Enumerable.Range(0, slots).Select(i => config.TryGetValue(key, out var text)
            && DimCalConfig.Item(PresetEdits.Items(text, false), i) is { } item && int.TryParse(item.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback).ToArray();
        return new(PresetVendor(snapshot), printer, process, filaments, Ints("filament_map", 1), Ints("filament_volume_map", 0),
            ProjectOverrides: project, UserPresetDirectory: UserPresetDirectory);
        static string UserPresetsText(string text) => DimCalConfig.Unquote(PresetEdits.Items(text, true)[0]);
    }

    public IReadOnlyList<DimCalHeadOption> DimensionCalibrationHeadOptions() => DimCalPieceBuilder.HeadOptions(DimCalConfig.Configuration(ActivePlateConfigurationJson()));

    /// <summary>Generates the calibration piece in <paramref name="piece"/>, a new empty session: selects <paramref name="origin"/>'s
    /// presets and map, checks that every chosen head still prints the slot and preset chosen and the piece's outer wall, lays the pieces
    /// out, writes and imports the geometry-only 3MF, gives each piece its slot, sets by-object printing (the only setting changed) and
    /// writes the pending record. The new session is linked to the record and its heads (the k-th object is the k-th head's piece).
    /// Cancellable before step 4.</summary>
    public static async Task<DimCalGenerateOutcome> GenerateDimensionCalibrationPieceAsync(EditorSession origin, EditorSession piece, IReadOnlyList<DimCalPieceHead> heads,
        DimCalPendingStore pending, Func<int, string> objectName, DateTimeOffset now, CancellationToken ct)
    {
        if (heads.Count == 0) return new(new(ErrorCode.InvalidArgument, "No head chosen."), false) { Step = 1 };
        var originConfig = DimCalConfig.Configuration(origin.ActivePlateConfigurationJson());
        if (origin.DimensionCalibrationSelection() is not { } selection) return new(new(ErrorCode.ConfigurationInvalid, "The presets of this project cannot be read."), false) { Step = 1 };
        var selected = await piece.SelectPresetsAsync(selection, ct).ConfigureAwait(false);
        if (!selected.IsSuccess) return new(selected, false) { Step = 1 };
        ct.ThrowIfCancellationRequested();
        var config = DimCalConfig.Configuration(piece.ActivePlateConfigurationJson());
        if (DimCalPieceBuilder.MappingProblem(config) is { } mapped) return new(new(ErrorCode.InvalidArgument, mapped), false, null, (0, mapped, null)) { Step = 2 };
        await piece.RefreshDimensionCalibrationCatalogAsync().ConfigureAwait(false);
        var catalog = piece.DimensionCalibrationCatalog;
        foreach (var h in heads)
        {
            if (DimCalConfig.EffectiveHead(config, h.Slot) != h.Head || DimCalConfig.PresetName(config, h.Slot) != DimCalConfig.PresetName(originConfig, h.Slot))
                return new(new(ErrorCode.Cancelled, "The new tab does not print the chosen slot on this head."), false, null, (h.Head, "changed", null)) { Step = 3 };
            if (DimCalPieceBuilder.HeadProblem(config, h.Slot) is { } problem)
                return new(new(ErrorCode.InvalidArgument, problem.Problem), false, null, (h.Head, problem.Problem, problem.Other)) { Step = 3 };
        }
        var plan = DimCalPieceBuilder.Plan(config, heads.Select(h => (h.Head, h.Slot)).ToArray(), objectName);
        if (!plan.IsSuccess) return new(new(plan.ErrorCode, plan.Message), false) { Step = 3 };
        ct.ThrowIfCancellationRequested();
        // From here on the tab stays: a failure says which step was not done and writes no pending record.
        var sessionId = Guid.NewGuid().ToString("D");
        var written = await DimCalPieceBuilder.WriteAsync(pending.Directory, sessionId, plan.Value.Objects, plan.Value.Centres, CancellationToken.None).ConfigureAwait(false);
        if (!written.IsSuccess) return new(new(written.ErrorCode, written.Message), true) { Step = 4 };
        var imported = await piece.ImportAsync(written.Value!, CancellationToken.None).ConfigureAwait(false);
        if (!imported.IsSuccess) return new(imported, true) { Step = 5 };
        for (var k = 0; k < heads.Count; k++)
        {
            var assigned = await piece.SetObjectFilamentAsync(k, -1, heads[k].Slot, CancellationToken.None).ConfigureAwait(false);
            if (!assigned.IsSuccess) return new(assigned, true) { Step = 6 };
        }
        var sequence = await piece.SetParametersAsync(new Dictionary<string, string> { ["print_sequence"] = "by object" }, CancellationToken.None).ConfigureAwait(false);
        if (!sequence.IsSuccess) return new(sequence, true) { Step = 7 };
        var final = DimCalConfig.Configuration(piece.ActivePlateConfigurationJson());
        var item = new DimCalPendingItem(sessionId, now.UtcDateTime.ToString("O", CultureInfo.InvariantCulture), written.Value!, null,
            heads.Select(h =>
            {
                var name = DimCalConfig.PresetName(final, h.Slot) ?? "";
                return new DimCalPendingHead(h.Head, h.Slot, new(name, catalog.Find(name) is null),
                    (DimCalConfig.FilamentValue(final, "filament_shrink", h.Slot) ?? "100%").Trim().TrimEnd('%'),
                    DimCalConfig.NozzleDiameter(final, h.Head) ?? "", DimCalPieceBuilder.Process(final, h.Slot, h.Head), DimCalPendingItem.GeneralFeatures);
            }).ToArray());
        var added = await pending.AddAsync(item, CancellationToken.None).ConfigureAwait(false);
        if (!added.IsSuccess) return new(new(added.ErrorCode, added.Message), true) { Step = 8 };
        // The pieces' names as imported: a slice takes object k for head k only while it still has that name.
        var geometry = piece.Document.Snapshot().Geometry;
        var objects = geometry is not null && geometry.Json.TryGetProperty("objects", out var list) && list.ValueKind == System.Text.Json.JsonValueKind.Array ? list : default;
        var names = heads.Select((_, k) => objects.ValueKind == System.Text.Json.JsonValueKind.Array && k < objects.GetArrayLength() ? ObjectName(objects[k]) : null).ToArray();
        piece.DimensionCalibrationPiece = (pending, sessionId, heads.ToArray(), names);
        return new(new(ErrorCode.Success), true, item);
    }
}
