using System.Collections.Generic;

namespace SlicerNet.Core.Validation.Rules.U1;

public static class U1Rules
{
    public static IReadOnlyList<ValidationRule> Create() =>
    [
        new BoundsRule(),
        new ToolChangeRule(),
        new CollisionRule(),
        new TemperatureRule(),
        new RetractRule(),
        new StructureRule(),
        new FlowRule(),
        new PrintEndRule(),
        new FilamentVectorRule(),
        new FilamentMapRule(),
        new SwitchRule(),
        new FilamentMapSourceRule(),
        new PostPrintEndRule(),
        new M118BudgetRule(),
        new NoConfigurationRule(),
        new PreExtrudeLiftRule(),
        new PreExtrudeTemperatureRule(),
        new DockPrimeRule(),
        new UnusedHeatRule(),
        new RefillBlockRule(),
        new OverlapRule(),
        new SkirtTowerOverlapRule(),
        new OwnerOverlapRule(),
        new TowerAirRule(),
        new DockedHoldRule(),
        new ObjectExitRetractRule(),
        new MeshRule(),
        new LaneTowerRule(),
    ];
}
