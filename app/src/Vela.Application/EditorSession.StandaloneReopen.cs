using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

// A standalone SliceCore has no full-project authority. A U1 project with settings is imported with the nozzle rules and the
// session adopts SliceCore's composition instead of selecting the presets again (that would replace the stored head values).
public sealed partial class EditorSession
{
    internal const string ReopenSelectionWarning = "已打开，但引擎没有给出预设选择：切片或保存前请重新选择打印机、工艺与耗材。";

    // The preset state adopted from such an import, with the input and rules it came from. While the Document still has both, a
    // resync imports that input again instead of replaying select-presets. FilamentKeys: per slot, the keys the project changed.
    private sealed record ReopenMark(string Input, NozzleRules Rules, string[][] FilamentKeys);
    private readonly ConditionalWeakTable<PresetState, ReopenMark> reopenMarks = new();

    private bool StandaloneReopen(PreparedProjectInput prepared, ProjectOpenIntent intent) =>
        SliceCore is { Standalone: true } && intent != ProjectOpenIntent.ImportGeometry
        && prepared.Metadata.Kind == ProjectInputKind.DeclaredU1Project;

    private ReopenMark? ReopenMarkOf(SceneSnapshot snapshot) =>
        snapshot.Presets is { } presets && reopenMarks.TryGetValue(presets, out var mark)
        && string.Equals(mark.Input, snapshot.KernelInputPath, StringComparison.Ordinal) ? mark : null;

    /// <summary>Per slot, the filament keys a reopened configuration lists as changed (different_settings_to_system).</summary>
    internal static string[][] ReopenedFilamentKeys(string configurationJson)
    {
        using var doc = JsonDocument.Parse(configurationJson);
        if (!doc.RootElement.TryGetProperty("different_settings_to_system", out var listed) || listed.ValueKind != JsonValueKind.String) return [];
        var diffs = SplitStrings(listed.GetString()!);
        return diffs.Length < 3 ? [] : diffs[1..^1].Select(e => e.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToArray();
    }

    /// <summary>The baseline a filament list change compares against: a reopened project's listed filament changes count as edits, so
    /// they follow their slots. Only the compared copy is marked.</summary>
    private string CarryBaseline(SceneSnapshot previous, string baselineJson)
    {
        if (ReopenMarkOf(previous) is not { FilamentKeys.Length: > 0 } mark
            || System.Text.Json.Nodes.JsonNode.Parse(baselineJson) is not System.Text.Json.Nodes.JsonObject baseline) return baselineJson;
        const string Changed = "\u0001";
        // A filament vector has one column per slot and nozzle variant; filament_self_index gives each column's slot (1-based).
        var owners = baseline["filament_self_index"] is System.Text.Json.Nodes.JsonValue index && index.TryGetValue<string>(out var listed)
            ? listed.Split(',').Select(x => int.TryParse(x, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n - 1 : -1).ToArray() : [];
        for (var slot = 0; slot < mark.FilamentKeys.Length; slot++)
            foreach (var key in mark.FilamentKeys[slot])
            {
                if (baseline[key] is not System.Text.Json.Nodes.JsonValue node || !node.TryGetValue<string>(out var text)) continue;
                var separator = text.Contains(';') && !text.Contains(',') ? ';' : ',';
                var items = text.Split(separator);
                if (items.Length == 1) items[0] = Changed;
                else if (items.Length == owners.Length) { for (var i = 0; i < items.Length; i++) if (owners[i] == slot) items[i] = Changed; }
                else if (slot < items.Length) items[slot] = Changed;
                baseline[key] = string.Join(separator, items);
            }
        return baseline.ToJsonString();
    }

    /// <summary>The selection request a reopened project stands for: its presets, maps, rules, and the keys it changed at their
    /// composed values. A later selection change starts from it.</summary>
    internal static PresetSelection ReopenedSelection(JsonElement selection, string configurationJson)
    {
        using var doc = JsonDocument.Parse(configurationJson);
        var config = doc.RootElement;
        string? Value(string key) => config.TryGetProperty(key, out var v) ? v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText() : null;
        string Text(string key) => selection.GetProperty(key).GetString() ?? throw new InvalidDataException("Selection " + key + " is missing.");
        int[] Ints(string key) => selection.GetProperty(key).EnumerateArray().Select(x => x.GetInt32()).ToArray();
        var filaments = selection.GetProperty("filaments").EnumerateArray().Select(x => x.GetString() ?? "").ToArray();
        var heads = FilamentSlots.Heads(configurationJson);
        var diffs = Value("different_settings_to_system") is { } listed ? SplitStrings(listed) : [];
        Dictionary<string, string>? Edits(string? entry, bool process)
        {
            if (string.IsNullOrEmpty(entry)) return null;
            var edits = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var key in entry.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (Value(key) is not { } value) continue;
                if (process && heads > 1 && value.Split(',') is { } columns && columns.Length == heads)
                {
                    // A shared edit is the same on every head after composition; a head value of its own has no place in a narrow process
                    // override (a known gap: it reverts on a later selection change).
                    if (columns.Distinct(StringComparer.Ordinal).Count() != 1) continue;
                    value = columns[0];
                }
                edits[key] = value;
            }
            return edits.Count == 0 ? null : edits;
        }
        // Order: the print preset first, then one entry per filament, the printer last.
        var processEdits = diffs.Length > 0 ? Edits(diffs[0], true) : null;
        var printerEdits = diffs.Length > 1 ? Edits(diffs[^1], false) : null;
        var project = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in new[] { "filament_colour", "nozzle_volume_type" })
            if (Value(key) is { } value) project[key] = value;
        return new(Text("vendor"), Text("printer"), Text("process"), filaments, Ints("filamentMaps"), Ints("filamentVolumeMaps"),
            selection.GetProperty("processFollowsNozzle").GetBoolean(), selection.GetProperty("nozzleFilamentEnabled").GetBoolean(),
            printerEdits, processEdits, project.Count == 0 ? null : project);
    }

    // A serialized string vector: ';' separated, an element with ';' or '"' quoted, '\' escapes.
    internal static string[] SplitStrings(string text)
    {
        var items = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '\\' && i + 1 < text.Length) current.Append(text[++i]);
                else if (c == '"') quoted = false;
                else current.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == ';') { items.Add(current.ToString()); current.Clear(); }
            else current.Append(c);
        }
        items.Add(current.ToString());
        return items.ToArray();
    }
}
