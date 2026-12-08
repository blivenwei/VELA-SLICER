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
/// "Create printer" of the Prepare printer list: page 1 the create type (a printer with vendor / model or a custom one, or a nozzle
/// for an existing printer), page 2 the system printer it is based on and the process / filament templates cloned for it. The files
/// are written by SliceCore. Not done: "Create from Template" and the hot bed STL / SVG (3D preview only).
/// </summary>
public sealed partial class MainWindow
{
    internal sealed record CreatePrinterChoice(CreatePrinterRequest? Request, string? SwitchTo);

    internal Func<PresetCatalog, Task<CreatePrinterChoice?>>? CreatePrinterPrompt { get; set; }
    internal Func<CreatePrinterRequest, Task<KernelResult>>? PrinterCreator { get; set; }

    /// <summary>Nozzle diameter choices in the original's order.</summary>
    internal static readonly string[] CreatePrinterNozzles = ["0.4", "0.15", "0.2", "0.25", "0.3", "0.35", "0.5", "0.6", "0.75", "0.8", "1.0", "1.2", "1.75"];

    private async Task CreatePrinterPresetAsync()
    {
        if (presetCatalog is not { } catalog || busy || closing) return;
        var choice = await (CreatePrinterPrompt ?? ShowCreatePrinterDialog)(catalog);
        if (choice is null || closing) return;
        if (choice.SwitchTo is { } existing) { if (SwitchPrinterTo(existing) is { } switching) await switching; return; }
        var request = choice.Request!;
        KernelResult created = new(ErrorCode.InternalError);
        await RunPresetStep(async () =>
        {
            created = await (PrinterCreator ?? (r => editor.CreatePrinterAsync(r)))(request);
            ReloadUserPresets();
            var vendor = CatalogVendor(editor.Document.Snapshot());
            await LoadUserPresetsAsync(vendor);
            presetCatalog = null; presetCatalogFailure = null; presetCatalogGeneration++;
            presetCatalogVendor = vendor;
            await (presetCatalogLoad = LoadPresetCatalogAsync(vendor));
            return created;
        });
        if (closing) return;
        if (!created.IsSuccess) { await ShowError(created.ErrorCode, created.Message); return; }
        if (presetCatalog?.Printers.Any(p => p.Name == request.Name) == true)
        {
            if (SwitchPrinterTo(request.Name) is { } switching) await switching;
        }
        if (closing) return;
        if (CurrentPrinterName(editor.Document.Snapshot()) != request.Name)
        {
            // Saved, not selected (catalog reload failed, the switch was cancelled or refused): say so; the printer is in the list.
            status.Text = LocalText.Get("Printer Created Successfully") + ": " + request.Name;
            return;
        }
        await ShowCreatePrinterInfo(LocalText.Get("Printer Created"), LocalText.Get("Printer Created Successfully") + "\n" + LocalText.Get("Please go to printer settings to edit your presets"));
    }

    private async Task ShowCreatePrinterInfo(string title, string message)
    {
        if (CreatePrinterPrompt is not null) return;   // tests: no modal
        var window = new Window { Title = title, Width = 460, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = ShellStyles.SourceFont, Name = "PrinterCreatedNotice" };
        var panel = new StackPanel { Margin = new Thickness(20), Spacing = 16 };
        panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        var ok = new Button { Content = LocalText.Get("OK"), IsDefault = true, HorizontalAlignment = HorizontalAlignment.Right, Padding = new Thickness(14, 4) };
        ok.Click += (_, _) => window.Close();
        panel.Children.Add(ok);
        window.Content = panel;
        await ShowWorkspaceDialogAsync(window);
    }

    private async Task<CreatePrinterChoice?> ShowCreatePrinterDialog(PresetCatalog catalog)
    {
        var dialog = BuildCreatePrinterDialog(catalog, InstalledPrinters.Load(), userPresets?.Printers ?? []);
        await ShowWorkspaceDialogAsync(dialog.Window);
        return dialog.Result.Task.IsCompleted ? dialog.Result.Task.Result : null;
    }

    internal sealed record CreatePrinterDialog(Window Window, TaskCompletionSource<CreatePrinterChoice?> Result);

    /// <summary>The two-page dialog. Messages are the original's msgids, shown in the dialog instead of a message box.</summary>
    internal static CreatePrinterDialog BuildCreatePrinterDialog(PresetCatalog catalog, IReadOnlyList<InstalledPrinterModel> installed, IReadOnlyList<UserPresetEntry> userPrinters)
    {
        var result = new TaskCompletionSource<CreatePrinterChoice?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new Window { Title = LocalText.Get("Create Printer/Nozzle"), Width = 560, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = ShellStyles.SourceFont, Name = "CreatePrinterDialog" };
        window.Closed += (_, _) => result.TrySetResult(null);
        catalog = SystemPrintersOnly(catalog, userPrinters.Select(u => u.Name).ToArray());
        static string T(string msgid) => LocalText.Get(msgid);
        static TextBlock Label(string msgid) => new() { Text = T(msgid), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        static Grid Row(string msgid, params Control[] controls)
        {
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("150," + string.Join(",", controls.Select(_ => "*"))), Margin = new Thickness(0, 3) };
            grid.Children.Add(Label(msgid));
            for (var i = 0; i < controls.Length; i++) { Grid.SetColumn(controls[i], i + 1); controls[i].Margin = new Thickness(0, 0, 6, 0); grid.Children.Add(controls[i]); }
            return grid;
        }
        var message = new TextBlock { Foreground = ShellStyles.ErrorText, TextWrapping = TextWrapping.Wrap, IsVisible = false, Name = "CreatePrinterMessage" };
        // "Yes" of the system-name notice (switch to the existing preset); shown only with that notice.
        var yes = new Button { Content = T("Yes"), Padding = new Thickness(12, 4), Name = "CreatePrinterSwitch", IsVisible = false };
        string? switchTarget = null;
        void Say(string? text, string? switchTo = null)
        {
            message.Text = text ?? ""; message.IsVisible = !string.IsNullOrEmpty(text);
            switchTarget = switchTo; yes.IsVisible = switchTo is not null;
        }

        // ---- page 1 ----
        var createPrinter = new RadioButton { Content = T("Create Printer"), GroupName = "CreateType", IsChecked = true, Name = "CreateTypePrinter" };
        var createNozzle = new RadioButton { Content = T("Create Nozzle for Existing Printer"), GroupName = "CreateType", Name = "CreateTypeNozzle", Margin = new Thickness(16, 0, 0, 0) };
        var models = CatalogModels(catalog);
        var vendorBox = new ComboBox { ItemsSource = new[] { catalog.Vendor }, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = T("Select Vendor") };
        var modelBox = new ComboBox { ItemsSource = models.Select(m => m.Model).ToArray(), SelectedIndex = models.Count > 0 ? 0 : -1, HorizontalAlignment = HorizontalAlignment.Stretch,
            PlaceholderText = T("Select Model"), Name = "CreatePrinterModel" };
        var customModel = new CheckBox { Content = T("Can't find my printer model"), Name = "CreatePrinterCustom" };
        var customVendorText = new TextBox { Watermark = T("Input Custom Vendor"), IsVisible = false, Name = "CreatePrinterCustomVendor" };
        var customModelText = new TextBox { Watermark = T("Input Custom Model"), IsVisible = false, Name = "CreatePrinterCustomModel" };
        // "Create Nozzle": the visible system models, then each user printer by its own name (its bed is copied from that preset).
        var existingSystem = models.Where(m => m.Nozzles.Any(n => InstalledPrinterStore.IsVisible(installed, catalog.Vendor, m.Model, n))).Select(m => m.Model).ToArray();
        var existingUsers = userPrinters.Where(u => u.Values.GetValueOrDefault("printer_model") is { Length: > 0 }).ToArray();
        var existing = existingSystem.Concat(existingUsers.Select(u => u.Name)).ToArray();
        var existingBox = new ComboBox { ItemsSource = existing, SelectedIndex = existing.Length > 0 ? 0 : -1, HorizontalAlignment = HorizontalAlignment.Stretch,
            PlaceholderText = T("Select Printer"), Name = "CreatePrinterExisting" };
        var nozzleBox = new ComboBox { ItemsSource = CreatePrinterNozzles.Select(n => n + " " + T("mm")).ToArray(), SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch, Name = "CreatePrinterNozzle" };
        var customNozzle = new CheckBox { Content = T("Can't find my nozzle diameter"), Name = "CreatePrinterCustomNozzle" };
        var customNozzleText = new TextBox { Watermark = T("Input Custom Nozzle Diameter"), IsVisible = false, Name = "CreatePrinterCustomNozzleText" };
        TextBox Number(string value, string name) => new() { Text = value, Name = name, HorizontalContentAlignment = HorizontalAlignment.Right };
        var sizeX = Number("200", "CreatePrinterSizeX"); var sizeY = Number("200", "CreatePrinterSizeY");
        var originX = Number("0", "CreatePrinterOriginX"); var originY = Number("0", "CreatePrinterOriginY");
        var height = Number("200", "CreatePrinterHeight");
        var customModelRow = Row("", customVendorText, customModelText); customModelRow.IsVisible = false;
        var customNozzleRow = Row("", customNozzleText); customNozzleRow.IsVisible = false;
        var printerRows = new StackPanel
        {
            Children =
            {
                Row("Printer", vendorBox, modelBox), Row("", customModel), customModelRow,
                Row("Bed Shape", new TextBlock { Text = T("Rectangle"), VerticalAlignment = VerticalAlignment.Center }),
                Row("Printable Space", sizeX, sizeY), Row("Origin", originX, originY), Row("Max Print Height", height),
            }
        };
        var nozzleRows = new StackPanel { Children = { Row("Printer", existingBox) }, IsVisible = false };
        customModel.IsCheckedChanged += (_, _) => { var on = customModel.IsChecked == true; customVendorText.IsVisible = customModelText.IsVisible = customModelRow.IsVisible = on; vendorBox.IsEnabled = modelBox.IsEnabled = !on; };
        customNozzle.IsCheckedChanged += (_, _) => { var on = customNozzle.IsChecked == true; customNozzleText.IsVisible = customNozzleRow.IsVisible = on; nozzleBox.IsEnabled = !on; };
        void TypeChanged() { var printer = createPrinter.IsChecked == true; printerRows.IsVisible = printer; nozzleRows.IsVisible = !printer; Say(null); }
        createPrinter.IsCheckedChanged += (_, _) => TypeChanged();
        createNozzle.IsCheckedChanged += (_, _) => TypeChanged();
        var page1 = new StackPanel { Spacing = 4 };
        page1.Children.Add(Row("Create Type", new StackPanel { Orientation = Orientation.Horizontal, Children = { createPrinter, createNozzle } }));
        page1.Children.Add(printerRows);
        page1.Children.Add(nozzleRows);
        page1.Children.Add(Row("Nozzle Diameter", nozzleBox));
        page1.Children.Add(Row("", customNozzle));
        page1.Children.Add(customNozzleRow);

        // ---- page 2 ----
        var baseBox = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = T("Select Printer"), Name = "CreatePrinterBase" };
        var filamentList = new StackPanel { Name = "CreatePrinterFilaments" };
        var processList = new StackPanel { Name = "CreatePrinterProcesses" };
        StackPanel Templates(string msgid, StackPanel list)
        {
            var selectAll = new Button { Content = T("Select All"), Padding = new Thickness(8, 2) };
            var deselectAll = new Button { Content = T("Deselect All"), Padding = new Thickness(8, 2) };
            selectAll.Click += (_, _) => { foreach (var c in list.Children.OfType<CheckBox>()) c.IsChecked = true; };
            deselectAll.Click += (_, _) => { foreach (var c in list.Children.OfType<CheckBox>()) c.IsChecked = false; };
            return new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    new TextBlock { Text = T(msgid), FontWeight = FontWeight.SemiBold },
                    new Border { BorderBrush = Brushes.LightGray, BorderThickness = new Thickness(1), Padding = new Thickness(6), Child = new ScrollViewer { MaxHeight = 150, Content = list } },
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { selectAll, deselectAll } },
                }
            };
        }
        void FillTemplates()
        {
            filamentList.Children.Clear(); processList.Children.Clear();
            if (baseBox.SelectedItem is not string basePrinter || catalog.Printers.FirstOrDefault(p => p.Name == basePrinter) is not { } entry) return;
            // the presets compatible with the base printer, unticked
            foreach (var f in (entry.CompatibleFilaments ?? []).Order(StringComparer.OrdinalIgnoreCase)) filamentList.Children.Add(new CheckBox { Content = f, Tag = f });
            foreach (var p in catalog.Processes.Where(p => p.CompatibleWith(basePrinter)).Select(p => p.Name).Order(StringComparer.OrdinalIgnoreCase))
                processList.Children.Add(new CheckBox { Content = p, Tag = p });
        }
        baseBox.SelectionChanged += (_, _) => FillTemplates();
        var page2 = new StackPanel { Spacing = 8, IsVisible = false };
        page2.Children.Add(new TextBlock { Text = T("Create Based on Current Printer"), FontWeight = FontWeight.SemiBold });
        page2.Children.Add(Row("Printer Preset", new TextBlock { Text = catalog.Vendor, VerticalAlignment = VerticalAlignment.Center }, baseBox));
        page2.Children.Add(Templates("Filament Preset Template", filamentList));
        page2.Children.Add(Templates("Process Preset Template", processList));

        // ---- reading page 1 ----
        static bool Num(TextBox box, out double value) =>
            double.TryParse((box.Text ?? "").Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        // the custom text or the choice without " mm", a comma as a period. Null unless a finite number above 0 (a negative or
        // non-finite value is refused instead of becoming 0.4).
        string? ReadNozzle()
        {
            var text = (customNozzle.IsChecked == true ? customNozzleText.Text ?? "" : CreatePrinterNozzles[Math.Max(0, nozzleBox.SelectedIndex)]).Trim().Replace(',', '.');
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d) && d > 0 ? text : null;
        }
        string Nozzle() => ReadNozzle() ?? "0.4";
        string? Model() => createPrinter.IsChecked == true
            ? customModel.IsChecked == true ? (customVendorText.Text ?? "").Trim() + " " + (customModelText.Text ?? "").Trim() : catalog.Vendor + " " + (modelBox.SelectedItem as string ?? "")
            : ExistingUser() is { } user ? user.Values["printer_model"] : existingBox.SelectedItem as string;
        UserPresetEntry? ExistingUser() => createNozzle.IsChecked == true && existingBox.SelectedIndex >= existingSystem.Length
            ? existingUsers[existingBox.SelectedIndex - existingSystem.Length] : null;
        string? Page1Error()
        {
            if (createPrinter.IsChecked == true)
            {
                var vendor = customModel.IsChecked == true ? customVendorText.Text ?? "" : catalog.Vendor;
                var model = customModel.IsChecked == true ? customModelText.Text ?? "" : modelBox.SelectedItem as string ?? "";
                if (vendor.Length == 0 || model.Length == 0) return T("You have not selected the vendor and model or input the custom vendor and model.");
                if ((vendor + model).Any(c => c is '\\' or '"' or '\'' || char.IsControl(c)))
                    return T("There may be escape characters in the custom printer vendor or model. Please delete and re-enter.");
                if (vendor.Trim().Length == 0 || model.Trim().Length == 0) return T("All inputs in the custom printer vendor or model are spaces. Please re-enter.");
                if (!Num(sizeX, out var x) || !Num(sizeY, out var y) || !Num(originX, out var dx) || !Num(originY, out var dy) || !Num(height, out _))
                    return T("You have entered a disallowed character in the printable area section on the first page. Please use only numbers.");
                if (x == 0 || y == 0 || dx >= x || dy >= y) return T("Please check bed printable shape and origin input.");
            }
            else if (existingBox.SelectedItem is not string) return T("You have not yet selected the printer to replace the nozzle for; please choose a printer.");
            if (ReadNozzle() is null)
                return T("The entered nozzle diameter is invalid, please re-enter:\n");
            return null;
        }
        string Name() => Model() + " " + Nozzle() + " " + "nozzle";

        // ---- buttons ----
        var back = new Button { Content = T("Return"), IsVisible = false, Padding = new Thickness(12, 4), Name = "CreatePrinterReturn" };
        var next = new Button { Content = T("Next"), IsDefault = true, Padding = new Thickness(12, 4), Name = "CreatePrinterNext" };
        var create = new Button { Content = T("Create"), IsVisible = false, Padding = new Thickness(12, 4), Name = "CreatePrinterCreate" };
        var cancel = new Button { Content = T("Cancel"), IsCancel = true, Padding = new Thickness(12, 4) };
        var overwriteAsked = false;
        void ShowPage(bool second)
        {
            page1.IsVisible = !second; page2.IsVisible = second;
            back.IsVisible = create.IsVisible = second; next.IsVisible = !second;
            next.IsDefault = !second; create.IsDefault = second; overwriteAsked = false; create.Content = T("Create");
        }
        next.Click += (_, _) =>
        {
            if (Page1Error() is { } error) { Say(error); return; }
            // a system preset of that name is not created; the original offers to switch to it
            var name = Name();
            if (catalog.Printers.FirstOrDefault(p => p.Name == name) is { } system)
            {
                var diameters = string.Join("  ", catalog.Printers.Where(p => p.PrinterModel == system.PrinterModel).Select(p => p.PrinterVariant).OfType<string>());
                Say(T("The system preset does not allow creation. \nPlease re-enter the printer model or nozzle diameter.") + T("\n\nAvailable nozzle profiles for this printer:")
                    + "\n" + diameters + T("\n\nChoose YES to switch existing preset:") + "\n" + system.Name, system.Name);
                return;
            }
            // Page 2 bases: the system printers, those with the chosen nozzle first. For a system printer's new nozzle only that model's
            // presets: its bed is then the base's (the original copies it from the chosen printer, whose configuration the catalog
            // does not carry; known difference).
            var nozzle = Nozzle();
            var chosenModel = createNozzle.IsChecked == true && ExistingUser() is null ? existingBox.SelectedItem as string : null;
            var bases = catalog.Printers.Where(p => chosenModel is null || p.PrinterModel == chosenModel)
                .OrderBy(p => p.PrinterVariant == nozzle ? 0 : 1).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Select(p => p.Name).ToArray();
            baseBox.ItemsSource = bases;
            baseBox.SelectedIndex = bases.Length > 0 ? 0 : -1;
            FillTemplates();
            Say(null);
            ShowPage(true);
        };
        yes.Click += (_, _) => { if (switchTarget is { } target) { result.TrySetResult(new(null, target)); window.Close(); } };
        back.Click += (_, _) => { Say(null); ShowPage(false); };
        create.Click += (_, _) =>
        {
            if (baseBox.SelectedItem is not string basePrinter || catalog.Printers.FirstOrDefault(p => p.Name == basePrinter) is not { } entry)
            { Say(T("You have not yet chosen which printer preset to create based on. Please choose the vendor and model of the printer")); return; }
            var filaments = filamentList.Children.OfType<CheckBox>().Where(c => c.IsChecked == true).Select(c => (string)c.Tag!).ToArray();
            var processes = processList.Children.OfType<CheckBox>().Where(c => c.IsChecked == true).Select(c => (string)c.Tag!).ToArray();
            if (filaments.Length == 0) { Say(T("You need to select at least one filament preset.")); return; }
            if (processes.Length == 0) { Say(T("You need to select at least one process preset.")); return; }
            var name = Name();
            if (userPrinters.Any(u => u.Name == name) && !overwriteAsked)
            {
                // the original's "Yes" overwrites; here Create pressed again, labelled Yes.
                Say(T("The printer preset you created already has a preset with the same name. Do you want to overwrite it?\n\tYes: Overwrite the printer preset with the same name, and filament and process presets with the same preset name will be recreated \nand filament and process presets without the same preset name will be reserved.\n\tCancel: Do not create a preset; return to the creation interface."));
                overwriteAsked = true; create.Content = T("Yes");
                return;
            }
            var nozzle = Nozzle();
            var heads = Math.Max(1, entry.NozzleCount ?? 1);
            var keys = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["printer_model"] = Model()!,
                ["printer_variant"] = nozzle,
                ["nozzle_diameter"] = string.Join(",", Enumerable.Repeat(nozzle, heads)),
            };
            if (createPrinter.IsChecked == true)
            {
                // the rectangle shifted by the origin, the height, no custom bed model / texture
                Num(sizeX, out var x); Num(sizeY, out var y); Num(originX, out var dx); Num(originY, out var dy); Num(height, out var h);
                static string F(double v) => (v == 0 ? 0 : v).ToString("G", CultureInfo.InvariantCulture);   // no "-0"
                keys["printable_area"] = $"{F(-dx)}x{F(-dy)},{F(x - dx)}x{F(-dy)},{F(x - dx)}x{F(y - dy)},{F(-dx)}x{F(y - dy)}";
                keys["printable_height"] = F(h);
                keys["bed_custom_model"] = "";
                keys["bed_custom_texture"] = "";
            }
            else if (ExistingUser() is { } user)
            {
                foreach (var key in new[] { "printable_area", "printable_height", "bed_custom_model", "bed_custom_texture" })
                    if (user.Values.TryGetValue(key, out var value)) keys[key] = value;
            }
            result.TrySetResult(new(new(catalog.Vendor, name, basePrinter, keys, processes, filaments, overwriteAsked), null));
            window.Close();
        };
        var buttons = ShellStyles.DialogButtonRow(8);
        buttons.Children.Add(yes); buttons.Children.Add(back); buttons.Children.Add(next); buttons.Children.Add(create); buttons.Children.Add(cancel);
        cancel.Click += (_, _) => window.Close();
        window.Content = new StackPanel { Margin = new Thickness(20), Spacing = 10, Children = { page1, page2, message, buttons } };
        return new(window, result);
    }
}
