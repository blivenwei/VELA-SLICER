using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Pipeline;

namespace SlicerNet.Core.Slicing.MultiHead;

/// <summary>
/// 细层预切的执行器。工作项按（物体，组 r，细层 i）字典序编号，每项是纯函数，结果写入按编号预分配的数组，与调度无关。
/// 失败：预切在 P3 槽位建立之前运行，任何失败都是 P3 阶段级失败；多处失败时重抛编号最小者的异常（<see cref="Interlocked"/> 取最小），与线程数、调度无关。
/// 取消：每个工作项入口检查同一令牌（抛 <see cref="OperationCanceledException"/>）；进度计入 P3（阶段 30）的计数器。
/// </summary>
internal static class FinePreSlicer
{
    public static T[] Run<T>(int count, Func<int, CancellationToken, T> work, int maxDegreeOfParallelism, PipelineProgress? progress, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(work);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        var results = new T[count];
        var failures = new Exception?[count];
        int firstFailure = int.MaxValue;
        progress?.BeginStage(StageIds.Slice, count);
        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, maxDegreeOfParallelism), CancellationToken = cancellation };
        Parallel.For(0, count, options, i =>
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                results[i] = work(i, cancellation);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                throw;
            }
#pragma warning disable CA1031 // 收集每项的失败，结束后按最小编号重新抛出（D-MT-001 2.0 P-1）。
            catch (Exception e)
#pragma warning restore CA1031
            {
                failures[i] = e;
#pragma warning disable RS0030 // Interlocked 只用于"最小失败编号"（ADR-004 P7，审核清单 B7 允许）。
                int seen = Volatile.Read(ref firstFailure);
                while (i < seen)
                {
                    int previous = Interlocked.CompareExchange(ref firstFailure, i, seen);
                    if (previous == seen)
                    {
                        break;
                    }

                    seen = previous;
                }
#pragma warning restore RS0030
            }

            progress?.UnitFinished(StageIds.Slice);
        });

        if (firstFailure != int.MaxValue)
        {
            ExceptionDispatchInfo.Capture(failures[firstFailure]!).Throw();
        }

        return results;
    }
}
