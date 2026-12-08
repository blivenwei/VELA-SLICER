using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Numerics;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.GCode;

/// <summary>
/// 写出坐标的量化：写出器把路径点经任务平移 <c>TaskTranslation.ToBed</c> 后按三位小数写出（<c>Rounding.HalfUp(v, 1000)</c>）。本类是这一取整的唯一定义：
/// 写出器的运动与比较都经 <see cref="FormatXy"/> / <see cref="Round"/>；P7c 求占位前调用 <see cref="Written"/>，判的就是写出后的几何；W-1 断言写出的段与这份量化几何精确相等（容差 0）。
/// </summary>
internal static class WriteGrid
{
    /// <summary>写出精度 1 µm（三位小数）。</summary>
    internal const long StepNm = 1_000;

    /// <summary>
    /// 挤出段写出的最小 XY 位移：量化后与上一个写出点相距不到 2 µm 的挤出段不写，E 顺延到下一条带 XY 的挤出行。
    /// 量化把 ≤ 3 µm 的段长改变到一半以下，按写出坐标求的体积流量会成倍偏大（校验器 X-FLOW.1 以写出坐标计）；2 µm 起量化误差使段长之比不超过约 1.7。
    /// </summary>
    internal const long MinExtrusionStepNm = 2_000;

    internal static bool UsesMinStep(Model.ExtrusionRole role) =>
        role is not (Model.ExtrusionRole.PrimeTower or Model.ExtrusionRole.OuterWall or Model.ExtrusionRole.InnerWall or Model.ExtrusionRole.Bridge or Model.ExtrusionRole.InternalBridge);

    internal static bool Keeps(Point2 last, Point2 next)
    {
        long dx = next.X - last.X, dy = next.Y - last.Y;
        return ((Int128)dx * dx) + ((Int128)dy * dy) >= (Int128)MinExtrusionStepNm * MinExtrusionStepNm;
    }

    /// <summary>一个坐标按写出精度取整（中点向 +∞，与 FormatNm 逐位相同）。</summary>
    internal static long Round(long nm) => checked((long)Rounding.HalfUp(nm, StepNm) * StepNm);

    internal static int FormatXy(long bedNm, Span<byte> destination) => NumberFormatter.FormatNm(Round(bedNm), 3, destination, NumberFormatOptions.TokenS);

    /// <summary>路径点 → 写出的热床坐标（nm，1 µm 的整数倍）。</summary>
    internal static Point2 ToBed(Point2 p, TaskTranslation t)
    {
        Point2 b = t.ToBed(p);
        return new Point2(Round(b.X), Round(b.Y));
    }

    /// <summary>Quantize(p) = ToInternal(把 ToBed(p) 按写出精度取整)：写出后的点在任务坐标中的位置。</summary>
    internal static Point2 Quantize(Point2 p, TaskTranslation t) => t.ToInternal(ToBed(p, t));

    /// <summary>
    /// 一条挤出路径写出后的折线（任务坐标）：各点量化后，按写出器的规则去掉与上一个写出点相距不到 <see cref="MinExtrusionStepNm"/> 的点（塔、墙与桥只去掉相同点，<see cref="UsesMinStep"/>；E 顺延）。
    /// 闭合段写出且至少 3 个不同点时仍为闭合，否则按写出的次序给开折线（例如 [a, b, a]）。写出的折线不足两点时返回 false：不写出任何 XY 挤出段，P7c 不计占位。
    /// </summary>
    internal static bool Written(ExtrusionPath p, TaskTranslation t, out Point2[] points, out bool closed)
    {
        ArgumentNullException.ThrowIfNull(p);
        ReadOnlySpan<Point2> src = p.Points;
        // 不适用 2 µm 规则的角色（塔、可能悬垂分段的墙与桥）仍只去掉写出后 XY 不变的段（<see cref="UsesMinStep"/>）。
        bool minStep = UsesMinStep(p.Role);
        var seq = new List<Point2>(src.Length + 1) { Quantize(src[0], t) };
        int n = src.Length + (p.Closed ? 1 : 0);
        for (int i = 1; i < n; i++)
        {
            Point2 q = Quantize(src[i % src.Length], t);
            if (minStep ? Keeps(seq[^1], q) : q != seq[^1])
            {
                seq.Add(q);
            }
        }

        closed = false;
        if (seq.Count < 2)
        {
            points = [];
            return false;
        }

        // 闭合：闭合段写出（末点回到首点）且至少三个不同点（[a, b, a, b, a] 只有两个不同点，按开折线）。
        if (p.Closed && seq[^1] == seq[0] && new HashSet<Point2>(seq).Count >= 3)
        {
            seq.RemoveAt(seq.Count - 1);
            closed = true;
        }

        points = [.. seq];
        return true;
    }
}
