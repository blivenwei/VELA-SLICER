using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Config;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Region.Clipper;
using SlicerNet.Core.Geo.SegmentVoronoi;
using SlicerNet.Core.Slicing;
using C1 = SlicerNet.Core.Geo.Region.Clipper.Clipper1;

namespace SlicerNet.Core.Pipeline.Stages;

/// <summary>缠绕检测的禁区 <c>wrapping_exclude_area</c>：点列（mm，热床坐标），原版不检查点数，按给出的次序成一个多边形〔Lix 3bd21e04 Print.cpp〕。</summary>
internal static class WrappingArea
{
    /// <summary>键名。</summary>
    public const string Key = "wrapping_exclude_area";

    /// <summary>点列（mm）；文本为 null 或空时为空表，有写坏的点时为 null。</summary>
    public static List<(double X, double Y)>? Points(string? text)
    {
        var pts = new List<(double X, double Y)>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return pts;
        }

        foreach (string e in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] xy = e.Trim('"').Split('x');
            if (xy.Length != 2
                || !double.TryParse(xy[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double x)
                || !double.TryParse(xy[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double y))
            {
                return null;
            }

            pts.Add((x, y));
        }

        return pts;
    }

    /// <summary>禁区多边形（nm，照原版 <c>scale_</c> 后取整）；不足 3 点时为空（原版的多边形没有面积，相交恒空）。</summary>
    public static List<List<C1.IntPoint>> Polygon(IReadOnlyList<(double X, double Y)> pts)
    {
        ArgumentNullException.ThrowIfNull(pts);
        if (pts.Count < 3)
        {
            return [];
        }

        var path = new List<C1.IntPoint>(pts.Count);
        foreach ((double x, double y) in pts)
        {
            path.Add(new C1.IntPoint(MedialAxisGeometry.RoundHalfAway(x * 1e6), MedialAxisGeometry.RoundHalfAway(y * 1e6)));
        }

        if (!C1.Clipper.Orientation(path))
        {
            path.Reverse();
        }

        return [path];
    }
}

/// <summary>
/// 缠绕检测的切片前检查〔Lix Print.cpp layered_print_cleareance_valid〕。只在逐层打印（含只有一个可打印实例的逐件打印）时做：
/// 物体凸包、塔体（估算盒，<c>prime_tower_brim_width</c> ≥ 0 时外扩 brim）碰禁区为安全拒绝（原版 −64，本库 <c>E-SAFETY-REJECT</c>、退出码 3）；塔的首层估算外形外扩 brim 碰禁区只告警。
/// </summary>
internal static class WrappingDetection
{
    public const string ClearanceCode = "WRAPPING_AREA_CLEARANCE";

    /// <summary>开关键。</summary>
    public const string SwitchKey = "enable_wrapping_detection";

    /// <summary>开关为开（照原版布尔：1 / true）。</summary>
    public static bool On(ConfigView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        return view.GetText(SwitchKey) is { IsOk: true } t && t.Value.Trim().Trim('"') is "1" or "true";
    }

    /// <summary>缠绕检测开且禁区多于 2 点：原版没有换刀也出塔（Print.cpp）。</summary>
    public static bool ForcesTower(string? switchText, string? areaText) =>
        switchText?.Trim().Trim('"') is "1" or "true" && WrappingArea.Points(areaText) is { Count: > 2 };

    /// <summary>同上，从配置视图读两键。</summary>
    public static bool ForcesTower(ConfigView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        return ForcesTower(
            view.GetText(SwitchKey) is { IsOk: true } t ? t.Value : null, view.GetText(WrappingArea.Key) is { IsOk: true } a ? a.Value : null);
    }

    /// <summary>
    /// 物体与塔的禁区检查，命中时向 <paramref name="reasons"/> 加一条 R2 原因（值为原版消息原文，原版遇到第一处即返回），
    /// 塔的首层估算外形命中时向 <paramref name="warnings"/> 加原版告警文本。
    /// </summary>
    /// <param name="tower">P1 塔位夹取时的估算（夹取后的塔位与尺寸）；本作业原版不出塔或估算为空时为 null。</param>
    public static void Check(
        ConfigView view, ObjectTable objects, IReadOnlyList<IReadOnlyList<bool>> printable, ToolChange.TowerClamp? tower, List<SupportReason> reasons, List<string> warnings)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(objects);
        ArgumentNullException.ThrowIfNull(printable);
        ArgumentNullException.ThrowIfNull(reasons);
        ArgumentNullException.ThrowIfNull(warnings);
        if (!On(view) || WrappingArea.Points(view.GetText(WrappingArea.Key) is { IsOk: true } a ? a.Value : null) is not { } pts)
        {
            return;
        }

        List<List<C1.IntPoint>> area = WrappingArea.Polygon(pts);
        if (area.Count == 0)
        {
            return;
        }

        foreach (ObjectInfo obj in objects.Objects)
        {
            foreach (ObjectInstanceInfo inst in obj.Instances)
            {
                int o = obj.Index.Value, i = inst.Instance.Value;
                if (o < printable.Count && i < printable[o].Count && !printable[o][i])
                {
                    continue;
                }

                var hull = new List<C1.IntPoint>(inst.ConvexHull.Length);
                foreach (Point2 p in inst.ConvexHull)
                {
                    Point2 b = objects.Translation.ToBed(p);
                    hull.Add(new C1.IntPoint(b.X, b.Y));
                }

                if (hull.Count > 0 && Clipper1Ops.Boolean(C1.ClipType.ctIntersection, area, [hull]).Count > 0)
                {
                    reasons.Add(Reason(obj.Name + " is too close to clumping detection area, there may be collisions when printing.\n"));
                    return;
                }
            }
        }

        if (tower is null || tower.Footprint.Width < 1e-4 || tower.Footprint.Depth < 1e-4)
        {
            return;
        }

        // 塔：生成前的估算盒绕 (x, y) 转 wipe_tower_rotation_angle；brim 宽显式（≥ 0）时外扩 brim 后判拒切。
        double angle = view.GetText("wipe_tower_rotation_angle") is { IsOk: true } ra
            && double.TryParse(ra.Value.Trim().Trim('"'), NumberStyles.Float, CultureInfo.InvariantCulture, out double deg) ? deg : 0;
        float x = tower.ToX, y = tower.ToY, w = (float)tower.Footprint.Width, d = (float)tower.Footprint.Depth, brim = (float)tower.Footprint.BrimWidth;
        List<C1.IntPoint> box = [P(x, y), P(x + w, y), P(x + w, y + d), P(x, y + d)];
        Rotate(box, angle, P(x, y));
        bool explicitBrim = view.GetText("prime_tower_brim_width") is { IsOk: true } bw
            && double.TryParse(bw.Value.Trim().Trim('"'), NumberStyles.Float, CultureInfo.InvariantCulture, out double bv) && bv >= 0;
        List<List<C1.IntPoint>> checkedPolys = explicitBrim ? Clipper1Ops.Offset([box], (float)(brim * 1e6), C1.JoinType.jtMiter, Clipper1Ops.DefaultMiterLimit) : [box];
        if (Clipper1Ops.Boolean(C1.ClipType.ctIntersection, area, checkedPolys).Count > 0)
        {
            reasons.Add(Reason("Prime Tower is too close to clumping detection area, and collisions will be caused.\n"));
            return;
        }

        List<C1.IntPoint> outline = Session.WipeTowerEstimate.FirstLayerOutline(w, d, tower.Footprint.Height, WallKind(view), ConeAngle(view));
        Rotate(outline, angle, default);
        for (int k = 0; k < outline.Count; k++)
        {
            outline[k] = new C1.IntPoint(outline[k].X + MedialAxisGeometry.RoundHalfAway(x * 1e6), outline[k].Y + MedialAxisGeometry.RoundHalfAway(y * 1e6));
        }

        if (Clipper1Ops.Boolean(C1.ClipType.ctIntersection, area, Clipper1Ops.Offset([outline], (float)(brim * 1e6), C1.JoinType.jtMiter, Clipper1Ops.DefaultMiterLimit)).Count > 0)
        {
            warnings.Add("Prime Tower is too close to clumping detection area, there may be collisions when printing.");
        }
    }

    private static SupportReason Reason(string text) =>
        SupportReason.Of("model", ClearanceCode, text, ClearanceCode) with
        {
            Hint = SafetyHints.Build(SafetyHints.WrappingAreaClearance, new Dictionary<string, string>()),
        };

    private static ToolChange.TowerWallKind WallKind(ConfigView view)
    {
        // 锥形底只对 type2 起作用（照原版 WipeTowerEstimate.cpp）；本库只支持 type2。
        string t = view.GetText("wipe_tower_wall_type") is { IsOk: true } r ? r.Value.Trim().Trim('"') : string.Empty;
        return t switch
        {
            "cone" or "1" => ToolChange.TowerWallKind.Cone,
            "rib" or "2" => ToolChange.TowerWallKind.Rib,
            _ => ToolChange.TowerWallKind.Rectangle,
        };
    }

    private static double ConeAngle(ConfigView view) =>
        view.GetText("wipe_tower_cone_angle") is { IsOk: true } r && double.TryParse(r.Value.Trim().Trim('"'), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : 0;

    /// <summary>原版 <c>Point(scale_(x), scale_(y))</c>：mm 换 nm 后四舍五入。</summary>
    private static C1.IntPoint P(double x, double y) => new(MedialAxisGeometry.RoundHalfAway(x * 1e6), MedialAxisGeometry.RoundHalfAway(y * 1e6));

    /// <summary>原版 <c>Polygon::rotate(angle, center)</c>：绕中心转，结果四舍五入；角为 0 时不动。</summary>
    private static void Rotate(List<C1.IntPoint> path, double degrees, C1.IntPoint center)
    {
        if (degrees == 0)
        {
            return;
        }

        double rad = degrees * Math.PI / 180.0, c = Math.Cos(rad), s = Math.Sin(rad);
        for (int k = 0; k < path.Count; k++)
        {
            double dx = path[k].X - center.X, dy = path[k].Y - center.Y;
            path[k] = new C1.IntPoint(center.X + MedialAxisGeometry.RoundHalfAway((c * dx) - (s * dy)), center.Y + MedialAxisGeometry.RoundHalfAway((c * dy) + (s * dx)));
        }
    }
}
