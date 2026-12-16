using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Application;
using Vela.Contracts;
namespace Vela.Desktop;

/// <summary>The page parts and "Reset preferences". Sizes as Bambu Preferences.cpp: rows start 64 DIP in (headings 48), 24 DIP
/// right padding, a 20 DIP gap and 144 DIP controls.</summary>
internal sealed partial class PreferencesWindow
{
    internal const double HeadingLeft = 48, RowLeft = 64, RowRight = 24, LabelGap = 20, ControlWidth = 144, DualInputWidth = 68;

    internal const string GeneralSettingsTitle = "General Settings", UserSettingsTitle = "User Settings", ThreeDSettingsTitle = "3D Settings",
        MouseSettingsTitle = "Mouse Settings", DeveloperModeTitle = "Developer Mode";
    internal const string TimeFormatLabel = "time format for print progress",
        TimeFormatTip = "Display time in 12-hour format with AM/PM instead of 24-hour format", TwelveHourText = "12-hour", TwentyFourHourText = "24-hour";
    internal const string AutoTransferLabel = "Automatically transfer modified value when switching process and filament presets",
        AutoTransferTip = "After closing, a popup will appear to ask each time";
    internal const string GrabberLabel = "Grabber scale", GrabberTip = "Set grabber size for move,rotate,scale tool.";
    internal const string TooltipOffsetLabel = "Tooltip offset", TooltipOffsetTip = "Set tooltip offset for different mouse size.", ValueRangeText = "Value range";
    internal const string RememberColorSchemeLabel = "Remember last used color scheme",
        RememberColorSchemeTip = "When enabled, the last used color scheme (e.g., Line Type, Speed) will be automatically applied on next startup.";
    internal const string ZoomToMouseLabel = "Zoom to mouse position",
        ZoomToMouseTip = "Zoom in towards the mouse pointer's position in the 3D view, rather than the 2D window center.";
    internal const string ReverseWheelZoomLabel = "Reverse direction of zoom with mouse wheel",
        ReverseWheelZoomTip = "If enabled, reverses the direction of zoom with mouse wheel.";
    internal const string DragToMoveLabel = "Drag with left mouse button to move",
        DragToMoveTip = "If enabled, the left mouse button can move models by dragging; if disabled, the left button only selects or clicks.";
    internal const string RotateSensitivityLabel = "Mouse rotation sensitivity", RotateSensitivityTip = "Set the mouse rotation sensitivity, medium by default.";
    internal const string RecentLabel = "Maximum recent projects", RecentTip = "Maximum count of recent projects";
    internal const string DarkModeLabel = "Enable dark mode";
    internal const string CheckForUpdatesLabel = "Check for new versions after start-up";
    internal const string CheckForUpdatesTip = "Once a day at most, the software looks on GitHub for a newer version and shows a notice when there is one. Nothing is installed without your choice.";
    internal const string ResetPreferencesText = "Reset preferences", ResetTitle = "Reset",
        ResetQuestion = "Are you sure you want to reset all preferences? Changes will take effect after restart.";

    internal static readonly string[] RowTexts =
    [
        GeneralSettingsTitle, UserSettingsTitle, ThreeDSettingsTitle, MouseSettingsTitle, DeveloperModeTitle, TimeFormatLabel, TimeFormatTip, TwelveHourText,
        TwentyFourHourText, AutoTransferLabel, AutoTransferTip, GrabberLabel, GrabberTip, TooltipOffsetLabel, TooltipOffsetTip, ValueRangeText,
        RememberColorSchemeLabel, RememberColorSchemeTip, ZoomToMouseLabel, ZoomToMouseTip, ReverseWheelZoomLabel, ReverseWheelZoomTip, DragToMoveLabel,
        DragToMoveTip, RotateSensitivityLabel, RotateSensitivityTip, RecentLabel, RecentTip, ResetPreferencesText, ResetTitle, ResetQuestion, DarkModeLabel,
    ];

    private static StackPanel Page() => new() { Margin = new Thickness(0, 12, 0, 16), Spacing = 10 };
    private static ScrollViewer Scroll(Control page) => new() { Content = page, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };

    // Bold, 48 DIP in, space above.
    private static TextBlock Heading(string text) => new()
    { Text = LocalText.Get(text), FontWeight = FontWeight.Bold, Margin = new Thickness(HeadingLeft, 10, RowRight, 0) };

    private static Control Indented(Control control) { control.Margin = new Thickness(RowLeft, 0, RowRight, 0); return control; }

    private static TextBlock Wrapped(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 420 };

    // The title takes the room left of the control, a 20 DIP gap, then the control.
    private static Grid Row(string label, string? tip, Control control)
    {
        var title = new TextBlock { Text = LocalText.Get(label), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        if (tip is not null) ToolTip.SetTip(title, Wrapped(tip));
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(RowLeft, 0, RowRight, 0), MinHeight = 24 };
        control.Margin = new Thickness(LabelGap, 0, 0, 0); control.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(title);
        Grid.SetColumn(control, 1); row.Children.Add(control);
        return row;
    }

    /// <summary>The title on the left, the box at the right edge like the other controls. Every labelled box in
    /// <paramref name="panel"/> (nested panels too) becomes such a row; the box keeps its name and events, its title becomes the
    /// TextBlock "&lt;name&gt;Label", and the row shows only while the box does.</summary>
    private static void BoxesRight(Panel panel)
    {
        for (var i = 0; i < panel.Children.Count; i++)
            switch (panel.Children[i])
            {
                case CheckBox { Content: not null } box: panel.Children.RemoveAt(i); panel.Children.Insert(i, BoxRow(box)); break;
                case Panel inner: BoxesRight(inner); break;
            }
    }

    private static Grid BoxRow(CheckBox box)
    {
        var title = box.Content as TextBlock ?? new TextBlock { Text = box.Content?.ToString(), TextWrapping = TextWrapping.Wrap };
        box.Content = null;
        title.Name = box.Name + "Label"; title.VerticalAlignment = VerticalAlignment.Center; title.Background = Brushes.Transparent;
        ToolTip.SetTip(title, ToolTip.GetTip(box));
        title.Tapped += (_, _) => { if (box.IsEffectivelyEnabled) box.IsChecked = box.IsChecked != true; };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = box.Margin, MinHeight = 24 };
        box.Margin = new Thickness(LabelGap, 0, 0, 0); box.VerticalAlignment = VerticalAlignment.Center; box.MinWidth = 0; box.Padding = new Thickness(0);
        row.Bind(IsVisibleProperty, box.GetObservable(IsVisibleProperty));
        row.Children.Add(title);
        Grid.SetColumn(box, 1); row.Children.Add(box);
        return row;
    }

    private static string Failure(KernelResult result) => result.ErrorCode + ": " + result.Message;

    /// <summary>Stored at once, one change at a time; a change that was not stored shows the stored value again.</summary>
    private static CheckBox SwitchRow(string name, string label, string tip, bool value, Func<bool, Task<KernelResult>> store, Func<bool> stored)
    {
        var box = new CheckBox { Name = name, IsChecked = value, Content = new TextBlock { Text = LocalText.Get(label), TextWrapping = TextWrapping.Wrap } };
        ToolTip.SetTip(box, Wrapped(LocalText.Get(tip)));
        var applying = false;
        box.IsCheckedChanged += async (_, _) =>
        {
            if (applying) return;
            applying = true; box.IsEnabled = false;
            try
            {
                var result = await store(box.IsChecked == true);
                if (!result.IsSuccess) { box.IsChecked = stored(); ToolTip.SetTip(box, Failure(result)); }
                else ToolTip.SetTip(box, Wrapped(LocalText.Get(tip)));
            }
            finally { box.IsEnabled = true; applying = false; }
        };
        Indented(box);
        return box;
    }

    private static Grid ChoiceRow(string name, string label, string tip, string[] items, int selected, Func<int, Task<KernelResult>> store, Func<int> stored)
    {
        var box = new ComboBox { Name = name, Width = ControlWidth, ItemsSource = items.Select(x => LocalText.Get(x)).ToArray(), SelectedIndex = Math.Max(0, selected) };
        ToolTip.SetTip(box, Wrapped(LocalText.Get(tip)));
        var applying = false;
        box.SelectionChanged += async (_, _) =>
        {
            if (applying || box.SelectedIndex < 0) return;
            applying = true; box.IsEnabled = false;
            try
            {
                var result = await store(box.SelectedIndex);
                if (!result.IsSuccess) { box.SelectedIndex = Math.Max(0, stored()); ToolTip.SetTip(box, Failure(result)); }
                else ToolTip.SetTip(box, Wrapped(LocalText.Get(tip)));
            }
            finally { box.IsEnabled = true; applying = false; }
        };
        return Row(label, LocalText.Get(tip), box);
    }

    // The tip ends with the range as std::to_string writes floats ("[1.000000,3.500000]").
    private static string RangeTip(string tip, double min, double max) => LocalText.Get(tip) + LocalText.Get(ValueRangeText) + ":["
        + min.ToString("F6", CultureInfo.InvariantCulture) + "," + max.ToString("F6", CultureInfo.InvariantCulture) + "]";

    private static string OneDecimal(double value) => value.ToString("0.0", CultureInfo.InvariantCulture);

    /// <summary>On Enter or leaving the box the leading number (atof) is clamped into the range, stored with one decimal and shown so.</summary>
    private static Grid NumberRow(string name, string label, string tip, double[] values, double min, double max, string[] keys, Func<double[]> stored)
    {
        var inputs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        for (var i = 0; i < keys.Length; i++)
        {
            var index = i;
            var input = new TextBox { Name = keys.Length == 1 ? name : name + (i == 0 ? "X" : "Y"), Width = keys.Length == 1 ? ControlWidth : DualInputWidth,
                Text = OneDecimal(values[i]), MinHeight = 24 };
            ToolTip.SetTip(input, Wrapped(tip));
            var committing = false; string? pending = null;
            async Task Commit()
            {
                // Each commit (Enter, leaving the box) saves the text it was made with, after a save in progress; text typed after it stays as
                // typed until its own commit.
                pending = input.Text ?? "";
                if (committing) return;
                committing = true;
                try
                {
                    while (pending is { } typed)
                    {
                        pending = null;
                        var value = AppPreferences.ClampRange(AppPreferences.LeadingNumber(typed), min, max);
                        var result = await AppPreferences.SetAsync(keys[index], value);
                        ToolTip.SetTip(input, result.IsSuccess ? Wrapped(tip) : Failure(result));
                        if (input.Text == typed) input.Text = OneDecimal(result.IsSuccess ? value : stored()[index]);
                    }
                }
                finally { committing = false; }
            }
            input.KeyDown += async (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; await Commit(); } };
            input.LostFocus += async (_, _) => await Commit();
            inputs.Children.Add(input);
        }
        return Row(label, tip, inputs);
    }

    /// <summary>Digits; stored clamped to 0-999 and the recent list is cut to it at once. Text that is no number is not stored.</summary>
    private Grid RecentRow(int value)
    {
        var input = new TextBox { Name = "PreferenceMaxRecent", Width = ControlWidth, Text = value.ToString(CultureInfo.InvariantCulture), MinHeight = 24 };
        ToolTip.SetTip(input, Wrapped(LocalText.Get(RecentTip)));
        var committing = false; string? pending = null;
        async Task Commit()
        {
            // Each commit (Enter, leaving the box) saves the text it was made with, after a save in progress.
            pending = input.Text ?? "";
            if (committing) return;
            committing = true;
            try
            {
                while (pending is { } typed)
                {
                    pending = null;
                    var stored = AppPreferences.Current.MaxRecent;
                    if (!long.TryParse(typed.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
                    { if (input.Text == typed) input.Text = stored.ToString(CultureInfo.InvariantCulture); continue; }
                    var count = AppPreferences.ClampRecent(parsed);
                    // The list is cut to this limit before any later limit is stored.
                    var result = await AppPreferences.SetAsync(AppPreferences.MaxRecentKey, count, () => new RecentProjectStore(RecentProjectsPath, () => count).Trim());
                    ToolTip.SetTip(input, result.IsSuccess ? Wrapped(LocalText.Get(RecentTip)) : Failure(result));
                    if (input.Text == typed) input.Text = (result.IsSuccess ? count : stored).ToString(CultureInfo.InvariantCulture);
                }
            }
            finally { committing = false; }
        }
        input.KeyDown += async (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; await Commit(); } };
        input.LostFocus += async (_, _) => await Commit();
        return Row(RecentLabel, LocalText.Get(RecentTip), input);
    }

    internal static string RecentProjectsPath => Path.Combine(DataRoot.Root, "recent-projects.json");

    internal bool PreferencesReset { get; private set; }

    // Asks OK / Cancel, then removes the keys in one transaction.
    private async Task ResetPreferencesAsync(Button button)
    {
        var built = BuildResetConfirmation();
        DialogChrome.Apply(built.Window);
        await built.Window.ShowDialog(this);
        if (!await built.Decision) return;
        button.IsEnabled = false;
        try
        {
            var result = await AppPreferences.ResetAsync();
            if (!result.IsSuccess) { ToolTip.SetTip(button, Failure(result)); return; }
            PreferencesReset = true;
            Close();
        }
        finally { button.IsEnabled = true; }
    }

    internal static (Window Window, Task<bool> Decision) BuildResetConfirmation()
    {
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new Window { Title = LocalText.Get(ResetTitle), Name = "PreferenceResetConfirm", Width = 420, SizeToContent = SizeToContent.Height,
            CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = ShellStyles.SourceFont, FontSize = 12 };
        var panel = new StackPanel { Margin = new Thickness(20), Spacing = 18 };
        panel.Children.Add(new TextBlock { Name = "PreferenceResetMessage", TextWrapping = TextWrapping.Wrap, Text = LocalText.Get(ResetQuestion) });
        var ok = new Button { Name = "PreferenceResetOk", Content = LocalText.Get("OK"), IsDefault = true, Padding = new Thickness(14, 4) };
        var cancel = new Button { Name = "PreferenceResetCancel", Content = LocalText.Get("Cancel"), IsCancel = true, Padding = new Thickness(14, 4) };
        ok.Click += (_, _) => { decision.TrySetResult(true); window.Close(); };
        cancel.Click += (_, _) => { decision.TrySetResult(false); window.Close(); };
        window.Closed += (_, _) => decision.TrySetResult(false);
        panel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { ok, cancel } });
        window.Content = panel;
        return (window, decision.Task);
    }
}
