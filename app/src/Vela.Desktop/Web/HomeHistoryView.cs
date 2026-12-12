using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Vela.Application.PrintHistory;
using Vela.Application.Upload;
using Vela.Desktop.PluginUi.Controls;

namespace Vela.Desktop.Web;

/// <summary>
/// "Print history" on Home (D-HOME-004 2.3): the prints started from this app, newest first, as cards after Bambu Studio 2.9.2.62
/// (Gcode tag, picture, name, time taken, printer, plate and start, outcome); a card opens its details (picture with the outcome bar,
/// model, project, plate, printer, plate type, start – end, filaments, "Open model"). Prints not yet settled are checked against their
/// printer's job history (read-only) when the page shows and on Refresh; the line under the title says when that could not be done.
/// </summary>
internal sealed class HomeHistoryView : Grid
{
    internal const double CardWidth = HomeFavouritesView.CardWidth;
    private readonly IHomeLocalServices services;
    private readonly PrintHistoryStore store;
    private readonly Func<DateTimeOffset> clock;
    private readonly Func<PrinterAddress, CancellationToken, Task<System.Text.Json.JsonElement>> readHistory;
    private readonly TextBlock note = new() { Name = "HomeHistoryNote", Foreground = ShellStyles.MutedInk, FontSize = 12, Margin = new Thickness(16, 0, 16, 4), TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly TextBlock empty = new()
    {
        Name = "HomeHistoryEmpty", Foreground = ShellStyles.MutedInk, TextWrapping = TextWrapping.Wrap, MaxWidth = 520, Margin = new Thickness(16, 24),
        HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center,
        Text = LocalText.Get("Prints started from this software are recorded here."),
    };
    private readonly Button refresh;
    private readonly VirtualWrapPanel panel;
    private readonly ScrollViewer scroller;
    private readonly Grid list = new() { RowDefinitions = new RowDefinitions("52,Auto,*") };
    private readonly ContentControl detail = new() { Name = "HomeHistoryDetail", IsVisible = false };
    private IReadOnlyList<PrintHistoryEntry> shown = [];
    private CancellationTokenSource checks = new();
    private bool visible;
    private string? detailId;

    internal HomeHistoryView(IHomeLocalServices services, Func<DateTimeOffset>? clock = null,
        Func<PrinterAddress, CancellationToken, Task<System.Text.Json.JsonElement>>? readHistory = null)
    {
        this.services = services;
        store = services.PrintHistory;
        this.clock = clock ?? (() => DateTimeOffset.Now);
        this.readHistory = readHistory ?? PrinterJobHistory.ReadAsync;
        Name = "HomeHistoryView";
        Background = ShellStyles.Surface;
        Avalonia.Controls.Documents.TextElement.SetFontSize(this, ShellStyles.PluginFontSize);
        refresh = new Button
        {
            Name = "HomeHistoryRefresh", Content = ShellStyles.Icon("home_refresh", 16), Padding = new Thickness(6), Background = Brushes.Transparent,
            BorderThickness = new Thickness(0), Cursor = new Cursor(StandardCursorType.Hand), VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(refresh, LocalText.Get("Refresh"));
        Avalonia.Automation.AutomationProperties.SetName(refresh, LocalText.Get("Refresh"));
        refresh.Click += (_, _) => _ = CheckAsync();
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(16, 8), Children =
        {
            new TextBlock { Text = LocalText.Get("Print history"), FontWeight = FontWeight.SemiBold, FontSize = 16, Foreground = ShellStyles.Ink, VerticalAlignment = VerticalAlignment.Center },
            refresh,
        } };
        list.Children.Add(header);
        SetRow(note, 1);
        list.Children.Add(note);
        panel = new VirtualWrapPanel(Card) { Margin = new Thickness(16, 8) };
        scroller = new ScrollViewer { Name = "HomeHistoryScroll", Content = new StackPanel { Children = { panel, empty } },
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        SetRow(scroller, 2);
        list.Children.Add(scroller);
        Children.Add(list);
        Children.Add(detail);
        store.Changed += OnStoreChanged;
        DetachedFromVisualTree += (_, _) => { store.Changed -= OnStoreChanged; checks.Cancel(); };
        AttachedToVisualTree += (_, _) => { store.Changed -= OnStoreChanged; store.Changed += OnStoreChanged; if (visible) Refresh(); };
    }

    internal IReadOnlyList<PrintHistoryEntry> Shown => shown;
    internal VirtualWrapPanel Panel => panel;
    internal TextBlock Note => note;
    internal string? DetailId => detailId;
    internal Control DetailView => detail;
    /// <summary>The check started by the last <see cref="SetShown"/> or Refresh (tests).</summary>
    internal Task Checking { get; private set; } = Task.CompletedTask;

    internal void SetShown(bool value)
    {
        if (visible == value) return;
        visible = value;
        if (value) { Refresh(); Checking = CheckAsync(); }
        else checks.Cancel();
    }

    private void OnStoreChanged() => Dispatcher.UIThread.Post(() => { if (visible) Refresh(); });

    internal void Refresh()
    {
        shown = store.Items;
        empty.IsVisible = shown.Count == 0;
        var offset = scroller.Offset;
        panel.Reset(shown.Count);
        scroller.Offset = offset;
        if (detailId is not null)
        {
            if (store.Find(detailId) is { } entry) ShowDetail(entry);
            else CloseDetail();
        }
    }

    /// <summary>Settles the open prints from their printers' job history (read-only), one printer after the other; the note says what
    /// could not be checked.</summary>
    internal Task CheckAsync()
    {
        checks.Cancel();
        var cts = checks = new CancellationTokenSource();
        return Checking = RunCheckAsync(cts.Token);
    }

    private async Task RunCheckAsync(CancellationToken ct)
    {
        var printers = store.UnsettledPrinters;
        if (printers.Count == 0) { note.IsVisible = false; return; }
        var configured = services.ConfiguredPrinter();
        note.Text = LocalText.Get("Checking the status of unfinished prints with the printer…");
        note.IsVisible = true;
        refresh.IsEnabled = false;
        var failed = false;
        try
        {
            foreach (var key in printers)
            {
                var address = configured is not null && configured.PrinterKey == key ? configured : AddressOf(key);
                if (address is null || !services.ReadsJobHistory(address)) { failed = true; continue; }
                try
                {
                    var history = await readHistory(address, ct);
                    if (ct.IsCancellationRequested) return;
                    store.Reconcile(key, history, DateTimeOffset.UtcNow);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex) when (ex is HttpRequestException or TimeoutException or IOException or System.Text.Json.JsonException
                    or OperationCanceledException or InvalidOperationException)
                {
                    Vela.Application.Diagnostics.AppLog.Warning("history", "job history not read: " + ex.GetType().Name + ": " + ex.Message);
                    failed = true;
                }
            }
        }
        finally { if (!ct.IsCancellationRequested) refresh.IsEnabled = true; }
        if (ct.IsCancellationRequested) return;
        note.Text = LocalText.Get("Could not reach the printer; the status of unfinished prints was not checked.");
        note.IsVisible = failed;
        Refresh();
    }

    /// <summary>The address of a printer key ("http://host:port/") without an API key; null when it is not one.</summary>
    internal static PrinterAddress? AddressOf(string key) =>
        Uri.TryCreate(key, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttp && uri.Host.Length > 0 ? new PrinterAddress(uri.Host, uri.Port) : null;

    // ---- cards ----

    private Control Card(int index)
    {
        var entry = shown[index];
        var now = clock();
        var picture = new Image { Width = CardWidth - 2, Height = 171, Stretch = Stretch.Uniform };
        _ = LoadPicture(picture, entry);
        var top = new Grid { Children = { new Border { Child = picture, CornerRadius = new CornerRadius(8, 8, 0, 0), ClipToBounds = true, Background = ShellStyles.Canvas }, GcodeTag() } };
        var line2 = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children =
        {
            ShellStyles.Icon("home_time", 14), Small(DurationText(entry)), new Border { Width = 8 }, ShellStyles.Icon("home_device", 14),
            new TextBlock { Text = entry.PrinterName, FontSize = 12, Foreground = ShellStyles.MutedInk, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 120, VerticalAlignment = VerticalAlignment.Center },
        } };
        var status = StatusText(entry.Displayed(now));
        var line3 = new DockPanel { Children = { status, new TextBlock { Text = PlateText(entry) + " (" + StartText(entry.Start) + ")", FontSize = 12, Foreground = ShellStyles.MutedInk,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center } } };
        DockPanel.SetDock(status, Dock.Right);
        var text = new StackPanel { Margin = new Thickness(10, 8), Spacing = 4, Children =
        {
            new TextBlock { Text = TaskName(entry), FontWeight = FontWeight.SemiBold, Foreground = ShellStyles.Ink, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 },
            line2, line3,
        } };
        var card = new Border
        {
            Name = "HomeHistoryCard", Width = CardWidth, Background = ShellStyles.Surface, BorderBrush = ShellStyles.Outline, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Cursor = new Cursor(StandardCursorType.Hand), Child = new StackPanel { Children = { top, text } },
        };
        Avalonia.Automation.AutomationProperties.SetName(card, TaskName(entry));
        card.PointerReleased += (_, e) => { if (e.InitialPressMouseButton == MouseButton.Left) ShowDetail(entry); };
        var delete = new MenuItem { Name = "HomeHistoryDelete", Header = LocalText.Get("Delete record") };
        delete.Click += (_, _) => _ = DeleteAsync(entry);
        card.ContextMenu = new ContextMenu { Items = { delete } };
        return new Border { Child = card, Margin = new Thickness(0, 0, 16, 16), Tag = entry };
    }

    internal async Task<bool> DeleteAsync(PrintHistoryEntry entry)
    {
        if (!await services.ConfirmAsync(LocalText.Get("Delete record"), LocalText.Get("Delete this print record? The project file is not affected."))) return false;
        store.Remove(entry.Id);
        if (detailId == entry.Id) CloseDetail();
        Refresh();
        return true;
    }

    // ---- details ----

    internal void ShowDetail(PrintHistoryEntry entry)
    {
        detailId = entry.Id;
        var now = clock();
        var state = entry.Displayed(now);
        var back = new Button
        {
            Name = "HomeHistoryBack", Content = "← " + LocalText.Get("Print history"), Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            Padding = new Thickness(0), Foreground = ShellStyles.AccentText, Cursor = new Cursor(StandardCursorType.Hand), FontSize = 16, FontWeight = FontWeight.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        back.Click += (_, _) => CloseDetail();
        var picture = new Image { Width = 300, Height = 300, Stretch = Stretch.Uniform };
        _ = LoadPicture(picture, entry);
        var bar = new Border
        {
            Name = "HomeHistoryStatusBar", Background = StatusBrush(state), Padding = new Thickness(8, 6), VerticalAlignment = VerticalAlignment.Bottom,
            Child = new TextBlock { Text = (state == PrintHistoryStatus.Success ? "✓ " : "") + StatusLabel(state), Foreground = Brushes.White, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center },
        };
        var left = new Border
        {
            Width = 302, Height = 302, CornerRadius = new CornerRadius(8), ClipToBounds = true, BorderBrush = ShellStyles.Outline, BorderThickness = new Thickness(1),
            Background = ShellStyles.Canvas, VerticalAlignment = VerticalAlignment.Top, Child = new Grid { Children = { picture, GcodeTag(), bar } },
        };
        var fields = new StackPanel { Spacing = 10 };
        fields.Children.Add(Field(LocalText.Get("Model name"), entry.ModelName.Length > 0 ? entry.ModelName : "—", "HomeHistoryModel"));
        fields.Children.Add(Field(LocalText.Get("Project name"), entry.ProjectName.Length > 0 ? entry.ProjectName : "—", "HomeHistoryProject"));
        fields.Children.Add(Field(LocalText.Get("Plate name"), PlateText(entry), "HomeHistoryPlate"));
        fields.Children.Add(Field(LocalText.Get("Printer"), entry.PrinterModel.Length > 0 && entry.PrinterModel != entry.PrinterName
            ? entry.PrinterName + " / " + entry.PrinterModel : entry.PrinterName, "HomeHistoryPrinter"));
        fields.Children.Add(Field(LocalText.Get("Build plate"), entry.BedType.Length > 0 ? LocalText.Get(entry.BedType) : "—", "HomeHistoryBed"));
        fields.Children.Add(Field(LocalText.Get("Time"), StartText(entry.Start) + (entry.End is { } end ? " - " + StartText(end) : ""), "HomeHistoryTime"));
        var filaments = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var f in entry.Filaments) filaments.Children.Add(FilamentBlock(f));
        fields.Children.Add(new StackPanel { Spacing = 6, Children = { Label(LocalText.Get("Filament usage")), filaments } });
        var open = new Button
        {
            Name = "HomeHistoryOpen", Content = LocalText.Get("Open model"), Background = ShellStyles.PrimaryButton, Foreground = Brushes.White,
            Padding = new Thickness(18, 7), CornerRadius = new CornerRadius(16), Cursor = new Cursor(StandardCursorType.Hand),
        };
        var why = new TextBlock { Name = "HomeHistoryOpenNote", Foreground = ShellStyles.MutedInk, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, IsVisible = false };
        open.Click += (_, _) => { if (entry.ProjectPath is { } path) _ = services.OpenProjectAsync(path); };
        if (entry.ProjectPath is null)
        {
            open.IsEnabled = false; why.IsVisible = true;
            why.Text = LocalText.Get("The project was not saved as a file when it was printed.");
        }
        else _ = CheckProjectAsync(entry.ProjectPath, open, why);
        var delete = HomeRecentView.HeaderButton("HomeHistoryDeleteButton", null, LocalText.Get("Delete record"), () => _ = DeleteAsync(entry));
        fields.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(0, 8, 0, 0), Children = { open, why, delete } });
        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,24,*"), Margin = new Thickness(16, 8) };
        body.Children.Add(left);
        SetColumn(fields, 2);
        body.Children.Add(fields);
        var page = new DockPanel { Margin = new Thickness(16, 12) };
        DockPanel.SetDock(back, Dock.Top);
        page.Children.Add(back);
        page.Children.Add(new ScrollViewer { Content = body, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled });
        detail.Content = page;
        detail.IsVisible = true;
        list.IsVisible = false;
    }

    internal void CloseDetail()
    {
        detailId = null;
        detail.Content = null;
        detail.IsVisible = false;
        list.IsVisible = true;
    }

    /// <summary>"Open model" is greyed with "File no longer exists" when the project file is gone (checked off the UI thread).</summary>
    private static async Task CheckProjectAsync(string path, Button open, TextBlock why)
    {
        bool exists;
        try { exists = await Task.Run(() => File.Exists(path)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { exists = false; }
        if (exists) return;
        open.IsEnabled = false;
        why.Text = LocalText.Get("The file no longer exists.");
        why.IsVisible = true;
    }

    private static Control Field(string label, string value, string name) => new StackPanel { Spacing = 2, Children =
    {
        Label(label),
        new SelectableTextBlock { Name = name, Text = value, Foreground = ShellStyles.Ink, TextWrapping = TextWrapping.Wrap },
    } };

    private static TextBlock Label(string text) => new() { Text = text, FontSize = 12, Foreground = ShellStyles.MutedInk };

    private static Control FilamentBlock(PrintHistoryFilament f)
    {
        Color color;
        try { color = Color.Parse(f.Color.Length > 0 ? f.Color : "#808080"); } catch (FormatException) { color = Colors.Gray; }
        var swatch = new Border { Width = 18, Height = 18, CornerRadius = new CornerRadius(4), Background = new SolidColorBrush(color), BorderBrush = ShellStyles.Outline, BorderThickness = new Thickness(1) };
        var text = new StackPanel { Spacing = 2, Children =
        {
            new TextBlock { Text = (f.Type.Length > 0 ? f.Type : "?") + " | " + f.Grams.ToString("0.##", CultureInfo.CurrentCulture) + " g", Foreground = ShellStyles.Ink },
            new TextBlock { Text = f.Head is { } head ? Device.DeviceVisuals.HeadLabel(head) : "—", FontSize = 12, Foreground = ShellStyles.MutedInk },
        } };
        return new Border
        {
            Name = "HomeHistoryFilament", Margin = new Thickness(0, 0, 8, 8), Padding = new Thickness(8, 6), CornerRadius = new CornerRadius(6),
            BorderBrush = ShellStyles.Outline, BorderThickness = new Thickness(1),
            Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { swatch, text } },
        };
    }

    // ---- shared pieces ----

    private static Control GcodeTag() => new Border
    {
        Name = "HomeHistoryGcodeTag", Background = Brush.Parse("#99000000"), CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 2),
        Margin = new Thickness(8), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
        Child = new TextBlock { Text = "Gcode", FontSize = 11, Foreground = Brushes.White },
    };

    private async Task LoadPicture(Image image, PrintHistoryEntry entry)
    {
        Bitmap? bitmap = null;
        if (store.ThumbPath(entry) is { } path)
        {
            try { bitmap = await Task.Run(() => { using var stream = File.OpenRead(path); return new Bitmap(stream); }); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NullReferenceException) { bitmap = null; }
        }
        image.Source = bitmap ?? HomeRecentView.Placeholder();
    }

    private static TextBlock Small(string text) => new() { Text = text, FontSize = 12, Foreground = ShellStyles.MutedInk, VerticalAlignment = VerticalAlignment.Center };

    internal static string TaskName(PrintHistoryEntry entry) =>
        entry.ModelName.Length > 0 ? entry.ModelName : entry.ProjectName.Length > 0 ? entry.ProjectName : entry.RemoteFileName;

    /// <summary>"Plate N" with " - name" when the plate has one (Bambu: 第 N 盘 - 盘名).</summary>
    internal static string PlateText(PrintHistoryEntry entry) =>
        string.Format(CultureInfo.CurrentCulture, LocalText.Get("Plate number {0}"), entry.PlateNumber) + (entry.PlateName.Trim().Length > 0 ? " - " + entry.PlateName.Trim() : "");

    internal static string StartText(DateTimeOffset time) => time.ToLocalTime().ToString("yyyy/MM/dd HH:mm", CultureInfo.InvariantCulture);

    /// <summary>The time taken as Bambu's home page writes it: X.Xh from an hour, N min from a minute, else N s. A print without an
    /// end shows its estimate.</summary>
    internal static string DurationText(PrintHistoryEntry entry) => Duration(entry.Duration?.TotalSeconds ?? entry.EstimatedSeconds);

    internal static string Duration(double seconds)
    {
        seconds = Math.Max(0, seconds);
        if (seconds >= 3600) return (Math.Round(seconds / 3600 * 10) / 10).ToString("0.#", CultureInfo.InvariantCulture) + "h";
        if (seconds >= 60) return Math.Floor(seconds / 60).ToString(CultureInfo.InvariantCulture) + "min";
        return Math.Floor(seconds).ToString(CultureInfo.InvariantCulture) + "s";
    }

    internal static string StatusLabel(PrintHistoryStatus status) => status switch
    {
        PrintHistoryStatus.Success => LocalText.Get("Success"),
        PrintHistoryStatus.Cancelled => LocalText.Get("Canceled"),
        PrintHistoryStatus.Failed => LocalText.Get("Failed"),
        PrintHistoryStatus.Printing => LocalText.Get("Printing"),
        _ => LocalText.Get("Status unknown"),
    };

    private static IBrush StatusBrush(PrintHistoryStatus status) => status switch
    {
        PrintHistoryStatus.Success => Brush.Parse("#00AE42"),
        PrintHistoryStatus.Cancelled or PrintHistoryStatus.Failed => Brush.Parse("#E14747"),
        PrintHistoryStatus.Printing => Brush.Parse("#2F80ED"),
        _ => Brush.Parse("#8C8C8C"),
    };

    private static Control StatusText(PrintHistoryStatus status) => new TextBlock
    {
        Name = "HomeHistoryStatus", Text = StatusLabel(status), FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = StatusBrush(status),
        VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0),
    };
}
