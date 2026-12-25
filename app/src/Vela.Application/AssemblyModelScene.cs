using System.Buffers;
using System.Text.Json;
using Vela.Contracts;

namespace Vela.Application;

/// <summary>One part of the assembly model and the prepare part it comes from (-1 when the prepare model no longer has it).
/// <see cref="SourceGuid"/> is the part GUID (empty when the engine gives none): the explosion plan names its pieces by it.</summary>
public sealed record AssemblyPart(int Object, int Volume, ulong ObjectId, ulong VolumeId, int SourceObject, int SourceVolume, int Type, int Extruder, string SourceGuid = "");

/// <summary>The engine's independent assembly model as a scene the assembly view and its tools read like the prepare scene: ids and
/// transforms in <see cref="Json"/> are the assembly's, <see cref="Meshes"/> draws every model part of every assembly instance with
/// the shared mesh of its source prepare part, in the colour of its own filament.</summary>
public sealed record AssemblyModelScene(JsonElement Json, IReadOnlyList<RenderMesh> Meshes, IReadOnlyList<AssemblyPart> Parts)
{
    /// <summary>The project's explosion plan as stored (JSON text); null without one.</summary>
    public string? ExplosionPlanText { get; init; }

    /// <summary>The stored plan read and matched to this model's objects; null without a plan and for one that cannot be used
    /// (<see cref="ExplosionPlanRefusal"/> then says why).</summary>
    public ResolvedExplosionPlan? ExplosionPlan { get; init; }

    public string? ExplosionPlanRefusal { get; init; }

    public AssemblyPart? Part(int objectIndex, int volumeIndex) => Parts.FirstOrDefault(p => p.Object == objectIndex && p.Volume == volumeIndex);

    public IEnumerable<int> ObjectsFrom(int sourceObject) => Parts.Where(p => p.SourceObject == sourceObject).Select(p => p.Object).Distinct().Order();

    public int InstanceCount(int objectIndex) =>
        Json.GetProperty("objects") is var objects && objectIndex >= 0 && objectIndex < objects.GetArrayLength() ? objects[objectIndex].GetProperty("instances").GetArrayLength() : 0;

    public static JsonElement? Section(JsonElement? summary) =>
        summary is { ValueKind: JsonValueKind.Object } s && s.TryGetProperty("assembly", out var a) && a.ValueKind == JsonValueKind.Object
        && a.TryGetProperty("objects", out var o) && o.ValueKind == JsonValueKind.Array ? a : null;

    private static ulong? Id(JsonElement e, string snake) =>
        e.TryGetProperty(snake, out var a) && a.TryGetUInt64(out var x) ? x : e.TryGetProperty("id", out var b) && b.TryGetUInt64(out var y) ? y : null;

    private static bool Get(JsonElement e, string snake, string camel, out JsonElement value) => e.TryGetProperty(snake, out value) || e.TryGetProperty(camel, out value);

    /// <summary>Builds the assembly scene of <paramref name="prepare"/>; null without an <c>assembly</c> section.</summary>
    public static AssemblyModelScene? Build(SceneGeometry? prepare, Func<int, uint> color)
    {
        if (prepare is null || Section(prepare.Json) is not { } assembly) return null;
        var sources = new Dictionary<(ulong, ulong), (int Object, int Volume)>();
        if (prepare.Json.TryGetProperty("objects", out var prepareObjects) && prepareObjects.ValueKind == JsonValueKind.Array)
        {
            var o = 0;
            foreach (var obj in prepareObjects.EnumerateArray())
            {
                if (Id(obj, "object_id") is { } oid && obj.TryGetProperty("volumes", out var vols))
                {
                    var v = 0;
                    foreach (var vol in vols.EnumerateArray()) { if (Id(vol, "volume_id") is { } vid) sources.TryAdd((oid, vid), (o, v)); v++; }
                }
                o++;
            }
        }
        var meshBySource = new Dictionary<(int, int), MeshData>();
        foreach (var m in prepare.Meshes) meshBySource.TryAdd((m.ObjectIndex, m.VolumeIndex), m.Mesh);

        var buffer = new ArrayBufferWriter<byte>();
        var meshes = new List<RenderMesh>();
        var parts = new List<AssemblyPart>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteStartArray("objects");
            var oi = 0;
            foreach (var ao in assembly.GetProperty("objects").EnumerateArray())
            {
                w.WriteStartObject();
                var objectId = Id(ao, "object_id") ?? 0;
                w.WriteNumber("object_id", objectId);
                w.WriteString("name", ao.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() : "");
                var instances = new List<(double[] Matrix, double[] Offset)>();
                w.WriteStartArray("instances");
                foreach (var ai in ao.GetProperty("instances").EnumerateArray())
                {
                    var matrix = Get(ai, "assemble_transform", "assembleTransform", out var t) ? Matrix(t) : Identity();
                    var offset = Get(ai, "offset_to_assembly", "offsetToAssembly", out var off) && off.GetArrayLength() == 3 ? off.EnumerateArray().Select(x => x.GetDouble()).ToArray() : new double[3];
                    instances.Add((matrix, offset));
                    w.WriteStartObject();
                    w.WriteNumber("instance_id", Id(ai, "instance_id") ?? 0);
                    WriteArray(w, "transform", matrix);
                    WriteArray(w, "assemble_transform", matrix);
                    WriteArray(w, "offset_to_assembly", offset);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteStartArray("volumes");
                var vi = 0;
                foreach (var av in ao.GetProperty("volumes").EnumerateArray())
                {
                    var matrix = Get(av, "assemble_transform", "assembleTransform", out var t) ? Matrix(t) : Identity();
                    var type = av.TryGetProperty("type", out var ty) && ty.TryGetInt32(out var tv) ? tv : 0;
                    var extruder = av.TryGetProperty("extruder", out var ex) && ex.TryGetInt32(out var e) ? e : 1;
                    var so = Get(av, "source_object_id", "sourceObjectId", out var sov) && sov.TryGetUInt64(out var sox) ? sox : 0;
                    var sv = Get(av, "source_volume_id", "sourceVolumeId", out var svv) && svv.TryGetUInt64(out var svx) ? svx : 0;
                    var source = sources.TryGetValue((so, sv), out var at) ? at : (-1, -1);
                    var volumeId = Id(av, "volume_id") ?? 0;
                    var guid = Get(av, "source_guid", "sourceGuid", out var sg) && sg.ValueKind == JsonValueKind.String ? sg.GetString()! : "";
                    parts.Add(new(oi, vi, objectId, volumeId, source.Item1, source.Item2, type, extruder, guid));
                    w.WriteStartObject();
                    w.WriteNumber("volume_id", volumeId);
                    w.WriteString("name", av.TryGetProperty("name", out var vn) && vn.ValueKind == JsonValueKind.String ? vn.GetString() : "");
                    w.WriteNumber("type", type);
                    w.WriteNumber("extruder", extruder);
                    w.WriteBoolean("printable", !av.TryGetProperty("printable", out var pr) || pr.ValueKind != JsonValueKind.False);
                    WriteArray(w, "transform", matrix);
                    WriteArray(w, "assemble_transform", matrix);
                    w.WriteNumber("source_object_index", source.Item1);
                    w.WriteNumber("source_volume_index", source.Item2);
                    w.WriteEndObject();
                    // The assembly canvas loads the model parts only.
                    if (type == 0 && meshBySource.TryGetValue(source, out var mesh))
                        for (var ii = 0; ii < instances.Count; ii++)
                            meshes.Add(new RenderMesh(mesh, ModelTransforms.Multiply(instances[ii].Matrix, matrix).Select(x => (float)x).ToArray(),
                                color(Math.Max(0, extruder - 1)), Math.Max(0, extruder - 1)) { ObjectIndex = oi, InstanceIndex = ii, VolumeIndex = vi, VolumeType = type });
                    vi++;
                }
                w.WriteEndArray();
                w.WriteEndObject();
                oi++;
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        using var doc = JsonDocument.Parse(buffer.WrittenMemory);
        var scene = new AssemblyModelScene(doc.RootElement.Clone(), meshes.AsReadOnly(), parts.AsReadOnly());
        if (!Get(assembly, "explosion_plan", "explosionPlan", out var stored) || stored.ValueKind == JsonValueKind.Null) return scene;
        var plan = AssemblyExplosionPlan.Read(stored, out var refusal);
        return scene with { ExplosionPlanText = stored.GetRawText(), ExplosionPlan = plan?.Resolve(scene.Parts), ExplosionPlanRefusal = refusal };
    }

    private static double[] Identity() => [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];

    private static double[] Matrix(JsonElement e)
    {
        var m = e.EnumerateArray().Select(x => x.GetDouble()).ToArray();
        if (m.Length != 16 || m.Any(x => !double.IsFinite(x))) throw new InvalidDataException("Invalid assembly matrix.");
        return m;
    }

    private static void WriteArray(Utf8JsonWriter w, string name, IEnumerable<double> values)
    {
        w.WriteStartArray(name);
        foreach (var x in values) w.WriteNumberValue(x);
        w.WriteEndArray();
    }
}
