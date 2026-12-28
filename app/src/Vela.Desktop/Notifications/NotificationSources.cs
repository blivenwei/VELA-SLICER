using System.Globalization;
using System.Text.Json;
using Vela.Application;
using Vela.Contracts;
namespace Vela.Desktop.Notifications;

/// <summary>The cards made from what the engine already reports: scene check warnings, objects with more than 1M triangles.</summary>
public static class NotificationSources
{
    /// <summary>Replaced, not appended.</summary>
    public const int PreciseSeamWarning = 5;
    public const int SimplifyTriangles = 1_000_000;
    /// <summary>Heading of a red card: a slice warning that blocks printing.</summary>
    public const string PrintBlockedHeading = "Printing blocked:";
    public const string SimplifyTemplate = "Processing model '%1%' with more than 1M triangles could be slow. It is highly recommended to simplify the model.";

    public sealed record SceneObject(int Index, string Name, int VolumeCount, ulong? NativeId = null)
    {
        public string? Key => NativeId?.ToString(CultureInfo.InvariantCulture);
    }

    public static IReadOnlyList<SceneObject> Objects(JsonElement? scene)
    {
        var result = new List<SceneObject>();
        if (scene is not { ValueKind: JsonValueKind.Object } summary || !summary.TryGetProperty("objects", out var objects)
            || objects.ValueKind != JsonValueKind.Array) return result;
        var index = 0;
        foreach (var item in objects.EnumerateArray())
        {
            var name = item.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : "";
            var volumes = item.TryGetProperty("volumes", out var v) && v.ValueKind == JsonValueKind.Array ? v.GetArrayLength() : 0;
            ulong? id = (item.TryGetProperty("object_id", out var i) || item.TryGetProperty("id", out i)) && i.ValueKind == JsonValueKind.Number
                && i.TryGetUInt64(out var value) ? value : null;
            result.Add(new(index++, name, volumes, id));
        }
        return result;
    }

    /// <summary>The scene object a native objectName means: the same name, else the same file name (the scene check may
    /// report an imported object by its source path).</summary>
    public static SceneObject? FindObject(IReadOnlyList<SceneObject> objects, string? name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        return objects.FirstOrDefault(o => o.Name == name)
            ?? objects.FirstOrDefault(o => o.Name.Length > 0 && o.Name == Path.GetFileName(name.TrimEnd('/', '\\')));
    }

    /// <summary>"WARNING:\n" + message, with the hyperlink "Jump to [object]" when the warning names an object (select it in Prepare).
    /// A warning with an optKey has no link.</summary>
    public static IReadOnlyList<Notification> ValidationWarnings(JsonElement? validation, IReadOnlyList<SceneObject> objects, Func<int, bool> jumpTo,
        bool? collisionSimulated = null)
    {
        var result = new List<Notification>();
        if (validation is not { ValueKind: JsonValueKind.Object } report || !report.TryGetProperty("warnings", out var warnings)
            || warnings.ValueKind != JsonValueKind.Array) return result;
        var simulated = collisionSimulated ?? SliceCoreSimulatesCollisions;
        foreach (var warning in warnings.EnumerateArray())
        {
            if (warning.ValueKind != JsonValueKind.Object || !warning.TryGetProperty("message", out var m) || m.ValueKind != JsonValueKind.String
                || string.IsNullOrEmpty(m.GetString())) continue;
            var objectName = warning.TryGetProperty("objectName", out var o) && o.ValueKind == JsonValueKind.String ? o.GetString() : null;
            if (WithoutOverlapLines(m.GetString()!, simulated) is { } shown)
                result.Add(ValidationWarning(shown, FindObject(objects, objectName), jumpTo));
        }
        return result;
    }

    /// <summary>The by-layer scene check's "too close to others" line: footprints of model parts / the prime tower body overlap. The
    /// by-object sequence check with the same text is a slice refusal, not a warning, and is not touched.</summary>
    internal const string OverlapSuffix = " is too close to others, and collisions may be caused.";

    /// <summary>SliceCore's message id for the generated prime tower lying on an object: a slice warning with the original's text that
    /// is always shown.</summary>
    internal const string TowerOverlapMessageId = "W-TC-023";

    /// <summary>Whether every slice runs SliceCore's in-slice toolhead collision check: the standalone deployment (no reference engine
    /// to fall back to). With the native Worker, or SliceCore in front of it (requests it cannot take fall back to the reference
    /// engine, which has no collision check), the warning stays.</summary>
    public static bool SliceCoreSimulatesCollisions =>
        Environment.GetEnvironmentVariable(DeploymentPaths.StandaloneEnvironment) == "1"
        && Environment.GetEnvironmentVariable(DeploymentPaths.FrontWorkerEnvironment) is { Length: > 0 };

    /// <summary>
    /// A scene check warning without its "too close to others, and collisions may be caused." lines, when the collision check decides
    /// printability (a red blocks-print card on a hit is the gate). Other lines stay ("too close to exclusion area / clumping detection
    /// area": fixed bed areas the simulation does not model). Null when nothing is left (no card); the dropped lines go to the app
    /// log. Unchanged when <paramref name="collisionSimulated"/> is false.
    /// </summary>
    internal static string? WithoutOverlapLines(string message, bool collisionSimulated)
    {
        if (!collisionSimulated || !message.Contains(OverlapSuffix, StringComparison.Ordinal)) return message;
        var kept = new List<string>();
        var dropped = new List<string>();
        foreach (var raw in message.Split('\n'))
        {
            // The original appends the tower line without a line break: split it off first.
            var tower = raw.IndexOf("Prime Tower is too close", StringComparison.Ordinal);
            foreach (var line in tower > 0 ? [raw[..tower], raw[tower..]] : new[] { raw })
                (line.EndsWith(OverlapSuffix, StringComparison.Ordinal) && line.Length > OverlapSuffix.Length ? dropped : kept).Add(line);
        }
        if (dropped.Count == 0) return message;
        Vela.Application.Diagnostics.AppLog.Info("notifications", "scene check warning not shown, the toolhead collision check decides "
            + "printability (D-NOTIF-001): " + string.Join(" | ", dropped));
        var rest = string.Join('\n', kept).Trim('\n');
        return rest.Length == 0 ? null : rest;
    }

    /// <summary>The scene check's errors: error level, "Error:\n" + message, "Jump to [object]" when it names an object. An error with
    /// an optKey has no link.</summary>
    public static IReadOnlyList<Notification> ValidationErrors(JsonElement? validation, IReadOnlyList<SceneObject> objects, Func<int, bool> jumpTo)
    {
        var result = new List<Notification>();
        if (validation is not { ValueKind: JsonValueKind.Object } report || !report.TryGetProperty("errors", out var errors)
            || errors.ValueKind != JsonValueKind.Array) return result;
        foreach (var error in errors.EnumerateArray())
        {
            if (error.ValueKind != JsonValueKind.Object || !error.TryGetProperty("message", out var m) || m.ValueKind != JsonValueKind.String
                || string.IsNullOrEmpty(m.GetString())) continue;
            var objectName = error.TryGetProperty("objectName", out var o) && o.ValueKind == JsonValueKind.String ? o.GetString() : null;
            var target = FindObject(objects, objectName);
            result.Add(new Notification
            {
                Kind = NotificationKind.ValidateError, Level = NotificationLevel.Error,
                Text = LocalText.Get("Error:") + "\n" + EngineText.SceneMessage(m.GetString()!),
                Hypertext = target is null ? "" : LocalText.Get("Jump to") + " [" + target.Name + "]",
                Action = target is null ? null : () => jumpTo(target.Index)   // false: the card stays
            });
        }
        return result;
    }

    public static Notification ValidationWarning(string message, SceneObject? target, Func<int, bool> jumpTo) => new()
    {
        Kind = NotificationKind.ValidateWarning, Level = NotificationLevel.Warning,
        Text = LocalText.Get("WARNING:") + "\n" + EngineText.SceneMessage(message),
        Hypertext = target is null ? "" : LocalText.Get("Jump to") + " [" + target.Name + "]",
        Action = target is null ? null : () => jumpTo(target.Index)   // false: the card stays
    };

    /// <summary>The warnings a slice reported (bridge "warnings"). The PrintStateBase ones become slicing warnings: "Warning:\n" +
    /// message, "Jump to [object]" when the warning belongs to an object, a serious warning for empty layers. The slice's
    /// Print::validate warnings are the validation warnings of that scene. One card per message id: a further warning of the same id
    /// appends its text to that card and keeps the first warning's link; a precise-seam warning replaces the text instead. An
    /// identical text is not appended twice (the bridge reports a Print warning once per step it was raised in).
    /// A warning that blocks printing is a red card (Error level, "Printing blocked:"), every other one yellow whatever its level (the
    /// empty-layer serious warnings keep their filled yellow card).
    /// SliceCore's own forwarded warnings (source "engine", all with message id 0) get one summarised card per kind and colour
    /// (<see cref="EngineFamilies"/>; an unknown id is its own kind): "title (N places)", one plain sentence that says whether it
    /// blocks printing, the first <see cref="ShownPlaces"/> places, the raw engine text under "Details" and the message codes only in
    /// the tooltip.</summary>
    /// <param name="layerAtZ">The 1-based preview layer of a nozzle Z (see <see cref="LayerLookup"/>); null: locations show the Z.</param>
    public static (IReadOnlyList<Notification> Slicing, IReadOnlyList<Notification> Validation) SliceWarnings(
        IReadOnlyList<SliceWarning>? warnings, IReadOnlyList<SceneObject> objects, Func<int, bool> jumpTo, Func<double, int?>? layerAtZ = null,
        bool? collisionSimulated = null)
    {
        var slicing = new List<Notification>(); var validation = new List<Notification>();
        var texts = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var engineGroups = new Dictionary<string, EngineGroup>(StringComparer.Ordinal);
        foreach (var item in warnings ?? [])
        {
            // SliceCore warnings carry message_id + params: shown in the UI language; others pass through.
            var warning = item.EngineMessageId is null ? item
                : item with { Message = PlainText(item.EngineMessageId, item.EngineParams) ?? EngineText.Render(item.EngineMessageId, item.EngineParams, item.Message) };
            var target = warning.ObjectIndex is { } index && index >= 0 && index < objects.Count ? objects[index] : null;
            var red = SliceWarningColours.Of(warning) == SliceWarningColour.Red;
            // SliceCore's own warnings: one summarised card per kind (title + count, one plain sentence, the first places, the raw engine text
            // under a collapsed "Details").
            if (warning.Source == SliceWarning.EngineSource && warning.EngineMessageId is { } engineId)
            {
                var family = EngineFamilies.FirstOrDefault(f => engineId.StartsWith(f.Prefix, StringComparison.Ordinal));
                var groupKey = "slice-engine\u0001" + (family?.Group ?? engineId) + (red ? "\u0001red" : "");
                if (!engineGroups.TryGetValue(groupKey, out var group))
                {
                    group = engineGroups[groupKey] = new EngineGroup(groupKey, family, red, target, slicing.Count);
                    slicing.Add(null!);   // placeholder, filled below so the card keeps its place in the stack
                }
                // D-UI-029: a kind of warning no user can act on is a debug-only card (one shown member shows the card).
                if (WarningAudience.IsUserVisible(warning)) group.MarkShown();
                // Level 1 (PrintStateBase CRITICAL): the tower-on-part finding is a serious warning like the original's path conflict; it still
                // does not block printing.
                if (warning.Level == 1) group.MarkSerious();
                group.Add(engineId, family?.Worst, warning.Message, warning.EngineParams,
                    warning.EngineIdCount ?? (int.TryParse(Param(warning.EngineParams, "id_count"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var idCount) ? idCount : null),
                    layerAtZ);
                continue;
            }
            // A blocking warning is always a slicing card, also when it comes from the slice's scene check: validation
            // cards are replaced by every later scene check and hidden in the preview, and a red card must stay while
            // its slice is current (upload stays refused). Slicing cards close with the next slice and grey out when the
            // slice is no longer current.
            if (warning.Source == "validate" && !red)
            {
                if (IsSettled(warning))
                {
                    validation.Add(SettledNote(warning));
                    continue;
                }
                // The generated tower lying on an object (the slice goes on, as the original's Print::validate warning) is always shown, in any UI
                // language. The scene check's own overlap lines are still dropped.
                if (warning.EngineMessageId == TowerOverlapMessageId)
                {
                    validation.Add(ValidationWarning(warning.Message, target, jumpTo));
                    continue;
                }
                if (WithoutOverlapLines(warning.Message, collisionSimulated ?? SliceCoreSimulatesCollisions) is { } shown)
                    validation.Add(ValidationWarning(shown, target, jumpTo));
                continue;
            }
            var key = (warning.Source == "validate" ? "slice-validate\u0001" + (warning.EngineMessageId ?? warning.Message)
                : MessageKey(warning.MessageId)) + (red ? "\u0001red" : "");
            var heading = LocalText.Get(red ? PrintBlockedHeading : "Warning:");
            var at = slicing.FindIndex(n => n?.Key == key);   // engine placeholders are null until the end
            if (at >= 0)
            {
                var lines = texts[key];
                if (warning.MessageId == PreciseSeamWarning && warning.Source != SliceWarning.EngineSource) { lines.Clear(); lines.Add(warning.Message); }
                else if (!lines.Contains(warning.Message)) lines.Add(warning.Message);
                var first = slicing[at];
                slicing[at] = new Notification
                {
                    Kind = first.Kind, Level = first.Level, Text = heading + "\n" + string.Join("\n", lines),
                    Hypertext = first.Hypertext, Action = first.Action, Key = first.Key, ObjectKey = first.ObjectKey
                };
                continue;
            }
            texts[key] = [warning.Message];
            var serious = warning.Source != "validate"
                && warning.MessageId is SliceWarning.SlicingReplaceInitEmptyLayers or SliceWarning.SlicingEmptyGcodeLayers;
            slicing.Add(new Notification
            {
                Kind = NotificationKind.SlicingWarning,
                Level = red ? NotificationLevel.Error : serious ? NotificationLevel.SeriousWarning : NotificationLevel.Warning,
                Text = heading + "\n" + warning.Message,
                Hypertext = target is null ? "" : LocalText.Get("Jump to") + " [" + target.Name + "]",
                // The callback goes to Prepare and selects the object; false keeps the card.
                Action = target is null ? null : () => jumpTo(target.Index),
                Key = key,
                ObjectKey = target?.Key   // closes with its object
            });
        }
        foreach (var group in engineGroups.Values) slicing[group.At] = group.Card(jumpTo);
        return (slicing, validation);
        static string MessageKey(int id) => "slice-message\u0001" + id.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>A kind of SliceCore warning as the user reads it: every message id starting with <see cref="Prefix"/> shares one card
    /// (<see cref="Group"/>), a short title and one plain sentence (English sources, translated through the "slicecore" supplements).
    /// Ids of no family get the generic title with the engine text only under "Details". Worst words a report's "worst" parameter on
    /// its place line (X-AIR is reported once per tower layer with "count" and "worst").</summary>
    internal sealed record EngineFamily(string Prefix, string Group, string Title, string Sentence, string? Worst = null);

    internal const string TowerAirTitle = "Prime tower partly unsupported";
    internal const string LongestTemplate = "longest unsupported {0} mm";
    internal const string HighestTemplate = "up to {0} mm above the material below";
    internal const string TowerAirSentence = "In a few places the prime tower has too little below it, which may leave some stringing.";
    internal const string TowerOverlapTitle = "Prime tower prints over a part";
    internal const string TowerOverlapSentence = "The prime tower and a model are printed in the same place, so they may knock into each other or stick together. Move the prime tower away from the models and slice again.";
    internal const string CollideUncheckedSentence = "The sliced file could not be checked, so it is not known whether the toolhead would hit the print. Slice again; if this keeps happening, export the diagnostic bundle (\"Export diagnostic bundle…\" in the menu) and send it to the developers.";
    internal const string StartGcodeEmptyTitle = "Printer start G-code is empty";
    internal const string StartGcodeEmptySentence = "Without start G-code the printer would not heat up or home before printing. Choose a system printer preset, or fill in \"Machine start G-code\" in the printer settings, and slice again.";

    internal static readonly EngineFamily[] EngineFamilies =
    [
        new("X-COLLIDE.unchecked", "collide-unchecked", "Toolhead collision check failed",
            CollideUncheckedSentence),
        new("X-COLLIDE.", "collide", "Toolhead would hit the print",
            "In the print simulation the toolhead touches parts that are already printed. Move the models, or the models and the prime tower, further apart and slice again."),
        new("X-AIR.0.run", "tower-air", TowerAirTitle, TowerAirSentence, LongestTemplate),   // run, run_sparse, run_type1
        new("X-AIR.0.arc_run", "tower-air", TowerAirTitle, TowerAirSentence, LongestTemplate),
        new("X-AIR.2.air", "tower-air", TowerAirTitle, TowerAirSentence, HighestTemplate),   // air, air_arc
        // Tower and part extrusion in one cell: a serious warning as the original's path conflict, not a blocking validator finding. Both
        // grids (X-OVERLAP.1 1 mm, .3 0.5 mm) share one card.
        new("X-OVERLAP.1.overlap", "tower-overlap", TowerOverlapTitle, TowerOverlapSentence),
        new("X-OVERLAP.3.overlap", "tower-overlap", TowerOverlapTitle, TowerOverlapSentence),
        new("X-AIR.", "tower-air-unchecked", "Prime tower support not checked",
            "Some information was missing from the sliced file, so whether the prime tower is supported everywhere was not checked."),
        // SliceCore self-checks that only warn since D-VAL-004 (owner 12-15: warnings only, never blocking): one yellow card per kind.
        new("X-OVERLAP.2.overlap", "skirt-tower", "Skirt prints over the prime tower",
            "The skirt and the prime tower are printed in the same place, which can make the bottom of the tower uneven. Move the prime tower away from the skirt and slice again."),
        new("X-OVERLAP.", "tower-overlap-unchecked", "Prime tower overlap not fully checked",
            "Some curved moves could not be checked, so it is not known everywhere whether the prime tower and the parts are printed in the same place."),
        new("V-B.7", "heated-unused", "A nozzle is heated but never used",
            "A print head is heated in this file but never extrudes."),
        new("X-RETRACT.3.excess", "refill-excess", "More filament pushed back than retracted",
            "After some retractions more filament is pushed back than was pulled in, which may leave a small blob."),
        new("X-RETRACT.", "retract-long", "Retraction longer than the settings",
            "Some retractions are longer than the retraction settings explain."),
        new("X-STRUCTURE.22", "object-exit-retract", "Cancelling an object may under-extrude",
            "If you cancel an object during the print, a little less filament may be extruded right after it."),
        new("X-FLOW.1.block", "flow-high", "Flow far above the filament limit",
            "Some moves extrude more than twice the filament's maximum volumetric speed, which may cause under-extrusion."),
        new("E-SELFCHECK.purge_short", "purge-short", "Less purge at some filament changes",
            "At a few filament changes less material is purged on the prime tower than required; the original slicer purges the same amount here. Colours may mix slightly."),
        new("E-SELFCHECK.region_gap", "region-gap", "Thin gaps between modifier regions",
            "Where modifier regions meet, a very narrow strip got no filament and is not printed. It is usually not visible."),
        new("W-NOTAPPLIED.", "not-applied", "Some settings were not applied",
            "Some settings were not used in this slice; the details list them."),
        new("W-GC-043", "start-gcode-empty", StartGcodeEmptyTitle, StartGcodeEmptySentence),
    ];

    /// <summary>A blocking warning of no family: the safety check's refusal (the validator) or a new id. Plain words and a way
    /// forward; the engine text stays under "Details".</summary>
    internal const string GenericBlockedTitle = "Print check found a problem";
    internal const string GenericBlockedSentence = "The check of the sliced file found something that could damage the printer or spoil the print; the details say what. Change the models or settings and slice again.";
    /// <summary>First line of a debug-only card (shown only in debug mode).</summary>
    internal const string DebugInfoHeading = "Debug info (shown because debug mode is on):";

    /// <summary>SliceCore's own sentences forwarded in the original's place (source "validate") that read as engine notes: plain words
    /// in the UI language, filled from the warning's params (D-UI-029). Null: not one of them, or a param is missing.</summary>
    internal static readonly Dictionary<string, string> PlainTemplates = new(StringComparer.Ordinal)
    {
        ["W-TC-025"] = "The prime tower is placed at ({to_x}, {to_y}) instead of ({from_x}, {from_y}) so the toolhead does not hit a model.",
        ["W-TC-026"] = "The prime tower is printed at full size on every layer: with \"No sparse layers\" the toolhead would hit a model, and there was no free place to move the tower. This uses more filament; to save it, move the models and the prime tower further apart and slice again.",
        ["W-TC-027"] = "With \"No sparse layers\" the toolhead may hit a model on the lowered prime tower, and there is no free place to move the tower. If slicing confirms it, the prime tower is printed at full size on every layer. To avoid that, move the models and the prime tower further apart.",
    };

    /// <summary>A note on something the slice has already put right by itself: the tower moved, or printed at full size, so the toolhead
    /// does not hit a model. Information, not a warning: it fades out like Bambu Studio's notes and is not listed before a print. A moved
    /// tower leaves the user nothing to do and is a debug-only note (owner 2026-12-28); a full-size one uses more filament, which the user
    /// can avoid.</summary>
    internal static bool IsSettled(SliceWarning warning) => !warning.BlocksPrint && warning.EngineMessageId is "W-TC-025" or "W-TC-026";

    private static Notification SettledNote(SliceWarning warning)
    {
        var moved = warning.EngineMessageId == "W-TC-025";
        return new()
        {
            Kind = NotificationKind.ValidateWarning, Level = NotificationLevel.PrintInfo, DurationSeconds = NotificationCenter.StandardDuration(NotificationLevel.PrintInfo),
            Text = moved ? T(DebugInfoHeading) + "\n" + warning.Message : warning.Message, DebugOnly = moved, ToolTip = moved ? "W-TC-025" : ""
        };
    }

    internal static string? PlainText(string messageId, System.Text.Json.JsonElement? parameters)
    {
        if (!PlainTemplates.TryGetValue(messageId, out var english)) return null;
        var text = T(english);
        var at = 0;
        while ((at = text.IndexOf('{', at)) >= 0)
        {
            var end = text.IndexOf('}', at);
            if (end < 0) break;
            var name = text[(at + 1)..end];
            if (Param(parameters, name) is not { } value) return null;
            text = text[..at] + value + text[(end + 1)..];
            at += value.Length;
        }
        return text;
    }

    internal const string GenericTitle = "Slicing notice";
    internal const string GenericSentence = "The slicer reported a note about this slice; the details show it.";
    internal const string CountTemplate = "{0} ({1} places)";
    internal const string YellowSentence = "This does not block printing.";
    internal const string RedSentence = "This slice cannot be printed.";
    internal const string LayerTemplate = "Layer {0}";
    internal const string ZTemplate = "Z {0} mm";
    internal const string ToolchangeTemplate = "Filament change {0}";
    internal const string DetailsLabel = "Details";
    internal const int ShownPlaces = 3;

    private static string T(string english) => LocalText.Get(english, Vela.Localization.EngineMessageRenderer.SupplementContext);

    private sealed class EngineGroup(string key, EngineFamily? family, bool red, SceneObject? target, int at)
    {
        private readonly List<string> ids = [], details = [], places = [];
        // Per message id: the hits counted from the forwarded reports, and the engine's own total when it sends one.
        private readonly Dictionary<string, int> counted = new(StringComparer.Ordinal), engineTotals = new(StringComparer.Ordinal);
        private int? total;
        private bool serious, shown;
        public int At => at;

        public void MarkSerious() => serious = true;
        public void MarkShown() => shown = true;

        public void Add(string id, string? worst, string message, System.Text.Json.JsonElement? parameters, int? idCount, Func<double, int?>? layerAtZ)
        {
            // The engine's total of this id before the Worker's 20-per-id cap ("id_count", the same on every entry of the id).
            if (idCount is > 0) engineTotals[id] = idCount.Value;
            if (!ids.Contains(id)) ids.Add(id);
            // Every engine report counts, also one whose text equals another's: a per-layer X-AIR.0 report names no Z, so
            // two tower layers can read the same.
            details.Add(message);
            // X-COLLIDE.more is the summary line: its total counts, it is no place of its own.
            if (id.EndsWith(".more", StringComparison.Ordinal))
            {
                if (Param(parameters, "total") is { } t && int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)) total = n;
                return;
            }
            // A per-layer summary (the families with a Worst wording) counts its "count" hits; an older engine's report, and any other id
            // (whose "count" may mean something else), is one hit.
            counted[id] = counted.GetValueOrDefault(id) + (worst is not null && Param(parameters, "count") is { } c && int.TryParse(c, NumberStyles.Integer, CultureInfo.InvariantCulture, out var hits) && hits > 0 ? hits : 1);
            if (Place(parameters, layerAtZ, worst) is { } place && !places.Contains(place)) places.Add(place);
        }

        public Notification Card(Func<int, bool> jumpTo)
        {
            var title = T(family?.Title ?? (red ? GenericBlockedTitle : GenericTitle));
            var sentence = Sentence(T(family?.Sentence ?? (red ? GenericBlockedSentence : GenericSentence)), T(red ? RedSentence : YellowSentence));
            // Per id the engine's total when sent, else the counted hits (older engines); the card shows their sum.
            var count = ids.Sum(id => engineTotals.TryGetValue(id, out var all) ? all : counted.GetValueOrDefault(id));
            var occurrences = Math.Max(1, Math.Max(count, total ?? 0));
            var text = string.Format(CultureInfo.InvariantCulture, T(CountTemplate), title, occurrences) + "\n" + sentence;
            if (!this.shown) text = T(DebugInfoHeading) + "\n" + text;
            foreach (var place in places.Take(ShownPlaces)) text += "\n· " + place;
            return new Notification
            {
                Kind = NotificationKind.SlicingWarning, Level = red ? NotificationLevel.Error : serious ? NotificationLevel.SeriousWarning : NotificationLevel.Warning,
                Text = text, Details = string.Join("\n", details), ToolTip = string.Join(", ", ids), DebugOnly = !shown,
                Hypertext = target is null ? "" : LocalText.Get("Jump to") + " [" + target.Name + "]",
                Action = target is null ? null : () => jumpTo(target.Index),
                Key = key, ObjectKey = target?.Key
            };
        }

        // Chinese sentences end in "。" and join directly; English ones with a space.
        private static string Sentence(string first, string second) =>
            first.Length > 0 && first[^1] < 0x80 ? first + " " + second : first + second;
    }

    /// <summary>Where one occurrence is, in plain words: the layer (its own "layer" parameter, else the preview layer of its Z, else
    /// the Z), or the filament change, and the X / Y rounded to 0.1 mm, then the "worst" value in the family's words
    /// (<paramref name="worst"/>). Null when it names nothing.</summary>
    internal static string? Place(System.Text.Json.JsonElement? parameters, Func<double, int?>? layerAtZ, string? worst = null)
    {
        string? where = null;
        if (Param(parameters, "layer") is { } layer) where = string.Format(CultureInfo.InvariantCulture, T(LayerTemplate), layer);
        else if (Number(parameters, "z") is { } z)
            where = layerAtZ?.Invoke(z) is { } n ? string.Format(CultureInfo.InvariantCulture, T(LayerTemplate), n)
                : string.Format(CultureInfo.InvariantCulture, T(ZTemplate), Short(z));
        else if (Param(parameters, "k") is { } k) where = string.Format(CultureInfo.InvariantCulture, T(ToolchangeTemplate), k);
        var xy = Number(parameters, "x") is { } x && Number(parameters, "y") is { } y ? "(X" + Short(x) + ", Y" + Short(y) + ")" : null;
        var place = where is null ? xy : xy is null ? where : where + " " + xy;
        if (worst is not null && Number(parameters, "worst") is { } w)
        {
            var value = string.Format(CultureInfo.InvariantCulture, T(worst), Short(w));
            place = place is null ? value : place + T(", ") + value;
        }
        return place;
        static string Short(double v) => v.ToString("0.#", CultureInfo.InvariantCulture);
    }

    private static string? Param(System.Text.Json.JsonElement? parameters, string name) =>
        parameters is { ValueKind: JsonValueKind.Object } p && p.TryGetProperty(name, out var v)
            ? v.ValueKind switch { JsonValueKind.String => v.GetString(), JsonValueKind.Number => v.GetRawText(), _ => null } : null;

    private static double? Number(System.Text.Json.JsonElement? parameters, string name) =>
        Param(parameters, name) is { } s && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : null;

    /// <summary>The 1-based layer of a nozzle Z from the preview's layer tops ("layersZ"): the first layer whose top is at
    /// or above it (5 µm tolerance). Null without a preview summary or above the last layer.</summary>
    public static Func<double, int?>? LayerLookup(JsonElement? previewSummary)
    {
        if (previewSummary is not { ValueKind: JsonValueKind.Object } summary || !summary.TryGetProperty("layersZ", out var zs)
            || zs.ValueKind != JsonValueKind.Array || zs.GetArrayLength() == 0) return null;
        var tops = zs.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.Number).Select(v => v.GetDouble()).ToArray();
        return z =>
        {
            for (var i = 0; i < tops.Length; i++) if (tops[i] >= z - 0.005) return i + 1;
            return null;
        };
    }

    /// <summary>An object of one volume whose mesh has at least 1M triangles. The meshes are the scene's (instance 0 of each volume).</summary>
    public static IReadOnlyList<(SceneObject Object, long Triangles)> LargeMeshes(IReadOnlyList<SceneObject> objects, IReadOnlyList<RenderMesh> meshes)
    {
        var result = new List<(SceneObject, long)>();
        foreach (var obj in objects)
        {
            if (obj.VolumeCount != 1) continue;
            var mesh = meshes.FirstOrDefault(m => m.ObjectIndex == obj.Index && m.VolumeIndex == 0 && m.InstanceIndex == 0);
            if (mesh is null) continue;
            var triangles = mesh.Mesh.Indices.Length / 3L;
            if (triangles >= SimplifyTriangles) result.Add((obj, triangles));
        }
        return result;
    }

    public static string ObjectKey(SceneObject obj, long triangles) => obj.Name + "\u0001" + triangles.ToString(CultureInfo.InvariantCulture);

    /// <summary>PrintInfo level, no fade. The original's "Simplify model" hyperlink opens the simplify gizmo, which this application
    /// does not have: no link.</summary>
    internal const string NewerProjectTemplate =
        "This project comes from a newer version of the slicer: %1% settings are not supported by this software and were handled with defaults, so the result may differ slightly from the original software.";
    internal const string NewerProjectSafetyTemplate =
        "%1% of them concern temperature, height, tool changes or extrusion. Check them before printing.";
    internal const string NewerProjectDetailsHeader = "Settings handled with defaults:";

    /// <summary>
    /// Opening a project from a newer slicer (D-CFG-015 3.2, owner 12-11): the import report's changes the engine marks "unsupported"
    /// (keys this software does not know, values it cannot read) become one yellow, non-blocking card; the details list the key names,
    /// the safety-related ones first. Null when there is none.
    /// </summary>
    public static Notification? NewerProjectCard(System.Text.Json.JsonElement? report)
    {
        if (report is not { ValueKind: System.Text.Json.JsonValueKind.Object } r
            || !r.TryGetProperty("compatibilityChanges", out var changes) || changes.ValueKind != System.Text.Json.JsonValueKind.Array) return null;
        var safety = new List<string>();
        var other = new List<string>();
        foreach (var c in changes.EnumerateArray())
        {
            if (c.ValueKind != System.Text.Json.JsonValueKind.Object || !c.TryGetProperty("unsupported", out var u) || u.ValueKind != System.Text.Json.JsonValueKind.True) continue;
            if (!c.TryGetProperty("key", out var k) || k.GetString() is not { Length: > 0 } key) continue;
            var line = key;
            if (c.TryGetProperty("oldValue", out var o) && o.ValueKind == System.Text.Json.JsonValueKind.String) line += " = " + o.GetString();
            var list = c.TryGetProperty("safetyRelated", out var sr) && sr.ValueKind == System.Text.Json.JsonValueKind.True ? safety : other;
            if (!list.Contains(line)) list.Add(line);
        }
        int n = safety.Count + other.Count;
        if (n == 0) return null;
        var text = LocalText.Get(NewerProjectTemplate).Replace("%1%", n.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        if (safety.Count > 0)
            text += "\n" + LocalText.Get(NewerProjectSafetyTemplate).Replace("%1%", safety.Count.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        return new Notification
        {
            Kind = NotificationKind.Custom, Level = NotificationLevel.Warning, Key = "newer-project-settings",
            Text = text, WarnColor = safety.Count > 0,
            Details = LocalText.Get(NewerProjectDetailsHeader) + "\n" + string.Join("\n", safety.Concat(other))
        };
    }

    public static Notification SimplifySuggestion(SceneObject obj, long triangles) => new()
    {
        Kind = NotificationKind.SimplifySuggestion, Level = NotificationLevel.PrintInfo,
        Text = LocalText.Get(SimplifyTemplate).Replace("%1%", obj.Name, StringComparison.Ordinal),
        ObjectKey = ObjectKey(obj, triangles), Key = ObjectKey(obj, triangles)
    };
}
