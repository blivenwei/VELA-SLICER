namespace Vela.Contracts;

/// <summary>The bed drop after an edit: Move puts every floating auto-drop instance back on the bed (sinking ones stay), Rotate
/// (rotate and scale) also lifts one an edit pushed below the bed unless it was sinking before, None leaves the heights.</summary>
public enum TransformDrop { Move, Rotate, None }

/// <summary>A new transform for one instance (VolumeIndex -1) or one part of an object (VolumeIndex >= 0; InstanceIndex unused):
/// 16 numbers, row-major 4x4 as the scene summary's "transform".</summary>
public sealed record TransformEdit(int ObjectIndex, int InstanceIndex, int VolumeIndex, IReadOnlyList<double> Transform);

/// <summary>Worker "set-instance-transforms": payload {instances:[{object, instance, transform}], volumes:[{object, volume,
/// transform}], drop, ownedPath}; reply {sceneValidation}. Worker "wipe-tower-estimate": payload {x?, y?, plate?, configuration?, sliced?};
/// reply the estimate (with the real tower after slicing when sliced). Worker "project-wipe-tower-estimate": the plate binding of
/// "project-scene-validation" with x?, y?; the same reply (D-TWC-010). x / y are plate coordinates (relative to the plate's origin).</summary>
public static class ModelEditProtocol
{
    public const string Command = "set-instance-transforms";
    public const string WipeTowerCommand = "wipe-tower-estimate";
    public const string ProjectWipeTowerCommand = "project-wipe-tower-estimate";
    /// <summary>Declared by an engine whose tower estimates take "optimalSpacing" and answer with "optimal" (engine D-TWC-011).</summary>
    public const string WipeTowerOptimalFeature = "wipe-tower-optimal";
    public static readonly string[] Fields = ["instances", "volumes", "drop", "ownedPath"];
    public static readonly string[] WipeTowerFields = ["x", "y", "configuration", "sliced"];
    /// <summary>The fields SliceCore's document session takes (D-TWC-010 adds the plate, D-TWC-011 the part spacing).</summary>
    public static readonly string[] PlateWipeTowerFields = ["x", "y", "plate", "configuration", "sliced", "optimalSpacing"];
    public static string DropName(TransformDrop drop) => drop switch { TransformDrop.Rotate => "rotate", TransformDrop.None => "none", _ => "move" };
}

/// <summary>The prime tower placeholder: shown when Visible; X / Y the clamped position of the tower body's corner on the plate,
/// ConfigX / ConfigY the configured one, Width x Depth x Height the estimated body, Margin brim plus cone bulge, Rotation degrees
/// about Z, Filaments the plate's 1-based filaments (one body slab each), the brim slab triangles in tower-local mm. One per plate
/// (D-TWC-010, as GLCanvas3D::reload_scene of official 2.4.1): X / Y are world coordinates in the application (the plate's corner plus
/// <see cref="OriginX"/> / <see cref="OriginY"/>), ConfigX / ConfigY the plate coordinates of wipe_tower_x / wipe_tower_y item
/// <see cref="ConfigIndex"/>.</summary>
public sealed record WipeTowerEstimate(bool Visible, string? Reason, double X, double Y, double ConfigX, double ConfigY, double Width, double Depth,
    double Height, double BrimWidth, double Margin, double Rotation, IReadOnlyList<int> Filaments, double PlateWidth, double PlateDepth,
    IReadOnlyList<float> BrimVertices, IReadOnlyList<uint> BrimIndices)
{
    public static WipeTowerEstimate Hidden(string? reason) => new(false, reason, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, [], 0, 0, [], []);
    /// <summary>After slicing: the real tower with its brim from the slice, tower-local mm at X / Y with the Rotation, drawn instead of
    /// the estimate; empty before slicing or once the slice is stale.</summary>
    public bool Real => RealIndices.Count > 0;
    public IReadOnlyList<float> RealVertices { get; init; } = [];
    public IReadOnlyList<uint> RealIndices { get; init; } = [];
    /// <summary>The plate's index in the scene's plates.</summary>
    public int Plate { get; init; }
    /// <summary>The item of wipe_tower_x / wipe_tower_y a move writes (the plate index in model mode, the plate's file index in a project).</summary>
    public int ConfigIndex { get; init; }
    /// <summary>The plate's origin (world mm).</summary>
    public double OriginX { get; init; }
    public double OriginY { get; init; }
    /// <summary>The place beside the models, when it was asked for and there is one.</summary>
    public WipeTowerSpot? Optimal { get; init; }
}

/// <summary>A tower corner in plate coordinates, clamped to the bed; <paramref name="Usable"/>: it needed no clamping and is clear of
/// the bed's excluded areas.</summary>
public sealed record WipeTowerSpot(double X, double Y, bool Usable);
