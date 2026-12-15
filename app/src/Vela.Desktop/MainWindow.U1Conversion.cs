using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia;
using System.Globalization;
using Vela.Application;
using Vela.Contracts;

namespace Vela.Desktop;

// What an open converted to the U1 (EditorSession.LastU1Conversion): shown once after the open.
public partial class MainWindow
{
    internal const string ConvertedTitle = "Converted to Snapmaker U1";
    internal const string ConvertedFrom = "This project was made for %1%. Its models, filament colours and filament types now use Snapmaker U1 presets:";
    internal const string ConvertedPrinter = "Printer: %1%";
    internal const string ConvertedProcess = "Process: %1% (was %2%)";
    internal const string ConvertedLayer = "Layer height kept at %1% mm";
    internal const string ConvertedSlot = "Filament %1%: %2% → %3%";
    internal const string ConvertedNoType = "Filament %1%: no U1 preset of type %2%, uses %3%";
    internal const string ConvertedPlatesAll = "All %1% plates of the project were imported, each onto its own Snapmaker U1 plate:";
    internal const string ConvertedPlatesTruncated = "The project has %1% plates; only the first %2% were imported (Snapmaker Orca keeps at most %2% plates).";
    internal const string ConvertedPlateLabel = "Plate %1%";
    internal const string ConvertedPlateInside = "%1%: on the bed, not moved";
    internal const string ConvertedPlateMoved = "%1%: outside the bed, moved onto it (X %2% mm, Y %3% mm)";
    internal const string ConvertedPlateOutOfBed = "%1%: sticks out of the Snapmaker U1 bed and was left in place: place its models by hand before slicing";
    internal const string ConvertedProcessCarried = "Process changes of the project carried over (%1%, per tool head where the U1 allows it): %2%";
    internal const string ConvertedProcessSkipped = "Process changes not carried over (the U1 lacks or refuses them): %1%";
    internal const string ConvertedMoved = "The models lay outside the Snapmaker U1 bed and were moved together onto it (X %1% mm, Y %2% mm).";
    internal const string ConvertedOutOfBed = "The models stick out of the Snapmaker U1 bed and could not be moved onto it: place them by hand before slicing.";
    internal const string ConversionFailed = "The project was not opened: it could not be converted to the Snapmaker U1 (%1%).";

    /// <summary>Text of a conversion outcome (null when nothing was converted). <paramref name="parameterName"/> names a
    /// process key in the interface language (default: the key itself).</summary>
    internal static string? ConversionText(U1ConversionOutcome? outcome, Func<string, string>? parameterName = null)
    {
        parameterName ??= key => key;
        if (outcome is null) return null;
        if (outcome.ErrorCode != ErrorCode.Success || outcome.Report is not { } r)
            return Lix(ConversionFailed, outcome.ErrorCode + (string.IsNullOrWhiteSpace(outcome.Message) ? "" : " " + outcome.Message));
        var lines = new List<string>
        {
            Lix(ConvertedFrom, string.IsNullOrWhiteSpace(r.FromPrinter) ? "?" : r.FromPrinter),
            Lix(ConvertedPrinter, r.ToPrinter),
            Lix(ConvertedProcess, r.ToProcess, r.FromProcess),
        };
        if (r.LayerHeightEdited) lines.Add(Lix(ConvertedLayer, r.LayerHeight));
        foreach (var s in r.Slots)
            lines.Add(s.TypeMatched ? Lix(ConvertedSlot, s.Slot.ToString(), s.From, s.To)
                : Lix(ConvertedNoType, s.Slot.ToString(), s.Type, s.To));
        // Merged filaments: the colours, then the head; the first one gave the head its preset.
        if (r.Merges is { Count: > 0 } merges)
        {
            lines.Add(LocalText.Get(ConvertedMerged));
            foreach (var merge in merges)
                lines.Add("  " + string.Join(" + ", merge.Sources.Select(s => ColourLabel(s.Colour) + " (" + Lix(FilamentLabel, s.Slot.ToString(CultureInfo.InvariantCulture)) + ")"))
                    + " → " + MergeHeadName(merge.Head - 1));
        }
        if (r.ProcessCarried is { Count: > 0 } carried) lines.Add(Lix(ConvertedProcessCarried, carried.Count.ToString(), string.Join(", ", carried.Select(parameterName))));
        if (r.ProcessSkipped is { Count: > 0 } skipped) lines.Add(Lix(ConvertedProcessSkipped, string.Join(", ", skipped.Select(parameterName))));
        foreach (var adjustment in r.SolidShellAdjustments ?? [])
            lines.Add(Lix("%1%: all-solid shell setting %2% was limited from %3% to the model's %4% layers. The source file was not changed.",
                adjustment.ObjectName, parameterName(adjustment.Key), adjustment.SourceValue,
                adjustment.Layers.ToString(CultureInfo.InvariantCulture)));
        static string Mm(double value) => value.ToString("+0.#;-0.#;0", CultureInfo.InvariantCulture);
        if (r.Placements is { Count: > 1 } plates)
        {
            // Every plate went to its own U1 plate: each one listed with where it went.
            lines.Add(Lix(ConvertedPlatesAll, plates.Count.ToString(CultureInfo.InvariantCulture)));
            if (r.SourcePlates > plates.Count)
                lines.Add(Lix(ConvertedPlatesTruncated, r.SourcePlates.ToString(CultureInfo.InvariantCulture), plates.Count.ToString(CultureInfo.InvariantCulture)));
            foreach (var plate in plates)
            {
                var label = Lix(ConvertedPlateLabel, plate.Plate.ToString(CultureInfo.InvariantCulture)) + (plate.Name.Length > 0 ? " “" + plate.Name + "”" : "");
                lines.Add("  " + (plate.Placement.Kind switch
                {
                    U1PlacementKind.Moved => Lix(ConvertedPlateMoved, label, Mm(plate.Placement.Dx), Mm(plate.Placement.Dy)),
                    U1PlacementKind.OutOfBed => Lix(ConvertedPlateOutOfBed, label),
                    _ => Lix(ConvertedPlateInside, label),
                }));
            }
        }
        else if (r.Placements is [{ Placement: { Kind: U1PlacementKind.Moved } moved }])
            lines.Add(Lix(ConvertedMoved, Mm(moved.Dx), Mm(moved.Dy)));
        else if (r.Placements is [{ Placement.Kind: U1PlacementKind.OutOfBed }]) lines.Add(LocalText.Get(ConvertedOutOfBed));
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>"group · label" in the interface language: a label such as "Width" or "Outer wall" only reads right under its
    /// sidebar group, which for the prime tower keys is Orca's "Prime tower" page group.</summary>
    internal static string ConversionParameterName(OptionDefinition definition)
    {
        var group = definition.Category.Length != 0 ? definition.Category
            : definition.Key.StartsWith("prime_tower_", StringComparison.Ordinal) || definition.Key == "prime_volume" ? "Prime tower" : "";
        var label = LocalText.Get(ParameterLabel(definition));
        return group.Length == 0 ? label : LocalText.Get(group) + " · " + label;
    }

    private async Task ShowConversionReport(U1ConversionOutcome outcome)
    {
        if (!DebugSettings.Enabled) return;
        // Process keys show as the parameter sidebar names them; a key the schema does not know (the U1 lacks it) keeps its config name.
        var keys = (outcome.Report?.ProcessCarried ?? []).Concat(outcome.Report?.ProcessSkipped ?? []).Distinct().ToArray();
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        // The whole schema: a request naming a key native does not know (a skipped one) fails as a whole.
        if (keys.Length > 0 && await editor.GetOptionSchemaAsync(null) is { IsSuccess: true, Value: { } schema })
            foreach (var definition in schema.Where(d => keys.Contains(d.Key))) labels[definition.Key] = ConversionParameterName(definition);
        if (closing || !DebugSettings.Enabled || ConversionText(outcome, key => labels.TryGetValue(key, out var name) && name.Length > 0 ? name : key) is not { } text) return;
        Window? dialog = null;
        dialog = ConversionReportWindow(text, TextButton("OK", () => { dialog?.Close(); return Task.CompletedTask; }));
        await ShowWorkspaceDialogAsync(dialog);
    }

    internal static Window ConversionReportWindow(string text, Button okay)
    {
        var dialog = new Window { Title = LocalText.Get(ConvertedTitle), Width = 620, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = ShellStyles.SourceFont };
        var content = new StackPanel { Margin = new Thickness(20), Spacing = 16 };
        content.Children.Add(new TextBox { Name = "ConversionReport", Text = text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 360 });
        okay.IsDefault = true;
        okay.HorizontalAlignment = HorizontalAlignment.Right;
        content.Children.Add(okay); dialog.Content = content;
        return dialog;
    }
}
