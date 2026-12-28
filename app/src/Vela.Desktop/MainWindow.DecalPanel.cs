using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Path = Avalonia.Controls.Shapes.Path;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Vela.Application.Decals;
using Vela.Contracts;
namespace Vela.Desktop;

// The text and shapes panel's layout: a card on the right of the view with a title row, the source tabs, the sections and a
// fixed bottom row. Only layout and wording live here; behaviour is in MainWindow.Decal.cs (DecalEditable guard, quiet timer,
// close decision, validation).
public sealed partial class MainWindow
{
    private const string DecalPanelContext = "Decal panel";
    private const double DecalPanelWidth = 400, DecalIndent = 30;
    private const double DecalPanelMin = DecalContentMin + 32;
    private static readonly IBrush DecalInk = ThemePalette.Brush("#2B2B2B"), DecalMuted = ThemePalette.Brush("#8C9096"), DecalDivider = ThemePalette.Brush("#ECECEC"),
        DecalDanger = ThemePalette.Brush("#D93025"), DecalTabStrip = ThemePalette.Brush("#F4F4F5");

    private TextBlock? decalTitleEnglish, decalGapNote;
    private Button? decalTabText, decalTabShapes;
    private readonly Dictionary<string, Button> decalAlignButtons = [];
    private readonly Dictionary<string, Border> decalEffectRows = [];
    private readonly Dictionary<string, TextBlock> decalRowLabels = [];
    private DecalFold? decalPlacementFold;
    private DecalFontMetrics? decalGapMetrics;

    /// <summary>Re-applies every piece of the panel's fixed wording when the interface language changes.</summary>
    private readonly List<Action> decalLanguage = [];

    private T DecalLoc<T>(T target, Action<T> apply)
    {
        apply(target);
        decalLanguage.Add(() => apply(target));
        return target;
    }

    private void RefreshDecalPanelLanguage()
    {
        var was = decalLoading;
        decalLoading = true;
        try { foreach (var apply in decalLanguage) apply(); }
        finally { decalLoading = was; }
        if (decalOpen) FillDecalPanel();
    }

    private static string DT(string source)
    {
        var own = LocalText.Get(source, DecalPanelContext);
        return own != source ? own : LocalText.Get(source);
    }

    private static string DecalBilingualText(string source)
    {
        var text = DT(source);
        return text == source ? source : text + " (" + source + ")";
    }

    private StackPanel DecalBilingual(string source, double size, FontWeight weight, IBrush? ink = null)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, VerticalAlignment = VerticalAlignment.Center };
        var main = new TextBlock { FontSize = size, FontWeight = weight, Foreground = ink ?? DecalInk, VerticalAlignment = VerticalAlignment.Center };
        var english = new TextBlock { Text = source, FontSize = Math.Max(11, size - 1.5), Foreground = DecalMuted, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(main); row.Children.Add(english);
        DecalLoc(row, _ => { main.Text = DT(source); english.IsVisible = main.Text != source; });
        return row;
    }

    private static Path DecalIcon(string data, double size = 20, IBrush? stroke = null, double thickness = 1.6, IBrush? fill = null) => new()
    {
        Data = Geometry.Parse(data), Stroke = stroke ?? ShellStyles.Accent, StrokeThickness = thickness, Fill = fill, Width = size, Height = size,
        Stretch = Stretch.Uniform, StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
    };

    private const string IconTitleT = "M4,4 L20,4 L20,7 M4,4 L4,7 M12,4 L12,20 M8.5,20 L15.5,20";
    private const string IconContent = "M6,3 L14.5,3 L19,7.5 L19,21 L6,21 Z M14.5,3 L14.5,7.5 L19,7.5 M9,11.5 L16,11.5 M9,15 L16,15 M9,18.5 L13,18.5";
    private const string IconLayout = "M4,6 L5.5,6 M9,6 L20,6 M4,12 L5.5,12 M9,12 L20,12 M4,18 L5.5,18 M9,18 L20,18";
    private const string IconEffect = "M12,3 L21,8 L12,13 L3,8 Z M3,12.5 L12,17.5 L21,12.5 M3,16.5 L12,21.5 L21,16.5";
    private const string IconShape = "M12,2.5 L20.5,7 L20.5,17 L12,21.5 L3.5,17 L3.5,7 Z M3.5,7 L12,11.5 L20.5,7 M12,11.5 L12,21.5";
    private const string IconPlacement = "M12,4 A8,8 0 1 1 11.99,4 Z M12,1.5 L12,7 M12,17 L12,22.5 M1.5,12 L7,12 M17,12 L22.5,12";
    private const string IconShapes = "M3,21 L8.5,11 L14,21 Z M15,3 L21,3 L21,9 L15,9 Z M7,3.5 A3.5,3.5 0 1 1 6.99,3.5 Z M17,13 A4,4 0 1 1 16.99,13 Z";
    private const string IconUpload = "M12,15 L12,3.5 M7,8.5 L12,3.5 L17,8.5 M4,13.5 L4,20 L20,20 L20,13.5";
    private const string IconInfo = "M12,3 A9,9 0 1 1 11.99,3 Z M12,10.5 L12,16.5 M12,7.2 L12,7.4";
    private const string IconChevron = "M6,9 L12,15 L18,9";

    private Grid DecalSection(Control icon, string source)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions($"{DecalIndent},*"), Margin = new Thickness(0, 10, 0, 6) };
        icon.HorizontalAlignment = HorizontalAlignment.Left;
        grid.Children.Add(icon);
        AddAt(grid, DecalBilingual(source, 14, FontWeight.SemiBold), column: 1);
        return grid;
    }

    private static Control DecalSeparator() => new Border { Height = 1, Background = DecalDivider, Margin = new Thickness(0, 10, 0, 0) };

    /// <summary>A labelled row under a section. It adapts to the panel's width: the label and the control share the row up to the
    /// drawn widths (<paramref name="labelWidth"/>, and <paramref name="controlWidth"/> when given); narrower, both shrink, the
    /// label wraps (its full text on hover) down to <see cref="DecalLabelMin"/> and the control keeps at least
    /// <see cref="DecalControlMin"/>; below that the panel scrolls sideways.</summary>
    private Grid DecalRow(string name, string label, Control control, double labelWidth = 128, double controlWidth = double.NaN)
    {
        var row = new Grid { Name = name, Margin = new Thickness(DecalIndent, 3, 0, 3), ColumnDefinitions =
        {
            new ColumnDefinition(1000, GridUnitType.Star) { MaxWidth = labelWidth, MinWidth = DecalLabelMin },
            new ColumnDefinition(1000, GridUnitType.Star) { MaxWidth = double.IsNaN(controlWidth) ? double.PositiveInfinity : controlWidth, MinWidth = Math.Max(DecalControlMin, control.MinWidth) },
            new ColumnDefinition(1, GridUnitType.Star),
        } };
        var text = DecalLoc(new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Foreground = DecalInk, Margin = new Thickness(0, 0, 8, 0) },
            t => { t.Text = DT(label); ToolTip.SetTip(t, t.Text); });
        row.Children.Add(text);
        control.MinWidth = 0;
        if (control is not StackPanel) control.HorizontalAlignment = HorizontalAlignment.Stretch;
        else control.HorizontalAlignment = HorizontalAlignment.Left;
        AddAt(row, control, column: 1);
        return row;
    }

    private const double DecalLabelMin = 52, DecalControlMin = 90;
    private const double DecalAlignWidth = 162;
    private const double DecalContentMin = DecalIndent + DecalLabelMin + DecalAlignWidth;

    private void SetDecalRowLabel(string key, string text) { decalRowLabels[key].Text = text; ToolTip.SetTip(decalRowLabels[key], text); }

    private sealed class DecalFold
    {
        private readonly Path chevron;
        public StackPanel Root { get; }
        public StackPanel Body { get; }
        public DecalFold(string name, Control title, double indent, bool open)
        {
            chevron = DecalIcon(IconChevron, 12, DecalInk, 2);
            var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            header.Children.Add(chevron);
            header.Children.Add(title);
            var toggle = new Button { Name = name + "Header", Content = header, Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                Padding = new Thickness(0, 4), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(indent, 4, 0, 2), Cursor = new Cursor(StandardCursorType.Hand) };
            toggle.Classes.Add("decal-flat");
            Body = new StackPanel { Name = name, Spacing = 0 };
            Root = new StackPanel { Name = name + "Fold" };
            Root.Children.Add(toggle); Root.Children.Add(Body);
            toggle.Click += (_, _) => { IsExpanded = !IsExpanded; Toggled?.Invoke(); };
            IsExpanded = open;
        }
        public event Action? Toggled;
        public bool IsExpanded
        {
            get => Body.IsVisible;
            set { Body.IsVisible = value; chevron.RenderTransform = value ? null : new RotateTransform(-90); }
        }
    }

    private static Path DecalFace(string fill, params double[] xy)
    {
        var data = "M" + string.Join(" L", Enumerable.Range(0, xy.Length / 2).Select(i => FormattableString.Invariant($"{xy[2 * i]},{xy[2 * i + 1]}"))) + " Z";
        return new Path { Data = Geometry.Parse(data), Fill = Brush.Parse(fill) };
    }

    private static Control DecalEffectPicture(string effect)
    {
        var canvas = new Canvas { Width = 62, Height = 24, VerticalAlignment = VerticalAlignment.Center };
        canvas.Children.Add(DecalFace("#D9D9D9", 10, 8, 60, 8, 52, 16, 2, 16));
        canvas.Children.Add(DecalFace("#BDBDBD", 2, 16, 52, 16, 52, 21, 2, 21));
        canvas.Children.Add(DecalFace("#A3A3A3", 52, 16, 60, 8, 60, 13, 52, 21));
        double[] Footprint(double up) => [20, 9 - up, 48, 9 - up, 44, 14 - up, 16, 14 - up];
        void Block(double up)
        {
            canvas.Children.Add(DecalFace("#FF6B1C", 16, 14 - up, 44, 14 - up, 44, 14, 16, 14));
            canvas.Children.Add(DecalFace("#D9550F", 44, 14 - up, 48, 9 - up, 48, 9, 44, 14));
            canvas.Children.Add(DecalFace("#FF8E4D", Footprint(up)));
        }
        switch (effect)
        {
            case DecalProtocol.Raise: Block(4); break;
            case DecalProtocol.Engrave:
                canvas.Children.Add(DecalFace("#8E8E8E", Footprint(0)));
                canvas.Children.Add(DecalFace("#5F5F5F", 20, 9, 48, 9, 47, 10.5, 19, 10.5));
                break;
            case DecalProtocol.Paint: canvas.Children.Add(DecalFace("#FF6B1C", Footprint(0))); break;
            case DecalProtocol.Inlay:
                canvas.Children.Add(DecalFace("#B84A0B", 18.5, 8.3, 49.5, 8.3, 45, 14.7, 14.5, 14.7));
                Block(3);
                break;
        }
        return canvas;
    }

    private Control CreateDecalPanel()
    {
        var content = new StackPanel { Spacing = 0, Name = "DecalPanelContent", Margin = new Thickness(16, 0, 16, 8) };

        var tabs = new UniformGrid { Columns = 2, Name = "DecalSourceTabs" };
        decalTabText = DecalTab("DecalTab_text", DecalIcon(IconTitleT, 22), "Text", bilingual: true);
        decalTabShapes = DecalTab("DecalTab_shapes", DecalIcon(IconShapes, 22, DecalMuted, 1.4), "Shapes", bilingual: false);
        decalTabShapes.IsEnabled = false;
        DecalLoc(decalTabShapes, t => ToolTip.SetTip(t, DT("SVG shapes are coming soon"))); ToolTip.SetShowOnDisabled(decalTabShapes, true);
        tabs.Children.Add(decalTabText); tabs.Children.Add(decalTabShapes);
        content.Children.Add(new Border { Child = tabs, Background = DecalTabStrip, CornerRadius = new CornerRadius(6), Padding = new Thickness(3), Margin = new Thickness(0, 2, 0, 4) });
        decalHint = new TextBlock { Name = "DecalHint", TextWrapping = TextWrapping.Wrap, Foreground = ShellStyles.AccentText, FontSize = 12, IsVisible = false, Margin = new Thickness(0, 4, 0, 0) };
        content.Children.Add(decalHint);
        content.Children.Add(CreateDecalSessionNote());

        decalTextSection = new StackPanel { Spacing = 0 };
        decalTextSection.Children.Add(DecalSection(DecalIcon(IconContent), "Content"));
        decalText = new TextBox { Name = "DecalText", AcceptsReturn = true, MinHeight = 30, MaxLength = 1024, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(DecalIndent, 0, 0, 0) };
        // Each keystroke is a change, and leaving the box with a change is one too. The typed text enters the state when the pause
        // sends it, so a reply cannot overwrite the box being edited.
        decalText.TextChanged += (_, _) =>
        {
            if (decalLoading || decalState is not { } s || !DecalEditable()) return;
            // Into the state at once: a refill after another control takes the focus keeps it, and an explicit send (Place on plate)
            // carries it. Only sending to the engine waits for the pause.
            var typed = decalText.Text ?? "";
            // The TextBox raises TextChanged later, from the dispatcher, so a fill's own text arrives here after decalLoading was reset:
            // the box holding exactly what the fill put there is not a change, or every open, Esc and refill would start a pause.
            if (typed == decalFilledText && typed == s.Text.Text) return;
            if (typed != s.Text.Text) { s.Text = s.Text with { Text = typed }; s.MarkText(); }
            decalFilledText = typed;
            ValidateDecalPanel(); ReportDecalChange(); RefreshDecalPreview();
        };
        decalText.LostFocus += (_, _) => { if (!decalLoading && decalState is not null && decalQuiet.Pending) ReportDecalChange(); };
        decalTextSection.Children.Add(decalText);

        decalTextSection.Children.Add(DecalSection(new TextBlock { Text = "Aa", FontSize = 18, Foreground = ShellStyles.Accent, VerticalAlignment = VerticalAlignment.Center }, "Font and size"));
        decalFont = new ComboBox { Name = "DecalFont", HorizontalAlignment = HorizontalAlignment.Stretch, MaxDropDownHeight = 320, MinHeight = 28, Margin = new Thickness(DecalIndent, 0, 0, 3) };
        decalFont.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<DecalFontChoice>((f, _) =>
        {
            var item = new TextBlock { Text = f?.Name ?? "" };
            if (f is { Symbol: true }) { item.Foreground = DecalMuted; ToolTip.SetTip(item, LocalText.Get(DecalTexts.SymbolFont)); }
            return item;
        });
        decalFont.SelectionChanged += (_, _) =>
        {
            if (decalLoading || decalState is not { } s || decalFont.SelectedItem is not DecalFontChoice f || f.Path == s.FontPath && f.Collection == s.Text.Collection || !DecalEditable()) return;
            // A symbol font cannot set text: the choice goes back and the hint says why; nothing is sent.
            if (f.Symbol) { decalSymbolFontPicked = true; FillDecalPanel(); return; }
            var change = BeginDecalMetricChange();
            decalSymbolFontPicked = false;
            try { s.FontPath = f.Path; s.Text = s.Text with { Collection = f.Collection }; s.MarkText(); decalFontMatch = DecalFontMatch.Found; FillDecalPanel(); }
            finally { EndDecalMetricChange(change); }
            ReportDecalChange(); RefreshDecalPreview();
        };
        decalTextSection.Children.Add(decalFont);
        decalTextSection.Children.Add(DecalNumberRow("size", "Text size (mm)", DecalProtocol.MinSize, DecalProtocol.MaxSize, .5m, 3, text: true, labelWidth: 100, boxWidth: 100));
        decalTextSection.Children.Add(DecalSeparator());

        decalTextSection.Children.Add(DecalSection(DecalIcon(IconLayout), "Text layout"));
        var align = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 0 };
        foreach (var (value, tip, data) in new[]
        {
            ("left", "Align left", "M4,6 L20,6 M4,10 L14,10 M4,14 L20,14 M4,18 L14,18"),
            ("center", "Align center", "M4,6 L20,6 M7,10 L17,10 M4,14 L20,14 M7,18 L17,18"),
            ("right", "Align right", "M4,6 L20,6 M10,10 L20,10 M4,14 L20,14 M10,18 L20,18"),
        })
        {
            var button = new Button { Name = "DecalAlign_" + value, Content = DecalIcon(data, 18, DecalInk, 1.6), Width = 54, Height = 26, MinHeight = 26,
                Padding = new Thickness(0), BorderThickness = new Thickness(1), BorderBrush = DecalDivider, Background = ShellStyles.Surface,
                CornerRadius = value switch { "left" => new CornerRadius(4, 0, 0, 4), "right" => new CornerRadius(0, 4, 4, 0), _ => new CornerRadius(0) },
                HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
            button.Classes.Add("decal-flat");
            DecalLoc(button, b => ToolTip.SetTip(b, DT(tip)));
            button.Click += (_, _) =>
            {
                if (decalLoading || decalState is not { } s || s.Text.AlignH == value || !DecalEditable()) return;
                s.Text = s.Text with { AlignH = value }; s.MarkText(); FillDecalPanel(); ReportDecalChange(); RefreshDecalPreview();
            };
            decalAlignButtons[value] = button; align.Children.Add(button);
        }
        align.MinWidth = DecalAlignWidth;
        decalTextSection.Children.Add(DecalRow("DecalRow_alignH", "Alignment", align, labelWidth: 128));
        decalTextSection.Children.Add(DecalNumberRow("charGap", "Spacing (mm)", -20000, 20000, 10, 0, text: true, labelWidth: 128, boxWidth: 110));
        decalTextSection.Children.Add(DecalNumberRow("lineGap", "Line spacing (%)", -20000, 20000, 10, 0, text: true, labelWidth: 128, boxWidth: 110));
        decalGapNote = DecalLoc(new TextBlock { Name = "DecalGapNote", TextWrapping = TextWrapping.Wrap, Foreground = DecalMuted, FontSize = 12, Margin = new Thickness(DecalIndent, 2, 0, 2), IsVisible = false },
            t => t.Text = DT("The font is not on this computer, so spacing and line spacing are shown in font units."));
        decalTextSection.Children.Add(decalGapNote);
        decalLayout = new DecalFold("DecalLayoutMore", DecalBilingual("More layout settings", 13, FontWeight.SemiBold), DecalIndent, open: false);
        var layout = decalLayout.Body;
        decalAlignV = DecalChoice(layout, "alignV", "Vertical alignment", [("top", "Align top"), ("middle", "Align middle"), ("bottom", "Align bottom")], (s, v) => { s.Text = s.Text with { AlignV = v }; s.MarkText(); }, labelWidth: 128);
        layout.Children.Add(DecalNumberRow("boldness", "Stroke boldness", -5e5, 5e5, 1, 3, text: true, labelWidth: 128));
        layout.Children.Add(DecalNumberRow("skew", "Text slant", -100, 100, 1, 3, text: true, labelWidth: 128));
        layout.Children.Add(DecalNumberRow("collection", "Font collection index", 0, 1000, 1, 0, text: true, labelWidth: 128));
        decalLayout.Toggled += () => ValidateDecalPanel();
        decalTextSection.Children.Add(decalLayout.Root);
        decalTextSection.Children.Add(DecalSeparator());
        content.Children.Add(decalTextSection);

        decalEffectSection = new StackPanel { Spacing = 0 };
        decalEffectSection.Children.Add(DecalSection(DecalIcon(IconEffect), "Effect and filament"));
        foreach (var effect in new[] { DecalProtocol.Raise, DecalProtocol.Engrave, DecalProtocol.Paint, DecalProtocol.Inlay })
        {
            var label = DecalTexts.EffectName(effect);
            var line = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            line.Children.Add(DecalLoc(new TextBlock { Foreground = DecalInk, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis },
                t => { t.Text = DecalBilingualText(label); ToolTip.SetTip(t, t.Text); }));
            AddAt(line, DecalEffectPicture(effect), column: 1);
            var radio = new RadioButton { Name = "DecalEffect_" + effect, GroupName = "DecalEffect", Content = line, HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Center };
            radio.IsCheckedChanged += (_, _) =>
            {
                if (decalLoading || radio.IsChecked != true || decalState is not { } s || s.MainRow.Effect == effect || !DecalEditable()) return;
                s.SetEffect(effect); FillDecalPanel(); ReportDecalChange();
            };
            decalEffects[effect] = radio;
            var row = new Border { Name = "DecalEffectRow_" + effect, Child = radio, CornerRadius = new CornerRadius(4), Padding = new Thickness(8, 1, 6, 1), Margin = new Thickness(DecalIndent - 8, 1, 0, 1) };
            decalEffectRows[effect] = row;
            decalEffectSection.Children.Add(row);
        }
        decalFilament = DecalFilamentCombo("DecalFilament", (s, f) => s.SetFilament(f));
        decalEffectSection.Children.Add(DecalRow("DecalRow_filament", "Filament", decalFilament, labelWidth: 78));
        decalPlate = new CheckBox { Name = "DecalPlate", Content = DecalLoc(new TextBlock { Foreground = DecalInk }, t => t.Text = DecalBilingualText("Add a base plate")), Margin = new Thickness(DecalIndent, 2, 0, 2) };
        decalPlate.IsCheckedChanged += (_, _) =>
        {
            if (decalLoading || decalState is not { } s || !DecalEditable()) return;
            if (decalPlate.IsChecked == true)
            {
                s.AddPlate(s.MainRow.Filament);
                s.Params = s.Params with { Plate = s.Params.Plate ?? "rect", PlateHeight = s.Params.PlateHeight ?? 1, PlateMargin = s.Params.PlateMargin ?? 2 };
            }
            else { s.RemovePlate(); s.MarkOther(); }
            FillDecalPanel(); ReportDecalChange();
        };
        decalEffectSection.Children.Add(decalPlate);
        decalEffectSection.Children.Add(DecalNumberRow("plateHeight", "Plate thickness (mm)", .2, 20, .1m, 2, labelWidth: 150, boxWidth: 150));
        var plate = new StackPanel { Spacing = 0, Name = "DecalPlateRows" };
        decalPlateFilament = DecalFilamentCombo("DecalPlateFilament", (s, f) => { if (s.PlateRow is { } row) { row.Filament = f; s.MarkOther(); } });
        plate.Children.Add(DecalRow("DecalRow_plateFilament", "Base plate filament", decalPlateFilament, labelWidth: 150));
        decalPlateShape = DecalChoice(plate, "plate", "Base plate shape", [("rect", "Plate rectangle"), ("roundrect", "Plate rounded rectangle"), ("follow", "Plate follows outline")],
            (s, v) => { s.Params = s.Params with { Plate = v, PlateRadius = v == "roundrect" ? s.Params.PlateRadius ?? 1 : s.Params.PlateRadius }; s.MarkOther(); });
        plate.Children.Add(DecalNumberRow("plateMargin", "Plate margin (mm)", 0, 50, .5m, 2));
        plate.Children.Add(DecalNumberRow("plateRadius", "Plate corner radius (mm)", 0, 50, .5m, 2));
        decalRows["plateRows"] = plate;
        decalEffectSection.Children.Add(plate);
        decalEffectSection.Children.Add(DecalSeparator());
        content.Children.Add(decalEffectSection);

        decalShapeSection = new StackPanel { Spacing = 0 };
        decalShapeSection.Children.Add(DecalSection(DecalIcon(IconShape), "Shape settings"));
        decalShapeSection.Children.Add(DecalNumberRow("height", "Raise height (mm)", .05, 100, .1m, 2, info: "How far the text stands out from the surface."));
        decalShapeSection.Children.Add(DecalNumberRow("depth", "Engrave depth (mm)", .05, 100, .1m, 2));
        decalProfile = DecalChoice(decalShapeSection, "profile", "Edge", [("straight", "Straight edge"), ("chamfer", "Chamfered edge"), ("round", "Rounded edge")],
            (s, v) =>
            {
                s.Params = s.Params with { Profile = v, Width = v != "straight" ? s.Params.Width ?? 0.6 : s.Params.Width }; s.MarkOther();
                if (v != "straight" && decalMore is not null) decalMore.IsExpanded = true;
            }, bilingualItems: true);
        decalTop = DecalChoice(decalShapeSection, "top", "Decal top surface", [("follow", "Follow surface"), ("flat", "Flat top")], (s, v) => { s.Params = s.Params with { Top = v }; s.MarkOther(); });
        decalShapeSection.Children.Add(DecalNumberRow("drop", "Flat top edge drop (mm)", 0, 100, .1m, 2));
        decalMore = new DecalFold("DecalShapeMore", DecalBilingual("More shape settings", 13, FontWeight.SemiBold), DecalIndent - 8, open: false);
        var more = decalMore.Body;
        more.Children.Add(DecalNumberRow("width", "Chamfer width (mm)", .05, 10, .1m, 2));
        more.Children.Add(DecalNumberRow("maxLift", "Flat top maximum lift (mm)", 0.001, 1e6, .5m, 2));
        more.Children.Add(DecalNumberRow("minWall", "Minimum thickness (mm)", 0, 3, .02m, 2));
        more.Children.Add(DecalNumberRow("offset", "Thicken / thin (mm)", -2, 2, .05m, 2));
        more.Children.Add(DecalNumberRow("edge", "Edge precision (mm)", .01, .2, .01m, 3));
        decalMore.Toggled += () => ValidateDecalPanel();
        decalShapeSection.Children.Add(decalMore.Root);
        content.Children.Add(decalShapeSection);

        decalPlacementSection = new StackPanel { Spacing = 0 };
        decalPlacementSection.Children.Add(DecalSeparator());
        var placementTitle = new Grid { ColumnDefinitions = new ColumnDefinitions($"{DecalIndent},*") };
        decalPlacementFold = new DecalFold("DecalPlacement", DecalBilingual("Placement", 14, FontWeight.SemiBold), 0, open: true);
        var placementIcon = DecalIcon(IconPlacement); placementIcon.HorizontalAlignment = HorizontalAlignment.Left; placementIcon.VerticalAlignment = VerticalAlignment.Top; placementIcon.Margin = new Thickness(0, 8, 0, 0);
        placementTitle.Children.Add(placementIcon);
        AddAt(placementTitle, decalPlacementFold.Root, column: 1);
        decalPlacementSection.Children.Add(placementTitle);
        var placement = decalPlacementFold.Body;
        decalPerspective = DecalLoc(new CheckBox { Name = "DecalPerspective", Margin = new Thickness(0, 2, 0, 2) }, c => c.Content = DT("Perspective projection"));
        decalPerspective.IsCheckedChanged += (_, _) =>
        {
            if (decalLoading || decalState is not { Placement: { } p } s || DecalFrame() is not { } frame || !DecalEditable()) return;
            s.Placement = DecalPlacementMath.SetPerspective(p, decalPerspective.IsChecked == true, CameraEye(), frame, CameraUp());
            s.MarkPlacement(); FillDecalPanel(); ReportDecalChange(); RefreshDecalOverlay();
        };
        placement.Children.Add(decalPerspective);
        decalFromView = DecalSecondaryButton("DecalFromView", "Project from current view", () =>
        {
            if (decalState is { Placement: { } p } s && DecalFrame() is { } frame && DecalEditable())
            {
                s.Placement = DecalPlacementMath.FromView(p, viewport.Camera.Perspective, D(viewport.Camera.Backward), CameraEye(), frame, CameraUp());
                s.MarkPlacement(); ReportDecalChange(); RefreshDecalOverlay();
            }
        });
        decalFromView.Margin = new Thickness(0, 3);
        placement.Children.Add(decalFromView);
        var handles = new UniformGrid { Columns = 2, Margin = new Thickness(0, 3, 0, 0) };
        decalRotateHandle = DecalSecondaryButton("DecalRotateHandle", "Rotate handle", () => ToggleDecalHandle(TransformGizmoMode.Rotate));
        decalScaleHandle = DecalSecondaryButton("DecalScaleHandle", "Scale handle", () => ToggleDecalHandle(TransformGizmoMode.Scale));
        decalRotateHandle.Margin = new Thickness(0, 0, 3, 0); decalScaleHandle.Margin = new Thickness(3, 0, 0, 0);
        handles.Children.Add(decalRotateHandle); handles.Children.Add(decalScaleHandle);
        placement.Children.Add(handles);
        content.Children.Add(decalPlacementSection);
        decalNote = new TextBlock { Name = "DecalNote", TextWrapping = TextWrapping.Wrap, Foreground = ShellStyles.MutedInk, FontSize = 12, Margin = new Thickness(0, 8, 0, 0) };
        content.Children.Add(decalNote);

        var footer = new StackPanel { Spacing = 6, Margin = new Thickness(16, 6, 16, 14) };
        var buttons = new Grid();
        // An explicit button: sent at once with the state as it is (typed text and numbers are already in it).
        var placeContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center };
        placeContent.Children.Add(DecalIcon(IconUpload, 20, Brushes.White, 2));
        placeContent.Children.Add(DecalLoc(new TextBlock { FontSize = 16, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center }, t => t.Text = DT("Place on plate")));
        decalPlace = new Button { Name = "DecalPlaceOnPlate", Content = placeContent, Height = 40, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, Background = ShellStyles.Accent,
            BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(6) };
        decalPlace.Classes.Add("decal-primary");
        decalPlace.Click += (_, _) =>
        {
            if (decalState is not { Projected: false, Key: null } || !DecalEditable()) return;
            if (!DecalPanelValid()) { SetDecalStatus(LocalText.Get(DecalTexts.FixInvalidFirst)); return; }
            decalQuiet.Cancel(); decalDebounce?.Stop(); CommitDecalNumber();
            SubmitDecal(DecalEditOp.Create);
        };
        buttons.Children.Add(decalPlace);
        decalDelete = new Button { Name = "DecalDelete", Height = 34, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, Foreground = DecalDanger,
            Background = ShellStyles.Surface, BorderBrush = ThemePalette.Brush("#E3C2BF"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6) };
        decalDelete.Classes.Add("decal-danger");
        DecalLoc(decalDelete, b => b.Content = DT("Delete decal"));
        decalDelete.Click += async (_, _) => await DeleteDecalAsync();
        buttons.Children.Add(decalDelete);
        footer.Children.Add(buttons);
        footer.Children.Add(CreateDecalDiscardButton());
        decalStatus = new TextBlock { Name = "DecalStatus", TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = DecalInk };
        footer.Children.Add(decalStatus);

        var dock = new DockPanel();
        var header = decalHeaderRow = DecalHeader();
        decalFooterRow = footer;
        DockPanel.SetDock(header, Dock.Top); dock.Children.Add(header);
        DockPanel.SetDock(footer, Dock.Bottom); dock.Children.Add(footer);
        // Sideways scrolling only below the rows' minimum: the content takes the viewport's width, never less than it needs.
        content.MinWidth = DecalContentMin;
        var scroll = new ScrollViewer { Name = "DecalPanelScroll", Content = content, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
        scroll.LayoutUpdated += (_, _) =>
        {
            var width = Math.Max(DecalContentMin, scroll.Viewport.Width - content.Margin.Left - content.Margin.Right);
            if (scroll.Viewport.Width > 0 && (double.IsNaN(content.Width) || Math.Abs(content.Width - width) > .5)) content.Width = width;
        };
        dock.Children.Add(scroll);
        dock.SetValue(TextElement.FontSizeProperty, 13d);
        dock.SetValue(TextElement.ForegroundProperty, DecalInk);

        var anchored = new Border { Name = "DecalPanel", Width = DecalPanelWidth, Child = dock, Background = ShellStyles.Surface, CornerRadius = new CornerRadius(8),
            BorderBrush = ThemePalette.Brush("#E2E2E2"), BorderThickness = new Thickness(1), BoxShadow = BoxShadows.Parse("0 4 16 0 #22000000"), IsVisible = false,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        AddDecalPanelStyles(anchored);
        // Orange radio dot and check box (the theme's accent is blue).
        foreach (var key in new[] { "ThemeAccentBrush", "HighlightBrush", "ThemeAccentBrush2", "ThemeAccentBrush3", "ThemeAccentBrush4" }) anchored.Resources[key] = ShellStyles.Accent;
        decalPanel = anchored;
        anchored.AttachedToVisualTree += (_, _) =>
        {
            decalSceneHost = anchored.GetVisualParent() as Control;
            if (decalSceneHost is not null) decalSceneHost.LayoutUpdated += OnDecalSceneLayout;
            PositionDecalPanel();
        };
        anchored.DetachedFromVisualTree += (_, _) =>
        {
            if (decalSceneHost is not null) decalSceneHost.LayoutUpdated -= OnDecalSceneLayout;
            decalSceneHost = null; anchored.IsVisible = false;
        };
        var layer = new Canvas { Name = "DecalPanelLayer", ClipToBounds = true };
        decalPanelLayer = layer;
        layer.Children.Add(anchored);
        return layer;
    }

    private Grid DecalHeader()
    {
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"), Margin = new Thickness(16, 12, 10, 6) };
        header.Children.Add(DecalIcon(IconTitleT, 26, ShellStyles.Accent, 2));
        var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        decalTitle = new TextBlock { Name = "DecalTitle", FontWeight = FontWeight.Bold, FontSize = 18, Foreground = DecalInk, VerticalAlignment = VerticalAlignment.Center };
        decalTitleEnglish = new TextBlock { FontSize = 14, Foreground = DecalMuted, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 2) };
        title.Children.Add(decalTitle); title.Children.Add(decalTitleEnglish);
        AddAt(header, title, column: 1);
        var help = new Button { Name = "DecalHelp", Content = DecalIcon("M12,3 A9,9 0 1 1 11.99,3 Z M9.6,9.4 A2.5,2.5 0 1 1 13.2,11.6 C12.4,12.1 12,12.6 12,13.6 M12,16.8 L12,17", 20, DecalInk, 1.6),
            Width = 30, Height = 30, MinHeight = 30, Padding = new Thickness(0), Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
        help.Classes.Add("decal-flat");
        const string helpSource = "Type the text and choose the font, effect and filament. Click the model to put the text on it, drag the outline to move it, press V to switch the preview and Esc to close.";
        var helpBody = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxWidth = 300, FontSize = 13 };
        help.Flyout = new Flyout { Content = helpBody };
        DecalLoc(help, h => { ToolTip.SetTip(h, DT(helpSource)); helpBody.Text = DT(helpSource); });
        AddAt(header, help, column: 2);
        var close = new Button { Name = "DecalClose", Content = DecalIcon("M6,6 L18,18 M18,6 L6,18", 16, DecalInk, 1.8),
            Width = 30, Height = 30, MinHeight = 30, Padding = new Thickness(0), Background = Brushes.Transparent, BorderThickness = new Thickness(0), Margin = new Thickness(4, 0, 0, 0) };
        close.Classes.Add("decal-flat");
        DecalLoc(close, c => ToolTip.SetTip(c, DT("Close")));
        close.Click += (_, _) => CloseDecalTool();
        AddAt(header, close, column: 3);
        return header;
    }

    private Button DecalTab(string name, Control icon, string source, bool bilingual)
    {
        var stack = new StackPanel { Spacing = 3, HorizontalAlignment = HorizontalAlignment.Center };
        stack.Children.Add(icon);
        stack.Children.Add(DecalLoc(new TextBlock { FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center },
            t => { var text = DT(source); t.Text = bilingual && text != source ? text + " " + source : text; }));
        var tab = new Button { Name = name, Content = stack, Height = 54, MinHeight = 54, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5), Background = Brushes.Transparent, BorderBrush = Brushes.Transparent };
        tab.Classes.Add("decal-flat");
        return tab;
    }

    private static void MarkDecalTab(Button? tab, bool selected)
    {
        if (tab is null) return;
        tab.Background = selected ? ShellStyles.AccentSoft : Brushes.Transparent;
        tab.BorderBrush = selected ? ShellStyles.Accent : Brushes.Transparent;
        tab.Foreground = selected ? ShellStyles.Accent : DecalMuted;
    }

    private static void MarkDecalAlign(Button button, bool selected)
    {
        button.Background = selected ? ShellStyles.AccentSoft : ShellStyles.Surface;
        button.BorderBrush = selected ? ShellStyles.Accent : DecalDivider;
        if (button.Content is Path icon) icon.Stroke = selected ? ShellStyles.Accent : DecalInk;
    }

    private Button DecalSecondaryButton(string name, string source, Action action)
    {
        var button = new Button { Name = name, Height = 30, MinHeight = 30, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(8, 2),
            CornerRadius = new CornerRadius(4) };
        button.Click += (_, _) => action();
        return DecalLoc(button, b => b.Content = DT(source));
    }

    private static void AddDecalPanelStyles(StyledElement panel)
    {
        void Presenter(string cls, string state, IBrush background, IBrush? foreground = null)
        {
            var style = new Style(x => x.OfType<Button>().Class(cls).Class(state).Template().OfType<ContentPresenter>().Name("PART_ContentPresenter"))
            { Setters = { new Setter(ContentPresenter.BackgroundProperty, background) } };
            if (foreground is not null) style.Setters.Add(new Setter(ContentPresenter.ForegroundProperty, foreground));
            panel.Styles.Add(style);
        }
        foreach (var state in new[] { ":pointerover", ":pressed" })
        {
            Presenter("decal-primary", state, Brush.Parse(state == ":pressed" ? "#E85A10" : "#FF8F38"), Brushes.White);
            Presenter("decal-danger", state, ThemePalette.Brush("#FDECEA"), DecalDanger);
            Presenter("decal-flat", state, ShellStyles.AccentSoft);
        }
        panel.Styles.Add(new Style(x => x.OfType<Button>().Class("decal-primary").Class(":disabled").Template().OfType<ContentPresenter>().Name("PART_ContentPresenter"))
        { Setters = { new Setter(ContentPresenter.BackgroundProperty, ThemePalette.Brush("#F3C3A4")) } });
        panel.Styles.Add(new Style(x => x.OfType<Button>().Class("decal-flat").Class(":disabled").Template().OfType<ContentPresenter>().Name("PART_ContentPresenter"))
        { Setters = { new Setter(ContentPresenter.BackgroundProperty, Brushes.Transparent) } });
        // 28 px controls (the theme's number box would stand 40 px with its stacked spinner).
        foreach (var type in new[] { typeof(ComboBox), typeof(NumericUpDown), typeof(TextBox) })
            panel.Styles.Add(new Style(x => x.OfType(type)) { Setters = { new Setter(Layoutable.MinHeightProperty, 28d), new Setter(TemplatedControl.FontSizeProperty, 13d) } });
        foreach (var type in new[] { typeof(ComboBox), typeof(NumericUpDown) })
            panel.Styles.Add(new Style(x => x.OfType(type)) { Setters = { new Setter(Layoutable.HeightProperty, 28d) } });
        panel.Styles.Add(new Style(x => x.OfType<NumericUpDown>()) { Setters = { new Setter(NumericUpDown.VerticalContentAlignmentProperty, VerticalAlignment.Center) } });
    }

    private void OnDecalSceneLayout(object? sender, EventArgs e) => PositionDecalPanel();

    /// <summary>Under the tool's icon as every toolbar panel, below the preview mode bar.</summary>
    private Control? decalHeaderRow, decalFooterRow, decalPanelLayer;
    private const double DecalTabsHeight = 66, DecalContentMinHeight = 120;

    internal double DecalPanelMinHeight() =>
        (decalHeaderRow?.Bounds.Height ?? 48) + DecalTabsHeight + DecalContentMinHeight + (decalFooterRow?.Bounds.Height ?? 70) + 2;

    private void PositionDecalPanel()
    {
        if (decalPanel is not { IsVisible: true } panel || decalSceneHost is not { } scene || decalButton is null || scene.Bounds.Width <= 0 || scene.Bounds.Height <= 0) return;
        var width = Math.Max(Math.Min(DecalPanelMin, scene.Bounds.Width), Math.Min(DecalPanelWidth, scene.Bounds.Width - 24));
        if (ToolPanelAnchor(scene, decalButton, width) is not { } anchor) return;
        var x = anchor.X;
        // The preview mode bar right under the toolbar at the panel's left edge, the panel below it.
        var under = ClearOfReturnButton(x, anchor.Top);
        var top = under;
        if (decalModeBar is { IsVisible: true } bar)
        {
            var barMargin = new Thickness(x, under, 0, 0);
            if (bar.Margin != barMargin) bar.Margin = barMargin;
            top = under + bar.Bounds.Height + 6;
        }
        var normalTop = top;
        // Below the bar while there is room for a usable panel; otherwise it moves up over the bar and the toolbar, at most to the
        // view's top; a view lower than that gets a panel of the view's height (the content scrolls, the title row stays in sight).
        var minHeight = DecalPanelMinHeight();
        var height = scene.Bounds.Height - top - 12;
        if (height < minHeight)
        {
            top = Math.Max(0, scene.Bounds.Height - 12 - minHeight);
            height = scene.Bounds.Height - top - 12;
            if (height < minHeight) { top = 0; height = scene.Bounds.Height; }
        }
        height = Math.Max(0, height);
        var raised = top < normalTop - .5;
        if (decalPanelLayer is not null && decalPanelLayer.ZIndex != (raised ? 1 : 0)) decalPanelLayer.ZIndex = raised ? 1 : 0;
        if (Math.Abs(panel.Width - width) > .1) panel.Width = width;
        if (panel.MaxHeight != height) panel.MaxHeight = height;
        var y = Math.Max(0, top);
        if (Canvas.GetLeft(panel) != x) Canvas.SetLeft(panel, x);
        if (Canvas.GetTop(panel) != y) Canvas.SetTop(panel, y);
    }

    private Control DecalNumberRow(string key, string label, double min, double max, decimal step, int decimals, bool text = false,
        double labelWidth = 150, double boxWidth = double.NaN, string? info = null)
    {
        // No clamping: an out-of-range value is marked red and not submitted.
        var number = new NumericUpDown { Name = "DecalNumber_" + key, Increment = step, MinHeight = 28, FormatString = decimals == 0 ? "0" : "0." + new string('#', decimals),
            Minimum = decimal.MinValue, Maximum = decimal.MaxValue, Tag = (min, max) };
        if (Vela.Application.Decals.DecalPanelScale.Axis(key) is not null && key != "charGap") decalStoredRanges[key] = (min, max);
        number.ValueChanged += (_, _) =>
        {
            if (decalLoading || !DecalEditable()) return;
            decalMetricChange?.Held.Remove(key);
            ValidateDecalPanel();
            // The value enters the state at once; the box stays marked as being edited until the change is sent.
            var change = key is "size" or "collection" ? BeginDecalMetricChange() : null;
            try
            {
                if (decalPendingNumber is { } other && other != key) CommitDecalNumber();
                decalPendingNumber = key; decalPendingIsText = text;
                ApplyDecalNumber(key, text);
                if (key == "size") decalSizeByPanel = true;
                if (change is not null) RefreshDecalGapUnits();
            }
            finally { if (change is not null) EndDecalMetricChange(change); }
            ReportDecalChange();
            if (text) RefreshDecalPreview();
        };
        // Enter or leaving the box is a change too: sent after the pause, not at once.
        number.LostFocus += (_, _) => { if (decalPendingNumber == key) ReportDecalChange(); };
        number.KeyDown += (_, e) => { if (e.Key == Key.Enter && decalPendingNumber == key) ReportDecalChange(); };
        var row = DecalRow("DecalRow_" + key, label, number, labelWidth, boxWidth);
        var caption = (TextBlock)row.Children[0];
        decalRowLabels[key] = caption;
        if (info is not null)
        {
            row.Children.Remove(caption);
            var withInfo = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
            caption.Margin = new Thickness(0);
            var icon = DecalIcon(IconInfo, 14, DecalMuted, 1.5);
            DecalLoc(icon, i => ToolTip.SetTip(i, DT(info)));
            withInfo.Children.Add(caption); withInfo.Children.Add(icon);
            row.Children.Insert(0, withInfo);
        }
        decalNumbers[key] = number; decalRows[key] = row;
        return row;
    }

    private ComboBox DecalChoice(Panel parent, string key, string label, (string Value, string Label)[] items, Action<DecalEditState, string> changed,
        bool bilingualItems = false, double labelWidth = 150)
    {
        var combo = new ComboBox { Name = "DecalChoice_" + key, MinHeight = 28, HorizontalAlignment = HorizontalAlignment.Stretch, Tag = items };
        DecalLoc(combo, c => { var at = c.SelectedIndex; c.ItemsSource = items.Select(x => bilingualItems ? DecalBilingualText(x.Label) : DT(x.Label)).ToArray(); c.SelectedIndex = at; });
        combo.SelectionChanged += (_, _) =>
        {
            if (decalLoading || decalState is not { } s || combo.SelectedIndex < 0 || !DecalEditable()) return;
            changed(s, items[combo.SelectedIndex].Value); FillDecalPanel(); ReportDecalChange(); RefreshDecalPreview();
        };
        var row = DecalRow("DecalRow_" + key, label, combo, labelWidth);
        parent.Children.Add(row); decalRows[key] = row;
        return combo;
    }

    private ComboBox DecalFilamentCombo(string name, Action<DecalEditState, int> changed)
    {
        var combo = new ComboBox { Name = name, ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<FilamentChoice>((choice, _) => FilamentChip(choice), true),
            MinHeight = 28, HorizontalAlignment = HorizontalAlignment.Stretch };
        combo.SelectionChanged += (_, _) =>
        {
            if (decalLoading || decalState is not { } s || combo.SelectedItem is not FilamentChoice f || !DecalEditable()) return;
            changed(s, f.Index); ReportDecalChange(); RefreshDecalPreview();
        };
        return combo;
    }

    /// <summary>One change of what the spacing units mean (the font, its collection index, the text size by its box or the
    /// scale handle's release), from <see cref="BeginDecalMetricChange"/> to <see cref="EndDecalMetricChange"/>, both on the
    /// same UI-thread call: <see cref="Held"/> lives only that long.</summary>
    private sealed class DecalMetricChange
    {
        public HashSet<string> Held { get; } = [];
    }

    private DecalMetricChange? decalMetricChange;

    private static readonly string[] GapKeys = ["charGap", "lineGap"];

    /// <summary>A valid spacing / line spacing typed in mm / % and not sent yet is already in the state as font units under
    /// the current metrics: that input ends (the boxes then refill under the new metrics). Used alone where the metrics do not
    /// change yet (a scale drag starting).</summary>
    private void CommitPendingGapInput()
    {
        if (decalPendingNumber is "charGap" or "lineGap") CommitDecalNumber();
    }

    private DecalMetricChange BeginDecalMetricChange()
    {
        CommitPendingGapInput();
        var change = new DecalMetricChange();
        foreach (var key in GapKeys)
            if (decalNumbers.TryGetValue(key, out var box) && !NumberValid(box) && box.Value is not null) change.Held.Add(key);
        decalMetricChange = change;
        return change;
    }

    /// <summary>Ends it, whatever happened in between: a held entry that fits the new metrics counts as just typed; one still
    /// out of range stays red and blocks. A change replaced or dropped meanwhile (new state, close) applies nothing.</summary>
    private void EndDecalMetricChange(DecalMetricChange change)
    {
        if (!ReferenceEquals(decalMetricChange, change)) return;
        decalMetricChange = null;
        if (decalState is null) return;
        foreach (var key in change.Held)
        {
            var box = decalNumbers[key];
            if (!NumberValid(box)) continue;
            ApplyDecalNumber(key, text: true);
            decalFilledNumbers[key] = (box.Value, box.Text);
            ReportDecalChange();
        }
        ValidateDecalPanel();
    }

    /// <summary>Spacing (mm) and line spacing (%) from the current font's metrics, or font units with a note when the font
    /// is missing or unreadable. Labels, steps, limits and shown values follow.</summary>
    private void RefreshDecalGapUnits()
    {
        if (decalState is not { } s) return;
        var metrics = s.FontPath is null ? null : DecalFontMetricsReader.Read(s.FontPath, s.Text.Collection);
        decalGapMetrics = metrics;
        var was = decalLoading;
        decalLoading = true;
        try
        {
            var charGap = decalNumbers["charGap"]; var lineGap = decalNumbers["lineGap"];
            if (metrics is { } m)
            {
                SetDecalRowLabel("charGap", DT("Spacing (mm)")); SetDecalRowLabel("lineGap", DT("Line spacing (%)"));
                charGap.FormatString = "0.##"; charGap.Increment = .1m; var (gapMin, gapMax) = DecalTextUnits.MmRange(s.Text.Size, m); SetDecalNumberRange("charGap", gapMin, gapMax);
                lineGap.FormatString = "0.#"; lineGap.Increment = 5; lineGap.Tag = DecalTextUnits.PercentRange(m);
                if (decalMetricChange?.Held.Contains("charGap") != true) SetNumber("charGap", DecalTextUnits.GapToMm(s.Text.CharGap, s.Text.Size, m));
                if (decalMetricChange?.Held.Contains("lineGap") != true) SetNumber("lineGap", DecalTextUnits.LineGapToPercent(s.Text.LineGap, m));
            }
            else
            {
                SetDecalRowLabel("charGap", DT("Character spacing (font units)")); SetDecalRowLabel("lineGap", DT("Line spacing (font units)"));
                foreach (var box in new[] { charGap, lineGap }) { box.FormatString = "0"; box.Increment = 10; box.Tag = (-(double)DecalTextSource.GapLimit, (double)DecalTextSource.GapLimit); }
                if (decalMetricChange?.Held.Contains("charGap") != true) SetNumber("charGap", s.Text.CharGap);
                if (decalMetricChange?.Held.Contains("lineGap") != true) SetNumber("lineGap", s.Text.LineGap);
            }
            if (decalGapNote is not null) decalGapNote.IsVisible = metrics is null;
        }
        finally { decalLoading = was; }
        ValidateDecalPanel();
    }
}
