using System.Text.Json;
namespace Vela.Contracts;

/// <summary>Worker "project-local-stretch": the authority binding, the object's entity id and the stretch {direction, from, to,
/// length} (world, millimetres).</summary>
public sealed record ProjectLocalStretchInput(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision,
    long ExpectedSceneRevision, long PublishedSceneRevision, ulong ObjectId, JsonElement Stretch);

/// <summary>Local stretch (this software's own tool; Orca / Bambu only scale whole objects): a section of one object between two
/// planes perpendicular to a world direction is lengthened or shortened, the rest keeps its shape. Model mode "model-local-stretch"
/// {object (scene summary index), stretch, ownedPath} answers {sceneValidation, changed}; complete projects use
/// "project-local-stretch". The stretch is {direction [x, y, z] (a unit world vector), from, to (positions t = direction · world
/// point), length} in world millimetres. The object keeps its ids and place in the list and drops to the bed. An engine that does
/// not list the command hides the tool.</summary>
public static class LocalStretchProtocol
{
    public const string Command = "model-local-stretch";
    public const string ProjectCommand = "project-local-stretch";
    /// <summary>The engine's lower bound of the section and of the new length (world mm).</summary>
    public const double MinimumLength = 0.01;
    /// <summary>The engine's bound on |from|, |to|, |length| (world mm).</summary>
    public const double MaximumCoordinate = 1e5;
    /// <summary>How far a plane may lie outside the object's extent (world mm along the direction; the engine's cut tolerance).</summary>
    public const double PlaneTolerance = 1e-3;
}
