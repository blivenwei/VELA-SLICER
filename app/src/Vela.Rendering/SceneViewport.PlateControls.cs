using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.OpenGL;

namespace Vela.Rendering;

public enum PlateSurfaceAction { None, Delete, Orient, Arrange, Lock, Settings, Rename, MoveFront, Add }

/// <summary>A textured XY-plane rectangle, shared by drawing and ray picking. UV coordinates use top-down image rows.</summary>
public sealed record PlateSurfaceItem(int Plate, PlateSurfaceAction Action, Vector2 Minimum, Vector2 Maximum,
    Vector4 Uv, bool Enabled, string Label);

public sealed partial class SceneViewport
{
    // As Lix PartPlate: the plate icons/numbers are world-space geometry at GROUND_Z.
    private const float PlateControlZ = -.03f;
    private PlateSurfaceItem[] plateSurfaceItems = [];
    private CameraBounds? plateSurfaceBounds;   // the icons, numbers and names, for the near/far planes
    private BedTexture? plateSurfaceAtlas;
    private float[] plateSurfaceVertices = [];
    private int plateSurfaceArray, plateSurfaceBuffer, plateSurfaceTexture, plateSurfaceVertexCount;
    private bool plateSurfaceDirty = true;
    private PlateSurfaceItem? pressedPlateSurface, hoveredPlateSurface;
    private Point plateSurfacePress;
    private bool plateSurfaceDragged;
    private int keyboardPlateSurface = -1;
    public event Action<PlateSurfaceItem>? PlateControlClicked;
    public event Action<PlateSurfaceItem?>? PlateControlHovered;
    public IReadOnlyList<PlateSurfaceItem> PlateSurfaceItems { get { lock (paintGate) return plateSurfaceItems; } }

    // The view toolbar occupies the canvas edge: reuse the plate-fit margin but centre the horizontal framing on the plate plus its
    // controls/number so neither is clipped. Only explicit/initial automatic plate framing uses this.
    private CameraBounds PlateFramingBounds(CameraBounds plate)
    {
        if (showToolpaths) return plate;
        var left = plate.Minimum.X; var right = plate.Maximum.X;
        lock (paintGate)
            foreach (var item in plateSurfaceItems)
                if (item.Plate == bedSelectedPlate && float.IsFinite(item.Minimum.X) && float.IsFinite(item.Maximum.X))
                { left = Math.Min(left, item.Minimum.X); right = Math.Max(right, item.Maximum.X); }
        var offset = new Vector3((left + right - plate.Minimum.X - plate.Maximum.X) / 2, 0, 0);
        return new(plate.Minimum + offset, plate.Maximum + offset);
    }

    public void SetPlateControls(BedTexture? atlas, IReadOnlyList<PlateSurfaceItem> items)
    {
        var vertices = new List<float>(items.Count * 30);
        CameraBounds? bounds = null;
        foreach (var item in items)
        {
            if (CameraBounds.IsFinite(new(item.Minimum, PlateControlZ)) && CameraBounds.IsFinite(new(item.Maximum, PlateControlZ)))
            {
                var box = new CameraBounds(new(Vector2.Min(item.Minimum, item.Maximum), PlateControlZ), new(Vector2.Max(item.Minimum, item.Maximum), PlateControlZ));
                bounds = bounds is { } all ? all.Merge(box) : box;
            }
            var a = item.Minimum; var b = item.Maximum; var uv = item.Uv;
            Vertex(a.X, a.Y, uv.X, uv.W); Vertex(b.X, a.Y, uv.Z, uv.W); Vertex(b.X, b.Y, uv.Z, uv.Y);
            Vertex(a.X, a.Y, uv.X, uv.W); Vertex(b.X, b.Y, uv.Z, uv.Y); Vertex(a.X, b.Y, uv.X, uv.Y);
        }
        lock (paintGate)
        {
            plateSurfaceItems = items.ToArray(); plateSurfaceAtlas = atlas; plateSurfaceBounds = bounds;
            plateSurfaceVertices = vertices.ToArray(); plateSurfaceDirty = true;
            if (keyboardPlateSurface >= items.Count) keyboardPlateSurface = -1;
        }
        RequestNextFrameRendering();
        void Vertex(float x, float y, float u, float v) { vertices.Add(x); vertices.Add(y); vertices.Add(PlateControlZ); vertices.Add(u); vertices.Add(v); }
    }

    /// <param name="labels">Also the plate's number and name (a right click on them is a click on the plate).</param>
    private PlateSurfaceItem? PickPlateControl(Point point, bool labels = false)
    {
        if (showToolpaths || paintMode || assemblyView || PickRayAt(point) is not { } ray || Math.Abs(ray.Direction.Z) < 1e-6f) return null;
        var distance = (PlateControlZ - ray.Origin.Z) / ray.Direction.Z;
        if (distance <= 0) return null;
        var p = ray.Origin + ray.Direction * distance;
        PlateSurfaceItem[] items; ShownPlates shown; lock (paintGate) { items = plateSurfaceItems; shown = platesShown; }
        foreach (var item in items)
        {
            if (!shown.Includes(item.Plate) || item.Action == PlateSurfaceAction.None && !labels || p.X < item.Minimum.X || p.X > item.Maximum.X || p.Y < item.Minimum.Y || p.Y > item.Maximum.Y) continue;
            // A nearer model hides the plate control in both rendering and picking.
            if (ShownPick(point) is { } hit && Vector3.Distance(hit.WorldHit, ray.Origin) < distance) return null;
            return item;
        }
        return null;
    }

    private bool PlateControlPressed(PointerPressedEventArgs e)
    {
        var pointer = e.GetCurrentPoint(this);
        if (!pointer.Properties.IsLeftButtonPressed || PickPlateControl(pointer.Position) is not { } item) return false;
        pressedPlateSurface = item; plateSurfacePress = pointer.Position; plateSurfaceDragged = false;
        Focus(); e.Pointer.Capture(this); e.Handled = true;
        return true;
    }

    private bool PlateControlMoved(PointerEventArgs e)
    {
        var position = e.GetPosition(this);
        if (pressedPlateSurface is not null)
        {
            if (Math.Abs(position.X - plateSurfacePress.X) > ClickSlop || Math.Abs(position.Y - plateSurfacePress.Y) > ClickSlop) plateSurfaceDragged = true;
            e.Handled = true; return true;
        }
        var hovered = PickPlateControl(position);
        if (hovered != hoveredPlateSurface) { hoveredPlateSurface = hovered; PlateControlHovered?.Invoke(hovered); }
        return false;
    }

    private bool PlateControlReleased(PointerReleasedEventArgs e)
    {
        if (pressedPlateSurface is not { } pressed || e.InitialPressMouseButton != MouseButton.Left) return false;
        var released = PickPlateControl(e.GetPosition(this));
        pressedPlateSurface = null;
        e.Pointer.Capture(null); e.Handled = true;
        if (!plateSurfaceDragged && released is { Enabled: true } && released.Plate == pressed.Plate && released.Action == pressed.Action)
            PlateControlClicked?.Invoke(released);
        return true;
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        hoveredPlateSurface = null; PlateControlHovered?.Invoke(null);
        base.OnPointerExited(e);
    }

    // Keep the plane controls keyboard-operable without drawing a second screen overlay. F6 cycles; Enter activates.
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (!e.Handled && ViewShortcut(e)) { e.Handled = true; base.OnKeyDown(e); return; }   // Ctrl+0..6 views
        // As a click on them: not while they are not drawn.
        var usable = !showToolpaths && !paintMode && !assemblyView;
        if (usable && e.Key == Key.F6)
        {
            var items = PlateSurfaceItems; var shown = PlatesShown;
            for (var n = 0; n < items.Count; n++)
            {
                keyboardPlateSurface = (keyboardPlateSurface + 1) % items.Count;
                var item = items[keyboardPlateSurface];
                if (!item.Enabled || item.Action == PlateSurfaceAction.None || !shown.Includes(item.Plate)) continue;
                ToolTip.SetTip(this, item.Label); ToolTip.SetIsOpen(this, true);
                Avalonia.Automation.AutomationProperties.SetName(this, item.Label); break;
            }
            e.Handled = true;
        }
        else if (usable && e.Key is Key.Enter or Key.Space && keyboardPlateSurface >= 0 && keyboardPlateSurface < PlateSurfaceItems.Count)
        {
            var item = PlateSurfaceItems[keyboardPlateSurface];
            if (item.Enabled && item.Action != PlateSurfaceAction.None && PlatesShown.Includes(item.Plate)) PlateControlClicked?.Invoke(item);
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }

    /// <summary>The plate icons, numbers and names; <paramref name="opacity"/> is BedView.ControlOpacity.</summary>
    private unsafe void RenderPlateControls(GlInterface gl, Matrix4x4 matrix, float opacity)
    {
        if (showToolpaths || assemblyView || bedTextureProgram == 0 || glBlendFunc == null) return;
        PlateSurfaceItem[] items; ShownPlates shown;
        lock (paintGate)
        {
            items = plateSurfaceItems; shown = platesShown;
            if (plateSurfaceDirty)
            {
                if (plateSurfaceTexture != 0) { gl.DeleteTexture(plateSurfaceTexture); plateSurfaceTexture = 0; }
                plateSurfaceVertexCount = 0;
                if (plateSurfaceAtlas is { } atlas && plateSurfaceVertices.Length > 0)
                {
                    if (plateSurfaceArray == 0) { plateSurfaceArray = gl.GenVertexArray(); plateSurfaceBuffer = gl.GenBuffer(); }
                    gl.BindVertexArray(plateSurfaceArray); gl.BindBuffer(0x8892, plateSurfaceBuffer);
                    fixed (float* vertices = plateSurfaceVertices) gl.BufferData(0x8892, plateSurfaceVertices.Length * sizeof(float), (nint)vertices, 0x88E4);
                    plateSurfaceVertexCount = plateSurfaceVertices.Length / 5;
                    plateSurfaceTexture = gl.GenTexture(); gl.ActiveTexture(0x84C0); gl.BindTexture(0x0DE1, plateSurfaceTexture);
                    fixed (byte* pixels = atlas.Rgba) gl.TexImage2D(0x0DE1, 0, 0x1908, atlas.Width, atlas.Height, 0, 0x1908, 0x1401, (nint)pixels);
                    gl.TexParameteri(0x0DE1, 0x2802, 0x812F); gl.TexParameteri(0x0DE1, 0x2803, 0x812F);
                    gl.TexParameteri(0x0DE1, 0x2800, 0x2601); gl.TexParameteri(0x0DE1, 0x2801, 0x2601);
                }
                plateSurfaceDirty = false;
            }
        }
        if (plateSurfaceTexture == 0 || plateSurfaceVertexCount == 0) return;
        gl.DepthMask(0); gl.Enable(0x0BE2); glBlendFunc(1, 0x0303);
        gl.BindVertexArray(plateSurfaceArray); gl.BindBuffer(0x8892, plateSurfaceBuffer);
        gl.VertexAttribPointer(0, 3, 0x1406, 0, 20, 0); gl.VertexAttribPointer(1, 2, 0x1406, 0, 20, 12);
        gl.EnableVertexAttribArray(0); gl.EnableVertexAttribArray(1);
        gl.UseProgram(bedTextureProgram); gl.UniformMatrix4fv(bedTextureMatrixLocation, 1, false, &matrix); UniformBedTextureOpacity(gl, opacity);
        gl.ActiveTexture(0x84C0); gl.BindTexture(0x0DE1, plateSurfaceTexture);
        // six vertices per item, in their order: one call per run of shown ones
        for (var first = 0; first < items.Length; first++)
        {
            var end = first;
            while (end < items.Length && shown.Includes(items[end].Plate)) end++;
            if (end > first) gl.DrawArrays(0x0004, first * 6, (end - first) * 6);
            first = end;
        }
        gl.BindTexture(0x0DE1, 0); gl.Disable(0x0BE2); gl.DepthMask(1);
    }

    private void ReleasePlateControls(GlInterface? gl)
    {
        if (gl is not null)
        {
            if (plateSurfaceTexture != 0) gl.DeleteTexture(plateSurfaceTexture);
            if (plateSurfaceArray != 0) gl.DeleteVertexArray(plateSurfaceArray);
            if (plateSurfaceBuffer != 0) gl.DeleteBuffer(plateSurfaceBuffer);
        }
        plateSurfaceTexture = plateSurfaceArray = plateSurfaceBuffer = plateSurfaceVertexCount = 0;
        plateSurfaceDirty = true;
    }
}
