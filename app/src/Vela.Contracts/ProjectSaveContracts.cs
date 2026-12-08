using System.Text.Json;
using System.Text.Json.Serialization;
namespace Vela.Contracts;

/// <summary>Worker "model-project-save": the model-mode Document replayed on a fresh native context (as a slice does) and saved as
/// an Orca project 3MF. PaintPath: the Document's paint (orca-paint/1 file), replayed after the object configs; it replaces the
/// whole model's paint, so an empty map clears paint the input file carries. AllPlates: the input is imported with every plate
/// and the save writes every plate. PlateThumbnails: the app's plate pictures (PNG, 512 x 512) for an engine that does not
/// render them (SliceCore); the native bridge draws its own and ignores them. Replies Success with no data.</summary>
public sealed record ModelProjectSaveInput(string InputPath, string ConfigurationJson, PresetSelection Presets, string OutputPath,
    bool Overwrite, IReadOnlyList<ObjectConfigEdit>? ObjectConfigs = null, string? PaintPath = null, bool AllPlates = false,
    Snapmaker24ExportOptions? Compatibility = null, ProjectColourSource? ColourSource = null, IReadOnlyList<PlateThumbnailFile>? PlateThumbnails = null);

/// <summary>One plate picture: <paramref name="Plate"/> is the 0-based plate index in the scene summary's plate order;
/// <paramref name="Path"/> an absolute PNG path the app owns until the save returns.</summary>
public sealed record PlateThumbnailFile(int Plate, string Path);

/// <summary>Worker "project-save": an opened complete project saved as an Orca project 3MF at its current native revision.
/// Replies Success with no data.</summary>
public sealed record ProjectSaveInput(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision, string OutputPath, bool Overwrite,
    Snapmaker24ExportOptions? Compatibility = null, ProjectColourSource? ColourSource = null);

/// <summary>An explicit export only. Replacing the newer automatic raft/support expansion changes behavior and needs consent.</summary>
public enum FilamentIdentityMode { Original, Generic, Snapmaker }
public sealed record Snapmaker24ExportOptions(bool AcceptAdjustments = false, FilamentIdentityMode FilamentIdentity = FilamentIdentityMode.Original);
public sealed record Snapmaker24ExportAdjustment(string Setting,string Before,string After,string Scope);
public sealed record Snapmaker24ExportReport(bool Exported, bool NeedsConfirmation,
    IReadOnlyList<Snapmaker24ExportAdjustment> Adjustments, IReadOnlyList<string> BlockingReasons);

public static class ProjectSaveProtocol
{
    public const string ModelSave = "model-project-save";
    public const string ProjectSave = "project-save";
    /// <summary>Worker "clear-model" (payload {}): New project, the scene empties.</summary>
    public const string ClearModel = "clear-model";

    public static bool ValidTarget(string? path) =>
        ProjectWorkerProtocol.ValidPath(path) && Path.IsPathFullyQualified(path!)
        && Path.GetExtension(path!).Equals(".3mf", StringComparison.OrdinalIgnoreCase);

    /// <summary>Exact field sets; anything else is InvalidArgument (format outside the contract is refused).</summary>
    public static KernelResult<ModelProjectSaveInput> DecodeModelSave(JsonElement payload) => Decode(payload,
        ["inputPath", "configurationJson", "presets", "outputPath", "overwrite"], ["objectConfigs", "paintPath", "allPlates", "compatibility", "colourSource", "plateThumbnails"], () =>
        {
            ValidateCompatibility(payload);
            var input = payload.Deserialize<ModelProjectSaveInput>(WorkerProtocol.JsonOptions)!;
            if (input.ColourSource is not null && !ProjectColourSourceArchive.Valid(input.ColourSource))
                throw new FormatException("Invalid colour source references.");
            if (!ProjectWorkerProtocol.ValidPath(input.InputPath) || !Path.IsPathFullyQualified(input.InputPath))
                throw new FormatException("inputPath must be an absolute path.");
            if (!ValidTarget(input.OutputPath)) throw new FormatException("outputPath must be an absolute .3mf path.");
            using (var configuration = JsonDocument.Parse(input.ConfigurationJson))
                if (configuration.RootElement.ValueKind != JsonValueKind.Object) throw new FormatException("configurationJson must be a JSON object.");
            if (input.Presets is null || input.Presets.Filaments is not { Length: > 0 } || input.Presets.FilamentSlotOrigins is not null)
                throw new FormatException("presets must be a stored selection (filaments, no slot origins).");
            if (input.ObjectConfigs?.Any(x => x.ObjectIndex < 0 || x.VolumeIndex < -1) == true) throw new FormatException("Invalid object config index.");
            if (input.PaintPath is not null && (!ProjectWorkerProtocol.ValidPath(input.PaintPath) || !Path.IsPathFullyQualified(input.PaintPath)))
                throw new FormatException("paintPath must be an absolute path.");
            if (input.PlateThumbnails is { } pictures && (pictures.Count > PlateOpProtocol.MaximumPlates
                || pictures.Any(x => x is null || x.Plate < 0 || x.Plate >= PlateOpProtocol.MaximumPlates || !ProjectWorkerProtocol.ValidPath(x.Path) || !Path.IsPathFullyQualified(x.Path))
                || pictures.Select(x => x.Plate).Distinct().Count() != pictures.Count))
                throw new FormatException("plateThumbnails must name distinct plates with absolute PNG paths.");
            return input;
        });

    public static KernelResult<ProjectSaveInput> DecodeProjectSave(JsonElement payload) => Decode(payload,
        ["sessionId", "authorityId", "expectedNativeRevision", "outputPath", "overwrite"], ["compatibility", "colourSource"], () =>
        {
            ValidateCompatibility(payload);
            var input = payload.Deserialize<ProjectSaveInput>(WorkerProtocol.JsonOptions)!;
            if (input.ColourSource is not null && !ProjectColourSourceArchive.Valid(input.ColourSource))
                throw new FormatException("Invalid colour source references.");
            if (input.SessionId == Guid.Empty || input.AuthorityId == Guid.Empty) throw new FormatException("Session and authority are required.");
            if (!ValidTarget(input.OutputPath)) throw new FormatException("outputPath must be an absolute .3mf path.");
            return input;
        });

    private static void ValidateCompatibility(JsonElement payload)
    {
        if(!payload.TryGetProperty("compatibility",out var options)||options.ValueKind==JsonValueKind.Null)return;
        if(options.ValueKind!=JsonValueKind.Object||options.EnumerateObject().Any(x=>x.Name is not ("acceptAdjustments" or "filamentIdentity"))
            ||options.EnumerateObject().GroupBy(x=>x.Name,StringComparer.Ordinal).Any(g=>g.Count()!=1)
            ||(options.TryGetProperty("acceptAdjustments",out var accept)&&accept.ValueKind is not JsonValueKind.True and not JsonValueKind.False)
            ||(options.TryGetProperty("filamentIdentity",out var identity)&&(!identity.TryGetInt32(out var mode)||!Enum.IsDefined(typeof(FilamentIdentityMode),mode))))
            throw new FormatException("compatibility accepts acceptAdjustments (boolean) and filamentIdentity (0, 1 or 2).");
    }

    private static KernelResult<T> Decode<T>(JsonElement payload, string[] required, string[] optional, Func<T> decode)
    {
        try
        {
            if (payload.ValueKind != JsonValueKind.Object) return new(ErrorCode.InvalidArgument, default, "Payload must be a JSON object.");
            var names = payload.EnumerateObject().Select(x => x.Name).ToArray();
            if (names.Distinct(StringComparer.Ordinal).Count() != names.Length || required.Any(x => !names.Contains(x, StringComparer.Ordinal))
                || names.Any(x => !required.Contains(x, StringComparer.Ordinal) && !optional.Contains(x, StringComparer.Ordinal)))
                return new(ErrorCode.InvalidArgument, default, "Fields must be exactly " + string.Join(", ", required)
                    + (optional.Length > 0 ? " (optional " + string.Join(", ", optional) + ")" : "") + ".");
            return new(ErrorCode.Success, decode());
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or ArgumentException or NotSupportedException)
        { return new(ErrorCode.InvalidArgument, default, ex.Message); }
    }
}
