using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Paths;

namespace SlicerNet.Core.Support;

/// <summary>
/// 两份 P6s 输出是否逐项相同（续切先用的核对）：各层、各区域、各路径单元、各路径的全部属性逐项比较，几何逐环逐点比较（存储次序即下游读到的次序）。不认识的复杂属性任一方非空即判不同——
/// 只许把相同判成不同（否决后照常重算），不许把不同判成相同。新增属性须在这里与测试 <c>SupportPlanEqualityTests</c> 的名单里同时加上。
/// </summary>
internal static class SupportPlanEquality
{
    /// <summary>两份输出相同（都是 <see cref="SupportPlan"/> 且逐项相同）。</summary>
    internal static bool Same(object a, object b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        if (a is not SupportPlan x || b is not SupportPlan y)
        {
            return false;
        }

        if (x.InterfaceNotForBody != y.InterfaceNotForBody || x.ConfiguredInterfaceFilament != y.ConfiguredInterfaceFilament
            || x.ConfiguredBasePick != y.ConfiguredBasePick || x.Generator != y.Generator
            || !SameRestriction(x.ConfiguredRestriction, y.ConfiguredRestriction) || !SameHeads(x.ConfiguredSmallByHead, y.ConfiguredSmallByHead)
            || !SameMap(x.ObjectGenerators, y.ObjectGenerators, static (p, q) => p == q)
            || !SameMap(x.ObjectInterfaceRules, y.ObjectInterfaceRules, SameRule)
            || !SameList(x.OrganicTreeGroups, y.OrganicTreeGroups, static (p, q) => p == q)
            || x.CrossSupportOverlap != y.CrossSupportOverlap)
        {
            return false;
        }

        ReadOnlySpan<InstanceSupport> xi = x.Instances, yi = y.Instances;
        if (xi.Length != yi.Length)
        {
            return false;
        }

        for (int i = 0; i < xi.Length; i++)
        {
            if (!SameInstance(xi[i], yi[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SameInstance(InstanceSupport a, InstanceSupport b) =>
        a.ObjectIndex == b.ObjectIndex && a.Instance == b.Instance && SameList(a.Layers, b.Layers, SameLayer);

    private static bool SameLayer(SupportLayer a, SupportLayer b) =>
        a.ObjectLayer == b.ObjectLayer && a.PrintZNm == b.PrintZNm && a.ThicknessNm == b.ThicknessNm
        && a.ContactOnlyBottomNm == b.ContactOnlyBottomNm && a.InterfaceSeed == b.InterfaceSeed && a.SeedOnlyLayersBefore == b.SeedOnlyLayersBefore
        && SamePolygons(a.IronArea, b.IronArea) && SameList(a.Areas, b.Areas, SameArea) && SameList(a.Units, b.Units, SameUnit)
        && SameList(a.BambuLightning, b.BambuLightning, static (x, y) => x.AsSpan().SequenceEqual(y));

    private static bool SameArea(SupportArea a, SupportArea b) =>
        a.Use == b.Use && a.Filament == b.Filament && a.Bridging == b.Bridging && a.HeightNm == b.HeightNm && a.Raft == b.Raft
        && a.TransitionUp == b.TransitionUp && a.OutsideIslands == b.OutsideIslands
        && SamePolygons(a.Region, b.Region) && SamePolygons(a.FillKeepout, b.FillKeepout)
        && SameList(a.ContactLoops, b.ContactLoops, static (p, q) => p.AsSpan().SequenceEqual(q))
        && SameList(a.Overlaps, b.Overlaps, static (p, q) => p.PrintZNm == q.PrintZNm && SamePolygons(p.Region, q.Region));

    private static bool SameUnit(SupportPathUnit a, SupportPathUnit b) =>
        a.Kind == b.Kind && a.Use == b.Use && a.Filament == b.Filament && a.LoopClipNm == b.LoopClipNm && a.PreChained == b.PreChained
        && a.ItemHeightNm == b.ItemHeightNm && SameList(a.Paths, b.Paths, SamePath);

    /// <summary>路径的全部属性（<see cref="ExtrusionPath"/>）；只在个别阶段填的复杂属性任一方非空即判不同。</summary>
    internal static bool SamePath(ExtrusionPath a, ExtrusionPath b) =>
        a.Points.SequenceEqual(b.Points) && a.Closed == b.Closed && a.WidthNm == b.WidthNm && a.HeightNm == b.HeightNm && a.Role == b.Role
        && a.FirstLayer == b.FirstLayer && a.Attributes == b.Attributes && a.Source == b.Source
        && Nullable.Equals(a.SmallSupportSpeedMmS, b.SmallSupportSpeedMmS) && a.VariableWidth == b.VariableWidth && a.SmallPerimeter == b.SmallPerimeter
        && Nullable.Equals(a.SubLayerFlowRatio, b.SubLayerFlowRatio) && a.SpiralGapNm == b.SpiralGapNm && a.NoExtrusion == b.NoExtrusion
        && Nullable.Equals(a.LoopEnd, b.LoopEnd) && Nullable.Equals(a.BeforeExternal, b.BeforeExternal) && Nullable.Equals(a.LocalZOriginal, b.LocalZOriginal)
        && Equals(a.Slope, b.Slope)
        && SameSeq(a.OverhangSegments, b.OverhangSegments) && SameSeq(a.SpiralRingFlags, b.SpiralRingFlags)
        && SameArray(a.ScarfWipe, b.ScarfWipe) && SameArray(a.WipeTrail, b.WipeTrail) && SameArray(a.SpiralRing, b.SpiralRing)
        && SameArray(a.SpiralRingZNm, b.SpiralRingZNm) && SameArray(a.ContourZNm, b.ContourZNm)
        && SameOptionalPolygons(a.LowerOutline, b.LowerOutline)
        && a.CurledBelow is null && b.CurledBelow is null && a.Arcs is null && b.Arcs is null
        && a.FillTag is null && b.FillTag is null && a.WipeSupport is null && b.WipeSupport is null;

    private static bool SameRule(SupportInterfaceRule a, SupportInterfaceRule b) =>
        a.NotForBody == b.NotForBody && a.InterfaceFilament == b.InterfaceFilament && a.BasePick == b.BasePick
        && SameRestriction(a.Restriction, b.Restriction) && SameHeads(a.SmallByHead, b.SmallByHead);

    private static bool SameRestriction(SupportRestriction? a, SupportRestriction? b) =>
        ReferenceEquals(a, b) || (a is not null && b is not null && a.SameAs(b));

    private static bool SameHeads(SmallSupportHeads? a, SmallSupportHeads? b) =>
        ReferenceEquals(a, b) || (a is not null && b is not null && a.BaseHead == b.BaseHead && a.InterfaceHead == b.InterfaceHead
            && a.LengthNm.AsSpan().SequenceEqual(b.LengthNm) && a.BaseMmS.AsSpan().SequenceEqual(b.BaseMmS) && a.InterfaceMmS.AsSpan().SequenceEqual(b.InterfaceMmS));

    /// <summary>几何逐多边形、逐环、逐点相同（存储次序）。</summary>
    internal static bool SamePolygons(PolygonSet a, PolygonSet b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        if (a.Count != b.Count)
        {
            return false;
        }

        for (int i = 0; i < a.Count; i++)
        {
            Polygon p = a[i], q = b[i];
            if (p.HoleCount != q.HoleCount || !p.Outer.SequenceEqual(q.Outer))
            {
                return false;
            }

            for (int h = 0; h < p.HoleCount; h++)
            {
                if (!p.Hole(h).SequenceEqual(q.Hole(h)))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool SameOptionalPolygons(PolygonSet? a, PolygonSet? b) =>
        ReferenceEquals(a, b) || (a is not null && b is not null && SamePolygons(a, b));

    private static bool SameArray<T>(T[]? a, T[]? b)
        where T : IEquatable<T> =>
        ReferenceEquals(a, b) || (a is not null && b is not null && a.AsSpan().SequenceEqual(b));

    private static bool SameSeq(IReadOnlyList<bool>? a, IReadOnlyList<bool>? b) =>
        ReferenceEquals(a, b) || (a is not null && b is not null && SameList(a, b, static (p, q) => p == q));

    private static bool SameList<T>(IReadOnlyList<T> a, IReadOnlyList<T> b, Func<T, T, bool> same)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        if (a.Count != b.Count)
        {
            return false;
        }

        for (int i = 0; i < a.Count; i++)
        {
            if (!same(a[i], b[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SameMap<T>(IReadOnlyDictionary<int, T> a, IReadOnlyDictionary<int, T> b, Func<T, T, bool> same)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        if (a.Count != b.Count)
        {
            return false;
        }

        foreach (KeyValuePair<int, T> kv in a)
        {
            if (!b.TryGetValue(kv.Key, out T? other) || !same(kv.Value, other))
            {
                return false;
            }
        }

        return true;
    }
}
