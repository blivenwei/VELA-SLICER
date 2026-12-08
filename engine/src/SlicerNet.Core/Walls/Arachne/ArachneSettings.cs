namespace SlicerNet.Core.Walls.Arachne;

/// <summary>
/// <c>wall_generator</c> = arachne 时 P5 读出的参数〔Lix `Arachne/WallToolPaths.cpp` make_paths_params；`PerimeterGenerator.cpp`
/// process_arachne〕。百分数键为原数值（85 表示 85%），长度为 mm 或 nm（见各字段）。
/// </summary>
/// <param name="MinBeadWidthPercent">本层所用的最小线宽：首层 <c>initial_layer_min_bead_width</c>，其余 <c>min_bead_width</c>（喷嘴直径的百分数）。</param>
/// <param name="MinNozzleMm">全部挤出头 <c>nozzle_diameter</c> 的最小值（mm；原版 make_paths_params 取全机最小）。</param>
/// <param name="SparseWidthNm">稀疏填充线宽（<c>sparse_infill_line_width</c>，0 为 1.125 × 喷嘴直径；nm）。</param>
/// <param name="SolidWidthNm">内部实心线宽（<c>internal_solid_infill_line_width</c>，同上）。</param>
/// <param name="RawSequence"><c>wall_sequence</c> 的设置值（原版 process_arachne 直接看设置值，不受首层外侧裙边影响）。</param>
public sealed record ArachneSettings(
    double MinBeadWidthPercent,
    double MinFeatureSizePercent,
    double MinLengthFactor,
    double TransitionLengthPercent,
    double TransitionAngleDeg,
    double FilterDeviationPercent,
    int DistributionCount,
    double MaxResolutionMm,
    double MaxDeviationMm,
    double MinNozzleMm,
    long SparseWidthNm,
    long SolidWidthNm,
    bool InfillOverlapPercent,
    double InfillOverlap,
    bool TopBottomOverlapPercent,
    double TopBottomOverlap,
    WallSequenceMode RawSequence)
{
    /// <summary>
    /// 原版 make_paths_params：百分数 × 0.01 × 最小喷嘴直径存为单精度 mm；min_length_factor 等原样；取值为 0 的选项沿用参数结构的缺省（原版 <c>if (opt)</c>）。
    /// </summary>
    internal ArachneParams ToParams(bool isTopOrBottomLayer)
    {
        float Pct(double v) => (float)(v * 0.01 * MinNozzleMm);
        return new ArachneParams(
            MinBeadWidthPercent != 0 ? Pct(MinBeadWidthPercent) : 0f,
            MinFeatureSizePercent != 0 ? Pct(MinFeatureSizePercent) : 0f,
            MinLengthFactor != 0 ? (float)MinLengthFactor : 0.5f,
            TransitionLengthPercent != 0 ? Pct(TransitionLengthPercent) : 0f,
            (float)TransitionAngleDeg,
            FilterDeviationPercent != 0 ? Pct(FilterDeviationPercent) : 0f,
            DistributionCount,
            isTopOrBottomLayer,
            MaxResolutionMm != 0 ? (long)(MaxResolutionMm / 1e-6) : 500_000,
            MaxDeviationMm != 0 ? (long)(MaxDeviationMm / 1e-6) : 25_000);
    }
}
