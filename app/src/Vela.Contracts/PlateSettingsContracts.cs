using System.Text.Json;
namespace Vela.Contracts;

/// <summary>PlateData configuration patch, shared by model plate ops and complete-project settings. Native serialized strings set
/// overrides; null removes them.</summary>
public static class PlateSettingsProtocol
{
    public const string ProjectCommand = "project-plate-settings";
    public static readonly string[] Keys = ["curr_bed_type", "print_sequence", "spiral_mode", "first_layer_print_sequence",
        "other_layers_print_sequence", "other_layers_print_sequence_nums"];
    public static bool ValidPatch(JsonElement patch) => patch.ValueKind == JsonValueKind.Object
        && patch.EnumerateObject().Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() == patch.EnumerateObject().Count()
        && patch.EnumerateObject().All(p => Keys.Contains(p.Name, StringComparer.Ordinal)
            && (p.Value.ValueKind == JsonValueKind.Null || p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() is { Length: <= 65536 } s && !s.Contains('\0')));
}

/// <summary>One complete-project plate edit. Settings: {name, config:{nativeKey:string|null}}. Reply: ProjectWorkerConfigured. The
/// plate entity and all revision bindings must match.</summary>
public sealed record ProjectPlateConfigurationInput(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision,
    long ExpectedSceneRevision, long PublishedSceneRevision, ulong PlateEntityId, JsonElement Settings);
