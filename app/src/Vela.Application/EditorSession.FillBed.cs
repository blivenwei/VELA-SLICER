using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

/// <summary>Result of <see cref="EditorSession.FillBedAsync"/>: copies added, instances moved, the engine's path ("grid", "nest" or
/// "none"), the plate.</summary>
public sealed record FillBedOutcome(int Copies, int Moved, string Path, int Plate);

// Fill bed with copies: the engine plans where the copies go (fill-bed-plan); the copies are added as a clone adds them (copy once into
// a private clipboard, paste N times), then moved to the planned places as one gesture. One undo step; a failure or cancel restores the scene.
public sealed partial class EditorSession
{
    internal const int FillBedPasteBatch = 100;

    /// <summary>Progress of a running fill, 0..100 (any thread).</summary>
    public event Action<double>? FillBedProgress;

    public bool FillBedServed => SliceCore is { } core && core.Serves(FillBedProtocol.Command);

    /// <summary>The template of a fill: one object selected (objects or instances, not parts), not a cut object, every instance printable,
    /// not on a locked plate. The selected instance, or 0 when several or the whole object are selected. Null otherwise.</summary>
    public (int Object, int Instance)? FillBedTemplate()
    {
        var selected = Selection;
        var snapshot = Document.Snapshot();
        if (selected.IsEmpty || selected.Mode == SelectionMode.Volume || snapshot.Geometry is null) return null;
        var objectIndex = selected.Items[0].ObjectIndex;
        if (selected.Items.Any(i => i.ObjectIndex != objectIndex || i.VolumeIndex >= 0)) return null;
        var summary = SummaryOf(snapshot);
        var instances = InstanceIds(summary, objectIndex).Length;
        if (instances == 0 || SelectionHasCutObject(summary, selected)) return null;
        for (var i = 0; i < instances; i++)
            if (!InstancePrintable(summary, objectIndex, i)) return null;
        var chosen = selected.Items.Select(i => i.InstanceIndex).Distinct().ToArray();
        var instance = chosen is [var only] && only >= 0 && only < instances ? only : 0;
        if (IsPlateObjectLocked(snapshot, objectIndex, instance)) return null;
        return (objectIndex, instance);
    }

    /// <summary>The plate holding the template instance, else the active plate.</summary>
    public int FillBedPlate((int Object, int Instance) template)
    {
        var plates = Plates;
        for (var k = 0; k < plates.Count; k++)
            if (plates[k].Members.Any(m => m.ObjectIndex == template.Object && m.InstanceIndex == template.Instance)) return k;
        return ActivePlateIndex;
    }

    /// <summary>Fills the template's plate with copies of the selected object. One undo step; Cancelled puts the scene back.</summary>
    public async Task<KernelResult<FillBedOutcome>> FillBedAsync(ArrangeOptions settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!ArrangeProtocol.ValidSpacing(settings.Spacing)) return new(ErrorCode.InvalidArgument, null, "Spacing must be 0 to " + ArrangeProtocol.MaximumSpacing + " mm.");
        if (!FillBedServed) return new(ErrorCode.Unsupported, null, "This engine does not support this tool yet.");
        if (ct.IsCancellationRequested) return new(ErrorCode.Cancelled, null);
        var flushed = await FlushTransformsAsync(ct);
        if (!flushed.IsSuccess) return new(flushed.ErrorCode, null, flushed.Message);
        if (FillBedTemplate() is not { } template) return new(ErrorCode.InvalidArgument, null, "Select one object to fill the bed with.");
        var plate = FillBedPlate(template);
        double last = -1;
        var progressGate = new object();
        void Report(double value)
        {
            lock (progressGate)
            {
                value = Math.Clamp(value, 0, 100);
                if (value <= last) return;
                last = value;
                FillBedProgress?.Invoke(value);
            }
        }
        Report(0);

        // The pastes go to the active plate.
        if (plate != ActivePlateIndex)
        {
            var selectedPlate = await SelectPlateAsync(plate, ct);
            if (!selectedPlate.IsSuccess) return new(selectedPlate.ErrorCode, null, selectedPlate.Message);
        }

        var planned = await PlanFillBedAsync(template, plate, settings, percent => Report(percent * .1), ct);
        if (planned.Value is not { } plan) return new(planned.ErrorCode, null, planned.Message);
        Report(10);
        if (plan.Copies.Count == 0 && plan.Moved.Count == 0)
        {
            Report(100);
            return new(ErrorCode.Success, new FillBedOutcome(0, 0, plan.Path, plate));
        }

        using var clipboard = new AppClipboard();
        var copied = await CopyToClipboardAsync(ct, clipboard, [new PlateMember(template.Object, template.Instance)]);
        if (copied.Value is not { } entry) return new(copied.ErrorCode, null, copied.Message);
        try
        {
            var project = Document.Snapshot().ProjectAuthority is not null;
            if (project)
            {
                var ensured = await EnsureProjectRestorePointAsync(ct);
                if (!ensured.IsSuccess) return new(ensured.ErrorCode, null, ensured.Message);
                protectedRestorePoint = ensured.Value;
            }
            try
            {
                var result = await FillBedStepsAsync(entry, template, plan, project, done => Report(10 + (85.0 * done / Math.Max(1, plan.Copies.Count))), ct);
                if (!result.IsSuccess) return new(result.ErrorCode, null, result.Message);
                Report(100);
                return new(ErrorCode.Success, new FillBedOutcome(plan.Copies.Count, plan.Moved.Count, plan.Path, plate));
            }
            finally { protectedRestorePoint = Guid.Empty; }
        }
        finally { clipboard.Release(entry); }
    }

    private sealed record FillBedPlanReply(string Path, int Requested, IReadOnlyList<double[]> Copies, IReadOnlyList<(int Object, int Instance, double[] Transform)> Moved);

    /// <summary>fill-bed-plan for the template on <paramref name="plate"/> (model mode: native holds the Document's model first).</summary>
    private async Task<KernelResult<FillBedPlanReply>> PlanFillBedAsync((int Object, int Instance) template, int plate, ArrangeOptions settings,
        Action<double> progress, CancellationToken ct)
    {
        TaskCompletionSource operation;
        lock (disposeGate)
        {
            if (disposal is not null || lifetime.IsCancellationRequested) return new(ErrorCode.WorkerExited, null);
            operation = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ownedOperations.Add(operation);
        }
        var entered = false;
        var requestId = Guid.NewGuid();
        void Progress(WorkerResponse frame)
        {
            if (frame.RequestId != requestId || frame.Message != FillBedProtocol.ProgressMessage || frame.Data is not { ValueKind: JsonValueKind.Object } data
                || !data.TryGetProperty("percent", out var value) || !value.TryGetDouble(out var percent) || !double.IsFinite(percent)) return;
            progress(Math.Clamp(percent, 0, 100));
        }
        worker.Progress += Progress;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
            await sceneGate.WaitAsync(linked.Token); entered = true;
            if (IsSlicing) return new(ErrorCode.Busy, null);
            var snapshot = Document.Snapshot();
            var payload = new Dictionary<string, object?>
            {
                ["object"] = template.Object, ["instance"] = template.Instance, ["plate"] = plate,
                ["spacing"] = settings.Spacing, ["rotation"] = settings.Rotation, ["alignToYAxis"] = settings.AlignToYAxis,
            };
            if (snapshot.ProjectAuthority is { } authority)
            {
                if (authority.PublishedSceneRevision != snapshot.Revision) return new(ErrorCode.Cancelled, null, "Native authority is not current.");
                payload["sessionId"] = SessionId;
                payload["authorityId"] = authority.AuthorityId;
                payload["expectedNativeRevision"] = authority.NativeRevision;
            }
            else
            {
                var resynced = await ResyncNativeModelAsync(linked.Token);
                if (!resynced.IsSuccess) return new(resynced.ErrorCode, null, resynced.Message);
            }
            var response = await worker.RequestNativeAsync(FillBedProtocol.Command, payload, requestId, linked.Token);
            if (response.ErrorCode != ErrorCode.Success) return new(response.ErrorCode, null, response.Message);
            if (response.Data is not { ValueKind: JsonValueKind.Object } data || !data.TryGetProperty("fillBed", out var fill))
                return new(ErrorCode.ProtocolMismatch, null, "Missing fill bed plan.");
            var copies = fill.GetProperty("copies").EnumerateArray().Select(c => Matrix16(c.GetProperty("transform"))).ToArray();
            var moved = fill.GetProperty("moved").EnumerateArray()
                .Select(m => (m.GetProperty("object").GetInt32(), m.GetProperty("instance").GetInt32(), Matrix16(m.GetProperty("transform")))).ToArray();
            Diagnostics.AppLog.Info("fill-bed", $"plan: plate={plate}, path={fill.GetProperty("path").GetString()}, requested={fill.GetProperty("requested").GetInt32()}, copies={copies.Length}, moved={moved.Length}");
            return new(ErrorCode.Success, new FillBedPlanReply(fill.GetProperty("path").GetString() ?? "", fill.GetProperty("requested").GetInt32(), copies, moved));
        }
        catch (OperationCanceledException) { return new(ct.IsCancellationRequested ? ErrorCode.Cancelled : ErrorCode.WorkerExited, null); }
        catch (ObjectDisposedException ex) { return new(ErrorCode.WorkerExited, null, ex.Message); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or InvalidDataException)
        { return new(ErrorCode.ProtocolMismatch, null, ex.Message); }
        finally
        {
            worker.Progress -= Progress;
            if (entered) sceneGate.Release();
            lock (disposeGate) ownedOperations.Remove(operation);
            operation.TrySetResult();
        }
    }

    private static double[] Matrix16(JsonElement array)
    {
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() != 16) throw new InvalidDataException("A transform has 16 numbers.");
        var m = array.EnumerateArray().Select(v => v.GetDouble()).ToArray();
        if (m.Any(v => !double.IsFinite(v))) throw new InvalidDataException("A transform has 16 finite numbers.");
        return m;
    }

    /// <summary>Pastes the template once per planned copy, then moves the copies to the plan as one gesture (one undo step).</summary>
    private async Task<KernelResult> FillBedStepsAsync(AppClipboard.Entry entry, (int Object, int Instance) template, FillBedPlanReply plan, bool project,
        Action<int> pasted, CancellationToken ct)
    {
        var mark = Document.MarkHistory();
        var result = new KernelResult(ErrorCode.Success);
        try
        {
            var before = ObjectCount(SummaryOf(Document.Snapshot()));
            // One paste adds a batch of copies; an object with decals is pasted one copy at a time (repeated instances cannot carry decals).
            var batch = DecalScene.Object(template.Object) is { Decals.Count: > 0 } ? 1 : FillBedPasteBatch;
            for (var done = 0; done < plan.Copies.Count && result.IsSuccess;)
            {
                if (ct.IsCancellationRequested) { result = new(ErrorCode.Cancelled); break; }
                var count = Math.Min(batch, plan.Copies.Count - done);
                var copies = count == 1 ? entry : new AppClipboard.Entry(entry.Path, [.. Enumerable.Repeat(entry.Members[0], count)], null, entry.Filaments);
                result = await PasteSelectionAsync(copies, null, ct);
                if (result.IsSuccess) { done += count; pasted(done); }
            }
            if (result.IsSuccess && ct.IsCancellationRequested) result = new(ErrorCode.Cancelled);
            if (result.IsSuccess)
            {
                var summary = SummaryOf(Document.Snapshot());
                if (ObjectCount(summary) != before + plan.Copies.Count)
                    result = new(ErrorCode.ProtocolMismatch, "The copies were not added as planned.");
                else
                {
                    var edits = new List<TransformEdit>();
                    for (var k = 0; k < plan.Copies.Count; k++) edits.Add(new TransformEdit(before + k, 0, -1, plan.Copies[k]));
                    foreach (var (o, i, t) in plan.Moved) edits.Add(new TransformEdit(o, i, -1, t));
                    result = ApplyLocalTransforms(edits, TransformDrop.None);
                    Diagnostics.AppLog.Info("fill-bed", "placed " + edits.Count + " instances: " + result.ErrorCode);
                    // The engine takes the new places before the card goes (else a large project shows the copies where they were pasted).
                    if (result.IsSuccess) result = await FlushTransformsAsync(ct);
                    if (result.IsSuccess) SelectObjects([template.Object]);
                }
            }
        }
        catch (OperationCanceledException) { result = new(ErrorCode.Cancelled); }
        return await EndStepsAsync(mark, result, project, "Scene changed while filling the bed.");
    }
}
