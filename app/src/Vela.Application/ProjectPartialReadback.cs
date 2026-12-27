using System.Text.Json;
namespace Vela.Application;

/// <summary>What a complete-project edit changed, as far as the read-back is concerned. <see cref="Full"/>: everything was read
/// again (structure changed or an older engine). <see cref="DecalRecordObjectIds"/>: the objects whose decal records changed in a
/// field the scene does not show (the summary's <c>decals</c>); nothing of a plate is read again for them, only their decal entries.</summary>
internal sealed record ProjectReadDelta(bool Full, IReadOnlySet<ulong> ChangedObjectIds, IReadOnlySet<ulong> MovedObjectIds,
    IReadOnlySet<ulong> DecalObjectIds, IReadOnlySet<ulong> DecalRecordObjectIds, IReadOnlySet<ulong> Plates)
{
    internal static readonly ProjectReadDelta Everything = new(true, new HashSet<ulong>(), new HashSet<ulong>(), new HashSet<ulong>(), new HashSet<ulong>(),
        new HashSet<ulong>());
}

/// <summary>The partial read-back of a complete-project edit, worked out from the summaries before and after: which plates need
/// their scene again, which parts their mesh, which plates their paint. Null (<see cref="Plan"/>) means read everything again.</summary>
internal sealed record ProjectReadPlan(ProjectReadDelta Delta, IReadOnlySet<ulong> ScenePlates, IReadOnlySet<ulong> PaintPlates,
    IReadOnlySet<ulong> EffectivePlates, bool EffectiveAll, bool EffectiveNone, IReadOnlyDictionary<(ulong Object, ulong Volume), string> MeshKeysBefore,
    IReadOnlyDictionary<(ulong Object, ulong Volume), string> MeshKeysAfter)
{
    private sealed record Part(ulong Id, int Type, string MeshKey, string Annotation, string Transform, string Config);
    private sealed record Obj(ulong Id, Part[] Parts, (ulong Id, string Transform)[] Instances, string Config, string DecalKey, string Decals);

    /// <summary><paramref name="offPlate"/>: the instances on no plate count as one more plate, id 0 (its configuration is the one they are
    /// drawn with); an engine that cannot read them leaves them out.</summary>
    internal static ProjectReadPlan? Plan(JsonElement before, JsonElement after, IReadOnlyDictionary<ulong, string> configsBefore, IReadOnlyDictionary<ulong, string> configsAfter,
        bool offPlate = false)
    {
        try
        {
            if (Objects(before) is not { } oldObjects || Objects(after) is not { } newObjects || oldObjects.Length != newObjects.Length) return null;
            var oldPlates = Plates(before, offPlate); var newPlates = Plates(after, offPlate);
            // Plates, their file indices and members unchanged, in order.
            if (oldPlates.Length != newPlates.Length) return null;
            for (var p = 0; p < oldPlates.Length; p++)
                if (oldPlates[p].Id != newPlates[p].Id || oldPlates[p].FileIndex != newPlates[p].FileIndex || oldPlates[p].Members != newPlates[p].Members) return null;
            var changed = new HashSet<ulong>(); var moved = new HashSet<ulong>(); var decals = new HashSet<ulong>(); var repaint = new HashSet<ulong>();
            var records = new HashSet<ulong>();
            var keysBefore = new Dictionary<(ulong, ulong), string>(); var keysAfter = new Dictionary<(ulong, ulong), string>();
            for (var o = 0; o < oldObjects.Length; o++)
            {
                Obj a = oldObjects[o], b = newObjects[o];
                if (a.Id != b.Id || !a.Instances.Select(x => x.Id).SequenceEqual(b.Instances.Select(x => x.Id))) return null;
                foreach (var part in a.Parts) keysBefore[(a.Id, part.Id)] = part.MeshKey;
                foreach (var part in b.Parts) keysAfter[(b.Id, part.Id)] = part.MeshKey;
                if (a.DecalKey != b.DecalKey) decals.Add(a.Id);
                // The decal record outside its derivation input and outside the scene: only the decal list reads it.
                if (a.Decals != b.Decals) records.Add(a.Id);
                var sameParts = a.Parts.Length == b.Parts.Length && a.Parts.Zip(b.Parts).All(x => x.First.Id == x.Second.Id && x.First.Type == x.Second.Type);
                var sameContent = sameParts && a.Parts.Zip(b.Parts).All(x => x.First.MeshKey == x.Second.MeshKey && x.First.Annotation == x.Second.Annotation && x.First.Config == x.Second.Config)
                    && a.Config == b.Config && a.DecalKey == b.DecalKey;
                var sameMatrices = sameParts && a.Parts.Zip(b.Parts).All(x => x.First.Transform == x.Second.Transform)
                    && a.Instances.Zip(b.Instances).All(x => x.First.Transform == x.Second.Transform);
                if (sameContent && sameMatrices) continue;
                if (sameContent) { moved.Add(a.Id); continue; }
                changed.Add(a.Id);
                if (!sameParts || a.Parts.Zip(b.Parts).Any(x => x.First.Annotation != x.Second.Annotation || x.First.MeshKey != x.Second.MeshKey)) repaint.Add(a.Id);
            }
            var mixedChanged = Raw(before, "mixedFilaments") != Raw(after, "mixedFilaments");
            HashSet<ulong> PlatesOf(IEnumerable<ulong> objects)
            {
                var set = objects.ToHashSet();
                return newPlates.Where(p => p.Objects.Overlaps(set)).Select(p => p.Id).ToHashSet();
            }
            var scene = PlatesOf(changed.Concat(moved));
            foreach (var plate in newPlates)
                if (mixedChanged || !configsBefore.TryGetValue(plate.Id, out var was) || !configsAfter.TryGetValue(plate.Id, out var now) || was != now) scene.Add(plate.Id);
            var paint = PlatesOf(repaint);
            var decalsAfter = newObjects.Any(x => x.DecalKey.Length > 0);
            var effective = PlatesOf(changed.Concat(decals));
            var delta = new ProjectReadDelta(false, changed, moved, decals, records, scene.Union(paint).Union(effective).ToHashSet());
            return new(delta, scene, paint, effective, EffectiveAll: false, EffectiveNone: !decalsAfter, keysBefore, keysAfter);
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException or FormatException or JsonException) { return null; }
    }

    private static string Raw(JsonElement e, string key) => e.TryGetProperty(key, out var v) ? v.GetRawText() : "";

    private static Obj[]? Objects(JsonElement summary)
    {
        if (!summary.TryGetProperty("objects", out var objects) || objects.ValueKind != JsonValueKind.Array) return null;
        var list = new List<Obj>();
        foreach (var o in objects.EnumerateArray())
        {
            if (!o.TryGetProperty("decalKey", out var decal) || decal.ValueKind != JsonValueKind.String) return null;   // an older engine: no keys
            var parts = new List<Part>();
            foreach (var v in o.GetProperty("volumes").EnumerateArray())
            {
                if (!v.TryGetProperty("meshKey", out var mesh) || mesh.ValueKind != JsonValueKind.String) return null;
                parts.Add(new(v.GetProperty("id").GetUInt64(), v.GetProperty("type").GetInt32(), mesh.GetString()!, Raw(v, "annotationKey"), Raw(v, "transform"), Raw(v, "config")));
            }
            var instances = o.GetProperty("instances").EnumerateArray().Select(i => (i.GetProperty("id").GetUInt64(), Raw(i, "transform"))).ToArray();
            // "decals" is absent from an engine that does not list the records: nothing is read again for it, as before.
            list.Add(new(o.GetProperty("id").GetUInt64(), parts.ToArray(), instances, Raw(o, "config"), decal.GetString()!, Raw(o, "decals")));
        }
        return list.ToArray();
    }

    private sealed record PlateRow(ulong Id, int FileIndex, string Members, HashSet<ulong> Objects);

    private static PlateRow[] Plates(JsonElement summary, bool offPlate)
    {
        var rows = ListedPlates(summary);
        return offPlate && ProjectReadAuthority.OffPlateInstances(summary) is { Count: > 0 } loose
            ? [.. rows, new PlateRow(0, -1, string.Join(";", loose.Select(m => m.Object + "/" + m.Instance)), loose.Select(m => m.Object).ToHashSet())] : rows;
    }

    private static PlateRow[] ListedPlates(JsonElement summary) => summary.GetProperty("plates").EnumerateArray().Select(p => new PlateRow(
        p.GetProperty("id").GetUInt64(), p.GetProperty("fileIndex").GetInt32(),
        string.Join(";", p.GetProperty("members").EnumerateArray().Select(m => m.GetProperty("objectId").GetUInt64() + "/" + m.GetProperty("instanceId").GetUInt64())),
        p.GetProperty("members").EnumerateArray().Select(m => m.GetProperty("objectId").GetUInt64()).ToHashSet())).ToArray();
}
