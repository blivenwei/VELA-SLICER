using System.Globalization;
using System.Text.Json.Nodes;
using Vela.Contracts;
namespace Vela.Localization;

/// <summary>Arrange settings in the "arrange" section: spacing and auto rotation per print sequence, and
/// "allow_multi_materials_on_same_plate" for both. Missing or unreadable values: Lix defaults (0 = auto spacing, no rotation,
/// multiple materials allowed). Align to Y axis is not stored.</summary>
public sealed class ArrangePreferenceStore(string path)
{
    public const string Section = "arrange", DistanceKey = "min_object_distance", RotationKey = "enable_rotation",
        MultiMaterialKey = "allow_multi_materials_on_same_plate", AvoidCalibrationKey = "avoid_extrusion_cali_region";
    private readonly PreferencesTransactionStore transactions = new(path);
    private static string Postfix(bool sequential) => sequential ? "_fff_seq_print" : "_fff";

    public (double Spacing, bool Rotation, bool MultiMaterials) Load(bool sequential)
    {
        var read = transactions.Read();
        if (!read.IsSuccess || read.Value is null) return (0, false, true);
        var section = JsonNode.Parse(read.Value.Document.GetRawText())?[Section] as JsonObject;
        string? Get(string key) => section?[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        bool Flag(string key, bool fallback) => Get(key) is { Length: > 0 } text ? text is "1" or "true" : fallback;
        var spacing = double.TryParse(Get(DistanceKey + Postfix(sequential)), NumberStyles.Float, CultureInfo.InvariantCulture, out var stored)
            && ArrangeProtocol.ValidSpacing(stored) ? stored : 0;
        return (spacing, Flag(RotationKey + Postfix(sequential), false), Flag(MultiMaterialKey, true));
    }

    public KernelResult Save(bool sequential, double spacing, bool rotation, bool multiMaterials)
    {
        if (!ArrangeProtocol.ValidSpacing(spacing)) return new(ErrorCode.InvalidArgument, "Spacing out of range.");
        return Update(section =>
        {
            section[DistanceKey + Postfix(sequential)] = spacing.ToString(CultureInfo.InvariantCulture);
            section[RotationKey + Postfix(sequential)] = rotation ? "true" : "false";
            section[MultiMaterialKey] = multiMaterials ? "true" : "false";
        });
    }

    public KernelResult Reset(bool sequential) => Update(section =>
    {
        section.Remove(DistanceKey + Postfix(sequential)); section.Remove(RotationKey + Postfix(sequential));
        section.Remove(MultiMaterialKey); section.Remove(AvoidCalibrationKey);
    });

    private KernelResult Update(Action<JsonObject> change)
    {
        var saved = transactions.Update(root =>
        {
            if (root[Section] is not null and not JsonObject) return new(ErrorCode.ConfigurationInvalid, "Preferences arrange section must be an object.");
            change(root[Section] as JsonObject ?? (JsonObject)(root[Section] = new JsonObject()));
            return new(ErrorCode.Success);
        });
        return saved.IsSuccess ? new(ErrorCode.Success) : new(saved.ErrorCode, saved.Message);
    }
}
