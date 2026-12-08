using System;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Slicing.MultiMaterial;

/// <summary>
/// 多材料安全断言的规则参数。这些是规则常量，不是配置键：不进任何 <c>ConfigReadDeclaration</c>，用户、预设、命令行都不能改动，尤其不能调大 d。
/// 改动须先改规格、经安全复核，并记入决策日志；前提不等式单元测试与公式互锁。
/// </summary>
public static class MultiMaterialRules
{
    /// <summary>d：不重叠、不外长与 D(u) 核对的容差 5 µm（规则参数 <c>region_overlap_tolerance</c>）。</summary>
    public const long RegionOverlapTolerance = 5_000;

    /// <summary>w：不漏块的扩张量 10 µm（规则参数 <c>region_gap_tolerance</c>）。</summary>
    public const long RegionGapTolerance = 10_000;

    /// <summary>
    /// r_c：涂色开运算丢失中"细的部分"的筛选半径 510 nm（经验参数，由 PaintOpeningLossTests 验证，不是从原版推出的界）：
    /// 开运算本身 5ε = 500 nm，实测细刺最宽 961 nm、reduced_color2 第 137 层的块内缩 500 nm 即空；多出的 10 nm 给取整与圆弧折线。改值只改本常量并重跑测试。
    /// </summary>
    public const long PaintOpeningThinRadiusNm = 510;

    /// <summary>运算链上限：任一最终区域 k &gt; 170 判 <c>GEO_OP_CHAIN_LIMIT</c>（规则参数 <c>geo_op_chain_limit</c>）。</summary>
    public const int GeoOpChainLimit = 170;

    /// <summary>ε：补偿结果核对 <c>Compensated</c> ⊆ offset(<c>Uncompensated</c>, ε) 的外扩量 1 µm。</summary>
    public const long CompensationTolerance = 1_000;

    /// <summary>闭包封顶：被检查单元 2 · (T_u + t_max(u)) 严格大于 1.2 mm 时不用闭包，只取直接接收方。</summary>
    public const long YieldClosureCapNm = 1_200_000;

    /// <summary>不漏块的传递让出闭包 Y* 是否启用。前提是 D(u) 按零件上界的独立核对（<c>MultiMaterialAssertions.CheckYieldedDomain</c>）
    /// 与 D 内外注入漏块的门禁一起实现并通过（<c>MultiMaterialAssertionsTests</c>）；审核确认之前保持关闭。关闭时不漏块一律只取直接接收方 Y(I)，合法的传递让出链报 70（fail-closed），
    /// 由 <c>Closure_switch_is_off_and_fails_closed_on_a_legal_chain</c> 锁定。</summary>
    public const bool YieldClosureEnabled = false;

    /// <summary>流水线切片区域选项的简化容差，固定 2 nm；前提不等式按它求出上限 173 与余量。</summary>
    public const long PipelineSimplifyTolerance = RegionOptions.DefaultSimplifyTolerance;

    /// <summary>P4 入口断言：流水线区域选项的简化容差等于 <see cref="PipelineSimplifyTolerance"/>，否则为内部错误（退出码 70）。s = 0 只用于直接调用共用函数的随机门禁单元测试，不进流水线。</summary>
    public static void AssertPipelineOptions(in RegionOptions options)
    {
        if (options.SimplifyTolerance != PipelineSimplifyTolerance)
        {
            throw new InvalidOperationException("internal error: slicing region options use simplify tolerance "
                + options.SimplifyTolerance.ToString(System.Globalization.CultureInfo.InvariantCulture) + " nm, the multi-material preconditions require "
                + PipelineSimplifyTolerance.ToString(System.Globalization.CultureInfo.InvariantCulture) + " nm (ADR-040 D13.4)");
        }
    }
}
