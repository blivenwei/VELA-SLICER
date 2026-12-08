using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

namespace SlicerNet.Core.Geo.Region.Clipper;

/// <summary>
/// 一次有机树支撑运行的 Clipper1 兼容通道：持有退回记录。
/// 库抛 <see cref="Clipper1.ClipperException"/>（坐标越界、扫描内部错误）时该次运算改走现有内核，输出因此可能变化，不静默：
/// 每次退回记下当前层（<see cref="At"/> 设定的线程局部层号；未设定时为 −1）与运算名，运行结束后按（层，运算）汇总成告警。
/// 次数与线程调度无关：
/// <list type="number">
/// <item>缓存条目的计算内（<see cref="Entry"/> 设定）的退回另记条目键与该次计算内的运算序号，汇总时同一条目同一序号只计一次（条目被重算不再多计）。</item>
/// <item>只在多线程下、算到哪层随调度而定的预算（<see cref="Speculative"/> 设定）里的退回先挂起，记下当时所在的各层条目键；预算里条目取用别的条目时记下依赖。
/// 汇总时只计条目链上某个条目（沿依赖取闭包）在预算以外被取用过（<see cref="Touch"/>；条目算出或缓存命中、或预算结果被取用时由调用方声明）的——与单线程时由取用方自己算出的相同。</item>
/// </list>
/// 线程安全；层号、条目与预算作用域只在设定它的线程上有效，并行体内各自设定。
/// </summary>
internal sealed class Clipper1Channel
{
    [ThreadStatic]
    private static int t_layerPlusOne;

    [ThreadStatic]
    private static EntryFrame? t_frame;

    [ThreadStatic]
    private static bool t_speculative;

    /// <summary>仅测试：对（层，运算名）返回 true 时该次运算不过库、按库异常记退回（模拟由输入决定的退回）。</summary>
    internal static readonly System.Threading.AsyncLocal<Func<int, string, bool>?> TestForceFallback = new();

    private readonly ConcurrentQueue<Fallback> _fallbacks = new();
    private readonly ConcurrentDictionary<object, byte> _touched = new();

    private readonly ConcurrentDictionary<object, ConcurrentDictionary<object, byte>> _deps = new();
    private volatile bool _hasPending;

    internal static LayerScope At(int layer) => new(layer, null, false);

    /// <summary>本线程的当前层（未设定时 −1）；把一项工作交给别的线程时据此在那边重设（<see cref="At"/>）。</summary>
    internal static int CurrentLayer => t_layerPlusOne - 1;

    /// <summary>在本线程上进入缓存条目 <paramref name="entry"/>（值相等的键；同一条目的各次计算须给相等的键）的一次计算：层设为 <paramref name="layer"/>，运算序号从 0
    /// 起；作用域结束时恢复外层的层与条目（可嵌套：内层条目的运算不占外层的序号）。</summary>
    internal static LayerScope Entry(object entry, int layer)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return new(layer, entry, true);
    }

    internal static SpeculativeScope Speculative() => new(true);

    /// <summary>有挂起的退回（调用方据此才构造键调用 <see cref="Touch"/>，平常不分配）。</summary>
    internal bool HasPending => _hasPending;

    /// <summary>
    /// 条目 <paramref name="entry"/> 被取用（算出或缓存命中；取用预算结果时由调用方声明）。预算以外：挂起的、所在条目链或依赖闭包含它的退回计入汇总。
    /// 预算作用域内：只记下当前条目对它的依赖（取用当前条目即取用它）。
    /// 只在 <see cref="HasPending"/> 时需要：挂起的记录在条目算出（发布）之前写入，此后的取用都看得到它；此前取用的条目子树里没有挂起的退回。
    /// </summary>
    internal void Touch(object entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!_hasPending)
        {
            return;
        }

        if (!t_speculative)
        {
            _touched.TryAdd(entry, 0);
        }
        else if (t_frame is { } parent && !Equals(parent.Key, entry))
        {
            _deps.GetOrAdd(parent.Key, static _ => new ConcurrentDictionary<object, byte>()).TryAdd(entry, 0);
        }
    }

    /// <summary>运算一次；库抛异常时记一次退回并返回 null，由调用方改走现有内核。</summary>
    internal PolygonSet? Try(string operation, Func<PolygonSet> op)
    {
        EntryFrame? frame = t_frame;
        int index = frame is null ? -1 : frame.NextOp++;
        int layer = t_layerPlusOne - 1;
        try
        {
            if (TestForceFallback.Value is not { } force || !force(layer, operation))
            {
                return op();
            }
        }
        catch (Clipper1.ClipperException)
        {
        }

        if (!t_speculative)
        {
            _fallbacks.Enqueue(new Fallback(layer, operation, frame?.Key, index, null));
        }
        else if (frame is not null)
        {
            var chain = new List<object>();
            for (EntryFrame? f = frame; f is not null; f = f.Parent)
            {
                chain.Add(f.Key);
            }

            _fallbacks.Enqueue(new Fallback(layer, operation, frame.Key, index, chain.ToArray()));
            _hasPending = true;
        }

        return null;
    }

    /// <summary>退回记录按（层，运算名序数）升序汇总，附次数；条目内的退回按（条目，运算序号）只计一次，挂起的只计被取用过的。与线程调度无关。</summary>
    internal List<(int Layer, string Operation, int Count)> Summary()
    {
        var counts = new SortedDictionary<(int, string), int>(Comparer<(int Layer, string Op)>.Create(static (a, b) =>
        {
            int c = a.Layer.CompareTo(b.Layer);
            return c != 0 ? c : string.CompareOrdinal(a.Op, b.Op);
        }));
        // 预算外取用过的条目，沿预算里的依赖取闭包。
        var used = new HashSet<object>(_touched.Keys);
        var pending = new Stack<object>(used);
        while (pending.Count > 0)
        {
            if (_deps.TryGetValue(pending.Pop(), out ConcurrentDictionary<object, byte>? children))
            {
                foreach (object child in children.Keys)
                {
                    if (used.Add(child))
                    {
                        pending.Push(child);
                    }
                }
            }
        }

        var seen = new HashSet<(object, int)>();
        foreach (Fallback f in _fallbacks)
        {
            if (f.Chain is not null && !Array.Exists(f.Chain, used.Contains))
            {
                continue;
            }

            if (f.Entry is not null && !seen.Add((f.Entry, f.Index)))
            {
                continue;
            }

            counts[(f.Layer, f.Operation)] = counts.TryGetValue((f.Layer, f.Operation), out int n) ? n + 1 : 1;
        }

        var result = new List<(int, string, int)>(counts.Count);
        foreach (KeyValuePair<(int Layer, string Op), int> kv in counts)
        {
            result.Add((kv.Key.Layer, kv.Key.Op, kv.Value));
        }

        return result;
    }

    private sealed record Fallback(int Layer, string Operation, object? Entry, int Index, object[]? Chain);

    private sealed class EntryFrame(object key, EntryFrame? parent)
    {
        internal object Key { get; } = key;

        internal EntryFrame? Parent { get; } = parent;

        internal int NextOp { get; set; }
    }

    internal readonly ref struct LayerScope
    {
        private readonly int _previous;
        private readonly EntryFrame? _previousFrame;
        private readonly bool _isEntry;

        internal LayerScope(int layer, object? entry, bool isEntry)
        {
            _previous = t_layerPlusOne;
            _previousFrame = t_frame;
            _isEntry = isEntry;
            t_layerPlusOne = layer + 1;
            if (isEntry)
            {
                t_frame = new EntryFrame(entry!, _previousFrame);
            }
        }

        public void Dispose()
        {
            t_layerPlusOne = _previous;
            if (_isEntry)
            {
                t_frame = _previousFrame;
            }
        }
    }

    internal readonly ref struct SpeculativeScope
    {
        private readonly bool _previous;

        internal SpeculativeScope(bool on)
        {
            _previous = t_speculative;
            t_speculative = on;
        }

        public void Dispose() => t_speculative = _previous;
    }
}
