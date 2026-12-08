using System.Text.Json;
namespace Vela.Contracts;

/// <summary>Worker "project-convert-units": the authority binding, the conversion ("fromInches", "toInches", "fromMeters",
/// "toMeters") and the targets [{objectId, instanceId, volumeId}] (entity ids; instanceId / volumeId 0 = all).</summary>
public sealed record ProjectConvertUnitsInput(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision,
    long ExpectedSceneRevision, long PublishedSceneRevision, string Conversion, JsonElement Targets);

/// <summary>Worker "project-invalidate-cut": the authority binding and the object's entity id.</summary>
public sealed record ProjectInvalidateCutInput(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision,
    long ExpectedSceneRevision, long PublishedSceneRevision, ulong ObjectId);

/// <summary>The four unit conversions of the right-click menu.</summary>
public enum UnitConversion { FromInches, ToInches, FromMeters, ToMeters }

/// <summary>Unit conversion. Model mode "model-convert-units" {conversion, targets [{object, instance, volume}] (scene summary
/// indices, -1 = all), ownedPath} answers {sceneValidation, changed}; complete projects use "project-convert-units". The converted
/// objects move to the end of the list, object / instance / part ids stay. The scene summary's parts carry "source_in_inches" /
/// "source_in_meters" (project summary "sourceInInches" / "sourceInMeters").</summary>
public static class UnitConvertProtocol
{
    public const string Command = "model-convert-units";
    public const string ProjectCommand = "project-convert-units";
    public const int MaximumTargets = 4096;

    public static string Name(UnitConversion conversion) => conversion switch
    {
        UnitConversion.FromInches => "fromInches",
        UnitConversion.ToInches => "toInches",
        UnitConversion.FromMeters => "fromMeters",
        UnitConversion.ToMeters => "toMeters",
        _ => throw new ArgumentOutOfRangeException(nameof(conversion)),
    };
}

/// <summary>Invalidate cut info (right-click): every object of the same cut stops being a cut object. Model mode
/// "model-invalidate-cut" {object (scene summary index), ownedPath} answers {sceneValidation, changed}; complete projects use
/// "project-invalidate-cut". The summaries' object "cut" turns false.</summary>
public static class InvalidateCutProtocol
{
    public const string Command = "model-invalidate-cut";
    public const string ProjectCommand = "project-invalidate-cut";
}
