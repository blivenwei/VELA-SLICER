using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Vela.Desktop;

// What a complete project's printer switch did to the filament slots and the plate (native preview filaments[].nozzleFollow and
// bedType): the notice of the nozzle size pass (a warning when a slot kept its preset) and the plate taking the new printer's
// bed type. Shown in Prepare until closed or the next switch.
public sealed partial class MainWindow
{
    internal const string PlateTypeChangedText = "The plate type is now %1% (was %2%).";
    private Border? nozzleFollowBanner;
    private TextBlock? nozzleFollowText;
    private bool nozzleFollowActive;
    // The project state it describes: the project it was switched in, while it has the printer it was switched to (an undo
    // restores the old printer; another project or the model replaces the authority).
    private Guid nozzleFollowAuthority;
    private string? nozzleFollowPrinter;
    internal Border? NozzleFollowBanner => nozzleFollowBanner;
    internal TextBlock? NozzleFollowBannerText => nozzleFollowText;

    private Control CreateNozzleFollowBanner()
    {
        nozzleFollowText = new TextBlock { Name = "NozzleFollowText", FontSize = 13, Foreground = ThemePalette.Brush("#262E30"), TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center };
        var dismiss = new Button { Name = "NozzleFollowDismiss", Content = "×", FontSize = 14, VerticalAlignment = VerticalAlignment.Top,
            Padding = new Thickness(8, 0), Margin = new Thickness(8, 0, 0, 0), Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
        ToolTip.SetTip(dismiss, LocalText.Get("Close"));
        dismiss.Click += (_, _) => { nozzleFollowActive = false; UpdateNozzleFollowBanner(); };
        var row = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(dismiss, Dock.Right);
        row.Children.Add(dismiss); row.Children.Add(nozzleFollowText);
        nozzleFollowBanner = new Border { Name = "NozzleFollowBanner", Child = row, IsVisible = false, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4), Padding = new Thickness(14, 8), Margin = new Thickness(12, 0, 96, 64),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, MaxWidth = 720 };
        return nozzleFollowBanner;
    }

    private void ShowNozzleFollowNotice(JsonElement preview, bool keptEdits, string printer)
    {
        if (nozzleFollowBanner is null || nozzleFollowText is null) return;
        var (lines, warning) = NozzleFollowNotice(preview, keptEdits, PlateLabel);
        nozzleFollowText.Text = string.Join("\n", lines);
        nozzleFollowBanner.Background = (warning ? ThemePalette.Brush("#FFF4D6") : ShellStyles.AccentSoft);
        nozzleFollowBanner.BorderBrush = (warning ? ThemePalette.Brush("#E0A100") : ShellStyles.Accent);
        nozzleFollowActive = lines.Count != 0;
        var authority = editor.Document.Snapshot().ProjectAuthority;
        nozzleFollowAuthority = authority?.AuthorityId ?? Guid.Empty;
        nozzleFollowPrinter = printer;
        UpdateNozzleFollowBanner();
    }

    private void UpdateNozzleFollowBanner()
    {
        var snapshot = editor.Document.Snapshot();
        if (snapshot.ProjectAuthority is not { } authority || authority.AuthorityId != nozzleFollowAuthority
            || CurrentPrinterName(snapshot) != nozzleFollowPrinter) nozzleFollowActive = false;
        if (nozzleFollowBanner is not null) nozzleFollowBanner.IsVisible = nozzleFollowActive && !IsPreviewMode;
    }

    /// <summary>The sentences for the preview's slots (at most one per kind and nozzle size), then the plate type when it changes.
    /// Warning: a slot kept its preset. The preview is made without keeping edits; <paramref name="keptEdits"/>: the switch kept
    /// them, so an edited slot that would follow kept its preset instead.</summary>
    internal static (IReadOnlyList<string> Lines, bool Warning) NozzleFollowNotice(JsonElement preview, bool keptEdits = false, Func<string, string>? plateLabel = null)
    {
        plateLabel ??= value => LocalText.Get(value);
        var lines = new List<string>();
        var warning = false;
        var switched = new List<(int Slot, string To, double Size)>();
        var noVersion = new SortedDictionary<double, List<string>>();
        var kept = new List<string>();
        if (preview.ValueKind == JsonValueKind.Object && preview.TryGetProperty("filaments", out var filaments) && filaments.ValueKind == JsonValueKind.Array)
            foreach (var slot in filaments.EnumerateArray())
            {
                if (!slot.TryGetProperty("nozzleFollow", out var follow) || follow.ValueKind != JsonValueKind.Object) continue;
                var index = slot.TryGetProperty("slot", out var i) && i.TryGetInt32(out var n) ? n : -1;
                var to = follow.TryGetProperty("to", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString()! : "";
                var size = follow.TryGetProperty("headSize", out var h) && h.ValueKind == JsonValueKind.Number ? h.GetDouble() : 0;
                var from = slot.TryGetProperty("name", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null;
                if (index < 0) continue;
                var reason = follow.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
                // Switched or HomeVersionUsed to another preset.
                if (keptEdits && reason is "Switched" or "HomeVersionUsed" && to != from && slot.TryGetProperty("edited", out var edited) && edited.ValueKind == JsonValueKind.True)
                { reason = "DirtyKept"; to = from ?? to; }
                switch (reason)
                {
                    case "Switched" when to != from: switched.Add((index, to, size)); break;
                    case "HomeVersionUsed" or "NoVersion":
                        if (!noVersion.TryGetValue(size, out var materials)) noVersion[size] = materials = [];
                        materials.Add(Lix("%1% (filament %2%)", to, Number(index + 1)));
                        break;
                    case "UserPresetKept":
                        kept.Add(Lix("Filament %1% keeps the user preset \"%2%\" on the %3% mm nozzle.", Number(index + 1), to, Size(size)));
                        warning = true;
                        break;
                    case "DirtyKept":
                        kept.Add(Lix("Filament %1% keeps \"%2%\" and its unsaved changes. Save or discard them, then choose the preset for the %3% mm nozzle.",
                            Number(index + 1), to, Size(size)));
                        warning = true;
                        break;
                }
            }
        if (switched.Count == 1)
            lines.Add(Lix("Filament %1% now uses \"%2%\", the preset for a %3% mm nozzle.", Number(switched[0].Slot + 1), switched[0].To, Size(switched[0].Size)));
        else if (switched.Count > 1)
            lines.Add(Lix("Filaments %1% now use the presets for the size of their nozzles.", string.Join(", ", switched.Select(s => Number(s.Slot + 1)))));
        foreach (var (size, materials) in noVersion)
            lines.Add(Lix("No %1% mm preset exists for: %2%. The presets of the printer's nozzle size are used; check flow ratio, pressure advance and maximum volumetric speed.",
                Size(size), string.Join(", ", materials)));
        lines.AddRange(kept);
        if (preview.ValueKind == JsonValueKind.Object && preview.TryGetProperty("bedType", out var bed) && bed.ValueKind == JsonValueKind.Object
            && bed.TryGetProperty("to", out var bedTo) && bedTo.ValueKind == JsonValueKind.String && bedTo.GetString() is { Length: > 0 } plate
            && bed.TryGetProperty("from", out var bedFrom) && bedFrom.ValueKind == JsonValueKind.String && plate != bedFrom.GetString())
            lines.Add(Lix(PlateTypeChangedText, plateLabel(plate), plateLabel(bedFrom.GetString() ?? "")));
        return (lines, warning);

        static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);
        static string Size(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
    }

    private string PlateLabel(string value) =>
        bedTypeDefinition?.Enum?.FirstOrDefault(v => v.Value == value) is { } known ? LocalText.Get(known.Label.Length != 0 ? known.Label : known.Value) : LocalText.Get(value);

    /// <summary>The catalog entry with %1%, %2%, ... replaced.</summary>
    internal static string Lix(string source, params string[] values)
    {
        var text = LocalText.Get(source);
        for (var i = 0; i < values.Length; i++) text = text.Replace("%" + (i + 1).ToString(CultureInfo.InvariantCulture) + "%", values[i], StringComparison.Ordinal);
        return text;
    }
}
