using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.Styling;
using Vela.Application;
using Vela.Application.Thumbnails;
using Vela.Contracts;
namespace Vela.Desktop;

// The preview's plate toolbar: a column at the top left with the all-plates item first (shown with more than one non-empty plate:
// Slice all, then the statistics once every plate is sliced), then one item per plate with its number and state (empty, not
// sliced, slicing, failed, sliced). A click shows the plate's result, slices it when not sliced, or goes back to Prepare when it
// failed. Every item shows the plate's model picture (PlateThumbnail, drawn off the UI thread by PlateThumbnailCache, again only
// when the content changes). VELA_PLATE_TOOLBAR_CAPTURE=1 keeps the old capture of sliced plates.
public sealed partial class MainWindow
{
    internal const string PlateToolbarName = "PlateToolbar";
    internal const string AllPlatesStatsItemName = "AllPlatesStatsItem";
    internal const string AllPlatesStatsPanelName = "AllPlatesStatsPanel";
    internal const double PlateItemSize = 100;
    /// <summary>Pixel size of a plate picture (Orca 512; the item is 100 DIP, twice that covers high-DPI screens).</summary>
    internal const int PlatePictureSize = 256;
    /// <summary>Orca's thumbnail fills the view (zoom_to_box margin 1.025 on a box grown by 1-2 %).</summary>
    internal const float PlatePictureFill = 0.95f;
    internal const string PlateToolbarCaptureVariable = "VELA_PLATE_TOOLBAR_CAPTURE";
    private static readonly IBrush TileHover = new SolidColorBrush(Color.FromRgb(171, 171, 171));
    private static readonly IBrush AccentHover = ThemePalette.Brush("#FF8F38");
    private static readonly IBrush FailedRedHover = new SolidColorBrush(Color.FromRgb(239, 88, 88));
    private static readonly IBrush PlateDim = new SolidColorBrush(Color.FromArgb(50, 0, 0, 0));
    private static readonly IBrush PlateBackground = new SolidColorBrush(Color.FromArgb(10, 0, 0, 0));
    private static readonly IBrush FailedRed = new SolidColorBrush(Color.FromRgb(225, 74, 74));
    private static readonly IBrush ProgressGrey = new SolidColorBrush(Color.FromRgb(128, 128, 128));
    private static readonly IBrush ItemText = ThemePalette.Brush("#4D4D4D");
    private Border? plateToolbar;
    private readonly StackPanel plateToolbarItems = new() { Spacing = 4 };
    private Border? allPlatesStatsPanel;
    private readonly Dictionary<int, (Guid Job, Bitmap Image)> plateThumbnails = [];   // old capture path (VELA_PLATE_TOOLBAR_CAPTURE=1)
    private PlateThumbnailCache<Bitmap>? plateToolbarPictures;
    private Dictionary<int, long> platePictureKeys = [];
    private readonly HashSet<int> failedPlates = [];
    private int? slicingPlate;
    private int plateClickGeneration;   // the latest toolbar click; an older click's plate selection starts no slice
    private double slicingPercent;

    /// <summary>The all-plates item is selected: the statistics show once every non-empty plate is sliced.</summary>
    internal bool AllPlatesStatsSelected { get; set; }
    internal Task? PlateToolbarOperation { get; private set; }
    internal Border? PlateToolbarView => plateToolbar;
    internal Border? AllPlatesStatsPanel => allPlatesStatsPanel;
    internal Task PlatePicturesRefresh { get; private set; } = Task.CompletedTask;
    internal PlateThumbnailCache<Bitmap>? PlateToolbarPictures => plateToolbarPictures;
    /// <summary>The old picture of sliced plates (a capture of the loaded preview) instead of the plate's model picture.</summary>
    internal static bool UsePreviewCapturePictures => Environment.GetEnvironmentVariable(PlateToolbarCaptureVariable) == "1";

    private Control CreatePlateToolbar()
    {
        plateToolbar = new Border
        {
            Name = PlateToolbarName, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(5, 5, 0, 96), Padding = new Thickness(8), CornerRadius = new CornerRadius(8),
            Background = ThemePalette.Brush("#B2FFFFFF", "#B22D2D31"), IsVisible = false,
            Child = new ScrollViewer { Content = plateToolbarItems, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto }
        };
        AddPlateToolbarStyles(plateToolbar.Styles);
        return plateToolbar;
    }

    /// <summary>Hover as in Orca (border: selected accent / accent hover, else none / grey) and the badge hover colours; the theme's
    /// own button hover background is removed.</summary>
    private static void AddPlateToolbarStyles(Styles styles)
    {
        foreach (var state in new[] { ":pointerover", ":pressed" })
        {
            styles.Add(new Style(x => x.OfType<Button>().Class("plateTile").Class(state).Template().OfType<ContentPresenter>())
            { Setters = { new Setter(ContentPresenter.BackgroundProperty, Brushes.Transparent), new Setter(ContentPresenter.BorderBrushProperty, TileHover) } });
            styles.Add(new Style(x => x.OfType<Button>().Class("plateTile").Class("selected").Class(state).Template().OfType<ContentPresenter>())
            { Setters = { new Setter(ContentPresenter.BackgroundProperty, Brushes.Transparent), new Setter(ContentPresenter.BorderBrushProperty, AccentHover) } });
        }
        styles.Add(new Style(x => x.OfType<Border>().Class("sliceBadge")) { Setters = { new Setter(Border.BackgroundProperty, ShellStyles.Accent) } });
        styles.Add(new Style(x => x.OfType<Button>().Class("plateTile").Class(":pointerover").Descendant().OfType<Border>().Class("sliceBadge"))
        { Setters = { new Setter(Border.BackgroundProperty, AccentHover) } });
        styles.Add(new Style(x => x.OfType<Border>().Class("reviewBadge")) { Setters = { new Setter(Border.BackgroundProperty, FailedRed) } });
        styles.Add(new Style(x => x.OfType<Button>().Class("plateTile").Class(":pointerover").Descendant().OfType<Border>().Class("reviewBadge"))
        { Setters = { new Setter(Border.BackgroundProperty, FailedRedHover) } });
    }

    private void CreateAllPlatesStatsPanel()
    {
        allPlatesStatsPanel = new Border
        {
            Name = AllPlatesStatsPanelName, HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 8, 0, 0), Padding = new Thickness(0, 8, 0, 0),
            BorderBrush = ThemePalette.Brush("#DCDCDC"), BorderThickness = new Thickness(0, 1, 0, 0), IsVisible = false
        };
    }

    internal double PlateToolbarWidth => plateToolbar is { IsVisible: true } ? PlateItemSize + 2 * 4 + 2 * 8 + 5 + 4 : 0;

    internal void RefreshPlateToolbar()
    {
        if (!IsPresentationActive) { workspaceSceneDirty = true; return; }
        if (plateToolbar is null) return;
        var views = editor.PlateResults;
        var show = !closing && IsPreviewMode && views.Count > 1;
        plateToolbar.IsVisible = show;
        plateToolbarItems.Children.Clear();
        if (!show) { RefreshAllPlatesStats(views, false); return; }
        RefreshPlatePictures();
        var active = editor.ActivePlateIndex;
        var nonEmpty = views.Count(v => v.State != PlateSliceState.Empty);
        if (nonEmpty > 1) plateToolbarItems.Children.Add(AllPlatesItem(views, nonEmpty));
        else AllPlatesStatsSelected = false;
        foreach (var view in views) plateToolbarItems.Children.Add(PlateItem(view, view.Plate.Index == active && !AllPlatesStatsSelected));
        RefreshAllPlatesStats(views, nonEmpty > 1);
    }

    private Button ItemButton(string name, bool selected, Control content)
    {
        var button = new Button
        {
            Name = name, Width = PlateItemSize + 8, Height = PlateItemSize + 8, Padding = new Thickness(2), Content = content,
            Background = Brushes.Transparent, BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(5),
            BorderBrush = selected ? ShellStyles.Accent : Brushes.Transparent, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch
        };
        button.Classes.Add("plateTile");
        if (selected) button.Classes.Add("selected");
        return button;
    }

    private static Border Badge(string text, IBrush? background, IBrush foreground, string? styleClass = null)
    {
        var badge = BadgeBorder(text, foreground);
        if (styleClass is not null) badge.Classes.Add(styleClass);
        else badge.Background = background;
        return badge;
    }

    private static Border BadgeBorder(string text, IBrush foreground) => new()
    {
        CornerRadius = new CornerRadius(9), Padding = new Thickness(8, 1), Margin = new Thickness(4),
        HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
        Child = new TextBlock { Text = text, FontSize = 12, Foreground = foreground }
    };

    /// <summary>The item state as Lix computes it.</summary>
    internal enum PlateItemState { Empty, Unsliced, Slicing, Failed, Sliced }

    internal PlateItemState ItemState(PlateResultView view) =>
        view.State == PlateSliceState.Empty ? PlateItemState.Empty
        : busy && slicingPlate == view.Plate.Index ? PlateItemState.Slicing
        : view.State == PlateSliceState.Sliced ? PlateItemState.Sliced
        // A refused plate shows as failed before slicing (official GLCanvas3D.cpp 9231 is_plate_sliceable).
        : failedPlates.Contains(view.Plate.Index) || PlateBlocked(view.Plate.Index) ? PlateItemState.Failed : PlateItemState.Unsliced;

    private Button PlateItem(PlateResultView view, bool selected)
    {
        var index = view.Plate.Index;
        var state = ItemState(view);
        var grid = new Grid { Width = PlateItemSize, Height = PlateItemSize };
        grid.Children.Add(new Border { Background = PlateBackground, CornerRadius = new CornerRadius(1) });
        if (PlatePicture(view, state) is { } picture)
        {
            var image = new Image { Name = "PlatePicture", Source = picture, Stretch = Stretch.Uniform };
            RenderOptions.SetBitmapInterpolationMode(image, BitmapInterpolationMode.HighQuality);
            grid.Children.Add(image);
        }
        switch (state)
        {
            case PlateItemState.Empty: grid.Children.Add(new Border { Background = PlateDim }); break;
            case PlateItemState.Unsliced:
                grid.Children.Add(new Border { Background = PlateDim });
                grid.Children.Add(busy ? Badge(LocalText.Get("Slice"), Brushes.White, ItemText) : Badge(LocalText.Get("Slice"), null, Brushes.White, "sliceBadge"));
                break;
            case PlateItemState.Slicing:
                grid.Children.Add(new Border { Background = PlateDim, VerticalAlignment = VerticalAlignment.Top,
                    Height = PlateItemSize * (1 - Math.Clamp(slicingPercent, 0, 100) / 100) });
                grid.Children.Add(Badge(((int)slicingPercent).ToString(CultureInfo.InvariantCulture) + "%", Brushes.White, ItemText));
                break;
            case PlateItemState.Failed:
                grid.Children.Add(new Border { Background = new SolidColorBrush(Color.FromArgb(64, 64, 1, 1)) });
                grid.Children.Add(new Border { Width = 28, Height = 28, CornerRadius = new CornerRadius(14), Background = FailedRed,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 0, 12),
                    Child = new TextBlock { Text = "!", FontWeight = FontWeight.Bold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } });
                grid.Children.Add(Badge(LocalText.Get("Review"), null, Brushes.White, "reviewBadge"));
                break;
        }
        grid.Children.Add(new TextBlock { Text = (index + 1).ToString(CultureInfo.InvariantCulture), FontSize = 18, Foreground = ItemText,
            Margin = new Thickness(4, 2), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top });
        var button = ItemButton("PlateToolbarItem" + (index + 1), selected, grid);
        button.Classes.Add(state.ToString().ToLowerInvariant());
        ToolTip.SetTip(button, LocalText.Get("Plate") + " " + (index + 1) + (string.IsNullOrWhiteSpace(view.Plate.Name) ? "" : ": " + view.Plate.Name)
            + (state == PlateItemState.Sliced && SliceEngineText(view.Slice) is { } engine ? "\n" + engine : ""));
        button.Click += (_, _) => PlateToolbarOperation = OnPlateItemClicked(index, state);
        return button;
    }

    private Button AllPlatesItem(IReadOnlyList<PlateResultView> views, int nonEmpty)
    {
        var sliced = views.Count(v => v.State == PlateSliceState.Sliced);
        var failed = views.Any(v => ItemState(v) == PlateItemState.Failed);
        var all = sliced == nonEmpty;
        var label = AllPlatesText(sliced, nonEmpty, failed, busy ? slicingPlate : null, slicingPercent);
        var (top, bottom) = (label.Top, label.Bottom);
        var bar = new Grid { Height = 5, Margin = new Thickness(8, 0, 8, 8), VerticalAlignment = VerticalAlignment.Bottom };
        if (failed)
        {
            // Any failed plate fails the item.
            AllPlatesStatsSelected = false;
            bar.Children.Add(new Border { Background = FailedRed, CornerRadius = new CornerRadius(2.5) });
        }
        else if (label.Progress is not { } done) bar.IsVisible = false;
        else
        {
            bar.Children.Add(new Border { Background = ProgressGrey, CornerRadius = new CornerRadius(2.5) });
            bar.Children.Add(new Border { Background = ShellStyles.Accent, CornerRadius = new CornerRadius(2.5), HorizontalAlignment = HorizontalAlignment.Left,
                Width = (PlateItemSize - 16) * done });
        }
        var grid = new Grid { Width = PlateItemSize, Height = PlateItemSize };
        grid.Children.Add(new Border { Background = PlateBackground, CornerRadius = new CornerRadius(1) });
        grid.Children.Add(new StackPanel { VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 18), Children =
        {
            new TextBlock { Name = "AllPlatesTop", Text = top, FontSize = 15, Foreground = ItemText, HorizontalAlignment = HorizontalAlignment.Center },
            new TextBlock { Name = "AllPlatesBottom", Text = bottom, FontSize = 15, Foreground = ItemText, HorizontalAlignment = HorizontalAlignment.Center }
        } });
        grid.Children.Add(bar);
        var button = ItemButton(AllPlatesStatsItemName, AllPlatesStatsSelected, grid);
        button.Classes.Add(failed ? "failed" : all ? "sliced" : "unsliced");
        button.Click += (_, _) => { if (!failed && !busy && !closing) PlateToolbarOperation = OnAllPlatesClicked(); };
        return button;
    }

    /// <summary>The all-plates item's two lines and progress (0-1, null without a bar): a failed plate gives "Failed" and
    /// "sliced / plates"; all sliced "All Plates" / "Stats"; otherwise "Slice all", or "Slicing: N" while plate N slices, over
    /// "sliced / plates" and a bar of the sliced share plus the slicing plate's part.</summary>
    internal readonly record struct AllPlatesLabel(string Top, string Bottom, double? Progress);

    internal static AllPlatesLabel AllPlatesText(int sliced, int nonEmpty, bool failed, int? slicingPlate, double slicingPercent)
    {
        var count = sliced + " / " + nonEmpty;
        if (failed) return new(LocalText.Get("Failed"), count, 1);
        if (sliced == nonEmpty) return new(LocalText.Get("All Plates"), LocalText.Get("Stats"), null);
        var top = slicingPlate is { } plate ? LocalText.Get("Slicing") + ": " + (plate + 1) : LocalText.Get("Slice all");
        var done = (sliced + (slicingPlate is not null ? Math.Clamp(slicingPercent, 0, 100) / 100 : 0)) / Math.Max(1, nonEmpty);
        return new(top, count, Math.Clamp(done, 0, 1));
    }

    private async Task OnAllPlatesClicked()
    {
        plateClickGeneration++;
        AllPlatesStatsSelected = true;
        if (editor.PlateResults.All(v => v.State != PlateSliceState.Unsliced)) { RefreshPlateToolbar(); return; }
        // Slice all: the plates still to slice are sliced (the selection only changes the label, so restore it).
        var previous = SliceSelection;
        SelectSliceAction(SliceAction.SliceAll);
        try { await Slice(); }
        finally { if (!closing) SelectSliceAction(previous); }
    }

    private async Task OnPlateItemClicked(int index, PlateItemState state)
    {
        if (busy || closing) return;
        var click = ++plateClickGeneration;
        AllPlatesStatsSelected = false;
        if (state == PlateItemState.Failed)
        {
            SelectMode(false);
            if (index != editor.ActivePlateIndex) await SelectPlate(index);
            RefreshPlateToolbar();
            await LookAtPickedPlate(index);
            return;
        }
        if (index != editor.ActivePlateIndex) await SelectPlate(index);
        else RefreshPlateToolbar();
        await LookAtPickedPlate(index);   // lets the plate change's own refresh run first
        // A plate without a result is sliced at once, the active one too.
        if (state != PlateItemState.Unsliced) return;
        if (click != plateClickGeneration || busy || closing || !IsPreviewMode || editor.ActivePlateIndex != index) return;
        if (editor.PlateResults.FirstOrDefault(v => v.Plate.Index == index)?.State != PlateSliceState.Unsliced) return;
        var previous = SliceSelection;
        SelectSliceAction(SliceAction.SlicePlate);
        try { await Slice(); }
        finally { if (!closing) SelectSliceAction(previous); }
    }

    /// <summary>The picture under a plate item: none for an empty plate; the old preview capture for a sliced plate when
    /// <see cref="UsePreviewCapturePictures"/>; else the plate's model picture of its current content, none while that renders
    /// (an older picture could belong to another plate after a plate was deleted and the numbers moved).</summary>
    private Bitmap? PlatePicture(PlateResultView view, PlateItemState state)
    {
        if (state == PlateItemState.Empty) return null;
        if (UsePreviewCapturePictures && state == PlateItemState.Sliced && plateThumbnails.TryGetValue(view.Plate.Index, out var capture)
            && capture.Job == view.Slice?.Preview.JobId)
            return capture.Image;
        return platePictureKeys.TryGetValue(view.Plate.Index, out var key) ? plateToolbarPictures?.GetCurrent(view.Plate.Index, key) : null;
    }

    /// <summary>Brings the plate pictures to the scene: only plates whose content changed are drawn again, off the UI thread, one at
    /// a time; a finished picture refreshes the toolbar.</summary>
    private void RefreshPlatePictures()
    {
        if (closing) return;
        plateToolbarPictures ??= new PlateThumbnailCache<Bitmap>(RenderPlatePicture,
            _ => Dispatcher.UIThread.Post(() => { if (!closing && plateToolbar is { IsVisible: true }) RefreshPlateToolbar(); }));
        var sources = PlateThumbnailSource.From(editor.Document.Snapshot());
        platePictureKeys = sources.ToDictionary(x => x.Plate, x => x.Key);
        PlatePicturesRefresh = plateToolbarPictures.Refresh(sources);
    }

    private static Bitmap RenderPlatePicture(PlateThumbnailSource source, CancellationToken ct)
    {
        var png = PlateThumbnail.RenderPng(source.Meshes, PlatePictureSize, PlateThumbnail.OrcaIsoEye, PlatePictureFill, ct, orcaLighting: true);
        ct.ThrowIfCancellationRequested();
        using var stream = new MemoryStream(png);
        return new Bitmap(stream);
    }

    /// <summary>The active plate changed: Prepare redraws; the preview shows the plate's kept result at once (no slicing),
    /// or nothing when it has none, and the TCO card follows the plate.</summary>
    private void OnActivePlateChanged()
    {
        // Slice all takes the view along to every plate after the first (Plater::priv::on_process_completed).
        var follow = sliceRunning && editor.ActivePlateIndex > 0;
        if (!IsPresentationActive) { workspaceSceneDirty = true; workspacePlateViewPending |= follow; return; }
        NoteBedTypePlateSwitched();
        NoteSliceCheckPlateSwitched();
        RefreshScene();
        if (follow) viewport.LookAtPlate();
        QueueTcoContextRefresh();
        if (IsPreviewMode && !busy)
        {
            if (editor.CurrentPreview is not null) _ = ShowActivePlatePreviewAsync();
            else { previewOverlay?.SetCurrentValue(IsVisibleProperty, false); SelectMode(true); }
        }
        RefreshPlateToolbar();
    }

    private async Task ShowActivePlatePreviewAsync()
    {
        var shown = await LoadCurrentPreviewAsync();
        if (closing) return;
        SelectMode(true);
        if (shown.IsSuccess) PublishSliceNotifications();
    }

    private void NotePlateSliceFinished(ErrorCode code)
    {
        if (slicingPlate is { } plate && code is not ErrorCode.Success and not ErrorCode.Cancelled) failedPlates.Add(plate);
        slicingPlate = null; slicingPercent = 0;
        foreach (var view in editor.PlateResults) if (view.State == PlateSliceState.Sliced) failedPlates.Remove(view.Plate.Index);
        RefreshPlateToolbar();
    }

    private void OnSliceAllProgressed(SliceAllProgress progress) => Dispatcher.UIThread.Post(() =>
    {
        if (closing) return;
        if (slicingPlate is { } previous && previous != progress.PlateIndex) failedPlates.Remove(previous);
        slicingPlate = progress.PlateIndex; slicingPercent = 0;
        NoteSliceAllPlateBegan(progress);
        RefreshPlateToolbar();
    });

    private void NotePlateSlicePercent(double percent)
    {
        slicingPlate ??= editor.ActivePlateIndex;
        if ((int)percent == (int)slicingPercent) return;
        slicingPercent = percent;
        if (plateToolbar is { IsVisible: true }) RefreshPlateToolbar();
    }

    /// <summary>Which engine produced a slice: "Slicing engine: SliceCore 0.5.0 (1a2b3c4)", or "Slicing engine: libslic3r" when none
    /// is named. Shown only while a SliceCore front Worker is configured (VELA_SLICECORE_WORKER).</summary>
    internal static string? SliceEngineText(SliceSnapshot? slice)
    {
        if (slice is null || string.IsNullOrEmpty(Environment.GetEnvironmentVariable(Vela.Application.Tco.SliceCoreUpload.ExecutableEnvironmentVariable)))
            return null;
        var engine = slice.Preview.Producer is { } producer ? producer.Engine + " " + producer.Version + " (" + producer.Commit[..7] + ")" : "libslic3r";
        return LocalText.Get("Slicing engine") + ": " + engine;
    }

    /// <summary>The statistics card: visible in the preview while the all-plates item is selected and every non-empty plate is sliced.</summary>
    private void RefreshAllPlatesStats(IReadOnlyList<PlateResultView> views, bool offered)
    {
        if (allPlatesStatsPanel is null) return;
        var nonEmpty = views.Count(v => v.State != PlateSliceState.Empty);
        var ready = offered && AllPlatesStatsSelected && IsPreviewMode && !busy && nonEmpty > 1 && views.Count(v => v.State == PlateSliceState.Sliced) == nonEmpty;
        var active = views.FirstOrDefault(v => v.Plate.Index == editor.ActivePlateIndex);
        previewOverlay?.SetCurrentPlateStatistics(IsPreviewMode && active?.Slice is not null
            ? AllPlatesStatistics.From([active]) : null);
        previewOverlay?.SetSliceEngine(IsPreviewMode ? SliceEngineText(active?.Slice) : null);
        allPlatesStatsPanel.IsVisible = ready;
        if (!ready) { previewOverlay?.SetAllPlatesStatistics(null); allPlatesStatsPanel.Child = null; return; }
        var stats = AllPlatesStatistics.From(views);
        var table = PreviewLegendStyle.FilamentTable(stats);
        var body = new StackPanel { Spacing = 4, Children =
        {
            PreviewLegendStyle.Text(LocalText.Get("All Plates") + " · " + LocalText.Get("Stats"), true),
            table,
            PreviewLegendStyle.Heading("Total estimation"),
            new TextBlock { Name = "AllPlatesTotalTime", Text = LocalText.Get("Total time") + ": " + Vela.Application.Upload.PrintFileName.ShortTime(stats.TotalSeconds),
                FontSize = PreviewLegendStyle.FontSize, Foreground = PreviewLegendStyle.TextBrush },
            new TextBlock { Name = "AllPlatesTotalCost", Text = LocalText.Get("Total cost") + ": " + stats.TotalCost.ToString("0.00", CultureInfo.InvariantCulture),
                FontSize = PreviewLegendStyle.FontSize, Foreground = PreviewLegendStyle.TextBrush }
        } };
        allPlatesStatsPanel.Child = body;
        previewOverlay?.SetAllPlatesStatistics(allPlatesStatsPanel);
    }

    private async Task CapturePlateThumbnailAsync(int plate, Guid job)
    {
        if (!UsePreviewCapturePictures || !IsPresentationActive || !editor.IsMultiPlate || (plateThumbnails.TryGetValue(plate, out var known) && known.Job == job)) return;
        var path = Vela.Contracts.AppTemp.NewFilePath("vela-plate-thumb-", ".png");
        try
        {
            var capture = viewport.CaptureNextFrameAsync(path);
            if (await Task.WhenAny(capture, Task.Delay(TimeSpan.FromSeconds(2))) != capture || !await capture || !File.Exists(path) || !IsPresentationActive) return;
            await using var stream = File.OpenRead(path);
            plateThumbnails[plate] = (job, Bitmap.DecodeToWidth(stream, (int)PlateItemSize * 2));
            RefreshPlateToolbar();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
        { Vela.Application.Diagnostics.AppLog.Warning("plates", "plate picture: " + ex.Message); }
        finally { try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }
}
