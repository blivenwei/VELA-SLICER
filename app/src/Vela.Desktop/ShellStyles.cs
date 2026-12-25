using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;

namespace Vela.Desktop;

internal static class ShellStyles
{
    /// <summary>The app font: Segoe UI for Latin and digits (owner 12-08; macOS: Helvetica Neue, <see cref="PlatformUi.AppFont"/>). Chinese,
    /// Japanese, Korean and Thai text and the symbols it lacks come from the families the system gives for them, through the app's
    /// font fallbacks (<see cref="SymbolFontFallback"/>; 12-23: as the running app always drew them, the bundled Noto Sans SC of 12-08
    /// never reached the real start). Lines keep the old font's height (<see cref="LineHeightRatio"/>).</summary>
    public static readonly FontFamily SourceFont = PlatformUi.AppFont();
    /// <summary>Line height / font size of every text in the app font (TextBlock, text box): what HarmonyOS Sans SC gave (hhea 928 + 244 per
    /// 1000), so rows sized for it keep fitting; Noto Sans SC alone would give 1.448 and Segoe UI 1.33 (<see cref="AppTextMetrics"/>).</summary>
    public const double LineHeightRatio = 1.172;
    // 16 DIP body size (Bambu's 14 becomes 11 pt = 44/3 DIP on Windows; Avalonia FontSize uses DIP, not points); secondary text 14 DIP.
    public const double BodyFontSize = 16;
    public const double SmallFontSize = 14;
    public const double SidebarFontSize = 14, SidebarTitleFontSize = 15, SidebarSecondaryFontSize = 12;
    // Plugin pages and dialogs use the 14 px body size of Bambu's home page and Label::Body_14.
    public const double PluginFontSize = 14;
    /// <summary>The class of a plugin dialog: its buttons keep <see cref="PluginFontSize"/>.</summary>
    public const string PluginLook = "plugin-ui";
    // The tab host's title bar; the project tabs get the row below it. MainWindow.TopbarHeight keeps the title bar height.
    public const int ProjectHeaderHeight = 36;
    public const int ProjectTabRowHeight = 36;
    public const int NavigationRowHeight = 48;
    public static readonly IBrush Workspace = ThemePalette.Brush("#F4F4F5", "#1F1F23");
    /// <summary>Card, panel and input surface; use it instead of Brushes.White for a background.</summary>
    public static readonly IBrush Surface = ThemePalette.Brush("#FFFFFF", "#2D2D31");
    public static readonly IBrush Canvas = ThemePalette.Brush("#EFEFF0", "#54545A");
    public static readonly IBrush NotebookBackground = Workspace;
    public static readonly IBrush Accent = ThemePalette.Brush("#FF6B1C");
    public static readonly IBrush AccentText = ThemePalette.Brush("#B63A00", "#E57A3C");
    public static readonly IBrush PrimaryButton = Brush.Parse("#C94400");
    public static readonly IBrush AccentSoft = ThemePalette.Brush("#FFF0E5", "#4A2E1D");
    /// <summary>"Succeeded / connected" text: one green for the whole app.</summary>
    public static readonly IBrush SuccessText = ThemePalette.Brush("#2E7D32", "#66BB6A");
    /// <summary>Error text; lighter on dark surfaces, where Firebrick is hard to read.</summary>
    public static readonly IBrush ErrorText = ThemePalette.Brush("#B22222", "#FF6B6B");
    public static readonly IBrush Ink = ThemePalette.Brush("#171C22", "#EFEFF0");
    public static readonly IBrush MutedInk = ThemePalette.Brush("#66707B", "#A3A9B0");
    public static readonly IBrush Outline = ThemePalette.Brush("#DFE3E8", "#45454C");
    public static readonly IBrush TopbarBackground = Brush.Parse("#262E30");
    public static readonly IBrush TopbarHover = Brush.Parse("#3B4446");
    public static readonly IBrush TopbarText = Brush.Parse("#FEFEFE");
    public const string TopbarStrokeCss = "* { stroke: #FEFEFE !important; }";
    public const string TopbarFillCss = "path { fill: #FEFEFE !important; }";

    public static Styles CreateSidebar()
    {
        var styles = new Styles();
        foreach (var type in new[] { typeof(TextBox), typeof(ComboBox) })
            styles.Add(new Style(x => x.OfType(type)) { Setters = {
                new Setter(TemplatedControl.PaddingProperty, new Thickness(6, 1)),
                new Setter(Layoutable.MinHeightProperty, 26d),
                new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(4)) } });
        return styles;
    }

    public static Styles Create()
    {
        var styles = new Styles();
        styles.Add(new Style(x => x.OfType<Window>())
        {
            Setters = { new Setter(TemplatedControl.FontFamilyProperty, SourceFont),
                new Setter(TemplatedControl.FontSizeProperty, BodyFontSize) }
        });
        AppTextMetrics.AddStyles(styles);
        AddReferenceControls(styles);
        styles.Add(new Style(x => x.OfType<Button>().Class("tool"))
        {
            Setters = { new Setter(TemplatedControl.BackgroundProperty, Brushes.Transparent),
                new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(0)),
                new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(8)),
                new Setter(TemplatedControl.ForegroundProperty, Ink),
                new Setter(TemplatedControl.PaddingProperty, new Thickness(5, 2)) }
        });
        styles.Add(new Style(x => x.OfType<Button>().Class("tool").Class(":pointerover"))
        { Setters = { new Setter(TemplatedControl.BackgroundProperty, AccentSoft) } });
        // An unavailable tool shows the grey sprite only (ShellIcon.GreyWhenDisabled), also under the pointer; the tooltip with the reason stays.
        styles.Add(new Style(x => x.OfType<Button>().Class("tool").Class(":disabled"))
        { Setters = { new Setter(TemplatedControl.BackgroundProperty, Brushes.Transparent), new Setter(Visual.OpacityProperty, 1d) } });
        styles.Add(new Style(x => x.OfType<Button>().Class("topbar-action"))
        { Setters = { new Setter(TemplatedControl.ForegroundProperty, TopbarText) } });
        foreach (var state in new[] { ":pointerover", ":pressed" })
        {
            var captured = state;
            styles.Add(new Style(x => x.OfType<Button>().Class("topbar-action").Class(captured)
                .Template().OfType<Avalonia.Controls.Presenters.ContentPresenter>().Name("PART_ContentPresenter"))
            { Setters = { new Setter(Avalonia.Controls.Presenters.ContentPresenter.BackgroundProperty, TopbarHover),
                new Setter(Avalonia.Controls.Presenters.ContentPresenter.ForegroundProperty, TopbarText) } });
        }
        styles.Add(new Style(x => x.OfType<Button>().Class("notebook"))
        {
            Setters = { new Setter(TemplatedControl.ForegroundProperty, Ink),
                new Setter(TemplatedControl.BackgroundProperty, Brushes.Transparent),
                new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(0)),
                new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(9)),
                new Setter(TemplatedControl.PaddingProperty, new Thickness(10, 0)) }
        });
        styles.Add(new Style(x => x.OfType<Button>().Class("notebook").Class(":pointerover"))
        { Setters = { new Setter(TemplatedControl.BackgroundProperty, AccentSoft) } });
        styles.Add(new Style(x => x.OfType<Button>().Class("notebook").Class("selected"))
        { Setters = { new Setter(TemplatedControl.BackgroundProperty, Accent), new Setter(TemplatedControl.ForegroundProperty, Brushes.White) } });
        styles.Add(new Style(x => x.OfType<Button>().Class("motion-nav").Class("selected"))
        { Setters = { new Setter(TemplatedControl.BackgroundProperty, Brushes.Transparent) } });
        AddSideButtonStyles(styles);
        AddSplitButtonStyles(styles);
        AddDialogStyles(styles);
        return styles;
    }

    private static void AddReferenceControls(Styles styles)
    {
        styles.Add(new Style(x => x.OfType<Window>().Class(OwnLook))
        { Setters = { new Setter(TemplatedControl.BackgroundProperty, Workspace), new Setter(TemplatedControl.ForegroundProperty, Ink) } });
        styles.Add(new Style(x => x.OfType<Button>())
        { Setters = { new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(6)) } });
        styles.Add(new Style(x => x.OfType<TextBox>())
        { Setters = { new Setter(TemplatedControl.BackgroundProperty, Surface), new Setter(TemplatedControl.BorderBrushProperty, Outline),
            new Setter(TemplatedControl.PaddingProperty, new Thickness(8, 2)),
            // A one-line box keeps its text in the vertical middle (the theme puts it at the top of a box taller than the line).
            new Setter(TextBox.VerticalContentAlignmentProperty, VerticalAlignment.Center),
            new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(6)), new Setter(TemplatedControl.ForegroundProperty, Ink) } });
        styles.Add(new Style(x => x.OfType<TextBox>().PropertyEquals(TextBox.AcceptsReturnProperty, true))
        { Setters = { new Setter(TextBox.VerticalContentAlignmentProperty, VerticalAlignment.Top) } });
        styles.Add(new Style(x => x.OfType<ComboBox>())
        { Setters = { new Setter(TemplatedControl.BackgroundProperty, Surface), new Setter(TemplatedControl.BorderBrushProperty, Outline),
            new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(6)), new Setter(TemplatedControl.ForegroundProperty, Ink) } });
        styles.Add(new Style(x => x.OfType<TabItem>())
        { Setters = { new Setter(TemplatedControl.BackgroundProperty, Brushes.Transparent), new Setter(TemplatedControl.ForegroundProperty, MutedInk),
            new Setter(TemplatedControl.PaddingProperty, new Thickness(10, 8)), new Setter(TemplatedControl.FontSizeProperty, SmallFontSize) } });
        styles.Add(new Style(x => x.OfType<TabItem>().Class(":selected"))
        { Setters = { new Setter(TemplatedControl.BackgroundProperty, AccentSoft), new Setter(TemplatedControl.ForegroundProperty, Accent),
            new Setter(TemplatedControl.BorderBrushProperty, Accent), new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(0, 0, 0, 2)) } });
        styles.Add(new Style(x => x.OfType<TabControl>().Class("parameter-tabs").Descendant().OfType<TabItem>().Class(":selected"))
        { Setters = { new Setter(TemplatedControl.BackgroundProperty, Brushes.Transparent), new Setter(TemplatedControl.ForegroundProperty, AccentText),
            new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(0)) } });
        styles.Add(new Style(x => x.OfType<TabControl>().Class("parameter-tabs").Descendant().OfType<TabItem>())
        { Setters = { new Setter(TemplatedControl.PaddingProperty, new Thickness(10, 4)),
            new Setter(TemplatedControl.FontSizeProperty, SidebarFontSize), new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(6)) } });
        // Every check box as the settings windows draw them (orange fill, white tick), every radio button in the same orange. OfType matches the
        // exact type, so ToggleSwitch keeps its own; a template set on the control wins; class ThemeLook opts out.
        styles.Add(SettingsControls.CheckStyle(x => x.OfType<CheckBox>().Not(y => y.Class(SettingsControls.ThemeLook))));
        styles.Add(SettingsControls.RadioStyle(x => x.OfType<RadioButton>().Not(y => y.Class(SettingsControls.ThemeLook))));
        styles.Add(new Style(x => x.OfType<Button>().Class("model-tool"))
        { Setters = { new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(2)), new Setter(TemplatedControl.PaddingProperty, new Thickness(2)),
            new Setter(Layoutable.MinHeightProperty, 40d) } });
        styles.Add(new Style(x => x.OfType<Button>().Class("process-segment"))
        { Setters = { new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(0)),
            new Setter(TemplatedControl.FontSizeProperty, SmallFontSize),
            new Setter(TemplatedControl.FontWeightProperty, FontWeight.Medium) } });
        foreach (var state in new[] { ":pointerover", ":pressed" })
        {
            var captured = state;
            styles.Add(new Style(x => x.OfType<Button>().Class("process-segment").Class(captured)
                .Template().OfType<Avalonia.Controls.Presenters.ContentPresenter>().Name("PART_ContentPresenter"))
            { Setters = { new Setter(Avalonia.Controls.Presenters.ContentPresenter.BackgroundProperty,
                    new Avalonia.Data.Binding("Background") { RelativeSource = new Avalonia.Data.RelativeSource(Avalonia.Data.RelativeSourceMode.TemplatedParent) }),
                new Setter(Avalonia.Controls.Presenters.ContentPresenter.ForegroundProperty,
                    new Avalonia.Data.Binding("Foreground") { RelativeSource = new Avalonia.Data.RelativeSource(Avalonia.Data.RelativeSourceMode.TemplatedParent) }) } });
        }
    }

    /// <summary>Side button states: teal, hover #26A69A, pressed #00897B; disabled #6B6B6B with #ACACAC text, no fading.</summary>
    private static void AddSideButtonStyles(Styles styles)
    {
        static Selector Side(Selector? x) => x.OfType<Button>().Class("side");
        styles.Add(new Style(x => Side(x))
        {
            Setters = { new Setter(TemplatedControl.BackgroundProperty, PrimaryButton), new Setter(TemplatedControl.ForegroundProperty, Brush.Parse("#FEFEFE")),
                new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(0)) }
        });
        styles.Add(new Style(x => Side(x).Class(":pointerover")) { Setters = { new Setter(TemplatedControl.BackgroundProperty, Brush.Parse("#B63A00")) } });
        styles.Add(new Style(x => Side(x).Class(":pressed").Template().OfType<Avalonia.Controls.Presenters.ContentPresenter>().Name("PART_ContentPresenter"))
        { Setters = { new Setter(Avalonia.Controls.Presenters.ContentPresenter.BackgroundProperty, Brush.Parse("#9F3000")) } });
        styles.Add(new Style(x => Side(x).Class(":disabled"))
        {
            Setters = { new Setter(Visual.OpacityProperty, 1d), new Setter(TemplatedControl.BackgroundProperty, ThemePalette.Brush("#E2DFDC")),
                new Setter(TemplatedControl.ForegroundProperty, ThemePalette.Brush("#8A8580")) }
        });
        // SimpleTheme overrides presenter foreground on hover/press; menu text stays white in each state.
        foreach (var state in new[] { "", ":pointerover", ":pressed" })
        {
            var captured = state;
            styles.Add(new Style(x => (captured.Length == 0 ? Side(x) : Side(x).Class(captured)).Class("side-menu-item")
                .Template().OfType<Avalonia.Controls.Presenters.ContentPresenter>().Name("PART_ContentPresenter"))
            { Setters = { new Setter(Avalonia.Controls.Presenters.ContentPresenter.ForegroundProperty, Brushes.White) } });
        }
    }

    private static void AddSplitButtonStyles(Styles styles)
    {
        static Selector Split(Selector? x) => x.OfType<Button>().Class("split-action");
        styles.Add(new Style(x => Split(x)) { Setters = {
            new Setter(TemplatedControl.BackgroundProperty, Brushes.Transparent),
            new Setter(TemplatedControl.ForegroundProperty, Brushes.White),
            new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(0)) } });
        // SimpleTheme sets presenter states independently. The shared outer Border owns the surface;
        // a disabled primary action must not turn half the split button grey.
        foreach (var state in new[] { "", ":disabled", ":pointerover", ":pressed" })
        {
            var captured = state;
            styles.Add(new Style(x => (captured.Length == 0 ? Split(x) : Split(x).Class(captured))
                .Template().OfType<Avalonia.Controls.Presenters.ContentPresenter>().Name("PART_ContentPresenter"))
            { Setters = {
                new Setter(Avalonia.Controls.Presenters.ContentPresenter.BackgroundProperty,
                    captured == ":pressed" ? Brush.Parse("#22000000") : captured == ":pointerover" ? Brush.Parse("#22FFFFFF") : Brushes.Transparent),
                new Setter(Avalonia.Controls.Presenters.ContentPresenter.BorderThicknessProperty, new Thickness(0)),
                new Setter(Avalonia.Controls.Presenters.ContentPresenter.ForegroundProperty, Brushes.White) } });
            styles.Add(new Style(x => (captured.Length == 0 ? Split(x) : Split(x).Class(captured)).Class("split-print")
                .Template().OfType<Avalonia.Controls.Presenters.ContentPresenter>().Name("PART_ContentPresenter"))
            { Setters = { new Setter(Avalonia.Controls.Presenters.ContentPresenter.ForegroundProperty, Ink) } });
        }
        styles.Add(new Style(x => Split(x).Class(":disabled")) { Setters = {
            new Setter(TemplatedControl.BackgroundProperty, Brushes.Transparent), new Setter(Visual.OpacityProperty, .55d) } });
        // Slice plate unavailable looks exactly like an unavailable Print plate: grey surface (MainWindow.SplitButton), ink text faded as print's.
        styles.Add(new Style(x => Split(x).Class(":disabled").Not(y => y.Class("split-print"))
            .Template().OfType<Avalonia.Controls.Presenters.ContentPresenter>().Name("PART_ContentPresenter"))
        { Setters = { new Setter(Avalonia.Controls.Presenters.ContentPresenter.ForegroundProperty, Ink) } });
    }

    // Dialogs (every window except class "shell": main window, splash, first-run guide): white, Choice buttons - Regular grey, default
    // button Confirm teal, 4 px corner, 100 x 32 at least, 14 px text.
    public static readonly IBrush DialogText = ThemePalette.Brush("#262E30", "#E5E5E6");
    public static WrapPanel DialogButtonRow(double spacing = 8) =>
        new() { ItemSpacing = spacing, LineSpacing = 8, HorizontalAlignment = HorizontalAlignment.Right };

    public const string OwnLook = "shell";
    private static void AddDialogStyles(Styles styles)
    {
        // Window subclasses style as Window, so the windows with a look of their own opt out by class.
        static Selector Dialogs(Selector? x) => x.OfType<Window>().Not(y => y.Class(OwnLook));
        styles.Add(new Style(x => Dialogs(x))
        { Setters = { new Setter(TemplatedControl.BackgroundProperty, Surface), new Setter(TemplatedControl.ForegroundProperty, DialogText) } });
        Selector Buttons(Selector? x) => Dialogs(x).Descendant().OfType<Button>().Not(y => y.Class("tool")).Not(y => y.Class("notebook"));
        void State(Func<Selector?, Selector> selector, string background, string foreground, string? darkBackground = null, string? darkForeground = null) =>
            styles.Add(new Style(selector)
            {
                Setters = { new Setter(TemplatedControl.BackgroundProperty, ThemePalette.Brush(background, darkBackground ?? background)),
                    new Setter(TemplatedControl.ForegroundProperty, ThemePalette.Brush(foreground, darkForeground ?? foreground)),
                    new Setter(TemplatedControl.BorderBrushProperty, ThemePalette.Brush(background, darkBackground ?? background)) }
            });
        styles.Add(new Style(x => Buttons(x))
        {
            Setters = { new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(1)),
                new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(4)),
                new Setter(TemplatedControl.PaddingProperty, new Thickness(12, 6)),
                new Setter(Layoutable.MinWidthProperty, 100d), new Setter(Layoutable.MinHeightProperty, 32d),
                new Setter(TemplatedControl.FontSizeProperty, BodyFontSize),
                new Setter(ContentControl.HorizontalContentAlignmentProperty, Avalonia.Layout.HorizontalAlignment.Center),
                new Setter(ContentControl.VerticalContentAlignmentProperty, Avalonia.Layout.VerticalAlignment.Center) }
        });
        // A plugin dialog's buttons (and the rows / tiles drawn as buttons) take its 14 px, after the line above so it wins.
        styles.Add(new Style(x => x.OfType<Window>().Class(PluginLook).Descendant().OfType<Button>())
        { Setters = { new Setter(TemplatedControl.FontSizeProperty, PluginFontSize) } });
        // Dark pairs after Bambu's grey ramp (#DBDBDB -> #4A4A51, text #262E30 -> #EFEFF0); orange stays.
        State(x => Buttons(x), "#DFDFDF", "#262E30", "#4C4C55", "#EFEFF0");
        State(x => Buttons(x).Class(":pointerover"), "#D4D4D4", "#262E30", "#5A5A63", "#EFEFF0");
        State(x => Buttons(x).PropertyEquals(Button.IsDefaultProperty, true), "#FF6B1C", "#FEFEFE");
        State(x => Buttons(x).PropertyEquals(Button.IsDefaultProperty, true).Class(":pointerover"), "#FF8F38", "#FEFEFE");
        State(x => Buttons(x).Class(":disabled"), "#DFDFDF", "#6B6A6A", "#3E3E45", "#8A8A8F");
    }

    /// <summary>Filament colour chip with its number; a thin darker border keeps light chips visible, the number is black or white by
    /// luminance.</summary>
    public static Border FilamentBadge(Color color, string text, double size = 20, double fontSize = SmallFontSize)
    {
        var edge = Color.FromRgb((byte)(color.R * 0.6), (byte)(color.G * 0.6), (byte)(color.B * 0.6));
        return new Border
        {
            Width = size, Height = size, CornerRadius = new CornerRadius(3), Background = new SolidColorBrush(color),
            BorderBrush = new SolidColorBrush(edge), BorderThickness = new Thickness(1),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Child = new TextBlock { Text = text, FontSize = fontSize, Foreground = BadgeText(color),
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center }
        };
    }

    /// <summary>Black or white text for a chip colour (BT.601 luminance).</summary>
    public static IBrush BadgeText(Color color) => color.R * 0.299 + color.G * 0.587 + color.B * 0.114 < 150 ? Brushes.White : Brushes.Black;

    /// <summary>A link underline: 1 px, 0.16 em under the baseline for every run. The fonts' own underline (Noto Sans SC's sits inside
    /// the bottom of Chinese glyphs and Latin runs get their own height) looked broken under mixed or Chinese text (owner 12-12).</summary>
    public static TextDecorationCollection Underline() => new()
    {
        new TextDecoration { Location = TextDecorationLocation.Baseline, StrokeOffset = 0.16, StrokeOffsetUnit = TextDecorationUnit.FontRenderingEmSize,
            StrokeThickness = 1, StrokeThicknessUnit = TextDecorationUnit.Pixel }
    };

    public static ShellIcon Icon(string name, double size = 18, string? css = null) => new(name, size, css);
}
