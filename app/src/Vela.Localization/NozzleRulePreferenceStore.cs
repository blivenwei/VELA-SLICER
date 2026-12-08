using System.Text.Json.Nodes;
using Vela.Contracts;
namespace Vela.Localization;

/// <summary>Lix's nozzle size preferences in the app section: "filament_follows_nozzle" and "process_follows_nozzle"
/// ("true" / "false"; missing = on).</summary>
public sealed class NozzleRulePreferenceStore(string path)
{
    public const string FilamentKey = "filament_follows_nozzle", ProcessKey = "process_follows_nozzle";
    private readonly PreferencesTransactionStore transactions = new(path);

    /// <summary>A missing key is on, a present one is on when "true" or "1"; an unreadable file counts as missing keys.</summary>
    public (bool ProcessFollowsNozzle, bool FilamentFollowsNozzle) Load()
    {
        var read = transactions.Read();
        if (!read.IsSuccess || read.Value is null) return (true, true);
        var app = JsonNode.Parse(read.Value.Document.GetRawText())?["app"] as JsonObject;
        bool Get(string key) => app?[key] is not JsonValue value || value.TryGetValue<string>(out var text) && text is "true" or "1";
        return (Get(ProcessKey), Get(FilamentKey));
    }

    public KernelResult Save(string key, bool value)
    {
        if (key is not (FilamentKey or ProcessKey)) return new(ErrorCode.InvalidArgument, "Unknown nozzle preference.");
        var saved = transactions.Update(root =>
        {
            if (root["app"] is not null and not JsonObject) return new(ErrorCode.ConfigurationInvalid, "Preferences app section must be an object.");
            var app = root["app"] as JsonObject ?? (JsonObject)(root["app"] = new JsonObject());
            app[key] = value ? "true" : "false";
            return new(ErrorCode.Success);
        });
        return saved.IsSuccess ? new(ErrorCode.Success) : new(saved.ErrorCode, saved.Message);
    }
}
