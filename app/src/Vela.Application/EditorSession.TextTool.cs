using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

/// <summary>Every text part of one document revision (text-list); <see cref="Empty"/> before the first read.</summary>
public sealed record TextSceneState(long Revision, IReadOnlyList<TextPartView> Texts)
{
    public static TextSceneState Empty { get; } = new(-1, []);
    public TextPartView? Find(int objectIndex, int volumeIndex) => Texts.FirstOrDefault(t => t.Object == objectIndex && t.Volume == volumeIndex);
    /// <summary>The object's only text part when the object is a standalone text (one model part).</summary>
    public TextPartView? Standalone(int objectIndex) => Texts.FirstOrDefault(t => t.Object == objectIndex && t.Standalone);
}

// The text tool as Bambu Studio's (D-TXT-002): the engine generates the text parts and keeps Bambu's text_info; the app sends what the
// panel and the handle changed. A create or an update is one undo step, sent like volume-edit (EditorSession.Volumes.cs): model
// indices in model mode, entity ids in a complete project. text-list is read once per revision into TextScene so menus can tell
// synchronously whether a selection is a text part.
public sealed partial class EditorSession
{
    internal const string TextEditSourceName = "text-edit.3mf";
    internal const string TextModelSourceName = "text.3mf";
    public const string TextEngineMissing = "This engine does not provide the text tool.";

    private TextSceneState textScene = TextSceneState.Empty;
    /// <summary>The last text-list read (its revision tells whether it is current).</summary>
    public TextSceneState TextScene => Volatile.Read(ref textScene);

    public bool TextToolServed(bool project) => project
        ? SliceCoreServes(TextToolProtocol.ProjectEdit) && SliceCoreServes(TextToolProtocol.ProjectList)
        : SliceCoreServes(TextToolProtocol.Edit) && SliceCoreServes(TextToolProtocol.List);
    public bool TextModelServed => SliceCoreServes(TextToolProtocol.Model);

    /// <summary>The selected text part (one volume selected, or a whole standalone text object); null otherwise or when the cache is not
    /// of the current revision.</summary>
    public TextPartView? SelectedTextPart()
    {
        var scene = TextScene;
        if (scene.Revision != Document.Revision || Selection.Items is not [var item]) return null;
        return item.VolumeIndex >= 0 ? scene.Find(item.ObjectIndex, item.VolumeIndex) : scene.Standalone(item.ObjectIndex);
    }

    /// <summary>Reads every text part (after a revision, or when the tool opens). Model mode resyncs native first, as the decal list.</summary>
    public async Task<KernelResult<TextSceneState>> ReadTextsAsync(CancellationToken ct = default)
    {
        var snapshot = Document.Snapshot();
        if (snapshot.Geometry is null || !TextToolServed(snapshot.ProjectAuthority is not null))
        {
            var empty = TextSceneState.Empty with { Revision = snapshot.Revision };
            Volatile.Write(ref textScene, empty);
            return new(ErrorCode.Success, empty);
        }
        return await DecalOperation<TextSceneState>(async (scene, token) =>
        {
            if (scene.ProjectAuthority is null)
            {
                if (IsSlicing) return new(ErrorCode.Busy, null, PaintBusyMessage);
                var ready = await ResyncNativeModelAsync(token); if (!ready.IsSuccess) return new(ready.ErrorCode, null, ready.Message);
            }
            KernelResult<TextSceneState> read;
            try { read = await ListTextsAsync(scene, token); }
            catch (Exception ex) when (ex is not OperationCanceledException) { read = new(ErrorCode.ProtocolMismatch, null, ex.Message); }
            if (read.IsSuccess) Volatile.Write(ref textScene, read.Value!);
            return read;
        }, ct);
    }

    private async Task<KernelResult<TextSceneState>> ListTextsAsync(SceneSnapshot scene, CancellationToken ct)
    {
        if (scene.ProjectAuthority is { } authority)
        {
            var response = await worker.RequestAsync(TextToolProtocol.ProjectList, new { sessionId = SessionId, authorityId = authority.AuthorityId, expectedNativeRevision = authority.NativeRevision }, ct);
            if (response.ErrorCode != ErrorCode.Success) return new(response.ErrorCode, null, response.Message);
            if (response.Data is not { ValueKind: JsonValueKind.Object } bound || bound.GetProperty("authorityId").GetGuid() != authority.AuthorityId
                || bound.GetProperty("nativeRevision").GetUInt64() != authority.NativeRevision)
                return new(ErrorCode.ProtocolMismatch, null, "project-text-list does not match the project authority.");
            var ids = ObjectIds(authority.Summary);
            var texts = TextToolRead.List(bound).Select(t => ids.TryGetValue(t.ObjectId, out var index) ? t with { Object = index } : t).ToArray();
            return new(ErrorCode.Success, new(scene.Revision, texts));
        }
        var listed = await worker.RequestAsync(TextToolProtocol.List, new { }, ct);
        if (listed.ErrorCode != ErrorCode.Success) return new(listed.ErrorCode, null, listed.Message);
        return listed.Data is { ValueKind: JsonValueKind.Object } data
            ? new(ErrorCode.Success, new(scene.Revision, TextToolRead.List(data)))
            : new(ErrorCode.ProtocolMismatch, null, "text-list omitted its result.");
    }

    /// <summary>The font's metrics at <paramref name="size"/> mm; null when the engine cannot read it.</summary>
    public async Task<TextFontMetrics?> TextFontMetricsAsync(string fontPath, int fontIndex, double size, CancellationToken ct = default)
    {
        if (!SliceCoreServes(TextToolProtocol.FontInfo)) return null;
        try
        {
            var response = await worker.RequestAsync(TextToolProtocol.FontInfo, new { fontPath, fontIndex, size }, ct);
            return response.ErrorCode == ErrorCode.Success && response.Data is { } data ? TextToolRead.Metrics(data) : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ObjectDisposedException) { return null; }
    }

    /// <summary>A new text part on object <paramref name="objectIndex"/> placed at <paramref name="hit"/> (null: Bambu's placement in
    /// front of the object on the bed, not surrounding). The new part is selected; returns its volume index.</summary>
    public async Task<KernelResult<int>> CreateTextAsync(int objectIndex, int instanceIndex, TextParams text, TextHit? hit, CancellationToken ct = default)
    {
        if (!text.Valid) return new(ErrorCode.InvalidArgument, -1, "Invalid text dimensions or font.");
        var scene = Document.Snapshot();
        if (scene.Geometry is null) return new(ErrorCode.InvalidArgument, -1, "No model loaded.");
        var summary = SummaryOf(scene);
        if (objectIndex < 0 || objectIndex >= ObjectCount(summary) || instanceIndex < 0 || instanceIndex >= InstanceIds(summary, objectIndex).Length)
            return new(ErrorCode.InvalidArgument, -1, "Text target outside model");
        var before = VolumeIds(summary, objectIndex).ToHashSet();
        var json = text.ToJson(); var place = hit?.ToJson();
        var result = await VolumeEditAsync(objectIndex,
            (index, _) => new { op = "create", @object = index, instance = instanceIndex, text = json, hit = place },
            (objectId, now) => new { op = "create", objectId, instanceId = InstanceIds(now, objectIndex)[instanceIndex], text = json, hit = place },
            ct, TextToolProtocol.Edit, TextToolProtocol.ProjectEdit, TextEditSourceName);
        if (!result.IsSuccess) return new(result.ErrorCode, -1, result.Message);
        var ids = VolumeIds(SummaryOf(Document.Snapshot()), objectIndex);
        var made = ids.Where(id => !before.Contains(id)).ToArray();
        SelectVolumes(objectIndex, instanceIndex, made);
        return new(ErrorCode.Success, made.Length == 1 ? Array.IndexOf(ids, made[0]) : -1);
    }

    /// <summary>Regenerates text part <paramref name="volumeIndex"/> with <paramref name="text"/>; <paramref name="hit"/> moves it (the
    /// handle was dropped there). One undo step; what is selected stays selected: the part (its index may change when its type changes the
    /// sort), or anything the user has selected before or while it was generated.</summary>
    public Task<KernelResult<int>> UpdateTextAsync(int objectIndex, int instanceIndex, int volumeIndex, TextParams text, TextHit? hit, CancellationToken ct = default) =>
        TextOnVolumeAsync("update", objectIndex, instanceIndex, volumeIndex, text, hit, ct);

    /// <summary>Makes the single part of a freshly added text-model object a text part (op "attach"): the engine regenerates it from
    /// <paramref name="text"/> and stores its text_info.</summary>
    public Task<KernelResult<int>> AttachTextAsync(int objectIndex, TextParams text, CancellationToken ct = default) =>
        TextOnVolumeAsync("attach", objectIndex, 0, 0, text, null, ct);

    private async Task<KernelResult<int>> TextOnVolumeAsync(string op, int objectIndex, int instanceIndex, int volumeIndex, TextParams text, TextHit? hit, CancellationToken ct)
    {
        if (!text.Valid) return new(ErrorCode.InvalidArgument, volumeIndex, "Invalid text dimensions or font.");
        var scene = Document.Snapshot();
        if (scene.Geometry is null) return new(ErrorCode.InvalidArgument, volumeIndex, "No model loaded.");
        var summary = SummaryOf(scene);
        var ids = VolumeIds(summary, objectIndex);
        if (volumeIndex < 0 || volumeIndex >= ids.Length || instanceIndex < 0 || instanceIndex >= InstanceIds(summary, objectIndex).Length)
            return new(ErrorCode.InvalidArgument, volumeIndex, "Text target outside model");
        var volumeId = ids[volumeIndex];
        var json = text.ToJson(); var place = hit?.ToJson();
        var result = await VolumeEditAsync(objectIndex,
            (index, _) => new { op, @object = index, instance = instanceIndex, volume = volumeIndex, text = json, hit = place },
            (objectId, now) => new { op, objectId, instanceId = InstanceIds(now, objectIndex)[instanceIndex], volumeId, text = json, hit = place },
            ct, TextToolProtocol.Edit, TextToolProtocol.ProjectEdit, TextEditSourceName);
        if (!result.IsSuccess) return new(result.ErrorCode, volumeIndex, result.Message);
        var now = VolumeIds(SummaryOf(Document.Snapshot()), objectIndex);
        FollowSortedParts(objectIndex, ids, now, scene.Revision);
        return new(ErrorCode.Success, Array.IndexOf(now, volumeId));
    }

    /// <summary>A text whose type changed has sorted its object's parts anew: every selected part of the object stays selected at its new
    /// index. A selection made after <paramref name="revision"/>, the edit's scene, counts in the new order already.</summary>
    private void FollowSortedParts(int objectIndex, ulong[] before, ulong[] after, long revision)
    {
        var current = Selection;
        if (AssemblySelectionActive || selectionRevision > revision || before.SequenceEqual(after)) return;
        SetSelection(current with { Items = [.. current.Items.Select(x => x.ObjectIndex == objectIndex && x.VolumeIndex >= 0 && x.VolumeIndex < before.Length
            && Array.IndexOf(after, before[x.VolumeIndex]) is >= 0 and var index ? x with { VolumeIndex = index } : x)] });
    }

    /// <summary>A new object holding only a text (Bambu CreateObjectTextJob): the engine writes it as a one-object 3MF, added like a
    /// primitive (one undo step); <paramref name="name"/> names the object and its part.</summary>
    public async Task<KernelResult> AddTextObjectAsync(TextParams text, string name, CancellationToken ct = default)
    {
        if (!text.Valid) return new(ErrorCode.InvalidArgument, "Invalid text dimensions or font.");
        if (!TextModelServed) return new(ErrorCode.Unsupported, TextEngineMissing);
        DirectoryInfo folder;
        try { folder = Directory.CreateTempSubdirectory("vela-text-"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, ex.Message); }
        var stem = new string(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
        var path = Path.Combine(folder.FullName, stem.Length == 0 ? TextModelSourceName : stem + ".3mf");
        try
        {
            var written = await worker.RequestAsync(TextToolProtocol.Model, new { text = text.ToJson(), name, output = path }, ct);
            if (written.ErrorCode != ErrorCode.Success) return new(written.ErrorCode, written.Message);
            if (Document.Snapshot() is { KernelInputPath: null, ProjectAuthority: null, Geometry: null } empty && PrintableArea(empty.ConfigurationJson) is { } bed)
                MovePrimitiveTo(path, (bed.MinX + bed.MaxX) / 2, (bed.MinY + bed.MaxY) / 2);
            builtinInputs[path] = 0;
            try { return await AppendModelAsync(path, ct); }
            finally { builtinInputs.TryRemove(path, out _); }
        }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { return new(ErrorCode.IoError, ex.Message); }
        finally
        {
            try { folder.Delete(recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
