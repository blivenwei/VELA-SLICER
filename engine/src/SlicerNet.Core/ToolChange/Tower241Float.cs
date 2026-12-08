using System;

namespace SlicerNet.Core.ToolChange;

/// <summary>
/// 官方 2.4.1 普通塔生成器（<c>WipeTower2::generate_new</c>）的 float 算术与判定：照原版逐式照译，运算按 C++ 的 float / double 提升规则写
/// （C# 的 <c>float</c> 与 MSVC x64 SSE 标量同为 IEEE 单精度）。只给段深、行数、对齐与判定结果；几何仍由规划器按 nm 求。
/// </summary>
internal static class Tower241Float
{
    /// <summary>原版 <c>EPSILON</c>（libslic3r.h：1e-4，double）。</summary>
    internal const double Epsilon = 1e-4;

    /// <summary>原版 <c>WT_EPSILON</c>（WipeTower2.hpp：1e-3f）。</summary>
    internal const float WtEpsilon = 1e-3f;

    /// <summary>原版 <c>align_round</c>：std::round(float / float) × base（float）。</summary>
    internal static float AlignRound(float value, float b) => (float)Mixed.CText.RoundHalfAway(value / b) * b;

    internal static float AlignCeil(float value, float b) => MathF.Ceiling(value / b) * b;

    internal static float AlignFloor(float value, float b) => MathF.Floor(value / b) * b;

    /// <summary>φ = <c>float(wipe_tower_extra_flow / 100.)</c>（键为百分比原值）。</summary>
    internal static float ExtraFlowOf(double flowPercent) => (float)(flowPercent / 100.0);

    /// <summary>ρ = <c>float(wipe_tower_extra_spacing / 100.)</c>。</summary>
    internal static float ExtraSpacingOf(double spacingPercent) => (float)(spacingPercent / 100.0);

    /// <summary><c>m_extra_spacing_wipe = float(spacing / 100. * flow / 100.)</c>：double 中自左向右求值后转 float。</summary>
    internal static float SpacingWipe(double spacingPercent, double flowPercent) => (float)(spacingPercent / 100.0 * flowPercent / 100.0);

    /// <summary>截面系数 <c>1.f - float(M_PI) / 4.f</c>（float）。</summary>
    private static readonly float Gamma = 1f - ((float)Math.PI / 4f);

    internal static float VolumeToLength(float volume, float lineWidth, float layerHeight) =>
        MathF.Max(0f, volume / (layerHeight * (lineWidth - (layerHeight * Gamma))));

    internal static float LengthToVolume(float length, float lineWidth, float layerHeight) =>
        MathF.Max(0f, length * layerHeight * (lineWidth - (layerHeight * Gamma)));

    /// <summary><c>get_wipe_depth</c>：(int(L ÷ width) + 1) × w × extra_spacing。</summary>
    internal static float WipeDepth(float volume, float layerHeight, float perimeterWidth, float extraFlow, float extraSpacing, float width)
    {
        float length = VolumeToLength(volume, perimeterWidth, layerHeight) / extraFlow;
        length = MathF.Max(length, 0f);
        return ((int)(length / width) + 1) * perimeterWidth * extraSpacing;
    }

    /// <summary>
    /// 一次换刀的规划量（原版 <c>WipeTowerInfo::ToolChange</c> 的 <c>required_depth</c>、<c>ramming_depth</c>、<c>wipe_length</c>、<c>ramming_length</c>、
    /// <c>wipe_volume</c>）。
    /// </summary>
    internal readonly record struct Change(float RequiredDepth, float RammingDepth, float WipeLength, float RammingLength, float WipeVolume)
    {
        /// <summary>冲刷段深（<c>required_depth − ramming_depth</c>）。</summary>
        public float WipeDepth => RequiredDepth - RammingDepth;
    }

    /// <summary>每次换刀的入参（出料量按本段耗材的头，定位按 w_max）。</summary>
    /// <param name="TowerWidth">塔宽 W（<c>m_wipe_tower_width</c>）。</param>
    /// <param name="PositionWidth">定位线宽 w_max（官方 <c>m_perimeter_width</c> 作偏移时）；全部头同喷嘴时等于各段线宽。</param>
    /// <param name="FromWidth">换出耗材的塔线宽 w_from（卸料线宽 = w_from × <paramref name="RammingWidthRatio"/>）。</param>
    /// <param name="ToWidth">换入耗材的塔线宽 w_to（冲刷行线宽、行距的基准）。</param>
    /// <param name="RammingVolume">卸料体积（<c>filament_multitool_ramming_volume</c>；不卸料时 0，见 <paramref name="HasRamming"/>）。</param>
    /// <param name="HasRamming"><c>m_enable_filament_ramming || multitool_ramming</c>（多工具卸料开且量、流量都 &gt; 0）。</param>
    /// <param name="RammingWidthRatio"><c>ramming_line_width_ratio</c>（非 SEMM 时为 <c>ramming_line_width_multiplicator</c>；步距系数恒 1）。</param>
    /// <param name="ExtraFlow">φ = <c>wipe_tower_extra_flow</c> ÷ 100。</param>
    /// <param name="ExtraSpacing">ρ = <c>wipe_tower_extra_spacing</c> ÷ 100（<c>m_extra_spacing_ramming</c>）。</param>
    /// <param name="ExtraSpacingWipe"><c>m_extra_spacing_wipe</c>（由 <see cref="SpacingWipe"/> 从两键原值求）。</param>
    /// <param name="RammingWidthOverride">卸料线宽（&gt; 0 时取它，塔宽线试验开关）；0 照 w_from × ρ。</param>
    internal readonly record struct ChangeInputs(
        float TowerWidth, float PositionWidth, float FromWidth, float ToWidth, float RammingVolume, bool HasRamming, float RammingWidthRatio,
        float ExtraFlow, float ExtraSpacing, float ExtraSpacingWipe, float RammingWidthOverride = 0f)
    {

        /// <summary>
        /// 卸料线宽 w_r（<c>m_perimeter_width * ramming_line_width_multiplicator</c>）；<see cref="RammingWidthOverride"/> &gt; 0（塔宽线试验开关）时取它，
        /// 卸料线宽不随塔线宽变。
        /// </summary>
        public float RammingLineWidth => RammingWidthOverride > 0f ? RammingWidthOverride : FromWidth * RammingWidthRatio;

        /// <summary>卸料行距 <c>get_block_gap_width(old, true)</c>：w_r × 步距系数(1) × ρ。</summary>
        public float RammingGap => RammingLineWidth * 1f * ExtraSpacing;
    }

    /// <summary>
    /// <c>set_toolchange</c>。卸料宽 W − w − w_r 退化（|W − w − w_r| &lt; EPSILON）时原版断言并返回空换刀，本库返回 null。
    /// </summary>
    internal static Change? SetToolchange(in ChangeInputs c, float layerHeight, float wipeVolume)
    {
        float lineWidth = c.RammingLineWidth;
        float width = c.TowerWidth - c.PositionWidth - lineWidth;
        if (Math.Abs(width) < Epsilon)
        {
            return null;
        }

        float lengthToExtrude = VolumeToLength(c.RammingVolume, lineWidth, layerHeight);
        float numLines = c.HasRamming ? MathF.Max(1f, MathF.Ceiling(lengthToExtrude / width)) : 0f;
        float rammingDepth = numLines * c.RammingGap;
        float wipingDepth = WipeDepth(wipeVolume, layerHeight, c.ToWidth, c.ExtraFlow, c.ExtraSpacingWipe, width);
        float wipeLength = VolumeToLength(wipeVolume, c.ToWidth, layerHeight) / c.ExtraFlow;
        return new Change(rammingDepth + wipingDepth, rammingDepth, wipeLength, numLines * width, wipeVolume);
    }

    /// <summary>
    /// 首层特例：卸料深 ÷ ρ，冲刷深 = 总深 − 新卸料深，冲刷行数 ⌈冲刷深 ÷ (w × φ)⌉，卸料行数 int(新卸料深 ÷ w_r)；长度按行数 × (W − 2w) 重算，
    /// 冲刷体积按新长度反算。总深不变。
    /// </summary>
    internal static Change FirstLayer(in Change t, in ChangeInputs c, float layerHeight)
    {
        float firstRammingWidth = c.RammingGap / c.ExtraSpacing;
        float rammingDepth = t.RammingDepth / c.ExtraSpacing;
        float lineLen = c.TowerWidth - (2 * c.PositionWidth);
        float wipeDepth = t.RequiredDepth - rammingDepth;
        float wipeLineCount = MathF.Ceiling(wipeDepth / (c.ToWidth * c.ExtraFlow));
        int nozzleChangeLineCount = (int)(rammingDepth / firstRammingWidth);
        float wipeLength = wipeLineCount * lineLen;
        return new Change(wipeDepth + rammingDepth, rammingDepth, wipeLength, nozzleChangeLineCount * lineLen, LengthToVolume(wipeLength, c.ToWidth, layerHeight));
    }

    /// <summary>肋形墙定宽：align_ceil(√|Σ块深 + w| × W)，w)。</summary>
    internal static float RibSquareWidth(float sumBlockDepth, float perimeterWidth, float towerWidth)
    {
        float maxDepth = sumBlockDepth + perimeterWidth;
        return AlignCeil(MathF.Sqrt(MathF.Abs(maxDepth * towerWidth)), perimeterWidth);
    }

    /// <summary><c>update_all_layer_depth</c>：块起点 = w 起依次相接；塔深 = Σ块深 + w（Σ = 0 时为 0）。</summary>
    internal static (float[] Start, float Depth) BlockStarts(ReadOnlySpan<float> blockDepths, float perimeterWidth)
    {
        var start = new float[blockDepths.Length];
        float depth = 0f;
        float s = perimeterWidth;
        for (int i = 0; i < blockDepths.Length; i++)
        {
            start[i] = s;
            s += blockDepths[i];
            depth += blockDepths[i];
        }

        if (depth > 0)
        {
            depth += perimeterWidth;
        }

        return (start, depth);
    }

    /// <summary>单块时本层居中量：本层深 &lt; D − w 时 align_round((D − 本层深) ÷ 2, w)，否则不改（沿用上一层的值，原版 m_y_shift 不复位）。</summary>
    internal static float? YShift(float towerDepth, float layerDepth, float perimeterWidth) =>
        layerDepth < towerDepth - perimeterWidth ? AlignRound((towerDepth - layerDepth) / 2f, perimeterWidth) : null;

    /// <summary>
    /// <c>align_perimeter</c>：墙框（自 0 起、高 <paramref name="boxHeight"/>）的上下沿对齐到 w 的整数倍。返回 (下沿, 上沿)，塔局部坐标（未加 y_shift）。
    /// </summary>
    internal static (float Down, float Up) AlignPerimeter(float boxBottom, float boxHeight, float perimeterWidth, float towerDepth, float yShift)
    {
        float lu = boxBottom + boxHeight;
        // 原版 `lu(1) - m_perimeter_width - EPSILON`：float 差再减 double 的 EPSILON，在 double 中求值后赋给 float。
        float up = (float)((double)(lu - perimeterWidth) - Epsilon);
        up = AlignCeil(up, perimeterWidth);
        up += perimeterWidth;
        up = MathF.Min(up, towerDepth);
        float down = (float)((double)(boxBottom - perimeterWidth) + Epsilon);
        down = AlignFloor(down, perimeterWidth);
        down += perimeterWidth;
        down = MathF.Max(down, -yShift);
        return (down, up);
    }
}
