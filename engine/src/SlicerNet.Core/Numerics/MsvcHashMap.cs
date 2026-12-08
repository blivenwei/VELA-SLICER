using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Numerics;

/// <summary>
/// 按 MSVC STL <c>std::unordered_map&lt;K, V, Hash&gt;</c>（x64）的迭代次序保存键值。散列值由调用方给（MSVC 不再加工），
/// 照 `xhash` 14.42：元素在一条双向链表里，每桶记链表中的 [lo, hi]；桶号 = 散列 &amp; (桶数 − 1)，桶数为 2 的幂、初始 8，最大装载因子 1。
/// 插入：落到空桶接在链尾；落到非空桶插在该桶 lo 之前。插入前 (size + 1) / 桶数 &gt; 1（单精度）时扩容：需要的桶数 max(8, ⌈size + 1⌉)，
/// 桶数 &lt; 512 且 ×8 够用时 ×8，否则取需要数并上取到 2 的幂；扩容按原链表次序逐个归桶，非空桶移到该桶 lo 之前。
/// 只支持插入、按键读写与按序遍历（原版用法不删键）。
/// </summary>
internal sealed class MsvcHashMap<TKey, TValue>
    where TKey : notnull
{
    private readonly Func<TKey, ulong> _hash;
    private readonly List<TKey> _keys = [];
    private readonly List<TValue> _values = [];
    private readonly List<ulong> _hashes = [];
    private readonly List<int> _next = [];
    private readonly List<int> _prev = [];
    private readonly Dictionary<TKey, int> _index;
    private int _head = -1;
    private int _tail = -1;
    private int[] _lo = Filled(8);
    private int[] _hi = Filled(8);

    public MsvcHashMap(Func<TKey, ulong> hash, IEqualityComparer<TKey>? comparer = null)
    {
        _hash = hash;
        _index = new Dictionary<TKey, int>(comparer);
    }

    public int Count => _keys.Count;

    public int BucketCount => _lo.Length;

    /// <summary>原版 <c>operator[]</c>：读已有键；写时已有键改值（位置不变），否则插入。</summary>
    public TValue this[TKey key]
    {
        get => _values[_index[key]];
        set
        {
            if (_index.TryGetValue(key, out int i))
            {
                _values[i] = value;
                return;
            }

            Insert(key, value);
        }
    }

    public bool TryGetValue(TKey key, out TValue value)
    {
        if (_index.TryGetValue(key, out int i))
        {
            value = _values[i];
            return true;
        }

        value = default!;
        return false;
    }

    /// <summary>按 MSVC 的迭代次序列出。</summary>
    public List<(TKey Key, TValue Value)> InOrder()
    {
        var r = new List<(TKey, TValue)>(_keys.Count);
        for (int n = _head; n >= 0; n = _next[n])
        {
            r.Add((_keys[n], _values[n]));
        }

        return r;
    }

    private void Insert(TKey key, TValue value)
    {
        ulong h = _hash(key);
        int newSize = _keys.Count + 1;
        if (1.0f < (float)newSize / _lo.Length)
        {
            Rehash(DesiredBuckets(newSize));
        }

        int node = _keys.Count;
        _keys.Add(key);
        _values.Add(value);
        _hashes.Add(h);
        _next.Add(-1);
        _prev.Add(-1);
        _index[key] = node;
        int b = (int)(h & (ulong)(_lo.Length - 1));
        if (_lo[b] < 0)
        {
            LinkBefore(node, -1);
            _lo[b] = node;
            _hi[b] = node;
        }
        else
        {
            LinkBefore(node, _lo[b]);
            _lo[b] = node;
        }
    }

    private int DesiredBuckets(int forSize)
    {
        int old = _lo.Length;
        int req = Math.Max(8, (int)MathF.Ceiling((float)forSize / 1.0f));
        if (old >= req)
        {
            return old;
        }

        if (old < 512 && old * 8 >= req)
        {
            return old * 8;
        }

        return req;
    }

    private void Rehash(int buckets)
    {
        buckets = (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)buckets);
        _lo = Filled(buckets);
        _hi = Filled(buckets);
        var old = new List<int>(_keys.Count);
        for (int n = _head; n >= 0; n = _next[n])
        {
            old.Add(n);
        }

        foreach (int n in old)
        {
            int b = (int)(_hashes[n] & (ulong)(buckets - 1));
            if (_lo[b] < 0)
            {
                _lo[b] = n;
                _hi[b] = n;
                continue;
            }

            Unlink(n);
            LinkBefore(n, _lo[b]);
            _lo[b] = n;
        }
    }

    /// <summary>把 node 接到 before 之前（before = −1 即链尾）。</summary>
    private void LinkBefore(int node, int before)
    {
        int after = before < 0 ? _tail : _prev[before];
        _prev[node] = after;
        _next[node] = before;
        if (after < 0)
        {
            _head = node;
        }
        else
        {
            _next[after] = node;
        }

        if (before < 0)
        {
            _tail = node;
        }
        else
        {
            _prev[before] = node;
        }
    }

    private void Unlink(int node)
    {
        int p = _prev[node], n = _next[node];
        if (p < 0)
        {
            _head = n;
        }
        else
        {
            _next[p] = n;
        }

        if (n < 0)
        {
            _tail = p;
        }
        else
        {
            _prev[n] = p;
        }
    }

    private static int[] Filled(int n)
    {
        var a = new int[n];
        Array.Fill(a, -1);
        return a;
    }
}
