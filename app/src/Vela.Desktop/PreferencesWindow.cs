using Avalonia;
using Avalonia.Controls.Primitives;
using Avalonia.Styling;
using Avalonia.Controls;
using Avalonia.Layout;
using Vela.Localization;
namespace Vela.Desktop;

/// <summary>The four pages of Preferences (General / User / 3D / Other) with "Reset preferences" below; every change is stored at
/// once. Rows this app has that Bambu lacks sit on the nearest page.</summary>
internal sealed partial class PreferencesWindow : Window
{
    private readonly ComboBox languages;
    private bool updating;
    public PreferencesWindow() : this(Vela.Application.NozzleRules.Lix, null) { }
    private readonly List<CheckBox> nozzleRules = [];
    private bool applyingNozzleRule;
    /// <param name="nozzleRuleChanged">Stores and applies one nozzle preference (key, value), false when nothing changed;
    /// null: the rows are read-only.</param>
    /// <param name="rulesSource">The stored rules, read again when a window stored a change (null: never).</param>
    /// <param name="autoGradients">The stored "auto_generate_gradients" preference.</param>
    /// <param name="autoGradientsChanged">Stores it, false when nothing changed; null: the row is read-only.</param>
    /// <param name="physicalFilaments">Physical filaments of the current model or project; above four, turning the preference on
    /// asks first. Null: never asks.</param>
    public PreferencesWindow(Vela.Application.NozzleRules rules, Func<string, bool, Task<bool>>? nozzleRuleChanged, Func<Vela.Application.NozzleRules>? rulesSource = null,
        bool autoGradients = false, Func<bool, Task<bool>>? autoGradientsChanged = null, Func<int>? physicalFilaments = null,
        bool noGcodeWarnings = false, Func<bool, Task<bool>>? noGcodeWarningsChanged = null)
    {
        Title = LocalText.Get("Preferences");
        Width = 640; Height = 640; CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontFamily = ShellStyles.SourceFont; FontSize = ShellStyles.SmallFontSize; // Bambu dialog text size
        var values = AppPreferences.Current;

        // ---- General ----
        var general = Page();
        general.Children.Add(Heading(GeneralSettingsTitle));
        languages = new ComboBox { Name = "PreferenceLanguage", Width = ControlWidth, ItemsSource = LocalText.Current.Languages.Select(x => x.NativeName).ToArray() };
        languages.SelectedIndex = LocalText.Current.Languages.ToList().FindIndex(x => x.Code == LocalText.Current.Language);
        ToolTip.SetTip(languages, LocalText.Get("Language"));
        languages.SelectionChanged += LanguageSelected;
        general.Children.Add(Row("Language", null, languages));
        general.Children.Add(SwitchRow("PreferenceDarkMode", DarkModeLabel, DarkModeLabel, values.DarkMode,
            v => AppPreferences.SetAsync(AppPreferences.DarkModeKey, v), () => AppPreferences.Current.DarkMode));
        general.Children.Add(SwitchRow("PreferenceCheckForUpdates", CheckForUpdatesLabel, CheckForUpdatesTip, values.CheckForUpdates,
            v => AppPreferences.SetAsync(AppPreferences.CheckForUpdatesKey, v), () => AppPreferences.Current.CheckForUpdates));
        AddDownloadFolderRows(general);
        var reduceMotion = new CheckBox { Name = "PreferenceReduceMotion", IsChecked = UiMotionSettings.Reduced,
            Content = new TextBlock { Text = LocalText.Get("Reduce motion"), TextWrapping = Avalonia.Media.TextWrapping.Wrap } };
        var motionSettingUpdating = false;
        reduceMotion.IsCheckedChanged += async (_, _) =>
        {
            if (motionSettingUpdating) return;
            motionSettingUpdating = true;
            reduceMotion.IsEnabled = false;
            try
            {
                var result = await UiMotionSettings.SetReducedAsync(reduceMotion.IsChecked == true);
                if (!result.IsSuccess)
                {
                    reduceMotion.IsChecked = UiMotionSettings.Reduced;
                    ToolTip.SetTip(reduceMotion, result.ErrorCode + ": " + result.Message);
                }
            }
            finally { reduceMotion.IsEnabled = true; motionSettingUpdating = false; }
        };
        general.Children.Add(Indented(reduceMotion));

        // ---- User ----
        var user = Page();
        user.Children.Add(Heading(UserSettingsTitle));
        user.Children.Add(ChoiceRow("PreferenceTimeFormat", TimeFormatLabel, TimeFormatTip, [TwelveHourText, TwentyFourHourText], values.Use12h ? 0 : 1,
            index => AppPreferences.SetAsync(AppPreferences.Use12hKey, index == 0), () => AppPreferences.Current.Use12h ? 0 : 1));
        user.Children.Add(SwitchRow("PreferenceAutoTransfer", AutoTransferLabel, AutoTransferTip, values.AutoTransfer,
            on => AppPreferences.SetAsync(AppPreferences.AutoTransferKey, on), () => AppPreferences.Current.AutoTransfer));
        user.Children.Add(Heading("Preset"));
        user.Children.Add(Indented(NozzleRule("PreferenceFilamentFollowsNozzle", "Filament presets follow the nozzle size",
            "If enabled, each filament gets the preset made for the size of the nozzle that prints it. User presets are kept unless exactly "
            + "one counterpart for the other size exists. Line widths given in percent follow each nozzle.",
            rules.FilamentFollowsNozzle, Vela.Localization.NozzleRulePreferenceStore.FilamentKey, nozzleRuleChanged)));
        user.Children.Add(Indented(NozzleRule("PreferenceProcessFollowsNozzle", "Process speeds and line widths follow the nozzle size",
            "If enabled, an extruder whose nozzle size differs from the printer preset prints with the speeds, accelerations, jerk and line "
            + "widths of the process preset of the same quality as the selected preset made for its size, at the nearest layer height. Walls, "
            + "infill and every other setting stay those of the selected process preset, and values you changed in it are kept on every "
            + "extruder. Values set for one extruder on the Speed or Quality page, and a process preset chosen for an extruder there, apply to that "
            + "extruder whether this is on or off.",
            rules.ProcessFollowsNozzle, Vela.Localization.NozzleRulePreferenceStore.ProcessKey, nozzleRuleChanged)));
        user.Children.Add(Indented(AutoGradientsRow(autoGradients, autoGradientsChanged, physicalFilaments)));
        if (nozzleRuleChanged is not null && rulesSource is not null)
        {
            void Follow(MainWindow _) => ShowRules(rulesSource());
            MainWindow.NozzleRulesStored += Follow;
            Closed += (_, _) => MainWindow.NozzleRulesStored -= Follow;
        }

        // ---- 3D ----
        var view = Page();
        view.Children.Add(Heading(ThreeDSettingsTitle));
        view.Children.Add(NumberRow("PreferenceGrabberSize", GrabberLabel, RangeTip(GrabberTip, AppPreferences.GrabberMinimum, AppPreferences.GrabberMaximum),
            [values.GrabberSize], AppPreferences.GrabberMinimum, AppPreferences.GrabberMaximum, [AppPreferences.GrabberSizeKey], () => [AppPreferences.Current.GrabberSize]));
        view.Children.Add(NumberRow("PreferenceTooltipOffset", TooltipOffsetLabel, RangeTip(TooltipOffsetTip, AppPreferences.TooltipOffsetMinimum, AppPreferences.TooltipOffsetMaximum),
            [values.TooltipOffsetX, values.TooltipOffsetY], AppPreferences.TooltipOffsetMinimum, AppPreferences.TooltipOffsetMaximum,
            [AppPreferences.TooltipOffsetXKey, AppPreferences.TooltipOffsetYKey], () => [AppPreferences.Current.TooltipOffsetX, AppPreferences.Current.TooltipOffsetY]));
        view.Children.Add(SwitchRow("PreferenceRememberColorScheme", RememberColorSchemeLabel, RememberColorSchemeTip, values.RememberColorScheme,
            on => AppPreferences.SetAsync(AppPreferences.RememberColorSchemeKey, on), () => AppPreferences.Current.RememberColorScheme));
        view.Children.Add(Heading(MouseSettingsTitle));
        view.Children.Add(SwitchRow("PreferenceZoomToMouse", ZoomToMouseLabel, ZoomToMouseTip, values.ZoomToMouse,
            on => AppPreferences.SetAsync(AppPreferences.ZoomToMouseKey, on), () => AppPreferences.Current.ZoomToMouse));
        view.Children.Add(SwitchRow("PreferenceReverseWheelZoom", ReverseWheelZoomLabel, ReverseWheelZoomTip, values.ReverseWheelZoom,
            on => AppPreferences.SetAsync(AppPreferences.ReverseWheelZoomKey, on), () => AppPreferences.Current.ReverseWheelZoom));
        view.Children.Add(SwitchRow("PreferenceDragToMove", DragToMoveLabel, DragToMoveTip, values.DragToMove,
            on => AppPreferences.SetAsync(AppPreferences.DragToMoveKey, on), () => AppPreferences.Current.DragToMove));
        view.Children.Add(ChoiceRow("PreferenceRotateSensitivity", RotateSensitivityLabel, RotateSensitivityTip, ["Low", "Medium", "High"],
            Array.IndexOf(AppPreferences.RotateLevels, values.RotateSensitivity),
            index => AppPreferences.SetAsync(AppPreferences.RotateSensitivityKey, AppPreferences.RotateLevels[index]),
            () => Array.IndexOf(AppPreferences.RotateLevels, AppPreferences.Current.RotateSensitivity)));

        // ---- Other ----
        var other = Page();
        other.Children.Add(Heading("Project"));
        other.Children.Add(RecentRow(values.MaxRecent));
        other.Children.Add(Indented(GcodeWarningsRow(noGcodeWarnings, noGcodeWarningsChanged)));
        if (OperatingSystem.IsWindows()) AddShellRows(other);
        other.Children.Add(Heading(DeveloperModeTitle));
        var topReorder = TopInfillReorderRow();
        var decalCommit = DecalCommitCloseRow();
        var filamentPanel = FilamentEditPanelRow();
        var oldTextTool = OldTextToolRow();
        var debug = new CheckBox { Name = "PreferenceDebug", IsChecked = DebugSettings.Enabled,
            Content = new TextBlock { Text = LocalText.Get("Debug mode"), TextWrapping = Avalonia.Media.TextWrapping.Wrap } };
        const string debugTip = "Show 3MF conversion summaries and import reports. Import errors and required confirmations are always shown.";
        ToolTip.SetTip(debug, new TextBlock { Text = LocalText.Get(debugTip), TextWrapping = Avalonia.Media.TextWrapping.Wrap, MaxWidth = 420 });
        var debugSettingUpdating = false;
        debug.IsCheckedChanged += async (_, _) =>
        {
            if (debugSettingUpdating) return;
            debugSettingUpdating = true; debug.IsEnabled = false;
            try
            {
                var result = await DebugSettings.SetEnabledAsync(debug.IsChecked == true);
                if (!result.IsSuccess)
                {
                    debug.IsChecked = DebugSettings.Enabled;
                    ToolTip.SetTip(debug, result.ErrorCode + ": " + result.Message);
                }
                else ToolTip.SetTip(debug, LocalText.Get(debugTip));
            }
            finally { debug.IsEnabled = true; debugSettingUpdating = false; topReorder.IsVisible = DebugSettings.Enabled; decalCommit.IsVisible = DebugSettings.Enabled;
                filamentPanel.IsVisible = DebugSettings.Enabled; oldTextTool.IsVisible = DebugSettings.Enabled; }
        };
        other.Children.Add(new StackPanel { Name = "PreferenceDebugRows", Spacing = 8, Margin = new Thickness(RowLeft, 0, RowRight, 0), Children = { debug, topReorder, decalCommit, filamentPanel, oldTextTool } });
        other.Children.Add(Indented(CliDisabledRow()));

        var tabs = new TabControl { Name = "PreferenceTabs", Items =
        {
            new TabItem { Name = "PreferenceGeneralTab", Header = LocalText.Get("General", "Preference"), Content = Scroll(general) },
            new TabItem { Name = "PreferenceUserTab", Header = LocalText.Get("User", "Preference"), Content = Scroll(user) },
            new TabItem { Name = "Preference3DTab", Header = LocalText.Get("3D", "Preference"), Content = Scroll(view) },
            new TabItem { Name = "PreferenceOtherTab", Header = LocalText.Get("Other", "Preference"), Content = Scroll(other) },
        } };
        // Bambu's page tabs use the row font and are as tall as their text: same size as the rows and headings here, the selection
        // highlight hugging the text.
        tabs.Styles.Add(new Style(x => x.OfType<TabItem>())
        { Setters = { new Setter(TemplatedControl.FontSizeProperty, ShellStyles.SmallFontSize),
            new Setter(Layoutable.MinHeightProperty, 0d), new Setter(TemplatedControl.PaddingProperty, new Thickness(10, 2)) } });
        foreach (var page in new Panel[] { general, user, view, other }) BoxesRight(page);
        AccentTicks(this);
        var reset = new Button { Name = "PreferenceResetPreferences", Content = LocalText.Get(ResetPreferencesText), HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 8, 0, 12), Classes = { SettingsControls.BottomButton } };
        reset.Click += async (_, _) => await ResetPreferencesAsync(reset);
        var root = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        root.Children.Add(tabs);
        Grid.SetRow(reset, 1); root.Children.Add(reset);
        Content = root;
    }

    /// <summary>Bambu's check boxes, drop-down lists and small buttons in the accent colour, as Bambu fills them in its brand colour.</summary>
    internal static void AccentTicks(Window window)
    {
        SettingsControls.Apply(window);
        foreach (var state in new[] { "", "PointerOver", "Pressed" })
        {
            window.Resources["CheckBoxCheckBackgroundFillChecked" + state] = ShellStyles.Accent;
            window.Resources["CheckBoxCheckBackgroundStrokeChecked" + state] = ShellStyles.Accent;
        }
        // SimpleTheme draws the tick with HighlightBrush (blue #086F9E light / #119EDA dark), not the Fluent keys above.
        window.Resources["HighlightBrush"] = ShellStyles.Accent;
    }

    internal void ShowRules(Vela.Application.NozzleRules rules)
    {
        var wasApplying = applyingNozzleRule;
        applyingNozzleRule = true;
        try
        {
            foreach (var row in nozzleRules)
                row.IsChecked = row.Name == "PreferenceProcessFollowsNozzle" ? rules.ProcessFollowsNozzle : rules.FilamentFollowsNozzle;
        }
        finally { applyingNozzleRule = wasApplying; }
    }

    // A change is stored and applied at once, one at a time (both rows wait); a change that did not apply shows the old value again.
    private CheckBox NozzleRule(string name, string label, string tip, bool value, string key, Func<string, bool, Task<bool>>? changed)
    {
        var box = new CheckBox { Name = name, Content = LocalText.Get(label), IsChecked = value, IsEnabled = changed is not null };
        ToolTip.SetTip(box, new TextBlock { Text = LocalText.Get(tip), TextWrapping = Avalonia.Media.TextWrapping.Wrap, MaxWidth = 420 });
        box.IsCheckedChanged += async (_, _) =>
        {
            if (changed is null || applyingNozzleRule) return;
            var wanted = box.IsChecked == true;
            applyingNozzleRule = true;
            foreach (var row in nozzleRules) row.IsEnabled = false;
            try { if (!await changed(key, wanted)) box.IsChecked = !wanted; }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException) { box.IsChecked = !wanted; }
            finally { applyingNozzleRule = false; foreach (var row in nozzleRules) row.IsEnabled = true; }
        };
        nozzleRules.Add(box);
        return box;
    }

    internal const string TopInfillReorderLabel = "Reorder top surface lines (trial)";
    internal const string TopInfillReorderTip = "Prints the top surface lines, and the solid infill right below a top surface, in a "
        + "new order (trial, not yet verified by prints). Only the order of the lines changes. Shown only in debug mode; "
        + "once turned on it stays on for every slice, also after debug mode is turned off, until it is turned off here.";

    // Shown under "Debug mode" only while debug mode is on; the stored value alone decides whether slices reorder, so hiding the row
    // does not turn it off. A change is stored at once, one at a time.
    private CheckBox TopInfillReorderRow()
    {
        var box = new CheckBox { Name = "PreferenceTopInfillReorder", IsChecked = DebugSettings.TopInfillReorder, IsVisible = DebugSettings.Enabled,
            Margin = new Thickness(24, 0, 0, 0),
            Content = new TextBlock { Text = LocalText.Get(TopInfillReorderLabel), TextWrapping = Avalonia.Media.TextWrapping.Wrap } };
        ToolTip.SetTip(box, new TextBlock { Text = LocalText.Get(TopInfillReorderTip), TextWrapping = Avalonia.Media.TextWrapping.Wrap, MaxWidth = 420 });
        var applying = false;
        box.IsCheckedChanged += async (_, _) =>
        {
            if (applying) return;
            applying = true; box.IsEnabled = false;
            try
            {
                var result = await DebugSettings.SetTopInfillReorderAsync(box.IsChecked == true);
                if (!result.IsSuccess)
                {
                    box.IsChecked = DebugSettings.TopInfillReorder;
                    ToolTip.SetTip(box, result.ErrorCode + ": " + result.Message);
                }
            }
            finally { box.IsEnabled = true; applying = false; }
        };
        return box;
    }

    internal const string DecalCommitCloseLabel = "Generate text and shapes when the tool closes";
    internal const string DecalCommitCloseTip = "On: while the text and shapes tool is open, changes are only previewed; the text is generated once "
        + "when the tool closes or another decal is opened. Off: the old way, the text is generated after every pause. Shown only in debug mode; "
        + "the stored value decides also while debug mode is off. A change applies the next time the tool opens.";

    // app.decal_commit, shown under "Debug mode" only while debug mode is on; the stored value alone decides.
    private CheckBox DecalCommitCloseRow()
    {
        var box = new CheckBox { Name = "PreferenceDecalCommitClose", IsChecked = DebugSettings.DecalCommitClose, IsVisible = DebugSettings.Enabled,
            Margin = new Thickness(24, 0, 0, 0),
            Content = new TextBlock { Text = LocalText.Get(DecalCommitCloseLabel), TextWrapping = Avalonia.Media.TextWrapping.Wrap } };
        ToolTip.SetTip(box, new TextBlock { Text = LocalText.Get(DecalCommitCloseTip), TextWrapping = Avalonia.Media.TextWrapping.Wrap, MaxWidth = 420 });
        var applying = false;
        box.IsCheckedChanged += async (_, _) =>
        {
            if (applying) return;
            applying = true; box.IsEnabled = false;
            try
            {
                var result = await DebugSettings.SetDecalCommitCloseAsync(box.IsChecked == true);
                if (!result.IsSuccess)
                {
                    box.IsChecked = DebugSettings.DecalCommitClose;
                    ToolTip.SetTip(box, result.ErrorCode + ": " + result.Message);
                }
            }
            finally { box.IsEnabled = true; applying = false; }
        };
        return box;
    }

    internal const string OldTextToolLabel = "Use the old text tool (text and shapes)";
    internal const string OldTextToolTip = "On: the toolbar's text button and the Text items of the right-click menus open the old text and shapes tool. "
        + "Off (default): they open the text tool. Shown only in debug mode; the stored value decides also while debug mode is off.";

    // app.text_tool: the old text tool stays switchable until the new one is verified.
    private CheckBox OldTextToolRow()
    {
        var box = new CheckBox { Name = "PreferenceOldTextTool", IsChecked = DebugSettings.OldTextTool, IsVisible = DebugSettings.Enabled,
            Margin = new Thickness(24, 0, 0, 0),
            Content = new TextBlock { Text = LocalText.Get(OldTextToolLabel), TextWrapping = Avalonia.Media.TextWrapping.Wrap } };
        ToolTip.SetTip(box, new TextBlock { Text = LocalText.Get(OldTextToolTip), TextWrapping = Avalonia.Media.TextWrapping.Wrap, MaxWidth = 420 });
        var applying = false;
        box.IsCheckedChanged += async (_, _) =>
        {
            if (applying) return;
            applying = true; box.IsEnabled = false;
            try
            {
                var result = await DebugSettings.SetOldTextToolAsync(box.IsChecked == true);
                if (!result.IsSuccess)
                {
                    box.IsChecked = DebugSettings.OldTextTool;
                    ToolTip.SetTip(box, result.ErrorCode + ": " + result.Message);
                }
            }
            finally { box.IsEnabled = true; applying = false; }
        };
        return box;
    }

    internal const string FilamentEditPanelLabel = "Open filament settings in the sidebar (old way)";
    internal const string FilamentEditPanelTip = "On: Edit in a filament's menu opens its settings below the filament list, as before. Off (default): they open "
        + "in their own window. Shown only in debug mode; the stored value decides also while debug mode is off.";

    // The old sidebar panel stays switchable until the settings window is verified (app.filament_edit).
    private CheckBox FilamentEditPanelRow()
    {
        var box = new CheckBox { Name = "PreferenceFilamentEditPanel", IsChecked = DebugSettings.FilamentEditInPanel, IsVisible = DebugSettings.Enabled,
            Margin = new Thickness(24, 0, 0, 0),
            Content = new TextBlock { Text = LocalText.Get(FilamentEditPanelLabel), TextWrapping = Avalonia.Media.TextWrapping.Wrap } };
        ToolTip.SetTip(box, new TextBlock { Text = LocalText.Get(FilamentEditPanelTip), TextWrapping = Avalonia.Media.TextWrapping.Wrap, MaxWidth = 420 });
        var applying = false;
        box.IsCheckedChanged += async (_, _) =>
        {
            if (applying) return;
            applying = true; box.IsEnabled = false;
            try
            {
                var result = await DebugSettings.SetFilamentEditInPanelAsync(box.IsChecked == true);
                if (!result.IsSuccess)
                {
                    box.IsChecked = DebugSettings.FilamentEditInPanel;
                    ToolTip.SetTip(box, result.ErrorCode + ": " + result.Message);
                }
            }
            finally { box.IsEnabled = true; applying = false; }
        };
        return box;
    }

    internal const string CliDisabledLabel = "Disable command-line control (slicer-cli)";
    internal const string CliDisabledTip = "By default the slicer-cli command line on this computer can open files, slice, change settings and take "
        + "screenshots in this app (for automated tests and assistants). Only programs of the same Windows user can connect, never the network. "
        + "Tick this to turn it off. Takes effect the next time the app starts.";

    // On by default; this General row turns it off (app.cli_disabled), from the next start.
    private CheckBox CliDisabledRow()
    {
        var box = new CheckBox { Name = "PreferenceCliDisabled", IsChecked = DebugSettings.CliDisabled,
            Content = new TextBlock { Text = LocalText.Get(CliDisabledLabel), TextWrapping = Avalonia.Media.TextWrapping.Wrap } };
        ToolTip.SetTip(box, new TextBlock { Text = LocalText.Get(CliDisabledTip), TextWrapping = Avalonia.Media.TextWrapping.Wrap, MaxWidth = 420 });
        var applying = false;
        box.IsCheckedChanged += async (_, _) =>
        {
            if (applying) return;
            applying = true; box.IsEnabled = false;
            try
            {
                var result = await DebugSettings.SetCliDisabledAsync(box.IsChecked == true);
                if (!result.IsSuccess)
                {
                    box.IsChecked = DebugSettings.CliDisabled;
                    ToolTip.SetTip(box, result.ErrorCode + ": " + result.Message);
                }
            }
            finally { box.IsEnabled = true; applying = false; }
        };
        return box;
    }

    internal const string AutoGradientsLabel = "Auto-generate mixed gradients";

    // "no_warn_when_modified_gcodes": on, opening a project shows no "Customized Preset" notice. Stored at once; null callback: read-only.
    private CheckBox GcodeWarningsRow(bool value, Func<bool, Task<bool>>? changed)
    {
        var box = new CheckBox { Name = "PreferenceNoGcodeWarnings", Content = LocalText.Get(MainWindow.GcodeWarningsLabel), IsChecked = value, IsEnabled = changed is not null };
        ToolTip.SetTip(box, LocalText.Get(MainWindow.GcodeWarningsLabel));
        var applying = false;
        box.IsCheckedChanged += async (_, _) =>
        {
            if (changed is null || applying) return;
            var wanted = box.IsChecked == true;
            applying = true; box.IsEnabled = false;
            try { if (!await changed(wanted)) box.IsChecked = !wanted; }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException) { box.IsChecked = !wanted; }
            finally { applying = false; box.IsEnabled = true; }
        };
        return box;
    }

    // Lix keeps it in app_config only (no Preferences row); a change is stored at once, an open project keeps the value it was opened
    // with. Off to on with more than four physical filaments asks first.
    private CheckBox AutoGradientsRow(bool value, Func<bool, Task<bool>>? changed, Func<int>? physicalFilaments)
    {
        var box = new CheckBox { Name = "PreferenceAutoGenerateGradients", Content = LocalText.Get(AutoGradientsLabel), IsChecked = value, IsEnabled = changed is not null };
        ToolTip.SetTip(box, new TextBlock { Text = LocalText.Get("If enabled, every pair of physical filaments gets an automatically generated mixed "
            + "filament, and projects saved with such mixed filaments can be opened. An open project keeps this setting until it is opened again."),
            TextWrapping = Avalonia.Media.TextWrapping.Wrap, MaxWidth = 420 });
        var applying = false;
        box.IsCheckedChanged += async (_, _) =>
        {
            if (changed is null || applying) return;
            var wanted = box.IsChecked == true;
            applying = true; box.IsEnabled = false;
            try
            {
                var accepted = true;
                if (wanted && physicalFilaments?.Invoke() is > 4 and var count)
                {
                    var built = BuildAutoGradientsConfirmation(count);
                    DialogChrome.Apply(built.Window);
                    await built.Window.ShowDialog(this);
                    accepted = await built.Decision;
                }
                if (!accepted || !await changed(wanted)) box.IsChecked = !wanted;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException) { box.IsChecked = !wanted; }
            finally { applying = false; box.IsEnabled = true; }
        };
        return box;
    }

    /// <summary>N physical filaments make N(N-1)/2 gradients; Yes is the default. Closing the window is No.</summary>
    internal static (Window Window, Task<bool> Decision) BuildAutoGradientsConfirmation(int physical)
    {
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new Window { Title = LocalText.Get("Auto gradients"), Name = "AutoGradientsConfirm", Width = 420, SizeToContent = SizeToContent.Height,
            CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = ShellStyles.SourceFont, FontSize = 12 };
        var panel = new StackPanel { Margin = new Thickness(20), Spacing = 18 };
        panel.Children.Add(new TextBlock { Name = "AutoGradientsMessage", TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            Text = string.Format(System.Globalization.CultureInfo.CurrentCulture,
                LocalText.Get("Using {0} physical filaments will create {1} auto-generated gradients.\nDo you want to create them now?"),
                physical, physical * (physical - 1) / 2) });
        var yes = new Button { Name = "AutoGradientsYes", Content = LocalText.Get("Yes"), IsDefault = true, Padding = new Thickness(14, 4) };
        var no = new Button { Name = "AutoGradientsNo", Content = LocalText.Get("No"), IsCancel = true, Padding = new Thickness(14, 4) };
        yes.Click += (_, _) => { decision.TrySetResult(true); window.Close(); };
        no.Click += (_, _) => { decision.TrySetResult(false); window.Close(); };
        window.Closed += (_, _) => decision.TrySetResult(false);
        panel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { yes, no } });
        window.Content = panel;
        return (window, decision.Task);
    }

    private async void LanguageSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (updating || languages.SelectedIndex < 0) return;
        var language = LocalText.Current.Languages[languages.SelectedIndex];
        if (language.Code == LocalText.Current.Language) return;
        updating = true; languages.IsEnabled = false;
        try
        {
            // Lix asks to restart (its GUI is rebuilt); this UI follows LocalText.Changed live. The window was built in the old language:
            // the caller reopens it in the new one.
            LocalText.Current.Change(language.Code);
            LanguageChanged = true;
            Close();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException)
        {
            languages.SelectedIndex = LocalText.Current.Languages.ToList().FindIndex(x => x.Code == LocalText.Current.Language);
            var error = new Window { Title = LocalText.Get("Error"), Width = 520, Height = 200, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = new TextBox { Text = ex.Message, IsReadOnly = true, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Margin = new Thickness(20) } };
            DialogChrome.Apply(error);
            await error.ShowDialog(this);
        }
        finally { updating = false; languages.IsEnabled = true; }
    }
    internal bool LanguageChanged { get; private set; }
}
