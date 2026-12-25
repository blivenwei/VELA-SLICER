using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

/// <summary>What a plate's slice result was made from: a plate's result stays valid until its own input changes (editing
/// plate 3 leaves plates 1 and 2 sliced); equal fingerprints describe the same slice input.
/// A single plate keeps the strict rule of one result per scene revision. A model-mode plate of a multi-plate scene hashes the
/// plate, its member instances and objects (meshes by content, filaments, paint) and the whole global configuration. A complete
/// project plate uses the native authority version, the scene revision and the plate's own configuration.
/// Every fingerprint carries the Document's load generation, so a result never outlives the model it was sliced from.</summary>
internal static class PlateResultFingerprint
{
    // Content hash per mesh buffer: meshes are immutable and shared between scene revisions.
    private static readonly ConditionalWeakTable<MeshData, string> MeshHashes = new();
    private static readonly HashSet<string> NativeIds = new(StringComparer.Ordinal) { "object_id", "volume_id", "instance_id", "objectId", "instanceId", "id" };
    // The assembly view's positions are never sliced; they do not make a result stale.
    private static readonly HashSet<string> AssemblyKeys = new(StringComparer.Ordinal) { "assemble_transform", "offset_to_assembly", "assembleTransform", "offsetToAssembly" };

    internal static string Key(SceneSnapshot snapshot, PlateView plate) =>
        snapshot.ProjectAuthority is null ? "m" + plate.Index.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : "p" + plate.EntityId.ToString(System.Globalization.CultureInfo.InvariantCulture);

    internal static string Compute(SceneSnapshot snapshot, long loadGeneration, IReadOnlyList<PlateView> plates, int index)
    {
        var text = new StringBuilder(4096);
        text.Append("load ").Append(loadGeneration).Append('\n');
        if (snapshot.ProjectAuthority is { } authority)
        {
            var plate = index >= 0 && index < plates.Count ? plates[index] : null;
            var config = plate is null ? null : authority.Plates.FirstOrDefault(p => p.EntityId == plate.EntityId)?.ConfigurationJson;
            // The slice revision (an assembly view edit is never sliced); the native revision moves with every edit.
            text.Append("project ").Append(authority.AuthorityId).Append(' ')
                .Append(snapshot.SliceRevision).Append(" plate ").Append(plate?.EntityId).Append(" config ").Append(Sha(config ?? snapshot.ConfigurationJson));
            return Sha(text.ToString());
        }
        if (plates.Count <= 1 || index < 0 || index >= plates.Count)
        {
            text.Append("single ").Append(snapshot.SliceRevision);
            return Sha(text.ToString());
        }
        var view = plates[index];
        // Neither the plate count nor the lock state changes what a plate slices to: not part of the fingerprint.
        text.Append("plate ").Append(index).Append(" origin ").Append(Number(view.OriginX)).Append(',').Append(Number(view.OriginY))
            .Append(" name ").Append(view.Name).Append('\n');
        text.Append("config ").Append(Sha(PlateConfiguration(snapshot.ConfigurationJson, index))).Append('\n');
        var scene = snapshot.Geometry?.Json;
        if (scene is { ValueKind: JsonValueKind.Object } json && json.TryGetProperty("plates", out var layout) && layout.ValueKind == JsonValueKind.Object
            && layout.TryGetProperty("plates", out var list) && list.ValueKind == JsonValueKind.Array && index < list.GetArrayLength()
            && list[index].TryGetProperty("config", out var plateConfig))
            text.Append("plate-config ").Append(plateConfig.GetRawText()).Append('\n');
        var members = view.Members.OrderBy(m => m.ObjectIndex).ThenBy(m => m.InstanceIndex).ToArray();
        var objects = members.Select(m => m.ObjectIndex).Distinct().ToArray();
        JsonElement objectList = default;
        var hasObjects = scene is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("objects", out objectList) && objectList.ValueKind == JsonValueKind.Array;
        foreach (var o in objects)
        {
            text.Append("object ").Append(o).Append(' ');
            if (!hasObjects || o < 0 || o >= objectList.GetArrayLength()) { text.Append("missing\n"); continue; }
            var instances = members.Where(m => m.ObjectIndex == o).Select(m => m.InstanceIndex).ToHashSet();
            WriteCanonical(text, objectList[o], instances);
            text.Append('\n');
            foreach (var mesh in (snapshot.Geometry?.Meshes ?? []).Where(m => m.ObjectIndex == o).GroupBy(m => m.VolumeIndex).OrderBy(g => g.Key))
                text.Append(" mesh ").Append(mesh.Key).Append(' ').Append(MeshHash(mesh.First().Mesh)).Append('\n');
            if (snapshot.ObjectFilaments is { } filaments)
            {
                foreach (var assignment in filaments.Assignments.Where(a => a.ObjectIndex == o))
                    text.Append(" filament ").Append(assignment.VolumeIndex).Append('=').Append(assignment.Filament).Append('\n');
                foreach (var setting in filaments.Parameters.Where(a => a.ObjectIndex == o))
                    text.Append(" parameter ").Append(setting.VolumeIndex).Append(' ').Append(setting.Key).Append('=').Append(System.Text.Json.JsonSerializer.Serialize(setting.Value)).Append('\n');
            }
            if (snapshot.Paint is { } paint)
                foreach (var painted in paint.Volumes.Where(v => v.ObjectIndex == o))
                {
                    text.Append(" paint ").Append(painted.VolumeIndex).Append(' ').Append(painted.Target).Append(' ').Append(painted.TriangleCount).Append(' ');
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    foreach (var chunk in painted.Chunks) { hash.AppendData(BitConverter.GetBytes(chunk.Index)); hash.AppendData(chunk.Data); }
                    text.Append(Convert.ToHexStringLower(hash.GetHashAndReset())).Append('\n');
                }
        }
        return Sha(text.ToString());
    }

    // The object summary without native ids (a restarted engine numbers the model anew) and with only the plate's instances.
    private static void WriteCanonical(StringBuilder text, JsonElement value, IReadOnlySet<int>? instances = null)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                text.Append('{');
                foreach (var property in value.EnumerateObject())
                {
                    if (NativeIds.Contains(property.Name) || AssemblyKeys.Contains(property.Name)) continue;
                    text.Append(property.Name).Append(':');
                    if (instances is not null && property.Name == "instances" && property.Value.ValueKind == JsonValueKind.Array)
                    {
                        text.Append('[');
                        var i = 0;
                        foreach (var instance in property.Value.EnumerateArray())
                        {
                            if (instances.Contains(i)) { text.Append(i).Append('='); WriteCanonical(text, instance); text.Append(','); }
                            i++;
                        }
                        text.Append(']');
                    }
                    else WriteCanonical(text, property.Value);
                    text.Append(';');
                }
                text.Append('}');
                break;
            case JsonValueKind.Array:
                text.Append('[');
                foreach (var item in value.EnumerateArray()) { WriteCanonical(text, item); text.Append(','); }
                text.Append(']');
                break;
            default: text.Append(value.GetRawText()); break;
        }
    }

    internal static string MeshHash(MeshData mesh) => MeshHashes.GetValue(mesh, m =>
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(m.Vertices.AsSpan()));
        hash.AppendData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(m.Indices.AsSpan()));
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    });

    private static string Number(double value) => value.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
    private static string Sha(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    // One element per plate: a plate slices with its own tower corner only (D-TWC-009), so moving another plate's tower (a tower the
    // engine moved and the app wrote back, D-TWA-001 / D-TWC-002 / D-TWC-008) does not make this plate's result stale.
    private static readonly string[] PerPlateKeys = ["wipe_tower_x", "wipe_tower_y"];

    internal static string PlateConfiguration(string configurationJson, int index)
    {
        if (System.Text.Json.Nodes.JsonNode.Parse(configurationJson) is not System.Text.Json.Nodes.JsonObject config) return configurationJson;
        // Bookkeeping native recomputes on every edit (also on the tower write-back); it does not change the slice (OnlyTowerChanged).
        var changed = config.Remove("different_settings_to_system");
        foreach (var key in PerPlateKeys)
            if (config[key] is System.Text.Json.Nodes.JsonValue value && value.TryGetValue<string>(out var text) && text.Contains(',', StringComparison.Ordinal))
            {
                var items = text.Split(',');
                config[key] = index < items.Length ? items[index].Trim() : text;
                changed = true;
            }
        return changed ? config.ToJsonString() : configurationJson;
    }
}
