using System.Globalization;
using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Rendering;
using Avalonia.Threading;

namespace Vela.Rendering;

/// <summary>Lix's 3D navigator (ImGuizmo ViewManipulate): a 128 px cube in the lower left corner turned with the camera. Each face is cut
/// into 3 x 3 panels (0.25 / 0.5 / 0.25); a click on a panel turns the camera toward that face, edge or corner over 40 frames (direction
/// lerp 0.2 per frame), a drag on the cube rotates the camera at the view's own speed. Both turn about the view's rotation
/// centre (D-UI-032). auto_perspective is off by default, so a face click
/// keeps the perspective camera.</summary>
public sealed class ViewNavigator : Control, ICustomHitTest
{
    public const double CubeSize = 116;
    private readonly SceneViewport viewport;
    private readonly DispatcherTimer animation = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private Vector3 animationTarget, animationPivot;
    private int animationFrames;
    private (int Face, int Panel)? hover, pressed;
    private bool dragging;
    private Point lastPointer;

    private static readonly IBrush FaceBrush = new SolidColorBrush(Color.FromRgb(196, 196, 196));
    private static readonly IBrush HoverBrush = new SolidColorBrush(Color.FromArgb(0x80, 0xF0, 0xA0, 0x60));
    private static readonly IBrush TextBrush = new SolidColorBrush(Color.FromRgb(51, 51, 51));
    private static readonly Pen EdgePen = new(new SolidColorBrush(Color.FromRgb(168, 168, 168)), 1);
    private static readonly Color[] AxisColors = [Color.FromRgb(255, 60, 91), Color.FromRgb(100, 200, 24), Color.FromRgb(47, 136, 233)];

    // Faces: outward normal, text reading direction and text down direction (Lix's labels read upright from the front).
    private static readonly (Vector3 Normal, Vector3 Right, Vector3 Down, string Label)[] Faces =
    [
        (-Vector3.UnitY, Vector3.UnitX, -Vector3.UnitZ, "Front"), (Vector3.UnitY, -Vector3.UnitX, -Vector3.UnitZ, "Back"),
        (Vector3.UnitX, Vector3.UnitY, -Vector3.UnitZ, "Right"), (-Vector3.UnitX, -Vector3.UnitY, -Vector3.UnitZ, "Left"),
        (Vector3.UnitZ, Vector3.UnitX, -Vector3.UnitY, "Top"), (-Vector3.UnitZ, Vector3.UnitX, Vector3.UnitY, "Bottom"),
    ];
    private static readonly double[] Cuts = [-.5, -.25, .25, .5];

    public Func<string, string> Localize { get; set; } = x => x;

    public ViewNavigator(SceneViewport viewport)
    {
        this.viewport = viewport;
        Width = Height = CubeSize;
        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Bottom;
        ClipToBounds = false;
        viewport.CameraDirectionChanged += InvalidateVisual;
        animation.Tick += (_, _) => Animate();
        // a view shortcut (D-VIEW-001) wins over a face click still turning the camera
        viewport.ViewShortcutPicked += () => { animationFrames = 0; animation.Stop(); };
    }

    private Vector3 CamRight => viewport.Camera.Right;
    private Vector3 CamUp => viewport.Camera.Up;
    private Vector3 CamBack => viewport.Camera.Backward;
    private double Scale => CubeSize * .5;
    private Point Project(Vector3 p) => new(CubeSize * .5 + Vector3.Dot(p, CamRight) * Scale, CubeSize * .5 - Vector3.Dot(p, CamUp) * Scale);
    private bool Visible(int face) => Vector3.Dot(Faces[face].Normal, CamBack) > 1e-4f;
    private static (Vector3 A, Vector3 B) Axes(int face) => (Faces[face].Right, -Faces[face].Down);

    private static Vector3 FacePoint(int face, double a, double b)
    { var (ax, bx) = Axes(face); return Faces[face].Normal * .5f + ax * (float)a + bx * (float)b; }

    public override void Render(DrawingContext context)
    {
        for (var face = 0; face < Faces.Length; face++)
        {
            if (!Visible(face)) continue;
            for (var panel = 0; panel < 9; panel++)
            {
                var geometry = Quad(face, Cuts[panel % 3], Cuts[panel / 3], Cuts[panel % 3 + 1], Cuts[panel / 3 + 1]);
                context.DrawGeometry(FaceBrush, null, geometry);
                if (hover == (face, panel) && !dragging) context.DrawGeometry(HoverBrush, null, geometry);
            }
            context.DrawGeometry(null, EdgePen, Quad(face, -.5, -.5, .5, .5));
            DrawLabel(context, face);
        }
        DrawAxes(context);
    }

    private StreamGeometry Quad(int face, double a0, double b0, double a1, double b1)
    {
        var geometry = new StreamGeometry();
        using var g = geometry.Open();
        g.BeginFigure(Project(FacePoint(face, a0, b0)), true);
        g.LineTo(Project(FacePoint(face, a1, b0))); g.LineTo(Project(FacePoint(face, a1, b1))); g.LineTo(Project(FacePoint(face, a0, b1)));
        g.EndFigure(true);
        return geometry;
    }

    // the label lies in the face plane, one text pixel = 2 / size cube units
    private void DrawLabel(DrawingContext context, int face)
    {
        var (_, right, down, label) = Faces[face];
        var text = new FormattedText(Localize(label), CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Typeface.Default, 18, TextBrush);
        var center = Project(Faces[face].Normal * .5f);
        double m11 = Vector3.Dot(right, CamRight), m12 = -Vector3.Dot(right, CamUp), m21 = Vector3.Dot(down, CamRight), m22 = -Vector3.Dot(down, CamUp);
        double w = text.Width * .5, h = text.Height * .5;
        var transform = new Matrix(m11, m12, m21, m22, center.X - (w * m11 + h * m21), center.Y - (w * m12 + h * m22));
        using (context.PushTransform(transform)) context.DrawText(text, new Point(0, 0));
    }

    private void DrawAxes(DrawingContext context)
    {
        var origin = new Vector3(-.5f);
        string[] names = ["X", "Y", "Z"];
        for (var i = 0; i < 3; i++)
        {
            var axis = i == 0 ? Vector3.UnitX : i == 1 ? Vector3.UnitY : Vector3.UnitZ;
            var visible = false;
            for (var j = 1; j <= 2 && !visible; j++)
            {
                var other = (i + j) % 3 == 0 ? Vector3.UnitX : (i + j) % 3 == 1 ? Vector3.UnitY : Vector3.UnitZ;
                visible = Vector3.Dot(-other, CamBack) > 0;   // the face through this edge whose normal points away from the other axis
            }
            var color = AxisColors[i];
            if (!visible) color = Color.FromArgb((byte)(255 * .35), color.R, color.G, color.B);
            var brush = new SolidColorBrush(color);
            context.DrawLine(new Pen(brush, 3), Project(origin), Project(origin + axis));
            var text = new FormattedText(names[i], CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface.Default, 14, brush);
            var at = Project(origin + axis * 1.2f);
            context.DrawText(text, new Point(at.X - text.Width * .5, at.Y - text.Height * .5));
        }
    }

    internal (int Face, int Panel)? PanelAt(Point point)
    {
        for (var face = 0; face < Faces.Length; face++)
        {
            if (!Visible(face)) continue;
            var (ax, bx) = Axes(face);
            var c = Project(Faces[face].Normal * .5f);
            double sax = Vector3.Dot(ax, CamRight) * Scale, say = -Vector3.Dot(ax, CamUp) * Scale;
            double sbx = Vector3.Dot(bx, CamRight) * Scale, sby = -Vector3.Dot(bx, CamUp) * Scale;
            var det = sax * sby - sbx * say;
            if (Math.Abs(det) < 1e-6) continue;
            double px = point.X - c.X, py = point.Y - c.Y;
            var a = (px * sby - sbx * py) / det; var b = (sax * py - px * say) / det;
            if (Math.Abs(a) > .5 || Math.Abs(b) > .5) continue;
            return (face, Bin(a) + 3 * Bin(b));
        }
        return null;
    }
    private static int Bin(double v) => v < -.25 ? 0 : v > .25 ? 2 : 1;

    /// <summary>The camera looks from the clicked panel's cubelet (face, edge or corner).</summary>
    internal static Vector3 PanelDirection(int face, int panel)
    {
        var (ax, bx) = Axes(face);
        return Vector3.Normalize(Faces[face].Normal + ax * (panel % 3 - 1) + bx * (panel / 3 - 1));
    }

    public bool HitTest(Point point) => PanelAt(point) is not null || dragging;

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        var position = e.GetPosition(this);
        if (pressed is not null)
        {
            var dx = position.X - lastPointer.X; var dy = position.Y - lastPointer.Y;
            if (dx != 0 || dy != 0)
            {
                if (!dragging) viewport.BeginOrbit();
                dragging = true; animationFrames = 0; animation.Stop();
                viewport.OrbitCamera(-dx * viewport.OrbitRadiansPerDip, dy * viewport.OrbitRadiansPerDip);
                lastPointer = position;
            }
            e.Handled = true;
        }
        var over = PanelAt(position);
        if (over != hover) { hover = over; InvalidateVisual(); }
        base.OnPointerMoved(e);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        var point = e.GetCurrentPoint(this);
        if (point.Properties.IsLeftButtonPressed && PanelAt(point.Position) is { } panel)
        {
            pressed = panel; dragging = false; lastPointer = point.Position;
            e.Pointer.Capture(this); e.Handled = true;
        }
        base.OnPointerPressed(e);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (pressed is { } panel)
        {
            if (!dragging) StartAnimation(PanelDirection(panel.Face, panel.Panel));
            if (dragging) viewport.EndOrbit();
            pressed = null; dragging = false;
            e.Pointer.Capture(null); e.Handled = true;
            InvalidateVisual();
        }
        base.OnPointerReleased(e);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e) { if (dragging) viewport.EndOrbit(); pressed = null; dragging = false; base.OnPointerCaptureLost(e); }
    protected override void OnPointerExited(PointerEventArgs e) { if (hover is not null) { hover = null; InvalidateVisual(); } base.OnPointerExited(e); }

    internal void StartAnimation(Vector3 target) { animationTarget = target; animationPivot = viewport.RotationCentre(); animationFrames = 40; animation.Start(); }
    internal bool Animating => animationFrames > 0;

    internal void Animate()
    {
        if (animationFrames <= 0) { animation.Stop(); return; }
        animationFrames--;
        var next = animationFrames == 0 ? animationTarget : Vector3.Lerp(CamBack, animationTarget, .2f);
        if (next.LengthSquared() < 1e-8f) next = animationTarget;   // straight through the cube: jump
        viewport.TurnTo(next, animationPivot);
        InvalidateVisual();
        if (animationFrames == 0) animation.Stop();
    }
}
