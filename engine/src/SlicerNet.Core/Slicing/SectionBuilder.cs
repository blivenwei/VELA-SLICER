using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Slicing;

internal static class SectionBuilder
{
    public static PolygonSet Build(RawRing[] rings, SlicingMode mode, IRegionBoolean boolean)
    {
        if (rings.Length == 0)
        {
            return PolygonSet.Empty;
        }

        var trusted = new List<Point2[]>();
        var untrusted = new List<Point2[]>();
        foreach (RawRing r in rings)
        {
            (r.Trusted ? trusted : untrusted).Add(r.Points);
        }

        switch (mode)
        {
            case SlicingMode.EvenOdd:
                trusted.AddRange(untrusted);
                return boolean.Combine(BooleanKind.Union, trusted, FillRule.EvenOdd, [], FillRule.EvenOdd);
            case SlicingMode.CloseHoles:
                // 原版 close_holes 即 Positive：各环转逆时针后按非零规则求并，孔全部填实〔照 Lix PrintObjectSlice.cpp、TriangleMeshSlicer.cpp〕。
                return PositiveUnion(trusted, untrusted, boolean);
            case SlicingMode.PositiveLargestContour:
                return LargestContour(PositiveUnion(trusted, untrusted, boolean));
            default:
                return boolean.Combine(BooleanKind.Union, trusted, FillRule.NonZero, untrusted, FillRule.EvenOdd);
        }
    }

    private static PolygonSet PositiveUnion(List<Point2[]> trusted, List<Point2[]> untrusted, IRegionBoolean boolean)
    {
        var all = new List<Point2[]>(trusted.Count + untrusted.Count);
        foreach (Point2[] ring in (IEnumerable<Point2[]>)[.. trusted, .. untrusted])
        {
            if (Predicates.SignedArea2(ring) < 0)
            {
                var r = (Point2[])ring.Clone();
                Array.Reverse(r);
                all.Add(r);
            }
            else
            {
                all.Add(ring);
            }
        }

        return boolean.Combine(BooleanKind.Union, all, FillRule.NonZero, [], FillRule.NonZero);
    }

    /// <summary>只留外轮廓面积最大的一块（原版 keep_largest_contour_only：面积相同取先遇到者）。</summary>
    private static PolygonSet LargestContour(PolygonSet set)
    {
        if (set.Count <= 1)
        {
            return set;
        }

        int best = 0;
        Int128 bestArea = Int128.Abs(Predicates.SignedArea2(set[0].Outer));
        for (int i = 1; i < set.Count; i++)
        {
            Int128 a = Int128.Abs(Predicates.SignedArea2(set[i].Outer));
            if (a > bestArea)
            {
                best = i;
                bestArea = a;
            }
        }

        return PolygonSet.Create([set[best]]);
    }

    public static Int128 RawArea2(RawRing[] rings)
    {
        Int128 sum = Int128.Zero;
        foreach (RawRing r in rings)
        {
            sum += Predicates.SignedArea2(r.Points);
        }

        return sum;
    }
}
