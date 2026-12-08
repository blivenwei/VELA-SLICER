using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Infill.Lightning;

/// <summary>闪电树的尺寸参数（nm）。</summary>
internal readonly record struct LightningParameters(long Radius, long WallRadius, long Prune, long Straighten);

/// <summary>
/// 一个实例的闪电树〔照 Lix Generator.cpp，读码后自写〕：
/// 自上而下逐层求悬空区（本层填充区内缩墙距后减去上一层填充区），生长新树、接回上一层传下来的树，再把本层的树修剪、拉直后传到下一层。
/// 坐标为实例中心系（原版的物体坐标系：点哈希、采样网格对齐都依赖它），输入输出由调用方平移。
/// </summary>
internal sealed class LightningGenerator
{
    private readonly LightningLayer[] _layers;

    /// <param name="outlines">各层（自下而上）填充区的环：本实例全部区域的内部稀疏面（经桥两端加宽后），按区域序、面序，外环后接其孔。</param>
    public LightningGenerator(InfillGeometry geo, IReadOnlyList<List<Point2[]>> outlines, LightningParameters p, in LightningCrossing crossing, CancellationToken ct)
    {
        int n = outlines.Count;
        _layers = new LightningLayer[n];
        for (int i = 0; i < n; i++)
        {
            _layers[i] = new LightningLayer();
        }

        if (n == 0)
        {
            return;
        }

        // 悬空区：自上而下，本层填充区内缩墙距（miter）后减去上一层填充区。
        var overhangs = new List<Point2[]>[n];
        List<Point2[]> above = [];
        for (int i = n - 1; i >= 0; i--)
        {
            ct.ThrowIfCancellationRequested();
            PolygonSet here = geo.OffsetRingsMiter(outlines[i], -p.WallRadius);
            overhangs[i] = InfillGeometry.Rings(geo.Diff(here, geo.UnionRings(above)));
            above = outlines[i];
        }

        Grow(geo, outlines, overhangs, p, crossing, ct);
    }

    /// <summary>
    /// 支撑用的闪电树（经典树 lightning 基体）〔照 Lix Generator.cpp generateTreesforSupport〕：
    /// 各层轮廓与悬空区由调用方给出，逐层生长与填充用的树相同。
    /// </summary>
    public LightningGenerator(InfillGeometry geo, IReadOnlyList<List<Point2[]>> outlines, IReadOnlyList<List<Point2[]>> overhangs, LightningParameters p, in LightningCrossing crossing, CancellationToken ct)
    {
        int n = outlines.Count;
        _layers = new LightningLayer[n];
        for (int i = 0; i < n; i++)
        {
            _layers[i] = new LightningLayer();
        }

        if (n == 0)
        {
            return;
        }

        Grow(geo, outlines, overhangs, p, crossing, ct);
    }

    private void Grow(InfillGeometry geo, IReadOnlyList<List<Point2[]>> outlines, IReadOnlyList<List<Point2[]>> overhangs, LightningParameters p, in LightningCrossing crossing, CancellationToken ct)
    {
        int n = outlines.Count;
        int top = n - 1;
        LightningBox topBox = LightningBox.Of(outlines[top]).Inflated(100);
        var grid = new LightningGrid(topBox);
        grid.Create(outlines[top]);
        for (int i = top; i >= 0; i--)
        {
            ct.ThrowIfCancellationRequested();
            LightningLayer layer = _layers[i];
            List<Point2[]> current = outlines[i];
            LightningBox box = LightningBox.Of(current);
            var reconnect = new List<LightningNode>(layer.Roots);
            layer.GenerateNewTrees(geo, overhangs[i], current, box, grid, p.Radius, p.WallRadius, ct);
            layer.ReconnectRoots(reconnect, current, box, grid, p.Radius, p.WallRadius, crossing);
            if (i == 0)
            {
                break;
            }

            List<Point2[]> below = outlines[i - 1];
            LightningBox belowBox = LightningBox.Of(below).Inflated(100);
            if (grid.Bounds.Defined)
            {
                belowBox.Merge(grid.Bounds);
            }

            if (layer.Roots.Count > 0)
            {
                belowBox.Merge(layer.Extents().Inflated(100));
            }

            grid.SetBounds(belowBox);
            grid.Create(below);
            List<LightningNode> lower = _layers[i - 1].Roots;
            foreach (LightningNode tree in layer.Roots)
            {
                tree.PropagateTo(lower, below, grid, p.Prune, p.Straighten, LightningGrid.Cell / 2, crossing);
            }
        }
    }

    public int LayerCount => _layers.Length;

    /// <summary>第 <paramref name="index"/> 层（自下而上，即内部桥判定的层序）。</summary>
    public LightningLayer Layer(int index) => _layers[index];
}
