using Vela.Contracts;
namespace Vela.Application;

public sealed record ObjectFilamentAssignment(int ObjectIndex, int VolumeIndex, int Filament);
public sealed record ObjectParameterAssignment(int ObjectIndex, int VolumeIndex, string Key, string? Value);

public sealed class ObjectFilamentMap : IEquatable<ObjectFilamentMap>
{
    private readonly ObjectFilamentAssignment[] items;
    private readonly ObjectParameterAssignment[] parameters;
    public static ObjectFilamentMap Empty { get; } = new([]);
    private ObjectFilamentMap(ObjectFilamentAssignment[] items, ObjectParameterAssignment[]? parameters = null)
    { this.items = items; this.parameters = parameters ?? []; }
    public IReadOnlyList<ObjectFilamentAssignment> Assignments => items;
    public IReadOnlyList<ObjectParameterAssignment> Parameters => Array.AsReadOnly(parameters);
    public int Count => items.Length + parameters.Length;

    public int? Get(int objectIndex, int volumeIndex) =>
        items.FirstOrDefault(x => x.ObjectIndex == objectIndex && x.VolumeIndex == volumeIndex)?.Filament;

    /// <summary>One entry, nothing else. Which parts an object's filament clears is the engine's rule: the table never works it out,
    /// it takes the result from the engine's reply (EditorSession.FilamentsFromReply; D-PRJ-004 15.7).</summary>
    public ObjectFilamentMap With(int objectIndex, int volumeIndex, int filament)
    {
        if (objectIndex < 0 || volumeIndex < -1 || filament < (volumeIndex < 0 ? 1 : 0)) throw new ArgumentOutOfRangeException(nameof(filament));
        var next = items.Where(x => x.ObjectIndex != objectIndex || x.VolumeIndex != volumeIndex)
            .Append(new(objectIndex, volumeIndex, filament))
            .OrderBy(x => x.ObjectIndex).ThenBy(x => x.VolumeIndex).ToArray();
        return new(next, parameters);
    }

    /// <summary>Replaces every filament entry of one object by <paramref name="entries"/> (part index, -1 the object itself; filament,
    /// 0 on a part: no filament of its own).</summary>
    public ObjectFilamentMap WithObject(int objectIndex, IEnumerable<(int VolumeIndex, int Filament)> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var own = entries.Select(x => new ObjectFilamentAssignment(objectIndex, x.VolumeIndex, x.Filament)).ToArray();
        if (objectIndex < 0 || own.Any(x => x.VolumeIndex < -1 || x.Filament < (x.VolumeIndex < 0 ? 1 : 0))
            || own.GroupBy(x => x.VolumeIndex).Any(g => g.Count() > 1)) throw new ArgumentOutOfRangeException(nameof(entries));
        var next = items.Where(x => x.ObjectIndex != objectIndex).Concat(own)
            .OrderBy(x => x.ObjectIndex).ThenBy(x => x.VolumeIndex).ToArray();
        return new(next, parameters);
    }

    public ObjectFilamentMap WithParameters(int objectIndex, int volumeIndex, IReadOnlyDictionary<string, string?> edits)
    {
        if (objectIndex < 0 || volumeIndex < -1 || edits.ContainsKey("extruder")) throw new ArgumentOutOfRangeException(nameof(objectIndex));
        var next = parameters.Where(x => x.ObjectIndex != objectIndex || x.VolumeIndex != volumeIndex || !edits.ContainsKey(x.Key))
            .Concat(edits.Select(x => new ObjectParameterAssignment(objectIndex, volumeIndex, x.Key, x.Value)))
            .OrderBy(x => x.ObjectIndex).ThenBy(x => x.VolumeIndex).ThenBy(x => x.Key, StringComparer.Ordinal).ToArray();
        return new(items, next);
    }

    public IReadOnlyList<ObjectConfigEdit> ToEdits() => items.Select(x => new ObjectConfigEdit(x.ObjectIndex, x.VolumeIndex,
        new Dictionary<string, string> { ["extruder"] = x.Filament.ToString(System.Globalization.CultureInfo.InvariantCulture) }))
        .Concat(parameters.GroupBy(x => (x.ObjectIndex, x.VolumeIndex)).Select(g => new ObjectConfigEdit(g.Key.ObjectIndex, g.Key.VolumeIndex,
            g.ToDictionary(x => x.Key, x => x.Value!, StringComparer.Ordinal)))).ToArray();

    public bool Equals(ObjectFilamentMap? other) => other is not null && items.SequenceEqual(other.items) && parameters.SequenceEqual(other.parameters);
    public override bool Equals(object? obj) => Equals(obj as ObjectFilamentMap);
    public override int GetHashCode() => parameters.Aggregate(items.Aggregate(items.Length, (hash, item) => HashCode.Combine(hash, item)), (hash, item) => HashCode.Combine(hash, item));
}

public sealed partial class SceneDocument
{
    internal void SetObjectFilaments(ObjectFilamentMap filaments, SceneGeometry geometry)
    {
        ArgumentNullException.ThrowIfNull(filaments);
        var owned = FreezeGeometry(geometry);
        lock (sync) { EnsureEditable(); Commit(current with { ObjectFilaments = filaments, Geometry = owned }); }
    }

    /// <summary>One undoable step after an append: the owned single source (the geometry-only 3MF of the whole scene) and the new
    /// geometry. Project path, configuration, presets and the filament map stay (existing object indices are stable).</summary>
    internal void AppendModel(string kernelInputPath, SceneGeometry geometry, ProjectPipelineIdentity inputIdentity, PaintMap? paint, PaintMap? effectivePaint = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kernelInputPath);
        ArgumentNullException.ThrowIfNull(inputIdentity);
        var owned = FreezeGeometry(geometry);
        lock (sync) { EnsureEditable(); Commit(current with { KernelInputPath = kernelInputPath, Geometry = owned, InputIdentity = inputIdentity, Paint = paint, EffectivePaint = effectivePaint }); }
    }

    /// <summary>One undoable step after an arrange: the owned single source holding the arranged model and the moved geometry.
    /// Everything else (presets, filament map, paint) stays, the configuration too unless the edit brings its own
    /// (<paramref name="configurationJson"/>: a deleted plate takes its tower position along).</summary>
    internal void ArrangeModel(string kernelInputPath, SceneGeometry geometry, ProjectPipelineIdentity inputIdentity, string? configurationJson = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kernelInputPath);
        ArgumentNullException.ThrowIfNull(inputIdentity);
        var owned = FreezeGeometry(geometry);
        lock (sync)
        {
            EnsureEditable();
            Commit(current with { KernelInputPath = kernelInputPath, Geometry = owned, InputIdentity = inputIdentity, ConfigurationJson = configurationJson ?? current.ConfigurationJson });
        }
    }

    /// <summary>One undoable step after a move / rotate / scale: the owned single source holding the edited model and the moved
    /// geometry; everything else stays.</summary>
    internal void TransformModel(string kernelInputPath, SceneGeometry geometry, ProjectPipelineIdentity inputIdentity) => ArrangeModel(kernelInputPath, geometry, inputIdentity);
}
