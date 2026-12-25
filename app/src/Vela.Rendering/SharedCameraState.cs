using System.Numerics;
namespace Vela.Rendering;
public readonly record struct CameraBounds(Vector3 Minimum,Vector3 Maximum)
{
    public Vector3 Center => new((float)(((double)Minimum.X+Maximum.X)*.5),
        (float)(((double)Minimum.Y+Maximum.Y)*.5),(float)(((double)Minimum.Z+Maximum.Z)*.5));
    public bool IsValid => IsFinite(Minimum) && IsFinite(Maximum)
        && Minimum.X<=Maximum.X && Minimum.Y<=Maximum.Y && Minimum.Z<=Maximum.Z;
    internal static bool IsFinite(Vector3 value) => float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
    public CameraBounds Merge(CameraBounds other) => new(Vector3.Min(Minimum,other.Minimum),Vector3.Max(Maximum,other.Maximum));
    public IEnumerable<Vector3> Corners()
    {
        for(var bits=0;bits<8;bits++) yield return new((bits&1)==0 ? Minimum.X:Maximum.X,
            (bits&2)==0 ? Minimum.Y:Maximum.Y,(bits&4)==0 ? Minimum.Z:Maximum.Z);
    }
    internal void CopyCorners(Span<Vector3> destination)
    {
        if(destination.Length<8) throw new ArgumentException("Eight corner slots are required.",nameof(destination));
        for(var bits=0;bits<8;bits++) destination[bits]=new((bits&1)==0 ? Minimum.X:Maximum.X,
            (bits&2)==0 ? Minimum.Y:Maximum.Y,(bits&4)==0 ? Minimum.Z:Maximum.Z);
    }
}
public readonly record struct CameraFrame(Matrix4x4 View,Matrix4x4 Projection,double Near,double Far);

/// <summary>Camera fit / zoom / frustum rules of the original; rendering storage uses the GL matrix transpose.</summary>
public sealed class SharedCameraState
{
    private Vector3 backward=Vector3.Normalize(new(0,-1,1));
    public Vector3 Target { get; private set; }
    public double Distance { get; private set; }=1000;
    public double Zoom { get; private set; }=1;
    public bool Perspective { get; set; }=true;
    public SharedCameraState() => SelectPlateView();
    public void SelectPlateView()
    {
        // Original topfront uses the literal0.707 then look_at recomputes norm.
        Distance*=Math.Sqrt(2*.707*.707);
        backward=Vector3.Normalize(new Vector3(0,-1,1));
    }
    /// <summary>The view as it is now (the assembly view has a camera of its own; ours keeps the prepare view's and gives it back on
    /// leaving).</summary>
    public (Vector3 Target,double Distance,double Zoom,Vector3 Backward) Save() => (Target,Distance,Zoom,backward);
    public void Restore((Vector3 Target,double Distance,double Zoom,Vector3 Backward) saved)
    { Target=saved.Target; Distance=saved.Distance; Zoom=saved.Zoom; backward=saved.Backward; }
    public Vector3 Right => Vector3.Normalize(Vector3.Cross(Vector3.UnitZ,backward));
    public Vector3 Up => Vector3.Normalize(Vector3.Cross(backward,Right));
    private Matrix4x4 View => Matrix4x4.CreateLookAt(Target+backward*(float)Distance,Target,Up);
    public void Fit(CameraBounds bounds,int width,int height,double margin)
    {
        ValidateBounds(bounds);
        if(!double.IsFinite(margin) || margin<=0) throw new ArgumentOutOfRangeException(nameof(margin));
        var fit=FitZoom(bounds,width,height,margin);
        if(fit>0)
        {
            var target=bounds.Center;
            if(!double.IsFinite(fit) || !IsFinite(Matrix4x4.CreateLookAt(target+backward*(float)Distance,target,Up)))
                throw new ArgumentOutOfRangeException(nameof(bounds),"Camera fit is not representable.");
            Zoom=fit; Target=target;
        }
    }
    private double FitZoom(CameraBounds bounds,int width,int height,double margin)
    {
        var right=Right; var up=Up; var forward=-backward;
        double minX=double.MaxValue,minY=double.MaxValue,maxX=double.MinValue,maxY=double.MinValue;
        Span<Vector3> corners=stackalloc Vector3[8]; bounds.CopyCorners(corners);
        foreach(var corner in corners)
        {
            var pos=corner-bounds.Center;
            var projected=pos-Vector3.Dot(pos,forward)*forward;
            var x=Vector3.Dot(projected,right); var y=Vector3.Dot(projected,up);
            minX=Math.Min(minX,x); maxX=Math.Max(maxX,x); minY=Math.Min(minY,y); maxY=Math.Max(maxY,y);
        }
        var dx=(maxX-minX)*margin; var dy=(maxY-minY)*margin;
        return dx<=0 || dy<=0 ? -1 : Math.Min(Math.Max(10,width)/dx,Math.Max(10,height)/dy);
    }
    /// <param name="anchor">Null: zoom about the view centre. Else the cursor's offset from the viewport centre (physical pixels, y down):
    /// the target-plane point under it keeps its screen place.</param>
    public void Wheel(double delta,CameraBounds scene,int width,int height,(double X,double Y)? anchor=null)
    {
        if(!double.IsFinite(delta)) throw new ArgumentOutOfRangeException(nameof(delta));
        ValidateBounds(scene);
        var before=Zoom;
        var requested=Zoom/(1-Math.Clamp(delta,-4,4)*.1);
        var minimum=FitZoom(scene,width,height,1.025)*.2;
        Zoom=Math.Min(250,minimum>0 ? Math.Max(minimum,requested):requested);
        if(anchor is {} a && double.IsFinite(a.X) && double.IsFinite(a.Y) && before>0 && Zoom>0)
        {
            var shift=(float)(1/before-1/Zoom);
            var target=Target+(Right*(float)a.X-Up*(float)a.Y)*shift;
            if(CameraBounds.IsFinite(target)) Target=target;
        }
    }
    /// <summary>Deltas are physical pixels, matching the viewport used to calculate Zoom.</summary>
    public void Pan(double dx,double dy)
    {
        if(!double.IsFinite(dx) || !double.IsFinite(dy)) throw new ArgumentOutOfRangeException(nameof(dx));
        var target=Target+(-Right*(float)dx+Up*(float)dy)/(float)Zoom;
        if(!CameraBounds.IsFinite(target)) throw new ArgumentOutOfRangeException(nameof(dx));
        Target=target;
    }
    public void Orbit(double azimuth,double elevation)
    {
        if(!double.IsFinite(azimuth) || !double.IsFinite(elevation)) throw new ArgumentOutOfRangeException(nameof(azimuth));
        var yaw=Math.Atan2(backward.X,-backward.Y)+azimuth;
        var pitch=Math.Clamp(Math.Asin(backward.Z)+elevation,-Math.PI/2+1e-5,Math.PI/2-1e-5);
        backward=new((float)(Math.Sin(yaw)*Math.Cos(pitch)),(float)(-Math.Cos(yaw)*Math.Cos(pitch)),(float)Math.Sin(pitch));
    }
    /// <summary>As <see cref="Orbit"/>, but the camera turns about <paramref name="pivot"/> as a rigid body. A pivot on the view axis stays
    /// at the view centre, perspective or orthographic (D-UI-030). A pivot off the axis keeps its place on the screen in the
    /// orthographic view; in perspective only while the frame does not move the eye back for the near plane.</summary>
    public void OrbitAbout(Vector3 pivot,double azimuth,double elevation)
    {
        if(!CameraBounds.IsFinite(pivot)) throw new ArgumentOutOfRangeException(nameof(pivot));
        var offset=Target-pivot;
        float x=Vector3.Dot(offset,Right),y=Vector3.Dot(offset,Up),z=Vector3.Dot(offset,backward);
        Orbit(azimuth,elevation);
        var target=pivot+Right*x+Up*y+backward*z;
        if(CameraBounds.IsFinite(target)) Target=target;
    }
    public Vector3 Backward => backward;
    /// <summary>Eye placed along <paramref name="direction"/> from the target (Camera::look_at); straight up or down keeps +Y (or -Y)
    /// as screen up.</summary>
    public void LookFrom(Vector3 direction)
    {
        if(!CameraBounds.IsFinite(direction) || direction.LengthSquared()<1e-12f) throw new ArgumentOutOfRangeException(nameof(direction));
        var d=Vector3.Normalize(direction);
        var yaw=Math.Abs(d.X)<1e-6f && Math.Abs(d.Y)<1e-6f ? 0 : Math.Atan2(d.X,-d.Y);
        var pitch=Math.Clamp(Math.Asin(Math.Clamp(d.Z,-1f,1f)),-Math.PI/2+1e-5,Math.PI/2-1e-5);
        backward=new((float)(Math.Sin(yaw)*Math.Cos(pitch)),(float)(-Math.Cos(yaw)*Math.Cos(pitch)),(float)Math.Sin(pitch));
    }
    public CameraFrame CreateFrame(CameraBounds scene,int width,int height)
    {
        ValidateBounds(scene);
        var view=View;
        if(!IsFinite(view)) throw new ArgumentOutOfRangeException(nameof(scene),"Camera view is not representable.");
        double minimum=double.MaxValue,maximum=double.MinValue;
        Span<Vector3> corners=stackalloc Vector3[8]; scene.CopyCorners(corners);
        foreach(var corner in corners)
        {
            var depth=Vector3.Transform(corner,view).Z;
            if(!float.IsFinite(depth)) throw new ArgumentOutOfRangeException(nameof(scene),"Camera depth is not representable.");
            minimum=Math.Min(minimum,depth); maximum=Math.Max(maximum,depth);
        }
        var near=-maximum-10; var far=-minimum+10;
        if(far-near<50) { var center=(near+far)*.5; near=center-25; far=center+25; }
        var distance=Distance;
        if(near<100)
        {
            var delta=100-near; distance+=delta;
            // Original Camera::set_distance accepts at most1e6. Reject instead of emitting NaN or mutating a valid pose.
            if(!double.IsFinite(distance) || distance>1e6) throw new ArgumentOutOfRangeException(nameof(scene),"Scene exceeds the camera distance range.");
            near+=delta; far+=delta;
            view=Matrix4x4.CreateLookAt(Target+backward*(float)distance,Target,Up);
        }
        var w=Math.Max(10,width)*.5/Zoom; var h=Math.Max(10,height)*.5/Zoom;
        Matrix4x4 projection;
        if(Perspective)
            projection=new((float)(distance/w),0,0,0, 0,(float)(distance/h),0,0,
                0,0,(float)(-(near+far)/(far-near)),-1, 0,0,(float)(-2*near*far/(far-near)),0);
        else
            projection=new((float)(1/w),0,0,0, 0,(float)(1/h),0,0,
                0,0,(float)(-2/(far-near)),0, 0,0,(float)(-(near+far)/(far-near)),1);
        if(!IsFinite(view) || !IsFinite(projection)) throw new ArgumentOutOfRangeException(nameof(scene),"Camera frame is not representable.");
        Distance=distance;
        return new(view,projection,near,far);
    }
    public CameraFrame CreateFrame(CameraBounds scene,int width,int height,CameraBounds? fitBounds)
    {
        var previousTarget=Target; var previousZoom=Zoom; var previousDistance=Distance;
        try
        {
            if(fitBounds is { } bounds) Fit(bounds,width,height,2);
            return CreateFrame(scene,width,height);
        }
        catch
        {
            Target=previousTarget; Zoom=previousZoom; Distance=previousDistance;
            throw;
        }
    }
    private static void ValidateBounds(CameraBounds bounds)
    { if(!bounds.IsValid) throw new ArgumentOutOfRangeException(nameof(bounds),"Camera bounds must be finite and ordered."); }
    private static bool IsFinite(Matrix4x4 matrix) =>
        float.IsFinite(matrix.M11)&&float.IsFinite(matrix.M12)&&float.IsFinite(matrix.M13)&&float.IsFinite(matrix.M14)&&
        float.IsFinite(matrix.M21)&&float.IsFinite(matrix.M22)&&float.IsFinite(matrix.M23)&&float.IsFinite(matrix.M24)&&
        float.IsFinite(matrix.M31)&&float.IsFinite(matrix.M32)&&float.IsFinite(matrix.M33)&&float.IsFinite(matrix.M34)&&
        float.IsFinite(matrix.M41)&&float.IsFinite(matrix.M42)&&float.IsFinite(matrix.M43)&&float.IsFinite(matrix.M44);
}
