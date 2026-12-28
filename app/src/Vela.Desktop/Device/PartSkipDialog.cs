using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Application.Device;
using Vela.Application.Device.Control;
using Vela.Rendering;
using static Vela.Desktop.Device.DeviceFilamentDialog;

namespace Vela.Desktop.Device;

/// <summary>
/// "跳过零件" (Bambu Studio's PartSkipDialog): the bed from above with the running file's parts, a list with the same numbers, select
/// all, and Skip with a confirmation in the same window. Skipped parts are grey and stay so. Choosing every part that is left stops
/// the print instead. The window follows the printer's status (<see cref="Update"/>); the caller sends the commands.
/// </summary>
internal sealed partial class PartSkipDialog
{
    private readonly string? file;
    private readonly Func<ImmutableArray<string>, bool, Task<DeviceCommandRecord?>> send;
    private readonly HashSet<string> selected = new(StringComparer.Ordinal);
    private readonly HashSet<string> waiting = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CheckBox> rows = new(StringComparer.Ordinal);
    private readonly StackPanel list = new() { Name = "PartSkipList", Spacing = 2 };
    private readonly TextBlock count = new() { Name = "PartSkipCount", FontSize = 13, Foreground = Grey700, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock message = new() { Name = "PartSkipMessage", FontSize = 13, Foreground = Grey700, TextWrapping = TextWrapping.Wrap, MinHeight = 36 };
    private ImmutableArray<PrintPart> parts = [];
    private string? refusal;
    private bool confirming, confirmStops, sending, refreshing;

    public Window Window { get; }
    public PartSkipMap Map { get; } = new() { Name = "PartSkipMap", Width = 400, Height = 400 };
    public CheckBox SelectAll { get; } = new() { Name = "PartSkipSelectAll", MinHeight = 0, FontSize = 13 };
    public Button Skip { get; } = DialogButton("PartSkipSkip", "", primary: true);
    public Button Close { get; } = DialogButton("PartSkipClose", "", primary: false);
    public IReadOnlyCollection<string> Selected => selected;
    public string Message => message.Text ?? "";

    public PartSkipDialog(string? file, Func<ImmutableArray<string>, bool, Task<DeviceCommandRecord?>> send, string? preselected = null)
    {
        this.file = file; this.send = send;
        Window = new Window
        {
            Name = "PartSkipDialog", Title = LocalText.Get("Skip parts"), Width = 740, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = ShellStyles.SourceFont, FontSize = 13, Background = ShellStyles.Surface, ShowInTaskbar = false,
        };
        Window.Classes.Add(ShellStyles.OwnLook);
        AddButtonStyles(Window);
        SelectAll.Content = LocalText.Get("Select All");
        SelectAll.IsCheckedChanged += (_, _) =>
        {
            if (refreshing) return;
            selected.Clear();
            if (SelectAll.IsChecked == true) foreach (var part in Open) selected.Add(part.Name);
            confirming = false; Refresh();
        };
        Map.PartClicked += Toggle;
        Skip.Click += async (_, _) => await OnSkipAsync();
        Close.IsCancel = true;
        // in the confirmation the same button goes back to the choice
        Close.Click += (_, _) => { if (confirming) { confirming = false; Refresh(); } else Window.Close(); };

        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 0, 0, 6) };
        head.Children.Add(SelectAll);
        Grid.SetColumn(count, 1); head.Children.Add(count);
        var side = new DockPanel { Height = 400 };
        DockPanel.SetDock(head, Dock.Top);
        side.Children.Add(head);
        side.Children.Add(new ScrollViewer { Content = list });
        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 18 };
        body.Children.Add(Map);
        Grid.SetColumn(side, 1); body.Children.Add(side);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, VerticalAlignment = VerticalAlignment.Bottom, Children = { Skip, Close } };
        var foot = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 18, Margin = new Thickness(0, 14, 0, 0) };
        foot.Children.Add(message);
        Grid.SetColumn(buttons, 1); foot.Children.Add(buttons);
        Window.Content = new StackPanel { Margin = new Thickness(20, 16, 20, 16), Children = { body, foot } };
        if (preselected is not null) selected.Add(preselected);
        Refresh();
    }

    private IEnumerable<PrintPart> Open => parts.Where(p => !p.Skipped && !waiting.Contains(p.Name));

    /// <summary>The command that asks the gate whether anything can be skipped now: the first part that is left, one with a name that
    /// can be sent if there is any.</summary>
    internal static DeviceCommand Probe(PrinterStatusSnapshot? status) =>
        DeviceCommand.SkipParts(status?.Filename, status?.Parts is { IsDefaultOrEmpty: false } p
            ? p.Where(x => !x.Skipped).Select(x => x.Name).OrderByDescending(DeviceCommandGate.IsSendablePartName).Take(1).ToImmutableArray() : [], true);

    /// <summary>The printer's current status; null while it is not connected. The choice survives, except for parts skipped meanwhile
    /// (here or on the printer's screen).</summary>
    public void Update(PrinterStatusSnapshot? status)
    {
        refusal = status is null ? DeviceControlPanel.RefusalText(GateRefusal.Disconnected)
            : !status.IsJobActive || status.Filename != file ? LocalText.Get("This print has ended.") : null;
        // the last known parts stay on screen once the print is over
        if (status is not null && refusal is null && !Same(parts, status.Parts))
        {
            bool rebuild = !parts.Select(p => p.Name).SequenceEqual(status.Parts.Select(p => p.Name));
            parts = status.Parts;
            if (rebuild) BuildRows();
        }
        foreach (var part in parts) if (part.Skipped) { waiting.Remove(part.Name); selected.Remove(part.Name); if (unanswered.Remove(part.Name) && unanswered.Count == 0) note = null; }
        selected.IntersectWith(parts.Select(p => p.Name));
        Refresh();
    }

    private static bool Same(ImmutableArray<PrintPart> a, ImmutableArray<PrintPart> b) =>
        a.Length == b.Length && a.Zip(b).All(x => x.First.Name == x.Second.Name && x.First.Skipped == x.Second.Skipped && x.First.Outline.SequenceEqual(x.Second.Outline));

    private void BuildRows()
    {
        rows.Clear(); list.Children.Clear();
        var labels = Labels(parts);
        for (var i = 0; i < parts.Length; i++)
        {
            var name = parts[i].Name;
            var row = new CheckBox
            {
                Name = "PartSkipRow_" + (i + 1).ToString(CultureInfo.InvariantCulture), MinHeight = 0, FontSize = 13,
                Content = new TextBlock { Text = (i + 1).ToString(CultureInfo.InvariantCulture) + "  " + labels[i], TextTrimming = TextTrimming.CharacterEllipsis },
            };
            ToolTip.SetTip(row, labels[i]);
            row.IsCheckedChanged += (_, _) => { if (!refreshing) Toggle(name); };
            rows[name] = row;
            list.Children.Add(row);
        }
    }

    private void Toggle(string name)
    {
        if (sending || refusal is not null || Open.All(p => p.Name != name)) { Refresh(); return; }
        if (!selected.Remove(name)) selected.Add(name);
        confirming = false;
        Refresh();
    }

    /// <summary>Adds a part to the choice (a right click on it in the live view while the window is open).</summary>
    public void Choose(string name) { if (!selected.Contains(name)) Toggle(name); }

    /// <summary>A click this soon after the button changed its meaning belongs to a double click and is not an answer.</summary>
    internal TimeSpan ConfirmAfter { get; set; } = TimeSpan.FromMilliseconds(600);
    private long askedAt;
    private void Ask() { confirming = true; confirmStops = AllChosen; askedAt = Stopwatch.GetTimestamp(); note = null; Refresh(); }

    /// <summary>Every part that is left is chosen: skipping them all means stopping the print.</summary>
    private bool AllChosen => selected.Count > 0 && Open.All(p => selected.Contains(p.Name));

    private async Task OnSkipAsync()
    {
        if (sending || refusal is not null || selected.Count == 0) return;
        // also when the printer skipped something meanwhile and the answer would mean something else
        if (!confirming || confirmStops != AllChosen) { Ask(); return; }
        if (Stopwatch.GetElapsedTime(askedAt) < ConfirmAfter) return;
        var names = parts.Where(p => selected.Contains(p.Name)).Select(p => p.Name).ToImmutableArray();
        sending = true; note = null; Refresh();
        DeviceCommandRecord? record;
        try { record = await send(names, confirmStops); }
        finally { sending = false; confirming = false; }
        if (record is null) { Refresh(); return; }
        if (record.Outcome == DeviceCommandOutcome.Sent && confirmStops) { Window.Close(); return; }
        unanswered.Clear();
        if (record.Outcome == DeviceCommandOutcome.Refused) note = DeviceControlPanel.RefusalText(record.Refusal);
        else if (record.Outcome == DeviceCommandOutcome.Failed)
        {
            note = Format(confirmStops ? "The printer has not confirmed the stop yet and may still do it. ({0})"
                : "The printer has not confirmed yet and may still do it: a skipped part turns grey here. ({0})", record.Detail);
            if (!confirmStops) unanswered.UnionWith(names.Where(n => parts.Any(p => p.Name == n && !p.Skipped)));
            if (!confirmStops && unanswered.Count == 0) note = null;
        }
        else foreach (var name in names) if (parts.Any(p => p.Name == name && !p.Skipped)) waiting.Add(name);
        if (record.Outcome == DeviceCommandOutcome.Sent) selected.ExceptWith(names);
        Refresh();
    }

    private string? note;
    /// <summary>The parts <see cref="note"/> is about: it goes once the printer has skipped them all.</summary>
    private readonly HashSet<string> unanswered = new(StringComparer.Ordinal);

    private void Refresh()
    {
        refreshing = true;
        var usable = refusal is null && !sending;
        if (refusal is not null || selected.Count == 0) confirming = false;
        foreach (var part in parts)
        {
            if (!rows.TryGetValue(part.Name, out var row)) continue;
            bool gone = part.Skipped || waiting.Contains(part.Name);
            row.IsChecked = gone || selected.Contains(part.Name);
            row.IsEnabled = usable && !gone;
        }
        var open = Open.ToList();
        SelectAll.IsChecked = open.Count > 0 && AllChosen;
        SelectAll.IsEnabled = usable && open.Count > 0;
        count.Text = Format("{0} of {1} selected", selected.Count, open.Count);
        Map.Show(parts, selected, waiting);
        Skip.Content = LocalText.Get(confirming ? AllChosen ? "Stop printing" : "Continue" : "Skip");
        Skip.IsEnabled = usable && selected.Count > 0;
        Close.Content = LocalText.Get(confirming ? "Back to the choice" : "Close");
        Close.IsEnabled = !sending;
        message.Foreground = confirming || refusal is not null || note is not null ? Orange : Grey700;
        message.Text = refusal
            ?? (sending ? LocalText.Get("Sending…")
            : confirming ? AllChosen ? LocalText.Get("These are all the parts that are left: the print will be stopped.")
                : Format("{0} parts will not be printed any further, the others go on. This cannot be undone.", selected.Count)
            : note ?? (waiting.Count > 0 ? LocalText.Get("Sent. Waiting for the printer to confirm…")
            : LocalText.Get("Choose the parts that went wrong, in the picture or in the list. The others keep printing.")));
        refreshing = false;
    }

    private static string Format(string source, params object[] args) => string.Format(CultureInfo.CurrentCulture, LocalText.Get(source), args);

    [GeneratedRegex("^(.+?)_ID_[0-9]+_COPY_[0-9]+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LabelSuffix();

    /// <summary>Readable names: the slicer's _id_n_copy_m ending dropped, equal names numbered.</summary>
    internal static IReadOnlyList<string> Labels(ImmutableArray<PrintPart> parts)
    {
        var plain = parts.Select(p => LabelSuffix().Match(p.Name) is { Success: true } m ? m.Groups[1].Value : p.Name).ToList();
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        return plain.Select(n => plain.Count(x => x == n) == 1 ? n : n + " (" + (seen[n] = seen.GetValueOrDefault(n) + 1).ToString(CultureInfo.InvariantCulture) + ")").ToList();
    }

    /// <summary>The part a ray of the live view meets first: each part counts as its outline raised from the bed to
    /// <paramref name="height"/> (what is printed so far). Skipped parts are not hit but do not hide others either.</summary>
    internal static string? Hit(ImmutableArray<PrintPart> parts, PickRay ray, double height)
    {
        string? found = null;
        double nearest = double.MaxValue;
        height = Math.Max(height, 0.4);
        void Meet(PrintPart part, double t) { if (t >= 0 && t < nearest) { nearest = t; found = part.Name; } }
        foreach (var part in parts)
        {
            if (part.Skipped || part.Outline.Length < 3) continue;
            foreach (var z in new[] { 0, height })
            {
                if (Math.Abs(ray.Direction.Z) < 1e-9) break;
                var t = (z - ray.Origin.Z) / ray.Direction.Z;
                if (Inside(part.Outline, ray.Origin.X + ray.Direction.X * t, ray.Origin.Y + ray.Direction.Y * t)) Meet(part, t);
            }
            for (var i = 0; i < part.Outline.Length; i++)
            {
                var (ax, ay) = part.Outline[i]; var (bx, by) = part.Outline[(i + 1) % part.Outline.Length];
                double ex = bx - ax, ey = by - ay, wx = ax - ray.Origin.X, wy = ay - ray.Origin.Y;
                var cross = ray.Direction.X * ey - ray.Direction.Y * ex;
                if (Math.Abs(cross) < 1e-12) continue;
                double t = (wx * ey - wy * ex) / cross, along = (wx * ray.Direction.Y - wy * ray.Direction.X) / cross, z = ray.Origin.Z + ray.Direction.Z * t;
                if (along is >= 0 and <= 1 && z >= 0 && z <= height) Meet(part, t);
            }
        }
        return found;
    }

    internal static bool Inside(ImmutableArray<(double X, double Y)> outline, double x, double y)
    {
        var inside = false;
        for (int i = 0, j = outline.Length - 1; i < outline.Length; j = i++)
            if (outline[i].Y > y != outline[j].Y > y && x < (outline[j].X - outline[i].X) * (y - outline[i].Y) / (outline[j].Y - outline[i].Y) + outline[i].X) inside = !inside;
        return inside;
    }
}

/// <summary>The bed from above with the parts' outlines and numbers; a click names the part under it.</summary>
internal sealed class PartSkipMap : Control
{
    // the U1's printable area; parts of another printer outside it widen the picture
    private const double Left = 0.5, Bottom = 1, Size = 270;
    // Bambu Studio's SkipPartCanvas colours: chosen red, skipped grey
    private static readonly IBrush Plate = ThemePalette.Brush("#F8F8F8"), Lines = ThemePalette.Brush("#E8E8E8"), Edge = ThemePalette.Brush("#CECECE"),
        PartFill = ThemePalette.Brush("#D5EBDC", "#2F5A40"), PartEdge = ThemePalette.Brush("#00AE42"),
        ChosenFill = ThemePalette.Brush("#EFAFAF", "#7A2F3A"), ChosenEdge = ThemePalette.Brush("#D01B42", "#E8506E"),
        SkippedFill = ThemePalette.Brush("#9F9F9F", "#55555B"), SkippedEdge = ThemePalette.Brush("#5F5F5F", "#8A8A90"), Number = ThemePalette.Brush("#262E30");
    private ImmutableArray<PrintPart> parts = [];
    private HashSet<string> chosen = [], waiting = [];

    public event Action<string>? PartClicked;

    public void Show(ImmutableArray<PrintPart> shown, IEnumerable<string> selected, IEnumerable<string> sent)
    {
        parts = shown; chosen = [.. selected]; waiting = [.. sent];
        InvalidateVisual();
    }

    private (double Scale, double X, double Y) View()
    {
        double x0 = Left, y0 = Bottom, x1 = Left + Size, y1 = Bottom + Size;
        foreach (var (x, y) in parts.SelectMany(p => p.Outline)) { x0 = Math.Min(x0, x); y0 = Math.Min(y0, y); x1 = Math.Max(x1, x); y1 = Math.Max(y1, y); }
        var scale = Math.Min(Bounds.Width / (x1 - x0), Bounds.Height / (y1 - y0));
        return (scale, x0, y1);
    }

    /// <summary>Where a bed point is drawn (the bed's front edge at the bottom).</summary>
    internal Point ToView(double x, double y) { var (s, x0, y1) = View(); return new((x - x0) * s, (y1 - y) * s); }

    internal string? PartAt(Point at)
    {
        var (s, x0, y1) = View();
        double x = at.X / s + x0, y = y1 - at.Y / s;
        // a small part inside a larger one's outline wins
        return parts.Where(p => p.Outline.Length >= 3 && PartSkipDialog.Inside(p.Outline, x, y))
            .OrderBy(p => (p.Outline.Max(o => o.X) - p.Outline.Min(o => o.X)) * (p.Outline.Max(o => o.Y) - p.Outline.Min(o => o.Y))).FirstOrDefault()?.Name;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && PartAt(e.GetPosition(this)) is { } name) { PartClicked?.Invoke(name); e.Handled = true; }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var over = PartAt(e.GetPosition(this)) is { } name && parts.First(p => p.Name == name) is { Skipped: false } && !waiting.Contains(name);
        Cursor = over ? new Cursor(StandardCursorType.Hand) : Cursor.Default;
    }

    public override void Render(DrawingContext context)
    {
        var all = new Rect(Bounds.Size);
        context.DrawRectangle(Plate, new Pen(Edge), all.Deflate(0.5), 4, 4);
        for (var i = 30; i < Size; i += 30)
        {
            Point v = ToView(Left + i, Bottom), h = ToView(Left, Bottom + i);
            context.DrawLine(new Pen(Lines), new(v.X, 1), new(v.X, all.Height - 1));
            context.DrawLine(new Pen(Lines), new(1, h.Y), new(all.Width - 1, h.Y));
        }
        // large parts first, so a small one inside stays visible
        var order = Enumerable.Range(0, parts.Length).Where(i => parts[i].Outline.Length >= 3)
            .OrderByDescending(i => (parts[i].Outline.Max(o => o.X) - parts[i].Outline.Min(o => o.X)) * (parts[i].Outline.Max(o => o.Y) - parts[i].Outline.Min(o => o.Y))).ToList();
        foreach (var i in order)
        {
            var part = parts[i];
            var (fill, edge) = part.Skipped || waiting.Contains(part.Name) ? (SkippedFill, SkippedEdge) : chosen.Contains(part.Name) ? (ChosenFill, ChosenEdge) : (PartFill, PartEdge);
            var shape = new StreamGeometry();
            using (var g = shape.Open())
            {
                g.BeginFigure(ToView(part.Outline[0].X, part.Outline[0].Y), true);
                foreach (var (x, y) in part.Outline.Skip(1)) g.LineTo(ToView(x, y));
                g.EndFigure(true);
            }
            context.DrawGeometry(fill, new Pen(edge, chosen.Contains(part.Name) ? 2 : 1), shape);
        }
        foreach (var i in order)
        {
            var box = parts[i].Outline;
            var text = new FormattedText((i + 1).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface(ShellStyles.SourceFont, weight: FontWeight.SemiBold), 13, Number);
            var centre = ToView((box.Min(o => o.X) + box.Max(o => o.X)) / 2, (box.Min(o => o.Y) + box.Max(o => o.Y)) / 2);
            context.DrawText(text, new(centre.X - text.Width / 2, centre.Y - text.Height / 2));
        }
    }
}
