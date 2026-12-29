using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Vela.Application;
using Vela.Contracts;
using Vela.Desktop.ContextMenus;

namespace Vela.Desktop;

// The object menu's five "Add ..." submenus and the part menus' Change type. The commands are EditorSession's: one undo step
// each, the engine places the volume and checks the rules again. Each runs on the centred busy card with Cancel, one at a time.
public sealed partial class MainWindow
{
    /// <summary>Test seams: the Load... file dialog (default: the Add Models dialog, several files) and the Change type dialog
    /// (returns the chosen index, null on Cancel).</summary>
    internal Func<Task<IReadOnlyList<string>?>>? VolumeFilesPicker { get; set; }
    internal Func<IReadOnlyList<string>, int, Task<int?>>? VolumeTypePrompt { get; set; }
    /// <summary>Test seams: the engine's add of a primitive and of model files as volumes (object, instance, type, shape or paths;
    /// default: the editor's <see cref="EditorSession.AddPrimitiveVolumeAsync"/> and <see cref="EditorSession.AddVolumesFromFilesAsync"/>).</summary>
    internal Func<int, int, VolumeType, string, CancellationToken, Task<KernelResult>>? PrimitiveVolumeAdder { get; set; }
    internal Func<int, int, VolumeType, IReadOnlyList<string>, CancellationToken, Task<KernelResult>>? FileVolumesAdder { get; set; }

    private int[] VolumeTypes(int objectIndex) => Enumerable.Range(0, VolumeCount(objectIndex)).Select(v => VolumeType(objectIndex, v)).ToArray();

    /// <summary>Cube ... Torus: the primitive beside the selected instance, selected afterwards, and the parameter panel switched to it.</summary>
    private async Task AddPrimitiveVolumeAsync(int type, string shape)
    {
        if (editor.VolumeAddTarget is not { } target) return;
        if (await RunVolumeEditAsync(ct => (PrimitiveVolumeAdder ?? editor.AddPrimitiveVolumeAsync)(target.Object, target.Instance, (VolumeType)type, shape, ct), SceneOperation.AddVolume)
            && !closing) await OpenObjectParametersAsync();
    }

    // The command line's object.part_add: the same engine calls as the rows above for the object selected like its list row, on the
    // same busy card with Cancel, one undo step; a failure is returned to the caller instead of a dialog.

    /// <summary>The object menu's "Add ..." rows are enabled for the selection now (the rows' own test).</summary>
    internal bool CliCanAddVolume => editor.VolumeAddTarget is not null && ModelEditAvailable();

    /// <summary>As the Cube ... Torus rows: the primitive beside the instance, selected afterwards, the parameter panel switched to it.</summary>
    internal async Task<KernelResult> CliAddPrimitiveVolumeAsync(int objectIndex, int instanceIndex, VolumeType type, string shape)
    {
        var result = await CliSceneEditAsync(ct => (PrimitiveVolumeAdder ?? editor.AddPrimitiveVolumeAsync)(objectIndex, instanceIndex, type, shape, ct), true);
        if (result.IsSuccess && !closing) await OpenObjectParametersAsync();
        return result;
    }

    /// <summary>As the Load... row after its file dialog: every file one volume, all in one undo step, selected afterwards.</summary>
    internal Task<KernelResult> CliAddVolumesFromFilesAsync(int objectIndex, int instanceIndex, VolumeType type, IReadOnlyList<string> paths) =>
        CliSceneEditAsync(ct => (FileVolumesAdder ?? editor.AddVolumesFromFilesAsync)(objectIndex, instanceIndex, type, paths, ct), true);

    /// <summary>Load...: the model file dialog, several files; Cancel does nothing; every file becomes one volume, all in one undo
    /// step, selected afterwards.</summary>
    private async Task LoadVolumesAsync(int type)
    {
        if (busy || closing || editor.VolumeAddTarget is null) return;
        IReadOnlyList<string>? paths;
        if (VolumeFilesPicker is { } picker) paths = await picker();
        else
        {
            var selected = await PresentationStorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            { Title = LocalText.Get(AddModelText), AllowMultiple = true, FileTypeFilter = ModelFileType });
            paths = selected.Select(f => f.TryGetLocalPath() ?? "").ToArray();
        }
        if (paths is not { Count: > 0 } || closing) return;
        if (paths.Any(p => p.Length == 0)) { await ShowError(ErrorCode.InvalidArgument, "A local file is required."); return; }
        // The selection may have changed while the dialog was open: the target is read again.
        if (editor.VolumeAddTarget is not { } target) return;
        await RunVolumeEditAsync(ct => (FileVolumesAdder ?? editor.AddVolumesFromFilesAsync)(target.Object, target.Instance, (VolumeType)type, paths, ct), SceneOperation.AddVolume);
    }

    /// <summary>Add part / negative part / modifier ▸ Text: the text tool opens on the selected object with the effect of the parent
    /// (raised, engraved, flat colour inlay), placed where the right click was.</summary>
    private Task AddTextVolume(int type, ContextCall call)
    {
        if (closing || editor.VolumeAddTarget is not { } target || type is < 0 or > 2) return Task.CompletedTask;
        var hit = call.Hit is { } h && h.ObjectIndex == target.Object ? h : (PaintHit?)null;
        if (!UseOldTextTool) return OpenTextToolAsync(type, hit);
        OpenDecalTool(fresh: new(TextEffect(type), hit));
        return Task.CompletedTask;
    }

    /// <summary>The effect a Text row preselects: part raised, negative part engraved, modifier flat colour inlay.</summary>
    internal static string TextEffect(int type) => type switch
    {
        1 => DecalProtocol.Engrave,
        2 => DecalProtocol.Paint,
        _ => DecalProtocol.Raise,
    };

    /// <summary>Change type on the volume the menu opened with: the last model part refuses before the dialog; the dialog offers
    /// Part / Negative Part / Modifier and, for volumes that are not text or SVG, the two support types, starting at the current
    /// type; Cancel or the same type does nothing.</summary>
    internal async Task ChangeVolumeTypeAsync(SceneSelection selection)
    {
        if (busy || closing || selection.Items is not [{ VolumeIndex: >= 0 } item]) return;
        var types = VolumeTypes(item.ObjectIndex);
        if (item.VolumeIndex >= types.Length) return;
        var current = types[item.VolumeIndex];
        if (VolumeTypeChoice.IsLastSolidPart(types, item.VolumeIndex))
        {
            await ShowError(ErrorCode.InvalidArgument, VolumeTypeChoice.LastSolidPartText, operation: SceneOperation.ChangeVolumeType);
            return;
        }
        var textOrSvg = TextPartAt(item.ObjectIndex, item.VolumeIndex) is not null;
        var choices = VolumeTypeChoice.Choices(textOrSvg);
        var chosen = await (VolumeTypePrompt ?? ShowVolumeTypeDialogAsync)(choices, VolumeTypeChoice.Initial(current, textOrSvg));
        if (VolumeTypeChoice.Outcome(current, chosen) is not { } type || type >= choices.Count || closing) return;
        // The volumes are sorted by type: the row of the volume, which stays selected, may have moved within its object.
        if (await RunVolumeEditAsync(ct => editor.ChangeVolumeTypeAsync(item.ObjectIndex, item.VolumeIndex, (VolumeType)type, ct), SceneOperation.ChangeVolumeType)
            && editor.Selection.Items is [{ VolumeIndex: >= 0 } moved]) ShowObjectTreeRow($"ObjectRow_{moved.ObjectIndex}_{moved.VolumeIndex}");
    }

    /// <summary>Caption "Choose part type", message "Type:", a read-only list 190 wide starting at the current type, OK and Cancel.
    /// OK returns the chosen index; Cancel or closing returns null.</summary>
    private async Task<int?> ShowVolumeTypeDialogAsync(IReadOnlyList<string> choices, int initial)
    {
        var list = new ComboBox { Name = "VolumeTypeChoice", Width = 190, HorizontalAlignment = HorizontalAlignment.Center,
            ItemsSource = choices.Select(c => LocalText.Get(c)).ToArray(), SelectedIndex = initial };
        var dialog = new Window { Name = "VolumeTypeDialog", Title = LocalText.Get(VolumeTypeChoice.Caption), SizeToContent = SizeToContent.WidthAndHeight,
            CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner, MinWidth = 200 };
        var ok = new Button { Name = "VolumeTypeOk", Content = LocalText.Get("OK"), IsDefault = true };
        var cancel = new Button { Name = "VolumeTypeCancel", Content = LocalText.Get("Cancel"), IsCancel = true };
        ok.Click += (_, _) => dialog.Close(list.SelectedIndex >= 0 ? list.SelectedIndex : (int?)null);
        cancel.Click += (_, _) => dialog.Close();
        dialog.Content = new StackPanel { Margin = new Thickness(5), Spacing = 5, Children =
        {
            new TextBlock { Text = LocalText.Get(VolumeTypeChoice.Message) },
            list,
            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0),
                Children = { ok, cancel } },
        } };
        dialog.Opened += (_, _) => list.Focus();
        return await ShowWorkspaceDialogAsync<int?>(dialog);
    }

    /// <summary>One volume command on the scene card at the lower right with Cancel (cancelling before the engine commits leaves the
    /// scene as it was); the window is busy meanwhile, so no second command starts. True when it succeeded.</summary>
    private async Task<bool> RunVolumeEditAsync(Func<CancellationToken, Task<KernelResult>> edit, SceneOperation operation)
    {
        if (busy || closing || !(await PrepareWorkspaceNavigationAsync()).IsSuccess || busy || closing) return false;
        using var cancel = new CancellationTokenSource();
        busy = true; UpdateAvailability();
        KernelResult result;
        try { result = await SceneWorkAsync(ApplyingEditText, () => edit(cancel.Token), r => r.IsSuccess, cancel.Cancel); }
        catch (Exception ex) { result = new(ErrorCode.InternalError, ex.Message); }
        finally { busy = false; }
        if (closing) return false;
        if (result.IsSuccess) { ApplySceneChange(); status.Text = ""; return true; }
        UpdateAvailability();
        if (result.ErrorCode == ErrorCode.Cancelled) return false;
        Vela.Application.Diagnostics.AppLog.Warning("model-edit", operation + " failed: " + result.ErrorCode + (string.IsNullOrWhiteSpace(result.Message) ? "" : ": " + result.Message));
        status.Text = OperationFailureText.Line(operation, result.ErrorCode, result.Message);
        await ShowError(result.ErrorCode, result.Message, operation: operation);
        return false;
    }
}
