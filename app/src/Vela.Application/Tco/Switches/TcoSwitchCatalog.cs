using System.Collections.Immutable;
using System.Text.Json;
using Vela.Contracts;

namespace Vela.Application.Tco.Switches;

/// <summary>Risk class of a u1tco_* switch: A read-only/advice, B temperature and extrusion, C motion path and Z. <see
/// cref="Unknown"/> is a class letter this build does not know.</summary>
public enum TcoRiskClass { A, B, C, Unknown }

/// <summary>One entry of tco_get_switches: key, type, native default, class, stage. <paramref name="NewProjectDefault"/>: the value a new
/// project takes when tco-switches.json gives none (optional field newProjectDefault); null keeps the class rule.</summary>
public sealed record TcoSwitchInfo(string Key, string Type, string Default, TcoRiskClass RiskClass, string Stage, string? NewProjectDefault = null)
{
    public bool IsBool => Type == "bool";
    public bool IsFloat => Type == "float";
}

/// <summary>The switch list as the native SDK reports it. The native side owns names, classes and defaults; nothing here is hard-coded
/// except the short descriptions shown in the settings panel.</summary>
public sealed class TcoSwitchCatalog
{
    public const int MaximumSwitches = 256;

    private TcoSwitchCatalog(ImmutableArray<TcoSwitchInfo> switches) => Switches = switches;

    public ImmutableArray<TcoSwitchInfo> Switches { get; }

    public TcoSwitchInfo? Find(string key) => Switches.FirstOrDefault(s => s.Key == key);

    public static TcoSwitchCatalog From(IEnumerable<TcoSwitchInfo> switches) => new([.. switches]);

    public static KernelResult<TcoSwitchCatalog> Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return Parse(document.RootElement);
        }
        catch (JsonException ex) { return Fail("tco_get_switches is not JSON: " + ex.Message); }
    }

    public static KernelResult<TcoSwitchCatalog> Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Array) return Fail("tco_get_switches must be a JSON array.");
        if (root.GetArrayLength() > MaximumSwitches) return Fail("tco_get_switches lists too many switches.");
        var list = ImmutableArray.CreateBuilder<TcoSwitchInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in root.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) return Fail("Every switch must be an object.");
            string? key = Text(item, "key"), type = Text(item, "type"), value = Text(item, "default"), category = Text(item, "category"), stage = Text(item, "stage"),
                projectDefault = Text(item, "newProjectDefault");
            if (key is null || !key.StartsWith("u1tco_", StringComparison.Ordinal) || key.Length > 128 || type is null || value is null)
                return Fail("A switch is missing key, type or default, or its key is not u1tco_*.");
            if (!seen.Add(key)) return Fail("Duplicate switch " + key + ".");
            var risk = category switch { "A" => TcoRiskClass.A, "B" => TcoRiskClass.B, "C" => TcoRiskClass.C, _ => TcoRiskClass.Unknown };
            list.Add(new(key, type, value, risk, stage ?? "", projectDefault));
        }
        return new(ErrorCode.Success, new TcoSwitchCatalog(list.ToImmutable()));
    }

    private static KernelResult<TcoSwitchCatalog> Fail(string message) => new(ErrorCode.ProtocolMismatch, null, message);

    private static string? Text(JsonElement item, string name)
        => item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>One plain-language sentence per switch this build knows (English source, translated by the Desktop's supplements). No
    /// IDs, file names or G-code words.</summary>
    public static IReadOnlyDictionary<string, string> Descriptions { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["u1tco_heater_planner"] = "Lets heads that are waiting cool down a little and heats them up again just before their turn.",
        ["u1tco_prime_flow"] = "How fast a head that just took over pushes out filament on the prime tower after the first line (mm³/s). 0 = off.",
        ["u1tco_prime_first_speed"] = "Speed of that first line on the prime tower (mm/s). Only used when the purge speed above is set.",
        ["u1tco_unload_flow_cap"] = "Prints a head's last prime tower lines more slowly before the head is put away.",
        ["u1tco_lane_tower"] = "Plans the prime tower for the whole print: one tower per material group, printed only on layers that change filament. Falls back to the normal tower when no safe layout exists.",
        ["u1tco_prime_by_material"] = "Sets the purge amount for each change from the new filament's material and colour instead of one fixed amount.",
        ["u1tco_purge_exact"] = "Purges exactly the planned amount on the prime tower instead of rounding up to fill whole rows.",
        ["u1tco_tower_change_layers_only"] = "Skips the prime tower on layers without a filament change.",
        ["u1tco_hidden_prime"] = "A head that just took over purges into the hidden infill inside the part instead of on the prime tower.",
        ["u1tco_dock_prime"] = "A head that just took over purges into the waste chute at its parking dock instead of on the prime tower.",
        ["u1tco_adaptive_mesh"] = "Adaptive bed mesh: before the print starts, the printer probes only the area that will be printed (the models and the purge line drawn before printing, with a small margin) instead of the whole bed. Fewer probe points, so the print starts sooner; everything printed is still inside the measured mesh. Off: the whole bed is probed as usual.",
        ["u1tco_progress_markers"] = "Adds progress messages to the print file so print time estimates can learn from real prints.",
        ["u1tco_time_model"] = "Estimates the print time with a model made for the U1.",
        ["u1tco_skip_tower_ironing"] = "Trial: after a head change the nozzle no longer scrubs in a small square on the prime tower before purging. The original does this to wipe off filament that oozed while the head was parked.",
        ["u1tco_bambu_tree_support"] = "Organic tree support with fewer trunks that merge earlier: thin trunks get a single wall and thick ones a second wall only above a diameter set by the filament's impact strength, trunks get a small foot on the plate and hollow trunks get lightning infill inside. Uses noticeably less support material and time and is easier to remove. Turn off to go back to the previous tree.",
        ["u1tco_short_toolchange_retract"] = "Trial: a head that is put away pulls its filament back at most 5 mm instead of up to 10 mm, and pushes the same amount back when it returns.",
        ["u1tco_tower_official_241"] = "After a head change the old head wipes on the tower while it retracts and then leaves quickly, instead of walking back along the tower. Saves time on prints with many head changes. Turn off to go back to the previous tower moves. Projects saved before this option keep the previous moves.",
        ["u1tco_tower_wide_fast_purge"] = "Trial: the prime tower is printed with wider lines (0.8 mm on a 0.4 mm nozzle) and the purge after a head change runs at half speed for the first line and then at full speed, limited only by the filament's maximum flow instead of 90 mm/s. Like the Bambu H3C. The original starts slowly and speeds up over about a dozen lines.",
        ["u1tco_tower_unified_wall_filament"] = "When on, the prime tower's outer wall is printed with the same filament on every layer where possible (the most used filament of the most used material type on the tower). When different materials such as PLA and PETG share a print, this keeps the tower wall layers from parting and the tower from falling over.",
        ["u1tco_tower_first_layer_fill"] = "When on, the first layer of the prime tower fills the space inside the outer wall and its cross ribs that is not used for purging with concentric loops, so the tower holds on to the bed over a larger area.",
    };

    public const string UnknownDescription = "An option added by a newer slicing engine; this version has no description for it.";

    public static string DescriptionOf(string key) => Descriptions.TryGetValue(key, out var text) ? text : UnknownDescription;
}
