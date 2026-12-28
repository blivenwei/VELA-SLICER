using System.Collections.Immutable;
using Vela.Contracts;
namespace Vela.Application;

/// <summary>Which plates' prime towers already have their place (engine D-TWC-011, as PartPlate::m_wipe_tower_placed of Bambu Studio
/// 2.9.2.62): <paramref name="Placed"/> names the plates (<see cref="EditorSession.TowerKey"/>). <paramref name="KeepLoaded"/>: a file
/// was opened with its own settings, so the towers it shows first count as placed where they are.</summary>
internal sealed record TowerMarks(ImmutableHashSet<ulong> Placed, bool KeepLoaded)
{
    public static TowerMarks None { get; } = new([], false);
    public static TowerMarks Loaded { get; } = new([], true);
}

// The marks are part of each history state, so they follow undo and redo; changing them is no step and no change of content. The place
// the application finds for a tower joins the step that made the tower appear (or arranged the plate): one undo takes back both.
public sealed partial class SceneDocument
{
    /// <summary>The shown towers <paramref name="plates"/> are placed; the towers of an opened file have been seen. False when the
    /// document is no longer at <paramref name="expectedRevision"/>.</summary>
    internal bool MarkTowersPlaced(long expectedRevision, IEnumerable<ulong> plates)
    {
        lock (sync)
        {
            if (revision != expectedRevision) return false;
            MarkTowersPlaced(plates);
            return true;
        }
    }

    internal void MarkTowersPlaced(IEnumerable<ulong> plates)
    {
        lock (sync)
        {
            var placed = current.Towers.Placed.Union(plates);
            if (current.Towers.KeepLoaded || !ReferenceEquals(placed, current.Towers.Placed)) current = current with { Towers = new(placed, false) };
        }
    }

    /// <summary>Model mode names a plate by its index: the marks follow the plates to their new places. <paramref name="order"/>: the old
    /// indices in the new order.</summary>
    internal void MoveTowerMarks(IReadOnlyList<int> order)
    {
        lock (sync)
            current = current with { Towers = current.Towers with
                { Placed = [.. Enumerable.Range(0, order.Count).Where(i => current.Towers.Placed.Contains((ulong)order[i])).Select(i => (ulong)i)] } };
    }

    /// <summary>A model-mode configuration edit that joins the current step: a new revision and content, no history step, redo stays.</summary>
    internal void AmendConfiguration(string json)
    {
        ValidateConfiguration(json);
        lock (sync)
        {
            EnsureEditable();
            if (current.ConfigurationJson == json) return;
            var next = checked(revision + 1);
            current = Amended(current) with { ConfigurationJson = json };
            revision = next;
        }
    }

    /// <summary><see cref="AmendConfiguration"/> of a complete project. The state keeps its native restore point: a history step that
    /// restores it then sends the state's own parameter layer, which holds the amended values. For a rollback the point is too old
    /// (<see cref="Contents.RestorePointBehind"/>).</summary>
    internal void AmendReadAuthority(ProjectReadAuthority next, SceneGeometry? geometry)
    {
        ArgumentNullException.ThrowIfNull(next);
        var selected = next.Plates.Single(x => x.EntityId == next.ActivePlateId);
        ValidateConfiguration(selected.ConfigurationJson);
        lock (sync)
        {
            if (current.ProjectAuthority is not { } authority || authority.AuthorityId != next.AuthorityId) throw new InvalidOperationException("No matching complete project is loaded.");
            if (checked(revision + 1) != next.PublishedSceneRevision) throw new InvalidOperationException("Project edit revision mismatch.");
            current = Amended(current) with { ProjectAuthority = next, ConfigurationJson = selected.ConfigurationJson, Geometry = geometry ?? current.Geometry,
                RestorePointBehind = current.NativeRestorePoint != Guid.Empty };
            revision = next.PublishedSceneRevision;
        }
    }

    private static Contents Amended(Contents state) =>
        state with { ContentKey = Guid.NewGuid(), AmendedFrom = state.AmendedFrom == Guid.Empty ? state.ContentKey : state.AmendedFrom };
}
