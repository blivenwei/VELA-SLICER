using System.Text.Json;
using Vela.Application;
using Vela.Localization;
namespace Vela.Desktop;

/// <summary>SliceCore messages in the UI language. SliceCore writes English plus message_id + params; the table ships with the
/// SliceCore build named by VELA_SLICECORE_WORKER. No SliceCore, no table, an unknown id or any rendering failure: the English message
/// is shown. libslic3r messages carry no message_id and pass through unchanged. To turn it off, remove the build's
/// assets/i18n/messages.json.</summary>
internal static class EngineText
{
    // The original engine translates these while it formats them (libslic3r L() through the GUI's translate callback); a SliceCore
    // worker sends them formatted in English. Templates with %1% and the "name + suffix" forms the original concatenates (the suffix
    // alone is in the catalog).
    private static readonly string[] SceneTemplates = ["%1% is too close to others, and collisions may be caused."];
    private static readonly string[] SceneSuffixes =
    [
        " is too close to others, and collisions may be caused.\n",
        " is too close to exclusion area, there may be collisions when printing.",
        " is too close to clumping detection area, there may be collisions when printing.",
        " is too close to an exclusion area, and collisions will be caused.\n",
        " is too close to clumping detection area, and collisions will be caused.\n",
    ];

    /// <summary>A scene check message from the engine in the UI language, line by line: a catalog entry, or one of the original's
    /// formatted forms with an object name (the name is kept, "Prime Tower" translated). Unknown lines stay as they are. The original
    /// appends the tower line without a line break; that join is kept.</summary>
    public static string SceneMessage(string message) => DecalSceneMessage?.Invoke(message) ?? WithAutoGradientsHint(message, SceneLines(message));

    /// <summary>The scene check's decal sentences carry codes; the main window rewrites them from the decal list. Null: not a decal
    /// sentence.</summary>
    internal static Func<string, string?>? DecalSceneMessage { get; set; }

    internal const string AutoGradientsHint = "This project uses automatically generated mixed filaments. Turn on \"Auto-generate mixed gradients\" "
        + "in Preferences, then reopen the project.";

    // SliceCore's slice support reason MIX_UNSUPPORTED_INTERIM.auto_rows says the same of a model.
    private const string AutoRowsReasonText = "mixed filament definitions contain automatic (non-custom) rows";

    /// <summary>The hint for the engine's refusal of persisted automatic mixed rows (the "auto_generate_gradients" preference was
    /// off); null for any other message. Matches the engine's English text, so pass the message before it is translated.</summary>
    public static string? AutoGradientsHintFor(string? message) =>
        message is not null && (message.Contains(EditorSession.AutoGradientsRefusalText, StringComparison.Ordinal)
            || message.Contains(AutoRowsReasonText, StringComparison.Ordinal)) ? LocalText.Get(AutoGradientsHint) : null;

    /// <summary>An engine message in the UI language (catalog entry or as is), followed by the hint above when it applies.</summary>
    public static string Message(string? message) => WithAutoGradientsHint(message, LocalText.Get(message ?? ""));

    private static string WithAutoGradientsHint(string? english, string shown) =>
        AutoGradientsHintFor(english) is { } hint ? shown + "\n" + hint : shown;

    private static string SceneLines(string message)
    {
        var lines = message.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var tower = line.IndexOf("Prime Tower is too close", StringComparison.Ordinal);
            lines[i] = tower > 0 ? SceneLine(line[..tower]) + SceneLine(line[tower..]) : SceneLine(line);
        }
        return string.Join('\n', lines);
    }

    private static string SceneLine(string line)
    {
        if (line.Length == 0) return line;
        if (LocalText.Get(line) is { } direct && direct != line) return direct;
        // Objects: the original formats "%1% is too close to others, ..." from the catalog template.
        const string others = " is too close to others, and collisions may be caused.";
        if (line.EndsWith(others, StringComparison.Ordinal) && line.Length > others.Length && !line.StartsWith("Prime Tower", StringComparison.Ordinal)
            && LocalText.Get(SceneTemplates[0]) is { } template && template != SceneTemplates[0])
            return template.Replace("%1%", line[..^others.Length], StringComparison.Ordinal);
        // "name" + suffix: the suffix alone is in the catalog; "Prime Tower" is translated too.
        foreach (var suffix in SceneSuffixes)
        {
            var english = suffix.TrimEnd('\n');
            if (line.Length <= english.Length || !line.EndsWith(english, StringComparison.Ordinal)) continue;
            var translated = LocalText.Get(suffix);
            if (translated == suffix) continue;
            var name = line[..^english.Length];
            return (name == "Prime Tower" ? LocalText.Get("Prime Tower") : name) + translated.TrimEnd('\n');
        }
        return line;
    }

    private static readonly Lazy<EngineMessageTable?> Table = new(Load);

    private static EngineMessageTable? Load()
    {
        if (Environment.GetEnvironmentVariable(Vela.Application.DeploymentPaths.FrontWorkerEnvironment) is not { Length: > 0 } executable) return null;
        var table = EngineMessageTable.Load(executable, out var note);
        if (table is null) Vela.Application.Diagnostics.AppLog.Warning("i18n", note + "; SliceCore messages show in English");
        else Vela.Application.Diagnostics.AppLog.Info("i18n", note);
        return table;
    }

    public static string Render(string? messageId, JsonElement? parameters, string english, Func<string, string?>? resolveRef = null)
    {
        if (messageId is null) return english;
        try { return EngineMessageRenderer.Render(Table.Value, LocalText.Current, messageId, parameters, english, resolveRef); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or FormatException)
        {
            Vela.Application.Diagnostics.AppLog.Warning("i18n", "message " + messageId + " not rendered: " + ex.Message);
            return english;
        }
    }

    /// <summary>A failed slice's message in the UI language. The reply data has error, hint and reasons, each with message_id +
    /// params; its message is the hint's text when there is one, otherwise the error's. A ref parameter is rendered from the item it
    /// points at (a reason's sentence without the "&lt;code&gt;: " frame of its message; a template that shows the code has its own
    /// untranslated {code}); any other ref keeps its English value. Only a message equal to that English text is replaced.</summary>
    public static string? SliceFailure(Vela.Application.SliceFailureReply? reply, string? message)
    {
        if (message is null || reply is null || reply.Message != message || reply.Data is not { ValueKind: JsonValueKind.Object } data) return message;
        if (Item(data, "hint") is { } hint && Text(hint, "text") == message)
            return Render(Text(hint, "key"), Params(hint), message);
        if (Item(data, "error") is { } error && Text(error, "message") == message)
            return Render(Text(error, "message_id"), Params(error), message, reference => Reference(data, reference));
        return message;
    }

    /// <summary>What a failed slice tells the user, in the UI language: for a scene check failure (E-SCENE-VALIDATION) only the
    /// failed checks' own sentences, one per line, without the engine's frame (pipeline stage name, option key, "and N more");
    /// otherwise <see cref="SliceFailure"/>. The engine's full English text stays for the log and the dialog's details.</summary>
    public static string? SliceFailureReason(Vela.Application.SliceFailureReply? reply, string? message)
    {
        if (message is not null && reply is not null && reply.Message == message && reply.Data is { ValueKind: JsonValueKind.Object } data
            && Item(data, "error") is { } error && Text(error, "message_id") == SceneValidationId && Text(error, "message") == message
            && Item(data, "validation") is { } validation && Item(validation, "errors") is { ValueKind: JsonValueKind.Array } errors)
        {
            var issues = errors.EnumerateArray()
                .Select(e => Text(e, "message") is { } issue ? Render(Text(e, "message_id"), Params(e), issue) : null)
                .OfType<string>().Where(s => s.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
            if (issues.Length > 0) return string.Join('\n', issues);
        }
        return SliceFailure(reply, message);
    }

    private const string SceneValidationId = "E-SCENE-VALIDATION";

    private static string? Reference(JsonElement data, string reference)
    {
        if (Indexed(reference, "validation.errors[", out int at, out var rest))
            return rest == "" && Item(data, "validation") is { } validation && Item(validation, "errors") is { ValueKind: JsonValueKind.Array } errors
                && at < errors.GetArrayLength() && Text(errors[at], "message") is { } issue
                ? Render(Text(errors[at], "message_id"), Params(errors[at]), issue) : null;
        if (!Indexed(reference, "support.reasons[", out int index, out rest)
            || Item(data, "reasons") is not { ValueKind: JsonValueKind.Array } reasons || index >= reasons.GetArrayLength())
            return null;
        var reason = reasons[index];
        switch (rest)
        {
            case "" when Text(reason, "message") is { } english && Text(reason, "message_id") is { } id:
                // reasons[].message is "<code>: " + the sentence; the ref value is the sentence alone.
                var frame = (id.IndexOf('.') is var dot and >= 0 ? id[..dot] : id) + ": ";
                return english.StartsWith(frame, StringComparison.Ordinal) ? Render(id, Params(reason), english[frame.Length..]) : null;
            case ".hint" when Item(reason, "hint") is { } hint && Text(hint, "text") is { } text:
                return Render(Text(hint, "key"), Params(hint), text);
            default:
                return null;
        }
    }

    private static bool Indexed(string reference, string prefix, out int index, out string rest)
    {
        index = 0; rest = "";
        if (!reference.StartsWith(prefix, StringComparison.Ordinal) || reference.IndexOf(']', prefix.Length) is not (var close and > 0)
            || !int.TryParse(reference.AsSpan(prefix.Length, close - prefix.Length), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out index))
            return false;
        rest = reference[(close + 1)..];
        return true;
    }

    private static JsonElement? Item(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;
    private static string? Text(JsonElement e, string name) => Item(e, name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
    private static JsonElement? Params(JsonElement e) => Item(e, "params") is { ValueKind: JsonValueKind.Object } v ? v : null;
}
