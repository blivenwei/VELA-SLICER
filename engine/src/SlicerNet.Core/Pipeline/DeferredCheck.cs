using System;
using System.Threading.Tasks;

namespace SlicerNet.Core.Pipeline;

/// <summary>延后校验（<see cref="PipelineRun.Defer"/>）：登记阶段的只读出口校验在后台运行，下游阶段调 <see cref="ThrowIfFailed"/> 汇合；失败只报一次。</summary>
internal sealed class DeferredCheck
{
    private readonly Task<Exception?> _task;
    private bool _reported;

    internal DeferredCheck(int stageId, string stageName, Task<Exception?> task)
    {
        StageId = stageId;
        StageName = stageName;
        _task = task;
    }

    public int StageId { get; }

    public string StageName { get; }

    /// <summary>等校验结束；失败时抛 <see cref="DeferredStageFailureException"/>（由运行记在登记阶段名下）。</summary>
    public void ThrowIfFailed()
    {
        if (_task.Result is { } inner && !_reported)
        {
            _reported = true;
            throw new DeferredStageFailureException(StageId, StageName, inner);
        }
    }

    /// <summary>只等校验结束，不报（运行在取消或异常退出时调用；任务本身不抛出）。</summary>
    internal void WaitQuietly() => _task.Wait();

    /// <summary>运行结束时的汇合：尚未报过的失败异常，否则 null。</summary>
    internal Exception? Failure()
    {
        if (_task.Result is { } inner && !_reported)
        {
            _reported = true;
            return inner;
        }

        return null;
    }
}

/// <summary>延后校验失败：<see cref="Exception.InnerException"/> 为校验原来抛出的异常（照原样记录）。</summary>
internal sealed class DeferredStageFailureException : Exception
{
    public DeferredStageFailureException()
    {
    }

    public DeferredStageFailureException(string message)
        : base(message)
    {
    }

    public DeferredStageFailureException(string message, Exception inner)
        : base(message, inner)
    {
    }

    internal DeferredStageFailureException(int stageId, string stageName, Exception inner)
        : base("deferred check of stage " + stageName + " failed", inner)
    {
        StageId = stageId;
        StageName = stageName;
    }

    public int StageId { get; }

    public string StageName { get; } = string.Empty;
}
