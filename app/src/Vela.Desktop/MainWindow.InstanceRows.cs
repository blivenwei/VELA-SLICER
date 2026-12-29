using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Vela.Application;

namespace Vela.Desktop;

// The object list's instance rows. An object with more than one instance gets an "Instances" row after its volumes (and its
// "Layers" row) with one "Instance %d" row per instance under it; the instance root stays last. A click on an instance row selects
// that instance in the 3D view, Ctrl adds or removes it; the "Instances" row selects its object; a 3D selection of an instance shows
// on its row. A right click on instance rows of one object shows the instance menu, on the "Instances" row no menu.
public sealed partial class MainWindow
{
    internal const string InstanceRowPrefix = "InstanceRow_";
    internal const string InstanceRootPrefix = "InstanceRoot_";

    private IEnumerable<Control> CreateInstanceRows(int objectIndex)
    {
        var count = EditorSession.InstanceCount(editor.SceneJson, objectIndex);
        if (count < 2) yield break;
        yield return InstanceListRow(InstanceRootPrefix + objectIndex.ToString(CultureInfo.InvariantCulture), LocalText.Get("Instances"), 2, objectIndex, -1,
            (_, e) => { if (Pressed(e)) QueueProcessObjectSelection(() => { layerRangeSelection = null; PickInList(() => editor.SelectObjects([objectIndex])); }); });
        for (var i = 0; i < count; i++)
        {
            var instance = i;
            var label = LocalText.Get("Instance %d").Replace("%d", (i + 1).ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
            yield return InstanceListRow(InstanceRowName(objectIndex, i), label, 3, objectIndex, i, (_, e) =>
            {
                if (!Pressed(e)) return;
                ListRowPressed(new(ListRowKind.Instance, objectIndex, Instance: instance), e.KeyModifiers, () => editor.SelectInstanceRow(objectIndex, instance, false));
            });
        }

        bool Pressed(PointerPressedEventArgs e) => !IsPreviewMode && e.GetCurrentPoint(null).Properties.IsLeftButtonPressed;
    }

    internal static string InstanceRowName(int objectIndex, int instanceIndex) =>
        InstanceRowPrefix + objectIndex.ToString(CultureInfo.InvariantCulture) + "_" + instanceIndex.ToString(CultureInfo.InvariantCulture);

    // A row of the object list's tree; an instance row has its own printable check box that sets that instance.
    private Control InstanceListRow(string name, string label, int depth, int objectIndex, int instanceIndex, EventHandler<PointerPressedEventArgs> pressed)
    {
        var grid = ObjectTreeGrid(name, depth);
        Avalonia.Automation.AutomationProperties.SetName(grid, label);
        MarkRow(grid, RowSelected(editor.Selection, name, InstanceRowsShown));
        AddAt(grid, ObjectTreeText(label, ObjectTreeSubInk, 2), column: 1);
        if (instanceIndex >= 0)
            AddAt(grid, ObjectTreePrintableCell($"InstancePrintable_{objectIndex}_{instanceIndex}", objectIndex, instanceIndex), column: ObjectTreeColumnIndex(ObjectTreeColumn.Print));
        grid.PointerPressed += (sender, e) => { if (e.Source is Visual source && source.FindAncestorOfType<Button>(true) is not null) return; pressed(sender, e); };
        return grid;
    }

    internal bool InstanceRowsShown(int objectIndex)
    {
        var scene = editor.SceneJson;
        if (EditorSession.InstanceCount(scene, objectIndex) < 2) return false;
        var ids = ObjectIds(scene);
        return objectIndex < ids.Count && expandedObjects.Contains(ids[objectIndex]);
    }
}
