using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.GCode;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.Estimate;

/// <summary>
/// 预热回扫计时的提前。回扫要的是"插预热之前的写出流"的逐行时刻，原来在写完全部层之后对全文计时一次（<c>GcodeWriteStage.BacktraceDurations</c>），
/// 写出线程等它算完才解析预热。这里让写出器每写完一层就把到此为止的流行交出，后台把它们按物理行序（未舍弃行加附属行）逐行推入同一个增量计时核心
/// （<see cref="TimeEstimator.Incremental"/>；<see cref="TimeEstimator.Run"/> 即逐行推入后收尾，结果只取决于行的内容与次序）。
/// 温度解析处汇合（<see cref="TryTake"/>）：此刻流的物理行序与消费过的逐元素是同一身份、条数相同，且全文读到的配置块键值与提前渲染的相同，
/// 才交出结果；任何一项不成立都返回 null，调用方照原样对全文计时。只改先后，不改任何产物。
/// </summary>
internal sealed class BacktraceAhead : IDisposable
{
    private static long s_taken;
    private static long s_fallbacks;

    /// <summary>测试用：为真时不提前（照原样在温度解析处对全文计时）。</summary>
    internal static readonly AsyncLocal<bool> Off = new();

    private readonly BlockingCollection<Line[]> _in = new();
    private readonly Dictionary<string, string> _keys;
    private readonly TimeEstimator.Incremental _time;
    private readonly EstimateConfig.KeyReader _seenKeys = new();
    private readonly Task _task;

    // 消费过的物理行序各行的身份（不存解码的字符串：解码只为推给计时核心）。
    private List<GcLineRef> _pre = [];
    private GcStream? _stream;
    private int _published;
    private TimeResult? _result;
    private volatile bool _failed;          // 后台计时抛出，或交出的不是同一个流：结果作废
    private volatile bool _abandoned;
    private bool _disposed;

    private BacktraceAhead(Dictionary<string, string> keys, TimeInputs inputs)
    {
        _keys = keys;
        _time = new TimeEstimator.Incremental(inputs);
        _task = Task.Run(Consume);
    }

    /// <summary>汇合时采用后台结果的累计次数（诊断，不进任何产物）。</summary>
    internal static long Taken => Interlocked.Read(ref s_taken);

    /// <summary>汇合时核对不通过或后台失败、退回对全文计时的累计次数（诊断，不进任何产物）。</summary>
    internal static long Fallbacks => Interlocked.Read(ref s_fallbacks);

    /// <summary>
    /// 以写出器提前渲染的配置块（与写进尾部的是同一渲染）开始。计时的输入与对全文计时时相同：都由配置块的键值与初始耗材决定。
    /// 读不出配置块、输入求不出或已关闭（<see cref="Off"/>）时返回 null：不提前，对全文计时的路径照原样处理。
    /// </summary>
    internal static BacktraceAhead? Start(IReadOnlyList<byte[]> configBlock, FilamentId initialFilament)
    {
        ArgumentNullException.ThrowIfNull(configBlock);
        if (Off.Value)
        {
            return null;
        }

        try
        {
            var reader = new EstimateConfig.KeyReader();
            foreach (byte[] b in configBlock)
            {
                reader.Push(Encoding.UTF8.GetString(b));
            }

            return reader.Keys is { } keys
                ? new BacktraceAhead(keys, EstimateAssembler.TimeInputsOf(EstimateConfig.FromKeys(keys), initialFilament.Value))
                : null;
        }
#pragma warning disable CA1031 // 提前只是调度；配置不能提前读出时不提前，对全文计时的路径照原样处理。
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    /// <summary>
    /// 写出器线程：交出 <paramref name="stream"/> 中到 <paramref name="upTo"/> 为止还没交出的行。快照在本线程上取（文本位置与长度、是否舍弃、附属行的引用），
    /// 后台按位置读文本区（已写出的位置可在任意线程读）。交出之后行若又被改写、舍弃或挂上附属行，汇合时核对不过，结果弃用。
    /// </summary>
    internal void Publish(GcStream stream, int upTo)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (_failed || _abandoned || _in.IsAddingCompleted)
        {
            return;
        }

        if (!ReferenceEquals(_stream ??= stream, stream))
        {
            _failed = true; // 行身份只在同一个流内可比
            return;
        }

        if (upTo <= _published)
        {
            return;
        }

        var batch = new Line[upTo - _published];
        for (int i = 0; i < batch.Length; i++)
        {
            GcStreamLine l = stream.Lines[_published + i];
            IReadOnlyList<byte[]> after = l.After;
            batch[i] = new Line(l.TextId, l.Text.Length, l.Dropped, after.Count == 0 ? [] : [.. after]);
        }

        _published = upTo;
        _in.Add(batch);
    }

    /// <summary>
    /// 汇合（写出器线程，温度解析之前）：交出余下的行、等后台结束，再核对。返回计时结果；核对不过、后台失败或已放弃时返回 null。只调用一次。
    /// </summary>
    internal TimeResult? TryTake(GcStream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (_disposed)
        {
            return null;
        }

        Publish(stream, stream.Lines.Count);
        End();
        Join();
        if (_failed || _abandoned || _result is null || !ReferenceEquals(_stream, stream) || !SameKeys(_seenKeys.Keys, _keys))
        {
            return Fallback();
        }

        int k = 0;
        for (int i = 0; i < stream.Lines.Count; i++)
        {
            GcStreamLine l = stream.Lines[i];
            if (!l.Dropped && (k >= _pre.Count || _pre[k++] != l.Ref))
            {
                return Fallback();
            }

            foreach (byte[] a in l.After)
            {
                if (k >= _pre.Count || _pre[k++] != GcLineRef.OfAfter(a))
                {
                    return Fallback();
                }
            }
        }

        if (k != _pre.Count)
        {
            return Fallback();
        }

        _ = Interlocked.Increment(ref s_taken);
        return _result;
    }

    /// <summary>结束输入并等后台结束（未汇合时即放弃：写出失败、取消），再释放队列。</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _abandoned = true; // 已汇合时结果早已交出，这里只让没取用的后台尽快跳过余下各行
        End();
        Join();
        _disposed = true;
        _in.Dispose();
        _pre = [];
    }

    private static TimeResult? Fallback()
    {
        _ = Interlocked.Increment(ref s_fallbacks);
        return null;
    }

    private static bool SameKeys(Dictionary<string, string>? seen, Dictionary<string, string> early)
    {
        if (seen is null || seen.Count != early.Count)
        {
            return false;
        }

        foreach (KeyValuePair<string, string> kv in early)
        {
            if (!seen.TryGetValue(kv.Key, out string? v) || !string.Equals(v, kv.Value, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private void End()
    {
        if (!_in.IsAddingCompleted)
        {
            _in.CompleteAdding();
        }
    }

    private void Join()
    {
        try
        {
            _task.Wait();
        }
        catch (AggregateException)
        {
            _failed = true; // 后台任务自身不抛出；万一抛出则弃用
        }
    }

    /// <summary>后台：按流序展开物理行序、记下各行的身份、解码，逐行推入计时核心与配置块读取。</summary>
    private void Consume()
    {
        try
        {
            foreach (Line[] batch in _in.GetConsumingEnumerable())
            {
                foreach (Line l in batch)
                {
                    if (_failed || _abandoned)
                    {
                        break;
                    }

                    if (!l.Dropped)
                    {
                        _pre.Add(new GcLineRef(l.TextId, null));
                        Feed(Encoding.UTF8.GetString(_stream!.TextAt(l.TextId, l.Length)));
                    }

                    foreach (byte[] a in l.After)
                    {
                        _pre.Add(GcLineRef.OfAfter(a));
                        Feed(Encoding.UTF8.GetString(a));
                    }
                }
            }

            if (!_failed && !_abandoned)
            {
                _result = _time.Finish();
            }
        }
#pragma warning disable CA1031 // 计时失败不在后台报：汇合时返回 null，对全文计时的路径照原样处理（同样失败、同样退回简化估时）。
        catch (Exception)
#pragma warning restore CA1031
        {
            _failed = true;
            foreach (Line[] _ in _in.GetConsumingEnumerable())
            {
            }
        }
    }

    private void Feed(string line)
    {
        _seenKeys.Push(line);
        _time.Push(line);
    }

    /// <summary>交出的一行的快照：宿主行文本在文本区的位置与长度、是否已舍弃、附属行的引用（没有为空数组）。</summary>
    private readonly record struct Line(long TextId, int Length, bool Dropped, byte[][] After);
}
