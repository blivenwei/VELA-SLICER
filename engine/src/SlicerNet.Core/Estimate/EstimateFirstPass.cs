using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.GCode;
using SlicerNet.Core.Model;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Estimate;

/// <summary>
/// P9 第一遍的提前消费者：P8 写出器按定稿前缀交出流行，这里在后台展开为物理行序、解码，并逐行推进账本扫描与估时两个增量核心。
/// 汇合时（<see cref="TryTake"/>）与最终流逐行核对引用与配置块键值；全部相同才采用，否则弃用、照现行路径重算，产物不变。
/// </summary>
internal sealed class EstimateFirstPass : IGcStreamObserver, IDisposable
{
    private static long s_fallbacks;

    private readonly BlockingCollection<GcLineSnapshot[]> _in = new();
    private readonly BlockingCollection<string[]> _toLedger = new();
    private readonly BlockingCollection<string[]> _toTime = new();

    // 物理行序各行的身份与宿主下标（不存行引用与解码的字符串表；解码只为推给两个后台消费者）。
    private List<GcLineRef> _pre = [];
    private List<int> _firstK = [];
    private GcStream? _stream;
    private Dictionary<string, string>? _configKeys;
    private int _expectedFrom;
    private bool _broken;
    private volatile bool _abandoned;
    private bool _disposed;
    private Task? _dispatch, _ledgerTask, _timeTask;
    private LedgerScanner.Incremental? _ledger;
    private TimeEstimator.Incremental? _time;
    private LedgerScan? _ledgerResult;
    private TimeResult? _timeResult;
    private Exception? _ledgerError, _timeError;

    /// <summary>核对不通过而退回现行路径的次数（诊断，不进任何产物）。</summary>
    internal static long Fallbacks => Interlocked.Read(ref s_fallbacks);

    public void Begin(IReadOnlyList<byte[]> configBlock, FilamentId initialFilament, FilamentMap effectiveMap)
    {
        ArgumentNullException.ThrowIfNull(configBlock);
        ArgumentNullException.ThrowIfNull(effectiveMap);
        try
        {
            var lines = new List<string>(configBlock.Count);
            foreach (byte[] b in configBlock)
            {
                lines.Add(Encoding.UTF8.GetString(b));
            }

            // 与现行第一遍同一组读取与核对；任何一项不成立都不提前（现行路径会照原样报错）。
            _configKeys = EstimateConfig.ReadKeys(lines);
            if (_configKeys is null)
            {
                _broken = true;
                return;
            }

            EstimateConfig config = EstimateConfig.FromKeys(_configKeys);
            if (config.MapState == MapState.Present ? !ConfigBlockMap.SameAs(config.Map!, effectiveMap) : config.FilamentCount >= 2 || config.MapState == MapState.Unparsable)
            {
                _broken = true;
                return;
            }

            _ledger = new LedgerScanner.Incremental(config.LedgerInputs(initialFilament.Value));
            _time = new TimeEstimator.Incremental(EstimateAssembler.TimeInputsOf(config, initialFilament.Value));
        }
#pragma warning disable CA1031 // 提前消费只是调度；配置不能提前读出时不提前，现行路径照原样处理并报错。
        catch (Exception)
#pragma warning restore CA1031
        {
            _broken = true;
            return;
        }

        _ledgerTask = Task.Run(() =>
        {
            try
            {
                foreach (string[] text in _toLedger.GetConsumingEnumerable())
                {
                    if (_ledgerError is null && !_abandoned)
                    {
                        foreach (string t in text)
                        {
                            _ledger!.Push(t);
                        }
                    }
                }

                if (_ledgerError is null && !_abandoned)
                {
                    _ledgerResult = _ledger!.Finish();
                }
            }
#pragma warning disable CA1031 // 汇合时按现行顺序重抛（TryTake）。
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _ledgerError = ex;
                foreach (string[] _ in _toLedger.GetConsumingEnumerable())
                {
                }
            }
        });
        _timeTask = Task.Run(() =>
        {
            try
            {
                foreach (string[] text in _toTime.GetConsumingEnumerable())
                {
                    if (_timeError is null && !_abandoned)
                    {
                        foreach (string t in text)
                        {
                            _time!.Push(t);
                        }
                    }
                }

                if (_timeError is null && !_abandoned)
                {
                    _timeResult = _time!.Finish();
                }
            }
#pragma warning disable CA1031 // 汇合时按现行顺序重抛（TryTake）。
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _timeError = ex;
                foreach (string[] _ in _toTime.GetConsumingEnumerable())
                {
                }
            }
        });
        _dispatch = Task.Run(Dispatch);
    }

    public void Lines(int from, GcStream stream, GcLineSnapshot[] batch)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(batch);
        if (_broken || _dispatch is null)
        {
            return;
        }

        if (!ReferenceEquals(_stream ??= stream, stream))
        {
            _broken = true; // 行身份只在同一个流内可比
            return;
        }

        if (from != _expectedFrom)
        {
            _broken = true; // 批次不衔接（不应发生）：弃用
            return;
        }

        _expectedFrom += batch.Length;
        _in.Add(batch);
    }

    public void End()
    {
        if (!_disposed && !_in.IsAddingCompleted)
        {
            _in.CompleteAdding();
        }
    }

    public void Abandon()
    {
        _abandoned = true;
        End();
        Join();
    }

    /// <summary>结束输入、等后台结束后释放队列（汇合或放弃之后调用）。</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        End();     // 先结束输入并等后台结束，再标记已释放（否则 End 被跳过、Dispatch 永不退出）
        Join();
        _disposed = true;
        _in.Dispose();
        _toLedger.Dispose();
        _toTime.Dispose();
        _pre = [];      // 运行级收尾的闭包持有本对象到运行结束：放掉各表
        _firstK = [];
    }

    /// <summary>只等后台结束（输入须已结束：写出器写完时 End，或写出失败时 Abandon）；不释放。供运行级收尾（PipelineRun.Defer）。</summary>
    public void WaitBackground() => Join();

    private void Join()
    {
        try
        {
            _dispatch?.Wait();
            _ledgerTask?.Wait();
            _timeTask?.Wait();
        }
        catch (AggregateException)
        {
            _broken = true; // 后台任务自身不抛出；万一抛出则弃用
        }
    }

    /// <summary>后台：展开物理行序、记录引用、解码，分别交给账本与估时。</summary>
    private void Dispatch()
    {
        try
        {
            foreach (GcLineSnapshot[] batch in _in.GetConsumingEnumerable())
            {
                if (_abandoned)
                {
                    continue;
                }

                int start = _pre.Count;
                foreach (GcLineSnapshot l in batch)
                {
                    _firstK.Add(_pre.Count);
                    _pre.Add(new GcLineRef(l.TextId, null));
                    foreach (byte[] a in l.After)
                    {
                        _pre.Add(GcLineRef.OfAfter(a));
                    }
                }

                var text = new string[_pre.Count - start];
                int n = 0;
                foreach (GcLineSnapshot l in batch)
                {
                    text[n++] = Encoding.UTF8.GetString(_stream!.TextAt(l.TextId, l.Length));
                    foreach (byte[] a in l.After)
                    {
                        text[n++] = Encoding.UTF8.GetString(a);
                    }
                }

                _toLedger.Add(text);
                _toTime.Add(text);
            }
        }
        finally
        {
            _toLedger.CompleteAdding();
            _toTime.CompleteAdding();
        }
    }


    /// <summary>汇合：等后台结束，核对最终流的物理行序与消费过的逐元素是同一引用、条数相同。不同时返回 null（调用方重算）；相同时交出物理行序、解码文本、首行下标与提前算得的账本、估时（或它们的异常）。</summary>
    internal FirstPassProducts? TryTake(GcStream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        End();
        Join();
        if (_broken || _abandoned || _dispatch is null || _firstK.Count != stream.Lines.Count || (_stream is not null && !ReferenceEquals(_stream, stream)))
        {
            return Fallback();
        }

        int k = 0;
        for (int i = 0; i < stream.Lines.Count; i++)
        {
            GcStreamLine l = stream.Lines[i];
            if (_firstK[i] != k || k >= _pre.Count || _pre[k++] != l.Ref)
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

        return new FirstPassProducts(_configKeys!, _ledgerResult, _ledgerError, _timeResult, _timeError);
    }

    private static FirstPassProducts? Fallback()
    {
        CountFallback();
        return null;
    }

    internal static void CountFallback() => Interlocked.Increment(ref s_fallbacks);
}

/// <summary>提前消费的第一遍产物（<see cref="EstimateFirstPass.TryTake"/>）。账本、估时二者各为结果或异常。</summary>
internal sealed record FirstPassProducts(
    Dictionary<string, string> ConfigKeys,
    LedgerScan? Ledger, Exception? LedgerError, TimeResult? Time, Exception? TimeError);
