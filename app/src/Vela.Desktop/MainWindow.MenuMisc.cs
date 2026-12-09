using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Vela.Application;
using Vela.Contracts;
using Vela.Desktop.ContextMenus;

namespace Vela.Desktop;

// Context-menu items: Add Primitive and Add Handy models of the empty-space and plate menus, Printable of the object and
// multi-selection menus, Flush Options of the object menu, Show Labels of the empty-space menu. Each runs on the centred busy
// card, one operation at a time, through the commands the window already uses.
public sealed partial class MainWindow
{
    internal Func<string, Task<bool>>? StringHellPrompt { get; set; }
    internal Func<string, string, double, CancellationToken, Task<KernelResult>>? PrimitiveAdder { get; set; }
    internal Func<IReadOnlyList<(int Object, int Instance)>, bool, CancellationToken, Task<KernelResult>>? PrintableCommitter { get; set; }

    /// <summary>Object labels shown: off at start, not saved.</summary>
    internal bool ObjectLabelsShown { get; private set; }

    private ContextMenuFacts MenuMiscFacts(ContextMenuFacts facts, ContextMenuKind? kind)
    {
        var snapshot = editor.Document.Snapshot();
        var scene = snapshot.Geometry?.Json;
        var free = !busy && !closing && !editor.IsSlicing;
        var targets = PrintableItems(editor.Selection, scene);
        var (flushShown, flushObject) = FlushOptionsTarget(snapshot);
        var flush = flushObject is { } o && EditorSession.ParameterTarget(snapshot, o, -1) is { } target
            ? EditorSession.ObjectParameterConfiguration(snapshot, target) : null;
        return facts with
        {
            CanAddPrimitive = free && editor.PrimitiveModelServed && PrimitiveSide() > 0,
            CanAddStandaloneText = editor.Selection.IsEmpty && (UseOldTextTool ? DecalToolReason() : TextToolReason()) is null,
            CanSetPrintable = free && editor.PrintableServed && targets.Count > 0,
            PrintableChecked = kind is ContextMenuKind.MultiObjects
                ? targets.All(t => EditorSession.InstancePrintable(scene, t.Object, Math.Max(0, t.Instance)))
                : targets.Count > 0 && EditorSession.InstancePrintable(scene, targets[0].Object, Math.Max(0, targets[0].Instance)),
            FlushOptionsShown = flushShown,
            CanFlush = ConfigBool(Config("enable_prime_tower")) && ObjectParametersAvailable && ParameterReadOnlyReason(snapshot) is null,
            FlushIntoInfillChecked = FlushValue(flush, ContextMenuTables.FlushIntoInfill),
            FlushIntoObjectsChecked = FlushValue(flush, ContextMenuTables.FlushIntoObjects),
            FlushIntoSupportChecked = FlushValue(flush, ContextMenuTables.FlushIntoSupport),
            ViewShown = !IsPreviewMode,
            LabelsShown = ObjectLabelsShown,
        };
    }

    private static bool ConfigBool(string? value) => value is "1" or "true" or "True";

    private static bool FlushValue(string? configuration, string key)
    {
        if (configuration is null) return false;
        using var json = JsonDocument.Parse(configuration);
        return json.RootElement.TryGetProperty(key, out var value) && (value.ValueKind == JsonValueKind.True
            || value.ValueKind == JsonValueKind.String && ConfigBool(value.GetString()));
    }

    /// <summary>The selected objects / instances as list items: an instance of an object with several instances is that instance;
    /// otherwise the whole object (instance -1). Parts are skipped.</summary>
    internal static IReadOnlyList<(int Object, int Instance)> PrintableItems(SceneSelection selection, JsonElement? scene)
    {
        var items = new List<(int, int)>();
        foreach (var item in selection.Items)
        {
            if (item.VolumeIndex >= 0) continue;
            var instance = item.InstanceIndex >= 0 && InstanceCount(scene, item.ObjectIndex) > 1 ? item.InstanceIndex : -1;
            if (!items.Contains((item.ObjectIndex, instance))) items.Add((item.ObjectIndex, instance));
        }
        return items;
    }

    private static int InstanceCount(JsonElement? scene, int objectIndex) =>
        scene is { ValueKind: JsonValueKind.Object } s && s.TryGetProperty("objects", out var objects) && objectIndex >= 0 && objectIndex < objects.GetArrayLength()
        && objects[objectIndex].TryGetProperty("instances", out var instances) && instances.ValueKind == JsonValueKind.Array ? instances.GetArrayLength() : 0;

    /// <summary>One object selected, all of it on the current plate (here: its selected instances are members of the plate), and the
    /// plate's extruders not all the same. Returns whether the item shows and the object.</summary>
    private (bool Shown, int? Object) FlushOptionsTarget(SceneSnapshot snapshot)
    {
        var selection = editor.Selection;
        if (selection.IsEmpty || selection.Items.Any(i => i.VolumeIndex >= 0) || selection.Items.Select(i => i.ObjectIndex).Distinct().Count() != 1) return (false, null);
        var plates = editor.Plates;
        if (plates.Count == 0) return (false, null);
        var plate = plates[Math.Clamp(editor.ActivePlateIndex, 0, plates.Count - 1)];
        var o = selection.Items[0].ObjectIndex;
        var instances = selection.Items.Any(i => i.InstanceIndex < 0)
            ? Enumerable.Range(0, InstanceCount(snapshot.Geometry?.Json, o))
            : selection.Items.Select(i => i.InstanceIndex);
        if (!instances.All(i => PlateHolds(snapshot, plate, o, i))) return (false, o);
        return (PlateExtruders(snapshot, plate).Count > 1, o);
    }

    /// <summary>The scene lists plate members (complete projects; model scenes of an engine with model-mode plates). Otherwise
    /// there is one plate and it holds every instance.</summary>
    private static bool PlateMembersKnown(SceneSnapshot snapshot) => snapshot.ProjectAuthority is not null
        || snapshot.Geometry?.Json is { ValueKind: JsonValueKind.Object } scene && scene.TryGetProperty("plates", out var layout) && layout.ValueKind == JsonValueKind.Object
            && layout.TryGetProperty("plates", out var list) && list.ValueKind == JsonValueKind.Array && list.GetArrayLength() > 0;

    private static bool PlateHolds(SceneSnapshot snapshot, PlateView plate, int objectIndex, int instanceIndex) =>
        !PlateMembersKnown(snapshot) || plate.Members.Contains(new PlateMember(objectIndex, instanceIndex));

    /// <summary>The extruders the plate uses, for the parts the app knows: each object's filament, its parts' and modifiers' own
    /// filaments, and a painted object counted as using another one (its painted states are not read here).</summary>
    internal static HashSet<int> PlateExtruders(SceneSnapshot snapshot, PlateView plate)
    {
        var used = new HashSet<int>();
        if (snapshot.Geometry?.Json is not { ValueKind: JsonValueKind.Object } scene || !scene.TryGetProperty("objects", out var objects)) return used;
        var onPlate = PlateMembersKnown(snapshot) ? plate.Members.Select(m => m.ObjectIndex).Distinct() : Enumerable.Range(0, objects.GetArrayLength());
        foreach (var o in onPlate)
        {
            if (o < 0 || o >= objects.GetArrayLength()) continue;
            var obj = objects[o];
            var own = Math.Max(1, Extruder(obj, "extruder", 1));
            used.Add(own);
            if (obj.TryGetProperty("volumes", out var volumes) && volumes.ValueKind == JsonValueKind.Array)
                foreach (var v in volumes.EnumerateArray())
                {
                    var type = EditorSession.VolumeTypeOf(v);
                    if (type is not (0 or 2)) continue;
                    var part = Extruder(v, "extruder_override", 0);
                    if (part > 0) used.Add(part);
                }
            if (snapshot.Paint is { IsEmpty: false } paint && paint.Volumes.Any(p => p.ObjectIndex == o && p.Target == PaintTarget.Color && p.FacetCount > 0))
                used.Add(-1 - o);
        }
        return used;

        static int Extruder(JsonElement e, string key, int fallback)
        {
            if (e.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) return number;
            return e.TryGetProperty("config", out var config) && config.ValueKind == JsonValueKind.Object && config.TryGetProperty("extruder", out var text)
                && text.ValueKind == JsonValueKind.String && int.TryParse(text.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : fallback;
        }
    }

    /// <summary>The primitive's edge: 0.1 x the longer side of the bed; 0 without a bed.</summary>
    internal double PrimitiveSide() =>
        viewport.BedBounds is { } bed ? 0.1 * Math.Max(bed.Maximum.X - bed.Minimum.X, bed.Maximum.Y - bed.Minimum.Y) : 0;

    /// <summary>Add Primitive: a new object named after the shape, added as Add Models adds a file. Its progress shows on the scene
    /// card at the lower right with Cancel; the window stays busy, so no second command starts meanwhile.</summary>
    internal async Task AddPrimitiveObjectAsync(string shape)
    {
        if (busy || closing) return;
        var side = PrimitiveSide();
        if (side <= 0 || !(await PrepareWorkspaceNavigationAsync()).IsSuccess || busy || closing) return;
        if (TransformsPending) await FlushTransformsAsync();
        using var cancel = new CancellationTokenSource();
        busy = true; UpdateAvailability();
        BeginPlateProgress("Add Primitive", indeterminate: true, cancel.Cancel);
        KernelResult result;
        try
        {
            result = await (PrimitiveAdder ?? editor.AddPrimitiveObjectAsync)(shape, LocalText.Get(shape), side, cancel.Token);
            if (result.IsSuccess && !closing) await viewport.PrepareSceneAsync(editor.Meshes);
        }
        catch (Exception ex) { result = new(ErrorCode.InternalError, ex.Message); }
        finally { busy = false; EndPlateProgress(); }
        if (closing) return;
        if (result.IsSuccess) { SelectMode(false); RefreshScene(); status.Text = ""; return; }
        UpdateAvailability();
        if (result.ErrorCode == ErrorCode.Cancelled) return;
        Vela.Application.Diagnostics.AppLog.Warning("model-edit", "add primitive failed: " + result.ErrorCode + (string.IsNullOrWhiteSpace(result.Message) ? "" : ": " + result.Message));
        await ShowError(result.ErrorCode, result.Message);
    }

    /// <summary>Add Primitive Text: no object selected, a new text object; the text tool opens a new standalone text, placed with its
    /// "Place on plate" button.</summary>
    private Task AddStandaloneText()
    {
        if (closing || !editor.Selection.IsEmpty) return Task.CompletedTask;
        if (!UseOldTextTool) return OpenTextToolAsync();
        OpenDecalTool();
        return Task.CompletedTask;
    }

    /// <summary>Add Handy models: loads the bundled file as Add Models; String Hell then suggests min_width_top_surface = 0 when
    /// only_one_wall_top is on and the threshold is above 0.</summary>
    internal async Task AddHandyModelAsync(int index)
    {
        if (busy || closing || index < 0 || index >= HandyModels.All.Count || !HandyModels.All[index].Bundled) return;
        var model = HandyModels.All[index];
        var path = HandyModels.PathOf(model);
        if (!File.Exists(path)) { await ShowError(ErrorCode.IoError, "File not found: " + model.File); return; }
        await AddModelPathsAsync([path]);
        if (closing || !model.StringHell || !SceneHasModel()) return;
        await SuggestStringHellSettingsAsync();
    }

    /// <summary>The String Hell suggestion: Yes sets min_width_top_surface to 0 in the process settings, No changes nothing.</summary>
    internal async Task SuggestStringHellSettingsAsync()
    {
        if (!ConfigBool(Config("only_one_wall_top")) || !(FloatOrPercent(Config("min_width_top_surface")) > 0)) return;
        var text = LocalText.Get(StringHellSuggestion);
        var yes = await (StringHellPrompt ?? (message => YesNoDialog(LocalText.Get("Suggestion"), message)))(text);
        if (!yes || closing || busy) return;
        await CommitParametersAsync("min_width_top_surface", new Dictionary<string, string> { ["min_width_top_surface"] = "0" });
    }

    internal const string StringHellSuggestion = "This model features text embossment on the top surface. For optimal results, it is "
        + "advisable to set the 'One Wall Threshold (min_width_top_surface)' to 0 for the 'Only One Wall on Top Surfaces' to work best.\n"
        + "Yes - Change these settings automatically\nNo  - Do not change these settings for me";

    private static double FloatOrPercent(string? value) =>
        value is { Length: > 0 } v && double.TryParse(v.TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : 0;

    private async Task<bool> YesNoDialog(string title, string message)
    {
        var accepted = false;
        var dialog = new Window { Title = title, Width = 520, SizeToContent = SizeToContent.Height, CanResize = false, Name = "StringHellSuggestion",
            WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = ShellStyles.SourceFont };
        var content = new StackPanel { Margin = new Thickness(20), Spacing = 16 };
        content.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        var buttons = ShellStyles.DialogButtonRow(8);
        var ok = TextButton("Yes", () => { accepted = true; dialog.Close(); return Task.CompletedTask; }); ok.IsDefault = true;
        var no = TextButton("No", () => { dialog.Close(); return Task.CompletedTask; }); no.IsCancel = true;
        buttons.Children.Add(ok);
        buttons.Children.Add(no);
        content.Children.Add(buttons); dialog.Content = content;
        await ShowWorkspaceDialogAsync(dialog);
        return accepted;
    }

    /// <summary>Printable: the object menu toggles the first item's flag on every selected item (an instance item that instance, an
    /// object item all its instances); the multi-selection menu sets every instance of the selected objects to "not all printable".
    /// One undo step on the busy card.</summary>
    internal async Task SetPrintableFromMenuAsync(ContextCall call)
    {
        if (busy || closing) return;
        var scene = editor.Document.Snapshot().Geometry?.Json;
        var items = PrintableItems(call.Selection, scene);
        if (items.Count == 0) return;
        bool value;
        IReadOnlyList<(int Object, int Instance)> targets;
        if (call.Kind == ContextMenuKind.MultiObjects)
        {
            value = !items.All(t => EditorSession.InstancePrintable(scene, t.Object, Math.Max(0, t.Instance)));
            targets = items.Select(t => (t.Object, -1)).Distinct().ToArray();
        }
        else
        {
            value = !EditorSession.InstancePrintable(scene, items[0].Object, Math.Max(0, items[0].Instance));
            targets = items;
        }
        await RunVolumeEditAsync(ct => (PrintableCommitter ?? editor.SetInstancesPrintableAsync)(targets, value, ct), SceneOperation.Printable);
    }

    /// <summary>Flush Options (the support item is hidden, slicing does not honour it yet): the object's own value (else the global
    /// one) flipped and written to the object; a value equal to the inherited one is written as "no override", which prints the same.</summary>
    internal Task SetFlushOptionAsync(string key, ContextCall call)
    {
        if (busy || closing || call.Selection.Items.Length == 0) return Task.CompletedTask;
        var snapshot = editor.Document.Snapshot();
        if (EditorSession.ParameterTarget(snapshot, call.Selection.Items[0].ObjectIndex, -1) is not { } target) return Task.CompletedTask;
        var current = FlushValue(EditorSession.ObjectParameterConfiguration(snapshot, target), key);
        return CommitParametersAsync(key, new Dictionary<string, string> { [key] = current ? "0" : "1" }, target: target);
    }

    internal void ToggleObjectLabels()
    {
        ObjectLabelsShown = !ObjectLabelsShown;
        objectLabels?.InvalidateVisual();
    }

    private ObjectLabelsOverlay? objectLabels;

    private Control CreateObjectLabels()
    {
        objectLabels = new ObjectLabelsOverlay(this) { Name = "ObjectLabels" };
        viewport.FrameRendered += () => { if (ObjectLabelsShown) Dispatcher.UIThread.Post(() => objectLabels?.InvalidateVisual()); };
        return objectLabels;
    }

    /// <summary>One label: an instance on the current plate, its name (with " (n)" when the object has several instances), the centre
    /// of its world bounding box (model parts) and whether it is selected.</summary>
    internal sealed record ObjectLabel(int Object, int Instance, string Text, System.Numerics.Vector3 Center, bool Selected);

    /// <summary>The labels to draw now: none while hidden, in the preview, or while a tool is open; unselected first, then selected
    /// (drawn on top).</summary>
    internal IReadOnlyList<ObjectLabel> ObjectLabelsNow()
    {
        if (!ObjectLabelsShown || IsPreviewMode || AnyModelToolOpen || ShownSceneJson is not { } scene || !scene.TryGetProperty("objects", out var objects)) return [];
        var snapshot = editor.Document.Snapshot();
        var plates = editor.Plates;
        var plate = plates.Count == 0 ? null : plates[Math.Clamp(editor.ActivePlateIndex, 0, plates.Count - 1)];
        var boxes = new Dictionary<(int, int), (System.Numerics.Vector3 Min, System.Numerics.Vector3 Max)>();
        foreach (var mesh in ShownMeshes)
        {
            if (!mesh.IsModelPart || mesh.ObjectIndex < 0) continue;
            var key = (mesh.ObjectIndex, mesh.InstanceIndex);
            if (plate is not null && !PlateHolds(snapshot, plate, key.ObjectIndex, key.InstanceIndex)) continue;
            var (lo, hi) = boxes.TryGetValue(key, out var b) ? b : (new System.Numerics.Vector3(float.MaxValue), new System.Numerics.Vector3(float.MinValue));
            var t = mesh.Transform; var v = mesh.Mesh.Vertices;
            for (var i = 0; i + 2 < v.Length; i += 3)
            {
                var w = new System.Numerics.Vector3(t[0] * v[i] + t[1] * v[i + 1] + t[2] * v[i + 2] + t[3], t[4] * v[i] + t[5] * v[i + 1] + t[6] * v[i + 2] + t[7],
                    t[8] * v[i] + t[9] * v[i + 1] + t[10] * v[i + 2] + t[11]);
                lo = System.Numerics.Vector3.Min(lo, w); hi = System.Numerics.Vector3.Max(hi, w);
            }
            boxes[key] = (lo, hi);
        }
        var labels = new List<ObjectLabel>();
        foreach (var ((o, i), (lo, hi)) in boxes)
        {
            if (o >= objects.GetArrayLength()) continue;
            var obj = objects[o];
            var name = obj.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : "";
            if (InstanceCount(scene, o) > 1) name += " (" + (i + 1).ToString(CultureInfo.InvariantCulture) + ")";
            labels.Add(new(o, i, name, (lo + hi) / 2, MainWindow.SelectionCovers(editor.Selection, o, i, -1)));
        }
        return labels.OrderBy(l => l.Selected).ThenBy(l => l.Object).ThenBy(l => l.Instance).ToArray();
    }

    /// <summary>Draws the labels over the 3D view. Not hit-testable.</summary>
    private sealed class ObjectLabelsOverlay : Control
    {
        private static readonly IBrush Fill = ThemePalette.Brush("#F0FFFFFF", "#F02D2D31");
        private static readonly IBrush TextBrush = ThemePalette.Brush("#262E30");
        private static readonly Pen Normal = new(new SolidColorBrush(Color.FromRgb(191, 191, 191)), 1.5);
        private static readonly Pen Selected = new(new SolidColorBrush(Color.FromRgb(193, 103, 55)), 3);
        private readonly MainWindow window;

        public ObjectLabelsOverlay(MainWindow window) { this.window = window; IsHitTestVisible = false; ClipToBounds = true; }

        public override void Render(DrawingContext context)
        {
            foreach (var label in window.ObjectLabelsNow())
            {
                if (window.viewport.ProjectToViewport(label.Center) is not { } at || at.X < 0 || at.Y < 0 || at.X > Bounds.Width || at.Y > Bounds.Height) continue;
                var text = new FormattedText(label.Text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface(ShellStyles.SourceFont), 12, TextBrush);
                var box = new Rect(at.X - text.Width / 2 - 8, at.Y - text.Height / 2 - 4, text.Width + 16, text.Height + 8);
                context.DrawRectangle(Fill, label.Selected ? Selected : Normal, box);
                context.DrawText(text, new Point(box.X + 8, box.Y + 4));
            }
        }
    }
}
