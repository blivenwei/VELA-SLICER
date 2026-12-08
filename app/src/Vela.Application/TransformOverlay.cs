using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Contracts;
namespace Vela.Application;

/// <summary>A pending transform key: object, instance (0 for a part: a part's matrix is shared by the object's instances) and
/// part (-1 for an instance matrix).</summary>
public readonly record struct TransformKey(int Object, int Instance, int Volume)
{
    public static TransformKey Of(TransformEdit edit) => new(edit.ObjectIndex, edit.VolumeIndex < 0 ? edit.InstanceIndex : 0, edit.VolumeIndex);
}

public sealed record TransformTarget(ImmutableArray<double> Transform, ulong? ObjectId, ulong? PartId);

/// <summary>Move / rotate / scale held by the application until they are synchronised with the engine: the confirmed scene
/// ("base") with these targets in it is what is shown.</summary>
public static class TransformOverlay
{
    public static ImmutableDictionary<TransformKey, TransformTarget> Empty { get; } = ImmutableDictionary<TransformKey, TransformTarget>.Empty;

    private static bool TryRow(JsonElement scene, TransformKey key, out JsonElement obj, out JsonElement row)
    {
        obj = row = default;
        if (scene.ValueKind != JsonValueKind.Object || !scene.TryGetProperty("objects", out var objects) || objects.ValueKind != JsonValueKind.Array
            || key.Object < 0 || key.Object >= objects.GetArrayLength()) return false;
        obj = objects[key.Object];
        var list = key.Volume < 0 ? "instances" : "volumes";
        var index = key.Volume < 0 ? key.Instance : key.Volume;
        if (!obj.TryGetProperty(list, out var rows) || rows.ValueKind != JsonValueKind.Array || index < 0 || index >= rows.GetArrayLength()) return false;
        row = rows[index];
        return true;
    }

    private static ulong? Id(JsonElement item, string modelName) =>
        (item.TryGetProperty(modelName, out var id) || item.TryGetProperty("id", out id)) && id.ValueKind == JsonValueKind.Number && id.TryGetUInt64(out var value) ? value : null;

    public static bool TryIds(JsonElement scene, TransformKey key, out ulong? objectId, out ulong? partId)
    {
        objectId = partId = null;
        if (!TryRow(scene, key, out var obj, out var row)) return false;
        objectId = Id(obj, "object_id");
        partId = Id(row, key.Volume < 0 ? "instance_id" : "volume_id");
        return true;
    }

    public static double[]? Matrix(JsonElement scene, TransformKey key)
    {
        if (!TryRow(scene, key, out _, out var row) || !row.TryGetProperty("transform", out var t) || t.ValueKind != JsonValueKind.Array || t.GetArrayLength() != 16) return null;
        var values = new double[16]; var i = 0;
        foreach (var x in t.EnumerateArray()) { if (!x.TryGetDouble(out var d) || !double.IsFinite(d)) return null; values[i++] = d; }
        return values;
    }

    public static bool Matches(JsonElement scene, TransformKey key, TransformTarget target)
    {
        if (!TryIds(scene, key, out var objectId, out var partId)) return false;
        return (target.ObjectId is null || objectId is null || target.ObjectId == objectId) && (target.PartId is null || partId is null || target.PartId == partId);
    }

    /// <summary>The targets that still name their rows in <paramref name="scene"/>; the others are dropped (a missed synchronisation
    /// before a topology change) and reported through <paramref name="dropped"/>.</summary>
    public static ImmutableDictionary<TransformKey, TransformTarget> Valid(JsonElement scene, ImmutableDictionary<TransformKey, TransformTarget> overlay, out int dropped)
    {
        dropped = 0;
        if (overlay.IsEmpty) return overlay;
        var builder = overlay.ToBuilder();
        foreach (var (key, target) in overlay)
            if (!Matches(scene, key, target)) { builder.Remove(key); dropped++; }
        return dropped == 0 ? overlay : builder.ToImmutable();
    }

    public static TransformTarget Target(JsonElement scene, TransformKey key, IReadOnlyList<double> transform)
    {
        TryIds(scene, key, out var objectId, out var partId);
        return new([.. transform], objectId, partId);
    }

    public static JsonElement Apply(JsonElement scene, ImmutableDictionary<TransformKey, TransformTarget> overlay)
    {
        if (overlay.IsEmpty) return scene;
        var json = JsonNode.Parse(scene.GetRawText())!;
        foreach (var (key, target) in overlay)
        {
            if (!Matches(scene, key, target)) continue;
            var row = key.Volume < 0 ? json["objects"]?[key.Object]?["instances"]?[key.Instance] : json["objects"]?[key.Object]?["volumes"]?[key.Volume];
            if (row is JsonObject o) o["transform"] = JsonSerializer.SerializeToNode(target.Transform.ToArray());
        }
        return JsonSerializer.SerializeToElement(json);
    }

    public static IReadOnlyList<TransformEdit> Edits(ImmutableDictionary<TransformKey, TransformTarget> overlay) =>
        overlay.OrderBy(x => x.Key.Object).ThenBy(x => x.Key.Volume).ThenBy(x => x.Key.Instance)
            .Select(x => new TransformEdit(x.Key.Object, x.Key.Instance, x.Key.Volume, x.Value.Transform.ToArray())).ToArray();

    public static ImmutableDictionary<TransformKey, TransformTarget> Prune(JsonElement scene, ImmutableDictionary<TransformKey, TransformTarget> overlay)
    {
        var kept = overlay.Where(x => Matrix(scene, x.Key) is not { } m || !m.AsSpan().SequenceEqual(x.Value.Transform.AsSpan())).ToImmutableDictionary(x => x.Key, x => x.Value);
        return kept.Count == overlay.Count ? overlay : kept.IsEmpty ? Empty : kept;
    }

    internal static bool Same(TransformTarget a, TransformTarget b) => a.Transform.SequenceEqual(b.Transform);

    /// <summary>What stays pending after <paramref name="sent"/> was published: what changed meanwhile, and, for a sent key undone
    /// meanwhile, its matrix in the scene before the synchronisation.</summary>
    public static ImmutableDictionary<TransformKey, TransformTarget> Remaining(ImmutableDictionary<TransformKey, TransformTarget> current,
        ImmutableDictionary<TransformKey, TransformTarget> sent, JsonElement sceneBefore)
    {
        var builder = Empty.ToBuilder();
        foreach (var (key, target) in current)
            if (!sent.TryGetValue(key, out var was) || !Same(was, target)) builder[key] = target;
        foreach (var (key, target) in sent)
            if (!current.ContainsKey(key) && Matrix(sceneBefore, key) is { } before) builder[key] = target with { Transform = [.. before] };
        return builder.ToImmutable();
    }
}
