using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Arrange.Nest;

internal enum BinKind
{
    Box,
    Circle,
    Polygon,
}

/// <summary>
/// 排样的料箱（原版 _NofitPolyPlacer 的模板参数 TBin：Box / Circle / ExPolygon）。各处按类型分派的重载在这里集中实现（overfit、isInside、boundingBox、area）。
/// </summary>
internal sealed class NestBin
{
    internal readonly BinKind Kind;
    internal readonly NBox Box;
    internal readonly NCircle Circle;
    internal readonly NShape Shape;

    private NestBin(BinKind kind, NBox box, NCircle circle, NShape shape)
    {
        Kind = kind;
        Box = box;
        Circle = circle;
        Shape = shape;
    }

    internal static NestBin OfBox(NBox box) => new(BinKind.Box, box, default, NShape.Empty);

    internal static NestBin OfCircle(NCircle c) => new(BinKind.Circle, default, c, NShape.Empty);

    internal static NestBin OfPolygon(NShape p) => new(BinKind.Polygon, default, default, p);

    internal NBox BoundingBox() => Kind switch
    {
        BinKind.Box => Box,
        BinKind.Circle => Circle.BoundingBox,
        _ => NestGeo.Envelope(Shape.Contour),
    };

    /// <summary><c>sl::area(bin)</c>。</summary>
    internal double Area() => Kind switch
    {
        BinKind.Box => Box.AreaD,
        BinKind.Circle => Circle.Area,
        _ => NestGeo.ShapeArea(Shape),
    };

    /// <summary><c>overfit(const Box&amp; bb, bin)</c>。</summary>
    internal double Overfit(in NBox bb)
    {
        switch (Kind)
        {
            case BinKind.Box:
                return OverfitBoxBox(bb, Box);
            case BinKind.Circle:
                {
                    double boxr = 0.5 * NestGeo.Distance(bb.Min, bb.Max);
                    return boxr - Circle.Radius;
                }

            default:
                {
                    NBox bbin = NestGeo.Envelope(Shape.Contour);
                    Point2 d = NestGeo.Sub(bbin.Center, bb.Center);

                    long w = bb.Width;
                    long h = bb.Height;
                    Point2 o = NestGeo.Add(bb.Min, d);
                    var rect = new NShape([
                        NestGeo.Add(new Point2(w, 0), o),
                        NestGeo.Add(new Point2(w, h), o),
                        NestGeo.Add(new Point2(0, h), o),
                        NestGeo.Add(new Point2(0, 0), o),
                    ]);
                    return NestGeo.WithinShape(rect, Shape) ? -1.5 : 1;
                }
        }
    }

    /// <summary><c>overfit(const RawShape&amp; chull, bin)</c>。</summary>
    internal double Overfit(NShape chull)
    {
        switch (Kind)
        {
            case BinKind.Box:
                return OverfitBoxBox(NestGeo.Envelope(chull.Contour), Box);
            case BinKind.Circle:
                return NfpPlacer.BoundingCircle(chull).Radius - Circle.Radius;
            default:
                {
                    NBox bbch = NestGeo.Envelope(chull.Contour);
                    NBox bbin = NestGeo.Envelope(Shape.Contour);
                    Point2 d = NestGeo.Sub(bbin.Center, bbch.Center);
                    NShape cpy = NestGeo.Translate(chull, d);
                    return NestGeo.WithinShape(cpy, Shape) ? -1.0 : 1.0;
                }
        }
    }

    internal static double OverfitBoxBox(in NBox bb, in NBox bin)
    {
        long wdiff = unchecked(bb.Width - bin.Width);
        long hdiff = unchecked(bb.Height - bin.Height);
        double diff = .0;
        if (wdiff > 0)
        {
            diff += wdiff;
        }

        if (hdiff > 0)
        {
            diff += hdiff;
        }

        return diff;
    }

    internal bool Contains(NShape sh)
    {
        switch (Kind)
        {
            case BinKind.Box:
                {
                    NBox ibb = NestGeo.Envelope(sh.Contour);
                    return ibb.MinX >= Box.MinX && ibb.MaxX <= Box.MaxX && ibb.MinY >= Box.MinY && ibb.MaxY <= Box.MaxY;
                }

            case BinKind.Circle:
                {
                    double r = Circle.Radius;
                    foreach (Point2 p in sh.Contour)
                    {
                        long dx = unchecked(Circle.Center.X - p.X);
                        long dy = unchecked(Circle.Center.Y - p.Y);
                        long sq = unchecked((dx * dx) + (dy * dy));
                        if (!(sq < r * r))
                        {
                            return false;
                        }
                    }

                    return true;
                }

            default:
                return NestGeo.WithinShape(sh, Shape);
        }
    }
}
