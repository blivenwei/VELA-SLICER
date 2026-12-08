using System.Text;
using System.Text.Json;
namespace Vela.Contracts;
public sealed record ProjectGeometryToolsInput(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision,
    long ExpectedSceneRevision, long PublishedSceneRevision, ulong ObjectId, ulong InstanceId, JsonElement Options);
public static class GeometryToolsProtocol
{
    public const int MaximumBytes=32768;
    public static readonly string[] ProjectFields=["sessionId","authorityId","expectedNativeRevision","expectedSceneRevision","publishedSceneRevision","objectId","instanceId","options"];
    public static bool ValidOptions(JsonElement value) => ModelCutProtocol.ExactFields(value,["operation","a","b","triangles"]) && ValidValues(value);
    public static bool ValidModel(JsonElement value) => ModelCutProtocol.ExactFields(value,["operation","a","b","triangles","object","instance","ownedPath"])
        && ValidValues(value) && Index(value,"object") && Index(value,"instance") && value.GetProperty("ownedPath").ValueKind==JsonValueKind.String;
    private static bool Index(JsonElement value,string key) => value.GetProperty(key).ValueKind==JsonValueKind.Number && value.GetProperty(key).TryGetInt32(out var n) && n>=0;
    private static bool ValidValues(JsonElement value) => Encoding.UTF8.GetByteCount(value.GetRawText())<=MaximumBytes
        && value.GetProperty("operation").ValueKind==JsonValueKind.String
        && (value.GetProperty("operation").GetString() is "splitObjects" or "splitParts" or "union" or "difference" or "intersection" or "simplify")
        && Index(value,"a") && Index(value,"b") && value.GetProperty("triangles").ValueKind==JsonValueKind.Number
        && value.GetProperty("triangles").TryGetInt32(out var triangles) && triangles is >=4 and <=10000000;
}
