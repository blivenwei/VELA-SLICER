using System.Numerics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.OpenGL;
using Avalonia.Platform;
using Vela.Contracts;

namespace Vela.Rendering;

public enum PaintPointerKind { Hover, Down, Move, Up, Cancel }

/// <summary>Which tool owns left gestures on surfaces: painting or the text and shapes tool.</summary>
public enum SurfaceGestureOwner { None, Paint, Decal }

/// <summary>Brush drags locked to one screen direction (as Orca 2.5 m_vertical_only / m_horizontal_only).</summary>
public enum PaintAxisLock { None, Vertical, Horizontal }

/// <summary>Paint input in DIPs; Hit is null when the pointer is off the model. Right: the stroke runs with the right button
/// (support / seam / fuzzy skin painting).</summary>
public readonly record struct PaintPointerEvent(PaintPointerKind Kind, PaintHit? Hit, bool Shift, Point Position, bool Right = false);

public sealed partial class SceneViewport
{
    private sealed record PickFrame(CameraFrame Frame, int Width, int Height);
    private PickFrame? pickFrame;
    private readonly object pickerGate = new();
    private Task<MeshPicker>? picker;
    private IReadOnlyList<RenderMesh>? pickerScene;

    private readonly object paintGate = new();
    private PaintOverlay[] paintOverlays = [];
    private uint[] paintColors = [];
    private int paintVersion, paintUploadedVersion = -1, overlayVertexCount;
    private PaintBrushCursor? brushCursor;
    private readonly Dictionary<(int Object, int Instance), CameraBounds> paintObjectBounds = [];

    public PaintBrushCursor? HeightRangeCursor(PaintHit hit, float height, uint color)
    {
        var key = (hit.ObjectIndex, hit.InstanceIndex);
        if (!paintObjectBounds.TryGetValue(key, out var bounds))
        {
            var minimum = new Vector3(float.MaxValue); var maximum = new Vector3(float.MinValue);
            foreach (var mesh in scene.Where(m => m.ObjectIndex == key.ObjectIndex && m.InstanceIndex == key.InstanceIndex && m.IsModelPart))
            for (var i = 0; i + 2 < mesh.Mesh.Vertices.Length; i += 3)
            {
                var p = MeshPicker.Transform(mesh.Mesh.Vertices.AsSpan(i,3),mesh.Transform);
                minimum = Vector3.Min(minimum,p); maximum = Vector3.Max(maximum,p);
            }
            if (minimum.X > maximum.X) return null;
            paintObjectBounds[key] = bounds = new(minimum,maximum);
        }
        var bottom = new Vector3(bounds.Minimum.X,bounds.Minimum.Y,hit.WorldHit.Z);
        var top = new Vector3(bounds.Maximum.X,bounds.Maximum.Y,hit.WorldHit.Z + height);
        return new(hit.WorldHit,Vector3.UnitZ,0,color,HeightBounds:new(bottom,top));
    }
    private int overlayVertexArray, overlayVertexBuffer;
    private int flatProgram, flatMatrixLocation, cursorVertexArray, cursorVertexBuffer;
    private unsafe delegate* unmanaged<float, float, void> glPolygonOffset;
    private unsafe delegate* unmanaged<int, int, int, int, int, int, void*, void> glReadPixels;
    private TaskCompletionSource<bool>? captureCompletion;
    private string? capturePath;
    private bool painting, paintingRight;
    private IPointer? paintPointer;

    /// <summary>A right press on a model paints too (support / seam / fuzzy skin), instead of panning or opening the context menu; on
    /// blank space the right button keeps its camera use.</summary>
    public bool PaintRightButton { get; set; }
    private Point paintPosition, paintPressPosition;

    /// <summary>While a paint drag runs, Vertical keeps the pointer's x and Horizontal its y at the press (Orca keeps them at the last
    /// painted point, which under the lock always has the press's x / y). Read at every move.</summary>
    public PaintAxisLock PaintAxisLock { get; set; }

    /// <summary>Ctrl + wheel while painting owns the surface: +1 / -1 per notch instead of zooming (adjusts the open tool's value).
    /// Without a handler the wheel zooms as usual.</summary>
    public event Action<int>? PaintWheel;

    /// <summary>Alt + wheel while painting: the section view by a notch.</summary>
    public event Action<int>? PaintSectionWheel;

    internal bool PaintWheeled(PointerWheelEventArgs e)
    {
        if (!PaintMode || e.Delta.Y == 0) return false;
        var notch = e.Delta.Y > 0 ? 1 : -1;
        if ((e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0 && PaintWheel is not null) { PaintWheel(notch); return true; }
        if ((e.KeyModifiers & KeyModifiers.Alt) != 0 && PaintSectionWheel is not null) { PaintSectionWheel(notch); return true; }
        return false;
    }

    internal Point PaintPressPosition { get => paintPressPosition; set => paintPressPosition = value; }
    internal Point LockedPaintPosition(Point position) => PaintAxisLock switch
    {
        PaintAxisLock.Vertical => new(paintPressPosition.X, position.Y),
        PaintAxisLock.Horizontal => new(position.X, paintPressPosition.Y),
        _ => position,
    };

    public event Action<PaintPointerEvent>? SurfacePointer;

    private SurfaceGestureOwner surfaceOwner;
    private bool paintMode => surfaceOwner != SurfaceGestureOwner.None;
    public SurfaceGestureOwner SurfaceOwner
    {
        get => surfaceOwner;
        set
        {
            if (value == surfaceOwner) return;
            CancelPaintGesture();
            surfaceOwner = value;
            if (value != SurfaceGestureOwner.None) ScenePicker(); else BrushCursor = null;
            SurfacePickFilter = null;   // each owner sets its own after taking the gestures
        }
    }
    /// <summary>Left on a surface paints; Ctrl bypasses the painter, and camera gestures keep their normal mapping. True only while
    /// painting owns the surface gestures (not for the text and shapes tool).</summary>
    public bool PaintMode
    {
        get => surfaceOwner == SurfaceGestureOwner.Paint;
        set { if (value) SurfaceOwner = SurfaceGestureOwner.Paint; else if (surfaceOwner == SurfaceGestureOwner.Paint) SurfaceOwner = SurfaceGestureOwner.None; }
    }
    /// <summary>Picks of the surface gestures admit only these meshes (object, instance, volume); null admits all. Cleared when the
    /// owner changes.</summary>
    public Func<int, int, int, bool>? SurfacePickFilter { get; set; }

    public PaintBrushCursor? BrushCursor
    {
        get { lock (paintGate) return brushCursor; }
        set { lock (paintGate) brushCursor = value; RequestNextFrameRendering(); }
    }

    public void SetPaintOverlays(IReadOnlyList<PaintOverlay> overlays, IReadOnlyList<uint> stateColors)
    {
        PaintOverlayBuffer.Validate(overlays);
        ArgumentNullException.ThrowIfNull(stateColors);
        var list = overlays.ToArray(); var colors = stateColors.ToArray();
        lock (paintGate) { paintOverlays = list; paintColors = colors; paintVersion++; }
        RequestNextFrameRendering();
    }

    /// <summary><paramref name="overlayFollows"/>: the new scene only moves meshes; the overlay is kept and drawn through matrices
    /// (BakedTransforms) instead of being rebuilt.</summary>
    private void PaintSceneChanged(bool overlayFollows = false)
    {
        paintObjectBounds.Clear();
        if (!overlayFollows) lock (paintGate) paintVersion++;
        UpdateOverlayDeltas();
        lock (pickerGate) { picker = null; pickerScene = null; }
        if (paintMode) ScenePicker(); // prebuild off the UI thread (~0.2 s per 500k triangles)
    }

    /// <summary>Tests: a picker build started from now on waits for this task first (a stand-in for a large model, whose build
    /// takes a while).</summary>
    internal Task? PickerBuildHold { get; set; }

    private Task<MeshPicker> ScenePicker()
    {
        var current = scene;
        lock (pickerGate)
        {
            if (picker is null || !ReferenceEquals(pickerScene, current))
            {
                picker = PickerBuildHold is { } hold
                    ? Task.Run(async () => { await hold.ConfigureAwait(false); return new MeshPicker(current); })
                    : Task.Run(() => new MeshPicker(current));
                pickerScene = current;
            }
            return picker;
        }
    }

    /// <summary>What is drawn at <paramref name="position"/>, where it is drawn: nothing a tool hides, and only what the painting section
    /// leaves.</summary>
    public PaintHit? Pick(Point position) => ShownPick(position);

    public PaintHit? Pick(Point position, Func<int, int, int, bool>? accept) => Pick(position, accept, volumes: false);

    /// <summary>As <see cref="Pick(Point, Func{int, int, int, bool}?)"/>; <paramref name="volumes"/> also hits the drawn modifier-like
    /// volumes.</summary>
    public PaintHit? Pick(Point position, Func<int, int, int, bool>? accept, bool volumes)
    {
        if (Volatile.Read(ref pickFrame) is not { } frame) return null;
        var active = ScenePicker().GetAwaiter().GetResult();
        var scale = (VisualRoot as Avalonia.Controls.TopLevel)?.RenderScaling ?? 1;
        var pixel = new Vector2((float)(position.X * scale), (float)(position.Y * scale));
        return active.Pick(MeshPicker.CreateRay(frame.Frame.View, frame.Frame.Projection, pixel, frame.Width, frame.Height), accept, volumes, PaintPickClip());
    }

    /// <summary>The CPU picker build for the current scene (starts it when missing or stale). Callers on the UI thread
    /// that must not block check IsCompleted and retry once it finishes; a completed task means <see cref="PickRay"/>
    /// returns without waiting, on this same scene.</summary>
    public Task ScenePickerReady() => ScenePicker();

    /// <summary>The picker of the current scene when its build has finished (starts the build otherwise and returns null); immutable,
    /// safe to use off the UI thread.</summary>
    public MeshPicker? ScenePickerIfReady => ScenePicker() is { IsCompletedSuccessfully: true } t ? t.Result : null;

    public PaintHit? PickRay(Vector3 origin, Vector3 direction, Func<int, int, int, bool>? accept) =>
        ScenePicker().GetAwaiter().GetResult().Pick(new PickRay(origin, Vector3.Normalize(direction), null), accept);

    // Where the meshes are drawn, pending transforms included.
    private PaintHit? SurfacePick(Point position) => ShownPick(position, SurfacePickFilter);

    public Task<bool> CaptureNextFrameAsync(string pngPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(pngPath);
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (paintGate) { captureCompletion?.TrySetResult(false); captureCompletion = completion; capturePath = pngPath; }
        Avalonia.Threading.Dispatcher.UIThread.Post(RequestNextFrameRendering);
        return completion.Task;
    }

    private void RaisePaint(PaintPointerKind kind, PointerEventArgs e, Point position)
    {
        paintPosition = position;
        SurfacePointer?.Invoke(new(kind, SurfacePick(position), e.KeyModifiers.HasFlag(KeyModifiers.Shift), position, paintingRight && kind != PaintPointerKind.Hover));
    }

    /// <summary>Only a left press on a model is a paint gesture. As Lix, Ctrl bypasses the painter so the canvas uses its configured
    /// camera action, even over an object.</summary>
    private bool PaintPressed(PointerPressedEventArgs e)
    {
        if (!paintMode) return false;
        var point = e.GetCurrentPoint(this);
        var cameraModifier = (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0;
        if (painting)
        {
            if (cameraModifier || point.Properties.PointerUpdateKind is PointerUpdateKind.MiddleButtonPressed
                || point.Properties.PointerUpdateKind == (paintingRight ? PointerUpdateKind.LeftButtonPressed : PointerUpdateKind.RightButtonPressed))
            { CancelPaintGesture(); return false; }
            e.Handled = true; return true;
        }
        var right = PaintRightButton && PaintMode && point.Properties.PointerUpdateKind == PointerUpdateKind.RightButtonPressed && !point.Properties.IsLeftButtonPressed;
        if (cameraModifier || rotating || panning || point.Properties.IsMiddleButtonPressed
            || !right && (point.Properties.IsRightButtonPressed || point.Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed)) return false;
        if (SurfacePick(point.Position) is not { } hit) return false;
        painting = true; paintingRight = right; paintPointer = e.Pointer; paintPosition = paintPressPosition = point.Position;
        e.Pointer.Capture(this); Focus();
        SurfacePointer?.Invoke(new(PaintPointerKind.Down, hit, e.KeyModifiers.HasFlag(KeyModifiers.Shift), point.Position, right));
        e.Handled = true; return true;
    }

    private bool PaintMoved(PointerEventArgs e)
    {
        if (!paintMode) return false;
        var point = e.GetCurrentPoint(this);
        if (painting)
        {
            if (!(paintingRight ? point.Properties.IsRightButtonPressed : point.Properties.IsLeftButtonPressed)) { CancelPaintGesture(); return false; }
            if ((e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0
                || (paintingRight ? point.Properties.IsLeftButtonPressed : point.Properties.IsRightButtonPressed) || point.Properties.IsMiddleButtonPressed)
            {
                CancelPaintGesture();
                // As Lix: changing to Ctrl mid-stroke gives control back to navigation.
                BeginCameraGesture(e, point);
                return false;
            }
            RaisePaint(PaintPointerKind.Move, e, LockedPaintPosition(point.Position)); e.Handled = true; return true;
        }
        if (!rotating && !panning && rightGesture == RightGesture.None) RaisePaint(PaintPointerKind.Hover, e, point.Position);
        return false;
    }

    private bool PaintReleased(PointerReleasedEventArgs e)
    {
        if (!painting || e.InitialPressMouseButton != (paintingRight ? MouseButton.Right : MouseButton.Left)) return false;
        painting = false; paintPointer = null;
        e.Pointer.Capture(null);
        RaisePaint(PaintPointerKind.Up, e, LockedPaintPosition(e.GetPosition(this)));
        paintingRight = false;
        e.Handled = true; return true;
    }

    public void CancelPaintGesture()
    {
        var active = painting; var pointer = paintPointer;
        painting = paintingRight = false; paintPointer = null;
        if (pointer is not null && ReferenceEquals(pointer.Captured, this)) pointer.Capture(null);
        if (active) SurfacePointer?.Invoke(new(PaintPointerKind.Cancel, null, false, paintPosition));
        BrushCursor = null;
    }
    private void PaintCaptureLost()
    {
        var active = painting; painting = paintingRight = false; paintPointer = null;
        if (active) SurfacePointer?.Invoke(new(PaintPointerKind.Cancel, null, false, paintPosition));
    }

    private unsafe void InitPaint(GlInterface gl, string prefix)
    {
        var vertexShader = gl.CreateShader(0x8B31);
        var fragmentShader = gl.CreateShader(0x8B30);
        try
        {
            var error = gl.CompileShaderAndGetError(vertexShader, prefix + """
                in vec3 position;
                in vec3 color;
                uniform mat4 viewProjection;
                out vec3 materialColor;
                void main() { materialColor = color; gl_Position = viewProjection * vec4(position, 1.0); }
                """);
            if (!string.IsNullOrEmpty(error)) throw new InvalidOperationException(error);
            error = gl.CompileShaderAndGetError(fragmentShader, prefix + """
                in vec3 materialColor;
                out vec4 fragmentColor;
                void main() { fragmentColor = vec4(materialColor, 1.0); }
                """);
            if (!string.IsNullOrEmpty(error)) throw new InvalidOperationException(error);
            flatProgram = gl.CreateProgram();
            gl.AttachShader(flatProgram, vertexShader);
            gl.AttachShader(flatProgram, fragmentShader);
            gl.BindAttribLocationString(flatProgram, 0, "position");
            gl.BindAttribLocationString(flatProgram, 1, "color");
            error = gl.LinkProgramAndGetError(flatProgram);
            if (!string.IsNullOrEmpty(error)) throw new InvalidOperationException(error);
        }
        finally { gl.DeleteShader(vertexShader); gl.DeleteShader(fragmentShader); }
        flatMatrixLocation = gl.GetUniformLocationString(flatProgram, "viewProjection");
        overlayVertexArray = gl.GenVertexArray(); overlayVertexBuffer = gl.GenBuffer();
        cursorVertexArray = gl.GenVertexArray(); cursorVertexBuffer = gl.GenBuffer();
        glPolygonOffset = (delegate* unmanaged<float, float, void>)gl.GetProcAddress("glPolygonOffset");
        glReadPixels = (delegate* unmanaged<int, int, int, int, int, int, void*, void>)gl.GetProcAddress("glReadPixels");
        paintUploadedVersion = -1;
    }

    /// <summary>Overlays after the base mesh (same program/lighting, pulled forward by polygon offset), then the cursor ring.</summary>
    private unsafe void RenderPaint(GlInterface gl, Matrix4x4 matrix, Matrix4x4 view)
    {
        if (overlayVertexArray == 0) return;
        PaintOverlay[] overlays; uint[] colors; int version; PaintBrushCursor? cursor;
        lock (paintGate) { overlays = paintOverlays; colors = paintColors; version = paintVersion; cursor = brushCursor; }
        if (version != paintUploadedVersion && OverlayVertices(overlays, colors, version) is var (built, builtRanges, builtRuns, builtMeshes))
        {
            gl.BindVertexArray(overlayVertexArray);
            UploadOverlayVertices(gl, built, overlays.Length == 0 ? [] : builtRanges, overlays.Length == 0 ? [] : builtRuns, builtMeshes);
            paintUploadedVersion = version;
        }
        else ContinueOverlayUpload(gl);
        // while a large overlay of another scene is still being built, the old one is not drawn over the new scene; one of a
        // scene the current one only moves is drawn through matrices (BakedTransforms)
        if (overlayVertexCount > 0 && overlayShown && !paintOverlaySuppressed)
        {
            gl.BindVertexArray(overlayVertexArray);
            gl.BindBuffer(0x8892, overlayVertexBuffer);
            BindPackedSceneLayout(gl);
            gl.UseProgram(program);
            gl.UniformMatrix4fv(matrixLocation, 1, false, &matrix);
            gl.UniformMatrix4fv(viewLocation, 1, false, &view);
            if (glPolygonOffset != null) { gl.Enable(0x8037); glPolygonOffset(-1, -2); }
            ApplyPaintSection(overlay: true);   // painted facets are clipped too, without the overhang tint (Bambu render_triangles)
            int[] overlayRanges; PaintOverlayRun[][] runs; ScenePalette? shown;
            lock (paintGate) { overlayRanges = overlayFirstVertex; runs = overlayRuns; shown = palette; }
            Matrix4x4[]? deltas; lock (paintGate) deltas = overlayDeltas;
            DrawRanges(gl, overlayRanges, overlayVertexCount, OverlaySegments(shown, runs, MeshOverrides(scene)), deltas, baseOffset: (-1, -2));
            if (glPolygonOffset != null) { glPolygonOffset(0, 0); gl.Disable(0x8037); }
            ApplyPaintSection(overlay: false);
        }
        if (cursor is { } ring && flatProgram != 0)
        {
            var points = PaintOverlayBuffer.BuildRing(ring);
            gl.BindVertexArray(cursorVertexArray);
            gl.BindBuffer(0x8892, cursorVertexBuffer);
            fixed (float* pointer = points) gl.BufferData(0x8892, points.Length * sizeof(float), (nint)pointer, 0x88E0);
            gl.VertexAttribPointer(0, 3, 0x1406, 0, 24, 0);
            gl.VertexAttribPointer(1, 3, 0x1406, 0, 24, 12);
            gl.EnableVertexAttribArray(0); gl.EnableVertexAttribArray(1);
            gl.UseProgram(flatProgram);
            gl.UniformMatrix4fv(flatMatrixLocation, 1, false, &matrix);
            if (ring.HeightBounds is not null) gl.DrawArrays(0x0001, 0, points.Length / 6);
            else for (var offset = 0; offset < points.Length / 6; offset += PaintOverlayBuffer.RingSegments)
                gl.DrawArrays(0x0002, offset, PaintOverlayBuffer.RingSegments);
        }
    }

    private unsafe void CompleteCapture(GlInterface gl, int fb)
    {
        TaskCompletionSource<bool>? completion; string? path;
        lock (paintGate) { completion = captureCompletion; path = capturePath; captureCompletion = null; capturePath = null; }
        if (completion is null || path is null) return;
        try
        {
            if (glReadPixels == null) { completion.TrySetResult(false); return; }
            var scaling = (VisualRoot as Avalonia.Controls.TopLevel)?.RenderScaling ?? 1;
            var width = Math.Max(1, (int)(Bounds.Width * scaling)); var height = Math.Max(1, (int)(Bounds.Height * scaling));
            var pixels = new byte[width * height * 4];
            gl.BindFramebuffer(0x8D40, fb);
            fixed (byte* pointer = pixels) glReadPixels(0, 0, width, height, 0x1908, 0x1401, pointer);
            for (var i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
            using var bitmap = new WriteableBitmap(new PixelSize(width, height), new Avalonia.Vector(96, 96), PixelFormat.Rgba8888, AlphaFormat.Unpremul);
            using (var locked = bitmap.Lock())
                for (var y = 0; y < height; y++)
                    Marshal.Copy(pixels, (height - 1 - y) * width * 4, locked.Address + y * locked.RowBytes, width * 4);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            bitmap.Save(path);
            completion.TrySetResult(true);
        }
        catch (Exception ex) { RenderError?.Invoke(ex.Message); completion.TrySetResult(false); }
    }

    private void ReleasePaint(GlInterface? gl)
    {
        if (gl is not null)
        {
            if (overlayVertexBuffer != 0) gl.DeleteBuffer(overlayVertexBuffer);
                if (cursorVertexBuffer != 0) gl.DeleteBuffer(cursorVertexBuffer);
            if (overlayVertexArray != 0) gl.DeleteVertexArray(overlayVertexArray);
            if (cursorVertexArray != 0) gl.DeleteVertexArray(cursorVertexArray);
            if (flatProgram != 0) gl.DeleteProgram(flatProgram);
        }
        overlayVertexBuffer = cursorVertexBuffer = overlayVertexArray = cursorVertexArray = flatProgram = 0;
        overlayVertexCount = 0; paintUploadedVersion = -1;
        ForgetOverlayUpload();
        unsafe { glPolygonOffset = null; glReadPixels = null; }
        lock (paintGate) { captureCompletion?.TrySetResult(false); captureCompletion = null; capturePath = null; }
    }
}
