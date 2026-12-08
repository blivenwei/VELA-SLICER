using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.SegmentVoronoi;

namespace SlicerNet.Core.Infill;

/// <summary>
/// 原版基类 Fill 的公共口径〔照 Lix FillBase.cpp fill_surface、_infill_direction；MultiPoint.cpp rotate；FillBase.hpp _layer_angle〕：
/// <list type="bullet">
/// <item>填充角为 float 弧度：float(基准角弧度) + 逐层角（交替时奇数层 float(π/2)），最后再 + float(π/2)（原版 _infill_direction 末句，单独一次 float 加法）；旋转逐点 round(c·x − s·y)、round(c·y + s·x)（四舍五入远离零）。</item>
/// <item>坐标系：原版在物体坐标（原点为物体中心）里旋转；本引擎以实例锚点 P_I 为原点，旋转前减、转回后加。</item>
/// <item>每个连通块先按 A ⊖ s/2（miter）内缩（区域 A 已含重叠量；原版 offset_ex(overlap − 0.5·spacing)），逐块出线。</item>
/// </list>
/// </summary>
internal static class LixFillFrame
{
    /// <summary>原版 float 填充角（弧度），含末尾固定的 +π/2。<paramref name="alternate"/> 为假时逐层角恒 0（原版 FillPlanePath::_layer_angle）。</summary>
    internal static float Angle(double baseDeg, bool alternate, int layerIndex)
    {
        float a = (float)(baseDeg * Math.PI / 180.0);
        if (alternate && (layerIndex & 1) == 1)
        {
            a += (float)(Math.PI / 2.0);
        }

        a += (float)(Math.PI / 2.0);
        return a;
    }

    internal static Point2[] Rotate(ReadOnlySpan<Point2> pts, double angle, Point2 origin)
    {
        double c = Math.Cos(angle), s = Math.Sin(angle);
        var r = new Point2[pts.Length];
        for (int i = 0; i < pts.Length; i++)
        {
            double x = pts[i].X - (double)origin.X, y = pts[i].Y - (double)origin.Y;
            r[i] = new Point2(MedialAxisGeometry.RoundHalfAway((c * x) - (s * y)), MedialAxisGeometry.RoundHalfAway((c * y) + (s * x)));
        }

        return r;
    }

    internal static Point2[] RotateBack(IReadOnlyList<Point2> pts, double angle, Point2 origin)
    {
        double c = Math.Cos(angle), s = Math.Sin(angle);
        var r = new Point2[pts.Count];
        for (int i = 0; i < pts.Count; i++)
        {
            double x = pts[i].X, y = pts[i].Y;
            r[i] = new Point2(MedialAxisGeometry.RoundHalfAway((c * x) - (s * y)) + origin.X, MedialAxisGeometry.RoundHalfAway((c * y) + (s * x)) + origin.Y);
        }

        return r;
    }

    /// <summary>一个连通块（外环 + 孔）在旋转系中的各环。</summary>
    internal static List<Point2[]> RotatedRings(Polygon poly, double angle, Point2 origin)
    {
        var rings = new List<Point2[]>(1 + poly.HoleCount) { Rotate(poly.Outer, angle, origin) };
        for (int h = 0; h < poly.HoleCount; h++)
        {
            rings.Add(Rotate(poly.Hole(h), angle, origin));
        }

        return rings;
    }

    internal static long AlignToGrid(long coord, long spacing, long baseCoord)
    {
        long d = coord - baseCoord;
        long aligned = d < 0 ? ((d - spacing + 1) / spacing) * spacing : (d / spacing) * spacing;
        return baseCoord + aligned;
    }

    internal static (long MinX, long MinY, long MaxX, long MaxY) Box(ReadOnlySpan<Point2> ring)
    {
        long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
        foreach (Point2 p in ring)
        {
            minX = Math.Min(minX, p.X);
            minY = Math.Min(minY, p.Y);
            maxX = Math.Max(maxX, p.X);
            maxY = Math.Max(maxY, p.Y);
        }

        return (minX, minY, maxX, maxY);
    }
}
