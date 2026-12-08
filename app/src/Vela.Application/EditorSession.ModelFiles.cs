using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Application.FullSave;
using Vela.Contracts;
namespace Vela.Application;

/// <summary>How the selection reads for the STL exports: one object with every instance, one instance of a multi-instance object,
/// several (not all) instances of one object, several objects each with every instance. Anything else is <see cref="None"/>.</summary>
public enum StlExportSelection { None, SingleFullObject, SingleFullInstance, MultipleFullInstance, MultipleFullObject }

// "Export as one STL..." / "Export as STLs...": the engine writes the mesh (read-only); the file goes to the user's place as the safe
// output does (written next to the target, checked again, then renamed). Nothing is published, no undo step.
public sealed partial class EditorSession
{
    public const string NothingToExport = "Nothing selected to export.";
    internal const string ExportTargetOutsideFolder = "The object name does not give a file in the chosen folder.";

    // ---- source records ----

    // The user's file each import copy and placed model came from; a re-import of the same Document input records the same source.
    // Guarded by sceneGate.
    private readonly Dictionary<string, string?> importSourceFiles = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private void RememberImportSource(string? input, string? sourceFile)
    {
        if (input is not null) importSourceFiles[input] = sourceFile;
    }

    private string? ImportSourceOf(string? input) => input is not null && importSourceFiles.TryGetValue(input, out var file) ? file : null;

    /// <summary>The engine takes "sourceFile" on import / append-model / project-open / project-append (a SliceCore that declares the STL
    /// export). Another engine gets the requests as before.</summary>
    internal bool EngineTakesSourceFile => SliceCore?.Serves(ModelFileProtocol.ExportStlCommand) == true;

    internal string? SourceFileFor(string? userPath)
    {
        if (!EngineTakesSourceFile || string.IsNullOrWhiteSpace(userPath) || !Path.IsPathFullyQualified(userPath) || IsBuiltinInput(userPath)) return null;
        try { return Path.GetFullPath(userPath); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    /// <summary><paramref name="payload"/> with "sourceFile" added when given; an engine that does not take the key never sees it.</summary>
    internal static object WithSourceFile(object payload, string? sourceFile)
    {
        if (sourceFile is null) return payload;
        var node = JsonSerializer.SerializeToNode(payload, WorkerProtocol.JsonOptions)!.AsObject();
        node["sourceFile"] = sourceFile;
        return node;
    }

    // ---- export STL ----

    public bool StlExportServed => Document.Snapshot() is var s && s.Geometry is not null
        && EngineServes(s.ProjectAuthority is null ? ModelFileProtocol.ExportStlCommand : ModelFileProtocol.ProjectExportStlCommand);

    private static JsonElement? SelectionObjects(SceneSnapshot s)
    {
        var json = s.ProjectAuthority is { } a ? a.Summary : s.Geometry?.Json;
        return json is { ValueKind: JsonValueKind.Object } j && j.TryGetProperty("objects", out var o) && o.ValueKind == JsonValueKind.Array ? o : null;
    }

    private static int InstanceCount(JsonElement objects, int o) =>
        o >= 0 && o < objects.GetArrayLength() && objects[o].TryGetProperty("instances", out var i) && i.ValueKind == JsonValueKind.Array ? i.GetArrayLength() : 0;

    /// <summary>Classifies whole instances; <paramref name="instanceCount"/> gives an object's instance count (0 when gone).</summary>
    public static StlExportSelection ClassifyForStl(SceneSelection selection, Func<int, int> instanceCount)
    {
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(instanceCount);
        if (selection.IsEmpty || selection.Items.Any(x => x.VolumeIndex >= 0)) return StlExportSelection.None;
        var chosen = Chosen(selection, instanceCount);
        if (chosen is null) return StlExportSelection.None;
        if (chosen.Count == 1)
        {
            var (o, instances) = chosen.First();
            var count = instanceCount(o);
            return instances.Count == count ? StlExportSelection.SingleFullObject
                : instances.Count == 1 ? StlExportSelection.SingleFullInstance : StlExportSelection.MultipleFullInstance;
        }
        return chosen.All(kv => kv.Value.Count == instanceCount(kv.Key)) ? StlExportSelection.MultipleFullObject : StlExportSelection.None;
    }

    /// <summary>Selected instances by object (an object row stands for every instance); null when an item names nothing.</summary>
    private static SortedDictionary<int, SortedSet<int>>? Chosen(SceneSelection selection, Func<int, int> instanceCount)
    {
        var chosen = new SortedDictionary<int, SortedSet<int>>();
        foreach (var item in selection.Items)
        {
            var count = instanceCount(item.ObjectIndex);
            if (count == 0 || item.InstanceIndex >= count) return null;
            if (!chosen.TryGetValue(item.ObjectIndex, out var set)) chosen[item.ObjectIndex] = set = [];
            if (item.InstanceIndex < 0) set.UnionWith(Enumerable.Range(0, count));
            else set.Add(item.InstanceIndex);
        }
        return chosen;
    }

    /// <summary>The object menu's single export on a single full instance or object; the multi-selection menu's two rows on multiple full
    /// instances or objects. And the engine serves the export.</summary>
    public bool CanExportStl(bool multi)
    {
        if (!StlExportServed || SelectionObjects(Document.Snapshot()) is not { } objects) return false;
        var kind = ClassifyForStl(Selection, o => InstanceCount(objects, o));
        return multi ? kind is StlExportSelection.MultipleFullInstance or StlExportSelection.MultipleFullObject
            : kind is StlExportSelection.SingleFullInstance or StlExportSelection.SingleFullObject;
    }

    /// <summary>The (object, instance) pairs to export, instance -1 = every instance. 2.4.1 writes nothing for a single instance of a
    /// multi-instance object or several instances of one object; here those export the selected instances.</summary>
    public static IReadOnlyList<(int Object, int Instance)> StlExportTargets(SceneSelection selection, Func<int, int> instanceCount)
    {
        var kind = ClassifyForStl(selection, instanceCount);
        if (kind == StlExportSelection.None || Chosen(selection, instanceCount) is not { } chosen) return [];
        if (kind == StlExportSelection.SingleFullObject)
        {
            var (o, instances) = chosen.First();
            return [(o, instances.Count > 1 ? -1 : instances.Min)];
        }
        return [.. chosen.SelectMany(kv => kv.Value.Select(i => (kv.Key, i)))];
    }

    /// <summary>The save dialog's default name and folder: a single full object that is not the first object takes its export name (the
    /// folder of the file it came from, then its name); otherwise the project name. The extension becomes ".stl". <paramref name="untitled"/>
    /// is the translated "Untitled".</summary>
    public (string? Folder, string FileName) SuggestedStlFile(string untitled)
    {
        var s = Document.Snapshot();
        string? folder = null;
        string name;
        if (SelectionObjects(s) is { } objects && ClassifyForStl(Selection, o => InstanceCount(objects, o)) == StlExportSelection.SingleFullObject
            && Selection.Items[0].ObjectIndex is var o and > 0 && o < objects.GetArrayLength())
        {
            var obj = objects[o];
            name = obj.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()! : "";
            var input = FirstSourceFile(obj);
            if (name.Length == 0) name = input is null ? "" : Path.GetFileName(input);
            else if (input is not null && Path.IsPathFullyQualified(input) && Path.GetDirectoryName(name) is null or "") folder = Path.GetDirectoryName(input);
        }
        else name = "";
        if (name.Length == 0)
        {
            var project = Document.SaveState.CurrentLocation ?? s.ProjectPath;
            name = project is null ? untitled : Path.GetFileNameWithoutExtension(project);
            if (name.Length == 0) name = untitled;
        }
        return (folder, Path.ChangeExtension(Path.GetFileName(name), "stl"));
    }

    private static string? FirstSourceFile(JsonElement obj)
    {
        if (!obj.TryGetProperty("volumes", out var volumes) || volumes.ValueKind != JsonValueKind.Array) return null;
        foreach (var v in volumes.EnumerateArray())
            if ((v.TryGetProperty("source_file", out var f) || v.TryGetProperty("sourceFile", out f)) && f.ValueKind == JsonValueKind.String && f.GetString() is { Length: > 0 } file)
                return file;
        return null;
    }

    /// <summary>One file name from an object name: characters Windows does not allow (\ / : * ? " &lt; &gt; | and control characters) become
    /// '_'; an empty name, "." or ".." becomes "_".</summary>
    public static string StlFileNameOf(string objectName)
    {
        var cleaned = new string((objectName ?? "").Select(c => char.IsControl(c) || c is '\\' or '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|' ? '_' : c).ToArray());
        return cleaned is "" or "." or ".." ? "_" : cleaned;
    }

    /// <summary>folder/name.stl, then name(1).stl, name(2).stl... while the file exists or another target of this export took it. The object
    /// name keeps its own extension (cube.stl gives cube.stl.stl, as in 2.4.1). Every path must land in <paramref name="folder"/>.</summary>
    public static IReadOnlyList<string> StlExportPaths(string folder, IEnumerable<string> objectNames, Func<string, bool> exists)
    {
        ArgumentNullException.ThrowIfNull(objectNames);
        ArgumentNullException.ThrowIfNull(exists);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var comparison = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var taken = new HashSet<string>(comparison);
        var paths = new List<string>();
        foreach (var objectName in objectNames)
        {
            var name = StlFileNameOf(objectName);
            var path = Path.GetFullPath(Path.Combine(root, name + ".stl"));
            for (var n = 1; exists(path) || taken.Contains(path); n++) path = Path.GetFullPath(Path.Combine(root, name + "(" + n + ").stl"));
            if (!comparison.Equals(Path.GetDirectoryName(path), root)) throw new ArgumentException(ExportTargetOutsideFolder);
            taken.Add(path);
            paths.Add(path);
        }
        return paths;
    }

    /// <summary>Exports one STL (<paramref name="each"/> false: <paramref name="target"/> is the file) or one STL per object (true: the
    /// folder). Returns the engine's notices. Nothing is published; cancellable until the files are in place.</summary>
    public async Task<KernelResult<IReadOnlyList<string>>> ExportStlAsync(string target, bool each, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        TaskCompletionSource operation;
        lock (disposeGate)
        {
            if (disposal is not null || lifetime.IsCancellationRequested) return new(ErrorCode.WorkerExited, null);
            operation = new(TaskCreationOptions.RunContinuationsAsynchronously); ownedOperations.Add(operation);
        }
        var entered = false;
        var staged = new List<string>();
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
            await sceneGate.WaitAsync(linked.Token); entered = true;
            if (IsSlicing) return new(ErrorCode.Busy, null);
            var s = Document.Snapshot();
            if (s.Geometry is null || SelectionObjects(s) is not { } objects) return new(ErrorCode.InvalidArgument, null, "No model loaded.");
            var project = s.ProjectAuthority;
            if (!EngineServes(project is null ? ModelFileProtocol.ExportStlCommand : ModelFileProtocol.ProjectExportStlCommand))
                return new(ErrorCode.Unsupported, null, "This engine does not export STL.");
            var targets = StlExportTargets(Selection, o => InstanceCount(objects, o));
            if (targets.Count is 0 or > ModelFileProtocol.MaximumTargets) return new(ErrorCode.InvalidArgument, null, NothingToExport);

            IReadOnlyList<string> finals;
            try
            {
                finals = each
                    ? StlExportPaths(target, targets.Select(t => objects[t.Object].TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()! : ""), File.Exists)
                    : [Path.GetFullPath(target)];
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return new(ErrorCode.InvalidArgument, null, ex.Message); }
            lock (disposeGate)
                if (finals.Any(IsSafeOutputProtectedTarget)) return new(ErrorCode.InvalidArgument, null, "Output overlaps a protected source or session asset.");

            // The engine writes into the app's temporary folder; the files are moved into place afterwards.
            var outputs = finals.Select(_ => AppTemp.NewFilePath("vela-stl-", ".stl")).ToArray();
            staged.AddRange(outputs);
            WorkerResponse response;
            if (project is null)
            {
                var synced = await ResyncNativeModelAsync(linked.Token);
                if (!synced.IsSuccess) return new(synced.ErrorCode, null, synced.Message);
                response = await worker.RequestNativeAsync(ModelFileProtocol.ExportStlCommand, new
                {
                    targets = targets.Select(t => new { @object = t.Object, instance = t.Instance }).ToArray(),
                    each,
                    outputs,
                }, Guid.NewGuid(), linked.Token);
            }
            else
            {
                var list = new List<object>(targets.Count);
                foreach (var (o, i) in targets)
                {
                    var obj = objects[o];
                    list.Add(new { objectId = obj.GetProperty("id").GetUInt64(), instanceId = i < 0 ? 0UL : obj.GetProperty("instances")[i].GetProperty("id").GetUInt64() });
                }
                response = await worker.RequestNativeAsync(ModelFileProtocol.ProjectExportStlCommand, new ProjectExportStlInput(SessionId, project.AuthorityId,
                    project.NativeRevision, JsonSerializer.SerializeToElement(list), each, outputs), Guid.NewGuid(), linked.Token);
            }
            if (response.ErrorCode != ErrorCode.Success) return new(response.ErrorCode, null, response.Message);
            var notices = ModelFileProtocol.Notices(response.Data);
            sceneGate.Release(); entered = false;

            // Into place as the safe output does: next to the target first, checked again, then renamed.
            for (var k = 0; k < finals.Count; k++)
            {
                linked.Token.ThrowIfCancellationRequested();
                await DeliverAsync(outputs[k], finals[k], linked.Token);
            }
            return new(ErrorCode.Success, notices);
        }
        catch (ProjectInputException ex) { return new(ex.ErrorCode, null, ex.Message); }
        catch (OperationCanceledException) { return new(ct.IsCancellationRequested ? ErrorCode.Cancelled : ErrorCode.WorkerExited, null); }
        catch (ObjectDisposedException ex) { return new(ErrorCode.WorkerExited, null, ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, null, ex.Message); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or IndexOutOfRangeException)
        { return new(ErrorCode.ProtocolMismatch, null, ex.Message); }
        finally
        {
            foreach (var path in staged) try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            if (entered) sceneGate.Release();
            lock (disposeGate) ownedOperations.Remove(operation);
            operation.TrySetResult();
        }
    }

    /// <summary>Copies <paramref name="source"/> next to <paramref name="target"/>, re-checks the target is not protected, then
    /// replaces it. A failure or cancel removes the partial file and leaves an existing target as it was.</summary>
    private async Task DeliverAsync(string source, string target, CancellationToken ct)
    {
        var partial = target + "." + Guid.NewGuid().ToString("N") + ".stl-export.partial";
        var owned = false;
        try
        {
            await using (var from = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var to = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
            {
                owned = true;
                await from.CopyToAsync(to, ct);
                await to.FlushAsync(ct);
            }
            lock (disposeGate)
            {
                if (IsSafeOutputProtectedTarget(target)) throw new ProjectInputException(ErrorCode.InvalidArgument, "Output overlaps a protected source or session asset.");
                ct.ThrowIfCancellationRequested();
                File.Move(partial, target, overwrite: true);
                owned = false;
            }
        }
        finally
        {
            if (owned) try { File.Delete(partial); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
