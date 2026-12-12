using System;
using SlicerNet.Core.Validation.State;

namespace SlicerNet.Core.Validation.Rules.U1;

/// <summary>
/// V-A.9 (i) 空驶净空（同原版 V-A 行程碰撞〔原版 GCodeValidator.cpp 的占用格网与 check_collision〕）：
/// 独立于 (a)–(h) 的第二张顶高表，格网对齐、取样与判据都取原版的值，只收紧。
/// <list type="bullet">
/// <item>格边 <c>reach_cell_mm</c>（1 mm），原点 = 可打印区包围盒最小角 − <c>reach_origin_mm</c>（2 mm）；格心 = 原点 + (i + ½) 格边。</item>
/// <item>记录：XY 长度 &gt; 0 的正 E 运动（含圆弧、塔与裙边）沿 XY 每 ½ 格边取样（n = ⌈L ÷ 步长⌉，含两端），Z 沿直线插值，取样点所在格记最大 Z；
/// 圆弧按包围盒内全部格记最大 Z（偏严）。原版只记网格内的格，这里格网外也记（偏严）。</item>
/// <item>判定：ΔE ≤ 0 的运动（空驶、回抽、擦嘴、纯 Z）起止 XY、Z 都已知时，沿 XY 每 ½ 格边取样、Z 插值；格心距取样点
/// ≤ <c>reach_radius_mm</c> + 0.7072 × 格边（原版按格心计、外扩半条对角线）的任一格顶高 &gt; Z + <c>tolerances.contact_mm</c>（0.01）→ 拦截，每条运动报一次。
/// 圆弧取包围盒、Z 取起止较低者（偏严）。收尾区照查（原版不分收尾区）。</item>
/// </list>
/// 子层段放宽（V-A.9 (k)）另记每格"本层之前的顶高"：本层第一次写某格时记下写入前的值（<see cref="NewLayer"/> 起算），判定时据此区分本层与跨层材料。
/// 全部为整数 nm 运算；格心距用平方比较，无舍入。
/// </summary>
internal sealed class ClearanceGrid
{
    // 原版格心判定外扩半条对角线的系数（0.7072 × 格边，略大于 √2 ÷ 2）。
    private const long HalfDiagonalPer10k = 7072;

    private readonly CellMap<long> top;

    /// <summary>本层（自上次 <see cref="NewLayer"/>）写过的格在本层第一次写入前的顶高；之前没有记录为 <see cref="long.MinValue"/>。</summary>
    private readonly CellMap<long> before;
    private readonly long ox;
    private readonly long oy;
    private readonly long res;
    private readonly long step;
    private readonly long reach;
    private readonly long radius;
    private readonly long tol;
    private long max = long.MinValue;

    internal ClearanceGrid(Polygon area, long cell, long originMargin, long radius, long contact)
    {
        res = cell;
        step = Math.Max(1, cell / 2);
        ox = area.MinX - originMargin;
        oy = area.MinY - originMargin;
        this.radius = radius;
        reach = radius + (cell * HalfDiagonalPer10k / 10_000);
        tol = contact;
        top = new CellMap<long>(0, 0, area.MaxX - ox, area.MaxY - oy, cell);
        before = new CellMap<long>(0, 0, area.MaxX - ox, area.MaxY - oy, cell);
    }

    /// <summary>记"本层之前的顶高"（只供 V-A.9 (k)，开混色子层时）。</summary>
    internal bool TrackLayers { get; set; }

    /// <summary>换层：此后写入的格重新记"本层之前的顶高"。</summary>
    internal void NewLayer() => before.Clear();

    private long Ix(long x) => GridMath.FloorDiv(x - ox, res);

    private long Iy(long y) => GridMath.FloorDiv(y - oy, res);

    // 格心坐标（nm，相对原点 × 2，避免 ½ 格边的奇数除法）：2·(i + ½)·res = (2i + 1)·res。
    private long Cx2(long ix) => ((2 * ix) + 1) * res;

    private long Cy2(long iy) => ((2 * iy) + 1) * res;

    private void Raise(long ix, long iy, long z)
    {
        long key = GridMath.Key(ix, iy);
        ref long t = ref top.GetValueRefOrAddDefault(key, out bool exists);
        if (TrackLayers)
        {
            ref long b = ref before.GetValueRefOrAddDefault(key, out bool seen);
            if (!seen)
            {
                b = exists ? t : long.MinValue;
            }
        }

        if (!exists || z > t)
        {
            t = z;
        }

        max = Math.Max(max, z);
    }

    internal void RecordLine(long sx, long sy, long sz, long ex, long ey, long ez)
    {
        long n = GridMath.Samples(ex - sx, ey - sy, step);
        for (long k = 0; k <= n; k++)
        {
            Raise(Ix(GridMath.Lerp(sx, ex - sx, k, n)), Iy(GridMath.Lerp(sy, ey - sy, k, n)), GridMath.Lerp(sz, ez - sz, k, n));
        }
    }

    internal void RecordBox(long x0, long y0, long x1, long y1, long z)
    {
        for (long ix = Ix(x0); ix <= Ix(x1); ix++)
        {
            for (long iy = Iy(y0); iy <= Iy(y1); iy++)
            {
                Raise(ix, iy, z);
            }
        }
    }

    /// <summary>
    /// 直线运动：返回第一个命中的取样点（XY、Z）与该格顶高；不命中返回 false。<paramref name="relax"/> &gt; 0 时，顶高 ≤ Z + relax 的格不算命中
    /// （只供斜坡起点候选的复查用，见 <see cref="CollisionRule"/> (i)）。<paramref name="subTop"/> 非 null 时，本层之前顶高 ≤ Z + 容差、且顶高 ≤ subTop + 容差的格不算命中
    /// （只供子层段复查用，见 <see cref="CollisionRule"/> (k)）。
    /// </summary>
    internal bool LineHits(long sx, long sy, long sz, long ex, long ey, long ez, out long hx, out long hy, out long hz, out long hitTop, long relax = 0, long? subTop = null)
    {
        hx = hy = hz = hitTop = 0;
        if (max <= Math.Min(sz, ez) + tol)
        {
            return false;
        }

        long n = GridMath.Samples(ex - sx, ey - sy, step);
        for (long k = 0; k <= n; k++)
        {
            long x = GridMath.Lerp(sx, ex - sx, k, n);
            long y = GridMath.Lerp(sy, ey - sy, k, n);
            long z = GridMath.Lerp(sz, ez - sz, k, n);
            if (BoxHits(x, y, x, y, z, out hitTop, relax, subTop))
            {
                (hx, hy, hz) = (x, y, z);
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// X-AIR.2 用：格心距点 (x, y) ≤ 外扩半径的格中的最大顶高（原版 highest_above(p, r, 0)，没有记录为 0）。
    /// </summary>
    /// <summary><see cref="Highest"/> 的取支撑半径（半径 + 半格对角线）。</summary>
    internal long Reach => reach;

    internal long Highest(long x, long y) => HighestAround(2 * (x - ox), 2 * (y - oy), reach);

    /// <summary>
    /// X-AIR.2 圆弧用（包围盒写法须更严）：格 (x, y) 所在格的任一点都能取到的支撑——格心距该格格心 ≤ 半径（不外扩）的格中的最大顶高。
    /// 格内任一点距格心 ≤ 0.7071 × 格边，故此值 ≤ 该格内任一点的 <see cref="Highest"/>。
    /// </summary>
    internal long HighestForCellOf(long x, long y) => HighestAround(Cx2(Ix(x)), Cy2(Iy(y)), radius);

    private long HighestAround(long px2, long py2, long r)
    {
        long best = 0;
        UInt128 r2 = (UInt128)(ulong)(2 * r) * (ulong)(2 * r);
        long ix0 = GridMath.FloorDiv((px2 / 2) - r, res), ix1 = GridMath.FloorDiv((px2 / 2) + r, res) + 1;
        long iy0 = GridMath.FloorDiv((py2 / 2) - r, res), iy1 = GridMath.FloorDiv((py2 / 2) + r, res) + 1;
        for (long ix = ix0; ix <= ix1; ix++)
        {
            long dx = Math.Abs(Cx2(ix) - px2);
            for (long iy = iy0; iy <= iy1; iy++)
            {
                if (!top.TryGetValue(GridMath.Key(ix, iy), out long t) || t <= best)
                {
                    continue;
                }

                long dy = Math.Abs(Cy2(iy) - py2);
                if (((UInt128)(ulong)dx * (ulong)dx) + ((UInt128)(ulong)dy * (ulong)dy) <= r2)
                {
                    best = t;
                }
            }
        }

        return best;
    }

    /// <summary>
    /// 格心到矩形 [x0, x1] × [y0, y1] 的距离 ≤ 外扩半径、且顶高 &gt; z + 容差的格（点即退化矩形）。
    /// </summary>
    internal bool BoxHits(long x0, long y0, long x1, long y1, long z, out long hitTop, long relax = 0, long? subTop = null)
    {
        hitTop = 0;
        if (max <= z + tol)
        {
            return false;
        }

        // 以 2 倍坐标比较格心距：d2 = 2·距离，门槛 (2·reach)²。|坐标| ≤ 2³¹ nm 时平方和 < 2⁶⁴，用 UInt128 防溢出。
        long rx0 = 2 * (x0 - ox), ry0 = 2 * (y0 - oy), rx1 = 2 * (x1 - ox), ry1 = 2 * (y1 - oy);
        UInt128 r2 = (UInt128)(ulong)(2 * reach) * (ulong)(2 * reach);
        for (long ix = Ix(x0 - reach); ix <= Ix(x1 + reach); ix++)
        {
            long cx = Cx2(ix);
            long dx = Math.Max(0, Math.Max(rx0 - cx, cx - rx1));
            for (long iy = Iy(y0 - reach); iy <= Iy(y1 + reach); iy++)
            {
                long key = GridMath.Key(ix, iy);
                if (!top.TryGetValue(key, out long t) || t <= z + Math.Max(tol, relax)
                    || (subTop is long st && t <= st + tol && (before.TryGetValue(key, out long b) ? b : t) <= z + tol))
                {
                    continue;
                }

                long cy = Cy2(iy);
                long dy = Math.Max(0, Math.Max(ry0 - cy, cy - ry1));
                if (((UInt128)(ulong)dx * (ulong)dx) + ((UInt128)(ulong)dy * (ulong)dy) <= r2)
                {
                    hitTop = t;
                    return true;
                }
            }
        }

        return false;
    }
}
