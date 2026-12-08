using System.Text.Json;
namespace Vela.Contracts;
public sealed record ProjectLayerHeightInput(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision,
    long ExpectedSceneRevision, long PublishedSceneRevision, ulong ObjectId, JsonElement Options);
