using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using static Vela.Desktop.Device.DeviceVisuals;

namespace Vela.Desktop.Device;

public enum DeviceOnline { Online, Busy, Offline }

/// <summary>One printer row of the selector. <see cref="Mine"/>: under "My Device" (set up in this app), otherwise under
/// "Other Device" (found on the network, not set up yet).</summary>
internal sealed record DeviceSelectorEntry(string Key, string Name, string Detail, DeviceOnline State, bool Mine, bool Current = false);

/// <summary>The printer selector of the device page header, after Bambu Studio 2.9.2.62's monitor header and machine list
/// (SideTools.cpp:190-223, SelectMachinePop.cpp:338-362, 599-606): an arrow and the printer name; a click drops the list down
/// under the header: search box, "My Device" with the printers set up here and the two bind entries, "Other Device" with the
/// printers found on the network, and the "Can't find my devices?" link. Pure presentation: the main window fills it
/// (<see cref="Opening"/> then <see cref="SetEntries"/>) and handles the picks.</summary>
internal sealed class DeviceSelector
{
    // Bambu SELECT_MACHINE_POPUP_SIZE 216 x 364, rows 35 high (SelectMachinePop.hpp:68-70)
    internal const double PopupWidth = 216, PopupMaxHeight = 364, RowHeight = 35;
    private static readonly IBrush TitleGrey = ThemePalette.Brush("#939393"), Line = ThemePalette.Brush("#CECECE"), Hover = ShellStyles.AccentSoft;

    private readonly TextBox search = new() { Name = "DeviceSelectorSearch", Watermark = LocalText.Get("Search"), Margin = new Thickness(6, 6, 6, 4), MinHeight = 26, Padding = new Thickness(6, 3), FontSize = 12 };
    private readonly StackPanel mine = new() { Name = "DeviceSelectorMine" }, others = new() { Name = "DeviceSelectorOthers" };
    private readonly TextBlock searching = new() { Name = "DeviceSelectorSearching", Text = LocalText.Get("Looking for printers on the network…"), Foreground = Muted, FontSize = 11, Margin = new Thickness(15, 4), IsVisible = false, TextWrapping = TextWrapping.Wrap };
    /// <summary>Shows "Bind with PIN code" and "Bind with access code" (off: owner 12-08; tests turn it on).</summary>
    internal static bool BindRowsVisible { get; set; }
    private readonly Border accessRow, pinRow, addressRow;
    private IReadOnlyList<DeviceSelectorEntry> entries = [];

    public DeviceSelector()
    {
        NameText = new TextBlock { Name = "DevicePrinterName", FontSize = 15, FontWeight = FontWeight.SemiBold, Foreground = Ink, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        Header = new Button
        {
            Name = "DeviceSelectorHeader", HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0, 2), MinHeight = 0, Cursor = new Cursor(StandardCursorType.Hand),
            Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { ShellStyles.Icon("monitor_printer", 22), ShellStyles.Icon("monitor_arrow", 14), NameText } },
        };
        ToolTip.SetTip(Header, LocalText.Get("Choose the printer"));

        pinRow = ActionRow("DeviceSelectorPin", LocalText.Get("Bind with PIN code"), () => PinClicked?.Invoke(), dim: false);
        ToolTip.SetTip(pinRow, LocalText.Get("Snapmaker U1: bind the printer to your Snapmaker account with the PIN code the printer screen shows"));
        accessRow = ActionRow("DeviceSelectorAccessCode", LocalText.Get("Bind with access code"), () => AccessCodeClicked?.Invoke(), dim: false);
        // Owner 12-08: both bind rows hidden for now (cloud printing isn't done, LAN address is the way in); the flows stay in the code.
        pinRow.IsVisible = BindRowsVisible;
        accessRow.IsVisible = BindRowsVisible;
        addressRow = ActionRow("DeviceSelectorAddress", LocalText.Get("Add by printer address"), () => AddressClicked?.Invoke(), dim: false);
        ToolTip.SetTip(addressRow, LocalText.Get("Snapmaker U1: enter the address the printer screen shows"));
        var help = new Button
        {
            Name = "DeviceSelectorHelp", Content = new TextBlock { Text = LocalText.Get("Can't find my devices?"), Foreground = Accent, TextDecorations = TextDecorations.Underline, FontSize = 12 },
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 6),
            Cursor = new Cursor(StandardCursorType.Hand), MinHeight = 0, Padding = new Thickness(4, 2),
        };

        // Snapmaker account line (D-DEV-004 §3.5): signed out "Sign in to Snapmaker", signed in "Snapmaker account: name"
        AccountText = new TextBlock { Name = "DeviceSelectorAccountText", Foreground = Accent, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
        var account = new Button
        {
            Name = "DeviceSelectorAccount", Content = AccountText, Background = Brushes.Transparent, BorderThickness = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 2, 0, 6), Cursor = new Cursor(StandardCursorType.Hand), MinHeight = 0, Padding = new Thickness(4, 2), MaxWidth = PopupWidth - 12,
        };
        SetAccount(null);

        var list = new StackPanel
        {
            Children =
            {
                Title(LocalText.Get("My Device")), mine, pinRow, accessRow, addressRow,
                Title(LocalText.Get("Other Device")), others, searching, help,
            },
        };
        var scroll = new ScrollViewer { Content = list, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, MaxHeight = PopupMaxHeight - 70 };
        Body = new Border
        {
            Name = "DeviceSelectorPopup", Width = PopupWidth, Background = ShellStyles.Surface, BorderBrush = Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
            BoxShadow = BoxShadows.Parse("0 4 12 0 #33000000"),
            Child = new DockPanel { Children = { Top(search), Bottom(account), scroll } },
        };
        Popup = new Popup
        {
            PlacementTarget = Header, Placement = PlacementMode.BottomEdgeAlignedLeft, VerticalOffset = 2, IsLightDismissEnabled = true, ShouldUseOverlayLayer = true, Child = Body,
        };
        Header.Click += (_, _) =>
        {
            if (Popup.IsOpen) { Popup.IsOpen = false; return; }
            search.Text = "";
            Opening?.Invoke();
            Popup.IsOpen = true;
            search.Focus();
        };
        Popup.Closed += (_, _) => Closed?.Invoke();
        help.Click += (_, _) => { Popup.IsOpen = false; HelpClicked?.Invoke(); };
        account.Click += (_, _) => { Popup.IsOpen = false; AccountClicked?.Invoke(); };
        search.TextChanged += (_, _) => Fill();
        search.KeyDown += (_, e) => { if (e.Key == Key.Escape) { Popup.IsOpen = false; e.Handled = true; } };
    }

    private static Control Top(Control c) { DockPanel.SetDock(c, Dock.Top); return c; }
    private static Control Bottom(Control c) { DockPanel.SetDock(c, Dock.Bottom); return c; }

    public Button Header { get; }
    public TextBlock NameText { get; }
    public Popup Popup { get; }
    public Border Body { get; }
    public bool IsOpen => Popup.IsOpen;
    public IReadOnlyList<DeviceSelectorEntry> Entries => entries;

    /// <summary>About to drop down: the main window refreshes the entries and starts looking for printers on the network.</summary>
    public event Action? Opening;
    public event Action? Closed;
    public event Action<DeviceSelectorEntry>? EntryChosen;
    public event Action? PinClicked, AccessCodeClicked, AddressClicked, HelpClicked, AccountClicked;

    public TextBlock AccountText { get; }

    /// <summary>The account line: <paramref name="name"/> null when signed out.</summary>
    public void SetAccount(string? name) =>
        AccountText.Text = name is null ? LocalText.Get("Sign in to Snapmaker") : string.Format(System.Globalization.CultureInfo.CurrentCulture, LocalText.Get("Snapmaker account: {0}"), name);

    public void SetHeader(string name, string? tip)
    {
        NameText.Text = name;
        ToolTip.SetTip(NameText, tip);
    }

    public void SetEntries(IReadOnlyList<DeviceSelectorEntry> list)
    {
        entries = list;
        if (Popup.IsOpen) Fill();
    }

    public void SetSearching(bool on) => searching.IsVisible = on;

    /// <summary>"Bind with access code" needs the Bambu LAN plugin; without it the row is dimmed and says so.</summary>
    public void SetAccessCodeAvailable(bool available)
    {
        accessRow.Opacity = available ? 1 : 0.45;
        accessRow.Tag = available;
        ToolTip.SetTip(accessRow, available ? LocalText.Get("Bambu Lab printers on this network: connect with the access code the printer screen shows")
            : LocalText.Get("Needs the Bambu LAN plugin. Turn it on in the plugin manager."));
    }

    internal bool AccessCodeAvailable => accessRow.Tag is true;

    /// <summary>Search like Bambu's search_for_printer: the name (here also the address) contains the text, case ignored.</summary>
    internal static bool Matches(DeviceSelectorEntry e, string? text) =>
        string.IsNullOrWhiteSpace(text) || e.Name.Contains(text.Trim(), StringComparison.CurrentCultureIgnoreCase) || e.Detail.Contains(text.Trim(), StringComparison.CurrentCultureIgnoreCase);

    private void Fill()
    {
        mine.Children.Clear(); others.Children.Clear();
        var text = search.Text;
        // Bambu sorts "My Device" by name (SelectMachinePop.cpp:645-650)
        foreach (var e in entries.Where(e => e.Mine && Matches(e, text)).OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)) mine.Children.Add(Row(e));
        foreach (var e in entries.Where(e => !e.Mine && Matches(e, text))) others.Children.Add(Row(e));
    }

    private Control Title(string text)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Height = RowHeight - 7, Margin = new Thickness(15, 2, 10, 0) };
        grid.Children.Add(new TextBlock { Text = text, Foreground = TitleGrey, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
        var line = new Border { Height = 1, Background = Line, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
        Grid.SetColumn(line, 1); grid.Children.Add(line);
        return grid;
    }

    private Border Row(DeviceSelectorEntry e)
    {
        var dot = new Ellipse
        {
            Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center,
            Fill = e.State switch { DeviceOnline.Online => GreenText, DeviceOnline.Busy => AmberBorder, _ => ThemePalette.Brush("#C4C8C8") },
        };
        var name = new TextBlock { Text = e.Name, Foreground = Ink, FontSize = 13, FontWeight = e.Current ? FontWeight.SemiBold : FontWeight.Normal, TextTrimming = TextTrimming.CharacterEllipsis };
        var detail = new TextBlock { Text = e.Detail, Foreground = Muted, FontSize = 10, TextTrimming = TextTrimming.CharacterEllipsis, IsVisible = e.Detail.Length > 0 };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8 };
        grid.Children.Add(dot);
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { name, detail } };
        Grid.SetColumn(texts, 1); grid.Children.Add(texts);
        var row = new Border
        {
            Name = "DeviceSelectorRow_" + e.Key, MinHeight = RowHeight, Padding = new Thickness(15, 3, 10, 3), Background = e.Current ? Selected : Brushes.Transparent,
            BorderBrush = Brushes.Transparent, BorderThickness = new Thickness(1), Child = grid, Cursor = new Cursor(StandardCursorType.Hand), Tag = e,
        };
        ToolTip.SetTip(row, LocalText.Get(e.State switch { DeviceOnline.Online => "Online", DeviceOnline.Busy => "Busy", _ => "Offline" }));
        Hoverable(row, e.Current ? Selected : Brushes.Transparent);
        row.PointerReleased += (_, args) =>
        {
            if (args.InitialPressMouseButton != MouseButton.Left) return;
            Popup.IsOpen = false;
            EntryChosen?.Invoke(e);
        };
        return row;
    }

    /// <summary>Picks a printer row as a click would (tests, CLI).</summary>
    internal void Choose(DeviceSelectorEntry e) { Popup.IsOpen = false; EntryChosen?.Invoke(e); }

    internal void ClickPin() { Popup.IsOpen = false; PinClicked?.Invoke(); }
    internal void ClickAccount() { Popup.IsOpen = false; AccountClicked?.Invoke(); }
    internal void ClickAccessCode() { if (AccessCodeAvailable) { Popup.IsOpen = false; AccessCodeClicked?.Invoke(); } }
    internal void ClickAddress() { Popup.IsOpen = false; AddressClicked?.Invoke(); }

    /// <summary>The "+ text" rows (Bambu PinCodePanel: "+" icon at 12, text at 28, brand-colour frame on hover; SelectMachinePop.cpp:1029-1065;
    /// the "+" is a glyph here so it follows the dark theme).</summary>
    private Border ActionRow(string name, string text, Action click, bool dim)
    {
        var row = new Border
        {
            Name = name, Height = RowHeight, Padding = new Thickness(12, 0, 10, 0), Background = Brushes.Transparent, BorderBrush = Brushes.Transparent, BorderThickness = new Thickness(1),
            Cursor = new Cursor(StandardCursorType.Hand), Opacity = dim ? 0.45 : 1, Tag = !dim,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center,
                Children = { new TextBlock { Text = "+", Foreground = Ink, FontSize = 15, FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center }, new TextBlock { Text = text, Foreground = Ink, FontSize = 13, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center } },
            },
        };
        Hoverable(row, Brushes.Transparent);
        row.PointerReleased += (_, args) =>
        {
            if (args.InitialPressMouseButton != MouseButton.Left) return;
            if (ReferenceEquals(row, accessRow) && !AccessCodeAvailable) return;
            Popup.IsOpen = false;
            click();
        };
        return row;
    }

    private static void Hoverable(Border row, IBrush rest)
    {
        row.PointerEntered += (_, _) => { row.BorderBrush = Accent; row.Background = Hover; };
        row.PointerExited += (_, _) => { row.BorderBrush = Brushes.Transparent; row.Background = rest; };
    }
}
