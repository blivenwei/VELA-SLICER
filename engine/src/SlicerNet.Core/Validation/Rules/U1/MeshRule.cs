using System;
using SlicerNet.Core.Validation.Parsing;
using SlicerNet.Core.Validation.State;

namespace SlicerNet.Core.Validation.Rules.U1;

/// <summary>
/// V-C.1–.4（拦截【安全】，<c>full</c> 与 <c>safety-only</c>；S9 <c>u1tco_adaptive_mesh</c>）。文件头开关行列出该开关（不论其值）、或配置块中其值为 1 时启用。
/// 照原版 GCodeValidator.cpp check_mesh_covers：调平行没有 <c>MESH_MIN</c> / <c>MESH_MAX</c> 时按全床；范围外的挤出点先夹到调平坐标范围再比较；原版另有 0.5 mm 容差，本规则不留（偏严）。
/// V-C.1：第一次挤出之前没有调平行；V-C.2：挤出点（夹到 <c>rules.machine.mesh_limit_mm</c> 之后；圆弧取实际扫过的包围盒）不在最近一行调平的范围内；
/// V-C.3：<c>PROBE_COUNT</c> 某方向少于 <c>rules.machine.mesh_min_points</c>，或一方向 3 点而另一方向多于 6 点；V-C.4：调平行多于一行。各项全文件只报一次。
/// </summary>
public sealed class MeshRule : ValidationRule
{
    private const string SwitchKey = "u1tco_adaptive_mesh";

    private bool enabled;
    private bool seen;
    private bool reportedCover;
    private bool reportedCount;
    private long limitMin;
    private long limitMax;
    private long minPoints;
    private long x0, y0, x1, y1;

    public override string Id => "V-C";

    public override RuleScope Scope => RuleScope.Safety;

    public override void OnBegin(RuleContext context)
    {
        enabled = Listed(context.Structure.SwitchLine?.Value) || (context.Config is { } cfg && cfg.TryGet(SwitchKey, out string v) && v.Trim() == "1");
        seen = reportedCover = reportedCount = false;
        if (!enabled)
        {
            return;
        }

        (GcodeNumber lo, GcodeNumber hi) = context.Rules.MachineRange("mesh_limit_mm");
        limitMin = lo.Micros;
        limitMax = hi.Micros;
        minPoints = context.Rules.Machine("mesh_min_points").Micros / GcodeNumber.Scale;
        if (context.Structure.BedMeshCount > 1)
        {
            context.Report("V-C.4", Severity.Block, 0, "V-C.4", ("count", RuleText.Int(context.Structure.BedMeshCount)));
        }
    }

    public override void OnLine(RuleContext context, GcodeLine line)
    {
        if (!enabled || line.IsMalformed || line.Kind != CommandKind.Extended || line.CommandName != "BED_MESH_CALIBRATE")
        {
            return;
        }

        seen = true;
        if (line.TryGetExtendedParameter("MESH_MIN"u8, out ReadOnlySpan<byte> min) && line.TryGetExtendedParameter("MESH_MAX"u8, out ReadOnlySpan<byte> max)
            && TryPair(min, out long a, out long b) && TryPair(max, out long c, out long d))
        {
            (x0, y0, x1, y1) = (a, b, c, d);
        }
        else
        {
            (x0, y0, x1, y1) = (limitMin, limitMin, limitMax, limitMax);   // 全床
        }

        if (!reportedCount && line.TryGetExtendedParameter("PROBE_COUNT"u8, out ReadOnlySpan<byte> count))
        {
            // 固件 PROBE_COUNT 可写一个数（两个方向相同）或 x,y；读不出时按不合格（偏严）。
            bool ok = TryCount(count, out long nx, out long ny);
            if (!ok || nx < minPoints || ny < minPoints || (nx == 3 && ny > 6) || (ny == 3 && nx > 6))
            {
                reportedCount = true;
                context.Report("V-C.3", Severity.Block, line.LineNumber, "V-C.3", ("value", System.Text.Encoding.ASCII.GetString(count)), ("min", RuleText.Int(minPoints)));
            }
        }
    }

    public override void OnMove(RuleContext context, in MoveEvent move)
    {
        if (!enabled || reportedCover || move.EDelta <= 0)
        {
            return;
        }

        if (!seen)
        {
            reportedCover = true;
            context.Report("V-C.1", Severity.Block, move.Line, "V-C.1");
            return;
        }

        (long, long)? hit = Outside(move.Start) ?? Outside(move.End);
        if (hit is null && move.Arc is ArcGeometry arc && move.Start.X is long sx && move.Start.Y is long sy && move.End.X is long ex && move.End.Y is long ey)
        {
            // G2/G3：按圆弧实际扫过的包围盒判（与 X-BOUNDS.5 同一求法）；包围盒求不出时按命中（偏严）。
            hit = BoundsRule.TryArcBox(sx, sy, ex, ey, arc, out long minX, out long minY, out long maxX, out long maxY)
                ? Outside(new Position3(minX, minY, null)) ?? Outside(new Position3(maxX, maxY, null)) ?? Outside(new Position3(minX, maxY, null)) ?? Outside(new Position3(maxX, minY, null))
                : (sx, sy);
        }

        if (hit is (long px, long py))
        {
            reportedCover = true;
            context.Report("V-C.2", Severity.Block, move.Line, "V-C.2",
                ("x", Mm(px)), ("y", Mm(py)), ("min", Mm(x0) + "," + Mm(y0)), ("max", Mm(x1) + "," + Mm(y1)));
        }
    }

    /// <summary>XY 已知且夹到调平坐标范围后落在调平矩形之外时给出原坐标；否则 null。</summary>
    private (long, long)? Outside(Position3 p)
    {
        if (p.X is not long x || p.Y is not long y)
        {
            return null;
        }

        long qx = Math.Clamp(x, limitMin, limitMax), qy = Math.Clamp(y, limitMin, limitMax);
        return qx < x0 || qx > x1 || qy < y0 || qy > y1 ? (x, y) : null;
    }

    private static string Mm(long micros) => new GcodeNumber(micros, NumberTraits.None).ToDecimalString();

    private static bool TryPair(ReadOnlySpan<byte> text, out long a, out long b)
    {
        a = b = 0;
        int comma = text.IndexOf((byte)',');
        if (comma < 0 || !GcodeNumber.TryParse(text[..comma], out GcodeNumber x) || !GcodeNumber.TryParse(text[(comma + 1)..], out GcodeNumber y))
        {
            return false;
        }

        (a, b) = (x.Micros, y.Micros);
        return true;
    }

    private static bool TryCount(ReadOnlySpan<byte> text, out long nx, out long ny)
    {
        nx = ny = 0;
        int comma = text.IndexOf((byte)',');
        if (comma < 0)
        {
            if (!GcodeNumber.TryParse(text, out GcodeNumber n) || !n.IsInteger)
            {
                return false;
            }

            nx = ny = n.Micros / GcodeNumber.Scale;
            return true;
        }

        if (!GcodeNumber.TryParse(text[..comma], out GcodeNumber x) || !x.IsInteger || !GcodeNumber.TryParse(text[(comma + 1)..], out GcodeNumber y) || !y.IsInteger)
        {
            return false;
        }

        (nx, ny) = (x.Micros / GcodeNumber.Scale, y.Micros / GcodeNumber.Scale);
        return true;
    }

    /// <summary>开关行（<c>key=val;…</c>）是否列出 S9；不论其值、不分大小写（列出即视为打开，与 X-STRUCTURE.15 同口径，偏严）。</summary>
    private static bool Listed(string? value) => Listed(value, SwitchKey);

    /// <summary>开关行是否列出 <paramref name="key"/>（不论其值、不分大小写）。</summary>
    internal static bool Listed(string? value, string key)
    {
        if (value is null)
        {
            return false;
        }

        foreach (string item in value.Split(';'))
        {
            int eq = item.IndexOf('=', StringComparison.Ordinal);
            if (eq > 0 && string.Equals(item[..eq].Trim(), key, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
