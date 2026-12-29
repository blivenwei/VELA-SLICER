using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Vela.Application;

namespace Vela.Desktop;

internal sealed record ObjectTreeSearchEntry(string Path, string RowName, Action Select);

// The object search: the box does not filter the tree; on focus and on typing a list opens under it with the path of every node
// of the tree, and a click selects that node.
public sealed partial class MainWindow
{
    private TextBox? processObjectSearch;
    private Popup? processObjectSearchPopup;
    private StackPanel? processObjectSearchList;
    internal IReadOnlyList<ObjectTreeSearchEntry> ObjectTreeSearchResults { get; private set; } = [];

    // Search list colours, dark through Bambu's map; the pressed #E4E4E4 has no dark entry.
    private static readonly IBrush SearchListFrame = ThemePalette.Brush("#EEEEEE", "#4C4C55");
    private static readonly IBrush SearchListBack = ThemePalette.Brush("#FFFFFF", "#2D2D31");
    private static readonly IBrush SearchItemHover = ThemePalette.Brush("#EEEEEE", "#4C4C55");
    private static readonly IBrush SearchItemPressed = ThemePalette.Brush("#E4E4E4", "#E4E4E4");
    private static readonly IBrush SearchItemInk = ThemePalette.Brush("#323A3C", "#E5E5E6");

    /// <summary>The search box over the list ("Search plate, object and part."); kept across list rebuilds so typing is not interrupted.</summary>
    private Control ObjectTreeSearchBox()
    {
        if (processObjectSearch is null) CreateObjectTreeSearch();
        var box = processObjectSearch!;
        box.Watermark = LocalText.Get(ObjectTreeSearchText);
        var focused = box.IsFocused; var caret = box.CaretIndex;
        if (box.Parent is Panel oldHost) oldHost.Children.Remove(box);
        if (processObjectSearchPopup!.Parent is Panel oldPopupHost) oldPopupHost.Children.Remove(processObjectSearchPopup);
        var host = new Panel { Name = "ProcessObjectSearchHost", Children = { box, processObjectSearchPopup } };
        if (focused) Dispatcher.UIThread.Post(() => { box.Focus(); box.CaretIndex = caret; });
        return host;
    }

    private void CreateObjectTreeSearch()
    {
        var box = processObjectSearch = new TextBox { Name = "ProcessObjectSearch", Watermark = LocalText.Get(ObjectTreeSearchText), FontSize = ObjectTreeFontSize,
            Height = 22, MinHeight = 22, Padding = new Thickness(6, 0), VerticalContentAlignment = VerticalAlignment.Center,
            InnerLeftContent = new ShellIcon("search", 14, null) { Margin = new Thickness(8, 0, 6, 0), IsHitTestVisible = false } };
        var list = processObjectSearchList = new StackPanel { Name = "ProcessObjectSearchList" };
        var popup = processObjectSearchPopup = new Popup
        {
            Name = "ProcessObjectSearchPopup", PlacementTarget = box, Placement = PlacementMode.Bottom, IsLightDismissEnabled = false,
            Child = SearchListFrameAround("ProcessObjectSearchFrame", list, 280),
        };
        box.GotFocus += (_, _) => ShowObjectTreeSearch();
        box.TextChanged += (_, _) => { if (box.IsFocused) ShowObjectTreeSearch(); };
        box.KeyDown += (_, e) => { if (e.Key == Key.Escape && popup.IsOpen) { popup.IsOpen = false; e.Handled = true; } };
        // not while the pointer is over the list
        box.LostFocus += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (popup.Child is Control child && child.IsPointerOver || box.IsFocused) return;
            popup.IsOpen = false;
        }, DispatcherPriority.Background);
    }

    /// <summary>The node paths, matched, in the list under the box.</summary>
    internal void ShowObjectTreeSearch()
    {
        if (processObjectSearch is not { } box || processObjectSearchPopup is not { } popup || processObjectSearchList is not { } list) return;
        var text = box.Text ?? "";
        var entries = ObjectTreeSearchEntries().Where(e => ObjectTreeSearchMatches(e.Path, text)).ToArray();
        ObjectTreeSearchResults = entries;
        list.Children.Clear();
        foreach (var entry in entries) list.Children.Add(ObjectTreeSearchItem(entry, text));
        var width = Math.Max(240, box.Bounds.Width);
        if (popup.Child is Border frame) frame.Width = width;
        popup.IsOpen = true;
    }

    /// <summary>An empty text lists everything; otherwise the lower-case path contains the lower-case text.</summary>
    internal static bool ObjectTreeSearchMatches(string path, string text) =>
        text.Length == 0 || path.Contains(text, StringComparison.CurrentCultureIgnoreCase);

    internal static IReadOnlyList<(string Text, bool Bold)> ObjectTreeSearchRuns(string path, string text)
    {
        var runs = new List<(string, bool)>();
        if (text.Length == 0) { runs.Add((path, false)); return runs; }
        var at = 0;
        while (at < path.Length)
        {
            var hit = path.IndexOf(text, at, StringComparison.CurrentCultureIgnoreCase);
            if (hit < 0) { runs.Add((path[at..], false)); break; }
            if (hit > at) runs.Add((path[at..hit], false));
            runs.Add((path.Substring(hit, text.Length), true));
            at = hit + text.Length;
        }
        return runs;
    }

    private Control ObjectTreeSearchItem(ObjectTreeSearchEntry entry, string text) =>
        SearchListItem("ProcessObjectSearchItem", entry.Path, ObjectTreeSearchRuns(entry.Path, text), entry.Path, () => JumpToObjectTreeEntry(entry));

    // ---- the list under a search box (the object list's, the process preset's) ----

    private static Border SearchListFrameAround(string name, Control list, double maxHeight) => new() { Name = name, Background = SearchListFrame, Padding = new Thickness(1),
        Child = new Border { Background = SearchListBack, Padding = new Thickness(10),
            Child = new ScrollViewer { Content = list, MaxHeight = maxHeight, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled } } };

    /// <summary>The text cut into bold runs at the matched letters and plain ones between them.</summary>
    internal static IReadOnlyList<(string Text, bool Bold)> SearchRuns(string text, IReadOnlyList<int> matches)
    {
        var runs = new List<(string, bool)>();
        for (int at = 0, next = 0; at < text.Length;)
        {
            var bold = next < matches.Count && matches[next] == at;
            var end = at;
            if (bold) while (next < matches.Count && matches[next] == end) { next++; end++; }
            else end = next < matches.Count ? matches[next] : text.Length;
            runs.Add((text[at..end], bold));
            at = end;
        }
        return runs;
    }

    /// <summary>3 em high, the text 20 DIP from the left in Body_14, bold where it matched; hover and press colours; a click picks it.</summary>
    private static Control SearchListItem(string name, string text, IReadOnlyList<(string Text, bool Bold)> runs, string tip, Action pick)
    {
        var label = new TextBlock { FontSize = 14, Foreground = SearchItemInk, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        // A run in a fallback font (Chinese) takes over the font of the run before it, weight included; a zero-width space between the
        // two, drawn in the interface's own font, keeps each run's weight.
        foreach (var (part, bold) in runs)
        {
            if (label.Inlines!.Count != 0) label.Inlines.Add(new Run("\u200B"));
            label.Inlines.Add(new Run(part) { FontWeight = bold ? FontWeight.Bold : FontWeight.Normal });
        }
        var item = new Border { Name = name, Height = 30, Padding = new Thickness(20, 0, 4, 0), Background = SearchListBack, Child = label, Cursor = new Cursor(StandardCursorType.Hand) };
        Avalonia.Automation.AutomationProperties.SetName(item, text);
        ToolTip.SetTip(item, tip);
        item.PointerEntered += (_, _) => item.Background = SearchItemHover;
        item.PointerExited += (_, _) => item.Background = SearchListBack;
        item.PointerPressed += (_, e) => { if (e.GetCurrentPoint(item).Properties.IsLeftButtonPressed) { item.Background = SearchItemPressed; e.Handled = true; } };
        item.PointerReleased += (_, e) =>
        {
            e.Handled = true;
            pick();
        };
        return item;
    }

    /// <summary>The node is selected and scrolled into view.</summary>
    internal void JumpToObjectTreeEntry(ObjectTreeSearchEntry entry)
    {
        if (processObjectSearchPopup is { } popup) popup.IsOpen = false;
        entry.Select();
        Dispatcher.UIThread.Post(() =>
        {
            var row = processObjectTree?.GetVisualDescendants().OfType<Control>().FirstOrDefault(c => c.Name == entry.RowName);
            row?.BringIntoView();
            processObjectTree?.Focus(NavigationMethod.Pointer);
        }, DispatcherPriority.Background);
    }

    /// <summary>Every node of the tree, plates first, each child as "parent path:name".</summary>
    internal IReadOnlyList<ObjectTreeSearchEntry> ObjectTreeSearchEntries()
    {
        var snapshot = editor.Document.Snapshot();
        var decals = editor.DecalScene.Revision == snapshot.Revision ? editor.DecalScene : null;
        var rows = ObjectListRows(snapshot.Geometry?.Json, decals);
        var ids = ObjectIds(snapshot.Geometry?.Json);
        var entries = new List<ObjectTreeSearchEntry>();
        var assigned = new HashSet<int>();
        foreach (var plate in editor.Plates)
        {
            var index = plate.Index;
            var name = LocalText.Get("Plate") + " " + PlateTabText(plate);
            entries.Add(new(name, "ProcessPlate_" + index.ToString(CultureInfo.InvariantCulture), () =>
            {
                collapsedPlates.Remove(index);
                QueueProcessObjectSelection(async () => { await SelectPlate(index); if (IsPreviewMode) await LookAtPickedPlate(index); editor.ClearSelection(); Rebuild(); });
            }));
            var objects = plate.Members.Select(x => x.ObjectIndex).ToHashSet();
            assigned.UnionWith(objects);
            AddObjects(name, objects, index);
        }
        var outside = rows.Where(x => x.VolumeIndex < 0 && x.DecalKey is null && !assigned.Contains(x.ObjectIndex)).Select(x => x.ObjectIndex).ToHashSet();
        if (outside.Count != 0)
        {
            var name = LocalText.Get("Outside");
            entries.Add(new(name, "ProcessPlate_Outside", () => { }));
            AddObjects(name, outside, -1);
        }
        return entries;

        void Rebuild() { if (readonlyPlateObjectsMode && processObjectBody is not null) BuildProcessObjectSurface(editor.Document.Snapshot()); }

        void AddObjects(string platePath, IReadOnlySet<int> objects, int plate)
        {
            foreach (var row in rows.Where(r => objects.Contains(r.ObjectIndex)))
            {
                var o = row.ObjectIndex;
                var id = o < ids.Count ? ids[o] : (ulong)o;
                var objectName = rows.First(r => r.ObjectIndex == o && r.VolumeIndex < 0 && r.DecalKey is null).Name;
                var objectPath = platePath + ":" + objectName;
                void Reveal() { if (plate >= 0) collapsedPlates.Remove(plate); }
                if (row.DecalKey is { } key)
                {
                    var found = editor.DecalScene.Find(key);
                    var label = (found?.Decal.IsSvg == true ? LocalText.Get("Shape decal") : (found?.Decal.Source.Text ?? row.Name)).Split('\n')[0];
                    entries.Add(new(objectPath + ":" + label, $"DecalRow_{o}_{key}", () =>
                    {
                        Reveal(); expandedObjects.Add(id);
                        QueueProcessObjectSelection(() => { OpenDecalFromList(o, key); Rebuild(); });
                    }));
                    continue;
                }
                if (row.VolumeIndex < 0)
                {
                    entries.Add(new(objectPath, $"ObjectRow_{o}", () =>
                    {
                        Reveal();
                        QueueProcessObjectSelection(() => { layerRangeSelection = null; editor.SelectObjects([o]); Rebuild(); });
                    }));
                }
                else
                {
                    var v = row.VolumeIndex;
                    entries.Add(new(objectPath + ":" + row.Name, $"ObjectRow_{o}_{v}", () =>
                    {
                        Reveal(); expandedObjects.Add(id);
                        QueueProcessObjectSelection(() => { layerRangeSelection = null; editor.SelectPart(o, v); Rebuild(); });
                    }));
                }
                var last = rows.Last(r => r.ObjectIndex == o);
                if (!ReferenceEquals(last, row)) continue;
                if (editor.LayerRangesOf(o) is { Count: > 0 } ranges)
                {
                    var layers = objectPath + ":" + LocalText.Get("Layers");
                    entries.Add(new(layers, $"LayerRow_{o}", () => { Reveal(); QueueProcessObjectSelection(() => { SelectLayerRow(o, -1); Rebuild(); }); }));
                    foreach (var k in LayerRangeRules.DisplayOrder(ranges))
                    {
                        var range = k;
                        entries.Add(new(layers + ":" + LayerRangeRules.Label(ranges[k], s => LocalText.Get(s)), $"LayerRow_{o}_{k}",
                            () => { Reveal(); QueueProcessObjectSelection(() => { SelectLayerRow(o, range); Rebuild(); }); }));
                    }
                }
                var count = EditorSession.InstanceCount(snapshot.Geometry?.Json, o);
                if (count >= 2)
                {
                    var instances = objectPath + ":" + LocalText.Get("Instances");
                    entries.Add(new(instances, InstanceRootPrefix + o.ToString(CultureInfo.InvariantCulture), () =>
                    {
                        Reveal(); expandedObjects.Add(id);
                        QueueProcessObjectSelection(() => { layerRangeSelection = null; editor.SelectObjects([o]); Rebuild(); });
                    }));
                    for (var i = 0; i < count; i++)
                    {
                        var instance = i;
                        var label = LocalText.Get("Instance %d").Replace("%d", (i + 1).ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
                        entries.Add(new(instances + ":" + label, InstanceRowName(o, i), () =>
                        {
                            Reveal(); expandedObjects.Add(id);
                            QueueProcessObjectSelection(() => { layerRangeSelection = null; editor.SelectInstanceRow(o, instance, false); Rebuild(); });
                        }));
                    }
                }
            }
        }
    }
}
