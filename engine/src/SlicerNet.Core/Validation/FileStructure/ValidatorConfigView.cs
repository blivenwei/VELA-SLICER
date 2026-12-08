using System.Text;
using SlicerNet.Core.Config;

namespace SlicerNet.Core.Validation.FileStructure;

/// <summary>
/// 由作业配置文本重建引擎的配置视图（校验器与写出器调用同一取法）：键值逐行交给配置读入、分层与展开，
/// 与 <c>slice --config</c> 读逐行文本同一路径。只声明调用方给出的键（按类型读）。槽位布局已折叠的配置取折叠前的原文。
/// 配置没有 <c>nozzle_diameter</c> 时按 <paramref name="headCountDefault"/> 个头补一份只供展开定头数（同槽位折叠的缺省头数；值不被读取）。
/// 读入或展开失败返回 null（调用方按“输入无效即拦”处理）。
/// </summary>
internal static class ValidatorConfigView
{
    public static ConfigView? TryBuild(ConfigValues config, string owner, int headCountDefault, params string[] typedKeys) =>
        TryBuildWithText(config, owner, headCountDefault, [], typedKeys);

    /// <summary>同 <see cref="TryBuild"/>，另按文本声明 <paramref name="textKeys"/>（确认表无行的键，例如宿主开关）。</summary>
    public static ConfigView? TryBuildWithText(ConfigValues config, string owner, int headCountDefault, string[] textKeys, string[] typedKeys)
    {
        ConfigValues source = config.Unfolded ?? config;
        var text = new StringBuilder();
        foreach (string key in source.Keys)
        {
            source.TryGet(key, out string value);
            text.Append(key).Append(" = ").Append(value).Append('\n');
        }

        if (!source.Contains("nozzle_diameter") && headCountDefault >= 1)
        {
            text.Append("nozzle_diameter = ").Append(string.Join(",", System.Linq.Enumerable.Repeat("0.4", headCountDefault))).Append('\n');
        }

        if (!source.Contains("filament_map") && source.TryGet("filament_type", out string types) && types.Trim().Length > 0)
        {
            // 配置没有 filament_map：耗材数照 filament_type，占位全记在头 1，只为展开出逐耗材视图；
            // 调用方按 MapUnknown 不用这个占位头（X-RETRACT 按全部头取大）。
            text.Append("filament_map = ").Append(string.Join(",", System.Linq.Enumerable.Repeat("1", types.Split(';').Length))).Append('\n');
        }

        try
        {
            ConfigReadResult r = ConfigLineFormat.Read(Encoding.UTF8.GetBytes(text.ToString()), LineStyle.Plain, ParseMode.Import, "project");
            if (r.Document is null)
            {
                return null;
            }

            ExpandedConfig expanded = ConfigExpansion.Build(ConfigLayering.Resolve([new ConfigLayer(ConfigLevel.Project, "project", r.Document, LayerOrigin.Import)]));
            var keys = new (string Key, ConfigAccess Access)[typedKeys.Length + textKeys.Length];
            for (int i = 0; i < typedKeys.Length; i++)
            {
                keys[i] = (typedKeys[i], ConfigAccess.Typed);
            }

            for (int i = 0; i < textKeys.Length; i++)
            {
                keys[typedKeys.Length + i] = (textKeys[i], ConfigAccess.Text);
            }

            ConfigReadDeclaration decl = ConfigReadDeclaration.Create(owner, keys, [], ConfirmedDimensions.Production);
            return new ConfigView(expanded, decl, new TaskInputs(RunMode.Cli), 0, PlateContext.Of(1));
        }
        catch (System.ArgumentException)
        {
            return null;
        }
        catch (System.InvalidOperationException)
        {
            return null;
        }
    }
}
