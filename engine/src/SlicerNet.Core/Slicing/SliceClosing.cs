using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Region.Clipper;
using C1 = SlicerNet.Core.Geo.Region.Clipper.Clipper1;

namespace SlicerNet.Core.Slicing;

/// <summary>
/// 截面闭运算走 Clipper1 兼容通道：照原版 <c>make_expolygons</c> 的
/// <c>offset2_ex(union_ex(loops), +r, −r)</c>〔Lix TriangleMeshSlicer.cpp、ClipperUtils.cpp〕，
/// miter 限 3，偏置量为单精度。输入为本引擎已求并的截面（规范集合，同原版 <c>union_ex</c> 的结果），结果转规范集合。
/// </summary>
internal static class SliceClosing
{
    private const double MiterLimit = Clipper1Ops.DefaultMiterLimit;

    internal static PolygonSet Close(PolygonSet section, long radiusNm)
    {
        var islands = new List<Polygon>(section.Count);
        for (int i = 0; i < section.Count; i++)
        {
            islands.Add(section[i]);
        }

        List<(Point2[] Outer, Point2[][] Holes)> closed = Offset2Ex(islands, (float)radiusNm, -(float)radiusNm);
        return closed.Count == 0 ? PolygonSet.Empty : PolygonSet.Create(closed);
    }

    /// <summary>
    /// 原版 <c>offset2_ex(const ExPolygons&amp;, δ₁, δ₂)</c>：各多边形按 δ₁ 偏置（δ₁ &gt; 0 且多于一块时求并），再按 δ₂ 对路径表偏置（正为外扩、负为内缩）取孔洞树。
    /// </summary>
    private static List<(Point2[] Outer, Point2[][] Holes)> Offset2Ex(List<Polygon> islands, float delta1, float delta2)
    {
        if (islands.Count == 0)
        {
            return [];
        }

        (List<List<C1.IntPoint>> raw, int collected) = Clipper1Ops.OffsetExRaw(PolygonSet.CreateTrusted([.. islands], null), delta1, JoinKind.Miter, MiterLimit, 0);
        if (collected > 1 && delta1 > 0)
        {
            raw = Clipper1Ops.Union(raw);
        }

        if (raw.Count == 0)
        {
            return [];
        }

        IReadOnlyList<C1.PolyNode> top = delta2 > 0
            ? Clipper1Ops.ExpandTree(raw, delta2, C1.JoinType.jtMiter, MiterLimit).Childs
            : Clipper1Ops.ShrinkTree(raw, -delta2, C1.JoinType.jtMiter, MiterLimit);
        return Raw(top);
    }

    /// <summary>
    /// 孔洞树转原始带孔多边形（外轮廓按前序，孔为其子节点，孔下的外轮廓递归在后，同 <see cref="Clipper1Ops.FromTree"/> 的次序），不构造规范集合。
    /// 原版求并不开 StrictlySimple，环可在顶点处自接触；规范集合要求简单环，出现自接触时把全部环以 StrictlySimple 重新求并，
    /// 只拆开接触处，不移动顶点。
    /// </summary>
    private static List<(Point2[] Outer, Point2[][] Holes)> Raw(IReadOnlyList<C1.PolyNode> top)
    {
        var list = new List<(Point2[] Outer, Point2[][] Holes)>();
        foreach (C1.PolyNode n in top)
        {
            AddNode(n, list);
        }

        foreach ((Point2[] outer, Point2[][] holes) in list)
        {
            if (SelfTouching(outer) || Array.Exists(holes, SelfTouching))
            {
                return StrictlySimple(list);
            }
        }

        return list;
    }

    private static void AddNode(C1.PolyNode node, List<(Point2[] Outer, Point2[][] Holes)> list)
    {
        int at = list.Count;
        list.Add(default);
        var holes = new Point2[node.ChildCount][];
        for (int i = 0; i < node.ChildCount; i++)
        {
            C1.PolyNode hole = node.Childs[i];
            holes[i] = Ring(hole.Contour);
            foreach (C1.PolyNode inner in hole.Childs)
            {
                AddNode(inner, list);
            }
        }

        list[at] = (Ring(node.Contour), holes);
    }

    private static Point2[] Ring(List<C1.IntPoint> path)
    {
        var ring = new Point2[path.Count];
        for (int i = 0; i < ring.Length; i++)
        {
            ring[i] = new Point2(path[i].X, path[i].Y);
        }

        return ring;
    }

    private static bool SelfTouching(Point2[] ring)
    {
        var seen = new HashSet<Point2>(ring.Length);
        foreach (Point2 q in ring)
        {
            if (!seen.Add(q))
            {
                return true;
            }
        }

        return false;
    }

    private static List<(Point2[] Outer, Point2[][] Holes)> StrictlySimple(List<(Point2[] Outer, Point2[][] Holes)> list)
    {
        var paths = new List<List<C1.IntPoint>>();
        foreach ((Point2[] outer, Point2[][] holes) in list)
        {
            paths.Add(Clipper1Ops.ToPath(outer));
            foreach (Point2[] h in holes)
            {
                paths.Add(Clipper1Ops.ToPath(h));
            }
        }

        var c = new C1.Clipper { StrictlySimple = true };
        c.AddPaths(paths, C1.PolyType.ptSubject, true);
        var tree = new C1.PolyTree();
        c.Execute(C1.ClipType.ctUnion, tree, C1.PolyFillType.pftNonZero, C1.PolyFillType.pftNonZero);
        var result = new List<(Point2[] Outer, Point2[][] Holes)>();
        foreach (C1.PolyNode n in tree.Childs)
        {
            AddNode(n, result);
        }

        return result;
    }
}
