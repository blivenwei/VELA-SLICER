using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

/// <summary>The prime towers to show; <paramref name="Moved"/>: finding their place changed the document.</summary>
public sealed record WipeTowerPlacements(IReadOnlyList<WipeTowerEstimate> Towers, bool Moved);

// The prime tower finds its own place beside the models (engine D-TWC-011, as Bambu Studio 2.9.2.62): when it first appears on a plate
// and after the plate was arranged. A tower the user dragged, or one an opened file brought, stays. Nothing is announced; the place joins
// the step that caused it, so one undo takes back both. The engine works out the place; an engine without it leaves the towers alone.
public sealed partial class EditorSession
{
    /// <summary>A prime tower's place as a parameter edit: the plates that are placed with it, and whether it joins the current step.</summary>
    private sealed record TowerWrite(IReadOnlyCollection<ulong> Placed, bool Amend);

    /// <summary>How the tower marks name a plate: a complete project by the plate's entity, model mode by its index.</summary>
    internal static ulong TowerKey(SceneSnapshot snapshot, PlateView plate) => snapshot.ProjectAuthority is null ? (ulong)plate.Index : plate.EntityId;

    // The revision at which every shown tower was found to have its place: a slice of it need not ask again.
    private long towersPlacedAt = -1;
    private Task towersPlaced = Task.CompletedTask;
    private readonly Lock towersPlacedGate = new();

    /// <summary>Completes when no prime tower is on its way to its place. A placement moves the revision without a step of the user's, so
    /// whatever reads a revision to edit, step back or save waits for it first.</summary>
    internal Task TowersPlaced { get { lock (towersPlacedGate) return towersPlaced; } }

    /// <summary>The prime towers of every plate; one that appears on its plate for the first time is put beside the models first.
    /// <paramref name="hold"/>: true while the document must stay as it is (a paint stroke is running, a tool is open on this revision);
    /// the towers then show where they are and are placed by a later call.</summary>
    public async Task<KernelResult<WipeTowerPlacements>> PlaceNewWipeTowersAsync(Func<bool>? hold = null, CancellationToken ct = default)
    {
        if (!SliceCoreServes(ModelEditProtocol.WipeTowerOptimalFeature)) return await PlaceNewTowersAsync(hold, ct);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (towersPlacedGate) towersPlaced = towersPlaced.IsCompleted ? done.Task : Task.WhenAll(towersPlaced, done.Task);
        try { return await PlaceNewTowersAsync(hold, ct); }
        finally { done.SetResult(); }
    }

    private async Task<KernelResult<WipeTowerPlacements>> PlaceNewTowersAsync(Func<bool>? hold, CancellationToken ct)
    {
        var start = Document.Snapshot();
        var shown = await EstimateWipeTowersAsync(ct);
        if (!shown.IsSuccess || shown.Value is not { } towers) return new(shown.ErrorCode, null, shown.Message);
        // A scene that moved on meanwhile brings its own refresh.
        var plates = ReadPlates(start);
        if (!SliceCoreServes(ModelEditProtocol.WipeTowerOptimalFeature) || plates.Count == 0 || !Document.IsCurrent(start.Revision))
            return new(ErrorCode.Success, new(towers, false));
        var keys = towers.Select(t => TowerKey(start, plates[t.Plate])).ToArray();
        if (start.Towers.KeepLoaded || keys.All(start.Towers.Placed.Contains))
        {
            if (start.Towers.KeepLoaded) Document.MarkTowersPlaced(start.Revision, keys);
            Volatile.Write(ref towersPlacedAt, start.Revision);
            return new(ErrorCode.Success, new(towers, false));
        }
        if (hold?.Invoke() == true) return new(ErrorCode.Success, new(towers, false));
        var placed = await PlaceTowersAsync(0, (plate, _) => !start.Towers.Placed.Contains(TowerKey(start, plate)), amend: true, ct, hold);
        if (placed is { IsSuccess: true, Value: { } done }) return new(ErrorCode.Success, done);
        // The towers show where they are; the next refresh tries again.
        Diagnostics.AppLog.Info("wipe-tower", "prime tower not placed: " + placed.ErrorCode + " " + placed.Message);
        return new(ErrorCode.Success, new(towers, false));
    }

    /// <summary>The prime tower is off: an opened file brought none, so one that appears later is placed.</summary>
    public void NoteNoWipeTowers()
    {
        var snapshot = Document.Snapshot();
        if (snapshot.Towers.KeepLoaded) Document.MarkTowersPlaced(snapshot.Revision, []);
    }

    /// <summary>A slice started before the towers of the last edit were drawn: they get their place first, all plates at once, so no
    /// result goes stale right after it was made. A failure slices with the towers where they are.</summary>
    private async Task PlaceTowersBeforeSliceAsync(CancellationToken ct)
    {
        if (!SliceCoreServes(ModelEditProtocol.WipeTowerOptimalFeature) || Document.IsCurrent(Volatile.Read(ref towersPlacedAt))) return;
        using (var config = JsonDocument.Parse(Document.Snapshot().ConfigurationJson))
            if (config.RootElement.TryGetProperty("enable_prime_tower", out var on) && on.ValueKind == JsonValueKind.String && on.GetString() is "0" or "false") return;
        await PlaceNewWipeTowersAsync(ct: ct);
    }

    /// <summary>After an arrange: the towers of the arranged plates that are not locked move beside the models, where that place needs no
    /// clamping; <paramref name="target"/>: the plate arranged, -1 all; <paramref name="step"/>: the arrange made a history step.</summary>
    private async Task PlaceArrangedTowersAsync(int target, double spacing, bool step)
    {
        if (!SliceCoreServes(ModelEditProtocol.WipeTowerOptimalFeature)) return;
        var placed = await PlaceTowersAsync(spacing, (plate, spot) => (target < 0 || plate.Index == target) && !plate.Locked && spot.Usable, step, CancellationToken.None);
        if (!placed.IsSuccess) Diagnostics.AppLog.Info("wipe-tower", "prime tower not placed after the arrange: " + placed.ErrorCode + " " + placed.Message);
    }

    // Puts the towers that move accepts beside the models, one edit for all; every shown tower then counts as placed.
    private async Task<KernelResult<WipeTowerPlacements>> PlaceTowersAsync(double spacing, Func<PlateView, WipeTowerSpot, bool> move, bool amend, CancellationToken ct,
        Func<bool>? hold = null)
    {
        // The engine works with its own model: moves still held by the application go first (without waiting for this placement).
        var flushed = await FlushTransformsCoreAsync(ct, null);
        if (!flushed.IsSuccess) return new(flushed.ErrorCode, null, flushed.Message);
        var start = Document.Snapshot();
        var asked = await EstimateWipeTowersCoreAsync(null, null, null, ct, spacing);
        if (!asked.IsSuccess || asked.Value is not { } towers) return new(asked.ErrorCode, null, asked.Message);
        if (!Document.IsCurrent(start.Revision)) return new(ErrorCode.Cancelled, null, "Scene changed while placing the prime tower.");
        var plates = ReadPlates(start);
        if (plates.Count == 0) return new(ErrorCode.Success, new(towers, false));
        var keys = towers.Select(t => TowerKey(start, plates[t.Plate])).ToArray();
        var shown = towers.Select(t => t.Optimal is { } spot && move(plates[t.Plate], spot) ? At(t, Math.Round(spot.X, 3), Math.Round(spot.Y, 3)) : t).ToArray();
        var moves = shown.Where((t, i) => !ReferenceEquals(t, towers[i]) && (Math.Abs(t.ConfigX - towers[i].ConfigX) > 0.0005 || Math.Abs(t.ConfigY - towers[i].ConfigY) > 0.0005))
            .Select(t => (t.ConfigIndex, t.ConfigX, t.ConfigY)).ToArray();
        if (moves.Length > 0)
        {
            var current = true;
            var set = await SetParametersCoreAsync(null, snapshot => (current = snapshot.Revision == start.Revision && hold?.Invoke() != true) ? TowerItems(snapshot.ConfigurationJson, moves, plates.Count) : null, ct,
                tower: new(keys, amend));
            if (!set.IsSuccess) return new(set.ErrorCode, null, set.Message);
            if (!current) return new(ErrorCode.Cancelled, null, "Scene changed while placing the prime tower.");
            Diagnostics.AppLog.Info("wipe-tower", "prime tower placed beside the models: " + string.Join("; ", moves.Select(m => FormattableString.Invariant($"item {m.ConfigIndex} at {m.ConfigX:0.###}, {m.ConfigY:0.###}"))));
        }
        else Document.MarkTowersPlaced(start.Revision, keys);
        Volatile.Write(ref towersPlacedAt, Document.Revision);
        return new(ErrorCode.Success, new(shown, moves.Length > 0));

        static WipeTowerEstimate At(WipeTowerEstimate tower, double x, double y) => tower with { X = tower.OriginX + x, Y = tower.OriginY + y, ConfigX = x, ConfigY = y };
    }
}
