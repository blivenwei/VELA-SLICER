using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Machine;

/// <summary>轴对齐矩形（mm，床坐标）。</summary>
internal readonly record struct PauseBox(double X0, double Y0, double X1, double Y1)
{
    public bool Overlaps(PauseBox b) => X0 <= b.X1 && b.X0 <= X1 && Y0 <= b.Y1 && b.Y0 <= Y1;

    public PauseBox Grown(double d) => new(X0 - d, Y0 - d, X1 + d, Y1 + d);
}

/// <summary>
/// U1 暂停与继续路线〔厂家：U1 固件 <c>klippy/kinematics/extruder.py</c> cmd_MOVE_TO_XY_IDLE_POSITION 与 <c>lava/fluidd.cfg</c>
/// INNER_PAUSE、INNER_RESUME；固件 1.6.0 至 2.1.0 路线不变〕
/// 暂停：先纯 Z 抬 min(5, max(0, 270.5 − z))；Y &gt; 250 时先沿 Y 退到 250；再沿 X 到废料口 X；再沿 Y 到 300.5。
/// 继续：在废料口清嘴后沿 Y 回到 250，再从 (废料口 X, 250, z + Δz) 沿一条三轴直线回到暂停点。
/// 本库还没有机型档案，分道塔只在 U1 上生效，这些值写在这里。
/// </summary>
internal static class U1PauseRoute
{
    public const double LiftMm = 5;
    public const double LiftClampZ = 270.5;
    public const double YStandby = 250;
    public const double YDiscard = 300.5;

    /// <summary><c>pause_margin_mm</c>：走廊与继续路线的余量。</summary>
    public const double MarginMm = 1.0;

    /// <summary><c>block_radius_mm</c>：热块与风道半宽（实测前取 15）。</summary>
    public const double BlockRadiusMm = 15;

    /// <summary><c>lane_clear_mm</c>：领先状态下热块带内的最低高度为塔顶加此值。</summary>
    public const double LaneClearMm = 0.4;

    // 废料口 X：停靠 X ± (10 − 1.5)，头 0 再减 2，加废料口偏移（头 0 +3.5，其余 −1.5）。
    private static readonly double[] DiscardX = [45.0, 92.7, 160.2, 227.7];

    /// <summary>暂停时在高度 <paramref name="z"/> 的纯 Z 抬升量。</summary>
    public static double Lift(double z) => Math.Min(LiftMm, Math.Max(0, LiftClampZ - z));

    /// <summary>物理头 <paramref name="head"/> 的废料口 X；头号不在 0～3 为 false。</summary>
    public static bool TryDiscardX(int head, out double x)
    {
        bool ok = (uint)head < (uint)DiscardX.Length;
        x = ok ? DiscardX[head] : 0;
        return ok;
    }

    /// <summary>暂停横移扫过的走廊（塔包络 <paramref name="tower"/>，头壳半径 <paramref name="radius"/> 外扩）。</summary>
    public static IEnumerable<PauseBox> Corridor(PauseBox tower, double discardX, double radius)
    {
        double r = radius;
        if (tower.Y1 > YStandby)
        {
            yield return new PauseBox(tower.X0 - r, YStandby - r, tower.X1 + r, tower.Y1 + r);
        }

        double y0 = Math.Min(tower.Y0, YStandby), y1 = Math.Min(tower.Y1, YStandby);
        yield return new PauseBox(Math.Min(tower.X0, discardX) - r, y0 - r, Math.Max(tower.X1, discardX) + r, y1 + r);
        yield return new PauseBox(discardX - r, y0 - r, discardX + r, YDiscard + r);
    }

    /// <summary>
    /// 继续直线上离暂停点 <paramref name="b"/> 最近、落进矩形 <paramref name="box"/> 外扩 <paramref name="grow"/> 之内的点的 t
    /// （t = 到 B 的距离 ÷ |AB|，A 为继续起点 (废料口 X, 250)）；直线不进入时为 null。外扩取方角，比按距离判的圆角区域大，偏严。
    /// </summary>
    public static double? EntryT((double X, double Y) b, double discardX, PauseBox box, double grow)
    {
        PauseBox g = box.Grown(grow);
        double dx = discardX - b.X, dy = YStandby - b.Y;
        double t0 = 0, t1 = 1;
        if (!Clip(-dx, b.X - g.X0, ref t0, ref t1) || !Clip(dx, g.X1 - b.X, ref t0, ref t1)
            || !Clip(-dy, b.Y - g.Y0, ref t0, ref t1) || !Clip(dy, g.Y1 - b.Y, ref t0, ref t1))
        {
            return null;
        }

        return t0;
    }

    // Liang–Barsky：p·t ≤ q。
    private static bool Clip(double p, double q, ref double t0, ref double t1)
    {
        if (Math.Abs(p) < 1e-12)
        {
            return q >= 0;
        }

        double r = q / p;
        if (p < 0)
        {
            if (r > t1)
            {
                return false;
            }

            t0 = Math.Max(t0, r);
        }
        else
        {
            if (r < t0)
            {
                return false;
            }

            t1 = Math.Min(t1, r);
        }

        return true;
    }
}
