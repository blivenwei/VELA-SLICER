using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Application.Device;
using Vela.Contracts;
using Vela.Localization;

namespace Vela.Desktop.Device;

/// <summary>The filament preset chosen for each head, per printer. The U1 stores no preset name, so the app keeps it: preferences
/// "device_filament_presets" { printer key: [head 1..4: { preset, vendor, type, sub_type } or null] }. Only read and written on a
/// pool thread.</summary>
internal sealed class DeviceFilamentPresetStore(string path)
{
    public const string Section = "device_filament_presets";
    private readonly PreferencesTransactionStore transactions = new(path);

    public async Task<DeviceFilamentMemory?[]> LoadAsync(string printer)
    {
        var result = new DeviceFilamentMemory?[PrinterStatusSnapshot.MaximumHeads];
        var read = await transactions.ReadAsync().ConfigureAwait(false);
        if (!read.IsSuccess || read.Value is null) return result;
        if (!read.Value.Document.TryGetProperty(Section, out var section) || section.ValueKind != JsonValueKind.Object
            || !section.TryGetProperty(printer, out var heads) || heads.ValueKind != JsonValueKind.Array) return result;
        var i = 0;
        foreach (var head in heads.EnumerateArray())
        {
            if (i >= result.Length) break;
            if (head.ValueKind == JsonValueKind.Object && Text(head, "preset") is { Length: > 0 } preset)
                result[i] = new(preset, Text(head, "vendor") ?? "", Text(head, "type") ?? "", Text(head, "sub_type") ?? "");
            i++;
        }
        return result;
    }

    public async Task<KernelResult> SaveAsync(string printer, int head, DeviceFilamentMemory memory)
    {
        if (head is < 0 or >= PrinterStatusSnapshot.MaximumHeads) return new(ErrorCode.InvalidArgument, "head");
        var saved = await transactions.UpdateAsync(root =>
        {
            if (root[Section] is not JsonObject section) root[Section] = section = new JsonObject();
            if (section[printer] is not JsonArray heads) section[printer] = heads = new JsonArray();
            while (heads.Count < PrinterStatusSnapshot.MaximumHeads) heads.Add(null);
            heads[head] = new JsonObject { ["preset"] = memory.Preset, ["vendor"] = memory.Vendor, ["type"] = memory.Type, ["sub_type"] = memory.SubType };
            return new(ErrorCode.Success);
        }).ConfigureAwait(false);
        return saved.IsSuccess ? new(ErrorCode.Success) : new(saved.ErrorCode, saved.Message);
    }

    private static string? Text(JsonElement o, string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
