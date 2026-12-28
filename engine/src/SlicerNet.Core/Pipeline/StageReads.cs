using System.Collections.Concurrent;
using System.Collections.Generic;
using SlicerNet.Core.Config;

namespace SlicerNet.Core.Pipeline;

/// <summary>一次运行中 P3–P7（<see cref="First"/>–<see cref="Last"/>）各阶段实际读过的键与上游输出（D-PERF-012 3.1）。可由多个线程同时写入；只增不减。</summary>
internal sealed class StageReads
{
    /// <summary>参与沿用的第一个阶段（P3）。</summary>
    internal const int First = StageIds.Slice;

    /// <summary>参与沿用的最后一个阶段（P7）。</summary>
    internal const int Last = StageIds.PathOrder;

    private readonly ConcurrentDictionary<int, ConfigReadLog> _config = new();
    private readonly ConcurrentDictionary<(int Stage, int Upstream), byte> _upstream = new();

    /// <summary>阶段体的视图确实接了读键记录（<see cref="M4StageBodies"/>）。别的阶段体工厂不接，读过的键无从得知，不得留下供沿用。</summary>
    public bool KeysRecorded { get; private set; }

    public void MarkKeysRecorded() => KeysRecorded = true;

    /// <summary>阶段 <paramref name="stage"/> 的读键记录；不参与沿用的阶段为 null（不记）。</summary>
    public ConfigReadLog? Config(int stage) => Covers(stage) ? _config.GetOrAdd(stage, static _ => new ConfigReadLog()) : null;

    /// <summary>记下阶段 <paramref name="stage"/> 读了 <paramref name="upstream"/> 的输出。</summary>
    public void AddUpstream(int stage, int upstream)
    {
        if (Covers(stage) && stage != upstream && !_upstream.ContainsKey((stage, upstream)))
        {
            _upstream.TryAdd((stage, upstream), 0);
        }
    }

    /// <summary>阶段 <paramref name="stage"/> 读过的上游阶段号，升序。</summary>
    public SortedSet<int> UpstreamsOf(int stage)
    {
        var set = new SortedSet<int>();
        foreach ((int s, int u) in _upstream.Keys)
        {
            if (s == stage)
            {
                set.Add(u);
            }
        }

        return set;
    }

    /// <summary>参与沿用的阶段。P6r 不参与：它读的是本次运行已记录的"不支持"原因，既不是键也不是上游输出，每次都要执行。</summary>
    internal static bool Covers(int stage) => stage is >= First and <= Last and not StageIds.PostInfillReport;
}
