using System.Collections.Generic;
using System.Threading;

namespace SlicerNet.Core.Pipeline;

/// <summary>
/// 一次切片留给下一次的中间结果（D-PERF-012 3.2）：P0 / P1 / P2 的输出与 P3–P7 各阶段的记录。由 <see cref="SliceRunResult.Memory"/> 交出，
/// 下一次以 <see cref="SliceRequest.Previous"/> 交回；只能用一次，取走即放开，不能沿用的部分随之释放。
/// </summary>
public sealed class SliceMemory
{
    private readonly Lock _gate = new();
    private Content? _content;

    internal SliceMemory(Content content)
    {
        _content = content;
        long bytes = StageBytes.Of(content.Base.Scene);
        foreach (StageRecord r in content.Stages.Values)
        {
            bytes += r.Bytes;
        }

        EstimatedBytes = bytes;
    }

    /// <summary>占用的估计（字节）。</summary>
    public long EstimatedBytes { get; }

    internal Content? Take()
    {
        lock (_gate)
        {
            Content? c = _content;
            _content = null;
            return c;
        }
    }

    /// <param name="Base">P0–P2 的输出。</param>
    /// <param name="Stages">阶段号 → 记录；全部是在 <paramref name="Base"/> 上算出（或证明与在其上算出相同）的。</param>
    internal sealed record Content(SliceBase Base, SortedDictionary<int, StageRecord> Stages);
}
