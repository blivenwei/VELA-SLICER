using Vela.Application;
using Vela.Contracts;
namespace Vela.Desktop;

// Scene-changing operations (edits, arrange, auto-orient, cut, mirror, boolean, assembly, paste, decals, undo / redo): the engine
// command and the per-vertex work of the new scene run off the UI thread; the UI thread then only applies them in one refresh.
// One scene operation at a time: the window stays busy until the new scene is shown, so every other scene-changing command is
// disabled meanwhile and refuses to start (shortcuts included). Nothing is queued.
// A scene edit that leaves the sidebar's inputs as they were only rebuilds the object rows of the process section.
public sealed partial class MainWindow
{
    internal const string UndoingText = "Undoing…";
    internal const string RedoingText = "Redoing…";
    internal const string ApplyingEditText = "Applying the change…";
    internal const string MirroringText = "Mirroring…";
    internal const string PastingText = "Pasting…";

    /// <summary>Prepares off the UI thread what the refresh of the scene now published needs (a later refresh with the same
    /// meshes takes it). A failure only means the refresh does the work itself.</summary>
    private async Task PrepareSceneRefreshAsync()
    {
        if (closing || !IsPresentationActive) return;
        try { await Task.WhenAll(viewport.PrepareSceneAsync(editor.Meshes), PreloadBedAssetsAsync(), PreparePaintOverlaysAsync()); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { Vela.Application.Diagnostics.AppLog.Warning("scene", "scene preparation failed, the refresh builds it: " + ex.Message); }
    }

    /// <summary>The engine part of a scene operation and, when it succeeded, the preparation of its scene, with the card
    /// <paramref name="card"/> (null: the caller shows its own). The caller keeps the window busy around it and refreshes after.</summary>
    /// <paramref name="cancel"/>: the card shows a Cancel button that calls it (null: no button).
    private async Task<T> SceneWorkAsync<T>(string? card, Func<Task<T>> work, Func<T, bool> succeeded, Action? cancel = null)
    {
        // Moves shown go to the engine first: this operation works on the engine's model. A refusal has put them back (shown = engine);
        // anything still pending means the engine is behind what is shown: do not run.
        await FlushTransformsAsync();
        if (!editor.Document.Snapshot().Transforms.IsEmpty) throw new InvalidOperationException(LocalText.Get(TransformRevertedText));
        if (card is not null) BeginPlateProgress(card, indeterminate: true, cancel);
        try
        {
            var result = await work();
            var t = System.Diagnostics.Stopwatch.GetTimestamp();
            if (succeeded(result) && !closing) await PrepareSceneRefreshAsync();
            SceneStageObserver?.Invoke("prepare scene (off the UI thread)", System.Diagnostics.Stopwatch.GetElapsedTime(t).TotalMilliseconds);
            return result;
        }
        finally { if (card is not null) EndPlateProgress(); }
    }

    private Task<KernelResult> SceneWorkAsync(string? card, Func<Task<KernelResult>> work) => SceneWorkAsync(card, work, r => r.IsSuccess);

    private void ApplySceneChange() => RefreshScene(sceneEdit: true);

    private sealed record SidebarInputs(string ConfigurationJson, PresetState? Presets, string? PresetBaselineJson, ProjectReadAuthority? Authority,
        ProjectColourSource? ColourSource, string? ProjectPath)
    {
        public static SidebarInputs Of(SceneSnapshot s) => new(s.ConfigurationJson, s.Presets, s.PresetBaselineJson, s.ProjectAuthority, s.ColourSource, s.ProjectPath);
        public bool Matches(SidebarInputs other) => ConfigurationJson == other.ConfigurationJson && ReferenceEquals(Presets, other.Presets)
            && PresetBaselineJson == other.PresetBaselineJson && ReferenceEquals(Authority, other.Authority) && ReferenceEquals(ColourSource, other.ColourSource)
            && ProjectPath == other.ProjectPath;
    }
    private SidebarInputs? sidebarBuiltFrom;
    private string? sidebarBuiltLanguage;

    private bool SidebarCurrentFor(SceneSnapshot snapshot) => !sidebarBuiltBusy && sidebar.Children.Count > 0 && sidebarBuiltFrom is { } built
        && built.Matches(SidebarInputs.Of(snapshot)) && sidebarBuiltLanguage == LocalText.Current.Language;

    private void RecordSidebarInputs(SceneSnapshot snapshot) { sidebarBuiltFrom = SidebarInputs.Of(snapshot); sidebarBuiltLanguage = LocalText.Current.Language; }

    private void RefreshSidebarObjects(SceneSnapshot snapshot)
    {
        if (!readonlyPlateObjectsMode || processObjectBody is null || snapshot.ProjectAuthority is not null) return;
        BuildProcessObjectSurface(snapshot);
    }
}
