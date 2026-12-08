using System;

namespace SlicerNet.Core.ToolChange;

/// <summary>
/// 料架起挤的长度与计入。照原版每次一行（<see cref="Single"/>），不加长；分道塔的料架起挤同样一行。
/// 每行带 FORCE，读取方挤出后回抽 R = 0.5 mm，计入量 = Σ (min(L_i, 10 mm) − R)（<see cref="CreditNm"/>）。
/// </summary>
internal static class DockPrime
{
    /// <summary>起挤宏末尾的回抽 R，nm。</summary>
    internal const long EndRetractNm = 500_000;

    /// <summary>软料时读取方固定起挤 10 mm（忽略 LENGTH），所以每行的净前进量下界为 min(L_i, 10 mm) − R；分道塔料架起挤的分行上限，nm。</summary>
    internal const long MaxLineNm = 10_000_000;

    /// <summary>每行 LENGTH 的下限 0.5 mm，nm。</summary>
    internal const long MinLineNm = 500_000;

    /// <summary>总长上限 200 mm（固件 <c>max_extrude_only_distance</c>，超出判 <c>TC_DOCK_PRIME_TOO_LONG</c>），nm。</summary>
    internal const long MaxTotalNm = 200_000_000;

    /// <summary>写出精度 10 µm，nm。</summary>
    private const long UnitNm = 10_000;

    /// <summary>计入量 Σ (min(L_i, 10 mm) − R)，不依赖软硬判定（每行 L_i ≤ 10 mm 时即 L − k·R）。</summary>
    internal static long CreditNm(long totalNm, int lines)
    {
        long sum = 0;
        foreach (long l in Split(totalNm, lines))
        {
            sum = checked(sum + Math.Min(l, MaxLineNm) - EndRetractNm);
        }

        return sum;
    }

    /// <summary>单行长度（照原版〔Core 84406f5be6：U1TCO/Prime.cpp <c>LENGTH=%.2f</c>〕）：取到 0.01 mm（四舍五入），不小于 0.5 mm，nm。</summary>
    internal static long Single(double lengthMm) => Math.Max(MinLineNm, checked((long)Math.Floor((lengthMm * 100) + 0.5)) * UnitNm);

    /// <summary>
    /// 各行长度（降序）：总长按 10 µm 单位均分，余数逐行加 1 个单位。最长行 = ⌈L / k⌉₁₀µm，最短行 = ⌊L / k⌋₁₀µm ≥ 0.5 mm。
    /// </summary>
    internal static long[] Split(long totalNm, int lines)
    {
        if (lines < 1 || totalNm % UnitNm != 0)
        {
            throw new InvalidOperationException("dock prime split needs at least one line and a 10 µm total");
        }

        long units = totalNm / UnitNm;
        long q = units / lines;
        long r = units % lines;
        var result = new long[lines];
        for (int i = 0; i < lines; i++)
        {
            result[i] = (q + (i < r ? 1 : 0)) * UnitNm;
            if (result[i] < MinLineNm)
            {
                throw new InvalidOperationException("dock prime line length below 0.5 mm");
            }
        }

        return result;
    }
}
