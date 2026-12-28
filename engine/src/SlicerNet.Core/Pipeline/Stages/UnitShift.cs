using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Infill;
using SlicerNet.Core.Model;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.Walls;

namespace SlicerNet.Core.Pipeline.Stages;

/// <summary>
/// 一个单元的 P3–P6 结果整体平移到相同对象的对应单元（D-PERF-011 2.3）：坐标加（dx, dy），区域描述换成副本的物体、实例、区域组，其余字段照抄。
/// 逐字段手写；漏抄新字段由测试按反射逐字段比对拦下。同一单元里共用的多边形集合平移后仍共用。
/// </summary>
internal sealed class UnitShift(long dx, long dy, ObjectIndex obj, InstanceIndex instance, RegionGroupId group)
{
    private readonly Dictionary<PolygonSet, PolygonSet> _moved = new(ReferenceEqualityComparer.Instance);

    internal SliceRawResult Move(SliceRawResult r) => new(
        Each(r.Parts, p => new PartSection(p.Part, p.Role, Move(p.Section))),
        r.MeshReport,
        r.Uncut.ToArray(),
        Each(r.SubSections, s => new SubSection(s.SliceZNm, s.Part, s.Role, Move(s.Section))));

    internal SliceUnitResult Move(SliceUnitResult r)
    {
        if (r.YieldSet.Length > 0 || r.LocalZ is not null)
        {
            throw new InvalidOperationException("internal error: units with a yield set or a Local-Z plan are not shared between copies (D-PERF-011 2.2)");
        }

        return new SliceUnitResult(Each(r.Regions, Move), [], Move(r.YieldedDomain)) { ElephantFootLslices = MoveOrNull(r.ElephantFootLslices) };
    }

    internal WallUnitResult Move(WallUnitResult r) => new(Each(r.Regions, Move)) { Fallbacks = r.Fallbacks };

    internal InfillUnitResult Move(InfillUnitResult r) => new(Each(r.Regions, Move))
    {
        Fallbacks = r.Fallbacks,
        InternalAreas = Each(r.InternalAreas, list => (IReadOnlyList<InternalBlock>)Each(list, b => new InternalBlock(Move(b.Area), b.Config))),
    };

    private LayerRegion Move(LayerRegion r) => new(Move(r.Descriptor), Move(r.Compensated), Move(r.XyCompensated), Move(r.Uncompensated))
    {
        FillParts = Each(r.FillParts, f => f with
        {
            Area = Move(f.Area),
            MemberCompensated = MoveOrNull(f.MemberCompensated),
            MemberXyCompensated = MoveOrNull(f.MemberXyCompensated),
        }),
    };

    private RegionDescriptor Move(RegionDescriptor d) => new(obj, instance, group, d.Layer, d.Filament, d.Tool, d.Parts.ToArray(), d.Config, d.Compensation)
    {
        Roles = d.Roles,
        WallRun = d.WallRun,
        WallSplit = d.WallSplit,
        SurfaceCombine = d.SurfaceCombine,
        Configured = d.Configured,
        FineHeightNm = d.FineHeightNm,
        FineLayerIndex = d.FineLayerIndex,
    };

    private RegionWalls Move(RegionWalls r)
    {
        if (r.Nearest is not null)
        {
            throw new InvalidOperationException("internal error: the P5 result already carries a placed seam (D-PERF-011 2.3)");
        }

        return new RegionWalls(Each(r.Loops, Move), Each(r.Islands, Move), r.Thin, r.TopPartial.ToArray(), r.OverhangArea2, r.OverhangChecked)
        {
            GapFill = Each(r.GapFill, g => g with { Line = g.Line with { Points = Move(g.Line.Points) } }),
            OverhangPerimeters = Each(r.OverhangPerimeters, o => o with { Points = Move(o.Points), Arcs = o.Arcs?.Translate(dx, dy) }),
            Seam = r.Seam,
            Scarf = r.Scarf,
            Order = r.Order,
            Lines = Each(r.Lines, Move),
            ArachneOrder = r.ArachneOrder,
            IslandOrder = r.IslandOrder,
            ReservesInnerFilament = r.ReservesInnerFilament,
            ReservesOuterFilament = r.ReservesOuterFilament,
            Spiral = r.Spiral,
            SmallPerimeterLengthNm = r.SmallPerimeterLengthNm,
            SmallPerimeterInnerLengthNm = r.SmallPerimeterInnerLengthNm,
        };
    }

    private WallLoop Move(WallLoop l) =>
        new(Move(l.Ring), l.SeamIndex, l.WidthNm, l.WallIndex, l.Kind, l.Island, l.SeamGapNm, l.PrintEndIndex, Move(l.PrintEnd))
        {
            OverhangSegments = l.OverhangSegments,
            SeamUnsupportedMm = l.SeamUnsupportedMm,
            SegmentWidths = l.SegmentWidths,
            ThinWall = l.ThinWall,
            ClipperAnchor = l.ClipperAnchor,
            Arcs = l.Arcs?.Translate(dx, dy),
            InsertedSeamVertex = l.InsertedSeamVertex,
            Defer = l.Defer,
            DeferGroup = l.DeferGroup,
        };

    private WallLine Move(WallLine l) => new(Move(l.Points), l.SegmentWidths.ToArray(), l.WallIndex, l.Island)
    {
        OverhangSegments = l.OverhangSegments,
        ThinWall = l.ThinWall,
        Arcs = l.Arcs?.Translate(dx, dy),
        DeferGroup = l.DeferGroup,
    };

    private IslandWalls Move(IslandWalls i) => i with
    {
        InnerBoundary = Move(i.InnerBoundary),
        CounterboreFill = Move(i.CounterboreFill),
        TopFill = Move(i.TopFill),
        TopFillCut = Move(i.TopFillCut),
        ArachneFill = MoveOrNull(i.ArachneFill),
        ArachneNoOverlap = MoveOrNull(i.ArachneNoOverlap),
        Reclaimed = Move(i.Reclaimed),
    };

    private RegionInfill Move(RegionInfill r) => new(Each(r.Paths, p => p.WithFitted(Move(p.Points), p.Arcs?.Translate(dx, dy))), Each(r.Areas, a => a with { Area = Move(a.Area) }), r.Report);

    private Point2 Move(Point2 p) => new(p.X + dx, p.Y + dy);

    private Point2[] Move(ReadOnlySpan<Point2> points) => Polygon.Shift(points, dx, dy);

    private PolygonSet? MoveOrNull(PolygonSet? s) => s is null ? null : Move(s);

    private PolygonSet Move(PolygonSet s)
    {
        if (!_moved.TryGetValue(s, out PolygonSet? moved))
        {
            moved = s.Translated(dx, dy);
            _moved.Add(s, moved);
        }

        return moved;
    }

    private static TOut[] Each<TIn, TOut>(ReadOnlySpan<TIn> items, Func<TIn, TOut> move)
    {
        var moved = new TOut[items.Length];
        for (int i = 0; i < moved.Length; i++)
        {
            moved[i] = move(items[i]);
        }

        return moved;
    }

    private static TOut[] Each<TIn, TOut>(IReadOnlyList<TIn> items, Func<TIn, TOut> move)
    {
        if (items.Count == 0)
        {
            return [];
        }

        var moved = new TOut[items.Count];
        for (int i = 0; i < moved.Length; i++)
        {
            moved[i] = move(items[i]);
        }

        return moved;
    }
}
