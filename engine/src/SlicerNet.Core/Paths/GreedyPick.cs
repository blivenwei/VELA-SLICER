using System;
using System.Diagnostics;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Spatial;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Paths;

/// <summary>
/// 贪心最近邻基线的一步（代价只含 D）。候选为（入口点，单元，K1，K2）；<see cref="Pick"/> 在全部活单元的全部候选中取（D(cur, 入口)，K1，K2）字典序最小者。
/// 调用方保证（K1，K2）唯一，结果与候选的加入次序无关。D 与 <c>PathOrderer</c> 同一函数，逐位相同。
/// </summary>
/// <remarks>
/// 只开一次方：x = d²，D(x) ≤ m ⇔ x ≤ m² + m。第一遍求活候选的最小 x*，m = D(x*)，第二遍在 x ≤ m² + m 的候选中取（K1，K2）最小者。全部为整数运算。
/// 实例只在一次排序调用内使用，不跨线程共享。
/// </remarks>
internal sealed class GreedyPick
{
    private Point2[] _entry = new Point2[16];
    private int[] _unit = new int[16];
    private int[] _k1 = new int[16];
    private int[] _k2 = new int[16];
    private UInt128[] _x = new UInt128[16];
    private bool[] _dead = new bool[16];
    private int _count;

    /// <summary>当前（未压缩掉的）候选数。</summary>
    public int Count => _count;

    /// <summary>清空候选；<paramref name="unitCount"/> 个单元全部置为活。</summary>
    public void Reset(int unitCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(unitCount);
        _count = 0;
        if (_dead.Length < unitCount)
        {
            _dead = new bool[Math.Max(unitCount, _dead.Length * 2)];
        }

        Array.Clear(_dead, 0, unitCount);
    }

    public void Add(Point2 entry, int unit, int k1, int k2)
    {
        Debug.Assert((uint)unit < (uint)_dead.Length, "unit out of range");
        if (_count == _entry.Length)
        {
            int n = _count * 2;
            Array.Resize(ref _entry, n);
            Array.Resize(ref _unit, n);
            Array.Resize(ref _k1, n);
            Array.Resize(ref _k2, n);
            Array.Resize(ref _x, n);
        }

        _entry[_count] = entry;
        _unit[_count] = unit;
        _k1[_count] = k1;
        _k2[_count] = k2;
        _count++;
    }

    /// <summary>单元被访问后，其全部候选一起失活。</summary>
    public void Kill(int unit) => _dead[unit] = true;

    /// <summary>
    /// 从 <paramref name="cur"/> 出发选一个候选，返回其单元、K2 与入口。没有活候选时返回 false。
    /// 第一遍顺带把已失活单元的候选压缩掉（候选的存放次序不影响结果）。
    /// </summary>
    public bool Pick(Point2 cur, out int unit, out int k2, out Point2 entry)
    {
        int w = 0;
        UInt128 best = UInt128.MaxValue;
        for (int c = 0; c < _count; c++)
        {
            if (_dead[_unit[c]])
            {
                continue;
            }

            UInt128 x = SpatialMath.DistanceSquared(cur.X, cur.Y, _entry[c].X, _entry[c].Y);
            if (w != c)
            {
                _entry[w] = _entry[c];
                _unit[w] = _unit[c];
                _k1[w] = _k1[c];
                _k2[w] = _k2[c];
            }

            _x[w] = x;
            if (x < best)
            {
                best = x;
            }

            w++;
        }

        _count = w;
        if (w == 0)
        {
            unit = -1;
            k2 = -1;
            entry = default;
            return false;
        }

        ulong m = IntegerSqrt.RoundSqrt(best);
        UInt128 theta = ((UInt128)m * m) + m;
        int pick = -1;
        for (int c = 0; c < w; c++)
        {
            if (_x[c] > theta)
            {
                continue;
            }

            if (pick < 0 || _k1[c] < _k1[pick] || (_k1[c] == _k1[pick] && _k2[c] < _k2[pick]))
            {
                pick = c;
            }
        }

        unit = _unit[pick];
        k2 = _k2[pick];
        entry = _entry[pick];
        return true;
    }
}
