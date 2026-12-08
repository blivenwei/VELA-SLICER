using System.Security.Cryptography;
using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

public readonly record struct ReloadPart(int Object, int Volume, string File);

/// <summary>A part that can be reloaded: its scene summary indices and recorded source file.</summary>
public readonly record struct ReloadCandidate(int Object, int Volume, string Source);

/// <summary>Where each source file was found: at its own path, or a file of the same name in the current project's folder; the rest are
/// missing (sorted, distinct).</summary>
public sealed record ReloadSources(IReadOnlyList<ReloadCandidate> Parts, IReadOnlyDictionary<string, string> Found, IReadOnlyList<string> Missing);

public sealed record ReloadPlan(IReadOnlyList<ReloadPart> Reload, IReadOnlyList<ReloadPart> Replace)
{
    public bool IsEmpty => Reload.Count == 0 && Replace.Count == 0;
}

// "Replace with STL", "Reload from disk" and "Reload All": every user file is copied into the session's own inputs and the engine reads
// the copy, all-or-nothing, one undo step. Model mode publishes like the volume edit, complete projects use restore points.
public sealed partial class EditorSession
{
    internal const string ReloadSourceName = "reload-volumes.3mf";
    public const string NothingToReload = "Nothing selected to reload.";

    public bool ReloadServed => Document.Snapshot() is var s && s.Geometry is not null
        && EngineServes(s.ProjectAuthority is null ? ModelFileProtocol.ReloadVolumesCommand : ModelFileProtocol.ProjectReloadVolumesCommand);

    private static string? VolumeSource(JsonElement volume) =>
        (volume.TryGetProperty("source_file", out var f) || volume.TryGetProperty("sourceFile", out f)) && f.ValueKind == JsonValueKind.String && f.GetString() is { Length: > 0 } s ? s : null;

    private static bool IsCutObject(JsonElement objects, int o) =>
        o >= 0 && o < objects.GetArrayLength() && objects[o].TryGetProperty("cut", out var c) && c.ValueKind == JsonValueKind.True;

    /// <summary>The (object, volume) pairs of the selection, sorted and distinct; an instance or object item stands for every volume
    /// of its object.</summary>
    private static SortedSet<(int Object, int Volume)> SelectedVolumes(SceneSelection selection, JsonElement objects)
    {
        var set = new SortedSet<(int, int)>();
        foreach (var item in selection.Items)
        {
            var count = VolumeCount(objects, item.ObjectIndex);
            if (item.VolumeIndex >= 0) { if (item.VolumeIndex < count) set.Add((item.ObjectIndex, item.VolumeIndex)); }
            else for (var v = 0; v < count; v++) set.Add((item.ObjectIndex, v));
        }
        return set;
    }

    private static int VolumeCount(JsonElement objects, int o) =>
        o >= 0 && o < objects.GetArrayLength() && objects[o].TryGetProperty("volumes", out var v) && v.ValueKind == JsonValueKind.Array ? v.GetArrayLength() : 0;

    /// <summary>A source path that is not empty and has an extension (built-in parts report an empty source).</summary>
    public static IReadOnlyList<ReloadCandidate> Reloadable(JsonElement objects, IEnumerable<(int Object, int Volume)> volumes)
    {
        var list = new List<ReloadCandidate>();
        foreach (var (o, v) in volumes)
        {
            if (v < 0 || v >= VolumeCount(objects, o)) continue;
            if (VolumeSource(objects[o].GetProperty("volumes")[v]) is { } source && Path.GetExtension(source).Length > 0) list.Add(new(o, v, source));
        }
        return list;
    }

    /// <summary>The selection's (object, volume) when it is exactly one rendered volume; null otherwise.</summary>
    public static (int Object, int Volume)? SingleRenderedVolume(SceneSelection selection, JsonElement objects)
    {
        ArgumentNullException.ThrowIfNull(selection);
        var rendered = new HashSet<(int, int, int)>();
        foreach (var item in selection.Items)
        {
            var volumes = VolumeCount(objects, item.ObjectIndex);
            var instances = InstanceCount(objects, item.ObjectIndex);
            if (volumes == 0 || instances == 0) return null;
            var firstInstance = item.InstanceIndex < 0 ? 0 : item.InstanceIndex;
            var lastInstance = item.InstanceIndex < 0 ? instances - 1 : item.InstanceIndex;
            for (var i = firstInstance; i <= lastInstance; i++)
                if (item.VolumeIndex >= 0) rendered.Add((item.ObjectIndex, i, item.VolumeIndex));
                else for (var v = 0; v < volumes; v++) rendered.Add((item.ObjectIndex, i, v));
        }
        return rendered.Count == 1 ? rendered.Select(x => (x.Item1, x.Item3)).First() : null;
    }

    /// <summary>No cut object selected, exactly one rendered volume, the engine serves the command and nothing is slicing.</summary>
    public bool CanReplaceWithStl => ReplaceTarget is not null;

    public (int Object, int Volume)? ReplaceTarget
    {
        get
        {
            var s = Document.Snapshot();
            if (!ReloadServed || IsSlicing || SelectionObjects(s) is not { } objects) return null;
            var selection = Selection;
            if (selection.IsEmpty || selection.Items.Any(x => IsCutObject(objects, x.ObjectIndex))) return null;
            return SingleRenderedVolume(selection, objects);
        }
    }

    /// <summary>The part's source file name when that file exists.</summary>
    public string? ReplaceDefaultFileName
    {
        get
        {
            if (ReplaceTarget is not { } t || SelectionObjects(Document.Snapshot()) is not { } objects) return null;
            return VolumeSource(objects[t.Object].GetProperty("volumes")[t.Volume]) is { } source && File.Exists(source) ? Path.GetFileName(source) : null;
        }
    }

    /// <summary>No cut object selected and at least one reloadable volume selected; the engine serves the command and nothing is slicing.</summary>
    public bool CanReloadFromDisk => SelectedReloadable().Count > 0;

    public IReadOnlyList<ReloadCandidate> SelectedReloadable()
    {
        var s = Document.Snapshot();
        if (!ReloadServed || IsSlicing || SelectionObjects(s) is not { } objects) return [];
        var selection = Selection;
        if (selection.IsEmpty || selection.Items.Any(x => IsCutObject(objects, x.ObjectIndex))) return [];
        return Reloadable(objects, SelectedVolumes(selection, objects));
    }

    /// <summary>Every reloadable part of the whole project (every plate, cut objects too), skipping objects with an instance on a
    /// locked plate.</summary>
    public IReadOnlyList<ReloadCandidate> ReloadAllCandidates()
    {
        var s = Document.Snapshot();
        if (!ReloadServed || IsSlicing || SelectionObjects(s) is not { } objects) return [];
        var pairs = new List<(int, int)>();
        for (var o = 0; o < objects.GetArrayLength(); o++)
        {
            if (IsPlateObjectLocked(s, o)) continue;
            for (var v = 0; v < VolumeCount(objects, o); v++) pairs.Add((o, v));
        }
        return Reloadable(objects, pairs);
    }

    /// <summary>Finds each source: the file at its path, else a file of the same name in the folder of the current project file; the
    /// rest are missing.</summary>
    public ReloadSources ResolveReloadSources(IReadOnlyList<ReloadCandidate> parts, Func<string, bool>? exists = null)
    {
        ArgumentNullException.ThrowIfNull(parts);
        exists ??= File.Exists;
        var s = Document.Snapshot();
        var project = Document.SaveState.CurrentLocation ?? s.ProjectPath;
        var folder = project is not null && Path.IsPathFullyQualified(project) ? Path.GetDirectoryName(project) : null;
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        var missing = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var part in parts)
        {
            if (found.ContainsKey(part.Source) || missing.Contains(part.Source)) continue;
            if (exists(part.Source)) { found[part.Source] = part.Source; continue; }
            var alternative = folder is null ? null : Path.Combine(folder, Path.GetFileName(part.Source));
            if (alternative is not null && exists(alternative)) found[part.Source] = alternative;
            else missing.Add(part.Source);
        }
        return new(parts, found, [.. missing]);
    }

    /// <summary>A part whose source was found or picked under the same name is reloaded from that file; a part whose missing source the user
    /// chose to replace (matched ignoring case) is replaced; the rest are skipped.</summary>
    public static ReloadPlan PlanReload(ReloadSources sources, IReadOnlyDictionary<string, string> picked, IReadOnlyDictionary<string, string> replaceWith)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(picked);
        ArgumentNullException.ThrowIfNull(replaceWith);
        var reload = new List<ReloadPart>();
        var replace = new List<ReloadPart>();
        foreach (var part in sources.Parts)
        {
            if (sources.Found.TryGetValue(part.Source, out var file) || picked.TryGetValue(part.Source, out file)) reload.Add(new(part.Object, part.Volume, file));
            else if (replaceWith.FirstOrDefault(kv => string.Equals(kv.Key, part.Source, StringComparison.OrdinalIgnoreCase)) is { Value: { } with }) replace.Add(new(part.Object, part.Volume, with));
        }
        return new(reload, replace);
    }

    /// <summary>Replaces the selected part with <paramref name="userPath"/>. One undo step.</summary>
    public Task<KernelResult<ReloadOutcome>> ReplaceVolumeWithStlAsync(string userPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userPath) || !Path.IsPathFullyQualified(userPath)) return Task.FromResult(new KernelResult<ReloadOutcome>(ErrorCode.InvalidArgument, null, "A local file is required."));
        if (ReplaceTarget is not { } t) return Task.FromResult(new KernelResult<ReloadOutcome>(ErrorCode.InvalidArgument, null, NothingToReload));
        return ReloadVolumesAsync(new([], [new(t.Object, t.Volume, userPath)]), ct);
    }

    /// <summary>Replaces and reloads the parts of <paramref name="plan"/> in one request and one undo step. Every user file is
    /// copied first (the engine reads the copy); a file that cannot be read changes nothing.</summary>
    public async Task<KernelResult<ReloadOutcome>> ReloadVolumesAsync(ReloadPlan plan, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.IsEmpty) return new(ErrorCode.Success, ReloadOutcome.None);
        if (plan.Reload.Count + plan.Replace.Count > ModelFileProtocol.MaximumTargets) return new(ErrorCode.InvalidArgument, null, "Too many parts to reload at once.");
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var userFiles = plan.Reload.Concat(plan.Replace).Select(p => Path.GetFullPath(p.File)).Distinct(comparer).ToList();
        if (userFiles.Count > ModelFileProtocol.MaximumFiles) return new(ErrorCode.InvalidArgument, null, "Too many files to reload at once.");
        var prepared = new List<PreparedProjectInput>();
        try
        {
            // The user's files become session-owned copies first (as Add Models); the engine never opens the user's file.
            var copies = new Dictionary<string, int>(comparer);
            var files = new List<object>();
            foreach (var file in userFiles)
            {
                var preparation = await opener.PrepareAsync(new ProjectOpenRequest(SessionId, Guid.NewGuid(), Document.Revision, file, ProjectOpenIntent.ImportGeometry), ct);
                if (!preparation.IsSuccess || preparation.Value is null) return new(preparation.ErrorCode, null, AppendFileName(preparation.Message, file));
                prepared.Add(preparation.Value);
                copies[file] = files.Count;
                files.Add(new { path = preparation.Value.OwnedPath, sourceFile = file });
            }
            int FileOf(ReloadPart p) => copies[Path.GetFullPath(p.File)];
            ReloadOutcome outcome = ReloadOutcome.None;
            if (Document.Snapshot().ProjectAuthority is null)
                return await ReloadModelAsync(plan, files, FileOf, ct);
            var result = await ChangeWithRestorePointsAsync((scene, authority) =>
            {
                var objects = authority.Summary.GetProperty("objects");
                object? Entry(ReloadPart p) => p.Object < 0 || p.Object >= objects.GetArrayLength() || p.Volume < 0 || p.Volume >= VolumeCount(objects, p.Object) ? null
                    : new { objectId = objects[p.Object].GetProperty("id").GetUInt64(), volumeId = objects[p.Object].GetProperty("volumes")[p.Volume].GetProperty("id").GetUInt64(), file = FileOf(p) };
                var targets = plan.Reload.Select(Entry).ToArray();
                var replacements = plan.Replace.Select(Entry).ToArray();
                if (targets.Contains(null) || replacements.Contains(null)) return (null, null, new(ErrorCode.InvalidArgument, "Reload target outside model"));
                return (ModelFileProtocol.ProjectReloadVolumesCommand, new ProjectReloadVolumesInput(SessionId, authority.AuthorityId, authority.NativeRevision,
                    scene.Revision, checked(scene.Revision + 1), JsonSerializer.SerializeToElement(files), JsonSerializer.SerializeToElement(targets),
                    JsonSerializer.SerializeToElement(replacements)), null);
            }, rebaseline: false, ct, reprojectGeometry: true, onReply: reply => outcome = ModelFileProtocol.Reload(reply.Data));
            return result.IsSuccess ? new(ErrorCode.Success, outcome) : new(result.ErrorCode, null, result.Message);
        }
        catch (OperationCanceledException) { return new(ct.IsCancellationRequested ? ErrorCode.Cancelled : ErrorCode.WorkerExited, null); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, null, ex.Message); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { return new(ErrorCode.InvalidArgument, null, ex.Message); }
        finally
        {
            foreach (var p in prepared) p.Dispose();
        }
    }

    private static string AppendFileName(string? message, string file) =>
        string.IsNullOrEmpty(message) ? Path.GetFileName(file) : message + ": " + Path.GetFileName(file);

    // Model mode: native edits its live model and writes the owned assets; the readback is published with that file as one step. No part
    // changed: nothing is published.
    private async Task<KernelResult<ReloadOutcome>> ReloadModelAsync(ReloadPlan plan, IReadOnlyList<object> files, Func<ReloadPart, int> fileOf, CancellationToken ct)
    {
        TaskCompletionSource operation;
        lock (disposeGate)
        {
            if (disposal is not null || lifetime.IsCancellationRequested) return new(ErrorCode.WorkerExited, null);
            operation = new(TaskCreationOptions.RunContinuationsAsynchronously); ownedOperations.Add(operation);
        }
        var entered = false; var sent = false; var published = false; string? owned = null;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
            await sceneGate.WaitAsync(linked.Token); entered = true;
            if (IsSlicing) return new(ErrorCode.Busy, null);
            var previous = Document.Snapshot();
            if (previous.ProjectAuthority is not null) return new(ErrorCode.Cancelled, null, "Scene changed before the reload.");
            if (previous.Geometry is null || previous.KernelInputPath is null) return new(ErrorCode.InvalidArgument, null, "No model loaded.");
            if (!EngineServes(ModelFileProtocol.ReloadVolumesCommand)) return new(ErrorCode.Unsupported, null, "This engine does not reload parts.");
            // A standalone SliceCore that cannot export paint would leave the Document's paint indexed against the old volumes.
            if (PaintNeedsReference && previous.Paint is { IsEmpty: false }) return new(ErrorCode.Unsupported, null, PaintedTopologyUnsupported);
            var synced = await ResyncNativeModelAsync(linked.Token);
            if (!synced.IsSuccess) return new(synced.ErrorCode, null, synced.Message);
            owned = assets.ReserveInput(ReloadSourceName);
            sent = true;
            var response = await worker.RequestNativeAsync(ModelFileProtocol.ReloadVolumesCommand, new
            {
                files,
                targets = plan.Reload.Select(p => new { @object = p.Object, volume = p.Volume, file = fileOf(p) }).ToArray(),
                replacements = plan.Replace.Select(p => new { @object = p.Object, volume = p.Volume, file = fileOf(p) }).ToArray(),
                ownedPath = owned,
            }, Guid.NewGuid(), linked.Token);
            // Native is atomic: on an error reply (or a cancel before it published) the live model is unchanged and no file is left.
            if (response.ErrorCode != ErrorCode.Success) { sent = false; return new(response.ErrorCode, null, response.Message); }
            var outcome = ModelFileProtocol.Reload(response.Data);
            if (!outcome.Changed) { sent = false; return new(ErrorCode.Success, outcome); }
            // Once native has committed, finish its readback even if the caller cancels.
            var summary = await worker.RequestAsync("scene", new { }, lifetime.Token);
            if (summary.ErrorCode != ErrorCode.Success || summary.Data is not { ValueKind: JsonValueKind.Object } scene)
                return new(summary.ErrorCode == ErrorCode.Success ? ErrorCode.ProtocolMismatch : summary.ErrorCode, null, summary.Message);
            var touched = plan.Reload.Concat(plan.Replace).Select(p => p.Object).Distinct().ToArray();
            var geometry = await ReadCutModelGeometryAsync(scene, previous.ConfigurationJson, lifetime.Token, touched.Length == 1 ? previous.Geometry : null,
                touched.Length == 1 ? touched[0] : null);
            var paint = PaintNeedsReference
                ? new KernelResult<PaintMap>(ErrorCode.Success, PaintMap.Empty)
                : await ExportPaintAsync(-1, -1, lifetime.Token);
            if (!paint.IsSuccess || paint.Value is null) return new(paint.ErrorCode, null, paint.Message);
            var effective = await ReadEffectivePaintAsync(lifetime.Token);
            var filaments = CutFilaments(null, scene, -1);
            string sha;
            await using (var stream = File.OpenRead(owned)) sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, lifetime.Token));
            assets.CompleteOutput(owned);
            var identity = new ProjectPipelineIdentity(SessionId, Guid.NewGuid(), previous.Revision, sha);
            if (!Document.TryPublish(previous.Revision, () =>
            {
                Document.EditModelGeometry(owned, geometry, identity, filaments, paint.Value.IsEmpty ? null : paint.Value, effective);
                nativeKernelInputPath = owned; nativeObjectFilaments = filaments;
                nativePaint = paint.Value.IsEmpty ? null : paint.Value; nativePaintCurrent = true;
                Volatile.Write(ref nativeModelDiverged, false); published = true;
            })) return new(ErrorCode.Cancelled, null, "Scene changed during the reload.");
            return new(ErrorCode.Success, outcome);
        }
        catch (ProjectInputException ex) { return new(ex.ErrorCode, null, ex.Message); }
        catch (OperationCanceledException) { return new(ct.IsCancellationRequested ? ErrorCode.Cancelled : ErrorCode.WorkerExited, null); }
        catch (ObjectDisposedException ex) { return new(ErrorCode.WorkerExited, null, ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, null, ex.Message); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        { return new(ErrorCode.ProtocolMismatch, null, ex.Message); }
        finally
        {
            if (!published)
            {
                if (sent) Volatile.Write(ref nativeModelDiverged, true);
                if (owned is not null) try { assets.Release(owned); } catch (IOException) { }
            }
            if (entered) sceneGate.Release();
            lock (disposeGate) ownedOperations.Remove(operation);
            operation.TrySetResult();
        }
    }
}
