using System.Text.Json.Nodes;
using Vela.Contracts;
namespace Vela.Localization;

/// <summary>Lix's "auto_generate_gradients" preference in the app section ("true" / "false"; missing = off). On: the engine
/// generates every pairwise mixed filament row and opens projects saved with such rows.</summary>
public sealed class AutoGradientPreferenceStore(string path)
{
    public const string Key = "auto_generate_gradients";
    private readonly PreferencesTransactionStore transactions = new(path);

    /// <summary>A missing key is off, a present one is on when "true" or "1"; an unreadable file counts as missing.</summary>
    public bool Load()
    {
        var read = transactions.Read();
        if (!read.IsSuccess || read.Value is null) return false;
        var app = JsonNode.Parse(read.Value.Document.GetRawText())?["app"] as JsonObject;
        return app?[Key] is JsonValue value && value.TryGetValue<string>(out var text) && text is "true" or "1";
    }

    public KernelResult Save(bool value)
    {
        var saved = transactions.Update(root =>
        {
            if (root["app"] is not null and not JsonObject) return new(ErrorCode.ConfigurationInvalid, "Preferences app section must be an object.");
            var app = root["app"] as JsonObject ?? (JsonObject)(root["app"] = new JsonObject());
            app[Key] = value ? "true" : "false";
            return new(ErrorCode.Success);
        });
        return saved.IsSuccess ? new(ErrorCode.Success) : new(saved.ErrorCode, saved.Message);
    }
}
