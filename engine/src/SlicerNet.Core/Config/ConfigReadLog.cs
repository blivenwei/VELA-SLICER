using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

namespace SlicerNet.Core.Config;

/// <summary>一个阶段一次执行中经 <see cref="ConfigView"/> 实际读过的键（D-PERF-012 3.1）：按区域配置表项分开记。可由多个线程同时写入；只增不减。</summary>
internal sealed class ConfigReadLog
{
    /// <summary>运行配置（<c>M4ConfigOutput.Config</c>）的表项号。与表项 0 分开记：挪塔续切时两者的塔位不同。</summary>
    internal const int RunConfig = -1;

    private readonly ConcurrentDictionary<int, EntryReads> _entries = new();

    /// <summary>表项 <paramref name="entry"/> 的记录；同一表项的多个视图共用一份。</summary>
    public EntryReads Entry(int entry) => _entries.GetOrAdd(entry, static _ => new EntryReads());

    /// <summary>有过读取的表项与其记录。</summary>
    public IEnumerable<KeyValuePair<int, EntryReads>> Entries => _entries;

    internal sealed class EntryReads
    {
        private readonly ConcurrentDictionary<string, byte> _keys = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, byte> _sizeKeys = new(StringComparer.Ordinal);
        private volatile bool _all;

        /// <summary>读过不限键名的内容（全部键文本、模板求值、整表同值判断）：这一表项的配置要整份相同才算没变。</summary>
        public bool All => _all;

        public IEnumerable<string> Keys => _keys.Keys;

        public void Add(string key)
        {
            // 先查后加：同一个键在各层反复读，查找不加锁。
            if (!_keys.ContainsKey(key))
            {
                _keys.TryAdd(key, 0);
            }
        }

        /// <summary>只用来看是 0、不到 1 还是至少 1 的键（<see cref="ConfigView.OnlySize"/>）。</summary>
        public IEnumerable<string> SizeKeys => _sizeKeys.Keys;

        public void AddSize(string key)
        {
            if (!_sizeKeys.ContainsKey(key))
            {
                _sizeKeys.TryAdd(key, 0);
            }
        }

        public void AddAll() => _all = true;
    }
}
