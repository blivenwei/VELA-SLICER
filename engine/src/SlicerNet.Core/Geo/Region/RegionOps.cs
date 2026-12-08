using System;
using SlicerNet.Core.Geo.Region;
using SlicerNet.Core.Geo.Region.Clipper;

namespace SlicerNet.Core.Geo;

/// <summary>
/// GEO 的 2D 区域运算入口。下游模块（SLC、WAL、FIL、SUP、SKT）只能经由本类型做区域运算。
/// 全部参数为 nm 整数（面积 nm²）；输出为规范形式，同一输入在任何线程数下逐字节相同。
/// 错误以 <see cref="GeoException"/> 报告（类别与原因码见 <see cref="GeoErrorCategory"/>、<see cref="GeoErrorCode"/>）。
/// </summary>
public static class RegionOps
{
    /// <summary>单组并集：把任意输入变为自洽的规范区域。</summary>
    public static PolygonSet Union(RingInput subject, FillRule fill, in RegionOptions options) =>
        Closed(Req(RegionOpKind.Union, fill, fill, options), subject, default, false, out _);

    /// <summary>双组布尔运算：主体与裁剪体的填充规则分别指定。</summary>
    public static PolygonSet Boolean(BooleanOp op, RingInput subject, FillRule fillSubject, RingInput clip, FillRule fillClip, in RegionOptions options) =>
        Closed(Req(Kind(op), fillSubject, fillClip, options), subject, clip, false, out _);

    public static PolygonSet Intersection(RingInput subject, FillRule fillSubject, RingInput clip, FillRule fillClip, in RegionOptions options) =>
        Boolean(BooleanOp.Intersection, subject, fillSubject, clip, fillClip, options);

    public static PolygonSet Difference(RingInput subject, FillRule fillSubject, RingInput clip, FillRule fillClip, in RegionOptions options) =>
        Boolean(BooleanOp.Difference, subject, fillSubject, clip, fillClip, options);

    public static PolygonSet Xor(RingInput subject, FillRule fillSubject, RingInput clip, FillRule fillClip, in RegionOptions options) =>
        Boolean(BooleanOp.Xor, subject, fillSubject, clip, fillClip, options);

    /// <summary>规范化：等价于单组并集。</summary>
    public static PolygonSet Normalize(RingInput input, FillRule fill, in RegionOptions options) =>
        Closed(Req(RegionOpKind.Normalize, fill, fill, options), input, default, false, out _);

    /// <summary>
    /// 带余量减除 x − offset(y, m)。m = ⌈e_o + √2 · e_b⌉ + <c>options.SimplifyTolerance</c>，由 <see cref="GeoErrorBudget.MarginNm"/> 按传入的选项算出，调用方不另定。
    /// 偏置步：斜接（limit 2），不简化，<c>MinArea</c> = <c>MinHoleArea</c> = 0；差集按 <paramref name="options"/>。
    /// <c>ConflictArea2</c> 为不带余量的 area(x ∩ y) 的二倍面积，供 W-MT-008 与 <c>W-SLC-PART-OVERLAP</c>（只在边界相接时为 0）。
    /// 运算链计数：结果 k = max(k_x, k_y + 1) + 1，y 不被改写；对 y 的偏置只进减数，不进 x 的血统。
    /// </summary>
    public static (PolygonSet Result, Int128 ConflictArea2) SubtractWithMargin(PolygonSet x, PolygonSet y, in RegionOptions options)
    {
        ArgumentNullException.ThrowIfNull(x);
        ArgumentNullException.ThrowIfNull(y);
        long m = GeoErrorBudget.MarginNm(options.SimplifyTolerance);
        RegionOptions exact = options.Intermediate();
        PolygonSet grown = y.Count == 0 ? PolygonSet.Empty : Offset(RingInput.FromSet(y), m, new OffsetOptions { Region = exact, Join = JoinKind.Miter, MiterLimit = 2.0 });
        PolygonSet result = Difference(RingInput.FromSet(x), FillRule.NonZero, RingInput.FromSet(grown), FillRule.NonZero, options);
        Int128 conflict = x.Count == 0 || y.Count == 0 ? Int128.Zero
            : Intersection(RingInput.FromSet(x), FillRule.NonZero, RingInput.FromSet(y), FillRule.NonZero, exact).Area2();
        return (result, conflict);
    }

    /// <summary>闭合区域偏置。delta &gt; 0 外扩，&lt; 0 内缩，= 0 等于规范化。</summary>
    public static PolygonSet Offset(RingInput input, long delta, in OffsetOptions options) =>
        Closed(OffReq(RegionOpKind.Offset, delta, EndKind.Joined, options), input, default, false, out _);

    /// <summary>开放折线偏置：delta &gt; 0，输出为闭合区域。</summary>
    public static PolygonSet OffsetPolylines(PolylineInput input, long delta, EndKind end, in OffsetOptions options) =>
        OffsetPolylinesOp(OffReq(RegionOpKind.OffsetPolylines, delta, end, options), input, false, out _);

    /// <summary>开放折线裁剪：保留区域内或区域外的部分，方向与顺序同输入。</summary>
    public static PolylineSet ClipPolylines(PolylineInput subject, RingInput clip, FillRule fillClip, ClipKeep keep, in RegionOptions options) =>
        ClipPolylinesOp(Req(RegionOpKind.ClipPolylines, FillRule.NonZero, fillClip, options) with { Keep = keep }, subject, clip);

    // ---- 孔洞树变体 ----

    public static PolygonTree UnionTree(RingInput subject, FillRule fill, in RegionOptions options)
    {
        Closed(Req(RegionOpKind.Union, fill, fill, options), subject, default, true, out PolygonTree? tree);
        return tree!;
    }

    public static PolygonTree BooleanTree(BooleanOp op, RingInput subject, FillRule fillSubject, RingInput clip, FillRule fillClip, in RegionOptions options)
    {
        Closed(Req(Kind(op), fillSubject, fillClip, options), subject, clip, true, out PolygonTree? tree);
        return tree!;
    }

    public static PolygonTree NormalizeTree(RingInput input, FillRule fill, in RegionOptions options)
    {
        Closed(Req(RegionOpKind.Normalize, fill, fill, options), input, default, true, out PolygonTree? tree);
        return tree!;
    }

    public static PolygonTree OffsetTree(RingInput input, long delta, in OffsetOptions options)
    {
        Closed(OffReq(RegionOpKind.Offset, delta, EndKind.Joined, options), input, default, true, out PolygonTree? tree);
        return tree!;
    }

    public static PolygonTree OffsetPolylinesTree(PolylineInput input, long delta, EndKind end, in OffsetOptions options)
    {
        OffsetPolylinesOp(OffReq(RegionOpKind.OffsetPolylines, delta, end, options), input, true, out PolygonTree? tree);
        return tree!;
    }

    // ---- 后端分派：缺省库直调，回退为精确管线（GeoBackendSelection）。

    private static PolygonSet Closed(RegionRequest req, RingInput subject, RingInput clip, bool wantTree, out PolygonTree? tree)
    {
        if (!GeoBackendSelection.IsLibrary)
        {
            return RegionPipeline.Closed(req, subject, clip, wantTree, out tree);
        }

        if (req.Op == RegionOpKind.Offset && req.Delta == 0)
        {
            req = req with { Op = RegionOpKind.Normalize, FillSubject = FillRule.NonZero, FillClip = FillRule.NonZero }; // 零距离偏置 = 规范化（同精确后端）
        }

        bool offset = req.Op == RegionOpKind.Offset;
        if (req.Options.Workspace is { } ws)
        {
            return offset ? LibraryBackend.Offset(req, subject, wantTree, out tree, ws) : LibraryBackend.Closed(req, subject, clip, wantTree, out tree, ws);
        }

        GeoWorkspace own = RegionPipeline.RentFallback(out bool pooled);
        try
        {
            return offset ? LibraryBackend.Offset(req, subject, wantTree, out tree, own) : LibraryBackend.Closed(req, subject, clip, wantTree, out tree, own);
        }
        finally
        {
            RegionPipeline.ReturnFallback(pooled);
        }
    }

    private static PolygonSet OffsetPolylinesOp(RegionRequest req, PolylineInput lines, bool wantTree, out PolygonTree? tree)
    {
        if (!GeoBackendSelection.IsLibrary)
        {
            return RegionPipeline.OffsetPolylines(req, lines, wantTree, out tree);
        }

        if (req.Options.Workspace is { } ws)
        {
            return LibraryBackend.OffsetPolylines(req, lines, wantTree, out tree, ws);
        }

        GeoWorkspace own = RegionPipeline.RentFallback(out bool pooled);
        try
        {
            return LibraryBackend.OffsetPolylines(req, lines, wantTree, out tree, own);
        }
        finally
        {
            RegionPipeline.ReturnFallback(pooled);
        }
    }

    private static PolylineSet ClipPolylinesOp(RegionRequest req, PolylineInput lines, RingInput clip)
    {
        if (!GeoBackendSelection.IsLibrary)
        {
            return RegionPipeline.ClipPolylines(req, lines, clip);
        }

        if (req.Options.Workspace is { } ws)
        {
            return LibraryBackend.ClipPolylines(req, lines, clip, ws);
        }

        GeoWorkspace own = RegionPipeline.RentFallback(out bool pooled);
        try
        {
            return LibraryBackend.ClipPolylines(req, lines, clip, own);
        }
        finally
        {
            RegionPipeline.ReturnFallback(pooled);
        }
    }

    private static RegionOpKind Kind(BooleanOp op) => op switch
    {
        BooleanOp.Union => RegionOpKind.Union,
        BooleanOp.Intersection => RegionOpKind.Intersection,
        BooleanOp.Difference => RegionOpKind.Difference,
        BooleanOp.Xor => RegionOpKind.Xor,
        _ => throw new System.ArgumentOutOfRangeException(nameof(op), op, "unknown boolean op"),
    };

    private static RegionRequest Req(RegionOpKind op, FillRule fs, FillRule fc, in RegionOptions o)
    {
        CheckFill(fs);
        CheckFill(fc);
        return new RegionRequest(op, fs, fc, 0, JoinKind.Miter, EndKind.Joined, 2.0, 1000, o);
    }

    private static RegionRequest OffReq(RegionOpKind op, long delta, EndKind end, in OffsetOptions o)
    {
        if (o.Join is not (JoinKind.Miter or JoinKind.Square or JoinKind.Round))
        {
            throw new GeoException(GeoErrorCode.Parameter, GeoErrorCode.Parameter + ": unknown join kind");
        }

        if (end is not (EndKind.Butt or EndKind.Square or EndKind.Round or EndKind.Joined))
        {
            throw new GeoException(GeoErrorCode.Parameter, GeoErrorCode.Parameter + ": unknown end kind");
        }

        return new RegionRequest(op, FillRule.NonZero, FillRule.NonZero, delta, o.Join, end, o.MiterLimit, o.ArcTolerance, o.Region, ArcSide: o.ArcSide);
    }

    private static void CheckFill(FillRule f)
    {
        if (f is not (FillRule.NonZero or FillRule.EvenOdd or FillRule.Positive or FillRule.Negative))
        {
            throw new GeoException(GeoErrorCode.Parameter, GeoErrorCode.Parameter + ": unknown fill rule");
        }
    }
}
