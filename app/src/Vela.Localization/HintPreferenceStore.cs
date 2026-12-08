using System.Text.Json.Nodes;
using Vela.Contracts;
namespace Vela.Localization;

/// <summary>Lix's "show_hints" in the app section: whether the daily tips of the slicing progress card are expanded. Missing
/// means collapsed; a present value is expanded only when "true"; an unreadable file counts as missing.</summary>
public sealed class HintPreferenceStore(string path)
{
    public const string Key = "show_hints";
    private readonly PreferencesTransactionStore transactions = new(path);

    public bool LoadExpanded()
    {
        var read = transactions.Read();
        if (!read.IsSuccess || read.Value is null) return false;
        var app = JsonNode.Parse(read.Value.Document.GetRawText())?["app"] as JsonObject;
        return app?[Key] is JsonValue value && value.TryGetValue<string>(out var text) && text == "true";
    }

    public KernelResult SaveExpanded(bool expanded)
    {
        var saved = transactions.Update(root =>
        {
            if (root["app"] is not null and not JsonObject) return new(ErrorCode.ConfigurationInvalid, "Preferences app section must be an object.");
            var app = root["app"] as JsonObject ?? (JsonObject)(root["app"] = new JsonObject());
            app[Key] = expanded ? "true" : "false";
            return new(ErrorCode.Success);
        });
        return saved.IsSuccess ? new(ErrorCode.Success) : new(saved.ErrorCode, saved.Message);
    }
}
