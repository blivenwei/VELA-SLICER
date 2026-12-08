using System.Text.Json.Nodes;
using Vela.Contracts;
namespace Vela.Application.Decals;

/// <summary>The decal-outline request of the panel's current state (typed text, groups without keys, effect params, the
/// placement's scale part). The key leaves out where the card sits: moving the decal does not ask again.</summary>
public static class DecalOutlineRequest
{
    public static readonly DecalProjectionPlacement Unplaced = new(new(0, 0, 0), new(0, 0, 1), new(0, 1, 0));

    public static JsonObject Payload(DecalEditState state, DecalTextSource source, DecalProjectionPlacement? placement)
    {
        var effect = state.MainRow.Effect;
        var plate = state.PlateRow is not null;
        var groups = state.Rows.Select(r => new DecalGroupSpec(r.Filament, r.Effect)).ToArray();
        var shown = state.Projected ? placement ?? Unplaced : null;
        return DecalPayload.Outline(source, groups, state.Params.ToJson(effect, plate, state.Projected), shown);
    }

    public static string Key(JsonObject payload)
    {
        var copy = (JsonObject)payload.DeepClone();
        if (copy["placement"] is JsonObject p) { p.Remove("centre"); p.Remove("dir"); p.Remove("up"); }
        return copy.ToJsonString();
    }

    public static double Size(JsonObject payload) =>
        payload["source"]?["size"]?.GetValue<double>() is { } s && double.IsFinite(s) ? s : double.NaN;

    /// <summary>The shading cap of the field (mm): the profile width for chamfer / round, else two texels.</summary>
    public static double Cap(DecalShapeParams p) => p.Straight ? 0 : p.Width ?? 0;

    public static (int Main, int Plate) Groups(IReadOnlyList<DecalGroupRow> rows)
    {
        var main = -1; var plate = -1;
        for (var i = 0; i < rows.Count; i++)
        {
            if (rows[i].Effect == DecalProtocol.Plate) { if (plate < 0) plate = i; }
            else if (main < 0) main = i;
        }
        return (main, plate);
    }

    public static (int Main, int Plate) Groups(IReadOnlyList<DecalGroupInfo> groups)
    {
        var main = -1; var plate = -1;
        for (var i = 0; i < groups.Count; i++)
        {
            if (groups[i].Effect == DecalProtocol.Plate) { if (plate < 0) plate = i; }
            else if (main < 0) main = i;
        }
        return (main, plate);
    }
}
