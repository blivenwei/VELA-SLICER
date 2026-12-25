using System.Collections.Immutable;

namespace Vela.Application;

public sealed partial class EditorSession
{
    // User rule, stronger than the original's arrange/orient-only plate lock: locked instances cannot be selected or edited. A part's
    // geometry and paint are shared by every instance, so those edits protect the whole object. Filament-only changes are not refused, as in
    // the original (its lock only guards arrange and orient): filament presets, colours, object / part filament assignment, mixed recipes
    // and the device recipe synchronization.
    public const string PlateObjectsLocked = "Objects on a locked plate cannot be selected or edited.";
    /// <summary>The engine's refusal when an edit (a move in a complete project, a cut, a conversion) would put an object onto a locked plate.</summary>
    public const string ResultEntersLockedPlate = "Edited result would enter a locked plate";

    internal static bool IsPlateObjectLocked(SceneSnapshot snapshot, int objectIndex, int instanceIndex = -1) =>
        ReadPlates(snapshot).Any(p => p.Locked && p.Members.Any(m => m.ObjectIndex == objectIndex
            && (instanceIndex < 0 || m.InstanceIndex == instanceIndex)));

    private SceneSelection PruneLockedSelection(SceneSelection current, SceneSnapshot snapshot)
    {
        // The assembly view's selection names the assembly model, which plate locks do not cover
        if (AssemblySelectionActive) return current.Prune(SelectionGeometry(snapshot));
        current = current.Prune(snapshot.Geometry);
        if (current.IsEmpty) return current;
        var items = current.Items.SelectMany(item =>
        {
            if (!IsPlateObjectLocked(snapshot, item.ObjectIndex)) return new[] { item };
            if (item.VolumeIndex >= 0) return [];
            if (item.InstanceIndex >= 0)
                return IsPlateObjectLocked(snapshot, item.ObjectIndex, item.InstanceIndex) ? [] : new[] { item };
            return (snapshot.Geometry?.Meshes ?? []).Where(m => m.ObjectIndex == item.ObjectIndex)
                .Select(m => m.InstanceIndex).Distinct().Where(i => !IsPlateObjectLocked(snapshot, item.ObjectIndex, i))
                .Select(i => item with { InstanceIndex = i }).ToArray();
        }).ToImmutableArray();
        return items.SequenceEqual(current.Items) ? current : items.IsEmpty ? SceneSelection.Empty : current with { Items = items };
    }
}
