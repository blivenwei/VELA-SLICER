using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo.Region;

namespace SlicerNet.Core.Geo;

/// <summary>孔洞树的节点：规范形式的环、深度与按 <see cref="Canonical.CompareRings"/> 排序的子节点。偶数深度为外轮廓（逆时针），奇数深度为孔（顺时针）。不可变。</summary>
public sealed class PolygonTreeNode
{
    private readonly Point2[] _ring;
    private readonly PolygonTreeNode[] _children;

    internal PolygonTreeNode(Point2[] ring, int depth, PolygonTreeNode[] children, Int128 area2)
    {
        _ring = ring;
        Depth = depth;
        _children = children;
        Area2 = area2;
    }

    public ReadOnlySpan<Point2> Ring => _ring;

    public int Depth { get; }

    public bool IsHole => (Depth & 1) == 1;

    public IReadOnlyList<PolygonTreeNode> Children => _children;

    /// <summary>环自身的二倍带符号面积（精确，不减子节点；nm²）。只对 GEO、测试与验收工具可见。</summary>
    internal Int128 Area2 { get; }

    internal Point2[] RingArray => _ring;
}

/// <summary>孔洞树：根 → 外轮廓 → 孔 → 岛 → …，层层交替。同层子节点按规范序排序。不可变。与 <see cref="PolygonSet"/> 互转是纯函数。</summary>
public sealed class PolygonTree
{
    private readonly PolygonTreeNode[] _roots;

    internal PolygonTree(PolygonTreeNode[] roots) => _roots = roots;

    public static PolygonTree Empty { get; } = new([]);

    /// <summary>根的直接子节点（全部是外轮廓）。</summary>
    public IReadOnlyList<PolygonTreeNode> Roots => _roots;

    /// <summary>由规范集合重建孔洞树：对集合内全部环用精确谓词重跑建树。</summary>
    public static PolygonTree Build(PolygonSet set)
    {
        ArgumentNullException.ThrowIfNull(set);
        var rings = new RingBuffer();
        for (int i = 0; i < set.Count; i++)
        {
            Polygon p = set[i];
            rings.AddRing(p.Outer);
            for (int h = 0; h < p.HoleCount; h++)
            {
                rings.AddRing(p.Hole(h));
            }
        }

        var builder = new HoleTreeBuilder();
        _ = builder.Build(rings, CancellationToken.None);
        var arrays = new Point2[rings.RingCount][];
        for (int r = 0; r < arrays.Length; r++)
        {
            arrays[r] = rings.Ring(r).ToArray();
        }

        return FromStructure(arrays, builder.Parent, builder.Depth, builder.Area2);
    }

    /// <summary>展平为多边形集合：偶数深度节点加其子孔为一个多边形，岛是独立的多边形。</summary>
    public PolygonSet ToPolygonSet()
    {
        var polygons = new List<Polygon>();
        var stack = new Stack<PolygonTreeNode>();
        foreach (PolygonTreeNode root in _roots)
        {
            stack.Push(root);
        }

        while (stack.Count > 0)
        {
            PolygonTreeNode outer = stack.Pop();
            var holes = new Point2[outer.Children.Count][];
            for (int h = 0; h < holes.Length; h++)
            {
                PolygonTreeNode hole = outer.Children[h];
                holes[h] = hole.RingArray;
                foreach (PolygonTreeNode island in hole.Children)
                {
                    stack.Push(island);
                }
            }

            polygons.Add(Polygon.CreateTrusted(outer.RingArray, holes));
        }

        Polygon[] sorted = [.. polygons];
        StableSort.Sort(sorted, Comparer<Polygon>.Create(Polygon.Compare));
        return PolygonSet.CreateTrusted(sorted, null);
    }

    /// <summary>由规范环与父子关系构造（管线 P6 与 <see cref="Build"/> 共用）。</summary>
    internal static PolygonTree FromStructure(Point2[][] rings, ReadOnlySpan<int> parentSpan, ReadOnlySpan<int> depthSpan, ReadOnlySpan<Int128> areaSpan)
    {
        int[] parent = parentSpan[..rings.Length].ToArray();
        int[] depth = depthSpan[..rings.Length].ToArray();
        Int128[] area2 = areaSpan[..rings.Length].ToArray();
        int n = rings.Length;
        var childLists = new List<int>?[n];
        var roots = new List<int>();
        for (int r = 0; r < n; r++)
        {
            int p = parent[r];
            if (p < 0)
            {
                roots.Add(r);
            }
            else
            {
                (childLists[p] ??= new List<int>()).Add(r);
            }
        }

        var nodes = new PolygonTreeNode?[n];
        PolygonTreeNode Make(int r)
        {
            if (nodes[r] is { } done)
            {
                return done;
            }

            List<int> kids = childLists[r] ?? [];
            var children = new PolygonTreeNode[kids.Count];
            for (int k = 0; k < children.Length; k++)
            {
                children[k] = Make(kids[k]);
            }

            StableSort.Sort(children, NodeComparer.Instance);
            return nodes[r] = new PolygonTreeNode(rings[r], depth[r], children, area2[r]);
        }

        var rootNodes = new PolygonTreeNode[roots.Count];
        for (int k = 0; k < rootNodes.Length; k++)
        {
            rootNodes[k] = Make(roots[k]);
        }

        StableSort.Sort(rootNodes, NodeComparer.Instance);
        return new PolygonTree(rootNodes);
    }

    private sealed class NodeComparer : IComparer<PolygonTreeNode>
    {
        public static NodeComparer Instance { get; } = new();

        public int Compare(PolygonTreeNode? x, PolygonTreeNode? y) => Canonical.CompareRings(x!.Ring, y!.Ring);
    }
}
