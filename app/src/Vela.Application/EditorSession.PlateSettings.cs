using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Contracts;
namespace Vela.Application;

public sealed partial class EditorSession
{
    /// <summary>A revision-bound edit snapshot. Raw plate overrides stay separate from the global values.</summary>
    public KernelResult<PlateSettingsState> GetPlateSettings(int index)
    {
        var snapshot = Document.Snapshot();
        var plates = ReadPlates(snapshot);
        if (index < 0 || index >= plates.Count) return new(ErrorCode.InvalidArgument, null, "Unknown plate.");
        try
        {
            var plate = plates[index];
            var list = snapshot.ProjectAuthority is { } authority ? authority.Summary.GetProperty("plates")
                : snapshot.Geometry!.Json.GetProperty("plates").GetProperty("plates");
            var raw = list[index].GetProperty("config");
            var values = PlateSettingsEdit.Read(plate.Name, raw);
            var invalid = values.Validate(FilamentSlots.Count(snapshot.ConfigurationJson));
            if (invalid is not null) return new(ErrorCode.ConfigurationInvalid, null, invalid);
            var global = GlobalPlateConfiguration(snapshot);
            using var config = JsonDocument.Parse(global);
            var mixed = config.RootElement.TryGetProperty("filament_is_mixed", out var flags) && flags.ValueKind == JsonValueKind.String
                && (flags.GetString() ?? "").Split([';', ',']).Any(x => x.Trim() is "1" or "true");
            return new(ErrorCode.Success, new(snapshot.Revision, index, plate.EntityId, values, global, mixed));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or InvalidDataException or FormatException or OverflowException)
        { return new(ErrorCode.ConfigurationInvalid, null, ex.Message); }
    }

    /// <summary>Global values underneath plate overrides (the sidebar's global bed selection).</summary>
    public static string GlobalPlateConfiguration(SceneSnapshot snapshot)
    {
        if (snapshot.ProjectAuthority is not { } authority) return snapshot.ConfigurationJson;
        if (authority.Summary.TryGetProperty("effectiveGlobalConfig", out var effective) && effective.ValueKind == JsonValueKind.Object)
            return effective.GetRawText();
        var global = JsonNode.Parse(authority.Summary.GetProperty("globalConfig").GetRawText())!.AsObject();
        if (JsonNode.Parse(authority.GlobalOverridesJson) is JsonObject layer)
            foreach (var (key, value) in layer) global[key] = value?.DeepClone();
        return global.ToJsonString();
    }

    public async Task<KernelResult> SetPlateSettingsAsync(int index, PlateSettingsEdit edit, long expectedRevision, CancellationToken ct = default)
    {
        if (edit is null) return new(ErrorCode.InvalidArgument, "Plate settings are missing.");
        var before = GetPlateSettings(index);
        if (!before.IsSuccess || before.Value is null) return new(before.ErrorCode, before.Message);
        if (before.Value.SceneRevision != expectedRevision) return new(ErrorCode.Cancelled, "Scene changed while editing plate settings.");
        var snapshot = Document.Snapshot();
        var invalid = edit.Validate(FilamentSlots.Count(snapshot.ConfigurationJson));
        if (invalid is not null) return new(ErrorCode.InvalidArgument, invalid);
        var patch = edit.ConfigurationPatch();
        if (edit.Name == before.Value.Values.Name && patch.OrderBy(p => p.Key).SequenceEqual(before.Value.Values.ConfigurationPatch().OrderBy(p => p.Key)))
            return new(ErrorCode.Success);
        if (snapshot.ProjectAuthority is null)
        {
            var result = await PlateOpAsync(PlateOp.Settings, index, name: edit.Name, config: patch, expectedRevision: expectedRevision, ct: ct);
            return await FollowPlateBedTypesAsync(new(result.ErrorCode, result.Message), ct);
        }
        var settings = JsonSerializer.SerializeToElement(new { name = edit.Name, config = patch });
        var plateId = before.Value.EntityId;
        return await FollowPlateBedTypesAsync(await ChangeWithRestorePointsAsync((scene, authority) =>
        {
            if (scene.Revision != expectedRevision || !ReadPlates(scene).Any(p => p.EntityId == plateId))
                return (null, null, new(ErrorCode.Cancelled, "Scene changed while editing plate settings."));
            return (PlateSettingsProtocol.ProjectCommand, new ProjectPlateConfigurationInput(SessionId, authority.AuthorityId, authority.NativeRevision,
                scene.Revision, checked(scene.Revision + 1), plateId, settings), null);
        }, rebaseline: false, ct), ct);
    }

    /// <summary>After a plate's own bed type changed: support_multi_bed_types follows the plates in use (D-BED-001 0.3), as its own step.</summary>
    private async Task<KernelResult> FollowPlateBedTypesAsync(KernelResult result, CancellationToken ct)
    {
        if (!result.IsSuccess || MultiBedTypesAfterPlateEdit(Document.Snapshot()) is not { } value) return result;
        var follow = await SetParametersAsync(new Dictionary<string, string> { [MultiBedTypesKey] = value }, ct);
        return follow.IsSuccess ? result : follow;
    }

    // A plate settings step (including the vase-related object options) restores its native snapshot as one undo step.
    private static string PlateHistoryConfiguration(ProjectReadAuthority authority) =>
        JsonSerializer.Serialize(authority.Summary.GetProperty("plates").EnumerateArray()
            .Select(p => new { id = p.GetProperty("id").GetUInt64(), name = p.GetProperty("name").GetString(),
                locked = p.TryGetProperty("locked", out var locked) && locked.ValueKind == JsonValueKind.True, config = p.GetProperty("config") }));
}
