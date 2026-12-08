using System;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.GCode;

/// <summary>
/// 挤出量的单条移动求值。浮点只出现在单条移动内：E 在 binary64 中求值后经 <see cref="LengthConversion.FromMm(double)"/>
/// （精确值 × 10^6 再 <see cref="Rounding.HalfUp"/>）一次取整为整数 nm；跨移动的累加由 <see cref="ExtrusionAccumulator"/> 在整数上进行。
/// </summary>
internal static class ExtrusionMath
{
    private const double NmPerMm = 1_000_000.0;

    /// <summary>
    /// XY 长度 L（mm），由内核整数 nm 端点求得。平方距离在 Int128 中精确求得，转 binary64（正确舍入）后开方：E 本身就是 binary64 求值，
    /// 这里不用 <c>IntegerSqrt</c>（其访问边界只供 GEO 内部，且整数开方会在 E 之前多一次 nm 舍入）。
    /// </summary>
    public static double XyLengthMm(Point2 from, Point2 to)
    {
        Int128 dx = (Int128)to.X - from.X;
        Int128 dy = (Int128)to.Y - from.Y;
        double sq = (double)((dx * dx) + (dy * dy));
        return Math.Sqrt(sq) / NmPerMm;
    }

    /// <summary>
    /// 截面常量 γ = 1 − π/4 的正确舍入 binary64 值（位模式 0x3FCB7812AEEF4B9F；与墙、耗材模块共用）。不得在运行时按 1 − π/4 求值（差 1 ulp）。
    /// </summary>
    public static readonly double Gamma = BitConverter.Int64BitsToDouble(0x3FCB7812AEEF4B9F);

    /// <summary>
    /// 截面积 A(w, h)（mm²）：A = (w × h) − (γ × (h × h))；
    /// w &lt; h 时：w &gt; γ·h 照原版仍按 (w × h) − (γ × (h × h))（间隙填充的窄线，照 Lix Flow.cpp mm3_per_mm）；
    /// 否则取 (w × w) − (γ × (w × w))（直径为 w 的圆截面，避免截面为负）。次序固定，不用融合乘加。
    /// w ≤ 0 或 h ≤ 0 为上游缺陷，抛出。
    /// </summary>
    public static double CrossSectionMm2(long widthNm, long heightNm)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(widthNm);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(heightNm);
        double w = widthNm / NmPerMm;
        double h = heightNm / NmPerMm;
        if (w < h && w <= Gamma * h)
        {
            h = w;
        }

        double wh = w * h;
        double hh = h * h;
        double gh = Gamma * hh;
        return wh - gh;
    }

    /// <summary>耗材截面积 a_f = π·d_f²/4（mm²），按书写顺序 ((π × d) × d) ÷ 4 求值（规格未另定次序）。</summary>
    public static double FilamentAreaMm2(FilamentSettings fil)
    {
        ArgumentNullException.ThrowIfNull(fil);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fil.DiameterNm);
        double d = fil.DiameterNm / NmPerMm;
        double pd = Math.PI * d;
        double pdd = pd * d;
        return pdd / 4.0;
    }

    /// <summary>
    /// 一条挤出移动的线材长度（整数 nm）：E = L × A(w, h) × k ÷ a_f，binary64 求值后一次取整。
    /// L 按端点精确求得（<see cref="XyLengthMm"/>）。逐顶点变线宽的段由调用方取两端线宽平均值作为 w。
    /// </summary>
    public static long FilamentLengthNm(Point2 from, Point2 to, long widthNm, long heightNm, FilamentSettings fil, double k) =>
        FilamentLengthNmFromMm(XyLengthMm(from, to), widthNm, heightNm, fil, k);

    /// <summary>同上，L 以整数 nm 给出（直线长度已知且为整数时，例如沿坐标轴的移动）。</summary>
    public static long FilamentLengthNm(long lengthNm, long widthNm, long heightNm, FilamentSettings fil, double k)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(lengthNm);
        return FilamentLengthNmFromMm(lengthNm / NmPerMm, widthNm, heightNm, fil, k);
    }

    /// <summary>同上，L 以 mm 浮点给出：圆弧段的弧长（照 Lix GCode.cpp：dE = e_per_mm × arc.length × SCALING_FACTOR）。</summary>
    public static long FilamentLengthNmOfMm(double lengthMm, long widthNm, long heightNm, FilamentSettings fil, double k)
    {
        if (!(lengthMm >= 0) || double.IsInfinity(lengthMm))
        {
            throw new ArgumentOutOfRangeException(nameof(lengthMm), "arc length must be finite and >= 0");
        }

        return FilamentLengthNmFromMm(lengthMm, widthNm, heightNm, fil, k);
    }

    private static long FilamentLengthNmFromMm(double lengthMm, long widthNm, long heightNm, FilamentSettings fil, double k)
    {
        double area = CrossSectionMm2(widthNm, heightNm);
        if (lengthMm == 0.0)
        {
            // L = 0 的挤出移动不写；返回 0 由调用方跳过。
            return 0;
        }

        return ToNm(FilamentLengthMm(lengthMm, area, fil, k));
    }

    /// <summary>未取整的 E（mm），与 <see cref="FilamentLengthNmOfMm"/> 同一次序；小面积流量补偿的注释写原 E 用。</summary>
    public static double FilamentLengthMm(double lengthMm, long widthNm, long heightNm, FilamentSettings fil, double k) =>
        FilamentLengthMm(lengthMm, CrossSectionMm2(widthNm, heightNm), fil, k);

    // 次序固定：E = ((L × A) × k) ÷ a_f。
    private static double FilamentLengthMm(double lengthMm, double area, FilamentSettings fil, double k)
    {
        double la = lengthMm * area;
        double lak = la * k;
        return lak / FilamentAreaMm2(fil);
    }

    /// <summary>
    /// 流量系数 k = k_fil × k_print × k_role × k_L0（按表中顺序自左向右相乘）。
    /// 擦拭塔（<see cref="ExtrusionRole.PrimeTower"/>）不乘 k_fil 与 k_print；物体 Brim 与裙边不乘 k_L0。顶面的 k_role 优先取耗材值 <see cref="FilamentSettings.TopSurfaceFlowRatio"/>。
    /// </summary>
    public static double FlowFactor(ExtrusionRole role, bool firstLayer, FilamentSettings fil, WriterSettings s)
    {
        ArgumentNullException.ThrowIfNull(fil);
        ArgumentNullException.ThrowIfNull(s);
        double kFil = role == ExtrusionRole.PrimeTower ? 1.0 : fil.FlowRatio;
        double kRole = RoleRatio(role, fil, s);
        double kL0 = firstLayer && role is not (ExtrusionRole.Brim or ExtrusionRole.Skirt or ExtrusionRole.PrimeTower) ? s.FirstLayerFlowRatio : 1.0; // Brim、裙边不乘 k_L0（照原版）
        // 塔也不乘：U1 为 type2 塔，WipeTower2 全程不读 first_layer_flow_ratio（Lix WipeTower2.cpp；Print.cpp 只在 type1 分支）。
        // 按表的顺序自左向右连乘。
        // 塔不乘 k_print：原版塔的 G 代码不经 _extrude（Lix GCode.cpp），print_flow_ratio = 0.8 时塔段 E 不变。
        double kPrint = role == ExtrusionRole.PrimeTower ? 1.0 : s.PrintFlowRatio;
        double k = kFil * kPrint;
        k *= kRole;
        k *= kL0;
        return k;
    }

    /// <summary>
    /// 每 mm 走线的挤出体积 mm3_per_mm（mm²）照原版（Lix Flow.cpp <c>Flow::mm3_per_mm</c>）：宽高先转 float；圆截面 <c>float((w × w) × 0.25 × π)</c>（w × w 为 float 乘），
    /// 否则 <c>float(h × (w − h × (1 − 0.25 × π)))</c>（double 中求值）。w = h 的路径为原版的桥接流量（厚桥），取圆截面。w &lt; h 的窄线照原版仍按矩形式（间隙填充）；
    /// w ≤ γ·h 时原版截面不为正而抛 <c>FlowErrorNegativeFlow</c>，本实现取直径为 w 的圆截面（同 <see cref="CrossSectionMm2"/>，已登记偏离）。
    /// </summary>
    public static double Mm3PerMm(long widthNm, long heightNm)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(widthNm);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(heightNm);
        float w = (float)(widthNm / NmPerMm);
        float h = (float)(heightNm / NmPerMm);
        if (widthNm == heightNm || (widthNm < heightNm && widthNm / NmPerMm <= Gamma * (heightNm / NmPerMm)))
        {
            float ww = w * w;
            return (float)(ww * 0.25 * Math.PI);
        }

        return (float)(h * (w - (h * (1.0 - (0.25 * Math.PI)))));
    }

    /// <summary>耗材截面积照原版（Lix Extruder.hpp <c>filament_crossection</c>）：((d × d) × 0.25) × π。</summary>
    public static double FilamentCrossSectionMm2(FilamentSettings fil)
    {
        ArgumentNullException.ThrowIfNull(fil);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fil.DiameterNm);
        double d = fil.DiameterNm / NmPerMm;
        return d * d * 0.25 * Math.PI;
    }

    /// <summary>
    /// 每 mm 走线的线材长度 e_per_mm 照原版次序（Lix GCode.cpp）：mm3 = <see cref="Mm3PerMm"/> × print_flow_ratio × filament_flow_ratio，再乘角色系数：
    /// 顶面、底面、内部桥接、Brim、支撑过渡层一组（恒生效），其余角色在斜接缝段先乘 <paramref name="scarfFlowRatio"/>，再乘 set_other_flow_ratios 一组（关时为 1）与首层系数（Brim、裙边除外）；
    /// e_per_mm = (filament_flow_ratio ÷ 耗材截面) × mm3 ÷ filament_flow_ratio。系数的取值与 <see cref="FlowFactor"/> 同表。擦拭塔不经此式。
    /// </summary>
    public static double EPerMm(long widthNm, long heightNm, ExtrusionRole role, bool firstLayer, FilamentSettings fil, WriterSettings s, double scarfFlowRatio = 1.0)
    {
        ArgumentNullException.ThrowIfNull(fil);
        ArgumentNullException.ThrowIfNull(s);
        double ff = fil.FlowRatio;
        double mm3 = Mm3PerMm(widthNm, heightNm) * s.PrintFlowRatio;
        mm3 *= ff;
        bool always = role is ExtrusionRole.TopSurface or ExtrusionRole.BottomSurface or ExtrusionRole.InternalBridge or ExtrusionRole.Brim or ExtrusionRole.SupportTransition;
        double kRole = RoleRatio(role, fil, s);
        if (always)
        {
            mm3 *= kRole;
        }
        else
        {
            mm3 *= scarfFlowRatio;
            mm3 *= kRole; // set_other_flow_ratios 一组（关时表中为 1）
        }

        if (firstLayer && role is not (ExtrusionRole.Brim or ExtrusionRole.Skirt))
        {
            mm3 *= s.FirstLayerFlowRatio; // set_other_flow_ratios 关时为 1
        }

        double ePerMm3 = ff;
        ePerMm3 /= FilamentCrossSectionMm2(fil);
        double e = ePerMm3 * mm3;
        e /= ff;
        return e;
    }

    /// <summary>
    /// 一行的 E 写出单位数（10⁻⁵ mm）照原版（Lix GCodeWriter.cpp <c>emit_axis</c>：<c>int64(std::round(v × 10⁵))</c>，四舍五入远离零）：
    /// dE 在 double 中直接取整，不经整数 nm。
    /// </summary>
    public static long EUnits(double eMm)
    {
        double v = eMm * 100000.0;
        if (!double.IsFinite(v) || Math.Abs(v) >= 9e15)
        {
            throw new OverflowException("E out of representable range");
        }

        return Geo.SegmentVoronoi.MedialAxisGeometry.RoundHalfAway(v);
    }

    public static long MmToNm(double mm) => mm < 0 ? -ToNm(-mm) : ToNm(mm);

    // 顶面优先取耗材值；表中没有的角色为 1。
    private static double RoleRatio(ExtrusionRole role, FilamentSettings fil, WriterSettings s) =>
        role == ExtrusionRole.TopSurface && fil.TopSurfaceFlowRatio is double top
            ? top
            : (s.RoleFlow.TryGetValue(role, out double r) ? r : 1.0);

    /// <summary>体积（mm³）→ 线材长度（整数 nm）：V ÷ a_f，一次取整（擦拭塔清料量的截止）。</summary>
    public static long VolumeToFilamentNm(double volumeMm3, FilamentSettings fil)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(volumeMm3);
        return ToNm(volumeMm3 / FilamentAreaMm2(fil));
    }

    private static long ToNm(double mm)
    {
        ConversionResult r = LengthConversion.FromMm(mm);
        return r.IsOk ? r.Value : throw new OverflowException("filament length out of representable range");
    }
}
