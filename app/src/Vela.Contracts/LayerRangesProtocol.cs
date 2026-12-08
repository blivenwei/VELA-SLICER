using System.Text.Json;
namespace Vela.Contracts;

/// <summary>Worker "project-layer-ranges-edit": the authority binding and the edit {objectId, ranges} (entity id).</summary>
public sealed record ProjectLayerRangesEditInput(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision,
    long ExpectedSceneRevision, long PublishedSceneRevision, JsonElement Edit);

/// <summary>Height range modifiers. The scene summary (model mode) and the project summary carry each object's "layerRanges": null
/// (not parsed: a PrusaSlicer-style 3MF) or [{min, max, config}] in session order. Model mode "layer-ranges-edit" {object, ranges,
/// ownedPath} replaces the whole table and answers {sceneValidation, changed}; complete projects use "project-layer-ranges-edit".
/// Every range is {min, max, from, config}: from is the index of the range it came from (-1 for a new one). Both are accepted and
/// cancellable.</summary>
public static class LayerRangesProtocol
{
    public const string Command = "layer-ranges-edit";
    public const string ProjectCommand = "project-layer-ranges-edit";
}
