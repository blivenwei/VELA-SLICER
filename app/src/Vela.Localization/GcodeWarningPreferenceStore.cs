using System.Text.Json.Nodes;
using Vela.Contracts;
namespace Vela.Localization;

/// <summary>"no_warn_when_modified_gcodes" in the app section ("true" / "false"; missing = off): on, opening a project shows no
/// "Customized Preset" notice. Set by the notice's "Don't show again" and by the matching Preferences row.</summary>
public sealed class GcodeWarningPreferenceStore(string path)
{
    public const string Key = "no_warn_when_modified_gcodes";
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
