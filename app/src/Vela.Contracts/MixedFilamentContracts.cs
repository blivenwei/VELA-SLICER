using System.Text.Json;
namespace Vela.Contracts;

public sealed record MixedFilamentRecipe
{
    public ulong StableId { get; init; }
    public int VirtualId { get; init; }
    public int UiMode { get; init; }
    public int ComponentA { get; init; } = 1;
    public int ComponentB { get; init; } = 2;
    public int RatioA { get; init; } = 1;
    public int RatioB { get; init; } = 1;
    public int MixBPercent { get; init; } = 50;
    public string ManualPattern { get; init; } = "";
    public string GradientComponentIds { get; init; } = "";
    public string GradientComponentWeights { get; init; } = "";
    public int DistributionMode { get; init; } = 2;
    public int LocalZMaxSublayers { get; init; }
    public bool GradientEnabled { get; init; }
    public double GradientStart { get; init; } = 0.8;
    public double GradientEnd { get; init; } = 0.2;
    public double ComponentASurfaceOffset { get; init; }
    public double ComponentBSurfaceOffset { get; init; }
    public bool Enabled { get; init; } = true;
    public bool Deleted { get; init; }
    public bool Custom { get; init; } = true;
    public bool OriginAuto { get; init; }
    public bool PointillismAllFilaments { get; init; }
    public string DisplayColor { get; init; } = "";
}
public sealed record MixedFilamentEdit(string Operation, MixedFilamentRecipe? Recipe = null, ulong StableId = 0,
    string? TargetColor = null, int MinimumMixPercent = 10, Dictionary<int,int>? SourceAssignments = null,
    MixedFilamentSynchronization? Synchronization = null);
/// <summary>A device-library mapping: physical slots stay in nozzle order; all source material references
/// move to the selected physical/virtual targets in the same native candidate transaction.</summary>
public sealed record MixedFilamentSynchronization(string[] Presets, string[] Colors, string Definitions,
    Dictionary<int, int> Assignments);
public sealed record MixedFilamentState(int PhysicalCount, string[] PhysicalColors, string Definitions,
    MixedFilamentRecipe[] Recipes, int[] UsedVirtualIds, Dictionary<string,string>? ConfigurationUpdates = null,
    MixedFilamentHint[]? Hints = null, MixedFilamentReach? Reach = null);
/// <summary>Per-row side hint from the engine: longest run of one filament on the outer wall, stripe and contrast flags.</summary>
public sealed record MixedFilamentHint(ulong StableId, int LongestRun, bool Stripes, bool TwoComponent, double LightnessSpread, bool Contrast);
public sealed record MixedFilamentReachPart(int Filament, int Layers);
public sealed record MixedFilamentReachSide(string Color, double DeltaE, MixedFilamentReachPart[] Parts);
public sealed record MixedFilamentReachTop(string Color, double DeltaE, int Bottom, int Top, double TopThicknessMm);
public sealed record MixedFilamentSuggestion(string Name, string Color, double DeltaE, bool CloseEnough);
/// <summary>Nearest colour the loaded filaments can reach for a target (side and top separately) and an optional filament to add.</summary>
public sealed record MixedFilamentReach(string Target, bool Reachable, MixedFilamentReachSide Side, MixedFilamentReachTop Top, MixedFilamentSuggestion? Suggestion);
public sealed record ProjectMixedFilamentInput(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision,
    long ExpectedSceneRevision, long PublishedSceneRevision, MixedFilamentEdit Edit);
public static class MixedFilamentProtocol
{
    public const int MaximumBytes = 262144;
    public const int MaximumStateBytes = 2097152;
    public const int MaximumRecipes = 60;
}
