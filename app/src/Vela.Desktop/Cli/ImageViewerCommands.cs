using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Vela.Contracts;
namespace Vela.Desktop.Cli;

/// <summary>The picture viewer over the main window (<see cref="ImageViewerOverlay"/>) driven like the user does it, for screenshots
/// and checks on isolated instances.</summary>
internal static class ImageViewerCommands
{
    [CliCommand("ui", Name = "image_viewer", Description = "Test only: the picture viewer over the main window (what ctx.ui.show_images opens). "
        + "--open PATHS (separated by |) opens it over the main window (any picture file: this is not the plugin call and its data-folder check), "
        + "--titles the captions (|), --index the first one; then, in this order: --key Escape|Left|Right|Add|Subtract|D0|D1 (as pressed), "
        + "--zoom F (by this factor around the middle, or --at X,Y in viewer DIPs), --move DX,DY, --fit, --actual, --double-click X,Y, "
        + "--click X,Y (a click of the left button at this viewer point through the window's hit test), --close; --shot saves the main window "
        + "as on screen. Replies with the viewer's state (open, index, count, title, zoom percent, fitted, picture bounds, bounds, focus). "
        + "Refused on the owner's instance unless --allow-owner-instance.", Tags = ["test"])]
    [CliArg("open", "Pictures to show, separated by |.")]
    [CliArg("titles", "Their captions, separated by |.")]
    [CliArg("index", "The picture shown first (from 0).")]
    [CliArg("key", "A key as pressed: Escape, Left, Right, Add, Subtract, D0, D1.")]
    [CliArg("zoom", "Zoom by this factor (around --at, else the middle).")]
    [CliArg("at", "X,Y in viewer DIPs for --zoom.")]
    [CliArg("move", "DX,DY: move the picture (DIPs), as dragging it.")]
    [CliArg("fit", "Fit to the window.", Flag = true)]
    [CliArg("actual", "1:1.", Flag = true)]
    [CliArg("double_click", "X,Y: a double click on the picture at this viewer point (fit / 1:1).")]
    [CliArg("click", "X,Y: a left click at this point of the viewer, through the window's hit test.")]
    [CliArg("close", "Close the viewer.", Flag = true)]
    [CliArg("shot", "A .png of the main window as on screen (after the steps above).")]
    [CliArg("allow_owner_instance", "Allow this on an instance slicer-cli did not start.", Flag = true)]
    private static async Task<CliReply> ImageViewer(CliContext c)
    {
        if (!DeviceCommands.IsolatedInstance && !c.Flag("allow_owner_instance"))
            return CliContext.Refused(ErrorCode.Unsupported, "owner_instance", "ui.image_viewer runs on isolated instances only (or give --allow-owner-instance).");
        var main = MainTopLevel();
        if (main is null) return CliContext.Failed(ErrorCode.InvalidArgument, "not_found", "No main window is shown.");
        if (c.Arg("open") is { } open)
        {
            var paths = open.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Path.GetFullPath).ToArray();
            var titles = (c.Arg("titles") ?? "").Split('|');
            var pictures = paths.Select((p, i) => new ImageViewerOverlay.Picture(p, i < titles.Length ? titles[i] : "")).ToArray();
            var index = int.TryParse(c.Arg("index"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;
            var shown = ImageViewerOverlay.Show(main, pictures, Math.Clamp(index, 0, Math.Max(0, pictures.Length - 1)), userAsked: false);
            if (!shown.IsSuccess) return CliContext.Failed(new KernelResult(shown.ErrorCode, shown.Message));
        }
        var viewer = ImageViewerOverlay.On(main);
        if (viewer is not null)
        {
            await ContextMenuCommands.Settle();
            await viewer.LoadedAsync(TimeSpan.FromSeconds(10));
            await ContextMenuCommands.Settle();
            if (c.Arg("key") is { } key)
            {
                if (!Enum.TryParse<Key>(key, ignoreCase: true, out var k)) return CliContext.Usage("--key takes a key name (Escape, Left, Right, Add, Subtract, D0, D1).");
                main.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = k, Source = main });
                if (!viewer.IsClosed) { await ContextMenuCommands.Settle(); await viewer.LoadedAsync(TimeSpan.FromSeconds(10)); }
            }
            if (!viewer.IsClosed && c.Arg("zoom") is { } zoom)
            {
                if (!double.TryParse(zoom, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) || f <= 0) return CliContext.Usage("--zoom takes a factor.");
                var at = c.Arg("at") is { } a ? Pair(a) : null;
                if (c.Arg("at") is not null && at is null) return CliContext.Usage("--at takes X,Y.");
                viewer.ZoomAt(at ?? new Point(viewer.Bounds.Width / 2, viewer.Bounds.Height / 2), f);
            }
            if (!viewer.IsClosed && c.Arg("move") is { } move)
            {
                if (Pair(move) is not { } d) return CliContext.Usage("--move takes DX,DY.");
                viewer.MoveBy(d.X, d.Y);
            }
            if (!viewer.IsClosed && c.Flag("fit")) viewer.Fit();
            if (!viewer.IsClosed && c.Flag("actual")) viewer.Actual(null);
            if (!viewer.IsClosed && c.Arg("double_click") is { } dc)
            {
                if (Pair(dc) is not { } p) return CliContext.Usage("--double-click takes X,Y.");
                Press(main, viewer, p, clicks: 1); Press(main, viewer, p, clicks: 2);
            }
            if (!viewer.IsClosed && c.Arg("click") is { } click)
            {
                if (Pair(click) is not { } p) return CliContext.Usage("--click takes X,Y.");
                Press(main, viewer, p, clicks: 1);
            }
            if (!viewer.IsClosed && c.Flag("close")) viewer.Close();
            await ContextMenuCommands.Settle();
        }
        var reply = State(main);
        if (c.Arg("shot") is { } shot && main is Window w)
        {
            var saved = WindowCapture.Save(w, Path.GetFullPath(shot));
            if (!saved.IsSuccess) return CliContext.Failed(new KernelResult(saved.ErrorCode, saved.Message));
            reply["shot"] = Path.GetFullPath(shot);
        }
        return CliContext.Ok(reply);
    }

    private static TopLevel? MainTopLevel()
    {
        var all = (Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Windows.ToArray() ?? [];
        return ImageViewerOverlay.Current is { IsClosed: false } open && TopLevel.GetTopLevel(open) is { } t ? t
            : (Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow is { IsVisible: true } m ? m
            : all.FirstOrDefault(w => w.Owner is null && w.IsVisible);
    }

    private static Point? Pair(string text)
    {
        var parts = text.Split(',');
        return parts.Length == 2 && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x)
            && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y) ? new Point(x, y) : null;
    }

    private static void Press(TopLevel top, ImageViewerOverlay viewer, Point at, int clicks)
    {
        var root = viewer.TranslatePoint(at, top) ?? at;
        var target = top.InputHitTest(root) as Avalonia.Interactivity.Interactive ?? viewer;
        var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
        target.RaiseEvent(new PointerPressedEventArgs(target, pointer, top, root, 0, new(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None, clicks));
        target.RaiseEvent(new PointerReleasedEventArgs(target, pointer, top, root, 1, new(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased), KeyModifiers.None, MouseButton.Left));
    }

    private static JsonObject State(TopLevel main)
    {
        var v = ImageViewerOverlay.On(main);
        var focus = main.FocusManager?.GetFocusedElement() as Control;
        var reply = new JsonObject
        {
            ["open"] = v is not null,
            ["window"] = new JsonArray(Math.Round(main.ClientSize.Width), Math.Round(main.ClientSize.Height)),
            ["focus"] = focus?.Name ?? focus?.GetType().Name,
            // a hidden window is no longer among its owner's windows: all plugin popups of the app
            ["popups"] = new JsonArray(((Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Windows ?? []).OfType<Vela.Desktop.PluginUi.PluginViewportPopup>()
                .Select(p => (JsonNode?)new JsonObject { ["name"] = p.Name, ["visible"] = p.IsVisible, ["suspended"] = p.Suspended }).ToArray()),
        };
        if (v is null) return reply;
        var r = v.PictureBounds;
        reply["index"] = v.Index;
        reply["count"] = v.Count;
        reply["title"] = v.Title;
        reply["zoom_percent"] = Math.Round(v.Scale * 100, 1);
        reply["fitted"] = v.Fitted;
        reply["loaded"] = v.Bitmap is not null;
        reply["picture"] = new JsonArray(Math.Round(r.X, 1), Math.Round(r.Y, 1), Math.Round(r.Width, 1), Math.Round(r.Height, 1));
        reply["bounds"] = new JsonArray(Math.Round(v.Bounds.X, 1), Math.Round(v.Bounds.Y, 1), Math.Round(v.Bounds.Width, 1), Math.Round(v.Bounds.Height, 1));
        return reply;
    }
}
