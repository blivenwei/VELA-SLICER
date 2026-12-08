using System;
using System.Threading;

namespace SlicerNet.Core.Pipeline;

/// <summary>
/// 进度：并行区域内只对整数计数器做 <see cref="Interlocked.Increment(ref long)"/>；调用方（CLI）以固定周期读取 <see cref="Snapshot"/>。
/// 只用于显示，不参与任何计算。
/// </summary>
public sealed class PipelineProgress
{
    private readonly long[] _done = new long[StageIds.Preview + 1];
    private readonly long[] _total = new long[StageIds.Preview + 1];
    private int _currentStage;
    private int _reported;

    /// <summary>阶段开始时由调度器设置单元总数。</summary>
    public void BeginStage(int stageId, long units)
    {
        Volatile.Write(ref _total[stageId], Math.Max(units, 1));
        Volatile.Write(ref _currentStage, stageId);
    }

#pragma warning disable RS0030 // Interlocked 只用于进度计数（ADR-004 P7，审核清单 B7 允许）。
    internal void UnitFinished(int stageId) => Interlocked.Increment(ref _done[stageId]);
#pragma warning restore RS0030

    /// <summary>（当前阶段 ID，0–99 的单调不减百分比）；只在成功收尾后由调用方显示 100。</summary>
    public (int StageId, int Percent) Snapshot()
    {
        int stage = Volatile.Read(ref _currentStage);
        long total = Volatile.Read(ref _total[stage]);
        long done = Volatile.Read(ref _done[stage]);
        int stagePercent = total <= 0 ? 0 : (int)Math.Min(99, done * 100 / total);
        int overall = (stage * 100 / (StageIds.Preview + 10)) + (stagePercent / 10);
        int previous = Volatile.Read(ref _reported);
        int value = Math.Min(99, Math.Max(previous, overall));
        Volatile.Write(ref _reported, value);
        return (stage, value);
    }
}
