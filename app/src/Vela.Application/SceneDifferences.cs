using System.Globalization;
using System.Text.Json;
namespace Vela.Application;

/// <summary>One place where the engine's scene and the scene the application shows differ: <paramref name="Path"/> in the scene
/// summary (objects[0].volumes[1].name), then the engine's value and the shown value as JSON text (null: the key or the item is
/// absent). <paramref name="Replayable"/>: the own filament number of an object or a part, which undo and redo set with a command;
/// any other difference comes back only through the restore point of the shown state.</summary>
public sealed record SceneDifference(string Path, string? Engine, string? Shown, bool Replayable);

/// <summary>What the engine holds against what the application shows (engine D-PRJ-004 15.5): the subtrees "objects" and "plates"
/// of two scene summaries, key by key, arrays by index. Both summaries come from the same engine, so a value is compared as
/// written; a number also by its value.
/// Left out, each for its own reason:
/// artifactState: the state of the plate's slice result, not content of the document;
/// processSources: the engine derives it from how the state was reached (empty after any step that copies the project state);
/// assembleTransform, offsetToAssembly (assemble_transform, offset_to_assembly in a model-mode scene): the placement in the
/// assembly view, which belongs to the assembly model and is not part of an undo step of the prepare model.
/// An object without a filament number of its own prints with filament 1, so "none", 0 and 1 are one value there; a part without
/// one follows its object, so "none" and 0 are one value.
/// The numbers a model-mode scene gives its objects, parts and instances (object_id, volume_id, instance_id) are no content.
/// A file the engine reads again for a slice, an undo or a redo keeps them (engine D-SES-001 section 10), but a restarted engine
/// knows no file and numbers everything anew. The scene shown may therefore carry another numbering than the engine's scene of the
/// same model (PlateResultFingerprint leaves the numbers out for the same reason; KeepSelection follows them). With
/// <c>renumbered</c> the two numberings are matched item by item, and a plate's member (objectId, instanceId) is the same when it
/// names the same object and instance by position. A complete project keeps its numbers; there they are compared as values.</summary>
internal static class SceneDifferences
{
    /// <summary>Most entries one comparison lists; a scene that differs in more places lists the first ones.</summary>
    internal const int Maximum = 64;
    private const int MaximumValueLength = 160;
    private static readonly HashSet<string> Excluded = new(StringComparer.Ordinal)
    { "artifactState", "processSources", "assembleTransform", "assemble_transform", "offsetToAssembly", "offset_to_assembly" };

    // What a value is, so that the settings of an object and of a part are read by their meaning.
    private enum Kind { Other, Objects, Object, Parts, Part, ObjectConfig, PartConfig }

    /// <param name="renumbered">The two are model-mode scenes that may number their objects, parts and instances differently
    /// (after a re-import; see the class).</param>
    internal static IReadOnlyList<SceneDifference> Between(JsonElement engine, JsonElement shown, bool renumbered = false)
    {
        var found = new List<SceneDifference>();
        if (engine.ValueKind != JsonValueKind.Object || shown.ValueKind != JsonValueKind.Object)
        {
            if (engine.ValueKind != shown.ValueKind) found.Add(new("", Text(engine), Text(shown), false));
            return found;
        }
        var numbers = renumbered ? Numbering.Of(engine, shown) : null;
        Member(found, "", "objects", engine, shown, Kind.Objects, numbers);
        Member(found, "", "plates", engine, shown, Kind.Other, numbers);
        return found;
    }

    /// <summary>The engine's number of each object and instance against the shown scene's number of the item at the same place.</summary>
    private sealed class Numbering
    {
        private readonly Dictionary<string, string> objects = new(StringComparer.Ordinal), instances = new(StringComparer.Ordinal);

        internal static Numbering Of(JsonElement engine, JsonElement shown)
        {
            var numbers = new Numbering();
            if (!engine.TryGetProperty("objects", out var a) || !shown.TryGetProperty("objects", out var b)
                || a.ValueKind != JsonValueKind.Array || b.ValueKind != JsonValueKind.Array) return numbers;
            for (var o = 0; o < Math.Min(a.GetArrayLength(), b.GetArrayLength()); o++)
            {
                Pair(numbers.objects, a[o], b[o], "object_id");
                if (a[o].ValueKind != JsonValueKind.Object || b[o].ValueKind != JsonValueKind.Object || !a[o].TryGetProperty("instances", out var x)
                    || !b[o].TryGetProperty("instances", out var y) || x.ValueKind != JsonValueKind.Array || y.ValueKind != JsonValueKind.Array) continue;
                for (var i = 0; i < Math.Min(x.GetArrayLength(), y.GetArrayLength()); i++) Pair(numbers.instances, x[i], y[i], "instance_id");
            }
            return numbers;
        }

        private static void Pair(Dictionary<string, string> map, JsonElement engine, JsonElement shown, string key)
        {
            if (engine.ValueKind == JsonValueKind.Object && shown.ValueKind == JsonValueKind.Object
                && engine.TryGetProperty(key, out var held) && shown.TryGetProperty(key, out var seen)) map.TryAdd(held.GetRawText(), seen.GetRawText());
        }

        /// <summary>Whether <paramref name="name"/> holds the same thing in both scenes; null when it is no number of an object,
        /// a part or an instance. A number an item carries itself is the same by its place; a member's number is the same when the
        /// engine's number stands for the shown one.</summary>
        internal bool? Same(string name, JsonElement engine, JsonElement shown) => name switch
        {
            "object_id" or "volume_id" or "instance_id" => true,
            "objectId" => objects.TryGetValue(engine.GetRawText(), out var seen) && seen == shown.GetRawText(),
            "instanceId" => instances.TryGetValue(engine.GetRawText(), out var seen) && seen == shown.GetRawText(),
            _ => null,
        };
    }

    private static void Member(List<SceneDifference> found, string parent, string name, JsonElement engine, JsonElement shown, Kind kind, Numbering? numbers)
    {
        if (found.Count >= Maximum) return;
        var path = parent.Length == 0 ? name : parent + "." + name;
        var a = engine.TryGetProperty(name, out var x); var b = shown.TryGetProperty(name, out var y);
        if (!a && !b) return;
        if (kind is Kind.ObjectConfig or Kind.PartConfig) { Config(found, path, a ? x : default, b ? y : default, kind == Kind.PartConfig); return; }
        if (a != b) { found.Add(new(path, Text(x), Text(y), false)); return; }
        if (numbers?.Same(name, x, y) is { } same) { if (!same) found.Add(new(path, Text(x), Text(y), false)); return; }
        Value(found, path, x, y, kind, numbers);
    }

    private static void Value(List<SceneDifference> found, string path, JsonElement engine, JsonElement shown, Kind kind, Numbering? numbers)
    {
        if (found.Count >= Maximum) return;
        if (engine.ValueKind == JsonValueKind.Object && shown.ValueKind == JsonValueKind.Object)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in engine.EnumerateObject().Concat(shown.EnumerateObject()))
            {
                if (Excluded.Contains(property.Name) || !seen.Add(property.Name)) continue;
                Member(found, path, property.Name, engine, shown, property.Name switch
                {
                    "volumes" when kind == Kind.Object => Kind.Parts,
                    "config" when kind == Kind.Object => Kind.ObjectConfig,
                    "config" when kind == Kind.Part => Kind.PartConfig,
                    _ => Kind.Other,
                }, numbers);
            }
            return;
        }
        if (engine.ValueKind == JsonValueKind.Array && shown.ValueKind == JsonValueKind.Array)
        {
            var count = engine.GetArrayLength(); var other = shown.GetArrayLength();
            if (count != other) found.Add(new(path + ".length", count.ToString(CultureInfo.InvariantCulture), other.ToString(CultureInfo.InvariantCulture), false));
            var item = kind switch { Kind.Objects => Kind.Object, Kind.Parts => Kind.Part, _ => Kind.Other };
            for (var i = 0; i < Math.Min(count, other) && found.Count < Maximum; i++) Value(found, path + "[" + i.ToString(CultureInfo.InvariantCulture) + "]", engine[i], shown[i], item, numbers);
            return;
        }
        if (!SameScalar(engine, shown)) found.Add(new(path, Text(engine), Text(shown), false));
    }

    /// <summary>The settings of an object or a part: absent and empty are the same; "extruder" by its meaning (see the class).</summary>
    private static void Config(List<SceneDifference> found, string path, JsonElement engine, JsonElement shown, bool part)
    {
        var a = engine.ValueKind == JsonValueKind.Object; var b = shown.ValueKind == JsonValueKind.Object;
        if (engine.ValueKind is not (JsonValueKind.Object or JsonValueKind.Undefined or JsonValueKind.Null)
            || shown.ValueKind is not (JsonValueKind.Object or JsonValueKind.Undefined or JsonValueKind.Null))
        { if (!SameScalar(engine, shown)) found.Add(new(path, Text(engine), Text(shown), false)); return; }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in Properties(engine).Concat(Properties(shown)))
        {
            if (found.Count >= Maximum) return;
            if (!seen.Add(property.Name)) continue;
            var x = a && engine.TryGetProperty(property.Name, out var held) ? held : default;
            var y = b && shown.TryGetProperty(property.Name, out var seenValue) ? seenValue : default;
            var key = path + "." + property.Name;
            if (property.Name == "extruder" && Filament(x, part) is { } own && Filament(y, part) is { } other)
            {
                if (own != other) found.Add(new(key, own.ToString(CultureInfo.InvariantCulture), other.ToString(CultureInfo.InvariantCulture), true));
                continue;
            }
            if (x.ValueKind == JsonValueKind.Undefined || y.ValueKind == JsonValueKind.Undefined) { found.Add(new(key, Text(x), Text(y), false)); continue; }
            Value(found, key, x, y, Kind.Other, null);   // settings hold no number of an object, a part or an instance
        }
    }

    /// <summary>The filament number a settings value stands for; null when it is no number.</summary>
    private static int? Filament(JsonElement value, bool part)
    {
        int number;
        switch (value.ValueKind)
        {
            case JsonValueKind.Undefined or JsonValueKind.Null: number = 0; break;
            case JsonValueKind.String when int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var text): number = text; break;
            case JsonValueKind.Number when value.TryGetInt32(out var plain): number = plain; break;
            default: return null;
        }
        return part ? Math.Max(0, number) : Math.Max(1, number);
    }

    private static bool SameScalar(JsonElement a, JsonElement b)
    {
        if (a.ValueKind != b.ValueKind) return false;
        return a.ValueKind switch
        {
            JsonValueKind.String => string.Equals(a.GetString(), b.GetString(), StringComparison.Ordinal),
            JsonValueKind.Number => a.GetRawText() == b.GetRawText() || a.TryGetDouble(out var x) && b.TryGetDouble(out var y) && x.Equals(y),
            JsonValueKind.Object or JsonValueKind.Array => a.GetRawText() == b.GetRawText(),
            _ => true,
        };
    }

    private static IEnumerable<JsonProperty> Properties(JsonElement value) => value.ValueKind == JsonValueKind.Object ? value.EnumerateObject() : [];

    /// <summary>A value as JSON text, shortened; null for an absent one.</summary>
    private static string? Text(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Undefined) return null;
        var text = value.GetRawText();
        return text.Length <= MaximumValueLength ? text : text[..MaximumValueLength] + "…";
    }
}
