using System.Globalization;
using System.Numerics;
using System.Text.Json;

namespace Vela.Application;

/// <summary>One group (sub-assembly) of the explosion plan.</summary>
public sealed record ExplosionPlanGroup(string Id, string? Label);

/// <summary>One stored piece of the explosion plan: the part GUIDs that identify its object, its group, and how it comes out.
/// <see cref="Host"/> and <see cref="Before"/> are indices into <see cref="AssemblyExplosionPlan.Pieces"/> (-1: none).
/// <see cref="PullLocal"/> is a unit direction in the piece's own frame (null: no explicit direction); <see cref="Travel"/> is in mm.</summary>
public sealed record ExplosionPlanPiece(IReadOnlyList<string> Parts, string? Name, int Group, string? Kind, int Host, int Before, Vector3? PullLocal, float Travel)
{
    /// <summary>Pins and plugs come out before the other pieces of their group.</summary>
    public bool Fastener => Kind is "pin" or "plug";
}

/// <summary>A piece that resolved to an assembly object. <see cref="Host"/> and <see cref="Before"/> are assembly object indices
/// (-1: none, or the other piece does not resolve).</summary>
public sealed record ExplosionPlanMember(int Piece, int Object, int Group, bool Fastener, int Host, int Before, Vector3? PullLocal, float Travel);

/// <summary>The plan against one assembly model. <see cref="PieceObjects"/> has one entry per stored piece: the assembly object
/// index, <see cref="Missing"/> or <see cref="Duplicate"/>. <see cref="Members"/> are the resolved pieces in plan order.</summary>
public sealed record ResolvedExplosionPlan(AssemblyExplosionPlan Plan, IReadOnlyList<int> PieceObjects, IReadOnlyList<ExplosionPlanMember> Members)
{
    /// <summary>No assembly object holds any of the piece's part GUIDs.</summary>
    public const int Missing = -1;

    /// <summary>An earlier piece already took the object.</summary>
    public const int Duplicate = -2;
}

/// <summary>The explosion plan of the assembly view (engine D-UI-024 section 11), read from the project's
/// Metadata/u1_explosion_plan.json text. Reading is tolerant: a bad entry is skipped with a note, a plan that cannot be used at all
/// reads as null with the reason; nothing here throws on bad content.</summary>
public sealed record AssemblyExplosionPlan(IReadOnlyList<ExplosionPlanGroup> Groups, int Anchor, IReadOnlyList<ExplosionPlanPiece> Pieces, IReadOnlyList<string> Notes)
{
    public const int Version = 1;
    public const int MaximumGroups = 256;
    public const int MaximumPieces = 4096;
    public const double MaximumTravel = 10000;
    private const int MaximumNotes = 12;

    /// <summary>The stored plan, or null when it counts as no plan (<paramref name="refusal"/> says why).</summary>
    public static AssemblyExplosionPlan? Read(JsonElement plan, out string? refusal)
    {
        try { return ReadChecked(plan, out refusal); }
        catch (InvalidOperationException) { refusal = "it holds a text that cannot be read"; return null; }   // a broken escape inside a JSON string
    }

    private static AssemblyExplosionPlan? ReadChecked(JsonElement plan, out string? refusal)
    {
        refusal = null;
        if (plan.ValueKind != JsonValueKind.Object) { refusal = "it is not a JSON object"; return null; }
        if (!plan.TryGetProperty("version", out var v) || v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var version) || version != Version)
        {
            refusal = "its version (" + (plan.TryGetProperty("version", out var shown) ? Short(shown.GetRawText()) : "none") + ") is not " + Version;
            return null;
        }
        if (!plan.TryGetProperty("groups", out var groupList) || groupList.ValueKind != JsonValueKind.Array) { refusal = "\"groups\" is not a list"; return null; }
        if (groupList.GetArrayLength() > MaximumGroups) { refusal = "it has more than " + MaximumGroups + " groups"; return null; }
        if (!plan.TryGetProperty("pieces", out var pieceList) || pieceList.ValueKind != JsonValueKind.Array) { refusal = "\"pieces\" is not a list"; return null; }
        if (pieceList.GetArrayLength() > MaximumPieces) { refusal = "it has more than " + MaximumPieces + " pieces"; return null; }

        var notes = new List<string>();
        var skipped = 0;
        void Note(string text) { if (notes.Count < MaximumNotes) notes.Add(text); else skipped++; }

        var groups = new List<ExplosionPlanGroup>();
        var groupIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        var anchor = -1; var anchors = 0;
        var k = 0;
        foreach (var g in groupList.EnumerateArray())
        {
            var where = "group " + k++ + ": ";
            if (g.ValueKind != JsonValueKind.Object) { Note(where + "not an object, skipped"); continue; }
            if (Text(g, "id") is not { Length: > 0 } id) { Note(where + "\"id\" is not a non-empty text, skipped"); continue; }
            if (groupIndex.ContainsKey(id)) { Note(where + "\"" + Short(id) + "\" is there twice, the first one counts"); continue; }
            groupIndex[id] = groups.Count;
            if (g.TryGetProperty("anchor", out var a) && a.ValueKind == JsonValueKind.True) { if (anchors++ == 0) anchor = groups.Count; }
            groups.Add(new(id, Text(g, "label")));
        }
        if (groups.Count == 0) { refusal = "it has no usable group"; return null; }
        if (anchors == 0) { anchor = 0; Note("no group is the anchor, the first group is taken"); }
        else if (anchors > 1) Note(anchors + " groups are marked as the anchor, the first of them is taken");

        var pieces = new List<(IReadOnlyList<string> Parts, string? Name, int Group, string? Kind, string? Host, string? Before, Vector3? Pull, float Travel)>();
        k = 0;
        foreach (var p in pieceList.EnumerateArray())
        {
            var where = "piece " + k++ + ": ";
            if (p.ValueKind != JsonValueKind.Object) { Note(where + "not an object, skipped"); continue; }
            if (!p.TryGetProperty("parts", out var partList) || partList.ValueKind != JsonValueKind.Array || partList.GetArrayLength() == 0
                || partList.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String || x.GetString() is not { Length: > 0 }))
            { Note(where + "\"parts\" is not a non-empty list of part GUIDs, skipped"); continue; }
            if (Text(p, "group") is not { } groupId || !groupIndex.TryGetValue(groupId, out var group)) { Note(where + "\"group\" is not a group of the plan, skipped"); continue; }
            Vector3? pull = null;
            if (p.TryGetProperty("pull_local", out var pl) && pl.ValueKind != JsonValueKind.Null)
            {
                if (Direction(pl) is not { } unit) { Note(where + "\"pull_local\" is not a direction (3 finite numbers, not all zero), skipped"); continue; }
                pull = unit;
            }
            var travel = 0.0;
            if (p.TryGetProperty("travel", out var tr) && tr.ValueKind != JsonValueKind.Null
                && (tr.ValueKind != JsonValueKind.Number || !tr.TryGetDouble(out travel) || !double.IsFinite(travel) || travel < 0 || travel > MaximumTravel))
            { Note(where + "\"travel\" is not a number of 0.." + MaximumTravel.ToString(CultureInfo.InvariantCulture) + " mm, skipped"); continue; }
            pieces.Add(([.. partList.EnumerateArray().Select(x => x.GetString()!)], Text(p, "name"), group, Text(p, "kind"), Text(p, "host"), Text(p, "before"), pull, (float)travel));
        }

        // "host" and "before" name the other piece by one of its part GUIDs; a GUID two pieces claim goes to the first.
        var byGuid = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < pieces.Count; i++) foreach (var guid in pieces[i].Parts) byGuid.TryAdd(guid, i);
        int[] Links(Func<int, string?> guidOf, string name)
        {
            var link = new int[pieces.Count];
            for (var i = 0; i < link.Length; i++)
            {
                link[i] = -1;
                if (guidOf(i) is not { } guid) continue;
                if (!byGuid.TryGetValue(guid, out var other) || other == i) Note("piece \"" + Short(pieces[i].Name ?? pieces[i].Parts[0]) + "\": \"" + name + "\" names no other piece, ignored");
                else link[i] = other;
            }
            // a chain that comes back to its start: every piece on the ring loses the link
            var ring = new bool[link.Length];
            for (var i = 0; i < link.Length; i++)
            {
                var at = link[i];
                for (var step = 0; at >= 0 && step < link.Length; step++, at = link[at]) if (at == i) { ring[i] = true; break; }
            }
            for (var i = 0; i < link.Length; i++)
                if (ring[i]) { link[i] = -1; Note("piece \"" + Short(pieces[i].Name ?? pieces[i].Parts[0]) + "\": \"" + name + "\" runs in a ring, ignored"); }
            return link;
        }
        var hosts = Links(i => pieces[i].Host, "host");
        var befores = Links(i => pieces[i].Before, "before");
        if (skipped > 0) notes.Add("and " + skipped + " more");
        return new(groups.AsReadOnly(), anchor,
            [.. pieces.Select((p, i) => new ExplosionPlanPiece(p.Parts, p.Name, p.Group, p.Kind, hosts[i], befores[i], p.Pull, p.Travel))], notes.AsReadOnly());
    }

    /// <summary>The pieces against the assembly model's parts: a piece goes to the lowest assembly object that holds any of its part
    /// GUIDs; when two pieces go to the same object the first one counts.</summary>
    public ResolvedExplosionPlan Resolve(IReadOnlyList<AssemblyPart> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        var objectOf = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var part in parts)
            if (part.SourceGuid is { Length: > 0 } guid && (!objectOf.TryGetValue(guid, out var had) || part.Object < had)) objectOf[guid] = part.Object;
        var pieceObjects = new int[Pieces.Count];
        var taken = new HashSet<int>();
        for (var i = 0; i < pieceObjects.Length; i++)
        {
            var found = ResolvedExplosionPlan.Missing;
            foreach (var guid in Pieces[i].Parts)
                if (objectOf.TryGetValue(guid, out var o) && (found < 0 || o < found)) found = o;
            pieceObjects[i] = found < 0 ? ResolvedExplosionPlan.Missing : taken.Add(found) ? found : ResolvedExplosionPlan.Duplicate;
        }
        var members = new List<ExplosionPlanMember>();
        for (var i = 0; i < pieceObjects.Length; i++)
        {
            if (pieceObjects[i] < 0) continue;
            var piece = Pieces[i];
            int Other(int link) => link >= 0 && pieceObjects[link] >= 0 ? pieceObjects[link] : -1;
            members.Add(new(i, pieceObjects[i], piece.Group, piece.Fastener, Other(piece.Host), Other(piece.Before), piece.PullLocal, piece.Travel));
        }
        return new(this, pieceObjects, members.AsReadOnly());
    }

    /// <summary>A unit vector from a JSON list of 3 finite numbers; null for anything else and for a length under 1e-6.</summary>
    public static Vector3? Direction(JsonElement list)
    {
        if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() != 3) return null;
        Span<double> c = stackalloc double[3];
        var k = 0;
        foreach (var x in list.EnumerateArray())
        {
            if (x.ValueKind != JsonValueKind.Number || !x.TryGetDouble(out var d) || !double.IsFinite(d)) return null;
            c[k++] = d;
        }
        var length = Math.Sqrt(c[0] * c[0] + c[1] * c[1] + c[2] * c[2]);
        return double.IsFinite(length) && length >= 1e-6 ? new Vector3((float)(c[0] / length), (float)(c[1] / length), (float)(c[2] / length)) : null;
    }

    private static string? Text(JsonElement e, string name) => e.TryGetProperty(name, out var x) && x.ValueKind == JsonValueKind.String ? x.GetString() : null;

    private static string Short(string text) => text.Length <= 40 ? text : text[..40] + "…";
}
