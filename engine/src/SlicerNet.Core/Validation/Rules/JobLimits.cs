using System;
using SlicerNet.Core.Numerics;
using SlicerNet.Core.Validation.Data;
using SlicerNet.Core.Validation.FileStructure;

namespace SlicerNet.Core.Validation.Rules;

/// <summary>
/// 作业限值：配置值优先，缺省取数据文件（<c>rules.limit_keys</c>）。
/// 长度单位 nm（10⁻⁶ mm），温度 10⁻⁶ °C。没有配置时，只依赖配置的子项为 null（规则跳过该子项）。
/// </summary>
public sealed class JobLimits
{
    private JobLimits()
    {
    }

    /// <summary>可打印区多边形（nm）。</summary>
    public Polygon PrintableArea { get; private set; } = Polygon.Empty;

    /// <summary>可打印高度（nm）。</summary>
    public long PrintableHeight { get; private set; }

    /// <summary>床面排除区；空为 <see cref="Polygon.Empty"/>。</summary>
    public Polygon BedExcludeArea { get; private set; } = Polygon.Empty;

    /// <summary>头数：配置 <c>nozzle_diameter</c> 元素个数；无配置时取 <c>machine.head_count_default</c>。</summary>
    public int HeadCount { get; private set; }

    /// <summary>
    /// 各头可打印范围（X-BOUNDS.6 / .7）：配置 <c>extruder_printable_area</c>（各头轴对齐矩形，组间 <c>;</c> 或 <c>#</c>）与
    /// <c>extruder_printable_height</c>（0 或 nil 为该头不另限）。两键都缺或都空时为 null（不判）。
    /// </summary>
    internal Pipeline.Stages.ExtruderAreas? ExtruderAreas { get; private set; }

    /// <summary>按耗材的 <c>nozzle_temperature_range_low</c>。</summary>
    public GcodeNumber[]? NozzleTemperatureRangeLow { get; private set; }

    /// <summary>按耗材的 <c>nozzle_temperature_range_high</c>（V-B.6）；无配置或缺键为 null。</summary>
    public GcodeNumber[]? NozzleTemperatureRangeHigh { get; private set; }

    /// <summary>按耗材的 <c>filament_diameter</c>。</summary>
    public GcodeNumber[]? FilamentDiameter { get; private set; }

    /// <summary>按耗材的 <c>filament_max_volumetric_speed</c>。</summary>
    public GcodeNumber[]? FilamentMaxVolumetricSpeed { get; private set; }

    /// <summary>按头的 <c>nozzle_diameter</c>（X-AIR 的 H_eff 上限）；无配置、缺键或含不可解析元素为 null。</summary>
    public GcodeNumber[]? NozzleDiameter { get; private set; }

    /// <summary>按头的 <c>max_layer_height</c>（H_eff 上限）；无配置、缺键或含不可解析元素（如 <c>nil</c>）为 null（只按喷嘴直径封顶）。</summary>
    public GcodeNumber[]? MaxLayerHeight { get; private set; }

    /// <summary><c>wipe_tower_bridging</c>（X-AIR.0 塔稀疏区阈值）；无配置、缺键、不可解析、不是单个正值时为 null（不放宽）。</summary>
    public GcodeNumber? WipeTowerBridging { get; private set; }

    /// <summary>
    /// type1 擦拭塔作业（X-AIR type1 塔稀疏层来源）：配置 <c>wipe_tower_type</c> 为 <c>type1</c> 且 <c>enable_prime_tower</c> 为单个 1。
    /// 缺键或不可解析为 false（不放宽）。
    /// </summary>
    public bool Type1Tower { get; private set; }

    /// <summary>
    /// 首层床面支撑高度（nm）：配置 <c>z_offset</c> 为单个正值时取它，否则为 0（X-AIR.0 首层）。缺键、不可解析或不是单个值时为 0（不放宽）。
    /// </summary>
    public long FirstLayerBedNm { get; private set; }

    /// <summary>
    /// Z 抗锯齿的 <c>zaa_min_z</c>（nm，V-A.9 (j)）：配置 <c>zaa_enabled</c> 为单个 1、<c>zaa_min_z</c> 为单个非负值时取它，
    /// 否则为 null（不放宽；按对象开启而全局未开时照严）。
    /// </summary>
    public long? ZaaMinZNm { get; private set; }

    /// <summary>
    /// 开了混色子层（V-A.9 (k)）：配置 <c>enable_mixed_color_sublayer</c> 为单个 1、且 <c>filament_is_mixed</c> 至少一项为 1。
    /// 缺键、不可解析时为 false（不放宽）。
    /// </summary>
    public bool MixedSublayer { get; private set; }

    /// <summary>
    /// 开了 Local-Z / Z 渐变子层（V-A.9 (k) 扩到 Local-Z，照原版）：
    /// <c>mixed_filament_definitions</c> 至少有一行，且 <c>dithering_local_z_mode</c> 为单个 1、或某行带 Z 渐变记号 <c>r&lt;非 0 整数&gt;/…/…</c>
    /// （〔Lix 3bd21e04 MixedFilament.cpp 行定义的 r 记号；PrintObjectSlice.cpp 有渐变行即拆子层〕）。缺键、不可解析时为 false（不放宽）。
    /// </summary>
    public bool LocalZSublayer { get; private set; }

    /// <summary>由配置与数据文件得到限值；配置值不可解析时抛 <see cref="ValidationInputException"/>。</summary>
    public static JobLimits Create(ConfigValues? config, ValRulesData rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var j = new JobLimits();
        var def = rules.MachinePolygon("printable_area_default");
        var pts = new (long X, long Y)[def.Length];
        for (int i = 0; i < def.Length; i++)
        {
            pts[i] = (def[i].X.Micros, def[i].Y.Micros);
        }

        j.PrintableArea = new Polygon(pts);
        j.PrintableHeight = rules.Machine("printable_height_default").Micros;
        if (!rules.Machine("head_count_default").TryGetInt32(out int heads) || heads <= 0)
        {
            throw new ValRulesFormatException("machine.head_count_default must be a positive integer");
        }

        j.HeadCount = heads;
        if (config is null)
        {
            return j;
        }

        if (config.Contains("printable_area"))
        {
            if (!config.TryGetPolygon("printable_area", out var area) || area.Length < 3)
            {
                throw Bad(config, "printable_area");
            }

            j.PrintableArea = new Polygon(area);
        }

        if (config.Contains("printable_height"))
        {
            if (!config.TryGetNumbers("printable_height", out var h) || h.Length != 1)
            {
                throw Bad(config, "printable_height");
            }

            j.PrintableHeight = h[0].Micros;
        }

        if (config.Contains("bed_exclude_area"))
        {
            if (!config.TryGetPolygon("bed_exclude_area", out var ex))
            {
                throw Bad(config, "bed_exclude_area");
            }

            j.BedExcludeArea = new Polygon(ex);
            if (!j.BedExcludeArea.InExactRange)
            {
                // 排除区顶点超出精确判定范围时 Contains 无法给出结果，按输入错误处理。
                throw new ValidationInputException("configuration value 'bed_exclude_area' has a vertex beyond ±2^40 nm (" + config.Source + ")");
            }
        }

        if (config.Contains("nozzle_diameter"))
        {
            // 偏严：配置的元素个数以机器头数（head_count_default，U1 为 4）封顶，配置写多了也不能放过 T4 及以上。
            j.HeadCount = Math.Min(config.ElementCount("nozzle_diameter"), heads);
        }

        string? areaText = config.TryGet(Pipeline.Stages.ExtruderAreas.AreaKey, out string at) ? at : null;
        string? heightText = config.TryGet(Pipeline.Stages.ExtruderAreas.HeightKey, out string ht) ? ht : null;
        if (!string.IsNullOrWhiteSpace(areaText) || !string.IsNullOrWhiteSpace(heightText))
        {
            j.ExtruderAreas = Pipeline.Stages.ExtruderAreas.Parse(areaText, heightText, j.HeadCount, out string? error)
                ?? throw Bad(config, error!.StartsWith(Pipeline.Stages.ExtruderAreas.HeightKey, StringComparison.Ordinal) ? Pipeline.Stages.ExtruderAreas.HeightKey : Pipeline.Stages.ExtruderAreas.AreaKey);
        }

        j.NozzleTemperatureRangeLow = Numbers(config, "nozzle_temperature_range_low");
        j.NozzleTemperatureRangeHigh = Numbers(config, "nozzle_temperature_range_high");
        j.FilamentDiameter = Numbers(config, "filament_diameter");
        j.FilamentMaxVolumetricSpeed = Numbers(config, "filament_max_volumetric_speed");
        j.NozzleDiameter = config.TryGetNumbers("nozzle_diameter", out var nd) && nd.Length > 0 ? nd : null;
        j.MaxLayerHeight = config.TryGetNumbers("max_layer_height", out var ml) && ml.Length > 0 ? ml : null;
        j.WipeTowerBridging = config.TryGetNumbers("wipe_tower_bridging", out var wb) && wb.Length == 1 && wb[0].Micros > 0 ? wb[0] : null;
        j.Type1Tower = config.TryGet("wipe_tower_type", out string? wtt) && wtt.Trim() == "type1"
            && config.TryGetNumbers("enable_prime_tower", out var ept) && ept.Length == 1 && ept[0].Micros == 1_000_000;
        j.FirstLayerBedNm = config.TryGetNumbers("z_offset", out var zo) && zo.Length == 1 && zo[0].Micros > 0 ? zo[0].Micros : 0;
        j.ZaaMinZNm = config.TryGetNumbers("zaa_enabled", out var ze) && ze.Length == 1 && ze[0].Micros == 1_000_000
            && config.TryGetNumbers("zaa_min_z", out var zm) && zm.Length == 1 && zm[0].Micros >= 0 ? zm[0].Micros : null;
        j.MixedSublayer = config.TryGetNumbers("enable_mixed_color_sublayer", out var ms) && ms.Length == 1 && ms[0].Micros == 1_000_000
            && config.TryGetNumbers("filament_is_mixed", out var fm) && Array.Exists(fm, v => v.Micros == 1_000_000);
        j.LocalZSublayer = config.TryGet("mixed_filament_definitions", out string? rows) && rows.Trim().Length > 0
            && ((config.TryGetNumbers("dithering_local_z_mode", out var lz) && lz.Length == 1 && lz[0].Micros == 1_000_000) || HasGradientRow(rows));
        return j;
    }

    /// <summary>某行有 Z 渐变记号：以 <c>r</c> / <c>R</c> 开头、含两个 <c>/</c>、首段为非 0 整数的记号。</summary>
    private static bool HasGradientRow(string rows)
    {
        foreach (string row in rows.Split(';'))
        {
            foreach (string tok in row.Split(','))
            {
                string t = tok.Trim();
                if (t.Length < 2 || t[0] is not ('r' or 'R'))
                {
                    continue;
                }

                string[] parts = t[1..].Split('/');
                if (parts.Length == 3 && int.TryParse(parts[0], System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out int flag) && flag != 0)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static GcodeNumber[]? Numbers(ConfigValues config, string key)
    {
        if (!config.Contains(key))
        {
            return null;
        }

        return config.TryGetNumbers(key, out var v) ? v : throw Bad(config, key);
    }

    private static ValidationInputException Bad(ConfigValues config, string key) =>
        new("configuration value '" + key + "' cannot be parsed (" + config.Source + ")");
}

/// <summary>
/// 整数（nm）多边形；面积为 0 或少于 3 点时视为空（如 <c>bed_exclude_area = 0x0</c>）。
/// 精确判定只用定宽整数（不用 <c>BigInteger</c>）：坐标限于 |v| ≤ <see cref="ExactLimit"/>（2⁴⁰ nm ≈ 1.1×10⁶ mm），
/// 差 &lt; 2⁴¹、平方和与叉积 &lt; 2⁸³ 在 <see cref="Int128"/> 内，叉积平方与 tol²·len² 的比较（&lt; 2¹⁶⁶）经 <see cref="Int256.CompareProducts"/>。
/// 超出范围的点必在任何范围内多边形之外；顶点超出范围的多边形，判定一律保守地按"在外"处理。
/// </summary>
public sealed class Polygon
{
    /// <summary>精确判定的坐标与容差上限（nm）。</summary>
    public const long ExactLimit = 1L << 40;

    public static readonly Polygon Empty = new([]);

    private readonly (long X, long Y)[] points;
    private readonly bool inRange;

    public Polygon((long X, long Y)[] points)
    {
        ArgumentNullException.ThrowIfNull(points);
        this.points = points;
        inRange = true;
        long minX = long.MaxValue, maxX = long.MinValue, minY = long.MaxValue, maxY = long.MinValue;
        foreach (var p in points)
        {
            inRange &= InRange(p.X) && InRange(p.Y);
            minX = Math.Min(minX, p.X);
            maxX = Math.Max(maxX, p.X);
            minY = Math.Min(minY, p.Y);
            maxY = Math.Max(maxY, p.Y);
        }

        Int128 a2 = 0;
        if (inRange)
        {
            for (int i = 0; i < points.Length; i++)
            {
                var p = points[i];
                var q = points[(i + 1) % points.Length];
                a2 += ((Int128)p.X * q.Y) - ((Int128)q.X * p.Y);
            }
        }

        IsEmpty = points.Length < 3 || (inRange && a2 == 0);
        MinX = minX;
        MaxX = maxX;
        MinY = minY;
        MaxY = maxY;
    }

    public bool IsEmpty { get; }

    /// <summary>全部顶点都在精确判定范围（|v| ≤ <see cref="ExactLimit"/>）内。</summary>
    public bool InExactRange => inRange;

    /// <summary>顶点 X 的最小值（多边形在 X 轴上的投影）。</summary>
    public long MinX { get; }

    public long MaxX { get; }

    public long MinY { get; }

    public long MaxY { get; }

    /// <summary>点在多边形内或边界上（精确整数运算）。顶点或点超出精确范围时返回 false。</summary>
    public bool Contains(long x, long y)
    {
        if (IsEmpty || !inRange || !InRange(x) || !InRange(y))
        {
            return false;
        }

        bool inside = false;
        for (int i = 0, j = points.Length - 1; i < points.Length; j = i++)
        {
            var a = points[j];
            var b = points[i];
            if (OnSegment(a, b, x, y))
            {
                return true;
            }

            if ((a.Y > y) != (b.Y > y))
            {
                // x < a.X + (y - a.Y)(b.X - a.X)/(b.Y - a.Y)，两侧乘以 (b.Y - a.Y) 并按符号处理。
                Int128 lhs = ((Int128)x - a.X) * ((Int128)b.Y - a.Y);
                Int128 rhs = ((Int128)y - a.Y) * ((Int128)b.X - a.X);
                bool left = b.Y > a.Y ? lhs < rhs : lhs > rhs;
                if (left)
                {
                    inside = !inside;
                }
            }
        }

        return inside;
    }

    /// <summary>
    /// 点到多边形（视为闭合折线）的距离是否 &gt; <paramref name="tolerance"/>（nm），精确比较。点在内部时返回 false；
    /// 空多边形、顶点超出精确范围时总返回 true。
    /// </summary>
    public bool IsOutsideBy(long x, long y, long tolerance)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(tolerance);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(tolerance, ExactLimit);
        if (IsEmpty || !inRange || !InRange(x) || !InRange(y))
        {
            return true;
        }

        if (Contains(x, y))
        {
            return false;
        }

        Int128 tol2 = (Int128)tolerance * tolerance;
        for (int i = 0, j = points.Length - 1; i < points.Length; j = i++)
        {
            if (DistanceSquaredAtMost(points[j], points[i], x, y, tol2))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 只知道 X 时：X 是否落在多边形 X 投影 [MinX − tol, MaxX + tol] 之外（此时对任何 Y 都在多边形外超出容差）。
    /// 空多边形、顶点超出精确范围时总返回 true。
    /// </summary>
    public bool IsOutsideXBy(long x, long tolerance) => IsEmpty || !inRange || x < MinX - tolerance || x > MaxX + tolerance;

    /// <summary>只知道 Y 时的同上判定。</summary>
    public bool IsOutsideYBy(long y, long tolerance) => IsEmpty || !inRange || y < MinY - tolerance || y > MaxY + tolerance;

    private static bool InRange(long v) => v >= -ExactLimit && v <= ExactLimit;

    private static bool DistanceSquaredAtMost((long X, long Y) a, (long X, long Y) b, long x, long y, Int128 tol2)
    {
        Int128 dx = (Int128)b.X - a.X;
        Int128 dy = (Int128)b.Y - a.Y;
        Int128 px = (Int128)x - a.X;
        Int128 py = (Int128)y - a.Y;
        Int128 len2 = (dx * dx) + (dy * dy);
        Int128 dot = (px * dx) + (py * dy);
        if (len2 == 0 || dot <= 0)
        {
            return (px * px) + (py * py) <= tol2;
        }

        if (dot >= len2)
        {
            Int128 qx = (Int128)x - b.X;
            Int128 qy = (Int128)y - b.Y;
            return (qx * qx) + (qy * qy) <= tol2;
        }

        Int128 cross = (px * dy) - (py * dx);
        return Int256.CompareProducts(cross, cross, tol2, len2) <= 0;
    }

    private static bool OnSegment((long X, long Y) a, (long X, long Y) b, long x, long y)
    {
        Int128 cross = (((Int128)b.X - a.X) * ((Int128)y - a.Y)) - (((Int128)b.Y - a.Y) * ((Int128)x - a.X));
        return cross == 0 && x >= Math.Min(a.X, b.X) && x <= Math.Max(a.X, b.X) && y >= Math.Min(a.Y, b.Y) && y <= Math.Max(a.Y, b.Y);
    }
}
