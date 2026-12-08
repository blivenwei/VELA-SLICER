using System.Collections.Generic;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Text;

/// <summary>
/// 文字工具的可变带孔多边形（原版 ExPolygon：contour + holes，点为 coord_t 整数，次序与重复点原样保留）〔Lix：ExPolygon.hpp〕。
/// 外轮廓按原版约定为逆时针、孔为顺时针，但本类型不校验。
/// </summary>
internal sealed class ExPolygon
{
    public ExPolygon(List<Point2> contour)
    {
        Contour = contour;
        Holes = [];
    }

    public ExPolygon(List<Point2> contour, List<List<Point2>> holes)
    {
        Contour = contour;
        Holes = holes;
    }

    /// <summary>contour.points。</summary>
    public List<Point2> Contour { get; }

    /// <summary>holes（各孔的 points）。</summary>
    public List<List<Point2>> Holes { get; }

    public ExPolygon Clone()
    {
        var holes = new List<List<Point2>>(Holes.Count);
        foreach (List<Point2> h in Holes)
        {
            holes.Add([.. h]);
        }

        return new ExPolygon([.. Contour], holes);
    }

    /// <summary>深拷贝一组。</summary>
    public static List<ExPolygon> Clone(List<ExPolygon> expolygons)
    {
        var result = new List<ExPolygon>(expolygons.Count);
        foreach (ExPolygon e in expolygons)
        {
            result.Add(e.Clone());
        }

        return result;
    }
}
