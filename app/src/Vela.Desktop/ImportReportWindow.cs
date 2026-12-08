using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Application;
namespace Vela.Desktop;

/// <summary>Native import report. Every compatibility change and every native scene error/warning is rendered; all user text goes
/// through the import-report catalog: each scene item is one line "• message (object name, parameter key)", never raw field names.
/// More than <see cref="DiscardedSummaryThreshold"/> discarded keys collapse into one summary line with an expandable list that still
/// holds every key.</summary>
public sealed class ImportReportWindow : Window
{
    private static readonly IBrush Ok = ThemePalette.Brush("#2E7D32");
    private static readonly IBrush Failed = ThemePalette.Brush("#C62828");
    private static readonly IBrush Notice = ThemePalette.Brush("#B35900");
    private static readonly IBrush Muted = ThemePalette.Brush("#666666");
    internal const int DiscardedSummaryThreshold = 10;
    private const string FullyOutsideMessage = "An object is completely outside the plate. Move it onto the plate.";
    private readonly ImportReportPresentation presentation;
    private readonly StackPanel body = new() { Spacing = 8 };
    private readonly StackPanel changes = new() { Spacing = 5 };
    private readonly Expander changeList = new() { IsExpanded = true, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Button close = new() { Name = "ImportReportClose" };
    private bool closed;
    private readonly bool presetsSelected;

    /// <param name="presetsSelected">False while the session still runs on raw defaults (no printer/filament preset chosen).</param>
    public ImportReportWindow(ImportReportPresentation presentation, bool presetsSelected = true)
    {
        this.presentation = presentation;
        this.presetsSelected = presetsSelected;
        Name = "ImportReport"; Width = 540; MaxHeight = 680; SizeToContent = SizeToContent.Height;
        FontFamily = ShellStyles.SourceFont; FontSize = 12; CanResize = true;
        changeList.Name = "ImportReportChanges";
        changeList.Content = new ScrollViewer { Content = changes, MaxHeight = 420 };
        close.Click += (_, _) => Close();
        Content = new StackPanel { Spacing = 10, Margin = new Thickness(16), Children =
            { body, new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Children = { close } } } };
        LocalText.Current.Changed += RefreshLanguage;
        Closed += (_, _) => { closed = true; LocalText.Current.Changed -= RefreshLanguage; };
        RefreshLanguage();
    }

    public static bool RequiresNotice(JsonElement? report)
    {
        if (report is not { ValueKind: JsonValueKind.Object } value
            || !value.TryGetProperty("compatibilityChanges", out var items) || items.ValueKind != JsonValueKind.Array
            || !value.TryGetProperty("calibrationStripped", out var stripped) || stripped.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return true;
        return items.GetArrayLength() > 0 || stripped.GetBoolean();
    }

    public static bool RequiresNotice(ImportReportPresentation presentation) => RequiresPresentationNotice(presentation);

    public static bool RequiresPresentationNotice(ImportReportPresentation presentation)
    {
        if (RequiresNotice(presentation.Report) || presentation.CancelArrivedAfterImport) return true;
        if (!TryValidation(presentation.SceneValidation, out var value, out var errors, out var warnings)) return true;
        return !value.GetProperty("ok").GetBoolean() || errors.GetArrayLength() > 0 || warnings.GetArrayLength() > 0;
    }

    private static bool TryValidation(JsonElement? validation, out JsonElement value, out JsonElement errors, out JsonElement warnings)
    {
        value = errors = warnings = default;
        if (validation is not { ValueKind: JsonValueKind.Object } report
            || !report.TryGetProperty("ok", out var ok) || ok.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !report.TryGetProperty("errors", out errors) || errors.ValueKind != JsonValueKind.Array
            || !report.TryGetProperty("warnings", out warnings) || warnings.ValueKind != JsonValueKind.Array) return false;
        value = report; return true;
    }

    // Display mapping for one known default-STL/preset failure.
    public static bool RequiresPresetSelectionHint(ImportReportPresentation presentation, bool presetsSelected)
    {
        if (presetsSelected || !Vela.Application.ModelFileFormats.IsMeshFile(presentation.SourcePath)
            || !TryValidation(presentation.SceneValidation, out _, out var errors, out _)) return false;
        return errors.EnumerateArray().Any(IsMissingRelativeReset);
    }

    private static bool IsMissingRelativeReset(JsonElement error)
    {
        const string missingRelativeReset = "Relative extruder addressing requires resetting the extruder position at each layer to prevent loss of floating point accuracy. Add \"G92 E0\" to layer_gcode.";
        const string nativeChineseRelativeReset = "相对挤出机寻址要求在每层重置挤出机位置，以防止浮点精度损失。将 \"G92E0\" 添加到图层代码中。";
        return error.ValueKind == JsonValueKind.Object && error.TryGetProperty("optKey", out var key)
            && key.ValueKind == JsonValueKind.String && key.GetString() == "before_layer_change_gcode"
            && error.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String
            && (message.GetString() == missingRelativeReset || message.GetString() == nativeChineseRelativeReset);
    }

    private void RenderSceneValidation()
    {
        if (presentation.CancelArrivedAfterImport)
            body.Children.Add(Line(LocalText.Get("Cancellation arrived after import completed. The new project was imported."), Notice, "ImportReportLateCancel"));
        if (!TryValidation(presentation.SceneValidation, out var validation, out var errors, out var warnings))
        {
            body.Children.Add(Line(LocalText.Get("Scene check is unavailable or invalid.")));
            if (presentation.SceneValidation is { } raw) body.Children.Add(Line(raw.GetRawText()));
            return;
        }
        var panel = new StackPanel { Name = "ImportReportScene", Spacing = 2 };
        if (validation.GetProperty("ok").GetBoolean() && errors.GetArrayLength() == 0)
            panel.Children.Add(Line(LocalText.Get("Scene validation passed."), Ok, "ImportReportSceneOk"));
        else
        {
            // Only the exactly matched default-preset error becomes the hint; every other error stays listed.
            bool hint = RequiresPresetSelectionHint(presentation, presetsSelected);
            var listed = errors.EnumerateArray().Where(e => !(hint && IsMissingRelativeReset(e))).ToList();
            if (hint) panel.Children.Add(Line(LocalText.Get("Select a printer and filament presets first."), Notice, "ImportReportChoosePresets"));
            if (!hint || listed.Count > 0)
            {
                panel.Children.Add(new TextBlock { Name = "ImportReportSceneFailed", Text = LocalText.Get("Scene validation failed."),
                    FontWeight = FontWeight.SemiBold, Foreground = Failed, TextWrapping = TextWrapping.Wrap });
                foreach (var error in listed) panel.Children.Add(Line(ItemLine(error), Failed));
                if (!presetsSelected && !hint) panel.Children.Add(Line(LocalText.Get("(No printer or filament preset selected yet)"), Muted));
                panel.Children.Add(Line(LocalText.Get("The project stays open; you can keep editing it before slicing."), Muted, "ImportReportStaysOpen"));
            }
        }
        if (warnings.GetArrayLength() > 0)
        {
            panel.Children.Add(Line(LocalText.Get("Scene validation warnings:"), Notice));
            foreach (var warning in warnings.EnumerateArray()) panel.Children.Add(Line(ItemLine(warning), Notice));
        }
        body.Children.Add(panel);
    }

    private static string ItemLine(JsonElement item)
    {
        if (item.ValueKind == JsonValueKind.String) return "• " + item.GetString();
        if (item.ValueKind != JsonValueKind.Object) return "• " + item.GetRawText();
        var message = Text(item, "message") is { } m ? SceneMessage(m) : item.GetRawText();
        var objectName = Text(item, "objectName") is { } name ? ObjectLabel(name) : null;
        var optKey = Text(item, "optKey");
        return "• " + (objectName, optKey) switch
        {
            ({ } o, { } k) => Format(LocalText.Get("{0} (object {1}, parameter {2})"), message, o, k),
            ({ } o, null) => Format(LocalText.Get("{0} (object {1})"), message, o),
            (null, { } k) => Format(LocalText.Get("{0} (parameter {1})"), message, k),
            _ => message,
        };
    }

    private void RefreshLanguage()
    {
        if (closed) return;
        // Uses the selected LanguageSession; does not select/persist a language or change numeric culture.
        Title = LocalText.Get("Import report"); close.Content = LocalText.Get("Close");
        body.Children.Clear(); changes.Children.Clear();
        body.Children.Add(new TextBlock { Text = System.IO.Path.GetFileName(presentation.SourcePath), FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        RenderSceneValidation();
        if (presentation.Report is not { ValueKind: JsonValueKind.Object } report
            || !report.TryGetProperty("compatibilityChanges", out var rows) || rows.ValueKind != JsonValueKind.Array
            || !report.TryGetProperty("calibrationStripped", out var calibration) || calibration.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            body.Children.Add(Line(LocalText.Get("Native import report is unavailable or invalid.")));
            if (presentation.Report is { } raw) body.Children.Add(Line(raw.GetRawText()));
            return;
        }
        if (rows.GetArrayLength() == 0 && !calibration.GetBoolean()) return;
        body.Children.Add(Line(LocalText.Get("The following configuration keys were replaced or discarded during import.")));
        if (calibration.GetBoolean())
            body.Children.Add(Line(LocalText.Get("Imported machine calibration was removed. The current factory table is used.")));
        changeList.Header = LocalText.Get("Configuration changes") + " (" + rows.GetArrayLength() + ")";
        int discarded = rows.EnumerateArray().Count(x => x.ValueKind == JsonValueKind.Object && Field(x, "kind") == "Discarded");
        bool collapse = discarded > DiscardedSummaryThreshold;
        var details = new StackPanel { Spacing = 5 };
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object) { changes.Children.Add(Line(row.GetRawText())); continue; }
            string key = Field(row, "key"), kind = Field(row, "kind");
            string label = kind switch { "Replaced" => LocalText.Get("Replaced"), "Discarded" => LocalText.Get("Discarded"), _ => kind };
            var text = key + " — " + label;
            if (Text(row, "objectName") is { } objectName) text = Format(LocalText.Get("{0} (object {1})"), text, ObjectLabel(objectName));
            if (kind == "Replaced") text += "\n" + LocalText.Get("Old value") + ": " + Field(row, "oldValue") + "\n" + LocalText.Get("New value") + ": " + Field(row, "newValue");
            (collapse && kind == "Discarded" ? details : changes).Children.Add(Line(text));
        }
        if (collapse)
        {
            var summary = Format(LocalText.Get("Ignored {0} settings from the file"), discarded.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (report.TryGetProperty("mode", out var mode) && mode.ValueKind == JsonValueKind.String && mode.GetString() == "append")
            {
                var note = LocalText.Get("(Appending a model does not change the current configuration)");
                summary += (note.StartsWith('（') ? "" : " ") + note;
            }
            changes.Children.Add(Line(summary, Notice, "ImportReportDiscardedSummary"));
            changes.Children.Add(new Expander { Name = "ImportReportDiscardedDetails", Header = LocalText.Get("Details of ignored settings"), IsExpanded = false,
                HorizontalAlignment = HorizontalAlignment.Stretch, Content = details });
        }
        body.Children.Add(changeList);
    }

    // Bridge-authored exact msgid; all other Native messages arrive already translated.
    private static string SceneMessage(string message) => EngineText.DecalSceneMessage?.Invoke(message) ?? (message == FullyOutsideMessage ? LocalText.Get(message) : message);

    // Preserve report data; only the presentation of a source-path object name is shortened to the file name.
    private static string ObjectLabel(string name)
    {
        if (name.IndexOfAny(['/', '\\']) < 0) return name;
        var file = System.IO.Path.GetFileName(name.TrimEnd('/', '\\'));
        return file.Length > 0 ? file : name;
    }

    /// <summary>Positional {0}/{1}/{2} substitution without string.Format, so a translated template can never throw.</summary>
    private static string Format(string template, params string[] values) =>
        System.Text.RegularExpressions.Regex.Replace(template, @"\{([0-9])\}",
            m => m.Groups[1].Value[0] - '0' is var i && i < values.Length ? values[i] : m.Value);

    private static string? Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;
    private static string Field(JsonElement row, string name) => row.TryGetProperty(name, out var value)
        ? value.ValueKind == JsonValueKind.Null ? "—" : value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : value.GetRawText()
        : "—";
    private static TextBlock Line(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };
    private static TextBlock Line(string text, IBrush foreground, string? name = null) =>
        new() { Text = text, Name = name, TextWrapping = TextWrapping.Wrap, Foreground = foreground };
}
