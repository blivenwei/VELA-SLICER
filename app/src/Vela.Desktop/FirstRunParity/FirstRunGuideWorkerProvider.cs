using Vela.Application;

namespace Vela.Desktop.FirstRunParity;

/// <summary>Connects the existing parent IPC client to a read-only Host provider. Owns neither client nor installation.</summary>
public static class FirstRunGuideWorkerProvider
{
    public static FirstRunMetadataProvider Create(WorkerClient worker, string vendor)
    {
        ArgumentNullException.ThrowIfNull(worker);
        return cancellationToken => worker.GetGuideProfileAsync(vendor, cancellationToken);
    }
}
