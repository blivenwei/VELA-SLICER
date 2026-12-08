using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Application;
using Vela.Contracts;
using Vela.Localization;

namespace Vela.Desktop;

/// <summary>
/// Prepare printer list actions: "Select/Remove printers (system presets)" and "Create printer". The selection is a native dialog
/// over the vendor's printer models (Lix opens the web guide's model page, which needs the guide profile export this engine does
/// not have); it saves whole models with all their nozzles to the installed list.
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>The user's printer presets listed under "User presets".</summary>
    private IReadOnlyList<string> UserPrinterPresets => userPresets?.Printers?.Select(p => p.Name).ToArray() ?? [];

    /// <summary>The catalog without the user printers (the catalog includes them): model rows, nozzle variants and "Select/Remove
    /// printers" work on system presets only, as Lix's (system) vendor models.</summary>
    private PresetCatalog? SystemPresetCatalog => presetCatalog is not { } catalog ? null : SystemPrintersOnly(catalog, UserPrinterPresets);

    internal static PresetCatalog SystemPrintersOnly(PresetCatalog catalog, IReadOnlyCollection<string> userPrinters) =>
        userPrinters.Count == 0 ? catalog : catalog with { Printers = catalog.Printers.Where(p => !userPrinters.Contains(p.Name)).ToArray() };

    internal static IReadOnlyList<(string Model, string Preset, IReadOnlyList<string> Nozzles)> CatalogModels(PresetCatalog catalog) =>
        catalog.Printers.Where(p => p.PrinterModel is { Length: > 0 })
            .GroupBy(p => p.PrinterModel!, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => (g.Key, g.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).First().Name,
                (IReadOnlyList<string>)g.Select(p => p.PrinterVariant).OfType<string>().Distinct(StringComparer.Ordinal)
                    .OrderBy(v => double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : double.MaxValue).ToArray()))
            .ToArray();

    /// <summary>
    /// "Select/Remove printers (system presets)": Lix's web guide on its model page, the installed models ticked; confirming saves the
    /// ticked models with all their nozzles. Without the guide resources or the engine's guide profile the native dialog below is used.
    /// </summary>
    private async Task SelectInstalledPrintersAsync()
    {
        if (presetCatalog is not { } catalog || closing) return;
        if (launchGuideCatalog is not { } resources) { await SelectInstalledPrintersNativeAsync(); return; }
        var profile = await editor.GetGuideProfileAsync(catalog.Vendor);
        if (closing) return;
        if (!profile.IsSuccess) { await SelectInstalledPrintersNativeAsync(); return; }
        var installed = InstalledPrinters.Load();
        var json = System.Text.Json.Nodes.JsonNode.Parse(profile.Value.GetRawText())!.AsObject();
        foreach (var model in json["model"]!.AsArray().OfType<System.Text.Json.Nodes.JsonObject>())
        {
            var vendor = (string?)model["vendor"] ?? ""; var name = (string?)model["model"] ?? "";
            model["nozzle_selected"] = InstalledPrinterStore.IsVisible(installed, vendor, name, null) ? (string?)model["nozzle_diameter"] ?? "" : "";
        }
        var draft = new FirstRunParity.FirstRunDraft(FirstRunParity.FirstRunMode.PrintersOnly);
        var loaded = draft.LoadProfile(System.Text.Json.JsonSerializer.SerializeToElement(json));
        if (!loaded.IsSuccess) { await SelectInstalledPrintersNativeAsync(); return; }
        var saved = false;
        draft.CommitHandler = (selection, _) =>
        {
            var vendors = selection.Printers.Select(p => p.Vendor).Append(catalog.Vendor).ToHashSet(StringComparer.Ordinal);
            var next = installed.Where(m => !vendors.Contains(m.Vendor)).ToList();
            next.AddRange(selection.Printers.Select(p => new InstalledPrinterModel(p.Vendor, p.Model,
                p.NozzleDiameter.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))));
            var result = InstalledPrinters.Save(next);
            saved = result.IsSuccess;
            return Task.FromResult(result);
        };
        using var window = new FirstRunParity.FirstRunGuideWindow(draft, resources, LocalText.Current.Language, LocalText.Get("Select/Remove printers (system presets)"));
        draft.Changed += () => { if (draft.Completed && window.IsVisible) Avalonia.Threading.Dispatcher.UIThread.Post(window.Close); };
        await ShowWorkspaceDialogAsync(window);
        if (saved && !closing) RefreshScene();
    }

    private async Task SelectInstalledPrintersNativeAsync()
    {
        if (SystemPresetCatalog is not { } catalog || closing) return;
        var models = CatalogModels(catalog);
        var installed = InstalledPrinters.Load();
        var boxes = new List<(CheckBox Box, string Model, IReadOnlyList<string> Nozzles)>();
        var grid = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var (model, preset, nozzles) in models)
        {
            var box = new CheckBox { IsChecked = InstalledPrinterStore.IsVisible(installed, catalog.Vendor, model, null), Content = model, Margin = new Thickness(4, 6, 0, 0) };
            var card = new StackPanel { Width = 170, Margin = new Thickness(6), Children = { new Image { Width = 120, Height = 90, Source = PrinterThumbnail(preset), HorizontalAlignment = HorizontalAlignment.Center }, box } };
            grid.Children.Add(new Border { BorderBrush = ThemePalette.Brush("#E0E0E0"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Margin = new Thickness(4), Child = card });
            boxes.Add((box, model, nozzles));
        }
        var ok = new Button { Name = "PrinterSelectionOk", Content = LocalText.Get("OK"), Padding = new Thickness(16, 4), IsDefault = true, Background = ShellStyles.Accent, Foreground = Brushes.White };
        var cancel = new Button { Name = "PrinterSelectionCancel", Content = LocalText.Get("Cancel"), Padding = new Thickness(16, 4), IsCancel = true };
        void Enable() => ok.IsEnabled = boxes.Any(b => b.Box.IsChecked == true);   // at least one printer stays installed
        foreach (var b in boxes) b.Box.IsCheckedChanged += (_, _) => Enable();
        Enable();
        var root = new DockPanel { Margin = new Thickness(16) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0), Children = { ok, cancel } };
        DockPanel.SetDock(buttons, Dock.Bottom); root.Children.Add(buttons);
        root.Children.Add(new ScrollViewer { Content = grid, MaxHeight = 520 });
        var window = new Window { Name = "PrinterSelectionWindow", Title = LocalText.Get("Select/Remove printers (system presets)"), Width = 760, SizeToContent = SizeToContent.Height,
            CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = ShellStyles.SourceFont, FontSize = 12, Content = root };
        ok.Click += (_, _) => window.Close(true);
        cancel.Click += (_, _) => window.Close(false);
        DialogChrome.Apply(window);
        if (!await window.ShowDialog<bool>(DialogOwner) || closing) return;
        var next = installed.Where(m => m.Vendor != catalog.Vendor).ToList();
        next.AddRange(boxes.Where(b => b.Box.IsChecked == true).Select(b => new InstalledPrinterModel(catalog.Vendor, b.Model, b.Nozzles)));
        var saved = InstalledPrinters.Save(next);
        if (!saved.IsSuccess) { await ShowError(saved.ErrorCode, saved.Message); return; }
        RefreshScene();
    }

    /// <summary>
    /// The model's nozzle presets (single-head printers, and complete projects whose head cards are read-only), as Lix's sidebar
    /// "Nozzle Diameter" list: the printer_variant values of the visible system presets of the current printer_model, shown as
    /// "&lt;v&gt; mm"; choosing one selects the similar preset with that diameter. Null when there is one diameter or no catalog entry.
    /// </summary>
    private Control? NozzlePresetSelector(SceneSnapshot snapshot)
    {
        var current = CurrentPrinterName(snapshot);
        // A user printer has no nozzle list (its variants are not system presets of a model).
        var entry = SystemPresetCatalog?.Printers.FirstOrDefault(p => p.Name == current);
        if (SystemPresetCatalog is not { } catalog || entry?.PrinterModel is not { } model || entry.PrinterVariant is not { } variant)
            return null;
        var installed = InstalledPrinters.Load();
        var variants = catalog.Printers.Where(p => p.PrinterModel == model && p.PrinterVariant is not null
                && (InstalledPrinterStore.IsVisible(installed, catalog.Vendor, model, p.PrinterVariant) || p.Name == current))
            .Select(p => p.PrinterVariant!).Distinct(StringComparer.Ordinal)
            .OrderBy(v => double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : double.MaxValue).ToArray();
        if (variants.Length < 2) return null;
        // Shown is the configuration's actual diameter (all heads alike), not the preset's nominal variant: a project may keep the
        // 0.4 preset with nozzle_diameter edited to 0.6. An actual value that is no variant gets its own (untagged) row.
        static double Number(string v) => double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : double.NaN;
        var heads = Config("nozzle_diameter").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var actual = heads.Length > 0 && heads.All(h => Number(h) == Number(heads[0])) ? heads[0] : null;
        var actualVariant = actual is null ? null : variants.FirstOrDefault(v => Number(v) == Number(actual));
        var items = variants.Select(v => new ComboBoxItem { Content = v + "mm", Tag = v }).ToList();
        if (actualVariant is null)
            items.Insert(0, new ComboBoxItem { Content = (actual ?? string.Join("/", heads)) + "mm", Tag = null });
        var box = new ComboBox { Name = "NozzleDiameterPreset", ItemsSource = items,
            SelectedItem = actualVariant is null ? items[0] : items.First(i => (string?)i.Tag == actualVariant),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsEnabled = (snapshot.ProjectAuthority is null || ParameterReadOnlyReason(snapshot) is null) && !busy && !closing };
        box.SelectionChanged += (_, _) =>
        {
            if (rebuildingSidebar || box.SelectedItem is not ComboBoxItem { Tag: string chosen } || (chosen == variant && chosen == actualVariant)) return;
            var target = catalog.Printers.Where(p => p.PrinterModel == model && p.PrinterVariant == chosen)
                .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault()?.Name;
            if (target is not null) SwitchPrinterTo(target);
        };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Margin = new Thickness(2, 2) };
        row.Children.Add(new TextBlock { Text = LocalText.Get("Nozzle diameter"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
        Grid.SetColumn(box, 1); row.Children.Add(box);
        return row;
    }
}
