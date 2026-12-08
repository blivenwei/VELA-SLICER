using System;
using System.Collections.Generic;

namespace SlicerNet.Core.ToolChange;

/// <summary>
/// 按 MSVC <c>std::unordered_map&lt;int, TValue&gt;</c>（x64）的迭代次序保存键值（官方 Snapmaker Orca 2.4.1 的 Windows 构建按哈希表迭代次序建块）。
/// 照 MSVC STL <c>_Hash</c> 自写：<c>std::hash&lt;int&gt;</c> 为 4 字节的 FNV-1a（64 位）；桶数为 2 的幂、初始 8；元素在一条链表里，每桶记链表中的
/// [lo, hi] 区段；新键落到空桶时接在全表链尾，落到非空桶时插在该桶 lo 之前（<c>_Find_last</c> 自 hi 向 lo 找不到相同键时返回 lo）。
/// 插入前 (size + 1) ÷ 桶数 &gt; 1 时扩容：桶数 &lt; 512 时 ×8，否则 ×2；扩容后按原链顺序逐个归桶，同桶的后到者接到该桶 hi 之后（<c>_Forced_rehash</c>）。
/// 只支持插入与按键读写（原版建块不删键）。
/// </summary>
internal sealed class MsvcIntMap<TValue>
{
    private readonly List<int> _keys = [];
    private readonly List<TValue> _values = [];
    private readonly Dictionary<int, int> _index = [];
    private readonly List<int> _order = [];   // 链表次序（节点号）
    private int _bucketCount = 8;
    private int[] _lo = Filled(8);
    private int[] _hi = Filled(8);

    public int Count => _keys.Count;

    /// <summary>原版 <c>operator[] =</c>：已有键改值，否则插入。</summary>
    public void Set(int key, TValue value)
    {
        if (_index.TryGetValue(key, out int i))
        {
            _values[i] = value;
            return;
        }

        if ((double)(_keys.Count + 1) / _bucketCount > 1.0)
        {
            Rehash(_bucketCount < 512 ? _bucketCount * 8 : _bucketCount * 2);
        }

        int node = _keys.Count;
        _keys.Add(key);
        _values.Add(value);
        _index[key] = node;
        int b = Bucket(key, _bucketCount);
        if (_lo[b] < 0)
        {
            _order.Add(node);
            _lo[b] = node;
            _hi[b] = node;
        }
        else
        {
            _order.Insert(_order.IndexOf(_lo[b]), node);
            _lo[b] = node;
        }
    }

    /// <summary>按 MSVC 迭代次序列出。</summary>
    public IEnumerable<KeyValuePair<int, TValue>> Items()
    {
        foreach (int n in _order)
        {
            yield return new KeyValuePair<int, TValue>(_keys[n], _values[n]);
        }
    }

    private void Rehash(int buckets)
    {
        _bucketCount = buckets;
        _lo = Filled(buckets);
        _hi = Filled(buckets);
        var old = new List<int>(_order);
        _order.Clear();
        foreach (int n in old)
        {
            int b = Bucket(_keys[n], buckets);
            if (_lo[b] < 0)
            {
                _order.Add(n);
                _lo[b] = n;
            }
            else
            {
                _order.Insert(_order.IndexOf(_hi[b]) + 1, n);
            }

            _hi[b] = n;
        }
    }

    private static int[] Filled(int n)
    {
        var a = new int[n];
        Array.Fill(a, -1);
        return a;
    }

    /// <summary>MSVC <c>std::hash&lt;int&gt;</c>：<c>_Fnv1a_append_bytes</c> 对 4 个字节（小端）求 64 位 FNV-1a；桶号取低位（桶数为 2 的幂）。</summary>
    internal static int Bucket(int key, int buckets)
    {
        ulong h = 14695981039346656037UL;
        uint k = unchecked((uint)key);
        for (int i = 0; i < 4; i++)
        {
            h ^= (k >> (8 * i)) & 0xFF;
            h = unchecked(h * 1099511628211UL);
        }

        return (int)(h & (ulong)(buckets - 1));
    }
}
