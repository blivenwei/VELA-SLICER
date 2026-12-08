using System;
using SlicerNet.Core.Machine;

namespace SlicerNet.Core.Validation.Collision;

/// <summary>机头的三部分。</summary>
[Flags]
internal enum HeadPart
{
    None = 0,

    /// <summary>喷嘴尖：喷嘴外扩 <see cref="ToolheadSweep.TipReachMm"/> 的方块，底面为喷嘴尖。</summary>
    Tip = 1,

    /// <summary>机身（碰撞盒）：俯视为 <see cref="ToolheadBox"/> 的左右前后，底面为喷嘴尖 + <see cref="ToolheadBox.BodyBottomMm"/>。</summary>
    Body = 2,

    /// <summary>横杆：整条 X、喷嘴 Y ± <see cref="ToolheadBox.RodHalfBandMm"/>，底面为喷嘴尖 + <see cref="ToolheadBox.RodHeightMm"/>。</summary>
    Rod = 4,

    All = Tip | Body | Rod,
}

/// <summary>一次判定中净空最小的部分：材料高度 <see cref="Height"/>，该部分在此处容许的最高材料高度 <see cref="Allowed"/>（已减余量）。</summary>
internal readonly record struct SweepHit(HeadPart Part, double Height, double Allowed)
{
    /// <summary>净空（mm）：容许高度 − 材料高度；为负即碰撞。</summary>
    public double Clearance => Allowed - Height;
}

/// <summary>
/// 分道塔离件判定的机头几何：碰撞盒轴对齐（机头不转动），沿暂停路线与继续直线平移扫过。
/// 规划器（零件按实例包围盒）与校验器（零件按格网）都只调这里，两边不会判得不一样。
/// 坐标为床坐标 mm，+Y 向后；盒的“前”为 −Y。
/// </summary>
internal static class ToolheadSweep
{
    /// <summary>喷嘴尖的半宽：原版 MAX_OUTER_NOZZLE_DIAMETER（U1TCO Core GCodeValidator，落差上限第一档同值）。</summary>
    public const double TipReachMm = 4;

    // 横杆整条 X：用一个足够大的有限值，免得 Liang–Barsky 里出现无穷。
    private const double Far = 1e6;

    /// <summary>喷嘴在 <paramref name="nozzle"/> 内任一点时，<paramref name="part"/> 俯视覆盖的床面范围。</summary>
    public static PauseBox Footprint(ToolheadBox head, HeadPart part, PauseBox nozzle) => part switch
    {
        HeadPart.Tip => nozzle.Grown(TipReachMm),
        HeadPart.Body => new PauseBox(nozzle.X0 - head.LeftMm, nozzle.Y0 - head.FrontMm, nozzle.X1 + head.RightMm, nozzle.Y1 + head.BackMm),
        HeadPart.Rod => new PauseBox(-Far, nozzle.Y0 - head.RodHalfBandMm, Far, nozzle.Y1 + head.RodHalfBandMm),
        _ => throw new ArgumentOutOfRangeException(nameof(part)),
    };

    /// <summary><paramref name="part"/> 碰到材料 <paramref name="material"/> 时喷嘴所在的范围（<see cref="Footprint"/> 的反向：左右、前后对调）。</summary>
    public static PauseBox Reach(ToolheadBox head, HeadPart part, PauseBox material) => part switch
    {
        HeadPart.Tip => material.Grown(TipReachMm),
        HeadPart.Body => new PauseBox(material.X0 - head.RightMm, material.Y0 - head.BackMm, material.X1 + head.LeftMm, material.Y1 + head.FrontMm),
        HeadPart.Rod => new PauseBox(-Far, material.Y0 - head.RodHalfBandMm, Far, material.Y1 + head.RodHalfBandMm),
        _ => throw new ArgumentOutOfRangeException(nameof(part)),
    };

    /// <summary><paramref name="part"/> 的底面相对喷嘴尖的高度。</summary>
    public static double Bottom(ToolheadBox head, HeadPart part) => part switch
    {
        HeadPart.Tip => 0,
        HeadPart.Body => head.BodyBottomMm,
        HeadPart.Rod => head.RodHeightMm,
        _ => throw new ArgumentOutOfRangeException(nameof(part)),
    };

    /// <summary>
    /// 喷嘴在 <paramref name="nozzle"/> 内、喷嘴尖高 <paramref name="z"/> 时，<paramref name="parts"/> 中净空最小的一项；
    /// <paramref name="highest"/>(范围, 容许高度) 给出范围内（与范围有任何重叠的）已打材料的最高高度，没有为 null；不高于容许高度的材料可以不报（只用于剪枝，报了也照算净空）。
    /// 容许高度 = z + 底面 − <paramref name="margin"/>。
    /// </summary>
    public static SweepHit? AtRest(ToolheadBox head, PauseBox nozzle, double z, double margin, HeadPart parts, Func<PauseBox, double, double?> highest)
    {
        ArgumentNullException.ThrowIfNull(head);
        ArgumentNullException.ThrowIfNull(highest);
        SweepHit? worst = null;
        foreach (HeadPart part in Each)
        {
            if ((parts & part) == 0)
            {
                continue;
            }

            double allowed = z + Bottom(head, part) - margin;
            if (highest(Footprint(head, part, nozzle), allowed) is double h)
            {
                var hit = new SweepHit(part, h, allowed);
                worst = worst is { } w && w.Clearance <= hit.Clearance ? w : hit;
            }
        }

        return worst;
    }

    /// <summary>
    /// 暂停路线（<see cref="U1PauseRoute"/>，厂家）横移各段：喷嘴在塔包络 <paramref name="tower"/> 内最低 <paramref name="zMin"/> 处暂停，
    /// 抬 Δz 后沿 Y 退到 250（塔体 Y &gt; 250 时）、沿 X 到废料口 <paramref name="discardX"/>、沿 Y 到 300.5，各段高度 zMin + Δz。返回净空最小的一项。
    /// 纯 Z 抬升的最低点即打塔时的位置，由落差上限与碰撞模拟管，不在这里。
    /// </summary>
    public static SweepHit? PauseCorridor(ToolheadBox head, PauseBox tower, double discardX, double zMin, double margin, HeadPart parts, Func<PauseBox, double, double?> highest)
    {
        double zc = zMin + U1PauseRoute.Lift(zMin);
        SweepHit? worst = null;
        foreach (PauseBox nozzle in U1PauseRoute.Corridor(tower, discardX, 0))
        {
            if (AtRest(head, nozzle, zc, margin, parts, highest) is { } hit)
            {
                worst = worst is { } w && w.Clearance <= hit.Clearance ? w : hit;
            }
        }

        return worst;
    }

    /// <summary>
    /// 继续直线（厂家）：喷嘴从 (废料口 <paramref name="discardX"/>, 250, z_B + Δz) 沿三轴直线回到暂停点 <paramref name="b"/>（高 <paramref name="zB"/>）。
    /// 对一块高 <paramref name="height"/> 的材料 <paramref name="material"/>，<paramref name="parts"/> 中每一部分取最先碰到它（离 B 最近、即最低）的点，
    /// 返回净空最小的一项；线碰不到它为 null。<paramref name="grow"/>：暂停点按网点取样时，网点到真点的最大距离（区域再外扩它，偏严）。
    /// </summary>
    public static SweepHit? ResumeLine(ToolheadBox head, (double X, double Y) b, double zB, double discardX, PauseBox material, double height, double grow, double margin, HeadPart parts)
    {
        ArgumentNullException.ThrowIfNull(head);
        double lift = U1PauseRoute.Lift(zB);
        SweepHit? worst = null;
        foreach (HeadPart part in Each)
        {
            if ((parts & part) == 0)
            {
                continue;
            }

            if (U1PauseRoute.EntryT(b, discardX, Reach(head, part, material), grow) is double t)
            {
                var hit = new SweepHit(part, height, zB + (lift * t) + Bottom(head, part) - margin);
                worst = worst is { } w && w.Clearance <= hit.Clearance ? w : hit;
            }
        }

        return worst;
    }

    /// <summary>
    /// 喷嘴从 <paramref name="nozzle"/> 向任意方向水平走多远之内，<paramref name="part"/> 的俯视范围还碰不到材料 <paramref name="material"/>（mm；已碰到为 ≤ 0）。
    /// 喷嘴走过的范围取以起点为心、半边长为该距离的方块（比圆大，偏严）：方块外扩该部分后与材料不相交，当且仅当某一轴上分开。用于离塔斜升。
    /// </summary>
    public static double FreeRun(ToolheadBox head, HeadPart part, (double X, double Y) nozzle, PauseBox material)
    {
        ArgumentNullException.ThrowIfNull(head);
        PauseBox r = Reach(head, part, material);
        double sx = Math.Max(r.X0 - nozzle.X, nozzle.X - r.X1), sy = Math.Max(r.Y0 - nozzle.Y, nozzle.Y - r.Y1);
        return Math.Max(sx, sy);
    }

    private static readonly HeadPart[] Each = [HeadPart.Tip, HeadPart.Body, HeadPart.Rod];
}
