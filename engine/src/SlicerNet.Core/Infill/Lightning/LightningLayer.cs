using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Infill.Lightning;

/// <summary>
/// 闪电的一层〔照 Lix Lightning/Layer.cpp，读码后自写〕：本层的树根表；
/// 按距离场依次为待支撑点找落地处（边界最近点，或离边界够远时更近的树节点）并接上，再把上一层传下来的树接回边界或别的树。
/// </summary>
internal sealed class LightningLayer
{
    public List<LightningNode> Roots { get; } = [];

    /// <summary>落地处：树节点或边界点。</summary>
    private readonly record struct Ground(LightningNode? Node, Point2 Boundary)
    {
        public Point2 P => Node?.P ?? Boundary;
    }

    private sealed class NodeGrid(LightningBox outlineBounds)
    {
        private readonly Dictionary<(long, long), List<LightningNode>> _cells = [];

        public (long X, long Y) Key(Point2 p) => ((p.X - outlineBounds.MinX) / LightningGrid.Cell, (p.Y - outlineBounds.MinY) / LightningGrid.Cell);

        public void Add(LightningNode n)
        {
            (long, long) k = Key(n.P);
            if (!_cells.TryGetValue(k, out List<LightningNode>? list))
            {
                list = [];
                _cells[k] = list;
            }

            list.Add(n);
        }

        public List<LightningNode>? At(long x, long y) => _cells.TryGetValue((x, y), out List<LightningNode>? list) ? list : null;
    }

    private NodeGrid FillLocator(LightningBox outlineBounds)
    {
        var grid = new NodeGrid(outlineBounds);
        foreach (LightningNode root in Roots)
        {
            root.VisitNodes(grid.Add);
        }

        return grid;
    }

    public void GenerateNewTrees(
        InfillGeometry geo, IReadOnlyList<Point2[]> overhang, IReadOnlyList<Point2[]> outlines, LightningBox outlineBounds, LightningGrid grid, long radius, long wallRadius, CancellationToken ct)
    {
        var field = new SupportField(geo, radius, outlineBounds, overhang);
        ct.ThrowIfCancellationRequested();
        NodeGrid locator = FillLocator(outlineBounds);
        int index = 0;
        while (field.TryNext(ref index, out Point2 unsupported))
        {
            ct.ThrowIfCancellationRequested();
            Ground ground = BestGround(unsupported, outlines, grid, radius, wallRadius, locator, null);
            LightningNode child;
            if (ground.Node is null)
            {
                var root = new LightningNode(ground.Boundary, ground.Boundary);
                child = root.AddChild(unsupported);
                Roots.Add(root);
                locator.Add(child);
                locator.Add(root);
            }
            else
            {
                child = ground.Node.AddChild(unsupported);
                locator.Add(child);
            }

            field.Update(ground.P, unsupported);
        }
    }

    /// <summary>
    /// 最佳落地处：先取轮廓（点数 &gt; 2 的环，边按 前一点→本点、环序扫描，严格更近才换）上的最近点；
    /// 离边界不小于 <paramref name="wallRadius"/> 时在其周围格中找加权距离严格更小、不是排除树及其后代、连线不撞轮廓的树节点（格按行优先、格内按加入次序）。
    /// </summary>
    private static Ground BestGround(
        Point2 unsupported, IReadOnlyList<Point2[]> outlines, LightningGrid grid, long radius, long wallRadius, NodeGrid locator, LightningNode? exclude)
    {
        Point2 nodeLocation = default;
        double d2 = double.MaxValue;
        foreach (Point2[] ring in outlines)
        {
            if (ring.Length <= 2)
            {
                continue;
            }

            Point2 prev = ring[^1];
            foreach (Point2 p in ring)
            {
                double d = LightningSupport.SegmentDistance2(unsupported, prev, p, out Point2 closest);
                if (d < d2)
                {
                    d2 = d;
                    nodeLocation = closest;
                }

                prev = p;
            }
        }

        long within = LightningSupport.Norm(nodeLocation.X - unsupported.X, nodeLocation.Y - unsupported.Y);
        long current = within;
        LightningNode? best = null;
        if (current >= wallRadius)
        {
            long search = Math.Min(current, within);
            (long minX, long minY) = locator.Key(new Point2(unsupported.X - search, unsupported.Y - search));
            (long maxX, long maxY) = locator.Key(new Point2(unsupported.X + search + LightningGrid.Cell, unsupported.Y + search + LightningGrid.Cell));
            for (long gy = minY; gy < maxY; gy++)
            {
                for (long gx = minX; gx < maxX; gx++)
                {
                    List<LightningNode>? cell = locator.At(gx, gy);
                    if (cell is null)
                    {
                        continue;
                    }

                    foreach (LightningNode cand in cell)
                    {
                        if (ReferenceEquals(cand, exclude) || (exclude is not null && exclude.HasOffspring(cand)) || grid.Collides(unsupported, cand.P))
                        {
                            continue;
                        }

                        long d = cand.WeightedDistance(unsupported, radius);
                        if (d < current)
                        {
                            current = d;
                            best = cand;
                        }
                    }
                }
            }
        }

        return new Ground(best, nodeLocation);
    }

    /// <summary>
    /// 把上一层传下来的树接回：有上次落地点且不在根上时，先试根→落地点连线上离落地点不到两格的穿越点，有则在那里加新根；
    /// 否则找落地处（墙距减 100 nm，排除本树）：边界点即在该处加新根，接到本树离它最近的节点（该节点换根）；树节点则把本树最近的节点换根后接上去，本树从根表去掉（末根补位）。
    /// </summary>
    public void ReconnectRoots(
        List<LightningNode> reconnect, IReadOnlyList<Point2[]> outlines, LightningBox outlineBounds, LightningGrid grid, long radius, long wallRadius, in LightningCrossing crossing)
    {
        NodeGrid locator = FillLocator(outlineBounds);
        foreach (LightningNode root in reconnect)
        {
            int at = Roots.FindIndex(r => ReferenceEquals(r, root));
            if (root.LastGround is { } groundLoc && groundLoc != root.P && crossing.Find(grid, root.P, groundLoc, out Point2 newRootPt))
            {
                var newRoot = new LightningNode(newRootPt, newRootPt);
                root.AddChild(newRoot);
                newRoot.Reroot();
                locator.Add(newRoot);
                Roots[at] = newRoot;
                continue;
            }

            Ground ground = BestGround(root.P, outlines, grid, radius, wallRadius - 100, locator, root);
            if (ground.Node is null)
            {
                if (ground.Boundary == root.P)
                {
                    continue; // 已在边界上
                }

                var newRoot = new LightningNode(ground.Boundary, ground.Boundary);
                LightningNode attach = root.ClosestNode(newRoot.P);
                attach.Reroot();
                newRoot.AddChild(attach);
                locator.Add(newRoot);
                Roots[at] = newRoot;
            }
            else
            {
                LightningNode attach = root.ClosestNode(ground.Node.P);
                attach.Reroot();
                ground.Node.AddChild(attach);
                Roots[at] = Roots[^1];
                Roots.RemoveAt(Roots.Count - 1);
            }
        }
    }

    /// <summary>本层全部树转折线（每棵树分叉端收回 <paramref name="overlap"/>），再裁到 <paramref name="limit"/> 内。</summary>
    public List<Point2[]> ToLines(InfillGeometry geo, PolygonSet limit, long overlap)
    {
        if (Roots.Count == 0)
        {
            return [];
        }

        var lines = new List<List<Point2>>();
        foreach (LightningNode root in Roots)
        {
            root.ConvertToPolylines(lines, overlap);
        }

        var arr = new List<Point2[]>(lines.Count);
        foreach (List<Point2> l in lines)
        {
            arr.Add([.. l]);
        }

        return geo.ClipLinesInside(arr, limit);
    }

    /// <summary>全部树的包围盒。</summary>
    public LightningBox Extents()
    {
        var box = default(LightningBox);
        foreach (LightningNode root in Roots)
        {
            root.MergeExtents(ref box);
        }

        return box;
    }
}
