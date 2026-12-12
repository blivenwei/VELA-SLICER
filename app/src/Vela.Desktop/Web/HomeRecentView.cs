using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Vela.Application;
using Vela.Desktop.PluginUi.Controls;

namespace Vela.Desktop.Web;

/// <summary>
/// "Recently opened" on Home (D-HOME-004 2.2, after Bambu Studio 2.9.2.62 <c>homepage3</c>): the File &gt; Recent projects list as
/// cards (cover from the project 3MF, file name, file time; "File is missing" with a placeholder when it is gone; the full path as tip).
/// A card opens the project; its context menu removes it from the list or shows it in its folder. "Batch" picks cards to remove,
/// "Clear list" empties the list after asking. Only the list changes, never the files. Covers and file times are read off the UI thread
/// (cancelled when the page hides) and kept in memory.
/// </summary>
internal sealed class HomeRecentView : Grid
{
    internal const double CardWidth = HomeFavouritesView.CardWidth;
    internal const double CoverHeight = 171;
    private const int CacheLimit = 64;
    private readonly IHomeLocalServices services;
    private readonly TextBlock title = new() { Text = LocalText.Get("Recently opened"), FontWeight = FontWeight.SemiBold, FontSize = 16, Foreground = ShellStyles.Ink, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel buttons = new() { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button batch, clear, removeChosen, cancelBatch;
    private readonly TextBlock empty = new()
    {
        Name = "HomeRecentEmpty", Foreground = ShellStyles.MutedInk, TextWrapping = TextWrapping.Wrap, MaxWidth = 520, Margin = new Thickness(16, 24),
        HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center, Text = LocalText.Get("No projects opened yet."),
    };
    private readonly VirtualWrapPanel panel;
    private readonly ScrollViewer scroller;
    private readonly HashSet<string> chosen = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, (string Stamp, Bitmap? Cover)> Covers = new(StringComparer.OrdinalIgnoreCase);
    private static readonly LinkedList<string> CoverOrder = new();
    private static Bitmap? placeholder;
    private IReadOnlyList<string> paths = [];
    private readonly Dictionary<string, RecentFileInfo> infos = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource loads = new();
    private DateTimeOffset lastOpen;
    private bool batchMode, visible;

    /// <summary>What the page knows of one file once read: whether it exists and its write time.</summary>
    internal sealed record RecentFileInfo(bool Exists, DateTime? Written);

    internal HomeRecentView(IHomeLocalServices services)
    {
        this.services = services;
        Name = "HomeRecentView";
        Background = ShellStyles.Surface;
        Avalonia.Controls.Documents.TextElement.SetFontSize(this, ShellStyles.PluginFontSize);
        RowDefinitions = new RowDefinitions("52,*");
        batch = HeaderButton("HomeRecentBatch", "home_batch", LocalText.Get("Batch"), () => SetBatch(true));
        clear = HeaderButton("HomeRecentClear", "home_clear", LocalText.Get("Clear list"), () => _ = ClearAsync());
        removeChosen = HeaderButton("HomeRecentRemoveChosen", null, LocalText.Get("Remove"), RemoveChosen);
        removeChosen.Background = ShellStyles.PrimaryButton; removeChosen.Foreground = Brushes.White;
        cancelBatch = HeaderButton("HomeRecentCancelBatch", null, LocalText.Get("Cancel"), () => SetBatch(false));
        buttons.Children.AddRange([batch, clear, removeChosen, cancelBatch]);
        var header = new DockPanel { Margin = new Thickness(16, 8), LastChildFill = false };
        DockPanel.SetDock(buttons, Dock.Right);
        header.Children.Add(buttons);
        header.Children.Add(title);
        Children.Add(header);
        panel = new VirtualWrapPanel(Card) { Margin = new Thickness(16, 8) };
        scroller = new ScrollViewer { Name = "HomeRecentScroll", Content = new StackPanel { Children = { panel, empty } },
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        SetRow(scroller, 1);
        Children.Add(scroller);
        RecentProjectStore.Changed += OnStoreChanged;
        DetachedFromVisualTree += (_, _) => { RecentProjectStore.Changed -= OnStoreChanged; loads.Cancel(); };
        AttachedToVisualTree += (_, _) => { RecentProjectStore.Changed -= OnStoreChanged; RecentProjectStore.Changed += OnStoreChanged; if (visible) Reload(); };
        UpdateButtons();
    }

    internal IReadOnlyList<string> Paths => paths;
    internal VirtualWrapPanel Panel => panel;
    internal bool BatchMode => batchMode;
    internal IReadOnlyCollection<string> Chosen => chosen;
    internal Button BatchButton => batch;
    internal Button ClearButton => clear;
    internal Button RemoveChosenButton => removeChosen;
    internal Button CancelBatchButton => cancelBatch;
    internal RecentFileInfo? InfoOf(string path) => infos.TryGetValue(path, out var info) ? info : null;
    /// <summary>Tests: the cover and file reads started for the cards drawn so far.</summary>
    internal List<Task> Loads { get; } = [];

    /// <summary>Shown or hidden with Home and the sidebar. Hidden: pending reads stop; shown: the list is read again.</summary>
    internal void SetShown(bool value)
    {
        if (visible == value) return;
        visible = value;
        if (value) Reload();
        else loads.Cancel();
    }

    private void OnStoreChanged(string file)
    {
        if (!string.Equals(file, services.RecentProjects.FilePath, StringComparison.OrdinalIgnoreCase)) return;
        Dispatcher.UIThread.Post(() => { if (visible) Reload(); });
    }

    /// <summary>Reads the list again (UI thread; the file is small) and redraws the cards.</summary>
    internal void Reload()
    {
        loads.Cancel();
        loads = new CancellationTokenSource();
        Loads.Clear();
        var loaded = services.RecentProjects.Load();
        if (!loaded.IsSuccess) services.Notify(loaded.ErrorCode + ": " + loaded.Message);
        paths = loaded.IsSuccess ? loaded.Value! : [];
        chosen.RemoveWhere(p => !paths.Contains(p, StringComparer.OrdinalIgnoreCase));
        if (paths.Count == 0) batchMode = false;
        empty.IsVisible = paths.Count == 0;
        UpdateButtons();
        var offset = scroller.Offset;
        panel.Reset(paths.Count);
        scroller.Offset = offset;
    }

    private void UpdateButtons()
    {
        var any = paths.Count > 0;
        batch.IsVisible = clear.IsVisible = any && !batchMode;
        removeChosen.IsVisible = cancelBatch.IsVisible = batchMode;
        removeChosen.IsEnabled = chosen.Count > 0;
    }

    internal void SetBatch(bool on)
    {
        batchMode = on && paths.Count > 0;
        chosen.Clear();
        UpdateButtons();
        var offset = scroller.Offset;
        panel.Reset(paths.Count);
        scroller.Offset = offset;
    }

    internal void Toggle(string path)
    {
        if (!chosen.Remove(path)) chosen.Add(path);
        UpdateButtons();
        var offset = scroller.Offset;
        panel.Reset(paths.Count);
        scroller.Offset = offset;
    }

    internal void RemoveChosen()
    {
        if (chosen.Count == 0) return;
        var result = services.RecentProjects.Remove(chosen.ToArray());
        if (!result.IsSuccess) services.Notify(result.ErrorCode + ": " + result.Message);
        batchMode = false;
        chosen.Clear();
        Reload();
    }

    internal void Remove(string path)
    {
        var result = services.RecentProjects.Remove([path]);
        if (!result.IsSuccess) services.Notify(result.ErrorCode + ": " + result.Message);
        Reload();
    }

    internal async Task ClearAsync()
    {
        if (paths.Count == 0) return;
        if (!await services.ConfirmAsync(LocalText.Get("Clear list"), LocalText.Get("Clear all recently opened files?"))) return;
        var result = services.RecentProjects.Clear();
        if (!result.IsSuccess) services.Notify(result.ErrorCode + ": " + result.Message);
        batchMode = false;
        chosen.Clear();
        Reload();
    }

    /// <summary>Opens a project (left click); a second click within a second is ignored, as in Bambu.</summary>
    internal Task Open(string path)
    {
        var now = DateTimeOffset.UtcNow;
        if (now - lastOpen < TimeSpan.FromSeconds(1)) return Task.CompletedTask;
        lastOpen = now;
        return services.OpenProjectAsync(path);
    }

    internal static void ShowInFolder(string path, Action<string> notify)
    {
        try
        {
            if (File.Exists(path))
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", "/select,\"" + path + "\"") { UseShellExecute = true });
            else if (Path.GetDirectoryName(path) is { } folder && Directory.Exists(folder))
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", "\"" + folder + "\"") { UseShellExecute = true });
            else notify(LocalText.Get("The folder no longer exists."));
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Vela.Application.Diagnostics.AppLog.Warning("home", "folder not shown: " + ex.Message);
        }
    }

    private Control Card(int index)
    {
        var path = paths[index];
        var cover = new Image { Width = CardWidth - 2, Height = CoverHeight, Stretch = Stretch.Uniform };
        var time = new TextBlock { Name = "HomeRecentTime", FontSize = 12, Foreground = ShellStyles.MutedInk, Text = " " };
        var top = new Grid { Children = { new Border { Child = cover, CornerRadius = new CornerRadius(8, 8, 0, 0), ClipToBounds = true, Background = ShellStyles.Canvas } } };
        if (batchMode)
        {
            var check = new CheckBox { Name = "HomeRecentCheck", IsChecked = chosen.Contains(path), IsHitTestVisible = false, Margin = new Thickness(8, 6, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
            top.Children.Add(check);
        }
        var text = new StackPanel { Margin = new Thickness(10, 8), Spacing = 4, Children =
        {
            new TextBlock { Text = Path.GetFileName(path), FontWeight = FontWeight.SemiBold, Foreground = ShellStyles.Ink, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 },
            time,
        } };
        var card = new Border
        {
            Name = "HomeRecentCard", Width = CardWidth, Background = ShellStyles.Surface, BorderThickness = new Thickness(batchMode && chosen.Contains(path) ? 2 : 1),
            BorderBrush = batchMode && chosen.Contains(path) ? ShellStyles.Accent : ShellStyles.Outline,
            CornerRadius = new CornerRadius(8), Cursor = new Cursor(StandardCursorType.Hand), Child = new StackPanel { Children = { top, text } },
        };
        ToolTip.SetTip(card, path);
        Avalonia.Automation.AutomationProperties.SetName(card, Path.GetFileName(path));
        card.PointerReleased += (_, e) =>
        {
            if (e.InitialPressMouseButton != MouseButton.Left) return;
            if (batchMode) Toggle(path);
            else _ = Open(path);
        };
        if (!batchMode)
        {
            var remove = new MenuItem { Name = "HomeRecentRemove", Header = LocalText.Get("Remove") };
            remove.Click += (_, _) => Remove(path);
            var folder = new MenuItem { Name = "HomeRecentFolder", Header = LocalText.Get("Open containing folder") };
            folder.Click += (_, _) => ShowInFolder(path, services.Notify);
            card.ContextMenu = new ContextMenu { Items = { remove, folder } };
        }
        Show(path, cover, time, infos.TryGetValue(path, out var known) ? known : null, Cached(path));
        Loads.Add(LoadAsync(path, cover, time, loads.Token));
        return new Border { Child = card, Margin = new Thickness(0, 0, 16, 16), Tag = path };
    }

    private static void Show(string path, Image cover, TextBlock time, RecentFileInfo? info, Bitmap? picture)
    {
        if (info is null) return;
        time.Text = info.Exists && info.Written is { } written ? written.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : LocalText.Get("File is missing");
        cover.Source = info.Exists && picture is not null ? picture : Placeholder();
        ToolTip.SetTip(time, path);
    }

    /// <summary>Reads the file's existence, time and cover off the UI thread (cached by path, time and size).</summary>
    private async Task LoadAsync(string path, Image cover, TextBlock time, CancellationToken ct)
    {
        try
        {
            var (info, stamp) = await Task.Run(() =>
            {
                var file = new FileInfo(path);
                return file.Exists ? (new RecentFileInfo(true, file.LastWriteTime), file.LastWriteTimeUtc.Ticks + ":" + file.Length) : (new RecentFileInfo(false, null), "");
            }, ct);
            if (ct.IsCancellationRequested) return;
            infos[path] = info;
            Bitmap? picture = null;
            if (info.Exists)
            {
                if (Covers.TryGetValue(path, out var cached) && cached.Stamp == stamp) picture = cached.Cover;
                else
                {
                    picture = await Task.Run(() =>
                    {
                        var bytes = Vela.Application.Thumbnails.ProjectCover.Read(path, ct);
                        if (bytes is null) return null;
                        try { using var stream = new MemoryStream(bytes); return Bitmap.DecodeToWidth(stream, (int)(CardWidth * 2)); }
                        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NullReferenceException or IOException) { return null; }
                    }, ct);
                    if (ct.IsCancellationRequested) return;
                    Remember(path, stamp, picture);
                }
            }
            Show(path, cover, time, info, picture);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            infos[path] = new RecentFileInfo(false, null);
            Show(path, cover, time, infos[path], null);
        }
    }

    private static Bitmap? Cached(string path) => Covers.TryGetValue(path, out var cached) ? cached.Cover : null;

    private static void Remember(string path, string stamp, Bitmap? picture)
    {
        Covers[path] = (stamp, picture);
        CoverOrder.Remove(path);
        CoverOrder.AddFirst(path);
        while (CoverOrder.Count > CacheLimit)
        {
            Covers.Remove(CoverOrder.Last!.Value);
            CoverOrder.RemoveLast();
        }
    }

    internal static Bitmap Placeholder()
    {
        if (placeholder is not null) return placeholder;
        using var stream = Avalonia.Platform.AssetLoader.Open(new Uri("avares://Vela.Desktop/Assets/Images/home_placeholder.png"));
        return placeholder = new Bitmap(stream);
    }

    internal static Button HeaderButton(string name, string? icon, string text, Action click)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        if (icon is not null) content.Children.Add(ShellStyles.Icon(icon, 14));
        content.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
        var button = new Button
        {
            Name = name, Content = content, Padding = new Thickness(12, 5), CornerRadius = new CornerRadius(14), Background = ShellStyles.Surface,
            BorderBrush = ShellStyles.Outline, BorderThickness = new Thickness(1), Cursor = new Cursor(StandardCursorType.Hand),
        };
        Avalonia.Automation.AutomationProperties.SetName(button, text);
        button.Click += (_, _) => click();
        return button;
    }
}
