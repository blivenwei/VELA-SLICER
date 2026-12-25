using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Vela.Application;
using Vela.Application.Decals;
using Vela.Application.TextTool;
using Vela.Contracts;
namespace Vela.Desktop;

// The text tool's panel, top to bottom as Bambu's GLGizmoText::on_render_input_window (2466-3048): text box, font, size with Bold /
// Italic, character and line gap, alignment, the "Advanced settings" fold (boldness, skew), thickness, embedded depth, angle, mode,
// operation and the warnings. Compact like Bambu's ImGui window (owner 12-08): one-line (24 DIP) boxes and drop-downs with thin borders,
// tight rows, the label column as wide as the longest label of the language and a fixed field column (Bambu label_col + field_w,
// 2508-2520), so English grows the panel instead of clipping. Hung under the toolbar icon (D-CUT-002).
public sealed partial class MainWindow
{
    private Border? textPanel;
    private bool textFilling, textAdvanced;
    private readonly List<Action> textRefreshers = [];
    private TextBlock? textWarningText;
    /// <summary>The field column (Bambu field_w at its 365 px floor) and the one-line height of boxes and drop-downs.</summary>
    private const double TextFieldWidth = 200, TextLineHeight = 24;
    private static readonly IBrush TextStrip = ThemePalette.Brush("#F8F8F8", "#3E3E45");
    private static readonly IBrush TextToggleOn = ThemePalette.Brush("#E6E6E6", "#54545A");
    private static readonly IBrush TextGreen = new SolidColorBrush(Color.FromRgb(0, 174, 66));
    private static readonly IBrush TextWarningInk = new SolidColorBrush(Color.FromRgb(241, 117, 78));

    private static string TextFailure(ErrorCode code, string? message) => string.IsNullOrWhiteSpace(message) ? code.ToString() : LocalText.Get(message);

    /// <summary>Bambu's print-volume ceiling for size, thickness and embedded depth (current_print_volume_max_extent).</summary>
    private double TextPrintVolumeMax()
    {
        var area = EditorSession.PrintableArea(editor.Document.Snapshot().ConfigurationJson);
        return Math.Max(TextParams.ThicknessMin, area is { } a ? Math.Max(a.MaxX - a.MinX, a.MaxY - a.MinY) : 300);
    }

    private Control CreateTextToolLayer()
    {
        EnsureTextPanel();
        return AnchoredToolPanelLayer("TextToolLayer", textPanel!, () => textToolButton);
    }

    private void EnsureTextPanel()
    {
        if (textPanel is not null) return;
        var body = new StackPanel { Name = "TextToolBody", Spacing = 6 };
        Grid.SetIsSharedSizeScope(body, true);
        textPanel = new Border { Name = "TextToolPanel", Child = body, Background = ShellStyles.Surface, BorderBrush = ShellStyles.Outline,
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(14, 12),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, IsVisible = false };
        TextElement.SetFontSize(textPanel, GizmoFontSize);
        TextElement.SetForeground(textPanel, ShellStyles.Ink);
        CompactTextStyles(textPanel.Styles);
        // Bambu builds its panel again after a language switch: the texts are read again
        LocalText.Current.Changed += () => Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (textPanel?.IsVisible == true) { FillTextPanel(); RefreshTextFontButton(); } });

        // 1. the text
        var box = new TextBox { Name = "TextToolText", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 56, MaxHeight = 110, FontSize = GizmoFontSize * 1.2, Padding = new Thickness(6, 4) };
        textTextBox = box;
        // TextChanging, not TextChanged: that one is raised after the new text was drawn, when textFilling is over, so filling the panel
        // would count as a change and the text would be generated again
        box.TextChanging += (_, _) => { if (textFilling) return; textValues = textValues with { Text = box.Text ?? "" }; ScheduleTextSend(); };
        textRefreshers.Add(() => { if (box.Text != textValues.Text) box.Text = textValues.Text; });
        body.Children.Add(box);
        body.Children.Add(TextSeparator());

        // 2. font
        // one row per family with a preview, a search box on top (MainWindow.TextToolFontList.cs)
        var font = BuildTextFontList(body);
        body.Children.Add(TextRow(("Font"), font));

        // 3. size, Bold, Italic (Bambu: no caption, under the font's field)
        var size = TextNumber("TextToolSize", TextParams.SizeMin, 0, "0", v => textValues = textValues with { Size = v }, () => textValues.Size);
        size.Width = 78;
        ToolTip.SetTip(size, TT("Font size"));
        var bold = TextIconToggle("TextToolBold", "text_B", TT("Bold"), () => textValues.Bold, on => textValues = textValues.WithBold(on, textMetrics));
        var italic = TextIconToggle("TextToolItalic", "text_T", TT("Italic"), () => textValues.Italic, on => textValues = textValues.WithItalic(on));
        textRefreshers.Add(() => size.Maximum = (decimal)TextPrintVolumeMax());
        body.Children.Add(TextRow("", new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { size, new Border { Width = 8 }, bold, italic } }));

        // 4. character gap, line gap
        var gap = TextNumber("TextToolCharGap", TextParams.TextGapMin, TextParams.TextGapMax, "0.00", v => textValues = textValues with { TextGap = v }, () => textValues.TextGap);
        var line = TextNumber("TextToolLineGap", -10, 10, "0.00", v => textValues = textValues with { LineGapMm = v }, () => textValues.LineGapMm);
        gap.Width = line.Width = 70;
        textRefreshers.Add(() =>
        {
            if (textMetrics is not { LineHeightMm: > 0 } m) return;
            var (lo, hi) = TextToolValues.LineGapRange(m.LineHeightMm);
            line.Minimum = (decimal)lo; line.Maximum = (decimal)hi;
        });
        body.Children.Add(TextRow("", new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children =
        {
            TextIcon("text_char_gap", TT("Text Gap")), gap, new Border { Width = 8 }, TextIcon("text_line_gap", TT("Line Gap")), line,
        } }));

        // 5. alignment
        var aligns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Background = TextStrip, Height = TextLineHeight };
        foreach (var (value, icon, tip) in new[] { ("left", "align_horizontal_left", "Align left"), ("center", "align_horizontal_center", "Align center horizontally"),
            ("right", "align_horizontal_right", "Align right") })
            aligns.Children.Add(TextAlignToggle("TextToolAlign_" + value, icon, TT(tip), () => textValues.Align == value, () => textValues = textValues with { Align = value }));
        body.Children.Add(TextRow(("Alignment"), aligns));

        // 6. advanced
        var advancedIcon = new ContentControl { Content = new ShellIcon("texte_collapse", 14, null) };
        var advanced = new Button { Name = "TextToolAdvanced", Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0, 4, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { new TextBlock { Text = TT("Advanced settings"), Foreground = TextGreen, Name = "TextToolAdvancedText" }, advancedIcon } } };
        textRefreshers.Add(() => { if (advanced.Content is StackPanel { Children: [TextBlock caption, ..] }) caption.Text = TT("Advanced settings"); });
        var advancedBody = new StackPanel { Spacing = 6 };
        advanced.Click += (_, _) => { textAdvanced = !textAdvanced; FillTextPanel(); };
        textRefreshers.Add(() => { advancedBody.IsVisible = textAdvanced; advancedIcon.Content = new ShellIcon(textAdvanced ? "text_expand" : "texte_collapse", 14, null); });
        var boldness = TextSlider("TextToolBoldness", -100, 500, "0", v => textValues = textValues with { Boldness = v }, () => textValues.Boldness ?? 0, out var boldnessSlider, out var boldnessBox);
        textRefreshers.Add(() =>
        {
            if (textMetrics is not { } m) return;
            var (lo, hi) = TextToolValues.BoldnessRange(m.Ascent);
            boldnessSlider.Minimum = lo; boldnessSlider.Maximum = hi; boldnessBox.Minimum = (decimal)lo; boldnessBox.Maximum = (decimal)hi;
        });
        var skew = TextSlider("TextToolSkew", -1, 1, "0.0", v => textValues = textValues with { Skew = v }, () => textValues.Skew ?? 0, out _, out _);
        advancedBody.Children.Add(TextRow(("Boldness"), boldness));
        advancedBody.Children.Add(TextRow(("Skew"), skew));
        body.Children.Add(advanced);
        body.Children.Add(advancedBody);
        body.Children.Add(TextSeparator());

        // 7-9. thickness, embedded depth, angle
        var thickness = TextSlider("TextToolThickness", TextParams.ThicknessMin, 300, "0.00", v => textValues = textValues with { Thickness = v }, () => textValues.Thickness, out var thickSlider, out var thickBox);
        var depth = TextSlider("TextToolDepth", 0, 300, "0.00", v => textValues = textValues with { EmbeddedDepth = v }, () => textValues.EmbeddedDepth, out var depthSlider, out var depthBox);
        textRefreshers.Add(() =>
        {
            var max = TextPrintVolumeMax();
            thickSlider.Maximum = depthSlider.Maximum = max; thickBox.Maximum = depthBox.Maximum = (decimal)max;
        });
        var angle = TextSlider("TextToolAngle", -180, 180, "0.00", v => textValues = textValues with { Angle = v }, () => textValues.Angle, out var angleSlider, out var angleBox);
        angleBox.InnerRightContent = new TextBlock { Text = "\u00B0", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) };
        ToolTip.SetTip(angleSlider, TT("Rotate the text counterclockwise."));
        var depthRow = TextRow(("Embedded depth"), depth);
        body.Children.Add(TextRow(("Thickness"), thickness));
        body.Children.Add(depthRow);
        body.Children.Add(TextRow(("Angle"), angle));

        // 10. mode
        var mode = new ComboBox { Name = "TextToolMode", HorizontalAlignment = HorizontalAlignment.Stretch, Height = TextLineHeight };
        var modeRow = TextRow(("Mode"), mode);
        mode.SelectionChanged += (_, _) =>
        {
            if (textFilling || mode.SelectedIndex < 0) return;
            var modes = TextToolValues.Modes(textHitMesh);
            if (mode.SelectedIndex >= modes.Length || modes[mode.SelectedIndex] == textValues.SurfaceType) return;
            textValues = textValues with { SurfaceType = modes[mode.SelectedIndex] };
            textDebounce?.Stop(); _ = SendTextAsync();
        };
        textRefreshers.Add(() =>
        {
            string[] names = [TT("Not surround"), TT("Surround surface"), TT("Surround") + "+" + TT("Horizontal"), TT("Surround projection by character")];
            var modes = TextToolValues.Modes(textHitMesh);
            mode.ItemsSource = modes.Select(m => names[m]).ToArray();
            var at = Array.IndexOf(modes, textValues.SurfaceType);
            mode.SelectedIndex = at >= 0 ? at : 0;
            modeRow.IsVisible = depthRow.IsVisible = !textStandalone;
        });
        body.Children.Add(modeRow);

        // 11. operation
        var operation = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        var opSeparator = TextSeparator();
        string[] opNames = ["Part", "Cut", "Modifier"];
        string[] opTips = ["Click to change text into object part.", "Click to change part type into negative volume.", "Click to change part type into modifier."];
        var radios = new RadioButton[3];
        for (var k = 0; k < 3; k++)
        {
            var type = k;
            var radio = radios[k] = new RadioButton { Name = "TextToolOperation" + k, GroupName = "TextToolOperation", Content = TT(opNames[k]) };
            ToolTip.SetTip(radio, TT(opTips[k]));
            var at = k;
            textRefreshers.Add(() => { radio.Content = TT(opNames[at]); ToolTip.SetTip(radio, TT(opTips[at])); });
            radio.IsCheckedChanged += (_, _) =>
            {
                if (textFilling || radio.IsChecked != true || textValues.VolumeType == type) return;
                textValues = textValues with { VolumeType = type };
                textDebounce?.Stop(); _ = SendTextAsync();
            };
            operation.Children.Add(radio);
        }
        var opRow = TextRow(("Operation"), operation);
        textRefreshers.Add(() =>
        {
            for (var k = 0; k < 3; k++) radios[k].IsChecked = textValues.VolumeType == k;
            opRow.IsVisible = opSeparator.IsVisible = !textStandalone;
        });
        body.Children.Add(opSeparator);
        body.Children.Add(opRow);

        // 12. warnings
        textWarningText = new TextBlock { Name = "TextToolWarning", TextWrapping = TextWrapping.Wrap, Foreground = TextWarningInk };
        body.Children.Add(textWarningText);
        textRefreshers.Add(() =>
        {
            var lines = new List<string>();
            if (textWarning is { } w) lines.Add(w);
            if (textFontMissing) lines.Add(TT("Warning: Due to font upgrades, previous font may not necessarily be replaced successfully. Please modify the font."));
            if (!textStandalone && textHitMesh < 0 && textVolumeId != 0)
                lines.Add(TT("Warning") + ": " + TT("Detected that text did not adhere to mesh surface. Please manually drag yellow square to mesh surface that needs to be adhered."));
            textWarningText.Text = string.Join("\n", lines);
            textWarningText.IsVisible = lines.Count > 0;
        });
        textPanel.KeyDown += (_, e) => { if (e.Key == Key.Escape && e.Source is TextBox) { CloseTextTool(); e.Handled = true; } };
    }

    private void FillTextPanel()
    {
        if (textPanel is null) return;
        textFilling = true;
        try { foreach (var refresh in textRefreshers) refresh(); }
        finally { textFilling = false; }
    }

    /// <summary>A row: <paramref name="label"/> (an English source text, translated now and again after a language switch) and its field.</summary>
    private Grid TextRow(string label, Control field)
    {
        var grid = new Grid { MinHeight = TextLineHeight };
        grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto) { SharedSizeGroup = "TextLabel" });
        grid.ColumnDefinitions.Add(new ColumnDefinition(TextFieldWidth, GridUnitType.Pixel));
        var caption = new TextBlock { Text = label.Length == 0 ? "" : TT(label), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        if (label.Length > 0) textRefreshers.Add(() => caption.Text = TT(label));
        grid.Children.Add(caption);
        Grid.SetColumn(field, 1); grid.Children.Add(field);
        return grid;
    }

    private static Control TextIcon(string icon, string tip)
    {
        var image = new ShellIcon(icon, 16, null) { VerticalAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(image, tip);
        return image;
    }

    /// <summary>Bambu's B / T chips: a flat 20 DIP square, a light grey fill while on (GLGizmoText.cpp 2690–2741).</summary>
    private Button TextIconToggle(string name, string icon, string tip, Func<bool> isOn, Action<bool> set)
    {
        var button = new Button { Name = name, Width = 22, Height = 22, Padding = new Thickness(1), Content = new ShellIcon(icon, 20, null), VerticalAlignment = VerticalAlignment.Center,
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(2) };
        ToolTip.SetTip(button, tip);
        button.Click += (_, _) => { if (textFilling) return; set(!isOn()); FillTextPanel(); ScheduleTextSend(); };
        textRefreshers.Add(() => { var on = isOn(); button.Background = on ? TextToggleOn : Brushes.Transparent; button.BorderThickness = new Thickness(on ? 1 : 0); button.BorderBrush = ShellStyles.Outline; });
        return button;
    }

    /// <summary>Bambu's alignment icons on the grey strip: grey while idle, the accent colour when chosen or under the pointer (Bambu: its
    /// green, GLGizmoText.cpp 2826–2872).</summary>
    private Button TextAlignToggle(string name, string icon, string tip, Func<bool> isOn, Action choose)
    {
        var idle = new ShellIcon(icon, 18, "path { fill: #8C8C8C; }");
        var on = new ShellIcon(icon, 18, "path { fill: #FF6B1C; }") { IsVisible = false };
        var button = new Button { Name = name, Width = 22, Height = 22, Padding = new Thickness(2), Content = new Panel { Children = { idle, on } },
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(button, tip);
        void Show() { var lit = isOn() || button.IsPointerOver; on.IsVisible = lit; idle.IsVisible = !lit; }
        button.PointerEntered += (_, _) => Show();
        button.PointerExited += (_, _) => Show();
        button.Click += (_, _) => { if (textFilling || isOn()) return; choose(); FillTextPanel(); ScheduleTextSend(); };
        textRefreshers.Add(Show);
        return button;
    }

    private static Border TextSeparator() => new() { Height = 1, Background = ShellStyles.Outline, Margin = new Thickness(-14, 4) };

    /// <summary>One-line boxes, Bambu's thin-bordered drop-down with the arrow on the left, its radio buttons and a thin slider.</summary>
    private static void CompactTextStyles(Styles styles)
    {
        styles.Add(new Style(x => x.OfType<NumericUpDown>())
        { Setters = { new Setter(Layoutable.HeightProperty, TextLineHeight), new Setter(Layoutable.MinHeightProperty, 0d), new Setter(TemplatedControl.PaddingProperty, new Thickness(0)),
            new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(2)), new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(1)) } });
        styles.Add(new Style(x => x.OfType<NumericUpDown>().Descendant().OfType<TextBox>())
        { Setters = { new Setter(Layoutable.MinHeightProperty, 0d), new Setter(TemplatedControl.PaddingProperty, new Thickness(5, 0)),
            new Setter(TextBox.VerticalContentAlignmentProperty, VerticalAlignment.Center) } });
        styles.Add(SettingsControls.ComboStyle(x => x.OfType<ComboBox>()));
        styles.Add(SettingsControls.RadioStyle(x => x.OfType<RadioButton>()));
        styles.Add(new Style(x => x.OfType<Slider>())
        { Setters = { new Setter(Layoutable.HeightProperty, TextLineHeight), new Setter(Layoutable.MinHeightProperty, 0d) } });
        styles.Add(new Style(x => x.OfType<Slider>().Descendant().OfType<Thumb>())
        { Setters = { new Setter(Layoutable.WidthProperty, 12d), new Setter(Layoutable.HeightProperty, 12d) } });
    }

    private NumericUpDown TextNumber(string name, double min, double max, string format, Action<double> set, Func<double> get)
    {
        var box = new NumericUpDown { Name = name, Minimum = (decimal)min, Maximum = max > min ? (decimal)max : decimal.MaxValue, FormatString = format,
            ShowButtonSpinner = false, Increment = 1, VerticalAlignment = VerticalAlignment.Center };
        box.ValueChanged += (_, _) => { if (textFilling || box.Value is not { } v) return; set((double)v); ScheduleTextSend(); };
        textRefreshers.Add(() => { var v = (decimal)get(); if (box.Value != v) box.Value = Math.Clamp(v, box.Minimum, box.Maximum); });
        return box;
    }

    /// <summary>Bambu's bbl_slider_float_style with its value box: the slider moves live and the text is generated on release; the box
    /// generates after the pause.</summary>
    private Control TextSlider(string name, double min, double max, string format, Action<double> set, Func<double> get, out Slider slider, out NumericUpDown box)
    {
        var s = slider = new Slider { Name = name + "Slider", Minimum = min, Maximum = max, VerticalAlignment = VerticalAlignment.Center, MinWidth = 80 };
        var b = box = TextNumber(name, min, max, format, set, get);
        b.Width = 64;
        s.AddHandler(PointerPressedEvent, (_, _) => textSliderHeld = true, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        s.AddHandler(PointerReleasedEvent, (_, _) => { textSliderHeld = false; ScheduleTextSend(); }, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        s.AddHandler(PointerCaptureLostEvent, (_, _) => { if (textSliderHeld) { textSliderHeld = false; ScheduleTextSend(); } }, RoutingStrategies.Bubble, handledEventsToo: true);
        s.ValueChanged += (_, _) =>
        {
            if (textFilling) return;
            set(s.Value);
            textFilling = true;
            try { b.Value = Math.Clamp((decimal)s.Value, b.Minimum, b.Maximum); }
            finally { textFilling = false; }
            ScheduleTextSend();
        };
        textRefreshers.Add(() => { var v = get(); if (Math.Abs(s.Value - v) > 1e-9) s.Value = Math.Clamp(v, s.Minimum, s.Maximum); });
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,10,Auto") };
        grid.Children.Add(s);
        Grid.SetColumn(b, 2); grid.Children.Add(b);
        return grid;
    }
}
