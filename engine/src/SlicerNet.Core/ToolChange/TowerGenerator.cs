using System;

namespace SlicerNet.Core.ToolChange;

internal enum TowerGenerator : byte
{
    Lix = 0,

    Official241 = 1,
}

/// <summary>生成器的取值：配置有宿主开关 <c>u1tco_tower_official_241</c> 时照它；缺键时照进程环境变量 <c>SLICERNET_TOWER_GENERATOR</c>（= <c>241</c> 为官方
/// 2.4.1；进程内只读一次，供测试与基准工具）。</summary>
internal static class TowerGeneratorSwitch
{
    internal const string EnvironmentVariable = "SLICERNET_TOWER_GENERATOR";

    internal static readonly TowerGenerator FromEnvironment =
        string.Equals(Environment.GetEnvironmentVariable(EnvironmentVariable)?.Trim(), "241", StringComparison.Ordinal) ? TowerGenerator.Official241 : TowerGenerator.Lix;

    /// <summary>开关文本（null 为缺键）→ 生成器：<c>1</c> / <c>true</c> 为官方 2.4.1，其余为 Lix；缺键照 <see cref="FromEnvironment"/>。</summary>
    internal static TowerGenerator FromText(string? text) =>
        text is null ? FromEnvironment : text.Trim().Trim('"') is "1" or "true" ? TowerGenerator.Official241 : TowerGenerator.Lix;
}
