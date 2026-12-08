using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Paths;

namespace SlicerNet.Core.Infill.Lightning;

/// <summary>
/// 一个实例的闪电树：P6 (0) 段建空对象挂到参数上，(B) 段内部桥候选收集后建树填入；正式稀疏从这里按层取树。
/// 实例因前段失败跳过时标为跳过，取树返回 null（作业在 (C) 段按原错误失败）。
/// </summary>
internal sealed class LightningSource
{
    private LightningGenerator? _generator;
    private Dictionary<long, int> _layerOfTop = [];
    private Point2 _origin;
    private volatile bool _ready;
    private volatile bool _skipped;

    /// <summary>填入生成器（层序与层顶的对应、实例中心系原点）。</summary>
    public void Set(LightningGenerator? generator, Dictionary<long, int> layerOfTop, Point2 origin)
    {
        _generator = generator;
        _layerOfTop = layerOfTop;
        _origin = origin;
        _ready = true;
    }

    public void Skip() => _skipped = true;

    public (LightningLayer? Layer, Point2 Origin)? Layer(long topNm)
    {
        if (_skipped)
        {
            return null;
        }

        if (!_ready)
        {
            throw new InvalidOperationException("internal error: lightning trees used before they were built (D-LTN-001 3.3)");
        }

        if (_generator is null || !_layerOfTop.TryGetValue(topNm, out int index))
        {
            return (null, _origin);
        }

        return (_generator.Layer(index), _origin);
    }
}

/// <summary>
/// 闪电的单块填充〔照 Lix FillLightning.cpp，读码后自写〕：本层树转折线（分叉端收回 s/2）裁到 A ⊖ s/2 的一个连通块；
/// 圆角照原版（<see cref="CornerSmoother"/>，伸长上限见 <see cref="Generate"/>）；多线时偏置复制；再裁一次；按锚长串接或沿边界连接（原版 chain_or_connect_infill）。
/// </summary>
internal static class LightningFill
{
    /// <param name="component">A ⊖ s/2 的一个连通块（世界坐标）。</param>
    /// <param name="rings">该连通块的环（不再简化，世界坐标），供连接沿边界走。</param>
    /// <param name="smoothFactor">圆角系数（0 不动）；<paramref name="spacingMm"/> 为原版单精度线距（mm），<paramref name="density"/> 为单精度密度，<paramref name="smoothTolerance"/> 为缩放后的 resolution。</param>
    public static List<Point2[]> Generate(
        InfillGeometry geo, LightningLayer layer, Point2 origin, PolygonSet component, List<Point2[]> rings, long sf, int multiline, long anchorNm, long anchorMaxNm, CancellationToken ct,
        double smoothFactor = 0, double smoothTolerance = 0, double spacingMm = 0, float density = 0)
    {
        ct.ThrowIfCancellationRequested();
        PolygonSet local = Shift(component, -origin.X, -origin.Y);
        List<Point2[]> lines = layer.ToLines(geo, local, sf / 2);
        if (lines.Count == 0)
        {
            return [];
        }

        // 分支转弯处圆角（回头弯不动），伸长限到两分支间距的一半；多线时限到印出宽度的一半（分支外轮廓合并不被拆开）
        // 〔照 Lix FillLightning.cpp〕。在实例中心系（原版物体坐标）中施加。
        if (CornerSmoother.Sanitize(smoothFactor) != 0)
        {
            double branchWidth = (spacingMm / 0.000001) * multiline;
            double branchSpacing = branchWidth / Math.Max((double)density, CornerSmoother.Epsilon);
            double maxReach = 0.5 * (multiline > 1 ? branchWidth : branchSpacing);
            CornerSmoother.SmoothPolylines(lines, smoothFactor, smoothTolerance, maxReach);
        }

        var world = new List<Point2[]>(lines.Count);
        foreach (Point2[] l in lines)
        {
            var w = new Point2[l.Length];
            for (int i = 0; i < l.Length; i++)
            {
                w[i] = new Point2(l[i].X + origin.X, l[i].Y + origin.Y);
            }

            world.Add(w);
        }

        world = MultilineFill.Apply(world, multiline, sf, ct);
        List<Point2[]> clipped = geo.ClipLinesInside(world, component);
        if (clipped.Count == 0)
        {
            return [];
        }

        // 原版 chain_or_connect_infill：锚长上限 < 0.05 mm（dont_connect）时只串接（一条线时原样），否则锚长截到上限后沿边界连接（一条线也连，两端可加锚）。
        return anchorMaxNm < 50_000
            ? (clipped.Count > 1 ? ShortestPath.ChainPolylines(clipped) : clipped)
            : BoundaryConnect.Connect(clipped, rings, sf, Math.Min(anchorNm, anchorMaxNm), anchorMaxNm, multiline);
    }

    private static PolygonSet Shift(PolygonSet s, long dx, long dy)
    {
        static Point2[] Move(ReadOnlySpan<Point2> ring, long dx, long dy)
        {
            var r = new Point2[ring.Length];
            for (int i = 0; i < ring.Length; i++)
            {
                r[i] = new Point2(ring[i].X + dx, ring[i].Y + dy);
            }

            return r;
        }

        var polys = new List<(Point2[], Point2[][])>(s.Count);
        for (int i = 0; i < s.Count; i++)
        {
            var holes = new Point2[s[i].HoleCount][];
            for (int h = 0; h < holes.Length; h++)
            {
                holes[h] = Move(s[i].Hole(h), dx, dy);
            }

            polys.Add((Move(s[i].Outer, dx, dy), holes));
        }

        return PolygonSet.Create(polys);
    }
}
