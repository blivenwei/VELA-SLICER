using Avalonia.Input;

namespace Vela.Rendering;

/// <summary>The plates the prepare view draws: all of them (the default), one, or none.</summary>
public readonly record struct ShownPlates
{
    private readonly int only;   // 0: all; -1: none; n + 1: plate n
    private ShownPlates(int only) => this.only = only;
    public static ShownPlates All => default;
    public static ShownPlates None => new(-1);
    /// <summary>One plate, by its place in the plate list. A plate the list does not have draws nothing.</summary>
    public static ShownPlates One(int plate)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(plate);
        return new(plate + 1);
    }
    public bool IsAll => only == 0;
    public bool Includes(int plate) => only == 0 || only > 0 && only == plate + 1;
    public override string ToString() => only switch { 0 => "all plates", < 0 => "no plate", _ => "plate " + only };
}

// What an open tool changes in the prepare view, after Bambu Studio 2.9.2.62 (D-UI-031): GLCanvas3D::render draws no selection box
// while a tool is open (_render_selection), only the current plate for the cut and text tools and neither bed nor plates for the
// painting tools (3140-3180); the painters draw their object themselves, unpainted faces grey and nothing brightened
// (GLGizmoPainterBase.cpp 88-132). The owner sets the values from the state of its tools; with no tool open each has its default.
// Which objects are drawn is ShowOnly.
public sealed partial class SceneViewport
{
    private ShownPlates platesShown;
    private bool selectionFrameHidden, selectionPlain;
    private uint? paintBaseColor;

    /// <summary>The plates drawn: the bed model, plate, grid and logo, and the icons, number and name on the plate. What is not drawn
    /// does not answer a click either.</summary>
    public ShownPlates PlatesShown
    {
        get { lock (paintGate) return platesShown; }
        set
        {
            lock (paintGate) { if (platesShown == value) return; platesShown = value; }
            if (hoveredPlateSurface is { } hovered && !value.Includes(hovered.Plate)) { hoveredPlateSurface = null; PlateControlHovered?.Invoke(null); }
            RequestNextFrameRendering();
        }
    }

    /// <summary>The white frame around the selection is not drawn. <see cref="SelectionBounds"/> stays: the handles and "fit to the
    /// selection" use it.</summary>
    public bool SelectionFrameHidden
    {
        get { lock (paintGate) return selectionFrameHidden; }
        set { lock (paintGate) { if (selectionFrameHidden == value) return; selectionFrameHidden = value; } RequestNextFrameRendering(); }
    }

    /// <summary>The selected meshes are drawn in their own colour (not brightened) and nothing is darkened outside the print volume.</summary>
    public bool SelectionPlain
    {
        get { lock (paintGate) return selectionPlain; }
        set { lock (paintGate) { if (selectionPlain == value) return; selectionPlain = value; } RequestNextFrameRendering(); }
    }

    /// <summary>The colour (0xRRGGBB) of every face that is not painted, in place of the parts' own; null: the parts' own. Painted faces
    /// keep theirs.</summary>
    public uint? PaintBaseColor
    {
        get { lock (paintGate) return paintBaseColor; }
        set { lock (paintGate) { if (paintBaseColor == value) return; paintBaseColor = value; } RequestNextFrameRendering(); }
    }

    /// <summary>A second left press within the double-click time, without Ctrl, Shift or Alt, on nothing: no handle, plate icon, model or
    /// wipe tower (GLCanvas3D.cpp 5965-5985 deselects everything then, whatever tool is open). Not in the preview.</summary>
    public event Action? EmptyDoubleClicked;

    private bool EmptyDoubleClick(PointerPressedEventArgs e, PointerPoint point)
    {
        if (e.ClickCount != 2 || e.KeyModifiers != KeyModifiers.None || showToolpaths || EmptyDoubleClicked is not { } handler
            || point.Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed) return false;
        if (ShownPick(point.Position, volumes: true) is not null || PickRayAt(point.Position) is { } ray && WipeTowerHit(ray, out _) is not null) return false;
        leftPress = null; leftOnModel = leftDragged = false;   // its release is not a click on empty space as well
        handler();
        return true;
    }
}
