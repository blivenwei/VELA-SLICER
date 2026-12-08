using Vela.Application.Tco;
namespace Vela.Application;

public sealed partial class EditorSession
{
    private ITcoJobQueries? tcoJobQueries;
    private TcoJobResultsCache? tcoJobResults;

    public ITcoJobQueries TcoJobQueries => LazyInitializer.EnsureInitialized(ref tcoJobQueries, () => new WorkerTcoJobQueries(() => worker));

    /// <summary>Per-(job, epoch) cache used by the TCO panel; entries of an older job are dropped on first use of a newer one.</summary>
    public TcoJobResultsCache TcoJobResults => LazyInitializer.EnsureInitialized(ref tcoJobResults, () => new TcoJobResultsCache(TcoJobQueries));

    public TcoJobKey? CurrentTcoJobKey => CurrentSlice?.TcoJob?.KeyFor(SessionId);
}
