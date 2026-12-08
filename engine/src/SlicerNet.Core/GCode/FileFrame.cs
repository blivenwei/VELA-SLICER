using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.GCode;

/// <summary>一个用到的头在线宽注释组中的 6～7 个线宽（nm）。</summary>
internal sealed record HeadWidths(long External, long Perimeters, long Infill, long SolidInfill, long TopInfill, long? Support, long? FirstLayer);

/// <summary>
/// 线宽注释的来源（<see cref="FrameInputsBuilder.RegionWidths"/>）：按物体次序列出各物体的打印区域（全键文本视图与六个用途耗材）、
/// 第一个物体的视图（<c>line_width</c> 回落）与支撑行的线宽（没有支撑与筏时为 null）。
/// </summary>
internal sealed record WidthSources(IReadOnlyList<(Config.ConfigView View, RoleFilaments Roles)> Regions, Config.ConfigView FirstObject, long? SupportNm);

internal sealed record FrameInputs
{
    public required string ProductName { get; init; }

    public required string Version { get; init; }

    /// <summary>生成时刻（UTC，CLI 读一次传入）。</summary>
    public required DateTime GeneratedUtc { get; init; }

    public required int TotalLayers { get; init; }

    /// <summary>`filament_density` / `filament_diameter` 的配置值文本按 `,` 连接。</summary>
    public required string FilamentDensityText { get; init; }

    public required string FilamentDiameterText { get; init; }

    /// <summary>最后一层顶面 Z（nm）。</summary>
    public required long MaxZNm { get; init; }

    /// <summary>`; filament:` 的逻辑耗材号（已排好、从 1 起）。</summary>
    public required IReadOnlyList<int> FilamentLine { get; init; }

    /// <summary>每个用到的头一组线宽，按 `; filament:` 的顺序。</summary>
    public required IReadOnlyList<HeadWidths> HeadWidths { get; init; }

    /// <summary>配置块的键值（已排除 `u1tco_*` 与排除清单、主体按键名字节序、值为单行文本；不含末尾 4 个别名键）。</summary>
    public required IReadOnlyList<KeyValuePair<string, string>> ConfigBody { get; init; }

    /// <summary>配置块末尾 4 个别名键（按固定顺序）。</summary>
    public required IReadOnlyList<KeyValuePair<string, string>> ConfigAliases { get; init; }

    /// <summary>非缺省的 U1-TCO 开关（键名字节序，值为值文本）。为空时不写开关行与 TCO 头。</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Switches { get; init; } = [];

    /// <summary>分道塔计划行的 JSON（<c>; u1tco_lane_plan = </c> 之后）；没有分道塔时为 null。</summary>
    public string? LanePlanJson { get; init; }

    /// <summary>分道塔回退注释行的值 <c>{tower}:{reason}</c>；分道塔开关关闭时为 null。</summary>
    public string? LaneResult { get; init; }

    /// <summary>缩略图块，按配置 <c>thumbnails</c> 的次序；调用方没给图时为空。</summary>
    public IReadOnlyList<GcodeThumbnailBlock> Thumbnails { get; init; } = [];
}

/// <summary>文件框架：头块、线宽注释、可执行块起止、对象声明、配置块。每一行都经行族发出。M73、尾部统计段由 P9 写。</summary>
internal static class FileFrame
{
    public static void WriteHead(GcEmitter e, FrameInputs f)
    {
        e.Section = StreamSection.Header;
        e.Line("block.header_start");
        e.Line("block.generated_by",
            GcEmitter.A("product", f.ProductName),
            GcEmitter.A("version", f.Version),
            GcEmitter.A("date", f.GeneratedUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            GcEmitter.A("time", f.GeneratedUtc.ToString("HH:mm:ss", CultureInfo.InvariantCulture)));
        if (f.Switches.Count > 0)
        {
            // 开关行与 1536 字节的 pending 占位，CLI 校验后原位改写为 final。
            e.Line("header.u1tco_switches", GcEmitter.A("v", TcoHeader.SwitchText(f.Switches)));
            e.Line("header.tco_header", GcEmitter.A("v", TcoHeader.PendingValue));
            if (f.LanePlanJson is string lp)
            {
                e.Line("header.lane_plan", GcEmitter.A("v", lp)); // 在 TCO 头之后（照 Core）
            }

            if (f.LaneResult is string lr)
            {
                e.Line("header.lane_result", GcEmitter.A("v", lr)); // Core 没有这一行（已知差异）
            }
        }

        e.Line("header.total_layers", GcEmitter.A("n", f.TotalLayers));
        e.Line("header.filament_density", GcEmitter.A("v", f.FilamentDensityText));
        e.Line("header.filament_diameter", GcEmitter.A("v", f.FilamentDiameterText));
        e.Line("header.max_z", GcEmitter.A("z", f.MaxZNm));
        e.Line("header.filament", GcEmitter.A("v", JoinInts(f.FilamentLine)));
        e.Line("block.header_end");
        e.Blank();

        // 缩略图块：头块之后、线宽注释之前（照 Snapmaker Orca 2.4.1 GCode.cpp export_thumbnails_to_file）。
        foreach (GcodeThumbnailBlock t in f.Thumbnails)
        {
            e.Line("thumb.block_start");
            e.Blank();
            e.Line("thumb.separator");
            e.Line("thumb.begin", GcEmitter.A("w", t.Width), GcEmitter.A("h", t.Height), GcEmitter.A("n", t.Base64.Length));
            for (int at = 0; at < t.Base64.Length; at += GcodeThumbnails.RowLength)
            {
                e.Line("thumb.data", GcEmitter.A("d", t.Base64.Substring(at, Math.Min(GcodeThumbnails.RowLength, t.Base64.Length - at))));
            }

            e.Line("thumb.end");
            e.Line("thumb.block_end");
            e.Blank();
        }

        foreach (HeadWidths w in f.HeadWidths)
        {
            e.Line("width.external", GcEmitter.A("w", w.External));
            e.Line("width.perimeters", GcEmitter.A("w", w.Perimeters));
            e.Line("width.infill", GcEmitter.A("w", w.Infill));
            e.Line("width.solid_infill", GcEmitter.A("w", w.SolidInfill));
            e.Line("width.top_infill", GcEmitter.A("w", w.TopInfill));
            if (w.Support is long s)
            {
                e.Line("width.support", GcEmitter.A("w", s));
            }

            if (w.FirstLayer is long first)
            {
                e.Line("width.first_layer", GcEmitter.A("w", first)); // 首层线宽值 > 0 时才写（照 Lix）
            }
            e.Blank();
        }

        e.Line("block.exec_start");
    }

    /// <summary>
    /// 每个对象实例一行 `EXCLUDE_OBJECT_DEFINE`。坐标输出 = 内部 − 平移量。有标签表时照原版按 PrintObject 次序、只写可打印实例。
    /// </summary>
    public static void WriteObjectDefines(GcEmitter e, ObjectTable objects)
    {
        foreach ((ObjectInfo o, ObjectInstanceInfo inst) in DefineOrder(objects))
        {
            WriteObjectDefine(e, objects, o, inst);
        }
    }

    public static List<(ObjectInfo O, ObjectInstanceInfo I)> DefineOrder(ObjectTable objects)
    {
        var order = new List<(ObjectInfo O, ObjectInstanceInfo I)>();
        if (objects.Labels is ExcludeLabels labels)
        {
            foreach ((ObjectIndex oi, InstanceIndex ii) in labels.Order)
            {
                ObjectInfo info = objects[oi];
                order.Add((info, info.Instances[ii.Value]));
            }
        }
        else
        {
            foreach (ObjectInfo info in objects.Objects)
            {
                foreach (ObjectInstanceInfo ii in info.Instances)
                {
                    order.Add((info, ii));
                }
            }
        }

        return order;
    }

    private static void WriteObjectDefine(GcEmitter e, ObjectTable objects, ObjectInfo o, ObjectInstanceInfo inst)
    {
        ReadOnlySpan<Point2> hull = inst.ConvexHull;
        if (hull.Length < 3)
        {
            throw new InvalidOperationException("object hull needs at least 3 points");
        }

        long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
        foreach (Point2 p in hull)
        {
            minX = Math.Min(minX, p.X);
            minY = Math.Min(minY, p.Y);
            maxX = Math.Max(maxX, p.X);
            maxY = Math.Max(maxY, p.Y);
        }

        TaskTranslation t = objects.Translation;
        // 包围盒中心照原版按 ostream 缺省写（6 位有效数字，不按 0.1 取整）。
        // 原版中心是 mm 的 double，%g 对二进制值取整、恰在中点向偶数：164.0625 写 164.062，112.8905（二进制略小于中点）写 112.89。
        // 有模型时照原版按网格顶点的 double 包围盒求（ObjectInstanceInfo.OriginalCenterMm）。
        double cx = inst.OriginalCenterMm?.X ?? (OutputX(minX, t) + (double)OutputX(maxX, t)) / 2 / 1e6;
        double cy = inst.OriginalCenterMm?.Y ?? (OutputY(minY, t) + (double)OutputY(maxY, t)) / 2 / 1e6;
        e.Line("object.define",
            GcEmitter.A("name", ExcludeName(objects, o, inst.Instance)),
            GcEmitter.A("cx", FrameInputsBuilder.StreamG6(cx)),
            GcEmitter.A("cy", FrameInputsBuilder.StreamG6(cy)),
            GcEmitter.A("polygon", PolygonJson(DefineHull(hull), t)));
    }

    /// <summary>
    /// DEFINE 的多边形照原版先做 0.5 mm 的 Douglas–Peucker（闭合成折线后去掉末点），再在写出时取到 0.1 mm 格
    /// （Lix Print.cpp PrintInstance::get_convex_hull_2d）。简化后不足 3 点（小于约 0.5 mm 的实例）时用原凸包。
    /// </summary>
    private static ReadOnlySpan<Point2> DefineHull(ReadOnlySpan<Point2> hull)
    {
        var closed = new Point2[hull.Length + 1];
        hull.CopyTo(closed);
        closed[^1] = hull[0];
        List<Point2> dp = SlicerNet.Core.Geo.Arcs.ArcFitter.DouglasPeuckerLix(closed, 500_000);
        dp.RemoveAt(dp.Count - 1);
        return dp.Count >= 3 ? System.Runtime.InteropServices.CollectionsMarshal.AsSpan(dp) : hull;
    }

    public static void WriteTail(GcEmitter e, FrameInputs f)
    {
        e.Section = StreamSection.Trailer;
        e.Line("block.exec_end");
        e.Blank();
        e.Line("block.config_start");
        foreach (KeyValuePair<string, string> kv in f.ConfigBody)
        {
            AssertNotCredential(kv.Key);
            e.Line("block.config_entry", GcEmitter.A("key", kv.Key), GcEmitter.A("value", kv.Value));
        }

        foreach (KeyValuePair<string, string> kv in f.ConfigAliases)
        {
            AssertNotCredential(kv.Key);
            e.Line("block.config_entry", GcEmitter.A("key", kv.Key), GcEmitter.A("value", kv.Value));
        }

        e.Line("block.config_end");
        e.Blank();
    }

    /// <summary>配置块各行（<c>; CONFIG_BLOCK_START</c> … <c>; CONFIG_BLOCK_END</c>），与 <see cref="WriteTail"/> 写出的逐字节相同。</summary>
    public static List<byte[]> RenderConfigBlock(GcEmitter e, FrameInputs f)
    {
        var lines = new List<byte[]>(f.ConfigBody.Count + f.ConfigAliases.Count + 2) { e.Render("block.config_start") };
        foreach (KeyValuePair<string, string> kv in f.ConfigBody)
        {
            lines.Add(e.Render("block.config_entry", GcEmitter.A("key", kv.Key), GcEmitter.A("value", kv.Value)));
        }

        foreach (KeyValuePair<string, string> kv in f.ConfigAliases)
        {
            lines.Add(e.Render("block.config_entry", GcEmitter.A("key", kv.Key), GcEmitter.A("value", kv.Value)));
        }

        lines.Add(e.Render("block.config_end"));
        return lines;
    }

    /// <summary>
    /// 写出侧安全断言：打印主机连接与凭据键（7 个）不得进入配置块。排除本身由配置模块的排除函数完成；这里按这 7 个键独立复查，
    /// 与校验器的复查互为两道保护，命中即内部错误。只认键名，不按前缀推断：原版照写 `printhost_authorization_type`、`printhost_ssl_ignore_revoke`（非凭据设置）。
    /// </summary>
    public static void AssertNotCredential(string key)
    {
        switch (key)
        {
            case "print_host":
            case "print_host_webui":
            case "printhost_apikey":
            case "printhost_cafile":
            case "printhost_password":
            case "printhost_port":
            case "printhost_user":
                throw new InvalidOperationException("print host / credential key must not be written to CONFIG_BLOCK: " + key);
        }
    }

    /// <summary>
    /// `{名}_id_{i}_copy_{c}`：照原版先对对象名、再对整个名字各做一次 <see cref="OriginalSanitize"/>，之后再按本引擎的白名单逐字符替换（W-GC-001 由调用方在需要时发出）。
    /// 空名照原版得 `id_{i}_copy_{c}`。整个名字的第二次处理只会再去掉对象名开头的一个 `_`，所以等于 <see cref="ExcludeObjectName"/> 加后缀。序号照原版按 PrintObject（<see
    /// cref="ObjectTable.Label"/>）。
    /// </summary>
    public static string ExcludeName(ObjectTable objects, ObjectInfo o, InstanceIndex instance)
    {
        (int id, int copy) = objects.Label(o.Index, instance);
        return ObjectLabelNames.Label(ExcludeObjectName(o.Name), id, copy);   // 名为空时得 id_{i}_copy_{c}（照原版第二次处理）
    }

    /// <summary>
    /// EXCLUDE_OBJECT 名字中的对象名部分（片段注释同用此名，与 `NAME` 的 `{名}` 逐字相同）：原版的连串替换与去首尾 `_`，
    /// 整个名字第二次处理时去掉的开头 `_` 也在这里去掉，最后逐个码位按 <see cref="IsKept"/> 替换（不保留的换成一个 `_`；孤立代理项也换成 `_`）。
    /// 非 ASCII 字符照官方 2.4.1 保留；ASCII 仍按白名单 [A-Za-z0-9_.-] 替换，非 ASCII 的控制、格式、分隔符与大写展开字符也替换（本引擎的有意差异，W-GC-001）。
    /// </summary>
    public static string ExcludeObjectName(string name)
    {
        string s = OriginalSanitize(name);
        if (s.Length > 0 && s[0] == '_')
        {
            s = s[1..];
        }

        var sb = new StringBuilder(s.Length);
        int i = 0;
        while (i < s.Length)
        {
            OperationStatus status = Rune.DecodeFromUtf16(s.AsSpan(i), out Rune r, out int used);
            used = Math.Max(1, used);
            if (status == OperationStatus.Done && IsKept(r))
            {
                sb.Append(s, i, used);
            }
            else
            {
                sb.Append('_');
            }

            i += used;
        }

        return sb.ToString();
    }

    /// <summary>原版 <c>sanitize_instance_name</c>：`[ !@#$%^&amp;*()=+[]{};:",']` 的连串换成一个 `_`，再去掉开头一个、结尾一个 `_`。</summary>
    private static string OriginalSanitize(string name)
    {
        var sb = new StringBuilder(name.Length);
        bool inRun = false;
        foreach (char c in name)
        {
            if (" !@#$%^&*()=+[]{};:\",'".Contains(c, StringComparison.Ordinal))
            {
                if (!inRun)
                {
                    sb.Append('_');
                    inRun = true;
                }

                continue;
            }

            inRun = false;
            sb.Append(c);
        }

        if (sb.Length > 0 && sb[0] == '_')
        {
            sb.Remove(0, 1);
        }

        if (sb.Length > 0 && sb[^1] == '_')
        {
            sb.Remove(sb.Length - 1, 1);
        }

        return sb.ToString();
    }

    // ASCII 白名单 [A-Za-z0-9_.-]：其余 ASCII（空格、换行、`;`、`#`、`*`、`"`、`'`、`=` 等）一律换成 `_`，
    // 换行会让 NAME= 断行、`;` `#` `*` 截断 NAME、引号吞掉其后参数、`=` 切分键值（红线；u1-klipper gcode.py）。
    private static bool IsWhitelisted(char c) => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_' || c == '.' || c == '-';

    /// <summary>
    /// 名字中保留的码位：ASCII 按 <see cref="IsWhitelisted"/>；非 ASCII 照原版保留，但下列几类换成 `_`（有意差异）：
    /// 控制字符（含 U+0085）、格式字符（零宽字符、BOM、双向控制符）、空白与行 / 段分隔符（读取方按空白或行切分时会把名字切开）、Python <c>str.upper()</c> 展开成多个字符的 102 个码位（<see cref="UpperExpands"/>）。
    /// </summary>
    internal static bool IsKept(Rune r)
    {
        if (r.IsAscii)
        {
            return IsWhitelisted((char)r.Value);
        }

        switch (Rune.GetUnicodeCategory(r))
        {
            case UnicodeCategory.Control:
            case UnicodeCategory.Format:
            case UnicodeCategory.Surrogate:
            case UnicodeCategory.SpaceSeparator:
            case UnicodeCategory.LineSeparator:
            case UnicodeCategory.ParagraphSeparator:
                return false;
        }

        return !UpperExpands(r.Value);
    }

    /// <summary>
    /// Python <c>str.upper()</c> 映射成多个字符的码位（Unicode SpecialCasing 的无条件大写映射，Python 3.13 / Unicode 15.1 逐码位列出 102 个，全在 BMP）：
    /// 固件按 <c>.upper()</c> 记对象名，而 .NET 的 <c>ToUpperInvariant</c> 只做单字符映射（`ß` 不变、Python 得 `SS`），
    /// 应用按 .NET 大写匹配固件回报的已排除对象，名字含这些字符时会对不上，故替换。
    /// </summary>
    internal static bool UpperExpands(int cp) => cp switch
    {
        0x00DF or 0x0149 or 0x01F0 or 0x0390 or 0x03B0 or 0x0587 => true,
        >= 0x1E96 and <= 0x1E9A => true,
        0x1F50 or 0x1F52 or 0x1F54 or 0x1F56 => true,
        >= 0x1F80 and <= 0x1FAF => true,
        >= 0x1FB2 and <= 0x1FB4 => true,
        0x1FB6 or 0x1FB7 or 0x1FBC => true,
        >= 0x1FC2 and <= 0x1FC4 => true,
        0x1FC6 or 0x1FC7 or 0x1FCC => true,
        0x1FD2 or 0x1FD3 or 0x1FD6 or 0x1FD7 => true,
        >= 0x1FE2 and <= 0x1FE4 => true,
        0x1FE6 or 0x1FE7 => true,
        >= 0x1FF2 and <= 0x1FF4 => true,
        0x1FF6 or 0x1FF7 or 0x1FFC => true,
        >= 0xFB00 and <= 0xFB06 => true,
        >= 0xFB13 and <= 0xFB17 => true,
        _ => false,
    };

    /// <summary>对象名的逐码位替换（同 <see cref="ExcludeObjectName"/> 的最后一步，不做原版的连串替换；用于判断名字是否需要替换）。空名得 `object`。</summary>
    public static string SanitizedName(string name)
    {
        if (name.Length == 0)
        {
            return "object";
        }

        var sb = new StringBuilder(name.Length);
        int i = 0;
        while (i < name.Length)
        {
            OperationStatus status = Rune.DecodeFromUtf16(name.AsSpan(i), out Rune r, out int used);
            used = Math.Max(1, used);
            if (status == OperationStatus.Done && IsKept(r))
            {
                sb.Append(name, i, used);
            }
            else
            {
                sb.Append('_');
            }

            i += used;
        }

        return sb.ToString();
    }

    public static bool NameNeedsSanitizing(string name) => name.Length > 0 && !string.Equals(SanitizedName(name), name, StringComparison.Ordinal);

    /// <summary>
    /// W-GC-001 的触发：名中有 <see cref="IsKept"/> 不保留的码位（ASCII 空格除外，空格替换为 `_` 是原版行为，不告警）。
    /// 照原版保留的非 ASCII 字符（如中文）不告警。
    /// </summary>
    public static bool NameNeedsWarning(string name)
    {
        int i = 0;
        while (i < name.Length)
        {
            OperationStatus status = Rune.DecodeFromUtf16(name.AsSpan(i), out Rune r, out int used);
            used = Math.Max(1, used);
            if (status != OperationStatus.Done || (r.Value != ' ' && !IsKept(r)))
            {
                return true;
            }

            i += used;
        }

        return false;
    }

    /// <summary>C++ ostream 缺省浮点写法（%g，6 位有效数字）：<see cref="NumberFormatter.FormatG6Nm"/>，零写 `0`；绝对值不到 1e-4 mm 时写指数形式（<see cref="OstreamG6"/>）。</summary>
    internal static string OstreamDefault(long nm)
    {
        if (nm == 0)
        {
            return "0";
        }

        if (Math.Abs(nm) < 100)
        {
            return OstreamG6(nm / 1e6);
        }

        Span<byte> buf = stackalloc byte[16];
        return Encoding.ASCII.GetString(buf[..NumberFormatter.FormatG6Nm(nm, buf)]);
    }

    /// <summary>C++ ostream 缺省浮点写法（%g，6 位有效数字、去尾零）的 binary64 版：1e-4 ≤ |v| &lt; 1e6 时为定点，其余为指数形式（`5e-05`、`1.23457e+06`）。取整为 HalfUp。</summary>
    internal static string OstreamG6(double v)
    {
        if (!double.IsFinite(v))
        {
            throw new ArgumentOutOfRangeException(nameof(v), "value must be finite");
        }

        if (v == 0)
        {
            return "0";
        }

        Span<byte> buf = stackalloc byte[16];
        double a = Math.Abs(v);
        if (a >= 1e-4 && a < 999999.5)
        {
            return Encoding.ASCII.GetString(buf[..NumberFormatter.FormatG6(v, buf)]);
        }

        int exp = (int)Math.Floor(Math.Log10(a));
        double m = a / Math.Pow(10, exp);
        while (m >= 10)
        {
            m /= 10;
            exp++;
        }

        while (m < 1)
        {
            m *= 10;
            exp--;
        }

        string mant = Encoding.ASCII.GetString(buf[..NumberFormatter.FormatG6(m, buf)]);
        if (mant == "10")
        {
            mant = "1";
            exp++;
        }

        string sign = v < 0 ? "-" : "";
        if (exp == -4)
        {
            return sign + "0.0001"; // 0.000099999995… 取整进位到 1e-4：%g 回到定点
        }

        return sign + mant + "e" + (exp < 0 ? "-" : "+") + Math.Abs(exp).ToString("00", CultureInfo.InvariantCulture);
    }

    /// <summary>压力提前值的写法：<see cref="OstreamG4"/>，但 0 &lt; |v| &lt; 1e-4 时改写同样 4 位有效数字的定点小数（如 5e-05 写 0.00005）：U1 固件的扩展命令解析不收指数；|v| ≥
    /// 1e-4 的写法与原版逐字节相同。</summary>
    internal static string PressureAdvanceText(double v)
    {
        string g = OstreamG4(v);
        int e = g.IndexOf('e', StringComparison.Ordinal);
        if (e < 0 || g[e + 1] != '-')
        {
            return g;
        }

        int exp = int.Parse(g.AsSpan(e + 2), NumberStyles.None, CultureInfo.InvariantCulture);
        bool negative = g[0] == '-';
        string digits = g[(negative ? 1 : 0)..e].Replace(".", "", StringComparison.Ordinal);
        return (negative ? "-" : "") + "0." + new string('0', exp - 1) + digits;
    }

    /// <summary>
    /// C++ ostream <c>setprecision(4)</c> 的缺省浮点写法（%.4g，去尾零）：1e-4 ≤ |v| &lt; 1e4（按 4 位有效数字取整后）为定点，其余为指数形式，尾数 4 位有效数字、指数至少两位。压力提前行用（照
    /// Lix GCodeWriter.cpp）。
    /// </summary>
    internal static string OstreamG4(double v)
    {
        if (!double.IsFinite(v))
        {
            throw new ArgumentOutOfRangeException(nameof(v), "value must be finite");
        }

        if (v == 0)
        {
            return "0";
        }

        Span<byte> buf = stackalloc byte[NumberFormatter.MaxSignificantLength];
        double a = Math.Abs(v);
        if (a >= 9.9995e-5 && a < 9999.5)
        {
            return Encoding.ASCII.GetString(buf[..NumberFormatter.FormatSignificant(v, 4, buf)]);
        }

        int exp = (int)Math.Floor(Math.Log10(a));
        double m = a / Math.Pow(10, exp);
        while (m >= 10)
        {
            m /= 10;
            exp++;
        }

        while (m < 1)
        {
            m *= 10;
            exp--;
        }

        string mant = Encoding.ASCII.GetString(buf[..NumberFormatter.FormatSignificant(m, 4, buf)]);
        if (mant == "10")
        {
            mant = "1";
            exp++;
        }

        string sign = v < 0 ? "-" : "";
        return sign + mant + "e" + (exp < 0 ? "-" : "+") + Math.Abs(exp).ToString("00", CultureInfo.InvariantCulture);
    }

    public static long OutputX(long internalX, TaskTranslation t) => internalX - t.OffsetXNm;

    public static long OutputY(long internalY, TaskTranslation t) => internalY - t.OffsetYNm;

    private static string PolygonJson(ReadOnlySpan<Point2> hull, TaskTranslation t)
    {
        // 规范环已为逆时针；断言而不是重排，防止静默改变上游含义。
        Int128 area2 = 0;
        for (int i = 0; i < hull.Length; i++)
        {
            Point2 a = hull[i];
            Point2 b = hull[(i + 1) % hull.Length];
            area2 += ((Int128)a.X * b.Y) - ((Int128)b.X * a.Y);
        }

        if (area2 <= 0)
        {
            throw new InvalidOperationException("object hull must be counter-clockwise");
        }

        Span<byte> num = stackalloc byte[64];
        var sb = new StringBuilder("[");
        for (int i = 0; i <= hull.Length; i++)
        {
            Point2 p = hull[i % hull.Length];
            if (i > 0)
            {
                sb.Append(',');
            }

            sb.Append('[');
            sb.Append(Encoding.ASCII.GetString(num[..NumberFormatter.FormatNm(OutputX(p.X, t), 1, num, NumberFormatOptions.TokenS)]));
            sb.Append(',');
            sb.Append(Encoding.ASCII.GetString(num[..NumberFormatter.FormatNm(OutputY(p.Y, t), 1, num, NumberFormatOptions.TokenS)]));
            sb.Append(']');
        }

        return sb.Append(']').ToString();
    }

    private static string JoinInts(IReadOnlyList<int> values)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < values.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            sb.Append(values[i].ToString(CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }
}
