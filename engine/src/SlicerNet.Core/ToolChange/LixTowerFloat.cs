using System;
using System.Numerics;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.ToolChange;

/// <summary>
/// 塔点输出的 float 运算串（照原版对外行为〔Lix：WipeTower2.cpp WipeTowerWriter2::rotate、set_format_X/Y；GCode.cpp post_process_wipe_tower_moves〕）。
/// 原版塔点在塔局部坐标中以 float 求得，经 rotate()（减 W/2、加 y_shift − D/2，角度 = float(累计内转角) × float(π/180) 转 double，乘后转 float，再加 W/2 或 D/2；
/// 角度为 0 时同样往返）按 %.3f 写成文本；后处理读回 float、加塔位（float）、再按 %.3f 写。
/// 本类把一个精确的盘面点按同一串运算换成原版会写出的 0.001 mm 格点。只用于塔旋转角为 0 的情形。
/// </summary>
internal sealed class LixTowerFloat
{
    private readonly float _tx;
    private readonly float _ty;
    private readonly long _txNm;
    private readonly long _tyNm;
    private readonly double _wMm;
    private readonly double _dMm;

    /// <param name="originBedNm">塔局部原点（墙中心线矩形 R 的左下角）的盘面坐标。</param>
    /// <param name="anchorBedNm">塔位（`wipe_tower_x/y`，夹取后）的盘面坐标；原点 − 塔位 即原版的 rib 偏移。</param>
    /// <param name="widthNm">原版 m_wipe_tower_width（R 的宽）。</param>
    /// <param name="depthNm">原版 m_wipe_tower_depth（R 的深）。</param>
    public LixTowerFloat(Point2 originBedNm, Point2 anchorBedNm, long widthNm, long depthNm)
    {
        _txNm = originBedNm.X;
        _tyNm = originBedNm.Y;
        // 原版 translation = m_wipe_tower_pos + m_rib_offset，两者都是 float，float 相加。
        _tx = (float)Mm(anchorBedNm.X) + (float)Mm(originBedNm.X - anchorBedNm.X);
        _ty = (float)Mm(anchorBedNm.Y) + (float)Mm(originBedNm.Y - anchorBedNm.Y);
        _wMm = Mm(widthNm);
        _dMm = Mm(depthNm);
    }

    /// <summary>
    /// 盘面点 <paramref name="bedNm"/>（精确）在输出层 <paramref name="outputLayer"/>（从 0 起；原版内转角 = 180°·(层号 + 1)）上按原版会写出的格点
    /// （0.001 mm 的整数倍，nm）。<paramref name="yShiftNm"/> 为本层的 y_shift（本层墙框相对全塔的 Y 缩进）。
    /// </summary>
    public Point2 Snap(Point2 bedNm, int outputLayer, long yShiftNm)
    {
        double rx = Mm(bedNm.X - _txNm);
        double ry = Mm(bedNm.Y - _tyNm);
        double ys = Mm(yShiftNm);
        long turns = outputLayer + 1L;
        bool rotated = (turns & 1) == 1;
        // 写出器坐标（未转）：转 180° 的层 w = (W − r_x, D − y_shift − r_y)，否则 w = (r_x, r_y − y_shift)。
        float wx = (float)(rotated ? _wMm - rx : rx);
        float wy = (float)(rotated ? _dMm - ys - ry : ry - ys);
        float w2 = (float)_wMm / 2f;
        float d2 = (float)_dMm / 2f;
        float px = wx - w2;
        float py = wy + ((float)ys - d2);
        double angle = (float)(180f * turns) * (float)(Math.PI / 180.0);
        double c = Math.Cos(angle);
        double s = Math.Sin(angle);
        float ox = (float)((px * c) - (py * s)) + w2;
        float oy = (float)((px * s) + (py * c)) + d2;
        // 第一次 %.3f（塔局部）→ 读回 float → 加塔位（float）→ 第二次 %.3f。
        float lx = (float)(Round3(ox) / 1000.0);
        float ly = (float)(Round3(oy) / 1000.0);
        var snapped = new Point2(Round3(lx + _tx) * 1000, Round3(ly + _ty) * 1000);

        // 安全上限：原版累计内转角的 float 误差随层数增大，高层时可把点推出数 µm。每轴偏离精确点超过一个输出格（1 µm）时不吸附，
        // 退回普通四舍五入；高层的这部分原版漂移登记为已知差异。
        if (Math.Abs(snapped.X - bedNm.X) > MaxShiftNm || Math.Abs(snapped.Y - bedNm.Y) > MaxShiftNm)
        {
            return new Point2(HalfUpGrid(bedNm.X), HalfUpGrid(bedNm.Y));
        }

        return snapped;
    }

    /// <summary>吸附允许的每轴最大偏移（一个输出格，1 µm）。</summary>
    internal const long MaxShiftNm = 1000;

    private static long HalfUpGrid(long nm) => SlicerNet.Core.GCode.WriteGrid.Round(nm);   // 与写出器同一取整

    private static double Mm(long nm) => nm / 1_000_000.0;

    /// <summary>float 值（按其精确二进制值）四舍五入到 0.001 的整数个数，恰好居中时取偶（同 C++ fixed 格式）。</summary>
    internal static long Round3(float v)
    {
        double d = v;
        if (d == 0)
        {
            return 0;
        }

        // 精确展开：d = m·2^e（m 为整数）；d·1000 = m·1000·2^e。
        long bits = BitConverter.DoubleToInt64Bits(d);
        bool neg = bits < 0;
        int exp = (int)((bits >> 52) & 0x7FF);
        long mant = bits & 0xFFFFFFFFFFFFFL;
        if (exp == 0)
        {
            exp = 1;
        }
        else
        {
            mant |= 1L << 52;
        }

        int e = exp - 1075;
        BigInteger num = new BigInteger(mant) * 1000;
        long q;
        if (e >= 0)
        {
            q = (long)(num << e);
        }
        else
        {
            BigInteger den = BigInteger.One << -e;
            BigInteger qi = BigInteger.DivRem(num, den, out BigInteger rem);
            BigInteger twice = rem * 2;
            int cmp = twice.CompareTo(den);
            if (cmp > 0 || (cmp == 0 && !qi.IsEven))
            {
                qi += 1;
            }

            q = (long)qi;
        }

        return neg ? -q : q;
    }
}
