using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Vela.Application;
using Vela.Application.Tco.Switches;
using Vela.Desktop.Tco;

namespace Vela.Desktop;

/// <summary>A parameter the search can find: its page, its text in the list ("group : name") and its tip ("page : group : name").</summary>
internal sealed record ParameterSearchOption(string Key, string Page, string SourceLabel, string Text, string Tip);
internal sealed record ParameterSearchHit(ParameterSearchOption Option, IReadOnlyList<int> Matches, int Score);

// The search in the process preset (D-UI-033): the magnifier puts a search box in the place of the preset row, a list under it holds
// the parameters of the current visibility mode, and a click shows the parameter on its page: on the object page when it has the
// parameter, else on the global page. The parameter takes the focus and its name flashes.
public sealed partial class MainWindow
{
    internal const string ParameterSearchText = "Search in preset";
    /// <summary>Matches with this score or less are left out.</summary>
    private const int ParameterSearchMinScore = 90;

    private TextBox? parameterSearch;
    private Popup? parameterSearchPopup;
    private StackPanel? parameterSearchList;
    private Grid? parameterSearchRow;
    private bool parameterSearchOpen;
    private Action? endParameterFlash;
    internal IReadOnlyList<ParameterSearchHit> ParameterSearchResults { get; private set; } = [];
    internal Task? ParameterJump { get; private set; }

    /// <summary>The search button and, over the whole preset row while searching, the search box. The box is kept across sidebar rebuilds,
    /// so that typing is not interrupted.</summary>
    private void AddParameterSearch(Grid row, int column)
    {
        var button = Tool("search", ParameterSearchText, enabled: parameterSchema is not null && !closing, size: 16);
        button.Name = "ParameterSearch";
        button.Click += (_, _) => OpenParameterSearch();
        AddAt(row, button, column: column);
        if (parameterSearch is null) CreateParameterSearch();
        var (box, popup) = (parameterSearch!, parameterSearchPopup!);
        box.Watermark = LocalText.Get(ParameterSearchText);
        (box.Parent as Panel)?.Children.Clear();
        var host = new Panel { Name = "ParameterSearchHost", Children = { box, popup } };
        Grid.SetColumnSpan(host, column + 1);
        row.Children.Add(host);
        parameterSearchRow = row;
        ApplyParameterSearchRow();
        if (parameterSearchOpen) Dispatcher.UIThread.Post(() => { if (parameterSearchOpen && !closing) { box.Focus(); ShowParameterSearch(); } });
    }

    private void CreateParameterSearch()
    {
        var box = parameterSearch = new TextBox { Name = "ParameterSearchBox", FontSize = ShellStyles.SidebarFontSize, MinHeight = 26,
            Padding = new Thickness(6, 1), VerticalContentAlignment = VerticalAlignment.Center,
            InnerLeftContent = new ShellIcon("search", 14, null) { Margin = new Thickness(8, 0, 0, 0), IsHitTestVisible = false } };
        var list = parameterSearchList = new StackPanel { Name = "ParameterSearchList" };
        var popup = parameterSearchPopup = new Popup
        {
            Name = "ParameterSearchPopup", PlacementTarget = box, Placement = PlacementMode.BottomEdgeAlignedLeft, IsLightDismissEnabled = true,
            OverlayInputPassThroughElement = box, OverlayDismissEventPassThrough = true, Child = SearchListFrameAround("ParameterSearchFrame", list, 380),
        };
        box.TextChanged += (_, _) => { if (parameterSearchOpen) ShowParameterSearch(); };
        box.KeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; CloseParameterSearch(); } };
        // A click beside the list or another window ends the search; a rebuild of the sidebar does not.
        popup.Closed += (_, _) => { if (!rebuildingSidebar) CloseParameterSearch(); };
    }

    private void ApplyParameterSearchRow()
    {
        if (parameterSearchRow is not { } row) return;
        foreach (var child in row.Children) child.IsVisible = child.Name == "ParameterSearchHost" == parameterSearchOpen;
    }

    internal void OpenParameterSearch()
    {
        if (parameterSearch is not { } box || parameterSchema is null || closing || parameterSearchOpen) return;
        box.Text = "";
        parameterSearchOpen = true;
        ApplyParameterSearchRow();
        parameterSearchRow!.UpdateLayout();
        box.Focus();
        ShowParameterSearch();
    }

    internal void CloseParameterSearch()
    {
        if (!parameterSearchOpen) return;
        parameterSearchOpen = false;
        if (parameterSearchPopup is { } popup) popup.IsOpen = false;
        ApplyParameterSearchRow();
    }

    private void ShowParameterSearch()
    {
        if (parameterSearch is not { } box || parameterSearchPopup is not { } popup || parameterSearchList is not { } list) return;
        ParameterSearchResults = SearchParameters(ParameterSearchOptions(), box.Text ?? "");
        list.Children.Clear();
        foreach (var hit in ParameterSearchResults)
            list.Children.Add(SearchListItem("ParameterSearchItem", hit.Option.Text, SearchRuns(hit.Option.Text, hit.Matches), hit.Option.Tip,
                () => ParameterJump = JumpToParameterAsync(hit.Option)));
        if (popup.Child is Border frame) frame.Width = Math.Max(240, box.Bounds.Width);
        popup.IsOpen = true;
    }

    /// <summary>Everything in the order of the names for an empty text; else the matches, the best first.</summary>
    internal static IReadOnlyList<ParameterSearchHit> SearchParameters(IReadOnlyList<ParameterSearchOption> options, string text)
    {
        text = text.TrimStart();
        if (text.Length == 0) return [.. options.OrderBy(o => o.SourceLabel, StringComparer.Ordinal).Select(o => new ParameterSearchHit(o, [], 0))];
        var hits = new List<ParameterSearchHit>();
        foreach (var option in options)
            if (FuzzyMatcher.Match(text, option.Text, out var score, out var matches) && score > ParameterSearchMinScore) hits.Add(new(option, matches, score));
        return [.. hits.OrderByDescending(h => h.Score).ThenBy(h => h.Option.Text, StringComparer.Ordinal)];
    }

    /// <summary>The rows of the global pages in the current visibility mode.</summary>
    internal IReadOnlyList<ParameterSearchOption> ParameterSearchOptions()
    {
        var found = new List<(string Key, string Page, string Group, string Source, string Label)>();
        var target = processParameterTarget;
        processParameterTarget = null;   // the global pages' rows, also while the object page is shown
        try
        {
            foreach (var page in ParameterPages)
                foreach (var group in page.Groups)
                    foreach (var listed in group.Lines.SelectMany(l => l.Keys))
                        if (IsSwitchRowKey(listed))
                        {
                            var key = listed[1..];
                            if (ModeLevel(SwitchRowMode(key)) <= ParameterMode && TcoSwitchesModel.Snapshot?.Matrix?.Find(key) is { } state && !TcoSwitchMatrix.IsHidden(state))
                                found.Add((key, page.Title, group.Title, TcoSwitchNames.DisplayName(key), TcoSwitchNames.DisplayName(key)));
                        }
                        else foreach (var key in ResolveParameterKeys([listed]))
                                if (parameterSchema!.TryGetValue(key, out var definition) && ParameterLabel(definition) is { Length: > 0 } source)
                                    found.Add((key, page.Title, group.Title, source, LocalText.Get(source)));
        }
        finally { processParameterTarget = target; }
        // The page is named only where group and name are the same on two pages.
        var twice = found.GroupBy(f => (f.Group, f.Source)).Where(g => g.Select(f => f.Page).Distinct().Count() > 1).Select(g => g.Key).ToHashSet();
        return [.. found.Select(f =>
        {
            var (page, group) = (LocalText.Get(f.Page), LocalText.Get(f.Group));
            return new ParameterSearchOption(f.Key, f.Page, f.Source, Path(twice.Contains((f.Group, f.Source)) ? [page, group, f.Label] : [group, f.Label]), Path([page, group, f.Label]));
        })];

        static string Path(string[] parts) => string.Join(" : ", parts.Where((part, i) => i == 0 || part != parts[i - 1]));
    }

    /// <summary>Shows the parameter on its page, gives it the focus and lets its name flash.</summary>
    internal async Task JumpToParameterAsync(ParameterSearchOption option)
    {
        CloseParameterSearch();
        ExpandSection(ProcessSection);
        var row = readonlyPlateObjectsMode ? ShowParameterPage(processObjectDetails, "ObjectParameterTabs", option) : null;
        if (row is null)
        {
            if (readonlyPlateObjectsMode)
            {
                var switched = await SetReadonlyPlateObjectsModeAsync(false);
                if (closing) return;
                if (!switched.IsSuccess) { ReportPresentationError(switched); return; }
            }
            row = ShowParameterPage(sidebar, "ParameterTabs", option);
        }
        if (row is null) return;
        // Once the page is laid out.
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (closing || !row.IsAttachedToVisualTree()) return;
            row.Focus();
            if (row is TextBox box) box.SelectAll();
            var line = row.FindLogicalAncestorOfType<ResponsiveParameterRow>() as Control ?? row;
            line.BringIntoView();
            if (((line as Panel)?.Children[0] is { } name ? name.GetSelfAndLogicalDescendants().OfType<TextBlock>().FirstOrDefault() : null) is { } label) FlashParameterName(label);
        }, DispatcherPriority.Background);
    }

    /// <summary>Selects the parameter's page and returns its box there; null when the tabs do not hold it.</summary>
    private static Control? ShowParameterPage(ILogical? root, string tabsName, ParameterSearchOption option)
    {
        if (root?.GetLogicalDescendants().OfType<TabControl>().FirstOrDefault(t => t.Name == tabsName) is not { } tabs) return null;
        if (tabs.Items.OfType<TabItem>().FirstOrDefault(t => t.Content is StackPanel p && p.Name == "ParameterPage_" + option.Page) is not { IsEnabled: true } tab) return null;
        var before = tabs.SelectedItem;
        tabs.SelectedItem = tab;   // builds the page's rows on the first visit
        var box = ((StackPanel)tab.Content!).GetLogicalDescendants().OfType<Control>().FirstOrDefault(c => IsBoxOf(c.Name, option.Key));
        if (box is null) tabs.SelectedItem = before;
        return box;

        // The temperature table holds one box per filament: "Parameter_nozzle_temperature_1".
        static bool IsBoxOf(string? name, string key) => name is not null && (name == "Parameter_" + key || name == "PlateScoped_" + key || name == "TcoSwitch_" + key
            || name.StartsWith("Parameter_" + key + "_", StringComparison.Ordinal) && name.AsSpan(key.Length + 11).IndexOfAnyExceptInRange('0', '9') < 0);
    }

    /// <summary>The name in the brand colour every other 0.3 s, six times.</summary>
    private void FlashParameterName(TextBlock label)
    {
        endParameterFlash?.Invoke();
        var own = label.Foreground;
        // A changed parameter's name has the brand colour already: it flashes against the plain text colour.
        var plain = ReferenceEquals(own, ModifiedBrush) ? ShellStyles.Ink : own;
        var ticks = 0;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        void End() { timer.Stop(); label.Foreground = own; endParameterFlash = null; }
        timer.Tick += (_, _) => { if (++ticks == 11 || closing) End(); else label.Foreground = ticks % 2 == 0 ? ShellStyles.Accent : plain; };
        endParameterFlash = End;
        label.Foreground = ShellStyles.Accent;
        timer.Start();
    }
}
