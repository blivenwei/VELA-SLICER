using System;

namespace SlicerNet.Core.GCode;

/// <summary>一个耗材在一层的层时间降速：封顶 F（下限 &gt; 0 时）或按比例拉伸（<c>slow_down_min_speed</c> = 0）。写出器与压力均衡之后的冷却都只经 <see cref="Apply"/> 改速度。</summary>
/// <param name="CapF">不按比例时的封顶 F（mm/min，整数值；不封顶为 +∞）。</param>
/// <param name="CapMmS">封顶速度 c（mm/s；不封顶为 +∞）。</param>
/// <param name="VMin">本耗材的 <c>slow_down_min_speed</c>（mm/s，≥ 0）。</param>
/// <param name="Rate">按比例拉伸的倍数 r（≥ 1；1 = 不按比例）。</param>
internal readonly record struct CoolingFeed(double CapF, double CapMmS, double VMin, double Rate)
{
    /// <summary>按比例拉伸（第 11 款）：每段速度都改写。</summary>
    public bool Proportional => Rate != 1.0;

    /// <summary>
    /// 降速后写出的 F 的下界（mm/min）：下限为 0 的耗材照原版不设 60 mm/min 下界，只拒绝四舍五入后为 0 的 F（Klipper 拒收 F ≤ 0 的行，
    /// 会在打印中途报错停机；与原版的已知差异），其余耗材仍为 60。
    /// </summary>
    public double MinFeed => VMin == 0 ? 1.0 : SpeedPlanner.MinFeedMmPerMin;

    /// <summary>
    /// 降速后的 F（mm/min）：按比例时 ⌊60 · min(F/60, max(c, v_min)) ÷ r + 0.5⌋（每段都改，原版 apply_layer_cooldown 的 int(floor(60·feedrate + 0.5))），
    /// 否则 min(F, 封顶 F)。结果低于 <see cref="MinFeed"/> 为内部前置条件失败（退出码 70）。
    /// </summary>
    public double Apply(double feedMmPerMin)
    {
        double f = Proportional
            ? Math.Floor((60.0 * Math.Min(feedMmPerMin / 60.0, Math.Max(CapMmS, VMin)) / Rate) + 0.5)
            : Math.Min(feedMmPerMin, CapF);
        SpeedPlanner.RequireFeed(f, MinFeed);
        return f;
    }

    public bool Slows(double feedMmPerMin) => Apply(feedMmPerMin) < feedMmPerMin;
}
