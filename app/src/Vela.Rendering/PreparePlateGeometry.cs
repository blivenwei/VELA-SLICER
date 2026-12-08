using Vela.Contracts;
namespace Vela.Rendering;

public readonly record struct PreparePoint(double X,double Y);
public readonly record struct PrepareVertex(double X,double Y,double Z);
public readonly record struct PrepareLineSegment(PrepareVertex Start,PrepareVertex End);
public readonly record struct PrepareTextureVertex(PrepareVertex Position,PreparePoint Uv);
public sealed record PreparePlateGeometryData(int MinorStepMm,FrozenBuffer<PrepareLineSegment> ThinLines,
    FrozenBuffer<PrepareLineSegment> BoldLines,FrozenBuffer<PrepareLineSegment> ContourLines,
    FrozenBuffer<PrepareTextureVertex> LogoQuad,PrepareVertex BedModelTranslation);

public static class PreparePlateGeometry
{
    public const int CandidateLineCapacity=4096;
    private const double GridZ=-.26,LogoZ=-.01,ModelZ=-.45,EpsilonMm=.0001;
    private readonly record struct ScaledPoint(long X,long Y);
    /// <summary>CPU descriptor only. Coordinates are world mm and plateOrigin is the actual plate origin, not the printable contour
    /// minimum.</summary>
    public static KernelResult<PreparePlateGeometryData> Build(ReadOnlySpan<PreparePoint> contour,PreparePoint plateOrigin,
        bool isBambuVendor=false,bool hasHoles=false,double coordinateScaleMm=0.000001)
    {
        if(contour.Length==0||!Finite(plateOrigin)||!double.IsFinite(coordinateScaleMm)||coordinateScaleMm<=0)
            return new(ErrorCode.InvalidArgument,null,"Finite contour, origin and positive coordinate scale are required.");
        foreach(var p in contour)
            if(!Finite(p))return new(ErrorCode.InvalidArgument,null,"Contour coordinates must be finite.");
        if(hasHoles||contour.Length!=4)return new(ErrorCode.Unsupported,null,"Only an axis-aligned four-point rectangle without holes is supported.");
        if(coordinateScaleMm!=.000001&&coordinateScaleMm!=.00001)
            return new(ErrorCode.Unsupported,null,"Only the two source coordinate scales are supported.");
        var minX=contour[0].X;var maxX=minX;var minY=contour[0].Y;var maxY=minY;
        foreach(var p in contour){minX=Math.Min(minX,p.X);maxX=Math.Max(maxX,p.X);minY=Math.Min(minY,p.Y);maxY=Math.Max(maxY,p.Y);}
        if(minX==maxX||minY==maxY)return new(ErrorCode.InvalidArgument,null,"Printable rectangle must have positive area.");
        var corners=0;
        for(var i=0;i<4;i++)
        {
            var a=contour[i];var b=contour[(i+1)%4];
            if((a.X!=minX&&a.X!=maxX)||(a.Y!=minY&&a.Y!=maxY)||(a.X==b.X)==(a.Y==b.Y))
                return new(ErrorCode.Unsupported,null,"Contour must be an ordered axis-aligned rectangle; its AABB is not substituted.");
            var bit=1<<((a.X==maxX?1:0)+(a.Y==maxY?2:0));
            if((corners&bit)!=0)return new(ErrorCode.InvalidArgument,null,"Duplicate contour corner.");
            corners|=bit;
        }
        // Bound scaled arithmetic before conversion; source geometry outside this finite range is rejected.
        const double maxScaled=1e15;
        foreach(var p in contour)
            if(Math.Abs(p.X/coordinateScaleMm)>maxScaled||Math.Abs(p.Y/coordinateScaleMm)>maxScaled)
                return new(ErrorCode.InvalidArgument,null,"Contour exceeds the supported coordinate range.");
        if(Math.Abs(plateOrigin.X/coordinateScaleMm)>maxScaled||Math.Abs(plateOrigin.Y/coordinateScaleMm)>maxScaled)
            return new(ErrorCode.InvalidArgument,null,"Plate origin exceeds the supported coordinate range.");
        Span<ScaledPoint> points=stackalloc ScaledPoint[4];
        for(var i=0;i<4;i++)points[i]=new((long)(contour[i].X/coordinateScaleMm),(long)(contour[i].Y/coordinateScaleMm));
        var left=points[0].X;var right=left;var front=points[0].Y;var back=front;
        foreach(var p in points){left=Math.Min(left,p.X);right=Math.Max(right,p.X);front=Math.Min(front,p.Y);back=Math.Max(back,p.Y);}
        if(left==right||front==back)return new(ErrorCode.InvalidArgument,null,"Rectangle collapses at source coordinate resolution.");
        var shortEdge=Math.Truncate(Math.Min(right-left,back-front)*coordinateScaleMm);
        var step=shortEdge>=6000?100:shortEdge>=1200?50:shortEdge>=600?20:10;
        var scaledStep=step/coordinateScaleMm;
        var ox=(long)(plateOrigin.X/coordinateScaleMm);var oy=(long)(plateOrigin.Y/coordinateScaleMm);
        // Conservative admission includes candidates outside the rectangle, as the source clips after generation.
        var estimate=Candidates(ox,left,right,scaledStep)+Candidates(oy,front,back,scaledStep);
        if(estimate>CandidateLineCapacity)return new(ErrorCode.Busy,null,"Candidate grid line capacity exceeded.");
        List<PrepareLineSegment> thin=[];List<PrepareLineSegment> bold=[];
        var epsilon=EpsilonMm/coordinateScaleMm;var count=0;
        if(!Generate(ox,left,right,-scaledStep,true)||!Generate(ox,left,right,scaledStep,true)
            ||!Generate(oy,front,back,-scaledStep,false)||!Generate(oy,front,back,scaledStep,false))
            return new(ErrorCode.Busy,null,"Candidate grid line capacity exceeded.");
        var outline=new PrepareLineSegment[4];var logo=new PrepareTextureVertex[4];
        Span<PreparePoint> logoPoints=stackalloc PreparePoint[4];
        for(var i=0;i<4;i++)
        {
            var a=points[i];var b=points[(i+1)%4];
            outline[i]=new(Vertex(a.X,a.Y,GridZ),Vertex(b.X,b.Y,GridZ));thin.Add(outline[i]);
            // Logo extension occurs before native scaled-point conversion, using the original point order.
            logoPoints[i]=new(a.X*coordinateScaleMm,(long)((contour[i].Y-(isBambuVendor&&i<2?12:0))/coordinateScaleMm)*coordinateScaleMm);
        }
        var logoMinX=logoPoints[0].X;var logoMaxX=logoMinX;var logoMinY=logoPoints[0].Y;var logoMaxY=logoMinY;
        foreach(var p in logoPoints){logoMinX=Math.Min(logoMinX,p.X);logoMaxX=Math.Max(logoMaxX,p.X);logoMinY=Math.Min(logoMinY,p.Y);logoMaxY=Math.Max(logoMaxY,p.Y);}
        if(logoMinY==logoMaxY)return new(ErrorCode.InvalidArgument,null,"Logo quad has zero height after the source vendor extension.");
        for(var i=0;i<4;i++)
        {
            var p=logoPoints[i];
            // Source init_model_from_poly reverses the Y multiplier, producing V in [-1,0], not [0,1].
            logo[i]=new(new(p.X,p.Y,LogoZ),new((p.X-logoMinX)/(logoMaxX-logoMinX),-(p.Y-logoMinY)/(logoMaxY-logoMinY)));
        }
        return new(ErrorCode.Success,new(step,new(thin.ToArray()),new(bold.ToArray()),new(outline),new(logo),
            new(minX+(maxX-minX)*.5,minY+(maxY-minY)*.5,ModelZ)));

        PrepareVertex Vertex(long x,long y,double z)=>new(x*coordinateScaleMm,y*coordinateScaleMm,z);
        bool Generate(long origin,long minimum,long maximum,double delta,bool vertical)
        {
            var ordinal=0;
            for(var coordinate=origin;delta<0?coordinate>=minimum:coordinate<=maximum;coordinate=(long)(coordinate+delta),ordinal++)
            {
                if(++count>CandidateLineCapacity)return false;
                if(coordinate<minimum-epsilon||coordinate>maximum+epsilon)continue;
                var line=vertical?new PrepareLineSegment(Vertex(coordinate,front,GridZ),Vertex(coordinate,back,GridZ))
                    :new PrepareLineSegment(Vertex(left,coordinate,GridZ),Vertex(right,coordinate,GridZ));
                (ordinal%5==0?bold:thin).Add(line);
            }
            return true;
        }
    }
    private static double Candidates(long origin,long minimum,long maximum,double step)=>
        (origin>=minimum?Math.Floor((origin-minimum)/step)+1:0)+(origin<=maximum?Math.Floor((maximum-origin)/step)+1:0);
    private static bool Finite(PreparePoint p)=>double.IsFinite(p.X)&&double.IsFinite(p.Y);
}
