using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Path = Avalonia.Controls.Shapes.Path;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Vela.Application;
using Vela.Application.Decals;
using Vela.Contracts;

namespace Vela.Desktop;

/// <summary>One choice of a filament chip dropdown. Index 0 = "跟随对象" (parts only). <paramref name="Mixed"/>: a mixed (virtual)
/// filament of the mixed-filament palette, not a loaded spool.</summary>
internal sealed record FilamentChoice(int Index, Color Color, string Type, int Inherited = 0, bool Mixed = false)
{
    public bool FollowsObject => Index == 0;
}

internal sealed record ObjectListRow(int ObjectIndex, int VolumeIndex, string Name, int Selected, int PartCount)
{
    /// <summary>A decal row (its persistent key) or an old text part row.</summary>
    public string? DecalKey { get; init; }
    public DecalTextPart? TextPart { get; init; }
    /// <summary>Object rows: decal rows follow, so the row expands even with one part.</summary>
    public int DecalCount { get; init; }
    /// <summary>Volume rows: the summary type (0 part, 1 negative part, 2 modifier, 3 support blocker, 4 support enforcer).</summary>
    public int VolumeType { get; init; }
    /// <summary>Object rows: the volume rows listed under it (every type); more than one expands it.</summary>
    public int VolumeCount { get; init; }
    /// <summary>Object rows: its height ranges; any expands it to the "Layers" row.</summary>
    public int RangeCount { get; init; }
    /// <summary>Object rows: its instances; more than one expands it to the "Instances" row and one row per instance.</summary>
    public int InstanceCount { get; init; }
}

// Object list: one row per object with a filament chip, expandable to its parts when an object has more than one part; each
// part has its own chip with "跟随对象". Built from the summary the Application publishes (effective "extruder" per object,
// "extruder_override" per part); a change goes through EditorSession.SetObjectFilamentAsync.
public sealed partial class MainWindow
{
    internal const string FollowObjectText = "跟随对象";
    internal const string ObjectListProjectHint = "完整 3MF 工程模式暂不支持修改对象耗材。";
    internal Func<int, int, int, Task<KernelResult>>? ObjectFilamentCommitter { get; set; }
    internal Task? ObjectFilamentOperation { get; private set; }
    private readonly HashSet<ulong> expandedObjects = [];
    private bool buildingObjectList;

    internal IReadOnlyList<FilamentChoice> FilamentChoices()
    {
        var colors = FilamentSlots.SplitColours(Config("filament_colour"));
        var types = Config("filament_type").Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var choices = colors.Select((text, i) => new FilamentChoice(i + 1, Color.TryParse(text, out var color) ? color : Colors.Gray,
            i < types.Length ? types[i] : "")).ToList();
        if (editor.MixedFilamentPalette is { } recipes)
            choices.AddRange(recipes.OrderBy(r => r.VirtualId)
                .Select(r => new FilamentChoice(r.VirtualId, Color.TryParse(r.DisplayColor, out var color) ? color : Colors.Gray,
                    LocalText.Get("Mixed filament"), Mixed: true)));
        return choices;
    }

    /// <summary>Rows in display order: each object, then its volumes when it has more than one (every type, in the original's
    /// order: parts, negative parts, modifiers, support blockers, support enforcers, stable), its old text parts listed among them,
    /// then its decals. Parts a decal generated and orphan derived parts are not listed nor counted; Lix's precise-seam helpers
    /// (types 5..10) are not listed. <see cref="ObjectListRow.PartCount"/> counts the model parts and text parts,
    /// <see cref="ObjectListRow.VolumeCount"/> every listed volume.</summary>
    internal static IReadOnlyList<ObjectListRow> ObjectListRows(JsonElement? scene, DecalSceneState? decals = null)
    {
        var rows = new List<ObjectListRow>();
        if (scene is not { ValueKind: JsonValueKind.Object } summary || !summary.TryGetProperty("objects", out var objects)
            || objects.ValueKind != JsonValueKind.Array) return rows;
        for (var o = 0; o < objects.GetArrayLength(); o++)
        {
            var obj = objects[o];
            var parts = new List<ObjectListRow>();
            var decalObject = decals?.Object(o);
            var derived = decalObject?.DerivedParts.ToHashSet() ?? [];
            var textParts = decals?.TextParts.GetValueOrDefault(o) ?? [];
            if (obj.TryGetProperty("volumes", out var volumes) && volumes.ValueKind == JsonValueKind.Array)
                for (var v = 0; v < volumes.GetArrayLength(); v++)
                {
                    var volume = volumes[v];
                    var id = VolumeId(summary, o, v);
                    if (id is { } did && derived.Contains(did)) continue;
                    var text = id is { } tid ? textParts.FirstOrDefault(t => t.Part == tid) : null;
                    var kind = EditorSession.VolumeTypeOf(volume);
                    if (!EditorSession.IsDrawnVolumeType(kind)) continue;
                    parts.Add(new(o, v, Text(volume, "name", $"零件 {v + 1}"), Int(volume, "extruder_override", ConfigInt(volume, 0)), 0) { TextPart = text, VolumeType = kind });
                }
            // Stable by type: List.Sort is not stable, OrderBy is.
            parts = parts.OrderBy(p => p.VolumeType).ToList();
            var partCount = parts.Count(p => p.VolumeType == 0 || p.TextPart is not null);
            var decalRows = decalObject?.Decals.Select(d => new ObjectListRow(o, -1, d.Source.Text ?? "", d.MainGroup?.Filament ?? 1, 0) { DecalKey = d.Key }).ToArray() ?? [];
            rows.Add(new(o, -1, Text(obj, "name", $"对象 {o + 1}"), Math.Max(1, Int(obj, "extruder", ConfigInt(obj, 1))), partCount)
                { DecalCount = decalRows.Length, VolumeCount = parts.Count, RangeCount = LayerRangeRules.Read(summary, o)?.Count ?? 0, InstanceCount = EditorSession.InstanceCount(summary, o) });
            if (parts.Count > 1 || parts.Any(p => p.TextPart is not null)) rows.AddRange(parts);
            rows.AddRange(decalRows);
        }
        return rows;
        static string Text(JsonElement e, string key, string fallback) =>
            e.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString()! : fallback;
        static int Int(JsonElement e, string key, int fallback) =>
            e.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : fallback;
        static int ConfigInt(JsonElement e, int fallback) =>
            e.TryGetProperty("config", out var config) && config.ValueKind == JsonValueKind.Object && config.TryGetProperty("extruder", out var value)
            && value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var number) ? number : fallback;
    }

    private Control CreateObjectList(SceneSnapshot sceneSnapshot)
    {
        var rows = ObjectListRows(sceneSnapshot.Geometry?.Json, editor.DecalScene.Revision == sceneSnapshot.Revision ? editor.DecalScene : null);
        var panel = new StackPanel { Name = "ObjectList", Spacing = 0, Margin = new Thickness(12, 2, 12, 6) };
        if (rows.Count == 0) return panel;
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,124"), Height = 26 };
        header.Children.Add(new TextBlock { Text = "对象", FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0) });
        AddAt(header, new TextBlock { Text = "耗材", FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 0, 0) }, column: 1);
        panel.Children.Add(new Border { Child = header, Background = ThemePalette.Brush("#F2F2F2"), CornerRadius = new CornerRadius(4, 4, 0, 0) });
        var editable = sceneSnapshot.ProjectAuthority is null || ParameterReadOnlyReason(sceneSnapshot) is null;
        var choices = FilamentChoices();
        var objectFilament = 1;
        var objectIds = ObjectIds(sceneSnapshot.Geometry?.Json);
        var body = new StackPanel();
        buildingObjectList = true;
        try
        {
            for (var k = 0; k < rows.Count; k++)
            {
                var row = rows[k];
                var objectId = row.ObjectIndex < objectIds.Count ? objectIds[row.ObjectIndex] : (ulong)row.ObjectIndex;
                if (row.DecalKey is null)
                {
                    if (row.VolumeIndex < 0) objectFilament = row.Selected;
                    if (row.VolumeIndex < 0 || expandedObjects.Contains(objectId))
                        body.Children.Add(row.TextPart is not null ? CreateTextPartRow(row) : CreateObjectRow(row, objectId, choices, editable, objectFilament));
                }
                else if (expandedObjects.Contains(objectId)) body.Children.Add(CreateDecalRow(row, choices));
                // "Instances" and the instance rows last (the original appends the instance root after the volumes).
                if (expandedObjects.Contains(objectId) && (k + 1 == rows.Count || rows[k + 1].ObjectIndex != row.ObjectIndex))
                    foreach (var instanceRow in CreateInstanceRows(row.ObjectIndex)) body.Children.Add(instanceRow);
            }
        }
        finally { buildingObjectList = false; }
        panel.Children.Add(new Border { Child = body, BorderBrush = ThemePalette.Brush("#DCDCDC"), BorderThickness = new Thickness(1, 0, 1, 1), CornerRadius = new CornerRadius(0, 0, 4, 4) });
        if (!editable)
            panel.Children.Add(new TextBlock { Name = "ObjectListHint", Text = ObjectListProjectHint, Foreground = Brushes.Gray, FontSize = 11, Margin = new Thickness(2, 4, 0, 0), TextWrapping = TextWrapping.Wrap });
        return panel;
    }

    private static List<ulong> ObjectIds(JsonElement? scene)
    {
        var ids = new List<ulong>();
        if (scene is { ValueKind: JsonValueKind.Object } summary && summary.TryGetProperty("objects", out var objects) && objects.ValueKind == JsonValueKind.Array)
            foreach (var obj in objects.EnumerateArray())
                ids.Add(obj.TryGetProperty("object_id", out var id) && id.TryGetUInt64(out var value) ? value
                    : obj.TryGetProperty("id", out var projectId) && projectId.TryGetUInt64(out var stable) ? stable : (ulong)ids.Count);
        return ids;
    }

    private Control CreateObjectRow(ObjectListRow row, ulong objectId, IReadOnlyList<FilamentChoice> filaments, bool editable, int objectFilament, bool settingsEditable = true)
    {
        var part = row.VolumeIndex >= 0;
        // Bambu's object list row: expander, type icon and name, then the icon columns (variable height, printable, filament, painting,
        // editing).
        var grid = ObjectTreeGrid(part ? $"ObjectRow_{row.ObjectIndex}_{row.VolumeIndex}" : $"ObjectRow_{row.ObjectIndex}", part ? 2 : 1);
        // A rebuilt row shows the selection itself: a rebuild after a busy operation replaces the rows ApplySelection styled. In the UI
        // Automation tree with its name as AutomationId and the selection as ItemStatus, so real-desktop checks read rows read-only.
        Avalonia.Automation.AutomationProperties.SetName(grid, row.Name);
        MarkRow(grid, TreeRowSelected(editor.Selection, grid.Name!));
        grid.PointerPressed += (_, e) => ObjectRowPressed(row, e);
        if (!part && (row.VolumeCount > 1 || row.PartCount > 1 || row.DecalCount > 0 || row.RangeCount > 0 || row.InstanceCount > 1 || editor.DecalScene.TextParts.ContainsKey(row.ObjectIndex)))
        {
            var expanded = expandedObjects.Contains(objectId);
            grid.Children.Add(ObjectTreeExpander($"ObjectExpand_{row.ObjectIndex}", expanded, expanded ? "收起零件" : "展开零件",
                () => { if (!expandedObjects.Remove(objectId)) expandedObjects.Add(objectId); RefreshSidebar(); }));
        }
        var nameCell = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Spacing = 4, Margin = new Thickness(2, 0, 0, 0) };
        if (ObjectTreeWarningCell(row) is { } warning) nameCell.Children.Add(warning);
        if (part) nameCell.Children.Add(VolumeTypeIcon(row));
        var name = ObjectTreeText(row.Name, part ? ObjectTreeSubInk : ShellStyles.Ink);
        name.Name = part ? $"ObjectName_{row.ObjectIndex}_{row.VolumeIndex}" : $"ObjectName_{row.ObjectIndex}";
        ToolTip.SetTip(name, row.Name);
        nameCell.Children.Add(name);
        AddAt(grid, new Panel { Children = { nameCell }, ClipToBounds = true }, column: 1);
        // a double-click on the name edits it in place (as the generic wxDataViewCtrl; Bambu does not frame the object)
        name.DoubleTapped += (_, e) =>
        {
            if (IsPreviewMode || row.TextPart is not null) return;
            e.Handled = true;
            BeginObjectTreeRename(grid, row.Name, allowEmpty: false, text => RenameObjectFromListAsync(row.ObjectIndex, row.VolumeIndex, text));
        };
        var snapshot = editor.Document.Snapshot();
        if (!part)
        {
            if (ObjectTreeHeightCell(row.ObjectIndex) is { } height) AddAt(grid, height, column: ObjectTreeColumnIndex(ObjectTreeColumn.Height));
            AddAt(grid, ObjectTreePrintableCell($"ObjectPrintable_{row.ObjectIndex}", row.ObjectIndex, -1), column: ObjectTreeColumnIndex(ObjectTreeColumn.Print));
            foreach (var (target, column) in new[] { (PaintTarget.Support, ObjectTreeColumn.Support), (PaintTarget.FuzzySkin, ObjectTreeColumn.FuzzySkin), (PaintTarget.Color, ObjectTreeColumn.Color) })
                if (objectTreeLayout.Shows(column) && ObjectTreePaintCell(snapshot, row.ObjectIndex, target) is { } paint) AddAt(grid, paint, column: ObjectTreeColumnIndex(column));
            if (objectTreeLayout.Sinking && ObjectTreeSinkingCell(row.ObjectIndex) is { } sinking) AddAt(grid, sinking, column: ObjectTreeColumnIndex(ObjectTreeColumn.Sinking));
        }
        // Only parts and modifiers get an extruder column and settings: negative parts and support volumes have neither.
        if (part && row.VolumeType is not (0 or 2)) return grid;
        if (ObjectTreeEditingCell(part ? $"ObjectReset_{row.ObjectIndex}_{row.VolumeIndex}" : $"ObjectReset_{row.ObjectIndex}", row.ObjectIndex, row.VolumeIndex, settingsEditable) is { } editing)
            AddAt(grid, editing, column: ObjectTreeColumnIndex(ObjectTreeColumn.Editing));
        // "跟随对象" shows the object's current filament colour; a modifier's 0 is "default".
        var inherited = filaments.FirstOrDefault(x => x.Index == objectFilament);
        var follow = row.VolumeType == 2 ? new FilamentChoice(0, Colors.Gray, LocalText.Get("default"))
            : new FilamentChoice(0, inherited?.Color ?? Colors.Gray, FollowObjectText, objectFilament);
        var choices = (part ? new[] { follow }.Concat(filaments) : filaments).ToList();
        // A value the filament list does not have (e.g. from a file with more filaments) still shows as itself.
        if (!choices.Any(x => x.Index == row.Selected)) choices.Add(new(row.Selected, Colors.Gray, "不可用"));
        var combo = ObjectTreeFilamentCombo(part ? $"ObjectFilament_{row.ObjectIndex}_{row.VolumeIndex}" : $"ObjectFilament_{row.ObjectIndex}",
            choices, choices.First(x => x.Index == row.Selected), editable && !busy && !closing);
        // Bambu hides the filament column with one filament (set_filament_column_hidden); the combo stays for the commands.
        combo.IsVisible = objectTreeLayout.Filament;
        ToolTip.SetTip(combo, part ? "零件耗材" : "对象耗材");
        combo.SelectionChanged += (_, _) =>
        {
            if (buildingObjectList || rebuildingSidebar || combo.SelectedItem is not FilamentChoice selected || selected.Index == row.Selected) return;
            ObjectFilamentOperation = CommitObjectFilament(row.ObjectIndex, row.VolumeIndex, selected.Index);
        };
        AddAt(grid, combo, column: ObjectTreeColumnIndex(ObjectTreeColumn.Filament));
        BindMixedFilamentDrop(grid, row.ObjectIndex, row.VolumeIndex, editable);
        return grid;
    }

    /// <summary>Icon names of the volume types and the type names of the Change type dialog.</summary>
    internal static readonly (string Icon, string Name)[] VolumeTypeIcons =
    [
        ("menu_add_part", "Part"), ("menu_add_negative", "Negative Part"), ("menu_add_modifier", "Modifier"),
        ("menu_support_blocker", "Support Blocker"), ("menu_support_enforcer", "Support Enforcer"),
    ];

    private static Control VolumeTypeIcon(ObjectListRow row)
    {
        var (icon, typeName) = VolumeTypeIcons[Math.Clamp(row.VolumeType, 0, VolumeTypeIcons.Length - 1)];
        // a text part has Bambu's text volume icon of its type
        if (row.TextPart is not null && row.VolumeType <= 2) icon = TextVolumeIcon(false, row.VolumeType);
        var image = new Avalonia.Svg.Skia.Svg(new Uri("avares://Vela.Desktop/")) { Width = 14, Height = 14,
            Path = "avares://Vela.Desktop/Assets/Images/" + icon + ".svg", Name = $"VolumeType_{row.ObjectIndex}_{row.VolumeIndex}",
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        image.Tag = row.VolumeType;
        ToolTip.SetTip(image, LocalText.Get(typeName));
        return image;
    }

    internal static Control FilamentChip(FilamentChoice? choice)
    {
        if (choice is null) return new TextBlock();
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        var c = choice.Color;
        var number = choice.FollowsObject ? choice.Inherited : choice.Index;
        if (choice.FollowsObject && number == 0)
            return new TextBlock { Text = choice.Type, VerticalAlignment = VerticalAlignment.Center, FontSize = ShellStyles.BodyFontSize };
        var chip = ShellStyles.FilamentBadge(c, number > 0 ? number.ToString(System.Globalization.CultureInfo.InvariantCulture) : "");
        if (choice.FollowsObject) { chip.Opacity = 0.6; chip.BorderBrush = ThemePalette.Brush("#6B6B6B"); }
        row.Children.Add(chip);
        row.Children.Add(new TextBlock { Text = choice.Type, VerticalAlignment = VerticalAlignment.Center, FontSize = ShellStyles.BodyFontSize });
        return row;
    }

    private async Task CommitObjectFilament(int objectIndex, int volumeIndex, int filament)
    {
        if (busy || closing) { RefreshSidebar(); return; }
        var result = await ApplyObjectFilamentAsync(objectIndex, volumeIndex, filament);
        if (closing || result.IsSuccess) return;
        await ShowError(result.ErrorCode, result.Message, operation: SceneOperation.ObjectFilament);
    }

    /// <summary>The filament of an object (<paramref name="volumeIndex"/> -1) or of a part, as one step on the busy card; the scene is
    /// drawn again and the status line says what happened. The caller has tested that nothing else runs and reports a failure (the
    /// window in a dialog, the command line in its reply).</summary>
    private async Task<KernelResult> ApplyObjectFilamentAsync(int objectIndex, int volumeIndex, int filament)
    {
        busy = true; UpdateAvailability();
        KernelResult result;
        try { result = await SceneWorkAsync(ApplyingEditText, () => ObjectFilamentCommitter is { } committer ? committer(objectIndex, volumeIndex, filament) : editor.SetObjectFilamentAsync(objectIndex, volumeIndex, filament)); }
        catch (Exception ex) { result = new(ErrorCode.InternalError, ex.Message); }
        finally { busy = false; }
        if (closing) return result;
        ApplySceneChange();
        status.Text = !result.IsSuccess ? OperationFailureText.Line(SceneOperation.ObjectFilament, result.ErrorCode, result.Message)
            : volumeIndex < 0 ? $"已将对象 {objectIndex + 1} 设为耗材 {filament}" : filament == 0 ? $"零件已改为跟随对象耗材" : $"已将零件设为耗材 {filament}";
        return result;
    }

    /// <summary>The command line's param.set extruder on an object or a part: the step of the object list's filament box (and of a
    /// number key on the selected object or part). Busy while another operation runs.</summary>
    internal async Task<KernelResult> CliSetObjectFilamentAsync(int objectIndex, int volumeIndex, int filament) =>
        busy || closing ? new(ErrorCode.Busy, "The project is busy.") : await ApplyObjectFilamentAsync(objectIndex, volumeIndex, filament);
}
