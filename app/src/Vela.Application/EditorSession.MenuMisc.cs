using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

// Add Primitive: the engine writes the primitive as a one-object 3MF, which is then added like Add Models (one undo step). It is built-in:
// its source file is not recorded, so Reload from disk does not offer it. Printable: the engine writes the flag into the 3MF and slicing
// skips the instance (one undo step).
public sealed partial class EditorSession
{
    internal const string PrimitiveSourceName = "primitive.3mf";
    internal const string PrintableSourceName = "printable.3mf";

    /// <summary>Files the app made itself (a primitive): added without a source record.</summary>
    private readonly ConcurrentDictionary<string, byte> builtinInputs = new(StringComparer.OrdinalIgnoreCase);

    private bool IsBuiltinInput(string path)
    {
        try { return builtinInputs.ContainsKey(Path.GetFullPath(path)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    public bool PrimitiveModelServed => EngineServes(PrimitiveModelProtocol.Command);

    /// <summary>Adds a primitive <paramref name="shape"/> (one of <see cref="VolumeEditProtocol.Shapes"/>) as a new object named
    /// <paramref name="name"/>, edge <paramref name="side"/> mm. One undo step.</summary>
    public async Task<KernelResult> AddPrimitiveObjectAsync(string shape, string name, double side, CancellationToken ct = default)
    {
        if (!VolumeEditProtocol.Shapes.Contains(shape)) return new(ErrorCode.InvalidArgument, "Unknown shape.");
        if (!double.IsFinite(side) || side <= 0) return new(ErrorCode.InvalidArgument, "Printer has no valid bed.");
        if (!PrimitiveModelServed) return new(ErrorCode.Unsupported);
        DirectoryInfo folder;
        try { folder = Directory.CreateTempSubdirectory("vela-primitive-"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, ex.Message); }
        // The file is named after the object. It is never the project's file: an empty scene gets the object appended, so the project stays untitled.
        var stem = new string(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
        var path = Path.Combine(folder.FullName, stem.Length == 0 ? PrimitiveSourceName : stem + ".3mf");
        try
        {
            var written = await worker.RequestAsync(PrimitiveModelProtocol.Command, new { shape, side, name, output = path }, ct);
            if (written.ErrorCode != ErrorCode.Success) return new(written.ErrorCode, written.Message);
            // The primitive sits at the origin; on an empty scene it goes to the bed centre first.
            if (Document.Snapshot() is { KernelInputPath: null, ProjectAuthority: null, Geometry: null } empty
                && PrintableArea(empty.ConfigurationJson) is { } bed)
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

    // The engine's primitive file has one build item that only lifts the object onto the bed; its x / y become the given point. Any
    // other form is left as written.
    internal static void MovePrimitiveTo(string path, double x, double y)
    {
        using var zip = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Update);
        if (zip.GetEntry("3D/3dmodel.model") is not { } entry) return;
        string xml;
        using (var reader = new StreamReader(entry.Open())) xml = reader.ReadToEnd();
        var lift = System.Text.RegularExpressions.Regex.Match(xml, "transform=\"1 0 0 0 1 0 0 0 1 0 0 ([^\" ]+)\"");
        if (!lift.Success || !double.TryParse(lift.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _)) return;
        var moved = xml.Remove(lift.Index, lift.Length).Insert(lift.Index, "transform=\"1 0 0 0 1 0 0 0 1 "
            + x.ToString("R", System.Globalization.CultureInfo.InvariantCulture) + " " + y.ToString("R", System.Globalization.CultureInfo.InvariantCulture) + " " + lift.Groups[1].Value + "\"");
        entry.Delete();
        using var writer = new StreamWriter(zip.CreateEntry("3D/3dmodel.model").Open(), new System.Text.UTF8Encoding(false));
        writer.Write(moved);
    }

    public bool PrintableServed => Document.Snapshot() is var s && s.Geometry is not null
        && EngineServes(s.ProjectAuthority is null ? InstancePrintableProtocol.Command : InstancePrintableProtocol.ProjectCommand);

    /// <summary>The instance's printable flag: the model summary writes "printable": false only for a not printable instance, the project
    /// summary always writes it. Unknown indices read as printable.</summary>
    public static bool InstancePrintable(JsonElement? summary, int objectIndex, int instanceIndex)
    {
        if (summary is not { ValueKind: JsonValueKind.Object } s || !s.TryGetProperty("objects", out var objects) || objectIndex < 0 || objectIndex >= objects.GetArrayLength())
            return true;
        if (!objects[objectIndex].TryGetProperty("instances", out var instances) || instanceIndex < 0 || instanceIndex >= instances.GetArrayLength()) return true;
        return !(instances[instanceIndex].TryGetProperty("printable", out var value) && value.ValueKind == JsonValueKind.False);
    }

    /// <summary>Sets <paramref name="targets"/> (instance -1 = every instance of the object) to <paramref name="printable"/>. One undo step;
    /// nothing changes when all already have the value.</summary>
    public async Task<KernelResult> SetInstancesPrintableAsync(IReadOnlyList<(int Object, int Instance)> targets, bool printable, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return new(ErrorCode.Cancelled);
        if (targets.Count is 0 or > InstancePrintableProtocol.MaximumTargets) return new(ErrorCode.InvalidArgument, "Nothing selected.");
        if (Document.Snapshot().ProjectAuthority is null) return await SetPrintableModelAsync(targets, printable, ct);
        return await ChangeWithRestorePointsAsync((scene, authority) =>
        {
            var objects = authority.Summary.GetProperty("objects");
            var list = new List<object>(targets.Count);
            foreach (var (o, i) in targets)
            {
                if (o < 0 || o >= objects.GetArrayLength()) return (null, null, new(ErrorCode.InvalidArgument, "Printable target outside model"));
                var instances = objects[o].GetProperty("instances");
                if (i >= instances.GetArrayLength()) return (null, null, new(ErrorCode.InvalidArgument, "Printable target outside model"));
                list.Add(new { objectId = objects[o].GetProperty("id").GetUInt64(), instanceId = i < 0 ? 0UL : instances[i].GetProperty("id").GetUInt64() });
            }
            return (InstancePrintableProtocol.ProjectCommand, new ProjectInstancePrintableInput(SessionId, authority.AuthorityId, authority.NativeRevision,
                scene.Revision, checked(scene.Revision + 1), JsonSerializer.SerializeToElement(list), printable), null);
        }, rebaseline: false, ct);
    }

    // Model mode: the engine edits its live model and writes the owned assets; meshes, filaments and paint do not change, so the summary is
    // published with the previous meshes as one step.
    private async Task<KernelResult> SetPrintableModelAsync(IReadOnlyList<(int Object, int Instance)> targets, bool printable, CancellationToken ct)
    {
        TaskCompletionSource operation;
        lock (disposeGate)
        {
            if (disposal is not null || lifetime.IsCancellationRequested) return new(ErrorCode.WorkerExited);
            operation = new(TaskCreationOptions.RunContinuationsAsynchronously); ownedOperations.Add(operation);
        }
        var entered = false; var sent = false; var published = false; string? owned = null;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
            await sceneGate.WaitAsync(linked.Token); entered = true;
            if (IsSlicing) return new(ErrorCode.Busy);
            var previous = Document.Snapshot();
            if (previous.ProjectAuthority is not null) return new(ErrorCode.Cancelled, "Scene changed before the printable change.");
            if (previous.Geometry is null || previous.KernelInputPath is null) return new(ErrorCode.InvalidArgument, "No model loaded.");
            var synced = await ResyncNativeModelAsync(linked.Token);
            if (!synced.IsSuccess) return synced;
            owned = assets.ReserveInput(PrintableSourceName);
            sent = true;
            var response = await worker.RequestNativeAsync(InstancePrintableProtocol.Command, new
            {
                targets = targets.Select(t => new { @object = t.Object, instance = t.Instance }).ToArray(),
                printable,
                ownedPath = owned,
            }, Guid.NewGuid(), linked.Token);
            // Native is atomic: on an error reply the live model is unchanged and no file was written.
            if (response.ErrorCode != ErrorCode.Success) { sent = false; return new(response.ErrorCode, response.Message); }
            if (response.Data is { ValueKind: JsonValueKind.Object } data && data.TryGetProperty("changed", out var changed) && changed.ValueKind == JsonValueKind.False)
            { sent = false; return new(ErrorCode.Success); }
            // Once native has committed, finish its readback even if the caller cancels.
            var summary = await worker.RequestAsync("scene", new { }, lifetime.Token);
            if (summary.ErrorCode != ErrorCode.Success || summary.Data is not { ValueKind: JsonValueKind.Object } scene)
                return new(summary.ErrorCode == ErrorCode.Success ? ErrorCode.ProtocolMismatch : summary.ErrorCode, summary.Message);
            var geometry = new SceneGeometry(scene.Clone(), previous.Geometry.Meshes);
            string sha;
            await using (var stream = File.OpenRead(owned)) sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, lifetime.Token));
            assets.CompleteOutput(owned);
            var identity = new ProjectPipelineIdentity(SessionId, Guid.NewGuid(), previous.Revision, sha);
            if (!Document.TryPublish(previous.Revision, () =>
            {
                Document.EditModelGeometry(owned, geometry, identity, previous.ObjectFilaments, previous.Paint, previous.EffectivePaint);
                nativeKernelInputPath = owned;
                Volatile.Write(ref nativeModelDiverged, false); published = true;
            })) return new(ErrorCode.Cancelled, "Scene changed during the printable change.");
            return new(ErrorCode.Success);
        }
        catch (ProjectInputException ex) { return new(ex.ErrorCode, ex.Message); }
        catch (OperationCanceledException) { return new(ct.IsCancellationRequested ? ErrorCode.Cancelled : ErrorCode.WorkerExited); }
        catch (ObjectDisposedException ex) { return new(ErrorCode.WorkerExited, ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, ex.Message); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        { return new(ErrorCode.ProtocolMismatch, ex.Message); }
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
