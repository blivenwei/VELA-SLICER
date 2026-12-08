using System.Collections.Generic;

namespace SlicerNet.Core.ToolChange.Type1;

/// <summary>
/// 按 libc++ <c>std::unordered_map&lt;int, TValue&gt;</c> 的迭代次序保存键值（原版塔按哈希表迭代次序建块、求和，参照引擎为 macOS 版，库为 libc++）。
/// 照 libc++ <c>__hash_table</c> 的行为自写：<c>std::hash&lt;int&gt;</c> 为恒等；桶号 = 桶数为 2 的幂（且 &gt; 2）时取低位、否则取模；
/// 插入前若 size + 1 &gt; 桶数 × 1.0 或桶数为 0，则 rehash(max(2·桶数 + !是2的幂(桶数), size + 1))，桶数取不小于该值的素数（1 取 2）；
/// 新键落到空桶时插在全表链首，落到非空桶时插在该桶首节点之后；rehash 时按原链顺序逐个归桶，后到的同桶节点移到该桶首节点之后。
/// 只支持插入与按键读写（原版塔不删键）。
/// </summary>
internal sealed class LibcxxIntMap<TValue>
{
    // 单链表：_next[i] 为节点 i 的后继（-1 结尾），_head 为全表首节点（libc++ 的 before-begin 之后）。
    private readonly List<int> _keys = [];
    private readonly List<TValue> _values = [];
    private readonly List<int> _next = [];
    private readonly Dictionary<int, int> _index = [];
    private int _head = -1;
    private int _bucketCount;

    // 桶表：每桶记"该桶首节点的前驱"（-2 = before-begin，-1 = 空桶）。
    private int[] _buckets = [];

    public int Count => _keys.Count;

    public bool ContainsKey(int key) => _index.ContainsKey(key);

    public bool TryGetValue(int key, out TValue value)
    {
        if (_index.TryGetValue(key, out int i))
        {
            value = _values[i];
            return true;
        }

        value = default!;
        return false;
    }

    /// <summary>原版 <c>operator[]</c> 的读写：缺键时以 <paramref name="make"/>() 插入。</summary>
    public TValue GetOrAdd(int key, System.Func<TValue> make)
    {
        if (_index.TryGetValue(key, out int i))
        {
            return _values[i];
        }

        Insert(key, make());
        return _values[_index[key]];
    }

    public void Set(int key, TValue value)
    {
        if (_index.TryGetValue(key, out int i))
        {
            _values[i] = value;
            return;
        }

        Insert(key, value);
    }

    /// <summary>按 libc++ 迭代次序列出。</summary>
    public IEnumerable<KeyValuePair<int, TValue>> Items()
    {
        for (int n = _head; n >= 0; n = _next[n])
        {
            yield return new KeyValuePair<int, TValue>(_keys[n], _values[n]);
        }
    }

    /// <summary>
    /// 原版拷贝赋值 <c>this = src</c>：libc++ <c>__assign_multi</c> 保留本表桶数，清空后按源次序逐个 multi 插入
    /// （落到非空桶时接在该桶末节点之后，不同于唯一插入的接在桶首）。
    /// </summary>
    public void AssignFrom(LibcxxIntMap<TValue> src)
    {
        var items = new List<KeyValuePair<int, TValue>>(src.Items());
        _keys.Clear();
        _values.Clear();
        _next.Clear();
        _index.Clear();
        _head = -1;
        System.Array.Fill(_buckets, -1);
        foreach (KeyValuePair<int, TValue> kv in items)
        {
            Grow();
            Link(kv.Key, kv.Value, multi: true);
        }
    }

    private void Insert(int key, TValue value)
    {
        Grow();
        Link(key, value, multi: false);
    }

    private void Grow()
    {
        int size = _keys.Count;
        if (_bucketCount == 0 || size + 1 > _bucketCount)
        {
            int grow = (2 * _bucketCount) + (IsHashPower2(_bucketCount) ? 0 : 1);
            Rehash(System.Math.Max(grow, size + 1));
        }
    }

    private void Link(int key, TValue value, bool multi)
    {
        int node = _keys.Count;
        _keys.Add(key);
        _values.Add(value);
        _next.Add(-1);
        _index[key] = node;
        int b = Constrain(key, _bucketCount);
        int pn = _buckets[b];
        if (pn == -1)
        {
            // 空桶：插在全表链首。
            _next[node] = _head;
            _head = node;
            _buckets[b] = -2;
            if (_next[node] >= 0)
            {
                _buckets[Constrain(_keys[_next[node]], _bucketCount)] = node;
            }
        }
        else if (multi)
        {
            // multi 插入：沿本桶连续段走到末节点，接在其后。
            int last = pn == -2 ? _head : _next[pn];
            while (_next[last] >= 0 && Constrain(_keys[_next[last]], _bucketCount) == b)
            {
                last = _next[last];
            }

            _next[node] = _next[last];
            _next[last] = node;
            if (_next[node] >= 0 && Constrain(_keys[_next[node]], _bucketCount) != b)
            {
                _buckets[Constrain(_keys[_next[node]], _bucketCount)] = node;
            }
        }
        else
        {
            // 唯一插入：插在该桶首节点的前驱之后（即成为该桶新的首节点）。
            int after = pn == -2 ? _head : _next[pn];
            _next[node] = after;
            if (pn == -2)
            {
                _head = node;
            }
            else
            {
                _next[pn] = node;
            }
        }
    }

    private void Rehash(int n)
    {
        if (n == 1)
        {
            n = 2;
        }
        else if ((n & (n - 1)) != 0)
        {
            n = NextPrime(n);
        }

        if (n > _bucketCount)
        {
            DoRehash(n);
        }
    }

    private void DoRehash(int nbc)
    {
        _bucketCount = nbc;
        _buckets = new int[nbc];
        System.Array.Fill(_buckets, -1);
        int cp = _head;
        if (cp < 0)
        {
            return;
        }

        int phash = Constrain(_keys[cp], nbc);
        _buckets[phash] = -2;
        int pp = cp;
        for (cp = _next[pp]; cp >= 0; cp = _next[pp])
        {
            int chash = Constrain(_keys[cp], nbc);
            if (chash == phash)
            {
                pp = cp;
            }
            else if (_buckets[chash] == -1)
            {
                _buckets[chash] = pp;
                pp = cp;
                phash = chash;
            }
            else
            {
                // 键唯一：同键段只有 cp 一个节点。摘下 cp，插到该桶首节点的前驱之后。
                _next[pp] = _next[cp];
                int bp = _buckets[chash];
                if (bp == -2)
                {
                    _next[cp] = _head;
                    _head = cp;
                }
                else
                {
                    _next[cp] = _next[bp];
                    _next[bp] = cp;
                }
            }
        }
    }

    private static bool IsHashPower2(int bc) => bc > 2 && (bc & (bc - 1)) == 0;

    private static int Constrain(int key, int bc)
    {
        ulong h = unchecked((ulong)(long)key); // std::hash<int> → size_t（负值按补码扩展）
        ulong n = (ulong)bc;
        return (int)((n & (n - 1)) == 0 ? h & (n - 1) : (h < n ? h : h % n));
    }

    private static int NextPrime(int n)
    {
        for (int p = n; ; p++)
        {
            bool prime = p >= 2;
            for (int d = 2; prime && (long)d * d <= p; d++)
            {
                prime = p % d != 0;
            }

            if (prime)
            {
                return p;
            }
        }
    }
}
