using System.Numerics;
using Avalonia.Input;
using Avalonia.OpenGL;
using Vela.Contracts;

namespace Vela.Rendering;

public sealed partial class SceneViewport
{
    private bool surfacePickingEnabled;
    public bool SurfacePickingEnabled
    {
        get => surfacePickingEnabled;
        set
        {
            surfacePickingEnabled = value;
            if (value) { CancelMove(); leftPress = null; ScenePicker(); }
        }
    }
    public event Action<PaintHit>? SurfacePointPicked;
    public event Action<PaintHit>? SurfacePointHovered;
    public void UpdateSurfaceFeatureHover(Avalonia.Point position)
    {
        if(SurfacePickingEnabled&&!showToolpaths&&SurfaceHit(position) is {} hit)SurfacePointHovered?.Invoke(hit);
    }

    /// <summary>Which meshes a surface pick may hit, by (object, instance, volume); null: every model part.</summary>
    public Func<int, int, int, bool>? SurfacePickAccept { get; set; }
    /// <summary>Surface picks also hit modifier-like volumes (the measure tool measures every selected volume).</summary>
    public bool SurfacePickVolumes { get; set; }
    /// <summary>A left press that surface picking does not take selects as without a tool: another model, or nothing with a click on
    /// empty space (place on face). Off, such a press only turns the view.</summary>
    public bool SurfaceMissSelects { get; set; }
    /// <summary>Asked first on a left press while surface picking (DIP position): true takes the press (the measure tool's
    /// centre spheres, which need not lie on a mesh).</summary>
    public Func<Avalonia.Point, bool>? SurfaceHandlePress { get; set; }
    /// <summary>The modifier keys of the last surface press (Shift selects a point).</summary>
    public KeyModifiers SurfacePressModifiers { get; private set; }

    /// <summary>The surface hit under a DIP position as drawn (pending transforms included), filtered by <see cref="SurfacePickAccept"/>;
    /// null on a miss, before the first frame or outside surface picking.</summary>
    public PaintHit? SurfaceHit(Avalonia.Point position) =>
        SurfacePickingEnabled && !showToolpaths ? ShownPick(position, SurfacePickAccept, SurfacePickVolumes) : null;
    private float[] measurementVertices = [];
    private bool measurementDirty;
    private int measurementArray, measurementBuffer, measurementVertexCount;

    private bool SurfacePressed(PointerPressedEventArgs e)
    {
        if (!SurfacePickingEnabled || showToolpaths || (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0) return false;
        var p = e.GetCurrentPoint(this);
        if (p.Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed || p.Properties.IsRightButtonPressed || p.Properties.IsMiddleButtonPressed) return false;
        SurfacePressModifiers = e.KeyModifiers;
        if (SurfaceHandlePress?.Invoke(p.Position) == true) { SurfaceTaken(e, p); return true; }
        if (SurfaceHit(p.Position) is not { } hit) return false; // blank left drag and right/middle camera gestures remain available
        SurfacePointPicked?.Invoke(hit); SurfaceTaken(e, p); return true;
    }

    /// <summary>The measure and assemble tools pick with the press, and a drag from it turns the view all the same (GLCanvas3D.cpp 6206:
    /// with a tool open the left drag rotates over a model too).</summary>
    private void SurfaceTaken(PointerPressedEventArgs e, PointerPoint point)
    {
        Focus(); e.Handled = true;
        if (SurfacePickingEnabled && !SurfaceMissSelects) BeginCameraGesture(e, point);
    }

    public void SetMeasurementPoints(Vector3? first, Vector3? second)
    {
        var vertices = new List<float>();
        void Vertex(Vector3 p) { vertices.AddRange([p.X,p.Y,p.Z,1f,.35f,.03f]); }
        void Segment(Vector3 a, Vector3 b) { Vertex(a); Vertex(b); }
        foreach (var p in new[] { first, second })
            if (p is { } v)
            {
                Segment(v-new Vector3(1.2f,0,0),v+new Vector3(1.2f,0,0));
                Segment(v-new Vector3(0,1.2f,0),v+new Vector3(0,1.2f,0));
                Segment(v-new Vector3(0,0,1.2f),v+new Vector3(0,0,1.2f));
            }
        if (first is { } a && second is { } b) Segment(a,b);
        lock (paintGate) { measurementVertices = vertices.ToArray(); measurementDirty = true; }
        RequestNextFrameRendering();
    }

    /// <summary>Line segments (point pairs, world) drawn over the scene in the measurement layer (decal cross and outline). Dashed
    /// keeps every other piece of each segment.</summary>
    public void SetOverlaySegments(IReadOnlyList<Vector3> points, Vector3 color, bool dashed = false)
    {
        var vertices = new List<float>();
        void Vertex(Vector3 p) => vertices.AddRange([p.X, p.Y, p.Z, color.X, color.Y, color.Z]);
        for (var i = 0; i + 1 < points.Count; i += 2)
        {
            if (!dashed) { Vertex(points[i]); Vertex(points[i + 1]); continue; }
            for (var k = 0; k < 4; k += 2) { Vertex(Vector3.Lerp(points[i], points[i + 1], k / 4f)); Vertex(Vector3.Lerp(points[i], points[i + 1], (k + 1) / 4f)); }
        }
        lock (paintGate) { measurementVertices = vertices.ToArray(); measurementDirty = true; }
        RequestNextFrameRendering();
    }

    public void SetColoredSegments(IReadOnlyList<(Vector3 A, Vector3 B, Vector3 Color)> segments)
    {
        var vertices = new float[segments.Count * 12]; var k = 0;
        foreach (var (a, b, c) in segments)
            foreach (var p in new[] { a, b }) { vertices[k++] = p.X; vertices[k++] = p.Y; vertices[k++] = p.Z; vertices[k++] = c.X; vertices[k++] = c.Y; vertices[k++] = c.Z; }
        lock (paintGate) { measurementVertices = vertices; measurementDirty = true; }
        RequestNextFrameRendering();
    }

    public int MeasurementSegmentCount { get { lock (paintGate) return measurementVertices.Length / 12; } }

    public void SetSurfaceFeatures(SurfaceFeature? first, SurfaceFeature? second,Vector3? measureFirst=null,Vector3? measureSecond=null)
    {
        var lines=new List<float>();
        void Line(Vector3 a,Vector3 b){foreach(var p in new[]{a,b})lines.AddRange([p.X,p.Y,p.Z,1f,.35f,.03f]);}
        foreach(var f in new[]{first,second})
        {
            if(f is null)continue;
            if(f.Kind==SurfaceFeatureKind.Plane)for(var i=0;i+1<f.Outline.Count;i+=2)Line(f.Outline[i],f.Outline[i+1]);
            else if(f.Kind==SurfaceFeatureKind.Circle){for(var i=0;i<f.Outline.Count-(f.Closed?0:1);i++)Line(f.Outline[i],f.Outline[(i+1)%f.Outline.Count]);if(f.End!=f.Center)Line(f.Center,f.End);}
            else if(f.Kind==SurfaceFeatureKind.Edge)Line(f.Center,f.End);
            else{Line(f.Center-new Vector3(1,0,0),f.Center+new Vector3(1,0,0));Line(f.Center-new Vector3(0,1,0),f.Center+new Vector3(0,1,0));}
        }
        if(measureFirst is {} measuredA&&measureSecond is {} measuredB)Line(measuredA,measuredB);
        lock(paintGate){measurementVertices=lines.ToArray();measurementDirty=true;}RequestNextFrameRendering();
    }

    private unsafe void RenderMeasurement(GlInterface gl, Matrix4x4 matrix)
    {
        if (flatProgram == 0) return;
        float[] lines; bool upload;
        lock (paintGate) { lines = measurementVertices; upload = measurementDirty; measurementDirty = false; }
        if (measurementArray == 0) { measurementArray=gl.GenVertexArray(); measurementBuffer=gl.GenBuffer(); upload=true; }
        gl.BindVertexArray(measurementArray); gl.BindBuffer(0x8892,measurementBuffer);
        if (upload)
        {
            fixed (float* p=lines) gl.BufferData(0x8892,lines.Length*sizeof(float),(nint)p,0x88E4);
            measurementVertexCount=lines.Length/6;
        }
        if (measurementVertexCount==0) return;
        gl.UseProgram(flatProgram); gl.UniformMatrix4fv(flatMatrixLocation,1,false,&matrix);
        gl.VertexAttribPointer(0,3,0x1406,0,24,0); gl.VertexAttribPointer(1,3,0x1406,0,24,12);
        gl.EnableVertexAttribArray(0); gl.EnableVertexAttribArray(1);
        gl.Disable(0x0B71);
        try { gl.DrawArrays(0x0001,0,measurementVertexCount); }
        finally { gl.Enable(0x0B71); }
    }

    private void ReleaseMeasurement(GlInterface? gl)
    {
        if (gl is not null)
        {
            if (measurementBuffer!=0) gl.DeleteBuffer(measurementBuffer);
            if (measurementArray!=0) gl.DeleteVertexArray(measurementArray);
        }
        measurementArray=measurementBuffer=measurementVertexCount=0;
        lock (paintGate) measurementDirty=true;
    }
}
