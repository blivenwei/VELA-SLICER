using System.Text.Json;
namespace Vela.Contracts;

/// <summary>Preview does not mutate authority; commit publishes one annotation document with CAS binding.</summary>
public sealed record ProjectAnnotationInput(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision,
    long ExpectedSceneRevision, long PublishedSceneRevision, string PaintPath, JsonElement? Stroke);
public static class PaintAnnotationProtocol
{
    public const string Preview = "project-paint-preview", Commit = "project-paint-commit";
    public static readonly string[] Fields = ["sessionId", "authorityId", "expectedNativeRevision", "expectedSceneRevision", "publishedSceneRevision", "paintPath", "stroke"];
}
