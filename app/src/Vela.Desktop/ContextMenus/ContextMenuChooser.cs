using Vela.Application;

namespace Vela.Desktop.ContextMenus;

/// <summary>What a right click in the 3D view landed on (one hit, the nearest).</summary>
public enum ContextHitTarget { Empty, Model, Plate }

/// <summary>A right-clicked row of the object list. Decal rows (no 2.4.1 counterpart) show no menu.</summary>
/// <summary>Layer: the "Layers" row or a range row; InstanceRoot: the "Instances" row (2.4.1 shows no menu for them).</summary>
public enum ContextListRow { Blank, Object, Part, Plate, Instance, Decal, Layer, InstanceRoot }

/// <summary>The kind of a single selected volume: text and SVG parts have their own menus.</summary>
public enum SelectedVolumeKind { Part, Text, Svg }

public sealed record ContextSelection(int ItemCount, int ObjectCount, bool WholeInstances, bool VolumeMode, bool InstancesOfOneObject,
    SelectedVolumeKind Volume)
{
    public static ContextSelection Empty { get; } = new(0, 0, true, false, false, SelectedVolumeKind.Part);
    public bool IsEmpty => ItemCount == 0;

    public static ContextSelection Of(SceneSelection selection, Func<int, int, SelectedVolumeKind> volumeKind)
    {
        ArgumentNullException.ThrowIfNull(selection);
        var items = selection.Items;
        if (items.IsEmpty) return Empty;
        var objects = items.Select(x => x.ObjectIndex).Distinct().Count();
        var whole = items.All(x => x.VolumeIndex < 0);
        var volume = selection.Mode == SelectionMode.Volume && items.Length == 1 && items[0].VolumeIndex >= 0
            ? volumeKind(items[0].ObjectIndex, items[0].VolumeIndex) : SelectedVolumeKind.Part;
        return new(items.Length, objects, whole, selection.Mode == SelectionMode.Volume, items.Length > 1 && objects == 1 && whole && items.All(x => x.InstanceIndex >= 0), volume);
    }
}

/// <summary>Which menu a right click shows. Null: no menu.</summary>
public static class ContextMenuChooser
{
    /// <summary>As Orca Plater::priv::on_right_click and on_plate_right_click, after the selection rules were applied. obj_idx is the one
    /// object the selection touches, else -1.</summary>
    public static ContextMenuKind? ForView(ContextHitTarget hit, ContextSelection selection)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (hit == ContextHitTarget.Plate) return ContextMenuKind.Plate;
        if (selection.ObjectCount != 1)   // obj_idx == -1: nothing or several objects
            return hit == ContextHitTarget.Empty ? selection.IsEmpty ? ContextMenuKind.Default : null : Multi(selection);
        if (hit == ContextHitTarget.Empty) return null;   // a selected object, a click on empty space
        // is_single_full_instance || is_single_full_object || is_multiple_full_instance
        if (selection.WholeInstances) return ContextMenuKind.Object;
        // is_single_volume || is_single_modifier
        if (selection.VolumeMode && selection.ItemCount == 1) return Part(selection.Volume);
        return Multi(selection);
    }

    /// <summary>As Orca ObjectList::show_context_menu, with the list blank giving the empty-space menu. <paramref name="selection"/> is the
    /// selection after the click selected the row.</summary>
    public static ContextMenuKind? ForList(ContextListRow row, ContextSelection selection, bool previewMode)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (previewMode || row is ContextListRow.Decal or ContextListRow.Layer or ContextListRow.InstanceRoot) return null;
        if (row == ContextListRow.Blank) return ContextMenuKind.Default;
        if (row == ContextListRow.Plate) return ContextMenuKind.Plate;
        if (selection.ItemCount > 1)   // multiple_selection()
            return selection.InstancesOfOneObject ? ContextMenuKind.Instance : Multi(selection);
        return row switch
        {
            ContextListRow.Part => Part(selection.Volume),
            ContextListRow.Instance => ContextMenuKind.Instance,
            _ => ContextMenuKind.Object,
        };
    }

    /// <summary>multi_selection_menu: the parts variant when the selected items are volumes (2.4.1 reads the last one; a selection here is
    /// all volumes or all instances).</summary>
    private static ContextMenuKind Multi(ContextSelection selection) => selection.VolumeMode && !selection.WholeInstances
        ? ContextMenuKind.MultiParts : ContextMenuKind.MultiObjects;

    private static ContextMenuKind Part(SelectedVolumeKind kind) => kind switch
    {
        SelectedVolumeKind.Text => ContextMenuKind.TextPart,
        SelectedVolumeKind.Svg => ContextMenuKind.SvgPart,
        _ => ContextMenuKind.Part,
    };
}
