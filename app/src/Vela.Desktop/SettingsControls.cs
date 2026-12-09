using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Path = Avalonia.Controls.Shapes.Path;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
namespace Vela.Desktop;

/// <summary>The settings windows draw their check boxes, drop-down lists and small buttons as Bambu Studio's own widgets do, in
/// this app's orange instead of Bambu's green. Applied per window (<see cref="Apply"/>), so the main window and the other dialogs
/// keep their look; in the main window only the parameter pages take the check boxes (<see cref="CheckScope"/>).</summary>
internal static class SettingsControls
{
    /// <summary>The class of a small white button with a dark outline (Bambu's "Browse").</summary>
    public const string SmallButton = "settings-small";
    /// <summary>The class of a light grey bottom button (Bambu's "Reset preferences").</summary>
    public const string BottomButton = "settings-bottom";

    // Every state is an 18 DIP bitmap; check_on fills a 16 x 16 square (1 in, corner 1), check_off strokes a 15 x 15 one (1.5 in, so
    // the 1 DIP line covers the same 16 x 16 square).
    public const double CheckSize = 18, CheckSquare = 16;
    private const string TickGeometry = "M4.35537 8.5374L8.30284 11.9361C8.71855 12.294 9.34501 12.2502 9.70687 11.838L14.8175 6.01521";
    private const string HalfGeometry = "M4 9L14 9";
    // 144 wide (PreferencesWindow.ControlWidth); 22 DIP high as Bambu's read-only ComboBox. The arrow (16 DIP) sits 5 px in on the
    // left and the text starts a fifth of the arrow after it.
    public const double ComboHeight = 22, ComboFontSize = 13, ArrowSize = 16, ArrowLeft = 4, ComboTextLeft = 23;
    private const string ArrowGeometry = "M12.75 6.25L7.75 9.75L2.75 6.25";
    // 58 x 22, corner 4, 8 pt = 10.7 DIP on Windows.
    public const double SmallButtonWidth = 58, SmallButtonHeight = 22, SmallButtonFontSize = 11;
    // 10 pt = 13.3 DIP, corner 6, padding 10 x 8 px.
    public const double BottomButtonFontSize = 13;

    // Bambu's light colour with its dark pair; BrandGreen / its hover / pressed become the accent #FF6B1C / #FF8F38 / #C94400 (dark:
    // x0.82 per channel, as ThemePalette's own orange pair).
    private static readonly IBrush AccentFill = ShellStyles.Accent;
    private static readonly IBrush AccentHover = ThemePalette.Brush("#FF8F38", "#D1752E");
    private static readonly IBrush AccentPressed = ThemePalette.Brush("#C94400", "#A53800");
    private static readonly IBrush CheckOff = ThemePalette.Brush("#ACACAC", "#ACACAC");
    private static readonly IBrush CheckDisabled = ThemePalette.Brush("#CECECE");          // dark #54545B
    private static readonly IBrush ComboBorder = ThemePalette.Brush("#DBDBDB");
    private static readonly IBrush ComboFocused = ShellStyles.AccentSoft;
    private static readonly IBrush ComboDisabled = ThemePalette.Brush("#F0F0F1");
    private static readonly IBrush ComboText = ThemePalette.Brush("#262E30");
    private static readonly IBrush DisabledText = ThemePalette.Brush("#909090");
    private static readonly IBrush ItemText = ThemePalette.Brush("#363636");
    private static readonly IBrush Arrow = ThemePalette.Brush("#A9A9A9", "#A9A9A9");
    private static readonly IBrush White = ShellStyles.Surface;
    private static readonly IBrush BottomFill = ThemePalette.Brush("#EEEEEE");
    private static readonly IBrush BottomDisabled = ThemePalette.Brush("#CECECE");
    private static readonly IBrush BottomBorder = ThemePalette.Brush("#CECECE");
    private static readonly IBrush BottomBorderDisabled = ThemePalette.Brush("#F0F0F1");
    private static readonly IBrush BottomText = ThemePalette.Brush("#000000");
    private static readonly IBrush BottomTextDisabled = ThemePalette.Brush("#C0C0C0");

    /// <summary>The class of a control whose check boxes take the settings look (<see cref="CheckStyle"/>) without the rest of
    /// <see cref="Apply"/>. Every check box takes it (ShellStyles.Create); the class stays on the parameter pages as their marker.</summary>
    public const string CheckScope = "settings-checks";

    public static Style CheckStyle(Func<Selector?, Selector> selector) => new(selector)
    { Setters = { new Setter(TemplatedControl.TemplateProperty, CheckTemplate()), new Setter(TemplatedControl.PaddingProperty, new Thickness(0)),
        new Setter(Layoutable.MinWidthProperty, 0d) } };

    /// <summary>Gives <paramref name="window"/>'s check boxes and drop-down lists Bambu's look, and its buttons of class
    /// <see cref="SmallButton"/> / <see cref="BottomButton"/> theirs. Templates set on a control itself stay.</summary>
    public static void Apply(Window window)
    {
        window.Styles.Add(CheckStyle(x => x.OfType<CheckBox>()));
        window.Styles.Add(new Style(x => x.OfType<ComboBox>())
        { Setters = { new Setter(TemplatedControl.TemplateProperty, ComboTemplate()), new Setter(Layoutable.MinHeightProperty, ComboHeight),
            new Setter(TemplatedControl.FontSizeProperty, ComboFontSize) } });
        // The list's rows in #363636, the row under the pointer and the chosen row on the light brand tint (#EDFAF2), the row under the
        // pointer outlined in the brand colour.
        window.Styles.Add(new Style(x => x.OfType<ComboBoxItem>())
        { Setters = { new Setter(TemplatedControl.ForegroundProperty, ItemText) } });
        static Selector Row(Selector? x, string? state = null, string? state2 = null)
        {
            var s = x.OfType<ComboBoxItem>();
            if (state is not null) s = s.Class(state);
            if (state2 is not null) s = s.Class(state2);
            return s.Template().OfType<ContentPresenter>().Name("PART_ContentPresenter");
        }
        void RowState(Func<Selector?, Selector> selector, IBrush background, IBrush border) =>
            window.Styles.Add(new Style(selector)
            { Setters = { new Setter(ContentPresenter.BackgroundProperty, background), new Setter(ContentPresenter.BorderBrushProperty, border),
                new Setter(ContentPresenter.BorderThicknessProperty, new Thickness(1)), new Setter(ContentPresenter.ForegroundProperty, ItemText) } });
        RowState(x => Row(x), Brushes.Transparent, Brushes.Transparent);
        RowState(x => Row(x, ":selected"), ComboFocused, ComboFocused);
        RowState(x => Row(x, ":pointerover"), ComboFocused, AccentFill);
        RowState(x => Row(x, ":selected", ":pointerover"), ComboFocused, AccentFill);
        window.Styles.Add(new Style(x => Row(x, ":disabled")) { Setters = { new Setter(ContentPresenter.ForegroundProperty, DisabledText) } });
        window.Styles.Add(new Style(x => x.OfType<Button>().Class(SmallButton))
        { Setters = { new Setter(TemplatedControl.TemplateProperty, ButtonTemplate(small: true)), new Setter(TemplatedControl.FontSizeProperty, SmallButtonFontSize),
            new Setter(Layoutable.MinWidthProperty, SmallButtonWidth), new Setter(Layoutable.MinHeightProperty, 0d), new Setter(Layoutable.HeightProperty, SmallButtonHeight),
            new Setter(TemplatedControl.PaddingProperty, new Thickness(7, 0)), new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(4)),
            new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(1)), new Setter(Visual.OpacityProperty, 1d),
            new Setter(ContentControl.HorizontalContentAlignmentProperty, HorizontalAlignment.Center),
            new Setter(ContentControl.VerticalContentAlignmentProperty, VerticalAlignment.Center) } });
        window.Styles.Add(new Style(x => x.OfType<Button>().Class(BottomButton))
        { Setters = { new Setter(TemplatedControl.TemplateProperty, ButtonTemplate(small: false)), new Setter(TemplatedControl.FontSizeProperty, BottomButtonFontSize),
            new Setter(Layoutable.MinWidthProperty, 0d), new Setter(Layoutable.MinHeightProperty, 0d),
            new Setter(TemplatedControl.PaddingProperty, new Thickness(7, 4)), new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(6)),
            new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(1)), new Setter(Visual.OpacityProperty, 1d),
            new Setter(ContentControl.HorizontalContentAlignmentProperty, HorizontalAlignment.Center),
            new Setter(ContentControl.VerticalContentAlignmentProperty, VerticalAlignment.Center) } });
    }

    private static FuncControlTemplate<CheckBox> CheckTemplate() => new((owner, scope) =>
    {
        var square = new Border { Name = "SettingsCheckSquare", Width = CheckSquare, Height = CheckSquare, CornerRadius = new CornerRadius(1),
            BorderThickness = new Thickness(1), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var tick = new Path { Name = "SettingsCheckTick", Data = Geometry.Parse(TickGeometry), Stroke = Brushes.White, StrokeThickness = 1.2,
            StrokeLineCap = PenLineCap.Round, Stretch = Stretch.None, IsHitTestVisible = false };
        var half = new Path { Data = Geometry.Parse(HalfGeometry), Stroke = Brushes.White, StrokeThickness = 1, StrokeLineCap = PenLineCap.Round,
            Stretch = Stretch.None, IsHitTestVisible = false };
        var glyph = new Panel { Width = CheckSize, Height = CheckSize, VerticalAlignment = VerticalAlignment.Center, Children = { square, tick, half } };
        var presenter = new ContentPresenter
        {
            Name = "PART_ContentPresenter", VerticalAlignment = VerticalAlignment.Center,
            [!ContentPresenter.ContentProperty] = new TemplateBinding(ContentControl.ContentProperty),
            [!ContentPresenter.ContentTemplateProperty] = new TemplateBinding(ContentControl.ContentTemplateProperty),
        };
        scope.Register(presenter.Name, presenter);
        void Update()
        {
            var on = owner.IsChecked == true; var mixed = owner.IsChecked is null;
            var filled = on || mixed;
            var enabled = owner.IsEffectivelyEnabled; var hover = enabled && owner.IsPointerOver;
            square.Background = !filled ? (enabled ? Brushes.Transparent : CheckDisabled) : !enabled ? CheckDisabled : hover ? AccentHover : AccentFill;
            square.BorderBrush = filled ? square.Background : hover || enabled && owner.Classes.Contains("modified") ? AccentFill : CheckOff;
            tick.IsVisible = on; half.IsVisible = mixed;
            presenter.Margin = new Thickness(owner.Content is null ? 0 : 6, 0, 0, 0);
            presenter.IsVisible = owner.Content is not null;
        }
        Update();
        owner.Classes.CollectionChanged += (_, _) => Update();
        owner.PropertyChanged += (_, e) =>
        {
            if (e.Property == ToggleButton.IsCheckedProperty || e.Property == InputElement.IsPointerOverProperty
                || e.Property == InputElement.IsEffectivelyEnabledProperty || e.Property == ContentControl.ContentProperty) Update();
        };
        return GlyphAndContent(glyph, presenter);
    });

    private static Grid GlyphAndContent(Control glyph, ContentPresenter presenter)
    {
        presenter[!Layoutable.HorizontalAlignmentProperty] = new TemplateBinding(ContentControl.HorizontalContentAlignmentProperty);
        Grid.SetColumn(presenter, 1);
        return new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"), Background = Brushes.Transparent, Children = { glyph, presenter },
            [!Layoutable.MarginProperty] = new TemplateBinding(TemplatedControl.PaddingProperty),
        };
    }

    /// <summary>The class of a check box or radio button that keeps the theme's own look (none in the app today; for a plug-in or a
    /// future control drawn as something else).</summary>
    public const string ThemeLook = "theme-look";

    /// <summary>Bambu's RadioBox (18 DIP): on = a 16 DIP disc in the brand colour with a white dot of radius 3, off = a 15 DIP grey
    /// ring, disabled = a light grey disc.</summary>
    /// <summary>Bambu's read-only drop-down (thin border, arrow left of the text) for other places than the settings windows.</summary>
    public static Style ComboStyle(Func<Selector?, Selector> selector) => new(selector)
    { Setters = { new Setter(TemplatedControl.TemplateProperty, ComboTemplate()), new Setter(Layoutable.MinHeightProperty, ComboHeight),
        new Setter(TemplatedControl.FontSizeProperty, ComboFontSize) } };

    public static Style RadioStyle(Func<Selector?, Selector> selector) => new(selector)
    { Setters = { new Setter(TemplatedControl.TemplateProperty, RadioTemplate()), new Setter(TemplatedControl.PaddingProperty, new Thickness(0)),
        new Setter(Layoutable.MinWidthProperty, 0d) } };

    private static readonly IBrush RadioBanFill = ThemePalette.Brush("#F1F1F1");   // dark #36363B
    private static readonly IBrush RadioBanRing = ThemePalette.Brush("#DBDBDB");   // dark #4A4A51

    private static FuncControlTemplate<RadioButton> RadioTemplate() => new((owner, scope) =>
    {
        var disc = new Ellipse { Name = "SettingsRadioDisc", Width = CheckSquare, Height = CheckSquare, StrokeThickness = 1,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var dot = new Ellipse { Name = "SettingsRadioDot", Width = 6, Height = 6, Fill = Brushes.White, IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var glyph = new Panel { Width = CheckSize, Height = CheckSize, VerticalAlignment = VerticalAlignment.Center, Children = { disc, dot } };
        var presenter = new ContentPresenter
        {
            Name = "PART_ContentPresenter", VerticalAlignment = VerticalAlignment.Center,
            [!ContentPresenter.ContentProperty] = new TemplateBinding(ContentControl.ContentProperty),
            [!ContentPresenter.ContentTemplateProperty] = new TemplateBinding(ContentControl.ContentTemplateProperty),
        };
        scope.Register(presenter.Name, presenter);
        void Update()
        {
            var on = owner.IsChecked == true;
            var enabled = owner.IsEffectivelyEnabled; var hover = enabled && owner.IsPointerOver;
            disc.Fill = !enabled ? RadioBanFill : on ? (hover ? AccentHover : AccentFill) : Brushes.Transparent;
            disc.Stroke = !enabled ? RadioBanRing : on ? disc.Fill : hover ? AccentFill : CheckOff;
            dot.IsVisible = on && enabled;
            presenter.Margin = new Thickness(owner.Content is null ? 0 : 6, 0, 0, 0);
            presenter.IsVisible = owner.Content is not null;
        }
        Update();
        owner.PropertyChanged += (_, e) =>
        {
            if (e.Property == ToggleButton.IsCheckedProperty || e.Property == InputElement.IsPointerOverProperty
                || e.Property == InputElement.IsEffectivelyEnabledProperty || e.Property == ContentControl.ContentProperty) Update();
        };
        return GlyphAndContent(glyph, presenter);
    });

    /// <summary>The read-only ComboBox: thin border, square corners, the arrow left of the text.</summary>
    private static FuncControlTemplate<ComboBox> ComboTemplate() => new((owner, scope) =>
    {
        var arrow = new Path { Name = "SettingsComboArrow", Data = Geometry.Parse(ArrowGeometry), Stroke = Arrow, StrokeThickness = 1, StrokeLineCap = PenLineCap.Round,
            Width = ArrowSize, Height = ArrowSize, Stretch = Stretch.None, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(ArrowLeft, 0, 0, 0), IsHitTestVisible = false };
        var presenter = new ContentPresenter
        {
            Name = "ContentPresenter", Margin = new Thickness(ComboTextLeft, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center,
            [!ContentPresenter.ContentProperty] = new TemplateBinding(ComboBox.SelectionBoxItemProperty),
            [!ContentPresenter.ContentTemplateProperty] = new TemplateBinding(ItemsControl.ItemTemplateProperty),
            [!ContentPresenter.HorizontalContentAlignmentProperty] = new TemplateBinding(ContentControl.HorizontalContentAlignmentProperty),
        };
        var placeholder = new TextBlock
        {
            Margin = presenter.Margin, VerticalAlignment = VerticalAlignment.Center, Foreground = DisabledText, IsHitTestVisible = false,
            [!TextBlock.TextProperty] = new TemplateBinding(ComboBox.PlaceholderTextProperty),
            [!Visual.IsVisibleProperty] = new TemplateBinding(ComboBox.SelectionBoxItemProperty) { Converter = Avalonia.Data.Converters.ObjectConverters.IsNull },
        };
        var items = new ItemsPresenter { Name = "PART_ItemsPresenter", [!ItemsPresenter.ItemsPanelProperty] = new TemplateBinding(ItemsControl.ItemsPanelProperty) };
        var list = new Border
        {
            Background = White, BorderBrush = ComboBorder, BorderThickness = new Thickness(1), [Avalonia.Controls.Documents.TextElement.ForegroundProperty] = ItemText,
            Child = new ScrollViewer { Content = items, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
        };
        var popup = new Popup
        {
            Name = "PART_Popup", Child = list, IsLightDismissEnabled = true, InheritsTransform = true, Placement = PlacementMode.Bottom, PlacementTarget = owner,
            [!Popup.IsOpenProperty] = new TemplateBinding(ComboBox.IsDropDownOpenProperty) { Mode = BindingMode.TwoWay },
            [!Layoutable.MaxHeightProperty] = new TemplateBinding(ComboBox.MaxDropDownHeightProperty),
        };
        // As wide as the widest item, never narrower than the box.
        popup.Opened += (_, _) => list.MinWidth = owner.Bounds.Width;
        scope.Register(presenter.Name, presenter); scope.Register(items.Name, items); scope.Register(popup.Name, popup);
        var frame = new Border
        {
            Name = "SettingsComboFrame", BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(0),
            [!Layoutable.MinHeightProperty] = new TemplateBinding(Layoutable.MinHeightProperty),
            Child = new Panel { Children = { arrow, placeholder, presenter, popup } },
        };
        void Update()
        {
            var enabled = owner.IsEffectivelyEnabled;
            frame.Background = !enabled ? ComboDisabled : owner.IsKeyboardFocusWithin || owner.IsDropDownOpen ? ComboFocused : White;
            frame.BorderBrush = enabled && (owner.IsPointerOver || owner.IsDropDownOpen) ? AccentFill : ComboBorder;
            presenter.Foreground = enabled ? ComboText : DisabledText;
        }
        Update();
        owner.PropertyChanged += (_, e) =>
        {
            if (e.Property == InputElement.IsPointerOverProperty || e.Property == InputElement.IsEffectivelyEnabledProperty
                || e.Property == InputElement.IsKeyboardFocusWithinProperty || e.Property == ComboBox.IsDropDownOpenProperty) Update();
        };
        return frame;
    });

    /// <summary>Bambu's Button with the colours Preferences.cpp gives the Browse button (<paramref name="small"/>) or the bottom
    /// buttons. The colours follow the state here, so the theme's hover and press styles do not repaint it.</summary>
    private static FuncControlTemplate<Button> ButtonTemplate(bool small) => new((owner, scope) =>
    {
        var presenter = new ContentPresenter
        {
            Name = "PART_ContentPresenter",
            [!ContentPresenter.ContentProperty] = new TemplateBinding(ContentControl.ContentProperty),
            [!ContentPresenter.ContentTemplateProperty] = new TemplateBinding(ContentControl.ContentTemplateProperty),
            [!ContentPresenter.PaddingProperty] = new TemplateBinding(TemplatedControl.PaddingProperty),
            [!ContentPresenter.CornerRadiusProperty] = new TemplateBinding(TemplatedControl.CornerRadiusProperty),
            [!ContentPresenter.BorderThicknessProperty] = new TemplateBinding(TemplatedControl.BorderThicknessProperty),
            [!ContentPresenter.HorizontalContentAlignmentProperty] = new TemplateBinding(ContentControl.HorizontalContentAlignmentProperty),
            [!ContentPresenter.VerticalContentAlignmentProperty] = new TemplateBinding(ContentControl.VerticalContentAlignmentProperty),
        };
        scope.Register(presenter.Name, presenter);
        void Update()
        {
            var enabled = owner.IsEffectivelyEnabled; var hover = enabled && owner.IsPointerOver; var pressed = enabled && owner.IsPressed;
            if (small)
            {
                // White, hovered / pressed brand colour; border and text TextPrimary, disabled TextDisabled.
                presenter.Background = !enabled ? White : pressed ? AccentPressed : hover ? AccentHover : White;
                presenter.BorderBrush = presenter.Foreground = enabled ? ComboText : DisabledText;
            }
            else
            {
                // Grey300, hovered brand colour, disabled Grey400; border and text are Button / StaticBox defaults.
                presenter.Background = !enabled ? BottomDisabled : hover ? AccentHover : BottomFill;
                presenter.BorderBrush = enabled ? BottomBorder : BottomBorderDisabled;
                presenter.Foreground = enabled ? BottomText : BottomTextDisabled;
            }
        }
        Update();
        owner.PropertyChanged += (_, e) =>
        {
            if (e.Property == InputElement.IsPointerOverProperty || e.Property == InputElement.IsEffectivelyEnabledProperty
                || e.Property == Button.IsPressedProperty) Update();
        };
        return presenter;
    });
}
