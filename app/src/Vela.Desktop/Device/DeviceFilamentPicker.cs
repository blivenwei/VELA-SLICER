using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Application.Device;
using static Vela.Desktop.Device.DeviceFilamentDialog;

namespace Vela.Desktop.Device;

/// <summary>
/// "选择耗材": two text tabs, "耗材管理" (the user filament presets: search, vendor chips, rows) and "系统配置" (vendors left, that
/// vendor's presets right), Confirm / Close. A click selects a row, a double click selects and confirms.
/// </summary>
internal sealed class DeviceFilamentPicker
{
    private static readonly IBrush RowSelected = ThemePalette.Brush("#EEF8F2"), BrandSelected = ThemePalette.Brush("#F0F0F0"), ChipSelected = ThemePalette.Brush("#DBFDE7"),
        ChipBorder = ThemePalette.Brush("#DCDCDC"), Separator = ThemePalette.Brush("#E6E6E6"), Divider = ThemePalette.Brush("#DCDCDC");
    private readonly TaskCompletionSource<DeviceFilamentChoice?> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly IReadOnlyList<DeviceFilamentChoice> user, system;
    private readonly Button userTab, systemTab;
    private readonly Border userLine = new() { Height = 3 }, systemLine = new() { Height = 3 };
    private readonly Control userPage, systemPage;
    private readonly StackPanel userList = new() { Name = "DeviceFilamentUserList" }, chips = new() { Name = "DeviceFilamentVendorChips", Orientation = Orientation.Horizontal, Spacing = 6 };
    private readonly StackPanel brandList = new() { Name = "DeviceFilamentBrandList" }, typeList = new() { Name = "DeviceFilamentTypeList" };
    private readonly List<string> brands;
    private readonly Dictionary<string, List<DeviceFilamentChoice>> byBrand = new(StringComparer.Ordinal);
    private string chip = "";
    private string brand = "";

    public Window Window { get; }
    public Task<DeviceFilamentChoice?> Result => result.Task;
    public TextBox Search { get; } = new() { Name = "DeviceFilamentSearch", BorderThickness = new Thickness(0), Background = Brushes.Transparent, FontSize = 13, MinHeight = 26, Padding = new Thickness(6, 3) };
    public Button Confirm { get; }
    public Button Close { get; }
    public DeviceFilamentChoice? Checked { get; private set; }
    public int Tab { get; private set; }

    public DeviceFilamentPicker(IReadOnlyList<DeviceFilamentChoice> user, IReadOnlyList<DeviceFilamentChoice> system, DeviceFilamentChoice? current)
    {
        this.user = user; this.system = system;
        Checked = current is null ? null : user.Concat(system).FirstOrDefault(c => c.Name == current.Name);
        Window = new Window
        {
            Name = "DeviceFilamentPicker", Title = LocalText.Get("Select Filament"), Width = 493, Height = 556, MinWidth = 493, MinHeight = 556, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = ShellStyles.SourceFont, FontSize = 13, Background = ShellStyles.Surface, ShowInTaskbar = false,
        };
        Window.Classes.Add(ShellStyles.OwnLook);
        AddButtonStyles(Window);
        Window.Closed += (_, _) => result.TrySetResult(null);
        userTab = TabButton("DeviceFilamentTabUser", LocalText.Get("Filament Manager"));
        systemTab = TabButton("DeviceFilamentTabSystem", LocalText.Get("System presets"));
        userTab.Click += (_, _) => SetTab(0);
        systemTab.Click += (_, _) => SetTab(1);
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(20, 0, 0, 0) };
        tabs.Children.Add(new StackPanel { Children = { userTab, userLine } });
        tabs.Children.Add(new StackPanel { Children = { systemTab, systemLine } });

        // System vendors in the sidebar's upstream order, "Other" last.
        var other = LocalText.Get("Other");
        foreach (var c in system)
        {
            var key = c.Vendor.Length == 0 ? other : c.Vendor;
            if (!byBrand.TryGetValue(key, out var list)) byBrand[key] = list = [];
            list.Add(c);
        }
        var order = MainWindow.UpstreamFilamentOrder(system.Select(c => c.Name), n => system.First(c => c.Name == n).Vendor, n => system.First(c => c.Name == n).Type).ToList();
        foreach (var list in byBrand.Values) list.Sort((a, b) => order.IndexOf(a.Name).CompareTo(order.IndexOf(b.Name)));
        brands = byBrand.Keys.OrderBy(k => k == other ? int.MaxValue : order.IndexOf(byBrand[k][0].Name)).ToList();

        userPage = BuildUserPage();
        systemPage = BuildSystemPage();
        var pages = new Panel { Margin = new Thickness(20, 0), Children = { userPage, systemPage } };
        Confirm = DialogButton("DeviceFilamentPickerConfirm", LocalText.Get("Confirm"), green: true);
        Close = DialogButton("DeviceFilamentPickerClose", LocalText.Get("Close"), green: false);
        Close.IsCancel = true;
        Confirm.Click += (_, _) => Accept();
        Close.Click += (_, _) => Window.Close();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 20, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(12), Children = { Confirm, Close } };
        var top = new StackPanel { Margin = new Thickness(0, 8, 0, 0), Children = { tabs, new Border { Height = 1, Background = Separator } } };
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        Window.Content = new DockPanel { Children = { top, buttons, pages } };
        FillUser();
        SelectBrand(Checked is { User: false } c0 ? (c0.Vendor.Length == 0 ? other : c0.Vendor) : brands.FirstOrDefault() ?? "");
        SetTab(Checked is { User: true } || (Checked is null && system.Count == 0 && user.Count != 0) ? 0 : 1);
    }

    public void SetTab(int tab)
    {
        Tab = tab;
        userPage.IsVisible = tab == 0; systemPage.IsVisible = tab == 1;
        foreach (var (button, line, on) in new[] { (userTab, userLine, tab == 0), (systemTab, systemLine, tab == 1) })
        {
            line.Background = on ? Green : ShellStyles.Surface;
            button.Foreground = on ? Grey900 : Grey700;
        }
    }

    public void Check(string name)
    {
        if (user.Concat(system).FirstOrDefault(c => c.Name == name) is not { } c) return;
        Checked = c;
        FillUser();
        SelectBrand(brand);
    }

    public void Accept()
    {
        result.TrySetResult(Checked);
        Window.Close();
    }

    private Control BuildUserPage()
    {
        var search = new Border
        {
            CornerRadius = new CornerRadius(6), BorderBrush = ThemePalette.Brush("#EEEEEE"), BorderThickness = new Thickness(1), Padding = new Thickness(4, 2), Margin = new Thickness(0, 8, 0, 0),
            Child = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Children = { ShellStyles.Icon("search", 14) } },
        };
        Search.Watermark = LocalText.Get("Search filament");
        Grid.SetColumn(Search, 1); ((Grid)search.Child).Children.Add(Search);
        Search.TextChanged += (_, _) => FillUser();
        var chipRow = new ScrollViewer { HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Margin = new Thickness(0, 6, 0, 0), Height = 34, Content = chips };
        var list = new ScrollViewer { Content = userList, Margin = new Thickness(0, 6, 0, 0) };
        var vendors = user.Select(c => c.Vendor).Where(v => v.Length != 0).Distinct(StringComparer.Ordinal).Order(StringComparer.OrdinalIgnoreCase).Prepend("").ToArray();
        foreach (var v in vendors)
        {
            var b = new Button
            {
                Name = "DeviceFilamentChip_" + (v.Length == 0 ? "All" : v), Content = v.Length == 0 ? LocalText.Get("All") : v, Padding = new Thickness(10, 4), MinHeight = 0, MinWidth = 0,
                CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1), FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Tag = v,
            };
            b.Classes.Add("devfil-chipbar");
            b.Click += (_, _) => { chip = (string)b.Tag!; FillUser(); };
            chips.Children.Add(b);
        }
        var page = new DockPanel { Name = "DeviceFilamentUserPage" };
        DockPanel.SetDock(search, Dock.Top); DockPanel.SetDock(chipRow, Dock.Top);
        page.Children.Add(search); page.Children.Add(chipRow); page.Children.Add(list);
        return page;
    }

    private void FillUser()
    {
        foreach (var b in chips.Children.OfType<Button>())
        {
            bool on = (string)b.Tag! == chip;
            b.Background = on ? ChipSelected : ShellStyles.Surface;
            b.BorderBrush = on ? Green : ChipBorder;
            b.Foreground = on ? Grey900 : Grey800;
        }
        userList.Children.Clear();
        var text = (Search.Text ?? "").Trim();
        var shown = user.Where(c => (chip.Length == 0 || c.Vendor == chip)
            && (text.Length == 0 || c.Name.Contains(text, StringComparison.OrdinalIgnoreCase) || c.Type.Contains(text, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (shown.Length == 0)
        {
            userList.Children.Add(new TextBlock { Name = "DeviceFilamentNoUser", Text = LocalText.Get("No filaments"), Foreground = Grey700, FontSize = 14, Margin = new Thickness(16) });
            return;
        }
        foreach (var c in shown)
        {
            var row = Row("DeviceFilamentUser_" + c.Name, c, 48);
            var lines = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0), Spacing = 2 };
            lines.Children.Add(new TextBlock { Text = c.Name, FontSize = 14, Foreground = Grey900, TextTrimming = TextTrimming.CharacterEllipsis });
            lines.Children.Add(new TextBlock { Text = string.Join(" · ", new[] { c.Vendor, c.Type }.Where(x => x.Length != 0)), FontSize = 13, Foreground = Grey700 });
            row.Content = lines;
            userList.Children.Add(row);
        }
    }

    private Control BuildSystemPage()
    {
        var grid = new Grid { Name = "DeviceFilamentSystemPage", ColumnDefinitions = new ColumnDefinitions("2*,1,3*"), Margin = new Thickness(0, 4) };
        var left = new ScrollViewer { Content = brandList };
        var right = new ScrollViewer { Content = typeList };
        grid.Children.Add(left);
        var line = new Border { Background = Divider, Width = 1 };
        Grid.SetColumn(line, 1); grid.Children.Add(line);
        Grid.SetColumn(right, 2); grid.Children.Add(right);
        if (system.Count == 0)
            typeList.Children.Add(new TextBlock { Name = "DeviceFilamentNoSystem", Text = LocalText.Get("No filaments"), Foreground = Grey700, FontSize = 14, Margin = new Thickness(16) });
        return grid;
    }

    public void SelectBrand(string name)
    {
        brand = name;
        brandList.Children.Clear();
        foreach (var b in brands)
        {
            var row = new Button
            {
                Name = "DeviceFilamentBrand_" + b, MinHeight = 36, Height = 36, Padding = new Thickness(12, 0, 10, 0), CornerRadius = new CornerRadius(0), BorderThickness = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Center,
                Background = b == brand ? BrandSelected : ShellStyles.Surface,
            };
            row.Classes.Add("devfil-row");
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            g.Children.Add(new TextBlock { Text = b, FontSize = 14, Foreground = Grey800, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
            var arrow = ShellStyles.Icon("chip_arrow_right", 16); arrow.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(arrow, 1); g.Children.Add(arrow);
            row.Content = g;
            string pick = b;
            row.Click += (_, _) => SelectBrand(pick);
            brandList.Children.Add(row);
        }
        if (!byBrand.TryGetValue(brand, out var presets)) return;
        typeList.Children.Clear();
        foreach (var c in presets)
        {
            var row = Row("DeviceFilamentSystem_" + c.Name, c, 0);
            row.Content = new TextBlock { Text = c.Name, FontSize = 14, Foreground = Grey900, Margin = new Thickness(8), TextTrimming = TextTrimming.CharacterEllipsis };
            typeList.Children.Add(row);
        }
    }

    private Button Row(string name, DeviceFilamentChoice c, double height)
    {
        var row = new Button
        {
            Name = name, MinHeight = height, Padding = new Thickness(0), CornerRadius = new CornerRadius(0), BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Center,
            Background = c.Name == Checked?.Name ? RowSelected : ShellStyles.Surface,
        };
        row.Classes.Add("devfil-row");
        row.Click += (_, _) => Check(c.Name);
        row.DoubleTapped += (_, _) => { Check(c.Name); Accept(); };
        return row;
    }

    private static Button TabButton(string name, string text)
    {
        var b = new Button
        {
            Name = name, Content = text, FontSize = 14, Padding = new Thickness(16, 10), CornerRadius = new CornerRadius(0), BorderThickness = new Thickness(0),
            Background = ShellStyles.Surface, MinWidth = 0, MinHeight = 0,
        };
        b.Classes.Add("devfil-tab");
        return b;
    }
}
