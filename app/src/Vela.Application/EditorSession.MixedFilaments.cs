using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

public sealed partial class EditorSession
{
    private sealed record MixedFilamentCache(Guid ContentKey, long Revision, string ConfigurationJson, MixedFilamentState State);
    private MixedFilamentCache? mixedFilamentCache;

    /// <summary>Colour/identity candidates depend on physical colours, material types and definitions, not on pose or paint revisions.</summary>
    public IReadOnlyList<MixedFilamentRecipe>? MixedFilamentPalette
    {
        get
        {
            var cached = Volatile.Read(ref mixedFilamentCache);
            if (cached is null) return null;
            var config = Document.Snapshot().ConfigurationJson;
            if (cached.ConfigurationJson != config && MixedPaletteKey(cached.ConfigurationJson) != MixedPaletteKey(config)) return null;
            return Array.AsReadOnly(cached.State.Recipes.Where(r => r.Enabled && !r.Deleted).ToArray());
        }
    }
    private static string MixedPaletteKey(string configurationJson)
    {
        using var config = JsonDocument.Parse(configurationJson);
        return JsonSerializer.Serialize(new[] { "filament_colour", "filament_type", "filament_diameter", "mixed_filament_definitions" }
            .Select(key => config.RootElement.TryGetProperty(key, out var value) ? value.GetRawText() : "null"));
    }

    /// <summary>Native colour estimates for the current document only; arrays are copied at the public boundary.</summary>
    public MixedFilamentState? MixedFilaments
    {
        get
        {
            var scene = Document.Snapshot();
            var cached = Volatile.Read(ref mixedFilamentCache);
            return cached is not null && cached.ContentKey == scene.ContentKey && cached.Revision == scene.Revision
                && cached.ConfigurationJson == scene.ConfigurationJson ? OwnMixedState(cached.State) : null;
        }
    }

    private static MixedFilamentState OwnMixedState(MixedFilamentState state) => state with
    {
        PhysicalColors = state.PhysicalColors.ToArray(), Recipes = state.Recipes.ToArray(), UsedVirtualIds = state.UsedVirtualIds.ToArray(),
        ConfigurationUpdates = state.ConfigurationUpdates is null ? null : new(state.ConfigurationUpdates, StringComparer.Ordinal),
        Hints = state.Hints?.Where(h => h is not null).ToArray(),
        // Advisory only: a malformed reach block is dropped, never fails the preview.
        Reach = state.Reach is { Side: { } side, Top: { } top } r && side.Color is { } sc && FilamentSlots.IsColour(sc) && top.Color is { } tc && FilamentSlots.IsColour(tc)
            && (r.Suggestion is null || (r.Suggestion.Color is { } gc && FilamentSlots.IsColour(gc) && !string.IsNullOrEmpty(r.Suggestion.Name)))
            ? r with { Side = side with { Parts = side.Parts?.ToArray() ?? [] } } : null
    };
    private void CacheMixedFilaments(SceneSnapshot scene, MixedFilamentState state) =>
        Volatile.Write(ref mixedFilamentCache, new(scene.ContentKey, scene.Revision, scene.ConfigurationJson, OwnMixedState(state)));

    public Task<KernelResult<MixedFilamentState>> GetMixedFilamentsAsync(CancellationToken ct = default) => ReadMixedFilamentsAsync(null, ct);
    public Task<KernelResult<MixedFilamentState>> PreviewMixedFilamentAsync(MixedFilamentEdit edit, CancellationToken ct = default) =>
        edit is null ? Task.FromResult(new KernelResult<MixedFilamentState>(ErrorCode.InvalidArgument, null, "A mixed filament edit is required.")) : ReadMixedFilamentsAsync(edit, ct);

    // These commands inspect a temporary native config/manager and never import, configure or replay the live model: opening a dialog
    // after undo must not modify the worker context or the document.
    private async Task<KernelResult<MixedFilamentState>> ReadMixedFilamentsAsync(MixedFilamentEdit? edit, CancellationToken ct)
    {
        try { if (edit is not null) edit = OwnMixedEdit(edit); }
        catch (Exception ex) when (ex is JsonException or ArgumentException) { return new(ErrorCode.InvalidArgument, null, ex.Message); }
        var admission = RegisterSnapshotOperation(ct, out var operation);
        if (!admission.IsSuccess) return new(admission.ErrorCode, null, admission.Message);
        var entered = false;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
            await sceneGate.WaitAsync(linked.Token); entered = true;
            if (IsSlicing) return new(ErrorCode.Busy, null);
            var scene = Document.Snapshot();
            WorkerResponse response;
            if (scene.ProjectAuthority is { } authority)
            {
                if (scene.Revision != authority.PublishedSceneRevision || scene.InputIdentity != authority.Identity)
                    return new(ErrorCode.Cancelled, null, "Scene authority changed before reading mixed filaments.");
                object request = edit is null
                    ? new { sessionId = SessionId, authorityId = authority.AuthorityId, expectedNativeRevision = authority.NativeRevision }
                    : new { sessionId = SessionId, authorityId = authority.AuthorityId, expectedNativeRevision = authority.NativeRevision, edit };
                response = await worker.RequestAsync(edit is null ? "project-mixed-filament-describe" : "project-mixed-filament-preview", request, linked.Token);
            }
            else
            {
                using var config = JsonDocument.Parse(scene.ConfigurationJson);
                object request = edit is null ? new { configuration = config.RootElement } : new { configuration = config.RootElement, edit };
                response = await worker.RequestAsync(edit is null ? "mixed-filament-describe" : "mixed-filament-preview", request, linked.Token);
            }
            if (response.ErrorCode != ErrorCode.Success) return new(response.ErrorCode, null, response.Message);
            var state = ReadMixedState(response.Data);
            if (Document.Revision != scene.Revision || Document.Snapshot().ContentKey != scene.ContentKey)
                return new(ErrorCode.Cancelled, null, "Scene changed while reading mixed filaments.");
            if (edit is null) CacheMixedFilaments(scene, state);
            return new(ErrorCode.Success, OwnMixedState(state));
        }
        catch (OperationCanceledException) { return new(ct.IsCancellationRequested ? ErrorCode.Cancelled : ErrorCode.WorkerExited, null); }
        catch (ObjectDisposedException ex) { return new(ErrorCode.WorkerExited, null, ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, null, ex.Message); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or KeyNotFoundException or FormatException)
        { return new(ErrorCode.ProtocolMismatch, null, ex.Message); }
        finally { if (entered) sceneGate.Release(); CompleteSnapshotOperation(operation!); }
    }

    private static MixedFilamentEdit OwnMixedEdit(MixedFilamentEdit edit)
    {
        var json = JsonSerializer.Serialize(edit, WorkerProtocol.JsonOptions);
        if (Encoding.UTF8.GetByteCount(json) > MixedFilamentProtocol.MaximumBytes) throw new ArgumentException("Mixed filament edit exceeds the protocol budget.");
        return JsonSerializer.Deserialize<MixedFilamentEdit>(json, WorkerProtocol.JsonOptions)!;
    }
    private static MixedFilamentState ReadMixedState(JsonElement? data)
    {
        if (data is not { ValueKind: JsonValueKind.Object } value || Encoding.UTF8.GetByteCount(value.GetRawText()) > MaximumEditedConfigurationBytes)
            throw new JsonException("Missing or oversized mixed filament state.");
        var state = value.Deserialize<MixedFilamentState>(WorkerProtocol.JsonOptions) ?? throw new JsonException("Missing mixed filament state.");
        // The engine hands the project's colours back as written; an 8-digit #RRGGBBAA (Snapmaker Space, Bambu) is read as #RRGGBB.
        if (state.PhysicalColors is { } physical) state = state with { PhysicalColors = physical.Select(x => FilamentSlots.Rgb(x) ?? x).ToArray() };
        if (state.PhysicalCount != 4 || state.PhysicalColors is not { Length: 4 } || state.Recipes is null
            || state.Recipes.Length > MixedFilamentProtocol.MaximumRecipes || state.Definitions is null || state.UsedVirtualIds is null
            || Encoding.UTF8.GetByteCount(state.Definitions) > MixedFilamentProtocol.MaximumBytes
            || state.Recipes.Any(x => x is null || x.StableId == 0 || x.DisplayColor is null
                || (x.Enabled && !x.Deleted ? x.VirtualId <= state.PhysicalCount || x.VirtualId > 64 || !FilamentSlots.IsColour(x.DisplayColor) : x.VirtualId != 0))
            || state.Recipes.Select(x => x.StableId).Distinct().Count() != state.Recipes.Length
            || state.Recipes.Where(x => x.Enabled && !x.Deleted).Select(x => x.VirtualId).Distinct().Count() != state.Recipes.Count(x => x.Enabled && !x.Deleted)
            || state.PhysicalColors.Any(x => x is null || !FilamentSlots.IsColour(x))
            || state.UsedVirtualIds.Distinct().Count() != state.UsedVirtualIds.Length
            || state.UsedVirtualIds.Any(id => id < 5 || id > 64 || !state.Recipes.Any(x => x.Enabled && !x.Deleted && x.VirtualId == id)))
            throw new JsonException("Invalid mixed filament state binding or physical source count.");
        return OwnMixedState(state);
    }

    /// <summary>Maps 1-based project material references to native virtual recipes (object, part and paint references together); the four
    /// physical preset slots keep their identities.</summary>
    public Task<KernelResult> ApplyMixedFilamentMappingAsync(IReadOnlyDictionary<int, int> sourceAssignments,
        long expectedRevision, CancellationToken ct = default)
    {
        if (sourceAssignments is null || sourceAssignments.Count == 0 || sourceAssignments.Count > 255
            || sourceAssignments.Any(x => x.Key is < 1 or > 255 || x.Value is < 5 or > 64))
            return Task.FromResult(new KernelResult(ErrorCode.InvalidArgument, "Mixed source mappings require source IDs 1..255 and virtual targets 5..64."));
        var owned = sourceAssignments.ToDictionary(x => x.Key, x => x.Value);
        return EditMixedFilamentAsync(new MixedFilamentEdit("remap", SourceAssignments: owned), expectedRevision, ct);
    }

    public async Task<KernelResult> EditMixedFilamentAsync(MixedFilamentEdit edit, long expectedRevision, CancellationToken ct = default)
    {
        if (edit is null) return new(ErrorCode.InvalidArgument, "A mixed filament edit is required.");
        try { edit = OwnMixedEdit(edit); }
        catch (Exception ex) when (ex is JsonException or ArgumentException) { return new(ErrorCode.InvalidArgument, ex.Message); }
        if (Document.Snapshot().ProjectAuthority is null) return await EditModelMixedFilamentAsync(edit, expectedRevision, ct);
        var result = await ChangeWithRestorePointsAsync((scene, authority) =>
        {
            if (scene.Revision != expectedRevision) return (null, null, new(ErrorCode.Cancelled, "Scene changed before the mixed filament edit."));
            return ("project-mixed-filament-edit", new ProjectMixedFilamentInput(SessionId, authority.AuthorityId, authority.NativeRevision,
                scene.Revision, checked(scene.Revision + 1), edit), null);
        }, rebaseline: false, ct, reprojectGeometry: true);
        if (result.IsSuccess) await GetMixedFilamentsAsync(CancellationToken.None);
        return result;
    }

    // Edits that can renumber or retarget virtual filament ids (and so paint states): everything except adding a new recipe.
    private static bool MixedFilamentMovesIds(MixedFilamentEdit edit) =>
        edit.Operation is not "upsert" || edit.StableId != 0 || edit.Recipe?.StableId > 0;

    private async Task<KernelResult> EditModelMixedFilamentAsync(MixedFilamentEdit edit, long expectedRevision, CancellationToken ct)
    {
        var admission = RegisterSnapshotOperation(ct, out var operation);
        if (!admission.IsSuccess) return admission;
        var entered = false; var sent = false; var published = false; string? owned = null;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
            await sceneGate.WaitAsync(linked.Token); entered = true;
            if (IsSlicing) return new(ErrorCode.Busy);
            var previous = Document.Snapshot();
            if (previous.Revision != expectedRevision || previous.ProjectAuthority is not null)
                return new(ErrorCode.Cancelled, "Scene changed before the mixed filament edit.");
            if (PaintNeedsReference && previous.Paint is { IsEmpty: false } && MixedFilamentMovesIds(edit))
                return new(ErrorCode.Unsupported, PaintedMixedUnsupported);
            if (previous.KernelInputPath is null)
            {
                // A new/undone-to-empty document must not inherit a worker's previous model.
                sent = true;
                var cleared = await worker.RequestAsync(ProjectSaveProtocol.ClearModel, new { }, linked.Token);
                if (cleared.ErrorCode != ErrorCode.Success) return new(cleared.ErrorCode, cleared.Message);
                nativeKernelInputPath = null; nativeObjectFilaments = null; nativePaint = null; nativePaintCurrent = true;
                if (previous.Presets is { } presets)
                {
                    var selected = await worker.RequestAsync("select-presets", presets.Request, linked.Token);
                    if (selected.ErrorCode != ErrorCode.Success) return new(selected.ErrorCode, selected.Message);
                }
            }
            else
            {
                var synced = await ResyncNativeModelAsync(linked.Token);
                if (!synced.IsSuccess) return synced;
            }
            using (var config = JsonDocument.Parse(previous.ConfigurationJson))
            {
                var configured = await worker.RequestAsync("configure", new { configuration = config.RootElement }, linked.Token);
                if (configured.ErrorCode != ErrorCode.Success) return new(configured.ErrorCode, configured.Message);
            }
            linked.Token.ThrowIfCancellationRequested();
            owned = assets.ReserveInput("mixed-filaments.3mf");
            sent = true;
            var response = await worker.RequestNativeAsync("mixed-filament-edit", new { edit, ownedPath = owned }, Guid.NewGuid(), lifetime.Token);
            if (response.ErrorCode != ErrorCode.Success) return new(response.ErrorCode, response.Message);
            if (response.Data is not { ValueKind: JsonValueKind.Object } reply || !reply.TryGetProperty("state", out var stateJson))
                return new(ErrorCode.ProtocolMismatch, "Mixed filament edit omitted its state.");
            var state = ReadMixedState(stateJson);
            var configuredReadback = await worker.RequestAsync("configuration", new { }, lifetime.Token);
            if (configuredReadback.ErrorCode != ErrorCode.Success || configuredReadback.Data is not { ValueKind: JsonValueKind.Object } accepted)
                return new(configuredReadback.ErrorCode == ErrorCode.Success ? ErrorCode.ProtocolMismatch : configuredReadback.ErrorCode, "Missing mixed filament configuration readback.");
            var configurationJson = accepted.GetRawText();
            if (Encoding.UTF8.GetByteCount(configurationJson) > MaximumEditedConfigurationBytes || accepted.EnumerateObject().Count() > MaximumEditedConfigurationKeys)
                return new(ErrorCode.Unsupported, "Mixed filament configuration exceeds the document budget.");
            PresetState? synchronizedPresets = null;
            string? synchronizedBaseline = null;
            if (edit.Synchronization is { } sync && previous.Presets is { } priorPresets)
            {
                var selection = await worker.RequestAsync("selection", new { }, lifetime.Token);
                if (selection.ErrorCode != ErrorCode.Success || selection.Data is not { ValueKind: JsonValueKind.Object } resolved)
                    return new(ErrorCode.ProtocolMismatch, "Missing synchronized preset selection.");
                var request = WithMixedFilamentConfiguration(priorPresets.Request with { Filaments = sync.Presets.ToArray(),
                    FilamentMaps = [1, 2, 3, 4], FilamentVolumeMaps = [0, 0, 0, 0] }, configurationJson);
                var projectOverrides = request.ProjectOverrides is { } overrides ? new Dictionary<string, string>(overrides, StringComparer.Ordinal)
                    : new Dictionary<string, string>(StringComparer.Ordinal);
                projectOverrides["filament_colour"] = string.Join(';', sync.Colors);
                request = request with { ProjectOverrides = projectOverrides };
                synchronizedPresets = new PresetState(request, resolved);
                // Preserve process edit markers while adopting the new filament preset baseline.
                var baseline = System.Text.Json.Nodes.JsonNode.Parse(previous.PresetBaselineJson ?? previous.ConfigurationJson)!.AsObject();
                var schema = await worker.RequestAsync("option-schema", new { }, lifetime.Token);
                // A synchronized readback is a safe fallback baseline if schema lookup is unavailable.
                synchronizedBaseline = configurationJson;
                if (schema.ErrorCode == ErrorCode.Success && schema.Data is { ValueKind: JsonValueKind.Array } definitions)
                {
                    foreach (var definition in definitions.EnumerateArray())
                        if (definition.TryGetProperty("preset", out var category) && category.GetString() == "filament"
                            && definition.TryGetProperty("key", out var key) && accepted.TryGetProperty(key.GetString()!, out var value))
                            baseline[key.GetString()!] = value.GetString();
                    foreach (var key in new[] { "filament_colour", "filament_settings_id", "filament_map", "filament_volume_map", "mixed_filament_definitions" })
                        if (accepted.TryGetProperty(key, out var value)) baseline[key] = value.GetString();
                    synchronizedBaseline = baseline.ToJsonString();
                }
            }
            var summary = await worker.RequestAsync("scene", new { }, lifetime.Token);
            if (summary.ErrorCode != ErrorCode.Success || summary.Data is not { ValueKind: JsonValueKind.Object } scene)
                return new(summary.ErrorCode == ErrorCode.Success ? ErrorCode.ProtocolMismatch : summary.ErrorCode, summary.Message);
            var geometry = await ReadCutModelGeometryAsync(scene, configurationJson, lifetime.Token);
            geometry = RecolorMixedFilamentGeometry(geometry, state);
            // A standalone SliceCore does not export paint; painted scenes are refused above for edits that move virtual ids, so the
            // Document's paint is exact.
            var paint = PaintNeedsReference
                ? new KernelResult<PaintMap>(ErrorCode.Success, previous.Paint ?? PaintMap.Empty)
                : await ExportPaintAsync(-1, -1, lifetime.Token);
            if (!paint.IsSuccess || paint.Value is null) return new(paint.ErrorCode, paint.Message);
            var effective = await ReadEffectivePaintAsync(lifetime.Token);
            var filaments = CutFilaments(null, scene, -1);
            string sha;
            await using (var stream = File.OpenRead(owned)) sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, lifetime.Token));
            assets.CompleteOutput(owned);
            var identity = new ProjectPipelineIdentity(SessionId, Guid.NewGuid(), previous.Revision, sha);
            if (!Document.TryPublish(previous.Revision, () =>
            {
                if (Document.Snapshot().ContentKey != previous.ContentKey) throw new OperationCanceledException("Scene identity changed before publication.");
                Document.EditModelMixedFilaments(owned, configurationJson, geometry, identity, filaments, paint.Value.IsEmpty ? null : paint.Value,
                    synchronizedPresets, synchronizedBaseline, effective);
                nativeKernelInputPath = owned; nativeObjectFilaments = filaments;
                nativePaint = paint.Value.IsEmpty ? null : paint.Value; nativePaintCurrent = true;
                Volatile.Write(ref nativeModelDiverged, false); published = true;
                CacheMixedFilaments(Document.Snapshot(), state);
            })) return new(ErrorCode.Cancelled, "Scene changed during the mixed filament edit.");
            return new(ErrorCode.Success);
        }
        catch (ProjectInputException ex) { return new(ex.ErrorCode, ex.Message); }
        catch (OperationCanceledException) { return new(ct.IsCancellationRequested ? ErrorCode.Cancelled : ErrorCode.WorkerExited); }
        catch (ObjectDisposedException ex) { return new(ErrorCode.WorkerExited, ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, ex.Message); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or ArgumentException)
        { return new(ErrorCode.ProtocolMismatch, ex.Message); }
        finally
        {
            if (!published)
            {
                if (sent) { Volatile.Write(ref nativeModelDiverged, true); await RestoreWorkerConfigurationAsync(Document.Snapshot().ConfigurationJson); }
                if (owned is not null) try { assets.Release(owned); } catch (IOException) { }
            }
            if (entered) sceneGate.Release(); CompleteSnapshotOperation(operation!);
        }
    }

    // DisplayColor is estimated by native FilamentMixer; managed only decodes its hexadecimal representation.
    private static bool TryMixedFilamentColor(MixedFilamentState state, int materialSlot, out uint color)
    {
        var recipe = state.Recipes.FirstOrDefault(x => x.VirtualId == materialSlot + 1 && x.Enabled && !x.Deleted);
        color = 0;
        return recipe is not null && recipe.DisplayColor.Length == 7 && recipe.DisplayColor[0] == '#'
            && uint.TryParse(recipe.DisplayColor.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out color)
            && (color |= 0xFF000000) != 0;
    }
    // Scene summaries carry the same native estimate rows, so virtual references can be coloured without a cache from another document.
    private static bool TryMixedFilamentColor(JsonElement summary, int materialSlot, out uint color)
    {
        color = 0;
        if (summary.ValueKind != JsonValueKind.Object || !summary.TryGetProperty("mixedFilaments", out var rows)
            || rows.ValueKind != JsonValueKind.Array) return false;
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("virtualId", out var id)
                || !id.TryGetInt32(out var virtualId) || virtualId != materialSlot + 1
                || !row.TryGetProperty("displayColor", out var value) || value.ValueKind != JsonValueKind.String) continue;
            var text = value.GetString();
            if (text is { Length: 7 } && text[0] == '#'
                && uint.TryParse(text.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out color))
            { color |= 0xFF000000; return true; }
        }
        return false;
    }

    private static SceneGeometry RecolorMixedFilamentGeometry(SceneGeometry geometry, MixedFilamentState state) => geometry with
    {
        Meshes = Array.AsReadOnly(geometry.Meshes.Select(mesh => TryMixedFilamentColor(state, mesh.MaterialSlot, out var color)
            ? mesh with { Color = color } : mesh).ToArray())
    };

    private static PresetSelection WithMixedFilamentConfiguration(PresetSelection selection, string configurationJson)
    {
        using var config = JsonDocument.Parse(configurationJson);
        // These values belong to the project config; the retired pointillism options exist in FullPrintConfig defaults but belong to no preset
        // category, and a prefix match would reject every preset switch.
        var values = config.RootElement.EnumerateObject().Where(x => x.Name is
            "mixed_filament_gradient_mode" or "mixed_filament_height_lower_bound" or "mixed_filament_height_upper_bound"
            or "mixed_filament_advanced_dithering" or "mixed_filament_component_bias_enabled"
            or "mixed_filament_surface_indentation" or "mixed_filament_region_collapse" or "mixed_filament_definitions"
            && x.Value.ValueKind == JsonValueKind.String).ToArray();
        if (values.Length == 0) return selection;
        var overrides = selection.ProjectOverrides is null ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(selection.ProjectOverrides, StringComparer.Ordinal);
        foreach (var value in values) overrides[value.Name] = value.Value.GetString()!;
        return selection with { ProjectOverrides = overrides };
    }

    private static bool HasMixedFilamentDefinitions(string configurationJson)
    {
        using var config = JsonDocument.Parse(configurationJson);
        return config.RootElement.TryGetProperty("mixed_filament_definitions", out var definitions)
            && definitions.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(definitions.GetString());
    }

    private static string MixedFilamentHistoryKey(ProjectReadAuthority authority)
    {
        using var config = JsonDocument.Parse(authority.Plates.Single(x => x.EntityId == authority.ActivePlateId).ConfigurationJson);
        // Output options replay through the ordinary global layer; only structural definitions need the native model/paint restore point.
        return JsonSerializer.Serialize(config.RootElement.EnumerateObject().Where(x => x.Name == "mixed_filament_definitions"
                || x.Name == "filament_is_mixed" || x.Name.StartsWith("filament_mixed_", StringComparison.Ordinal))
            .OrderBy(x => x.Name, StringComparer.Ordinal).Select(x => new { x.Name, Value = x.Value.GetRawText() }));
    }
}
