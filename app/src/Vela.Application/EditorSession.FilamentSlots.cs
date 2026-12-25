using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

/// <summary>Result of a filament list change: settings moved with the slots and parameter edits that could not be kept.</summary>
public sealed record FilamentSlotsOutcome(IReadOnlyList<FilamentReassignment> Reassigned, string? Warning);

// Project filament list: one native preset composition, the object/part filament settings that follow the slots, and the user's
// edits put back on top, published as one undoable step. Model-mode scenes only.
public sealed partial class EditorSession
{
    internal const string ProjectFilamentListUnsupported = "完整 3MF 工程模式暂不支持修改耗材列表。";
    internal const string EditsNotKeptWarning = "耗材列表已更新，但未能保留修改过的参数：";

    /// <summary>Applies <paramref name="edit"/>. <paramref name="carryEdits"/>: put the user's edits back; false for a printer change.</summary>
    public Task<KernelResult<FilamentSlotsOutcome>> ChangeFilamentSlotsAsync(FilamentSlotEdit edit, bool carryEdits = true, CancellationToken ct = default) =>
        ChangeFilamentSlotsCoreAsync(edit, carryEdits, amend: false, ct);

    /// <summary>The model takes the current <see cref="NozzleRules"/>: presets selected again, edits kept, published in place, not as a
    /// history step. Nothing changes when it fails.</summary>
    public Task<KernelResult<FilamentSlotsOutcome>> FollowNozzleRulesAsync(CancellationToken ct = default)
    {
        if (Document.Snapshot().Presets?.Request is not { } current) return Task.FromResult(new KernelResult<FilamentSlotsOutcome>(ErrorCode.InvalidArgument, null, "No printer is selected."));
        return ChangeFilamentSlotsCoreAsync(new(current, Enumerable.Range(0, current.Filaments.Length).ToArray()), true, amend: true, ct);
    }

    /// <summary>Whether the model's selection was made with rules other than the current ones (undo/redo across a rule change).</summary>
    public bool ModelOffNozzleRules() => Document.Snapshot() is { ProjectAuthority: null, Presets.Request: { } request } && NozzleRules is { } rules
        && (request.ProcessFollowsNozzle != rules.ProcessFollowsNozzle || request.NozzleFilamentEnabled != rules.FilamentFollowsNozzle);

    /// <summary>The model before a nozzle-rule change; <see cref="RestoreNozzleRulePoint"/> takes it back.</summary>
    public object CaptureNozzleRulePoint() => Document.CaptureRulePoint();
    public bool RestoreNozzleRulePoint(object point, long expectedRevision)
    {
        if (point is not SceneDocument.RulePoint rule || !Document.RestoreRulePoint(rule, expectedRevision)) return false;
        Volatile.Write(ref nativeModelDiverged, true);   // native still holds the new rules' selection: the next operation replays
        return true;
    }

    private async Task<KernelResult<FilamentSlotsOutcome>> ChangeFilamentSlotsCoreAsync(FilamentSlotEdit edit, bool carryEdits, bool amend, CancellationToken ct)
    {
        var admission = RegisterPresetOperation(ct, out var operation); if (!admission.IsSuccess) return new(admission.ErrorCode, null, admission.Message);
        var entered = false;
        var sent = false;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
            if (edit?.Selection is null || edit.Origins is null || edit.Origins.Length != edit.Selection.Filaments.Length || edit.Selection.Filaments.Length == 0)
                return new(ErrorCode.InvalidArgument, null, "One origin per filament slot is required.");
            edit = edit with { Selection = WithNozzleRules(edit.Selection) };
            await sceneGate.WaitAsync(linked.Token); entered = true;
            if (IsSlicing) return new(ErrorCode.Busy, null, "The filament list cannot change while slicing.");
            var previous = Document.Snapshot();
            if (previous.ProjectAuthority is not null) return new(ErrorCode.Unsupported, null, ProjectFilamentListUnsupported);
            // A new scene takes this computer's switch defaults; a scene with a configuration keeps its own.
            if (edit.Selection.SwitchDefaults is null && previous.Presets is null)
                edit = edit with { Selection = edit.Selection with { SwitchDefaults = await TcoSwitchDefaultsAsync(linked.Token) } };
            if (previous.Paint is { IsEmpty: false } && PaintNeedsReference) return new(ErrorCode.Unsupported, null, PaintedSlotsUnsupported);
            var oldCount = FilamentSlots.Count(previous.ConfigurationJson);
            var hasMixed = HasMixedFilamentDefinitions(previous.ConfigurationJson);
            // Four physical identities are stable while virtual recipes refer to them. Moving/removing a physical
            // source needs a native recipe-component remap, not an ordinary slot-vector rewrite.
            if (hasMixed && (oldCount != 4 || edit.Selection.Filaments.Length != 4
                || !edit.Origins.SequenceEqual(Enumerable.Range(0, 4))
                || edit.Remap is { } remap && Enumerable.Range(1, 4).Any(i => i >= remap.Count || remap[i] != i)))
                return new(ErrorCode.InvalidArgument, null, "Mixed filament recipes require four stable physical sources; physical slot reordering/removal needs a native recipe remap.");
            if (edit.Origins.Any(x => x < -1 || x >= oldCount) || edit.Origins.Where(x => x >= 0).GroupBy(x => x).Any(g => g.Count() > 1))
                return new(ErrorCode.InvalidArgument, null, $"Slot origins must be -1 or distinct slots below {oldCount}.");
            var reassigned = hasMixed ? Array.Empty<FilamentReassignment>()
                : FilamentSlots.Reassign(previous.Geometry?.Json, edit.Origins, edit.Remap);
            var resynced = await ResyncNativeModelAsync(linked.Token);
            if (!resynced.IsSuccess) return new(resynced.ErrorCode, null, resynced.Message);
            linked.Token.ThrowIfCancellationRequested();
            sent = true;
            // Native composes from its own input configuration: make it the Document's (undo/redo change only the Document).
            if (previous.ConfigurationJson != "{}")
            {
                using var current = JsonDocument.Parse(previous.ConfigurationJson);
                var aligned = await worker.RequestAsync("configure", new { configuration = current.RootElement }, lifetime.Token);
                if (aligned.ErrorCode != ErrorCode.Success) return Diverged(aligned.ErrorCode, aligned.Message);
            }
            var request = edit.Selection with { FilamentSlotOrigins = edit.Origins, UserPresetDirectory = edit.Selection.UserPresetDirectory ?? UserPresetDirectory };
            var selected = await RequestPresetPhysicalAsync("select-presets", request, lifetime.Token);
            // select-presets is atomic: on a rejection native still holds the Document configuration.
            if (selected.ErrorCode != ErrorCode.Success) { sent = false; return new(selected.ErrorCode, null, selected.Message); }
            var recomposed = await ReadConfigurationAsync();
            if (recomposed is null) return Diverged(ErrorCode.ProtocolMismatch, "Missing native configuration readback.");
            var resolved = await RequestPresetPhysicalAsync("selection", new { }, lifetime.Token);
            if (resolved.ErrorCode != ErrorCode.Success || resolved.Data is not { ValueKind: JsonValueKind.Object } resolvedSelection)
                return Diverged(resolved.ErrorCode == ErrorCode.Success ? ErrorCode.ProtocolMismatch : resolved.ErrorCode, resolved.Message ?? "Missing native selection readback.");
            // Native may have topped the slots up to the nozzle count; everything after follows its slot count.
            var adopted = FilamentSlots.AdoptNativeSlots(request with { FilamentSlotOrigins = null }, resolvedSelection);
            var origins = FilamentSlots.AdoptNativeOrigins(edit.Origins, adopted.Filaments.Length);
            string? warning = null;
            var final = recomposed;
            if ((carryEdits || hasMixed) && previous.PresetBaselineJson is { } baseline)
            {
                var dropped = new List<string>();
                var carried = FilamentSlots.CarryEdits(CarryBaseline(previous, baseline), previous.ConfigurationJson, recomposed, origins, dropped);
                var edits = carryEdits ? carried : carried.Where(x => x.Key.StartsWith("mixed_filament", StringComparison.Ordinal))
                    .ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
                if (hasMixed && dropped.Any(x => x.StartsWith("mixed_filament", StringComparison.Ordinal)))
                    return Diverged(ErrorCode.ConfigurationInvalid, "Native preset composition could not preserve mixed filament definitions.");
                if (dropped.Count != 0) warning = EditsNotKeptWarning + string.Join("、", dropped);
                if (edits.Count != 0 && System.Text.Json.Nodes.JsonNode.Parse(recomposed) is System.Text.Json.Nodes.JsonObject config)
                {
                    foreach (var (key, value) in edits) config[key] = value;
                    using var candidate = JsonDocument.Parse(config.ToJsonString());
                    var configured = await worker.RequestAsync("configure", new { configuration = candidate.RootElement }, lifetime.Token);
                    if (configured.ErrorCode == ErrorCode.Success)
                    {
                        var readback = await ReadConfigurationAsync();
                        if (readback is null && hasMixed) return Diverged(ErrorCode.ProtocolMismatch, "Mixed filament configuration readback failed after preset composition.");
                        final = readback ?? recomposed;
                    }
                    else
                    {
                        if (hasMixed) return Diverged(configured.ErrorCode, "Mixed filament definitions could not be preserved: " + configured.Message);
                        // configure is atomic: native keeps the recomposed configuration.
                        warning = EditsNotKeptWarning + string.Join("、", edits.Keys.Concat(dropped)) + "（" + configured.ErrorCode + (string.IsNullOrWhiteSpace(configured.Message) ? "" : " " + configured.Message) + "）";
                    }
                }
            }
            // Native first (it validates against the new slot count), then the Document map (read from native's scene below).
            var map = previous.ObjectFilaments ?? ObjectFilamentMap.Empty;
            JsonElement? summary = null;
            foreach (var change in reassigned)
            {
                var applied = await worker.RequestAsync("object-config", new { objectIndex = change.ObjectIndex, volumeIndex = change.VolumeIndex,
                    config = new Dictionary<string, string> { ["extruder"] = change.Filament.ToString(System.Globalization.CultureInfo.InvariantCulture) } }, lifetime.Token);
                if (applied.ErrorCode != ErrorCode.Success) return Diverged(applied.ErrorCode, "Filament reassignment failed: " + applied.Message);
                summary = applied.Data is { ValueKind: JsonValueKind.Object } data ? data.Clone() : null;
            }
            // Paint follows its slots; paint of a removed slot reverts to the part's own filament.
            var paint = previous.Paint;
            if (previous.Paint is { IsEmpty: false })
            {
                var remapped = await worker.RequestAsync("paint-remap", new { origins }, lifetime.Token);
                if (remapped.ErrorCode != ErrorCode.Success) return Diverged(remapped.ErrorCode, "Paint remap failed: " + remapped.Message);
                var exported = await ExportPaintAsync(-1, -1, lifetime.Token);
                if (!exported.IsSuccess) return Diverged(exported.ErrorCode, "Paint readback failed: " + exported.Message);
                paint = previous.Paint.Merge(exported.Value!, true, []);
            }
            if (summary is null && previous.Geometry is not null)
            {
                var scene = await worker.RequestAsync("scene", new { }, lifetime.Token);
                if (scene.ErrorCode != ErrorCode.Success || scene.Data is not { ValueKind: JsonValueKind.Object } sceneData)
                    return Diverged(scene.ErrorCode == ErrorCode.Success ? ErrorCode.ProtocolMismatch : scene.ErrorCode, scene.Message ?? "Missing native scene summary.");
                summary = sceneData.Clone();
            }
            var effective = await ReadEffectivePaintAsync(lifetime.Token);
            var geometry = previous.Geometry is null ? null : RecolorGeometry(previous.Geometry, summary!.Value, final);
            // The reassigned objects' entries as native holds them now (what an object's filament cleared is native's rule).
            if (reassigned.Count != 0 && previous.Geometry is not null)
                map = FilamentsFromReply(map, previous.Geometry.Json, summary!.Value, reassigned.Select(x => x.ObjectIndex));
            var stored = new PresetState(adopted, resolvedSelection.Clone());
            var nextMap = map.Count == 0 && previous.ObjectFilaments is null ? null : map;
            if (!Document.TryPublish(previous.Revision, () =>
            {
                if (Document.Snapshot().ContentKey != previous.ContentKey) throw new OperationCanceledException("Scene identity changed before publication.");
                Document.SetFilamentSlots(final, stored, recomposed, geometry, nextMap, paint, amend ? previous.Revision : null, effective);
            })) return Diverged(ErrorCode.Cancelled, "Scene changed while changing the filament list.");
            nativeObjectFilaments = nextMap;
            nativePaint = paint; nativePaintCurrent = true;
            return new(ErrorCode.Success, new(reassigned, warning));
        }
        catch (OperationCanceledException)
        { if (sent) Volatile.Write(ref nativeModelDiverged, true); return new(ct.IsCancellationRequested ? ErrorCode.Cancelled : ErrorCode.WorkerExited, null); }
        catch (ObjectDisposedException ex) { return new(ErrorCode.WorkerExited, null, ex.Message); }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or KeyNotFoundException or InvalidDataException)
        { if (sent) Volatile.Write(ref nativeModelDiverged, true); return new(ErrorCode.ProtocolMismatch, null, ex.Message); }
        finally
        {
            if (entered) sceneGate.Release();
            CompletePresetOperation(operation!);
        }

        // Native changed but the Document did not: the next operation re-imports and replays the Document.
        KernelResult<FilamentSlotsOutcome> Diverged(ErrorCode code, string? message)
        { Volatile.Write(ref nativeModelDiverged, true); return new(code, null, message); }

        async Task<string?> ReadConfigurationAsync()
        {
            var readback = await worker.RequestAsync("configuration", new { }, lifetime.Token);
            return readback.ErrorCode == ErrorCode.Success && readback.Data is { ValueKind: JsonValueKind.Object } accepted ? accepted.GetRawText() : null;
        }
    }
}

public sealed partial class SceneDocument
{
    /// <summary>One undoable step of a filament list change (configuration, selection, baseline, geometry, filament map).</summary>
    internal void SetFilamentSlots(string json, PresetState presets, string baselineJson, SceneGeometry? geometry, ObjectFilamentMap? filaments, PaintMap? paint,
        long? amendRevision = null, PaintMap? effectivePaint = null)
    {
        ValidateConfiguration(json); ValidateConfiguration(baselineJson);
        var owned = geometry is null ? null : FreezeGeometry(geometry);
        lock (sync)
        {
            EnsureEditable();
            var next = current with { ConfigurationJson = json, Presets = presets, PresetBaselineJson = baselineJson, Geometry = owned, ObjectFilaments = filaments, Paint = paint, EffectivePaint = effectivePaint };
            if (amendRevision is { } expected) Amend(expected, next); else Commit(next);
        }
    }

    // Nozzle-rule changes are preferences, not history: the re-selection replaces the current state in place; undo and redo stay as they are.
    private void Amend(long expectedRevision, Contents next)
    {
        if (expectedRevision != revision) throw new InvalidOperationException("A nozzle-rule amend must target the current revision.");
        current = next with { ContentKey = Guid.NewGuid(), NativeRestorePoint = Guid.Empty }; revision = checked(revision + 1);
    }

    /// <summary>The current state before a nozzle-rule change (opaque).</summary>
    internal sealed class RulePoint { internal RulePoint(object state, long revision) { State = state; Revision = revision; } internal object State { get; } internal long Revision { get; } }
    internal RulePoint CaptureRulePoint() { lock (sync) return new(current, revision); }
    /// <summary>Puts <paramref name="point"/> back in place when nothing but that rule change happened since (<paramref
    /// name="expectedRevision"/>).</summary>
    internal bool RestoreRulePoint(RulePoint point, long expectedRevision)
    {
        lock (sync)
        {
            if (revision != expectedRevision || point.State is not Contents state) return false;
            current = state; revision = checked(revision + 1);
            return true;
        }
    }
}
