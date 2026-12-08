using System.Text.Json;
namespace Vela.Contracts;

/// <summary>One warning of a slice: a Print::validate warning (Source "validate") or a PrintStateBase warning of the Print ("print") or
/// of a PrintObject ("object"), as the original Plater shows them; "engine" for warnings SliceCore adds itself (MessageId 0).
/// Level 1 is CRITICAL. ObjectId is the slicing context's native object id; the Worker adds the object's scene summary index (null
/// when no object). A SliceCore reply also gives the message table code ("message_id") and "params" so the UI can show Message in
/// its language. BlocksPrint ("blocksPrint") marks a warning that stops upload and printing of this slice (false for original
/// warnings and older replies). EngineIdCount ("id_count") is the engine's total for the message id before the Worker's 20-per-id cap.</summary>
public sealed record SliceWarning(string Source, string Message, int Level, int MessageId, int? Step, ulong? ObjectId,
    string? OptKey = null, int? ObjectIndex = null, string? EngineMessageId = null, JsonElement? EngineParams = null, bool BlocksPrint = false,
    int? EngineIdCount = null)
{
    /// <summary>Source of the warnings SliceCore forwards that the original has no counterpart for.</summary>
    public const string EngineSource = "engine";

    public const int SlicingReplaceInitEmptyLayers = 1, SlicingNeedSupportOn = 2, SlicingEmptyGcodeLayers = 3;

    public static IReadOnlyList<SliceWarning> ListFromNativeJson(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("warnings", out var items)
                ? FromArray(items) : [];
        }
        catch (JsonException) { return []; }
    }

    public static IReadOnlyList<SliceWarning> FromArray(JsonElement items)
    {
        var result = new List<SliceWarning>();
        if (items.ValueKind != JsonValueKind.Array) return result;
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || Text(item, "message") is not { Length: > 0 } message) continue;
            result.Add(new(Text(item, "source") ?? "", message, Int(item, "level") ?? 0, Int(item, "messageId") ?? 0, Int(item, "step"),
                item.TryGetProperty("objectId", out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetUInt64(out var value) ? value : null,
                Text(item, "optKey"), Int(item, "objectIndex"), Text(item, "message_id"),
                item.TryGetProperty("params", out var ps) && ps.ValueKind == JsonValueKind.Object ? ps.Clone() : null,
                item.TryGetProperty("blocksPrint", out var blocks) && blocks.ValueKind == JsonValueKind.True,
                Int(item, "id_count")));
        }
        return result;
        static string? Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        static int? Int(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;
    }

    /// <summary>The object indices in a scene summary ({"objects":[{"object_id"|"id":..}]}), as <see
    /// cref="SliceConflict.WithObjectIndices"/> does.</summary>
    public static IReadOnlyList<SliceWarning> WithObjectIndices(IReadOnlyList<SliceWarning> warnings, string sceneJson)
    {
        if (warnings.Count == 0) return warnings;
        try
        {
            using var document = JsonDocument.Parse(sceneJson);
            var ids = document.RootElement.GetProperty("objects").EnumerateArray()
                .Select(x => (x.TryGetProperty("object_id", out var id) || x.TryGetProperty("id", out id)) && id.TryGetUInt64(out var value) ? value : (ulong?)null).ToList();
            return warnings.Select(w => w with { ObjectIndex = w.ObjectId is { } value && ids.IndexOf(value) is var at and >= 0 ? at : null }).ToList();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException) { return warnings; }
    }
}
