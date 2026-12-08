using System.Text.Json.Nodes;
using Vela.Contracts;
namespace Vela.Localization;

/// <summary>The system filament presets shown in the sidebar filament lists (upstream AppConfig section "filaments": a vendor
/// filament is visible when listed, user presets always). Stored as the preferences' "filaments" string array (the shape
/// PreferencesTransactionStore requires for that key). Without the key every filament is visible (known difference: upstream
/// falls back to the printer model's default_materials).</summary>
public sealed class InstalledFilamentStore(string path)
{
    public const string Section = "filaments";
    private readonly PreferencesTransactionStore transactions = new(path);

    public IReadOnlySet<string>? Load()
    {
        var read = transactions.Read();
        if (!read.IsSuccess || read.Value is null) return null;
        if (JsonNode.Parse(read.Value.Document.GetRawText())?[Section] is not JsonArray section) return null;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in section)
            if (value is JsonValue v && v.TryGetValue<string>(out var text)) names.Add(text);
        return names;
    }

    public static bool IsVisible(IReadOnlySet<string>? installed, string name) => installed is null || installed.Contains(name);

    public KernelResult Save(IEnumerable<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        var saved = transactions.Update(root =>
        {
            root[Section] = new JsonArray(names.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(n => (JsonNode?)n).ToArray());
            return new(ErrorCode.Success);
        });
        return saved.IsSuccess ? new(ErrorCode.Success) : new(saved.ErrorCode, saved.Message);
    }
}
