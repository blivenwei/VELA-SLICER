using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Vela.Application;
using Vela.Contracts;
namespace Vela.Desktop;

// Process preset row: system + user process presets of the printer, save / rename / delete of user presets. Texts are original Orca msgids.
public sealed partial class MainWindow
{
    internal sealed record PresetNameChoice(string Name);
    internal Func<string, Task<KernelResult<UserPresetList>>>? UserPresetSource
    { get => userPresetSource; set { userPresetSource = value; userPresets = null; userPresetsVendor = null; userPresetListFailed = false; userPresetGeneration++; } }
    /// <summary>save / rename / delete (op, name, new name, overwrite); tests substitute it (default: the EditorSession commands).</summary>
    internal Func<string, string, string?, bool, Task<KernelResult>>? UserPresetCommander { get; set; }
    internal Func<PresetSelection, Task<KernelResult>>? ProcessPresetSelector { get; set; }
    internal Func<string, string, IReadOnlyCollection<string>, Task<PresetNameChoice?>>? PresetNamePrompt { get; set; }
    internal Task? UserPresetOperation { get; private set; }
    internal Task? UserPresetLoad => userPresetLoad;
    private Func<string, Task<KernelResult<UserPresetList>>>? userPresetSource;
    private UserPresetList? userPresets;
    private string? userPresetsVendor;
    private Task? userPresetLoad;
    private int userPresetGeneration;
    /// <summary>The last user preset list failed: the retry a rebuild starts is not waited for, rows use the catalog meanwhile.</summary>
    private bool userPresetListFailed;

    private void EnsureUserPresets(SceneSnapshot snapshot)
    {
        var vendor = CatalogVendor(snapshot);
        if (closing || userPresetLoad is { IsCompleted: false } || (userPresetsVendor == vendor && userPresets is not null)) return;
        userPresetsVendor = vendor;
        userPresetLoad = LoadUserPresetsAsync(vendor);
    }

    private async Task LoadUserPresetsAsync(string vendor)
    {
        var generation = userPresetGeneration;
        KernelResult<UserPresetList> result;
        try { result = await (UserPresetSource ?? (v => editor.GetUserPresetsAsync(v)))(vendor); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { result = new(ErrorCode.WorkerExited, null, ex.Message); }
        if (closing || generation != userPresetGeneration) return;
        // A failed list (old engine, Busy) keeps the row on system presets; the first failure rebuilds once, the next rebuild retries.
        if (result.IsSuccess) { userPresets = result.Value; userPresetListFailed = false; PostRefreshScene(); }
        else { userPresetsVendor = null; if (!userPresetListFailed) { userPresetListFailed = true; PostRefreshScene(); } }
    }

    private void ReloadUserPresets() { userPresets = null; userPresetsVendor = null; userPresetListFailed = false; userPresetGeneration++; }

    private UserPresetEntry? UserPreset(string? name) => name is null ? null : userPresets?.Processes.FirstOrDefault(x => x.Name == name);

    /// <summary>The user process <paramref name="name"/> when it is standalone (no system parent).</summary>
    private UserPresetEntry? StandaloneProcess(string? name) => UserPreset(name) is { Inherits.Length: 0 } p ? p : null;

    /// <summary>Where the selection goes while the selected user preset is renamed or deleted: its system parent, or for a standalone
    /// preset another compatible process; null when there is none.</summary>
    private string? ParkingProcess(UserPresetEntry preset, string printer) => preset.Inherits.Length != 0 ? preset.Inherits
        : (presetCatalog?.Processes.Where(p => p.CompatibleWith(printer)).Select(p => p.Name).OrderBy(x => x, StringComparer.OrdinalIgnoreCase) ?? Enumerable.Empty<string>())
            .Concat(UserProcessesFor(printer)).FirstOrDefault(n => n != preset.Name);

    private async Task<KernelResult?> ParkSelection(UserPresetEntry preset)
    {
        if (editor.Document.Snapshot().Presets?.Request is not { } request || request.Process != preset.Name) return null;
        if (ParkingProcess(preset, request.Printer) is not { } parking)
            return new(ErrorCode.InvalidArgument, "Select another process preset before renaming or deleting \"" + preset.Name + "\".");
        return await SelectProcess(parking) is { IsSuccess: false } failed ? failed : null;
    }

    /// <summary>Standalone user processes (no system parent, e.g. cloned for a created printer) that list <paramref name="printer"/> in compatible_printers.</summary>
    private IReadOnlyList<string> UserProcessesFor(string printer) =>
        userPresets?.Processes.Where(p => p.Inherits.Length == 0 && p.CompatiblePrinters.Contains(printer)).Select(p => p.Name)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray() ?? [];

    private Control CreateProcessPresetRow(SceneSnapshot snapshot)
    {
        EnsureUserPresets(snapshot);
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,28,28,28"), Margin = new Thickness(0, 2), Name = "ProcessPresetRow" };
        var request = snapshot.Presets?.Request;
        var loaded = configuration.ValueKind == System.Text.Json.JsonValueKind.Object && configuration.EnumerateObject().Any();
        var current = UserPreset(request?.Process);
        var processEdited = CurrentPresetEdits(snapshot).Process;   // "* name"
        if (snapshot.ProjectAuthority is null && request is not null && presetCatalog is not null)
            row.Children.Add(BuildProcessPresetSelector(request.Printer, request.Process, processEdited, project: false));
        // A complete project switches its process through project-process-preset when the engine serves it.
        else if (snapshot.ProjectAuthority is not null && presetCatalog is not null && ProjectProcessEditable
            && CurrentPrinterName(snapshot) is { } projectPrinter && Config("print_settings_id") is { Length: > 0 } projectProcess)
            row.Children.Add(BuildProcessPresetSelector(projectPrinter, projectProcess, processEdited, project: true));
        else row.Children.Add(new TextBox { Text = ModifiedLabel(Config("print_settings_id"), processEdited && Config("print_settings_id").Length != 0), IsReadOnly = true, Name = "ProcessPresetName" });
        row.Children[0].Margin = new Thickness(0, 0, 6, 0);
        var save = Tool("save", "Save preset", enabled: loaded && !busy && !closing, size: 16); save.Name = "SavePreset";
        save.Click += (_, _) => { if (!busy && !closing) UserPresetOperation = SavePresetAsync(); };
        AddAt(row, save, column: 1);
        var renamable = snapshot.ProjectAuthority is null && current is not null && !busy && !closing;
        var rename = new MenuItem { Header = LocalText.Get("Rename"), Name = "RenamePreset", IsEnabled = renamable };
        rename.Click += (_, _) => { if (renamable) UserPresetOperation = RenamePresetAsync(current!.Name); };
        var delete = new MenuItem { Header = LocalText.Get("Delete preset"), Name = "DeletePreset", IsEnabled = renamable };
        delete.Click += (_, _) => { if (!busy && !closing && current is not null) UserPresetOperation = DeletePresetAsync(current); };
        save.ContextMenu = new ContextMenu { ItemsSource = new[] { rename, delete } };
        var copy = Tool("ui_copy", "Save preset as", enabled: loaded && !busy && !closing, size: 16); copy.Name = "SavePresetAs";
        copy.Click += (_, _) => { if (!busy && !closing) UserPresetOperation = SavePresetAsync(saveAs: true); };
        AddAt(row, copy, column: 2);
        AddAt(row, Tool("search", "Search", size: 16), column: 3);
        return row;
    }

    // System presets compatible with the printer, and the user presets whose parent is one of them; opening the box shows the
    // grouped menu (user / system presets, the current one ticked). Incompatible processes are not listed (as the original;
    // upstream lists them only with show_unsupported_presets, default off).
    private ComboBox BuildProcessPresetSelector(string printer, string process, bool edited, bool project)
    {
        var system = presetCatalog!.Processes.Where(p => p.CompatibleWith(printer))
            .Select(p => p.Name).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        var standalone = UserProcessesFor(printer);
        var user = userPresets?.Processes.Where(p => system.Contains(p.Inherits) || standalone.Contains(p.Name)).Select(p => p.Name).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList() ?? [];
        var items = new List<ComboBoxItem>();
        ComboBoxItem Header(string text) => new() { Content = LocalText.Get(text), IsEnabled = false, FontSize = 11, Foreground = Brushes.Gray };
        if (user.Count != 0) { items.Add(Header("User presets")); items.AddRange(user.Select(n => new ComboBoxItem { Content = n, Tag = n, Name = "UserPreset_" + n })); }
        items.Add(Header("System presets"));
        items.AddRange(system.Select(n => new ComboBoxItem { Content = n, Tag = n }));
        if (!items.Any(x => (string?)x.Tag == process)) items.Insert(0, new ComboBoxItem { Content = process, Tag = process });
        if (edited) items.First(x => (string?)x.Tag == process).Content = ModifiedLabel(process, true);
        var enabled = !busy && !closing && (!project || ParameterReadOnlyReason(editor.Document.Snapshot()) is null);
        var box = new ComboBox { Name = "ProcessPreset", ItemsSource = items, SelectedItem = items.First(x => (string?)x.Tag == process),
            HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 26, MaxDropDownHeight = 420, IsEnabled = enabled };
        ToolTip.SetTip(box, process);
        box.SelectionChanged += (_, _) =>
        {
            if (rebuildingSidebar || busy || box.SelectedItem is not ComboBoxItem { Tag: string name } || name == process) return;
            UserPresetOperation = project ? SelectProjectProcessAsync(name) : SelectProcessAsync(name);
        };
        AttachPresetMenu(box, () => BuildPresetMenu(ProcessMenuEntries(user, system, process), process, e =>
        {
            if (e.Preset is { } name && items.FirstOrDefault(x => (string?)x.Tag == name) is { } item) box.SelectedItem = item;
        }, "ProcessMenu"));
        return box;
    }

    private async Task<KernelResult> SelectProcess(string name)
    {
        var request = editor.Document.Snapshot().Presets?.Request;
        if (request is null) return new(ErrorCode.InvalidArgument, "No printer is selected.");
        var selection = request with { Process = name, UserPresetDirectory = UserPreset(name) is null ? null : editor.UserPresetDirectory };
        return await (ProcessPresetSelector ?? (s => editor.SelectPresetsAsync(s)))(selection);
    }

    private Task<KernelResult> PresetCommand(string op, string name, string? newName = null, bool overwrite = false) =>
        (UserPresetCommander ?? ((o, n, renamed, replace) => o switch
        {
            "save" => editor.SaveUserPresetAsync(n, replace, StandaloneProcess(editor.Document.Snapshot().Presets?.Request.Process)?.Name),
            "rename" => editor.RenameUserPresetAsync(n, renamed!),
            _ => editor.DeleteUserPresetAsync(n)
        }))(op, name, newName, overwrite);

    private Task<PresetNameChoice?> PromptPresetName(string title, string initial) =>
        (PresetNamePrompt ?? ((t, i, existing) => ShowPresetNameDialog(t, i, existing)))(title, initial, userPresets?.Processes.Select(x => x.Name).ToArray() ?? []);

    private async Task SelectProcessAsync(string name) => await RunPresetStep(async () => await SelectProcess(name));

    private async Task SavePresetAsync(bool saveAs = false)
    {
        await RunPresetStep(async () =>
        {
            var snapshot = editor.Document.Snapshot();
            var current = saveAs ? "" : UserPreset(snapshot.Presets?.Request.Process)?.Name ?? "";
            if (await PromptPresetName(LocalText.Get("Save preset"), current) is not { } choice) return new(ErrorCode.Success);
            var overwrite = UserPreset(choice.Name) is not null;
            if (overwrite && !await Confirm(LocalText.Get("Save preset"),
                LocalText.Get("Preset \"%1%\" already exists.").Replace("%1%", choice.Name) + "\n" + LocalText.Get("File already exists. Overwrite?")))
                return new(ErrorCode.Success);
            var saved = await PresetCommand("save", choice.Name, overwrite: overwrite);
            if (!saved.IsSuccess) return saved;
            ReloadUserPresets();
            await LoadUserPresetsAsync(CatalogVendor(snapshot));
            // Model mode: the saved preset becomes the current process (its values are the current values).
            return snapshot.ProjectAuthority is null && snapshot.Presets is not null ? await SelectProcess(choice.Name) : saved;
        });
    }

    private async Task RenamePresetAsync(string name)
    {
        await RunPresetStep(async () =>
        {
            if (await PromptPresetName(LocalText.Get("Rename"), name) is not { } choice || choice.Name == name) return new(ErrorCode.Success);
            if (UserPreset(choice.Name) is not null) return new(ErrorCode.InvalidArgument, LocalText.Get("The name is the same as another existing preset name"));
            // The selected preset is replayed by name: move the selection to its parent, rename, then select the new name.
            var selected = editor.Document.Snapshot().Presets?.Request.Process == name;
            if (await ParkSelection(UserPreset(name)!) is { } parked) return parked;
            var renamed = await PresetCommand("rename", name, choice.Name);
            ReloadUserPresets();
            await LoadUserPresetsAsync(CatalogVendor(editor.Document.Snapshot()));
            return renamed.IsSuccess && selected ? await SelectProcess(choice.Name) : renamed;
        });
    }

    private async Task DeletePresetAsync(UserPresetEntry preset)
    {
        await RunPresetStep(async () =>
        {
            if (!await Confirm(LocalText.Get("Delete preset"), LocalText.Get("Are you sure to delete the selected preset?") + "\n" + preset.Name))
                return new(ErrorCode.Success);
            if (await ParkSelection(preset) is { } parked) return parked;
            var deleted = await PresetCommand("delete", preset.Name);
            ReloadUserPresets();
            await LoadUserPresetsAsync(CatalogVendor(editor.Document.Snapshot()));
            return deleted;
        });
    }

    private async Task RunPresetStep(Func<Task<KernelResult>> step)
    {
        busy = true; UpdateAvailability();
        KernelResult result;
        try { result = await step(); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { result = new(ErrorCode.WorkerExited, ex.Message); }
        if (closing) return;
        busy = false;
        status.Text = result.IsSuccess ? "" : result.ErrorCode + (string.IsNullOrWhiteSpace(result.Message) ? "" : ": " + result.Message);
        RefreshScene();
    }

    private async Task<PresetNameChoice?> ShowPresetNameDialog(string title, string initial, IReadOnlyCollection<string> existing,
        string label = "Print preset name", string? note = null)
    {
        var dialog = BuildPresetNameDialog(title, initial, existing, label, note);
        await ShowWorkspaceDialogAsync(dialog.Window);
        return dialog.Result.Task.IsCompleted ? dialog.Result.Task.Result : null;
    }

    internal sealed record PresetNameDialog(Window Window, TextBox Name, TaskCompletionSource<PresetNameChoice?> Result);

    /// <summary>Name prompt of "save preset" / "rename": the name box, a duplicate notice, OK and Cancel.</summary>
    internal static PresetNameDialog BuildPresetNameDialog(string title, string initial, IReadOnlyCollection<string> existing,
        string label = "Print preset name", string? note = null)
    {
        var result = new TaskCompletionSource<PresetNameChoice?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new Window { Title = title, Width = 460, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = ShellStyles.SourceFont, Name = "PresetNameDialog" };
        var content = new StackPanel { Margin = new Thickness(20), Spacing = 10 };
        content.Children.Add(new TextBlock { Text = LocalText.Get(label), FontWeight = FontWeight.SemiBold });
        var name = new TextBox { Text = initial, Name = "PresetNameBox", MinHeight = 28 };
        content.Children.Add(name);
        var notice = new TextBlock { Foreground = ModifiedBrush, TextWrapping = TextWrapping.Wrap, FontSize = 11, Name = "PresetNameNotice" };
        content.Children.Add(notice);
        // other slots that select the preset take its new values too
        if (note is not null) content.Children.Add(new TextBlock { Text = note, Foreground = ShellStyles.MutedInk, TextWrapping = TextWrapping.Wrap,
            FontSize = 11, Name = "PresetNameNote" });
        var buttons = ShellStyles.DialogButtonRow(8);
        var ok = new Button { Content = LocalText.Get("OK"), Name = "PresetNameOk", Padding = new Thickness(14, 3), IsDefault = true };
        var cancel = new Button { Content = LocalText.Get("Cancel"), Name = "PresetNameCancel", Padding = new Thickness(14, 3) };
        void Update()
        {
            var text = (name.Text ?? "").Trim();
            ok.IsEnabled = text.Length != 0;
            notice.Text = text.Length == 0 ? LocalText.Get("Name can't be empty.")
                : existing.Contains(text) ? LocalText.Get("Preset \"%1%\" already exists.").Replace("%1%", text) : "";
        }
        name.TextChanged += (_, _) => Update();
        name.KeyDown += (_, e) => { if (e.Key == Key.Enter && ok.IsEnabled) { e.Handled = true; result.TrySetResult(new((name.Text ?? "").Trim())); window.Close(); } };
        ok.Click += (_, _) => { result.TrySetResult(new((name.Text ?? "").Trim())); window.Close(); };
        cancel.Click += (_, _) => { result.TrySetResult(null); window.Close(); };
        window.Closed += (_, _) => result.TrySetResult(null);
        buttons.Children.Add(ok); buttons.Children.Add(cancel);
        content.Children.Add(buttons);
        window.Content = content;
        Update();
        return new(window, name, result);
    }
}
