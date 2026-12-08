using System.Globalization;
using System.Text;
using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

/// <summary>A range followed by its 1-based filament order; End is INT_MAX-1; the first layer has a separate order.</summary>
public sealed record PlateLayerSequence(int Begin, int End, IReadOnlyList<int> Order);

public sealed record PlateSettingsEdit(string Name, string? BedType, string? PrintSequence, bool? SpiralMode,
    IReadOnlyList<int> FirstLayerOrder, IReadOnlyList<PlateLayerSequence> OtherLayers)
{
    public const int EndLayer = int.MaxValue - 1;

    /// <summary>Removes overrides for inherited / automatic values.</summary>
    public IReadOnlyDictionary<string, string?> ConfigurationPatch() => new Dictionary<string, string?>
    {
        ["curr_bed_type"] = BedType,
        ["print_sequence"] = PrintSequence,
        ["spiral_mode"] = SpiralMode is { } spiral ? spiral ? "1" : "0" : null,
        ["first_layer_print_sequence"] = FirstLayerOrder.Count == 0 ? null : Join(FirstLayerOrder),
        ["other_layers_print_sequence"] = OtherLayers.Count == 0 ? null : Join(OtherLayers.SelectMany(r => new[] { r.Begin, r.End }.Concat(r.Order))),
        ["other_layers_print_sequence_nums"] = OtherLayers.Count == 0 ? null : OtherLayers.Count.ToString(CultureInfo.InvariantCulture),
    };

    public string? Validate(int filamentCount)
    {
        if (Name is null || Name.Contains('\0') || Encoding.UTF8.GetByteCount(Name) > PlateOpProtocol.MaximumNameBytes)
            return "A plate name must be at most 255 UTF-8 bytes and contain no NUL.";
        if (PrintSequence is not (null or "by layer" or "by object")) return "Unknown plate print sequence.";
        if (BedType is { } bed && (bed.Length == 0 || bed.Contains('\0'))) return "Unknown plate bed type.";
        if (FirstLayerOrder is null || OtherLayers is null) return "Plate filament sequences are missing.";
        if (FirstLayerOrder.Count != 0 && !ValidOrder(FirstLayerOrder)) return "Filament order must contain distinct available filament numbers.";
        if (OtherLayers.Count > 1024) return "Too many layer ranges.";
        var last = 1;
        var width = OtherLayers.Count == 0 ? 0 : OtherLayers[0].Order.Count;
        foreach (var range in OtherLayers.OrderBy(r => r.Begin))
        {
            if (range.Begin < 2 || range.End < range.Begin || range.End > EndLayer || range.Begin <= last)
                return "Layer ranges must start at layer 2 or later and must not overlap.";
            if (range.Order.Count != width || !ValidOrder(range.Order)) return "Filament order must contain distinct available filament numbers.";
            last = range.End;
        }
        return null;
        bool ValidOrder(IReadOnlyList<int> order) => order.Count > 0 && order.Count <= filamentCount
            && order.Distinct().Count() == order.Count && order.All(n => n >= 1 && n <= filamentCount);
    }

    internal static string Join(IEnumerable<int> values) => string.Join(",", values.Select(n => n.ToString(CultureInfo.InvariantCulture)));

    internal static PlateSettingsEdit Read(string name, JsonElement raw)
    {
        string? Text(string key) => raw.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        static int[] Numbers(string? value) => string.IsNullOrWhiteSpace(value) ? []
            : value.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries).Select(n => int.Parse(n, NumberStyles.Integer, CultureInfo.InvariantCulture)).ToArray();
        var bed = Text("curr_bed_type");
        var sequence = Text("print_sequence");
        var spiralText = Text("spiral_mode");
        bool? spiral = spiralText switch { null => null, "1" or "true" => true, "0" or "false" => false,
            _ => throw new InvalidDataException("Unknown plate spiral mode.") };
        var first = Numbers(Text("first_layer_print_sequence"));
        if (first is [0]) first = [];
        var other = Numbers(Text("other_layers_print_sequence"));
        var count = int.Parse(Text("other_layers_print_sequence_nums") ?? "0", CultureInfo.InvariantCulture);
        if (count < 0 || count > 1024 || count == 0 && other.Length != 0 || count > 0 && (other.Length % count != 0 || other.Length / count < 3))
            throw new InvalidDataException("Invalid native layer sequence encoding.");
        var ranges = new List<PlateLayerSequence>();
        var width = count == 0 ? 0 : other.Length / count;
        for (var i = 0; i < count; i++) ranges.Add(new(other[i * width], other[i * width + 1], other.Skip(i * width + 2).Take(width - 2).ToArray()));
        return new(name, bed == "Default Plate" ? null : bed, sequence == "default" ? null : sequence, spiral, first, ranges.AsReadOnly());
    }
}

public sealed record PlateSettingsState(long SceneRevision, int PlateIndex, ulong EntityId, PlateSettingsEdit Values,
    string GlobalConfigurationJson, bool HasMixedFilaments);
