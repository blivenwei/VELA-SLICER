using System;
using System.Collections.Generic;
using SlicerNet.Core.Config;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Pipeline.Stages;

/// <summary>
/// 各头可打印范围 <c>extruder_printable_area</c> / <c>extruder_printable_height</c>〔Lix：Print.cpp、GCodeWriter.cpp、BuildVolume.cpp〕。
/// 区域只支持轴对齐矩形（与 <c>printable_area</c> 同一口径）；点数不足 3 的组照原版视为"该头没有单独区域"。限高 0 或 nil 视为该头不另限，等于 <c>printable_height</c>。
/// </summary>
internal sealed class ExtruderAreas
{
    public const string AreaKey = "extruder_printable_area";

    public const string HeightKey = "extruder_printable_height";

    /// <summary>未配置（两键都空）：一切照 <c>printable_area</c> / <c>printable_height</c>，输出与未读这两键时逐字节相同。</summary>
    public static readonly ExtruderAreas None = new([], [], [], 1);

    private readonly Point2[][] _points;
    private readonly BoundingBox2?[] _rects;
    private readonly long[] _heightsNm;
    private readonly int _heads;

    private ExtruderAreas(Point2[][] points, BoundingBox2?[] rects, long[] heightsNm, int heads)
    {
        _points = points;
        _rects = rects;
        _heightsNm = heightsNm;
        _heads = heads;
    }

    /// <summary>原版 <c>extruder_printable_area</c> 的组数（0 = 未配置）。</summary>
    public int AreaCount => _points.Length;

    public bool MultiHead => _heads > 1;

    /// <summary>任一键有内容（区域组或非 0 限高）。</summary>
    public bool Configured
    {
        get
        {
            if (_points.Length > 0)
            {
                return true;
            }

            foreach (long h in _heightsNm)
            {
                if (h > 0)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// 从阶段视图读（两键与 <c>nozzle_diameter</c> 按文本读，须在本阶段的声明里）：缺键视为空；不能解析或区域不是矩形时由
    /// <paramref name="unsupported"/>（键、原文、原因）给出"不支持"终止。
    /// </summary>
    public static ExtruderAreas Read(ConfigView view, Func<string, string, string, Exception> unsupported)
    {
        string? area = view.GetText(AreaKey) is { IsOk: true } a ? a.Value : null;
        string? height = view.GetText(HeightKey) is { IsOk: true } h ? h.Value : null;
        int heads = view.GetText("nozzle_diameter") is { IsOk: true } n ? n.Value.Split(',').Length : 1;
        if (string.IsNullOrWhiteSpace(area) && string.IsNullOrWhiteSpace(height))
        {
            return heads > 1 ? new ExtruderAreas([], [], [], heads) : None;
        }

        return Parse(area, height, heads, out string? error) ?? throw unsupported(error!.StartsWith(HeightKey, StringComparison.Ordinal) ? HeightKey : AreaKey,
            error.StartsWith(HeightKey, StringComparison.Ordinal) ? height ?? string.Empty : area ?? string.Empty, error);
    }

    /// <summary>
    /// 读两键的生效文本（点组之间 <c>;</c> 或原版的 <c>#</c>，组内点间 <c>,</c>，点为 <c>XxY</c>；限高逗号分隔，<c>nil</c> 为 0）。
    /// 区域不是轴对齐矩形或文本不能解析时返回 null 并给出原因（调用方按"不支持"终止，fail-closed）。
    /// </summary>
    public static ExtruderAreas? Parse(string? areaText, string? heightText, int heads, out string? error)
    {
        error = null;
        var points = new List<Point2[]>();
        var rects = new List<BoundingBox2?>();
        if (!string.IsNullOrWhiteSpace(areaText))
        {
            string[] groups = areaText.Split(';', '#');
            for (int gi = 0; gi < groups.Length; gi++)
            {
                string g = groups[gi].Trim().Trim('"');
                if (g.Length == 0)
                {
                    // 原版 getline 按 '#' 切分：中间的空组保留（占住该头的序号，按"没有单独区域"处理），只有末尾的空段不成组。
                    if (gi < groups.Length - 1)
                    {
                        points.Add([]);
                        rects.Add(null);
                    }

                    continue;
                }

                if (Points(g) is not Point2[] pts)
                {
                    error = "a point of " + AreaKey + " is not readable";
                    return null;
                }

                points.Add(pts);
                if (pts.Length < 3)
                {
                    rects.Add(null);
                    continue;
                }

                if (Rectangle(pts) is not BoundingBox2 r)
                {
                    error = "only axis-aligned rectangles are supported in " + AreaKey;
                    return null;
                }

                rects.Add(r);
            }
        }

        var heights = new List<long>();
        if (!string.IsNullOrWhiteSpace(heightText))
        {
            foreach (string part in heightText.Split(','))
            {
                string p = part.Trim().Trim('"');
                if (p.Length == 0 || p == "nil")
                {
                    heights.Add(0);
                    continue;
                }

                if (!ConfigNumber.TryParseDouble(p, out double mm) || !double.IsFinite(mm) || mm < 0 || LengthConversion.FromMm(mm) is not { IsOk: true } c)
                {
                    error = HeightKey + " is not readable";
                    return null;
                }

                heights.Add(c.Value);
            }
        }

        return new ExtruderAreas(points.ToArray(), rects.ToArray(), heights.ToArray(), heads);
    }

    /// <summary>
    /// 各头都够得到的区域〔Lix Print.cpp〕：单头、未配置或任一组点数不足 3 时为整床；否则各头区域的交（矩形交）。交为空时为空矩形（Min &gt; Max），
    /// 塔检查因而判越界，与原版的空交集相同。
    /// </summary>
    public BoundingBox2 Shared(BoundingBox2 bed)
    {
        if (!MultiHead || _rects.Length == 0)
        {
            return bed;
        }

        BoundingBox2? acc = null;
        foreach (BoundingBox2? r in _rects)
        {
            if (r is not BoundingBox2 v)
            {
                return bed;
            }

            acc = acc is BoundingBox2 a ? Intersect(a, v) : v;
        }

        return acc!.Value;
    }

    /// <summary>
    /// 螺旋抬升所用的头区域〔Lix GCodeWriter.cpp active_printable_area〕：该头有区域时取区域与床的交（交为空时取该头区域本身），
    /// 没有（未配置、组数不够或点数不足 3）时为整床。
    /// </summary>
    public BoundingBox2 HeadReach(int head, BoundingBox2 bed)
    {
        if (head < 0 || head >= _rects.Length || _rects[head] is not BoundingBox2 r)
        {
            return bed;
        }

        BoundingBox2 c = Intersect(r, bed);
        return c.Min.X < c.Max.X && c.Min.Y < c.Max.Y ? c : r;
    }

    /// <summary>该头自己的区域矩形（未与床相交）；没有这一组或点数不足 3 时为 null。</summary>
    public BoundingBox2? HeadArea(int head) => head >= 0 && head < _rects.Length ? _rects[head] : null;

    /// <summary>该头的有效限高（nm）：非 0 的 <c>extruder_printable_height</c>，否则 <paramref name="printableHeightNm"/>。</summary>
    public long HeightNm(int head, long printableHeightNm) =>
        head >= 0 && head < _heightsNm.Length && _heightsNm[head] > 0 ? _heightsNm[head] : printableHeightNm;

    /// <summary>该头是否另有非 0 限高。</summary>
    public bool HasOwnHeight(int head) => head >= 0 && head < _heightsNm.Length && _heightsNm[head] > 0;

    /// <summary>
    /// 该头的不可打印区各连通块的包围盒〔Lix Print.cpp：<c>printable_area</c> − 该头区域；GCodeProcessor.cpp 只用包围盒〕。
    /// 没有这一组时为空（原版 <c>extruder_id &lt; size</c> 才判）；点数不足 3 的组照原版差集为整床。
    /// </summary>
    public IReadOnlyList<BoundingBox2> UnprintableBoxes(int head, BoundingBox2 bed)
    {
        if (head < 0 || head >= _points.Length)
        {
            return [];
        }

        if (_rects[head] is not BoundingBox2 h)
        {
            return [bed];
        }

        BoundingBox2 c = Intersect(h, bed);
        if (c.Min.X >= c.Max.X || c.Min.Y >= c.Max.Y)
        {
            return [bed];
        }

        // 矩形差：左右两条（全高）与上下两条（夹在 c 的 X 范围内）。上下条与左右条各共一段边：左右条至少有一条且上下条至少有一条时
        // 全部连成一块；否则各条自成一块（Clipper 差集同样给出连通块）。
        BoundingBox2? left = c.Min.X > bed.Min.X ? new BoundingBox2(bed.Min, new Point2(c.Min.X, bed.Max.Y)) : null;
        BoundingBox2? right = c.Max.X < bed.Max.X ? new BoundingBox2(new Point2(c.Max.X, bed.Min.Y), bed.Max) : null;
        BoundingBox2? bottom = c.Min.Y > bed.Min.Y ? new BoundingBox2(new Point2(c.Min.X, bed.Min.Y), new Point2(c.Max.X, c.Min.Y)) : null;
        BoundingBox2? top = c.Max.Y < bed.Max.Y ? new BoundingBox2(new Point2(c.Min.X, c.Max.Y), new Point2(c.Max.X, bed.Max.Y)) : null;
        if ((bottom is not null || top is not null) && (left is not null || right is not null))
        {
            BoundingBox2? all = null;
            foreach (BoundingBox2? b in (ReadOnlySpan<BoundingBox2?>)[left, right, bottom, top])
            {
                if (b is BoundingBox2 v)
                {
                    all = all is BoundingBox2 a ? Union(a, v) : v;
                }
            }

            return [all!.Value];
        }

        var o = new List<BoundingBox2>(2);
        foreach (BoundingBox2? b in (ReadOnlySpan<BoundingBox2?>)[left, right, bottom, top])
        {
            if (b is BoundingBox2 v)
            {
                o.Add(v);
            }
        }

        return o;
    }

    /// <summary>
    /// 原版建盘时的逐头体积〔Lix BuildVolume.cpp〕：任一组为空时整组清空（不判）；与床相同且限高等于 <c>printable_height</c> 的头恒在内；
    /// 否则为该组各点的包围盒（点数不足 3 也照取），Z 0 至该头有效限高。<paramref name="sameWithBed"/> 为真时 <paramref name="box"/> 无意义。
    /// </summary>
    public bool TryHeadVolume(int head, Point2[] bedPoints, long printableHeightNm, out BoundingBox2 box, out long heightNm, out bool sameWithBed)
    {
        box = default;
        heightNm = HeightNm(head, printableHeightNm);
        sameWithBed = false;
        if (head < 0 || head >= _points.Length)
        {
            return false;
        }

        foreach (Point2[] g in _points)
        {
            if (g.Length == 0)
            {
                return false;
            }
        }

        Point2[] pts = _points[head];
        sameWithBed = pts.AsSpan().SequenceEqual(bedPoints) && heightNm == printableHeightNm;
        box = BoundingBox2.Of(pts);
        return true;
    }

    private static Point2[]? Points(string group)
    {
        string[] parts = group.Split(',');
        var o = new Point2[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            string[] xy = parts[i].Trim().Split('x');
            if (xy.Length != 2 || !ConfigNumber.TryParseDouble(xy[0].Trim(), out double x) || !ConfigNumber.TryParseDouble(xy[1].Trim(), out double y)
                || !double.IsFinite(x) || !double.IsFinite(y) || LengthConversion.FromMm(x) is not { IsOk: true } cx || LengthConversion.FromMm(y) is not { IsOk: true } cy)
            {
                return null;
            }

            o[i] = new Point2(cx.Value, cy.Value);
        }

        return o;
    }

    /// <summary>4 个互异顶点、均在包围盒角上时为该矩形，否则 null（同 <c>printable_area</c> 的矩形判定）。</summary>
    private static BoundingBox2? Rectangle(Point2[] pts)
    {
        if (pts.Length != 4)
        {
            return null;
        }

        BoundingBox2 bb = BoundingBox2.Of(pts);
        for (int i = 0; i < 4; i++)
        {
            Point2 p = pts[i];
            bool corner = (p.X == bb.Min.X || p.X == bb.Max.X) && (p.Y == bb.Min.Y || p.Y == bb.Max.Y);
            for (int k = i + 1; k < 4; k++)
            {
                corner &= pts[k] != p;
            }

            if (!corner)
            {
                return null;
            }
        }

        return bb;
    }

    private static BoundingBox2 Intersect(BoundingBox2 a, BoundingBox2 b) =>
        new(new Point2(Math.Max(a.Min.X, b.Min.X), Math.Max(a.Min.Y, b.Min.Y)), new Point2(Math.Min(a.Max.X, b.Max.X), Math.Min(a.Max.Y, b.Max.Y)));

    private static BoundingBox2 Union(BoundingBox2 a, BoundingBox2 b) =>
        new(new Point2(Math.Min(a.Min.X, b.Min.X), Math.Min(a.Min.Y, b.Min.Y)), new Point2(Math.Max(a.Max.X, b.Max.X), Math.Max(a.Max.Y, b.Max.Y)));
}
