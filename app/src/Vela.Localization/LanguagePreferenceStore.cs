using System.Text.Json.Nodes;
using Vela.Contracts;
namespace Vela.Localization;

public sealed class LanguagePreferenceStore(string path)
{
    private readonly PreferencesTransactionStore transactions = new(path);
    private JsonObject Read()
    {
        var read = transactions.Read();
        if (!read.IsSuccess || read.Value is null) throw new IOException($"{read.ErrorCode}: {read.Message}");
        return JsonNode.Parse(read.Value.Document.GetRawText()) as JsonObject
            ?? throw new IOException("ConfigurationInvalid: Preferences must be a JSON object.");
    }
    public string? Load()
    {
        var root = Read();
        return root["app"] is JsonObject app ? app["language"]?.GetValue<string>() : root["language"]?.GetValue<string>();
    }
    public void Save(string code)
    {
        if (string.IsNullOrWhiteSpace(code)) throw new ArgumentException("Language is required.", nameof(code));
        var saved = transactions.Update(root =>
        {
            var app = root["app"] as JsonObject;
            if (root["app"] is not null && app is null)
                return new(ErrorCode.ConfigurationInvalid, "Preferences app section must be an object.");
            if (app is null) { app = new JsonObject(); root["app"] = app; }
            app["language"] = code;
            // Preserve the legacy read path while publishing the original app.language shape.
            root.Remove("language");
            return new(ErrorCode.Success);
        });
        if (!saved.IsSuccess) throw new IOException($"{saved.ErrorCode}: {saved.Message}");
    }
}
