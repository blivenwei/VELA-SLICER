using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace SlicerNet.Core.Slicing.Paint;

/// <summary>涂色分割的并行调度：只改谁、何时做哪一项，不改各项的计算与结果的取用次序。</summary>
internal static class PaintParallel
{
    /// <summary>逐项动态取：各工作线程每次按下标次序取下一项（<see cref="EnumerablePartitionerOptions.NoBuffering"/>），
    /// 代替 <see cref="Parallel.For(int, int, ParallelOptions, Action{int})"/> 的按段分块——后者把相邻的几个大项（猫头鹰底部几层）排到同一线程上依次做。
    /// 异常与取消同 <see cref="Parallel"/> 循环。</summary>
    public static void For(int count, ParallelOptions options, Action<int> body)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(body);
        if (count <= 0)
        {
            return;
        }

        Parallel.ForEach(Partitioner.Create(Indices(count), EnumerablePartitionerOptions.NoBuffering), options, body);
    }

    /// <summary>
    /// 提前起跑一段与当前线程上的步骤互不依赖的计算，在原串行次序中它所在的位置用 <see cref="Ahead{T}.Join"/> 取结果。
    /// <paramref name="body"/> 收到联动令牌。见 <see cref="Ahead{T}"/> 的异常裁决。
    /// </summary>
    public static Ahead<T> Start<T>(Func<CancellationToken, T> body, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        return new Ahead<T>(body, ct);
    }

    private static IEnumerable<int> Indices(int count)
    {
        for (int i = 0; i < count; i++)
        {
            yield return i;
        }
    }

    /// <summary>提前起跑的一段计算。异常按原串行次序裁决：汇合（<see cref="Join"/>）之前当前线程上的步骤抛异常时，<c>using</c> 结束调 <see cref="Dispose"/>：
    /// 取消本段、等它结束、丢弃其结果与异常，当前线程的异常照常往外抛；汇合时本段失败：外部令牌已取消且本段以取消结束时按外部令牌抛 <see cref="OperationCanceledException"/>，否则重抛本段的原异常。</summary>
    internal sealed class Ahead<T> : IDisposable
    {
        private readonly CancellationTokenSource _linked;
        private readonly CancellationToken _outer;
        private readonly Task<T> _task;
        private bool _joined;

        internal Ahead(Func<CancellationToken, T> body, CancellationToken ct)
        {
            _outer = ct;
            _linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            CancellationToken token = _linked.Token;
            _task = Task.Run(() => body(token), CancellationToken.None);
        }

        public T Join()
        {
            _joined = true;
            try
            {
                return _task.GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) when (_outer.IsCancellationRequested)
            {
                _outer.ThrowIfCancellationRequested();
                throw;
            }
        }

        public void Dispose()
        {
            if (!_joined)
            {
                _linked.Cancel();
                try
                {
                    _task.Wait(CancellationToken.None);
                }
#pragma warning disable CA1031 // 当前线程已失败：本段的结果与异常一律丢弃（原串行时本段不运行）。
                catch (Exception)
#pragma warning restore CA1031
                {
                }
            }

            _linked.Dispose();
        }
    }
}
