namespace SlicerNet.Core.Validation.Rules.U1;

/// <summary>X-STRUCTURE.10（警告，<c>full</c>）：全文件 <c>M118</c> 行数多于 <c>rules.machine.m118_max</c>；原版不写进度 M118，固件不计数。</summary>
public sealed class M118BudgetRule : ValidationRule
{
    public override string Id => "X-STRUCTURE.10";

    public override RuleScope Scope => RuleScope.Quality;

    public override void OnBegin(RuleContext context)
    {
        long max = context.Rules.Machine("m118_max").Micros / 1_000_000;
        if (context.Structure.M118Count > max)
        {
            context.Report(Id, Severity.Warn, 0, "X-STRUCTURE.10", ("count", RuleText.Int(context.Structure.M118Count)), ("max", RuleText.Int(max)));
        }
    }
}

/// <summary>X-STRUCTURE.16（拦截【安全】）：<c>safety-only</c> 且没有配置——按耗材的判定没有做，安全无法确认。文件级一条；<c>full</c> 下不适用（缺配置是输入错误）。</summary>
public sealed class NoConfigurationRule : ValidationRule
{
    public override string Id => "X-STRUCTURE.16";

    public override RuleScope Scope => RuleScope.Safety;

    public override void OnBegin(RuleContext context)
    {
        if (context.Mode == ValidationMode.SafetyOnly && context.Config is null)
        {
            context.Report(Id, Severity.Block, 0, "X-STRUCTURE.16.no_config");
            return;
        }

        // 有配置但残缺（没有耗材，或缺按耗材的温度上下限）同样做不了按耗材的判定（偏严）。
        // full 下必需键由输入检查把关，这里两种模式都查空值与缺键。
        if (context.Structure.ConfigBlockCount > 1)
        {
            // 放行路径排查 C17（偏严）：配置块不止一个，限值取自哪一个不确定。
            context.Report(Id, Severity.Block, 0, "X-STRUCTURE.16.config_blocks", ("count", RuleText.Int(context.Structure.ConfigBlockCount)));
        }

        if (context.Config is { } c)
        {
            var limits = context.Limits;
            string? missing = !c.TryGet("filament_type", out string types) || types.Trim().Length == 0 ? "filament_type"
                : limits.NozzleTemperatureRangeHigh is not { Length: > 0 } ? "nozzle_temperature_range_high"
                : limits.NozzleTemperatureRangeLow is not { Length: > 0 } ? "nozzle_temperature_range_low"
                : limits.FilamentDiameter is not { Length: > 0 } ? "filament_diameter"                       // 自查 Q-3：流量拦截档的输入
                : limits.FilamentMaxVolumetricSpeed is not { Length: > 0 } ? "filament_max_volumetric_speed" // 自查 Q-3：软料卸料档的输入
                : null;
            if (missing is not null)
            {
                context.Report(Id, Severity.Block, 0, "X-STRUCTURE.16.incomplete", ("key", missing));
            }
        }
    }
}
