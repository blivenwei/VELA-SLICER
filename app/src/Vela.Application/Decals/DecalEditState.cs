using System.Text.Json.Nodes;
using Vela.Contracts;
namespace Vela.Application.Decals;

public enum DecalEditOp { Create, Update, Delete, Convert }

public sealed record DecalUnresolved(DecalEditRequest Create, long Revision, ulong? SessionId, IReadOnlyCollection<string>? PriorKeys);
public enum DecalResolve { Waiting, Resolved, ResolvedResend, Lost }

public sealed class DecalGroupRow(int row, int filament, string effect, int? groupKey = null)
{
    public int Row { get; } = row;
    public int Filament { get; set; } = filament;
    public string Effect { get; set; } = effect;
    public int? GroupKey { get; set; } = groupKey;
}

public sealed record DecalEditRequest(DecalEditOp Op, long EditNumber, bool CarriesText, bool CarriesPlacement,
    IReadOnlyList<(int Row, int Filament, string Effect)> Groups, DecalTextSource? Source, DecalProjectionPlacement? Placement,
    DecalShapeParams Params, bool Projected, int? ObjectIndex)
{
    public long ComposedRevision { get; init; } = -1;
    public string Effect => Groups.FirstOrDefault(g => g.Effect != DecalProtocol.Plate).Effect ?? DecalProtocol.Raise;
    public bool HasPlate => Groups.Any(g => g.Effect == DecalProtocol.Plate);
}

/// <summary>Panel state of one decal under edit: values, the two "not yet committed" flags per edit number, and group rows. Pure logic.</summary>
public sealed class DecalEditState
{
    private long editNumber, textDirty, placementDirty;
    private int nextRow;
    private readonly List<DecalGroupRow> rows = [];

    public string? Key { get; private set; }
    public bool Projected { get; private set; }
    public int? ObjectIndex { get; set; }
    public DecalTextSource Text { get; set; } = new("Text", "");
    /// <summary>Null while no font is chosen (the decal's font is missing here).</summary>
    public string? FontPath { get; set; }
    public DecalShapeParams Params { get; set; } = new();
    public DecalProjectionPlacement? Placement { get; set; }
    public IReadOnlyList<DecalGroupRow> Rows => rows;
    public long EditNumber => editNumber;
    public bool TextDirty => textDirty != 0;
    public bool PlacementDirty => placementDirty != 0;
    /// <summary>A create was sent and has not come back yet: later edits assemble as updates (resolved by key when sent).</summary>
    public bool Creating { get; set; }

    public static DecalEditState New(bool projected, int? objectIndex, int filament, string effect)
    {
        var s = new DecalEditState { Projected = projected, ObjectIndex = objectIndex };
        s.rows.Add(new(s.nextRow++, filament, effect));
        s.saved = s.Capture();
        return s;
    }

    /// <summary>Loads a read-back decal; both flags clear. <paramref name="replacementFont"/> takes the place of a missing font
    /// (<paramref name="fontPath"/> null), in the loaded snapshot too, so Esc never goes back to no font.</summary>
    public static DecalEditState Load(DecalInfo decal, int? objectIndex, string? fontPath, string? replacementFont = null, int replacementCollection = 0)
    {
        var replace = !decal.IsSvg && fontPath is null && !string.IsNullOrEmpty(replacementFont);
        if (replace) fontPath = replacementFont;
        var s = new DecalEditState { Key = decal.Key, Projected = decal.Projection is not null, ObjectIndex = objectIndex, Placement = decal.Projection,
            Params = DecalShapeParams.FromStored(decal.Params), FontPath = fontPath };
        if (!decal.IsSvg) s.Text = DecalTextSource.FromStored(decal.Source, fontPath ?? "");
        if (replace) s.Text = s.Text with { Collection = Math.Max(0, replacementCollection) };
        foreach (var g in decal.Groups) s.rows.Add(new(s.nextRow++, g.Filament, g.Effect, g.GroupKey));
        s.saved = s.Capture();
        return s;
    }

    /// <summary>The values as last committed or read back: what Esc returns the panel to.</summary>
    private sealed record Saved(DecalTextSource Text, string? FontPath, DecalShapeParams Params, DecalProjectionPlacement? Placement,
        IReadOnlyList<(int Row, int Filament, string Effect, int? GroupKey)> Rows);
    private Saved? saved;
    public (DecalTextSource Text, string? FontPath, DecalShapeParams Params, DecalProjectionPlacement? Placement, IReadOnlyList<(int Row, int Filament, string Effect)> Rows)? SavedValues =>
        saved is { } s ? (s.Text, s.FontPath, s.Params, s.Placement, s.Rows.Select(r => (r.Row, r.Filament, r.Effect)).ToArray()) : null;
    private Saved Capture() => new(Text, FontPath, Params, Placement, rows.Select(r => (r.Row, r.Filament, r.Effect, r.GroupKey)).ToArray());
    private int? KeyOf(int row) => rows.FirstOrDefault(r => r.Row == row)?.GroupKey ?? saved?.Rows.FirstOrDefault(x => x.Row == row).GroupKey;
    private Saved FromRequest(DecalEditRequest r) => new(r.Source ?? saved?.Text ?? new("Text", ""),
        string.IsNullOrEmpty(r.Source?.FontPath) ? saved?.FontPath : r.Source!.FontPath, r.Params, r.Placement ?? saved?.Placement,
        r.Groups.Select(g => (g.Row, g.Filament, g.Effect, KeyOf(g.Row))).ToArray());

    /// <summary>Esc drops the edits not sent yet: values go back to the request in flight (it will be committed) or else to the last
    /// committed values, so nothing dropped goes out later. Back to a request in flight, its flags stay set until it has a result;
    /// a failure keeps the text flag and puts the placement back (<see cref="RevertPlacement"/>).</summary>
    public void Revert(DecalEditRequest? inFlight)
    {
        var target = inFlight is not null ? FromRequest(inFlight) : saved;
        if (target is null) return;
        Text = target.Text; FontPath = target.FontPath; Params = target.Params; Placement = target.Placement;
        var keys = target.Rows.ToDictionary(r => r.Row, r => KeyOf(r.Row) ?? r.GroupKey);
        rows.Clear();
        foreach (var (row, filament, effect, _) in target.Rows) rows.Add(new(row, filament, effect, keys[row]));
        textDirty = inFlight is { CarriesText: true } ? inFlight.EditNumber : 0;
        placementDirty = inFlight is { CarriesPlacement: true } ? inFlight.EditNumber : 0;
    }

    private long Touch() => ++editNumber;
    /// <summary>Text, font, size or layout changed, or the scale handle was released.</summary>
    public void MarkText() => textDirty = Touch();
    /// <summary>Move, rotate / tilt, perspective toggle, "project from the current view".</summary>
    public void MarkPlacement() => placementDirty = Touch();
    /// <summary>Effect, filament, plate or shape parameter change (no flag).</summary>
    public void MarkOther() => Touch();

    public DecalGroupRow MainRow => rows.First(r => r.Effect != DecalProtocol.Plate);
    public DecalGroupRow? PlateRow => rows.FirstOrDefault(r => r.Effect == DecalProtocol.Plate);
    public void SetEffect(string effect) { MainRow.Effect = effect; if (effect != DecalProtocol.Raise) RemovePlate(); MarkOther(); }
    public void SetFilament(int filament) { MainRow.Filament = filament; MarkOther(); }
    public void AddPlate(int filament) { if (PlateRow is null) rows.Add(new(nextRow++, filament, DecalProtocol.Plate)); else PlateRow.Filament = filament; MarkOther(); }
    public void RemovePlate() { if (PlateRow is { } p) rows.Remove(p); }

    public DecalEditRequest Assemble(DecalEditOp? op = null) => new(op ?? (Key is not null || Creating ? DecalEditOp.Update : DecalEditOp.Create),
        editNumber, textDirty != 0, placementDirty != 0, rows.Select(r => (r.Row, r.Filament, r.Effect)).ToArray(),
        Text with { FontPath = FontPath ?? "" }, Placement, Params, Projected, ObjectIndex);

    public static DecalEditRequest Merge(DecalEditRequest replaced, DecalEditRequest next) => next.Op == DecalEditOp.Delete ? next
        : next with { CarriesText = next.CarriesText || replaced.CarriesText, CarriesPlacement = next.CarriesPlacement || replaced.CarriesPlacement };

    /// <summary>The payload at send time: group rows become their current keys when the latest decal still has them;
    /// <c>source</c> / <c>placement</c> only when the request carries them. Null when the request cannot be sent
    /// (an update whose decal is gone, or text that needs a font that is not chosen).</summary>
    public JsonObject? Payload(DecalEditRequest request, DecalInfo? latest, out string? refusal)
    {
        refusal = null;
        if (request.Op == DecalEditOp.Delete)
            return latest is null ? null : DecalPayload.Delete(latest.Decal);
        var known = latest?.Groups.Select(g => g.GroupKey).ToHashSet() ?? [];
        var groups = request.Groups.Select(g =>
        {
            var key = rows.FirstOrDefault(r => r.Row == g.Row)?.GroupKey;
            return new DecalGroupSpec(g.Filament, g.Effect, key is { } k && known.Contains(k) ? k : null);
        }).ToArray();
        var parameters = request.Params.ToJson(request.Effect, request.HasPlate, request.Projected);
        if (request.Op == DecalEditOp.Create)
        {
            if (string.IsNullOrEmpty(request.Source?.FontPath)) { refusal = DecalTexts.ChooseFont; return null; }
            return DecalPayload.Create(request.Projected ? request.ObjectIndex : null, request.Source!, groups, request.Projected ? request.Placement : null, parameters);
        }
        if (latest is null) return null;
        DecalTextSource? source = null;
        if (request.CarriesText)
        {
            if (string.IsNullOrEmpty(request.Source?.FontPath)) { refusal = DecalTexts.MissingFontEdit; return null; }
            source = request.Source;
        }
        return DecalPayload.Update(latest.Decal, groups, parameters, source, request.CarriesPlacement ? request.Placement : null);
    }

    /// <summary>After a success: clears only the flags set at or before the request's edit number and
    /// back-fills the group keys in order from the latest list (the engine keeps the request's order).</summary>
    public void Succeeded(DecalEditRequest request, DecalInfo? latest)
    {
        if (textDirty != 0 && textDirty <= request.EditNumber) textDirty = 0;
        if (placementDirty != 0 && placementDirty <= request.EditNumber) placementDirty = 0;
        Creating = false;
        if (latest is not null)
        {
            Key = latest.Key;
            for (var i = 0; i < request.Groups.Count && i < latest.Groups.Count; i++)
                if (rows.FirstOrDefault(r => r.Row == request.Groups[i].Row) is { } row) row.GroupKey = latest.Groups[i].GroupKey;
        }
        if (request.Op != DecalEditOp.Delete) saved = FromRequest(request);
    }

    /// <summary>A failed request that carried a placement: the outline goes back to the committed placement; the text flag is kept.</summary>
    public void RevertPlacement(DecalEditRequest failed, DecalProjectionPlacement? committed)
    {
        if (!failed.CarriesPlacement || committed is null) return;
        if (placementDirty != 0 && placementDirty <= failed.EditNumber) { placementDirty = 0; Placement = committed; }
    }

    /// <summary>The create committed but its decal could not be read back: further edits wait until <see cref="Resolve"/> reads
    /// the list of exactly the revision the create produced (session ids are only valid within it).</summary>
    public DecalUnresolved? Unresolved { get; private set; }
    public void MarkUnresolved(DecalEditRequest create, long revision, ulong? sessionId, IReadOnlyCollection<string>? priorKeys)
    { Unresolved = new(create, revision, sessionId, priorKeys); if (create.Op != DecalEditOp.Update) Creating = true; }

    /// <summary>The request sent groups that had no group key yet (new groups): their keys exist only in a read-back, so a
    /// later request must wait for it.</summary>
    public bool AddedGroups(DecalEditRequest request) => request.Groups.Any(g => rows.FirstOrDefault(r => r.Row == g.Row) is { GroupKey: null });

    /// <summary>Identifies an unresolved create from a decal list read at the create's own revision: model mode by the reply's
    /// session id, project mode by the one new key. Lost when the document moved on or the list does not name it.</summary>
    public DecalResolve Resolve(DecalSceneState listed, long documentRevision)
    {
        if (Unresolved is not { } u) return DecalResolve.Waiting;
        // The document must still stand at the create's revision: a list of that revision is stale once an edit or undo
        // landed, and pending edits would go out at the new revision.
        if (documentRevision != u.Revision) { Lose(); return DecalResolve.Lost; }
        if (listed.Revision != u.Revision) return DecalResolve.Waiting;
        var decals = listed.Objects.Where(o => u.Create.Op == DecalEditOp.Update || !u.Create.Projected || o.Object == u.Create.ObjectIndex).SelectMany(o => o.Decals).ToArray();
        // An update that added groups: the decal is known by its key; only the new groups' keys are missing.
        DecalInfo? made = u.Create.Op == DecalEditOp.Update ? decals.SingleOrDefault(d => d.Key == Key)
            : u.SessionId is { } id ? decals.SingleOrDefault(d => d.Decal == id)
            : u.PriorKeys is { } prior && decals.Where(d => !prior.Contains(d.Key)).ToArray() is { Length: 1 } added ? added[0] : null;
        if (made is null) { Lose(); return DecalResolve.Lost; }
        Unresolved = null;
        Succeeded(u.Create, made);
        return editNumber > u.Create.EditNumber ? DecalResolve.ResolvedResend : DecalResolve.Resolved;
    }

    public void Lose() { Unresolved = null; Creating = false; }

    public void Failed(DecalEditRequest request) { if (request.Op == DecalEditOp.Create) Creating = false; }
}
