using System;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.GCode;

/// <summary>
/// 每个逻辑耗材的 E 累计：内核累计 C（整数 nm）按每条挤出 / 回抽 / 恢复计入；已写出累计 W 为全部已写出增量之和。
/// 写一条 E 分辨率为 u 的行（普通 G1 10⁻⁵ mm → u = 10 nm；塔 G1 10⁻⁴ mm → u = 100 nm）：增量单位数 n = HalfUp(C − W, u)，写出 n·u，W ← W + n·u。
/// 不变式：Σ 写出增量 = W 精确；写完分辨率 u 的行后 |C − W| ≤ u/2；W 恒为 10 nm 的整数倍，因此写完任一条 10⁻⁵ 行后 W = R₅(C)。模板自己的 E 不进入本累计。
/// </summary>
internal sealed class ExtrusionAccumulator
{
    /// <summary>普通 G1 的 E 分辨率：10⁻⁵ mm = 10 nm（s5）。</summary>
    public const long PlainUnitNm = 10;

    /// <summary>塔 G1 的 E 分辨率：10⁻⁴ mm = 100 nm（f4）。</summary>
    public const long TowerUnitNm = 100;

    private readonly long[] _cumulativeNm;
    private readonly long[] _writtenNm;

    public ExtrusionAccumulator(int filamentCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(filamentCount);
        _cumulativeNm = new long[filamentCount];
        _writtenNm = new long[filamentCount];
    }

    public int FilamentCount => _cumulativeNm.Length;

    public long CumulativeNm(int filament) => _cumulativeNm[filament];

    /// <summary>已写出累计 W（nm）。</summary>
    public long WrittenNm(int filament) => _writtenNm[filament];

    /// <summary>把 <paramref name="deltaNm"/> 计入 C（不写出）。</summary>
    public void Add(int filament, long deltaNm)
    {
        _cumulativeNm[filament] = checked(_cumulativeNm[filament] + deltaNm);
    }

    /// <summary>
    /// 为一条分辨率为 <paramref name="unitNm"/> 的行取出应写出的增量单位数（10⁻⁵ 或 10⁻⁴ mm 的整数），并推进 W。
    /// 返回 0 时不写 E，量顺延。
    /// </summary>
    public long Take(int filament, long unitNm)
    {
        if (unitNm != PlainUnitNm && unitNm != TowerUnitNm)
        {
            throw new ArgumentOutOfRangeException(nameof(unitNm), "E resolution must be 10 nm or 100 nm");
        }

        long units = (long)Rounding.HalfUp(_cumulativeNm[filament] - _writtenNm[filament], unitNm);
        _writtenNm[filament] = checked(_writtenNm[filament] + (units * unitNm));
        return units;
    }

    /// <summary>
    /// 逐行独立取整（原版塔写出器每行按本行 E 取整、不结转，Lix WipeTower2.cpp set_format_E；换刀回抽 / 恢复同样写本行的量）：
    /// 本行写 sign·HalfUp(|<paramref name="deltaNm"/>|, u) 个单位（按绝对值取整，回抽与恢复同量时写出量对称），
    /// C 与 W 同步推进这一写出量。本行的取整差不进入此后各行；此前的累计余量 C − W 不变。
    /// </summary>
    public long AdvanceIndependent(int filament, long deltaNm, long unitNm)
    {
        if (unitNm != PlainUnitNm && unitNm != TowerUnitNm)
        {
            throw new ArgumentOutOfRangeException(nameof(unitNm), "E resolution must be 10 nm or 100 nm");
        }

        long units = deltaNm < 0 ? -(long)Rounding.HalfUp(-deltaNm, unitNm) : (long)Rounding.HalfUp(deltaNm, unitNm);
        _cumulativeNm[filament] = checked(_cumulativeNm[filament] + (units * unitNm));
        _writtenNm[filament] = checked(_writtenNm[filament] + (units * unitNm));
        return units;
    }

    /// <summary>
    /// 本行已在 double 中取整好的 <paramref name="units"/> 个单位（物体路径的 E 照原版直出）：C 与 W 同步推进这一写出量，
    /// 此前的累计余量 C − W 不变。
    /// </summary>
    public long AdvanceUnits(int filament, long units, long unitNm)
    {
        if (unitNm != PlainUnitNm && unitNm != TowerUnitNm)
        {
            throw new ArgumentOutOfRangeException(nameof(unitNm), "E resolution must be 10 nm or 100 nm");
        }

        long nm = checked(units * unitNm);
        _cumulativeNm[filament] = checked(_cumulativeNm[filament] + nm);
        _writtenNm[filament] = checked(_writtenNm[filament] + nm);
        return units;
    }

    public long Advance(int filament, long deltaNm, long unitNm)
    {
        Add(filament, deltaNm);
        return Take(filament, unitNm);
    }
}
