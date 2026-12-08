using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Numerics;
using SlicerNet.Core.Paths;

namespace SlicerNet.Core.GCode;

/// <summary>中性运动请求的种类。只描述"做什么"，不含文本；行的写法由写出器决定。</summary>
internal enum MotionKind
{
    /// <summary>原地回抽：只有 E（负值）。</summary>
    Retract,

    /// <summary>擦嘴段：XY + E（负值，可为 0）。</summary>
    WipeMove,

    /// <summary>空驶：XY，可同时带 Z（斜线 / 螺旋抬升）。</summary>
    Travel,

    /// <summary>只改 Z（竖直抬升或落 Z）。</summary>
    ZMove,

    /// <summary>恢复回抽：只有 E（正值）。</summary>
    Deretract,

    Feed,

    /// <summary><c>;WIPE_START</c> 标记。</summary>
    WipeStart,

    /// <summary><c>;WIPE_END</c> 标记。</summary>
    WipeEnd,

    /// <summary>螺旋抬升的一个折线点：XY + Z，写法同 <see cref="Travel"/>。单独成类，供贴边退化只作用于螺旋点，不误吞抬升之后带 Z 的空驶。</summary>
    LiftTravel,

    /// <summary>
    /// 抬升之后的余段空移：XY + 恒写 Z（抬升高度，即使未变）。原版 GCodeWriter::travel_to_xyz 在抬升动作之后写 `G1 X Y Z`〔Lix：GCodeWriter.cpp〕。
    /// </summary>
    TravelRestZ,

    /// <summary>螺旋抬升的整圈圆弧（<c>enable_arc_fitting</c> 开）〔Lix GCodeWriter.cpp：<c>G17</c> + <c>G3 Z I J P1  F</c>〕：由 <see
    /// cref="TravelPlanner.ArcSpirals"/> 把一串 <see cref="LiftTravel"/> 换成一条；X、Y 为起点（= 终点），I、J 为圆心相对起点的偏移，FeedMmPerMin 为并入的空驶 F（0 = 沿用当前
    /// F）。</summary>
    LiftArc,
}

/// <summary>
/// 一条中性运动请求。坐标与 E 为整数 nm；<paramref name="ENm"/> 为本条 E 的有符号增量（回抽、擦嘴为负，恢复为正）。
/// <paramref name="HasXy"/> / <paramref name="HasZ"/> 为 false 时对应坐标无意义（为 0）。<paramref name="FeedMmPerMin"/> 为 0 表示沿用当前 F。
/// <paramref name="I"/>、<paramref name="J"/> 只用于螺旋抬升（圆心相对螺旋起点的偏移，nm）。<paramref name="Comment"/>：<c>gcode_comments</c> 开时本行的说明；null 时按种类取原版的说明。
/// </summary>
internal readonly record struct MotionRequest(
    MotionKind Kind,
    long X,
    long Y,
    long Z,
    bool HasXy,
    bool HasZ,
    long ENm,
    double FeedMmPerMin,
    long I = 0,
    long J = 0,
    string? Comment = null)
{
    public static MotionRequest Marker(MotionKind kind) => new(kind, 0, 0, 0, false, false, 0, 0);
}

internal enum WipePathKind
{
    /// <summary>真正的开放路径：沿路径反向回走。</summary>
    Open,

    /// <summary>真正闭合的环（终点 = Points[0]，不重复首点）：从 Points[0] 起沿环向前。</summary>
    ClosedLoop,

    LoopWithGap,
}

/// <summary>
/// 回抽、擦嘴、Z 抬升与空驶的规划。只产出 <see cref="MotionRequest"/>，不写文本、不维护 r_f（由调用方按返回值更新）。
/// 浮点只用于构造（三角函数、长度、比例），每个结果坐标 / E 一次取整到 nm（<see cref="LengthConversion.FromUnits"/>，半上取整）。
/// </summary>
internal static class TravelPlanner
{
    public const double MinWipeSpeedMmS = 10.0;

    /// <summary>螺旋抬升的默认段数：U1 默认链（z_hop 0.4、resolution 0.012）下 <see cref="SpiralSegmentsFor"/> 的值。</summary>
    public const int SpiralSegments = 23;

    /// <summary>
    /// 螺旋抬升的段数，照原版：弦到圆弧的偏差不超过 <c>resolution</c> 的最少段数，夹到 [8, 128]；res ≤ 0 时取 128；ρ ≤ res 时夹成 8（照 RC1
    /// GCodeWriter.cpp、ArcWelder.hpp）。抬升量为 0 时不画螺旋，返回缺省值。
    /// </summary>
    public static int SpiralSegmentsFor(long zHopNm, double resolutionMm, double slopeRad)
    {
        const int min = 8, max = 128;
        if (zHopNm <= 0)
        {
            return SpiralSegments;
        }

        if (!(resolutionMm > 0))
        {
            return max;
        }

        double rho = SpiralRadiusNm(zHopNm, slopeRad) / 1e6;
        double d = rho - resolutionMm;
        if (d < 1e-12)
        {
            return min;
        }

        double steps = Math.Ceiling(2 * Math.PI / (2 * Math.Acos(d / rho)));
        return steps < min ? min : steps > max ? max : (int)steps;
    }

    /// <summary><c>travel_slope</c> 缺键时的原版缺省 3°，换成弧度（原版 <c>Extruder::travel_slope</c>：度 × PI ÷ 180）。</summary>
    public static readonly double DefaultSlopeRad = 3.0 * Math.PI / 180.0;

    /// <summary>空驶前是否回抽：r_f = 0、回抽长度 &gt; 0 且 XY 长度 ≥ 最小空驶。</summary>
    public static bool NeedsRetract(long travelNm, FilamentSettings f, long currentRetractedNm)
    {
        ArgumentNullException.ThrowIfNull(f);
        return currentRetractedNm == 0 && f.RetractLengthNm > 0 && travelNm >= f.RetractMinTravelNm;
    }

    /// <summary>
    /// 空驶前是否回抽〔Lix GCode.cpp needs_retraction〕：上一条挤出 <paramref name="last"/> 为外墙角色或最后一段为 Overhang wall 段时一律回抽；
    /// 下一条 <paramref name="next"/> 为支撑 / 支撑过渡且空驶整条落在其实例 <paramref name="owner"/> 的某个支撑岛内时不回抽；<paramref name="reduceInfillRetraction"/> 为真、下一条不是墙、
    /// 空驶整条落在该实例某个内部块内、且下一条所属区域稀疏密度 &gt; 0 时不回抽；其余回抽。下一条或其实例未知时一律回抽。
    /// </summary>
    internal static bool NeedsRetract(
        long travelNm, FilamentSettings f, long currentRetractedNm, ExtrusionPath? last, ExtrusionPath? next, ObjectRef? owner, RetractZones zones,
        bool reduceInfillRetraction, Point2 from, Point2 to)
    {
        ArgumentNullException.ThrowIfNull(zones);
        if (!NeedsRetract(travelNm, f, currentRetractedNm))
        {
            return false;
        }

        if (last is not null && (last.Role == ExtrusionRole.OuterWall
            || (last.Role == ExtrusionRole.InnerWall && last.OverhangSegments is { Count: > 0 } of && of[^1])))
        {
            return true;
        }

        if (next is null || owner is not ObjectRef o)
        {
            return true;
        }

        if (next.Role is ExtrusionRole.Support or ExtrusionRole.SupportTransition && zones.InsideSupport(o, from, to))
        {
            return false;
        }

        if (reduceInfillRetraction && next.Role is not (ExtrusionRole.OuterWall or ExtrusionRole.InnerWall)
            && zones.InsideInternal(o, from, to, out PathSource? _)
            && (next.Source is not PathSource src || zones.DensityPositive(src)))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// 折线空驶（避免跨墙空驶规划的结果）的回抽判定〔Lix GCode.cpp needs_retraction(折线)〕：与直线重载同一组判定，
    /// 长度为折线全长，"整条落在"为整条折线落在同一个支撑岛 / 内部块内。
    /// </summary>
    internal static bool NeedsRetract(
        IReadOnlyList<Point2> path, FilamentSettings f, long currentRetractedNm, ExtrusionPath? last, ExtrusionPath? next, ObjectRef? owner, RetractZones zones, bool reduceInfillRetraction)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(zones);
        if (!NeedsRetract(PolylineLengthNm(path), f, currentRetractedNm))
        {
            return false;
        }

        if (last is not null && (last.Role == ExtrusionRole.OuterWall
            || (last.Role == ExtrusionRole.InnerWall && last.OverhangSegments is { Count: > 0 } of && of[^1])))
        {
            return true;
        }

        if (next is null || owner is not ObjectRef o)
        {
            return true;
        }

        if (next.Role is ExtrusionRole.Support or ExtrusionRole.SupportTransition && zones.InsideSupport(o, path))
        {
            return false;
        }

        if (reduceInfillRetraction && next.Role is not (ExtrusionRole.OuterWall or ExtrusionRole.InnerWall)
            && zones.InsideInternal(o, path, out PathSource? _)
            && (next.Source is not PathSource src || zones.DensityPositive(src)))
        {
            return false;
        }

        return true;
    }

    /// <summary>折线全长（nm，各段 binary64 长度累加后取整）。</summary>
    public static long PolylineLengthNm(IReadOnlyList<Point2> path)
    {
        ArgumentNullException.ThrowIfNull(path);
        double len = 0;
        for (int i = 1; i < path.Count; i++)
        {
            len += Length(path[i - 1], path[i]);
        }

        return RoundNm(len);
    }

    /// <summary>折线空驶的中间点与终点〔Lix GCode.cpp〕：第一段已由调用方写出（抬升施加在第一段上），其后各点只走 XY；<paramref name="landZ"/> 非空时末点同时带 Z。</summary>
    public static void TravelRest(IReadOnlyList<Point2> path, List<MotionRequest> output, long? landZ = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(output);
        for (int i = 2; i < path.Count; i++)
        {
            bool last = i == path.Count - 1;
            output.Add(last && landZ is long z
                ? new MotionRequest(MotionKind.Travel, path[i].X, path[i].Y, z, true, true, 0, 0)
                : new MotionRequest(MotionKind.Travel, path[i].X, path[i].Y, 0, true, false, 0, 0));
        }
    }

    /// <summary>
    /// <see cref="TravelLift(Point2, Point2, long, FilamentSettings, double, double, List{MotionRequest}, long?)"/> 的折线形式：抬升施加在第一段（斜线抬升的水平长度、
    /// 螺旋的方向都按第一段），其后各点在抬升高度只走 XY，最后落 Z。两点折线与直线形式相同。
    /// </summary>
    public static void TravelLift(IReadOnlyList<Point2> path, long layerZ, FilamentSettings f, double travelFeed, double zFeed, List<MotionRequest> output, long? landZ = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(output);
        if (path.Count == 2)
        {
            TravelLift(path[0], path[1], layerZ, f, travelFeed, zFeed, output, landZ);
            return;
        }

        if (!CanLift(layerZ, f))
        {
            output.Add(new MotionRequest(MotionKind.Travel, path[1].X, path[1].Y, 0, true, false, 0, travelFeed));
            TravelRest(path, output, landZ is long lz && lz != layerZ ? lz : null);
            return;
        }

        int before = output.Count;
        TravelLift(path[0], path[1], layerZ, f, travelFeed, zFeed, output, landZ);
        MotionRequest land = output[^1]; // 直线形式最后一条为落 Z：挪到折线末点之后
        output.RemoveAt(output.Count - 1);
        if (output.Count == before)
        {
            throw new InvalidOperationException("polyline travel lift produced no first segment");
        }

        TravelRest(path, output);
        output.Add(land);
    }

    /// <summary>两点 XY 距离（nm，binary64 求值后取整）。</summary>
    public static long TravelLengthNm(Point2 a, Point2 b) => RoundNm(Length(a, b));

    /// <summary>
    /// 当前 Z 是否允许抬升：z_hop &gt; 0 且 <c>retract_lift_above</c> ≤ Z ≤ <c>retract_lift_below</c>，两端都含；<c>retract_lift_below</c> = 0 表示上方不限。
    /// Z 为打印坐标，比较时加 <c>z_offset</c>：原版比的是写出器 Z〔Lix GCodeWriter.cpp〕。
    /// </summary>
    /// <summary>
    /// <c>retract_lift_enforce</c>：本次回抽可否抬升〔Lix GCode.cpp GCode::retract 的 can_lift〕。All Surfaces 恒可；写出层号为 0 时 Bottom Only、Top and Bottom 可；
    /// 其余 Top Only、Top and Bottom 只在上一条非缝隙填充的挤出为顶面或熨烫时可；其余不可。<paramref name="layerNum"/> 为原版 <c>m_layer_index</c>（换层那次回抽已是新层）；
    /// <paramref name="lastFillRole"/> 为原版 <c>m_last_notgapfill_extrusion_role</c>（缝隙填充不更新，跨层不复位，塔段不更新；还没有时为 null）。
    /// </summary>
    public static bool SurfaceAllowsLift(LiftEnforce enforce, int layerNum, ExtrusionRole? lastFillRole)
    {
        bool top = lastFillRole is ExtrusionRole.TopSurface or ExtrusionRole.Ironing;
        if (enforce == LiftEnforce.AllSurfaces)
        {
            return true;
        }

        if (layerNum == 0 && (enforce is LiftEnforce.BottomOnly or LiftEnforce.TopAndBottom))
        {
            return true;
        }

        return (enforce is LiftEnforce.TopOnly or LiftEnforce.TopAndBottom) && top;
    }

    private static readonly ConditionalWeakTable<FilamentSettings, FilamentSettings> NoLiftCopies = new();

    public static FilamentSettings LiftView(FilamentSettings f, bool allowed)
    {
        ArgumentNullException.ThrowIfNull(f);
        return allowed ? f : NoLiftCopies.GetValue(f, x => x with { ZHopNm = 0 });
    }

    public static bool CanLift(long zNm, FilamentSettings f)
    {
        ArgumentNullException.ThrowIfNull(f);
        long z = zNm + f.ZOffsetNm;
        return f.ZHopNm > 0 && z >= f.RetractLiftAboveNm && (f.RetractLiftBelowNm == 0 || z <= f.RetractLiftBelowNm);
    }

    public static double SlopeLengthNm(long zHopNm, double slopeRad) => zHopNm / Math.Tan(slopeRad);

    public static double SpiralRadiusNm(long zHopNm, double slopeRad) => zHopNm / (2.0 * Math.PI * Math.Atan(slopeRad));

    /// <summary>按路径与耗材设置擦嘴（便捷重载）：路径种类由 <see cref="ExtrusionPath.Closed"/> 与 <see cref="PathAttributes.LoopWithGap"/> 决定。<paramref
    /// name="start"/> 非 null 时擦嘴从该点起、目标点不变。</summary>
    public static long Wipe(ExtrusionPath path, FilamentSettings f, double wipeSpeed, long retractNm, List<MotionRequest> output, bool xyOnly = false, Point2? start = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(f);
        if (path.ScarfWipe is { } scarf)
        {
            // 斜接缝环：沿平段与结束段擦嘴，起点为本路径终点，按带间隙环的口径。
            var wipePts = new Point2[scarf.Length + 1];
            scarf.CopyTo(wipePts, 0);
            wipePts[^1] = path.Points[^1];
            return Wipe(wipePts, WipePathKind.LoopWithGap, f.Wipe, f.WipeDistanceNm, wipeSpeed, retractNm, f.RetractSpeed, output, xyOnly, f.RetractBeforeWipe, f.RetractAfterWipe, start);
        }

        if (path.WipeTrail is { } trail)
        {
            // 多段变线宽开放墙线：沿整条墙线反向回走。
            return Wipe(trail, WipePathKind.Open, f.Wipe, f.WipeDistanceNm, wipeSpeed, retractNm, f.RetractSpeed, output, xyOnly, f.RetractBeforeWipe, f.RetractAfterWipe, start);
        }

        if (path.Attributes.TreeSupportWipe && !path.Closed && !path.Attributes.LoopWithGap)
        {
            // 树形支撑的单条支撑路径〔Lix GCode.cpp extrude_path、Wipe::wipe〕：擦嘴路径不反向。首末点距 ≤ 0.2 mm 时取整条路径，否则从首点起找离末点最近、且已在 0.2 mm 内的点，
            // 取它之后的点到末点（找不到时只剩末点，擦嘴长 0：原版仍写 ;WIPE_START / ;WIPE_END，回抽在其后全额写出）。
            ReadOnlySpan<Point2> pts = path.Points;
            int from = TreeSupportWipeFrom(pts);
            return Wipe(pts[from..], WipePathKind.LoopWithGap, f.Wipe, f.WipeDistanceNm, wipeSpeed, retractNm, f.RetractSpeed, output, xyOnly, f.RetractBeforeWipe, f.RetractAfterWipe, start, emptyMarkers: true);
        }

        WipePathKind kind = path.Closed ? WipePathKind.ClosedLoop
            : path.Attributes.LoopWithGap ? WipePathKind.LoopWithGap
            : WipePathKind.Open;
        return Wipe(path.Points, kind, f.Wipe, f.WipeDistanceNm, wipeSpeed, retractNm, f.RetractSpeed, output, xyOnly, f.RetractBeforeWipe, f.RetractAfterWipe, start);
    }

    /// <summary>树形支撑单条路径的擦嘴路径起点下标〔Lix GCode.cpp〕：首末点距不大于 0.2 mm 时为 0；否则取距末点最近且已在 0.2 mm 内的点之前一点；走完没停时为末点下标。</summary>
    internal static int TreeSupportWipeFrom(ReadOnlySpan<Point2> pts)
    {
        const double Near = 200_000; // scale_(0.2)
        int n = pts.Length;
        if (n < 2 || !(Length(pts[0], pts[n - 1]) > Near))
        {
            return 0;
        }

        double min = Near;
        int i = 0;
        for (; i < n; i++)
        {
            double d = Length(pts[i], pts[n - 1]);
            if (d < min)
            {
                min = d;
            }

            if (min < Near && d > min)
            {
                break;
            }
        }

        return i == n ? n - 1 : i - 1; // i ≥ 1：首点到末点距 > 0.2 mm，首点处不会停
    }

    /// <summary>
    /// 回抽 + 擦嘴。<paramref name="points"/> 为刚打印路径；终点：闭合环为 Points[0]，其余为 Points[^1]。
    /// 产出顺序：[原地回抽 R − E_w（&gt; 0 时）] → WipeStart → 擦嘴段（E 按段长比例分配，最后一段取差额，Σ = E_w 精确）→ WipeEnd。擦嘴关闭或可用长度为 0 时只原地回抽 R；<paramref
    /// name="retractNm"/> ≤ 0 时不产出。
    /// 速度单位 mm/s。返回 E_w（nm）。<paramref name="xyOnly"/>（对象片段出口）：擦嘴只走 XY、各段 E = 0，不产出回抽（由调用方在 <c>EXCLUDE_OBJECT_END</c> 之后原地全额写出），返回 0。
    /// </summary>
    public static long Wipe(
        ReadOnlySpan<Point2> points,
        WipePathKind kind,
        bool wipeEnabled,
        long wipeDistanceNm,
        double wipeSpeed,
        long retractNm,
        double retractSpeed,
        List<MotionRequest> output,
        bool xyOnly = false,
        double beforeFraction = 0,
        double afterFraction = 0,
        Point2? startOverride = null,
        bool emptyMarkers = false)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (retractNm <= 0)
        {
            return 0;
        }

        double retractFeed = 60.0 * retractSpeed;
        // v_w 下限 10 mm/s〔Lix GCode.cpp：回抽分配与擦嘴写出都用 max(v_w, 10)〕。
        if (!double.IsNaN(wipeSpeed))
        {
            wipeSpeed = Math.Max(wipeSpeed, MinWipeSpeedMmS);
        }

        if (emptyMarkers && points.Length == 1 && wipeEnabled && wipeDistanceNm > 0 && wipeSpeed > 0)
        {
            // 擦嘴路径只剩当前位置（树形支撑）：擦嘴中回抽为 0，擦前原地 R_b = b·R，;WIPE_START、擦嘴速度、;WIPE_END，其余回抽在其后一次写出。只走 XY 时只出标记与速度。
            long before = xyOnly ? 0 : RoundNm(retractNm * beforeFraction);
            if (before > 0)
            {
                output.Add(new MotionRequest(MotionKind.Retract, 0, 0, 0, false, false, -before, retractFeed));
            }

            output.Add(MotionRequest.Marker(MotionKind.WipeStart));
            output.Add(new MotionRequest(MotionKind.Feed, 0, 0, 0, false, false, 0, 60.0 * wipeSpeed));
            output.Add(MotionRequest.Marker(MotionKind.WipeEnd));
            if (!xyOnly && retractNm - before > 0)
            {
                output.Add(new MotionRequest(MotionKind.Retract, 0, 0, 0, false, false, -(retractNm - before), retractFeed));
            }

            return 0;
        }

        if (!wipeEnabled || wipeDistanceNm <= 0 || points.Length < 2 || !(wipeSpeed > 0))
        {
            if (!xyOnly)
            {
                output.Add(new MotionRequest(MotionKind.Retract, 0, 0, 0, false, false, -retractNm, retractFeed));
            }

            return 0;
        }

        Point2 start;
        Point2[] targets;
        int n = points.Length;
        switch (kind)
        {
            case WipePathKind.ClosedLoop:
                // E = P0，沿环向前一整圈：P1 … P(n−1)、P0。
                start = points[0];
                targets = new Point2[n];
                for (int i = 1; i < n; i++)
                {
                    targets[i - 1] = points[i];
                }

                targets[n - 1] = points[0];
                break;
            case WipePathKind.LoopWithGap:
                // E = P(n−1)，越过间隙直接走向接缝后的第一个顶点 P1（不经过接缝 P0），再沿环向前〔Lix GCode.cpp Wipe::wipe：擦嘴路径 = 当前位置 + path.points[1..]〕。
                start = points[n - 1];
                targets = points[1..].ToArray();
                break;
            default:
                // 开放路径：反向回走 P(n−2) … P0。
                start = points[n - 1];
                targets = new Point2[n - 1];
                for (int i = 0; i < n - 1; i++)
                {
                    targets[i] = points[n - 2 - i];
                }

                break;
        }

        if (startOverride is Point2 so)
        {
            start = so; // 外墙环收尾内移后从内移点起〔Lix GCode.cpp Wipe::wipe〕
        }

        double available = 0;
        Point2 prev = start;
        foreach (Point2 t in targets)
        {
            available += Length(prev, t);
            prev = t;
        }

        long d = Math.Min(wipeDistanceNm, RoundNm(available));
        if (d <= 0)
        {
            if (!xyOnly)
            {
                output.Add(new MotionRequest(MotionKind.Retract, 0, 0, 0, false, false, -retractNm, retractFeed));
            }

            return 0;
        }

        // 擦嘴段：走满 d（最后一段在线段内插值并取整到 nm）。
        var moves = new List<(Point2 P, double Len)>();
        double walked = 0;
        prev = start;
        foreach (Point2 t in targets)
        {
            double len = Length(prev, t);
            if (len <= 0)
            {
                continue;
            }

            double remaining = d - walked;
            if (len >= remaining)
            {
                double s = remaining / len;
                Point2 end = len == remaining
                    ? t
                    : new Point2(prev.X + RoundNm((t.X - prev.X) * s), prev.Y + RoundNm((t.Y - prev.Y) * s));
                moves.Add((end, remaining));
                walked = d;
                break;
            }

            moves.Add((t, len));
            walked += len;
            prev = t;
        }

        // 回抽三段〔Lix GCode.cpp calculateWipeRetractionLengths、retract〕：擦后 R_a = a·R；擦嘴中 E_w = min((1 − b)·R − R_a, 回抽速度 × D ÷ v_w)（nm，不小于 0）；
        // 擦前原地 R_b = R − R_a − E_w。只走 XY 时为 0（回抽全额挪到片段之外）。
        long ew = 0, pre = 0, post = 0;
        if (!xyOnly)
        {
            long before = RoundNm(retractNm * beforeFraction);
            post = RoundNm(retractNm * afterFraction);
            long rest = retractNm - before - post;
            ew = rest <= 0 ? 0 : Math.Min(rest, RoundNm(retractSpeed * d / wipeSpeed));
            pre = retractNm - post - ew;
        }

        if (pre > 0)
        {
            output.Add(new MotionRequest(MotionKind.Retract, 0, 0, 0, false, false, -pre, retractFeed));
        }

        output.Add(MotionRequest.Marker(MotionKind.WipeStart));
        double wipeFeed = 60.0 * wipeSpeed;
        double total = 0;
        foreach ((Point2 _, double len) in moves)
        {
            total += len;
        }

        var es = new long[moves.Count];
        long assigned = 0;
        for (int i = 0; i < moves.Count; i++)
        {
            es[i] = i == moves.Count - 1 ? ew - assigned : RoundNm(ew * (moves[i].Len / total));
            assigned += es[i];
        }

        // 末段只有几 nm 时前面各段的取整可能超出 E_w，差额为负：并入前一段，末段取 0，使每段都是回抽（不出正向的只含 E 行）。
        if (moves.Count >= 2 && es[^1] < 0)
        {
            es[^2] += es[^1];
            es[^1] = 0;
        }

        for (int i = 0; i < moves.Count; i++)
        {
            output.Add(new MotionRequest(MotionKind.WipeMove, moves[i].P.X, moves[i].P.Y, 0, true, false, -es[i], wipeFeed));
        }

        output.Add(MotionRequest.Marker(MotionKind.WipeEnd));
        if (post > 0)
        {
            output.Add(new MotionRequest(MotionKind.Retract, 0, 0, 0, false, false, -post, retractFeed));
        }

        return ew;
    }

    /// <summary>
    /// 层内空驶（调用方保证已按需回抽）。不能抬升（<see cref="CanLift"/> 为假）时为一条直线空驶。Auto / Slope：第一条移动同时升到 Z + z_hop，水平长度 z_hop ÷ tan θ，其后在抬升高度走完，再落 Z；
    /// Normal：竖直升 → 空驶 → 落 Z；Spiral：螺旋抬升 → 空驶 → 落 Z。<paramref name="travelFeed"/> 加在第一条空驶上；<paramref name="zFeed"/> 加在 ZMove 上（0 = 沿用当前 F）。
    /// <paramref name="landZ"/>：最后落到的 Z（缺省层顶；斜接缝为斜坡起点 Z，不能抬升时与 XY 合成一条）。
    /// </summary>
    public static void TravelLift(
        Point2 from,
        Point2 to,
        long layerZ,
        FilamentSettings f,
        double travelFeed,
        double zFeed,
        List<MotionRequest> output,
        long? landZ = null)
    {
        ArgumentNullException.ThrowIfNull(f);
        ArgumentNullException.ThrowIfNull(output);
        if (from == to)
        {
            return;
        }

        if (!CanLift(layerZ, f))
        {
            output.Add(landZ is long lz && lz != layerZ
                ? new MotionRequest(MotionKind.Travel, to.X, to.Y, lz, true, true, 0, travelFeed)
                : new MotionRequest(MotionKind.Travel, to.X, to.Y, 0, true, false, 0, travelFeed));
            return;
        }

        long lifted = layerZ + f.ZHopNm;
        switch (f.ZHopType)
        {
            case ZHopType.Normal:
                output.Add(new MotionRequest(MotionKind.ZMove, 0, 0, lifted, false, true, 0, zFeed, Comment: LiftComment));
                output.Add(new MotionRequest(MotionKind.TravelRestZ, to.X, to.Y, lifted, true, true, 0, travelFeed));
                break;
            case ZHopType.Spiral:
                output.Add(new MotionRequest(MotionKind.Feed, 0, 0, 0, false, false, 0, travelFeed, Comment: SpiralLiftComment));
                foreach (MotionRequest r in SpiralLift(from, to, layerZ, f.ZHopNm, f.TravelSlopeRad, f.SpiralSegments))
                {
                    output.Add(r);
                }

                output.Add(new MotionRequest(MotionKind.TravelRestZ, to.X, to.Y, lifted, true, true, 0, 0));
                break;
            default:
                {
                    double len = Length(from, to);
                    double slope = SlopeLengthNm(f.ZHopNm, f.TravelSlopeRad);
                    if (len <= slope)
                    {
                        output.Add(new MotionRequest(MotionKind.Travel, to.X, to.Y, lifted, true, true, 0, travelFeed));
                    }
                    else
                    {
                        double s = slope / len;
                        long x = from.X + RoundNm((to.X - from.X) * s);
                        long y = from.Y + RoundNm((to.Y - from.Y) * s);
                        output.Add(new MotionRequest(MotionKind.Travel, x, y, lifted, true, true, 0, travelFeed));
                        output.Add(new MotionRequest(MotionKind.TravelRestZ, to.X, to.Y, lifted, true, true, 0, 0));
                    }

                    break;
                }
        }

        output.Add(new MotionRequest(MotionKind.ZMove, 0, 0, landZ ?? layerZ, false, true, 0, zFeed, Comment: RestoreZComment));
    }

    /// <summary>
    /// 自动抬升的类型〔Lix GCode.cpp needs_retraction〕：<c>z_hop_types</c> 为 Auto Lift 时，空驶第一段截到 max(z_hop) ÷ tan(travel_slope) 长后穿过本层悬垂区则改走螺旋，
    /// 否则照旧斜线抬升。<paramref name="maxZHopNm"/> 为全部耗材 <c>z_hop</c> 的最大值。
    /// </summary>
    /// <summary>全部耗材 <c>z_hop</c> 的最大值（nm，不小于 0）。</summary>
    internal static long MaxZHopNm(WriterSettings s)
    {
        ArgumentNullException.ThrowIfNull(s);
        long m = 0;
        foreach (FilamentSettings f in s.Filaments)
        {
            m = Math.Max(m, f.ZHopNm);
        }

        return m;
    }

    internal static FilamentSettings AutoLift(FilamentSettings lf, FilamentSettings fil, Point2 from, Point2 to, long maxZHopNm, Paths.RetractZones zones)
    {
        ArgumentNullException.ThrowIfNull(lf);
        ArgumentNullException.ThrowIfNull(fil);
        ArgumentNullException.ThrowIfNull(zones);
        if (fil.ZHopType != ZHopType.Auto || lf.ZHopType != ZHopType.Auto || from == to)
        {
            return lf;
        }

        float thresh = (float)(maxZHopNm / Math.Tan(fil.TravelSlopeRad));
        double len = Length(from, to);
        Point2 b = to;
        if (len > thresh)
        {
            double k = thresh / len;
            b = new Point2(from.X + RoundNm((to.X - from.X) * k), from.Y + RoundNm((to.Y - from.Y) * k));
        }

        return zones.ThroughOverhang(from, b) ? lf with { ZHopType = ZHopType.Spiral } : lf;
    }

    public const string LiftComment = "normal lift Z";

    /// <summary>螺旋抬升的说明：折线写法在其前的 F 行上，圆弧写法在 G3 行上〔Lix GCodeWriter.cpp〕。</summary>
    public const string SpiralLiftComment = "spiral lift Z";

    public const string RestoreZComment = "restore layer Z";

    /// <summary>
    /// 换层螺旋抬升：start 在圆周上，圆心在 start→toward 方向的左法向上，半径 ρ = z_hop ÷ (2π·atan θ)；逆时针走，于是第一步的切向即目标方向；
    /// <paramref name="segments"/> 段走满一周，第 k 点 Z = z0 + HalfUp(z_hop·k, segments)，最后一点为 start 本身。toward = start 时退化为 <see
    /// cref="SpiralLiftToolchange"/>。
    /// </summary>
    public static MotionRequest[] SpiralLift(Point2 start, Point2 toward, long z0, long zHop, double slopeRad, int segments = SpiralSegments)
    {
        double len = Length(start, toward);
        if (len <= 0)
        {
            return SpiralLiftToolchange(start, z0, zHop, slopeRad, segments);
        }

        // 单位方向 u，左法向 n = (−u_y, u_x)；圆心 c = start + ρ·n，start 处的极角为 atan2(−n)。
        double ux = (toward.X - start.X) / len;
        double uy = (toward.Y - start.Y) / len;
        return Spiral(start, -uy, ux, z0, zHop, slopeRad, segments);
    }

    public static MotionRequest[] SpiralLiftToolchange(Point2 start, long z0, long zHop, double slopeRad, int segments = SpiralSegments) =>
        Spiral(start, 1.0, 0.0, z0, zHop, slopeRad, segments);

    /// <summary>
    /// 有塔换刀第 6 步的螺旋：折线写法照原版以写出器位置 <paramref name="writerPos"/>（进塔点）为起点，各点都写 XY。
    /// 圆弧写法（<paramref name="arc"/>）的 <c>G3 Z I J P1</c> 不带 XY，固件绕喷嘴实际位置 <paramref name="actualPos"/> 走圈：原版按写出器位置判圈是否在区内，不在时写竖直抬升；
    /// 在时本函数改以实际位置规划（写出的字节不变），由调用方的贴边退化按真实的圈再判。实际位置未知时圆弧写法一律竖直抬升。结果追加到 <paramref name="output"/>。
    /// 返回在此按写出器位置的圈贴边退化的段数（0 或 1），写出器据此发 W-GC-036（与 <see cref="FitLiftToBed"/> 的返回值同义）。
    /// </summary>
    public static int TowerToolchangeSpiral(List<MotionRequest> output, Point2 writerPos, Point2? actualPos, long z0, long zHop, double slopeRad, int segments,
        bool arc, Geo.BoundingBox2 area, Slicing.TaskTranslation t, long toleranceNm)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (!arc)
        {
            output.AddRange(SpiralLiftToolchange(writerPos, z0, zHop, slopeRad, segments));
            return 0;
        }

        var planned = new List<MotionRequest>(SpiralLiftToolchange(writerPos, z0, zHop, slopeRad, segments));
        ArcSpirals(planned);
        int offBed = FitLiftToBed(planned, area, t, toleranceNm);
        if (actualPos is not Point2 real || offBed > 0)
        {
            output.Add(new MotionRequest(MotionKind.ZMove, 0, 0, z0 + zHop, false, true, 0, 0, Comment: LiftComment));
            return offBed;
        }

        output.AddRange(SpiralLiftToolchange(real, z0, zHop, slopeRad, segments));
        return 0;
    }

    /// <summary>
    /// 螺旋抬升改写为圆弧（<c>enable_arc_fitting</c> 开）〔Lix GCodeWriter.cpp _spiral_travel_to_z：不画折线，写 <c>G17</c> 与一条 <c>G3 Z I J P1  F</c>，F 在圆弧行上〕：
    /// 每串连续的 <see cref="MotionKind.LiftTravel"/> 换成一条 <see cref="MotionKind.LiftArc"/>；紧挨在前的 <see cref="MotionKind.Feed"/> 并入圆弧行。写出器与层时间模型在贴边退化之前调用。
    /// </summary>
    public static void ArcSpirals(List<MotionRequest> requests)
    {
        ArgumentNullException.ThrowIfNull(requests);
        int i = 0;
        while (i < requests.Count)
        {
            if (requests[i].Kind != MotionKind.LiftTravel)
            {
                i++;
                continue;
            }

            int j = i;
            while (j + 1 < requests.Count && requests[j + 1].Kind == MotionKind.LiftTravel)
            {
                j++;
            }

            MotionRequest first = requests[i], last = requests[j];
            double feed = 0;
            int from = i;
            if (i > 0 && requests[i - 1].Kind == MotionKind.Feed)
            {
                feed = requests[i - 1].FeedMmPerMin;
                from = i - 1;
            }

            requests.RemoveRange(from, j - from + 1);
            requests.Insert(from, new MotionRequest(MotionKind.LiftArc, last.X, last.Y, last.Z, true, true, 0, feed, first.I, first.J));
            i = from + 1;
        }
    }

    public static double LiftArcLengthNm(MotionRequest arc, long z0)
    {
        double r = Math.Sqrt(((double)arc.I * arc.I) + ((double)arc.J * arc.J));
        double xy = 2.0 * Math.PI * r;
        double dz = arc.Z - (double)z0;
        return Math.Sqrt((xy * xy) + (dz * dz));
    }

    /// <summary>
    /// 螺旋抬升贴边退化（换刀前第 6 步同样适用）：连续的螺旋折线点（<see cref="MotionKind.LiftTravel"/>）只要有一点落在 <paramref name="printableAreaBed"/>（外扩 <paramref
    /// name="toleranceNm"/>）之外，
    /// 整段就地替换为一条竖直 Z 移动（Z 取该段最高点，抬升量不变、XY 不动）。返回被替换的段数（写出器据此发 W-GC-036）。写出器与层时间模型共用。
    /// </summary>
    public static int FitLiftToBed(List<MotionRequest> requests, Geo.BoundingBox2 printableAreaBed, Slicing.TaskTranslation t, long toleranceNm)
    {
        ArgumentNullException.ThrowIfNull(requests);
        Geo.BoundingBox2 a = printableAreaBed;
        int replaced = 0;
        int i = 0;
        while (i < requests.Count)
        {
            if (requests[i].Kind == MotionKind.LiftArc)
            {
                // 圆弧写法：整圈须在 printable_area 内（原版 spiral_lift_fits_printable_area：圆心在区内且离各边不小于半径；矩形区即圆的外包在区内）。
                // 不在时退化同折线：竖直抬升；并入的空驶 F 放回抬升之前，与折线退化的输出相同。
                MotionRequest r = requests[i];
                Point2 c = t.ToBed(new Point2(r.X + r.I, r.Y + r.J));
                long rad = RoundNm(Math.Sqrt(((double)r.I * r.I) + ((double)r.J * r.J)));
                bool offBed = c.X - rad < a.Min.X - toleranceNm || c.X + rad > a.Max.X + toleranceNm || c.Y - rad < a.Min.Y - toleranceNm || c.Y + rad > a.Max.Y + toleranceNm;
                if (!offBed)
                {
                    i++;
                    continue;
                }

                requests[i] = new MotionRequest(MotionKind.ZMove, 0, 0, r.Z, false, true, 0, 0, Comment: LiftComment);
                if (r.FeedMmPerMin > 0)
                {
                    requests.Insert(i, new MotionRequest(MotionKind.Feed, 0, 0, 0, false, false, 0, r.FeedMmPerMin));
                    i++;
                }

                replaced++;
                i++;
                continue;
            }

            if (requests[i].Kind != MotionKind.LiftTravel)
            {
                i++;
                continue;
            }

            int j = i;
            bool outside = false;
            long top = long.MinValue;
            while (j < requests.Count && requests[j].Kind == MotionKind.LiftTravel)
            {
                Point2 b = t.ToBed(new Point2(requests[j].X, requests[j].Y));
                outside |= b.X < a.Min.X - toleranceNm || b.X > a.Max.X + toleranceNm || b.Y < a.Min.Y - toleranceNm || b.Y > a.Max.Y + toleranceNm;
                top = Math.Max(top, requests[j].Z);
                j++;
            }

            if (outside)
            {
                requests.RemoveRange(i, j - i);
                requests.Insert(i, new MotionRequest(MotionKind.ZMove, 0, 0, top, false, true, 0, 0, Comment: LiftComment));
                if (i > 0 && requests[i - 1] is { Kind: MotionKind.Feed, Comment: SpiralLiftComment } fr)
                {
                    requests[i - 1] = fr with { Comment = null }; // 退化为竖直抬升：原版不写螺旋的 F 行，说明归抬升行
                }
                replaced++;
                j = i + 1;
            }

            i = j;
        }

        return replaced;
    }

    /// <summary>
    /// 恢复：r_f &gt; 0 时恢复 r_f + 额外量（调用方按是否刚换刀选 <c>retract_restart_extra</c> 或
    /// <c>…_toolchange</c>）；r_f = 0（含首次换上的耗材）时不恢复，返回 null。
    /// </summary>
    public static MotionRequest? Deretract(long retractedNm, long restartExtraNm, double deretractSpeed)
    {
        if (retractedNm <= 0)
        {
            return null;
        }

        return new MotionRequest(MotionKind.Deretract, 0, 0, 0, false, false, retractedNm + restartExtraNm, 60.0 * deretractSpeed);
    }

    // 圆心方向单位向量 (nx, ny)：c = start + ρ·n；start 极角 θ0 = atan2(−ny, −nx)，逆时针每段 2π/segments。
    private static MotionRequest[] Spiral(Point2 start, double nx, double ny, long z0, long zHop, double slopeRad, int segments)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(segments, 1);
        double rho = SpiralRadiusNm(zHop, slopeRad);
        double cx = rho * nx;
        double cy = rho * ny;
        double theta0 = Math.Atan2(-ny, -nx);
        long centerX = RoundNm(cx);   // 圆心偏移（原版 ij_offset），圆弧写法用（ArcSpirals）
        long centerY = RoundNm(cy);
        var result = new MotionRequest[segments];
        for (int k = 1; k <= segments; k++)
        {
            long z = z0 + (long)Rounding.HalfUp((Int128)zHop * k, segments);
            long x;
            long y;
            if (k == segments)
            {
                x = start.X;
                y = start.Y;
            }
            else
            {
                double phi = theta0 + (2.0 * Math.PI * k / segments);
                x = start.X + RoundNm(cx + (rho * Math.Cos(phi)));
                y = start.Y + RoundNm(cy + (rho * Math.Sin(phi)));
            }

            result[k - 1] = new MotionRequest(MotionKind.LiftTravel, x, y, z, true, true, 0, 0, centerX, centerY);
        }

        return result;
    }

    private static double Length(Point2 a, Point2 b)
    {
        double dx = (double)b.X - a.X;
        double dy = (double)b.Y - a.Y;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }

    // binary64 的 nm 值 → 整数 nm（半上取整）；越界为编程错误。
    private static long RoundNm(double nm)
    {
        ConversionResult r = LengthConversion.FromUnits(nm, 1);
        return r.IsOk ? r.Value : throw new OverflowException("length out of nm range");
    }
}
