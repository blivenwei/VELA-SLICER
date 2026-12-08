using System.Text.Json;
using Vela.Contracts;

namespace Vela.Application;

public sealed partial class EditorSession
{
    public async Task<KernelResult<JsonElement>> GetGuideProfileAsync(string vendor, CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        try { await sceneGate.WaitAsync(linked.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, default); }
        try
        {
            if (IsSlicing) return new(ErrorCode.Busy, default, "Guide metadata cannot be queried during slicing.");
            return await worker.GetGuideProfileAsync(vendor, linked.Token).ConfigureAwait(false);
        }
        finally { sceneGate.Release(); }
    }
}
