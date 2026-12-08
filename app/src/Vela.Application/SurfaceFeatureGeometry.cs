using System.Numerics;
using Vela.Application.Measure;
using Vela.Contracts;

namespace Vela.Application;

/// <summary>World-space welded topology. Coplanar triangle diagonals are excluded from feature edges.
/// Circular features require a closed planar boundary and a full radial residual check.</summary>
public sealed class SurfaceFeatureGeometry
{
    private readonly Vector3[] vertices, normals;
    private readonly int[][] faces;
    private readonly Dictionary<(int,int), List<int>> edges = new();
    private readonly List<SurfaceFeature> circles = new();
    private bool circlesIndexed;
    private readonly Dictionary<int,HashSet<int>> regions=new();
    public SurfaceFeatureGeometry(RenderMesh mesh)
    {
        var t=mesh.Transform; var source=mesh.Mesh.Vertices;
        var welded=new Dictionary<(long,long,long),int>();var points=new List<Vector3>();
        var map=new int[source.Length/3];
        for(var i=0;i<map.Length;i++)
        {
            var x=source[i*3];var y=source[i*3+1];var z=source[i*3+2];
            var p=new Vector3(t[0]*x+t[1]*y+t[2]*z+t[3],t[4]*x+t[5]*y+t[6]*z+t[7],t[8]*x+t[9]*y+t[10]*z+t[11]);
            var key=((long)Math.Round(p.X*100000),(long)Math.Round(p.Y*100000),(long)Math.Round(p.Z*100000));
            if(!welded.TryGetValue(key,out var j)){j=points.Count;welded.Add(key,j);points.Add(p);}map[i]=j;
        }
        vertices=points.ToArray();var indices=mesh.Mesh.Indices;faces=new int[indices.Length/3][];normals=new Vector3[faces.Length];
        for(var f=0;f<faces.Length;f++)
        {
            faces[f]=[map[(int)indices[f*3]],map[(int)indices[f*3+1]],map[(int)indices[f*3+2]]];
            var q=faces[f];var n=Vector3.Cross(vertices[q[1]]-vertices[q[0]],vertices[q[2]]-vertices[q[0]]);
            normals[f]=n.LengthSquared()>1e-16f?Vector3.Normalize(n):Vector3.Zero;
            for(var k=0;k<3;k++){var a=q[k];var b=q[(k+1)%3];var key=a<b?(a,b):(b,a);if(!edges.TryGetValue(key,out var fs))edges[key]=fs=[];fs.Add(f);}
        }
    }
    private bool Coplanar(int a,int b)=>Vector3.Dot(normals[a],normals[b])>.999999f;
    private HashSet<int> Region(int facet)
    {
        if(regions.TryGetValue(facet,out var cached))return cached;
        var region=new HashSet<int>{facet};var todo=new Queue<int>();todo.Enqueue(facet);
        while(todo.TryDequeue(out var f))for(var k=0;k<3;k++)
        {var a=faces[f][k];var b=faces[f][(k+1)%3];foreach(var n in edges[a<b?(a,b):(b,a)])if(Coplanar(facet,n)&&region.Add(n))todo.Enqueue(n);}
        foreach(var regionFacet in region)regions[regionFacet]=region;return region;
    }
    public SurfaceFeature Pick(PaintHit hit,SurfaceFeatureKind kind)
    {
        if(kind==SurfaceFeatureKind.Point||hit.Facet<0||hit.Facet>=faces.Length)return new(SurfaceFeatureKind.Point,hit,hit.WorldHit,Vector3.Zero,hit.WorldHit,0,[hit.WorldHit]);
        // MeshPicker orients its world normal towards the picked side. Preserve that orientation for mating, including mirrored
        // transforms; topology keeps the unflipped facet normals.
        var pickedNormal=Vector3.Dot(normals[hit.Facet],hit.WorldNormal)<0?-normals[hit.Facet]:normals[hit.Facet];
        var region=Region(hit.Facet);
        var boundary=new HashSet<(int,int)>();
        foreach(var f in region)for(var k=0;k<3;k++){var a=faces[f][k];var b=faces[f][(k+1)%3];var key=a<b?(a,b):(b,a);if(edges[key].Count(region.Contains)==1)boundary.Add(key);}
        if(kind==SurfaceFeatureKind.Plane)return new(kind,hit,hit.WorldHit,pickedNormal,hit.WorldHit,0,boundary.SelectMany(e=>new[]{vertices[e.Item1],vertices[e.Item2]}).ToArray());
        if(kind==SurfaceFeatureKind.Circle)
        {
            var adj=new Dictionary<int,List<int>>();foreach(var(a,b)in boundary){if(!adj.TryGetValue(a,out var aa))adj[a]=aa=[];aa.Add(b);if(!adj.TryGetValue(b,out var bb))adj[b]=bb=[];bb.Add(a);}
            var remaining=new HashSet<int>(adj.Keys);var candidates=new List<SurfaceFeature>();
            while(remaining.Count>0)
            {
                var start=remaining.First();var loop=new List<int>();var cur=start;var prev=-1;
                do{if(!remaining.Remove(cur)||adj[cur].Count!=2)break;loop.Add(cur);var next=adj[cur][0]==prev?adj[cur][1]:adj[cur][0];prev=cur;cur=next;}while(cur!=start);
                if(cur!=start||loop.Count<12)continue;
                var pts=loop.Select(i=>vertices[i]).ToArray();
                if(TryCircle(pts,normals[hit.Facet],out var c,out var radius))candidates.Add(new(kind,hit,c,pickedNormal,c,radius,pts));
                else
                {
                    var corners=new List<int>();for(var i=0;i<pts.Length;i++)
                    {var u=Vector3.Normalize(pts[i]-pts[(i+pts.Length-1)%pts.Length]);var v=Vector3.Normalize(pts[(i+1)%pts.Length]-pts[i]);if(Vector3.Dot(u,v)<.94f)corners.Add(i);}
                    for(var i=0;i<corners.Count;i++)
                    {
                        var arcStart=corners[i];var arcStop=corners[(i+1)%corners.Count];var arc=new List<Vector3>{pts[arcStart]};var j=(arcStart+1)%pts.Length;
                        while(j!=arcStop&&arc.Count<=pts.Length){arc.Add(pts[j]);j=(j+1)%pts.Length;}arc.Add(pts[arcStop]);
                        if(arc.Count>=12&&TryCircle(arc.ToArray(),normals[hit.Facet],out c,out radius,false)&&Vector3.Distance(arc[0],arc[^1])>radius)
                            candidates.Add(new(kind,hit,c,pickedNormal,c,radius,arc.ToArray()){Closed=false});
                    }
                }
            }
            if(candidates.Count>0)return candidates.MinBy(c=>Math.Abs(Vector3.Distance(hit.WorldHit,c.Center)-c.Radius))!;
            IndexCircles(hit);
            foreach(var a in circles.Where(c=>c.Closed))foreach(var b in circles.Where(c=>c.Closed))
            {
                var delta=b.Center-a.Center;var length=delta.Length();if(length<.01f||Math.Abs(a.Radius-b.Radius)>Math.Max(.002f,a.Radius*.0005f))continue;
                if(Math.Abs(Vector3.Dot(a.Direction,b.Direction))<.99999f||Vector3.Cross(delta,a.Direction).Length()>.005f)continue;
                var valid=true;foreach(var i in faces[hit.Facet]){var d=vertices[i]-a.Center;var axial=Vector3.Dot(d,a.Direction);var radial=(d-a.Direction*axial).Length();if(Math.Abs(radial-a.Radius)>Math.Max(.003f,a.Radius*.001f))valid=false;}
                if(valid&&Math.Abs(Vector3.Dot(normals[hit.Facet],a.Direction))<.002f)
                    return a with{Hit=hit,End=b.Center};
            }
            throw new InvalidOperationException("No circular boundary on this face. Select a planar circular rim.");
        }
        if(boundary.Count==0)throw new InvalidOperationException("No physical edge on this face.");
        var edge=boundary.MinBy(e=>Vector3.DistanceSquared(hit.WorldHit,Closest(hit.WorldHit,vertices[e.Item1],vertices[e.Item2])));
        var p=vertices[edge.Item1];var end=vertices[edge.Item2];
        var direction=Vector3.Normalize(end-p);var low=0f;var high=Vector3.Distance(p,end);
        var joined=new HashSet<int>{edge.Item1,edge.Item2};var growing=true;
        while(growing)
        {
            growing=false;foreach(var(a,b)in boundary)
            {
                if(!joined.Contains(a)&&!joined.Contains(b))continue;
                var va=vertices[a]-p;var vb=vertices[b]-p;
                if(Vector3.Cross(va,direction).Length()>.002f||Vector3.Cross(vb,direction).Length()>.002f)continue;
                if(joined.Add(a)|joined.Add(b))growing=true;low=Math.Min(low,Math.Min(Vector3.Dot(va,direction),Vector3.Dot(vb,direction)));high=Math.Max(high,Math.Max(Vector3.Dot(va,direction),Vector3.Dot(vb,direction)));
            }
        }
        end=p+direction*high;p+=direction*low;
        return new(kind,hit,p,Vector3.Normalize(end-p),end,0,[p,end]);
    }
    private void IndexCircles(PaintHit hit)
    {
        if(circlesIndexed)return;circlesIndexed=true;
        var seen=new HashSet<int>();
        for(var f=0;f<faces.Length;f++)
        {
            if(seen.Contains(f))continue;var region=Region(f);seen.UnionWith(region);
            if(region.Count<10)continue;
            try{var feature=Pick(hit with{Facet=f,WorldHit=vertices[faces[f][0]]},SurfaceFeatureKind.Circle);if(feature.Kind==SurfaceFeatureKind.Circle)circles.Add(feature);}
            catch(InvalidOperationException){}
        }
    }
    private static bool TryCircle(Vector3[] p,Vector3 n,out Vector3 center,out float radius,bool closed=true)
    {
        center=default;radius=0;var a=p[0];var b=p[p.Length/3];var c=p[p.Length*2/3];var u=b-a;var v=c-a;var cross=Vector3.Cross(u,v);var den=2*cross.LengthSquared();if(den<1e-10f)return false;
        center=a+(Vector3.Cross(cross,u)*v.LengthSquared()+Vector3.Cross(v,cross)*u.LengthSquared())/den;radius=Vector3.Distance(center,a);
        var tol=Math.Max(.002f,radius*.0005f);if(radius<.01f)return false;
        for(var i=0;i<p.Length;i++)if(Math.Abs(Vector3.Dot(p[i]-center,n))>tol||Math.Abs(Vector3.Distance(p[i],center)-radius)>tol||((closed||i+1<p.Length)&&Vector3.Distance(p[i],p[(i+1)%p.Length])>radius*.55f))return false;
        return true;
    }
    public static Vector3 Closest(Vector3 p,Vector3 a,Vector3 b){var v=b-a;return a+v*Math.Clamp(Vector3.Dot(p-a,v)/Math.Max(v.LengthSquared(),1e-20f),0,1);}
    /// <summary>Pair measurement as the original (<see cref="MeasureCompute.GetMeasurement"/>). Two differences stay: circles may
    /// come from a cylinder side (see <see cref="Pick"/>; measured as a circle with the cylinder axis as normal), and edge-edge uses
    /// the analytic closest points of the segments. Non-parallel planes give only an angle, as the original.
    /// <paramref name="circleCenters"/> is the original's deal_circle_result (results go to the circle centre).</summary>
    public static MeasurementResult Measure(SurfaceFeature a,SurfaceFeature b,bool circleCenters=false)
        =>MeasureCompute.GetMeasurement(ToMeasureFeature(a),ToMeasureFeature(b),circleCenters,segmentClosestPoints:true);

    /// <summary>The two points a measurement line is drawn between: distance_infinite, else distance_strict.</summary>
    public static (Vector3 A,Vector3 B)? MeasurePoints(MeasurementResult m)
        =>(m.DistanceInfinite??m.DistanceStrict) is {} d?(d.From.ToVector3(),d.To.ToVector3()):null;

    /// <summary>SurfaceFeature (world) to the translated feature. A plane's origin is the picked point and its plane features are
    /// its boundary edges (Outline holds them as vertex pairs).</summary>
    public static MeasureFeature ToMeasureFeature(SurfaceFeature f)=>f.Kind switch
    {
        SurfaceFeatureKind.Point=>MeasureFeature.Point(Vec3d.From(f.Center)),
        SurfaceFeatureKind.Edge=>MeasureFeature.Edge(Vec3d.From(f.Center),Vec3d.From(f.End)),
        SurfaceFeatureKind.Circle=>MeasureFeature.Circle(Vec3d.From(f.Center),f.Radius,Vec3d.From(f.Direction).Normalized()),
        SurfaceFeatureKind.Plane=>MeasureFeature.Plane(-1,Vec3d.From(f.Direction).Normalized(),Vec3d.From(f.Center))with
        {PlaneFeatures=Enumerable.Range(0,f.Outline.Count/2).Select(i=>MeasureFeature.Edge(Vec3d.From(f.Outline[2*i]),Vec3d.From(f.Outline[2*i+1]))).ToArray()},
        _=>throw new InvalidOperationException("Unknown feature type."),
    };
}
