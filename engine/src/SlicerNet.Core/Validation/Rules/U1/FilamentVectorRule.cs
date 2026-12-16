using System;
using SlicerNet.Core.Validation.FileStructure;

namespace SlicerNet.Core.Validation.Rules.U1;

/// <summary>
/// X-STRUCTURE.17（拦截，<c>full</c> 与 <c>safety-only</c>）：配置中逐耗材键（<c>rules.commands.per_filament_keys</c>）的元素个数与耗材数 N
/// （<c>filament_type</c> 以 <c>;</c> 分隔的元素个数）不符 → 文件级拦截；缺省的键不查。<c>config.ini</c> 含 <c>filament_self_index</c>（槽位布局）时
/// 先由 <see cref="FilamentSlotFold"/> 折成逐耗材视图（在 <see cref="U1Validator"/> 中完成）再比较，无法折叠时拦截（fail-closed）。
/// 没有配置或配置中没有 <c>filament_type</c> 时不查（N 未知）。
/// </summary>
public sealed class FilamentVectorRule : ValidationRule
{
    public override string Id => "X-STRUCTURE.17";

    public override RuleScope Scope => RuleScope.Safety;

    public override void OnBegin(RuleContext context)
    {
        var config = context.Config;
        if (config is null)
        {
            return;
        }

        // 折叠失败先报，不以有无 filament_type 为前提（否则会按槽位下标读到别的耗材的限值）。
        if (config.SlotFoldError is string why)
        {
            context.Report("X-STRUCTURE.17", Severity.Block, 0, "X-STRUCTURE.17.fold", ("reason", why));
            return;
        }

        if (!config.TryGet("filament_type", out string types))
        {
            return; // 缺 filament_type 由 X-STRUCTURE.16（配置残缺）拦截
        }

        int n = Count(types, ';');

        foreach (string key in context.Rules.PerFilamentKeys)
        {
            if (!config.TryGet(key, out string v))
            {
                continue;
            }

            int count = Count(v, ',');
            // 只有 1 个元素的 filament_max_volumetric_speed 不补齐、按耗材 1 的值读（D-VAL-004 第 3 项），个数 1 合规，与补齐前的结论相同。
            if (count != n && !(count == 1 && key == U1Validator.SingleElementFirstOnlyKey))
            {
                context.Report("X-STRUCTURE.17", Severity.Block, 0, "X-STRUCTURE.17.count", ("key", key), ("count", RuleText.Int(count)), ("filaments", RuleText.Int(n)));
            }
        }
    }

    private static int Count(string value, char separator) => value.Trim().Length == 0 ? 0 : value.Split(separator).Length;

}
