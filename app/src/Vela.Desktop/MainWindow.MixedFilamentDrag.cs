using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Vela.Contracts;
namespace Vela.Desktop;

public sealed partial class MainWindow
{
    private static readonly DataFormat<string> MixedFilamentDragFormat = DataFormat.CreateStringApplicationFormat("Vela.MixedFilament.Assignment");
    private sealed record MixedFilamentDragBinding(string Token, Guid SessionId, Guid ContentKey, long Revision, int VirtualId, ulong StableId);
    private MixedFilamentDragBinding? mixedFilamentDrag;

    // The payload is an opaque token: only this window's active drag may assign a native recipe; the document and recipe identity are
    // checked again at the drop.
    private void BindMixedFilamentDrag(Control source, MixedFilamentRecipe recipe)
    {
        Point? pressedAt = null;
        source.Cursor = new Cursor(StandardCursorType.Hand);
        source.PointerPressed += (_, e) =>
        {
            if (busy || closing || !IsPresentationActive || IsPreviewMode || !e.GetCurrentPoint(source).Properties.IsLeftButtonPressed) return;
            pressedAt = e.GetPosition(source); e.Pointer.Capture(source); e.Handled = true;
        };
        source.PointerReleased += (_, e) => { pressedAt = null; if (e.Pointer.Captured == source) e.Pointer.Capture(null); };
        source.PointerCaptureLost += (_, _) => pressedAt = null;
        source.PointerMoved += async (_, e) =>
        {
            if (pressedAt is not { } start || mixedFilamentDrag is not null || !e.GetCurrentPoint(source).Properties.IsLeftButtonPressed) return;
            var movement = e.GetPosition(source) - start;
            if (movement.X * movement.X + movement.Y * movement.Y < 16) return;
            pressedAt = null;
            var scene = editor.Document.Snapshot();
            var binding = new MixedFilamentDragBinding(Guid.NewGuid().ToString("N"), editor.SessionId, scene.ContentKey, scene.Revision, recipe.VirtualId, recipe.StableId);
            if (!MixedFilamentDragIsCurrent(binding)) { e.Pointer.Capture(null); return; }
            var root = source.GetVisualAncestors().OfType<Panel>().LastOrDefault();
            if (root is null) { e.Pointer.Capture(null); return; }
            var overlay = new Canvas { IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
            if (root is Grid grid) { Grid.SetRowSpan(overlay, Math.Max(1, grid.RowDefinitions.Count)); Grid.SetColumnSpan(overlay, Math.Max(1, grid.ColumnDefinitions.Count)); }
            root.Children.Add(overlay); overlay.ZIndex = 10000;
            var ghost = new FilamentDragGhost(overlay);
            ghost.Show(source, e.GetPosition(overlay), Color.TryParse(recipe.DisplayColor, out var color) ? color : Colors.Gray, recipe.VirtualId.ToString());
            EventHandler<DragEventArgs> move = (_, drag) => ghost.Move(drag.GetPosition(overlay));
            root.AddHandler(DragDrop.DragOverEvent, move, RoutingStrategies.Bubble, handledEventsToo: true);
            mixedFilamentDrag = binding; source.Opacity = .6;
            e.Pointer.Capture(null); e.Handled = true;
            try
            {
                var data = new DataTransfer(); data.Add(DataTransferItem.Create(MixedFilamentDragFormat, binding.Token));
                var effect = await DragDrop.DoDragDropAsync(e, data, DragDropEffects.Copy);
                if (effect != DragDropEffects.Copy) await ghost.ReturnAsync();
            }
            catch (Exception ex) { if (!closing) status.Text = ErrorCode.InternalError + ": " + ex.Message; }
            finally
            {
                mixedFilamentDrag = null; source.Opacity = 1; ghost.Remove(); root.Children.Remove(overlay);
                root.RemoveHandler(DragDrop.DragOverEvent, move);
            }
        };
    }

    private bool MixedFilamentDragIsCurrent(MixedFilamentDragBinding binding)
    {
        if (busy || closing || !IsPresentationActive || IsPreviewMode || binding.SessionId != editor.SessionId) return false;
        var scene = editor.Document.Snapshot();
        return scene.ContentKey == binding.ContentKey && scene.Revision == binding.Revision
            && editor.MixedFilamentPalette?.Any(r => r.StableId == binding.StableId && r.VirtualId == binding.VirtualId) == true;
    }
    private bool TryMixedFilamentDrag(DragEventArgs e, out MixedFilamentDragBinding binding)
    {
        binding = mixedFilamentDrag!;
        return binding is not null && e.DataTransfer.TryGetValue(MixedFilamentDragFormat) == binding.Token && MixedFilamentDragIsCurrent(binding);
    }
    private bool CanAssignMixedFilament(int objectIndex) => objectIndex >= 0;

    private void BindMixedFilamentDrop(Control target, int objectIndex, int volumeIndex, bool editable)
    {
        DragDrop.SetAllowDrop(target, true);
        target.AddHandler(DragDrop.DragOverEvent, (sender, e) =>
        {
            if (mixedFilamentDrag is null) return;
            e.DragEffects = editable && TryMixedFilamentDrag(e, out _) && CanAssignMixedFilament(objectIndex) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        });
        target.AddHandler(DragDrop.DropEvent, (sender, e) =>
        {
            if (mixedFilamentDrag is null) return;
            var valid = editable && TryMixedFilamentDrag(e, out _) && CanAssignMixedFilament(objectIndex);
            e.DragEffects = valid ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true;
            if (valid) ObjectFilamentOperation = CommitMixedFilamentDropAsync(mixedFilamentDrag!, objectIndex, volumeIndex);
        });
    }

    private void InitializeMixedFilamentDrop()
    {
        DragDrop.SetAllowDrop(viewport, true);
        viewport.AddHandler(DragDrop.DragOverEvent, (sender, e) =>
        {
            if (mixedFilamentDrag is null) return;
            var hit = TryMixedFilamentDrag(e, out _) ? viewport.Pick(e.GetPosition(viewport)) : null;
            e.DragEffects = hit is { } picked && CanAssignMixedFilament(picked.ObjectIndex) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        });
        viewport.AddHandler(DragDrop.DropEvent, (sender, e) =>
        {
            if (mixedFilamentDrag is null) return;
            var hit = TryMixedFilamentDrag(e, out _) ? viewport.Pick(e.GetPosition(viewport)) : null;
            var valid = hit is { } picked && CanAssignMixedFilament(picked.ObjectIndex);
            e.DragEffects = valid ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true;
            if (valid && hit is { } drop) ObjectFilamentOperation = CommitMixedFilamentDropAsync(mixedFilamentDrag!, drop.ObjectIndex, drop.VolumeIndex);
        });
    }

    private async Task CommitMixedFilamentDropAsync(MixedFilamentDragBinding binding, int objectIndex, int volumeIndex)
    {
        try
        {
            var ready = await PrepareWorkspaceNavigationAsync();
            if (!ready.IsSuccess) { ReportPresentationError(ready); return; }
            if (!MixedFilamentDragIsCurrent(binding) || !CanAssignMixedFilament(objectIndex)) return;
            await CommitObjectFilament(objectIndex, volumeIndex, binding.VirtualId);
        }
        catch (Exception ex) { if (!closing) ReportPresentationError(new(ErrorCode.InternalError, ex.Message)); }
    }
}
