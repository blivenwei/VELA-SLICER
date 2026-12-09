using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Vela.Application;
using Vela.Contracts;
namespace Vela.Desktop;

/// <summary>The "Links and files" rows of the Other page and the download folder row of the General page: the snapmaker-orca
/// protocol switch with the program that handles it now, the .3mf / .stl switch, the other-slicer link checkboxes with the program
/// that handles each now, and the download folder. Each change is applied at once, one at a time; a change that did not apply
/// shows the stored state again with the code in its tooltip.</summary>
internal sealed partial class PreferencesWindow
{
    internal const string LinksPageTitle = "Links and files";
    internal const string ProtocolLabel = "Open snapmaker-orca:// links with this software";
    internal const string FilesLabel = "Open .3mf and .stl files with this software";
    internal const string OtherLinksLabel = "Also open these links with this software:";
    internal const string HandledByText = "Currently handled by: {0}";
    internal const string DownloadFolderLabel = "Download folder";
    internal const string ChangeFolderText = "Change…";
    internal const string DefaultFolderText = "Default";
    internal const string LinksDevelopmentNote = "This copy runs with a data folder from the command line, VELA_DATA_DIR or the source tree: snapmaker-orca:// links are not registered automatically.";
    internal const string OtherProgramQuestion = "{0} are opened by another program ({1}). Open them with this software instead?";
    internal const string ApplyFailedText = "Not changed (code {0}).";

    private bool shellApplying;

    private void AddDownloadFolderRows(StackPanel page)
    {
        var folder = new TextBlock { Name = "PreferenceDownloadFolder", Text = DownloadFolderSetting.Current, TextWrapping = TextWrapping.Wrap, Foreground = ShellStyles.MutedInk };
        var change = new Button { Name = "PreferenceDownloadFolderChange", Content = LocalText.Get(ChangeFolderText), Classes = { SettingsControls.SmallButton } };
        var reset = new Button { Name = "PreferenceDownloadFolderDefault", Content = LocalText.Get(DefaultFolderText), IsEnabled = DownloadFolderSetting.Chosen is not null,
            Classes = { SettingsControls.SmallButton } };
        async Task Store(string? chosen)
        {
            change.IsEnabled = reset.IsEnabled = false;
            try
            {
                var saved = await DownloadFolderSetting.SetAsync(chosen);
                ToolTip.SetTip(folder, saved.IsSuccess ? null : string.Format(System.Globalization.CultureInfo.CurrentCulture, LocalText.Get(ApplyFailedText), (int)saved.ErrorCode));
            }
            finally { folder.Text = DownloadFolderSetting.Current; change.IsEnabled = true; reset.IsEnabled = DownloadFolderSetting.Chosen is not null; }
        }
        change.Click += async (_, _) =>
        {
            IStorageFolder? start = null;
            try { start = await StorageProvider.TryGetFolderFromPathAsync(DownloadFolderSetting.Current); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
            var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            { Title = LocalText.Get("Choose a download folder"), AllowMultiple = false, SuggestedStartLocation = start });
            if (picked.Count == 1 && picked[0].TryGetLocalPath() is { } path) await Store(path);
        };
        reset.Click += async (_, _) => await Store(null);
        page.Children.Add(Row(DownloadFolderLabel, null, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { change, reset } }));
        page.Children.Add(Indented(folder));
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private void AddShellRows(StackPanel page)
    {
        Shell.ShellSettings settings;
        try { settings = Shell.ShellSettings.ForCurrentUser(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { page.Children.Add(Indented(new TextBlock { Text = ex.Message, TextWrapping = TextWrapping.Wrap })); return; }
        var state = settings.Load();
        page.Children.Add(Heading(LinksPageTitle));
        var links = new StackPanel { Name = "PreferenceLinksPage", Spacing = 12, Margin = new Thickness(RowLeft, 0, RowRight, 0) };
        page.Children.Add(links);
        page = links;
        if (DataRoot.Source is not (DataRootSource.Platform or DataRootSource.Portable))
            page.Children.Add(new TextBlock { Name = "PreferenceLinksDevelopment", Text = LocalText.Get(LinksDevelopmentNote), TextWrapping = TextWrapping.Wrap, Foreground = ShellStyles.MutedInk });
        var protocol = Row("PreferenceProtocol", ProtocolLabel, settings.ProtocolPointsHere());
        var protocolHandler = new TextBlock { Name = "PreferenceProtocolHandler", Foreground = ShellStyles.MutedInk, Margin = new Thickness(28, 0, 0, 0), Text = ProtocolHandlerText(settings) };
        var files = Row("PreferenceFileAssociation", FilesLabel, state.Files && settings.Registry.FilesPointHere());
        var schemes = new List<(string Scheme, CheckBox Box, TextBlock Handler)>();
        void Refresh()
        {
            var now = settings.Load();
            protocol.IsChecked = settings.ProtocolPointsHere();
            protocolHandler.Text = ProtocolHandlerText(settings);
            files.IsChecked = now.Files && settings.Registry.FilesPointHere();
            foreach (var (scheme, box, handler) in schemes)
            {
                box.IsChecked = now.Schemes[scheme] && settings.Registry.ProtocolPointsHere(scheme);
                handler.Text = string.Format(System.Globalization.CultureInfo.CurrentCulture, LocalText.Get(HandledByText), settings.HandlerText(scheme));
            }
        }
        async Task Apply(CheckBox box, Func<bool, Task<KernelResult>> change)
        {
            if (shellApplying) return;
            shellApplying = true;
            var wanted = box.IsChecked == true;
            box.IsEnabled = false;
            try
            {
                var result = await change(wanted);
                ToolTip.SetTip(box, result.IsSuccess ? null : string.Format(System.Globalization.CultureInfo.CurrentCulture, LocalText.Get(ApplyFailedText), (int)result.ErrorCode));
                if (!result.IsSuccess) Vela.Application.Diagnostics.AppLog.Warning("shell", "change refused: " + result.ErrorCode + " " + result.Message);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            { ToolTip.SetTip(box, string.Format(System.Globalization.CultureInfo.CurrentCulture, LocalText.Get(ApplyFailedText), (int)ErrorCode.IoError)); }
            finally { Refresh(); box.IsEnabled = true; shellApplying = false; }
        }
        protocol.IsCheckedChanged += async (_, _) => await Apply(protocol, on => Task.FromResult(settings.SetProtocol(on)));
        files.IsCheckedChanged += async (_, _) => await Apply(files, on => settings.SetFilesAsync(on, other => AskOtherProgram(".3mf / .stl", other)));
        page.Children.Add(new StackPanel { Spacing = 2, Children = { protocol, protocolHandler } });
        page.Children.Add(files);
        page.Children.Add(new TextBlock { Text = LocalText.Get(OtherLinksLabel), Margin = new Thickness(0, 8, 0, 0) });
        foreach (var scheme in SlicerLinks.OtherSchemes)
        {
            var box = new CheckBox { Name = "PreferenceScheme:" + scheme, Content = scheme + "://", IsChecked = state.Schemes[scheme] && settings.Registry.ProtocolPointsHere(scheme) };
            var handler = new TextBlock { Name = "PreferenceSchemeHandler:" + scheme, Foreground = ShellStyles.MutedInk, Margin = new Thickness(28, 0, 0, 0),
                Text = string.Format(System.Globalization.CultureInfo.CurrentCulture, LocalText.Get(HandledByText), settings.HandlerText(scheme)) };
            var key = scheme;
            box.IsCheckedChanged += async (_, _) => await Apply(box, on => Task.FromResult(settings.SetScheme(key, on)));
            schemes.Add((scheme, box, handler));
            page.Children.Add(new StackPanel { Spacing = 2, Children = { box, handler } });
        }

        CheckBox Row(string name, string label, bool value) =>
            new() { Name = name, IsChecked = value, Content = new TextBlock { Text = LocalText.Get(label), TextWrapping = TextWrapping.Wrap } };
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string ProtocolHandlerText(Shell.ShellSettings settings)
    {
        string Line(string handler) => string.Format(System.Globalization.CultureInfo.CurrentCulture, LocalText.Get(HandledByText), handler);
        var first = settings.HandlerText(SlicerLinks.OwnSchemes[0]);
        var text = Line(first);
        foreach (var scheme in SlicerLinks.OwnSchemes.Skip(1))
            if (settings.HandlerText(scheme) is var other && other != first) text += Environment.NewLine + scheme + "://: " + Line(other);
        return text;
    }

    /// <summary>Asks before a registration of another existing program is changed. Closing the window is No.</summary>
    private async Task<bool> AskOtherProgram(string what, string program)
    {
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new Window { Title = ProductBrand.DisplayName, Name = "ShellOtherProgramConfirm", Width = 440, SizeToContent = SizeToContent.Height,
            CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = ShellStyles.SourceFont, FontSize = 12 };
        var panel = new StackPanel { Margin = new Thickness(20), Spacing = 18 };
        panel.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap,
            Text = string.Format(System.Globalization.CultureInfo.CurrentCulture, LocalText.Get(OtherProgramQuestion), what, program) });
        var yes = new Button { Name = "ShellOtherProgramYes", Content = LocalText.Get("Yes"), IsDefault = true, Padding = new Thickness(14, 4) };
        var no = new Button { Name = "ShellOtherProgramNo", Content = LocalText.Get("No"), IsCancel = true, Padding = new Thickness(14, 4) };
        yes.Click += (_, _) => { decision.TrySetResult(true); window.Close(); };
        no.Click += (_, _) => { decision.TrySetResult(false); window.Close(); };
        window.Closed += (_, _) => decision.TrySetResult(false);
        panel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { yes, no } });
        window.Content = panel;
        DialogChrome.Apply(window);
        await window.ShowDialog(this);
        return await decision.Task;
    }
}
