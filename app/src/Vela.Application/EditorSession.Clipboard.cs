using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

public sealed partial class EditorSession
{
    private readonly SemaphoreSlim clipboardGate = new(1, 1);
    private readonly AppClipboard ownClipboard = new();
    private AppClipboard? sharedClipboard;
    /// <summary>The clipboard copy and paste use: the desktop sets the application's one clipboard on every tab's session.</summary>
    public AppClipboard Clipboard { get => Volatile.Read(ref sharedClipboard) ?? ownClipboard; set => Volatile.Write(ref sharedClipboard, value); }
    public bool CanPaste => Clipboard.HasContent;
    public bool ClipboardHoldsParts => Clipboard.HoldsParts;
    private volatile bool lastClipboardParts;
    /// <summary>This session's last copy or paste moved parts (Volume mode), not objects: the entry it used, whatever another tab copied
    /// since.</summary>
    public bool LastClipboardOperationParts => lastClipboardParts;

    internal const string PasteNeedsOneInstance = "Select one object or instance to paste the parts into.";
    internal const string PasteNeedsObjects = "Select objects (not parts) to paste objects.";

    // As 2.4.1 Selection::copy_to_clipboard / paste_from_clipboard. The clipboard owns an immutable snapshot of the scene: model mode
    // "append-model snapshotOnly", a complete project "project-save" into the session's own assets (the project, its revision and saved
    // state stay unchanged). Later edits and undo cannot change what was copied.
    public async Task<KernelResult> CopySelectionAsync(CancellationToken ct = default)
    {
        var copied = await CopyToClipboardAsync(ct);
        if (copied.Value is { } entry) { lastClipboardParts = entry.CopiedParts is not null; Clipboard.Release(entry); }
        return new(copied.ErrorCode, copied.Message);
    }

    /// <summary>The copy; on success the new clipboard entry with a lease the caller releases. <paramref name="into"/>: a private
    /// clipboard instead of the application's (fill bed); <paramref name="only"/>: these instances instead of the selection's.</summary>
    private async Task<KernelResult<AppClipboard.Entry>> CopyToClipboardAsync(CancellationToken ct, AppClipboard? into = null, PlateMember[]? only = null)
    {
        var clipboard = into ?? Clipboard;
        TaskCompletionSource operation;
        lock (disposeGate)
        {
            if (disposal is not null || lifetime.IsCancellationRequested) return new(ErrorCode.WorkerExited, null);
            operation = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ownedOperations.Add(operation);
        }
        var clipboardEntered = false;
        var sceneEntered = false;
        string? owned = null;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
            await clipboardGate.WaitAsync(linked.Token); clipboardEntered = true;
            await sceneGate.WaitAsync(linked.Token); sceneEntered = true;
            if (IsSlicing) return new(ErrorCode.Busy, null);
            var snapshot = Document.Snapshot();
            var selected = Selection;
            if (selected.IsEmpty || snapshot.Geometry is null || snapshot.KernelInputPath is null && snapshot.ProjectAuthority is null)
                return new(ErrorCode.InvalidArgument, null, "No instances selected.");
            var summary = SummaryOf(snapshot);
            var objects = summary.GetProperty("objects");
            PlateMember[] members;
            AppClipboard.Parts? parts = null;
            if (only is not null)
            {
                if (only.Length == 0 || only.Any(m => m.ObjectIndex < 0 || m.ObjectIndex >= objects.GetArrayLength()
                    || m.InstanceIndex < 0 || m.InstanceIndex >= objects[m.ObjectIndex].GetProperty("instances").GetArrayLength()))
                    return new(ErrorCode.InvalidArgument, null, "No instances selected.");
                members = only;
            }
            else if (selected.Mode == SelectionMode.Volume)
            {
                // As copy_to_clipboard in Volume mode: the parts of the first selected instance of each object; paste reads only the first object.
                var objectIndex = selected.Items.Min(i => i.ObjectIndex);
                var items = selected.Items.Where(i => i.ObjectIndex == objectIndex && i.VolumeIndex >= 0).ToArray();
                if (items.Length == 0) return new(ErrorCode.InvalidArgument, null, "No parts selected.");
                var instance = Math.Max(0, items.Min(i => i.InstanceIndex));
                var volumes = items.Where(i => Math.Max(0, i.InstanceIndex) == instance).Select(i => i.VolumeIndex).Distinct().Order().ToArray();
                if (objectIndex < 0 || objectIndex >= objects.GetArrayLength() || volumes.Any(v => v >= objects[objectIndex].GetProperty("volumes").GetArrayLength())
                    || instance >= objects[objectIndex].GetProperty("instances").GetArrayLength())
                    return new(ErrorCode.InvalidArgument, null, "No parts selected.");
                parts = new(objectIndex, instance, volumes, SceneSelection.ObjectIdOf(summary, objectIndex), Document.SceneLineage);
                members = [new PlateMember(objectIndex, instance)];
            }
            else
            {
                members = selected.Items.SelectMany(item => item.InstanceIndex >= 0
                    ? new[] { new PlateMember(item.ObjectIndex, item.InstanceIndex) }
                    : Enumerable.Range(0, objects[item.ObjectIndex].GetProperty("instances").GetArrayLength())
                        .Select(i => new PlateMember(item.ObjectIndex, i))).Distinct().ToArray();
            }
            var tStage = System.Diagnostics.Stopwatch.GetTimestamp();
            owned = assets.ReserveInput("clipboard.3mf");
            WorkerResponse response;
            if (snapshot.ProjectAuthority is { } authority)
            {
                if (authority.PublishedSceneRevision != snapshot.Revision) return new(ErrorCode.Cancelled, null, "Native authority is not current.");
                response = await worker.RequestAsync(ProjectSaveProtocol.ProjectSave,
                    new ProjectSaveInput(SessionId, authority.AuthorityId, authority.NativeRevision, owned, Overwrite: true, ColourSource: snapshot.ColourSource), linked.Token);
            }
            else
            {
                var synced = await ResyncNativeModelAsync(linked.Token);
                if (!synced.IsSuccess) return new(synced.ErrorCode, null, synced.Message);
                response = await worker.RequestNativeAsync("append-model", new
                {
                    path = snapshot.KernelInputPath, ownedPath = owned, snapshotOnly = true
                }, Guid.NewGuid(), linked.Token);
            }
            if (response.ErrorCode != ErrorCode.Success) return new(response.ErrorCode, null, response.Message);
            if (!File.Exists(owned)) return new(ErrorCode.IoError, null, "The clipboard snapshot was not written.");
            tStage = EditMark(tStage, "copy: clipboard snapshot (" + (new FileInfo(owned).Length >> 20) + " MB)");
            assets.CompleteOutput(owned);
            // The application's clipboard keeps its own copy; this session's file is released below. A model-mode snapshot holds geometry only:
            // the copying tab's filaments go with the entry.
            AppendFilamentTable? filaments = null;
            if (snapshot.ProjectAuthority is null)
                try { filaments = AppendFilamentTable.Of(snapshot.ConfigurationJson); } catch (JsonException) { }
            var entry = await clipboard.SetAsync(owned, members, parts, linked.Token, filaments);
            EditMark(tStage, "copy: clipboard keeps its copy");
            return new(ErrorCode.Success, entry);
        }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, null); }
        catch (ObjectDisposedException ex) { return new(ErrorCode.WorkerExited, null, ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, null, ex.Message); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException) { return new(ErrorCode.ProtocolMismatch, null, ex.Message); }
        finally
        {
            if (owned is not null) try { assets.ReleaseLease(owned); } catch (IOException) { }
            if (sceneEntered) sceneGate.Release();
            if (clipboardEntered) clipboardGate.Release();
            lock (disposeGate) ownedOperations.Remove(operation);
            operation.TrySetResult();
        }
    }

    /// <summary>Paste as Plater::paste_from_clipboard: copied parts go into the object of the one selected instance, copied objects need
    /// an object (Instance mode) selection or none; otherwise nothing is pasted and the reason is returned. One undo step.</summary>
    public async Task<KernelResult> PasteSelectionAsync(CancellationToken ct = default)
    {
        var clipboard = Clipboard;
        // The entry is held for the whole paste: a copy in another tab meanwhile cannot delete its file.
        if (clipboard.Acquire() is not { } entry) return new(ErrorCode.InvalidArgument, "Clipboard has no instances.");
        lastClipboardParts = entry.CopiedParts is not null;
        try { return await PasteSelectionAsync(entry, null, ct); }
        finally { clipboard.Release(entry); }
    }

    /// <param name="copied">The clipboard entry to paste (leased by the caller).</param>
    /// <param name="partsTarget">Copied parts go into this object and instance instead of the selection's (a clone keeps its start
    /// target: each paste selects the new parts).</param>
    /// <param name="placeCopies">Members repeated in <paramref name="copied"/> are each placed into free space (a clone's batch); otherwise only
    /// the first copy is placed and the caller moves the rest (fill bed).</param>
    /// <param name="nearestCell">Model mode: each copy goes to the nearest empty cell from its source, as 2.4.1's paste (a clone that is
    /// not arranged afterwards).</param>
    private async Task<KernelResult> PasteSelectionAsync(AppClipboard.Entry copied, (int Object, int Instance)? partsTarget, CancellationToken ct, bool placeCopies = false,
        bool nearestCell = false)
    {
        TaskCompletionSource operation;
        lock (disposeGate)
        {
            if (disposal is not null || lifetime.IsCancellationRequested) return new(ErrorCode.WorkerExited);
            operation = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ownedOperations.Add(operation);
        }
        var entered = false;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
            await clipboardGate.WaitAsync(linked.Token); entered = true;
            if (copied.CopiedParts is { } parts)
            {
                if ((partsTarget ?? PasteTarget()) is not { } target) return new(ErrorCode.InvalidArgument, PasteNeedsOneInstance);
                if (!VolumeEditServed) return new(ErrorCode.Unsupported, "This engine does not support this tool yet.");
                // Same object only within the scene it was copied from: another loaded scene numbers its objects anew. The lineage travels with the
                // undo history and is kept by saves.
                var sameObject = parts.ObjectId is { } source && parts.SceneLineage == Document.SceneLineage
                    && SceneSelection.ObjectIdOf(SummaryOf(Document.Snapshot()), target.Object) == source;
                return await AddVolumesAsync(target.Object, target.Instance, VolumeType.Part, new
                {
                    kind = "clipboard", path = copied.Path, @object = parts.ObjectIndex, instance = parts.InstanceIndex, volumes = parts.Volumes, sameObject,
                }, linked.Token);
            }
            if (Selection is { IsEmpty: false, Mode: SelectionMode.Volume }) return new(ErrorCode.InvalidArgument, PasteNeedsObjects);
            return Document.Snapshot().ProjectAuthority is not null
                ? await AppendProjectModelAsync(copied.Path, linked.Token, copied.Members, copied.Filaments)
                : await AppendModelCoreAsync(copied.Path, linked.Token, copied.Members, copied.Filaments, placeCopies, nearestCell);
        }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled); }
        finally
        {
            if (entered) clipboardGate.Release();
            lock (disposeGate) ownedOperations.Remove(operation);
            operation.TrySetResult();
        }
    }

    /// <summary>Every selected item is of one object and one instance (an object row counts when the object has one instance). That
    /// object and instance, or null.</summary>
    private (int Object, int Instance)? PasteTarget()
    {
        var selected = Selection;
        if (selected.IsEmpty) return null;
        var objectIndex = selected.Items[0].ObjectIndex;
        if (selected.Items.Any(i => i.ObjectIndex != objectIndex)) return null;
        var instances = InstanceIds(SummaryOf(Document.Snapshot()), objectIndex).Length;
        if (instances == 0) return null;
        var chosen = selected.Items.Select(i => i.InstanceIndex >= 0 ? i.InstanceIndex : instances == 1 ? 0 : -1).Distinct().ToArray();
        return chosen.Length == 1 && chosen[0] >= 0 && chosen[0] < instances ? (objectIndex, chosen[0]) : null;
    }
}
