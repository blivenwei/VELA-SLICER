using System.Collections.Generic;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Support;

/// <summary>支撑在原版物体坐标系里算：原版支撑各阶段都在物体居中坐标里，向零截断与 Clipper 取整不具平移不变性，在任务坐标里算会出纳米差、再经尖端采样的整数边界与合并次序放大。
/// 入口把输入减去物体坐标原点（<see cref="Slicing.CentredSliceFrame"/> 的整数平移，经 <see cref="NormalSupport.OriginalFrame"/> 取），出口加回；整数平移是精确的。
/// </summary>
internal static class SupportObjectFrame
{
    /// <summary>任务坐标 → 物体坐标（减去 <paramref name="origin"/>）。</summary>
    internal static PolygonSet ToObject(PolygonSet s, Point2 origin) => OrganicSupport.Shift(s, -origin.X, -origin.Y);

    /// <summary>物体坐标 → 任务坐标（加上 <paramref name="origin"/>）。</summary>
    internal static PolygonSet ToTask(PolygonSet s, Point2 origin) => OrganicSupport.Shift(s, origin.X, origin.Y);

    internal static Point2 ToObject(Point2 p, Point2 origin) => new(p.X - origin.X, p.Y - origin.Y);

    internal static PolygonSet[] ToObject(IReadOnlyList<PolygonSet> s, Point2 origin)
    {
        var r = new PolygonSet[s.Count];
        for (int i = 0; i < r.Length; i++)
        {
            r[i] = ToObject(s[i], origin);
        }

        return r;
    }

    /// <summary>去桥用的区域数据（墙线、底桥填充面）。</summary>
    internal static BridgeRegion ToObject(BridgeRegion b, Point2 origin)
    {
        var perimeters = new List<Point2[]>(b.Perimeters.Count);
        foreach (Point2[] line in b.Perimeters)
        {
            var moved = new Point2[line.Length];
            for (int i = 0; i < line.Length; i++)
            {
                moved[i] = ToObject(line[i], origin);
            }

            perimeters.Add(moved);
        }

        return new BridgeRegion(perimeters, ToObject(b.BottomBridge, origin), b.FlowWidthNm);
    }

    /// <summary>阻断 / 增强体切片与竖直强制点。</summary>
    internal static SupportVolumeLayers ToObject(SupportVolumeLayers v, Point2 origin)
    {
        var points = new List<Point3>(v.VerticalEnforcerPoints.Count);
        foreach (Point3 p in v.VerticalEnforcerPoints)
        {
            points.Add(new Point3(p.X - origin.X, p.Y - origin.Y, p.Z));
        }

        return new SupportVolumeLayers(v.ObjectIndex, v.Instance, ToObject(v.Blockers, origin), ToObject(v.Enforcers, origin)) { VerticalEnforcerPoints = points };
    }

    /// <summary>组装 / 出线结果（区域与出线单元）物体坐标 → 任务坐标。</summary>
    internal static List<SupportLayer> ToTask(IReadOnlyList<SupportLayer> layers, Point2 origin)
    {
        var result = new List<SupportLayer>(layers.Count);
        foreach (SupportLayer l in layers)
        {
            var areas = new List<SupportArea>(l.Areas.Count);
            foreach (SupportArea a in l.Areas)
            {
                areas.Add(a with { Region = ToTask(a.Region, origin) });
            }

            var units = new List<SupportPathUnit>(l.Units.Count);
            foreach (SupportPathUnit u in l.Units)
            {
                units.Add(SupportToolpaths.Shift(u, origin.X, origin.Y));
            }

            result.Add(l with { Areas = areas, Units = units, IronArea = ToTask(l.IronArea, origin) });
        }

        return result;
    }
}
