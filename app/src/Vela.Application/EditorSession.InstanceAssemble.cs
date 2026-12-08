using System.Collections.Immutable;
using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

// Instance split: a whole object (or all its instances) becomes one object per instance, otherwise the selected instances move into one new
// object; the last new object is selected. Assemble: two or more object / instance rows without a cut object are merged into one
// multi-part object named "Assembly", which is then selected. Both are one undo step (model mode publishes the engine's owned 3MF,
// complete projects go through restore points).
public sealed partial class EditorSession
{
    internal const string InstancesSplitSourceName = "instances-to-objects.3mf";
    internal const string AssembledSourceName = "assemble.3mf";

    public bool InstanceSplitServed => Document.Snapshot() is var s && s.Geometry is not null
        && EngineServes(s.ProjectAuthority is null ? InstanceSplitProtocol.Command : InstanceSplitProtocol.ProjectCommand);

    public bool AssembleServed => Document.Snapshot() is var s && s.Geometry is not null
        && EngineServes(s.ProjectAuthority is null ? AssembleProtocol.Command : AssembleProtocol.ProjectCommand);

    public static int InstanceCount(JsonElement? scene, int objectIndex) =>
        scene is { ValueKind: JsonValueKind.Object } s && s.TryGetProperty("objects", out var objects) && objects.ValueKind == JsonValueKind.Array
        && objectIndex >= 0 && objectIndex < objects.GetArrayLength() && objects[objectIndex].TryGetProperty("instances", out var instances)
        && instances.ValueKind == JsonValueKind.Array ? instances.GetArrayLength() : 0;

    /// <summary>The one object the selection touches and the selected instances ([] = the whole object). Null unless the object has
    /// more than one instance and every item is an object or instance item.</summary>
    public static (int Object, IReadOnlyList<int> Instances)? InstanceSplitTarget(JsonElement? scene, SceneSelection selection)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (selection.IsEmpty || selection.Items.Any(x => x.VolumeIndex >= 0)) return null;
        var o = selection.Items[0].ObjectIndex;
        if (selection.Items.Any(x => x.ObjectIndex != o)) return null;
        var count = InstanceCount(scene, o);
        if (count < 2) return null;
        if (selection.Items.Any(x => x.InstanceIndex < 0)) return (o, []);
        var instances = selection.Items.Select(x => x.InstanceIndex).Where(i => i < count).Distinct().Order().ToArray();
        return instances.Length == 0 ? null : (o, instances.Length == count ? [] : instances);
    }

    /// <summary>Whether the whole object is selected ("Set as individual objects" label).</summary>
    public static bool InstanceSplitWhole(JsonElement? scene, SceneSelection selection) =>
        InstanceSplitTarget(scene, selection) is { Instances.Count: 0 };

    /// <summary>More than one item, every item an object or instance, no item of a cut object, and no object with decals
    /// (the engine refuses them; <paramref name="hasDecals"/> tells).</summary>
    public static bool CanAssemble(JsonElement? scene, SceneSelection selection, Func<int, bool>? hasDecals = null)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (selection.Items.Length < 2 || selection.Items.Any(x => x.VolumeIndex >= 0)) return false;
        var objects = selection.Items.Select(x => x.ObjectIndex).Distinct().ToArray();
        return !objects.Any(o => IsCutObject(scene, o) || hasDecals?.Invoke(o) == true || InstanceCount(scene, o) == 0);
    }

    /// <summary>The assemble targets in the list's order: an object item, or an instance item of a single-instance object, is the object
    /// row (instance -1); other instance items stay.</summary>
    public static IReadOnlyList<(int Object, int Instance)> AssembleTargets(JsonElement? scene, SceneSelection selection)
    {
        ArgumentNullException.ThrowIfNull(selection);
        return selection.Items.Select(x => (x.ObjectIndex, x.InstanceIndex >= 0 && InstanceCount(scene, x.ObjectIndex) > 1 ? x.InstanceIndex : -1))
            .Distinct().OrderBy(t => t.Item1).ThenBy(t => t.Item2).ToArray();
    }

    // ---- instance split ----

    public async Task<KernelResult> SplitInstancesAsync(CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return new(ErrorCode.Cancelled);
        var scene = Document.Snapshot().Geometry?.Json;
        if (InstanceSplitTarget(scene, Selection) is not { } target || target.Instances.Count > InstanceSplitProtocol.MaximumInstances)
            return new(ErrorCode.InvalidArgument, "Set as an individual object does not apply to the selection.");
        KernelResult result;
        if (Document.Snapshot().ProjectAuthority is null)
            result = await OwnedModelEditAsync(InstanceSplitProtocol.Command, InstancesSplitSourceName, "instance split",
                new { @object = target.Object, instances = target.Instances.ToArray() }, ct);
        else
        {
            result = await ChangeWithRestorePointsAsync((now, authority) =>
            {
                var objects = authority.Summary.GetProperty("objects");
                if (target.Object >= objects.GetArrayLength()) return (null, null, new(ErrorCode.InvalidArgument, "Instance split target outside model"));
                var instances = objects[target.Object].GetProperty("instances");
                if (target.Instances.Any(i => i >= instances.GetArrayLength())) return (null, null, new(ErrorCode.InvalidArgument, "Instance split target outside model"));
                var ids = target.Instances.Select(i => instances[i].GetProperty("id").GetUInt64()).ToArray();
                return (InstanceSplitProtocol.ProjectCommand, new ProjectInstancesToObjectsInput(SessionId, authority.AuthorityId, authority.NativeRevision,
                    now.Revision, checked(now.Revision + 1), objects[target.Object].GetProperty("id").GetUInt64(), JsonSerializer.SerializeToElement(ids)), null);
            }, rebaseline: false, ct, reprojectGeometry: true);
        }
        if (result.IsSuccess) SelectLastObject();
        return result;
    }

    // ---- assemble ----

    public async Task<KernelResult> AssembleAsync(string name, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (ct.IsCancellationRequested) return new(ErrorCode.Cancelled);
        var scene = Document.Snapshot().Geometry?.Json;
        var selection = Selection;
        if (!CanAssemble(scene, selection, o => DecalScene.Object(o) is not null))
            return new(ErrorCode.InvalidArgument, "Assemble does not apply to the selection.");
        var targets = AssembleTargets(scene, selection);
        if (targets.Count < 2 || targets.Count > AssembleProtocol.MaximumTargets) return new(ErrorCode.InvalidArgument, "Assemble does not apply to the selection.");
        KernelResult result;
        if (Document.Snapshot().ProjectAuthority is null)
            result = await OwnedModelEditAsync(AssembleProtocol.Command, AssembledSourceName, "assemble",
                new { targets = targets.Select(t => new { @object = t.Object, instance = t.Instance }).ToArray(), name }, ct);
        else
        {
            result = await ChangeWithRestorePointsAsync((now, authority) =>
            {
                var objects = authority.Summary.GetProperty("objects");
                var list = new List<object>(targets.Count);
                foreach (var (o, i) in targets)
                {
                    if (o >= objects.GetArrayLength()) return (null, null, new(ErrorCode.InvalidArgument, "Assemble target outside model"));
                    var instances = objects[o].GetProperty("instances");
                    if (i >= instances.GetArrayLength()) return (null, null, new(ErrorCode.InvalidArgument, "Assemble target outside model"));
                    list.Add(new { objectId = objects[o].GetProperty("id").GetUInt64(), instanceId = i < 0 ? 0UL : instances[i].GetProperty("id").GetUInt64() });
                }
                return (AssembleProtocol.ProjectCommand, new ProjectAssembleInput(SessionId, authority.AuthorityId, authority.NativeRevision,
                    now.Revision, checked(now.Revision + 1), JsonSerializer.SerializeToElement(list), name), null);
            }, rebaseline: false, ct, reprojectGeometry: true);
        }
        if (result.IsSuccess) SelectLastObject();
        return result;
    }

    // Each appended object is selected, so the last one ends selected; merge selects the new object, which is the last too.
    private void SelectLastObject()
    {
        var scene = Document.Snapshot().Geometry?.Json;
        var count = scene is { ValueKind: JsonValueKind.Object } s && s.TryGetProperty("objects", out var objects) && objects.ValueKind == JsonValueKind.Array
            ? objects.GetArrayLength() : 0;
        if (count == 0) ClearSelection();
        else SelectObjects([count - 1]);
    }

    // ---- the object list's instance rows ----

    /// <summary>An instance row of the list: that instance alone; <paramref name="add"/> (Ctrl) adds it to, or removes it from, the
    /// items already selected.</summary>
    public void SelectInstanceRow(int objectIndex, int instanceIndex, bool add)
    {
        var item = Item(objectIndex, instanceIndex, -1);
        var current = Selection;
        if (!add || current.Mode != SelectionMode.Instance || current.Items.Any(x => x.VolumeIndex >= 0))
        {
            SetSelection(new(SelectionMode.Instance, [item]));
            return;
        }
        var existing = current.Items.FirstOrDefault(x => x.SameTarget(item));
        if (current.Items.Any(x => x.SameTarget(item))) SetSelection(current with { Items = current.Items.Remove(existing) });
        else SetSelection(current with { Items = current.Items.RemoveAll(x => x.ObjectIndex == objectIndex && x.InstanceIndex < 0).Add(item) });
    }

    /// <summary>An object row with Ctrl: the object item toggles, instance items of other objects stay.</summary>
    public void ToggleObjectRow(int objectIndex)
    {
        var current = Selection;
        var items = current.Mode == SelectionMode.Instance ? current.Items.Where(x => x.VolumeIndex < 0).ToImmutableArray() : [];
        var single = InstanceCount(Document.Snapshot().Geometry?.Json, objectIndex) <= 1;
        items = items.Any(x => x.ObjectIndex == objectIndex && (x.InstanceIndex < 0 || single))
            ? items.RemoveAll(x => x.ObjectIndex == objectIndex)
            : items.RemoveAll(x => x.ObjectIndex == objectIndex).Add(Item(objectIndex, -1, -1));
        SetSelection(new(SelectionMode.Instance, [.. items.OrderBy(x => x.ObjectIndex).ThenBy(x => x.InstanceIndex)]));
    }
}
