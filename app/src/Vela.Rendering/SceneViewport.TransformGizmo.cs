using System.Numerics;
using Vector = Avalonia.Vector;
using Avalonia;
using Avalonia.Input;
using Avalonia.OpenGL;
using Vela.Contracts;
namespace Vela.Rendering;

public sealed partial class SceneViewport
{
    private TransformGizmoMode transformMode;
    private Vector3 transformPivot;
    private Matrix4x4 transformBasis=Matrix4x4.Identity, transformBasisInverse=Matrix4x4.Identity;
    private Vector3 transformHalfSize=Vector3.One, transformScaleAnchor;
    private long transformRevision;
    private float transformRadius = 30;
    private int transformHover = -1, transformHandle = -1;
    private Point transformStartPixel;
    private Vector3 transformStartWorld, transformNormal;
    private Matrix4x4 transformPreview = Matrix4x4.Identity;
    private bool transformDragging, transformPending, transformEdgeOn;
    private Vector transformScreenTangent;
    private int transformArray, transformBuffer, transformPreviewLocation = -1;
    private bool transformReleasing;
    private IPointer? transformPointer;
    public event Action<TransformGizmoDelta>? TransformGizmoFinished;
    public event Action<TransformGizmoFeedback?>? TransformGizmoFeedbackChanged;
    /// <summary>A handle drag starts (true) or ends, released or cancelled (false): the decal tool sends nothing while held.</summary>
    public event Action<bool>? TransformGizmoDraggingChanged;
    private TransformGizmoFeedback? transformFeedback;
    public bool TransformGizmoDragging => transformDragging;
    /// <summary>The handle held, else the one under the pointer; -1 for none.</summary>
    public int TransformGizmoActiveHandle => transformDragging ? transformHandle : transformHover;
    public TransformGizmoFeedback? TransformGizmoCurrentFeedback => transformFeedback;
    // The SurfaceText handle. Ring radius in world mm (drawing, picking and snapping); the cube drag is its own state (not
    // transformDragging), reported through SurfaceTextMove.
    private const int SurfaceCube = 10, SurfaceArrow = 11;
    private float surfaceRingRadius = 30;
    private bool surfaceCubeDragging;
    private IPointer? surfaceCubePointer;
    /// <summary>The move cube of the SurfaceText handle: Down on press, Move while held, Up on release, Cancel (Esc, another button,
    /// capture lost); the hit is the decal-filtered surface pick under the pointer.</summary>
    public event Action<PaintPointerEvent>? SurfaceTextMove;
    public bool SurfaceTextMoving => surfaceCubeDragging;
    /// <summary>The handle part under the pointer or held (tests): "cube", "arrow", "ring" or null.</summary>
    public string? SurfaceTextPart => transformMode != TransformGizmoMode.SurfaceText ? null
        : (surfaceCubeDragging ? SurfaceCube : transformDragging ? (surfaceArrowHeld ? SurfaceArrow : 2) : transformHover) switch { SurfaceCube => "cube", SurfaceArrow => "arrow", 2 => "ring", _ => null };
    private bool surfaceArrowHeld;
    private float RingRadius => transformMode == TransformGizmoMode.SurfaceText ? surfaceRingRadius : transformRadius;
    // False for the text and shapes tool: the drag preview would turn the host; its outline shows the change.
    private bool transformPreviewSelection=true;
    /// <param name="previewSelection">False: the drag preview is not applied to the selected meshes.</param>
    /// <param name="ringRadius">SurfaceText only: the ring radius in world mm.</param>
    /// <param name="cutRings">Rotate only: the cut tool's rings (all three shown unless one is held).</param>
    public void SetTransformGizmo(TransformGizmoMode mode, Vector3 pivot, long revision, Matrix4x4? referenceBasis=null, Vector3? size=null, bool previewSelection=true, float ringRadius=0, bool cutRings=false)
    {
        var basis=referenceBasis??Matrix4x4.Identity;
        var x=new Vector3(basis.M11,basis.M12,basis.M13);var y=new Vector3(basis.M21,basis.M22,basis.M23);var z=new Vector3(basis.M31,basis.M32,basis.M33);
        // Picking, plane normals and axis-angle rotations require unit orthogonal axes. Reflections are valid;
        // scaling, shear, translation and non-finite input must fail before replacing an existing candidate.
        if(!(Math.Abs(x.LengthSquared()-1)<=.0001f && Math.Abs(y.LengthSquared()-1)<=.0001f && Math.Abs(z.LengthSquared()-1)<=.0001f
            && Math.Abs(Vector3.Dot(x,y))<=.0001f && Math.Abs(Vector3.Dot(x,z))<=.0001f && Math.Abs(Vector3.Dot(y,z))<=.0001f)
            || basis.M14!=0 || basis.M24!=0 || basis.M34!=0 || basis.M41!=0 || basis.M42!=0 || basis.M43!=0 || basis.M44!=1
            || !Matrix4x4.Invert(basis,out var inverse))throw new ArgumentException("Invalid editing reference axes.",nameof(referenceBasis));
        var span=size??(mode!=TransformGizmoMode.None && SelectionBounds is {} box ? box.Maximum-box.Minimum:Vector3.One);
        if(!Enum.IsDefined(mode) || !float.IsFinite(pivot.X) || !float.IsFinite(pivot.Y) || !float.IsFinite(pivot.Z)
            || !float.IsFinite(span.X) || !float.IsFinite(span.Y) || !float.IsFinite(span.Z) || span.X<0 || span.Y<0 || span.Z<0)
            throw new ArgumentException("Invalid transform pivot or size.");
        var half=span*.5f;
        half=Vector3.Max(half,new Vector3(.0001f));
        if (mode == TransformGizmoMode.SurfaceText && float.IsFinite(ringRadius) && ringRadius > 0) surfaceRingRadius = ringRadius;
        // A cube drag moves the decal, so the pivot and basis follow it: that is not a reason to cancel the drag.
        var following = surfaceCubeDragging && mode == TransformGizmoMode.SurfaceText && transformMode == TransformGizmoMode.SurfaceText && revision == transformRevision;
        if (!following && (mode != transformMode || revision != transformRevision || pivot != transformPivot || basis!=transformBasis || half!=transformHalfSize || TransformTower || cutRings != transformCutRings)) CancelTransformGizmo();
        TransformTower = false;   // SetTowerTransformGizmo sets it after this
        if (mode != transformMode) { scaleSingleSided = false; scaleCtrlLatched = false; }
        transformMode = mode; transformPivot = pivot; transformRevision = revision;
        transformBasis=basis;transformBasisInverse=inverse;transformHalfSize=half;transformPreviewSelection=previewSelection;transformCutRings=cutRings;
        RequestNextFrameRendering();
    }
    public void CancelTransformGizmo()
    {
        if (transformReleasing) return;
        var wasDragging = transformDragging;
        if (surfaceCubeDragging)
        {
            surfaceCubeDragging = false;
            var cube = surfaceCubePointer; surfaceCubePointer = null;
            cube?.Capture(null);
            SurfaceTextMove?.Invoke(new(PaintPointerKind.Cancel, null, false, default));
        }
        surfaceArrowHeld = false;
        CancelBambu();
        transformDragging = transformPending = false; transformHandle = transformHover = -1;
        transformPreview = Matrix4x4.Identity;
        ReportTransformFeedback(null);
        var pointer = transformPointer; transformPointer = null;
        pointer?.Capture(null); RequestNextFrameRendering();
        if (wasDragging) TransformGizmoDraggingChanged?.Invoke(false);
    }
    private static Vector3 CoordinateAxis(int axis) => axis switch { 0 => Vector3.UnitX, 1 => Vector3.UnitY, _ => Vector3.UnitZ };
    private Vector3 TransformAxis(int axis) => Vector3.TransformNormal(CoordinateAxis(axis),transformBasis);
    private void ReportTransformFeedback(TransformGizmoFeedback? feedback)
    {
        if (transformFeedback == feedback) return;
        transformFeedback = feedback;
        TransformGizmoFeedbackChanged?.Invoke(feedback);
    }
    private static float SnapTransform(float value, float step) => MathF.Round(value / step, MidpointRounding.AwayFromZero) * step;
    private Vector3 ScaleHandleLocal(int handle) => handle switch {
        0=>new(-transformHalfSize.X,0,-transformHalfSize.Z),1=>new(transformHalfSize.X,0,-transformHalfSize.Z),
        2=>new(0,-transformHalfSize.Y,-transformHalfSize.Z),3=>new(0,transformHalfSize.Y,-transformHalfSize.Z),
        4=>new(0,0,-transformHalfSize.Z),5=>new(0,0,transformHalfSize.Z),
        6=>new(-transformHalfSize.X,-transformHalfSize.Y,-transformHalfSize.Z),
        7=>new(transformHalfSize.X,-transformHalfSize.Y,-transformHalfSize.Z),
        8=>new(transformHalfSize.X,transformHalfSize.Y,-transformHalfSize.Z),
        _=>new(-transformHalfSize.X,transformHalfSize.Y,-transformHalfSize.Z)};
    private Vector3 HandlePosition(int handle) => transformMode==TransformGizmoMode.Scale
        ? transformPivot+Vector3.TransformNormal(ScaleHandleLocal(handle),transformBasis)
        : transformPivot + (handle < 3 ? TransformAxis(handle) : Vector3.TransformNormal(handle switch {
            3=>new Vector3(1,1,0)*.52f,4=>new Vector3(0,1,1)*.52f,_=>new Vector3(1,0,1)*.52f},transformBasis))*transformRadius;
    private void UpdateTransformRadius()
    {
        // Unproject a fixed DIP span at the pivot depth; valid in perspective and orthographic projection.
        if (transformDragging) return;
        if (ProjectToViewport(transformPivot) is not { } p || PickRayAt(p) is not { } a || PickRayAt(p + new Vector(76,0)) is not { } b) return;
        var normal = a.Direction;
        var denom = Vector3.Dot(b.Direction,normal);
        if (Math.Abs(denom)<1e-7f) return;
        var q = b.Origin+b.Direction*(Vector3.Dot(transformPivot-b.Origin,normal)/denom);
        transformRadius = Math.Clamp(Vector3.Distance(q,transformPivot),.01f,100000f);
        transformWorldPerDip = transformRadius / 76;
    }
    /// <summary>The cube's edge in world mm: 16 DIP at the pivot depth (Bambu get_grabber_size, constant on screen).</summary>
    private float SurfaceCubeSize => transformRadius * 16f / 76f;
    private Vector3 SurfaceArrowPosition => transformPivot + TransformAxis(1) * (RingRadius * 1.15f);
    private int HitSurfaceText(Point p)
    {
        // priority cube > arrow > ring; the cube and arrow by their projected box, the ring within 9 DIP
        if (ProjectToViewport(transformPivot) is { } c && Math.Max(Math.Abs(p.X - c.X), Math.Abs(p.Y - c.Y)) <= 10) return SurfaceCube;
        var arrowAt = SurfaceArrowPosition;
        var along = Vector3.Normalize(Vector3.Cross(TransformAxis(2), arrowAt - transformPivot)) * (SurfaceCubeSize * .75f * 4.5f);
        if (ProjectToViewport(arrowAt - along) is { } a0 && ProjectToViewport(arrowAt + along) is { } a1 && SegmentDistance(p, a0, a1) <= 12) return SurfaceArrow;
        var best = 9.0; var hit = -1;
        for (var j = 0; j < 72; j++)
            if (ProjectToViewport(RingPoint(2, j * MathF.Tau / 72)) is { } x && ProjectToViewport(RingPoint(2, (j + 1) * MathF.Tau / 72)) is { } y)
            { var d = SegmentDistance(p, x, y); if (d < best) { best = d; hit = 2; } }
        return hit;
    }
    private int HitTransform(Point p)
    {
        UpdateTransformRadius(); var best=9.0; var hit=-1;
        if (transformMode == TransformGizmoMode.SurfaceText) return HitSurfaceText(p);
        if (Bambu) { var bambu = HitBambu(p); if (bambu != -2) return bambu; }
        if (transformMode == TransformGizmoMode.Rotate)
        {
            for(var axis=0;axis<3;axis++) for(var j=0;j<96;j++)
            {
                var a=RingPoint(axis,j* MathF.Tau/96); var b=RingPoint(axis,(j+1)*MathF.Tau/96);
                if(ProjectToViewport(a) is {} x && ProjectToViewport(b) is {} y) {var d=SegmentDistance(p,x,y);if(d<best){best=d;hit=axis;}}
            }
        }
        else for(var i=0;i<(transformMode==TransformGizmoMode.Scale?10:6);i++)
        {
            if(transformMode==TransformGizmoMode.Scale && i==4)continue; // bottom Z is disabled (as Bambu)
            if(ProjectToViewport(HandlePosition(i)) is not {} q) continue;
            var d=((Vector)(p-q)).Length;
            if(transformMode!=TransformGizmoMode.Scale && i<3 && ProjectToViewport(transformPivot) is {} c) d=Math.Min(d,SegmentDistance(p,c,q));
            if(d<best){best=d;hit=i;}
        }
        return hit;
    }
    private static double SegmentDistance(Point p,Point a,Point b)
    {var v=b-a;var len=v.X*v.X+v.Y*v.Y;if(len<1e-9)return((Vector)(p-a)).Length;var w=p-a;var t=Math.Clamp((w.X*v.X+w.Y*v.Y)/len,0,1);return((Vector)(p-(a+v*t))).Length;}
    /// <summary>Tests and slicer-cli: where ring <paramref name="axis"/>'s handle is taken on screen (the Bambu grabber, or the plain ring at
    /// <paramref name="angle"/>), in viewport DIPs; null before a frame.</summary>
    public Point? RotateHandleOnScreen(int axis,float angle=0)
    {
        if (transformMode != TransformGizmoMode.Rotate) return null;
        UpdateTransformRadius();
        return ProjectToViewport(Bambu ? RotateGrabber(axis) : RingPoint(axis,angle));
    }
    public int TransformHitAt(Point p) => transformMode == TransformGizmoMode.None ? -1 : HitTransform(p);
    /// <summary>The handle shown (None: no handle).</summary>
    public TransformGizmoMode TransformGizmoModeShown => transformMode;
    public Point? TransformPivotOnScreen => ProjectToViewport(transformPivot);
    private Vector3 RingPoint(int axis,float angle)
    {var a=TransformAxis((axis+1)%3);var b=TransformAxis((axis+2)%3);return transformPivot+RingRadius*(MathF.Cos(angle)*a+MathF.Sin(angle)*b);}
    internal Vector3 RotationGuidePoint(int axis,int tick,float radius)
    {
        // Drag angles are relative to the press, so their guides must share that same zero direction.
        var direction=transformStartWorld-transformPivot;
        var zero=transformDragging?MathF.Atan2(Vector3.Dot(direction,TransformAxis((axis+2)%3)),
            Vector3.Dot(direction,TransformAxis((axis+1)%3))):0;
        return transformPivot+(RingPoint(axis,zero+tick*MathF.Tau/72)-transformPivot)*radius;
    }
    private Vector3? TransformPlanePoint(Point p)
    {
        if(PickRayAt(p) is not {} ray)return null;
        var d=Vector3.Dot(ray.Direction,transformNormal);if(Math.Abs(d)<1e-7)return null;
        var origin=transformMode==TransformGizmoMode.Scale && transformHandle>=0?HandlePosition(transformHandle):transformPivot;
        return ray.Origin+ray.Direction*(Vector3.Dot(origin-ray.Origin,transformNormal)/d);
    }
    public bool TransformGizmoPressed(PointerPressedEventArgs e)
    {
        var point=e.GetCurrentPoint(this);
        // Ctrl + left press on a handle still drags it (as Bambu); the legacy handles refused it.
        if(transformMode==TransformGizmoMode.None || !point.Properties.IsLeftButtonPressed || point.Properties.IsRightButtonPressed || point.Properties.IsMiddleButtonPressed || e.KeyModifiers.HasFlag(KeyModifiers.Control) && !Bambu)return false;
        // Do not let a second left press change selection while its committed preview is awaiting readback.
        if (transformPending) { e.Handled = true; return true; }
        var hit=HitTransform(point.Position);if(hit<0)return false;
        if(transformMode==TransformGizmoMode.SurfaceText && hit==SurfaceCube)
        {
            surfaceCubeDragging=true;surfaceCubePointer=e.Pointer;e.Pointer.Capture(this);e.Handled=true;RequestNextFrameRendering();
            SurfaceTextMove?.Invoke(new(PaintPointerKind.Down,SurfacePick(point.Position),e.KeyModifiers.HasFlag(KeyModifiers.Shift),point.Position));
            return true;
        }
        if(transformMode==TransformGizmoMode.SurfaceText){surfaceArrowHeld=hit==SurfaceArrow;hit=2;}
        if(Bambu && PressBambu(e,point.Position,hit))return true;
        if(PickRayAt(point.Position) is not {} ray)return false;
        transformHandle=hit;transformStartPixel=point.Position;
        if(transformMode==TransformGizmoMode.Scale)
        {
            // Axis handles optionally fix their opposite face; corner handles scale uniformly around the bottom centre.
            transformScaleAnchor=transformPivot+Vector3.TransformNormal(
                TransformScaleOpposite && hit<6 ? ScaleHandleLocal(hit^1):new(0,0,-transformHalfSize.Z),transformBasis);
            // Both pivots kept; each update takes the opposite handle while single sided scaling is on (it may be toggled during the
            // drag), else the bottom centre.
            scaleAnchorOpposite=transformPivot+Vector3.TransformNormal(ScaleHandleLocal(hit<6?ScaleConstraint[hit]:hit),transformBasis);
            scaleAnchorBottom=transformPivot+Vector3.TransformNormal(new(0,0,-transformHalfSize.Z),transformBasis);
            if(Bambu)transformScaleAnchor=scaleSingleSided && hit<6 ? scaleAnchorOpposite : scaleAnchorBottom;
            var direction=hit<6?TransformAxis(hit/2):Vector3.Normalize(HandlePosition(hit)-transformScaleAnchor);
            // The drag plane must contain the scaling direction, including diagonal corner handles.
            // A camera-facing plane would foreshorten the ratio and make the candidate miss the pointer.
            transformNormal=Vector3.Cross(direction,Vector3.Cross(ray.Direction,direction));
            if(transformNormal.LengthSquared()<1e-8)return false;transformNormal=Vector3.Normalize(transformNormal);
        }
        else if(transformMode is TransformGizmoMode.Rotate or TransformGizmoMode.SurfaceText)transformNormal=TransformAxis(hit);
        else if(hit>=3 && hit<6)transformNormal=TransformAxis(hit switch{3=>2,4=>0,_=>1});
        else if(hit<3){var axis=TransformAxis(hit);transformNormal=Vector3.Cross(axis,Vector3.Cross(ray.Direction,axis));if(transformNormal.LengthSquared()<1e-8)return false;transformNormal=Vector3.Normalize(transformNormal);}
        else transformNormal=ray.Direction;
        transformEdgeOn=false;
        var startPoint=TransformPlanePoint(point.Position);
        if(transformMode is TransformGizmoMode.Rotate or TransformGizmoMode.SurfaceText && Math.Abs(Vector3.Dot(ray.Direction,transformNormal))<.04f)
        {
            var best=double.MaxValue; var nearest=0;
            for(var j=0;j<96;j++)if(ProjectToViewport(RingPoint(hit,j*MathF.Tau/96)) is {} q && ((Vector)(q-point.Position)).Length<best){best=((Vector)(q-point.Position)).Length;nearest=j;}
            if(ProjectToViewport(RingPoint(hit,(nearest-1)*MathF.Tau/96)) is not {} before || ProjectToViewport(RingPoint(hit,(nearest+1)*MathF.Tau/96)) is not {} after)return false;
            var tangent=(Vector)(after-before);if(tangent.Length<1e-5)return false;
            transformScreenTangent=tangent/tangent.Length;transformEdgeOn=true;startPoint=RingPoint(hit,nearest*MathF.Tau/96);
        }
        if(startPoint is not {} start)return false;
        transformStartWorld=start;transformDragging=true;transformPointer=e.Pointer;e.Pointer.Capture(this);e.Handled=true;RequestNextFrameRendering();TransformGizmoDraggingChanged?.Invoke(true);return true;
    }
    public bool TransformGizmoMoved(PointerEventArgs e)
    {
        var buttons=e.GetCurrentPoint(this).Properties;
        if(surfaceCubeDragging)
        {
            if(buttons.IsRightButtonPressed || buttons.IsMiddleButtonPressed || e.KeyModifiers.HasFlag(KeyModifiers.Control)){CancelTransformGizmo();return false;}
            var at=e.GetPosition(this);
            SurfaceTextMove?.Invoke(new(PaintPointerKind.Move,SurfacePick(at),e.KeyModifiers.HasFlag(KeyModifiers.Shift),at));
            e.Handled=true;RequestNextFrameRendering();return true;
        }
        if(transformDragging && (buttons.IsRightButtonPressed || buttons.IsMiddleButtonPressed || e.KeyModifiers.HasFlag(KeyModifiers.Control) && !Bambu)) {CancelTransformGizmo();return false;}
        if(!transformDragging){if(transformMode!=TransformGizmoMode.None){var hit=HitTransform(e.GetPosition(this));if(hit!=transformHover){transformHover=hit;if(Bambu)ResetSingleSidedOffHandles();RequestNextFrameRendering();}}return false;}
        if(Bambu && transformMode!=TransformGizmoMode.Scale){MoveBambu(e);e.Handled=true;return true;}
        var planePoint=transformEdgeOn ? transformStartWorld : TransformPlanePoint(e.GetPosition(this));
        if(planePoint is not {} current)return true;
        Matrix4x4 delta;
        if(transformMode is TransformGizmoMode.Rotate or TransformGizmoMode.SurfaceText)
        {
            var a=transformStartWorld-transformPivot;var b=current-transformPivot;if(a.LengthSquared()<1e-10 || b.LengthSquared()<1e-10)return true;
            a=Vector3.Normalize(a);b=Vector3.Normalize(b);var angle=MathF.Atan2(Vector3.Dot(transformNormal,Vector3.Cross(a,b)),Vector3.Dot(a,b));
            if(transformEdgeOn){var screenDelta=e.GetPosition(this)-transformStartPixel;angle=(float)((screenDelta.X*transformScreenTangent.X+screenDelta.Y*transformScreenTangent.Y)/76); }
            angle*=MathF.Sign(transformBasis.GetDeterminant());
            // As Bambu GLGizmoRotate: coarse 1/3..2/3 R (45 degrees), fine 1..1.1 R (5 degrees). Keeps our Shift 15-degree gesture and the
            // edge-on camera fallback; angles remain relative to the press.
            var radius = Vector3.Distance(current,transformPivot) / RingRadius;
            if(e.KeyModifiers.HasFlag(KeyModifiers.Shift)) angle=SnapTransform(angle,MathF.PI/12);
            else if(!transformEdgeOn && radius >= 1f/3 && radius <= 2f/3) angle=SnapTransform(angle,MathF.PI/4);
            else if(!transformEdgeOn && radius >= 1 && radius <= 1.1f) angle=SnapTransform(angle,MathF.PI/36);
            // Conjugating through a reflected frame reverses the world rotation handedness.
            delta=Matrix4x4.CreateFromAxisAngle(transformNormal,angle*MathF.Sign(transformBasis.GetDeterminant()));
            var values=CoordinateAxis(transformHandle)*(angle*180/MathF.PI);
            ReportTransformFeedback(new(TransformGizmoMode.Rotate,transformHandle,values.X,values.Y,values.Z));
        }
        else if(transformMode==TransformGizmoMode.Move)
        {
            var v=Vector3.TransformNormal(current-transformStartWorld,transformBasisInverse);
            if(transformHandle<3){var axis=CoordinateAxis(transformHandle);v=axis*Vector3.Dot(v,axis);}
            if(e.KeyModifiers.HasFlag(KeyModifiers.Shift))v=new(SnapTransform(v.X,1),SnapTransform(v.Y,1),SnapTransform(v.Z,1));
            ReportTransformFeedback(new(transformMode,transformHandle,v.X,v.Y,v.Z));
            transformPreview=Matrix4x4.CreateTranslation(Vector3.TransformNormal(v,transformBasis));e.Handled=true;RequestNextFrameRendering();return true;
        }
        else
        {
            if(Bambu)transformScaleAnchor=scaleSingleSided && transformHandle<6 ? scaleAnchorOpposite : scaleAnchorBottom;
            var direction=HandlePosition(transformHandle)-transformScaleAnchor;
            var factor=1+Vector3.Dot(current-transformStartWorld,direction)/direction.LengthSquared();
            if(e.KeyModifiers.HasFlag(KeyModifiers.Shift))factor=SnapTransform(factor,.05f);
            var span=SelectionBounds is {} box ? (box.Maximum-box.Minimum):Vector3.One;
            var max=Math.Max(span.X,Math.Max(span.Y,span.Z));
            factor=Math.Clamp(factor,.001f,max>0?Math.Max(.001f,9999.99f/max):10000f);
            var scale=Vector3.One;
            if(transformHandle>=6 || TransformUniformScale && !Bambu)scale=new(factor);
            else if(transformHandle/2==0)scale.X=factor;else if(transformHandle/2==1)scale.Y=factor;else scale.Z=factor;
            delta=transformBasisInverse*Matrix4x4.CreateScale(scale)*transformBasis;
            ReportTransformFeedback(new(transformMode,transformHandle,scale.X*100,scale.Y*100,scale.Z*100));
            transformPreview=Matrix4x4.CreateTranslation(-transformScaleAnchor)*delta*Matrix4x4.CreateTranslation(transformScaleAnchor);
            if(Bambu)UpdateInstanceScales(scale,e.KeyModifiers.HasFlag(KeyModifiers.Alt));
            e.Handled=true;RequestNextFrameRendering();return true;
        }
        transformPreview=Matrix4x4.CreateTranslation(-transformPivot)*delta*Matrix4x4.CreateTranslation(transformPivot);
        e.Handled=true;RequestNextFrameRendering();return true;
    }
    public bool TransformUniformScale {get;set;}=true;
    public bool TransformScaleOpposite {get;set;}
    public bool TransformGizmoReleased(PointerReleasedEventArgs e)
    {
        if(surfaceCubeDragging && e.InitialPressMouseButton==MouseButton.Left)
        {
            surfaceCubeDragging=false;var cube=surfaceCubePointer;surfaceCubePointer=null;
            transformReleasing=true;try { cube?.Capture(null); } finally { transformReleasing=false; }
            var at=e.GetPosition(this);e.Handled=true;RequestNextFrameRendering();
            SurfaceTextMove?.Invoke(new(PaintPointerKind.Up,SurfacePick(at),e.KeyModifiers.HasFlag(KeyModifiers.Shift),at));
            return true;
        }
        if(!transformDragging || e.InitialPressMouseButton!=MouseButton.Left)return false;
        if(transformTowerDragging)
        {
            transformDragging=false;var held=transformPointer;transformPointer=null;transformReleasing=true;try { held?.Capture(null); } finally { transformReleasing=false; }
            e.Handled=true;TransformGizmoDraggingChanged?.Invoke(false);ReleaseTowerHandle();CancelTransformGizmo();return true;
        }
        transformDragging=false;surfaceArrowHeld=false;var m=transformPreview;transformPending=m!=Matrix4x4.Identity;
        var pointer=transformPointer;transformPointer=null;transformReleasing=true;try { pointer?.Capture(null); } finally { transformReleasing=false; } e.Handled=true;
        TransformGizmoDraggingChanged?.Invoke(false);
        // the SurfaceText ring releases a rotation
        if(transformPending)TransformGizmoFinished?.Invoke(new(transformMode==TransformGizmoMode.SurfaceText?TransformGizmoMode.Rotate:transformMode,[m.M11,m.M21,m.M31,m.M41,m.M12,m.M22,m.M32,m.M42,m.M13,m.M23,m.M33,m.M43,m.M14,m.M24,m.M34,m.M44],transformRevision,InstanceDeltas()));
        else CancelTransformGizmo();return true;
    }
    private Matrix4x4 TransformSelectionBoxMatrix(Matrix4x4 matrix) => transformPreviewSelection ? transformPreview * matrix : matrix;
    public Matrix4x4 TransformGizmoPreview => transformPreview;
    private unsafe void UniformTransformPreview(GlInterface gl,bool selected)
    {
        if(transformPreviewLocation<0)transformPreviewLocation=gl.GetUniformLocationString(program,"transformPreview");var location=transformPreviewLocation;if(location<0)return;
        var matrix=selected&&transformPreviewSelection?transformPreview:Matrix4x4.Identity;gl.UniformMatrix4fv(location,1,false,&matrix);
    }
    public unsafe void RenderTransformGizmo(GlInterface gl,Matrix4x4 matrix) => RenderTransformGizmo(gl,matrix,null);
    private unsafe void RenderTransformGizmo(GlInterface gl,Matrix4x4 matrix,Matrix4x4? view)
    {
        if(transformMode==TransformGizmoMode.None || SelectionBounds is null && !TransformTower || showToolpaths || flatProgram==0)return;
        if(transformMode==TransformGizmoMode.SurfaceText){RenderSurfaceText(gl,matrix,view);return;}
        if(Bambu){RenderBambu(gl,matrix,view);return;}
        UpdateTransformRadius();var lines=new List<float>();
        void Line(Vector3 a,Vector3 b,int handle){var axis=transformMode==TransformGizmoMode.Scale?(handle<6?handle/2:3):handle;var color=handle==transformHandle||handle==transformHover?new Vector3(1,.85f,.1f):axis switch{0=>new(1,.15f,.15f),1=>new(.15f,.8f,.25f),2=>new(.2f,.45f,1),_=>new(.9f,.9f,.9f)};foreach(var p in new[]{a,b})lines.AddRange([p.X,p.Y,p.Z,color.X,color.Y,color.Z]);}
        if(transformMode==TransformGizmoMode.Rotate)
        {
            for(var ring=0;ring<3;ring++)for(var j=0;j<96;j++)Line(RingPoint(ring,j*MathF.Tau/96),RingPoint(ring,(j+1)*MathF.Tau/96),ring);
            var axis=transformHandle>=0?transformHandle:transformHover;
            if(axis>=0)
            {
                // Show the exact snap regions used by picking/dragging, only for the current ring.
                for(var tick=0;tick<72;tick++)
                {
                    Line(RotationGuidePoint(axis,tick,1),RotationGuidePoint(axis,tick,tick%2==0?1.1f:1.05f),axis);
                    if(tick%9==0)Line(RotationGuidePoint(axis,tick,1f/3),RotationGuidePoint(axis,tick,2f/3),axis);
                }
                if(transformDragging)
                {
                    var start=transformPivot+Vector3.Normalize(transformStartWorld-transformPivot)*transformRadius;
                    Line(transformPivot,start,axis);
                    Line(transformPivot,Vector3.Transform(start,transformPreview),axis);
                }
            }
        }
        else for(var i=0;i<(transformMode==TransformGizmoMode.Scale?10:6);i++)
        {
            if(transformMode==TransformGizmoMode.Scale && i==4)continue;
            var p=HandlePosition(i);if(transformMode==TransformGizmoMode.Scale)p=Vector3.Transform(p,transformPreview);
            if(transformMode!=TransformGizmoMode.Scale && i<3)Line(transformPivot,p,i);var size=transformRadius*.055f;
            if(transformMode!=TransformGizmoMode.Scale && i>=3 && i<6)
            {
                var u=TransformAxis(i==4?1:0)*size*2;var v=TransformAxis(i==3?1:2)*size*2;
                Line(p-u-v,p+u-v,i);Line(p+u-v,p+u+v,i);Line(p+u+v,p-u+v,i);Line(p-u+v,p-u-v,i);
            }
            else for(var corner=0;corner<8;corner++)
            {
                var a=p+Vector3.TransformNormal(new Vector3((corner&1)==0?-size:size,(corner&2)==0?-size:size,(corner&4)==0?-size:size),transformBasis);
                for(var axis=0;axis<3;axis++)if((corner&(1<<axis))==0)Line(a,a+TransformAxis(axis)*size*2,i);
            }
        }
        if(transformMode==TransformGizmoMode.Scale)
        {
            for(var i=6;i<10;i++)Line(Vector3.Transform(HandlePosition(i),transformPreview),Vector3.Transform(HandlePosition(i==9?6:i+1),transformPreview),i);
            Line(Vector3.Transform(HandlePosition(4),transformPreview),Vector3.Transform(HandlePosition(5),transformPreview),5);
            if(transformDragging && TransformScaleOpposite && transformHandle<6)
                for(var axis=0;axis<3;axis++)Line(transformScaleAnchor-TransformAxis(axis)*transformRadius*.08f,transformScaleAnchor+TransformAxis(axis)*transformRadius*.08f,transformHandle);
        }
        var data=lines.ToArray();if(transformArray==0){transformArray=gl.GenVertexArray();transformBuffer=gl.GenBuffer();}
        gl.BindVertexArray(transformArray);gl.BindBuffer(0x8892,transformBuffer);fixed(float* p=data)gl.BufferData(0x8892,data.Length*sizeof(float),(nint)p,0x88E8);
        gl.VertexAttribPointer(0,3,0x1406,0,24,0);gl.VertexAttribPointer(1,3,0x1406,0,24,12);gl.EnableVertexAttribArray(0);gl.EnableVertexAttribArray(1);
        gl.UseProgram(flatProgram);gl.UniformMatrix4fv(flatMatrixLocation,1,false,&matrix);gl.Disable(0x0B71);gl.DrawArrays(0x0001,0,data.Length/6);gl.Enable(0x0B71);
    }
    public void ReleaseTransformGizmo(GlInterface? gl)
    {if(gl is not null){if(transformArray!=0)gl.DeleteVertexArray(transformArray);if(transformBuffer!=0)gl.DeleteBuffer(transformBuffer);}transformArray=transformBuffer=0;transformPreviewLocation=-1;ReleaseBambu(gl);}
}
