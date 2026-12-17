using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Vela.Contracts;
namespace Vela.Desktop.Cli;

/// <summary>A left-button drag like the user's on a named control of the project tab (e.g. a tool panel slider): press, moves in steps,
/// release, through the control's own pointer handlers.</summary>
internal static class ControlDragCommands
{
    [CliCommand("ui", Name = "drag_control", Description = "Test only: a left-button drag like the user's on a visible, enabled control found by its "
        + "Name (e.g. a slider), from --from FX,FY to --to FX,FY given as fractions (0..1) of the control's width and height. Replies with the "
        + "control's value when it has one. With --dialog the control is looked up in the open dialog (e.g. MixedFilamentMinimumRatio of "
        + "MixedFilamentDialog). Refused on the owner's instance unless --allow-owner-instance.", Tags = ["test"])]
    [CliArg("control", "The control's Name.", Positional = true, Required = true)]
    [CliArg("from", "Start: FX,FY fractions of the control's box (default 0.5,0.5).")]
    [CliArg("to", "End: FX,FY fractions of the control's box.", Required = true)]
    [CliArg("dialog", "Look in the open dialog instead of the project tab.", Flag = true)]
    [CliArg("allow_owner_instance", "Allow this on an instance slicer-cli did not start.", Flag = true)]
    private static async Task<CliReply> DragControl(CliContext c)
    {
        if (!DeviceCommands.IsolatedInstance && !c.Flag("allow_owner_instance"))
            return CliContext.Refused(ErrorCode.Unsupported, "owner_instance", "ui.drag_control runs on isolated instances only (or give --allow-owner-instance).");
        var (window, error) = c.Workspace();
        if (error is not null) return error;
        IEnumerable<Control> roots;
        if (c.Flag("dialog"))
        {
            // like ui.type --dialog: the dialog is what the user works in while it is open; the project must not be busy
            if (CliContext.OpenDialog() is not { } dialog) return CliContext.Failed(ErrorCode.InvalidArgument, "not_open", "No dialog is open.");
            if (window!.CliBusy) return CliContext.Busy("The project is busy.");
            roots = [dialog];
        }
        else
        {
            if (CliContext.Admit(window!) is { } refused) return refused;
            roots = c.Host.CliRoots(window!).Append(window!);
        }
        var name = c.Arg("control")!;
        var control = roots.SelectMany(r => r.GetVisualDescendants().OfType<Control>())
            .FirstOrDefault(x => x.Name == name && x.IsEffectivelyVisible && x.IsEffectivelyEnabled);
        if (control is null) return CliContext.Failed(ErrorCode.InvalidArgument, "not_found", "No visible, enabled control " + name + ".");
        if (TopLevel.GetTopLevel(control) is not { } top) return CliContext.Failed(ErrorCode.InvalidArgument, "not_found", "The control is not shown.");
        static Point? Fraction(string? text, Point fallback)
        {
            if (text is null) return fallback;
            var p = text.Split(',');
            return p.Length == 2 && double.TryParse(p[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x)
                && double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y) ? new Point(x, y) : null;
        }
        if (Fraction(c.Arg("from"), new(.5, .5)) is not { } from || Fraction(c.Arg("to"), default) is not { } to) return CliContext.Usage("--from / --to take FX,FY.");
        Point Root(Point f) => control.TranslatePoint(new(f.X * control.Bounds.Width, f.Y * control.Bounds.Height), top) ?? default;
        var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
        ulong time = 0;
        var root = Root(from);
        var none = KeyModifiers.None;
        Interactive Target(Point at) => (top.InputHitTest(at) as Interactive) ?? control;
        var pressed = Target(root);
        pressed.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, pressed, pointer, top, root, time++, new(RawInputModifiers.None, PointerUpdateKind.Other), none));
        // a real press focuses the nearest focusable control under the pointer (Avalonia MouseDevice), so keys typed next reach it
        for (var v = pressed as Visual; v is not null; v = v.GetVisualParent())
            if (v is InputElement { Focusable: true, IsEffectivelyEnabled: true } focusable) { focusable.Focus(NavigationMethod.Pointer); break; }
        pressed.RaiseEvent(new PointerPressedEventArgs(pressed, pointer, top, root, time++, new(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), none));
        await ContextMenuCommands.Settle();
        var end = Root(to);
        const int Steps = 12;
        for (var k = 1; k <= Steps; k++)
        {
            root = new(root.X + (end.X - root.X) / (Steps - k + 1), root.Y + (end.Y - root.Y) / (Steps - k + 1));
            var target = pointer.Captured as Interactive ?? pressed;
            target.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, target, pointer, top, root, time++, new(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other), none));
        }
        var releaseTarget = pointer.Captured as Interactive ?? pressed;
        releaseTarget.RaiseEvent(new PointerReleasedEventArgs(releaseTarget, pointer, top, root, time++, new(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased), none, MouseButton.Left));
        pointer.Capture(null);
        await ContextMenuCommands.Settle();
        var reply = new JsonObject { ["control"] = name };
        if (control is RangeBase range) reply["value"] = Math.Round(range.Value, 4);
        return CliContext.Ok(reply);
    }
}
