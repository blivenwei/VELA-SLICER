using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Vela.Application.Device;
using Vela.Application.Device.Control;

namespace Vela.Desktop.Device;

/// <summary>What the material settings dialog needs for one head: the printer's report, the nozzle, the compatible presets, the
/// preset shown, the command gate for a filament write, and whether the printer measured the head's K (null: not known).</summary>
internal sealed record DeviceFilamentRequest(int Head, HeadFilament? Filament, double? Nozzle,
    IReadOnlyList<DeviceFilamentChoice> User, IReadOnlyList<DeviceFilamentChoice> System, DeviceFilamentChoice? Current,
    bool ListsUnavailable, bool Printing, Func<FilamentSetting, GateDecision> Gate, FlowCalibrationState? Calibration = null);

/// <summary>The dialog's answer: the preset picked (null: none), the printer write (null: nothing to send) and the K to store in the
/// preset (null: none).</summary>
internal sealed record DeviceFilamentResult(DeviceFilamentChoice? Preset, FilamentSetting? Setting, double? K);

/// <summary>
/// The device page's "材料设置" window: the filament box that opens "选择耗材" (<see cref="DeviceFilamentPicker"/>), an info card,
/// the colour row, the K row, notes, Confirm / Close. Official (RFID) filament shows a read-only card. The window only collects
/// the choice; the caller sends the command and saves the preset.
/// </summary>
internal sealed class DeviceFilamentDialog
{
    internal static readonly IBrush Grey900 = ThemePalette.Brush("#262E30"), Grey800 = ThemePalette.Brush("#323A3D"), Grey700 = ThemePalette.Brush("#6B6B6B"),
        Grey300 = ThemePalette.Brush("#AEAEAE"), Grey200 = ThemePalette.Brush("#F8F8F8"), Green = ThemePalette.Brush("#00AE42"), Orange = ThemePalette.Brush("#FF6F00");
    /// <summary>Default colours of the colour picker popup.</summary>
    internal static readonly string[] Palette =
    [
        "FFFFFF", "FFF144", "DCF478", "0ACC38", "057748", "0D6284", "0EE2A0", "76D9F4", "46A8F9", "2850E0",
        "443089", "A03CF7", "F330F9", "D4B1DD", "F95D73", "F72323", "7C4B00", "F98C36", "FCECD6", "D3C5A3",
        "AF7933", "898989", "BCBCBC", "161616",
    ];

    private readonly DeviceFilamentRequest request;
    private readonly TaskCompletionSource<DeviceFilamentResult?> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string initialColor;
    private readonly TextBlock presetText = new() { Name = "DeviceFilamentPresetName", FontSize = 14, Foreground = Grey900, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Ellipse swatch = new() { Name = "DeviceFilamentColour", Width = 25, Height = 25, Stroke = ThemePalette.Brush("#C4C8C8"), StrokeThickness = 1 };
    private readonly TextBlock colourText = new() { Name = "DeviceFilamentColourText", FontSize = 13, Foreground = ShellStyles.Ink, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
    private readonly TextBlock tip = new() { Name = "DeviceFilamentTip", FontSize = 13, Foreground = Orange, TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly List<Button> paletteButtons = [];
    private DeviceFilamentChoice? selected;
    private string color;

    public Window Window { get; }
    public Task<DeviceFilamentResult?> Result => result.Task;
    public Button PresetBox { get; }
    public TextBox KBox { get; } = new()
    {
        Name = "DeviceFilamentK", Height = 30, MinHeight = 30, Padding = new Thickness(6, 4), FontSize = 13, HorizontalContentAlignment = HorizontalAlignment.Center,
        VerticalContentAlignment = VerticalAlignment.Center, MaxLength = 8,
    };
    public Button Confirm { get; }
    public Button Close { get; }
    /// <summary>Test seam: shows the picker and returns its choice. Default: a modal "选择耗材" over this window.</summary>
    public Func<DeviceFilamentPicker, Task<DeviceFilamentChoice?>>? PickerHost { get; set; }
    public DeviceFilamentPicker? OpenPicker { get; private set; }

    public DeviceFilamentDialog(DeviceFilamentRequest request)
    {
        this.request = request;
        selected = request.Current;
        initialColor = Rgba(request.Filament?.ColorRgba) ?? "FFFFFFFF";
        color = initialColor;
        bool official = request.Filament is { Present: true, Official: true };
        Window = new Window
        {
            Name = "DeviceFilamentDialog", Title = LocalText.Get("Material settings") + " - " + DeviceControlPanel.ToolLabel(request.Head),
            Width = 370, MinWidth = 370, SizeToContent = SizeToContent.Height, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            FontFamily = ShellStyles.SourceFont, FontSize = 13, Background = ShellStyles.Surface, ShowInTaskbar = false,
        };
        Window.Classes.Add(ShellStyles.OwnLook);
        AddButtonStyles(Window);
        Confirm = DialogButton("DeviceFilamentConfirm", LocalText.Get("Confirm"), primary: true);
        Close = DialogButton("DeviceFilamentClose", LocalText.Get("Close"), primary: false);
        Close.IsCancel = true;
        Close.Click += (_, _) => Window.Close();
        Window.Closed += (_, _) => result.TrySetResult(null);
        PresetBox = new Button
        {
            Name = "DeviceFilamentPresetBox", MinHeight = 30, Height = 30, Padding = new Thickness(8, 0), CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        PresetBox.Classes.Add("devfil-box");
        var box = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        box.Children.Add(presetText);
        var arrow = ShellStyles.Icon("filament_select_arrow", 10); arrow.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(arrow, 1); box.Children.Add(arrow);
        PresetBox.Content = box;
        PresetBox.Click += async (_, _) => await PickAsync();

        var body = new StackPanel { Margin = new Thickness(20, 16, 20, 0) };
        if (official) body.Children.Add(RfidCard());
        else BuildNormal(body);
        body.Children.Add(tip);
        tip.Margin = new Thickness(0, 12, 0, 0);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 20, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 24, 0, 16) };
        if (!official) buttons.Children.Add(Confirm);
        buttons.Children.Add(Close);
        body.Children.Add(buttons);
        Window.Content = body;
        Confirm.Click += (_, _) => OnConfirm();
        KBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; OnConfirm(); } };
        KBox.TextChanged += (_, _) => Refresh();
        ShowPreset();
        ShowColour();
        Refresh();
    }

    private void BuildNormal(StackPanel body)
    {
        body.Children.Add(Title(LocalText.Get("Filament")));
        PresetBox.Margin = new Thickness(0, 6, 0, 0);
        body.Children.Add(PresetBox);
        // Info card in place of the original's temperature card.
        var f = request.Filament;
        string record = f?.Present == true ? string.Join(' ', new[] { f.Vendor, f.Type, f.SubType }.Where(x => !string.IsNullOrWhiteSpace(x))) : LocalText.Get("Empty");
        var info = new StackPanel { Spacing = 4 };
        info.Children.Add(Small(Format("Printer record: {0}", record.Length == 0 ? "—" : record), "DeviceFilamentRecord"));
        info.Children.Add(Small(request.Nozzle is { } d ? Format("Nozzle: {0} mm", d.ToString("0.##", CultureInfo.InvariantCulture))
            : LocalText.Get("Nozzle: not reported by the printer, compatible presets cannot be confirmed"), "DeviceFilamentNozzle"));
        if (request.ListsUnavailable) info.Children.Add(Small(LocalText.Get("The preset lists cannot be read now. Open this again later."), "DeviceFilamentListsUnavailable"));
        body.Children.Add(new Border { Margin = new Thickness(0, 8, 0, 0), CornerRadius = new CornerRadius(10), Background = Grey200, Padding = new Thickness(8), Child = info });

        var colourRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 16, 0, 0) };
        var colourTitle = Title(LocalText.Get("Colour")); colourTitle.VerticalAlignment = VerticalAlignment.Center;
        colourRow.Children.Add(colourTitle);
        swatch.Margin = new Thickness(10, 0, 0, 0);
        colourRow.Children.Add(swatch);
        colourRow.Children.Add(colourText);
        body.Children.Add(colourRow);
        var grid = new UniformGrid { Name = "DeviceFilamentPalette", Columns = 10 };
        foreach (var hex in Palette)
        {
            var b = Chip("DeviceFilamentSwatch_" + hex, new SolidColorBrush(Color.Parse("#" + hex)));
            string value = hex + "FF";
            b.Click += (_, _) => SetColour(value);
            paletteButtons.Add(b);
            grid.Children.Add(b);
        }
        var custom = Chip("DeviceFilamentCustomColour", ThemePalette.Brush("#FFFFFF"));   // the "+" circle is a surface, not white filament
        var ring = (Control)custom.Content!;
        custom.Content = null;
        custom.Content = new Panel { Children = { ring, new TextBlock { Text = "+", FontSize = 15, Foreground = Grey700, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, -2, 0, 0) } } };
        ToolTip.SetTip(custom, LocalText.Get("Custom Color"));
        custom.Flyout = CustomColourFlyout();
        grid.Children.Add(custom);
        body.Children.Add(new Border { Margin = new Thickness(0, 8, 0, 0), CornerRadius = new CornerRadius(10), Background = Grey200, Padding = new Thickness(10), Child = grid });

        body.Children.Add(new Border { Height = 10 });
        body.Children.Add(Title(LocalText.Get("Factors of Flow Dynamics Calibration")));
        if (CalibrationLine() is { } state) { state.Margin = new Thickness(0, 8, 0, 0); body.Children.Add(state); }
        // "Preset K", not the original's "Factor K": the printer's own measurement (the line above) never changes this value.
        var kRow = new Grid { ColumnDefinitions = new ColumnDefinitions("80,*"), Margin = new Thickness(0, 10, 0, 0) };
        kRow.Children.Add(new TextBlock { Text = LocalText.Get("Preset K"), FontSize = 13, Foreground = Grey800, VerticalAlignment = VerticalAlignment.Center });
        KBox.Watermark = LocalText.Get("Preset value");
        Grid.SetColumn(KBox, 1); kRow.Children.Add(KBox);
        body.Children.Add(kRow);
        var notes = new StackPanel { Spacing = 4, Margin = new Thickness(0, 8, 0, 0) };
        notes.Children.Add(Small(LocalText.Get("When flow calibration is ticked for a print, the printer measures K itself and overrides this value."), "DeviceFilamentKNote"));
        notes.Children.Add(Small(LocalText.Get("K is saved in this head's filament preset, not on the printer; a system preset is saved as a user preset."), "DeviceFilamentKStore"));
        body.Children.Add(notes);
    }

    /// <summary>Whether the printer has calibrated this head's K, and the K it measured.</summary>
    private TextBlock? CalibrationLine()
    {
        if (request.Calibration is not { } c) return null;
        var line = Small((c.Kind == FlowCalibrationKind.Calibrated ? "✓ " : "") + CalibrationText(c), "DeviceFilamentKState");
        line.FontSize = 13;
        if (c.Kind == FlowCalibrationKind.Calibrated) { line.Foreground = Green; line.FontWeight = FontWeight.SemiBold; }
        return line;
    }

    internal static string CalibrationText(FlowCalibrationState c)
    {
        object[] last = c.Last is { } r ? [r.K.ToString("0.0000", CultureInfo.InvariantCulture), Calibration.DimensionCalibrationView.LocalTime(r.RecordedAt)] : [];
        return c.Kind switch
        {
            FlowCalibrationKind.Calibrating => LocalText.Get("Calibrating automatically now…"),
            FlowCalibrationKind.Calibrated => Format("Automatically calibrated: measured K {0} ({1})", last),
            FlowCalibrationKind.Outdated => Format("Not calibrated: the filament or K changed after the last automatic calibration (K {0}, {1})", last),
            _ => LocalText.Get("No automatic calibration on record"),
        };
    }

    private Control RfidCard()
    {
        var f = request.Filament!;
        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        top.Children.Add(new Ellipse
        {
            Width = 48, Height = 48, Fill = new SolidColorBrush(Color.Parse("#" + initialColor[..6])), Stroke = ThemePalette.Brush("#C4C8C8"), StrokeThickness = 1,
            Margin = new Thickness(0, 0, 12, 0), Name = "DeviceFilamentRfidColour",
        });
        var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
        names.Children.Add(new TextBlock { Text = "#" + initialColor[..6], FontSize = 14, FontWeight = FontWeight.SemiBold, Foreground = Grey700 });
        names.Children.Add(new TextBlock
        {
            Name = "DeviceFilamentRfidName", FontSize = 14, Foreground = Grey900, TextTrimming = TextTrimming.CharacterEllipsis,
            Text = string.Join(' ', new[] { f.Vendor, f.Type, f.SubType }.Where(x => !string.IsNullOrWhiteSpace(x))),
        });
        Grid.SetColumn(names, 1); top.Children.Add(names);
        var info = new StackPanel { Spacing = 8 };
        info.Children.Add(Small(LocalText.Get("Official filament is identified by its tag and cannot be edited."), "DeviceFilamentRfidNote"));
        if (request.Nozzle is { } d) info.Children.Add(Small(Format("Nozzle: {0} mm", d.ToString("0.##", CultureInfo.InvariantCulture)), "DeviceFilamentNozzle"));
        if (CalibrationLine() is { } state) info.Children.Add(state);
        return new StackPanel
        {
            Children =
            {
                top,
                new Border { Margin = new Thickness(0, 16, 0, 0), CornerRadius = new CornerRadius(10), Background = Grey200, Padding = new Thickness(16, 14), Child = info },
            },
        };
    }

    private Flyout CustomColourFlyout()
    {
        var hex = new TextBox { Name = "DeviceFilamentCustomHex", Watermark = "#RRGGBB", MaxLength = 7, Width = 120, FontSize = 13 };
        var sliders = new Slider[3];
        var panel = new StackPanel { Spacing = 6, Width = 220 };
        panel.Children.Add(new TextBlock { Text = LocalText.Get("Custom Color"), FontWeight = FontWeight.SemiBold, Foreground = Grey900 });
        panel.Children.Add(hex);
        bool changing = false;
        for (var i = 0; i < 3; i++)
        {
            var s = sliders[i] = new Slider { Minimum = 0, Maximum = 255, TickFrequency = 1, IsSnapToTickEnabled = true, Name = "DeviceFilamentCustom" + "RGB"[i] };
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("16,*") };
            row.Children.Add(new TextBlock { Text = "RGB"[i].ToString(), VerticalAlignment = VerticalAlignment.Center, Foreground = Grey700 });
            Grid.SetColumn(s, 1); row.Children.Add(s);
            panel.Children.Add(row);
            s.ValueChanged += (_, _) =>
            {
                if (changing || sliders.Any(x => x is null)) return;
                changing = true;
                hex.Text = "#" + ((byte)sliders[0].Value).ToString("X2", CultureInfo.InvariantCulture) + ((byte)sliders[1].Value).ToString("X2", CultureInfo.InvariantCulture)
                    + ((byte)sliders[2].Value).ToString("X2", CultureInfo.InvariantCulture);
                changing = false;
            };
        }
        var flyout = new Flyout { Content = panel };
        var ok = DialogButton("DeviceFilamentCustomOk", LocalText.Get("OK"), primary: true);
        ok.HorizontalAlignment = HorizontalAlignment.Right;
        ok.Click += (_, _) => { if (Rgba(hex.Text) is { } c) { SetColour(c); flyout.Hide(); } };
        panel.Children.Add(ok);
        hex.TextChanged += (_, _) =>
        {
            if (changing || Rgba(hex.Text) is not { } c) return;
            changing = true;
            for (var i = 0; i < 3; i++) sliders[i].Value = int.Parse(c.Substring(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            changing = false;
        };
        flyout.Opened += (_, _) => hex.Text = "#" + color[..6];
        return flyout;
    }

    private async Task PickAsync()
    {
        if (OpenPicker is not null) return;
        var picker = new DeviceFilamentPicker(request.User, request.System, selected);
        OpenPicker = picker;
        try
        {
            var chosen = await (PickerHost ?? (async p => { DialogChrome.Apply(p.Window); await p.Window.ShowDialog(Window); return await p.Result; }))(picker);
            if (chosen is not null && chosen.Name != selected?.Name)
            {
                selected = chosen;
                KBox.Text = ""; shownK = null;
                ShowPreset();
                Refresh();
            }
        }
        finally { OpenPicker = null; }
    }

    private void ShowPreset()
    {
        var f = request.Filament;
        presetText.Text = selected?.Name ?? (f?.Present == true ? string.Join(' ', new[] { f.Vendor, f.Type, f.SubType }.Where(x => !string.IsNullOrWhiteSpace(x))) : "");
        KBox.IsEnabled = selected is not null;
        if (selected?.PressureAdvance is { } k && string.IsNullOrEmpty(KBox.Text)) KBox.Text = shownK = k.ToString("R", CultureInfo.InvariantCulture);
    }

    private void SetColour(string rgba)
    {
        color = rgba;
        ShowColour();
        Refresh();
    }

    private void ShowColour()
    {
        swatch.Fill = new SolidColorBrush(Color.Parse("#" + color[..6]));
        colourText.Text = "#" + color[..6];
        foreach (var b in paletteButtons)
        {
            bool on = b.Name == "DeviceFilamentSwatch_" + color[..6];
            if (b.Content is Ellipse e) { e.Stroke = on ? ShellStyles.Accent : ThemePalette.Brush("#C4C8C8"); e.StrokeThickness = on ? 2 : 1; }
        }
    }

    internal FilamentSetting? PendingSetting()
    {
        bool presetChanged = selected is not null && selected.Name != request.Current?.Name;
        bool colourChanged = !string.Equals(color, initialColor, StringComparison.OrdinalIgnoreCase);
        if (presetChanged) return DeviceFilamentPresets.Setting(selected!, color, FilamentCatalog.SeriesOf);
        if (!colourChanged) return null;
        var f = request.Filament;
        return new FilamentSetting(f?.Vendor ?? "", f?.Type ?? "", f?.SubType ?? "", color);
    }

    private void Refresh()
    {
        if (request.Filament is { Present: true, Official: true }) { tip.IsVisible = false; Confirm.IsEnabled = false; return; }
        var lines = new List<string>();
        bool allowed = true;
        var pending = PendingSetting();
        var probe = pending ?? (request.Filament is { } f ? new FilamentSetting(f.Vendor ?? "", f.Type ?? "", f.SubType ?? "", color) : null);
        if (probe is not null && request.Gate(probe) is { Allowed: false } refused)
        {
            if (pending is not null) allowed = false;
            lines.Add(refused.Refusal == GateRefusal.InvalidValue && pending is not null
                ? LocalText.Get("The name of this preset cannot be written to the printer.") : DeviceControlPanel.RefusalText(refused.Refusal));
        }
        if (!DeviceFilamentPresets.ParseK(KBox.Text).Valid) lines.Add(KRangeText());
        if (request.Printing) lines.Add(LocalText.Get("Changing it during a print makes the printer use the default K for this head."));
        tip.Text = string.Join("\n", lines.Where(l => l.Length != 0).Distinct());
        tip.IsVisible = tip.Text.Length != 0;
        // An empty head (or none reported) takes no settings: Confirm stays grey, the reason is shown.
        Confirm.IsEnabled = allowed && request.Filament?.Present == true;
    }

    /// <summary>The range message, its two %.1f filled in order.</summary>
    internal static string KRangeText()
    {
        var text = LocalText.Get("Please input a valid value (K in %.1f~%.1f)");
        foreach (var v in new[] { DeviceFilamentPresets.MinimumK, DeviceFilamentPresets.MaximumK })
        {
            var at = text.IndexOf("%.1f", StringComparison.Ordinal);
            if (at >= 0) text = text[..at] + v.ToString("0.0", CultureInfo.InvariantCulture) + text[(at + 4)..];
        }
        return text;
    }

    private string? shownK;

    private void OnConfirm()
    {
        if (!Confirm.IsEnabled || !Confirm.IsVisible) return;
        var (valid, k) = DeviceFilamentPresets.ParseK(KBox.Text);
        if (!valid) { tip.Text = KRangeText(); tip.IsVisible = true; return; }
        var pending = PendingSetting();
        if (pending is not null && !request.Gate(pending).Allowed) { Refresh(); return; }
        // The preset's own K shown and left as is: nothing to save (pressing OK never turns a preset into a "K set" copy).
        double? save = selected is not null && KBox.Text != shownK && DeviceFilamentPresets.KNeedsSave(selected, k) ? k : null;
        result.TrySetResult(new(selected, pending, save));
        Window.Close();
    }

    // ---- look ----

    private static TextBlock Title(string text) => new() { Text = text, FontSize = 14, FontWeight = FontWeight.SemiBold, Foreground = Grey800 };
    private static TextBlock Small(string text, string name) => new() { Text = text, Name = name, FontSize = 12, Foreground = Grey700, TextWrapping = TextWrapping.Wrap };
    private static string Format(string source, params object[] args) => string.Format(CultureInfo.CurrentCulture, LocalText.Get(source), args);

    /// <summary>A 25 px colour circle; the circle is the button's content so the hover look does not cover the colour.</summary>
    private static Button Chip(string name, IBrush fill)
    {
        var b = new Button
        {
            Name = name, Width = 27, Height = 27, MinWidth = 0, MinHeight = 0, Padding = new Thickness(0), BorderThickness = new Thickness(0),
            Margin = new Thickness(2), CornerRadius = new CornerRadius(13.5), HorizontalAlignment = HorizontalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = new Ellipse { Width = 25, Height = 25, Fill = fill, Stroke = ThemePalette.Brush("#C4C8C8"), StrokeThickness = 1 },
        };
        b.Classes.Add("devfil-chip");
        return b;
    }

    /// <summary>90 x 24, corner 12; the main button in the app's orange (Bambu: green), others white.</summary>
    internal static Button DialogButton(string name, string text, bool primary)
    {
        var b = new Button
        {
            Name = name, Content = text, MinWidth = 90, MinHeight = 24, Padding = new Thickness(14, 3), CornerRadius = new CornerRadius(12), FontSize = 13,
            BorderThickness = new Thickness(1), HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
        };
        b.Classes.Add(primary ? "devfil-primary" : "devfil-gray");
        return b;
    }

    /// <summary>Normal / hover / pressed / disabled looks of the buttons. The colours are the light ones; <see cref="ThemePalette.Brush"/>
    /// gives their dark counterparts, so the white boxes and grey buttons follow dark mode. The orange button's text stays white in
    /// both modes.</summary>
    internal static void AddButtonStyles(Window window)
    {
        static IBrush Themed(string value) => value switch { "Transparent" => Brushes.Transparent, "#FFF0E5" => ShellStyles.AccentSoft, _ => ThemePalette.Brush(value) };
        IBrush white = ThemePalette.Brush("#FFFFFE", "#FFFFFE");
        void Look(string cls, string? pseudo, string background, string border, string foreground)
        {
            Selector Self(Selector? s) { var x = s.OfType<Button>().Class(cls); return pseudo is null ? x : x.Class(pseudo); }
            IBrush bg = Themed(background), bd = Themed(border), fg = foreground == "#FFFFFE" ? white : Themed(foreground);
            window.Styles.Add(new Style(s => Self(s))
            { Setters = { new Setter(TemplatedControl.BackgroundProperty, bg), new Setter(TemplatedControl.BorderBrushProperty, bd),
                new Setter(TemplatedControl.ForegroundProperty, fg) } });
            window.Styles.Add(new Style(s => Self(s).Template().OfType<ContentPresenter>().Name("PART_ContentPresenter"))
            { Setters = { new Setter(ContentPresenter.BackgroundProperty, bg), new Setter(ContentPresenter.BorderBrushProperty, bd),
                new Setter(ContentPresenter.ForegroundProperty, fg) } });
        }
        Look("devfil-primary", null, "#FF6B1C", "#FF6B1C", "#FFFFFE");
        Look("devfil-primary", ":pointerover", "#FF8F38", "#FF8F38", "#FFFFFE");
        Look("devfil-primary", ":pressed", "#E85A10", "#E85A10", "#FFFFFE");
        Look("devfil-primary", ":disabled", "#CECECE", "#CECECE", "#FFFFFE");
        Look("devfil-gray", null, "#FFFFFF", "#262E30", "#262E30");
        Look("devfil-gray", ":pointerover", "#EEEEEE", "#262E30", "#262E30");
        Look("devfil-gray", ":pressed", "#CECECE", "#262E30", "#262E30");
        Look("devfil-gray", ":disabled", "#FFFFFF", "#AEAEAE", "#AEAEAE");
        Look("devfil-chip", null, "Transparent", "Transparent", "#262E30");
        Look("devfil-chip", ":pointerover", "#E6E6E6", "Transparent", "#262E30");
        Look("devfil-chip", ":pressed", "#DCDCDC", "Transparent", "#262E30");
        Look("devfil-row", ":pointerover", "#F5F5F5", "Transparent", "#262E30");
        Look("devfil-row", ":pressed", "#FFF0E5", "Transparent", "#262E30");
        Look("devfil-tab", ":pointerover", "#FFFFFF", "#FFFFFF", "#262E30");
        Look("devfil-tab", ":pressed", "#FFFFFF", "#FFFFFF", "#262E30");
        Look("devfil-chipbar", ":pointerover", "#F0F0F0", "#FF6B1C", "#262E30");
        Look("devfil-box", null, "#FFFFFF", "#DBDBDB", "#262E30");
        Look("devfil-box", ":pointerover", "#FFFFFF", "#FF6B1C", "#262E30");
        Look("devfil-box", ":disabled", "#F0F0F1", "#DBDBDB", "#AEAEAE");
    }

    internal static string? Rgba(string? value)
    {
        var hex = (value ?? "").Trim().TrimStart('#').ToUpperInvariant();
        if (hex.Length == 6) hex += "FF";
        return hex.Length == 8 && hex.All(char.IsAsciiHexDigit) ? hex : null;
    }
}
