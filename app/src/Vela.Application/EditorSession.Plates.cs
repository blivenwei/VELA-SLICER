using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

/// <summary>One plate of the scene: 0-based index, the complete project's plate entity id (0 in model mode), name, lock state,
/// origin of its grid cell (world mm) and its instances in scene summary indices.</summary>
public sealed record PlateView(int Index, ulong EntityId, string Name, bool Locked, double OriginX, double OriginY, IReadOnlyList<PlateMember> Members);
public readonly record struct PlateMember(int ObjectIndex, int InstanceIndex);

// Multi-plate scenes: the plates come from native for both modes. The active plate is selection state (no scene revision
// change); slicing uses it. A scene with more than one plate refuses the edits that would need plate rules (arrange, adding models).
public sealed partial class EditorSession
{
    public const string MultiPlateEditUnsupported = "This edit is not available for projects with more than one plate yet.";
    // Model mode: the active plate (complete projects keep it in ProjectReadAuthority). Changed under sceneGate.
    private int modelActivePlate;

    /// <summary>Raised (on a Worker or thread-pool thread) after the active plate changed; CurrentSlice / CurrentPreview now
    /// describe the newly active plate.</summary>
    public event Action? ActivePlateChanged;

    public IReadOnlyList<PlateView> Plates => ReadPlates(Document.Snapshot());

    /// <summary>The active plate's index in <see cref="Plates"/> (0 without plates).</summary>
    public int ActivePlateIndex => ActiveIndex(Document.Snapshot());

    public bool IsMultiPlate => Plates.Count > 1;

    internal int ActiveIndex(SceneSnapshot snapshot)
    {
        var plates = ReadPlates(snapshot);
        if (plates.Count == 0) return 0;
        if (snapshot.ProjectAuthority is { } authority)
        {
            var found = plates.FirstOrDefault(p => p.EntityId == authority.ActivePlateId);
            return found?.Index ?? 0;
        }
        var index = Volatile.Read(ref modelActivePlate);
        return index >= 0 && index < plates.Count ? index : 0;
    }

    /// <summary>Model mode with more than one plate (the input is imported with every plate, a slice keeps the active one).</summary>
    internal static bool IsModelMultiPlate(SceneSnapshot snapshot) => snapshot.ProjectAuthority is null && ReadPlates(snapshot).Count > 1;

    internal static IReadOnlyList<PlateView> ReadPlates(SceneSnapshot snapshot)
    {
        try
        {
            if (snapshot.ProjectAuthority is { } authority) return ProjectPlates(authority.Summary);
            if (snapshot.Geometry?.Json is not { ValueKind: JsonValueKind.Object } scene) return [];
            if (PlateList(scene) is not { } list) return [new PlateView(0, 0, "", false, 0, 0, [])];
            var plates = new List<PlateView>();
            foreach (var plate in list.EnumerateArray())
            {
                var members = plate.GetProperty("members").EnumerateArray()
                    .Select(m => new PlateMember(m.GetProperty("objectIndex").GetInt32(), m.GetProperty("instanceIndex").GetInt32())).ToArray();
                var origin = plate.GetProperty("origin");
                plates.Add(new(plates.Count, 0, plate.TryGetProperty("name", out var name) ? name.GetString() ?? "" : "",
                    plate.TryGetProperty("locked", out var locked) && locked.ValueKind == JsonValueKind.True, origin[0].GetDouble(), origin[1].GetDouble(), members));
            }
            return plates;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or IndexOutOfRangeException)
        { return []; }
    }

    /// <summary>The plates of a model scene; null when it has no plate layout.</summary>
    private static JsonElement? PlateList(JsonElement scene) => scene.TryGetProperty("plates", out var layout) && layout.ValueKind == JsonValueKind.Object
        && layout.TryGetProperty("plates", out var list) && list.ValueKind == JsonValueKind.Array && list.GetArrayLength() > 0 ? list : null;

    /// <summary>The index in <see cref="Plates"/> of the plate an instance is on; null when it is on none. A scene without a plate
    /// layout is one plate with everything on it.</summary>
    public int? PlateOfInstance(int objectIndex, int instanceIndex)
    {
        var snapshot = Document.Snapshot();
        if (snapshot.ProjectAuthority is null && snapshot.Geometry?.Json is { ValueKind: JsonValueKind.Object } scene && PlateList(scene) is null) return 0;
        return ReadPlates(snapshot).FirstOrDefault(p => p.Members.Contains(new PlateMember(objectIndex, instanceIndex)))?.Index;
    }

    private static IReadOnlyList<PlateView> ProjectPlates(JsonElement summary)
    {
        var objects = new Dictionary<ulong, (int Index, Dictionary<ulong, int> Instances)>();
        if (summary.TryGetProperty("objects", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            var o = 0;
            foreach (var obj in list.EnumerateArray())
            {
                var instances = new Dictionary<ulong, int>(); var i = 0;
                if (obj.TryGetProperty("instances", out var items)) foreach (var item in items.EnumerateArray()) instances[item.GetProperty("id").GetUInt64()] = i++;
                objects[obj.GetProperty("id").GetUInt64()] = (o++, instances);
            }
        }
        var plates = new List<PlateView>();
        foreach (var plate in summary.GetProperty("plates").EnumerateArray())
        {
            var members = new List<PlateMember>();
            foreach (var m in plate.GetProperty("members").EnumerateArray())
                if (objects.TryGetValue(m.GetProperty("objectId").GetUInt64(), out var obj) && obj.Instances.TryGetValue(m.GetProperty("instanceId").GetUInt64(), out var instance))
                    members.Add(new(obj.Index, instance));
            var origin = plate.GetProperty("origin");
            plates.Add(new(plates.Count, plate.GetProperty("id").GetUInt64(), plate.TryGetProperty("name", out var name) ? name.GetString() ?? "" : "",
                plate.TryGetProperty("locked", out var locked) && locked.ValueKind == JsonValueKind.True, origin[0].GetDouble(), origin[1].GetDouble(), members));
        }
        return plates;
    }

    /// <summary>Makes plate <paramref name="index"/> the active plate: complete projects select it natively, model mode records it.
    /// No scene revision changes and every plate keeps its slice result. Busy while slicing.</summary>
    public async Task<KernelResult> SelectPlateAsync(int index, CancellationToken ct = default)
    {
        TaskCompletionSource operation;
        lock (disposeGate)
        {
            if (disposal is not null || lifetime.IsCancellationRequested) return new(ErrorCode.WorkerExited);
            if (ct.IsCancellationRequested) return new(ErrorCode.Cancelled);
            operation = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ownedOperations.Add(operation);
        }
        var entered = false;
        var changed = false;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
            await sceneGate.WaitAsync(linked.Token); entered = true;
            if (IsSlicing) return new(ErrorCode.Busy);
            var snapshot = Document.Snapshot();
            var plates = ReadPlates(snapshot);
            if (index < 0 || index >= plates.Count) return new(ErrorCode.InvalidArgument, "Unknown plate.");
            if (index == ActiveIndex(snapshot)) return new(ErrorCode.Success);
            if (snapshot.ProjectAuthority is { } authority)
            {
                var plate = plates[index];
                var response = await worker.RequestAsync("project-select-plate",
                    new ProjectPlateRequest(SessionId, authority.AuthorityId, authority.NativeRevision, plate.EntityId), linked.Token);
                if (response.ErrorCode != ErrorCode.Success) return new(response.ErrorCode, response.Message);
                if (response.Data is not { ValueKind: JsonValueKind.Object } data || data.GetProperty("authorityId").GetGuid() != authority.AuthorityId
                    || data.GetProperty("nativeRevision").GetUInt64() != authority.NativeRevision || data.GetProperty("plateEntityId").GetUInt64() != plate.EntityId)
                    return new(ErrorCode.ProtocolMismatch, "Plate selection authority binding mismatch.");
                if (!Document.SelectProjectPlate(snapshot.Revision, authority, plate.EntityId))
                    return new(ErrorCode.Cancelled, "Scene changed while selecting the plate.");
            }
            else Volatile.Write(ref modelActivePlate, index);
            changed = true;
            return new(ErrorCode.Success);
        }
        catch (OperationCanceledException) { return new(ct.IsCancellationRequested ? ErrorCode.Cancelled : ErrorCode.WorkerExited); }
        catch (ObjectDisposedException ex) { return new(ErrorCode.WorkerExited, ex.Message); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        { return new(ErrorCode.ProtocolMismatch, ex.Message); }
        finally
        {
            if (entered) sceneGate.Release();
            lock (disposeGate) ownedOperations.Remove(operation);
            operation.TrySetResult();
            if (changed) ActivePlateChanged?.Invoke();
        }
    }

    // Number of <plate> records in a 3MF's Metadata/model_settings.config; 0 for other files.
    internal static int ThreeMfPlateCount(string? path)
    {
        if (path is null || !Path.GetExtension(path).Equals(".3mf", StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) return 0;
        try
        {
            using var zip = System.IO.Compression.ZipFile.OpenRead(path);
            if (zip.GetEntry("Metadata/model_settings.config") is not { Length: < 64 * 1024 * 1024 } settings) return 0;
            using var reader = new StreamReader(settings.Open());
            var xml = reader.ReadToEnd();
            var plates = 0;
            for (var i = xml.IndexOf("<plate>", StringComparison.Ordinal); i >= 0; i = xml.IndexOf("<plate>", i + 7, StringComparison.Ordinal)) plates++;
            return plates;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { return 0; }
    }

    /// <summary>The volume types the 3D view draws: model parts and the four modifier-like volumes (types 0..4).</summary>
    internal static bool IsDrawnVolumeType(int type) => type is >= 0 and <= 4;

    internal static int VolumeTypeOf(JsonElement volume) =>
        volume.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.Number && type.TryGetInt32(out var kind) ? kind : 0;

    // The open's mesh progress weighs a mesh by its copy's size (vertices + triangles); 0 when the summary has no counts.
    internal static double MeshWeight(JsonElement volume, string vertices = "vertex_count", string triangles = "triangle_count")
    {
        static double Count(JsonElement e, string key) =>
            e.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n) && n > 0 ? n : 0;
        return Count(volume, vertices) + Count(volume, triangles);
    }

    // Reads a worker mesh copy off the UI thread (the open animation keeps running).
    private static Task<MeshData> ReadMeshCopyAsync(string path, Action<double>? share) =>
        Task.Run(() => MeshExchange.Read(path, share is null ? null : (read, length) => share(OpenStageMeter.MeshReadShare(read, length))));

    private static List<double> PrintableVolumeWeights(JsonElement objects)
    {
        var weights = new List<double>();
        foreach (var obj in objects.EnumerateArray())
            if (obj.TryGetProperty("volumes", out var volumes) && volumes.ValueKind == JsonValueKind.Array)
                foreach (var volume in volumes.EnumerateArray())
                    if (volume.TryGetProperty("type", out var type) && type.TryGetInt32(out var kind) && kind == 0) weights.Add(MeshWeight(volume));
        return weights;
    }
}
