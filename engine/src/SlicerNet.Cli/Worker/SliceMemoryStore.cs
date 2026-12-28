using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Pipeline;

namespace SlicerNet.Cli.Worker;

/// <summary>
/// 各块盘上一次切片留下的中间结果（D-PERF-012 3.5）：改参数后再切同一块盘时交给引擎，没受影响的步骤不重算。每个（工程，盘）一份，全部合计不超过
/// <see cref="Budget"/>，超出时先放掉最久没用的；内存吃紧、空闲 <see cref="IdleMinutes"/> 分钟、关闭工程时放掉。能不能沿用由引擎逐项比较判定，与这里按什么存取无关。
/// </summary>
internal sealed class SliceMemoryStore : IDisposable
{
    internal const int IdleMinutes = 20;

    private const long MaxBudget = 4L << 30;

    private readonly Lock _gate = new();
    private readonly Dictionary<Key, Entry> _entries = [];
    private readonly Timer _idle;
    private readonly Func<bool> _tight;
    private long _use;

    internal SliceMemoryStore(long budget, Func<bool> memoryTight)
    {
        Budget = budget;
        _tight = memoryTight;
        _idle = new Timer(_ => ReleaseIdle(), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>本进程的一份：上限为物理内存的 1/16，至多 4 GB。</summary>
    internal static SliceMemoryStore Shared { get; } = new(Math.Min(MaxBudget, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 16), SystemMemoryTight);

    /// <summary>一块盘：<paramref name="Owner"/> 为工程权威号；没有工程（模型模式）时为 <see cref="Guid.Empty"/>，盘取所选盘号。</summary>
    internal readonly record struct Key(Guid Owner, ulong Plate);

    private readonly record struct Entry(SliceMemory Memory, long LastUse);

    /// <summary>全部留存合计的上限（字节，估计值口径）。</summary>
    internal long Budget { get; }

    /// <summary>一次切片可以留下的上限；内存吃紧时为 0：不留。</summary>
    internal long Limit => _tight() ? 0 : Budget;

    /// <summary>当前留存的份数与合计字节（估计值）。</summary>
    internal (int Count, long Bytes) Held
    {
        get
        {
            lock (_gate)
            {
                return (_entries.Count, Total());
            }
        }
    }

    /// <summary>取走该盘的留存（取走后由切片持有）；没有时为 null。</summary>
    internal SliceMemory? Take(Key key)
    {
        lock (_gate)
        {
            Touch();
            return _entries.Remove(key, out Entry e) ? e.Memory : null;
        }
    }

    /// <summary>切片结束后存回；null 为没有可留的。</summary>
    internal void Put(Key key, SliceMemory? memory)
    {
        lock (_gate)
        {
            Touch();
            _entries.Remove(key);
            if (memory is not null)
            {
                _entries.Add(key, new Entry(memory, ++_use));
            }

            long limit = Limit;
            while (_entries.Count > 0 && Total() > limit)
            {
                _entries.Remove(Oldest());
            }
        }
    }

    /// <summary>放掉一个工程的全部留存。</summary>
    internal void Drop(Guid owner)
    {
        lock (_gate)
        {
            var keys = new List<Key>();
            foreach (KeyValuePair<Key, Entry> e in _entries)
            {
                if (e.Key.Owner == owner)
                {
                    keys.Add(e.Key);
                }
            }

            foreach (Key key in keys)
            {
                _entries.Remove(key);
            }
        }
    }

    /// <summary>系统内存占用已到回收器认为偏高的程度（取自最近一次回收）。</summary>
    private static bool SystemMemoryTight()
    {
        GCMemoryInfo info = GC.GetGCMemoryInfo();
        return info.HighMemoryLoadThresholdBytes > 0 && info.MemoryLoadBytes >= info.HighMemoryLoadThresholdBytes;
    }

    /// <summary>空闲到时：全部放掉。</summary>
    internal void ReleaseIdle()
    {
        lock (_gate)
        {
            if (_entries.Count == 0)
            {
                return;
            }

            _entries.Clear();
        }

        // 放掉的内存还给系统：此时已空闲多时，停顿不影响任何操作。
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }

    /// <summary>停掉空闲计时（进程内共用的一份不释放）。</summary>
    public void Dispose() => _idle.Dispose();

    private void Touch() => _idle.Change(TimeSpan.FromMinutes(IdleMinutes), Timeout.InfiniteTimeSpan);

    private long Total()
    {
        long sum = 0;
        foreach (KeyValuePair<Key, Entry> e in _entries)
        {
            sum += e.Value.Memory.EstimatedBytes;
        }

        return sum;
    }

    private Key Oldest()
    {
        Key oldest = default;
        long use = long.MaxValue;
        foreach (KeyValuePair<Key, Entry> e in _entries)
        {
            if (e.Value.LastUse < use)
            {
                (oldest, use) = (e.Key, e.Value.LastUse);
            }
        }

        return oldest;
    }
}

/// <summary>一次切片用的存取口：<see cref="PipelineBackend"/> 每次运行前取、运行后存。</summary>
internal sealed class SliceMemorySlot(SliceMemoryStore.Key key, SliceMemoryStore? store = null)
{
    private readonly SliceMemoryStore _store = store ?? SliceMemoryStore.Shared;

    /// <summary>各次运行沿用了哪些步骤、留下多少，写本地日志（挪塔后再跑的一次另记一段）；没有运行过为 null。</summary>
    internal string? Summary { get; private set; }

    internal long Limit => _store.Limit;

    internal SliceMemory? Take() => _store.Take(key);

    internal void Put(SliceRunResult run)
    {
        string text = FormattableString.Invariant($"reused [{string.Join(' ', run.ReusedStages)}], kept {(run.Memory?.EstimatedBytes ?? 0) >> 20} MB");
        Summary = Summary is null ? text : Summary + "; " + text;
        _store.Put(key, run.Memory);
    }
}
