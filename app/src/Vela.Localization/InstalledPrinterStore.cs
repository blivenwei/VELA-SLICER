using System.Text.Json.Nodes;
using Vela.Contracts;
namespace Vela.Localization;

public sealed record InstalledPrinterModel(string Vendor, string Model, IReadOnlyList<string> Nozzles);

/// <summary>The printers shown in the Prepare printer list, Lix AppConfig "models": [{vendor, model, nozzle_diameter "0.4;0.6"}].
/// A system printer preset is visible when its (vendor, printer_model, printer_variant) is listed. Without a "models" entry the
/// list is Lix's cancelled-guide default, Snapmaker / Snapmaker U1 / 0.4.</summary>
public sealed class InstalledPrinterStore(string path)
{
    public const string Section = "models";
    public static readonly IReadOnlyList<InstalledPrinterModel> Default = [new("Snapmaker", "Snapmaker U1", ["0.4"])];
    private readonly PreferencesTransactionStore transactions = new(path);

    /// <summary>The stored models; the default when none is stored or the section is unreadable (models with no nozzle are skipped as Lix writes them).</summary>
    public IReadOnlyList<InstalledPrinterModel> Load()
    {
        var read = transactions.Read();
        if (!read.IsSuccess || read.Value is null) return Default;
        if (JsonNode.Parse(read.Value.Document.GetRawText())?[Section] is not JsonArray array) return Default;
        var models = new List<InstalledPrinterModel>();
        foreach (var item in array)
        {
            if (item is not JsonObject o) continue;
            string? Text(string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            if (Text("vendor") is not { Length: > 0 } vendor || Text("model") is not { Length: > 0 } model) continue;
            var nozzles = (Text("nozzle_diameter") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (nozzles.Length > 0) models.Add(new(vendor, model, nozzles));
        }
        return models;
    }

    public static bool IsVisible(IReadOnlyList<InstalledPrinterModel> models, string vendor, string? model, string? variant) =>
        model is not null && models.Any(m => m.Vendor == vendor && m.Model == model && (variant is null || m.Nozzles.Contains(variant)));

    public KernelResult Save(IReadOnlyList<InstalledPrinterModel> models)
    {
        ArgumentNullException.ThrowIfNull(models);
        var saved = transactions.Update(root =>
        {
            var array = new JsonArray();
            foreach (var m in models.Where(m => m.Nozzles.Count > 0))
                array.Add((JsonNode)new JsonObject { ["vendor"] = m.Vendor, ["model"] = m.Model, ["nozzle_diameter"] = string.Join(';', m.Nozzles) });
            root[Section] = array;
            return new(ErrorCode.Success);
        });
        return saved.IsSuccess ? new(ErrorCode.Success) : new(saved.ErrorCode, saved.Message);
    }
}
