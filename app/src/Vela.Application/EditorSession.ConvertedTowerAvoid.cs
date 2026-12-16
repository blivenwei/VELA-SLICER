using System.Text.Json.Nodes;
using Vela.Contracts;

namespace Vela.Application;

/// <summary>One-time tower move for projects converted from another printer (D-TWC-008 0.2 section 3, owner 12-15). The converted
/// project keeps the source tower corner, but the U1 tower is deeper (four heads, brim, ribs) and can still reach onto the parts.
/// The first slice of each converted plate sends the SliceCore host switch <see cref="AvoidOnceKey"/>: when the tower's upper bound
/// overlaps an object, SliceCore picks a free spot with the D-TWA-001 search and slices there; when there is none it slices in place
/// (warning only, as native U1 projects). A moved tower is written back and told by the usual card
/// ("The wipe tower overlapped the objects and was moved from (x, y) to (x', y').", <see cref="TowerRelocation"/>). Native U1
/// projects never send the switch.</summary>
public sealed partial class EditorSession
{
    public const string AvoidOnceKey = "u1tco_tower_avoid_once";

    private readonly ConvertedTowerPlates convertedTower = new();

    /// <summary>Plates (0-based) of the converted project whose first slice still moves the tower when it overlaps the parts.</summary>
    public IReadOnlyCollection<int> ConvertedTowerPendingPlates => convertedTower.Pending;

    internal static TcoSliceRequest AddAvoidOnce(TcoSliceRequest? request, Guid sessionId)
    {
        JsonObject overrides = request?.ConfigurationOverridesJson is { Length: > 0 } json
            ? JsonNode.Parse(json) as JsonObject ?? new JsonObject()
            : new JsonObject();
        overrides[AvoidOnceKey] = "1";
        var merged = overrides.ToJsonString();
        return request is null ? new TcoSliceRequest(ConfigurationOverridesJson: merged, SessionId: sessionId)
                               : request with { ConfigurationOverridesJson = merged };
    }
}

/// <summary>The converted project's plates (0-based) whose first slice still sends <see cref="EditorSession.AvoidOnceKey"/>.</summary>
internal sealed class ConvertedTowerPlates
{
    private readonly Lock gate = new();
    private readonly HashSet<int> plates = [];

    public IReadOnlyCollection<int> Pending
    {
        get { lock (gate) return plates.Order().ToArray(); }
    }

    /// <summary>After a conversion: every plate with objects (by the placements; plate 0 when there are none) is pending.</summary>
    public void Mark(IReadOnlyList<U1PlatePlacement>? placements)
    {
        lock (gate)
        {
            plates.Clear();
            if (placements is null or { Count: 0 }) plates.Add(0);
            else
                for (var i = 0; i < placements.Count; i++)
                    if (placements[i].HasObjects) plates.Add(i);
        }
    }

    /// <summary>Another project was opened, or the conversion did not finish: nothing is pending.</summary>
    public void Clear()
    {
        lock (gate) plates.Clear();
    }

    /// <summary>A plate edit moved or deleted plates: the pending indices follow (delete: the plates after it move up; move: the list
    /// order changes as in the plate list). An undo of such an edit is not followed; the switch only moves a tower that overlaps the
    /// parts, so a plate that gets it or misses it ends safe either way.</summary>
    public void PlatesEdited(PlateOp op, int plate, int target)
    {
        lock (gate)
        {
            if (plates.Count == 0 || op is not (PlateOp.Delete or PlateOp.Move)) return;
            var order = Enumerable.Range(0, Math.Max(plates.Max(), Math.Max(plate, target)) + 2).ToList();
            if (op == PlateOp.Delete) order.Remove(plate);
            else if (plate >= 0 && target >= 0 && plate < order.Count && target < order.Count) { order.RemoveAt(plate); order.Insert(target, plate); }
            var moved = order.Select((old, index) => (old, index)).Where(x => plates.Contains(x.old)).Select(x => x.index).ToArray();
            plates.Clear();
            foreach (var p in moved) plates.Add(p);
        }
    }

    /// <summary>Takes <paramref name="plate"/> off the pending set and tells whether its slice sends the switch. Model mode only (the
    /// tower write-back works there); a complete-project slice takes nothing.</summary>
    public bool Take(int plate, bool modelMode)
    {
        if (!modelMode) return false;
        lock (gate) return plates.Remove(plate);
    }
}
