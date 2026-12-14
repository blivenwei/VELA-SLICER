using System.Text.Json.Nodes;
using Vela.Contracts;
namespace Vela.Localization;

/// <summary>"no_webview2_prompt" in the app section ("true" / "false"; missing = off): on, the app does not offer to install a missing
/// Microsoft WebView2 Runtime (D-PKG-002). Set by the offer's "Don't show this again"; "Reset preferences" removes it.</summary>
public sealed class WebView2PromptPreferenceStore(string path)
{
    public const string Key = "no_webview2_prompt";
    private readonly PreferencesTransactionStore transactions = new(path);

    /// <summary>On only when "true"; an unreadable file is off.</summary>
    public bool Load()
    {
        var read = transactions.Read();
        if (!read.IsSuccess || read.Value is null) return false;
        var app = JsonNode.Parse(read.Value.Document.GetRawText())?["app"] as JsonObject;
        return app?[Key] is JsonValue value && value.TryGetValue<string>(out var text) && text == "true";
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
