using System.Text.Json;
namespace Vela.Contracts;

public sealed record ProjectOrientInput(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision,
    long ExpectedSceneRevision, long PublishedSceneRevision, JsonElement Targets);
public static class OrientToolsProtocol
{
    public const string ProjectCommand = "project-orient";
    public const int MaximumInstances = 4096;
    public static readonly string[] ProjectFields = ["sessionId", "authorityId", "expectedNativeRevision", "expectedSceneRevision", "publishedSceneRevision", "targets"];
    public static bool ValidInstances(JsonElement entries, bool entities)
    {
        if (entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() is < 1 or > MaximumInstances) return false;
        var seen = new HashSet<(ulong, ulong)>();
        var a = entities ? "objectId" : "object"; var b = entities ? "instanceId" : "instance";
        return entries.EnumerateArray().All(x => ModelCutProtocol.ExactFields(x, [a, b])
            && x.GetProperty(a).ValueKind == JsonValueKind.Number && x.GetProperty(a).TryGetUInt64(out var o)
            && x.GetProperty(b).ValueKind == JsonValueKind.Number && x.GetProperty(b).TryGetUInt64(out var i)
            && (entities ? o > 0 && i > 0 : o <= int.MaxValue && i <= int.MaxValue) && seen.Add((o, i)));
    }
    public static bool ValidTargets(JsonElement value) => ModelCutProtocol.ExactFields(value, ["instances"]) && ValidInstances(value.GetProperty("instances"), true);
}
