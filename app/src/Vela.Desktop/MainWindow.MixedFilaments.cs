using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Vela.Application;
using Vela.Contracts;
namespace Vela.Desktop;

public sealed partial class MainWindow
{
    private Task? mixedFilamentRefresh;
    private string? mixedFilamentRequestedKey;
    internal Task? MixedFilamentOperation { get; private set; }
    private string? shownMixedRows;

    /// <summary>What the mixed rows show of <paramref name="state"/>: the physical colours and the active recipes. No active recipe:
    /// no row, whatever the state.</summary>
    internal static string MixedRowsKey(MixedFilamentState? state) =>
        state is not null && state.Recipes.Any(r => r.Enabled && !r.Deleted)
            ? string.Join(";", state.PhysicalColors) + "|" + string.Join(";", state.Recipes.Where(r => r.Enabled && !r.Deleted).OrderBy(r => r.VirtualId)
                .Select(r => r.StableId + ":" + r.VirtualId + ":" + r.DisplayColor))
            : "";

    internal void RefreshMixedFilamentAvailability()
    {
        if (closing || busy || !IsPresentationActive || mixedFilamentRefresh is { IsCompleted: false }) return;
        var source = editor; var scene = source.Document.Snapshot();
        var key = source.SessionId + "|" + scene.ContentKey + "|" + scene.Revision + "|" + scene.ConfigurationJson;
        if (mixedFilamentRequestedKey == key) return;
        mixedFilamentRequestedKey = key;
        mixedFilamentRefresh = RefreshMixedFilamentsAsync(source, key);
    }
    private async Task RefreshMixedFilamentsAsync(EditorSession source, string key)
    {
        try
        {
            var result = await source.GetMixedFilamentsAsync();
            if (!result.IsSuccess && result.ErrorCode is ErrorCode.Busy or ErrorCode.Cancelled or ErrorCode.WorkerExited)
            { if (mixedFilamentRequestedKey == key) mixedFilamentRequestedKey = null; }
            // Every revision asks again (a parameter edit, a tower move, a paint stroke); a refresh only when the rows change.
            if (!closing && result.IsSuccess && ReferenceEquals(editor, source) && (shownMixedRows is null || MixedRowsKey(result.Value) != shownMixedRows))
                PostRefreshScene();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
            if (mixedFilamentRequestedKey == key) mixedFilamentRequestedKey = null;
            if (!closing && ReferenceEquals(editor, source)) status.Text = ErrorCode.WorkerExited + ": " + ex.Message;
        }
    }
    private Control CreateMixedFilamentList(bool editable)
    {
        RefreshMixedFilamentAvailability();
        var panel = new StackPanel { Spacing = 6, Margin = new Thickness(3, 2) };
        var state = editor.MixedFilaments;
        shownMixedRows = MixedRowsKey(state);
        // Recipe edits and the device library use different engine commands; gate each on its own (the library always
        // queries the model command, whatever the document).
        var recipesEditable = editable && EngineReason("mixed-filament-edit", "project-mixed-filament-edit") is null;
        var libraryEditable = editable && EngineReason("mixed-filament-preview") is null;
        if (state is { PhysicalCount: 4 })
            foreach (var recipe in state.Recipes.Where(r => r.Enabled && !r.Deleted).OrderBy(r => r.VirtualId))
            {
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"), ColumnSpacing = 6, Background = ShellStyles.Surface };
                var color = Color.TryParse(recipe.DisplayColor, out var parsed) ? parsed : Colors.Gray;
                var badge = ShellStyles.FilamentBadge(color, recipe.VirtualId.ToString(), 30, ShellStyles.BodyFontSize);
                BindMixedFilamentDrag(badge, recipe); row.Children.Add(badge);
                AddAt(row, new TextBlock { Text = LocalText.Get("Mixed filament") + " " + recipe.VirtualId, VerticalAlignment = VerticalAlignment.Center }, column: 1);
                var edit = new Button { Content = LocalText.Get("Edit"), IsEnabled = recipesEditable };
                edit.Click += (_, _) => MixedFilamentOperation = OpenMixedFilamentAsync(recipe.StableId);
                var delete = new Button { Content = LocalText.Get("Delete"), IsEnabled = recipesEditable };
                delete.Click += (_, _) => MixedFilamentOperation = DeleteMixedFilamentAsync(recipe.StableId);
                AddAt(row, edit, column: 2); AddAt(row, delete, column: 3);
                ToolTip.SetTip(row, LocalText.Get("Virtual recipe · estimated color") + ": " + recipe.DisplayColor);
                panel.Children.Add(row);
            }
        panel.Children.Add(DeviceMixedFilamentLibrary(libraryEditable));
        var add = new Button { Name = "AddMixedFilament", Content = "+  " + LocalText.Get("Add mixed filament"), IsEnabled = libraryEditable,
            FontSize = ShellStyles.SidebarFontSize, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center, MinHeight = 28 };
        add.Click += (_, _) => MixedFilamentOperation = OpenDeviceMixedFilamentAsync();
        ToolTip.SetTip(add, LocalText.Get("Mixed recipes use the four physical filaments. Estimated color may differ from the printed color."));
        panel.Children.Add(add);
        return panel;
    }
    private async Task OpenMixedFilamentAsync(ulong? stableId)
    {
        if (busy || closing) return;
        var source = editor;
        var revision = source.Document.Revision;
        var result = await source.GetMixedFilamentsAsync();
        if (closing || !ReferenceEquals(editor, source) || source.Document.Revision != revision) return;
        if (!result.IsSuccess || result.Value is null) { status.Text = result.ErrorCode + ": " + EngineText.Message(result.Message); return; }
        var recipe = stableId is null ? null : result.Value.Recipes.FirstOrDefault(r => r.StableId == stableId);
        if (stableId is not null && recipe is null) { status.Text = LocalText.Get("The mixed recipe has changed. Reopen the editor."); return; }
        var snapshot = source.Document.Snapshot();
        using var configuration = System.Text.Json.JsonDocument.Parse(snapshot.ConfigurationJson);
        var names = snapshot.Presets?.Request.Filaments
            ?? (configuration.RootElement.TryGetProperty("filament_settings_id", out var labels) && labels.ValueKind == System.Text.Json.JsonValueKind.String
                ? (labels.GetString() ?? "").Split(';') : Array.Empty<string>());
        var materialNames = names.Select(name => name.Split(" @", StringSplitOptions.None)[0]).ToArray();
        var dialog = new MixedFilamentDialog(result.Value, recipe, materialNames, edit => source.PreviewMixedFilamentAsync(edit), edit => source.EditMixedFilamentAsync(edit, revision),
            configurationJson: snapshot.ConfigurationJson);
        await dialog.Window.ShowDialog(DialogOwner);
        mixedFilamentRequestedKey = null; RefreshScene();
    }
    private async Task DeleteMixedFilamentAsync(ulong stableId)
    {
        if (busy || closing) return;
        var revision = editor.Document.Revision;
        var state = await editor.GetMixedFilamentsAsync();
        if (!state.IsSuccess || state.Value is null) { status.Text = state.ErrorCode + ": " + EngineText.Message(state.Message); return; }
        var recipe = state.Value.Recipes.FirstOrDefault(r => r.StableId == stableId);
        if (recipe is null) return;
        if (state.Value.UsedVirtualIds.Contains(recipe.VirtualId)) { status.Text = LocalText.Get("This mixed recipe is in use. Reassign its objects and painted regions before deleting it."); return; }
        var result = await editor.EditMixedFilamentAsync(new("delete", StableId: stableId), revision);
        if (!result.IsSuccess) status.Text = result.ErrorCode + ": " + EngineText.Message(result.Message);
        mixedFilamentRequestedKey = null; RefreshScene();
    }
}
