using System.Globalization;
using System.Text.Json.Nodes;
using Vela.Contracts;
using Vela.Localization;
namespace Vela.Desktop.Updates;

/// <summary>
/// The update's values in the app section of preferences.json (D-PKG-003 5): <c>check_for_updates</c> ("true"/"false", missing = on: the
/// check after start-up), <c>skip_version</c> (the version the user chose to skip, the key Bambu Studio and OrcaSlicer use) and
/// <c>update_last_check</c> (UTC time of the last successful check; a record only, no check is skipped by it).
/// </summary>
internal sealed class UpdatePreferences(string path)
{
    internal const string CheckKey = "check_for_updates", SkipKey = "skip_version", LastCheckKey = "update_last_check";
    private readonly PreferencesTransactionStore transactions = new(path);

    internal sealed record Values(bool CheckAtStartup, string? SkipVersion, DateTimeOffset? LastCheck);

    internal Values Load()
    {
        var read = transactions.Read();
        if (!read.IsSuccess || read.Value is null) return new(true, null, null);
        var app = JsonNode.Parse(read.Value.Document.GetRawText())?["app"] as JsonObject;
        string? Text(string key) => app?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        bool? Flag(string key) => app?[key] is JsonValue v ? (v.TryGetValue<bool>(out var b) ? b : v.TryGetValue<string>(out var s) ? s switch { "true" or "1" => true, "false" or "0" => false, _ => null } : null) : null;
        var last = DateTimeOffset.TryParse(Text(LastCheckKey), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : (DateTimeOffset?)null;
        return new(Flag(CheckKey) ?? true, Text(SkipKey), last);
    }

    internal KernelResult SetCheckAtStartup(bool on) => Set(CheckKey, on ? "true" : "false");
    internal KernelResult SetSkip(string? version) => Set(SkipKey, version);
    internal KernelResult SetLastCheck(DateTimeOffset at) => Set(LastCheckKey, at.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture));

    private KernelResult Set(string key, string? value)
    {
        var saved = transactions.Update(root =>
        {
            if (root["app"] is not null and not JsonObject) return new(ErrorCode.ConfigurationInvalid, "Preferences app section must be an object.");
            var app = root["app"] as JsonObject ?? (JsonObject)(root["app"] = new JsonObject());
            if (value is null) app.Remove(key); else app[key] = value;
            return new(ErrorCode.Success);
        });
        return saved.IsSuccess ? new(ErrorCode.Success) : new(saved.ErrorCode, saved.Message);
    }
}
