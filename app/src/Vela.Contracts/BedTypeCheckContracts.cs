namespace Vela.Contracts;

/// <summary>Plate type vs filament, without slicing (D-BED-001 §5). Model mode "bed-type-check" {plate (0-based active plate)}; a
/// complete project "project-bed-type-check" (ProjectPlateRequest). Both are read-only and answer {refusal, notes, blockedPlates |
/// blockedPlateIds}: refusal / notes items are {messageId, message, params, level}, the plates the Cool Steel Plate refuses as plate
/// indices (model mode) or plate entity ids (project).</summary>
public static class BedTypeCheckProtocol
{
    public const string Command = "bed-type-check";
    public const string ProjectCommand = "project-bed-type-check";
}
