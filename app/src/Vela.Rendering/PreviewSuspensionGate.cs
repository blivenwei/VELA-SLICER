using Vela.Contracts;
namespace Vela.Rendering;

/// <summary>Caller synchronizes with previewGate; completions acknowledge one release generation.</summary>
internal sealed class PreviewSuspensionGate
{
    private long generation;
    private TaskCompletionSource<KernelResult>? completion;
    public bool IsSuspended { get; private set; }
    public readonly record struct RequestState(long Generation, Task<KernelResult> Completion);

    public RequestState Request(bool contextInitialized)
    {
        if (IsSuspended && completion is not null &&
            (!completion.Task.IsCompleted || completion.Task.Result.IsSuccess))
            return new(generation, completion.Task);
        IsSuspended = true;
        completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ++generation;
        if (!contextInitialized) completion.TrySetResult(new(ErrorCode.Success));
        return new(generation, completion.Task);
    }

    public bool TryGetPendingGeneration(out long value)
    {
        value = generation;
        return IsSuspended && completion is not null && !completion.Task.IsCompleted;
    }

    public void CompleteRelease(long expectedGeneration, KernelResult result)
    {
        if (expectedGeneration == generation) completion?.TrySetResult(result);
    }

    public KernelResult Resume()
    {
        if (!IsSuspended) return new(ErrorCode.Success);
        if (completion is null || !completion.Task.IsCompleted) return new(ErrorCode.Busy, "Current GL context release is pending.");
        var result = completion.Task.Result;
        if (result.IsSuccess) { IsSuspended = false; completion = null; }
        return result;
    }
}
