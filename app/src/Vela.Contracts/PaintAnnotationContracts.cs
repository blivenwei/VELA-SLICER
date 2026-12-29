using System.Text.Json;
using System.Text.Json.Serialization;
namespace Vela.Contracts;

/// <summary>Preview does not mutate authority; commit publishes one annotation document with CAS binding.</summary>
public sealed record ProjectAnnotationInput(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision,
    long ExpectedSceneRevision, long PublishedSceneRevision, string? PaintPath, JsonElement? Stroke)
{
    /// <summary>Preview without a paint file: the step it continues from, "" for the authority's own paint. Not sent when null: an engine
    /// that keeps no steps takes the seven fields only.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Basis { get; init; }
    /// <summary>The number the engine keeps a preview's result under, or the one a commit publishes.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Step { get; init; }
}
public static class PaintAnnotationProtocol
{
    public const string Preview = "project-paint-preview", Commit = "project-paint-commit";
    public static readonly string[] Fields = ["sessionId", "authorityId", "expectedNativeRevision", "expectedSceneRevision", "publishedSceneRevision", "paintPath", "stroke"];
}
