using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Text;

/// <summary>多组形状的合并与平移〔Lix：Emboss.cpp 的 union_with_delta（两个重载）、translate、get_extents、center〕。</summary>
internal static class EmbossUnion
{
    /// <summary>各组外扩 δ 后求并，再内缩 δ，最后 heal_expolygons。外扩 / 内缩为 offset_ex（斜接、斜接限 3）。</summary>
    public static HealedExPolygons UnionWithDelta(IReadOnlyList<ExPolygonsWithId> shapes, float delta, uint maxHealIteration)
    {
        ArgumentNullException.ThrowIfNull(shapes);
        var expolygons = new List<ExPolygon>();
        foreach (ExPolygonsWithId shape in shapes)
        {
            if (shape.Expoly.Count == 0)
            {
                continue;
            }

            expolygons.AddRange(EmbossClipper.OffsetEx(shape.Expoly, delta));
        }

        List<ExPolygon> result = EmbossClipper.UnionEx(expolygons);
        result = EmbossClipper.OffsetEx(result, -delta);
        bool isHealed = EmbossHeal.HealExPolygons(result, maxHealIteration);
        return new HealedExPolygons(result, isHealed);
    }

    /// <summary>
    /// <paramref name="finalShape"/> 为原版 <c>shape.final_shape</c> 缓存——已有结果时直接返回；
    /// 否则按 <paramref name="shapesWithIds"/>（<c>shape.shapes_with_ids</c>）计算并写回缓存，任一组未修复时整体标为未修复。
    /// </summary>
    public static List<ExPolygon> UnionWithDelta(IReadOnlyList<ExPolygonsWithId> shapesWithIds, HealedExPolygons finalShape, float delta, uint maxHealIteration)
    {
        ArgumentNullException.ThrowIfNull(shapesWithIds);
        ArgumentNullException.ThrowIfNull(finalShape);
        if (finalShape.Expolygons.Count != 0)
        {
            return finalShape.Expolygons;
        }

        HealedExPolygons computed = UnionWithDelta(shapesWithIds, delta, maxHealIteration);
        finalShape.Expolygons = computed.Expolygons;
        finalShape.IsHealed = computed.IsHealed;
        foreach (ExPolygonsWithId e in shapesWithIds)
        {
            if (!e.IsHealed)
            {
                finalShape.IsHealed = false;
            }
        }

        return finalShape.Expolygons;
    }

    public static void Translate(IReadOnlyList<ExPolygonsWithId> expolygonsWithIds, Point2 p)
    {
        ArgumentNullException.ThrowIfNull(expolygonsWithIds);
        foreach (ExPolygonsWithId e in expolygonsWithIds)
        {
            Translate(e.Expoly, p);
        }
    }

    public static void Translate(List<ExPolygon> expolygons, Point2 p)
    {
        ArgumentNullException.ThrowIfNull(expolygons);
        foreach (ExPolygon e in expolygons)
        {
            TranslateRing(e.Contour, p);
            foreach (List<Point2> h in e.Holes)
            {
                TranslateRing(h, p);
            }
        }
    }

    /// <summary>合并各组的框（只合并已定义的）。</summary>
    public static EmbossBoundingBox GetExtents(IReadOnlyList<ExPolygonsWithId> expolygonsWithIds)
    {
        ArgumentNullException.ThrowIfNull(expolygonsWithIds);
        var bb = default(EmbossBoundingBox);
        foreach (ExPolygonsWithId e in expolygonsWithIds)
        {
            bb.Merge(EmbossGeometry.GetExtents(e.Expoly));
        }

        return bb;
    }

    public static void Center(IReadOnlyList<ExPolygonsWithId> e)
    {
        Point2 c = GetExtents(e).Center;
        Translate(e, new Point2(-c.X, -c.Y));
    }

    private static void TranslateRing(List<Point2> ring, Point2 p)
    {
        for (int i = 0; i < ring.Count; i++)
        {
            ring[i] = new Point2(ring[i].X + p.X, ring[i].Y + p.Y);
        }
    }
}
