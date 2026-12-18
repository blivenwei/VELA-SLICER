using System.Diagnostics;
using Vela.Contracts;
namespace Vela.Application;

public sealed partial class EditorSession
{
    /// <summary>Diagnostics: the duration (ms) of each stage of a complete-project edit. Off when null.</summary>
    internal Action<string, double>? EditStageObserver { get; set; }

    private void EditStage(string stage, long started)
    {
        if (EditStageObserver is { } observer) observer(stage, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
    }

    /// <summary>Reports the stage that began at <paramref name="started"/> and returns the start of the next one.</summary>
    private long EditMark(long started, string stage)
    {
        EditStage(stage, started);
        return Stopwatch.GetTimestamp();
    }

    internal Task<WorkerResponse> RawRequestForTestsAsync(string command, object payload) => worker.RequestAsync(command, payload, lifetime.Token);

    /// <summary>Test seam: the whole complete project read again at the current revision, for comparing with a partial read-back.</summary>
    internal async Task<(SceneGeometry Geometry, PaintMap? Paint, PaintMap? Effective)> ReadWholeProjectForTestsAsync()
    {
        await sceneGate.WaitAsync(lifetime.Token);
        try
        {
            var authority = Document.Snapshot().ProjectAuthority ?? throw new InvalidOperationException("No complete project.");
            var read = await PrepareReadAuthorityAsync(new ProjectWorkerOpened(authority.AuthorityId, authority.Identity, authority.PublishedSceneRevision,
                authority.NativeRevision, authority.Summary), authority.ArchiveEntries, authority.EngineIdentity, lifetime.Token);
            return (read.Geometry, read.Paint, read.EffectivePaint);
        }
        finally { sceneGate.Release(); }
    }
}
