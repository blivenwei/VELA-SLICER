using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

// Mesh boolean panel logic without drawing: which mode a selection opens, the lists and their edits, the hints and the engine command.
// One undo step (model mode publishes the engine's owned 3MF, complete projects use restore points).

/// <summary>One object's parts, or whole objects.</summary>
public enum MeshBooleanTarget { None, Part, Object }

public enum MeshBooleanOperation { Union, Intersection, Difference }

/// <summary>A row of the panel's lists: a part (<see cref="Key"/> = part index) or an object (object index). <see cref="VolumeType"/> is
/// -1 for an object row; <see cref="HasNonEntity"/> marks an object with non-part components.</summary>
public sealed record MeshBooleanItem(int Key, string Name, int VolumeType, bool HasNonEntity, bool Entity);

/// <summary>What the panel sends: operation, mode, the part mode's object and instance, the lists and the three options.</summary>
public sealed record MeshBooleanCommand(MeshBooleanOperation Operation, MeshBooleanTarget Target, int ObjectIndex, int InstanceIndex,
    IReadOnlyList<int> A, IReadOnlyList<int> B, bool KeepOriginal, bool EntityOnly, bool KeepPaint);

/// <summary>The panel's lists: working list (union, intersection), lists A and B (difference) and the picked rows. Keys are part indices
/// (part mode) or object indices (object mode). Part mode starts with working = every part (entity parts first, then by id), A = the first,
/// B = the rest; object mode likewise with objects.</summary>
public sealed class MeshBooleanLists
{
    private readonly List<int> working = [], a = [], b = [];
    private readonly HashSet<int> picked = [];
    public IReadOnlyList<int> Working => working;
    public IReadOnlyList<int> A => a;
    public IReadOnlyList<int> B => b;
    public IReadOnlySet<int> Picked => picked;

    public MeshBooleanLists(IReadOnlyList<int> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        working.AddRange(items);
        if (working.Count == 0) return;
        a.Add(working[0]);
        b.AddRange(working.Skip(1));
    }

    public void Toggle(int key) { if (!picked.Remove(key)) picked.Add(key); }

    /// <summary>All picked → none, else all.</summary>
    public void ToggleAll(IReadOnlyList<int> list)
    {
        if (list.Count > 0 && list.All(picked.Contains)) foreach (var k in list) picked.Remove(k);
        else foreach (var k in list) picked.Add(k);
    }

    /// <summary>Picked rows of B, in B's order, to the end of A.</summary>
    public bool MoveToA() => Move(b, a);
    public bool MoveToB() => Move(a, b);
    public void Swap() { var t = a.ToArray(); a.Clear(); a.AddRange(b); b.Clear(); b.AddRange(t); }

    private bool Move(List<int> from, List<int> to)
    {
        var moving = from.Where(picked.Contains).ToArray();
        if (moving.Length == 0) return false;
        foreach (var k in moving) { if (!to.Contains(k)) to.Add(k); from.Remove(k); }
        return true;
    }

    /// <summary>The picked rows leave every list, unless that leaves union / intersection with fewer than two rows or the difference with an
    /// empty A or B; then nothing changes and the minimum's text comes back. Null when deleted.</summary>
    public string? DeletePicked(MeshBooleanOperation operation, MeshBooleanTarget target)
    {
        if (picked.Count == 0) return null;
        bool objects = target == MeshBooleanTarget.Object;
        if (operation == MeshBooleanOperation.Difference)
        {
            if (a.Count(k => !picked.Contains(k)) < 1 || b.Count(k => !picked.Contains(k)) < 1)
                return objects ? MeshBooleanText.MinObjectsDifference : MeshBooleanText.MinVolumesDifference;
        }
        else if (working.Count(k => !picked.Contains(k)) < 2)
            return operation == MeshBooleanOperation.Union
                ? objects ? MeshBooleanText.MinObjectsUnion : MeshBooleanText.MinVolumesUnion
                : objects ? MeshBooleanText.MinObjectsIntersection : MeshBooleanText.MinVolumesIntersection;
        working.RemoveAll(picked.Contains); a.RemoveAll(picked.Contains); b.RemoveAll(picked.Contains);
        picked.Clear();
        return null;
    }

    public bool ListsValid(MeshBooleanOperation operation) =>
        operation == MeshBooleanOperation.Difference ? a.Count > 0 && b.Count > 0 : working.Count >= 2;
}

/// <summary>The panel's and engine's English texts (Bambu Studio's msgids).</summary>
public static class MeshBooleanText
{
    public const string Title = "Mesh Boolean";
    public const string Union = "Union", Intersection = "Intersection", Difference = "Difference";
    public const string SelectedParts = "Selected Parts", SelectedObjects = "Selected Objects";
    public const string KeepOriginal = "Keep original models", KeepPaint = "Keep all painting", EntityOnly = "Entity Only";
    public const string KeepPaintTip = "Includes color, seam, support and fuzzy skin painting. If unchecked, all painting will be removed from the result.";
    public const string EntityOnlyTip = "Perform Boolean operations on entities only.";
    public const string NonPartTip = "This object contains non-part components.";
    public const string Execute = "Execute", Reset = "Reset";
    public const string MinVolumesUnion = "Union operation requires at least two volumes.";
    public const string MinVolumesIntersection = "Intersection operation requires at least two volumes.";
    public const string MinVolumesDifference = "Difference operation requires at least one volume in both A and B lists.";
    public const string MinObjectsUnion = "Union operation requires at least two objects.";
    public const string MinObjectsIntersection = "Intersection operation requires at least two objects.";
    public const string MinObjectsDifference = "Difference operation requires at least one object in both A and B lists.";
    public const string Failed = "Operation Failed.";
    public const string ObjectModeHint = "- Object mode: Please select at least two objects.";
    public const string PartModeHint = "- Part mode: Please select one object with at least two meshes.";
    public const string MoveToA = "Move to A", MoveToB = "Move to B", SwapLists = "Swap A and B", Delete = "Delete";
}

public sealed partial class EditorSession
{
    internal const string MeshBooleanSourceName = "mesh-boolean.3mf";

    public bool MeshBooleanServed => Document.Snapshot() is var s && s.Geometry is not null
        && EngineServes(s.ProjectAuthority is null ? MeshBooleanProtocol.Command : MeshBooleanProtocol.ProjectCommand);

    /// <summary>Object mode for two or more whole objects; part mode for one whole object or instance with at least two parts. While the
    /// panel is open (<paramref name="open"/>) part mode also takes parts of one object and instance. Instance is the part mode's instance
    /// (0 for an object row).</summary>
    public static (MeshBooleanTarget Target, int Object, int Instance, IReadOnlyList<int>? Parts) MeshBooleanMode(JsonElement? scene, SceneSelection selection, bool open = false)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (selection.IsEmpty || scene is not { ValueKind: JsonValueKind.Object } s || !s.TryGetProperty("objects", out var objects)
            || objects.ValueKind != JsonValueKind.Array) return (MeshBooleanTarget.None, -1, -1, null);
        var items = selection.Items;
        if (items.Any(x => x.ObjectIndex < 0 || x.ObjectIndex >= objects.GetArrayLength())) return (MeshBooleanTarget.None, -1, -1, null);
        int Volumes(int o) => objects[o].TryGetProperty("volumes", out var v) && v.ValueKind == JsonValueKind.Array ? v.GetArrayLength() : 0;
        var distinct = items.Select(x => x.ObjectIndex).Distinct().ToArray();
        if (items.Any(x => x.VolumeIndex >= 0))
        {
            if (!open || distinct.Length != 1 || items.Any(x => x.VolumeIndex < 0) || items.Select(x => x.InstanceIndex).Distinct().Count() != 1
                || Volumes(distinct[0]) < 2) return (MeshBooleanTarget.None, -1, -1, null);
            var parts = items.Select(x => x.VolumeIndex).Distinct().Where(v => v < Volumes(distinct[0])).ToArray();
            return parts.Length >= 2 ? (MeshBooleanTarget.Part, distinct[0], Math.Max(0, items[0].InstanceIndex), parts) : (MeshBooleanTarget.None, -1, -1, null);
        }
        bool Whole(int o)
        {
            var count = InstanceCount(scene, o);
            var chosen = items.Where(x => x.ObjectIndex == o).ToArray();
            return chosen.Any(x => x.InstanceIndex < 0) || count <= 1 || chosen.Select(x => x.InstanceIndex).Distinct().Count() == count;
        }
        if (distinct.Length >= 2)
            return distinct.All(Whole) ? (MeshBooleanTarget.Object, -1, -1, null) : (MeshBooleanTarget.None, -1, -1, null);
        var one = distinct[0];
        var instance = items[0].InstanceIndex;
        if (items.Length != 1 && !Whole(one)) return (MeshBooleanTarget.None, -1, -1, null);
        // While open, a part list may shrink to one row (after a union): the panel stays with its hint.
        return Volumes(one) >= (open ? 1 : 2) ? (MeshBooleanTarget.Part, one, items.Length == 1 && instance >= 0 ? instance : 0, null) : (MeshBooleanTarget.None, -1, -1, null);
    }

    /// <summary>The rows of the selection: part mode the parts (<paramref name="parts"/> or all), entity parts first, then by part id; object
    /// mode the selected objects in list order, each flagged when it has non-part components.</summary>
    public static IReadOnlyList<MeshBooleanItem> MeshBooleanItems(JsonElement? scene, SceneSelection selection, MeshBooleanTarget target, int objectIndex,
        IReadOnlyList<int>? parts = null)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (scene is not { ValueKind: JsonValueKind.Object } s || !s.TryGetProperty("objects", out var objects)) return [];
        static string Name(JsonElement e, string fallback) => e.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? fallback : fallback;
        static int Type(JsonElement v) => v.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.Number ? t.GetInt32() : 0;
        static ulong Id(JsonElement v) => v.TryGetProperty("volume_id", out var t) && t.TryGetUInt64(out var id) ? id
            : v.TryGetProperty("id", out t) && t.TryGetUInt64(out id) ? id : 0;
        if (target == MeshBooleanTarget.Part)
        {
            if (objectIndex < 0 || objectIndex >= objects.GetArrayLength()) return [];
            var volumes = objects[objectIndex].GetProperty("volumes");
            var keys = parts ?? Enumerable.Range(0, volumes.GetArrayLength()).ToArray();
            return keys.Where(k => k >= 0 && k < volumes.GetArrayLength())
                .Select(k => (k, v: volumes[k]))
                .OrderBy(t => Type(t.v) == 0 ? 0 : 1).ThenBy(t => Id(t.v)).ThenBy(t => t.k)
                .Select(t => new MeshBooleanItem(t.k, Name(t.v, "Part"), Type(t.v), false, Type(t.v) == 0)).ToArray();
        }
        if (target != MeshBooleanTarget.Object) return [];
        return selection.Items.Select(x => x.ObjectIndex).Distinct().Order().Where(o => o < objects.GetArrayLength()).Select(o =>
        {
            var obj = objects[o];
            var hasNonPart = obj.TryGetProperty("volumes", out var v) && v.EnumerateArray().Any(x => Type(x) != 0);
            var entity = !obj.TryGetProperty("volumes", out v) || v.EnumerateArray().Any(x => Type(x) == 0);
            return new MeshBooleanItem(o, Name(obj, "Object"), -1, hasNonPart, entity);
        }).ToArray();
    }

    /// <summary>The hint for the current lists, or null when they can run. With Entity Only only model parts count; an object row counts
    /// with its model parts.</summary>
    public static string? MeshBooleanHint(MeshBooleanOperation operation, MeshBooleanTarget target, MeshBooleanLists lists, IReadOnlyList<MeshBooleanItem> items,
        bool entityOnly)
    {
        ArgumentNullException.ThrowIfNull(lists);
        ArgumentNullException.ThrowIfNull(items);
        if (!lists.ListsValid(operation))
            return operation switch
            {
                MeshBooleanOperation.Union => MeshBooleanText.MinVolumesUnion,
                MeshBooleanOperation.Intersection => MeshBooleanText.MinVolumesIntersection,
                _ => MeshBooleanText.MinVolumesDifference,
            };
        bool Takes(int key) => items.FirstOrDefault(i => i.Key == key) is { } item && (!entityOnly || item.Entity);
        if (operation == MeshBooleanOperation.Difference)
            return lists.A.Any(Takes) && lists.B.Any(Takes) ? null : MeshBooleanText.MinVolumesDifference;
        var taking = lists.Working.Where(Takes).ToArray();
        // Object mode: an object row stands for its parts; one row with several parts is still fewer than two objects.
        if (target == MeshBooleanTarget.Object)
        {
            if (taking.Length < 2)
                return taking.Length == 1 && operation == MeshBooleanOperation.Intersection ? MeshBooleanText.MinObjectsIntersection
                    : operation == MeshBooleanOperation.Union ? MeshBooleanText.MinVolumesUnion : MeshBooleanText.MinVolumesIntersection;
            return null;
        }
        return taking.Length >= 2 ? null : operation == MeshBooleanOperation.Union ? MeshBooleanText.MinVolumesUnion : MeshBooleanText.MinVolumesIntersection;
    }

    /// <summary>Runs the panel's boolean. One undo step.</summary>
    public async Task<KernelResult> MeshBooleanAsync(MeshBooleanCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (ct.IsCancellationRequested) return new(ErrorCode.Cancelled);
        if (command.Target == MeshBooleanTarget.None || command.A.Count > MeshBooleanProtocol.MaximumItems || command.B.Count > MeshBooleanProtocol.MaximumItems)
            return new(ErrorCode.InvalidArgument, MeshBooleanText.Failed);
        var operation = command.Operation switch
        {
            MeshBooleanOperation.Union => "union",
            MeshBooleanOperation.Intersection => "intersection",
            _ => "difference",
        };
        var target = command.Target == MeshBooleanTarget.Object ? "object" : "part";
        var objectMode = command.Target == MeshBooleanTarget.Object;
        if (Document.Snapshot().ProjectAuthority is null)
            return await OwnedModelEditAsync(MeshBooleanProtocol.Command, MeshBooleanSourceName, "mesh boolean", new
            {
                operation, target, @object = objectMode ? -1 : command.ObjectIndex, instance = objectMode ? -1 : command.InstanceIndex,
                a = command.A.ToArray(), b = command.B.ToArray(), keepOriginal = command.KeepOriginal, entityOnly = command.EntityOnly, keepPaint = command.KeepPaint,
            }, ct);
        return await ChangeWithRestorePointsAsync((now, authority) =>
        {
            var objects = authority.Summary.GetProperty("objects");
            ulong objectId = 0, instanceId = 0;
            List<ulong> a = [], b = [];
            if (objectMode)
            {
                foreach (var (list, ids) in new[] { (command.A, a), (command.B, b) })
                    foreach (var o in list)
                    {
                        if (o < 0 || o >= objects.GetArrayLength()) return (null, null, new(ErrorCode.InvalidArgument, MeshBooleanText.Failed));
                        ids.Add(objects[o].GetProperty("id").GetUInt64());
                    }
            }
            else
            {
                if (command.ObjectIndex < 0 || command.ObjectIndex >= objects.GetArrayLength()) return (null, null, new(ErrorCode.InvalidArgument, MeshBooleanText.Failed));
                var obj = objects[command.ObjectIndex];
                var instances = obj.GetProperty("instances"); var volumes = obj.GetProperty("volumes");
                if (command.InstanceIndex < 0 || command.InstanceIndex >= instances.GetArrayLength()) return (null, null, new(ErrorCode.InvalidArgument, MeshBooleanText.Failed));
                objectId = obj.GetProperty("id").GetUInt64(); instanceId = instances[command.InstanceIndex].GetProperty("id").GetUInt64();
                foreach (var (list, ids) in new[] { (command.A, a), (command.B, b) })
                    foreach (var v in list)
                    {
                        if (v < 0 || v >= volumes.GetArrayLength()) return (null, null, new(ErrorCode.InvalidArgument, MeshBooleanText.Failed));
                        ids.Add(volumes[v].GetProperty("id").GetUInt64());
                    }
            }
            return (MeshBooleanProtocol.ProjectCommand, new ProjectMeshBooleanInput(SessionId, authority.AuthorityId, authority.NativeRevision,
                now.Revision, checked(now.Revision + 1), operation, target, objectId, instanceId, JsonSerializer.SerializeToElement(a),
                JsonSerializer.SerializeToElement(b), command.KeepOriginal, command.EntityOnly, command.KeepPaint), null);
        }, rebaseline: false, ct, reprojectGeometry: true);
    }
}
