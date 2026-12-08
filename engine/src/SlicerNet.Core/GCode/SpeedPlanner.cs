using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.GCode;

/// <summary>
/// 速度与加速度的选取。速度 mm/s、加速度 mm/s²；
/// 速度的 min / 比较在 binary64 中进行，平局取较小值；加速度结果为整数（经 <see cref="Rounding.HalfUp"/>）。
/// </summary>
internal static class SpeedPlanner
{
    public static double BaseSpeed(ExtrusionRole role, bool firstLayer, WriterSettings s)
    {
        ArgumentNullException.ThrowIfNull(s);
        if (!firstLayer && role == ExtrusionRole.OuterWall && s.Calib?.OuterWallSpeed is double calib)
        {
            return calib; // 校准件本层的外墙速度改值（VFA、最大体积速度塔）〔照 OrcaSlicer GCode.cpp m_calib_config outer_wall_speed〕
        }

        var table = firstLayer ? s.RoleSpeedFirstLayer : s.RoleSpeed;
        return table.TryGetValue(role, out double v)
            ? v
            : throw new InvalidOperationException("no speed configured for extrusion role " + role.ToString());
    }

    /// <summary>不按首层取速、也不过渡的层号（有筏时筏层 1…N 与物体之下插入层的非物体路径）。</summary>
    public const int NoRampLayer = int.MaxValue;

    /// <summary>
    /// 求速用的层号 L：首层路径为 0；区域路径取该组层号 <c>Source.GroupLayer</c>（有筏时筏上物体首层为 0，
    /// 照原版 <c>object_layer_over_raft</c> 取首层速度，其上从 1 起过渡）；其他路径（支撑、裙边、Brim 等）取输出层号 <paramref name="outputLayer"/>，
    /// 有筏（<paramref name="raftLayers"/> = N &gt; 0）时输出层 0 仍为 0，其余为 输出层号 − N，不为正时为 <see cref="NoRampLayer"/>
    /// 〔照 Lix GCode.cpp：按支撑层号 − <c>raft_layers</c> 过渡〕。
    /// </summary>
    public static int SpeedLayer(ExtrusionPath path, int outputLayer, int raftLayers = 0)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.FirstLayer)
        {
            return 0;
        }

        if (path.Source is PathSource src)
        {
            return src.GroupLayer;
        }

        if (raftLayers <= 0 || outputLayer == 0)
        {
            return outputLayer;
        }

        int l = outputLayer - raftLayers;
        return l > 0 ? l : NoRampLayer;
    }

    /// <summary>
    /// 挤出速度，次序固定：
    /// ① 角色键（第 1 层起列）；② 为 0 时取体积流量上限 Q_f ÷ (A × k)（上限取不到为内部错误）；③ L = 0 时改取第 0 层列（为 0 时同 ②）；
    /// ④ n = <c>slow_down_layers</c> &gt; 1 且 1 ≤ L ≤ n − 1：v₀ 为第 0 层所用键的原始值（墙类取 <c>initial_layer_speed</c>，其余（含 Brim）取
    /// <c>initial_layer_infill_speed</c>，不经 ② 换算），v₀ &lt; v 时 v = min(v, v₀ + (v − v₀) · L ÷ n)；擦拭塔不过渡；
    /// ⑤ 裙边且 <c>skirt_speed</c> &gt; 0：v = <c>skirt_speed</c>（覆盖 ③④）；⑥ v = min(v, Q_f ÷ (A × k))。
    /// A·k = 0 或 Q_f ≤ 0 时 ⑥ 不限速。层时间封顶（⑦）由调用方在此之后施加。
    /// </summary>
    public static double ExtrusionSpeed(ExtrusionRole role, int layer, long widthNm, long heightNm, FilamentSettings fil, WriterSettings s, ScarfSlope? slope = null) =>
        ExtrusionSpeed(role, layer, widthNm, heightNm, fil, s, null, slope);

    /// <summary>
    /// 同上，按路径求：支撑路径带小支撑周边速度时第 ① 步（第 1 层起列）改取该值；小周长墙环的墙段同样只取代第 ① 步（见 <see cref="SmallPerimeterSpeed"/>）；
    /// 其余路径与 <see cref="ExtrusionSpeed(ExtrusionRole, int, long, long, FilamentSettings, WriterSettings)"/> 逐位相同。
    /// </summary>
    public static double ExtrusionSpeed(ExtrusionPath path, int layer, FilamentSettings fil, WriterSettings s)
    {
        ArgumentNullException.ThrowIfNull(path);
        return ExtrusionSpeed(path.Role, layer, path.WidthNm, path.HeightNm, fil, s, path.SmallSupportSpeedMmS, path.Slope, SmallPerimeterSpeed(path, path.Role, s), path.FirstLayer);
    }

    /// <summary>
    /// 小周长墙环某一段的显式速度〔照 Lix GCode.cpp：<c>speed_for_path</c> 只给 !is_bridge 且 is_perimeter 的路径〕：
    /// 路径带 <see cref="ExtrusionPath.SmallPerimeter"/>、该段角色为外墙 / 内墙且 <see cref="WriterSettings.SmallPerimeterSpeed"/> &gt; 0 时取该值，否则（含悬垂墙段）为 null（按角色取速）。
    /// <paramref name="role"/> 为该段角色（悬垂分段后可能为 <see cref="ExtrusionRole.OverhangWall"/>）。
    /// </summary>
    public static double? SmallPerimeterSpeed(ExtrusionPath path, ExtrusionRole role, WriterSettings s)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(s);
        return path.SmallPerimeter && role is ExtrusionRole.OuterWall or ExtrusionRole.InnerWall && s.SmallPerimeterSpeed > 0 ? s.SmallPerimeterSpeed : null; // 原版 small_peri_speed > 0 才取
    }

    /// <summary>
    /// 速度为 0 时所取的体积流量上限（mm³/s）：开了自适应体积流量时为 min(<c>filament_max_volumetric_speed</c>, 拟合值)
    /// 〔照 Lix GCode.cpp calc_max_volumetric_speed〕。拟合值按段的层高 x、线宽 y（原版 float 存）求
    /// c0·x² + c1·y² + c2·x·y + c3·x + c4·y + c5，次序同原版；取小照 std::min（拟合值为 NaN 时取前者）。结果不大于 0 时原版写出非正的进给，
    /// 本引擎判不支持。
    /// </summary>
    private static double VolumetricLimit(FilamentSettings fil, long widthNm, long heightNm)
    {
        double max = fil.MaxVolumetricSpeed;
        if (fil.VolumetricSpeedCoefficients is not double[] cs)
        {
            return max;
        }

        double x = (float)(heightNm / 1_000_000.0);
        double y = (float)(widthNm / 1_000_000.0);
        double fitted = (cs[0] * x * x) + (cs[1] * y * y) + (cs[2] * x * y) + (cs[3] * x) + (cs[4] * y) + cs[5];
        double limit = fitted < max ? fitted : max;
        return limit > 0.0
            ? limit
            : throw WriterSettingsBuilder.AdaptiveVolumetricUnsupported(limit, x, y);
    }

    /// <summary>
    /// 按段求（悬垂分段等）：<paramref name="smallPerimeter"/> 非 null 时取代第 ① 步（第 1 层起列），不再与 <c>scarf_joint_speed</c> 取小
    /// 〔照 Lix GCode.cpp：斜坡取小只在 speed == −1 分支〕。其余步骤不变。
    /// <paramref name="flowFirst"/> 为该段的打印首层标志（<see cref="ExtrusionPath.FirstLayer"/>），只定体积流量换算的流量系数 k；为 null 时按 L = 0。
    /// 有筏时筏上物体首层 L = 0 而不是打印首层，k 不乘首层流量比，与实际挤出一致。
    /// </summary>
    public static double ExtrusionSpeed(ExtrusionRole role, int layer, long widthNm, long heightNm, FilamentSettings fil, WriterSettings s, ScarfSlope? slope, double? smallPerimeter, bool? flowFirst = null) =>
        ExtrusionSpeed(role, layer, widthNm, heightNm, fil, s, null, slope, smallPerimeter, flowFirst);

    private static double ExtrusionSpeed(ExtrusionRole role, int layer, long widthNm, long heightNm, FilamentSettings fil, WriterSettings s, double? smallSupport, ScarfSlope? slope, double? smallPerimeter = null, bool? flowFirst = null)
    {
        ArgumentNullException.ThrowIfNull(fil);
        ArgumentNullException.ThrowIfNull(s);
        ArgumentOutOfRangeException.ThrowIfNegative(layer);
        bool first = layer == 0;
        double ak = ExtrusionMath.Mm3PerMm(widthNm, heightNm) * ExtrusionMath.FlowFactor(role, flowFirst ?? first, fil, s) * (slope?.FlowRatio ?? 1.0); // 截面同挤出的 float mm3_per_mm〔照 RC1 GCode.cpp〕；斜接缝段流量比计入体积流量（原版乘入 mm3_per_mm）
        bool capped = ak > 0.0 && fil.MaxVolumetricSpeed > 0.0;
        double v = !first && smallSupport is double vs && vs > 0.0 ? vs : BaseSpeed(role, first, s);   // ① / ③（小支撑周边只取代第 1 层起列）
        bool small = !first && smallPerimeter is not null;
        if (small)
        {
            v = smallPerimeter!.Value; // 小周长墙环：显式速度只取代第 1 层起列，第 0 层仍取第 0 层列
        }
        if (!first && role == ExtrusionRole.Ironing && fil.IroningSpeedMmS is double iv)
        {
            v = iv; // 熨烫速度的耗材覆盖〔照 Lix GCode.cpp〕
        }

        if (!small && slope is not null && role is ExtrusionRole.OuterWall or ExtrusionRole.InnerWall && v > 0.0)
        {
            v = slope.Speed(v); // 斜接缝段：min(墙速度, scarf_joint_speed)〔照 Lix GCode.cpp〕
        }
        if (v == 0.0)
        {
            // ②（自适应体积流量只在这一步取小，⑥ 仍按 filament_max_volumetric_speed 封顶）〔照 Lix GCode.cpp〕
            v = capped
                ? VolumetricLimit(fil, widthNm, heightNm) / ak
                : throw new InvalidOperationException("the speed of extrusion role " + role.ToString()
                    + " is 0 and no volumetric limit applies (filament_max_volumetric_speed <= 0 or zero cross-section); S-GC-001 0.1l 3.2.1 supplement item 3");
        }

        int n = s.SlowDownLayers;
        if (n > 1 && layer >= 1 && layer <= n - 1 && role != ExtrusionRole.PrimeTower)
        {
            // ④
            // 过渡只认墙类：Brim 的 v₀ 按源码为 initial_layer_infill_speed（不可达）。
            double v0 = role is ExtrusionRole.OuterWall or ExtrusionRole.InnerWall or ExtrusionRole.OverhangWall
                ? s.InitialLayerSpeed
                : s.InitialLayerInfillSpeed;
            if (v0 < v)
            {
                double ramp = v0 + ((v - v0) * layer / n);
                if (ramp < v)
                {
                    v = ramp;
                }
            }
        }

        if (role == ExtrusionRole.Skirt && s.SkirtSpeed > 0.0)
        {
            v = s.SkirtSpeed;   // ⑤
        }

        if (capped)
        {
            // ⑥
            double cap = fil.MaxVolumetricSpeed / ak;
            if (cap <= v)
            {
                v = cap;
            }
        }

        if (role == ExtrusionRole.OuterWall && s.ResonanceAvoidance is (double raMin, double raMax) && !(v > raMax))
        {
            // ⑦ 外墙共振规避〔照 Lix GCode.cpp〕：⑥ 之后的速度不高于上限时，落在区间下半段压到下限，
            //   上半段抬到上限（可高于 ⑥ 的体积流量上限，原版同）；原版二次封顶与 ⑥ 相同，无作用。
            if (v < raMax)
            {
                v = v < raMin + ((raMax - raMin) / 2) ? Math.Min(v, raMin) : raMax;
            }
        }

        return v;
    }

    /// <summary>写出的 F 下界（mm/min）：低于此值的运动不写出（与 <see cref="FeedCap"/> 同一口径）。</summary>
    public const double MinFeedMmPerMin = 60.0;

    /// <summary>F &lt; <see cref="MinFeedMmPerMin"/>（含 NaN、负值）为内部前置条件失败（退出码 70），不写出近 F0 的运动。</summary>
    public static void RequireFeed(double feedMmPerMin) => RequireFeed(feedMmPerMin, MinFeedMmPerMin);

    /// <summary>
    /// F &lt; <paramref name="minFeed"/>（含 NaN、负值）为内部前置条件失败（退出码 70）。<paramref name="minFeed"/> 只在层时间降速的
    /// <c>slow_down_min_speed</c> = 0 一路取 1（<see cref="CoolingFeed.MinFeed"/>），其余恒为 60。
    /// </summary>
    public static void RequireFeed(double feedMmPerMin, double minFeed)
    {
        if (!(feedMmPerMin >= minFeed))
        {
            throw new InvalidOperationException("feed rate below " + (minFeed >= MinFeedMmPerMin ? "60" : "1") + " mm/min ("
                + (double.IsNaN(feedMmPerMin) ? "NaN" : feedMmPerMin < 0 ? "negative" : "too low") + "); the move is not written (D-GC-001 2.25)");
        }
    }

    public static double TravelSpeed(bool firstLayer, WriterSettings s)
    {
        ArgumentNullException.ThrowIfNull(s);
        return firstLayer ? s.TravelSpeedFirstLayer : s.TravelSpeed;
    }

    /// <summary>降速目标倍数：T_layer &lt; 1.001 × θ 时降速，降到恰为 1.001 × θ（源码）。</summary>
    public const double ThetaFactor = 1.001;

    internal readonly record struct SlowDownFilament(int Filament, double Theta, double VMin);

    /// <summary>
    /// 层时间降速。F⁺ 按 (θ_f, 耗材号) 升序逐个处理：T = T_fix + Σ（第 i 个及之后各耗材的当前时间）；T ≥ 1.001 θ_i 不调整，否则第 i 个及之后的耗材共用一个速度 c 一起降
    /// （从最快的挤出移动降起、不按比例；每个耗材不低于自己的下限，原速低于下限的移动不抬高），使 T 恰为 1.001 θ_i；全部降到下限仍不够时全部取下限。
    /// 第 i 个处理完即定格，其时间并入 T_fix（含固定项、只有 E 项与不参与耗材的挤出）。返回：按逻辑耗材号的封顶速度（mm/s；null = 不封顶；0 = 取下限）
    /// 与降速后的 T（各段按最终速度逐段累加，binary64，输入次序；不由量化后的 F 回算）。
    /// 只用于 F⁺ 全部下限 &gt; 0 的层；有下限为 0 的耗材时调用方改用 <see cref="LayerSlowDownWithZeroMin"/>，这里遇到即内部错误。
    /// </summary>
    public static (double?[] Caps, double TAfter) LayerSlowDown(IReadOnlyList<LayerTimeTerm> terms, IReadOnlyList<SlowDownFilament> on, int filamentCount)
    {
        ArgumentNullException.ThrowIfNull(terms);
        ArgumentNullException.ThrowIfNull(on);
        var caps = new double?[filamentCount];
        var vMin = new double[filamentCount];
        var member = new bool[filamentCount];
        foreach (SlowDownFilament f in on)
        {
            if (!(f.VMin > 0))
            {
                throw new InvalidOperationException("slow_down_min_speed must be > 0 for filament " + (f.Filament + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) + " on this path (S-GC-001 3.2.3 item 11 uses LayerSlowDownWithZeroMin)");
            }

            vMin[f.Filament] = f.VMin;
            member[f.Filament] = true;
        }

        double tFix = 0.0;
        foreach (LayerTimeTerm t in terms)
        {
            if (!(t.Kind == LayerTimeKind.Capable && t.Filament >= 0 && member[t.Filament]))
            {
                tFix += t.LengthMm / t.SpeedMmS;
            }
        }

        SlowDownFilament[] order = [.. on];
        StableSort.SortBy<SlowDownFilament, (double, int)>(order, f => (f.Theta, f.Filament));
        var inGroup = new bool[filamentCount];
        foreach (SlowDownFilament f in order)
        {
            inGroup[f.Filament] = true;
        }

        double g = double.PositiveInfinity;                              // 组内共用的封顶速度（只降不升）
        foreach (SlowDownFilament fi in order)
        {
            double tGroup = GroupTime(terms, inGroup, vMin, g);
            double target = ThetaFactor * fi.Theta;
            if (tGroup > 0.0 && tFix + tGroup < target)                  // 组内没有可封顶挤出（如只在塔段挤出）时无从降速（第 7 款）
            {
                g = SolveCommonCap(terms, inGroup, vMin, target - tFix, g);
            }

            caps[fi.Filament] = double.IsPositiveInfinity(g) ? null : g;
            inGroup[fi.Filament] = false;                                 // 定格：时间并入 T_fix
            foreach (LayerTimeTerm t in terms)
            {
                if (t.Kind == LayerTimeKind.Capable && t.Filament == fi.Filament)
                {
                    tFix += t.LengthMm / Speed(t.SpeedMmS, g, vMin[t.Filament]);
                }
            }
        }

        double after = 0.0;
        foreach (LayerTimeTerm t in terms)
        {
            after += t.Kind == LayerTimeKind.Capable && t.Filament >= 0 && member[t.Filament] && caps[t.Filament] is double c
                ? t.LengthMm / Speed(t.SpeedMmS, c, vMin[t.Filament])
                : t.LengthMm / t.SpeedMmS;
        }

        return (caps, after);
    }

    /// <summary>原版冷却缓冲比较速度用的容差〔照 Lix libslic3r.h EPSILON〕。</summary>
    private const double CoolingEpsilon = 1e-4;

    /// <summary>
    /// 有 <c>slow_down_min_speed</c> = 0 的耗材时的层时间降速（照原版）〔照 Lix
    /// CoolingBuffer.cpp：slow_down_proportional、extruder_range_slow_down_non_proportional、calculate_layer_slowdown〕。
    /// F⁺ 逐个处理同 <see cref="LayerSlowDown"/>；某一步的范围含下限为 0 的耗材时：范围内按下限降序，下限 &gt; 0 的各档先把其后全部耗材降到 max(次高速度档, 该档下限)（够了即解出共用速度、结束），
    /// 到下限为 0 的那一档时把余下的拉伸量按比例摊给其后各耗材（每段时间乘 (T_adj + Δ) ÷ T_adj，不设下限）。范围不含下限为 0 的耗材时同 <see cref="LayerSlowDown"/>。
    /// 返回：按逻辑耗材号的封顶 c（mm/s；null = 不封顶）与比例 r（≥ 1；1 = 未按比例），一段的降速后速度为 min(v, max(c, v_min)) ÷ r；以及降速后的 T。
    /// </summary>
    public static (double?[] Caps, double[] Rates, double TAfter) LayerSlowDownWithZeroMin(IReadOnlyList<LayerTimeTerm> terms, IReadOnlyList<SlowDownFilament> on, int filamentCount)
    {
        ArgumentNullException.ThrowIfNull(terms);
        ArgumentNullException.ThrowIfNull(on);
        var cap = new double[filamentCount];
        var rate = new double[filamentCount];
        var vMin = new double[filamentCount];
        var member = new bool[filamentCount];
        Array.Fill(cap, double.PositiveInfinity);
        Array.Fill(rate, 1.0);
        foreach (SlowDownFilament f in on)
        {
            if (!(f.VMin >= 0))
            {
                throw new InvalidOperationException("slow_down_min_speed must be >= 0 (S-GC-001 9.2; checked by P2)");
            }

            vMin[f.Filament] = f.VMin;
            member[f.Filament] = true;
        }

        double Now(LayerTimeTerm t) => Math.Min(t.SpeedMmS, Math.Max(cap[t.Filament], vMin[t.Filament])) / rate[t.Filament];
        bool Capable(LayerTimeTerm t) => t.Kind == LayerTimeKind.Capable && t.Filament >= 0 && member[t.Filament];

        double tFix = 0.0;
        foreach (LayerTimeTerm t in terms)
        {
            if (!Capable(t))
            {
                tFix += t.LengthMm / t.SpeedMmS;
            }
        }

        SlowDownFilament[] order = [.. on];
        StableSort.SortBy<SlowDownFilament, (double, int)>(order, f => (f.Theta, f.Filament));
        var inRange = new bool[filamentCount];
        foreach (SlowDownFilament f in order)
        {
            inRange[f.Filament] = true;
        }

        for (int i = 0; i < order.Length; i++)
        {
            double tRange = 0.0;
            bool zero = false;
            for (int k = i; k < order.Length; k++)
            {
                zero |= order[k].VMin == 0;
            }

            foreach (LayerTimeTerm t in terms)
            {
                if (Capable(t) && inRange[t.Filament])
                {
                    tRange += t.LengthMm / Now(t);
                }
            }

            double target = ThetaFactor * order[i].Theta;
            if (tRange > 0.0 && tFix + tRange < target)
            {
                if (zero)
                {
                    StretchWithZeroMin(terms, order.AsSpan(i), target - (tFix + tRange), cap, rate, vMin, member);
                }
                else
                {
                    // 范围内全部下限 > 0（且 r = 1）：按当前速度解共用封顶（第 4、5 款），全部降到下限仍不够时取下限。
                    var now = new List<LayerTimeTerm>(terms.Count);
                    foreach (LayerTimeTerm t in terms)
                    {
                        now.Add(Capable(t) && inRange[t.Filament] ? t with { SpeedMmS = Now(t) } : t);
                    }

                    double c = SolveCommonCap(now, inRange, vMin, target - tFix, double.PositiveInfinity);
                    for (int k = i; k < order.Length; k++)
                    {
                        int f = order[k].Filament;
                        cap[f] = Math.Min(cap[f], Math.Max(c, vMin[f]));
                    }
                }
            }

            int fi = order[i].Filament;
            inRange[fi] = false;                                          // 定格：时间并入 T_fix
            foreach (LayerTimeTerm t in terms)
            {
                if (Capable(t) && t.Filament == fi)
                {
                    tFix += t.LengthMm / Now(t);
                }
            }
        }

        var caps = new double?[filamentCount];
        double after = 0.0;
        foreach (LayerTimeTerm t in terms)
        {
            after += Capable(t) ? t.LengthMm / Now(t) : t.LengthMm / t.SpeedMmS;
        }

        foreach (SlowDownFilament f in on)
        {
            caps[f.Filament] = double.IsPositiveInfinity(cap[f.Filament]) ? null : cap[f.Filament];
        }

        return (caps, rate, after);
    }

    /// <summary>
    /// 一步范围含下限为 0 的耗材时的拉伸（原版 extruder_range_slow_down_non_proportional 第一档即返回的那一轮）：
    /// 速度档 = 范围内当前最快速度，次高档 = 低于它（差 &gt; 1e-4）的最快速度；范围按下限降序（相差 1e-4 以内的并作一档），
    /// 下限 &gt; 0 的档：其后全部耗材降到 L = max(次高档, 下限)，若可得拉伸量够就解出 L' ≥ L 使拉伸量恰好、结束，否则扣去可得量继续；
    /// 到下限为 0 的档：其后各耗材按比例 (T_adj + Δ) ÷ T_adj 拉伸。
    /// </summary>
    private static void StretchWithZeroMin(IReadOnlyList<LayerTimeTerm> terms, ReadOnlySpan<SlowDownFilament> range, double stretch, double[] cap, double[] rate, double[] vMin, bool[] member)
    {
        SlowDownFilament[] byMin = range.ToArray();
        StableSort.SortBy<SlowDownFilament, (double, int)>(byMin, f => (-f.VMin, f.Filament));
        var sub = new bool[cap.Length];
        foreach (SlowDownFilament f in byMin)
        {
            sub[f.Filament] = true;
        }

        double Now(LayerTimeTerm t) => Math.Min(t.SpeedMmS, Math.Max(cap[t.Filament], vMin[t.Filament])) / rate[t.Filament];
        bool In(LayerTimeTerm t) => t.Kind == LayerTimeKind.Capable && t.Filament >= 0 && member[t.Filament] && sub[t.Filament];

        double top = 0.0;
        foreach (LayerTimeTerm t in terms)
        {
            if (In(t))
            {
                top = Math.Max(top, Now(t));
            }
        }

        double next = 0.0;
        foreach (LayerTimeTerm t in terms)
        {
            if (In(t) && Now(t) <= top - CoolingEpsilon)
            {
                next = Math.Max(next, Now(t));
            }
        }

        int a = 0;
        while (a < byMin.Length)
        {
            double m = byMin[a].VMin;
            if (m == 0)
            {
                double tAdj = 0.0;
                foreach (LayerTimeTerm t in terms)
                {
                    if (In(t))
                    {
                        tAdj += t.LengthMm / Now(t);
                    }
                }

                if (tAdj > 0.0)
                {
                    double factor = (tAdj + stretch) / tAdj;
                    for (int k = a; k < byMin.Length; k++)
                    {
                        rate[byMin[k].Filament] *= factor;
                    }
                }

                return;
            }

            double limit = Math.Max(next, m);
            var faster = new List<(double Len, double V)>();
            double available = 0.0;
            foreach (LayerTimeTerm t in terms)
            {
                if (In(t) && Now(t) > limit)
                {
                    double v = Now(t);
                    faster.Add((t.LengthMm, v));
                    available += (t.LengthMm / v) * ((v / limit) - 1.0);
                }
            }

            double l = limit;
            bool done = available >= stretch;
            if (done)
            {
                l = StretchTo(faster, limit, stretch);
            }
            else
            {
                stretch -= available;
            }

            for (int k = a; k < byMin.Length; k++)
            {
                int f = byMin[k].Filament;
                cap[f] = Math.Min(cap[f], l * rate[f]);
            }

            if (done)
            {
                return;
            }

            // 下限相差 1e-4 以内的耗材已随本档一起降过〔照 Lix CoolingBuffer.cpp〕。
            for (a++; a < byMin.Length && byMin[a].VMin > m - CoolingEpsilon; a++)
            {
            }

            for (int k = 0; k < a; k++)
            {
                sub[byMin[k].Filament] = false;                           // 下一档的范围只含其后各耗材
            }
        }
    }

    /// <summary>
    /// 解 L ∈ [<paramref name="limit"/>, 最快]，使把快于 L 的段降到 L 所增加的时间恰为 <paramref name="stretch"/>（原版 new_feedrate_to_reach_time_stretch 的闭式解）：
    /// 自高向低逐段，取前 k 段时 L = Σlen ÷ (Δ + Σ len ÷ v)，落在 [第 k+1 段速度（或 limit）, 第 k 段速度] 内即是解。
    /// </summary>
    private static double StretchTo(List<(double Len, double V)> list, double limit, double stretch)
    {
        (double Len, double V)[] faster = [.. list];
        StableSort.SortBy<(double Len, double V), double>(faster, x => -x.V);
        double len = 0.0, time = 0.0;
        for (int k = 0; k < faster.Length; k++)
        {
            len += faster[k].Len;
            time += faster[k].Len / faster[k].V;
            double l = len / (stretch + time);
            double lower = k + 1 < faster.Length ? faster[k + 1].V : limit;
            if (l >= lower)
            {
                return Math.Min(l, faster[k].V);
            }
        }

        return limit;
    }

    /// <summary>共用封顶 c 下一段可封顶挤出的速度：min(v, max(c, v_min))（高于封顶的降到 c，不低于下限；原速低于下限的不抬高）。</summary>
    private static double Speed(double v, double c, double vMin) => Math.Min(v, Math.Max(c, vMin));

    private static double GroupTime(IReadOnlyList<LayerTimeTerm> terms, bool[] inGroup, double[] vMin, double c)
    {
        double t = 0.0;
        foreach (LayerTimeTerm x in terms)
        {
            if (x.Kind == LayerTimeKind.Capable && x.Filament >= 0 && inGroup[x.Filament])
            {
                t += x.LengthMm / Speed(x.SpeedMmS, c, vMin[x.Filament]);
            }
        }

        return t;
    }

    /// <summary>
    /// 解组内共用封顶 c ≤ <paramref name="upper"/>，使 Σ L ÷ min(v, max(c, v_min)) = <paramref name="tau"/>（闭式分段解）：
    /// 断点为各段的 v 与各耗材的 v_min，自高向低逐段；区间 (lo, hi] 内时间 = A + B ÷ c，c = B ÷ (τ − A)。函数连续、单调不增，有解则唯一。
    /// 全部取下限仍不足 τ 时返回 0（各耗材取自己的下限）。
    /// </summary>
    private static double SolveCommonCap(IReadOnlyList<LayerTimeTerm> terms, bool[] inGroup, double[] vMin, double tau, double upper)
    {
        var points = new List<double>();
        foreach (LayerTimeTerm x in terms)
        {
            if (x.Kind == LayerTimeKind.Capable && x.Filament >= 0 && inGroup[x.Filament])
            {
                points.Add(x.SpeedMmS);
                points.Add(vMin[x.Filament]);
            }
        }

        // 上界：组内尚未封顶时取最快的速度（再高的封顶不起作用），否则取当前共用封顶。
        double hi = upper;
        if (double.IsPositiveInfinity(hi))
        {
            hi = 0.0;
            foreach (double p in points)
            {
                hi = Math.Max(hi, p);
            }
        }

        var cuts = new SortedSet<double>(Comparer<double>.Create((a, b) => b.CompareTo(a))) { 0.0 };
        foreach (double p in points)
        {
            if (p < hi)
            {
                cuts.Add(p);
            }
        }

        foreach (double lo in cuts)
        {
            double a = 0.0;
            double bLen = 0.0;
            foreach (LayerTimeTerm x in terms)
            {
                if (!(x.Kind == LayerTimeKind.Capable && x.Filament >= 0 && inGroup[x.Filament]))
                {
                    continue;
                }

                double vm = vMin[x.Filament];
                if (x.SpeedMmS <= lo)
                {
                    a += x.LengthMm / x.SpeedMmS;                        // 已低于区间：原速
                }
                else if (vm >= hi)
                {
                    a += x.LengthMm / Math.Min(x.SpeedMmS, vm);          // 下限高于区间：停在下限
                }
                else
                {
                    bLen += x.LengthMm;                                  // 区间内速度 = c
                }
            }

            if (bLen > 0.0 && tau - a > 0.0)
            {
                // 自上而下逐区间：第一个满足 c > lo 的区间即是解所在区间。c 略大于 hi 只能是解恰在断点 hi 上、浮点误差所致，
                // 取 hi；若要求 c ≤ hi，上下两个区间都会拒绝它，整组掉到下限。
                double c = bLen / (tau - a);
                if (c > lo)
                {
                    return Math.Min(c, hi);
                }
            }

            hi = lo;
        }

        return 0.0;
    }

    /// <summary>
    /// 封顶 F（mm/min）= max(⌊60 · v_cap + 0.5⌋, 60 · v_min,f)（四舍五入；各耗材取自己的下限）。
    /// v_cap = 0 表示取下限。结果 &lt; 60 mm/min 为内部前置条件失败（P2 已保证 slow_down_min_speed &gt; 0；不写出近 F0 的运动）。
    /// </summary>
    public static double FeedCap(double vCap, double vMin, int outputLayer)
    {
        double f = Math.Max(Math.Floor((60.0 * vCap) + 0.5), 60.0 * vMin);
        return f >= 60.0
            ? f
            : throw new InvalidOperationException("layer-time slow-down cap is below 60 mm/min at output layer " + (outputLayer + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) + " (S-GC-001 9.2)");
    }

    /// <summary>
    /// 部件风扇百分比 p：l &lt; X_f 为 0；T ≤ a 取 max；否则 T ≥ b 取 min；
    /// 否则 p = max − ((max − min) × (T − a)) ÷ (b − a)（先乘、再除、后减，不用 FMA）。b ≤ a 时同一次序。
    /// </summary>
    public static double PartFanPercent(FilamentCooling c, int layer, double t)
    {
        ArgumentNullException.ThrowIfNull(c);
        if (InitialLayerOverride(c, layer))
        {
            return c.InitialLayerFanPercent; // MC-2 第 3 款：第 0 层首层风扇覆盖
        }

        if (layer < c.CloseFanFirstLayers)
        {
            return 0;
        }

        double a = c.SlowDownLayerTimeS;
        double b = c.FanCoolingLayerTimeS;
        double max = c.FanMaxPercent;
        double min = c.FanMinPercent;
        double v;
        if (t <= a)
        {
            v = max;
        }
        else if (t >= b)
        {
            v = c.ReduceFanStopStartFreq ? min : 0; // reduce_fan_stop_start_freq〔照 Lix CoolingBuffer〕
        }
        else
        {
            double num = (max - min) * (t - a);
            v = Math.Floor(max - (num / (b - a))); // 插值结果先向下取整为整数百分比
        }

        return Ramp(c, layer, v);
    }

    /// <summary>首层风扇覆盖：第 0 层、`initial_layer_fan_speed` ≥ 0 且 `close_fan_the_first_x_layers` ≤ 0。</summary>
    /// <summary>
    /// 外墙不受层时间降速（<c>dont_slow_down_outer_wall</c>）：原版冷却缓冲对带 <c>;_EXTERNAL_PERIMETER</c> 的速度行不标可调，
    /// 该路径的时间计入固定部分、速度不封顶；只认外墙角色（原版 <c>is_external_perimeter</c> 只含 erExternalPerimeter）〔照 Lix CoolingBuffer.cpp、ExtrusionEntity.hpp〕。
    /// </summary>
    public static bool OuterWallExempt(FilamentCooling c, ExtrusionRole role)
    {
        ArgumentNullException.ThrowIfNull(c);
        return c.DontSlowDownOuterWall && role == ExtrusionRole.OuterWall;
    }

    public static bool InitialLayerOverride(FilamentCooling c, int layer)
    {
        ArgumentNullException.ThrowIfNull(c);
        return layer == 0 && c.InitialLayerFanPercent >= 0 && c.CloseFanFirstLayers <= 0;
    }

    /// <summary>
    /// 风扇爬升〔照 Lix CoolingBuffer〕：层号 ≥ X 且层号 + 1 &lt; M 时，有首层覆盖、X = 0、M &gt; 1 为锚定爬升
    /// ⌊锚 + (l ÷ (M − 1))·(v − 锚) + 0.5⌋，否则 ⌊v·(l + 1 − X) ÷ (M − X) + 0.5⌋；限 0～255。悬垂目标值同样爬升。
    /// </summary>
    public static double Ramp(FilamentCooling c, int layer, double v)
    {
        ArgumentNullException.ThrowIfNull(c);
        int x = c.CloseFanFirstLayers;
        int m = c.FullFanSpeedLayer;
        if (layer < x || layer + 1 >= m)
        {
            return v;
        }

        double r;
        if (c.InitialLayerFanPercent >= 0 && x == 0 && m > 1)
        {
            double anchor = c.InitialLayerFanPercent;
            r = Math.Floor(anchor + ((double)layer / (m - 1) * (v - anchor)) + 0.5);
        }
        else
        {
            r = Math.Floor((v * (layer + 1 - x) / (m - x)) + 0.5);
        }

        return Math.Clamp(r, 0, 255);
    }

    /// <summary>第二路风扇 s = ⌊255 · p ÷ 100⌋（先乘后除）。p 在 0–100 之内（P2 / 构造器已检查）。</summary>
    public static int FanCount(double percent) => (int)Math.Floor(255.0 * percent / 100.0);

    /// <summary>部件风扇 s = ⌊255.5 · p ÷ 100⌋（〔照 Lix GCodeWriter::set_fan〕；p 为整数百分比）。</summary>
    public static int PartFanCount(double percent) => (int)Math.Floor(255.5 * percent / 100.0);

    public static int AuxFanCount(FilamentCooling c, int layer)
    {
        ArgumentNullException.ThrowIfNull(c);
        return layer < c.CloseFanFirstLayers ? 0 : FanCount(c.AuxFanPercent);
    }

    /// <summary>加速度。<paramref name="role"/> 为 null 表示空驶。0 取 `default_acceleration`。不封顶（封顶见 <see cref="CapAccel"/>）；设置中的值已是整数，这里不再取整。</summary>
    public static int Acceleration(ExtrusionRole? role, bool firstLayer, WriterSettings s)
    {
        ArgumentNullException.ThrowIfNull(s);
        int a = role is null
            ? (firstLayer ? s.TravelAccelFirstLayer : s.TravelAccel)
            : (firstLayer ? s.FirstLayerAccel : (s.RoleAccel.TryGetValue(role.Value, out int r) ? r : s.DefaultAccel));
        return a == 0 ? s.DefaultAccel : a;
    }

    /// <summary>
    /// 加速度上限：物理头 <paramref name="head"/> 的 A_cfg（&gt; 0 时）与固件上限 K_a（有值时）中的较小者；
    /// 打印与空驶同一上限。两者都没有时为 0：无档案且预设上限为 0，不写 <c>ACCEL</c>。
    /// </summary>
    public static int AccelLimit(int head, WriterSettings s)
    {
        ArgumentNullException.ThrowIfNull(s);
        int cfg = head >= 0 && head < s.AccelCapByHead.Count ? s.AccelCapByHead[head] : 0;
        if (s.FirmwareMaxAccel is int ka)
        {
            return cfg > 0 && cfg < ka ? cfg : ka;
        }

        return cfg;
    }

    /// <summary>按 <see cref="AccelLimit"/> 封顶；上限为 0 时返回 0（不写）。</summary>
    public static int CapAccel(int a, int head, WriterSettings s)
    {
        int limit = AccelLimit(head, s);
        return limit > 0 && a > limit ? limit : (limit > 0 ? a : 0);
    }

    /// <summary>
    /// `ACCEL_TO_DECEL` 的值：ACCEL × `accel_to_decel_factor`（百分数已除以 100），不取整；
    /// 写出见 <see cref="AccelToDecelText"/>。调用方先检查 `accel_to_decel_enable`。
    /// </summary>
    public static double AccelToDecel(int accel, WriterSettings s)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentOutOfRangeException.ThrowIfNegative(accel);
        double b = accel * s.AccelToDecelFactor;
        return double.IsFinite(b) && b >= 0
            ? b
            : throw new ArgumentOutOfRangeException(nameof(s), "accel_to_decel_factor gives an out-of-range value");
    }

    /// <summary>
    /// `ACCEL_TO_DECEL` 的写出文本：照原版按 C++ ostream 缺省写（%g，6 位有效数字；1000–9999 带 3 位小数的值截成 2 位〔照 RC1 GCodeWriter.cpp〕）。
    /// 越出定点范围（极小系数、无档案时的超大预设上限）照 %g 写指数（<see cref="FileFrame.OstreamG6"/>）。
    /// </summary>
    public static string AccelToDecelText(int accel, WriterSettings s) => FileFrame.OstreamG6(AccelToDecel(accel, s));

    public static double FeedMmPerMin(double speedMmS) => 60.0 * speedMmS;
}
