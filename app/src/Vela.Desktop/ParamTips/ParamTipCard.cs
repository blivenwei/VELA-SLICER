using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Vela.Desktop.ParamTips;

/// <summary>The parameter hover card, as Bambu ParamTooltip.cpp: title, divider, description, picture, bullet details, orange note,
/// 300 DIP wide. Children and picture are built when the card first opens; pictures are decoded once per id and cached. A caller
/// may give title, description and note itself; a "wide" entry gets a wider card; dark theme uses <c>&lt;id&gt;_dark.png</c> if present.</summary>
internal sealed class ParamTipCard : Decorator
{
    // Sizes, anchor gap and show delay as Bambu ParamTooltip.cpp; the card starts 16 physical pixels (unscaled in Bambu) plus
    // AnchorGap DIP right of the label.
    internal const double CardWidth = 300, ImageWidth = 256, Pad = 12, Gap = 8, AnchorGap = 8, AnchorPixels = 16;
    /// <summary>Card and picture width of a wide entry (<see cref="ParamTip.Wide"/>).</summary>
    internal const double WideCardWidth = 440, WideImageWidth = 416;
    internal const int ShowDelayMs = 200;
    /// <summary>Decoded picture width: twice the widest shown width, enough up to 200 % display scaling.</summary>
    private const int DecodeWidth = (int)(WideImageWidth * 2);
    // Light palette as Bambu ParamTooltip.cpp: White, Grey350, TextPrimary, TextMuted, Warning.
    internal static readonly IBrush CardBackground = ShellStyles.Surface, Outline = ThemePalette.Brush("#E8E8E8"), Ink = ThemePalette.Brush("#262E30"),
        DetailInk = ThemePalette.Brush("#6B6B6B"), NoteInk = ThemePalette.Brush("#FF6F00");
    internal const string BulletMarker = "* ";

    private static readonly Dictionary<string, Bitmap?> Pictures = new(StringComparer.Ordinal);
    private readonly string titleSource, tooltipSource;
    private readonly Func<string>? title, description;
    private readonly Func<string?>? note;
    private string? builtLanguage;
    private bool builtDark;

    private ParamTipCard(string key, string titleSource, string tooltipSource, Func<string>? title = null, Func<string>? description = null, Func<string?>? note = null)
    {
        Key = key; this.titleSource = titleSource; this.tooltipSource = tooltipSource; Tip = ParamTipCatalog.Find(key);
        this.title = title; this.description = description; this.note = note;
    }

    public string Key { get; }
    public ParamTip? Tip { get; }
    public double ShownWidth => Tip?.Wide == true ? WideCardWidth : CardWidth;
    private double PictureWidth => Tip?.Wide == true ? WideImageWidth : ImageWidth;

    internal static string PictureFolder { get; set; } = Path.Combine(Vela.Contracts.PlatformFileNames.DataFolder(AppContext.BaseDirectory, "param_tips"), "images");

    /// <summary>Puts the card on <paramref name="label"/> while the pointer is on it, only when the key has a curated entry or the
    /// definition a label or tooltip. <paramref name="titleSource"/> is the label's own (untranslated) text.</summary>
    public static ParamTipCard? Attach(Control label, string key, string titleSource, string tooltipSource)
    {
        if (ParamTipCatalog.Find(key) is null && titleSource.Length == 0 && tooltipSource.Length == 0) return null;
        return Attach(label, new ParamTipCard(key, titleSource, tooltipSource));
    }

    /// <summary>A card whose title, description and note the caller gives (already translated), for rows that are not options. A
    /// curated entry of <paramref name="key"/> still adds its picture and details; its own description and note win.</summary>
    internal static ParamTipCard Attach(Control label, string key, Func<string> title, Func<string> description, Func<string?>? note = null)
        => Attach(label, new ParamTipCard(key, "", "", title, description, note));

    private static ParamTipCard Attach(Control label, ParamTipCard card)
    {
        var key = card.Key;
        var tip = new ToolTip
        {
            Content = card, Name = "ParamTip_" + key, Width = card.ShownWidth, MaxWidth = card.ShownWidth, Padding = new Thickness(Pad, 0),
            Background = CardBackground, BorderBrush = Outline, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
            Foreground = Ink
        };
        ToolTip.SetTip(label, tip);
        ToolTip.SetPlacement(label, PlacementMode.Right);
        ToolTip.SetHorizontalOffset(label, AnchorPixels + AnchorGap);
        ToolTip.SetShowDelay(label, ShowDelayMs);
        ToolTip.SetShowOnDisabled(label, true);   // a disabled row still explains itself
        label.AddHandler(ToolTip.ToolTipOpeningEvent, (_, _) =>
        {
            card.EnsureBuilt();
            // Bambu anchors at the end of the label text, not the label column; our labels stretch, so pull the card back by the unused width.
            ToolTip.SetHorizontalOffset(label, HorizontalOffset(TopLevel.GetTopLevel(label)?.RenderScaling ?? 1) - UnusedWidth(label));
            // Bambu puts the row's middle a third of the way down the card; Avalonia's Right placement centres it, so move the card
            // down by h/2 - h/3 = h/6.
            card.Measure(new Size(card.ShownWidth - 2 * Pad - 2, double.PositiveInfinity));
            ToolTip.SetVerticalOffset(label, (card.DesiredSize.Height + 2) / 6);
        });
        return card;
    }

    internal static double HorizontalOffset(double scaling) => AnchorPixels / (scaling > 0 ? scaling : 1) + AnchorGap;

    internal static double UnusedWidth(Control label) =>
        label is TextBlock { TextLayout: { } layout } block && block.TextAlignment is TextAlignment.Left or TextAlignment.Start
            ? Math.Max(0, block.Bounds.Width - block.Padding.Left - block.Padding.Right - layout.WidthIncludingTrailingWhitespace)
            : 0;

    internal void EnsureBuilt()
    {
        var language = LocalText.Current.Language;
        if (builtLanguage == language && builtDark == ThemePalette.Dark && Child is not null) return;
        builtLanguage = language; builtDark = ThemePalette.Dark;
        var column = new StackPanel { Margin = new Thickness(0, Pad) };
        // Title: the row's own label, 14 bold in Bambu -> 16 here.
        column.Children.Add(Text(title?.Invoke() ?? LocalText.Get(titleSource.Length != 0 ? titleSource : Key), Ink, ShellStyles.BodyFontSize, "ParamTipTitle", FontWeight.Bold));
        column.Children.Add(new Border { Height = 1, Background = Outline, Margin = new Thickness(0, Gap, 0, 0) });
        // Description: curated, else the definition tooltip.
        var shownDescription = Tip?.Description is { Length: > 0 } curated ? ParamTipCatalog.Text(curated)
            : description?.Invoke() ?? (tooltipSource.Length != 0 ? LocalText.Get(tooltipSource) : "");
        if (shownDescription.Length != 0) column.Children.Add(Spaced(Text(shownDescription, Ink, ShellStyles.SmallFontSize, "ParamTipDescription")));
        if (Tip?.Image is { Length: > 0 } id && Picture(id, builtDark) is { } bitmap)
            column.Children.Add(Spaced(new Image { Source = bitmap, Width = PictureWidth, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center,
                Name = "ParamTipImage", Tag = id }));
        if (Tip?.Details is { Length: > 0 } details && Lines(ParamTipCatalog.Text(details)) is { Count: > 0 } lines)
        {
            var list = new StackPanel { Spacing = 2, Name = "ParamTipDetails" };
            foreach (var line in lines)
            {
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
                row.Children.Add(Text(BulletMarker, DetailInk, ShellStyles.SmallFontSize, null));
                var text = Text(line, DetailInk, ShellStyles.SmallFontSize, null);
                Grid.SetColumn(text, 1);
                row.Children.Add(text);
                list.Children.Add(row);
            }
            column.Children.Add(Spaced(list));
        }
        var shownNote = Tip?.Note is { Length: > 0 } curatedNote ? ParamTipCatalog.Text(curatedNote) : note?.Invoke();
        if (shownNote is { Length: > 0 })
            column.Children.Add(Spaced(Text(ParamTipCatalog.Text(ParamTipCatalog.NotePrefix) + shownNote, NoteInk, ShellStyles.SmallFontSize, "ParamTipNote")));
        Child = column;
    }

    /// <summary>Splits details into bullet points on either line break; trimmed, blank lines dropped.</summary>
    internal static List<string> Lines(string details) =>
        details.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    /// <summary>The picture decoded at <see cref="DecodeWidth"/> pixels, cached per file (null when missing or unreadable: no picture).
    /// <paramref name="dark"/>: <c>&lt;id&gt;_dark.png</c> when it exists, else the light one.</summary>
    internal static Bitmap? Picture(string id, bool dark = false)
    {
        var file = dark && File.Exists(Path.Combine(PictureFolder, id + "_dark.png")) ? id + "_dark" : id;
        if (Pictures.TryGetValue(file, out var cached)) return cached;
        Bitmap? bitmap = null;
        try
        {
            using var stream = File.OpenRead(Path.Combine(PictureFolder, file + ".png"));
            bitmap = Bitmap.DecodeToWidth(stream, DecodeWidth, BitmapInterpolationMode.HighQuality);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            System.Diagnostics.Trace.TraceWarning("Parameter tip picture " + id + ": " + ex.Message);
        }
        Pictures[file] = bitmap;
        return bitmap;
    }

    private static Control Spaced(Control control) { control.Margin = new Thickness(0, Gap, 0, 0); return control; }

    private static TextBlock Text(string text, IBrush foreground, double size, string? name, FontWeight weight = FontWeight.Normal) =>
        new() { Text = text, Foreground = foreground, FontSize = size, FontWeight = weight, TextWrapping = TextWrapping.Wrap, Name = name };
}
