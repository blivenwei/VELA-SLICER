using System.Text.Json.Nodes;
using Vela.Contracts;

namespace Vela.Application;

/// <summary>Calibration parameters of a calibration project: the session keeps them (the original keeps them on the print) and every
/// slice carries them as the configuration override <see cref="CalibrationOverrideKey"/>. Null or empty: not a calibration project.</summary>
public sealed partial class EditorSession
{
    public const string CalibrationOverrideKey = "u1tco_calib";

    public string? CalibrationParameters { get; set; }

    /// <summary>The name an unsaved calibration project shows on its tab (the original names the new project, e.g. "Nozzle temperature
    /// test"); a saved project shows its file name. Null: the usual "Untitled".</summary>
    public string? UnsavedProjectTitle { get; set; }

    private TcoSliceRequest? WithCalibration(TcoSliceRequest? request) =>
        string.IsNullOrEmpty(CalibrationParameters) ? request : AddCalibration(request, SessionId, CalibrationParameters);

    internal static TcoSliceRequest AddCalibration(TcoSliceRequest? request, Guid sessionId, string text)
    {
        JsonObject overrides = request?.ConfigurationOverridesJson is { Length: > 0 } json
            ? JsonNode.Parse(json) as JsonObject ?? new JsonObject()
            : new JsonObject();
        overrides[CalibrationOverrideKey] = text;
        var merged = overrides.ToJsonString();
        return request is null ? new TcoSliceRequest(ConfigurationOverridesJson: merged, SessionId: sessionId)
                               : request with { ConfigurationOverridesJson = merged };
    }
}
