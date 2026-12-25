using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;
using Vela.Contracts;
using SkiaSharp;
namespace Vela.Desktop.Cli;

/// <summary>Commands an assistant needs (open to everyone like every other command): the selection, the filament colours, undo / redo
/// outside tests, and an off-screen picture of the model that does not touch the user's camera.</summary>
internal static class AssistantCommands
{
    [CliCommand("selection", Name = "get", Description = "The objects and parts selected in the project tab (object, instance, part, names), the active plate and the page.", Tags = ["read"])]
    private static Task<CliReply> SelectionGet(CliContext c)
    {
        var (window, error) = c.Workspace();
        return Task.FromResult(error ?? SelectionReply(window!));
    }

    internal static CliReply SelectionReply(MainWindow w)
    {
        var objects = w.CliEditor.Document.Snapshot().Geometry is { } g && g.Json.TryGetProperty("objects", out var list) ? list : default;
        string? Name(int o, int v)
        {
            if (objects.ValueKind != System.Text.Json.JsonValueKind.Array || o < 0 || o >= objects.GetArrayLength()) return null;
            var obj = objects[o];
            if (v < 0) return obj.TryGetProperty("name", out var n) ? n.GetString() : null;
            return obj.TryGetProperty("volumes", out var vols) && v < vols.GetArrayLength() && vols[v].TryGetProperty("name", out var vn) ? vn.GetString() : null;
        }
        var items = new JsonArray(w.CliEditor.Selection.Items.Select(x => (JsonNode?)new JsonObject
        {
            ["object"] = x.ObjectIndex, ["instance"] = x.InstanceIndex, ["part"] = x.VolumeIndex,
            ["object_name"] = Name(x.ObjectIndex, -1), ["part_name"] = x.VolumeIndex >= 0 ? Name(x.ObjectIndex, x.VolumeIndex) : null,
        }).ToArray());
        return CliContext.Ok(new JsonObject
        {
            ["selection"] = items, ["count"] = items.Count, ["active_plate"] = w.CliEditor.ActivePlateIndex, ["tab"] = w.CliTab,
            ["session"] = w.WorkspaceSessionId.ToString(),
        });
    }

    [CliCommand("selection", Name = "set", Description = "Select an object (or one of its parts) in the project tab like a click on its row in the object list; "
        + "several objects (--objects 1,3,5-9 or all) or several parts of one object (--object N --parts 0,2-4) like Ctrl+clicks on their rows. "
        + "The 3D view shows them selected. Prepare page only. Replies with the selection as selection.get does.", Tags = ["mutating"])]
    [CliArg("object", "Object index (object.list); with --parts the object whose parts are selected.")]
    [CliArg("part", "Part index within the object: select only this part.")]
    [CliArg("objects", "Several objects: indices and ranges, e.g. 1,3,5-9, or all.")]
    [CliArg("parts", "Several parts of --object: indices and ranges, e.g. 0,2-4, or all (parts of one object only, as in the object list).")]
    private static async Task<CliReply> SelectionSet(CliContext c)
    {
        var (window, error) = c.Workspace();
        if (error is not null) return error;
        var w = window!;
        if (c.Arg("objects") is not null || c.Arg("parts") is not null) return await SelectionSetMany(c, w);
        var o = c.Int("object"); var p = c.Int("part");
        if (!o.IsSuccess || o.Value is not { } obj) return CliContext.Usage(o.Message ?? "Give --object (or --objects).");
        if (!p.IsSuccess) return CliContext.Usage(p.Message!);
        if (w.CliTab != "prepare") return CliContext.Refused(ErrorCode.Unsupported, "not_in_prepare", "Objects are selected in the Prepare view (view tab prepare).");
        if (CliContext.Admit(w) is { } refused) return refused;
        var target = w.CliCheckTarget(obj, p.Value);
        if (!target.IsSuccess && target.ErrorCode == ErrorCode.InvalidArgument) return CliContext.Failed(target.ErrorCode, "not_found", target.Message!);
        if (await ObjectTransformCommands.Select(w, obj, p.Value) is { } notSelected) return notSelected;
        return await SelectionGet(c);
    }

    internal static async Task<CliReply> SelectionSetMany(CliContext c, MainWindow w)
    {
        if (c.Arg("objects") is not null && (c.Arg("parts") is not null || c.Arg("object") is not null || c.Arg("part") is not null))
            return CliContext.Usage("--objects selects whole objects: give it alone, or --object N --parts ... for parts.");
        if (c.Arg("parts") is not null && c.Arg("part") is not null) return CliContext.Usage("Give --part or --parts, not both.");
        if (w.CliTab != "prepare") return CliContext.Refused(ErrorCode.Unsupported, "not_in_prepare", "Objects are selected in the Prepare view (view tab prepare).");
        var scene = w.CliEditor.Document.Snapshot().Geometry?.Json;
        var objectCount = scene is { } json && json.TryGetProperty("objects", out var all) ? all.GetArrayLength() : 0;
        IReadOnlyList<int> objects; IReadOnlyList<int>? parts = null;
        if (c.Arg("objects") is { } list)
        {
            var parsed = IndexList.Parse(list, objectCount, "--objects");
            if (!parsed.IsSuccess) return CliContext.Usage(parsed.Message!);
            objects = parsed.Value!;
        }
        else
        {
            var o = c.Int("object");
            if (!o.IsSuccess || o.Value is not { } obj) return CliContext.Usage(o.Message ?? "--parts needs --object.");
            if (obj < 0 || obj >= objectCount) return CliContext.Failed(ErrorCode.InvalidArgument, "not_found", "No object " + obj + ".");
            var volumeCount = scene!.Value.GetProperty("objects")[obj].TryGetProperty("volumes", out var volumes) ? volumes.GetArrayLength() : 0;
            var parsed = IndexList.Parse(c.Arg("parts")!, volumeCount, "--parts");
            if (!parsed.IsSuccess) return CliContext.Usage(parsed.Message!);
            objects = [obj]; parts = parsed.Value!;
        }
        foreach (var obj in objects)
            if (w.CliCheckTarget(obj, null) is { IsSuccess: false, ErrorCode: ErrorCode.InvalidArgument } missing) return CliContext.Failed(missing.ErrorCode, "not_found", missing.Message!);
        if (CliContext.Admit(w) is { } refused) return refused;
        var selected = await w.CliSelectManyAsync(objects, parts);
        if (!selected.IsSuccess) return selected.ErrorCode == ErrorCode.Busy ? CliContext.Busy(selected.Message!) : CliContext.Failed(selected);
        return SelectionReply(w);
    }

    [CliCommand("filament", Name = "colors", Description = "The filaments of the project tab: number (as object.paint_set uses it), colour (#RRGGBB), type "
        + "and kind: physical (a loaded spool) or mixed (a mixed filament the printer makes by alternating physical ones). nozzles: how many "
        + "nozzles the printer has (on a tool changer each physical filament has a nozzle of its own).", Tags = ["read"])]
    private static async Task<CliReply> FilamentColors(CliContext c)
    {
        var (window, error) = c.Workspace();
        if (error is not null) return error;
        if (window!.CliEditor.MixedFilamentPalette is null) await window.CliEditor.GetMixedFilamentsAsync();
        var list = new JsonArray(window.FilamentChoices().Where(f => f.Index > 0).Select(f => (JsonNode?)new JsonObject
        {
            ["filament"] = f.Index, ["color"] = "#" + f.Color.R.ToString("X2", CultureInfo.InvariantCulture) + f.Color.G.ToString("X2", CultureInfo.InvariantCulture)
                + f.Color.B.ToString("X2", CultureInfo.InvariantCulture), ["type"] = f.Type, ["kind"] = f.Mixed ? "mixed" : "physical",
        }).ToArray());
        var nozzles = window.CliConfigValue("nozzle_diameter").Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length;
        return CliContext.Ok(new JsonObject { ["filaments"] = list, ["nozzles"] = Math.Max(1, nozzles) });
    }

    [CliCommand("ui", Name = "language", Description = "Test only: switch the UI language like choosing it in Preferences (the app follows at once, "
        + "plugin popups included). Without --set: the current one and the choices. Refused on the owner's instance unless --allow-owner-instance.", Tags = ["test"])]
    [CliArg("set", "The language code (en, zh_CN, zh_TW, ...).")]
    [CliArg("allow_owner_instance", "Allow this on an instance slicer-cli did not start.", Flag = true)]
    private static Task<CliReply> Language(CliContext c)
    {
        var codes = new JsonArray(LocalText.Current.Languages.Select(l => (JsonNode?)l.Code).ToArray());
        if (c.Arg("set") is { } code)
        {
            if (!DeviceCommands.IsolatedInstance && !c.Flag("allow_owner_instance"))
                return Task.FromResult(CliContext.Refused(ErrorCode.Unsupported, "owner_instance", "ui.language runs on isolated instances only (or give --allow-owner-instance)."));
            if (!LocalText.Current.Languages.Any(l => l.Code == code)) return Task.FromResult(CliContext.Usage("--set takes one of: " + codes.ToJsonString()));
            LocalText.Current.Change(code);
        }
        return Task.FromResult(CliContext.Ok(new JsonObject { ["language"] = LocalText.Current.Language, ["languages"] = codes }));
    }

    [CliCommand("ui", Name = "window", Description = "Test only: the app's top-level windows (name, title, screen position and size in pixels, "
        + "visible, owner, modal). --name picks one; --move X,Y moves it (screen pixels, like dragging its title bar); --size WxH resizes it; --shot saves it alone as a PNG; "
        + "--desktop saves the main window and its visible owned windows as they stand on the screen (their union, grey elsewhere); "
        + "--close closes the named window like its close button (never the main window). "
        + "Refused on the owner's instance unless --allow-owner-instance.", Tags = ["test"])]
    [CliArg("name", "The window's Name (or title).")]
    [CliArg("move", "X,Y: new screen position of the named window.")]
    [CliArg("size", "WxH: new size of the named window in screen pixels (like dragging its lower right corner; not below its "
        + "minimum size).")]
    [CliArg("shot", "A .png of the named window alone.")]
    [CliArg("desktop", "A .png of the main window with its owned windows where they are on screen.")]
    [CliArg("close", "Close the named window like its close button (an owned window only).", Flag = true)]
    [CliArg("allow_owner_instance", "Allow this on an instance slicer-cli did not start.", Flag = true)]
    private static Task<CliReply> Window(CliContext c)
    {
        if (!DeviceCommands.IsolatedInstance && !c.Flag("allow_owner_instance"))
            return Task.FromResult(CliContext.Refused(ErrorCode.Unsupported, "owner_instance", "ui.window runs on isolated instances only (or give --allow-owner-instance)."));
        // --move, --size, --shot and --close act on the window --name picks. Without --name they were dropped and the reply still
        // said ok: a run "resized" its window that way and went on with the size it had (2026-12-23). The app has several
        // top-level windows without an owner, so there is no window to fall back to.
        if (c.Arg("name") is null && (new[] { "move", "size", "shot" }.FirstOrDefault(a => c.Arg(a) is not null) ?? (c.Flag("close") ? "close" : null)) is { } orphan)
            return Task.FromResult(CliContext.Usage("--" + orphan + " needs --name <window>: the Name or title of one of the windows ui.window lists."));
        var all = (Avalonia.Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.Windows.ToArray() ?? [];
        JsonObject Describe(Avalonia.Controls.Window w) => new()
        {
            ["name"] = w.Name, ["title"] = w.Title, ["x"] = w.Position.X, ["y"] = w.Position.Y,
            ["width"] = Math.Round(w.Bounds.Width * w.RenderScaling), ["height"] = Math.Round(w.Bounds.Height * w.RenderScaling),
            ["visible"] = w.IsVisible, ["modal"] = w.IsDialog, ["owner"] = (w.Owner as Avalonia.Controls.Window)?.Name ?? (w.Owner as Avalonia.Controls.Window)?.Title,
            ["in_taskbar"] = NoActivateHook.InTaskbar(w), ["active"] = w.IsActive,
        };
        var reply = new JsonObject();
        if (c.Arg("name") is { } name)
        {
            if (all.FirstOrDefault(w => w.Name == name || w.Title == name) is not { } target)
                return Task.FromResult(CliContext.Failed(ErrorCode.InvalidArgument, "not_found", "No window " + name + "."));
            if (c.Arg("move") is { } move)
            {
                var xy = move.Split(',');
                if (xy.Length != 2 || !int.TryParse(xy[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var x) || !int.TryParse(xy[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var y))
                    return Task.FromResult(CliContext.Usage("--move takes X,Y."));
                target.Position = new Avalonia.PixelPoint(x, y);
            }
            if (c.Arg("size") is { } size)
            {
                var wh = size.ToLowerInvariant().Split('x');
                if (wh.Length != 2 || !int.TryParse(wh[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pw) || !int.TryParse(wh[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ph) || pw < 1 || ph < 1)
                    return Task.FromResult(CliContext.Usage("--size takes WxH."));
                if (!target.CanResize) return Task.FromResult(CliContext.Refused(ErrorCode.InvalidArgument, "not_resizable", "The window " + name + " cannot be resized."));
                var scale = target.RenderScaling;
                target.Width = Math.Max(target.MinWidth, Math.Min(target.MaxWidth, pw / scale));
                target.Height = Math.Max(target.MinHeight, Math.Min(target.MaxHeight, ph / scale));
            }
            if (c.Arg("shot") is { } shot)
            {
                var saved = WindowCapture.Save(target, Path.GetFullPath(shot));
                if (!saved.IsSuccess) return Task.FromResult(CliContext.Failed(new KernelResult(saved.ErrorCode, saved.Message)));
                reply["shot"] = Path.GetFullPath(shot);
            }
            reply["window"] = Describe(target);
            if (c.Flag("close"))
            {
                if (target.Owner is null) return Task.FromResult(CliContext.Refused(ErrorCode.InvalidArgument, "main_window", "ui.window --close closes owned windows only."));
                target.Close();
                reply["closed"] = true;
            }
        }
        if (c.Arg("desktop") is { } desktop)
        {
            var main = all.FirstOrDefault(w => w.Owner is null && w.IsVisible && all.Any(o => o.Owner == w)) ?? all.FirstOrDefault(w => w.Owner is null && w.IsVisible);
            if (main is null) return Task.FromResult(CliContext.Failed(ErrorCode.InvalidArgument, "not_found", "No main window is shown."));
            var saved = WindowCapture.SaveDesktop(main, all.Where(w => w.Owner == main && w.IsVisible).Cast<Avalonia.Controls.TopLevel>().ToArray(), Path.GetFullPath(desktop));
            if (!saved.IsSuccess) return Task.FromResult(CliContext.Failed(new KernelResult(saved.ErrorCode, saved.Message)));
            reply["desktop"] = Path.GetFullPath(desktop);
        }
        reply["windows"] = new JsonArray(all.Select(w => (JsonNode?)Describe(w)).ToArray());
        return Task.FromResult(CliContext.Ok(reply));
    }

    [CliCommand("edit", Name = "undo", Description = "Undo like Ctrl+Z (one step, or --steps n). Replies once the steps are shown, with the "
        + "revision and what can still be undone or redone. \"transforms_pending\": true means the app still holds a move, rotation or scale "
        + "the engine does not have (a step of such a change is undone in the app only, the revision stays): object.list's min / max and "
        + "plate.list's objects lag until the app synchronises; --wait synchronises before the reply. \"undone\" counts the steps that ran. "
        + "\"notice\" is what the status line says about the last step tried, null when it ran whole: a step the engine could only take part "
        + "of (the project then shows what the engine holds), moves the engine refused (the object is back where it was; when they had to go "
        + "to the engine before the step, the step did not run), or why a further step did not run.", Tags = ["mutating"])]
    [CliArg("steps", "How many steps (default 1, at most 100).")]
    [CliArg("wait", "Also synchronise with the engine (object.list's min / max and plate.list are current afterwards).", Flag = true)]
    private static Task<CliReply> Undo(CliContext c) => History(c, redo: false);

    [CliCommand("edit", Name = "redo", Description = "Redo like Ctrl+Y (one step, or --steps n). Replies once the steps are shown; "
        + "\"redone\", \"transforms_pending\", \"notice\" and --wait as edit.undo.", Tags = ["mutating"])]
    [CliArg("steps", "How many steps (default 1, at most 100).")]
    [CliArg("wait", "Also synchronise with the engine (object.list's min / max and plate.list are current afterwards).", Flag = true)]
    private static Task<CliReply> Redo(CliContext c) => History(c, redo: true);

    private static async Task<CliReply> History(CliContext c, bool redo)
    {
        var (window, error) = c.Workspace();
        return error ?? await HistoryOn(c, window!, redo);
    }

    internal static async Task<CliReply> HistoryOn(CliContext c, MainWindow w, bool redo)
    {
        var steps = c.Int("steps");
        if (!steps.IsSuccess) return CliContext.Usage(steps.Message!);
        var count = steps.Value ?? 1;
        if (count is < 1 or > 100) return CliContext.Usage("--steps takes 1 to 100.");
        var before = w.CliEditor.Document.Revision;
        var transforms = w.CliEditor.Document.Snapshot().Transforms;
        var done = 0;
        for (var i = 0; i < count; i++)
        {
            if (CliContext.Admit(w) is { } refused) return done == 0 ? refused : Reply(w, before, done, redo);
            if (!(redo ? w.CliEditor.Document.CanRedo : w.CliEditor.Document.CanUndo)) break;
            await w.RunHistoryFromCli(redo);
            if (!w.CliHistoryRan) break;
            done++;
        }
        // No step ran, but the moves the app held went to the engine or came back on the way: the reply says so, with the notice.
        if (done == 0 && w.CliEditor.Document.Revision == before && ReferenceEquals(w.CliEditor.Document.Snapshot().Transforms, transforms))
            return CliContext.Refused(ErrorCode.InvalidArgument, redo ? "nothing_to_redo" : "nothing_to_undo", redo ? "There is nothing to redo." : "There is nothing to undo.");
        // --wait as object.move's: the moves the steps left in the app go to the engine before the reply
        if (c.Flag("wait") && w.TransformsPending && await w.FlushTransformsAsync() is { IsSuccess: false } failed)
            return CliContext.Failed(failed.ErrorCode, "sync_failed", failed.Message ?? "The engine refused the change; the object is back where it was.");
        return Reply(w, before, done, redo);
    }

    private static CliReply Reply(MainWindow w, long before, int done, bool redo) => CliContext.Ok(new JsonObject
    {
        [redo ? "redone" : "undone"] = done, ["revision_before"] = before, ["revision"] = w.CliEditor.Document.Revision,
        ["can_undo"] = w.CliEditor.Document.CanUndo, ["can_redo"] = w.CliEditor.Document.CanRedo, ["transforms_pending"] = w.TransformsPending,
        // what the status line says about the last step tried: a step the engine could only take part of, moves it refused, or why a
        // further step did not run
        ["notice"] = w.CliHistoryNotice is { Length: > 0 } notice ? notice : null,
    });

    [CliCommand("view", Name = "camera", Description = "The 3D view's camera as the user left it, read only (D-AUT-004): backward (unit "
        + "direction from the target toward the eye), screen right and up, target (mm), distance (eye to target, mm), zoom (physical pixels per mm "
        + "at the target), perspective or orthographic, and the view's size in physical pixels. An assistant uses it to line a photo up with "
        + "the model as the user turned it.", Tags = ["read"])]
    private static Task<CliReply> Camera(CliContext c)
    {
        var (window, error) = c.Workspace();
        if (error is not null) return Task.FromResult(error);
        var viewport = window!.PaintViewport;
        var s = viewport.Camera;
        var scale = Avalonia.Controls.TopLevel.GetTopLevel(viewport)?.RenderScaling ?? 1;
        static JsonArray V(Vector3 v) => new(Math.Round(v.X, 6), Math.Round(v.Y, 6), Math.Round(v.Z, 6));
        return Task.FromResult(CliContext.Ok(new JsonObject
        {
            ["backward"] = V(s.Backward), ["right"] = V(s.Right), ["up"] = V(s.Up), ["target"] = V(s.Target),
            ["distance"] = Math.Round(s.Distance, 3), ["zoom"] = Math.Round(s.Zoom, 6), ["perspective"] = s.Perspective,
            ["width"] = (int)Math.Round(viewport.Bounds.Width * scale), ["height"] = (int)Math.Round(viewport.Bounds.Height * scale),
            ["tab"] = window.CliTab,
        }));
    }

    [CliCommand("view", Name = "render", Description = "Draw the model off screen into a PNG from a fixed side (front, back, left, right, top, bottom, iso), "
        + "with its colour paint, without touching the user's camera or window (works while minimized). Orthographic, flat light from the viewer, "
        + "transparent background. Replies with the picture's projection (pixel = (dot(p - center, right), dot(p - center, up)) / mm_per_pixel from the "
        + "image centre, up is up), so a picture can be matched to the mesh. The engine's scene: a move not synchronised yet is not in it.", Tags = ["read"])]
    [CliArg("path", "Target .png file.", Positional = true, Required = true)]
    [CliArg("object", "Only this object (instance 0); default: every object.")]
    [CliArg("from", "front (-Y), back (+Y), left (-X), right (+X), top (+Z), bottom (-Z) or iso (front right above); default iso.")]
    [CliArg("size", "Width x height in pixels, e.g. 800x800 (default 800x800, at most 4096 each).")]
    [CliArg("background", "Background colour #RRGGBB (default transparent).")]
    [CliArg("paint", "Draw this paint instead of the part's own (a file like object.paint_set takes: one filament number per triangle) on "
        + "the part --object / --part names; the model is not changed. For a preview of a paint before it is written.")]
    [CliArg("part", "With --paint: the part (as object.paint_set); may be left out when the object has one model part.")]
    private static async Task<CliReply> Render(CliContext c)
    {
        var (window, error) = c.Workspace();
        if (error is not null) return error;
        string path;
        try { path = Path.GetFullPath(c.Arg("path")!); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return CliContext.Usage("path: " + ex.Message); }
        var o = c.Int("object");
        if (!o.IsSuccess) return CliContext.Usage(o.Message!);
        var from = (c.Arg("from") ?? "iso").ToLowerInvariant();
        if (OffscreenRender.Direction(from) is null) return CliContext.Usage("--from takes front, back, left, right, top, bottom or iso.");
        int width = 800, height = 800;
        if (c.Arg("size") is { } size)
        {
            var dims = size.ToLowerInvariant().Split('x');
            if (dims.Length != 2 || !int.TryParse(dims[0], NumberStyles.None, CultureInfo.InvariantCulture, out width)
                || !int.TryParse(dims[1], NumberStyles.None, CultureInfo.InvariantCulture, out height) || width is < 16 or > 4096 || height is < 16 or > 4096)
                return CliContext.Usage("--size takes WIDTHxHEIGHT, 16 to 4096 each.");
        }
        uint? background = null;
        if (c.Arg("background") is { } bg)
        {
            if (!(bg.Length == 7 && bg[0] == '#' && uint.TryParse(bg[1..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))) return CliContext.Usage("--background takes #RRGGBB.");
            background = rgb;
        }
        var w = window!;
        var meshes = (w.CliEditor.Document.Snapshot().Geometry?.Meshes ?? []).Where(m => m.IsModelPart && (o.Value is not { } only || m.ObjectIndex == only && m.InstanceIndex == 0)).ToArray();
        if (meshes.Length == 0) return CliContext.Refused(ErrorCode.InvalidArgument, "nothing_to_draw", o.Value is { } n ? "Object " + n + " has no model part in the scene." : "The scene has no model.");
        var colors = new Dictionary<int, uint>();
        foreach (var f in w.FilamentChoices().Where(f => f.Index > 0)) colors[f.Index] = (uint)f.Color.R << 16 | (uint)f.Color.G << 8 | f.Color.B;
        var p = c.Int("part");
        if (!p.IsSuccess) return CliContext.Usage(p.Message!);
        int[]? preview = null;
        (int Object, int Volume)? previewed = null;
        if (c.Arg("paint") is { } paintFile)
        {
            if (o.Value is not { } po) return CliContext.Usage("--paint needs --object.");
            var own = meshes.Where(m => m.ObjectIndex == po).GroupBy(m => m.VolumeIndex).Select(g => g.First()).ToArray();
            if (p.Value is null && own.Length > 1)
                return CliContext.Usage("Object " + po + " has " + own.Length + " model parts; give --part (" + string.Join(", ", own.Select(x => x.VolumeIndex)) + ").");
            var target = p.Value is { } pv ? own.FirstOrDefault(x => x.VolumeIndex == pv) : own[0];
            if (target is null) return CliContext.Refused(ErrorCode.InvalidArgument, "no_part", "Object " + po + " has no model part " + p.Value + ".");
            try { preview = (await Task.Run(() => PaintCommands.ReadStates(Path.GetFullPath(paintFile)))).Select(x => (int)x).ToArray(); }
            catch (FormatException ex) { return CliContext.Usage("paint: " + ex.Message); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return CliContext.Failed(ErrorCode.IoError, "read_failed", ex.Message); }
            if (preview.Length != target.Mesh.Indices.Length / 3)
                return CliContext.Refused(ErrorCode.InvalidArgument, "paint_size", "--paint lists " + preview.Length + " triangles; the part has " + target.Mesh.Indices.Length / 3 + ".");
            previewed = (po, target.VolumeIndex);
        }
        var parts = meshes.Select(m => new OffscreenRender.Part(m, previewed == (m.ObjectIndex, m.VolumeIndex) ? preview
            : w.CliEditor.PaintStates(m.ObjectIndex, m.VolumeIndex))).ToArray();
        KernelResult<JsonObject> drawn;
        try { drawn = await Task.Run(() => OffscreenRender.Draw(parts, colors, from, width, height, background, path)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return CliContext.Failed(ErrorCode.IoError, "write_failed", ex.Message); }
        if (!drawn.IsSuccess) return CliContext.Failed(new KernelResult(drawn.ErrorCode, drawn.Message));
        drawn.Value!["revision"] = w.CliEditor.Document.Revision;
        return CliContext.Ok(drawn.Value);
    }
}

internal static class OffscreenRender
{
    internal sealed record Part(RenderMesh Mesh, int[]? States);

    internal static (Vector3 From, Vector3 Up)? Direction(string from) => from switch
    {
        "front" => (new Vector3(0, -1, 0), Vector3.UnitZ),
        "back" => (new Vector3(0, 1, 0), Vector3.UnitZ),
        "left" => (new Vector3(-1, 0, 0), Vector3.UnitZ),
        "right" => (new Vector3(1, 0, 0), Vector3.UnitZ),
        "top" => (new Vector3(0, 0, 1), Vector3.UnitY),
        "bottom" => (new Vector3(0, 0, -1), -Vector3.UnitY),
        "iso" => (Vector3.Normalize(new Vector3(1, -1, 1)), Vector3.UnitZ),
        _ => null,
    };

    internal static KernelResult<JsonObject> Draw(IReadOnlyList<Part> parts, IReadOnlyDictionary<int, uint> filamentColors, string from, int width, int height, uint? background, string path)
    {
        var (eye, upHint) = Direction(from)!.Value;
        var forward = -eye;
        var right = Vector3.Normalize(Vector3.Cross(forward, upHint));
        var up = Vector3.Cross(right, forward);
        var world = new List<Vector3[]>(parts.Count);
        var min = new Vector3(float.MaxValue); var max = new Vector3(float.MinValue);
        foreach (var part in parts)
        {
            var v = part.Mesh.Mesh.Vertices.AsSpan(); var t = part.Mesh.Transform.AsSpan();
            var points = new Vector3[v.Length / 3];
            for (var i = 0; i < points.Length; i++)
            {
                float x = v[3 * i], y = v[3 * i + 1], z = v[3 * i + 2];
                var p = new Vector3(t[0] * x + t[1] * y + t[2] * z + t[3], t[4] * x + t[5] * y + t[6] * z + t[7], t[8] * x + t[9] * y + t[10] * z + t[11]);
                points[i] = p; min = Vector3.Min(min, p); max = Vector3.Max(max, p);
            }
            world.Add(points);
        }
        if (min.X > max.X) return new(ErrorCode.InvalidArgument, null, "nothing to draw");
        var center = (min + max) / 2;
        float sMinX = float.MaxValue, sMaxX = float.MinValue, sMinY = float.MaxValue, sMaxY = float.MinValue;
        foreach (var points in world)
            foreach (var p in points)
            {
                var d = p - center; float sx = Vector3.Dot(d, right), sy = Vector3.Dot(d, up);
                sMinX = Math.Min(sMinX, sx); sMaxX = Math.Max(sMaxX, sx); sMinY = Math.Min(sMinY, sy); sMaxY = Math.Max(sMaxY, sy);
            }
        var screenCenter = right * ((sMinX + sMaxX) / 2) + up * ((sMinY + sMaxY) / 2);
        center += screenCenter;
        var mmPerPixel = Math.Max((sMaxX - sMinX) / (width * 0.92f), (sMaxY - sMinY) / (height * 0.92f));
        if (!(mmPerPixel > 0)) mmPerPixel = 1;
        var depth = new float[width * height];
        Array.Fill(depth, float.MaxValue);
        var pixels = new uint[width * height];
        if (background is { } bgc) Array.Fill(pixels, 0xFF000000u | bgc);
        var drawnTriangles = 0;
        for (var k = 0; k < parts.Count; k++)
        {
            var part = parts[k]; var points = world[k]; var idx = part.Mesh.Mesh.Indices.AsSpan();
            var baseColor = part.Mesh.Color & 0xFFFFFF;
            for (var tri = 0; tri * 3 + 2 < idx.Length; tri++)
            {
                Vector3 a = points[idx[3 * tri]], b = points[idx[3 * tri + 1]], cc = points[idx[3 * tri + 2]];
                var normal = Vector3.Cross(b - a, cc - a);
                var len = normal.Length();
                if (len <= 0) continue;
                normal /= len;
                var light = Vector3.Dot(normal, eye);
                if (light <= 0) continue;
                var state = part.States is { } s && tri < s.Length ? s[tri] : 0;
                var color = state > 0 && filamentColors.TryGetValue(state, out var fc) ? fc : baseColor;
                var shade = 0.35f + 0.65f * light;
                uint r = (uint)Math.Min(255, (color >> 16 & 255) * shade), g = (uint)Math.Min(255, (color >> 8 & 255) * shade), bl = (uint)Math.Min(255, (color & 255) * shade);
                var argb = 0xFF000000u | r << 16 | g << 8 | bl;
                Vector3 Screen(Vector3 p)
                {
                    var d = p - center;
                    return new(width / 2f + Vector3.Dot(d, right) / mmPerPixel, height / 2f - Vector3.Dot(d, up) / mmPerPixel, Vector3.Dot(d, forward));
                }
                Vector3 p0 = Screen(a), p1 = Screen(b), p2 = Screen(cc);
                var area = (p1.X - p0.X) * (p2.Y - p0.Y) - (p2.X - p0.X) * (p1.Y - p0.Y);
                if (Math.Abs(area) < 1e-12f) continue;
                int x0 = Math.Max(0, (int)MathF.Floor(MathF.Min(p0.X, MathF.Min(p1.X, p2.X)))), x1 = Math.Min(width - 1, (int)MathF.Ceiling(MathF.Max(p0.X, MathF.Max(p1.X, p2.X))));
                int y0 = Math.Max(0, (int)MathF.Floor(MathF.Min(p0.Y, MathF.Min(p1.Y, p2.Y)))), y1 = Math.Min(height - 1, (int)MathF.Ceiling(MathF.Max(p0.Y, MathF.Max(p1.Y, p2.Y))));
                if (x0 > x1 || y0 > y1) continue;
                drawnTriangles++;
                for (var y = y0; y <= y1; y++)
                    for (var x = x0; x <= x1; x++)
                    {
                        float px = x + 0.5f, py = y + 0.5f;
                        var w0 = ((p1.X - px) * (p2.Y - py) - (p2.X - px) * (p1.Y - py)) / area;
                        var w1 = ((p2.X - px) * (p0.Y - py) - (p0.X - px) * (p2.Y - py)) / area;
                        var w2 = 1 - w0 - w1;
                        if (w0 < -1e-5f || w1 < -1e-5f || w2 < -1e-5f) continue;
                        var z = w0 * p0.Z + w1 * p1.Z + w2 * p2.Z;
                        var at = y * width + x;
                        if (z >= depth[at]) continue;
                        depth[at] = z; pixels[at] = argb;
                    }
            }
        }
        using (var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul)))
        {
            var bytes = new byte[width * height * 4];
            for (var i = 0; i < pixels.Length; i++)
            {
                var p = pixels[i];
                bytes[4 * i] = (byte)(p & 255); bytes[4 * i + 1] = (byte)(p >> 8 & 255); bytes[4 * i + 2] = (byte)(p >> 16 & 255); bytes[4 * i + 3] = (byte)(p >> 24);
            }
            System.Runtime.InteropServices.Marshal.Copy(bytes, 0, bitmap.GetPixels(), bytes.Length);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var image = SKImage.FromBitmap(bitmap);
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);
            using var file = File.Create(path);
            data.SaveTo(file);
        }
        JsonArray Vec(Vector3 v) => new(Math.Round(v.X, 5), Math.Round(v.Y, 5), Math.Round(v.Z, 5));
        return new(ErrorCode.Success, new JsonObject
        {
            ["path"] = path, ["width"] = width, ["height"] = height, ["from"] = from, ["triangles"] = drawnTriangles,
            ["center"] = Vec(center), ["right"] = Vec(right), ["up"] = Vec(up), ["view"] = Vec(forward), ["mm_per_pixel"] = Math.Round(mmPerPixel, 6),
        });
    }
}
