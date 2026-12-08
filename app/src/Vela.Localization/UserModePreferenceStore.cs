using System.Text.Json.Nodes;
using Vela.Contracts;
namespace Vela.Localization;

/// <summary>Lix's settings visibility "user_mode" in the app section: "simple", "advanced" or "expert" ("develop" reads as
/// advanced). Missing or unreadable: simple.</summary>
public sealed class UserModePreferenceStore(string path)
{
    public const string Key = "user_mode";
    public static readonly string[] Modes = ["simple", "advanced", "expert"];
    private readonly PreferencesTransactionStore transactions = new(path);

    public int Load()
    {
        var read = transactions.Read();
        if (!read.IsSuccess || read.Value is null) return 0;
        var app = JsonNode.Parse(read.Value.Document.GetRawText())?["app"] as JsonObject;
        var text = app?[Key] is JsonValue value && value.TryGetValue<string>(out var stored) ? stored : null;
        return text switch { "expert" => 2, "advanced" or "develop" => 1, _ => 0 };
    }

    public KernelResult Save(int mode)
    {
        if (mode is < 0 or > 2) return new(ErrorCode.InvalidArgument, "Unknown settings mode.");
        var saved = transactions.Update(root =>
        {
            if (root["app"] is not null and not JsonObject) return new(ErrorCode.ConfigurationInvalid, "Preferences app section must be an object.");
            var app = root["app"] as JsonObject ?? (JsonObject)(root["app"] = new JsonObject());
            app[Key] = Modes[mode];
            return new(ErrorCode.Success);
        });
        return saved.IsSuccess ? new(ErrorCode.Success) : new(saved.ErrorCode, saved.Message);
    }
}
