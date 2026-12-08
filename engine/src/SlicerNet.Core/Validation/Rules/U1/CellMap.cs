using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Validation.Rules.U1;

/// <summary>
/// 格网的格 → 值表（V-A.9、X-OVERLAP、X-AIR 共用的存储）。键同 <see cref="GridMath.Key"/>。
/// 可打印区包围盒外扩 <see cref="Margin"/> 格以内的格放在稠密数组里，其余放在字典里；只是存储方式，与直接用字典的判定结果相同。
/// 稠密部分用代号清空：<see cref="Clear"/> 只把代号加 1。
/// </summary>
internal sealed class CellMap<T>
    where T : struct
{
    private const long Margin = 64;
    private const long MaxDenseCells = 1L << 22;

    private readonly long x0;
    private readonly long y0;
    private readonly long w;
    private readonly long h;
    private readonly T[] values;
    private readonly uint[] gens;
    private readonly List<int> touched = new();
    private readonly Dictionary<long, T> outside = new();
    private uint gen = 1;

    /// <param name="minX">可打印区包围盒（nm）。</param>
    /// <param name="cell">格边长（nm，正）。</param>
    internal CellMap(long minX, long minY, long maxX, long maxY, long cell)
    {
        long cx0 = GridMath.FloorDiv(minX, cell) - Margin;
        long cy0 = GridMath.FloorDiv(minY, cell) - Margin;
        long cx1 = GridMath.FloorDiv(maxX, cell) + Margin;
        long cy1 = GridMath.FloorDiv(maxY, cell) + Margin;
        long ww = cx1 - cx0 + 1, hh = cy1 - cy0 + 1;
        if (minX > maxX || minY > maxY || ww <= 0 || hh <= 0 || ww > MaxDenseCells / Math.Max(1, hh))
        {
            values = [];
            gens = [];
            return; // 区域异常或过大：全部放字典
        }

        x0 = cx0;
        y0 = cy0;
        w = ww;
        h = hh;
        values = new T[ww * hh];
        gens = new uint[ww * hh];
    }

    private int Index(long key)
    {
        if (values.Length == 0)
        {
            return -1;
        }

        long cx = (key >> 32) - x0;
        long cy = (long)(int)key - y0;
        return cx < 0 || cy < 0 || cx >= w || cy >= h ? -1 : (int)((cy * w) + cx);
    }

    internal bool TryGetValue(long key, out T value)
    {
        int i = Index(key);
        if (i < 0)
        {
            return outside.TryGetValue(key, out value);
        }

        if (gens[i] == gen)
        {
            value = values[i];
            return true;
        }

        value = default;
        return false;
    }

    internal ref T GetValueRefOrAddDefault(long key, out bool exists)
    {
        int i = Index(key);
        if (i < 0)
        {
            return ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(outside, key, out exists);
        }

        exists = gens[i] == gen;
        if (!exists)
        {
            gens[i] = gen;
            values[i] = default;
            touched.Add(i);
        }

        return ref values[i];
    }

    internal void Clear()
    {
        outside.Clear();
        touched.Clear();
        if (++gen == 0)
        {
            Array.Clear(gens);
            gen = 1;
        }
    }

    /// <summary>全部条目（次序不定；调用方只用于与次序无关的合并）。</summary>
    internal IEnumerable<KeyValuePair<long, T>> Entries()
    {
        foreach (int i in touched)
        {
            long cx = (i % w) + x0;
            long cy = (i / w) + y0;
            yield return new KeyValuePair<long, T>(GridMath.Key(cx, cy), values[i]);
        }

        foreach (KeyValuePair<long, T> kv in outside)
        {
            yield return kv;
        }
    }
}
