using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Vela.Application;
using Vela.Rendering;
namespace Vela.Desktop;

internal sealed class PreviewOverlay : Grid
{
    private readonly SceneViewport viewport;
    private readonly LocalizedBindings localized = new();
    private readonly ComboBox modes = new() { Width = 170, MinHeight = 26 };
    // WebGPU tube preview only (the GLES viewer and the libvgcode mode draw layers at their own quality): the toolpath
    // style (built-in and user styles, PreviewStyleCatalog; the last item opens the user styles folder) and the effects
    private readonly ComboBox styles = new() { Width = 170, MinHeight = 26, IsVisible = false };
    private readonly ComboBox qualities = new() { Width = 170, MinHeight = 26, IsVisible = false };
    private static readonly (string Text, PreviewQuality? Value)[] qualityNames =
    [
        ("Auto quality", null), ("Low quality", PreviewQuality.Low), ("Medium quality", PreviewQuality.Medium),
        ("High quality", PreviewQuality.High), ("Ultra quality", PreviewQuality.Ultra)
    ];
    private IReadOnlyList<PreviewStyleEntry> catalog = PreviewStyleCatalog.Load();
    private PreviewStyleEntry style;
    private PreviewQuality? quality = PreviewRenderPreference.LoadQuality();
    private bool renderSettingsSent;
    private readonly StackPanel entries = new() { Spacing = 2 };
    private readonly TextBlock currentPlateTitle = new() { FontWeight = FontWeight.Bold, IsVisible = false };
    private readonly ContentControl allPlatesStatistics = new() { IsVisible = false };
    private readonly ContentControl currentPlateStatistics = new() { IsVisible = false };
    private readonly Border legend;
    private readonly ScrollViewer legendScroll;
    private readonly StackPanel renderSettings = new() { Spacing = 3, IsVisible = false };
    private readonly Button renderSettingsButton;
    private AllPlatesStatistics? currentStatistics;
    private string? sliceEngine;
    private JsonElement? legendSummary;
    private readonly DualRangeControl layers = new(true), moves = new(false);
    internal DualRangeControl LayerSlider => layers;
    internal DualRangeControl MoveSlider => moves;
    private readonly TextBlock layerLabel = new() { HorizontalAlignment = HorizontalAlignment.Right, FontSize = 12 };
    // CAM-style toolhead playback above the moves slider
    private readonly ToolheadPlayerBar player;
    private bool refreshing, modeChosen, needsViewSync, userChose;
    private float[] layerZ = [];
    private uint selectedView = 1;
    private Guid job;
    public void BeginJob(Guid id)
    {
        if (job==id) return;
        player.StopForNewSlice();
        job=id; layers.ResetRange(); moves.ResetRange(); needsViewSync=true; legendSummary=null;
    }
    // Original dropdown order differs from libvgcode EViewType ordinal.
    private static readonly (string Text, uint Value)[] viewTypes =
    [
        ("Summary",0), ("Line Type",1), ("Filament",2), ("Speed",3), ("Actual Speed",4),
        ("Acceleration",14), ("Jerk",15), ("Layer Height",5), ("Line Width",6), ("Flow",7),
        ("Actual Flow",8), ("Layer Time",9), ("Layer Time (log)",10), ("Fan Speed",11),
        ("Temperature",12), ("Pressure Advance",13)
    ];
    private static readonly string[] roleNames =
    ["Undefined","Inner wall","Outer wall","Overhang wall","Sparse infill","Internal solid infill","Top surface","Bottom surface",
     "Ironing","Bridge","Internal Bridge","Gap infill","Skirt","Brim","Support","Support interface","Support transition","Prime tower","Custom","Multiple"];

    /// <summary>The live print view's panel: the view, style and quality boxes and the legend only; the sliders and the player bar
    /// are hidden and driven by <see cref="Player"/>'s follow mode.</summary>
    public bool Follow { get; }
    internal ToolheadPlayerBar Player => player;

    public PreviewOverlay(SceneViewport viewport) : this(viewport, false) { }

    public PreviewOverlay(SceneViewport viewport, bool follow)
    {
        this.viewport = viewport;
        Follow = follow;
        style = PreviewRenderPreference.Resolve(catalog, PreviewRenderPreference.LoadStyle());
        // "Remember last used color scheme" opens on the stored view type instead of choosing Filament / Line Type by the filaments used.
        // The live print view keeps its fixed filament colours.
        if (!follow)
        {
            if (AppPreferences.Loaded is not null) RestoreColorScheme();
            else _ = AppPreferences.WarmAsync().ContinueWith(_ => Avalonia.Threading.Dispatcher.UIThread.Post(RestoreColorScheme), TaskScheduler.Default);
        }
        IsVisible = false;
        var panel = new StackPanel { Spacing = 3 };
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        var fold = new Button { Content = PreviewLegendStyle.Text("⌃"), Width = 24, MinWidth = 24, MinHeight = 24,
            Padding = new Thickness(2), Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
        fold.Classes.Add("tool");
        modes.Width = double.NaN; modes.HorizontalAlignment = HorizontalAlignment.Stretch;
        renderSettingsButton = new Button { Content = ShellStyles.Icon("settings", 16), Width = 24, MinWidth = 24, MinHeight = 24,
            Padding = new Thickness(2), Background = Brushes.Transparent, BorderThickness = new Thickness(0), IsVisible = false };
        renderSettingsButton.Classes.Add("tool");
        ToolTip.SetTip(renderSettingsButton, LocalText.Get("Preview quality"));
        header.Children.Add(fold); Grid.SetColumn(modes, 1); header.Children.Add(modes);
        Grid.SetColumn(renderSettingsButton, 2); header.Children.Add(renderSettingsButton);
        panel.Children.Add(header);
        styles.Name = "PreviewMaterialStyle"; styles.Width = double.NaN; styles.HorizontalAlignment = HorizontalAlignment.Stretch;
        qualities.Width = double.NaN; qualities.HorizontalAlignment = HorizontalAlignment.Stretch;
        panel.Children.Add(styles);
        renderSettings.Children.Add(qualities); panel.Children.Add(renderSettings);
        var statistics = new StackPanel { Spacing = 2, Children = { currentPlateTitle, currentPlateStatistics, entries, allPlatesStatistics } };
        legendScroll = new ScrollViewer { Content = statistics, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        fold.Click += (_, _) => { legendScroll.IsVisible = !legendScroll.IsVisible; fold.Content = PreviewLegendStyle.Text(legendScroll.IsVisible ? "⌃" : "⌄"); ResizeSourceRegions(); };
        renderSettingsButton.Click += (_, _) => { renderSettings.IsVisible = !renderSettings.IsVisible; ResizeSourceRegions(); };
        panel.Children.Add(legendScroll);
        legend = new Border { Child = panel, CornerRadius = new CornerRadius(8), Padding = new Thickness(8, 5),
            Background = PreviewLegendStyle.Background, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0,4,98.4,0), MinWidth = 320 };
        legend.Styles.Add(new Style(x => x.OfType<TextBlock>()) { Setters =
        { new Setter(TextBlock.FontSizeProperty, PreviewLegendStyle.FontSize), new Setter(TextBlock.ForegroundProperty, PreviewLegendStyle.TextBrush) } });
        legend.Styles.Add(new Style(x => x.OfType<ComboBox>()) { Setters =
        { new Setter(ComboBox.FontSizeProperty, PreviewLegendStyle.FontSize), new Setter(ComboBox.ForegroundProperty, PreviewLegendStyle.TextBrush),
          new Setter(ComboBox.BackgroundProperty, PreviewLegendStyle.Frame), new Setter(ComboBox.BorderBrushProperty, PreviewLegendStyle.Rule),
          new Setter(ComboBox.PaddingProperty, new Thickness(5, 1)) } });
        legend.Styles.Add(new Style(x => x.OfType<ComboBoxItem>()) { Setters =
        { new Setter(ComboBoxItem.ForegroundProperty, PreviewLegendStyle.TextBrush), new Setter(ComboBoxItem.BackgroundProperty, PreviewLegendStyle.Frame) } });
        // the chosen row and the row under the pointer: on the theme's light accent tint the legend's light text cannot be read
        void RowState(IBrush background, IBrush border, params string[] states) => legend.Styles.Add(new Style(x =>
            states.Aggregate(x.OfType<ComboBoxItem>(), (row, state) => row.Class(state)).Template().OfType<ContentPresenter>().Name("PART_ContentPresenter"))
        { Setters = { new Setter(ContentPresenter.BackgroundProperty, background), new Setter(ContentPresenter.BorderBrushProperty, border),
            new Setter(ContentPresenter.ForegroundProperty, PreviewLegendStyle.TextBrush) } });
        RowState(PreviewLegendStyle.RowChosen, PreviewLegendStyle.RowChosen, ":selected");
        RowState(PreviewLegendStyle.RowChosen, PreviewLegendStyle.Rule, ":pointerover");
        RowState(PreviewLegendStyle.RowChosen, PreviewLegendStyle.Rule, ":selected", ":pointerover");
        if (follow)
        {
            // The live print view: one row in the upper left, only the look box; no filament list, estimates, option toggles, fold or quality
            // buttons, and no view type box: always the filament colours, as the camera sees the print.
            modes.IsVisible = false; selectedView = 2; modeChosen = true; needsViewSync = true;
            fold.IsVisible = false; legendScroll.IsVisible = false; renderSettings.IsVisible = false; renderSettingsButton.IsVisible = false;
            panel.Orientation = Orientation.Horizontal; panel.Spacing = 6;
            modes.Width = 170; styles.Width = 170;
            legend.HorizontalAlignment = HorizontalAlignment.Left; legend.Margin = new Thickness(8, 8, 0, 0); legend.MinWidth = 0;
        }
        Children.Add(legend);
        legend.PropertyChanged += (_, e) => { if (e.Property == BoundsProperty) LegendBoundsChanged?.Invoke(); };
        layers.HorizontalAlignment = HorizontalAlignment.Right; layers.VerticalAlignment = VerticalAlignment.Center; layers.Width = 98.4;
        Children.Add(layers);
        layerLabel.VerticalAlignment = VerticalAlignment.Bottom; layerLabel.Margin = new Thickness(0,0,4,44);
        Children.Add(layerLabel);
        layerLabel.IsVisible = !follow;
        moves.HorizontalAlignment = HorizontalAlignment.Center; moves.VerticalAlignment = VerticalAlignment.Bottom; moves.Height = 38.4;
        Children.Add(moves);
        player = new ToolheadPlayerBar(viewport, layers, moves) { Margin = new Thickness(8, 0, 8, 40), FollowMode = follow };
        player.Paused += () => { if (legendSummary is { } latest) RebuildLegend(latest); };
        Children.Add(player);
        player.PropertyChanged += (_, e) => { if (e.Property == BoundsProperty || e.Property == IsVisibleProperty) PlayerBoundsChanged?.Invoke(); };
        // the live print view hides its panel while not matched; its player must stay active (Stop would end the follow mode for good)
        PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty && !IsVisible && !follow) player.Stop(); };
        modes.SelectionChanged += (_, _) =>
        {
            if (refreshing || modes.SelectedIndex < 0) return;
            selectedView = viewTypes[modes.SelectedIndex].Value; modeChosen = true; userChose = true;
            viewport.SetPreviewViewType(selectedView);
            if (!Follow) RememberColorScheme(selectedView);
        };
        styles.SelectionChanged += (_, _) =>
        {
            if (refreshing || styles.SelectedIndex < 0) return;
            if (styles.SelectedIndex >= catalog.Count) { OpenStylesFolder(); ShowStyles(); return; }
            style = catalog[styles.SelectedIndex];
            PreviewRenderPreference.SaveStyle(style.Id);
            viewport.SetPreviewStyle(style.Style, style.Look); renderSettingsSent = true;
        };
        styles.DropDownOpened += (_, _) =>
        {
            catalog = PreviewStyleCatalog.Load();
            var reloaded = PreviewRenderPreference.Resolve(catalog, style.Id);
            if (reloaded != style && renderSettingsSent) viewport.SetPreviewStyle(reloaded.Style, reloaded.Look);
            style = reloaded;
            ShowStyles();
        };
        qualities.SelectionChanged += (_, _) =>
        {
            if (refreshing || qualities.SelectedIndex < 0) return;
            quality = qualityNames[qualities.SelectedIndex].Value;
            PreviewRenderPreference.SaveQuality(quality);
            viewport.SetPreviewQuality(quality); renderSettingsSent = true;
        };
        layers.RangeChanged += (first,last) => { viewport.SetPreviewLayerRange((ulong)first,(ulong)last); UpdateLayerLabel(first,last); player.OnUserLayerRange(last); };
        moves.RangeChanged += (first,last) => { viewport.SetPreviewStepRange((ulong)first,(ulong)last); player.OnUserStepRange(last); };
        SizeChanged += (_, _) => ResizeSourceRegions();
        RefreshLanguage();
    }
    /// <summary>Left edge of the legend in overlay coordinates (NaN before it is laid out); floating cards stay left of it.</summary>
    public double LegendLeft => legend.Bounds.Width > 0 ? legend.Bounds.X : double.NaN;
    public event Action? LegendBoundsChanged;

    /// <summary>Height from the overlay's bottom edge to the top of the toolhead player bar, 0 while it is not shown; the notification
    /// cards stay above it.</summary>
    public double PlayerTopFromBottom => player.IsEffectivelyVisible && player.Bounds.Height > 0 && Bounds.Height > 0
        ? Math.Max(0, Bounds.Height - player.Bounds.Top) : 0;
    public event Action? PlayerBoundsChanged;

    /// <summary>The current plate's slice for the toolhead player (null preview: none); a new job resets the player and starts the
    /// engine's collision check in the background.</summary>
    public void SetPlaybackSource(Guid jobId, string? preview, Vela.Application.Preview.CollisionReport? collisions) => player.SetSource(jobId, preview, collisions);

    /// <summary>Aggregate statistics share the right-hand legend; its controls and role entries still describe the active plate.</summary>
    public void SetAllPlatesStatistics(Control? content)
    {
        var entering = content is not null && allPlatesStatistics.Content is null;
        allPlatesStatistics.Content = content;
        if (entering && selectedView != 2)
        {
            selectedView = 2; modeChosen = true;
            var wasRefreshing = refreshing; refreshing = true;
            try { modes.SelectedIndex = Array.FindIndex(viewTypes, x => x.Value == selectedView); }
            finally { refreshing = wasRefreshing; }
            viewport.SetPreviewViewType(selectedView);
        }
        allPlatesStatistics.IsVisible = content is not null && selectedView == 2;
        currentPlateTitle.IsVisible = content is not null && selectedView == 2;
        ResizeSourceRegions();
    }

    public void SetSliceEngine(string? text)
    {
        if (text == sliceEngine) return;
        sliceEngine = text;
        if (legendSummary is { } summary) RebuildLegend(summary);
    }

    public void SetCurrentPlateStatistics(AllPlatesStatistics? statistics)
    {
        currentStatistics = statistics;
        currentPlateStatistics.Content = statistics is null ? null : PreviewLegendStyle.FilamentTable(statistics);
        currentPlateStatistics.IsVisible = statistics is not null && selectedView == 2;
        if (legendSummary is { } summary) RebuildLegend(summary);
        ResizeSourceRegions();
    }

    private void ShowStyles()
    {
        var was = refreshing;
        refreshing = true;
        styles.ItemsSource = catalog.Select(x => x.BuiltIn ? LocalText.Get(x.Name) : x.Name).Append(LocalText.Get("Open styles folder…")).ToArray();
        styles.SelectedIndex = catalog.ToList().FindIndex(x => x.Id == style.Id);
        refreshing = was;
    }

    private static void OpenStylesFolder()
    {
        PreviewStyleCatalog.EnsureFolder();
        try { Vela.Desktop.Platform.ShellFolders.Open(PreviewStyleCatalog.Folder); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Vela.Application.Diagnostics.AppLog.Warning("preview", "styles folder not opened: " + error.Message);
        }
    }

    private void RestoreColorScheme()
    {
        if (userChose || allPlatesStatistics.Content is not null || AppPreferences.Loaded is not { RememberColorScheme: true, ColorScheme: { } remembered } || !viewTypes.Any(x => x.Value == remembered)) return;
        selectedView = remembered; modeChosen = true;
        var wasRefreshing = refreshing; refreshing = true;
        try { modes.SelectedIndex = Array.FindIndex(viewTypes, x => x.Value == selectedView); }
        finally { refreshing = wasRefreshing; }
        viewport.SetPreviewViewType(selectedView);
    }

    // The user's choice is stored only while the preference is on; every choice is written, in order (AppPreferences serialises the
    // writes), so a quick change back is not lost.
    private static uint latestScheme;
    private static async void RememberColorScheme(uint view)
    {
        latestScheme = view;
        if (AppPreferences.Loaded is null)
        {
            await AppPreferences.WarmAsync();
            if (latestScheme != view) return;
        }
        if (AppPreferences.Loaded is not { RememberColorScheme: true }) return;
        var saved = await AppPreferences.SetAsync(AppPreferences.ColorSchemeKey, view);
        if (!saved.IsSuccess) Vela.Application.Diagnostics.AppLog.Warning("preferences", "colour scheme not stored: " + saved.ErrorCode + " " + saved.Message);
    }

    public void RefreshLanguage()
    {
        refreshing = true;
        currentPlateTitle.Text = LocalText.Get("Plate");
        modes.ItemsSource = viewTypes.Select(x => LocalText.Get(x.Text)).ToArray();
        modes.SelectedIndex = Array.FindIndex(viewTypes, x => x.Value == selectedView);
        ShowStyles();
        qualities.ItemsSource = qualityNames.Select(x => LocalText.Get(x.Text)).ToArray();
        qualities.SelectedIndex = Array.FindIndex(qualityNames, x => x.Value == quality);
        ToolTip.SetTip(styles, LocalText.Get("Preview style"));
        ToolTip.SetTip(qualities, LocalText.Get("Preview quality"));
        ToolTip.SetTip(renderSettingsButton, LocalText.Get("Preview quality"));
        localized.Refresh();
        player.RefreshLanguage();
        if (currentStatistics is not null) currentPlateStatistics.Content = PreviewLegendStyle.FilamentTable(currentStatistics);
        if (legendSummary is { } summary) RebuildLegend(summary);
        refreshing = false;
    }
    private void ResizeSourceRegions()
    {
        legend.MaxHeight = Bounds.Height * .75;
        var boxes = 36 + (styles.IsVisible ? 30 : 0) + (renderSettings.IsVisible ? 30 : 0);
        legendScroll.MaxHeight = Math.Max(0, Bounds.Height * .75 - boxes);
        layers.Height = Bounds.Height * .8;
        moves.Width = Math.Max(0, Bounds.Width - 2 * Math.Max(113*.6, Bounds.Width*.2));
    }
    public void Update(JsonElement summary)
    {
        refreshing = true;
        try
        {
            layerZ = summary.GetProperty("layersZ").EnumerateArray().Select(x => x.GetSingle()).ToArray();
            layers.Configure(Math.Max(0,layerZ.Length-1));
            var count = summary.GetProperty("stepCount").GetUInt64();
            moves.Configure(count == 0 ? 0 : checked((int)count-1));
            layers.IsVisible = layerZ.Length > 0 && !Follow; moves.IsVisible = count > 0 && !Follow;
            if (!modeChosen && summary.TryGetProperty("usedExtruders", out var used))
            {
                selectedView = used.ValueKind == JsonValueKind.Array && used.GetArrayLength() > 1 ? 2u : 1u;
                modes.SelectedIndex = Array.FindIndex(viewTypes, x => x.Value == selectedView);
                viewport.SetPreviewViewType(selectedView); modeChosen = true;
            }
            var showBoxes = viewport.ToolpathPresenter is { Available: true, SupportsStyles: true };
            if (styles.IsVisible != showBoxes)
            {
                styles.IsVisible = qualities.IsVisible = renderSettingsButton.IsVisible = showBoxes;
                if (Follow) renderSettingsButton.IsVisible = qualities.IsVisible = false;
                if (!showBoxes) renderSettings.IsVisible = false;
                ResizeSourceRegions();
            }
            if (styles.IsVisible && !renderSettingsSent)
            {
                viewport.SetPreviewStyle(style.Style, style.Look);
                viewport.SetPreviewQuality(quality);
                renderSettingsSent = true;
            }
            if(needsViewSync)
            { viewport.SetPreviewViewType(selectedView); needsViewSync=false; }
            legendSummary = summary.Clone();
            if (!player.Playing) RebuildLegend(summary);
            UpdateLayerLabel(layers.First,layers.Last);
            player.OnSummary(legendSummary.Value);
        }
        finally { refreshing = false; }
    }

    private void RebuildLegend(JsonElement summary)
    {
        entries.Children.Clear();
        currentPlateStatistics.IsVisible = selectedView == 2 && currentPlateStatistics.Content is not null;
        allPlatesStatistics.IsVisible = selectedView == 2 && allPlatesStatistics.Content is not null;
        currentPlateTitle.IsVisible = allPlatesStatistics.IsVisible;
        if (selectedView is >= 3 and <= 15)
        {
            if (summary.TryGetProperty("rangeEntries", out var range))
                foreach (var tick in range.EnumerateArray().OrderByDescending(t => t.GetProperty("value").GetSingle()))
                {
                    var value = tick.GetProperty("value").GetSingle();
                    if (!float.IsFinite(value)) continue;
                    AddLegendRow(tick.GetProperty("rgb"), NumericLegendValue(value));
                }
        }
        else if (selectedView == 2 && currentPlateStatistics.Content is null)
        {
            var paletteName = summary.TryGetProperty("colorPrintRgb", out var printColors) && printColors.GetArrayLength() > 0
                ? "colorPrintRgb" : "toolsRgb";
            if (summary.TryGetProperty(paletteName, out var palette))
            {
                var index = 1;
                foreach (var rgb in palette.EnumerateArray()) AddLegendRow(rgb, LocalText.Get("Filament") + " " + index++);
            }
        }
        else if (selectedView is 0 or 1) AddRoles(summary);
        if (selectedView is 0 or 1) AddOptions(summary, heading: false);
        AddTimeStatistics(summary);
        if (selectedView == 2) AddOptions(summary, heading: true);
    }
    private void AddLegendRow(JsonElement color, string text)
    {
        var rgb = color.EnumerateArray().Select(x => x.GetByte()).ToArray();
        if (rgb.Length < 3) return;
        entries.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children =
        {
            new Border { Width = 14, Height = 14, Background = new SolidColorBrush(Color.FromRgb(rgb[0], rgb[1], rgb[2])), VerticalAlignment = VerticalAlignment.Center },
            PreviewLegendStyle.Text(text)
        } });
    }

    private void AddRoles(JsonElement summary)
    {
        if (!summary.TryGetProperty("roleEntries", out var roles)) return;
        var table = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto,Auto,Auto,Auto") };
        void Cell(string text, int row, int column, bool bold = false, int span = 1)
        {
            var cell = PreviewLegendStyle.Text(text, bold); cell.Margin = new Thickness(3, 1);
            if (column == 1) { cell.MaxWidth = 120; cell.TextTrimming = TextTrimming.CharacterEllipsis; ToolTip.SetTip(cell, text); }
            Grid.SetRow(cell, row); Grid.SetColumn(cell, column); Grid.SetColumnSpan(cell, span); table.Children.Add(cell);
        }
        table.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        Cell(LocalText.Get("Line Type"), 0, 0, true, 2); Cell(LocalText.Get("Time"), 0, 2, true);
        Cell("%", 0, 3, true); Cell(LocalText.Get("Usage"), 0, 4, true, 2);
        var total = currentStatistics is { TotalSeconds: > 0 } stats ? stats.TotalSeconds :
            summary.TryGetProperty("totalTime", out var totalTime) ? totalTime.GetDouble() : 0;
        var row = 1;
        foreach(var role in roles.EnumerateArray().Where(x => x.TryGetProperty("used", out var used) && used.GetBoolean())
            .OrderBy(x => x.GetProperty("libRole").GetUInt32()))
        {
            var id = role.GetProperty("nativeRole").GetUInt32();
            if (id >= roleNames.Length) continue;
            table.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var swatch = Swatch(role.GetProperty("rgb")); Grid.SetRow(swatch, row); table.Children.Add(swatch);
            var label = LocalText.Get(roleNames[id]); Cell(label, row, 1);
            var seconds = role.TryGetProperty("time", out var time) ? time.GetDouble() : 0;
            Cell(FormatTime((float)seconds), row, 2);
            var percent = total > 0 ? seconds * 100 / total : 0;
            Cell(percent < .1 ? "<0.1" : percent.ToString("0.0", CultureInfo.InvariantCulture), row, 3);
            var usage = currentStatistics?.RoleUsage.GetValueOrDefault((int)id);
            Cell(usage is null ? "—" : usage.Meters.ToString("0.00", CultureInfo.InvariantCulture) + "m", row, 4);
            Cell(usage is null ? "—" : usage.Grams.ToString("0.00", CultureInfo.InvariantCulture) + "g", row, 5);
            var visible = !role.TryGetProperty("visible", out var shown) || shown.GetBoolean();
            var eye = PreviewLegendStyle.Visibility(visible, label, value => viewport.SetPreviewRoleVisible(id, value));
            Grid.SetRow(eye, row); Grid.SetColumn(eye, 6); table.Children.Add(eye);
            row++;
        }
        entries.Children.Add(table);
    }

    private static Border Swatch(JsonElement color)
    {
        var rgb = color.EnumerateArray().Select(x => x.GetByte()).ToArray();
        return new Border { Width = 9, Height = 9, Margin = new Thickness(3, 0), VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(rgb.Length >= 3 ? Color.FromRgb(rgb[0], rgb[1], rgb[2]) : Colors.Gray) };
    }

    private void AddOptions(JsonElement summary, bool heading)
    {
        if (!summary.TryGetProperty("optionEntries", out var options)) return;
        if (heading) entries.Children.Add(PreviewLegendStyle.Heading("Options"));
        string[] labels = ["Travel", "Wipe", "Retract", "Unretract", "Seam"];
        foreach(var id in new uint[] { 0, 2, 3, 1, 4 })
        {
            var found = options.EnumerateArray().FirstOrDefault(x => x.GetProperty("option").GetUInt32() == id);
            if (found.ValueKind != JsonValueKind.Object) continue;
            var visible = found.GetProperty("visible").GetBoolean(); var label = LocalText.Get(labels[id]);
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), MinHeight = 20 };
            row.Children.Add(Swatch(found.GetProperty("rgb")));
            var text = PreviewLegendStyle.Text(label); text.Margin = new Thickness(3, 0);
            if (!visible) text.Foreground = PreviewLegendStyle.MutedBrush;
            Grid.SetColumn(text, 1); row.Children.Add(text);
            var eye = PreviewLegendStyle.Visibility(visible, label, value => viewport.SetPreviewOptionVisible(id, value));
            Grid.SetColumn(eye, 2); row.Children.Add(eye); entries.Children.Add(row);
        }
    }

    private void AddTimeStatistics(JsonElement summary)
    {
        var stats = currentStatistics;
        var seconds = stats is { TotalSeconds: > 0 } ? stats.TotalSeconds :
            summary.TryGetProperty("totalTime", out var value) ? value.GetDouble() : 0;
        entries.Children.Add(PreviewLegendStyle.Heading(selectedView is 0 or 1 ? "Total estimation" : "Time Estimation"));
        var table = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        var row = 0;
        void Line(string label, string text, string extra = "", string? name = null)
        {
            table.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var title = PreviewLegendStyle.Text(LocalText.Get(label) + ":"); title.Margin = new Thickness(0, 1, 12, 1);
            var data = PreviewLegendStyle.Text(text); if (name is not null) data.Name = name;
            var tail = PreviewLegendStyle.Text(extra); tail.Margin = new Thickness(6, 0, 0, 0);
            Grid.SetRow(title, row); Grid.SetRow(data, row); Grid.SetColumn(data, 1); Grid.SetRow(tail, row); Grid.SetColumn(tail, 2);
            table.Children.Add(title); table.Children.Add(data); table.Children.Add(tail); row++;
        }
        if (selectedView is 0 or 1)
        {
            static string Meters(double number) => number.ToString("0.00", CultureInfo.InvariantCulture) + " m";
            static string Grams(double number) => number.ToString("0.00", CultureInfo.InvariantCulture) + " g";
            Line("Total Filament", stats is null ? "—" : Meters(stats.Filaments.Sum(f => f.UsedMeters)), stats is null ? "" : Grams(stats.Filaments.Sum(f => f.UsedGrams)));
            var modelKnown = stats is not null && stats.Filaments.All(f => f.Model is not null);
            Line("Model Filament", modelKnown ? Meters(stats!.Filaments.Sum(f => f.Model!.Meters)) : "—",
                modelKnown ? Grams(stats!.Filaments.Sum(f => f.Model!.Grams)) : "");
            Line("Cost", stats?.TotalCost.ToString("0.00", CultureInfo.InvariantCulture) ?? "—");
        }
        if (stats?.PreparationSeconds is not { } prepareSeconds || prepareSeconds != 0)
            Line("Heat-up and tool changes", stats?.PreparationSeconds is { } prepare ? FormatTime((float)prepare) : "—");
        Line("Model printing time", stats?.PreparationSeconds is { } ready ? FormatTime((float)Math.Max(0, seconds - ready)) : "—");
        Line("Total time", FormatTime((float)seconds), name: "PreviewTimeEstimate");
        entries.Children.Add(table);
        // This is the slicer's own estimate; the printer start-sequence estimate remains a separate verdict.
        entries.Children.Add(new TextBlock { Text = LocalText.Get("Slicer estimate, without the start sequence"), FontSize = 11,
            Foreground = PreviewLegendStyle.MutedBrush, Name = "PreviewTimeEstimateScope" });
        if (sliceEngine is not null)
            entries.Children.Add(new TextBlock { Text = sliceEngine, FontSize = 11, Foreground = PreviewLegendStyle.MutedBrush, Name = "PreviewSliceEngine" });
    }

    private string NumericLegendValue(float value)
    {
        var unit = selectedView switch
        {
            3 or 4 or 15 => " mm/s", 5 or 6 => " mm", 7 or 8 => " mm³/s", 9 or 10 => " s",
            11 => " %", 12 => " °C", 14 => " mm/s²", _ => ""
        };
        return value.ToString(selectedView is 5 or 6 or 13 ? "0.000" : "0.##", CultureInfo.InvariantCulture) + unit;
    }
    private void UpdateLayerLabel(int first, int last)
    {
        viewport.PreviewTop = layerZ.Length == 0 ? null : layerZ[last];
        layerLabel.Text = layerZ.Length == 0 ? "" : (last+1).ToString(CultureInfo.InvariantCulture) + " / " +
            layerZ[last].ToString("0.00",CultureInfo.InvariantCulture) + " mm";
    }
    private static string FormatTime(float seconds)
    {
        if (!float.IsFinite(seconds)) return "—";
        var time=TimeSpan.FromSeconds(Math.Max(0,seconds));
        return time.TotalHours >= 1 ? $"{(int)time.TotalHours}h{time.Minutes}m" : time.TotalMinutes >= 1
            ? $"{time.Minutes}m{time.Seconds}s" : $"{time.Seconds}s";
    }
}

internal sealed class DualRangeControl(bool vertical) : Control
{
    public int First { get; private set; }
    public int Last { get; private set; }
    public int Maximum { get; private set; }
    private int active = 1;
    private bool dragging;
    public event Action<int,int>? RangeChanged;
    public DualRangeControl() : this(false) { }
    public void ResetRange() { First=0; Last=Maximum; InvalidateVisual(); }
    public void Configure(int maximum)
    {
        if (Maximum != maximum) { Maximum=maximum; First=0; Last=maximum; }
        IsEnabled=maximum>0; InvalidateVisual();
    }
    private double TrackLength => Math.Max(1,(vertical ? Bounds.Height : Bounds.Width)-24);
    private double Position(int value) => 12 + TrackLength * (Maximum == 0 ? 0 : (double)value / Maximum);
    private Point PointAt(int value) => vertical ? new(Bounds.Width/2, Bounds.Height-Position(value)) : new(Position(value),Bounds.Height/2);
    public override void Render(DrawingContext context)
    {
        var start=PointAt(0); var end=PointAt(Maximum);
        context.DrawLine(new Pen(ThemePalette.Brush("#CECECE"),7.2),start,end);
        context.DrawLine(new Pen(ShellStyles.Accent,7.2),PointAt(First),PointAt(Last));
        // IMSlider handle radius 12 / border 2 times the original slider scale 0.6.
        foreach(var value in new[]{First,Last})
        {
            context.DrawEllipse(Brushes.White,null,PointAt(value),7.2,7.2);
            context.DrawEllipse(ShellStyles.Accent,null,PointAt(value),6,6);
            if (value == (active==0 ? First:Last))
                context.DrawEllipse(null,new Pen(ShellStyles.Accent,1.2),PointAt(value),9,9);
        }
    }
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (!IsEnabled || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var p=e.GetPosition(this);
        active=DistanceSquared(p,PointAt(First)) < DistanceSquared(p,PointAt(Last)) ? 0:1;
        dragging=true; e.Pointer.Capture(this); Focus(); SetFrom(p); e.Handled=true;
    }
    protected override void OnPointerMoved(PointerEventArgs e) { if (dragging) { SetFrom(e.GetPosition(this)); e.Handled=true; } }
    protected override void OnPointerReleased(PointerReleasedEventArgs e) { dragging=false; e.Pointer.Capture(null); e.Handled=true; }
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e) { dragging=false; base.OnPointerCaptureLost(e); }
    private static double DistanceSquared(Point a, Point b) => (a.X-b.X)*(a.X-b.X)+(a.Y-b.Y)*(a.Y-b.Y);
    private void SetFrom(Point p)
    {
        var coordinate=vertical ? Bounds.Height-p.Y : p.X;
        Move(Math.Clamp((int)Math.Round((coordinate-12)/TrackLength*Maximum),0,Maximum));
    }
    internal void Move(int value, int? handle = null)
    {
        if(handle is { } h) active=h;
        if(active==0) First=Math.Min(value,Last); else Last=Math.Max(value,First);
        InvalidateVisual(); RangeChanged?.Invoke(First,Last);
    }
}
