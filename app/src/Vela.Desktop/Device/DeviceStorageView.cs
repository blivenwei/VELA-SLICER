using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Vela.Application.Device;
using Vela.Application.Tco.Safety;
using Vela.Application.Upload;
using SkiaSharp;
using static Vela.Desktop.Device.DeviceVisuals;

namespace Vela.Desktop.Device;

/// <summary>Visible-page-only gallery. At most 48 decoded thumbnails and two network reads coexist. "Select" picks files for
/// download or deletion.</summary>
internal sealed class DeviceStorageView : UserControl
{
    private readonly StackPanel content = new() { Spacing = 12 };
    private readonly TextBlock summary = new() { Foreground = Muted, TextWrapping = TextWrapping.Wrap };
    private readonly Button videos = new() { Content = LocalText.Get("Timelapse") };
    private readonly Button models = new() { Content = LocalText.Get("Models") };
    private readonly Button gallery = new() { Content = LocalText.Get("Gallery view") };
    private readonly Button list = new() { Content = LocalText.Get("List view") };
    private readonly Button refresh = new() { Content = LocalText.Get("Refresh") };
    private readonly Button previous = new() { Content = LocalText.Get("Previous") };
    private readonly Button next = new() { Content = LocalText.Get("Next") };
    private readonly Button select = new() { Content = LocalText.Get("Select") };
    private readonly Button selectAll = new() { Content = LocalText.Get("Select All"), IsVisible = false };
    private readonly Button download = new() { Content = LocalText.Get("Download"), IsVisible = false };
    private readonly Button delete = new() { Content = LocalText.Get("Delete"), IsVisible = false };
    private readonly Button stop = new() { Content = LocalText.Get("Stop"), IsVisible = false };
    private readonly TextBlock selectedCount = new() { Foreground = Muted, VerticalAlignment = VerticalAlignment.Center, IsVisible = false };
    private readonly HashSet<string> chosen = new(StringComparer.Ordinal);
    private bool selecting;
    private string? notice;
    private CancellationTokenSource? operation;

    internal Func<string, string, Task<bool>>? Confirm { get; set; }
    private readonly List<Bitmap> bitmaps = [];
    private readonly Dictionary<string, byte[]> imageCache = new(StringComparer.Ordinal);
    private long cachedBytes;
    private string? emptyMessage;
    private CancellationTokenSource? load;
    private PrinterAddress? address;
    private bool active, timelapse = true, listMode, loaded;
    private string root = "timelapse";
    private int page;
    private const int PageSize = 48;
    private IReadOnlyList<GcodeFileEntry> allFiles = [], files = [];

    public DeviceStorageView()
    {
        foreach (var b in new[] { refresh, select, selectAll, stop }) Plain(b);
        Plain(download); download.Classes.Add("process-segment"); download.Background = Accent; download.Foreground = Brushes.White;
        Plain(delete); delete.Classes.Add("process-segment"); delete.Background = ShellStyles.Surface; delete.Foreground = RedText;
        delete.BorderBrush = RedText; delete.BorderThickness = new Thickness(1);
        var kind = Segmented(videos, models);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center,
            Children = { selectedCount, selectAll, download, delete, select, stop } };
        var view = Segmented(gallery, list);
        var toolbar = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto,Auto,Auto,Auto"), ColumnSpacing = 12,
            Children = { kind, actions, Divider(), refresh, Divider(), view } };
        for (var c = 1; c < toolbar.Children.Count; c++) Grid.SetColumn(toolbar.Children[c], c + 1);
        var paging = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { previous, next } };
        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto"), RowSpacing = 12, Margin = new Thickness(16), Children = { toolbar, summary } };
        Grid.SetRow(summary, 1);
        var scroll = new ScrollViewer { Content = content, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        Grid.SetRow(scroll, 2); Grid.SetRow(paging, 3); layout.Children.Add(scroll); layout.Children.Add(paging);
        Content = layout;
        videos.Click += (_, _) => SelectKind(true);
        models.Click += (_, _) => SelectKind(false);
        gallery.Click += (_, _) => SetList(false);
        list.Click += (_, _) => SetList(true);
        refresh.Click += (_, _) => { ResetSelection(); loaded = false; page = 0; StartLoad(); };
        select.Click += (_, _) => { notice = null; SetSelecting(!selecting); };
        selectAll.Click += (_, _) =>
        {
            if (files.Count > 0 && files.All(f => chosen.Contains(f.Path))) chosen.Clear();
            else foreach (var f in files) chosen.Add(f.Path);
            Render();
        };
        download.Click += async (_, _) => await DownloadChosenAsync();
        delete.Click += async (_, _) => await DeleteChosenAsync();
        stop.Click += (_, _) => operation?.Cancel();
        previous.Click += (_, _) => { page--; Render(); };
        next.Click += (_, _) => { page++; Render(); };
        DetachedFromVisualTree += (_, _) => { active = false; Cancel(); ClearImages(); operation?.Cancel(); };
        UpdateButtons();
    }

    public void Present(PrinterAddress? printer, bool visible)
    {
        if (address != printer) { operation?.Cancel(); ResetSelection(); Cancel(); ClearImages(); imageCache.Clear(); cachedBytes = 0; emptyMessage = null; address = printer; loaded = false; page = 0; files = allFiles = []; content.Children.Clear(); }
        bool becameActive = !active && visible;
        active = visible;
        if (!visible) { Cancel(); return; }
        if (!loaded && load is null) StartLoad();
        else if (becameActive) Render();
    }

    private void SelectKind(bool video)
    {
        if (timelapse == video) return;
        ResetSelection();
        timelapse = video; loaded = false; emptyMessage = null; page = 0; files = allFiles = [];
        UpdateButtons(); StartLoad();
    }
    private void SetList(bool value) { if (listMode == value) return; listMode = value; UpdateButtons(); if (loaded) Render(); }
    private void UpdateButtons()
    {
        Mark(videos, timelapse); Mark(models, !timelapse);
        Mark(gallery, !listMode); Mark(list, listMode);
        UpdateEditButtons();
    }

    private static readonly IBrush SegmentTrack = ThemePalette.Brush("#E2E5E5");

    private static Border Segmented(params Button[] options)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        foreach (var option in options)
        {
            option.Classes.Add("process-segment");
            option.CornerRadius = new CornerRadius(6); option.Padding = new Thickness(14, 5); option.MinHeight = 0; option.BorderThickness = new Thickness(0);
            row.Children.Add(option);
        }
        return new Border { Background = SegmentTrack, CornerRadius = new CornerRadius(8), Padding = new Thickness(3), VerticalAlignment = VerticalAlignment.Center, Child = row };
    }

    private static void Mark(Button option, bool on)
    {
        option.Background = on ? Accent : Brushes.Transparent;
        option.Foreground = on ? Brushes.White : Ink;
        option.FontWeight = on ? FontWeight.SemiBold : FontWeight.Normal;
    }

    private static void Plain(Button button)
    {
        button.CornerRadius = new CornerRadius(6); button.Padding = new Thickness(12, 5); button.MinHeight = 0;
        button.VerticalAlignment = VerticalAlignment.Center;
    }

    private static Border Divider() => new() { Width = 1, Height = 20, Background = CardBorder, VerticalAlignment = VerticalAlignment.Center };

    private void ResetSelection() { selecting = false; chosen.Clear(); notice = null; UpdateEditButtons(); }

    private void SetSelecting(bool value)
    {
        selecting = value; chosen.Clear();
        UpdateEditButtons();
        if (loaded) Render();
    }

    private void UpdateEditButtons()
    {
        var idle = operation is null;
        select.Content = LocalText.Get(selecting ? "Cancel" : "Select");
        select.IsEnabled = idle && (selecting || files.Count > 0);
        select.IsVisible = idle;
        selectAll.IsVisible = download.IsVisible = delete.IsVisible = selectedCount.IsVisible = selecting;
        selectedCount.Text = string.Format(CultureInfo.CurrentCulture, LocalText.Get("{0} selected"), chosen.Count);
        selectAll.Content = LocalText.Get(files.Count > 0 && files.All(f => chosen.Contains(f.Path)) ? "Select None" : "Select All");
        selectAll.IsEnabled = idle && files.Count > 0;
        download.IsEnabled = delete.IsEnabled = idle && chosen.Count > 0;
        stop.IsVisible = !idle;
        videos.IsEnabled = models.IsEnabled = refresh.IsEnabled = idle;
    }

    private string SummaryText() => notice ?? emptyMessage ?? (files.Count == 0 ? LocalText.Get(timelapse ? "No timelapse recordings found." : "No printable model files found.")
        : string.Format(CultureInfo.CurrentCulture, LocalText.Get("{0} files · page {1} of {2}"), files.Count, page + 1, (files.Count + PageSize - 1) / PageSize));

    private static readonly IBrush ChosenCard = ThemePalette.Brush("#FFF1E8");

    private sealed class SelectMark : Border
    {
        private readonly Avalonia.Controls.Shapes.Path tick = new()
        {
            Data = Geometry.Parse("M 4,10.5 L 8.5,15 L 16,6"), Stroke = Brushes.White, StrokeThickness = 3.2,
            StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round,
        };

        public SelectMark(bool chosen)
        {
            Width = Height = 24; CornerRadius = new CornerRadius(5); BorderThickness = new Thickness(2); BorderBrush = Accent;
            IsHitTestVisible = false; Child = tick; IsChecked = chosen;
        }

        public bool IsChecked { set { Background = value ? Accent : ShellStyles.Surface; tick.IsVisible = value; } }
    }

    private void Paint(Border card, bool on)
    {
        card.Background = on ? ChosenCard : CardBackground;
        card.BorderBrush = on ? Accent : CardBorder;
        card.BorderThickness = new Thickness(1);
    }

    private void Toggle(string path, SelectMark box, Border card)
    {
        if (!chosen.Remove(path)) chosen.Add(path);
        box.IsChecked = chosen.Contains(path);
        Paint(card, chosen.Contains(path));
        summary.Text = SummaryText();
        UpdateEditButtons();
    }

    private Border Selectable(Border card, GcodeFileEntry file, Panel host, int column = -1)
    {
        if (!selecting) return card;
        var box = new SelectMark(chosen.Contains(file.Path)) { VerticalAlignment = VerticalAlignment.Center };
        if (column >= 0) { Grid.SetColumn(box, column); host.Children.Add(box); }
        else { box.HorizontalAlignment = HorizontalAlignment.Left; box.VerticalAlignment = VerticalAlignment.Top; box.Margin = new Thickness(8); host.Children.Add(box); }
        Paint(card, chosen.Contains(file.Path));
        card.Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand);
        card.Tapped += (_, _) => Toggle(file.Path, box, card);
        return card;
    }

    private async Task DownloadChosenAsync()
    {
        if (address is not { } printer || chosen.Count == 0 || operation is not null || TopLevel.GetTopLevel(this) is not { } top) return;
        var start = MainWindow.HomeDownloadFolder();
        IStorageFolder? startFolder = null;
        try { Directory.CreateDirectory(start); startFolder = await top.StorageProvider.TryGetFolderFromPathAsync(start); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        var picked = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        { Title = LocalText.Get("Choose a download folder"), AllowMultiple = false, SuggestedStartLocation = startFolder });
        if (picked.Count == 0 || picked[0].TryGetLocalPath() is not { } folder) return;
        var items = files.Where(f => chosen.Contains(f.Path)).ToList();
        var storageRoot = root;
        var cts = operation = new CancellationTokenSource();
        SetSelecting(false);
        int done = 0, failed = 0;
        string? lastError = null;
        try
        {
            using var editor = MainWindow.PrinterAgents.For(printer).CreateStorageEditor(printer);
            for (var i = 0; i < items.Count; i++)
            {
                var file = items[i];
                var number = i + 1;
                var name = Path.GetFileName(file.Path);
                var progress = new Progress<long>(bytes => summary.Text = string.Format(CultureInfo.CurrentCulture, LocalText.Get("Downloading {0} of {1}: {2} ({3}%)"),
                    number, items.Count, name, file.Size > 0 ? Math.Min(100, bytes * 100 / file.Size) : 0));
                summary.Text = string.Format(CultureInfo.CurrentCulture, LocalText.Get("Downloading {0} of {1}: {2} ({3}%)"), number, items.Count, name, 0);
                try { await editor.DownloadAsync(storageRoot, file.Path, DeviceStorageEditor.FreePath(folder, file.Path), progress, cts.Token); done++; }
                catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or UnauthorizedAccessException or ArgumentException)
                { failed++; lastError = ex.Message; }
            }
            notice = failed == 0
                ? string.Format(CultureInfo.CurrentCulture, LocalText.Get("Downloaded {0} files to {1}."), done, folder)
                : string.Format(CultureInfo.CurrentCulture, LocalText.Get("Downloaded {0} files to {1}; {2} failed ({3})."), done, folder, failed, lastError);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        { notice = string.Format(CultureInfo.CurrentCulture, LocalText.Get("Download stopped after {0} files."), done); }
        finally { if (operation == cts) operation = null; cts.Dispose(); UpdateEditButtons(); }
        summary.Text = SummaryText();
    }

    private async Task DeleteChosenAsync()
    {
        if (address is not { } printer || chosen.Count == 0 || operation is not null || Confirm is not { } confirm) return;
        var items = files.Where(f => chosen.Contains(f.Path)).Select(f => f.Path).ToList();
        // Deleting cannot be undone.
        var message = items.Count == 1
            ? string.Format(CultureInfo.CurrentCulture, LocalText.Get("Do you want to delete the file '{0}' from printer?"), Path.GetFileName(items[0]))
            : string.Format(CultureInfo.CurrentCulture, LocalText.Get("You are going to delete {0} files from printer. Are you sure to continue?"), items.Count);
        if (!await confirm(LocalText.Get(items.Count == 1 ? "Delete file" : "Delete files"), message) || address != printer || operation is not null) return;
        var storageRoot = root;
        var video = timelapse;
        var cts = operation = new CancellationTokenSource();
        SetSelecting(false);
        summary.Text = LocalText.Get("Deleting files…");
        try
        {
            StorageDeleteResult result;
            using (var editor = MainWindow.PrinterAgents.For(printer).CreateStorageEditor(printer)) result = await editor.DeleteAsync(storageRoot, items, cts.Token);
            // Count what is really gone: the list after the deletion is the truth (the U1 call reports no per-file outcome).
            using var reader = MainWindow.PrinterAgents.For(printer).CreateStorageReader(printer);
            var listing = await reader.ListAsync(video, cts.Token);
            if (listing is not null && address == printer && timelapse == video) ApplyListing(listing, video);
            var remaining = listing?.Files.Select(f => f.Path).ToHashSet(StringComparer.Ordinal) ?? [];
            var gone = items.Count(p => !remaining.Contains(p));
            notice = string.Format(CultureInfo.CurrentCulture, LocalText.Get("Deleted {0} of {1} files."), gone, items.Count)
                + (result.InUse > 0 ? " " + string.Format(CultureInfo.CurrentCulture, LocalText.Get("{0} in use by the current print were kept."), result.InUse) : "")
                + (result.Skipped > 0 ? " " + string.Format(CultureInfo.CurrentCulture, LocalText.Get("{0} recordings without a date in the name were skipped."), result.Skipped) : "");
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { notice = LocalText.Get("Deletion stopped; refresh to see what is left."); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or System.Net.WebSockets.WebSocketException or JsonException or ArgumentException or InvalidOperationException)
        { notice = LocalText.Get("Deleting failed:") + " " + ex.Message; }
        finally { if (operation == cts) operation = null; cts.Dispose(); UpdateEditButtons(); }
        if (loaded) Render(); else summary.Text = SummaryText();
    }

    private void ApplyListing(StorageListing listing, bool video)
    {
        emptyMessage = null; allFiles = listing.Files; root = listing.Root;
        files = allFiles.Where(f => IsMedia(f.Path, video) && MoonrakerReadOnlyPolicy.DecodeFileName(MoonrakerReadOnlyPolicy.EncodeFileName(f.Path)) is not null).ToArray();
        chosen.IntersectWith(files.Select(f => f.Path));
        page = Math.Min(page, Math.Max(0, (files.Count - 1) / PageSize));
        loaded = true;
    }
    private void Cancel() { load?.Cancel(); load?.Dispose(); load = null; }
    private void ClearImages() { foreach (var image in bitmaps) image.Dispose(); bitmaps.Clear(); }
    private void StartLoad()
    {
        Cancel(); ClearImages(); content.Children.Clear();
        if (!active || address is null) return;
        var cancellation = load = new CancellationTokenSource();
        _ = LoadAsync(address, timelapse, cancellation.Token);
    }
    private async Task LoadAsync(PrinterAddress printer, bool video, CancellationToken ct)
    {
        summary.Text = LocalText.Get("Loading storage files…"); previous.IsEnabled = next.IsEnabled = false;
        try
        {
            using var reader = MainWindow.PrinterAgents.For(printer).CreateStorageReader(printer);
            var result = await reader.ListAsync(video, ct);
            ct.ThrowIfCancellationRequested();
            if (result is null)
            {
                emptyMessage = LocalText.Get("This printer does not expose timelapse storage.");
                summary.Text = emptyMessage;
                loaded = true; return;
            }
            ApplyListing(result, video); Render();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or JsonException or InvalidOperationException)
        { if (!ct.IsCancellationRequested) { emptyMessage = LocalText.Get("Unable to read storage. Check the connection and refresh."); summary.Text = emptyMessage; loaded = true; } }
    }
    private static bool IsMedia(string path, bool video) => !path.Split('/').Any(s => s.StartsWith('.')) &&
        (video ? Path.GetExtension(path).ToLowerInvariant() is ".mp4" or ".mkv" or ".avi" or ".webm" or ".mov"
               : Path.GetExtension(path).ToLowerInvariant() is ".gcode" or ".gco" or ".g" or ".bgcode");

    private void Render()
    {
        Cancel(); ClearImages(); content.Children.Clear();
        summary.Text = SummaryText();
        UpdateEditButtons();
        previous.IsEnabled = page > 0; next.IsEnabled = (page + 1) * PageSize < files.Count;
        var items = files.Skip(page * PageSize).Take(PageSize).ToArray();
        if (listMode)
        {
            foreach (var file in items)
            {
                var label = FileLabel(file.Path);
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,110,160"), ColumnSpacing = 12, Margin = new Thickness(8), Children = { label } };
                var size = new TextBlock { Text = Bytes(file.Size), Foreground = Muted };
                var date = new TextBlock { Text = Modified(file), Foreground = Muted };
                Grid.SetColumn(label, 1); Grid.SetColumn(size, 2); Grid.SetColumn(date, 3); row.Children.Add(size); row.Children.Add(date);
                var line = new Border { Background = CardBackground, CornerRadius = new CornerRadius(6), Child = row };
                content.Children.Add(Selectable(line, file, row, column: 0));
            }
            return;
        }
        var tiles = new WrapPanel { Orientation = Orientation.Horizontal };
        content.Children.Add(tiles);
        var targets = new List<(GcodeFileEntry File, Image Image)>();
        foreach (var file in items)
        {
            var image = new Image { Width = 240, Height = 144, Stretch = Stretch.Uniform };
            var placeholder = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Children = { ShellStyles.Icon(timelapse ? "param_gcode" : "toolbar_open", 36), new TextBlock { Text = LocalText.Get("Preview unavailable"), Foreground = Muted, HorizontalAlignment = HorizontalAlignment.Center } } };
            var preview = new Panel { Height = 144, Background = Track, Children = { placeholder, image } };
            var card = new StackPanel { Spacing = 8, Children = { preview, FileLabel(file.Path), new TextBlock { Text = Bytes(file.Size) + " · " + Modified(file), Foreground = Muted, FontSize = 12 } } };
            var tile = new Border { Width = 264, Margin = new Thickness(0, 0, 12, 12), Padding = new Thickness(10), Background = CardBackground, BorderBrush = CardBorder, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Child = card };
            tiles.Children.Add(Selectable(tile, file, preview));
            targets.Add((file, image));
        }
        if (!active || address is null || targets.Count == 0) return;
        var cancellation = load = new CancellationTokenSource();
        _ = LoadImagesAsync(address, root, allFiles, targets, cancellation.Token);
    }
    private static TextBlock FileLabel(string path)
    {
        var label = new TextBlock { Text = path, Foreground = Ink, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        ToolTip.SetTip(label, path); return label;
    }
    private static string Modified(GcodeFileEntry file) => file.Modified?.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture) ?? "—";
    private async Task LoadImagesAsync(PrinterAddress printer, string storageRoot, IReadOnlyList<GcodeFileEntry> source, IReadOnlyList<(GcodeFileEntry File, Image Image)> targets, CancellationToken ct)
    {
        using var reader = MainWindow.PrinterAgents.For(printer).CreateStorageReader(printer);
        using var concurrency = new SemaphoreSlim(2);
        await Task.WhenAll(targets.Select(async target =>
        {
            try
            {
                await concurrency.WaitAsync(ct);
                try
                {
                    var key = storageRoot + "/" + target.File.Path + "|" + target.File.Size + "|" + target.File.Modified?.ToUnixTimeMilliseconds();
                    bool cached = imageCache.TryGetValue(key, out var bytes);
                    if (!cached) bytes = await reader.ThumbnailAsync(target.File, storageRoot, source, ct);
                    ct.ThrowIfCancellationRequested();
                    if (bytes is null) return;
                    Bitmap? bitmap = null;
                    try
                    {
                        bitmap = DecodeThumbnail(bytes);
                        if (bitmap is null) return;
                        ct.ThrowIfCancellationRequested();
                        if (!cached)
                        {
                            while (imageCache.Count > 0 && (imageCache.Count >= 48 || cachedBytes + bytes.Length > 16 * 1024 * 1024))
                            { var first = imageCache.First(); cachedBytes -= first.Value.Length; imageCache.Remove(first.Key); }
                            imageCache[key] = bytes; cachedBytes += bytes.Length;
                        }
                        target.Image.Source = bitmap;
                        bitmaps.Add(bitmap);
                        bitmap = null;
                        if (target.Image.Parent is Panel panel && panel.Children.Count > 0) panel.Children[0].IsVisible = false;
                    }
                    finally { bitmap?.Dispose(); }
                }
                finally { concurrency.Release(); }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or JsonException or InvalidOperationException or ArgumentException or NotSupportedException) { }
        }));
    }

    private static Bitmap? DecodeThumbnail(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        int width, height;
        // Inspect the encoded header before asking Avalonia to allocate decoded pixels. The managed
        // stream remains open when the codec is disposed so the decoder can start from byte zero.
        using (var managed = new SKManagedStream(stream, disposeManagedStream: false))
        using (var codec = SKCodec.Create(managed))
        {
            if (codec is null) return null;
            width = codec.Info.Width; height = codec.Info.Height;
            if (width <= 0 || height <= 0 || width > 16384 || height > 16384 || (long)width * height > 16 * 1024 * 1024
                || (long)Math.Max(width, height) > (long)Math.Min(width, height) * 100) return null;
        }
        stream.Position = 0;
        var bitmap = (long)width * 288 >= (long)height * 480
            ? Bitmap.DecodeToWidth(stream, Math.Min(width, 480))
            : Bitmap.DecodeToHeight(stream, Math.Min(height, 288));
        var size = bitmap.PixelSize;
        if (size.Width > 0 && size.Height > 0 && size.Width <= 480 && size.Height <= 288 && (long)size.Width * size.Height <= 480 * 288) return bitmap;
        bitmap.Dispose();
        return null;
    }
}
