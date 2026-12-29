using Vela.Contracts;
namespace Vela.Application;

// Clone: the selection goes to the clipboard once, the clipboard is pasted <copies> times on the current plate and, when asked, the
// plate is arranged afterwards. One undo step; a failure or a cancel puts the scene back as it was. Without the arrange each copy goes to
// the nearest empty cell from its source as 2.4.1's paste (Selection.cpp 3130-3185; a cell counts as empty only outside every instance,
// D-PERF-010 phase 6 I2b); a complete project still places each copy as its paste does. A complete project first makes sure the
// state before the clone has a restore point and protects it while the clone runs, so the many pastes cannot evict it; a failure or a
// cancel that made a step folds the steps into one and undoes it through that restore point.
public sealed partial class EditorSession
{
    public const int MaximumCloneCopies = 1000;

    /// <summary>The value is what the arrange did (null without one): copies it found no place for are beside the plates.</summary>
    public async Task<KernelResult<ArrangeOutcome>> CloneSelectionAsync(int copies, ArrangeOptions? arrange = null, Action<int>? pasted = null, CancellationToken ct = default)
    {
        if (copies is < 1 or > MaximumCloneCopies) return new(ErrorCode.InvalidArgument, null, "Number of copies must be 1 to " + MaximumCloneCopies + ".");
        if (arrange is { Scope: not ArrangeScope.Plate }) return new(ErrorCode.InvalidArgument, null, "Clone arranges the current plate only.");
        if (ct.IsCancellationRequested) return new(ErrorCode.Cancelled, null);
        // The clone pastes the entry it copied, all N times, even when another tab copies meanwhile; it still becomes the application's
        // clipboard (as upstream Selection::clone).
        var clipboard = Clipboard;
        var copied = await CopyToClipboardAsync(ct);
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
            try { return await CloneStepsAsync(entry, copies, arrange, pasted, project, ct); }
            finally { protectedRestorePoint = Guid.Empty; }
        }
        finally { clipboard.Release(entry); }
    }

    private async Task<KernelResult<ArrangeOutcome>> CloneStepsAsync(AppClipboard.Entry entry, int copies, ArrangeOptions? arrange, Action<int>? pasted, bool project, CancellationToken ct)
    {
        var mark = Document.MarkHistory();
        var result = new KernelResult(ErrorCode.Success);
        ArrangeOutcome? outcome = null;
        var objectsBefore = SceneObjectCount();
        // Copied parts: every paste goes into the instance selected when the clone started; decided by the clone's own entry, not the shared
        // clipboard.
        var partsTarget = entry.CopiedParts is not null ? PasteTarget() : null;
        try
        {
            // Model mode pastes copied objects in batches: one engine append adds several copies (the clipboard's members repeated, each copy
            // placed in the nearest empty cell in paste order: nearestCell). 2.4.1 pastes N times in memory, sharing the meshes (Selection::clone, Selection.cpp 501-511); here every paste reads the
            // clipboard file and writes the whole scene, so N pastes cost N times the scene. Copied parts, complete projects and objects with
            // decals (repeated instances cannot carry decals) still paste one copy at a time.
            var batch = ClonePasteBatch(entry, project);
            for (var done = 0; done < copies && result.IsSuccess;)
            {
                if (ct.IsCancellationRequested) { result = new(ErrorCode.Cancelled); break; }
                var count = Math.Min(batch, copies - done);
                var copiesEntry = count == 1 ? entry : new AppClipboard.Entry(entry.Path, [.. Enumerable.Range(0, count).SelectMany(_ => entry.Members)], null, entry.Filaments);
                // With arrange ticked the plate is arranged right after: placing each copy first only to arrange them again costs most of the
                // paste. The copies stack on the first one and the arrange moves them; where they fit, they end where placed copies end.
                result = await PasteSelectionAsync(copiesEntry, partsTarget, ct, nearestCell: arrange is null);
                if (result.IsSuccess) { done += count; pasted?.Invoke(done); }
            }
            if (result.IsSuccess && ct.IsCancellationRequested) result = new(ErrorCode.Cancelled);
            if (result.IsSuccess && arrange is not null)
            {
                // The copies are after the objects that were there. On a full plate they were pasted beside it, where the arrange would leave them.
                var arranged = await ArrangeAsync(project ? arrange : arrange with { Include = [.. Enumerable.Range(objectsBefore, SceneObjectCount() - objectsBefore)] }, ct);
                outcome = arranged.Value;
                result = arranged.IsSuccess ? new(ErrorCode.Success) : new(arranged.ErrorCode, arranged.Message);
            }
        }
        catch (OperationCanceledException) { result = new(ErrorCode.Cancelled); }
        result = await EndStepsAsync(mark, result, project, "Scene changed while cloning.");
        return new(result.ErrorCode, result.IsSuccess ? outcome : null, result.Message);
    }

    private int SceneObjectCount() =>
        Document.Snapshot().Geometry?.Json is { ValueKind: System.Text.Json.JsonValueKind.Object } scene && scene.TryGetProperty("objects", out var objects) ? objects.GetArrayLength() : 0;

    /// <summary>Copies one paste of a clone adds: 1 for copied parts, complete projects and objects with decals, else as many as keep one
    /// append within <see cref="FillBedPasteBatch"/> instances.</summary>
    private int ClonePasteBatch(AppClipboard.Entry entry, bool project)
    {
        if (project || entry.CopiedParts is not null || entry.Members.Length == 0) return 1;
        var decals = DecalScene;
        if (entry.Members.Select(m => m.ObjectIndex).Distinct().Any(o => decals.Object(o) is { Decals.Count: > 0 })) return 1;
        return Math.Max(1, FillBedPasteBatch / entry.Members.Length);
    }

    /// <summary>The end of a command made of several steps (clone, fill bed): on success the steps since <paramref name="mark"/> become
    /// one undo step; on a failure or a cancel the scene goes back to the mark (a complete project through the protected restore point).</summary>
    private async Task<KernelResult> EndStepsAsync(SceneDocument.HistoryMark mark, KernelResult result, bool project, string changedMessage)
    {
        if (result.IsSuccess)
        {
            if (!Document.FoldHistorySince(mark)) return new(ErrorCode.Cancelled, changedMessage);
            return new(ErrorCode.Success);
        }
        if (project)
        {
            // Nothing was committed: nothing to undo. Otherwise one step, undone through the protected restore point.
            if (!Document.HasStepsSince(mark)) return result;
            if (!Document.FoldHistorySince(mark)) return result;
            var undone = await ExecuteHistoryAsync(SceneHistoryCommand.Undo, Document.Revision, CancellationToken.None);
            return undone.IsSuccess ? result : new(undone.ErrorCode, undone.Message);
        }
        // Undo what was pasted: the Document goes back to the marked state; native follows on the next operation (ResyncNativeModelAsync).
        try
        {
            await sceneGate.WaitAsync(CancellationToken.None);
            try { if (Document.RevertTo(mark)) Volatile.Write(ref nativeModelDiverged, true); }
            finally { sceneGate.Release(); }
        }
        catch (ObjectDisposedException) { return new(ErrorCode.WorkerExited); }
        return result;
    }
}