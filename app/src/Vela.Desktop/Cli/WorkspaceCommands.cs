using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.LogicalTree;
using Vela.Application;
using Vela.Application.Diagnostics;
using Vela.Contracts;
namespace Vela.Desktop.Cli;

/// <summary>Reads: project, plates, objects, the interface, the log; and view.tab.</summary>
internal static class WorkspaceCommands
{
    [CliCommand("project", Description = "Path, workspace copy, unsaved changes, plates and objects of a project tab.", Tags = ["read"])]
    private static Task<CliReply> Info(CliContext c)
    {
        var (window, error) = c.Workspace();
        return Task.FromResult(error ?? CliContext.Ok(window!.CliProjectInfo()));
    }

    [CliCommand("plate", Description = "Plates of a project tab: name, active, locked, \"origin\" (where the plate's bed sits in world "
        + "coordinates), the objects on it and the slice state (current, stale, none). \"objects\" is the engine's scene: while "
        + "\"transforms_pending\" is true it does not have the moves the app still holds (a move without --wait, an undo or redo of one), so "
        + "an object just moved to another plate is still listed on the old one. A command with --wait (object.move --wait, edit.undo "
        + "--wait) synchronises first.", Tags = ["read"])]
    private static Task<CliReply> List(CliContext c)
    {
        var (window, error) = c.Workspace();
        return Task.FromResult(error ?? CliContext.Ok(new JsonObject { ["plates"] = window!.CliPlates(), ["transforms_pending"] = window.TransformsPending }));
    }

    [CliCommand("view", Description = "Select a notebook tab (home, prepare, preview, device, project, calibration) like clicking it.", Tags = ["mutating"])]
    [CliArg("tab", "home | prepare | preview | device | project | calibration", Positional = true, Required = true)]
    private static Task<CliReply> Tab(CliContext c)
    {
        var (window, error) = c.Workspace();
        if (error is not null) return Task.FromResult(error);
        if (CliContext.Admit(window!) is { } refused) return Task.FromResult(refused);
        var pressed = window!.CliPressTab(c.Arg("tab")!);
        return Task.FromResult(pressed.IsSuccess ? CliContext.Ok(new JsonObject { ["tab"] = window.CliTab })
            : pressed.ErrorCode == ErrorCode.InvalidArgument ? CliContext.Usage(pressed.Message!) : CliContext.Refused(pressed.ErrorCode, "unavailable", pressed.Message!));
    }

    [CliCommand("object", Name = "list", Description = "Objects: name, parts (type: model_part, negative_volume, modifier, ...; \"shown\": "
        + "the box each is drawn in), filament, plate (and plate_origin: where its bed sits in world coordinates), world bounding box (min, "
        + "max) and whether it is inside the bed. Two boxes per object: \"shown\" (min, max, size) is the box the object's model parts are "
        + "drawn in now, with the moves the app still holds; \"min\" / \"max\", \"plate\", \"plate_origin\" and \"inside_bed\" are the engine's "
        + "scene. While \"transforms_pending\" is true the engine's values lag: they do not have a move, rotation or scale made without "
        + "--wait, nor an undo or redo of one. A command with --wait (object.move --wait, edit.undo --wait) synchronises, and both boxes "
        + "agree afterwards; left alone, the app synchronises 2 s after the last such change when nothing else runs. \"filament\": the "
        + "filament an object prints with; a model part's own filament, else its object's; a modifier's own filament, else -1 (it changes "
        + "none); -1 for the other part types.", Tags = ["read"])]
    private static Task<CliReply> ObjectsList(CliContext c)
    {
        var (window, error) = c.Workspace();
        return Task.FromResult(error ?? ObjectListOn(window!));
    }

    /// <summary>One entry of an object's "parts": name, filament, type and the box the part is drawn in (world coordinates).
    /// "filament" as <see cref="EditorSession.ShownFilament"/> reads it, the same in a model-mode scene and a complete project.</summary>
    internal static JsonObject PartEntry(MainWindow window, int o, int k, JsonElement v) => new()
    {
        ["name"] = v.TryGetProperty("name", out var n) ? n.GetString() : null,
        ["filament"] = window.CliEditor.Document.Snapshot().Geometry is { } shown ? EditorSession.ShownFilament(shown.Json, o, k) : null,
        ["type"] = ObjectAssembleCommands.VolumeType(v),
        ["shown"] = window.CliShownBounds(o, k),
    };

    internal static CliReply ObjectListOn(MainWindow window)
    {
        var editor = window.CliEditor;
        var snapshot = editor.Document.Snapshot();
        var list = new JsonArray();
        if (snapshot.Geometry is not { } geometry || !geometry.Json.TryGetProperty("objects", out var objects))
            return CliContext.Ok(new JsonObject { ["objects"] = list });
        var bed = PrintableArea(snapshot.ConfigurationJson);
        var plates = editor.Plates;
        for (var o = 0; o < objects.GetArrayLength(); o++)
        {
            var obj = objects[o];
            double[] min = [double.MaxValue, double.MaxValue, double.MaxValue], max = [double.MinValue, double.MinValue, double.MinValue];
            foreach (var mesh in geometry.Meshes.Where(m => m.ObjectIndex == o && m.IsModelPart))
            {
                var t = mesh.Transform; var v = mesh.Mesh.Vertices;
                for (var i = 0; i + 2 < v.Length; i += 3)
                    for (var axis = 0; axis < 3; axis++)
                    {
                        var w = t[axis * 4] * v[i] + t[axis * 4 + 1] * v[i + 1] + t[axis * 4 + 2] * v[i + 2] + t[axis * 4 + 3];
                        min[axis] = Math.Min(min[axis], w); max[axis] = Math.Max(max[axis], w);
                    }
            }
            var plate = plates.FirstOrDefault(p => p.Members.Any(m => m.ObjectIndex == o));
            var hasBox = min[0] <= max[0];
            bool? inside = null;
            if (hasBox && bed is { } area)
            {
                var dx = plate?.OriginX ?? 0; var dy = plate?.OriginY ?? 0;
                const double tolerance = 1e-3;
                inside = min[0] - dx >= area.MinX - tolerance && max[0] - dx <= area.MaxX + tolerance
                    && min[1] - dy >= area.MinY - tolerance && max[1] - dy <= area.MaxY + tolerance && min[2] >= -tolerance;
            }
            JsonArray Box(double[] values) => new(values.Select(x => (JsonNode?)Math.Round(x, 3)).ToArray());
            list.Add(new JsonObject
            {
                ["index"] = o,
                ["id"] = obj.TryGetProperty("id", out var id) ? id.GetUInt64() : obj.TryGetProperty("object_id", out var oid) ? oid.GetUInt64() : null,
                ["name"] = obj.TryGetProperty("name", out var name) ? name.GetString() : null,
                ["filament"] = EditorSession.ShownFilament(geometry.Json, o, -1),
                ["parts"] = obj.TryGetProperty("volumes", out var volumes)
                    ? new JsonArray(volumes.EnumerateArray().Select((v, k) => (JsonNode?)PartEntry(window, o, k, v)).ToArray()) : new JsonArray(),
                ["instances"] = obj.TryGetProperty("instances", out var instances) ? instances.GetArrayLength() : 0,
                ["plate"] = plate?.Index,
                // where the plate's bed sits in world coordinates: the plate's printable area is "bed" moved by this
                ["plate_origin"] = plate is { } owner ? new JsonArray(Math.Round(owner.OriginX, 3) + 0.0, Math.Round(owner.OriginY, 3) + 0.0) : null,   // + 0.0: no "-0"
                ["min"] = hasBox ? Box(min) : null,
                ["max"] = hasBox ? Box(max) : null,
                ["inside_bed"] = inside,
                // the box the object's model parts are drawn in, moves not synchronised yet included (min / max above are the engine's)
                ["shown"] = window.CliShownBounds(o, null),
            });
        }
        // The engine's scene: moves typed or dragged and not yet synchronised are not in these boxes while transforms_pending is true.
        return CliContext.Ok(new JsonObject { ["objects"] = list, ["bed"] = bed is { } b ? new JsonArray(b.MinX, b.MinY, b.MaxX, b.MaxY) : null,
            ["transforms_pending"] = window.TransformsPending });
    }

    private static (double MinX, double MinY, double MaxX, double MaxY)? PrintableArea(string configuration)
    {
        try
        {
            using var json = JsonDocument.Parse(configuration);
            if (!json.RootElement.TryGetProperty("printable_area", out var value) || value.ValueKind != JsonValueKind.String) return null;
            var points = value.GetString()!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(p => p.Split('x')).Where(p => p.Length == 2)
                .Select(p => (X: double.Parse(p[0], CultureInfo.InvariantCulture), Y: double.Parse(p[1], CultureInfo.InvariantCulture))).ToArray();
            return points.Length == 0 ? null : (points.Min(p => p.X), points.Min(p => p.Y), points.Max(p => p.X), points.Max(p => p.Y));
        }
        catch (Exception ex) when (ex is JsonException or FormatException) { return null; }
    }

    // ---- ui ----

    /// <summary>Where named controls are looked up: the open dialog with --dialog, else the workspace page, its tab tools, the
    /// tab window and the MainWindow, plus the content of open flyouts.</summary>
    private static IEnumerable<Control> Controls(CliContext c, MainWindow window)
    {
        IEnumerable<Control> roots;
        if (c.Flag("dialog")) roots = CliContext.OpenDialog() is { } dialog ? [dialog] : [];
        else roots = c.Host.CliRoots(window).Append(window).Concat(c.Host.HostWindow is { } tabs ? [tabs] : []);
        var seen = new HashSet<Control>(ReferenceEqualityComparer.Instance);
        foreach (var root in roots)
            foreach (var control in root.GetLogicalDescendants().OfType<Control>().Prepend(root))
            {
                if (seen.Add(control)) yield return control;
                if (control is Button { Flyout: Flyout { Content: Control content } } && seen.Add(content))
                    foreach (var inner in content.GetLogicalDescendants().OfType<Control>().Prepend(content))
                        if (seen.Add(inner) || inner == content) yield return inner;
            }
    }

    private static string? Text(Control control) => control switch
    {
        TextBox box => box.Text,
        TextBlock block => block.Text,
        ComboBox combo => combo.SelectedItem switch { ComboBoxItem item => item.Content?.ToString(), null => null, var item => item.ToString() },
        ContentControl { Content: string text } => text,
        ContentControl { Content: TextBlock block } => block.Text,
        ContentControl { Content: Panel panel } => string.Join(" ", panel.Children.OfType<TextBlock>().Select(t => t.Text)),
        _ => null,
    };

    private static JsonObject Describe(Control control)
    {
        var path = string.Join("/", control.GetLogicalAncestors().OfType<Control>().Select(a => a.Name).Where(n => !string.IsNullOrEmpty(n)).Reverse());
        var item = new JsonObject
        {
            ["name"] = control.Name,
            ["type"] = control.GetType().Name,
            ["path"] = path,
            ["text"] = Text(control),
            ["enabled"] = control.IsEffectivelyEnabled,
            ["visible"] = control.IsEffectivelyVisible,
        };
        if (control is ToggleButton toggle) item["checked"] = toggle.IsChecked;
        if (control is RangeBase range) item["value"] = range.Value;
        if (control is SelectingItemsControl selecting) item["selected_index"] = selecting.SelectedIndex;
        return item;
    }

    [CliCommand("ui", Description = "Read a named control: text, value, enabled, visible, checked. Several matches are all listed.", Tags = ["read"])]
    [CliArg("control", "The control's Name.", Positional = true, Required = true)]
    [CliArg("dialog", "Look in the open dialog instead of the project tab.", Flag = true)]
    private static Task<CliReply> Get(CliContext c)
    {
        var (window, error) = c.Workspace();
        if (error is not null && !c.Flag("dialog")) return Task.FromResult(error);
        var name = c.Arg("control")!;
        var found = (window is null ? CliContext.OpenDialog() is { } d ? d.GetLogicalDescendants().OfType<Control>().Prepend(d) : [] : Controls(c, window))
            .Where(x => x.Name == name).Select(Describe).ToArray();
        if (found.Length == 0) return Task.FromResult(CliContext.Failed(ErrorCode.InvalidArgument, "not_found", "No control named " + name + " is shown."));
        return Task.FromResult(CliContext.Ok(found.Length == 1 ? found[0] : new JsonObject { ["matches"] = new JsonArray(found.Select(x => (JsonNode?)x).ToArray()) }));
    }

    [CliCommand("ui", Description = "Named controls (optionally under one control), to find names for tests.", Tags = ["read"])]
    [CliArg("under", "Only below the control with this Name.")]
    [CliArg("dialog", "List the open dialog instead of the project tab.", Flag = true)]
    [CliArg("visible", "Only visible controls.", Flag = true)]
    private static Task<CliReply> Tree(CliContext c)
    {
        var (window, error) = c.Workspace();
        if (error is not null && !c.Flag("dialog")) return Task.FromResult(error);
        IEnumerable<Control> controls = window is null ? CliContext.OpenDialog() is { } d ? d.GetLogicalDescendants().OfType<Control>().Prepend(d) : [] : Controls(c, window);
        if (c.Arg("under") is { } under)
        {
            if (controls.FirstOrDefault(x => x.Name == under) is not { } root)
                return Task.FromResult(CliContext.Failed(ErrorCode.InvalidArgument, "not_found", "No control named " + under + " is shown."));
            controls = root.GetLogicalDescendants().OfType<Control>().Prepend(root);
        }
        var named = controls.Where(x => (!string.IsNullOrEmpty(x.Name) || !string.IsNullOrEmpty(Avalonia.Automation.AutomationProperties.GetName(x)))
                && (!c.Flag("visible") || x.IsEffectivelyVisible))
            .Select(x => (JsonNode?)new JsonObject { ["name"] = x.Name, ["automation_name"] = Avalonia.Automation.AutomationProperties.GetName(x) is { Length: > 0 } a ? a : null,
                ["type"] = x.GetType().Name, ["visible"] = x.IsEffectivelyVisible, ["text"] = Text(x) }).ToArray();
        return Task.FromResult(CliContext.Ok(new JsonObject { ["controls"] = new JsonArray(named) }));
    }

    [CliCommand("ui", Description = "Save what the user sees as a PNG: the app window with the 3D view, toolpaths, panels and cards "
        + "(or the open dialog with --dialog); --viewport saves the 3D view only. The camera is not touched. Without a path it goes to the "
        + "data root's screenshots folder.", Tags = ["read"])]
    [CliArg("path", "Target .png file (default: screenshots/<time>-<session>-<page>.png in the data root).", Positional = true)]
    [CliArg("viewport", "Only the 3D view of the prepare / preview page (also works while the window is minimized).", Flag = true)]
    [CliArg("dialog", "The open dialog's window instead of the main window.", Flag = true)]
    [CliArg("timeout", "Seconds to wait for the frame and, in the preview, for the toolpaths (default 10).")]
    private static async Task<CliReply> Screenshot(CliContext c)
    {
        var (window, error) = c.Workspace();
        if (error is not null) return error;
        var timeout = c.Number("timeout");
        if (!timeout.IsSuccess) return CliContext.Usage(timeout.Message!);
        bool viewportOnly = c.Flag("viewport"), dialogOnly = c.Flag("dialog");
        if (viewportOnly && dialogOnly) return CliContext.Usage("Give --viewport or --dialog, not both.");
        string path;
        try
        {
            path = c.Arg("path") is { } given ? Path.GetFullPath(given)
                : Path.Combine(DataRoot.Root, "screenshots", DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-"
                    + window!.WorkspaceSessionId.ToString("N")[..8] + "-" + (dialogOnly ? "dialog" : window.CliTab ?? "view") + (viewportOnly ? "-3d" : "") + ".png");
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return CliContext.Usage("path: " + ex.Message); }
        var wait = TimeSpan.FromSeconds(timeout.Value ?? 10);
        if (viewportOnly) return ViewportReply(window!, path, await window!.CliCaptureViewportAsync(path, wait));

        if (dialogOnly)
        {
            if (CliContext.OpenDialog() is not { } dialog) return CliContext.Failed(ErrorCode.InvalidArgument, "not_found", "No dialog is open.");
            return WindowReply(window!, path, WindowCapture.Save(dialog, path), CliContext.DialogName(dialog));
        }
        if (!window!.IsPresentationActive) return CliContext.Refused(ErrorCode.Cancelled, "session_inactive", "The session is not the tab in front; the window shows another project.");
        var deadline = DateTime.UtcNow + wait;
        var state = window.CliViewState;
        while (window.IsPreviewMode && !window.CliToolpathsDrawn)
        {
            if (DateTime.UtcNow > deadline || CliHost.Stopping.IsCompleted) return CliReply.Failure(CliExit.Busy, ErrorCode.Busy, "preview_not_drawn", "The toolpaths are not on screen yet.");
            await Task.Delay(50);
            if (window.CliViewState != state) return ViewChanged();
        }
        return WindowReply(window, path, WindowCapture.Save(window.CliShownWindow, path), null);
    }

    private static CliReply ViewChanged() =>
        CliReply.Failure(CliExit.Busy, ErrorCode.Busy, "view_changed", "The tab, page, plate or preview changed while waiting; try again.");

    private static CliReply WindowReply(MainWindow window, string path, KernelResult<(int Width, int Height)> saved, string? dialog)
    {
        if (!saved.IsSuccess)
            return saved.Message switch
            {
                "window_minimized" => CliContext.Refused(ErrorCode.InvalidArgument, "window_minimized", "The window is minimized; nothing is shown. Use --viewport for the 3D view."),
                _ => CliContext.Failed(new KernelResult(saved.ErrorCode, saved.Message)),
            };
        return CliContext.Ok(new JsonObject
        {
            ["path"] = path, ["what"] = dialog is null ? "window" : "dialog", ["dialog"] = dialog, ["tab"] = window.CliTab, ["plate"] = window.CliEditor.ActivePlateIndex,
            ["job"] = window.IsPreviewMode ? window.CliLoadedPreviewJob?.ToString() : null, ["width"] = saved.Value.Width, ["height"] = saved.Value.Height,
        });
    }

    private static CliReply ViewportReply(MainWindow window, string path, KernelResult<MainWindow.ViewportShot> shot)
    {
        if (!shot.IsSuccess)
            return shot.Message switch
            {
                "session_inactive" => CliContext.Refused(ErrorCode.Cancelled, "session_inactive", "The session is not the tab in front; its 3D view is not drawn."),
                "not_in_3d_view" => CliContext.Refused(ErrorCode.InvalidArgument, "not_in_3d_view", "The page shown is " + window.CliTab + "; run view.tab prepare|preview."),
                "preview_not_drawn" => CliReply.Failure(CliExit.Busy, ErrorCode.Busy, "preview_not_drawn", "The toolpaths are not on screen yet."),
                "no_frame" => CliReply.Failure(CliExit.Busy, shot.ErrorCode, "no_frame", "No frame of the 3D view could be read in time."),
                "view_changed" => ViewChanged(),
                _ => CliContext.Failed(new KernelResult(shot.ErrorCode, shot.Message)),
            };
        var s = shot.Value!;
        return CliContext.Ok(new JsonObject
        {
            ["path"] = path, ["what"] = "viewport", ["tab"] = s.Tab, ["plate"] = s.Plate, ["job"] = s.Job?.ToString(), ["width"] = s.Width, ["height"] = s.Height,
            ["camera"] = new JsonObject { ["target"] = new JsonArray(s.Target.X, s.Target.Y, s.Target.Z), ["distance"] = Math.Round(s.Distance, 2), ["zoom"] = Math.Round(s.Zoom, 4) },
        });
    }

    [CliCommand("log", Description = "Last lines of today's app log.", Tags = ["read"])]
    [CliArg("lines", "How many lines (default 50, at most 2000).")]
    [CliArg("grep", "Only lines containing this text.")]
    private static async Task<CliReply> Tail(CliContext c)
    {
        var count = c.Int("lines");
        if (!count.IsSuccess) return CliContext.Usage(count.Message!);
        var lines = Math.Clamp(count.Value ?? 50, 1, 2000);
        var filter = c.Arg("grep");
        var directory = AppLog.DirectoryPath ?? Path.Combine(DataRoot.Root, AppLog.DirectoryName);
        var result = await Task.Run<(string? File, string[] Lines)>(() =>
        {
            if (!Directory.Exists(directory)) return (null, []);
            var file = Directory.GetFiles(directory, AppLog.FilePrefix + "*" + AppLog.FileExtension).OrderBy(f => f, StringComparer.Ordinal).LastOrDefault();
            if (file is null) return (null, []);
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var tail = new Queue<string>();
            while (reader.ReadLine() is { } line)
            {
                if (filter is not null && !line.Contains(filter, StringComparison.Ordinal)) continue;
                tail.Enqueue(line); if (tail.Count > lines) tail.Dequeue();
            }
            return (file, tail.ToArray());
        });
        return CliContext.Ok(new JsonObject { ["file"] = result.File, ["lines"] = new JsonArray(result.Lines.Select(l => (JsonNode?)l).ToArray()) });
    }
}
