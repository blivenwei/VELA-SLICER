using System.Text.Json;

namespace Vela.Application;

/// <summary>The preview's colour-print palette as Lix builds it: slot colours, then every colour change of the plate in order, then
/// grey #808080 for pauses and custom G-code. The native renderer refuses a move whose colour-print id the palette does not cover.</summary>
public static class ColorPrintPalette
{
    public sealed record Item(int Type, string Color);

    public const int ColorChange = 0;
    public const string Grey = "#808080";

    public static IReadOnlyList<string> Build(IReadOnlyList<string> slotColours, IReadOnlyList<Item> codes)
    {
        var colours = slotColours.ToList();
        if (codes.Count == 0) return colours;
        foreach (var code in codes)
            if (code.Type == ColorChange) colours.Add(Valid(code.Color) ? code.Color : Grey);
        colours.Add(Grey);
        return colours;
    }

    public static IReadOnlyList<Item>? Parse(JsonElement list)
    {
        if (list.ValueKind != JsonValueKind.Array) return null;
        var items = new List<Item>();
        foreach (var code in list.EnumerateArray())
        {
            // Unreadable optional metadata: null, the palette falls back ("type":"0" must not throw).
            if (code.ValueKind != JsonValueKind.Object || !code.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.Number || !type.TryGetInt32(out var value)) return null;
            items.Add(new(value, code.TryGetProperty("color", out var color) && color.ValueKind == JsonValueKind.String ? color.GetString()! : ""));
        }
        return items;
    }

    public static IReadOnlyList<Item> OfProject(SceneSnapshot snapshot)
    {
        if (snapshot.ProjectAuthority is not { } authority || !authority.Summary.TryGetProperty("plates", out var plates) || plates.ValueKind != JsonValueKind.Array)
            return [];
        foreach (var plate in plates.EnumerateArray())
            if (plate.TryGetProperty("id", out var id) && id.TryGetUInt64(out var value) && value == authority.ActivePlateId
                && plate.TryGetProperty("customGcode", out var list))
                return Parse(list) ?? [];
        return [];
    }

    private static bool Valid(string colour) => colour.Length == 7 && colour[0] == '#'
        && uint.TryParse(colour.AsSpan(1), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out _);
}
