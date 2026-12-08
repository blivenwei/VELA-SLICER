using SlicerNet.Core.Validation.Parsing;
using System;
using SlicerNet.Core.Numerics;
using SlicerNet.Core.Validation.State;

namespace SlicerNet.Core.Validation.Rules.U1;

/// <summary>
/// 越界【安全】：X-BOUNDS.1–5。
/// X-BOUNDS.1：只有一轴已知时按多边形在该轴上的投影判定；带挤出的圆弧，其外凸包络（起点、终点与圆弧经过的象限极值点）
/// 落在 <c>bed_exclude_area</c> 内也拦截。
/// X-BOUNDS.5：写法合法的 G2/G3，外凸极值点越界，或起点未知等使外凸范围无法确定。固件拒绝的写法归 X-STRUCTURE.9，此处不报。
/// X-BOUNDS.6 / .7：挤出点（带挤出的圆弧另按外凸包络）落在当前头的 <c>extruder_printable_area</c> 之外，
/// 或终点 Z 高于当前头非 0 的 <c>extruder_printable_height</c>；当前头为生效 <c>T</c> 换算的物理头，未知时不判。
/// </summary>
public sealed class BoundsRule : ValidationRule
{
    private long tolXy;
    private long zFloor;
    private long zCeilingTol;

    public override string Id => "X-BOUNDS";

    public override RuleScope Scope => RuleScope.Safety;

    public override void OnBegin(RuleContext context)
    {
        tolXy = context.Rules.Tolerance("bounds_xy_mm").Micros;
        zFloor = context.Rules.Tolerance("z_floor_mm").Micros;
        zCeilingTol = context.Rules.Tolerance("z_ceiling_mm").Micros;
    }

    /// <summary>
    /// 运动执行前的判定（状态为本行之前），均为偏严：
    /// <c>RESTORE_GCODE_STATE</c> 之后坐标 / E 模式未知时给出轴或 E → X-BOUNDS.4；
    /// 相对模式下从未知位置出发——XY 位移超过可打印区在该轴的跨度 → X-BOUNDS.1；Z 位移超过可打印高度 → X-BOUNDS.2；
    /// 已有打印件（H_max &gt; 0 或不确定）时向下的相对 Z → V-A.9；
    /// 已有打印件、起点 Z 未知时给出 X 或 Y 的运动（喷头沿未知高度斜向移动）→ V-A.9。
    /// </summary>
    public override void OnLine(RuleContext context, GcodeLine line)
    {
        if (line.IsMalformed || line.Kind != CommandKind.Standard || line.Letter != 'G' || line.Code is < 0 or > 3)
        {
            return;
        }

        var s = context.State;
        bool hx = line.TryGetValue('X', out var vx), hy = line.TryGetValue('Y', out var vy), hz = line.TryGetValue('Z', out var vz);
        bool axes = line.TryGetParameter('X', out _) || line.TryGetParameter('Y', out _) || line.TryGetParameter('Z', out _);
        long n = line.LineNumber;
        if ((s.XyzModeUnknown && axes) || (s.EModeIndeterminate && line.TryGetParameter('E', out _)))
        {
            context.Report("X-BOUNDS.4", Severity.Block, n, "X-BOUNDS.4.mode");
            return;
        }

        // V-A.9 的 (e)(f) 与 CollisionRule 同口径：收尾区（最后一个 PRINT_END 之后）不查，其中的运动由 X-STRUCTURE.20 拦截。
        // 偏严：G92 改过、或 SET_GCODE_OFFSET 偏移未知的轴上给出坐标，逻辑终点已知而物理终点未知，越界（X-BOUNDS.1 / .2 / .3）无从判断。
        bool gx = line.TryGetParameter('X', out _), gy = line.TryGetParameter('Y', out _), gz = line.TryGetParameter('Z', out _);
        string? shifted = gx && (s.XOffset || s.GcodeOffsetX is null) ? "X" : gy && (s.YOffset || s.GcodeOffsetY is null) ? "Y" : gz && (s.ZOffset || s.GcodeOffsetZ is null) ? "Z" : null;
        if (shifted is not null)
        {
            context.Report("X-BOUNDS.4", Severity.Block, n, "X-BOUNDS.4.offset", ("axes", shifted));
            return;
        }

        // 绝对 E 模式（G90 且 M82）下 E 坐标未知（T、会移动的宏、RESTORE_GCODE_STATE、不带 E 的 G92 之后）时给出 E：增量无法确定，
        // 可能是一次大回抽或大挤出（偏严）。
        if (!s.RelativeE && !s.EModeIndeterminate && !s.EKnown && line.TryGetValue('E', out _))
        {
            context.Report("X-RETRACT.1", Severity.Block, n, "X-RETRACT.1.unknown_e");
        }

        bool printed = ((s.Hmax ?? 0) > 0 || s.HmaxUncertain) && !(context.Structure.LastPrintEndLine is long end && n > end);
        if (!s.AbsoluteXyz)
        {
            var area = context.Limits.PrintableArea;
            if (hx && s.Position.X is null && !area.IsEmpty && Math.Abs(vx.Micros) > area.MaxX - area.MinX + tolXy)
            {
                context.Report("X-BOUNDS.1", Severity.Block, n, "X-BOUNDS.1.relative", ("axis", "X"), ("distance", RuleText.Num(vx)));
            }

            if (hy && s.Position.Y is null && !area.IsEmpty && Math.Abs(vy.Micros) > area.MaxY - area.MinY + tolXy)
            {
                context.Report("X-BOUNDS.1", Severity.Block, n, "X-BOUNDS.1.relative", ("axis", "Y"), ("distance", RuleText.Num(vy)));
            }

            if (hz && s.Position.Z is null)
            {
                if (Math.Abs(vz.Micros) > context.Limits.PrintableHeight + zCeilingTol)
                {
                    context.Report("X-BOUNDS.2", Severity.Block, n, "X-BOUNDS.2.relative", ("distance", RuleText.Num(vz)));
                }
                else if (vz.Micros < 0 && printed)
                {
                    context.Report("V-A.9", Severity.Block, n, "V-A.9.e", ("distance", RuleText.Num(vz)));
                }
                else if (vz.Micros < 0)
                {
                    // 自查 Q-5（偏严）：尚无打印件时，从未知 Z 向下的相对移动同样可能撞床。
                    context.Report("X-BOUNDS.3", Severity.Block, n, "X-BOUNDS.3.relative", ("distance", RuleText.Num(vz)));
                }
            }
        }

        if (printed && s.Position.Z is null && (line.TryGetParameter('X', out _) || line.TryGetParameter('Y', out _)) && !(s.ZCause == ZUnknownCause.Preserving))
        {
            context.Report("V-A.9", Severity.Block, n, "V-A.9.f");
        }
    }

    public override void OnMove(RuleContext context, in MoveEvent move)
    {
        var limits = context.Limits;
        var area = limits.PrintableArea;
        var end = move.End;
        if (end.X is long x && end.Y is long y)
        {
            if (area.IsOutsideBy(x, y, tolXy))
            {
                context.Report("X-BOUNDS.1", Severity.Block, move.Line, "X-BOUNDS.1.outside", ("x", RuleText.Mm(x)), ("y", RuleText.Mm(y)));
            }
            else if (move.IsExtrusion && limits.BedExcludeArea.Contains(x, y))
            {
                context.Report("X-BOUNDS.1", Severity.Block, move.Line, "X-BOUNDS.1.exclude", ("x", RuleText.Mm(x)), ("y", RuleText.Mm(y)));
            }
        }
        else if (end.X is long xo && area.IsOutsideXBy(xo, tolXy))
        {
            context.Report("X-BOUNDS.1", Severity.Block, move.Line, "X-BOUNDS.1.outside_x", ("x", RuleText.Mm(xo)));
        }
        else if (end.Y is long yo && area.IsOutsideYBy(yo, tolXy))
        {
            context.Report("X-BOUNDS.1", Severity.Block, move.Line, "X-BOUNDS.1.outside_y", ("y", RuleText.Mm(yo)));
        }

        if (move.Arc is ArcGeometry arc)
        {
            CheckArc(context, move, arc, area);
        }

        if (end.Z is long z)
        {
            if (z > limits.PrintableHeight + zCeilingTol)
            {
                context.Report("X-BOUNDS.2", Severity.Block, move.Line, "X-BOUNDS.2.above", ("z", RuleText.Mm(z)), ("height", RuleText.Mm(limits.PrintableHeight)));
            }

            if (z < zFloor)
            {
                context.Report("X-BOUNDS.3", Severity.Block, move.Line, "X-BOUNDS.3.below", ("z", RuleText.Mm(z)), ("floor", RuleText.Mm(zFloor)));
            }
            else if (move.IsExtrusion && z <= 0)
            {
                // 挤出运动终点物理 Z ≤ 0（喷嘴压床挤出）。
                context.Report("X-BOUNDS.3", Severity.Block, move.Line, "X-BOUNDS.3.extrusion", ("z", RuleText.Mm(z)));
            }
        }

        CheckHead(context, move);

        if (move.IsExtrusion && (move.Start.X is null || move.Start.Y is null))
        {
            context.Report("X-BOUNDS.4", Severity.Block, move.Line, "X-BOUNDS.4.extrusion_xy");
        }
        else if (move.IsExtrusion && move.End.Z is null)
        {
            // 挤出运动的终点 Z 未知（如 G28 或会移动的宏之后未给 Z 就挤出）。
            context.Report("X-BOUNDS.4", Severity.Block, move.Line, "X-BOUNDS.4.extrusion_z");
        }
    }

    /// <summary>
    /// X-BOUNDS.6 / .7：挤出运动按当前物理头的范围判。该头没有区域组（未配置、组数不够或点数不足 3）时不判区域；限高为 0 或 nil 时不判高度。
    /// </summary>
    private void CheckHead(RuleContext context, in MoveEvent move)
    {
        if (!move.IsExtrusion || context.Limits.ExtruderAreas is not { } areas || context.State.Tool is not ToolSelection tool
            || context.Interpreter.PhysicalOf(tool) is not int head)
        {
            return;
        }

        if (areas.HeadArea(head) is Geo.BoundingBox2 r && move.End.X is long x && move.End.Y is long y)
        {
            long minX = x, minY = y, maxX = x, maxY = y;
            if (move.Arc is ArcGeometry arc && move.Start.X is long sx && move.Start.Y is long sy)
            {
                TryArcBox(sx, sy, x, y, arc, out minX, out minY, out maxX, out maxY);
            }

            if (minX < r.Min.X - tolXy || maxX > r.Max.X + tolXy || minY < r.Min.Y - tolXy || maxY > r.Max.Y + tolXy)
            {
                context.Report("X-BOUNDS.6", Severity.Block, move.Line, "X-BOUNDS.6.outside", ("x", RuleText.Mm(x)), ("y", RuleText.Mm(y)),
                    ("head", (head + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)));
            }
        }

        if (areas.HasOwnHeight(head) && move.End.Z is long z && z > areas.HeightNm(head, context.Limits.PrintableHeight) + zCeilingTol)
        {
            context.Report("X-BOUNDS.7", Severity.Block, move.Line, "X-BOUNDS.7.above", ("z", RuleText.Mm(z)),
                ("height", RuleText.Mm(areas.HeightNm(head, context.Limits.PrintableHeight))), ("head", (head + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }
    }

    private void CheckArc(RuleContext context, in MoveEvent move, ArcGeometry arc, Polygon area)
    {
        if (arc.Status == ArcStatus.Rejected)
        {
            return;
        }

        if (arc.Status != ArcStatus.Determinable || move.Start.X is not long sx || move.Start.Y is not long sy || move.End.X is not long ex || move.End.Y is not long ey)
        {
            context.Report("X-BOUNDS.5", Severity.Block, move.Line, "X-BOUNDS.5.unknown");
            return;
        }

        long cx = sx + arc.I;
        long cy = sy + arc.J;
        long vsx = -arc.I;
        long vsy = -arc.J;
        long vex = ex - cx;
        long vey = ey - cy;
        if (Math.Abs(vex) > Interpreter.ArcCoordinateLimit || Math.Abs(vey) > Interpreter.ArcCoordinateLimit)
        {
            context.Report("X-BOUNDS.5", Severity.Block, move.Line, "X-BOUNDS.5.far");
            return;
        }

        // 半径取起点、终点到圆心距离的较大者并向上取整（保守）；|分量| ≤ 2³² → 平方和 ≤ 2⁶⁵，在 IntegerSqrt 输入范围内。
        UInt128 r2 = UInt128.Max(Square(vsx) + Square(vsy), Square(vex) + Square(vey));
        ulong rf = IntegerSqrt.FloorSqrt(r2);
        long r = (long)rf + ((UInt128)rf * rf < r2 ? 1 : 0);

        // G3 为逆时针由起点向量转到终点向量；G2 为顺时针，等价于逆时针由终点转到起点。
        (long ax, long ay, long bx, long by) = arc.Clockwise ? (vex, vey, vsx, vsy) : (vsx, vsy, vex, vey);
        Span<(long Dx, long Dy)> dirs = [(1, 0), (0, 1), (-1, 0), (0, -1)];
        bool outReported = false;
        var exclude = context.Limits.BedExcludeArea;
        bool excludeReported = !move.IsExtrusion || exclude.IsEmpty;
        if (!excludeReported && exclude.Contains(sx, sy))
        {
            context.Report("X-BOUNDS.1", Severity.Block, move.Line, "X-BOUNDS.1.arc_start_exclude", ("x", RuleText.Mm(sx)), ("y", RuleText.Mm(sy)));
            excludeReported = true;
        }

        foreach (var (dx, dy) in dirs)
        {
            if (!OnCcwArc(ax, ay, bx, by, dx, dy))
            {
                continue;
            }

            long px = cx + (dx * r);
            long py = cy + (dy * r);
            if (!outReported && area.IsOutsideBy(px, py, tolXy))
            {
                context.Report("X-BOUNDS.5", Severity.Block, move.Line, "X-BOUNDS.5.outside", ("x", RuleText.Mm(px)), ("y", RuleText.Mm(py)));
                outReported = true;
            }

            if (!excludeReported && exclude.Contains(px, py))
            {
                context.Report("X-BOUNDS.1", Severity.Block, move.Line, "X-BOUNDS.1.arc_exclude", ("x", RuleText.Mm(px)), ("y", RuleText.Mm(py)));
                excludeReported = true;
            }
        }
    }

    /// <summary>
    /// 可确定圆弧的轴对齐包围盒：起点、终点与圆弧实际扫过的 ±X、±Y 象限极值点（半径取起点、终点到圆心距离的较大者并向上取整）。
    /// 坐标超出精确范围时返回 false。
    /// </summary>
    internal static bool TryArcBox(long sx, long sy, long ex, long ey, ArcGeometry arc, out long minX, out long minY, out long maxX, out long maxY)
    {
        minX = Math.Min(sx, ex);
        maxX = Math.Max(sx, ex);
        minY = Math.Min(sy, ey);
        maxY = Math.Max(sy, ey);
        if (arc.Status != ArcStatus.Determinable)
        {
            return false;
        }

        long cx = sx + arc.I;
        long cy = sy + arc.J;
        long vsx = -arc.I;
        long vsy = -arc.J;
        long vex = ex - cx;
        long vey = ey - cy;
        if (Math.Abs(vex) > Interpreter.ArcCoordinateLimit || Math.Abs(vey) > Interpreter.ArcCoordinateLimit)
        {
            return false;
        }

        UInt128 r2 = UInt128.Max(Square(vsx) + Square(vsy), Square(vex) + Square(vey));
        ulong rf = IntegerSqrt.FloorSqrt(r2);
        long r = (long)rf + ((UInt128)rf * rf < r2 ? 1 : 0);
        (long ax, long ay, long bx, long by) = arc.Clockwise ? (vex, vey, vsx, vsy) : (vsx, vsy, vex, vey);
        if (OnCcwArc(ax, ay, bx, by, 1, 0))
        {
            maxX = Math.Max(maxX, cx + r);
        }

        if (OnCcwArc(ax, ay, bx, by, -1, 0))
        {
            minX = Math.Min(minX, cx - r);
        }

        if (OnCcwArc(ax, ay, bx, by, 0, 1))
        {
            maxY = Math.Max(maxY, cy + r);
        }

        if (OnCcwArc(ax, ay, bx, by, 0, -1))
        {
            minY = Math.Min(minY, cy - r);
        }

        return true;
    }

    private static UInt128 Square(long v)
    {
        UInt128 a = (UInt128)(ulong)Math.Abs(v);
        return a * a;
    }

    /// <summary>方向 d 是否在由 a 逆时针转到 b 的圆弧上（含端点）；b 与 a 同向时为整圆。精确整数运算。</summary>
    internal static bool OnCcwArc(long ax, long ay, long bx, long by, long dx, long dy)
    {
        if (Cross(ax, ay, bx, by) == 0 && Dot(ax, ay, bx, by) > 0)
        {
            return true;
        }

        return CompareAngle(ax, ay, dx, dy, bx, by) <= 0;
    }

    /// <summary>以 a 为 0 角、逆时针为正，比较 u 与 v 的角度（[0, 2π)）。</summary>
    private static int CompareAngle(long ax, long ay, long ux, long uy, long vx, long vy)
    {
        int hu = Half(ax, ay, ux, uy);
        int hv = Half(ax, ay, vx, vy);
        if (hu != hv)
        {
            return hu < hv ? -1 : 1;
        }

        Int128 c = Cross(ux, uy, vx, vy);
        return c > 0 ? -1 : (c < 0 ? 1 : 0);
    }

    /// <summary>0：相对 a 的角度在 [0, π)；1：在 [π, 2π)。</summary>
    private static int Half(long ax, long ay, long vx, long vy)
    {
        Int128 c = Cross(ax, ay, vx, vy);
        return c > 0 || (c == 0 && Dot(ax, ay, vx, vy) > 0) ? 0 : 1;
    }

    private static Int128 Cross(long ax, long ay, long bx, long by) => ((Int128)ax * by) - ((Int128)ay * bx);

    private static Int128 Dot(long ax, long ay, long bx, long by) => ((Int128)ax * bx) + ((Int128)ay * by);
}
