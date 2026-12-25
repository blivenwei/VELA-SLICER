using System.Collections.Immutable;
using System.Text.Json;
using Vela.Contracts;

namespace Vela.Application;

/// <summary>A click selects whole instances; Alt+click or a part row of the object list selects single parts.</summary>
public enum SelectionMode { Instance, Volume }

/// <summary>One selected thing in scene summary indices: an instance (VolumeIndex -1), every instance of an object
/// (InstanceIndex -1) or one part of an instance. ObjectId is the native object id at selection time, so a later scene whose
/// object at that index is another object drops the item; null when the scene has no ids.</summary>
public readonly record struct SelectionItem(int ObjectIndex, int InstanceIndex, int VolumeIndex, ulong? ObjectId = null)
{
    public bool Matches(RenderMesh mesh) => mesh.ObjectIndex == ObjectIndex
        && (InstanceIndex < 0 || mesh.InstanceIndex == InstanceIndex) && (VolumeIndex < 0 || mesh.VolumeIndex == VolumeIndex);
    internal bool SameTarget(SelectionItem other) => ObjectIndex == other.ObjectIndex && InstanceIndex == other.InstanceIndex && VolumeIndex == other.VolumeIndex;
}

/// <summary>The scene selection (Application state: the viewport draws it, the object list mirrors it). Immutable.</summary>
public sealed record SceneSelection(SelectionMode Mode, ImmutableArray<SelectionItem> Items)
{
    public static SceneSelection Empty { get; } = new(SelectionMode.Instance, []);
    public bool IsEmpty => Items.IsEmpty;
    public bool Contains(RenderMesh mesh) => Items.Any(item => item.Matches(mesh));
    public IReadOnlySet<int> Objects => Items.Select(x => x.ObjectIndex).ToHashSet();
    /// <summary>The same things are selected; the native ids, which an edit renews, are not compared.</summary>
    public bool SameTargets(SceneSelection other) => Mode == other.Mode && Items.Length == other.Items.Length && Items.Zip(other.Items).All(x => x.First.SameTarget(x.Second));

    internal static ulong? ObjectIdOf(JsonElement? scene, int objectIndex)
    {
        if (scene is not { ValueKind: JsonValueKind.Object } summary || !summary.TryGetProperty("objects", out var objects)
            || objects.ValueKind != JsonValueKind.Array || objectIndex < 0 || objectIndex >= objects.GetArrayLength()) return null;
        var obj = objects[objectIndex];
        return (obj.TryGetProperty("object_id", out var id) || obj.TryGetProperty("id", out id)) && id.TryGetUInt64(out var value) ? value : null;
    }

    internal SceneSelection Prune(SceneGeometry? geometry)
    {
        if (IsEmpty) return this;
        if (geometry is null) return Empty;
        var kept = Items.Where(item => (item.ObjectId is not { } id || ObjectIdOf(geometry.Json, item.ObjectIndex) is not { } now || now == id)
            && geometry.Meshes.Any(item.Matches)).ToImmutableArray();
        return kept.Length == Items.Length ? this : kept.IsEmpty ? Empty : this with { Items = kept };
    }
}
