using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Vela.Application;
using Vela.Contracts;
using Vela.Rendering;
using AvaloniaPoint = Avalonia.Point;

namespace Vela.Desktop;

/// <summary>The tool icons of the painting panels.</summary>
internal enum PaintPanelTool { Circle, Sphere, Triangle, HeightRange, Fill, GapFill }

// The painting panels laid out as Bambu Studio draws them; the app's orange replaces Bambu's green.
public partial class MainWindow
{
    // ImGui units at Bambu's 15 px panel font: scaled(x) = 15 x.
    internal const double PaintItemSpacing = 10;
    internal const double PaintSwatchSize = GizmoFrameHeight;
    internal const double PaintSwatchStep = 2 * 4 + 1.5 * GizmoImGuiFont;
    internal const int PaintSwatchesPerLine = 8;
    internal const double PaintToolButtonWidth = 16 + 2 * 4, PaintToolStep = 2 * 4 + 1.75 * GizmoImGuiFont;
    internal const double PaintSliderWidth = 7 * GizmoImGuiFont;
    internal const double PaintSliderToBox = 20 - 8;
    internal const double PaintTipFontSize = 12;
    internal const double GapAreaMaximum = 5, GapAreaStep = 0.2;

    private static readonly IBrush PaintGroupBrush = ThemePalette.Brush("#EEEEEE", "#3E3E45");
    private static readonly IBrush PaintSeparatorBrush = ThemePalette.Brush("#EDEDED", "#3D3D45");
    private static readonly IBrush PaintHoverBrush = ThemePalette.Brush("#EEEEEE", "#49494E");
    private static readonly IBrush PaintButtonBorder = ThemePalette.Brush("#DBDBDB", "#4A4A51");
    private static readonly IBrush PaintSliderTrack = ThemePalette.Brush("#CFCFCF", "#5A5A62");

    private Border? paintPanel;
    private Control? paintSceneHost;
    private Border? paintGroup;
    private TextBlock? paintStateLabel, paintToolLabel, paintNote;
    private WrapPanel? paintSwatches;
    private StackPanel? paintToolRow, paintAxisRow, paintFillModes;
    private Border? paintHelp;
    private readonly Dictionary<PaintPanelTool, Button> paintToolButtons = [];
    private readonly Dictionary<string, (Grid Row, TextBlock Label, Slider Slider, TextBox Box)> paintValueRows = [];
    private CheckBox? paintVertical, paintHorizontal, paintKeepHorizontal, paintHeightNearMouse, paintOverhangOnly;
    private RadioButton? paintEdgeDetection, paintSameColor;
    private Button? paintClearAll, paintPerform, paintResetDirection;
    private Border? paintSectionSeparator, paintAxisSeparator, paintKeepSeparator, paintOverhangSeparator;
    private readonly HashSet<Button> paintSelectedButtons = [];
    private PaintPanelTool paintPanelTool = PaintPanelTool.Circle;
    private bool paintSameColorFill;
    private bool paintPanelLoading;

    internal PaintTool SelectedPaintTool => paintTool;
    internal bool PaintSphereSelected => paintSphere;
    internal bool PaintEraserOn => paintErase;
    internal int PaintFilament => paintFilament;
    internal PaintPanelTool CurrentPanelTool => paintPanelTool;

    private double RowValue(string key, double fallback) => paintValueRows.TryGetValue(key, out var r) ? r.Slider.Value : fallback;
    private double PaintBrushRadius => RowValue("Brush", DefaultBrushRadius);
    private double PaintHeightValue => RowValue("HeightRange", 0.2);
    private double PaintFillAngleValue => RowValue("Fill", 30);
    private double PaintGapArea => RowValue("GapFill", 0);
    private double PaintHighlightValue => RowValue("Highlight", 0);
    internal double PaintSectionValue => RowValue("Section", 0);
    /// <summary>The fill's angle as the stroke takes it: -1 for "Connected same color" (smart fill angle -1).</summary>
    private float PaintStrokeAngle => paintTool == PaintTool.BucketFill && paintSameColorFill ? -1f : (float)PaintFillAngleValue;
    internal float PaintStrokeAngleForTests => PaintStrokeAngle;
    internal int PaintStateForTests(bool right) => PaintStateFor(new PaintPointerEvent(PaintPointerKind.Down, null, false, default, right));
    private bool PaintOverhangOnly => paintTarget == PaintTarget.Support && paintOverhangOnly?.IsChecked == true;

    /// <summary>Bambu Studio's wording for the panel (context "paint" in the supplements), else the app catalogue.</summary>
    internal static string PaintText(string source)
    {
        var bambu = LocalText.Get(source, PaintTextContext);
        return !ReferenceEquals(bambu, source) && bambu != source ? bambu : LocalText.Get(source);
    }
    internal const string PaintTextContext = "paint";

    private Control CreatePaintPanel()
    {
        // The body keeps 10 of the window padding as its own margin so the group block can reach into it inside the scroller.
        var content = new StackPanel { Name = "PaintPanelBody", Spacing = PaintItemSpacing, MinWidth = PaintSwatchesPerLine * PaintSwatchStep + 0.5 * GizmoImGuiFont,
            Margin = new Thickness(GizmoWindowPadding.Left - 10, 0, GizmoWindowPadding.Right - 10, 0) };
        Grid.SetIsSharedSizeScope(content, true);

        // The colour painting's group: a grey block (rounding 5) from 10 left / 7 above the content to the window's right.
        paintStateLabel = new TextBlock { Name = "PaintGroupTitle" };
        paintSwatches = new WrapPanel { Name = "PaintSwatches", Orientation = Orientation.Horizontal, MaxWidth = PaintSwatchesPerLine * PaintSwatchStep };
        paintGroup = new Border { Name = "PaintGroup", Background = PaintGroupBrush, CornerRadius = new CornerRadius(5),
            Padding = new Thickness(10, 7, 10, 7), Margin = new Thickness(-10, -3, -10, 0),
            Child = new StackPanel { Spacing = 6, Children = { paintStateLabel, paintSwatches } } };
        content.Children.Add(paintGroup);

        paintToolLabel = new TextBlock { Name = "PaintToolTypeLabel" };
        content.Children.Add(paintToolLabel);
        paintToolRow = new StackPanel { Name = "PaintToolRow", Orientation = Orientation.Horizontal, Spacing = PaintToolStep - PaintToolButtonWidth };
        foreach (var (tool, icon) in new[] { (PaintPanelTool.Circle, "circle_paint"), (PaintPanelTool.Sphere, "toolbar_modifier_sphere"),
                     (PaintPanelTool.Triangle, "triangle_paint"), (PaintPanelTool.HeightRange, "height_range"), (PaintPanelTool.Fill, "fill_paint"),
                     (PaintPanelTool.GapFill, "gap_fill") })
        {
            var button = PaintFlatButton("PaintTool" + tool);
            button.Content = new ShellIcon(icon, 16, null);
            button.Width = PaintToolButtonWidth; button.Height = GizmoFrameHeight; button.Padding = new Thickness(0);
            button.CornerRadius = new CornerRadius(1);
            button.Click += (_, _) => SelectPaintTool(tool);
            paintToolButtons[tool] = button; paintToolRow.Children.Add(button);
        }
        content.Children.Add(paintToolRow);

        paintOverhangOnly = PaintCheckBox("PaintOverhangOnly");
        content.Children.Add(paintOverhangOnly);
        paintOverhangSeparator = PaintSeparator();
        content.Children.Add(paintOverhangSeparator);

        AddPaintValueRow(content, "Brush", "PaintBrushSize", MinimumBrushRadius, MaximumBrushRadius, DefaultBrushRadius);
        paintFillModes = new StackPanel { Name = "PaintFillModes", Orientation = Orientation.Horizontal, Spacing = 12 };
        // No GroupName: a named group is shared with the radio buttons of other windows until they are attached; the pair is kept
        // exclusive here instead.
        paintEdgeDetection = new RadioButton { Name = "PaintEdgeDetection", IsChecked = true };
        paintSameColor = new RadioButton { Name = "PaintSameColor" };
        foreach (var radio in new[] { paintEdgeDetection, paintSameColor })
        {
            radio.SetValue(TemplatedControl.FontSizeProperty, GizmoFontSize); radio.MinHeight = 0;
            var same = ReferenceEquals(radio, paintSameColor);
            radio.IsCheckedChanged += (_, _) => { if (!paintPanelLoading && radio.IsChecked == true) SetPaintFillMode(same); };
            paintFillModes.Children.Add(radio);
        }
        content.Children.Add(paintFillModes);
        AddPaintValueRow(content, "Fill", "PaintFillAngle", 0, 90, 30, decimals: 0, unit: "°");
        AddPaintValueRow(content, "HeightRange", "PaintHeightRange", 0.1, 8, 0.2, unit: "mm");
        paintHeightNearMouse = PaintCheckBox("PaintHeightNearMouse");
        content.Children.Add(paintHeightNearMouse);
        AddPaintValueRow(content, "GapFill", "PaintGapArea", 0, GapAreaMaximum, 0);
        AddPaintValueRow(content, "Highlight", "PaintHighlightAngle", 0, 90, 0, decimals: 0);
        paintValueRows["GapFill"].Slider.PropertyChanged += (_, e) => { if (e.Property == RangeBase.ValueProperty) _ = RefreshGapPreviewAsync(); };
        paintValueRows["Highlight"].Slider.PropertyChanged += (_, e) =>
        { if (e.Property == RangeBase.ValueProperty && PaintModeActive && paintTarget == PaintTarget.Support) viewport.PaintOverhangDegrees = (float)PaintHighlightValue; };

        paintSectionSeparator = PaintSeparator();
        content.Children.Add(paintSectionSeparator);
        AddPaintValueRow(content, "Section", "PaintSection", 0, 1, 0);
        paintResetDirection = PaintFlatButton("PaintResetDirection");
        paintResetDirection.Padding = new Thickness(6, 2); paintResetDirection.CornerRadius = new CornerRadius(2); paintResetDirection.BorderThickness = new Thickness(1);
        paintResetDirection.HorizontalAlignment = HorizontalAlignment.Left; paintResetDirection.VerticalAlignment = VerticalAlignment.Center;
        paintResetDirection.Margin = new Thickness(0, 0, 8, 0);
        paintResetDirection.Click += (_, _) => ResetPaintSection();
        RefreshPaintButton(paintResetDirection);
        AddAt(paintValueRows["Section"].Row, paintResetDirection);
        paintValueRows["Section"].Slider.PropertyChanged += (_, e) => { if (e.Property == RangeBase.ValueProperty) ApplyPaintSection(); };

        paintAxisSeparator = PaintSeparator();
        content.Children.Add(paintAxisSeparator);
        paintVertical = PaintCheckBox("PaintVertical");
        paintHorizontal = PaintCheckBox("PaintHorizontal");
        paintVertical.IsCheckedChanged += (_, _) => { if (paintVertical.IsChecked == true) paintHorizontal.IsChecked = false; ApplyPaintAxisLock(); };
        paintHorizontal.IsCheckedChanged += (_, _) => { if (paintHorizontal.IsChecked == true) paintVertical.IsChecked = false; ApplyPaintAxisLock(); };
        paintAxisRow = new StackPanel { Name = "PaintAxisRow", Orientation = Orientation.Horizontal, Spacing = 16, Children = { paintVertical, paintHorizontal } };
        content.Children.Add(paintAxisRow);
        paintKeepHorizontal = PaintCheckBox("PaintKeepHorizontal");
        paintKeepHorizontal.IsCheckedChanged += (_, _) => OnKeepHorizontalChanged();
        content.Children.Add(paintKeepHorizontal);
        AddPaintValueRow(content, "Rotate", "PaintRotateHorizontally", -180, 180, 0, decimals: 0, unit: "°");
        paintValueRows["Rotate"].Slider.PropertyChanged += (_, e) =>
        { if (e.Property == RangeBase.ValueProperty && !paintPanelLoading && paintKeepHorizontal.IsChecked == true) viewport.LookHorizontal(paintValueRows["Rotate"].Slider.Value * Math.PI / 180, PaintPivot); };
        viewport.CameraDirectionChanged += () => { if (paintKeepHorizontal.IsChecked == true && !viewport.CameraLevel) paintKeepHorizontal.IsChecked = false; };
        paintKeepSeparator = PaintSeparator();
        content.Children.Add(paintKeepSeparator);

        paintNote = new TextBlock { Name = "PaintNote", TextWrapping = TextWrapping.Wrap, FontSize = PaintTipFontSize, Foreground = ShellStyles.MutedInk,
            MaxWidth = PaintSwatchesPerLine * PaintSwatchStep + 0.5 * GizmoImGuiFont, IsVisible = false };
        content.Children.Add(paintNote);

        paintHelp = new Border { Name = "PaintHelp", Child = new ShellIcon("toolbar_tooltip", GizmoHelpWidth, null) { Height = GizmoHelpHeight },
            Background = Brushes.Transparent, Width = GizmoHelpWidth, Height = GizmoHelpHeight, VerticalAlignment = VerticalAlignment.Center };
        paintPerform = PaintFlatButton("PaintPerform");
        paintClearAll = PaintFlatButton("PaintClearAll");
        foreach (var button in new[] { paintPerform, paintClearAll })
        { button.Padding = new Thickness(6, 4); button.CornerRadius = new CornerRadius(2); button.BorderThickness = new Thickness(1); button.VerticalAlignment = VerticalAlignment.Center; }
        paintPerform.Click += async (_, _) => await PerformGapFill();
        paintClearAll.Click += async (_, _) => await ClearAllPaint();
        content.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { paintHelp, paintPerform, paintClearAll } });

        var anchoredPanel = new Border { Name = "PaintPanel", ClipToBounds = true,
            Child = new ScrollViewer { Content = content, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled },
            Background = ShellStyles.Surface, CornerRadius = new CornerRadius(3), Padding = new Thickness(10, GizmoWindowPadding.Top),
            BorderBrush = ThemePalette.Brush("#DCDCDC"), BorderThickness = new Thickness(1), IsVisible = false,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        TextElement.SetFontSize(anchoredPanel, GizmoFontSize);
        TextElement.SetForeground(anchoredPanel, ShellStyles.Ink);
        paintPanel = anchoredPanel;
        anchoredPanel.AttachedToVisualTree += (_, _) =>
        {
            paintSceneHost = anchoredPanel.GetVisualParent() as Control;
            if (paintSceneHost is not null) paintSceneHost.LayoutUpdated += OnPaintSceneLayout;
            RefreshPaintPanelLanguage();
            PositionPaintPanel();
        };
        anchoredPanel.DetachedFromVisualTree += (_, _) =>
        {
            if (paintSceneHost is not null) paintSceneHost.LayoutUpdated -= OnPaintSceneLayout;
            paintSceneHost = null;
            // A detached project must not retain a brush capture or publish its pending stroke.
            // The visual tree is being torn down here: do not rebuild its swatch children.
            StopPaintInteraction();
            anchoredPanel.IsVisible = false;
            Dispatcher.UIThread.Post(() => { if (!closing) RefreshToolView(); });
        };
        viewport.PaintWheel += OnPaintWheel;
        viewport.PaintSectionWheel += OnPaintSectionWheel;
        SelectPaintTool(PaintPanelTool.Circle);
        // A hit-test-transparent empty canvas gives the anchored popup scene coordinates without Grid margin remeasurement.
        var layer = new Canvas { Name = "PaintPanelLayer", ClipToBounds = true };
        layer.Children.Add(anchoredPanel);
        layer.Children.Add(CreateHeightBottomBox());
        return layer;
    }

    private static Border PaintSeparator() => new() { Height = 1, Background = PaintSeparatorBrush };

    private static CheckBox PaintCheckBox(string name)
    {
        var box = new CheckBox { Name = name };
        box.SetValue(TemplatedControl.FontSizeProperty, GizmoFontSize); box.MinHeight = 0; box.Height = GizmoFrameHeight;
        return box;
    }

    private void AddPaintValueRow(StackPanel parent, string key, string name, double min, double max, double value, int decimals = 2, string unit = "")
    {
        var row = new Grid { Name = name + "Row" };
        row.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto) { SharedSizeGroup = "PaintCaption" });
        row.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(PaintSliderWidth)));
        row.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        var label = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        row.Children.Add(label);
        var slider = PaintSlider(name, min, max, value);
        AddAt(row, slider, column: 1);
        var format = decimals == 0 ? "0" : "0.00";
        var box = new TextBox { Name = name + "Box", FontSize = GizmoFontSize, MinHeight = 0, MinWidth = 0, Height = GizmoFrameHeight,
            Width = Math.Max(1.5 * (GizmoImGuiFont + 2 * 4), GizmoTextWidth("-180.00" + unit) + 12), Padding = new Thickness(4, 0),
            VerticalContentAlignment = VerticalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Right,
            CornerRadius = new CornerRadius(2), Margin = new Thickness(PaintSliderToBox, 0, 0, 0) };
        AddAt(row, box, column: 2);
        string Shown() => slider.Value.ToString(format, CultureInfo.InvariantCulture) + (unit.Length == 0 ? "" : unit == "°" ? "°" : " " + unit);
        void Show() { if (!box.IsKeyboardFocusWithin) box.Text = Shown(); }
        void Commit()
        {
            var text = (box.Text ?? "").Replace("°", "", StringComparison.Ordinal).Replace("mm", "", StringComparison.Ordinal).Trim().Replace(',', '.');
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var typed) && double.IsFinite(typed))
                slider.Value = Math.Clamp(typed, min, max);   // ImGui clamps a typed value to the slider's range
            box.Text = Shown();
        }
        slider.PropertyChanged += (_, e) => { if (e.Property == RangeBase.ValueProperty) Show(); };
        box.LostFocus += (_, _) => Commit();
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; Commit(); } };
        Show();
        parent.Children.Add(row);
        paintValueRows[key] = (row, label, slider, box);
    }

    /// <summary>Bambu's slider: a 2 DIP grey track, its part left of the value and a triangle under the value in the brand colour;
    /// a click on the track jumps there.</summary>
    internal static Slider PaintSlider(string name, double min, double max, double value)
    {
        var slider = new Slider { Name = name, Minimum = min, Maximum = max, Value = value, SmallChange = 0.1,
            Height = GizmoFrameHeight, MinHeight = 0, VerticalAlignment = VerticalAlignment.Center };
        slider.Template = new FuncControlTemplate<Slider>((owner, scope) =>
        {
            Button Line(string partName, IBrush brush)
            {
                var line = new Button { Name = partName, Focusable = false, MinHeight = 0, MinWidth = 0, Background = Brushes.Transparent,
                    Template = new FuncControlTemplate<Button>((_, _) => new Border { Background = Brushes.Transparent,
                        Child = new Border { Height = 2, Background = brush, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 0, 4) } }) };
                scope.Register(partName, line);
                return line;
            }
            var thumb = new Thumb { Name = "PaintSliderThumb", Width = 10, MinHeight = 0, Template = new FuncControlTemplate<Thumb>((_, _) => new Panel
            {
                Background = Brushes.Transparent,
                Children = { new Avalonia.Controls.Shapes.Path { Data = Geometry.Parse("M 5,0 L 10,8 L 0,8 Z"), Fill = ShellStyles.Accent, VerticalAlignment = VerticalAlignment.Bottom,
                    HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 1), Stretch = Stretch.None } },
            }) };
            var track = new Track
            {
                Name = "PART_Track", Orientation = Orientation.Horizontal, Thumb = thumb,
                DecreaseButton = Line("PART_DecreaseButton", ShellStyles.Accent), IncreaseButton = Line("PART_IncreaseButton", PaintSliderTrack),
                [!Track.MinimumProperty] = new TemplateBinding(RangeBase.MinimumProperty),
                [!Track.MaximumProperty] = new TemplateBinding(RangeBase.MaximumProperty),
                [!Track.ValueProperty] = new TemplateBinding(RangeBase.ValueProperty) { Mode = BindingMode.TwoWay },
            };
            scope.Register("PART_Track", track);
            return new Border { Background = Brushes.Transparent, Child = track };
        });
        return slider;
    }

    /// <summary>A flat ImGui-like button: the template paints only what the button's own properties say, so the theme's hover and
    /// press styles do not repaint a filament colour; hover and selection are set here (<see cref="RefreshPaintButton"/>).</summary>
    private Button PaintFlatButton(string name)
    {
        var button = new Button { Name = name, MinWidth = 0, MinHeight = 0, Background = Brushes.Transparent, BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(1), HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
            Template = new FuncControlTemplate<Button>((owner, scope) => new ContentPresenter
            {
                Name = "PaintFlatPresenter",
                [!ContentPresenter.ContentProperty] = new TemplateBinding(ContentControl.ContentProperty),
                [!ContentPresenter.BackgroundProperty] = new TemplateBinding(TemplatedControl.BackgroundProperty),
                [!ContentPresenter.BorderBrushProperty] = new TemplateBinding(TemplatedControl.BorderBrushProperty),
                [!ContentPresenter.BorderThicknessProperty] = new TemplateBinding(TemplatedControl.BorderThicknessProperty),
                [!ContentPresenter.CornerRadiusProperty] = new TemplateBinding(TemplatedControl.CornerRadiusProperty),
                [!ContentPresenter.PaddingProperty] = new TemplateBinding(TemplatedControl.PaddingProperty),
                [!ContentPresenter.ForegroundProperty] = new TemplateBinding(TemplatedControl.ForegroundProperty),
                [!ContentPresenter.HorizontalContentAlignmentProperty] = new TemplateBinding(ContentControl.HorizontalContentAlignmentProperty),
                [!ContentPresenter.VerticalContentAlignmentProperty] = new TemplateBinding(ContentControl.VerticalContentAlignmentProperty),
            }) };
        button.PropertyChanged += (_, e) => { if (e.Property == InputElement.IsPointerOverProperty || e.Property == InputElement.IsEffectivelyEnabledProperty) RefreshPaintButton(button); };
        return button;
    }

    /// <summary>Selected: the light accent with a 1 DIP accent border; hovered: COL_HOVER. Text buttons: white with a grey border,
    /// grey text while disabled.</summary>
    private void RefreshPaintButton(Button button)
    {
        if (ReferenceEquals(button, paintClearAll) || ReferenceEquals(button, paintPerform) || ReferenceEquals(button, paintResetDirection) || button.Name == "PaintHeightConfirm")
        {
            button.Background = button.IsEffectivelyEnabled && button.IsPointerOver ? PaintHoverBrush : ShellStyles.Surface;
            button.BorderBrush = PaintButtonBorder;
            button.Foreground = button.IsEffectivelyEnabled ? ShellStyles.Ink : ShellStyles.MutedInk;
            return;
        }
        if (button.Name?.StartsWith("PaintFilament_", StringComparison.Ordinal) == true) { RefreshSwatchBorder(button); return; }
        var on = paintSelectedButtons.Contains(button);
        button.Background = on ? ShellStyles.AccentSoft : button.IsPointerOver ? PaintHoverBrush : Brushes.Transparent;
        button.BorderBrush = on ? ShellStyles.Accent : Brushes.Transparent;
    }

    private void MarkPaintChoice(Button button, bool on)
    {
        if (on) paintSelectedButtons.Add(button); else paintSelectedButtons.Remove(button);
        RefreshPaintButton(button);
    }

    // Toolbar buttons of the four painting tools: selected as the accent tint (the theme's checked toggle is dark grey under dark text).
    private static void MarkPaintToggle(Button toggle, bool on)
    {
        if (on) { toggle.Background = ShellStyles.AccentSoft; toggle.BorderBrush = ShellStyles.Accent; }
        else { toggle.ClearValue(Button.BackgroundProperty); toggle.ClearValue(Button.BorderBrushProperty); }
    }

    private void OnPaintSceneLayout(object? sender, EventArgs e) => PositionPaintPanel();

    /// <summary>Under the top toolbar at the tool button's left edge as the measure and transform panels; a window taller than
    /// the view scrolls.</summary>
    private void PositionPaintPanel()
    {
        var button = annotationButtons.GetValueOrDefault(paintTarget);
        if (paintPanel is not { IsVisible: true } panel || paintSceneHost is not { } scene || button is null
            || scene.Bounds.Width <= 0 || scene.Bounds.Height <= 0) return;
        if (panel.MaxHeight != scene.Bounds.Height) panel.MaxHeight = scene.Bounds.Height;
        PlaceUnderToolButton(panel, scene, button);
    }

    private bool PaintToolOffered(PaintPanelTool tool) => paintTarget switch
    {
        PaintTarget.Color => true,
        PaintTarget.Support => tool is PaintPanelTool.Circle or PaintPanelTool.Sphere or PaintPanelTool.Fill or PaintPanelTool.GapFill,
        PaintTarget.Seam => tool is PaintPanelTool.Circle or PaintPanelTool.Sphere,
        _ => tool is PaintPanelTool.Circle or PaintPanelTool.Sphere or PaintPanelTool.Triangle or PaintPanelTool.Fill,
    };

    private static PaintPanelTool? PaintToolOfLetter(Key key) => key switch
    {
        Key.F => PaintPanelTool.Fill, Key.T => PaintPanelTool.Triangle, Key.S => PaintPanelTool.Sphere, Key.C => PaintPanelTool.Circle,
        Key.H => PaintPanelTool.HeightRange, Key.G => PaintPanelTool.GapFill, _ => null,
    };

    private void SelectPaintTool(PaintPanelTool tool)
    {
        viewport.CancelPaintGesture(); CancelCurrentPaintStroke();
        if (!PaintToolOffered(tool)) tool = PaintPanelTool.Circle;
        var leftGapFill = paintPanelTool == PaintPanelTool.GapFill && tool != PaintPanelTool.GapFill;
        paintPanelTool = tool;
        paintSphere = tool == PaintPanelTool.Sphere;
        // The colour fill is Bambu's bucket fill (edge detection / connected same colour); support and fuzzy skin fill with the smart fill.
        paintTool = tool switch
        {
            PaintPanelTool.HeightRange => PaintTool.HeightRange,
            PaintPanelTool.Triangle => PaintTool.Triangle,
            PaintPanelTool.Fill => paintTarget == PaintTarget.Color ? PaintTool.BucketFill : PaintTool.SmartFill,
            _ => PaintTool.Brush,
        };
        foreach (var (key, button) in paintToolButtons) { button.IsVisible = PaintToolOffered(key); MarkPaintChoice(button, key == tool); }
        RefreshPaintRows();
        ApplyPaintAxisLock();
        viewport.BrushCursor = null;
        HideHeightBottomBox();
        RefreshPaintHelp();
        UpdatePaintHint();
        if (tool == PaintPanelTool.GapFill) _ = RefreshGapPreviewAsync();
        else if (leftGapFill) RefreshPaint();
    }

    private void RefreshPaintRows()
    {
        if (paintPanel is null) return;
        var tool = paintPanelTool; var target = paintTarget;
        var brush = tool is PaintPanelTool.Circle or PaintPanelTool.Sphere;
        void Show(string key, bool on) { if (paintValueRows.TryGetValue(key, out var row)) row.Row.IsVisible = on; }
        if (paintGroup is not null) paintGroup.IsVisible = target == PaintTarget.Color;
        Show("Brush", brush);
        if (paintFillModes is not null) paintFillModes.IsVisible = target == PaintTarget.Color && tool == PaintPanelTool.Fill;
        Show("Fill", tool == PaintPanelTool.Fill && !(target == PaintTarget.Color && paintSameColorFill));
        Show("HeightRange", tool == PaintPanelTool.HeightRange);
        if (paintHeightNearMouse is not null) paintHeightNearMouse.IsVisible = tool == PaintPanelTool.HeightRange;
        Show("GapFill", tool == PaintPanelTool.GapFill);
        if (paintOverhangOnly is not null) paintOverhangOnly.IsVisible = target == PaintTarget.Support;
        if (paintOverhangSeparator is not null) paintOverhangSeparator.IsVisible = target == PaintTarget.Support;
        Show("Highlight", target == PaintTarget.Support);
        // The section view is not offered with the gap fill.
        var section = tool != PaintPanelTool.GapFill;
        Show("Section", section);
        if (paintSectionSeparator is not null) paintSectionSeparator.IsVisible = section;
        var axis = brush && target is PaintTarget.Color or PaintTarget.Seam;
        if (paintAxisSeparator is not null) paintAxisSeparator.IsVisible = axis;
        if (paintAxisRow is not null) paintAxisRow.IsVisible = axis;
        if (paintHorizontal is not null) { paintHorizontal.IsVisible = target == PaintTarget.Color; if (target != PaintTarget.Color) paintHorizontal.IsChecked = false; }
        if (paintKeepHorizontal is not null) paintKeepHorizontal.IsVisible = axis;
        Show("Rotate", axis);
        if (paintValueRows.TryGetValue("Rotate", out var rotate)) rotate.Row.IsEnabled = paintKeepHorizontal?.IsChecked == true;
        if (paintKeepSeparator is not null) paintKeepSeparator.IsVisible = axis;
        if (paintPerform is not null) paintPerform.IsVisible = tool == PaintPanelTool.GapFill;
        RefreshSectionCaption();
    }

    internal void SelectPaintPanelTool(PaintPanelTool tool) => SelectPaintTool(tool);

    private void ApplyPaintAxisLock() =>
        viewport.PaintAxisLock = paintTool != PaintTool.Brush ? PaintAxisLock.None
            : paintVertical?.IsChecked == true ? PaintAxisLock.Vertical : paintHorizontal?.IsChecked == true ? PaintAxisLock.Horizontal : PaintAxisLock.None;

    /// <summary>"Edge detection" / "Connected same color": the edge detection's angle is kept for when it comes back.</summary>
    private void SetPaintFillMode(bool sameColor)
    {
        viewport.CancelPaintGesture(); CancelCurrentPaintStroke();
        paintSameColorFill = sameColor;
        paintPanelLoading = true;
        try { if (paintSameColor is not null) paintSameColor.IsChecked = sameColor; if (paintEdgeDetection is not null) paintEdgeDetection.IsChecked = !sameColor; }
        finally { paintPanelLoading = false; }
        RefreshPaintRows();
    }

    /// <summary>Ctrl + wheel: the open tool's value by Bambu's step (radius 0.2, height 0.2, angle 1, gap area 0.2).</summary>
    private void OnPaintWheel(int notches)
    {
        if (!PaintModeActive) return;
        var (key, step) = paintPanelTool switch
        {
            PaintPanelTool.Circle or PaintPanelTool.Sphere => ("Brush", 0.2),
            PaintPanelTool.HeightRange => ("HeightRange", 0.2),
            PaintPanelTool.Fill when !(paintTarget == PaintTarget.Color && paintSameColorFill) => ("Fill", 1.0),
            PaintPanelTool.GapFill => ("GapFill", GapAreaStep),
            _ => ("", 0),
        };
        if (!paintValueRows.TryGetValue(key, out var row)) return;
        row.Slider.Value = Math.Clamp(Math.Round((row.Slider.Value + notches * step) * 100) / 100, row.Slider.Minimum, row.Slider.Maximum);
    }

    /// <summary>Alt + wheel: the section view by 0.01 per notch, not with the gap fill.</summary>
    private void OnPaintSectionWheel(int notches)
    {
        if (!PaintModeActive || paintPanelTool == PaintPanelTool.GapFill || !paintValueRows.TryGetValue("Section", out var row)) return;
        row.Slider.Value = Math.Clamp(Math.Round((row.Slider.Value + notches * 0.01) * 100) / 100, 0, 1);
    }

    private Vector3? paintSectionNormal;

    /// <summary>As ObjectClipper::set_position: the normal toward the camera when first moved (or after "Reset direction"), then
    /// kept; d = n.c + R - 2R ratio over the box of the painted object's model parts (the ones drawn).</summary>
    private void ApplyPaintSection()
    {
        var ratio = PaintSectionValue;
        if (ratio <= 0 || !PaintModeActive || viewport.ModelPartBounds(shownOnly: true) is not { } bounds) { viewport.PaintClipPlane = null; RefreshSectionCaption(); return; }
        var normal = paintSectionNormal ??= Vector3.Normalize(viewport.Camera.Backward);
        var centre = bounds.Center;
        var radius = (bounds.Maximum - bounds.Minimum).Length() / 2;
        var d = Vector3.Dot(normal, centre) + radius - 2 * radius * (float)ratio;
        viewport.PaintClipPlane = new Vector4(normal, d);
        RefreshSectionCaption();
    }

    /// <summary>"Reset direction": back to 0 and a new normal at the next move; also when the tool opens or closes.</summary>
    private void ResetPaintSection()
    {
        paintSectionNormal = null;
        viewport.PaintClipPlane = null;
        if (paintValueRows.TryGetValue("Section", out var row)) row.Slider.Value = 0;
        RefreshSectionCaption();
    }

    private void RefreshSectionCaption()
    {
        if (!paintValueRows.TryGetValue("Section", out var row) || paintResetDirection is null) return;
        var moved = row.Slider.Value > 0;
        row.Label.IsVisible = !moved;
        paintResetDirection.IsVisible = moved;
    }

    /// <summary>"View: keep horizontal": checking it levels the camera at its current angle (the last one when it is not level);
    /// "Rotate horizontally" then turns it; it unchecks when the camera leaves the level.</summary>
    private void OnKeepHorizontalChanged()
    {
        if (paintKeepHorizontal is null || !paintValueRows.TryGetValue("Rotate", out var rotate)) return;
        rotate.Row.IsEnabled = paintKeepHorizontal.IsChecked == true;
        if (paintKeepHorizontal.IsChecked != true || paintPanelLoading) return;
        paintPanelLoading = true;
        try { if (viewport.CameraLevel) rotate.Slider.Value = Math.Round(viewport.CameraHorizontalRadians * 180 / Math.PI); }
        finally { paintPanelLoading = false; }
        viewport.LookHorizontal(rotate.Slider.Value * Math.PI / 180, PaintPivot);
    }

    /// <summary>What "keep horizontal" and "Rotate horizontally" turn about: the centre of the selection's box, as Bambu.</summary>
    private Vector3 PaintPivot => (viewport.SelectionBounds ?? viewport.ModelPartBounds(shownOnly: true))?.Center ?? viewport.Camera.Target;

    private DispatcherTimer? paintDigitTimer;

    /// <summary>Bambu's digit keys: "1" waits 500 ms; 0-6 within it choose 10-16, any other digit chooses itself at once (the wait
    /// still ends in 1); the wait ending alone chooses 1.</summary>
    private void PaintDigit(int digit)
    {
        if (paintDigitTimer is null)
        {
            // (the constructor taking a handler would start the timer at once)
            paintDigitTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(500) };
            paintDigitTimer.Tick += (_, _) => { paintDigitTimer.Stop(); ChoosePaintFilament(1); };
        }
        if (digit == 1 && !paintDigitTimer.IsEnabled) { paintDigitTimer.Start(); return; }
        if (digit < 7 && paintDigitTimer.IsEnabled) { paintDigitTimer.Stop(); ChoosePaintFilament(digit + 10); return; }
        ChoosePaintFilament(digit);
    }

    private void ChoosePaintFilament(int index)
    {
        if (!FilamentChoices().Any(x => x.Index == index)) return;
        paintFilament = index;
        paintRecipeStableId = editor.MixedFilamentPalette?.FirstOrDefault(r => r.VirtualId == index)?.StableId ?? 0;
        paintErase = false;
        RefreshPaintSwatches();
    }

    /// <summary>The state a press paints: Shift erases; colour painting the chosen filament; the others enforce / add with the left
    /// button and block (support, seam) or remove (fuzzy skin) with the right.</summary>
    private int PaintStateFor(PaintPointerEvent e) =>
        e.Shift || paintErase ? 0
        : paintTarget == PaintTarget.Color ? paintFilament
        : e.Right ? (paintTarget == PaintTarget.FuzzySkin ? 0 : 2) : 1;

    private void RefreshPaintPanelLanguage()
    {
        if (paintPanel is null) return;
        if (paintStateLabel is not null) paintStateLabel.Text = PaintText("Filaments");
        if (paintToolLabel is not null) paintToolLabel.Text = PaintText(paintTarget == PaintTarget.Seam ? "Brush shape" : "Tool type");
        foreach (var (tool, tip) in new[] { (PaintPanelTool.Circle, "Circle"), (PaintPanelTool.Sphere, "Sphere"), (PaintPanelTool.Triangle, "Triangle"),
                     (PaintPanelTool.HeightRange, "Height Range"), (PaintPanelTool.Fill, "Fill"), (PaintPanelTool.GapFill, "Gap Fill") })
            if (paintToolButtons.TryGetValue(tool, out var button)) ToolTip.SetTip(button, PaintText(tip));
        // Colour painting writes the height range and gap area captions with a colon.
        foreach (var (key, caption, colon) in new[] { ("Brush", paintTarget == PaintTarget.Seam ? "Brush size" : "Pen size", false), ("HeightRange", "Height range", true),
                     ("Fill", "Smart fill angle", false), ("GapFill", "Gap area", paintTarget == PaintTarget.Color), ("Highlight", "Highlight overhang areas", false),
                     ("Section", "Section view", false), ("Rotate", "Rotate horizontally", false) })
            if (paintValueRows.TryGetValue(key, out var row)) row.Label.Text = PaintText(caption) + (colon ? ":" : "");
        if (paintValueRows.TryGetValue("Highlight", out var highlight))
            ToolTip.SetTip(highlight.Slider, PaintSupportThresholdAngle() is var auto and > 0 ? PaintText("Auto support threshold angle: ") + auto.ToString(CultureInfo.InvariantCulture)
                : PaintText("No auto support"));
        if (paintOverhangOnly is not null)
        {
            paintOverhangOnly.Content = PaintText("On overhangs only");
            ToolTip.SetTip(paintOverhangOnly, string.Format(CultureInfo.CurrentCulture, PaintText("Allows painting only on facets selected by: \"%1%\"").Replace("%1%", "{0}", StringComparison.Ordinal), PaintText("Highlight overhang areas")));
        }
        if (paintEdgeDetection is not null) paintEdgeDetection.Content = PaintText("Edge detection");
        if (paintSameColor is not null) paintSameColor.Content = PaintText("Connected same color");
        if (paintHeightNearMouse is not null) paintHeightNearMouse.Content = PaintText("Place input box of bottom near mouse");
        if (paintVertical is not null) paintVertical.Content = PaintText("Vertical");
        if (paintHorizontal is not null) paintHorizontal.Content = PaintText("Horizontal");
        if (paintKeepHorizontal is not null) paintKeepHorizontal.Content = PaintText("View: keep horizontal");
        if (paintResetDirection is not null) paintResetDirection.Content = PaintText("Reset direction");
        if (paintPerform is not null) paintPerform.Content = PaintText("Perform");
        if (paintClearAll is not null) paintClearAll.Content = PaintText("Erase all painting");
        if (heightBottomLabel is not null) heightBottomLabel.Text = PaintText("Bottom:");
        RefreshPaintRows();
        RefreshPaintHelp();
        UpdatePaintHint();
        RefreshPaintSwatches();
    }

    /// <summary>The support threshold angle when automatic supports are on, else 0 (process settings; per-object overrides are not read).</summary>
    private int PaintSupportThresholdAngle()
    {
        try
        {
            using var config = JsonDocument.Parse(editor.Document.Snapshot().ConfigurationJson);
            string? Value(string key) => config.RootElement.TryGetProperty(key, out var v) ? v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText() : null;
            var enabled = Value("enable_support") is "1" or "true";
            var auto = Value("support_type") is { } type && type.Contains("auto", StringComparison.Ordinal);
            return enabled && auto && int.TryParse(Value("support_threshold_angle"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var angle) ? angle : 0;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException) { return 0; }
    }

    /// <summary>The keyboard icon's lines: Bambu's tip items for the target and tool, then the app's camera rows.</summary>
    internal IReadOnlyList<(string Caption, string Text)> PaintHelpLines()
    {
        var lines = new List<(string, string)>();
        var wheel = PaintText("Ctrl + Mouse wheel");
        var size = paintPanelTool switch
        {
            PaintPanelTool.Circle or PaintPanelTool.Sphere => PaintText(paintTarget == PaintTarget.Seam ? "Brush size" : "Pen size"),
            PaintPanelTool.HeightRange => PaintText("Height range"),
            PaintPanelTool.Fill when !(paintTarget == PaintTarget.Color && paintSameColorFill) => PaintText("Smart fill angle"),
            _ => null,
        };
        if (paintPanelTool == PaintPanelTool.GapFill) lines.Add((wheel, PaintText("Gap area")));
        else
        {
            switch (paintTarget)
            {
                case PaintTarget.Color:
                    lines.Add((PaintText("Left mouse button"), PaintText("Paint")));
                    lines.Add((PaintText("Shift + Left mouse button"), PaintText("Erase")));
                    break;
                case PaintTarget.FuzzySkin:
                    lines.Add((PaintText("Left mouse button"), PaintText("Add fuzzy skin")));
                    lines.Add((PaintText("Right mouse button"), PaintText("Remove fuzzy skin")));
                    break;
                default:
                    var seam = paintTarget == PaintTarget.Seam;
                    lines.Add((PaintText("Left mouse button"), PaintText(seam ? "Enforce seam" : "Enforce supports")));
                    lines.Add((PaintText("Right mouse button"), PaintText(seam ? "Block seam" : "Block supports")));
                    lines.Add((PaintText("Shift + Left mouse button"), PaintText("Erase")));
                    break;
            }
            if (size is not null) lines.Add((wheel, size));
            lines.Add((PaintText("Alt + Mouse wheel"), PaintText("Section view")));
        }
        lines.Add((PaintText("Ctrl + Left mouse drag"), PaintText("Rotate view")));
        lines.Add((PaintText(paintTarget == PaintTarget.Color ? "Right or middle mouse drag" : "Middle mouse drag"), PaintText("Pan view")));
        lines.Add((PaintText("Mouse wheel"), PaintText("Zoom view")));
        lines.Add(("Esc", PaintText("Exit painting")));
        return lines;
    }

    private void RefreshPaintHelp()
    {
        if (paintHelp is null) return;
        var lines = PaintHelpLines();
        var tips = new Grid { Name = "PaintHelpLines", ColumnDefinitions = new ColumnDefinitions("Auto,Auto") };
        TextElement.SetFontSize(tips, PaintTipFontSize);
        for (var i = 0; i < lines.Count; i++)
        {
            tips.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            AddAt(tips, new TextBlock { Text = lines[i].Caption + ": ", Foreground = ShellStyles.Accent, Margin = new Thickness(0, 1, 8, 1) }, row: i);
            AddAt(tips, new TextBlock { Text = lines[i].Text, Margin = new Thickness(0, 1) }, row: i, column: 1);
        }
        ToolTip.SetTip(paintHelp, tips);
    }

    private void UpdatePaintHint()
    {
        if (paintNote is null) return;
        var busyNote = editor.IsSlicing ? LocalText.Get(EditorSession.PaintBusyMessage) : "";
        paintNote.Text = busyNote;
        paintNote.IsVisible = busyNote.Length > 0;
    }

    private int gapPreviewGeneration;
    private bool gapPreviewChanged;

    /// <summary>The gap fill's preview on the painted object: the fragments below the area drawn in their neighbour's colour; Perform is
    /// available only when there is one.</summary>
    private async Task RefreshGapPreviewAsync()
    {
        if (paintPerform is null) return;
        var generation = ++gapPreviewGeneration;
        if (!PaintModeActive || paintPanelTool != PaintPanelTool.GapFill || paintStroke is not null || PaintObject(paintTarget) is not { } painted)
        { gapPreviewChanged = false; paintPerform.IsEnabled = false; RefreshPaintButton(paintPerform); return; }
        var target = paintTarget; var area = (float)PaintGapArea;
        KernelResult<GapFillResult> result;
        try { result = await editor.GapFillAsync(painted, target, area, apply: false); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException) { result = new(ErrorCode.InternalError, null, ex.Message); }
        if (generation != gapPreviewGeneration || closing || !PaintModeActive || paintPanelTool != PaintPanelTool.GapFill || target != paintTarget) return;
        gapPreviewChanged = result.IsSuccess && result.Value!.Changed;
        paintPerform.IsEnabled = gapPreviewChanged;
        RefreshPaintButton(paintPerform);
        if (result.IsSuccess) { viewport.SetPaintOverlays(ViewPaintOverlays(result.Value!.Overlays), PaintStateColors()); shownOverlayKey = null; }
    }

    private async Task PerformGapFill()
    {
        if (!gapPreviewChanged || paintStroke is not null || PaintObject(paintTarget) is not { } painted) return;
        var result = await editor.GapFillAsync(painted, paintTarget, (float)PaintGapArea, apply: true);
        if (!result.IsSuccess) status.Text = result.ErrorCode + ": " + LocalText.Get(result.Message ?? "");
        shownOverlayKey = null;
        RefreshPaint();
        UpdateAvailability();
    }

    private void RefreshPaintSwatches()
    {
        // DetachedFromVisualTree clears this host before cancelling a stroke. Its completion
        // may refresh paint synchronously; neither path may add children to a tearing-down tree.
        if (paintSwatches is null || paintSceneHost is null) return;
        if (paintClearAll is not null) { paintClearAll.IsEnabled = TargetPainted(); RefreshPaintButton(paintClearAll); }
        if (paintTarget != PaintTarget.Color) { paintSwatches.Children.Clear(); return; }
        var choices = FilamentChoices();
        var recipes = editor.MixedFilamentPalette;
        if (paintRecipeStableId != 0 && recipes is not null)
        {
            var recipe = recipes.FirstOrDefault(r => r.StableId == paintRecipeStableId);
            if (recipe is not null) paintFilament = recipe.VirtualId;
            else { paintRecipeStableId = 0; paintFilament = choices.FirstOrDefault()?.Index ?? 1; }
        }
        if (paintRecipeStableId == 0 && !choices.Any(x => x.Index == paintFilament)) paintFilament = choices.FirstOrDefault()?.Index ?? 1;
        paintSwatches.Children.Clear();
        foreach (var choice in choices)
        {
            // A square the frame's height, the number centred in black or white by luminance, a 2 DIP accent border when selected, a 1 DIP
            // half-transparent one under the pointer.
            var swatch = PaintFlatButton("PaintFilament_" + choice.Index);
            swatch.Width = swatch.Height = PaintSwatchSize; swatch.Padding = new Thickness(0); swatch.CornerRadius = default;
            swatch.Margin = new Thickness(0, 0, PaintSwatchStep - PaintSwatchSize, 2);
            swatch.Background = new SolidColorBrush(choice.Color);
            swatch.Tag = choice.Color;
            swatch.Content = new TextBlock { Text = choice.Index.ToString(CultureInfo.InvariantCulture), Foreground = SwatchNumberBrush(choice.Color),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var index = choice.Index;
            ToolTip.SetTip(swatch, (index <= 16 ? PaintText("Shortcut Key ") + index.ToString(CultureInfo.InvariantCulture) + "\n" : "")
                + choice.Type + " " + index.ToString(CultureInfo.InvariantCulture));
            swatch.Click += (_, _) => ChoosePaintFilament(index);
            RefreshSwatchBorder(swatch);
            paintSwatches.Children.Add(swatch);
        }
    }

    /// <summary>White numbers on colours with luminance under 0.51, else black.</summary>
    internal static IBrush SwatchNumberBrush(Color color) =>
        (0.299 * color.R + 0.587 * color.G + 0.114 * color.B) / 255 < 0.51 ? Brushes.White : Brushes.Black;

    private void RefreshSwatchBorder(Button swatch)
    {
        if (swatch.Tag is not Color color) return;
        var selected = swatch.Name == "PaintFilament_" + paintFilament.ToString(CultureInfo.InvariantCulture) && paintTarget == PaintTarget.Color;
        if (selected) { swatch.BorderThickness = new Thickness(2); swatch.BorderBrush = ShellStyles.Accent; return; }
        if (swatch.IsPointerOver) { swatch.BorderThickness = new Thickness(1); swatch.BorderBrush = new SolidColorBrush(Color.FromArgb(160, 0xFF, 0x6B, 0x1C)); return; }
        // A grey edge for near white squares in the light theme, a light one for near black in the dark.
        var white = !ThemePalette.Dark && color.R > 224 && color.G > 224 && color.B > 224;
        var black = ThemePalette.Dark && color.R < 45 && color.G < 45 && color.B < 45;
        swatch.BorderThickness = new Thickness(white || black ? 1 : 0);
        swatch.BorderBrush = white ? new SolidColorBrush(Color.FromRgb(130, 130, 128)) : black ? new SolidColorBrush(Color.FromRgb(207, 207, 207)) : Brushes.Transparent;
    }

    // ---- the height range's "Bottom:" box ----

    private Border? heightBottomBox;
    private TextBlock? heightBottomLabel;
    private TextBox? heightBottomInput;
    private PaintHit? heightBottomHit;
    private double? heightBottomFixedX;
    private bool heightBottomFilling;

    private Control CreateHeightBottomBox()
    {
        heightBottomLabel = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0), Opacity = 0.7 };
        heightBottomInput = new TextBox { Name = "PaintHeightBottomInput", FontSize = GizmoFontSize, MinHeight = 0, MinWidth = 0, Height = GizmoFrameHeight,
            Width = GizmoTextWidth("-100.00") + 12, Padding = new Thickness(4, 0), VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Right, CornerRadius = new CornerRadius(1) };
        heightBottomInput.TextChanging += (_, _) => { if (!heightBottomFilling) ShowTypedHeightBand(); };   // TextChanged comes after the filling
        var confirm = PaintFlatButton("PaintHeightConfirm");
        confirm.Content = new Avalonia.Controls.Shapes.Path { Data = Geometry.Parse("M 1,6 L 5,10 L 12,2"), Stroke = ShellStyles.Ink, StrokeThickness = 1.6, Stretch = Stretch.None };
        confirm.Width = GizmoFrameHeight; confirm.Height = GizmoFrameHeight; confirm.Padding = new Thickness(2); confirm.BorderThickness = new Thickness(0);
        confirm.Margin = new Thickness(6, 0, 0, 0);
        confirm.Click += (_, _) => PaintTypedHeightBand();
        RefreshPaintButton(confirm);
        heightBottomBox = new Border
        {
            Name = "PaintHeightBottomBox", IsVisible = false, CornerRadius = new CornerRadius(4), Padding = new Thickness(8, 4),
            Background = ThemePalette.Brush("#B3FFFFFF", "#B3262E30"),
            Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { heightBottomLabel, heightBottomInput, confirm } },
        };
        TextElement.SetFontSize(heightBottomBox, GizmoFontSize);
        TextElement.SetForeground(heightBottomBox, ShellStyles.Ink);
        return heightBottomBox;
    }

    /// <summary>While hovering a model with the height range tool: the box beside the band's bottom contour (the object box's rightmost
    /// projected corner at that z), or with "Place input box of bottom near mouse" fixed 10 px right of where the pointer first came
    /// and following its height.</summary>
    private void UpdateHeightBottomBox(PaintPointerEvent e)
    {
        if (heightBottomBox is null || heightBottomInput is null || paintSceneHost is null) return;
        if (e.Hit is not { } hit) { if (!heightBottomBox.IsPointerOver) HideHeightBottomBox(); return; }
        heightBottomHit = hit;
        heightBottomFilling = true;
        try { if (!heightBottomInput.IsKeyboardFocusWithin) heightBottomInput.Text = hit.WorldHit.Z.ToString("0.00", CultureInfo.InvariantCulture); }
        finally { heightBottomFilling = false; }
        AvaloniaPoint? at = null;
        if (paintHeightNearMouse?.IsChecked == true)
        {
            heightBottomFixedX ??= e.Position.X + 10;
            at = new AvaloniaPoint(heightBottomFixedX.Value, e.Position.Y - 10);
        }
        else if (viewport.HeightRangeCursor(hit, (float)PaintHeightValue, 0) is { HeightBounds: { } band })
        {
            var z = hit.WorldHit.Z;
            foreach (var corner in new[] { new Vector3(band.Minimum.X, band.Minimum.Y, z), new Vector3(band.Maximum.X, band.Minimum.Y, z),
                         new Vector3(band.Minimum.X, band.Maximum.Y, z), new Vector3(band.Maximum.X, band.Maximum.Y, z) })
                if (viewport.ProjectToViewport(corner) is { } p && (at is null || p.X > at.Value.X)) at = p;
            if (at is { } right) at = new AvaloniaPoint(right.X - 10, right.Y - 10);
        }
        if (at is not { } local || viewport.TranslatePoint(local, paintSceneHost) is not { } inLayer) return;
        heightBottomBox.IsVisible = true;
        heightBottomBox.Measure(Size.Infinity);
        var x = Math.Clamp(inLayer.X, 0, Math.Max(0, paintSceneHost.Bounds.Width - heightBottomBox.DesiredSize.Width));
        var y = Math.Clamp(inLayer.Y, 0, Math.Max(0, paintSceneHost.Bounds.Height - heightBottomBox.DesiredSize.Height));
        Canvas.SetLeft(heightBottomBox, x); Canvas.SetTop(heightBottomBox, y);
    }

    private void HideHeightBottomBox()
    {
        heightBottomFixedX = null;
        if (heightBottomBox is not null && !heightBottomBox.IsKeyboardFocusWithin) heightBottomBox.IsVisible = false;
    }

    private double? TypedHeightBottom() =>
        double.TryParse((heightBottomInput?.Text ?? "").Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var z) && double.IsFinite(z) ? z : null;

    /// <summary>The band at the typed bottom (the cursor stays at the box's z while the pointer is in it).</summary>
    private void ShowTypedHeightBand()
    {
        if (heightBottomHit is not { } hit || TypedHeightBottom() is not { } z) return;
        var moved = hit with { WorldHit = new Vector3(hit.WorldHit.X, hit.WorldHit.Y, (float)z) };
        viewport.BrushCursor = viewport.HeightRangeCursor(moved, (float)PaintHeightValue, PaintFilamentColor);
    }

    /// <summary>The check button: one height band at the typed bottom when it meets the object.</summary>
    private void PaintTypedHeightBand()
    {
        if (heightBottomHit is not { } hit || TypedHeightBottom() is not { } z || paintStroke is not null || paintTool != PaintTool.HeightRange) return;
        if (editor.IsSlicing || PaintOperation is { IsCompleted: false }) { UpdatePaintHint(); return; }
        var stroke = new PaintStrokeSession(editor, PaintTool.HeightRange, paintFilament, (float)PaintBrushRadius, 30, hit, paintTarget,
            height: (float)PaintHeightValue, clip: viewport.PaintClipPlane, heightBottom: (float)z);
        stroke.Updated += overlay => Dispatcher.UIThread.Post(() => ShowStrokeOverlay(stroke, overlay));
        paintStroke = stroke;
        PaintOperation = FinishStroke();
    }
}
