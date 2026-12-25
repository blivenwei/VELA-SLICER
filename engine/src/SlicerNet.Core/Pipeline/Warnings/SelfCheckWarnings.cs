namespace SlicerNet.Core.Pipeline.Warnings;

/// <summary>
/// 引擎自检的警告码 <c>E-SELFCHECK</c>（消息号 <c>E-SELFCHECK.&lt;变体&gt;</c>，颜色只看消息表第 9 列“拦打印”）。
/// 本类只登记已降级的码：区域阶段（P4）发出的 <c>E-SELFCHECK.region_gap</c>、<c>E-SELFCHECK.region_outside</c>，写出阶段发出的 <c>E-SELFCHECK.purge_short</c>、
/// 换刀规划阶段（P7t）发出的 <c>E-SELFCHECK.tower_bound</c>、支撑阶段（P6s）发出的 <c>E-SELFCHECK.support_overlap</c>。
/// 墙环无上级（P7 <c>E-PATH-WALL</c>）在生产中照原版丢弃、不出警告，严格模式照旧抛。
/// </summary>
public static class SelfCheckWarnings
{
    /// <summary>警告码 <c>E-SELFCHECK</c>：登记阶段为 G-code 写出（写出器警告经 <c>GcodeWriteStage</c> 的接收器发出），另允许区域、支撑、路径排序、换刀规划阶段发出。</summary>
    public static readonly WarningCode SelfCheck = new(
        "E-SELFCHECK", StageIds.Gcode, "ADR-057 4.2, 8.1; D-SKL-001 1.2, 2.2", [StageIds.Regions, StageIds.Support, StageIds.PathOrder, StageIds.ToolChange]);

    /// <summary>本模块全部警告码（登记次序）。</summary>
    public static readonly WarningCode[] All = [SelfCheck];

    /// <summary>
    /// 内部自检严格模式（测试 / CI 一侧）：为真时已降级的自检照旧抛异常；生产（缺省假）出对应的黄色 <c>E-SELFCHECK.*</c> 后继续。
    /// 测试装配在模块初始化时打开（<c>TestSetup</c>）。
    /// </summary>
    internal static bool Strict { get; set; }
}
