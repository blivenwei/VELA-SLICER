using System;
using System.Numerics;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.ToolChange;

/// <summary>
/// 塔冲刷三个开关，照原版翻译〔Core U1TCO/PrimeVolume.cpp、Prime.cpp〕：
/// <list type="bullet">
/// <item><c>u1tco_prime_by_material</c>：冲刷量按新耗材的材料族取基础量，不低于新耗材的最少冲刷量；关闭时为 max(<c>prime_volume</c>, 最少冲刷量)。Core 的深色换浅色 × 1.3 不用（已知差异：U1
/// 每头一个喷嘴，换入头没有旧色要冲）。</item>
/// <item><c>u1tco_prime_flow</c> &gt; 0：首层以外冲刷第 0 行按 <c>u1tco_prime_first_speed</c>，其余行按 min(250, flow ÷ 每 mm 体积)，flow =
/// min(<c>u1tco_prime_flow</c>, 0.7 × 耗材体积流量上限)，第 0 行不快于其余行。</item>
/// <item><c>u1tco_unload_flow_cap</c>：卸料线速度 ≤ 0.7 × 耗材体积流量上限 ÷ 每 mm 体积，挤出量不变。</item>
/// </list>
/// </summary>
internal static class TowerPrime
{
    internal const string ByMaterialKey = "u1tco_prime_by_material";
    internal const string FlowKey = "u1tco_prime_flow";
    internal const string FirstSpeedKey = "u1tco_prime_first_speed";
    internal const string UnloadCapKey = "u1tco_unload_flow_cap";

    /// <summary>MAX_FLOW_RATIO〔Core：Prime.hpp〕：与校验器 X-FLOW 同一比例。</summary>
    private static readonly ExactRational MaxFlowRatio = new(7, 10);

    /// <summary>MAX_SPEED = 250 mm/s〔Core：Prime.hpp〕。</summary>
    private static readonly ExactRational MaxSpeed = ExactRational.FromInt(250);

    /// <summary>无族类型的基础量〔Core：PrimeVolume.cpp UNKNOWN_BASE_MM3〕。</summary>
    private const double UnknownBaseMm3 = 45;

    /// <summary>各材料族的基础冲刷量（mm³）〔Core：PrimeVolume.cpp FAMILY_BASE_MM3；族与类型同名，Materials.cpp material_families〕。</summary>
    private static readonly (string Family, double Mm3)[] FamilyBase =
    [
        ("PLA", 22), ("PETG", 36), ("PET", 36), ("PCTG", 36), ("ABS", 36), ("ASA", 36), ("HIPS", 36),
        ("PC", 40), ("PA", 40), ("TPU", 45), ("PEBA", 45), ("PVA", 45), ("BVOH", 45),
    ];

    internal static double Volume(TowerSizingInputs s, FilamentId from, FilamentId to)
    {
        TowerPurgeSettings t = s.PurgeOf(to);
        double floor = t.MinimalPurgeOnWipeTowerMm3;
        if (!s.PrimeByMaterial)
        {
            return Math.Max(s.PrimeVolumeMm3, floor);
        }

        return Math.Max(BaseForType(t.FilamentType), floor);
    }

    /// <summary>材料族基础量：先按整串，再按 '-' 或 ' ' 之前的主类型（PLA-CF、PLA Silk → PLA）〔Core：PrimeVolume.cpp prime_base_for_type〕。</summary>
    internal static double BaseForType(string? filamentType)
    {
        string type = filamentType ?? string.Empty;
        double? b = Lookup(type);
        int cut = type.IndexOfAny(['-', ' ']);
        if (b is null && cut > 0)
        {
            b = Lookup(type[..cut]);
        }

        return b ?? UnknownBaseMm3;
    }

    private static double? Lookup(string type)
    {
        foreach ((string family, double mm3) in FamilyBase)
        {
            if (string.Equals(family, type, StringComparison.Ordinal))
            {
                return mm3;
            }
        }

        return null;
    }

    /// <summary>
    /// S2 冲刷速度（mm/s）〔Core：Prime.cpp PrimeSpeedConfig::speeds〕：不生效时 null。<paramref name="mm3PerMmNm2"/> 为冲刷行每 mm 体积（nm²，含流量系数与 f）。
    /// </summary>
    internal static (ExactRational First, ExactRational Others)? Speeds(ToolChangeSettings s, FilamentId to, ExactRational mm3PerMmNm2, bool firstLike)
    {
        if (!(s.PrimeFlowMm3S > 0) || firstLike || !mm3PerMmNm2.IsPositive)
        {
            return null;
        }

        ExactRational flow = ExactRational.FromDouble(s.PrimeFlowMm3S);
        double mvs = s.Filament(to).MaxVolumetricSpeed;
        if (mvs > 0)
        {
            flow = ExactRational.Min(flow, MaxFlowRatio * ExactRational.FromDouble(mvs));
        }

        ExactRational rest = ExactRational.Min(MaxSpeed, flow * ExactRational.FromInt(BigInteger.Pow(10, 12)) / mm3PerMmNm2);
        return (ExactRational.Min(ExactRational.FromDouble(s.PrimeFirstSpeed), rest), rest);
    }

    /// <summary>
    /// 卸料线速度封顶（mm/s）〔Core：Prime.cpp PrimeSpeedConfig::unload_feed〕：开关打开且耗材上限 &gt; 0 时 min(v, 0.7 × mvs ÷ 每 mm 体积)；否则 v。
    /// <paramref name="mm3PerMmNm2"/> 为卸料线每 mm 体积（nm²，原版按 A(w_u, h)、不含流量系数）。
    /// </summary>
    internal static ExactRational UnloadCap(ToolChangeSettings s, FilamentId from, ExactRational v, ExactRational mm3PerMmNm2)
    {
        double mvs = s.Filament(from).MaxVolumetricSpeed;
        if (!s.UnloadFlowCap || !(mvs > 0) || !mm3PerMmNm2.IsPositive)
        {
            return v;
        }

        return ExactRational.Min(v, MaxFlowRatio * ExactRational.FromDouble(mvs) * ExactRational.FromInt(BigInteger.Pow(10, 12)) / mm3PerMmNm2);
    }
}
