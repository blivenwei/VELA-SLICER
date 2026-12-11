namespace Vela.Contracts;

/// <summary>The pre-slice check, without slicing (D-VAL-003): SliceCore runs the slice's own preparation and validation up to its pre-slice
/// stage. Model mode "slice-check" {plate (0-based active plate)}; a complete project "project-slice-check" (ProjectPlateRequest). Both
/// are read-only and answer {checked, errors, warnings, bedType}: errors items are {kind, message, messageId (null: plain text), params,
/// objectName, optKey}; warnings are the slice reply's warnings[]; bedType is the "bed-type-check" answer (the plate type vs filament
/// check is part of this check when the engine declares it).</summary>
public static class SliceCheckProtocol
{
    public const string Command = "slice-check";
    public const string ProjectCommand = "project-slice-check";
}
