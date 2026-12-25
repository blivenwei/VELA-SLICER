using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Vela.Contracts;
namespace Vela.Desktop;

internal sealed partial class MixedFilamentDialog
{
    private static readonly IBrush Accent = ShellStyles.Accent, Ink = ThemePalette.Brush("#24282F"), Hint = ShellStyles.MutedInk, Edge = ThemePalette.Brush("#E3E6EA"), Page = ThemePalette.Brush("#F3F4F6");
    private readonly MixedFilamentState state;
    private readonly MixedFilamentRecipe original;
    private readonly Func<MixedFilamentEdit, Task<KernelResult<MixedFilamentState>>> preview;
    private readonly Func<MixedFilamentEdit, Task<KernelResult>> commit;
    private readonly Button[] tabs = new Button[5];
    private readonly TextBlock[] tabLabels = new TextBlock[5];
    private readonly ShellIcon[] tabIcons = new ShellIcon[5];
    private readonly ComboBox[] components = new ComboBox[3];
    private readonly Control[] sourceRows = new Control[3];
    private readonly StackPanel sources = new() { Spacing = 8 }, legend = new() { Orientation = Orientation.Horizontal, Spacing = 20 };
    private readonly AdaptiveCardGrid recommendations = new(10, 40) { ColumnSpacing = 6, RowSpacing = 6 };
    private readonly MixedRatioTrack ratioTrack = new() { Name = "MixedFilamentRatio" };
    private readonly MixedTrianglePicker triangle = new() { Name = "MixedFilamentTriangle" };
    private readonly MixedStripePreview stripes = new() { Name = "MixedFilamentStripePreview", Height = 48 };
    private readonly Border blended = new() { Name = "MixedFilamentBlendPreview", Height = 48, BorderBrush = ThemePalette.Brush("#B4B4B4"), BorderThickness = new Thickness(1) }, targetSwatch = new() { Width = 72, Height = 28, Background = Brushes.Gray };
    private readonly TextBox pattern = new() { Name = "MixedFilamentPattern", MaxLength = 4096, Watermark = "12", MinHeight = 30 }, target = new() { Name = "MixedFilamentTargetColor", Text = "#808080", MaxLength = 7, MinWidth = 110, MinHeight = 26 };
    private readonly Slider minimum = new() { Name = "MixedFilamentMinimumRatio", Minimum = 1, Maximum = 50, Value = 15, TickFrequency = 1, IsSnapToTickEnabled = true, MinWidth = 70 };
    private readonly TextBlock minimumLabel = Text("15%"), predicted = Text("", 12, Hint), message = Text("", 12, Hint), recommendationMessage = Text("", 12, Hint);
    private readonly NumericUpDown layers = new() { Value = 2, Minimum = 2, Maximum = 1000, Increment = 1, MinWidth = 100 };
    private readonly Button addSource, removeSource, swapSources, apply;
    private readonly Border sourceCard, ratioCard, cycleCard, targetCard, gradientCard, recommendationCard;
    private readonly Control minimumRow, previewPair;
    private readonly Grid ratioVisuals;
    private readonly Border gradientEffect = new() { Height = 72, HorizontalAlignment = HorizontalAlignment.Stretch, BorderBrush = ThemePalette.Brush("#B4B4B4"), BorderThickness = new Thickness(1) };
    private readonly ScrollViewer scroller;
    private int mode, sourceCount = 2;
    private bool updating, saving, closed, matchByTarget = true, gradientAToB;
    private MixedFilamentRecipe? matched;
    public Window Window { get; }

    internal MixedFilamentDialog(MixedFilamentState state, MixedFilamentRecipe? recipe, IReadOnlyList<string> materialNames,
        Func<MixedFilamentEdit, Task<KernelResult<MixedFilamentState>>> preview, Func<MixedFilamentEdit, Task<KernelResult>> commit,
        IReadOnlyList<(string Label, string Color)>? modelReferences = null, string? configurationJson = null)
    {
        this.state = state; original = recipe ?? new MixedFilamentRecipe(); this.preview = preview; this.commit = commit;
        gradientAToB = original.GradientStart >= original.GradientEnd;
        mode = original.UiMode is >= 0 and <= 3 ? original.UiMode : original.GradientEnabled ? 3 : original.ManualPattern.Length > 0 ? 1 : 0;
        Window = new Window { Name = "MixedFilamentDialog", Title = LocalText.Get(recipe is null ? "Add mixed filament" : "Edit mixed filament"), Width = 540, Height = 680, MaxHeight = 680, MinWidth = 500, MinHeight = 360, SizeToContent = SizeToContent.Height,
            FontFamily = ShellStyles.SourceFont, FontSize = 14, Foreground = Ink,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        if (modelReferences is not null) Window.Title = LocalText.Get("Device mixed filament library");
        AddDialogStyles();
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto") };
        root.Children.Add(DialogChrome.TitleBar(Window, () => { if (!saving) Window.Close(); }));
        var tabGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*,*,*") };
        for (var i = 1; i < 5; i++) Put(tabGrid, new Border { Width = 1, Height = 20, Background = Edge, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center }, i);
        var labels = new[] { "Ratio mode", "Cycle mode", "Match mode", "Gradient mode", "Palette mode" };
        for (var i = 0; i < 5; i++)
        {
            var index = i;
            var label = tabLabels[i] = Text(LocalText.Get(labels[i]), 14); label.FontWeight = FontWeight.SemiBold; label.TextAlignment = TextAlignment.Center; label.ClearValue(TextBlock.ForegroundProperty);
            tabIcons[i] = ShellStyles.Icon(ModeIcons[i], 18, IconCss("#747B83"));
            var tabContent = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 6, HorizontalAlignment = HorizontalAlignment.Center };
            tabContent.Children.Add(tabIcons[i]); Put(tabContent, label, 1);
            tabs[i] = new Button { Name = "MixedFilamentMode" + i, Content = tabContent, MinHeight = 34, MinWidth = 0, Padding = new Thickness(6, 4), ClipToBounds = true,
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Background = Brushes.Transparent, BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(5), Margin = new Thickness(2) };
            tabs[i].Classes.Add("mixed-tab"); tabs[i].Click += (_, _) => SetMode(index); Put(tabGrid, tabs[i], i);
            ToolTip.SetTip(tabs[i], LocalText.Get(labels[i])); Avalonia.Automation.AutomationProperties.SetName(tabs[i], LocalText.Get(labels[i]));
        }
        var tabFrame = new Border { Background = ThemePalette.Brush("#FAFBFC"), CornerRadius = new CornerRadius(7), Child = tabGrid, Padding = new Thickness(2), Margin = new Thickness(12, 10, 12, 0), BoxShadow = CardShadow };
        Grid.SetRow(tabFrame, 1); root.Children.Add(tabFrame);
        var body = new StackPanel { Spacing = 8, Margin = new Thickness(12, 8, 12, 4) };
        if (modelReferences is { Count: > 0 })
        {
            var references = new WrapPanel { ItemSpacing = 6, LineSpacing = 6, HorizontalAlignment = HorizontalAlignment.Right };
            foreach (var reference in modelReferences)
            {
                var badge = ShellStyles.FilamentBadge(Color.TryParse(reference.Color, out var referenceColor) ? referenceColor : Colors.Gray,
                    reference.Label, 24, 13);
                var choose = new Button { Content = badge, MinWidth = 30, Height = 30, Padding = new Thickness(2), CornerRadius = new CornerRadius(4), BorderBrush = Edge, BorderThickness = new Thickness(1), Background = ShellStyles.Surface,
                    HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
                choose.Classes.Add("mixed-reference");
                ToolTip.SetTip(choose, reference.Label + " · " + reference.Color + "\n" + LocalText.Get("Use this model color as the mixing target."));
                choose.Click += (_, _) => { target.Text = reference.Color; matchByTarget = true; SetMode(2); QueuePreview(); };
                references.Children.Add(choose);
            }
            var referenceHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 12 };
            referenceHeader.Children.Add(Text(LocalText.Get("Model colors and recipes · reference"), 13, Hint)); Put(referenceHeader, references, 1);
            body.Children.Add(new Border { Padding = new Thickness(12, 0, 12, 2), Child = new StackPanel { Spacing = 2, Children = { referenceHeader,
                Text(LocalText.Get("Device recipes do not change the model. Assign them in Sync Filaments."), 12, Hint) } } });
        }
        scroller = new ScrollViewer { Content = body, RenderTransform = new TranslateTransform(), HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled }; Grid.SetRow(scroller, 2); root.Children.Add(scroller);
        var ids = original.GradientComponentIds.Where(char.IsDigit).Select(c => c - '0').ToArray();
        sourceCount = mode == 0 && ids.Length == 3 ? 3 : 2;
        var savedWeights = original.GradientComponentWeights.Split('/');
        if (savedWeights.Length == 3) triangle.SetWeights(savedWeights.Select(w => int.Parse(w, CultureInfo.InvariantCulture)).ToArray());
        var materials = Enumerable.Range(1, 4).Select(i => new Material(i, PhysicalColor(i), i <= materialNames.Count && !string.IsNullOrWhiteSpace(materialNames[i - 1]) ? materialNames[i - 1] : LocalText.Get("Filament") + " " + i)).ToArray();
        updating = true;
        for (var i = 0; i < 3; i++)
        {
            var index = i;
            components[i] = new ComboBox { Name = "MixedFilamentSource" + (i + 1), ItemsSource = materials, ItemTemplate = new FuncDataTemplate<Material>((item, _) => item is null ? new Border() : MaterialView(item)),
                SelectedIndex = Math.Clamp(i < ids.Length ? ids[i] - 1 : i == 0 ? original.ComponentA - 1 : i == 1 ? original.ComponentB - 1 : i, 0, 3), HorizontalAlignment = HorizontalAlignment.Stretch,
                MinHeight = 32, Padding = new Thickness(8, 2), CornerRadius = new CornerRadius(5), BorderBrush = ThemePalette.Brush("#D9DDE2"), Background = ShellStyles.Surface };
            var sourceLabel = Text(LocalText.Get("Filament") + (i + 1), 14); sourceLabel.MinWidth = 68; sourceLabel.FontWeight = FontWeight.Medium;
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 12 }; row.Children.Add(sourceLabel); Put(row, components[i], 1);
            sourceRows[i] = row; sources.Children.Add(row);
            components[i].SelectionChanged += (_, _) => { if (!updating) { EnsureDistinctSource(index); QueuePreview(); } };
        }
        ratioTrack.Value = original.MixBPercent; pattern.Text = string.IsNullOrEmpty(original.ManualPattern) ? "12" : original.ManualPattern; layers.Value = Math.Max(2, original.LocalZMaxSublayers);
        if (Color.TryParse(original.DisplayColor, out _)) target.Text = original.DisplayColor;
        matchByTarget = recipe is null || mode != 2; matched = mode == 2 ? recipe : null;
        addSource = IconButton("mixed_component_plus", "Add component"); addSource.Name = "MixedFilamentAddSource"; addSource.Click += (_, _) => SetSourceCount(3);
        removeSource = IconButton("mixed_component_minus", "Remove component"); removeSource.Name = "MixedFilamentRemoveSource"; removeSource.Click += (_, _) => SetSourceCount(2);
        swapSources = IconButton("reverse_arrow", "Swap filaments"); swapSources.Click += (_, _) => { updating = true; (components[0].SelectedIndex, components[1].SelectedIndex) = (components[1].SelectedIndex, components[0].SelectedIndex); updating = false; QueuePreview(); };
        var sourceHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto") }; sourceHeader.Children.Add(CardTitle("Filament selection", "mixed_sources")); Put(sourceHeader, removeSource, 1); Put(sourceHeader, addSource, 2); Put(sourceHeader, swapSources, 3);
        sourceCard = Card(new StackPanel { Spacing = 6, Children = { sourceHeader, sources } }); body.Children.Add(sourceCard);
        var targetRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 12 };
        var colorButton = new Button { Content = targetSwatch, Padding = new Thickness(0), Background = Brushes.Transparent, BorderThickness = new Thickness(0), Flyout = TargetColorPicker() };
        ToolTip.SetTip(colorButton, LocalText.Get("Choose target color")); targetRow.Children.Add(colorButton); Put(targetRow, target, 1);
        var matchSources = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        var quickSources = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        foreach (var material in materials)
        {
            matchSources.Children.Add(MaterialChip(material, () => target.Text = Hex(material.Color)));
            quickSources.Children.Add(MaterialChip(material, () => { pattern.Text = (pattern.Text ?? "") + material.Id; pattern.CaretIndex = pattern.Text.Length; }));
        }
        targetCard = Card(new StackPanel { Spacing = 6, Children = { CardTitle("Filaments", "mixed_sources"), matchSources, Text(LocalText.Get("Target color")), targetRow } }); body.Children.Add(targetCard);
        minimumRow = LabeledSlider(LocalText.Get("Min Mix Ratio"), minimum, minimumLabel);
        previewPair = PreviewPair();
        ratioVisuals = new Grid(); ratioVisuals.Children.Add(triangle); ratioVisuals.Children.Add(previewPair);
        ratioCard = Card(new StackPanel { Spacing = 6, Children = { CardTitle("Mixing Ratio", "mixed_mode_ratio"), ratioTrack, legend, minimumRow, Divider(), ratioVisuals } }); body.Children.Add(ratioCard);
        cycleCard = Card(new StackPanel { Spacing = 6, Children = { CardTitle("Filaments", "mixed_mode_cycle"), quickSources, pattern } }); body.Children.Add(cycleCard);
        var advanced = new Expander { Header = LocalText.Get("Advanced"), Content = new StackPanel { Spacing = 6, Children = { Text(LocalText.Get("Maximum local Z sublayers"), 12), layers } }, IsExpanded = false };
        gradientCard = Card(new StackPanel { Spacing = 6, Children = { CardTitle("Mix Effect", "mixed_mode_gradient"), gradientEffect, advanced } }); body.Children.Add(gradientCard);
        paletteCard = BuildPaletteCard(configurationJson); body.Children.Add(paletteCard);
        recommendationMessage.IsVisible = false;
        recommendationCard = Card(new StackPanel { Spacing = 6, Children = { CardTitle("Mixing Recommendations", "color_palette"), recommendations, recommendationMessage,
            new StackPanel { Spacing = 2, Children = { predicted, Text(LocalText.Get("Estimated color is a preview, not a guarantee of the printed color."), 12, Hint) } } } }); body.Children.Add(recommendationCard);
        body.Children.Add(message);
        body.Children.Add(reachPanel);
        apply = new Button { Name = "MixedFilamentApply", Content = LocalText.Get("Confirm"), IsDefault = true, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center, Height = 36, FontSize = 15, FontWeight = FontWeight.SemiBold, Background = ConfirmBrush, Foreground = Brushes.White, BorderBrush = Accent, CornerRadius = new CornerRadius(5) };
        apply.Classes.Add("mixed-confirm"); apply.Click += async (_, _) => await SaveAsync();
        var cancel = new Button { Content = LocalText.Get("Cancel"), IsCancel = true, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center, Height = 36, FontSize = 15, FontWeight = FontWeight.SemiBold,
            Foreground = Ink, Background = ShellStyles.Surface, BorderBrush = ThemePalette.Brush("#CDD3DC"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6) };
        cancel.Classes.Add("mixed-cancel");
        cancel.Click += (_, _) => { if (!saving) Window.Close(); };
        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 8, Margin = new Thickness(12, 8, 12, 10) }; footer.Children.Add(cancel); Put(footer, apply, 1);
        var footerSurface = new Border { Background = Page, Child = footer }; Grid.SetRow(footerSurface, 3); root.Children.Add(footerSurface);
        // The dialog resizes by dragging its edges (the palette grid needs the room).
        Window.Content = DialogChrome.ResizableFrame(Window, root, Page);
        Window.AddHandler(Avalonia.Input.InputElement.PointerPressedEvent, (_, e) =>
        {
            // The first drag of an edge ends the content-sized height: keep what is shown, then allow up to the screen.
            if (e.Source is not Control { Name: { } grip } || !grip.StartsWith("FilamentDialogResize", StringComparison.Ordinal)
                || Window.SizeToContent == SizeToContent.Manual) return;
            Window.Height = Window.Bounds.Height; Window.SizeToContent = SizeToContent.Manual;
            if (Window.Screens.ScreenFromWindow(Window) is { } screen)
                Window.MaxHeight = Math.Max(360, screen.WorkingArea.Height / screen.Scaling - 32) + DialogChrome.Grow;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        ratioTrack.Changed += _ => { if (!updating) { if (mode == 2) matchByTarget = false; QueuePreview(); } };
        triangle.Changed += () => { if (!updating) { if (mode == 2) matchByTarget = false; QueuePreview(); } };
        minimum.ValueChanged += (_, _) => { minimumLabel.Text = ((int)minimum.Value).ToString(CultureInfo.InvariantCulture) + "%"; if (!updating) { matchByTarget = true; QueuePreview(); } };
        // TextChanging, not TextChanged: that one is raised after the new text was drawn, when updating is over, so a saved mix and a chosen
        // recommendation, whose colour is written into the box, would be matched again
        pattern.TextChanging += (_, _) => { if (!updating) QueuePreview(); };
        target.TextChanging += (_, _) => { if (!updating) { matchByTarget = true; UpdateTargetColor(); QueuePreview(); } };
        layers.ValueChanged += (_, _) => { if (!updating) QueuePreview(); };
        FitModeTabs();
        Window.Opened += (_, _) =>
        {
            if (Window.Screens.ScreenFromWindow(Window) is { } screen)
            {
                Window.MaxHeight = Math.Min(680, Math.Max(360, screen.WorkingArea.Height / screen.Scaling - 32)) + DialogChrome.Grow;
                Window.MaxWidth = Math.Max(360, screen.WorkingArea.Width / screen.Scaling - 32) + DialogChrome.Grow;
                Window.MinWidth = Math.Min(Window.MinWidth, Window.MaxWidth);
                Window.Width = Math.Min(Window.Width, Window.MaxWidth);
                Window.Height = Math.Min(Window.Height, Window.MaxHeight);
            }
            QueuePreview(immediate: true);
        };
        Window.Closing += (_, e) => { if (saving) e.Cancel = true; };
        Window.Closed += (_, _) => { closed = true; previewVersion++; previewDelay?.Cancel(); CancelModeMotion(); UiMotionSettings.Changed -= UpdateModeMotion; };
        UiMotionSettings.Changed += UpdateModeMotion; UpdateModeMotion();
        updating = false; UpdateTargetColor(); SetMode(mode);
    }
    private sealed record Material(int Id, Color Color, string Name);
    private static Control MaterialView(Material material)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8 }; row.Children.Add(ShellStyles.FilamentBadge(material.Color, material.Id.ToString(), 22, 14));
        var name = Text(material.Name, 14); name.TextTrimming = TextTrimming.CharacterEllipsis; name.TextWrapping = TextWrapping.NoWrap;
        ToolTip.SetTip(row, LocalText.Get("Nozzle") + " " + material.Id + " · " + material.Name); Put(row, name, 1); return row;
    }
    private static Button MaterialChip(Material material, Action action)
    {
        var button = new Button { Content = ShellStyles.FilamentBadge(material.Color, material.Id.ToString(), 20, 12), Width = 28, MinWidth = 28, Height = 28, Padding = new Thickness(0), Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
        ToolTip.SetTip(button, LocalText.Get("Nozzle") + " " + material.Id + " · " + material.Name); button.Click += (_, _) => action(); return button;
    }
    private void SetMode(int selected)
    {
        var previous = mode;
        mode = selected;
        for (var i = 0; i < tabs.Length; i++)
        {
            tabs[i].Background = i == mode ? Accent : Brushes.Transparent; tabs[i].Foreground = i == mode ? Brushes.White : ThemePalette.Brush("#747B83");
            if (i == mode) tabs[i].Classes.Add("selected"); else tabs[i].Classes.Remove("selected");
            tabIcons[i].Css = IconCss(i == mode ? "#FFFFFF" : "#747B83");
        }
        sourceCard.IsVisible = mode is 0 or 3; targetCard.IsVisible = mode == 2; ratioCard.IsVisible = mode is 0 or 2; cycleCard.IsVisible = mode == 1; gradientCard.IsVisible = mode == 3; recommendationCard.IsVisible = mode is not (1 or PaletteMode); paletteCard!.IsVisible = mode == PaletteMode;
        addSource.IsVisible = mode == 0 && sourceCount < 3; removeSource.IsVisible = mode == 0 && sourceCount == 3; swapSources.IsVisible = mode == 3;
        for (var i = 0; i < 3; i++) sourceRows[i].IsVisible = i < (mode == 3 ? 2 : sourceCount);
        triangle.IsVisible = mode == 0 && sourceCount == 3 || mode == 2 && !string.IsNullOrEmpty(matched?.GradientComponentWeights);
        triangle.MinimumPercent = mode == 2 ? (int)minimum.Value : 10;
        ratioTrack.IsVisible = !triangle.IsVisible; minimumRow.IsVisible = mode == 2;
        ratioTrack.Minimum = mode == 2 ? minimum.Value : 0; ratioTrack.Maximum = mode == 2 ? 100 - minimum.Value : 100;
        var parent = (Panel)previewPair.Parent!; parent.Children.Remove(previewPair);
        if (mode == 1) ((StackPanel)cycleCard.Child!).Children.Add(previewPair); else ratioVisuals.Children.Add(previewPair);
        ((StackPanel)legend.Parent!).Children.Remove(legend);
        if (mode == 1) ((StackPanel)cycleCard.Child!).Children.Add(legend);
        else ((StackPanel)ratioCard.Child!).Children.Insert(2, legend);
        UpdateMixLayout();
        scroller.Offset = default; QueuePreview(immediate: true);
        if (previous != selected && Window.IsVisible) _ = AnimateModeTransitionAsync(selected > previous ? 1 : -1);
    }
    private void UpdateMixLayout()
    {
        // Three-source picking and the resulting preview share a row: a separate full-width triangle row leaves most of it empty.
        ratioVisuals.ColumnDefinitions = new ColumnDefinitions(triangle.IsVisible ? "Auto,*" : "*");
        ratioVisuals.ColumnSpacing = triangle.IsVisible ? 12 : 0;
        Grid.SetColumn(previewPair, triangle.IsVisible ? 1 : 0);
        previewPair.VerticalAlignment = VerticalAlignment.Center;
    }
    private void SetSourceCount(int value)
    {
        if (sourceCount == value) return;
        sourceCount = value;
        if (value == 3) { triangle.SetWeights([33, 33, 34]); EnsureDistinctSource(2); }
        SetMode(mode);
    }
    private void EnsureDistinctSource(int changed)
    {
        updating = true;
        for (var i = 0; i < sourceCount; i++) if (i != changed && components[i].SelectedIndex == components[changed].SelectedIndex)
            components[i].SelectedIndex = Enumerable.Range(0, 4).First(n => !components.Take(sourceCount).Any(c => c.SelectedIndex == n));
        updating = false;
    }
    private MixedFilamentEdit Collect()
    {
        if (mode == PaletteMode) return CollectPalette();
        if (mode == 1) return new("upsert", PairRecipe(1, 2, 50, 1) with { ManualPattern = pattern.Text ?? "" }, original.StableId);
        if (mode == 2 && matchByTarget)
        {
            if (target.Text is not { Length: 7 } || !Color.TryParse(target.Text, out var color) || color.A != 255) throw new ArgumentException(LocalText.Get("Enter a six-digit hexadecimal color."));
            return new("upsert", original with { UiMode = 2 }, original.StableId, Hex(color), (int)minimum.Value);
        }
        if (mode == 2 && matched is not null)
        {
            var r = string.IsNullOrEmpty(matched.GradientComponentWeights) ? PairRecipe(matched.ComponentA, matched.ComponentB, (int)ratioTrack.Value, 2)
                : matched with { GradientComponentWeights = string.Join("/", triangle.Weights.Select(w => w.ToString(CultureInfo.InvariantCulture))) };
            return new("upsert", r with { StableId = original.StableId, UiMode = 2 }, original.StableId);
        }
        var selected = components.Take(mode == 3 ? 2 : sourceCount).Select(c => c.SelectedIndex + 1).ToArray();
        if (selected.Distinct().Count() != selected.Length) throw new ArgumentException(LocalText.Get("Choose distinct physical filaments."));
        var recipe = PairRecipe(selected[0], selected[1], (int)ratioTrack.Value, mode);
        if (mode == 0 && sourceCount == 3) recipe = recipe with { DistributionMode = 0, GradientComponentIds = string.Concat(selected), GradientComponentWeights = string.Join("/", triangle.Weights.Select(w => w.ToString(CultureInfo.InvariantCulture))) };
        if (mode == 3) recipe = recipe with { DistributionMode = 0, GradientEnabled = true, GradientStart = gradientAToB ? .8 : .2,
            GradientEnd = gradientAToB ? .2 : .8, MixBPercent = 50, RatioA = 1, RatioB = 1, LocalZMaxSublayers = (int)(layers.Value ?? 2) };
        return new("upsert", recipe, original.StableId);
    }
    private MixedFilamentRecipe PairRecipe(int a, int b, int percent, int uiMode = 0)
    {
        var divisor = GreatestCommonDivisor(100 - percent, percent);
        return original with { UiMode = uiMode, ComponentA = a, ComponentB = b, MixBPercent = percent, RatioA = (100 - percent) / divisor, RatioB = percent / divisor,
            DistributionMode = 2, GradientEnabled = false, ManualPattern = "", GradientComponentIds = "", GradientComponentWeights = "" };
    }
    private static int GreatestCommonDivisor(int a, int b) { while (b != 0) (a, b) = (b, a % b); return Math.Max(1, a); }
    private Color PhysicalColor(int id) => id >= 1 && id <= state.PhysicalColors.Length && Color.TryParse(state.PhysicalColors[id - 1], out var color) ? color : Colors.Gray;
    private static string Hex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";
    private void UpdateTargetColor() { if (Color.TryParse(target.Text, out var color)) targetSwatch.Background = new SolidColorBrush(color); }
    private Control PreviewPair()
    {
        var pair = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 10 }; pair.Children.Add(new StackPanel { Spacing = 4, Children = { Text(LocalText.Get("Preview"), 12, Hint), stripes } });
        Put(pair, new StackPanel { Spacing = 4, Children = { Text(LocalText.Get("Mix Effect"), 12, Hint), blended } }, 1); return pair;
    }
    private static Control LabeledSlider(string label, Slider slider, TextBlock value)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,36"), ColumnSpacing = 8 }; row.Children.Add(Text(label, 12)); Put(row, slider, 1); Put(row, value, 2); return row;
    }
    private Flyout TargetColorPicker()
    {
        var panel = new StackPanel { Spacing = 8, Width = 240 }; var channels = new Slider[3]; var changing = false;
        for (var i = 0; i < 3; i++)
        {
            channels[i] = new Slider { Minimum = 0, Maximum = 255, Value = 128, TickFrequency = 1, IsSnapToTickEnabled = true };
            var value = Text("128", 12); var channel = i; panel.Children.Add(LabeledSlider(new[] { "R", "G", "B" }[i], channels[i], value));
            channels[i].ValueChanged += (_, _) => { value.Text = ((int)channels[channel].Value).ToString(CultureInfo.InvariantCulture); if (!changing && channels.All(c => c is not null)) target.Text = Hex(Color.FromRgb((byte)channels[0].Value, (byte)channels[1].Value, (byte)channels[2].Value)); };
        }
        var flyout = new Flyout { Content = panel };
        flyout.Opened += (_, _) => { if (Color.TryParse(target.Text, out var color)) { changing = true; channels[0].Value = color.R; channels[1].Value = color.G; channels[2].Value = color.B; changing = false; } }; return flyout;
    }
    private void AddDialogStyles()
    {
        Window.Styles.Add(new Style(s => s.OfType<Slider>()) { Setters = { new Setter(Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty, Accent) } });
        AddReferenceButtonStyles();
    }
    private void FitModeTabs()
    {
        var widest = tabs.Select((tab, i) => new FormattedText(tabLabels[i].Text ?? "", CultureInfo.CurrentCulture,
            Window.FlowDirection, new Typeface(Window.FontFamily, FontStyle.Normal, FontWeight.SemiBold), tabLabels[i].FontSize, Ink).WidthIncludingTrailingWhitespace
            + 24 + tab.Padding.Left + tab.Padding.Right + tab.Margin.Left + tab.Margin.Right).Max();
        // Card width plus the frame's shadow margin. Narrower and the tabs and the palette grid overflow, so it is also the narrowest
        // a drag can make it.
        var card = Math.Clamp(Math.Ceiling(widest * tabs.Length + 28), 540, 660);
        Window.MinWidth = card + DialogChrome.Grow; Window.Width = card + DialogChrome.Grow;
    }
    private static TextBlock Text(string text, double size = 14, IBrush? ink = null) => new() { Text = text, FontSize = size, Foreground = ink ?? Ink, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private static Border Card(Control child) => new() { Background = ShellStyles.Surface, BorderBrush = ThemePalette.Brush("#EEF0F3"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 10), BoxShadow = CardShadow, Child = child };
    private static Border Divider() => new() { Height = 1, Background = ThemePalette.Brush("#ECEEF1") };
    private static Button IconButton(string icon, string label)
    {
        var button = new Button { Content = ShellStyles.Icon(icon, 16), Width = 28, MinWidth = 28, Height = 28, MinHeight = 28, Padding = new Thickness(5), Background = ThemePalette.Brush("#F6F7F9"), BorderBrush = Edge, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(5) };
        button.Classes.Add("mixed-icon");
        ToolTip.SetTip(button, LocalText.Get(label)); Avalonia.Automation.AutomationProperties.SetName(button, LocalText.Get(label)); return button;
    }
    private static void Put(Grid grid, Control child, int column) { Grid.SetColumn(child, column); grid.Children.Add(child); }
}
