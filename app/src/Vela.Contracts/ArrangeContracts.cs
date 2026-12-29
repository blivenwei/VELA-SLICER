namespace Vela.Contracts;

/// <summary>Arrange scopes: All = every object; Plate = instances on or over the plate (the others stay where they are).</summary>
public enum ArrangeScope { All, Plate }

/// <summary>Spacing in mm (0 = auto: per-object brim/support gap), auto rotation, multiple materials on one plate, align to Y axis
/// (null: the printer's default). Plate: the plate the Plate scope arranges (0-based; -1: the active plate). CreatePlates: what does
/// not fit goes to new plates and locked plates keep their objects; always the case with several plates. Include: objects (model scenes,
/// Plate scope) that take part wherever they are, such as copies just pasted beside a full plate.</summary>
public sealed record ArrangeOptions(ArrangeScope Scope = ArrangeScope.All, double Spacing = 0, bool Rotation = false, bool MultiMaterials = true,
    bool? AlignToYAxis = null, int Plate = -1, bool CreatePlates = true,
    IReadOnlyList<int>? Include = null);

/// <summary>Worker "arrange-model": payload {scope, spacing, rotation, multiMaterials, alignToYAxis (null = printer default), plate,
/// createPlates, include (object indices, scope plate only), ownedPath}; reply {arrangeReport, sceneValidation}.</summary>
public static class ArrangeProtocol
{
    public const string Command = "arrange-model";
    public const double MaximumSpacing = 1000;
    public static readonly string[] Fields = ["scope", "spacing", "rotation", "multiMaterials", "alignToYAxis", "plate", "createPlates", "include", "ownedPath"];
    public static string ScopeName(ArrangeScope scope) => scope == ArrangeScope.Plate ? "plate" : "all";
    public static bool ValidSpacing(double spacing) => double.IsFinite(spacing) && spacing >= 0 && spacing <= MaximumSpacing;
}
