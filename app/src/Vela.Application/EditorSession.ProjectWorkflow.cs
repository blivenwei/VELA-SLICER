using System.Collections.Immutable;
using System.Text.Json;
using Vela.Contracts;

namespace Vela.Application;

public sealed partial class EditorSession
{
    /// <param name="members">A paste: only these instances of the clipboard snapshot <paramref name="path"/> are added; null for a
    /// model file.</param>
    /// <param name="clipboardFilaments">A paste of a model-mode copy: the copying tab's filaments.</param>
    private async Task<KernelResult> AppendProjectModelAsync(string path, CancellationToken ct, PlateMember[]? members = null, AppendFilamentTable? clipboardFilaments = null)
    {
        var start = Document.Snapshot();
        if (start.ProjectAuthority is not { } initial) return new(ErrorCode.Cancelled, "Project changed before append.");
        var plateId = initial.ActivePlateId;
        var target = ReadPlates(start).FirstOrDefault(p => p.EntityId == plateId);
        if (target is null) return new(ErrorCode.InvalidArgument, "Unknown target plate.");
        if (target.Locked) return new(ErrorCode.InvalidArgument, PlateObjectsLocked);
        var request = new ProjectOpenRequest(SessionId, Guid.NewGuid(), start.Revision, path, ProjectOpenIntent.ImportGeometry);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        PreparedProjectInput? prepared = null;
        string? clipboardInput = null;
        try
        {
            string input;
            if (members is not null)
            {
                // The clipboard is already an owned engine snapshot, not an external file.
                clipboardInput = await assets.CopyAsync(path, linked.Token);
                input = clipboardInput;
            }
            else
            {
                var preparation = await opener.PrepareAsync(request, linked.Token);
                if (!preparation.IsSuccess || preparation.Value is null) return new(preparation.ErrorCode, preparation.Message);
                // The copy and its asset lease outlive accepted native work and all readback/rollback processing.
                prepared = preparation.Value;
                input = prepared.OwnedPath;
            }
            var pasted = members?.Select(m => new ProjectAppendMember(m.ObjectIndex, m.InstanceIndex)).ToArray();
            // Source filaments above the target plate's are mapped by colour before the restore point; a cancel adds nothing.
            int[]? filamentMap = null;
            if (EngineServes(ProjectWorkflowProtocol.FilamentUsageCommand)
                && (members is not null || string.Equals(Path.GetExtension(input), ".3mf", StringComparison.OrdinalIgnoreCase))
                && await ReadPlateFilamentsAsync(initial, plateId, linked.Token) is { } plateFilaments)
            {
                var colourMap = await AskAppendColourMapAsync(input, members is null ? path : null, members, clipboardFilaments, plateFilaments, linked.Token);
                if (colourMap.Stop is { } stopped) return stopped;
                filamentMap = colourMap.Map;
            }
            var oldIds = initial.Summary.GetProperty("objects").EnumerateArray().Select(o => o.GetProperty("id").GetUInt64()).ToHashSet();
            var result = await ChangeWithRestorePointsAsync((scene, authority) =>
            {
                if (scene.Revision != start.Revision || authority.AuthorityId != initial.AuthorityId)
                    return (null, null, new(ErrorCode.Cancelled, "Scene changed before append."));
                var plate = ReadPlates(scene).FirstOrDefault(p => p.EntityId == plateId);
                if (plate is null) return (null, null, new(ErrorCode.InvalidArgument, "Unknown target plate."));
                if (plate.Locked) return (null, null, new(ErrorCode.InvalidArgument, PlateObjectsLocked));
                return (ProjectWorkflowProtocol.AppendCommand, new ProjectAppendInput(SessionId, authority.AuthorityId, authority.NativeRevision,
                    scene.Revision, checked(scene.Revision + 1), input, plateId, members is null ? SourceFileFor(path) : null) { Members = pasted, FilamentMap = filamentMap }, null);
            }, rebaseline: false, linked.Token, reprojectGeometry: true, requestId: request.RequestId,
                onPublished: (response, authority) =>
                {
                    var report = response.Data!.Value.GetProperty("workflowReport");
                    PublishImportReport(request, ReportField(report, "importReport"), ReportField(report, "sceneValidation"), ct.IsCancellationRequested);
                    SelectObjects(authority.Summary.GetProperty("objects").EnumerateArray().Select((obj, index) => (obj, index))
                        .Where(x => !oldIds.Contains(x.obj.GetProperty("id").GetUInt64())).Select(x => x.index));
                });
            return result.IsSuccess && ct.IsCancellationRequested
                ? new(ErrorCode.Success, "Cancellation arrived after the model was added; it was kept.") : result;
        }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, ex.Message); }
        finally
        {
            prepared?.Dispose();
            if (clipboardInput is not null) assets.ReleaseLease(clipboardInput);
        }
    }

    private async Task<KernelResult<ArrangeOutcome>> ArrangeProjectAsync(ArrangeOptions options, CancellationToken ct)
    {
        var start = Document.Snapshot();
        if (start.ProjectAuthority is not { } initial) return new(ErrorCode.Cancelled, null, "Project changed before arrange.");
        var plates = ReadPlates(start);
        var target = options.Scope == ArrangeScope.Plate ? (options.Plate >= 0 ? options.Plate : ActiveIndex(start)) : -1;
        if (target >= plates.Count) return new(ErrorCode.InvalidArgument, null, "Unknown target plate.");
        var plateId = target >= 0 ? (ulong?)plates[target].EntityId : null;
        if (target >= 0 && plates[target].Locked) return new(ErrorCode.InvalidArgument, null, PlateObjectsLocked);
        var selected = Selection;
        var requestId = Guid.NewGuid();
        ArrangeOutcome? outcome = null;
        double last = -1;
        var progressGate = new object();
        void Report(double value)
        {
            lock (progressGate)
            {
                value = Math.Clamp(value, 0, 100);
                if (value <= last) return;
                last = value; ArrangeProgress?.Invoke(value);
            }
        }
        void Progress(WorkerResponse frame)
        {
            if (frame.RequestId != requestId || frame.Message != "arrange" || frame.Data is not { ValueKind: JsonValueKind.Object } data
                || !data.TryGetProperty("percent", out var value) || value.ValueKind != JsonValueKind.Number
                || !value.TryGetDouble(out var percent) || !double.IsFinite(percent)) return;
            Report(Math.Clamp(percent, 0, 100) * .9);
        }
        worker.Progress += Progress;
        try
        {
            Report(0);
            var changed = await ChangeWithRestorePointsAsync((scene, authority) =>
            {
                if (scene.Revision != start.Revision || authority.AuthorityId != initial.AuthorityId)
                    return (null, null, new(ErrorCode.Cancelled, "Scene changed before arrange."));
                if (plateId is { } id)
                {
                    var plate = ReadPlates(scene).FirstOrDefault(p => p.EntityId == id);
                    if (plate is null) return (null, null, new(ErrorCode.InvalidArgument, "Unknown target plate."));
                    if (plate.Locked) return (null, null, new(ErrorCode.InvalidArgument, PlateObjectsLocked));
                }
                return (ProjectWorkflowProtocol.ArrangeCommand, new ProjectArrangeInput(SessionId, authority.AuthorityId, authority.NativeRevision,
                    scene.Revision, checked(scene.Revision + 1), ArrangeProtocol.ScopeName(options.Scope), plateId, options.Spacing,
                    options.Rotation, options.MultiMaterials, options.AlignToYAxis, options.CreatePlates), null);
            }, rebaseline: false, ct, reprojectGeometry: true, requestId: requestId,
                onPublished: (response, authority) =>
                {
                    outcome = ReadArrangeOutcome(response.Data!.Value.GetProperty("workflowReport"));
                    RestoreProjectSelection(selected, initial.Summary, authority.Summary);
                    Report(95);
                });
            if (!changed.IsSuccess) return new(changed.ErrorCode, null, changed.Message);
            Report(100);
            return new(ErrorCode.Success, outcome, changed.Message);
        }
        finally { worker.Progress -= Progress; }
    }

    private static JsonElement? ReportField(JsonElement report, string name) =>
        report.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.Object ? field.Clone() : null;

    private void RestoreProjectSelection(SceneSelection selected, JsonElement before, JsonElement after)
    {
        var oldObjects = before.GetProperty("objects");
        var objects = after.GetProperty("objects").EnumerateArray().ToArray();
        var items = new List<SelectionItem>();
        foreach (var item in selected.Items)
        {
            if (item.ObjectIndex < 0 || item.ObjectIndex >= oldObjects.GetArrayLength()) continue;
            var old = oldObjects[item.ObjectIndex];
            var id = old.GetProperty("id").GetUInt64();
            var index = Array.FindIndex(objects, obj => obj.GetProperty("id").GetUInt64() == id);
            if (index < 0) continue;
            int Find(string key, int oldIndex)
            {
                if (oldIndex < 0) return oldIndex;
                var previous = old.GetProperty(key);
                if (oldIndex >= previous.GetArrayLength()) return -2;
                var entity = previous[oldIndex].GetProperty("id").GetUInt64();
                return Array.FindIndex(objects[index].GetProperty(key).EnumerateArray().ToArray(), row => row.GetProperty("id").GetUInt64() == entity);
            }
            var instance = Find("instances", item.InstanceIndex);
            var volume = Find("volumes", item.VolumeIndex);
            if (instance < 0 && item.InstanceIndex >= 0 || volume < 0 && item.VolumeIndex >= 0) continue;
            items.Add(item with { ObjectIndex = index, InstanceIndex = instance, VolumeIndex = volume, ObjectId = id });
        }
        SetSelection(new(selected.Mode, items.ToImmutableArray()));
    }
}

/// <summary>Temporary collision guard until SliceCore's own nester replaces project arrange: native arrange leaves an unplaceable
/// instance at its old position without treating it as an obstacle, so a partial result can overlap. A committed arrange with any
/// item not "placed" is rolled back to the restore point taken before it.</summary>
internal sealed class ProjectArrangeIncompleteException(int notPlaced) : IOException(
    $"{notPlaced} object(s) could not be arranged, so the arrangement was undone to avoid overlapping objects. "
    + "Remove some objects or allow new plates, then arrange again.");
